#include "hub.hpp"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <ctime>
#include <iostream>

#include "codec.hpp"

namespace dm {

// ================================================================ untimed items

// PUT / REMOVE_UNTIMED from any connection (SPEC.md 5.8). Replies PUT_STORED.
static void handle_untimed(Hub& hub, ServedProject* p, Sink& sink, Frame& f, const std::string& peer) {
    Reader r(f.payload);
    uint64_t id = r.u64();
    std::string key = r.str();
    bool ok = false, changed = false;
    std::string err;
    if (!p) {
        err = "no project attached";
    } else {
        try {
            if (f.type == kPut) {
                uint32_t ml = r.u32();
                std::string meta(reinterpret_cast<const char*>(r.take(ml)), ml);
                uint64_t dl = r.u64();
                const uint8_t* d = r.take(size_t(dl));
                ok = p->store()->put_untimed(key, meta, d, size_t(dl), &changed, &err);
            } else {
                ok = p->store()->remove_untimed(key, &changed, &err);
            }
        } catch (const std::exception& e) {
            err = e.what();
        }
    }
    Writer w;
    w.u64(id);
    w.u16(ok ? 0 : 1);
    if (!ok) w.str(err);
    sink.send(kPutStored, 0, w.buf);
    if (!ok) hub.log("untimed " + key + " from " + peer + " refused: " + err);
    else hub.log(std::string(f.type == kPut ? "put " : "removed ") + key + " from " + peer +
                 (changed ? "" : " (unchanged)"), true);
    if (changed) p->data_committed();
}

// ================================================================ ClientSession

ClientSession::ClientSession(Hub& hub, std::shared_ptr<Sink> sink, const Hello& hello,
                             std::string peer)
    : hub_(hub), sink_(std::move(sink)), hello_(hello), peer_(std::move(peer)),
      wants_compression_((hello.capabilities & kCapZstd) && (hello.capabilities & kCapWantsCompress)) {
    sender_ = std::thread([this] { sender_loop(); });
}

ClientSession::~ClientSession() {
    close();
    if (sender_.joinable()) {
        if (sender_.get_id() == std::this_thread::get_id()) sender_.detach();
        else sender_.join();
    }
}

void ClientSession::close() {
    std::shared_ptr<ServedProject> p;
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (closing_) return;
        closing_ = true;
        p = project_;
    }
    cv_.notify_all();
    if (p) p->remove_client(this);
}

void ClientSession::attach(std::shared_ptr<ServedProject> p) {
    std::shared_ptr<ServedProject> old;
    {
        std::lock_guard<std::mutex> lk(mu_);
        old = project_;
        project_ = p;
        held_.clear();
        pending_.clear();
        outstanding_ = 0;
        sent_generation_ = 0;
        acked_generation_ = 0;
        last_time_ = std::numeric_limits<double>::quiet_NaN();
    }
    if (old && old != p) old->remove_client(this);
    if (p) p->add_client(shared_from_this());
    notify();
}

void ClientSession::notify() {
    // Taking mu_ orders this with the waiter's predicate check (no lost wakeup).
    { std::lock_guard<std::mutex> lk(mu_); }
    cv_.notify_all();
}

void ClientSession::post_state() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        state_due_ = true;
    }
    cv_.notify_all();
}

void ClientSession::send_due_state() {
    std::shared_ptr<ServedProject> p;
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (!state_due_) return;
        state_due_ = false;
        p = project_;
    }
    if (p) sink_->send(kPlaybackState, 0, encode_playback_state(p->state()));
}

void ClientSession::sender_loop() {
    for (;;) {
        bool batch_due;
        {
            std::unique_lock<std::mutex> lk(mu_);
            auto due = [&] {
                return project_ && outstanding_ == 0 && hello_.role == kRoleClient &&
                       project_->generation() != sent_generation_;
            };
            cv_.wait(lk, [&] { return closing_ || state_due_ || due(); });
            if (closing_) return;
            batch_due = due();
        }
        try {
            send_due_state();
            if (batch_due) send_batch();
        } catch (const std::exception& e) {
            hub_.log("client " + peer_ + ": " + e.what());
            sink_->close();
            return;
        }
    }
}

void ClientSession::send_batch() {
    std::shared_ptr<ServedProject> p;
    {
        std::lock_guard<std::mutex> lk(mu_);
        p = project_;
    }
    if (!p) return;
    uint64_t gen = p->generation();
    double t = p->state().time;
    auto snap = p->store()->snapshot(t);

    std::map<std::string, Hash128> manifest;
    for (auto& s : snap) manifest[s.key] = s.entry.hash;

    std::vector<const SnapshotItem*> to_send;
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (manifest == held_ && t == last_time_) {
            // Nothing to show: count as delivered.
            sent_generation_ = acked_generation_ = gen;
            p->on_client_ack();
            return;
        }
        for (auto& s : snap) {
            auto h = held_.find(s.key);
            if (h == held_.end() || h->second != s.entry.hash) to_send.push_back(&s);
        }
    }
    std::stable_sort(to_send.begin(), to_send.end(), [](const SnapshotItem* a, const SnapshotItem* b) {
        int pa = type_priority(a->key), pb = type_priority(b->key);
        if (pa != pb) return pa < pb;
        return a->entry.data_size < b->entry.data_size;
    });

    uint64_t id;
    {
        std::lock_guard<std::mutex> lk(mu_);
        id = next_batch_id_++;
        outstanding_ = id;
        sent_generation_ = gen;
        last_time_ = t;
        last_progress_ = std::chrono::steady_clock::now();
    }

    Writer bb;
    bb.u64(id);
    bb.f64(t);
    sink_->send(kBatchBegin, 0, bb.buf);

    Writer mf;
    mf.u32(uint32_t(snap.size()));
    for (auto& s : snap) {
        mf.str(s.key);
        mf.hash(s.entry.hash);
    }
    sink_->send(kManifest, 0, mf.buf);

    std::map<std::string, Hash128> delivered = manifest;
    for (auto* s : to_send) {
        std::string meta;
        Bytes data;
        try {
            p->store()->read_item(s->key, s->entry, meta, data);
        } catch (const std::exception& e) {
            hub_.log("cannot read " + s->key + ": " + e.what());
            delivered.erase(s->key);   // resent next batch
            continue;
        }
        size_t raw_size = meta.size() + data.size();
        if (wants_compression_ && raw_size >= hub_.options().compress_threshold) {
            auto c = hub_.compressed_item(s->key, s->entry.hash, [&] {
                return compress_payload(encode_client_item(s->key, s->entry.hash, meta, data.data(),
                                                           data.size()));
            });
            sink_->send(kItem, kFlagZstd | kFlagShuffled, *c);
        } else {
            sink_->send(kItem, 0, encode_client_item(s->key, s->entry.hash, meta, data.data(), data.size()));
        }
        {
            std::lock_guard<std::mutex> lk(mu_);
            last_progress_ = std::chrono::steady_clock::now();
        }
        send_due_state();
    }

    Writer be;
    be.u64(id);
    sink_->send(kBatchEnd, 0, be.buf);

    std::lock_guard<std::mutex> lk(mu_);
    last_progress_ = std::chrono::steady_clock::now();
    pending_ = std::move(delivered);
    hub_.log("client " + peer_ + ": batch " + std::to_string(id) + " t=" + time_to_name(t) + " (" +
                 std::to_string(to_send.size()) + "/" + std::to_string(snap.size()) + " items sent)",
             true);
}

void ClientSession::on_frame(Frame& f) {
    std::shared_ptr<ServedProject> p;
    {
        std::lock_guard<std::mutex> lk(mu_);
        p = project_;
    }
    Reader r(f.payload);
    switch (f.type) {
    case kBatchAck: {
        uint64_t id = r.u64();
        uint32_t n = r.u32();
        std::vector<std::string> dropped;
        for (uint32_t i = 0; i < n; ++i) dropped.push_back(r.str());
        bool acked = false, was_stalled = false;
        {
            std::lock_guard<std::mutex> lk(mu_);
            if (id == outstanding_) {
                was_stalled = stalled_locked();
                held_ = pending_;
                for (auto& k : dropped) held_.erase(k);
                outstanding_ = 0;
                acked_generation_ = sent_generation_;
                acked = true;
                if (!dropped.empty()) {
                    // Force a resend of what was dropped.
                    last_time_ = std::numeric_limits<double>::quiet_NaN();
                    sent_generation_ = 0;
                }
            }
        }
        if (!dropped.empty()) hub_.log("client " + peer_ + " dropped " + std::to_string(dropped.size()) + " item(s)");
        if (was_stalled) {
            hub_.log("client " + peer_ + " resumed");
            post_state();
        }
        if (acked) {
            cv_.notify_all();
            if (p) p->on_client_ack();
        }
        break;
    }
    case kPlay: if (p) p->play(); break;
    case kPause: if (p) p->pause(); break;
    case kSeek: { double t = r.f64(); if (p) p->seek(t); break; }
    case kStep: { int32_t d = r.i32(); if (p) p->step(d); break; }
    case kSetRate: { double v = r.f64(); if (p) p->set_rate(v); break; }
    case kSetLoop: { bool v = r.u8(); if (p) p->set_loop(v); break; }
    case kFollowLive: { bool v = r.u8(); if (p) p->set_follow_live(v); break; }
    case kSelectProject: {
        std::string name = r.str();
        std::shared_ptr<ServedProject> np;
        try {
            np = hub_.project(name, false);
        } catch (const std::exception& e) {
            Writer w;
            w.u16(kRejectNoProject);
            w.str(e.what());
            sink_->send(kError, 0, w.buf);
            break;
        }
        attach(np);
        break;
    }
    case kListProjects: {
        auto list = hub_.projects();
        Writer w;
        w.u32(uint32_t(list.size()));
        for (auto& s : list) w.str(s);
        sink_->send(kProjectList, 0, w.buf);
        break;
    }
    case kPing: sink_->send(kPong, 0, f.payload); break;
    case kPut:
    case kRemoveUntimed: handle_untimed(hub_, p.get(), *sink_, f, peer_); break;
    default: break;   // unknown types are ignored (SPEC.md 5.1)
    }
}

// ================================================================ ServedProject

ServedProject::ServedProject(Hub& hub, std::shared_ptr<ProjectStore> store, double rate)
    : hub_(hub), store_(std::move(store)) {
    st_.project = store_->name();
    st_.rate = rate;
    st_.loop = true;
    st_.time = store_->max_time();
}

ServedProject::~ServedProject() { stop(); }

void ServedProject::start() {
    ticker_ = std::thread([this] { ticker_loop(); });
}

void ServedProject::stop() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        stopping_ = true;
    }
    cv_.notify_all();
    if (ticker_.joinable()) ticker_.join();
}

PlaybackState ServedProject::state() {
    std::lock_guard<std::mutex> lk(mu_);
    PlaybackState s = st_;
    s.min_time = store_->min_time();
    s.max_time = store_->max_time();
    return s;
}

uint64_t ServedProject::generation() { return generation_.load(); }

void ServedProject::add_client(const std::shared_ptr<ClientSession>& c) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        clients_.push_back(c);
    }
    c->post_state();
}

void ServedProject::remove_client(ClientSession* c) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        clients_.erase(std::remove_if(clients_.begin(), clients_.end(),
                                      [c](const std::weak_ptr<ClientSession>& w) {
                                          auto s = w.lock();
                                          return !s || s.get() == c;
                                      }),
                       clients_.end());
    }
    cv_.notify_all();
}

void ServedProject::on_client_ack() { cv_.notify_all(); }

// Rate 0: at least one client is keeping up, and all that are not stalled have
// shown the current position. With none responsive there is nothing to pace by.
bool ServedProject::can_advance_at_client_pace_locked() {
    bool any = false;
    for (auto& w : clients_) {
        auto c = w.lock();
        if (!c || c->hello_.role != kRoleClient) continue;
        std::lock_guard<std::mutex> lk(c->mu_);
        if (c->stalled_locked()) continue;
        any = true;
        if (c->acked_generation_ < generation_) return false;
    }
    return any;
}

// Must be called with mu_ held via `lk`; releases it to notify.
void ServedProject::changed_locked(bool) {
    ++generation_;
}

// Whatever is calling (the ticker, another client's connection) must not wait on
// a client's socket, so each client's own sender thread does the sending.
void ServedProject::broadcast_state() {
    std::vector<std::shared_ptr<ClientSession>> cl;
    {
        std::lock_guard<std::mutex> lk(mu_);
        for (auto& w : clients_)
            if (auto c = w.lock()) cl.push_back(c);
    }
    for (auto& c : cl) {
        // A stalled client's socket may be full; it gets the state when it acks.
        bool stalled;
        {
            std::lock_guard<std::mutex> lk(c->mu_);
            stalled = c->stalled_locked();
        }
        if (stalled) c->notify();
        else c->post_state();
    }
    cv_.notify_all();
}

void ServedProject::play() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        st_.playing = true;
    }
    broadcast_state();
}

void ServedProject::pause() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        st_.playing = false;
    }
    broadcast_state();
}

void ServedProject::seek(double t) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        st_.time = t;
        st_.follow_live = false;
        changed_locked(true);
    }
    broadcast_state();
}

void ServedProject::step(int delta) {
    auto times = store_->times();
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (times.empty()) return;
        auto it = std::upper_bound(times.begin(), times.end(), st_.time);
        long idx = long(it - times.begin()) - 1;   // greatest time <= current
        if (idx < 0) idx = delta > 0 ? -1 : 0;
        long n = std::clamp(idx + delta, 0L, long(times.size()) - 1);
        st_.time = times[size_t(n)];
        st_.follow_live = false;
        changed_locked(true);
    }
    broadcast_state();
}

void ServedProject::set_rate(double r) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        st_.rate = r < 0 ? 0 : r;
    }
    broadcast_state();
}

void ServedProject::set_loop(bool l) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        st_.loop = l;
    }
    broadcast_state();
}

void ServedProject::set_follow_live(bool f) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        st_.follow_live = f;
        if (f && !store_->empty()) {
            st_.time = store_->max_time();
            changed_locked(true);
        }
    }
    broadcast_state();
}

void ServedProject::source_attached(bool attached) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        st_.source_connected = attached;
        st_.follow_live = attached;
    }
    broadcast_state();
}

void ServedProject::data_committed() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (st_.follow_live) st_.time = store_->max_time();
        changed_locked(false);
    }
    broadcast_state();
}

void ServedProject::ticker_loop() {
    using clock = std::chrono::steady_clock;
    std::unique_lock<std::mutex> lk(mu_);
    while (!stopping_) {
        if (!st_.playing) {
            cv_.wait(lk);
            continue;
        }
        uint64_t gen_at_start = generation_;
        if (st_.rate > 0) {
            auto until = clock::now() + std::chrono::duration_cast<clock::duration>(
                                            std::chrono::duration<double>(1.0 / st_.rate));
            cv_.wait_until(lk, until, [&] { return stopping_ || !st_.playing || generation_ != gen_at_start; });
            if (stopping_ || !st_.playing) continue;
            if (generation_ != gen_at_start) continue;   // someone seeked; restart the interval
        } else {
            // As fast as the slowest responsive client acknowledges. Timed, since
            // a client becoming stalled wakes nobody.
            bool ready = cv_.wait_for(lk, std::chrono::milliseconds(250), [&] {
                return stopping_ || !st_.playing || st_.rate > 0 || can_advance_at_client_pace_locked();
            });
            if (!ready || stopping_ || !st_.playing || st_.rate > 0) continue;
        }
        lk.unlock();
        auto times = store_->times();
        lk.lock();
        if (times.empty()) {
            st_.playing = false;
        } else {
            auto it = std::upper_bound(times.begin(), times.end(), st_.time);
            if (it == times.end()) {
                if (st_.loop) st_.time = times.front();
                else st_.playing = false;
            } else {
                st_.time = *it;
            }
            st_.follow_live = false;
            ++generation_;
        }
        lk.unlock();
        broadcast_state();
        lk.lock();
    }
}

// ================================================================ SourceSession

SourceSession::SourceSession(Hub& hub, std::shared_ptr<Sink> sink,
                             std::shared_ptr<ServedProject> project, std::string peer)
    : hub_(hub), sink_(std::move(sink)), project_(std::move(project)), peer_(std::move(peer)) {
    project_->source_attached(true);
}

SourceSession::~SourceSession() {
    project_->store()->abort_batch();
    project_->store()->unlock_writer();
    project_->source_attached(false);
    hub_.log("source " + peer_ + " disconnected from " + project_->store()->name());
}

void SourceSession::on_frame(Frame& f) {
    auto store = project_->store();
    Reader r(f.payload);
    auto error = [&](const std::string& msg) {
        Writer w;
        w.u16(kRejectBadRequest);
        w.str(msg);
        sink_->send(kError, 0, w.buf);
        hub_.log("source " + peer_ + ": " + msg);
    };
    try {
        switch (f.type) {
        case kSrcBatchBegin: {
            seq_ = r.u64();
            double t = r.f64();
            store->begin_batch(t);
            in_batch_ = true;
            break;
        }
        case kSrcItem: {
            if (!in_batch_) return error("ITEM outside a batch");
            ItemBody b = decode_src_item(f.payload);
            store->stage_item(b.key, b.meta, b.data.data(), b.data.size());
            break;
        }
        case kSrcRemove: {
            if (!in_batch_) return error("REMOVE outside a batch");
            store->stage_remove(r.str());
            break;
        }
        case kSrcBatchEnd: {
            uint64_t seq = r.u64();
            size_t n = store->commit_batch();
            in_batch_ = false;
            Writer w;
            w.u64(seq);
            w.u16(0);
            sink_->send(kBatchStored, 0, w.buf);
            {
                std::lock_guard<std::mutex> lk(hub_.mu_);
                hub_.last_written_ = store->name();
            }
            hub_.log("source " + peer_ + ": batch " + std::to_string(seq) + " stored, " +
                         std::to_string(n) + " new version(s)",
                     true);
            if (n) project_->data_committed();
            break;
        }
        case kPing: sink_->send(kPong, 0, f.payload); break;
        case kPut:
        case kRemoveUntimed: handle_untimed(hub_, project_.get(), *sink_, f, peer_); break;
        default: break;
        }
    } catch (const StoreError& e) {
        if (f.type == kSrcBatchEnd) {
            Writer w;
            w.u64(seq_);
            w.u16(1);
            w.str(e.what());
            sink_->send(kBatchStored, 0, w.buf);
        }
        error(e.what());
    } catch (const std::filesystem::filesystem_error& e) {
        error(e.what());
    }
}

// ================================================================ Hub

Hub::Hub(HubOptions opts) : opts_(std::move(opts)) { fs::create_directories(opts_.store_root); }

Hub::~Hub() { shutdown(); }

void Hub::shutdown() {
    std::map<std::string, std::shared_ptr<ServedProject>> ps;
    {
        std::lock_guard<std::mutex> lk(mu_);
        ps.swap(projects_);
    }
    for (auto& kv : ps) kv.second->stop();
}

void Hub::log(const std::string& msg, bool verbose_only) {
    if (verbose_only && !opts_.verbose) return;
    std::time_t now = std::time(nullptr);
    char ts[32];
    std::strftime(ts, sizeof ts, "%H:%M:%S", std::localtime(&now));
    std::lock_guard<std::mutex> lk(log_mu_);
    std::cerr << "[dm " << ts << "] " << msg << std::endl;
}

std::shared_ptr<ServedProject> Hub::project(const std::string& name, bool create) {
    std::lock_guard<std::mutex> lk(mu_);
    auto it = projects_.find(name);
    if (it != projects_.end()) return it->second;
    auto store = std::shared_ptr<ProjectStore>(ProjectStore::open(opts_.store_root, name, create));
    auto p = std::make_shared<ServedProject>(*this, store, opts_.default_rate);
    p->start();
    projects_[name] = p;
    return p;
}

std::string Hub::default_project() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (!last_written_.empty()) return last_written_;
    }
    auto list = list_projects(opts_.store_root);
    return list.empty() ? "" : list.front();
}

std::vector<std::string> Hub::projects() { return list_projects(opts_.store_root); }

std::shared_ptr<const Bytes> Hub::compressed_item(const std::string& key, const Hash128& h,
                                                  const std::function<Bytes()>& make) {
    CacheKey ck{key, h};
    {
        std::lock_guard<std::mutex> lk(cache_mu_);
        auto it = cache_.find(ck);
        if (it != cache_.end()) {
            lru_.splice(lru_.begin(), lru_, it->second.second);
            return it->second.first;
        }
    }
    auto made = std::make_shared<const Bytes>(make());
    std::lock_guard<std::mutex> lk(cache_mu_);
    if (cache_.count(ck)) return cache_[ck].first;
    lru_.push_front(ck);
    cache_[ck] = {made, lru_.begin()};
    cache_bytes_ += made->size();
    while (cache_bytes_ > opts_.compressed_cache_bytes && lru_.size() > 1) {
        auto& victim = lru_.back();
        cache_bytes_ -= cache_[victim].first->size();
        cache_.erase(victim);
        lru_.pop_back();
    }
    return made;
}

static void send_welcome(Sink& sink, const std::string& project) {
    Writer w;
    w.u16(kProtocolMajor);
    w.u16(kProtocolMinor);
    w.u32(kCapZstd);
    static std::atomic<uint64_t> next_session{1};
    w.u64(next_session++);
    w.str(project);
    sink.send(kWelcome, 0, w.buf);
}

std::shared_ptr<ClientSession> Hub::accept_client(std::shared_ptr<Sink> sink, const Hello& h,
                                                  const std::string& peer, Rejection& rej) {
    if (h.major != kProtocolMajor) {
        rej = {kRejectVersion, "protocol major version " + std::to_string(h.major) + " not supported"};
        return nullptr;
    }
    std::string name = h.project.empty() ? default_project() : h.project;
    std::shared_ptr<ServedProject> p;
    if (!name.empty()) {
        try {
            // A control connection may create a project, e.g. abr_server
            // publishing state before any data has been written.
            p = project(name, h.role == kRoleControl && !h.project.empty());
        } catch (const std::exception& e) {
            rej = {kRejectNoProject, e.what()};
            return nullptr;
        }
    }
    send_welcome(*sink, name);
    auto session = std::make_shared<ClientSession>(*this, sink, h, peer);
    if (p) {
        session->attach(p);
    } else {
        std::lock_guard<std::mutex> lk(mu_);
        unattached_.push_back(session);
    }
    log((h.role == kRoleControl ? "control " : "client ") + peer + " (" + h.peer_name +
        ") attached to " + (name.empty() ? "<no project>" : name));
    return session;
}

std::unique_ptr<SourceSession> Hub::accept_source(std::shared_ptr<Sink> sink, const Hello& h,
                                                  const std::string& peer, Rejection& rej) {
    if (h.major != kProtocolMajor) {
        rej = {kRejectVersion, "protocol major version " + std::to_string(h.major) + " not supported"};
        return nullptr;
    }
    if (!valid_project_name(h.project)) {
        rej = {kRejectBadRequest, "invalid project name '" + h.project + "'"};
        return nullptr;
    }
    std::shared_ptr<ServedProject> p;
    try {
        p = project(h.project, true);
        if (!p->store()->try_lock_writer(h.peer_name + "@" + peer)) {
            rej = {kRejectLocked, "project " + h.project + " already has a writer"};
            return nullptr;
        }
    } catch (const std::exception& e) {
        rej = {kRejectBadRequest, e.what()};
        return nullptr;
    }
    send_welcome(*sink, h.project);
    {
        std::lock_guard<std::mutex> lk(mu_);
        last_written_ = h.project;
    }
    log("source " + peer + " (" + h.peer_name + ") writing " + h.project);
    auto src = std::make_unique<SourceSession>(*this, sink, p, peer);
    // Clients that connected before any project existed follow this one.
    std::vector<std::weak_ptr<ClientSession>> waiting;
    {
        std::lock_guard<std::mutex> lk(mu_);
        waiting.swap(unattached_);
    }
    for (auto& w : waiting)
        if (auto c = w.lock()) c->attach(p);
    return src;
}

}  // namespace dm
