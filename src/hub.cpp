#include "hub.hpp"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <limits>
#include <ctime>
#include <fstream>
#include <iostream>
#include <random>
#include <sstream>

#include "codec.hpp"
#include "nlohmann/json.hpp"

#ifdef __ANDROID__
#include <android/log.h>
#endif

namespace dm {

using json = nlohmann::json;

static bool starts_with(const std::string& s, const std::string& p) { return s.compare(0, p.size(), p) == 0; }

// Project items that SPEC.md 14.3 retires: per-project states and VisAssets.
static bool retired_key(const std::string& key) {
    return starts_with(key, "State/") || starts_with(key, "VisAsset/");
}

static void send_error(Sink& sink, uint16_t code, const std::string& msg) {
    Writer w;
    w.u16(code);
    w.str(msg);
    sink.send(kError, 0, w.buf);
}

// ================================================================ untimed items

// PUT / REMOVE_UNTIMED (SPEC.md 5.8). VisAssets go to the store-wide VisAsset
// store (14.3); other keys to the connection's project, which only sources
// have. Replies PUT_STORED.
static void handle_untimed(Hub& hub, ProjectStore* project, Sink& sink, Frame& f, const std::string& peer) {
    Reader r(f.payload);
    uint64_t id = r.u64();
    std::string key = r.str();
    bool ok = false, changed = false;
    std::string err;
    ProjectStore* target = starts_with(key, "VisAsset/") ? hub.visassets().get() : project;
    if (!target) {
        err = "only VisAsset items can be written without a project";
    } else {
        try {
            if (f.type == kPut) {
                uint32_t ml = r.u32();
                std::string meta(reinterpret_cast<const char*>(r.take(ml)), ml);
                uint64_t dl = r.u64();
                const uint8_t* d = r.take(size_t(dl));
                ok = target->put_untimed(key, meta, d, size_t(dl), &changed, &err);
            } else {
                ok = target->remove_untimed(key, &changed, &err);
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
    if (changed) hub.untimed_changed();
}

static std::vector<std::string> read_strings(Reader& r) {
    uint32_t n = r.u32();
    std::vector<std::string> out;
    for (uint32_t i = 0; i < n; ++i) out.push_back(r.str());
    return out;
}

// ================================================================ ClientSession

ClientSession::ClientSession(Hub& hub, std::shared_ptr<Sink> sink, const Hello& hello,
                             std::string peer)
    : hub_(hub), sink_(std::move(sink)), hello_(hello), peer_(std::move(peer)),
      wants_compression_((hello.capabilities & kCapZstd) && (hello.capabilities & kCapWantsCompress)) {
    requested_state_ = hello.state;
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
    std::shared_ptr<StateClock> c;
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (closing_) return;
        closing_ = true;
        c = clock_;
    }
    cv_.notify_all();
    if (c) c->remove_client(this);
    if (auto up = hub_.upstream()) up->reconcile();
}

// Switching state keeps what the client holds: it is sent only what it lacks
// at the new state's time (SPEC.md 14.3).
void ClientSession::attach(std::shared_ptr<StateClock> clock) {
    std::shared_ptr<StateClock> old;
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (closing_) return;
        old = clock_;
        if (old == clock) return;
        clock_ = clock;
        acked_generation_ = 0;
        ever_acked_ = false;
    }
    if (old) old->remove_client(this);
    if (clock) {
        clock->add_client(shared_from_this());
        // A state with no time yet takes the time this client was at, or else
        // starts at the newest time of its data (SPEC.md 14.9).
        std::vector<std::string> items;
        bool set;
        {
            std::lock_guard<std::mutex> lk(mu_);
            items = items_;
            set = items_set_;
        }
        if (old) clock->set_time_if_unset(old->time());
        if (set && std::isnan(clock->time())) {
            auto times = hub_.times_of(items);
            if (!times.empty()) clock->set_time_if_unset(times.back());
        }
    }
    post_time_state();
    if (auto up = hub_.upstream()) up->reconcile();
}

std::string ClientSession::effective_state() {
    std::string req;
    {
        std::lock_guard<std::mutex> lk(mu_);
        req = requested_state_;
    }
    return req.empty() ? hub_.current_state() : req;
}

bool ClientSession::references_project(const std::string& project) {
    std::lock_guard<std::mutex> lk(mu_);
    std::string prefix = project + "/";
    for (auto& i : items_)
        if (starts_with(i, prefix)) return true;
    return false;
}

void ClientSession::notify() {
    // Taking mu_ orders this with the waiter's predicate check (no lost wakeup).
    { std::lock_guard<std::mutex> lk(mu_); }
    cv_.notify_all();
}

void ClientSession::post_time_state() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        time_due_ = true;
    }
    cv_.notify_all();
}

void ClientSession::post_state() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        state_due_ = true;
    }
    cv_.notify_all();
}

void ClientSession::post_notice(double newest) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        notice_due_ = true;
        notice_time_ = newest;
    }
    cv_.notify_all();
}

void ClientSession::post_status() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        status_due_ = true;
    }
    cv_.notify_all();
}

// The cache status of each state (SPEC.md 15.7): 2 (fully held) from a DM with
// no upstream; with one, 1 for a state held here, else 0. Step 3 of 15.9 will
// tell fully from partly held.
void ClientSession::send_state_list(const Bytes* from_upstream) {
    std::string current;
    std::vector<std::string> names;
    if (from_upstream) {
        Reader r(*from_upstream);
        current = r.str();
        uint32_t n = r.u32();
        for (uint32_t i = 0; i < n; ++i) names.push_back(r.str());
    } else {
        current = hub_.current_state();
        names = hub_.states();
    }
    std::vector<std::string> here = from_upstream ? hub_.states() : names;
    Writer w;
    w.str(current);
    w.u32(uint32_t(names.size()));
    for (auto& s : names) w.str(s);
    for (auto& s : names) {
        bool held = std::find(here.begin(), here.end(), s) != here.end();
        w.u8(!hub_.upstream() ? 2 : held ? 1 : 0);
    }
    sink_->send(kStateList, 0, w.buf);
}

void ClientSession::send_due_messages() {
    bool state, time, notice, status;
    double notice_t;
    std::shared_ptr<StateClock> c;
    {
        std::lock_guard<std::mutex> lk(mu_);
        state = state_due_;
        time = time_due_;
        notice = notice_due_;
        notice_t = notice_time_;
        status = status_due_;
        state_due_ = time_due_ = notice_due_ = status_due_ = false;
        c = clock_;
    }
    if (state) {
        std::string name = effective_state();
        Writer w;
        w.str(name);
        w.str(name.empty() ? "" : hub_.state_json(name));
        sink_->send(kState, 0, w.buf);
    }
    if (time) {
        double t = kNoTime;
        bool sweeping = false;
        if (c) c->time_state(t, sweeping);
        Writer w;
        w.f64(t);
        w.u8(sweeping ? 1 : 0);
        sink_->send(kTimeState, 0, w.buf);
    }
    if (notice) {
        Writer w;
        w.f64(notice_t);
        sink_->send(kDataNotice, 0, w.buf);
    }
    if (status && hub_.upstream()) {
        UpstreamStatus st = hub_.upstream()->status();
        Writer w;
        w.u8(st.state);
        w.str(st.name);
        w.f64(st.since);
        sink_->send(kUpstreamStatus, 0, w.buf);
    }
}

void ClientSession::sender_loop() {
    for (;;) {
        bool batch_due;
        {
            std::unique_lock<std::mutex> lk(mu_);
            auto due = [&] {
                return clock_ && items_set_ && outstanding_ == 0 && hello_.role == kRoleClient &&
                       (clock_.get() != sent_clock_ || clock_->generation() != sent_generation_ ||
                        items_gen_ != sent_items_gen_);
            };
            cv_.wait(lk, [&] { return closing_ || state_due_ || time_due_ || notice_due_ || status_due_ || due(); });
            if (closing_) return;
            batch_due = due();
        }
        try {
            send_due_messages();
            if (batch_due) send_batch();
        } catch (const std::exception& e) {
            hub_.log("client " + peer_ + ": " + e.what());
            sink_->close();
            return;
        }
    }
}

void ClientSession::send_batch() {
    std::shared_ptr<StateClock> c;
    std::vector<std::string> items;
    uint64_t items_gen;
    {
        std::lock_guard<std::mutex> lk(mu_);
        c = clock_;
        items = items_;
        items_gen = items_gen_;
    }
    if (!c) return;
    uint64_t gen = c->generation();
    double t = c->time();
    // A state with no time yet shows its untimed items alone (SPEC.md 5.8):
    // the snapshot before every time. The batch's time is NaN.
    auto snap = hub_.snapshot(items, std::isnan(t) ? -std::numeric_limits<double>::infinity() : t);
    bool holds_nothing, first;
    {
        std::lock_guard<std::mutex> lk(mu_);
        holds_nothing = held_.empty();
        // Only a DM caching this one (it sends its id, SPEC.md 15.2a) arrives
        // holding items this DM doesn't know about: on its first batch, and
        // whenever it asks for other items, since it may hold old copies of
        // them (its clients ask only after it has linked).
        first = !hello_.dm_ids.empty() && (sent_clock_ != c.get() || sent_items_gen_ != items_gen);
    }
    // Nothing to show and nothing held: no batch. A client that still holds
    // items gets an empty batch, so it drops them (a project emptied). So does
    // a cache's first batch, since the DM doesn't know what it holds: a cache
    // that reconnects to a project emptied while it was away learns it is empty.
    if (std::isnan(t) && snap.empty() && holds_nothing && !first) {
        std::lock_guard<std::mutex> lk(mu_);
        sent_clock_ = c.get();
        sent_generation_ = gen;
        sent_items_gen_ = items_gen;
        return;
    }

    std::map<std::string, Hash128> manifest;
    for (auto& s : snap) manifest[s.addr] = s.entry.hash;

    std::vector<const ServeItem*> to_send;
    {
        std::lock_guard<std::mutex> lk(mu_);
        bool same_time = t == last_time_ || (std::isnan(t) && std::isnan(last_time_));
        if (manifest == held_ && same_time && !first) {
            // Nothing to show: count as delivered.
            sent_clock_ = c.get();
            sent_generation_ = acked_generation_ = gen;
            sent_items_gen_ = items_gen;
            c->on_client_ack();
            return;
        }
        for (auto& s : snap) {
            auto h = held_.find(s.addr);
            if (h == held_.end() || h->second != s.entry.hash) to_send.push_back(&s);
        }
    }
    std::stable_sort(to_send.begin(), to_send.end(), [](const ServeItem* a, const ServeItem* b) {
        int pa = type_priority(a->key), pb = type_priority(b->key);
        if (pa != pb) return pa < pb;
        return a->entry.data_size < b->entry.data_size;
    });

    uint64_t id;
    {
        std::lock_guard<std::mutex> lk(mu_);
        id = next_batch_id_++;
        outstanding_ = id;
        sent_clock_ = c.get();
        sent_generation_ = gen;
        sent_items_gen_ = items_gen;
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
        mf.str(s.addr);
        mf.hash(s.entry.hash);
    }
    sink_->send(kManifest, 0, mf.buf);

    std::map<std::string, Hash128> delivered = manifest;
    std::set<std::string> unread;
    for (auto* s : to_send) {
        std::string meta;
        Bytes data;
        try {
            s->store->read_item(s->key, s->entry, meta, data);
        } catch (const std::exception& e) {
            hub_.log("cannot read " + s->addr + ": " + e.what());
            delivered.erase(s->addr);   // tried again with the next batch
            unread.insert(s->addr);
            continue;
        }
        size_t raw_size = meta.size() + data.size();
        if (wants_compression_ && raw_size >= hub_.options().compress_threshold) {
            auto cz = hub_.compressed_item(s->addr, s->entry.hash, [&] {
                return compress_payload(encode_client_item(s->addr, s->entry.hash, meta, data.data(),
                                                           data.size()));
            });
            sink_->send(kItem, kFlagZstd | kFlagShuffled, *cz);
        } else {
            sink_->send(kItem, 0, encode_client_item(s->addr, s->entry.hash, meta, data.data(), data.size()));
        }
        {
            std::lock_guard<std::mutex> lk(mu_);
            last_progress_ = std::chrono::steady_clock::now();
        }
        send_due_messages();
    }

    Writer be;
    be.u64(id);
    sink_->send(kBatchEnd, 0, be.buf);

    std::lock_guard<std::mutex> lk(mu_);
    last_progress_ = std::chrono::steady_clock::now();
    pending_ = std::move(delivered);
    unread_ = std::move(unread);
    hub_.log("client " + peer_ + ": batch " + std::to_string(id) + " t=" + time_to_name(t) + " (" +
                 std::to_string(to_send.size()) + "/" + std::to_string(snap.size()) + " items sent)",
             true);
}

void ClientSession::reply_status(uint64_t id, bool ok, const std::string& err) {
    Writer w;
    w.u64(id);
    w.u16(ok ? 0 : 1);
    if (!ok) w.str(err);
    sink_->send(kPutStored, 0, w.buf);
}

void ClientSession::on_frame(Frame& f) {
    std::shared_ptr<StateClock> c;
    {
        std::lock_guard<std::mutex> lk(mu_);
        c = clock_;
    }
    // With an upstream, time commands and requests go up while it can be
    // reached (SPEC.md 15.2a); writes are refused while it can't.
    Upstream* up = hub_.upstream();
    if (up) {
        switch (f.type) {
        case kMoveTo:
        case kSweep:
            if (c && up->forward_time(c->name(), f.type, f.payload)) return;
            break;
        case kGetTimeRange:
            if (up->forward_request(shared_from_this(), f.type, f.payload)) return;
            break;
        case kSaveState:
        case kSetCurrentState:
        case kDeleteState:
        case kPut:
        case kRemoveUntimed:
            if (!up->forward_request(shared_from_this(), f.type, f.payload)) {
                Reader r(f.payload);
                reply_status(r.u64(), false,
                             "upstream " + up->name() + " can't be reached; changes are made there");
            }
            return;
        case kListStates:
            if (up->forward_list_states(shared_from_this())) return;
            break;
        default: break;
        }
    }
    Reader r(f.payload);
    switch (f.type) {
    case kBatchAck: {
        uint64_t id = r.u64();
        std::vector<std::string> dropped = read_strings(r);
        bool acked = false, was_stalled = false;
        {
            std::lock_guard<std::mutex> lk(mu_);
            if (id == outstanding_) {
                was_stalled = stalled_locked();
                held_ = pending_;
                for (auto& k : dropped) held_.erase(k);
                outstanding_ = 0;
                if (sent_clock_ == clock_.get()) {
                    acked_generation_ = sent_generation_;
                    ever_acked_ = true;
                }
                acked = true;
                // Force a resend of what was dropped. Not for items this DM
                // couldn't read: they're in the manifest but weren't sent, so a
                // cache reports them dropped, and resending at once would only
                // fail again, in a loop. They're tried again with the next batch.
                bool resend = false;
                for (auto& k : dropped)
                    if (!unread_.count(k)) resend = true;
                if (resend) {
                    last_time_ = kNoTime;
                    sent_clock_ = nullptr;
                }
            }
        }
        if (!dropped.empty()) hub_.log("client " + peer_ + " dropped " + std::to_string(dropped.size()) + " item(s)");
        if (was_stalled) {
            hub_.log("client " + peer_ + " resumed");
            post_time_state();
        }
        if (acked) {
            cv_.notify_all();
            if (c) c->on_client_ack();
        }
        break;
    }
    case kSetItems: {
        std::vector<std::string> items = read_strings(r);
        {
            std::lock_guard<std::mutex> lk(mu_);
            items_ = items;
            items_set_ = true;
            ++items_gen_;
        }
        // A state with no time yet starts at the newest time of its data (SPEC.md 14.9).
        if (c && std::isnan(c->time())) {
            auto times = hub_.times_of(items);
            if (!times.empty()) c->set_time_if_unset(times.back());
        }
        notify();
        if (up) up->reconcile();
        break;
    }
    case kGetInfo: sink_->send(kInfo, 0, hub_.answer_info(f.payload)); break;
    case kGetValues: sink_->send(kValues, 0, hub_.answer_values(f.payload)); break;
    case kGetTimeRange: {
        uint64_t id = r.u64();
        auto times = hub_.times_of(read_strings(r));
        Writer w;
        w.u64(id);
        w.f64(times.empty() ? 0 : times.front());
        w.f64(times.empty() ? 0 : times.back());
        w.u32(uint32_t(times.size()));
        for (double t : times) w.f64(t);
        sink_->send(kTimeRange, 0, w.buf);
        break;
    }
    case kMoveTo: { double t = r.f64(); if (c) c->move_to(t); break; }
    case kSweep: {
        double t0 = r.f64(), t1 = r.f64();
        uint32_t k = r.u32();
        double j = r.f64();
        uint8_t mode = r.u8();
        if (c) c->sweep(t0, t1, k, j, mode);
        break;
    }
    case kSetState: {
        std::string name = r.str();
        if (!name.empty() && !valid_state_name(name)) {
            send_error(*sink_, kRejectBadRequest, "invalid state name '" + name + "'");
            break;
        }
        {
            std::lock_guard<std::mutex> lk(mu_);
            requested_state_ = name;
        }
        attach(hub_.clock(effective_state()));
        post_state();
        break;
    }
    case kSaveState: {
        uint64_t id = r.u64();
        std::string name = r.str();
        std::string text = r.str();
        std::string err;
        bool ok = hub_.save_state(name, text, err, c ? c->time() : kNoTime);
        reply_status(id, ok, err);
        hub_.log(ok ? "state " + name + " saved by " + peer_ : "state " + name + " from " + peer_ + " refused: " + err);
        break;
    }
    case kSetCurrentState: {
        uint64_t id = r.u64();
        std::string name = r.str(), err;
        reply_status(id, hub_.set_current_state(name, err), err);
        break;
    }
    case kDeleteState: {
        uint64_t id = r.u64();
        std::string name = r.str(), err;
        reply_status(id, hub_.delete_state(name, err), err);
        break;
    }
    case kListStates: send_state_list(nullptr); break;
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
    case kRemoveUntimed: handle_untimed(hub_, nullptr, *sink_, f, peer_); break;
    default: break;   // unknown types are ignored (SPEC.md 5.1)
    }
}

// ================================================================ StateClock

StateClock::StateClock(Hub& hub, std::string name) : hub_(hub), name_(std::move(name)) {}

StateClock::~StateClock() { stop(); }

void StateClock::start() {
    ticker_ = std::thread([this] { ticker_loop(); });
}

void StateClock::stop() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        stopping_ = true;
    }
    cv_.notify_all();
    if (ticker_.joinable()) ticker_.join();
}

double StateClock::time() {
    std::lock_guard<std::mutex> lk(mu_);
    return time_;
}

bool StateClock::sweeping() {
    std::lock_guard<std::mutex> lk(mu_);
    return sweeping_;
}

void StateClock::time_state(double& t, bool& sweeping) {
    std::lock_guard<std::mutex> lk(mu_);
    t = time_;
    sweeping = sweeping_;
}

void StateClock::add_client(const std::shared_ptr<ClientSession>& c) {
    std::lock_guard<std::mutex> lk(mu_);
    clients_.push_back(c);
}

void StateClock::remove_client(ClientSession* c) {
    bool stopped = false;
    {
        std::lock_guard<std::mutex> lk(mu_);
        clients_.erase(std::remove_if(clients_.begin(), clients_.end(),
                                      [c](const std::weak_ptr<ClientSession>& w) {
                                          auto s = w.lock();
                                          return !s || s.get() == c;
                                      }),
                       clients_.end());
        // A sweep stops when the state's last client leaves (SPEC.md 14.5).
        if (clients_.empty() && sweeping_) {
            sweeping_ = false;
            stopped = true;
        }
    }
    if (stopped) hub_.log("state " + name_ + ": sweep stopped, no clients", true);
    cv_.notify_all();
}

void StateClock::set_position_locked(double t) {
    time_ = t;
    moved_at_ = std::chrono::steady_clock::now();
    ++generation_;
}

double StateClock::sweep_position(uint32_t i) const {
    if (i >= intervals_) return t1_;
    return t0_ + (t1_ - t0_) * double(i) / double(intervals_);
}

// Whatever is calling (the ticker, another client's connection) must not wait
// on a client's socket, so each client's own sender thread does the sending.
void StateClock::broadcast_time_state() {
    std::vector<std::shared_ptr<ClientSession>> cl;
    {
        std::lock_guard<std::mutex> lk(mu_);
        for (auto& w : clients_)
            if (auto c = w.lock()) cl.push_back(c);
    }
    for (auto& c : cl) {
        // A stalled client's socket may be full; it gets the time when it acks.
        bool stalled;
        {
            std::lock_guard<std::mutex> lk(c->mu_);
            stalled = c->stalled_locked();
        }
        if (stalled) c->notify();
        else c->post_time_state();
    }
    cv_.notify_all();
}

void StateClock::move_to(double t) {
    if (std::isnan(t)) return;
    {
        std::lock_guard<std::mutex> lk(mu_);
        sweeping_ = false;
        set_position_locked(t);
    }
    broadcast_time_state();
}

void StateClock::sweep(double t0, double t1, uint32_t intervals, double per_second, uint8_t mode) {
    if (std::isnan(t0) || std::isnan(t1)) return;
    if (intervals == 0 || t0 == t1) return move_to(t0);
    {
        std::lock_guard<std::mutex> lk(mu_);
        t0_ = t0;
        t1_ = t1;
        intervals_ = intervals;
        per_second_ = per_second > 0 ? per_second : 0;
        mode_ = mode <= kSweepBounce ? mode : kSweepStop;
        index_ = 0;
        dir_ = 1;
        sweeping_ = true;
        set_position_locked(t0);
    }
    broadcast_time_state();
}

void StateClock::set_time_if_unset(double t) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (!std::isnan(time_) || std::isnan(t)) return;
        set_position_locked(t);
    }
    broadcast_time_state();
}

void StateClock::data_changed() {
    ++generation_;
    std::vector<std::shared_ptr<ClientSession>> cl;
    {
        std::lock_guard<std::mutex> lk(mu_);
        for (auto& w : clients_)
            if (auto c = w.lock()) cl.push_back(c);
    }
    for (auto& c : cl) c->notify();
    cv_.notify_all();
}

bool StateClock::follow(double t, bool sweeping) {
    bool moved = false, changed = false;
    {
        std::lock_guard<std::mutex> lk(mu_);
        following_ = true;
        if (sweeping_ != sweeping) {
            sweeping_ = sweeping;
            changed = true;
        }
        if (!std::isnan(t) && !(t == time_)) {
            set_position_locked(t);
            moved = true;
        }
    }
    if (moved || changed) broadcast_time_state();
    return moved;
}

void StateClock::unfollow() {
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (!following_) return;
        following_ = false;
        sweeping_ = false;
    }
    broadcast_time_state();
}

void StateClock::wait_ready(const std::atomic<bool>& stop) {
    std::unique_lock<std::mutex> lk(mu_);
    for (;;) {
        bool any;
        if (stop || stopping_ || every_client_ready_locked(any)) return;
        // Timed, since a client becoming stalled wakes nobody.
        cv_.wait_for(lk, std::chrono::milliseconds(100));
    }
}

// Every client of the state that counts (ClientSession::paces_locked) has
// acknowledged the current position. `any`: whether any counted.
bool StateClock::every_client_ready_locked(bool& any) {
    any = false;
    uint64_t gen = generation_;
    for (auto& w : clients_) {
        auto c = w.lock();
        if (!c) continue;
        std::lock_guard<std::mutex> lk(c->mu_);
        if (!c->paces_locked()) continue;
        any = true;
        if (c->acked_generation_ < gen) return false;
    }
    return true;
}

void StateClock::ticker_loop() {
    using clock = std::chrono::steady_clock;
    std::unique_lock<std::mutex> lk(mu_);
    while (!stopping_) {
        if (!sweeping_ || following_) {
            cv_.wait(lk);
            continue;
        }
        uint64_t gen_at_start = generation_;
        auto restarted = [&] { return stopping_ || !sweeping_ || generation_ != gen_at_start; };
        if (per_second_ > 0) {
            auto until = moved_at_ + std::chrono::duration_cast<clock::duration>(
                                         std::chrono::duration<double>(1.0 / per_second_));
            if (cv_.wait_until(lk, until, restarted)) continue;
        }
        // Every client ready. Timed, since a client becoming stalled wakes nobody.
        bool any = false;
        bool ready = cv_.wait_for(lk, std::chrono::milliseconds(250), [&] {
            return restarted() || every_client_ready_locked(any);
        });
        if (!ready || restarted()) continue;
        if (!any && per_second_ == 0) {
            // Nobody to pace by: don't spin.
            if (cv_.wait_for(lk, std::chrono::milliseconds(250), restarted)) continue;
        }
        switch (mode_) {
        case kSweepLoop: index_ = index_ >= intervals_ ? 0 : index_ + 1; break;
        case kSweepBounce:
            if (dir_ > 0 && index_ >= intervals_) dir_ = -1;
            else if (dir_ < 0 && index_ == 0) dir_ = 1;
            index_ = uint32_t(int64_t(index_) + dir_);
            break;
        default:
            if (index_ < intervals_) ++index_;
            break;
        }
        set_position_locked(sweep_position(index_));
        if (mode_ == kSweepStop && index_ >= intervals_) sweeping_ = false;   // stop on the last interval
        lk.unlock();
        broadcast_time_state();
        lk.lock();
    }
}

// ================================================================ SourceSession

SourceSession::SourceSession(Hub& hub, std::shared_ptr<Sink> sink, std::shared_ptr<ProjectStore> store,
                             std::string peer)
    : hub_(hub), sink_(std::move(sink)), store_(std::move(store)), peer_(std::move(peer)) {}

SourceSession::~SourceSession() {
    store_->abort_batch();
    store_->unlock_writer();
    hub_.log("source " + peer_ + " disconnected from " + store_->name());
}

void SourceSession::on_frame(Frame& f) {
    Reader r(f.payload);
    auto error = [&](const std::string& msg) {
        send_error(*sink_, kRejectBadRequest, msg);
        hub_.log("source " + peer_ + ": " + msg);
    };
    try {
        switch (f.type) {
        case kSrcBatchBegin: {
            seq_ = r.u64();
            double t = r.f64();
            store_->begin_batch(t);
            in_batch_ = true;
            break;
        }
        case kSrcItem: {
            if (!in_batch_) return error("ITEM outside a batch");
            ItemBody b = decode_src_item(f.payload);
            store_->stage_item(b.key, b.meta, b.data.data(), b.data.size());
            break;
        }
        case kSrcRemove: {
            if (!in_batch_) return error("REMOVE outside a batch");
            store_->stage_remove(r.str());
            break;
        }
        case kSrcBatchEnd: {
            uint64_t seq = r.u64();
            double before = store_->empty() ? kNoTime : store_->max_time();
            size_t n = store_->commit_batch();
            in_batch_ = false;
            Writer w;
            w.u64(seq);
            w.u16(0);
            sink_->send(kBatchStored, 0, w.buf);
            hub_.log("source " + peer_ + ": batch " + std::to_string(seq) + " stored, " +
                         std::to_string(n) + " new version(s)",
                     true);
            if (n) hub_.data_committed(store_->name(), before, store_->max_time());
            break;
        }
        case kPing: sink_->send(kPong, 0, f.payload); break;
        case kPut:
        case kRemoveUntimed: handle_untimed(hub_, store_.get(), *sink_, f, peer_); break;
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

static std::string read_text(const fs::path& p) {
    std::ifstream in(p, std::ios::binary);
    if (!in) return "";
    std::stringstream ss;
    ss << in.rdbuf();
    return ss.str();
}

static void write_text_atomic(const fs::path& p, const std::string& s) {
    fs::create_directories(p.parent_path());
    fs::path tmp = p;
    tmp += ".tmp";
    {
        std::ofstream out(tmp, std::ios::binary | std::ios::trunc);
        if (!out) throw StoreError("cannot write " + tmp.string());
        out.write(s.data(), std::streamsize(s.size()));
        if (!out) throw StoreError("cannot write " + tmp.string());
    }
    fs::rename(tmp, p);
}

Hub::Hub(HubOptions opts) : opts_(std::move(opts)) {
    fs::create_directories(opts_.store_root);
    std::string cur = read_text(states_dir() / "current");
    while (!cur.empty() && (cur.back() == '\n' || cur.back() == '\r' || cur.back() == ' ')) cur.pop_back();
    std::error_code ec;
    if (valid_state_name(cur) && fs::exists(states_dir() / (cur + ".json"), ec)) current_ = cur;

    // This DM's id, kept in its store, so chains can refuse loops (SPEC.md 15.2a).
    fs::path idf = opts_.store_root / ".dm-id";
    if (!Hash128::from_hex(read_text(idf).substr(0, 32), id_)) {
        std::random_device rd;
        for (auto& b : id_.b) b = uint8_t(rd());
        try {
            write_text_atomic(idf, id_.hex());
        } catch (const std::exception&) {
        }
    }
    if (!opts_.upstream_host.empty() || opts_.upstream_discovery) {
        upstream_ = std::make_unique<Upstream>(*this, opts_.upstream_host, opts_.upstream_port,
                                               opts_.upstream_discovery, opts_.discovery_port);
        log("upstream " + upstream_->name() + "; this store is its cache");
        upstream_->reconcile();
    }
}

Hub::~Hub() { shutdown(); }

void Hub::shutdown() {
    if (upstream_) upstream_->stop();
    std::map<std::string, std::shared_ptr<StateClock>> cs;
    {
        std::lock_guard<std::mutex> lk(mu_);
        cs.swap(clocks_);
    }
    for (auto& kv : cs) kv.second->stop();
}

void Hub::log(const std::string& msg, bool verbose_only) {
    if (verbose_only && !opts_.verbose) return;
    std::time_t now = std::time(nullptr);
    char ts[32];
    std::strftime(ts, sizeof ts, "%H:%M:%S", std::localtime(&now));
    std::lock_guard<std::mutex> lk(log_mu_);
#ifdef __ANDROID__
    // An app's stderr goes nowhere on Android: adb logcat -s DataManager
    __android_log_print(ANDROID_LOG_INFO, "DataManager", "%s", msg.c_str());
#else
    std::cerr << "[dm " << ts << "] " << msg << std::endl;
#endif
}

// ---------------------------------------------------------------- data

std::shared_ptr<ProjectStore> Hub::store(const std::string& name, bool create) {
    std::lock_guard<std::mutex> lk(mu_);
    auto it = stores_.find(name);
    if (it != stores_.end()) return it->second;
    auto s = std::shared_ptr<ProjectStore>(ProjectStore::open(opts_.store_root, name, create));
    stores_[name] = s;
    return s;
}

std::shared_ptr<ProjectStore> Hub::visassets() {
    std::lock_guard<std::mutex> lk(mu_);
    if (!visassets_)
        visassets_ = std::shared_ptr<ProjectStore>(
            ProjectStore::open_untimed_dir(opts_.store_root / ".visassets", ".visassets"));
    return visassets_;
}

std::vector<std::string> Hub::projects() { return list_projects(opts_.store_root); }

bool Hub::split_address(const std::string& addr, std::string& project, std::string& key) {
    for (size_t pos = addr.find('/'); pos != std::string::npos; pos = addr.find('/', pos + 1)) {
        std::string p = addr.substr(0, pos), k = addr.substr(pos + 1);
        if (!valid_key(k)) continue;
        bool open;
        {
            std::lock_guard<std::mutex> lk(mu_);
            open = stores_.count(p) != 0;
        }
        if (open || is_project(opts_.store_root, p)) {
            project = p;
            key = k;
            return true;
        }
    }
    return false;
}

namespace {
struct Wanted {
    bool all = false;
    std::set<std::string> keys;
};
}  // namespace

// Groups wanted addresses by project. VisAssets are under the project "".
static std::map<std::string, Wanted> group_wanted(Hub& hub, const std::vector<std::string>& wanted) {
    std::map<std::string, Wanted> out;
    for (auto& w : wanted) {
        if (w == "VisAsset/*") {
            out[""].all = true;
        } else if (starts_with(w, "VisAsset/")) {
            out[""].keys.insert(w);
        } else if (w.size() > 2 && w.compare(w.size() - 2, 2, "/*") == 0) {
            std::string p = w.substr(0, w.size() - 2);
            if (valid_project_name(p)) out[p].all = true;
        } else {
            std::string p, k;
            if (hub.split_address(w, p, k)) out[p].keys.insert(k);
        }
    }
    return out;
}

std::vector<ServeItem> Hub::snapshot(const std::vector<std::string>& wanted, double t) {
    std::vector<ServeItem> out;
    for (auto& g : group_wanted(*this, wanted)) {
        const std::string& p = g.first;
        std::shared_ptr<ProjectStore> st;
        try {
            st = p.empty() ? visassets() : store(p, false);
        } catch (const std::exception&) {
            continue;   // no such project (yet)
        }
        for (auto& s : st->snapshot(t)) {
            if (!p.empty() && retired_key(s.key)) continue;
            if (!g.second.all && !g.second.keys.count(s.key)) continue;
            out.push_back({p.empty() ? s.key : p + "/" + s.key, st, s.key, s.entry});
        }
    }
    return out;
}

std::vector<double> Hub::times_of(const std::vector<std::string>& wanted) {
    std::set<double> all;
    for (auto& g : group_wanted(*this, wanted)) {
        if (g.first.empty()) continue;   // VisAssets are untimed
        std::shared_ptr<ProjectStore> st;
        try {
            st = store(g.first, false);
        } catch (const std::exception&) {
            continue;
        }
        if (g.second.all) {
            for (double t : st->times()) all.insert(t);
        } else {
            for (auto& k : g.second.keys)
                for (double t : st->item_times(k)) all.insert(t);
        }
    }
    return std::vector<double>(all.begin(), all.end());
}

std::vector<std::shared_ptr<ClientSession>> Hub::sessions() {
    std::lock_guard<std::mutex> lk(mu_);
    std::vector<std::shared_ptr<ClientSession>> out;
    sessions_.erase(std::remove_if(sessions_.begin(), sessions_.end(),
                                   [&](const std::weak_ptr<ClientSession>& w) {
                                       auto s = w.lock();
                                       if (s) out.push_back(s);
                                       return !s;
                                   }),
                    sessions_.end());
    return out;
}

void Hub::data_committed(const std::string& project, double before, double after) {
    std::vector<std::shared_ptr<StateClock>> cs;
    {
        std::lock_guard<std::mutex> lk(mu_);
        for (auto& kv : clocks_) cs.push_back(kv.second);
    }
    // A write at a state's current time reaches its clients with no command.
    for (auto& c : cs) c->data_changed();
    bool newer = std::isnan(before) || after > before;
    for (auto& s : sessions()) {
        if (!s->references_project(project)) continue;
        std::shared_ptr<StateClock> c;
        {
            std::lock_guard<std::mutex> lk(s->mu_);
            c = s->clock_;
        }
        if (c) c->set_time_if_unset(after);
        if (newer) s->post_notice(after);
    }
}

void Hub::untimed_changed() {
    std::vector<std::shared_ptr<StateClock>> cs;
    {
        std::lock_guard<std::mutex> lk(mu_);
        for (auto& kv : clocks_) cs.push_back(kv.second);
    }
    for (auto& c : cs) c->data_changed();
}

// ---------------------------------------------------------------- states

std::shared_ptr<StateClock> Hub::clock(const std::string& name) {
    std::lock_guard<std::mutex> lk(mu_);
    auto it = clocks_.find(name);
    if (it != clocks_.end()) return it->second;
    auto c = std::make_shared<StateClock>(*this, name);
    c->start();
    clocks_[name] = c;
    return c;
}

std::string Hub::current_state() {
    std::lock_guard<std::mutex> lk(states_mu_);
    return current_;
}

std::vector<std::string> Hub::states() {
    std::lock_guard<std::mutex> lk(states_mu_);
    std::vector<std::string> out;
    std::error_code ec;
    for (auto& e : fs::directory_iterator(states_dir(), ec)) {
        if (!e.is_regular_file() || e.path().extension() != ".json") continue;
        std::string n = e.path().stem().string();
        if (valid_state_name(n)) out.push_back(n);
    }
    std::sort(out.begin(), out.end());
    return out;
}

std::string Hub::state_json(const std::string& name) {
    if (!valid_state_name(name)) return "";
    std::lock_guard<std::mutex> lk(states_mu_);
    return read_text(states_dir() / (name + ".json"));
}

void Hub::write_state_file(const std::string& name, const std::string& text) {
    write_text_atomic(states_dir() / (name + ".json"), text);
}

bool Hub::save_state(const std::string& name, const std::string& text, std::string& err, double time_hint) {
    if (!valid_state_name(name)) {
        err = "invalid state name '" + name + "'";
        return false;
    }
    json j = json::parse(text, nullptr, false);
    if (j.is_discarded() || !j.is_object()) {
        err = "a state is a JSON object";
        return false;
    }
    try {
        std::lock_guard<std::mutex> lk(states_mu_);
        write_state_file(name, text);
        write_text_atomic(states_dir() / "current", name);
        current_ = name;
    } catch (const std::exception& e) {
        err = e.what();
        return false;
    }
    // A copy made with Save As starts at the time it was saved from.
    clock(name)->set_time_if_unset(time_hint);
    state_changed(name, true);
    return true;
}

bool Hub::set_current_state(const std::string& name, std::string& err) {
    try {
        std::lock_guard<std::mutex> lk(states_mu_);
        if (!valid_state_name(name) || !fs::exists(states_dir() / (name + ".json"))) {
            err = "no such state '" + name + "'";
            return false;
        }
        write_text_atomic(states_dir() / "current", name);
        current_ = name;
    } catch (const std::exception& e) {
        err = e.what();
        return false;
    }
    log("current state is " + name);
    state_changed(name, true);
    return true;
}

bool Hub::delete_state(const std::string& name, std::string& err) {
    {
        std::lock_guard<std::mutex> lk(states_mu_);
        if (!valid_state_name(name) || !fs::exists(states_dir() / (name + ".json"))) {
            err = "no such state '" + name + "'";
            return false;
        }
        if (name == current_) {
            err = "the current state cannot be deleted";
            return false;
        }
        std::error_code ec;
        fs::remove(states_dir() / (name + ".json"), ec);
        if (ec) {
            err = ec.message();
            return false;
        }
    }
    log("state " + name + " deleted");
    state_changed(name, false);
    return true;
}

void Hub::add_project_to_state(const std::string& name, const std::string& project) {
    bool made_current = false, changed = false;
    try {
        std::lock_guard<std::mutex> lk(states_mu_);
        fs::path p = states_dir() / (name + ".json");
        json j = json::parse(read_text(p), nullptr, false);
        if (j.is_discarded() || !j.is_object()) {
            j = json::object();
            changed = true;
        }
        if (!j.contains("data") || !j["data"].is_array()) {
            j["data"] = json::array();
            changed = true;
        }
        bool present = false;
        for (auto& d : j["data"])
            if (d.is_string() && starts_with(d.get<std::string>(), project + "/")) present = true;
        if (!present) {
            j["data"].push_back(project + "/*");
            changed = true;
        }
        if (changed) write_state_file(name, j.dump(2));
        if (current_.empty()) {
            write_text_atomic(states_dir() / "current", name);
            current_ = name;
            made_current = true;
        }
    } catch (const std::exception& e) {
        log("state " + name + ": cannot add " + project + ": " + e.what());
        return;
    }
    if (changed) log("state " + name + " now includes " + project + "/*");
    if (changed || made_current) state_changed(name, made_current);
}

void Hub::apply_upstream_state(const std::string& name, const std::string& text, bool current) {
    if (!valid_state_name(name) || text.empty()) return;
    bool content = false, made_current = false;
    try {
        std::lock_guard<std::mutex> lk(states_mu_);
        if (read_text(states_dir() / (name + ".json")) != text) {
            write_state_file(name, text);
            content = true;
        }
        if (current && name != current_) {
            write_text_atomic(states_dir() / "current", name);
            current_ = name;
            made_current = true;
        }
    } catch (const std::exception& e) {
        log("state " + name + " from upstream not stored: " + e.what());
        return;
    }
    if (made_current) log("current state is " + name + " (from upstream)");
    if (content || made_current) state_changed(name, made_current);
}

void Hub::cache_committed() { untimed_changed(); }

bool Hub::drop_cached_project(const std::string& name, std::string& err) {
    if (!valid_project_name(name)) {
        err = "not a project name";
        return false;
    }
    std::shared_ptr<ProjectStore> open;
    {
        std::lock_guard<std::mutex> lk(mu_);
        auto it = stores_.find(name);
        if (it != stores_.end()) {
            open = it->second;
            stores_.erase(it);
        }
    }
    if (open) open->unlock_writer();
    open.reset();
    std::error_code ec;
    fs::path dir = opts_.store_root / name;
    fs::remove_all(dir, ec);
    if (ec) {
        err = ec.message();
        return false;
    }
    // "Org/Project": remove "Org" too once it holds nothing else.
    for (fs::path p = dir.parent_path(); p != opts_.store_root && p.has_relative_path(); p = p.parent_path()) {
        if (!fs::is_directory(p, ec) || !fs::is_empty(p, ec)) break;
        fs::remove(p, ec);
    }
    log("cached project " + name + " removed: the upstream no longer has it");
    return true;
}

void Hub::drop_cached_state(const std::string& name) {
    bool was_current = false;
    {
        std::lock_guard<std::mutex> lk(states_mu_);
        if (!valid_state_name(name)) return;
        std::error_code ec;
        fs::remove(states_dir() / (name + ".json"), ec);
        if (name == current_) {
            fs::remove(states_dir() / "current", ec);
            current_.clear();
            was_current = true;
        }
    }
    log("cached state " + name + " removed: the upstream no longer has it");
    state_changed(name, was_current);
}

void Hub::post_notice_to_state(const std::string& name, double newest) {
    for (auto& s : sessions()) {
        std::shared_ptr<StateClock> c;
        {
            std::lock_guard<std::mutex> lk(s->mu_);
            c = s->clock_;
        }
        if (c && c->name() == name) s->post_notice(newest);
    }
}

void Hub::status_changed() {
    if (upstream_) {
        auto st = upstream_->status();
        log(st.state == kUpstreamOnline ? std::string("upstream online")
                                        : "upstream " + st.name + (st.state == kUpstreamOffline ? " offline" : " syncing"),
            true);
    }
    for (auto& s : sessions()) s->post_status();
}

std::vector<Hash128> Hub::ids_below() {
    std::vector<Hash128> out;
    for (auto& s : sessions())
        for (auto& i : s->hello_.dm_ids)
            if (std::find(out.begin(), out.end(), i) == out.end()) out.push_back(i);
    return out;
}

// Sessions on `name` get its new content; when the current state changed,
// sessions following the current state move to it.
void Hub::state_changed(const std::string& name, bool current_changed) {
    std::string cur = current_state();
    for (auto& s : sessions()) {
        bool follows;
        {
            std::lock_guard<std::mutex> lk(s->mu_);
            follows = s->requested_state_.empty();
        }
        if (follows && current_changed) {
            s->attach(clock(cur));
            s->post_state();
        } else if (s->effective_state() == name) {
            s->post_state();
        }
    }
}

// ---------------------------------------------------------------- serving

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

// WELCOME's last fields are the project (sources) or state (clients) attached
// to, then this DM's id and those above it (SPEC.md 15.7).
void Hub::send_welcome(Sink& sink, const std::string& name) {
    Writer w;
    w.u16(kProtocolMajor);
    w.u16(kProtocolMinor);
    w.u32(kCapZstd | kCapDataAccess);
    static std::atomic<uint64_t> next_session{1};
    w.u64(next_session++);
    w.str(name);
    std::vector<Hash128> ids{id_};
    if (upstream_)
        for (auto& i : upstream_->ids_above()) ids.push_back(i);
    w.u32(uint32_t(ids.size()));
    for (auto& i : ids) w.hash(i);
    sink.send(kWelcome, 0, w.buf);
}

std::shared_ptr<ClientSession> Hub::accept_client(std::shared_ptr<Sink> sink, const Hello& h,
                                                  const std::string& peer, Rejection& rej) {
    if (h.major != kProtocolMajor) {
        rej = {kRejectVersion, "protocol major version " + std::to_string(h.major) + " not supported (this DataManager speaks " +
                                   std::to_string(kProtocolMajor) + ")"};
        return nullptr;
    }
    if (!h.state.empty() && !valid_state_name(h.state)) {
        rej = {kRejectBadRequest, "invalid state name '" + h.state + "'"};
        return nullptr;
    }
    // A DM linking from below that is already above this one, or is this
    // one, would make a loop (SPEC.md 15.2a).
    if (!h.dm_ids.empty()) {
        auto above = upstream_ ? upstream_->ids_above() : std::vector<Hash128>();
        for (auto& i : h.dm_ids)
            if (i == id_ || std::find(above.begin(), above.end(), i) != above.end()) {
                rej = {kRejectBadRequest, "this DataManager is already above the one linking (a loop)"};
                return nullptr;
            }
    }
    std::string name = h.state.empty() ? current_state() : h.state;
    send_welcome(*sink, name);
    auto session = std::make_shared<ClientSession>(*this, sink, h, peer);
    {
        std::lock_guard<std::mutex> lk(mu_);
        sessions_.push_back(session);
    }
    session->post_state();
    if (upstream_) session->post_status();
    // With no state yet, clients share an unnamed clock (SPEC.md 14.3).
    session->attach(clock(name));
    log((h.role == kRoleControl ? "control " : "client ") + peer + " (" + h.peer_name + ") on state " +
        (name.empty() ? "<none yet>" : name) + (h.state.empty() ? " (current)" : ""));
    return session;
}

std::unique_ptr<SourceSession> Hub::accept_source(std::shared_ptr<Sink> sink, const Hello& h,
                                                  const std::string& peer, Rejection& rej) {
    if (h.major != kProtocolMajor) {
        rej = {kRejectVersion, "protocol major version " + std::to_string(h.major) + " not supported (this DataManager speaks " +
                                   std::to_string(kProtocolMajor) + ")"};
        return nullptr;
    }
    if (upstream_) {
        // Data never exists below the root without existing at the root (15.2a).
        rej = {kRejectBadRequest, "this DataManager caches " + upstream_->name() + "; send data there"};
        return nullptr;
    }
    if (!valid_project_name(h.project)) {
        rej = {kRejectBadRequest, "invalid project name '" + h.project + "'"};
        return nullptr;
    }
    if (!h.state.empty() && !valid_state_name(h.state)) {
        rej = {kRejectBadRequest, "invalid state name '" + h.state + "'"};
        return nullptr;
    }
    std::shared_ptr<ProjectStore> st;
    try {
        st = store(h.project, true);
        if (!st->try_lock_writer(h.peer_name + "@" + peer)) {
            rej = {kRejectLocked, "project " + h.project + " already has a writer"};
            return nullptr;
        }
    } catch (const std::exception& e) {
        rej = {kRejectBadRequest, e.what()};
        return nullptr;
    }
    log("source " + peer + " (" + h.peer_name + ") writing " + h.project +
        (h.state.empty() ? "" : ", state " + h.state));
    // Before WELCOME, so the state exists once the source is accepted.
    if (!h.state.empty()) add_project_to_state(h.state, h.project);
    send_welcome(*sink, h.project);
    return std::make_unique<SourceSession>(*this, sink, st, peer);
}

}  // namespace dm
