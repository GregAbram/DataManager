// Minimal blocking TCP/UDP sockets for POSIX and Winsock.
#pragma once

#include <cstdint>
#include <mutex>
#include <string>
#include <vector>

#include "wire.hpp"

namespace dm {

#ifdef _WIN32
using socket_t = uintptr_t;
#else
using socket_t = int;
#endif

struct NetError : std::runtime_error {
    using std::runtime_error::runtime_error;
};

class Socket {
public:
    Socket() = default;
    explicit Socket(socket_t s) : s_(s) {}
    ~Socket() { close(); }
    Socket(Socket&& o) noexcept : s_(o.s_), send_timeout_seconds_(o.send_timeout_seconds_) { o.s_ = invalid(); }
    Socket& operator=(Socket&& o) noexcept;
    Socket(const Socket&) = delete;
    Socket& operator=(const Socket&) = delete;

    static Socket connect_tcp(const std::string& host, uint16_t port, int timeout_ms);
    static Socket listen_tcp(const std::string& host, uint16_t port);
    Socket accept(std::string* peer_addr);

    bool valid() const { return s_ != invalid(); }
    void close();
    void shutdown();   // unblocks a thread blocked in recv on this socket
    void set_nodelay();
    // Once set, send_all fails if a peer takes longer than this to accept 1 MB,
    // however little it accepts along the way. Call before sharing the socket.
    void set_send_timeout(int seconds);

    void send_all(const void* p, size_t n);
    // Returns false if the peer closed cleanly before any byte was read.
    bool recv_exact(void* p, size_t n);

    socket_t raw() const { return s_; }
    static socket_t invalid();

private:
    void send_timed(const char* p, size_t n);

    socket_t s_ = invalid();
    int send_timeout_seconds_ = 0;   // 0: sends block for as long as it takes
};

// Frame I/O. send_frame holds `mu` (if given) for the whole frame so
// concurrent writers never interleave.
void send_frame(Socket& s, uint16_t type, uint16_t flags, const Bytes& payload,
                std::mutex* mu = nullptr);
void send_frame(Socket& s, uint16_t type, const Bytes& payload, std::mutex* mu = nullptr);
// Returns false on clean close. Payload is left as received (see decode_payload).
bool recv_frame(Socket& s, Frame& f, uint64_t max_payload = (uint64_t(1) << 40));

// UDP helpers for discovery (SPEC.md 5.6).
class UdpBroadcaster {
public:
    explicit UdpBroadcaster(uint16_t port);
    ~UdpBroadcaster();
    void send(const std::string& text);
private:
    socket_t s_;
    uint16_t port_;
};

struct Announcement {
    std::string address;   // sender's IP
    uint16_t port = 0;
    std::string name;
    std::vector<std::string> projects;
};
// Listens for up to timeout_ms and returns every distinct DM heard.
std::vector<Announcement> listen_for_announcements(uint16_t port, int timeout_ms);

void net_init();   // idempotent; WSAStartup on Windows

}  // namespace dm
