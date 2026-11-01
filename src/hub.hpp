// The hub: projects being served, their shared playback position, connected
// clients with their per-client tracking, and live ingest from sources.
// Used by the network server (server.cpp) and by in-process playback
// (client.cpp), which differ only in the Sink a client's frames go to.
#pragma once

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <functional>
#include <list>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <thread>
#include <unordered_map>

#include "store.hpp"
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
    double default_rate = 5.0;              // timesteps per second
    size_t compress_threshold = 64 * 1024;  // bytes
    size_t compressed_cache_bytes = size_t(512) << 20;
    bool verbose = false;
};

class Hub;
class ServedProject;

class ClientSession : public std::enable_shared_from_this<ClientSession> {
public:
    ClientSession(Hub& hub, std::shared_ptr<Sink> sink, const Hello& hello, std::string peer);
    ~ClientSession();
    // Handles one frame from the client (acks and playback control).
    void on_frame(Frame& f);
    void close();
    const std::string& peer() const { return peer_; }

private:
    friend class Hub;
    friend class ServedProject;
    void attach(std::shared_ptr<ServedProject> p);
    void sender_loop();
    void send_batch();
    void notify();
    void send_due_state();
    void post_state();   // the sender thread sends it; never blocks the caller
    bool stalled_locked() const {   // mu_ held
        return outstanding_ != 0 && std::chrono::steady_clock::now() - last_progress_ > kStalledAfter;
    }
    static constexpr std::chrono::seconds kStalledAfter{2};

    Hub& hub_;
    std::shared_ptr<Sink> sink_;
    Hello hello_;
    std::string peer_;
    bool wants_compression_;

    std::mutex mu_;
    std::condition_variable cv_;
    std::shared_ptr<ServedProject> project_;
    std::map<std::string, Hash128> held_;        // what the client holds (after acks)
    std::map<std::string, Hash128> pending_;     // manifest of the unacknowledged batch
    uint64_t next_batch_id_ = 1;
    uint64_t outstanding_ = 0;                   // unacknowledged batch id, 0 if none
    uint64_t sent_generation_ = 0;               // project generation of the last batch sent
    uint64_t acked_generation_ = 0;
    // Last sign of life during a batch: sending progress or its ack. A client
    // with a batch out and none of this for kStalledAfter is stalled: asleep or
    // gone, and neither paced for nor sent playback state until it acks.
    std::chrono::steady_clock::time_point last_progress_{};
    double last_time_ = std::numeric_limits<double>::quiet_NaN();
    bool state_due_ = false;                     // PLAYBACK_STATE to send: the latest, when it goes
    bool closing_ = false;
    std::thread sender_;
};

class ServedProject : public std::enable_shared_from_this<ServedProject> {
public:
    ServedProject(Hub& hub, std::shared_ptr<ProjectStore> store, double rate);
    ~ServedProject();
    void start();
    void stop();

    std::shared_ptr<ProjectStore> store() const { return store_; }
    PlaybackState state();
    uint64_t generation();

    void add_client(const std::shared_ptr<ClientSession>& c);
    void remove_client(ClientSession* c);
    void on_client_ack();

    // Playback control (SPEC.md 5.5).
    void play();
    void pause();
    void seek(double t);
    void step(int delta);
    void set_rate(double r);
    void set_loop(bool l);
    void set_follow_live(bool f);

    // Live ingest notifications.
    void source_attached(bool attached);
    void data_committed();

private:
    void changed_locked(bool position_changed);   // bump generation, wake clients, broadcast state
    void broadcast_state();
    void ticker_loop();
    bool can_advance_at_client_pace_locked();

    [[maybe_unused]] Hub& hub_;
    std::shared_ptr<ProjectStore> store_;
    std::mutex mu_;
    std::condition_variable cv_;
    PlaybackState st_;
    std::atomic<uint64_t> generation_{1};   // read without mu_ by client sender threads
    std::vector<std::weak_ptr<ClientSession>> clients_;
    bool stopping_ = false;
    std::thread ticker_;
};

// A connected source writing one project (SPEC.md 5.2).
class SourceSession {
public:
    SourceSession(Hub& hub, std::shared_ptr<Sink> sink, std::shared_ptr<ServedProject> project,
                  std::string peer);
    ~SourceSession();
    void on_frame(Frame& f);

private:
    Hub& hub_;
    std::shared_ptr<Sink> sink_;
    std::shared_ptr<ServedProject> project_;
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
    // Validates a HELLO and attaches the connection. On success returns the
    // session (exactly one of the two pointers is set) and sends WELCOME.
    std::shared_ptr<ClientSession> accept_client(std::shared_ptr<Sink> sink, const Hello& h,
                                                 const std::string& peer, Rejection& rej);
    std::unique_ptr<SourceSession> accept_source(std::shared_ptr<Sink> sink, const Hello& h,
                                                 const std::string& peer, Rejection& rej);

    std::shared_ptr<ServedProject> project(const std::string& name, bool create);
    std::string default_project();
    std::vector<std::string> projects();

    // Compressed ITEM payloads, keyed by key + hash (SPEC.md 5.0.1).
    std::shared_ptr<const Bytes> compressed_item(const std::string& key, const Hash128& h,
                                                 const std::function<Bytes()>& make);

    void log(const std::string& msg, bool verbose_only = false);
    void shutdown();

private:
    HubOptions opts_;
    std::mutex mu_;
    std::map<std::string, std::shared_ptr<ServedProject>> projects_;
    std::string last_written_;
    std::vector<std::weak_ptr<ClientSession>> unattached_;   // waiting for a first project

    std::mutex cache_mu_;
    using CacheKey = std::pair<std::string, Hash128>;
    std::list<CacheKey> lru_;
    std::map<CacheKey, std::pair<std::shared_ptr<const Bytes>, std::list<CacheKey>::iterator>> cache_;
    size_t cache_bytes_ = 0;

    std::mutex log_mu_;
    friend class SourceSession;
};

}  // namespace dm
