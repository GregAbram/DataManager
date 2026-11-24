// A DM's upstream (SPEC.md 15): links to another DM that holds the
// authoritative data, with what arrives written through to this DM's store,
// which is its cache. Owned by the Hub when HubOptions names an upstream.
#pragma once

#include <atomic>
#include <condition_variable>
#include <deque>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <thread>
#include <vector>

#include "net.hpp"
#include "store.hpp"
#include "wire.hpp"

namespace dm {

class Hub;
class ClientSession;
class Upstream;

// What a DM reports about its upstream (UPSTREAM_STATUS, 15.6).
struct UpstreamStatus {
    uint8_t state = kUpstreamOffline;
    std::string name;   // the DM that is offline: "host:port"
    double since = 0;   // offline: when it was last reached (Unix seconds, 0 never)
    bool operator==(const UpstreamStatus& o) const {
        return state == o.state && name == o.name && since == o.since;
    }
};

// One connection to the upstream, as a client following one state (15.2).
// The default link follows the upstream's current state.
class Link {
public:
    Link(Upstream& up, std::string requested);
    ~Link();
    void start();
    void request_stop();   // returns at once; the thread ends soon after
    void join();
    bool finished() const { return finished_; }

    const std::string& requested() const { return requested_; }
    bool is_default() const { return requested_.empty(); }
    bool up() const { return linked_; }
    std::string fed();   // the state this link feeds, from the upstream's STATE
    // The items to ask for: the union of what this DM's clients of the state want.
    void set_items(const std::vector<std::string>& items);
    bool send(uint16_t type, const Bytes& payload);
    UpstreamStatus reported();   // the upstream's own status, as it reported it

private:
    void run();
    void connected(std::shared_ptr<Socket> s);
    void handle(Frame& f);
    void on_batch_begin(Reader& r);
    void on_item(Frame& f);
    void on_batch_end(Reader& r);
    void abort_batch();
    ProjectStore* batch_store(const std::string& project);

    Upstream& up_;
    std::string requested_;
    std::atomic<bool> stopping_{false}, linked_{false}, finished_{false};
    std::thread thread_;

    std::mutex mu_;
    std::condition_variable wake_;
    std::shared_ptr<Socket> sock_;
    std::mutex send_mu_;
    std::string fed_;
    std::vector<std::string> items_;   // wanted
    bool items_sent_ = false;
    bool sweeping_ = false;
    UpstreamStatus reported_{kUpstreamOnline, "", 0};

    // The batch being received (link thread only).
    bool in_batch_ = false;
    uint64_t batch_id_ = 0;
    double batch_t_ = 0;
    std::vector<std::string> batch_items_;
    std::vector<std::pair<std::string, Hash128>> manifest_;
    std::set<std::string> received_;
    std::map<std::string, std::shared_ptr<ProjectStore>> staging_;   // project → store in a batch
    std::unique_lock<std::mutex> write_lock_;
    std::vector<std::string> pending_projects_;   // a PROJECT_LIST that came mid-batch
    bool prune_pending_ = false;
};

class Upstream {
public:
    Upstream(Hub& hub, std::string host, uint16_t port, bool discovery, uint16_t discovery_port);
    ~Upstream();
    void stop();

    // Opens and closes links and sets their items to match this DM's clients.
    // Call after a client attaches, leaves, switches state or sets its items.
    void reconcile();

    // A time command (MOVE_TO, SWEEP) from a client of `state`: sent up if its
    // link is up. False if not, so the DM runs the clock itself (offline).
    bool forward_time(const std::string& state, uint16_t type, const Bytes& payload);
    // A request whose payload starts with a u64 request id (GET_TIME_RANGE,
    // SAVE_STATE, SET_CURRENT_STATE, DELETE_STATE, PUT, REMOVE_UNTIMED): sent up,
    // its reply relayed back with the client's id. False if offline.
    bool forward_request(const std::shared_ptr<ClientSession>& s, uint16_t type, const Bytes& payload);
    bool forward_list_states(const std::shared_ptr<ClientSession>& s);

    // Pruning (SPEC.md 15.2b): what this cache holds from its root, and the
    // root's complete lists of projects and states.
    void record_project(const std::string& project);   // write_mu_ held
    void record_state(const std::string& name);
    void prune_projects(const std::vector<std::string>& upstream_has);
    void prune_states(const std::vector<std::string>& upstream_has);

    bool online();
    UpstreamStatus status();
    std::string name() const;          // "host:port", or "discovery"
    std::vector<Hash128> ids_above();  // the upstream and those above it

private:
    friend class Link;
    std::shared_ptr<Link> default_link();
    std::shared_ptr<Link> link_for(const std::string& state);
    void link_state_changed();   // a link went up or down, or reported a new status
    void route_reply(uint16_t type, const Bytes& payload);
    void route_state_list(const Bytes& payload);
    void fail_pending(const std::string& reason);
    bool split(const std::string& addr, std::string& project, std::string& key);
    ProjectStore* writable(const std::string& project);   // write_mu_ held

    Hub& hub_;
    std::string host_;
    uint16_t port_;
    bool discovery_;
    uint16_t discovery_port_;
    std::atomic<bool> stopping_{false};

    std::mutex mu_;
    std::shared_ptr<Link> default_;
    std::map<std::string, std::shared_ptr<Link>> named_;
    std::vector<std::shared_ptr<Link>> retired_;
    std::vector<Hash128> above_;
    std::set<std::string> projects_;   // the upstream's projects, for splitting addresses
    double last_online_ = 0;
    UpstreamStatus last_status_;

    struct Pending {
        std::weak_ptr<ClientSession> session;
        uint64_t client_id;
        uint16_t type;
    };
    std::mutex pending_mu_;
    uint64_t next_id_ = 1;
    std::map<uint64_t, Pending> pending_;
    std::deque<std::weak_ptr<ClientSession>> list_waiters_;

    std::mutex write_mu_;   // one batch written at a time
    std::map<std::string, std::shared_ptr<ProjectStore>> writable_;

    // <store>/.dm-cache.json: project or state -> the id of the root it came
    // from. Only what is recorded here is ever pruned.
    std::string root_id();   // the upstream's id when it is the root, else ""
    void load_sources();     // sources_mu_ held
    void save_sources();     // sources_mu_ held
    std::mutex sources_mu_;
    bool sources_loaded_ = false;
    std::map<std::string, std::string> source_projects_, source_states_;
};

}  // namespace dm
