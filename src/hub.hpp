// The hub: the store's projects, the states being served with one clock each,
// connected clients with their per-client tracking, and live ingest from
// sources (SPEC.md 5 and 14). Used by the network server (server.cpp) and by
// in-process playback (client.cpp), which differ only in the Sink a client's
// frames go to.
#pragma once

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <functional>
#include <limits>
#include <list>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "store.hpp"
#include "upstream.hpp"
#include "wire.hpp"

namespace dm {

// Where a client's outgoing frames go. Must be safe to call from several
// threads; each call delivers one whole frame.
class Sink {
public:
    virtual ~Sink() = default;
    virtual void send(uint16_t type, uint16_t flags, const Bytes& payload) = 0;
    virtual void close() = 0;   // ask the transport to disconnect
};

struct HubOptions {
    fs::path store_root;
    size_t compress_threshold = 64 * 1024;  // bytes
    size_t compressed_cache_bytes = size_t(512) << 20;
    bool verbose = false;
    // An upstream DM (SPEC.md 15): its address, or discovery with no host.
    // With neither, this DM is a root.
    std::string upstream_host;
    uint16_t upstream_port = 9010;
    bool upstream_discovery = false;
    uint16_t discovery_port = 9011;
    // The largest VALUES reply (SPEC.md 17.3); larger requests are refused.
    size_t values_reply_cap = size_t(64) << 20;
};

class Hub;
class StateClock;

// One item in effect at some time, as served to a client.
struct ServeItem {
    std::string addr;                      // full address: "Org/Project/KeyData/x" or "VisAsset/<uuid>"
    std::shared_ptr<ProjectStore> store;
    std::string key;                       // key within that store
    Entry entry;
};

constexpr double kNoTime = std::numeric_limits<double>::quiet_NaN();

class ClientSession : public std::enable_shared_from_this<ClientSession> {
public:
    ClientSession(Hub& hub, std::shared_ptr<Sink> sink, const Hello& hello, std::string peer);
    ~ClientSession();
    void on_frame(Frame& f);
    void close();
    const std::string& peer() const { return peer_; }

private:
    friend class Hub;
    friend class StateClock;
    friend class Upstream;
    void attach(std::shared_ptr<StateClock> clock);
    void sender_loop();
    void send_batch();
    void notify();
    void post_time_state();
    void post_state();
    void post_notice(double newest);
    void post_status();
    // STATE_LIST: this DM's own list, or one relayed from the upstream.
    void send_state_list(const Bytes* from_upstream);
    void send_due_messages();
    std::string effective_state();                     // requested, or the DM's current
    bool references_project(const std::string& project);
    bool stalled_locked() const {   // mu_ held
        return outstanding_ != 0 && std::chrono::steady_clock::now() - last_progress_ > kStalledAfter;
    }
    // Counts towards "every client ready" (SPEC.md 14.5): a client receiving
    // batches that has acknowledged one and is not stalled.
    bool paces_locked() const {
        return hello_.role == kRoleClient && items_set_ && ever_acked_ && !stalled_locked();
    }
    void reply_status(uint64_t id, bool ok, const std::string& err);
    static constexpr std::chrono::seconds kStalledAfter{2};

    Hub& hub_;
    std::shared_ptr<Sink> sink_;
    Hello hello_;
    std::string peer_;
    bool wants_compression_;

    std::mutex mu_;
    std::condition_variable cv_;
    std::string requested_state_;                // "" = follow the DM's current state
    std::shared_ptr<StateClock> clock_;
    std::vector<std::string> items_;             // addresses or "Org/Project/*" (SET_ITEMS)
    bool items_set_ = false;
    uint64_t items_gen_ = 0;
    std::map<std::string, Hash128> held_;        // what the client holds (after acks)
    std::map<std::string, Hash128> pending_;     // manifest of the unacknowledged batch
    std::set<std::string> unread_;               // its items this DM couldn't read, so didn't send
    uint64_t next_batch_id_ = 1;
    uint64_t outstanding_ = 0;                   // unacknowledged batch id, 0 if none
    const StateClock* sent_clock_ = nullptr;     // clock of the last batch sent
    uint64_t sent_generation_ = 0;               // its generation then
    uint64_t sent_items_gen_ = 0;
    uint64_t acked_generation_ = 0;
    bool ever_acked_ = false;
    // Last sign of life during a batch: sending progress or its ack. A client
    // with a batch out and none of this for kStalledAfter is stalled: asleep or
    // gone, and neither waited for nor sent TIME_STATE until it acks.
    std::chrono::steady_clock::time_point last_progress_{};
    double last_time_ = kNoTime;
    bool time_due_ = false;                      // TIME_STATE to send: the latest, when it goes
    bool state_due_ = false;                     // STATE to send
    bool notice_due_ = false;                    // DATA_NOTICE to send
    bool status_due_ = false;                    // UPSTREAM_STATUS to send
    double notice_time_ = 0;
    bool closing_ = false;
    std::thread sender_;
};

// The clock of one state (SPEC.md 14.5): its current time, moved only by
// client commands, and the sweep in progress, if any.
class StateClock : public std::enable_shared_from_this<StateClock> {
public:
    StateClock(Hub& hub, std::string name);
    ~StateClock();
    void start();
    void stop();

    const std::string& name() const { return name_; }
    uint64_t generation() const { return generation_.load(); }
    double time();
    bool sweeping();
    void time_state(double& t, bool& sweeping);

    void add_client(const std::shared_ptr<ClientSession>& c);
    void remove_client(ClientSession* c);
    void on_client_ack() { cv_.notify_all(); }

    void move_to(double t);
    void sweep(double t0, double t1, uint32_t intervals, double per_second, uint8_t mode);
    void set_time_if_unset(double t);
    void data_changed();   // something served may differ at the current time

    // With an upstream (SPEC.md 15.2): the upstream's clock is this one's. Moves
    // to t (unless NaN) and shows the upstream's sweep; this clock's own ticker
    // stays idle until unfollow(). Returns whether the time moved.
    bool follow(double t, bool sweeping);
    void unfollow();   // the link is down: this clock runs itself again
    // Waits until every client that paces this state has shown the current
    // time (14.5), or `stop` is set.
    void wait_ready(const std::atomic<bool>& stop);

private:
    void set_position_locked(double t);
    void broadcast_time_state();
    void ticker_loop();
    bool every_client_ready_locked(bool& any);
    double sweep_position(uint32_t i) const;

    Hub& hub_;
    std::string name_;
    std::mutex mu_;
    std::condition_variable cv_;
    double time_ = kNoTime;
    bool sweeping_ = false;
    double t0_ = 0, t1_ = 0, per_second_ = 0;
    uint32_t intervals_ = 0, index_ = 0;
    uint8_t mode_ = kSweepStop;
    int dir_ = 1;
    bool following_ = false;
    std::chrono::steady_clock::time_point moved_at_{};
    std::atomic<uint64_t> generation_{1};   // read without mu_ by client sender threads
    std::vector<std::weak_ptr<ClientSession>> clients_;
    bool stopping_ = false;
    std::thread ticker_;
};

// A connected source writing one project (SPEC.md 5.2).
class SourceSession {
public:
    SourceSession(Hub& hub, std::shared_ptr<Sink> sink, std::shared_ptr<ProjectStore> store,
                  std::string peer);
    ~SourceSession();
    void on_frame(Frame& f);

private:
    Hub& hub_;
    std::shared_ptr<Sink> sink_;
    std::shared_ptr<ProjectStore> store_;
    std::string peer_;
    bool in_batch_ = false;
    uint64_t seq_ = 0;
};

class Hub {
public:
    explicit Hub(HubOptions opts);
    ~Hub();
    const HubOptions& options() const { return opts_; }

    struct Rejection {
        uint16_t code;
        std::string reason;
    };
    // Validate a HELLO and attach the connection, sending WELCOME on success.
    std::shared_ptr<ClientSession> accept_client(std::shared_ptr<Sink> sink, const Hello& h,
                                                 const std::string& peer, Rejection& rej);
    std::unique_ptr<SourceSession> accept_source(std::shared_ptr<Sink> sink, const Hello& h,
                                                 const std::string& peer, Rejection& rej);

    // ---- data
    std::shared_ptr<ProjectStore> store(const std::string& project, bool create);
    std::shared_ptr<ProjectStore> visassets();
    std::vector<std::string> projects();
    // Splits "Org/Project/Type/Name" at the project. False if no project matches.
    bool split_address(const std::string& addr, std::string& project, std::string& key);
    // The items in effect at t among `wanted` (SPEC.md 14.4).
    std::vector<ServeItem> snapshot(const std::vector<std::string>& wanted, double t);
    // Union of the entry times of `wanted`, sorted.
    std::vector<double> times_of(const std::vector<std::string>& wanted);
    void data_committed(const std::string& project, double newest_before, double newest_after);
    void untimed_changed();

    // ---- states (SPEC.md 14.3)
    std::string current_state();
    std::vector<std::string> states();
    std::string state_json(const std::string& name);   // "" if there is no such state
    bool save_state(const std::string& name, const std::string& json, std::string& err,
                    double time_hint = kNoTime);
    bool set_current_state(const std::string& name, std::string& err);
    bool delete_state(const std::string& name, std::string& err);
    // A STATE from the upstream (SPEC.md 15.2): stores it, and from the default
    // link, makes it the current state.
    void apply_upstream_state(const std::string& name, const std::string& json, bool current);
    // DMLink: creates the state if needed and adds "<project>/*" to its data.
    void add_project_to_state(const std::string& name, const std::string& project);
    std::shared_ptr<StateClock> clock(const std::string& name);   // "": clients with no state yet

    // ---- data access (SPEC.md 17): GET_INFO and GET_VALUES payloads to
    // INFO and VALUES payloads. Throw ProtocolError on a malformed request.
    Bytes answer_info(const Bytes& request);
    Bytes answer_values(const Bytes& request);

    // Compressed ITEM payloads, keyed by address + hash (SPEC.md 5.0.1).
    std::shared_ptr<const Bytes> compressed_item(const std::string& key, const Hash128& h,
                                                 const std::function<Bytes()>& make);

    // ---- upstream (SPEC.md 15)
    const Hash128& id() const { return id_; }
    std::vector<Hash128> ids_below();   // DMs linked to this one, and below them
    Upstream* upstream() { return upstream_.get(); }
    void cache_committed();             // the link stored a batch
    // A cached project or state its root no longer has (SPEC.md 15.2b): the
    // project's directory is removed; the state's file too, and "current" if
    // it named it.
    bool drop_cached_project(const std::string& name, std::string& err);
    void drop_cached_state(const std::string& name);
    void post_notice_to_state(const std::string& name, double newest);
    void status_changed();              // UPSTREAM_STATUS to every client
    std::vector<std::shared_ptr<ClientSession>> sessions();

    void log(const std::string& msg, bool verbose_only = false);
    void shutdown();

private:
    friend class ClientSession;
    void send_welcome(Sink& sink, const std::string& name);
    void state_changed(const std::string& name, bool current_changed);
    void write_state_file(const std::string& name, const std::string& json);
    // The version of an address at t, checked against `h` (all zero: any).
    // Returns a DataStatus; sets store, key and entry when kDataOk.
    int resolve(const std::string& addr, double t, const Hash128& h,
                std::shared_ptr<ProjectStore>& store, std::string& key, Entry& e);
    fs::path states_dir() const { return opts_.store_root / ".states"; }

    HubOptions opts_;
    std::mutex mu_;
    std::map<std::string, std::shared_ptr<ProjectStore>> stores_;
    std::shared_ptr<ProjectStore> visassets_;
    std::map<std::string, std::shared_ptr<StateClock>> clocks_;
    std::vector<std::weak_ptr<ClientSession>> sessions_;
    std::mutex states_mu_;   // guards the .states directory
    std::string current_;

    std::mutex cache_mu_;
    using CacheKey = std::pair<std::string, Hash128>;
    std::list<CacheKey> lru_;
    std::map<CacheKey, std::pair<std::shared_ptr<const Bytes>, std::list<CacheKey>::iterator>> cache_;
    size_t cache_bytes_ = 0;

    std::mutex log_mu_;
    Hash128 id_;
    std::unique_ptr<Upstream> upstream_;   // last, so it stops first
};

}  // namespace dm
