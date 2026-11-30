// Client side of the protocol, shared by networked and in-process clients.
#pragma once

#include <atomic>
#include <condition_variable>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include "hub.hpp"
#include "net.hpp"
#include "wire.hpp"

namespace dm {

// Owned storage behind a dm_event.
struct Event {
    int32_t type = 0;
    int32_t code = 0;
    uint64_t batch_id = 0;
    double time = 0, time_max = 0;
    std::string key, meta, message;
    Hash128 hash;
    Bytes data;
    std::vector<std::string> keys;
    std::vector<const char*> key_ptrs;
    Bytes hashes;
    std::vector<double> times;
    // INFO and VALUES (SPEC.md 17)
    uint32_t count = 0;                    // INFO: items in the reply
    uint64_t length = 0;                   // INFO: the item's data length
    bool all = false;                      // VALUES: all points
    std::vector<uint32_t> points;
    std::vector<uint8_t> components;
    std::vector<std::vector<float>> arrays;
    std::vector<const float*> array_ptrs;
};

class ClientCore {
public:
    virtual ~ClientCore() = default;
    // Sends a client→DM message. Returns false if not connected.
    virtual bool send(uint16_t type, const Bytes& payload) = 0;
    virtual void close() = 0;

    std::unique_ptr<Event> pop();
    // Decodes one DM→client frame into events.
    void handle_frame(Frame& f);
    void push(std::unique_ptr<Event> e);
    uint64_t next_request_id() { return ++request_id_; }
    // The connected DM's WELCOME capabilities (0 until it has welcomed us).
    uint32_t dm_capabilities() const { return caps_.load(); }

private:
    std::mutex qmu_;
    std::deque<std::unique_ptr<Event>> queue_;
    std::atomic<uint64_t> request_id_{0};
    std::atomic<uint32_t> caps_{0};
};

class RemoteClient : public ClientCore {
public:
    RemoteClient(std::string host, uint16_t port, Hello hello);
    ~RemoteClient() override;
    bool send(uint16_t type, const Bytes& payload) override;
    void close() override;

private:
    void run();
    std::string host_;
    uint16_t port_;
    Hello hello_;
    std::atomic<bool> closing_{false};
    std::mutex sock_mu_, send_mu_;
    std::condition_variable wake_;
    std::shared_ptr<Socket> sock_;
    std::thread thread_;
};

class LocalClient : public ClientCore {
public:
    // With an upstream host (or discovery), the store is its cache (SPEC.md 15).
    LocalClient(const std::string& store, const std::string& state, const std::string& upstream_host = "",
                uint16_t upstream_port = 9010, bool upstream_discovery = false,
                uint16_t discovery_port = 9011);
    ~LocalClient() override;
    bool send(uint16_t type, const Bytes& payload) override;
    void close() override;

private:
    std::unique_ptr<Hub> hub_;
    std::shared_ptr<ClientSession> session_;
};

}  // namespace dm
