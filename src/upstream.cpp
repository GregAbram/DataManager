#include "upstream.hpp"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <limits>
#include <ctime>

#include <fstream>
#include <sstream>

#include "codec.hpp"
#include "hub.hpp"
#include "nlohmann/json.hpp"

namespace dm {

static double unix_now() { return double(std::time(nullptr)); }

static std::vector<std::string> read_strings(Reader& r) {
    uint32_t n = r.u32();
    std::vector<std::string> out;
    for (uint32_t i = 0; i < n; ++i) out.push_back(r.str());
    return out;
}

// ================================================================ Link

Link::Link(Upstream& up, std::string requested) : up_(up), requested_(std::move(requested)) {}

Link::~Link() {
    request_stop();
    join();
}

void Link::start() { thread_ = std::thread([this] { run(); }); }

void Link::request_stop() {
    stopping_ = true;
    std::lock_guard<std::mutex> lk(mu_);
    if (sock_) sock_->shutdown();
    wake_.notify_all();
}

void Link::join() {
    if (thread_.joinable() && thread_.get_id() != std::this_thread::get_id()) thread_.join();
}

std::string Link::fed() {
    std::lock_guard<std::mutex> lk(mu_);
    return fed_;
}

UpstreamStatus Link::reported() {
    std::lock_guard<std::mutex> lk(mu_);
    return reported_;
}

bool Link::send(uint16_t type, const Bytes& payload) {
    std::shared_ptr<Socket> s;
    {
        std::lock_guard<std::mutex> lk(mu_);
        s = linked_ ? sock_ : nullptr;
    }
    if (!s) return false;
    try {
        send_frame(*s, type, 0, payload, &send_mu_);
        return true;
    } catch (const std::exception&) {
        return false;
    }
}

static Bytes string_list(const std::vector<std::string>& v) {
    Writer w;
    w.u32(uint32_t(v.size()));
    for (auto& s : v) w.str(s);
    return w.buf;
}

void Link::set_items(const std::vector<std::string>& items) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (items == items_ && items_sent_) return;
        items_ = items;
        items_sent_ = false;
        if (!linked_) return;
        items_sent_ = true;
    }
    send(kSetItems, string_list(items));
}

void Link::run() {
    Hub& hub = up_.hub_;
    int backoff_ms = 500;
    std::string where = up_.name();
    while (!stopping_) {
        std::string host = up_.host_, reason;
        uint16_t port = up_.port_;
        bool loop = false;
        if (up_.discovery_) {
            auto found = listen_for_announcements(up_.discovery_port_, 2500);
            if (found.empty()) {
                reason = "no DataManager found by discovery";
            } else {
                host = found[0].address;
                port = found[0].port;
            }
        }
        if (!host.empty()) {
            where = host + ":" + std::to_string(port);
            try {
                auto s = std::make_shared<Socket>(Socket::connect_tcp(host, port, 3000));
                Hello h;
                h.role = kRoleClient;
                h.capabilities = kCapZstd;
                h.peer_name = "DataManager link";
                h.state = requested_;
                h.dm_ids.push_back(hub.id());
                for (auto& id : hub.ids_below()) h.dm_ids.push_back(id);
                send_frame(*s, kHello, 0, encode_hello(h));
                {
                    std::lock_guard<std::mutex> lk(mu_);
                    sock_ = s;
                }
                if (stopping_) s->shutdown();
                Frame f;
                bool first = true;
                while (recv_frame(*s, f)) {
                    decode_payload(f);
                    if (first) {
                        first = false;
                        if (f.type == kReject) {
                            Reader r(f.payload);
                            r.u16();
                            reason = "refused: " + r.str();
                            break;
                        }
                        if (f.type != kWelcome) {
                            reason = "expected WELCOME";
                            break;
                        }
                        // WELCOME: the DMs above, to refuse a loop (15.2a).
                        Reader r(f.payload);
                        r.u16(); r.u16(); r.u32(); r.u64(); r.str();
                        std::vector<Hash128> above;
                        if (r.remaining() >= 4) {
                            uint32_t n = r.u32();
                            for (uint32_t i = 0; i < n; ++i) above.push_back(r.hash());
                        }
                        if (std::find(above.begin(), above.end(), hub.id()) != above.end()) {
                            reason = "refused: " + where + " is below this DataManager (a loop)";
                            loop = true;
                            break;
                        }
                        if (is_default()) {
                            std::lock_guard<std::mutex> lk(up_.mu_);
                            up_.above_ = above;
                        }
                        backoff_ms = 500;
                        connected(s);
                        continue;
                    }
                    handle(f);
                }
                if (reason.empty()) reason = "connection closed";
            } catch (const std::exception& e) {
                reason = e.what();
            }
        }
        bool was_up = linked_.exchange(false);
        abort_batch();
        {
            std::lock_guard<std::mutex> lk(mu_);
            sock_.reset();
            items_sent_ = false;
        }
        if (was_up) {
            std::string f = fed();
            if (!f.empty() || is_default()) hub.clock(f.empty() ? hub.current_state() : f)->unfollow();
            if (is_default()) up_.fail_pending("lost the connection to upstream " + where);
            up_.link_state_changed();
        }
        if (stopping_) break;
        if (was_up || backoff_ms == 500)
            hub.log("upstream " + where + (requested_.empty() ? "" : " (state " + requested_ + ")") + ": " +
                    reason + "; " + (was_up ? "serving the cache" : "retrying"));
        std::unique_lock<std::mutex> lk(mu_);
        wake_.wait_for(lk, std::chrono::milliseconds(loop ? 30000 : backoff_ms), [&] { return stopping_.load(); });
        backoff_ms = std::min(backoff_ms * 2, 10000);
    }
    finished_ = true;
}

void Link::connected(std::shared_ptr<Socket> s) {
    std::vector<std::string> items;
    {
        std::lock_guard<std::mutex> lk(mu_);
        linked_ = true;
        items = items_;
        items_sent_ = true;
    }
    up_.hub_.log("upstream " + up_.name() + ": linked" +
                 (requested_.empty() ? " (current state)" : " for state " + requested_));
    // Always ask, even for nothing: batches then keep this DM's clock in step.
    send(kSetItems, string_list(items));
    // The root's complete lists, so the cache can drop what it no longer has (15.2b).
    if (is_default()) {
        send(kListProjects, {});
        send(kListStates, {});
    }
    up_.link_state_changed();
}

void Link::handle(Frame& f) {
    Hub& hub = up_.hub_;
    Reader r(f.payload);
    switch (f.type) {
    case kState: {
        std::string name = r.str(), text = r.str();
        bool changed;
        {
            std::lock_guard<std::mutex> lk(mu_);
            changed = name != fed_;
            fed_ = name;
        }
        hub.apply_upstream_state(name, text, is_default());
        if (!text.empty()) up_.record_state(name);
        if (changed) up_.reconcile();
        break;
    }
    case kTimeState: {
        double t = r.f64();
        bool sweeping = r.u8() != 0;
        {
            std::lock_guard<std::mutex> lk(mu_);
            sweeping_ = sweeping;
        }
        // The time itself moves with the batch for it, once its data is stored;
        // a state with no data to send has none.
        std::string name = fed();
        if (!name.empty()) hub.clock(name)->follow(kNoTime, sweeping);
        (void)t;
        break;
    }
    case kDataNotice: {
        std::string name = fed();
        if (!name.empty()) hub.post_notice_to_state(name, r.f64());
        break;
    }
    case kBatchBegin: on_batch_begin(r); break;
    case kManifest: {
        uint32_t n = r.u32();
        manifest_.clear();
        for (uint32_t i = 0; i < n; ++i) {
            std::string a = r.str();
            manifest_.emplace_back(a, r.hash());
        }
        break;
    }
    case kItem: on_item(f); break;
    case kBatchEnd: on_batch_end(r); break;
    case kPutStored:
    case kTimeRange: up_.route_reply(f.type, f.payload); break;
    case kStateList: up_.route_state_list(f.payload); break;
    case kProjectList: {
        auto list = read_strings(r);
        {
            std::lock_guard<std::mutex> lk(up_.mu_);
            up_.projects_.insert(list.begin(), list.end());
        }
        if (in_batch_) {
            pending_projects_ = list;
            prune_pending_ = true;
        } else {
            up_.prune_projects(list);
        }
        break;
    }
    case kUpstreamStatus: {
        UpstreamStatus s;
        s.state = r.u8();
        s.name = r.str();
        s.since = r.f64();
        {
            std::lock_guard<std::mutex> lk(mu_);
            reported_ = s;
        }
        up_.link_state_changed();
        break;
    }
    case kError: {
        r.u16();
        hub.log("upstream " + up_.name() + ": " + r.str());
        break;
    }
    default: break;
    }
}

void Link::on_batch_begin(Reader& r) {
    abort_batch();
    batch_id_ = r.u64();
    batch_t_ = r.f64();
    manifest_.clear();
    received_.clear();
    {
        std::lock_guard<std::mutex> lk(mu_);
        batch_items_ = items_;
    }
    write_lock_ = std::unique_lock<std::mutex>(up_.write_mu_);
    in_batch_ = true;
}

ProjectStore* Link::batch_store(const std::string& project) {
    auto it = staging_.find(project);
    if (it != staging_.end()) return it->second.get();
    ProjectStore* st = up_.writable(project);
    if (!std::isnan(batch_t_)) st->begin_batch(batch_t_);
    staging_[project] = up_.writable_[project];
    return st;
}

// What arrives is stored as a source write would store it (15.4), so the cache
// is an ordinary store. Until the upstream sends an index (15.3, a later step),
// each item is recorded at the time of the batch that brought it.
void Link::on_item(Frame& f) {
    if (!in_batch_) return;
    ItemBody b = decode_client_item(f.payload);
    received_.insert(b.key);
    std::string project, key;
    std::string err;
    bool changed = false;
    try {
        if (b.key.rfind("VisAsset/", 0) == 0) {
            up_.hub_.visassets()->put_untimed(b.key, b.meta, b.data.data(), b.data.size(), &changed, &err);
        } else if (!up_.split(b.key, project, key)) {
            err = "cannot tell the project of " + b.key;
        } else if (std::isnan(batch_t_)) {
            // A state with no time yet is sent only untimed items (5.8).
            batch_store(project)->put_untimed(key, b.meta, b.data.data(), b.data.size(), &changed, &err);
        } else {
            batch_store(project)->stage_item(key, b.meta, b.data.data(), b.data.size());
        }
    } catch (const std::exception& e) {
        err = e.what();
    }
    if (!err.empty()) {
        received_.erase(b.key);   // reported as dropped, so it is sent again
        up_.hub_.log("upstream item " + b.key + " not cached: " + err);
    }
}

void Link::on_batch_end(Reader& r) {
    Hub& hub = up_.hub_;
    uint64_t id = r.u64();
    if (!in_batch_ || id != batch_id_) return;
    std::vector<std::string> dropped;
    double t = batch_t_;
    bool timed = !std::isnan(t);
    std::set<std::string> in_manifest;
    // Items the upstream knows this DM holds aren't sent; record the version in
    // effect at t from the copy already here.
    for (auto& [addr, h] : manifest_) {
        in_manifest.insert(addr);
        if (received_.count(addr) || addr.rfind("VisAsset/", 0) == 0) continue;
        std::string project, key;
        if (!up_.split(addr, project, key)) {
            dropped.push_back(addr);
            continue;
        }
        try {
            auto st = hub.store(project, false);
            Entry e;
            if (!st->find_entry(key, h, e)) {
                dropped.push_back(addr);
                continue;
            }
            if (timed) {
                auto snap = st->snapshot(t);
                bool same = false;
                for (auto& s : snap)
                    if (s.key == key) same = s.entry.hash == h;
                if (same) continue;
            }
            std::string meta;
            Bytes data;
            st->read_item(key, e, meta, data);
            bool changed;
            std::string err;
            if (timed) batch_store(project)->stage_item(key, meta, data.data(), data.size());
            else batch_store(project)->put_untimed(key, meta, data.data(), data.size(), &changed, &err);
        } catch (const std::exception&) {
            dropped.push_back(addr);
        }
    }
    // Items here that the upstream no longer has: at t, and untimed ones, which
    // every batch lists (SPEC.md 5.8). A batch with no time means the upstream
    // has no timed data for these items at all, so timed copies here (a link
    // records what arrives at the time of its batch) are stale too: each is
    // rewritten untimed, which drops its timeline (5.8), then removed.
    for (auto& s : hub.snapshot(batch_items_, timed ? t : std::numeric_limits<double>::infinity())) {
        if (in_manifest.count(s.addr) || s.addr.rfind("VisAsset/", 0) == 0) continue;
        try {
            ProjectStore* st = batch_store(s.store->name());
            bool changed = false;
            std::string err;
            if (!timed && !st->item_times(s.key).empty() &&
                !st->put_untimed(s.key, "{}", nullptr, 0, &changed, &err))
                hub.log("upstream: cannot drop the timeline of " + s.addr + " from the cache: " + err);
            if (!st->remove_untimed(s.key, &changed, &err))
                hub.log("upstream: cannot remove " + s.addr + " from the cache: " + err);
            if (timed) st->stage_remove(s.key);
        } catch (const std::exception& e) {
            hub.log("upstream: cannot remove " + s.addr + " from the cache: " + e.what());
        }
    }
    size_t n = 0;
    for (auto& kv : staging_) {
        try {
            if (timed) n += kv.second->commit_batch();
        } catch (const std::exception& e) {
            hub.log("upstream: cannot store a batch for " + kv.first + ": " + e.what());
            kv.second->abort_batch();
        }
    }
    staging_.clear();
    in_batch_ = false;
    write_lock_ = std::unique_lock<std::mutex>();
    if (prune_pending_) {
        prune_pending_ = false;
        up_.prune_projects(pending_projects_);
    }

    // The state's clock moves to the batch's time now that its data is here.
    std::string name = fed();
    bool sweeping;
    {
        std::lock_guard<std::mutex> lk(mu_);
        sweeping = sweeping_;
    }
    if (!name.empty()) {
        auto c = hub.clock(name);
        bool moved = c->follow(timed ? t : kNoTime, sweeping);
        if (!moved) hub.cache_committed();
        // Every client ready (14.5) holds across the chain: acknowledge once
        // this DM's own clients have shown it.
        c->wait_ready(stopping_);
    } else {
        hub.cache_committed();
    }
    Writer w;
    w.u64(id);
    w.u32(uint32_t(dropped.size()));
    for (auto& d : dropped) w.str(d);
    send(kBatchAck, w.buf);
    if (!dropped.empty()) hub.log("upstream: " + std::to_string(dropped.size()) + " item(s) asked for again");
    (void)n;
}

void Link::abort_batch() {
    for (auto& kv : staging_) kv.second->abort_batch();
    staging_.clear();
    in_batch_ = false;
    if (write_lock_.owns_lock()) write_lock_.unlock();
    write_lock_ = std::unique_lock<std::mutex>();
}

// ================================================================ Upstream

Upstream::Upstream(Hub& hub, std::string host, uint16_t port, bool discovery, uint16_t discovery_port)
    : hub_(hub), host_(std::move(host)), port_(port), discovery_(discovery && host_.empty()),
      discovery_port_(discovery_port) {
    last_status_.name = name();
}

Upstream::~Upstream() { stop(); }

std::string Upstream::name() const {
    return discovery_ ? std::string("discovery") : host_ + ":" + std::to_string(port_);
}

void Upstream::stop() {
    if (stopping_.exchange(true)) return;
    std::vector<std::shared_ptr<Link>> all;
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (default_) all.push_back(default_);
        for (auto& kv : named_) all.push_back(kv.second);
        for (auto& l : retired_) all.push_back(l);
        default_.reset();
        named_.clear();
        retired_.clear();
    }
    for (auto& l : all) l->request_stop();
    for (auto& l : all) l->join();
}

std::shared_ptr<Link> Upstream::default_link() {
    std::lock_guard<std::mutex> lk(mu_);
    return default_;
}

// Clients of the upstream's current state are fed by the default link; those
// of any other state by a link of their own.
std::shared_ptr<Link> Upstream::link_for(const std::string& state) {
    std::string cur = hub_.current_state();
    std::lock_guard<std::mutex> lk(mu_);
    if (state.empty() || state == cur) return default_;
    auto it = named_.find(state);
    return it == named_.end() ? nullptr : it->second;
}

void Upstream::reconcile() {
    if (stopping_) return;
    std::string cur = hub_.current_state();
    std::map<std::string, std::set<std::string>> wanted;   // state → items
    for (auto& s : hub_.sessions()) {
        std::lock_guard<std::mutex> lk(s->mu_);
        if (s->closing_ || !s->clock_) continue;
        auto& w = wanted[s->clock_->name()];
        if (s->items_set_) w.insert(s->items_.begin(), s->items_.end());
    }
    std::vector<std::pair<std::shared_ptr<Link>, std::vector<std::string>>> items;
    std::vector<std::shared_ptr<Link>> started, stopped;
    {
        std::lock_guard<std::mutex> lk(mu_);
        // Links whose threads have ended are joined here, from outside them.
        retired_.erase(std::remove_if(retired_.begin(), retired_.end(),
                                      [](const std::shared_ptr<Link>& l) {
                                          if (!l->finished()) return false;
                                          l->join();
                                          return true;
                                      }),
                       retired_.end());
        if (!default_) {
            default_ = std::make_shared<Link>(*this, "");
            started.push_back(default_);
        }
        for (auto it = named_.begin(); it != named_.end();) {
            if (it->first == cur || !wanted.count(it->first)) {
                stopped.push_back(it->second);
                retired_.push_back(it->second);
                it = named_.erase(it);
            } else {
                ++it;
            }
        }
        for (auto& kv : wanted) {
            if (kv.first.empty() || kv.first == cur || named_.count(kv.first)) continue;
            auto l = std::make_shared<Link>(*this, kv.first);
            named_[kv.first] = l;
            started.push_back(l);
        }
        auto list = [&](const std::string& st) {
            auto it = wanted.find(st);
            return it == wanted.end() ? std::vector<std::string>()
                                      : std::vector<std::string>(it->second.begin(), it->second.end());
        };
        items.emplace_back(default_, list(cur));
        for (auto& kv : named_) items.emplace_back(kv.second, list(kv.first));
    }
    for (auto& l : stopped) l->request_stop();
    for (auto& [l, it] : items) l->set_items(it);
    for (auto& l : started) l->start();
}

bool Upstream::forward_time(const std::string& state, uint16_t type, const Bytes& payload) {
    auto l = link_for(state);
    return l && l->up() && l->send(type, payload);
}

bool Upstream::forward_request(const std::shared_ptr<ClientSession>& s, uint16_t type, const Bytes& payload) {
    auto l = default_link();
    if (!l || !l->up() || payload.size() < 8) return false;
    uint64_t client_id;
    std::memcpy(&client_id, payload.data(), 8);
    uint64_t id;
    {
        std::lock_guard<std::mutex> lk(pending_mu_);
        id = next_id_++;
        pending_[id] = {s, client_id, uint16_t(type == kGetTimeRange ? kTimeRange : kPutStored)};
    }
    Bytes p = payload;
    std::memcpy(p.data(), &id, 8);
    if (l->send(type, p)) return true;
    std::lock_guard<std::mutex> lk(pending_mu_);
    pending_.erase(id);
    return false;
}

void Upstream::route_reply(uint16_t type, const Bytes& payload) {
    if (payload.size() < 8) return;
    uint64_t id;
    std::memcpy(&id, payload.data(), 8);
    Pending p;
    {
        std::lock_guard<std::mutex> lk(pending_mu_);
        auto it = pending_.find(id);
        if (it == pending_.end()) return;
        p = it->second;
        pending_.erase(it);
    }
    auto s = p.session.lock();
    if (!s) return;
    Bytes out = payload;
    std::memcpy(out.data(), &p.client_id, 8);
    try {
        s->sink_->send(type, 0, out);
    } catch (const std::exception&) {
    }
}

void Upstream::fail_pending(const std::string& reason) {
    std::map<uint64_t, Pending> pending;
    std::deque<std::weak_ptr<ClientSession>> waiters;
    {
        std::lock_guard<std::mutex> lk(pending_mu_);
        pending.swap(pending_);
        waiters.swap(list_waiters_);
    }
    for (auto& kv : pending) {
        auto s = kv.second.session.lock();
        if (!s) continue;
        if (kv.second.type == kPutStored) s->reply_status(kv.second.client_id, false, reason);
    }
    // Lists asked for while the link was up are answered from here.
    for (auto& w : waiters)
        if (auto s = w.lock()) s->send_state_list(nullptr);
}

bool Upstream::forward_list_states(const std::shared_ptr<ClientSession>& s) {
    auto l = default_link();
    if (!l || !l->up()) return false;
    {
        std::lock_guard<std::mutex> lk(pending_mu_);
        list_waiters_.push_back(s);
    }
    if (l->send(kListStates, {})) return true;
    std::lock_guard<std::mutex> lk(pending_mu_);
    list_waiters_.pop_back();
    return false;
}

void Upstream::route_state_list(const Bytes& payload) {
    try {
        Reader r(payload);
        r.str();   // current
        uint32_t n = r.u32();
        std::vector<std::string> names;
        for (uint32_t i = 0; i < n; ++i) names.push_back(r.str());
        prune_states(names);
    } catch (const std::exception&) {
    }
    std::shared_ptr<ClientSession> s;
    {
        std::lock_guard<std::mutex> lk(pending_mu_);
        while (!s && !list_waiters_.empty()) {
            s = list_waiters_.front().lock();
            list_waiters_.pop_front();
        }
    }
    if (s) s->send_state_list(&payload);
}

bool Upstream::online() {
    auto l = default_link();
    return l && l->up();
}

UpstreamStatus Upstream::status() {
    auto l = default_link();
    std::lock_guard<std::mutex> lk(mu_);
    if (l && l->up()) {
        last_online_ = unix_now();
        UpstreamStatus above = l->reported();
        // The worst of this link and the chain above it (15.2a).
        if (above.state != kUpstreamOnline) return above;
        return {kUpstreamOnline, "", 0};
    }
    return {kUpstreamOffline, name(), last_online_};
}

void Upstream::link_state_changed() {
    UpstreamStatus s = status();
    {
        std::lock_guard<std::mutex> lk(mu_);
        if (s == last_status_) return;
        last_status_ = s;
    }
    hub_.status_changed();
}

std::vector<Hash128> Upstream::ids_above() {
    std::lock_guard<std::mutex> lk(mu_);
    return above_;
}

// The project of an address: one this DM or the upstream has, the longest
// match first, else everything before a two-part key ("Type/Name").
bool Upstream::split(const std::string& addr, std::string& project, std::string& key) {
    {
        std::lock_guard<std::mutex> lk(mu_);
        size_t best = 0;
        for (auto& p : projects_)
            if (p.size() > best && addr.size() > p.size() + 1 && addr.compare(0, p.size(), p) == 0 &&
                addr[p.size()] == '/') {
                best = p.size();
                project = p;
            }
        if (best) {
            key = addr.substr(best + 1);
            return valid_key(key);
        }
    }
    if (hub_.split_address(addr, project, key)) return true;
    size_t b = addr.rfind('/');
    if (b == std::string::npos || b == 0) return false;
    size_t a = addr.rfind('/', b - 1);
    if (a == std::string::npos) return false;
    project = addr.substr(0, a);
    key = addr.substr(a + 1);
    return valid_project_name(project) && valid_key(key);
}

ProjectStore* Upstream::writable(const std::string& project) {
    auto it = writable_.find(project);
    if (it != writable_.end()) return it->second.get();
    auto st = hub_.store(project, true);
    if (!st->writer_locked() && !st->try_lock_writer("upstream cache"))
        throw StoreError("project " + project + " is locked by another writer");
    writable_[project] = st;
    record_project(project);
    return st.get();
}

// ---------------------------------------------------------------- pruning (15.2b)

std::string Upstream::root_id() {
    std::lock_guard<std::mutex> lk(mu_);
    // Only a root's lists are complete: a cache above this one lists only what
    // it holds, so a chain prunes nothing below its first link.
    return above_.size() == 1 ? above_[0].hex() : std::string();
}

void Upstream::load_sources() {
    if (sources_loaded_) return;
    sources_loaded_ = true;
    std::ifstream in(hub_.options().store_root / ".dm-cache.json");
    if (!in) return;
    std::stringstream ss;
    ss << in.rdbuf();
    auto j = nlohmann::json::parse(ss.str(), nullptr, false);
    if (j.is_discarded() || !j.is_object()) return;
    auto read = [&](const char* k, std::map<std::string, std::string>& m) {
        if (!j.contains(k) || !j[k].is_object()) return;
        for (auto& [name, v] : j[k].items())
            if (v.is_string()) m[name] = v.get<std::string>();
    };
    read("projects", source_projects_);
    read("states", source_states_);
}

void Upstream::save_sources() {
    nlohmann::json j = {{"comment", "what this cache holds, and the id of the root DataManager it came from"},
                        {"projects", source_projects_},
                        {"states", source_states_}};
    fs::path p = hub_.options().store_root / ".dm-cache.json", tmp = p;
    tmp += ".tmp";
    try {
        {
            std::ofstream out(tmp, std::ios::trunc);
            out << j.dump(2) << "\n";
        }
        fs::rename(tmp, p);
    } catch (const std::exception& e) {
        hub_.log(std::string("upstream: cannot write .dm-cache.json: ") + e.what());
    }
}

void Upstream::record_project(const std::string& project) {
    std::string root = root_id();
    if (root.empty()) return;
    std::lock_guard<std::mutex> lk(sources_mu_);
    load_sources();
    auto& v = source_projects_[project];
    if (v == root) return;
    v = root;
    save_sources();
}

void Upstream::record_state(const std::string& name) {
    std::string root = root_id();
    if (root.empty()) return;
    std::lock_guard<std::mutex> lk(sources_mu_);
    load_sources();
    auto& v = source_states_[name];
    if (v == root) return;
    v = root;
    save_sources();
}

void Upstream::prune_projects(const std::vector<std::string>& upstream_has) {
    std::string root = root_id();
    if (root.empty()) return;
    std::set<std::string> has(upstream_has.begin(), upstream_has.end());
    std::vector<std::string> gone;
    {
        std::lock_guard<std::mutex> lk(sources_mu_);
        load_sources();
        for (auto& [p, src] : source_projects_)
            if (src == root && !has.count(p)) gone.push_back(p);
    }
    if (gone.empty()) return;
    std::vector<std::string> dropped;
    {
        std::lock_guard<std::mutex> lk(write_mu_);
        for (auto& p : gone) {
            writable_.erase(p);
            std::string err;
            if (hub_.drop_cached_project(p, err)) dropped.push_back(p);
            else hub_.log("upstream: cannot remove cached project " + p + ": " + err);
        }
    }
    {
        std::lock_guard<std::mutex> lk(sources_mu_);
        for (auto& p : dropped) source_projects_.erase(p);
        save_sources();
    }
    {
        std::lock_guard<std::mutex> lk(mu_);
        for (auto& p : dropped) projects_.erase(p);
    }
    // Clients holding its items get a batch without them.
    if (!dropped.empty()) hub_.cache_committed();
}

void Upstream::prune_states(const std::vector<std::string>& upstream_has) {
    std::string root = root_id();
    if (root.empty()) return;
    std::set<std::string> has(upstream_has.begin(), upstream_has.end());
    std::vector<std::string> gone;
    {
        std::lock_guard<std::mutex> lk(sources_mu_);
        load_sources();
        for (auto& [name, src] : source_states_)
            if (src == root && !has.count(name)) gone.push_back(name);
        for (auto& name : gone) source_states_.erase(name);
        if (!gone.empty()) save_sources();
    }
    for (auto& name : gone) hub_.drop_cached_state(name);
    if (!gone.empty()) reconcile();
}

}  // namespace dm
