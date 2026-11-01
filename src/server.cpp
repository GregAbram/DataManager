#include "server.hpp"

#include <chrono>

#ifndef _WIN32
#include <unistd.h>
#else
#include <winsock2.h>
#endif

namespace dm {

namespace {

class SocketSink : public Sink {
public:
    explicit SocketSink(std::shared_ptr<Socket> s) : s_(std::move(s)) {}
    void send(uint16_t type, uint16_t flags, const Bytes& payload) override {
        send_frame(*s_, type, flags, payload, &mu_);
    }
    void close() override { s_->shutdown(); }

private:
    std::shared_ptr<Socket> s_;
    std::mutex mu_;
};

void send_reject(Sink& sink, const Hub::Rejection& r) {
    Writer w;
    w.u16(r.code);
    w.str(r.reason);
    sink.send(kReject, 0, w.buf);
}

}  // namespace

Server::Server(Hub& hub, ServerOptions opts) : hub_(hub), opts_(std::move(opts)) {}

Server::~Server() { stop(); }

void Server::start() {
    listener_ = Socket::listen_tcp(opts_.host, opts_.port);
    running_ = true;
    acceptor_ = std::thread([this] { accept_loop(); });
    if (opts_.discovery) announcer_ = std::thread([this] { announce_loop(); });
    hub_.log("listening on " + opts_.host + ":" + std::to_string(opts_.port) +
             (opts_.discovery ? ", announcing on UDP " + std::to_string(opts_.discovery_port) : ""));
}

void Server::stop() {
    if (!running_.exchange(false)) return;
    listener_.shutdown();
    listener_.close();
    {
        std::lock_guard<std::mutex> lk(conns_mu_);
        for (auto& c : conns_) c->shutdown();
    }
    if (acceptor_.joinable()) acceptor_.join();
    if (announcer_.joinable()) announcer_.join();
    // Connection threads are detached; wait for them to finish.
    for (int i = 0; i < 200 && active_ > 0; ++i)
        std::this_thread::sleep_for(std::chrono::milliseconds(10));
}

void Server::accept_loop() {
    while (running_) {
        std::string peer;
        Socket s = listener_.accept(&peer);
        if (!s.valid()) {
            if (!running_) break;
            std::this_thread::sleep_for(std::chrono::milliseconds(50));
            continue;
        }
        // A client that stops reading must not hold up anything sending to it.
        s.set_send_timeout(opts_.send_timeout_seconds);
        auto sp = std::make_shared<Socket>(std::move(s));
        {
            std::lock_guard<std::mutex> lk(conns_mu_);
            conns_.insert(sp);
        }
        ++active_;
        std::thread([this, sp, peer] {
            handle(sp, peer);
            {
                std::lock_guard<std::mutex> lk(conns_mu_);
                conns_.erase(sp);
            }
            --active_;
        }).detach();
    }
}

void Server::handle(std::shared_ptr<Socket> sock, std::string peer) {
    auto sink = std::make_shared<SocketSink>(sock);
    try {
        Frame f;
        if (!recv_frame(*sock, f, 1 << 20)) return;
        if (f.type != kHello) {
            send_reject(*sink, {kRejectBadRequest, "expected HELLO"});
            return;
        }
        Hello h = decode_hello(f.payload);
        Hub::Rejection rej{0, ""};
        if (h.role == kRoleSource) {
            auto src = hub_.accept_source(sink, h, peer, rej);
            if (!src) {
                send_reject(*sink, rej);
                hub_.log("rejected source " + peer + ": " + rej.reason);
                return;
            }
            while (recv_frame(*sock, f)) {
                decode_payload(f);
                src->on_frame(f);
            }
        } else if (h.role == kRoleClient || h.role == kRoleControl) {
            auto cs = hub_.accept_client(sink, h, peer, rej);
            if (!cs) {
                send_reject(*sink, rej);
                hub_.log("rejected client " + peer + ": " + rej.reason);
                return;
            }
            try {
                while (recv_frame(*sock, f, 64 << 20)) {
                    decode_payload(f);
                    cs->on_frame(f);
                }
            } catch (...) {
                cs->close();
                throw;
            }
            cs->close();
            hub_.log("client " + peer + " disconnected");
        } else {
            send_reject(*sink, {kRejectBadRequest, "unknown role"});
        }
    } catch (const std::exception& e) {
        if (running_) hub_.log("connection " + peer + ": " + e.what());
    }
}

void Server::announce_loop() {
    UdpBroadcaster b(opts_.discovery_port);
    std::string name = opts_.name;
    if (name.empty()) {
        char host[256] = {};
        gethostname(host, sizeof host - 1);
        name = host;
    }
    while (running_) {
        std::string projects;
        for (auto& p : hub_.projects()) {
            if (!projects.empty()) projects += ",";
            projects += p;
        }
        b.send("DATAMANAGER-DISCOVERY 1\nport=" + std::to_string(opts_.port) + "\nname=" + name +
               "\nprojects=" + projects + "\n");
        for (int i = 0; i < 20 && running_; ++i)
            std::this_thread::sleep_for(std::chrono::milliseconds(100));
    }
}

}  // namespace dm
