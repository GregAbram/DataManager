// Network front end of the hub: TCP listener, per-connection threads and
// the UDP discovery announcer.
#pragma once

#include <atomic>
#include <memory>
#include <mutex>
#include <set>
#include <string>
#include <thread>

#include "hub.hpp"
#include "net.hpp"

namespace dm {

struct ServerOptions {
    std::string host = "0.0.0.0";
    uint16_t port = 9010;
    bool discovery = true;
    uint16_t discovery_port = 9011;
    std::string name;   // announced; defaults to the host name
    int send_timeout_seconds = 15;   // a client this long accepting 1 MB is disconnected
};

class Server {
public:
    Server(Hub& hub, ServerOptions opts);
    ~Server();
    void start();   // binds; throws NetError on failure
    void stop();
    uint16_t port() const { return opts_.port; }
    int connections() const { return active_; }

private:
    void accept_loop();
    void announce_loop();
    void handle(std::shared_ptr<Socket> sock, std::string peer);

    Hub& hub_;
    ServerOptions opts_;
    Socket listener_;
    std::atomic<bool> running_{false};
    std::thread acceptor_, announcer_;
    std::mutex conns_mu_;
    std::set<std::shared_ptr<Socket>> conns_;
    std::atomic<int> active_{0};
};

}  // namespace dm
