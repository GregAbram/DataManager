#include "net.hpp"

#include <chrono>
#include <cstring>
#include <set>
#include <sstream>

#ifdef _WIN32
#include <winsock2.h>
#include <ws2tcpip.h>
#include <iphlpapi.h>
#include <vector>
using ssize_t = int;
#define DM_CLOSE closesocket
#define DM_SHUT SD_BOTH
#else
#include <arpa/inet.h>
#include <fcntl.h>
#include <ifaddrs.h>
#include <net/if.h>
#include <netdb.h>
#include <netinet/in.h>
#include <netinet/tcp.h>
#include <poll.h>
#include <sys/socket.h>
#include <unistd.h>
#define DM_CLOSE ::close
#define DM_SHUT SHUT_RDWR
#endif

namespace dm {

socket_t Socket::invalid() {
#ifdef _WIN32
    return INVALID_SOCKET;
#else
    return -1;
#endif
}

void net_init() {
#ifdef _WIN32
    static std::once_flag once;
    std::call_once(once, [] {
        WSADATA d;
        WSAStartup(MAKEWORD(2, 2), &d);
    });
#endif
}

static std::string last_error() {
#ifdef _WIN32
    return "winsock error " + std::to_string(WSAGetLastError());
#else
    return std::strerror(errno);
#endif
}

Socket& Socket::operator=(Socket&& o) noexcept {
    if (this != &o) {
        close();
        s_ = o.s_;
        send_timeout_seconds_ = o.send_timeout_seconds_;
        o.s_ = invalid();
    }
    return *this;
}

void Socket::close() {
    if (valid()) {
        DM_CLOSE(s_);
        s_ = invalid();
    }
}

void Socket::shutdown() {
    if (!valid()) return;
    ::shutdown(s_, DM_SHUT);
#ifdef _WIN32
    // Winsock fails later calls after shutdown, but not a recv already blocked.
    CancelIoEx(reinterpret_cast<HANDLE>(s_), nullptr);
#endif
}

void Socket::set_send_timeout(int seconds) {
    send_timeout_seconds_ = seconds;
#ifndef _WIN32
    // send() on macOS can block even when passed MSG_DONTWAIT. send_timed and
    // recv_exact wait with poll instead.
    fcntl(s_, F_SETFL, fcntl(s_, F_GETFL, 0) | O_NONBLOCK);
#endif
}

void Socket::set_nodelay() {
    int one = 1;
    setsockopt(s_, IPPROTO_TCP, TCP_NODELAY, reinterpret_cast<const char*>(&one), sizeof one);
}

Socket Socket::connect_tcp(const std::string& host, uint16_t port, int timeout_ms) {
    net_init();
    addrinfo hints{}, *res = nullptr;
    hints.ai_family = AF_UNSPEC;
    hints.ai_socktype = SOCK_STREAM;
    std::string ps = std::to_string(port);
    if (getaddrinfo(host.c_str(), ps.c_str(), &hints, &res) != 0 || !res)
        throw NetError("cannot resolve " + host);
    std::string err = "connect failed";
    for (addrinfo* a = res; a; a = a->ai_next) {
        socket_t s = ::socket(a->ai_family, a->ai_socktype, a->ai_protocol);
        if (s == invalid()) continue;
#ifdef _WIN32
        u_long nb = 1;
        ioctlsocket(s, FIONBIO, &nb);
        ::connect(s, a->ai_addr, int(a->ai_addrlen));
        fd_set w, e;
        FD_ZERO(&w); FD_ZERO(&e);
        FD_SET(s, &w); FD_SET(s, &e);
        timeval tv{timeout_ms / 1000, (timeout_ms % 1000) * 1000};
        bool ok = select(0, nullptr, &w, &e, &tv) > 0 && FD_ISSET(s, &w);
        nb = 0;
        ioctlsocket(s, FIONBIO, &nb);
#else
        int fl = fcntl(s, F_GETFL, 0);
        fcntl(s, F_SETFL, fl | O_NONBLOCK);
        int rc = ::connect(s, a->ai_addr, a->ai_addrlen);
        bool ok = rc == 0;
        if (!ok && errno == EINPROGRESS) {
            pollfd p{s, POLLOUT, 0};
            if (poll(&p, 1, timeout_ms) == 1) {
                int so = 0;
                socklen_t len = sizeof so;
                getsockopt(s, SOL_SOCKET, SO_ERROR, &so, &len);
                ok = so == 0;
                if (!ok) err = std::strerror(so);
            } else {
                err = "connect timed out";
            }
        }
        fcntl(s, F_SETFL, fl);
#endif
        if (ok) {
            freeaddrinfo(res);
            Socket out(s);
            out.set_nodelay();
#ifdef SO_NOSIGPIPE
            int one = 1;
            setsockopt(s, SOL_SOCKET, SO_NOSIGPIPE, &one, sizeof one);
#endif
            return out;
        }
        DM_CLOSE(s);
    }
    freeaddrinfo(res);
    throw NetError(host + ":" + ps + ": " + err);
}

Socket Socket::listen_tcp(const std::string& host, uint16_t port) {
    net_init();
    socket_t s = ::socket(AF_INET, SOCK_STREAM, 0);
    if (s == invalid()) throw NetError("socket: " + last_error());
    int one = 1;
#ifdef _WIN32
    // On Windows SO_REUSEADDR lets a second process bind a port already in
    // use; exclusive use makes a second DataManager fail instead.
    setsockopt(s, SOL_SOCKET, SO_EXCLUSIVEADDRUSE, reinterpret_cast<const char*>(&one), sizeof one);
#else
    // Allows a quick restart while old connections are in TIME_WAIT.
    setsockopt(s, SOL_SOCKET, SO_REUSEADDR, reinterpret_cast<const char*>(&one), sizeof one);
#endif
    sockaddr_in a{};
    a.sin_family = AF_INET;
    a.sin_port = htons(port);
    inet_pton(AF_INET, host.empty() ? "0.0.0.0" : host.c_str(), &a.sin_addr);
    if (::bind(s, reinterpret_cast<sockaddr*>(&a), sizeof a) != 0) {
        std::string e = last_error();
        DM_CLOSE(s);
        throw NetError("bind port " + std::to_string(port) + ": " + e);
    }
    if (::listen(s, 16) != 0) {
        std::string e = last_error();
        DM_CLOSE(s);
        throw NetError("listen: " + e);
    }
    return Socket(s);
}

Socket Socket::accept(std::string* peer_addr) {
    sockaddr_storage ss{};
    socklen_t len = sizeof ss;
    socket_t c = ::accept(s_, reinterpret_cast<sockaddr*>(&ss), &len);
    if (c == invalid()) return Socket();
    if (peer_addr) {
        char buf[INET6_ADDRSTRLEN] = {};
        if (ss.ss_family == AF_INET)
            inet_ntop(AF_INET, &reinterpret_cast<sockaddr_in*>(&ss)->sin_addr, buf, sizeof buf);
        else
            inet_ntop(AF_INET6, &reinterpret_cast<sockaddr_in6*>(&ss)->sin6_addr, buf, sizeof buf);
        *peer_addr = buf;
    }
    Socket out(c);
    out.set_nodelay();
#ifdef SO_NOSIGPIPE
    int one = 1;
    setsockopt(c, SOL_SOCKET, SO_NOSIGPIPE, &one, sizeof one);
#endif
    return out;
}

// One deadline for the whole of n bytes. SO_SNDTIMEO alone is not one: the kernel
// restarts it on any progress, and a peer that has stopped reading still takes a
// little now and then as its receive window grows.
void Socket::send_timed(const char* c, size_t n) {
    using clock = std::chrono::steady_clock;
    auto deadline = clock::now() + std::chrono::seconds(send_timeout_seconds_);
    while (n > 0) {
        auto left = std::chrono::duration_cast<std::chrono::milliseconds>(deadline - clock::now()).count();
        if (left <= 0) throw NetError("send: timed out");
#ifdef _WIN32
        DWORD t = DWORD(left);
        setsockopt(s_, SOL_SOCKET, SO_SNDTIMEO, reinterpret_cast<const char*>(&t), sizeof t);
        ssize_t r = ::send(s_, c, int(n), 0);
#else
        pollfd pfd{s_, POLLOUT, 0};
        if (poll(&pfd, 1, int(left)) <= 0) continue;
#if defined(MSG_NOSIGNAL)
        ssize_t r = ::send(s_, c, n, MSG_NOSIGNAL);
#else
        ssize_t r = ::send(s_, c, n, 0);
#endif
        if (r < 0 && (errno == EAGAIN || errno == EWOULDBLOCK || errno == EINTR)) continue;
#endif
        if (r <= 0) throw NetError("send: " + last_error());
        c += r;
        n -= size_t(r);
    }
}

void Socket::send_all(const void* p, size_t n) {
    const char* c = static_cast<const char*>(p);
    if (send_timeout_seconds_ > 0) {
        // In pieces, so that a large item to a slow client that is still reading
        // can take as long as it needs.
        const size_t piece = size_t(1) << 20;
        for (; n > piece; c += piece, n -= piece) send_timed(c, piece);
        if (n > 0) send_timed(c, n);
        return;
    }
    while (n > 0) {
        size_t chunk = n > (1u << 30) ? (1u << 30) : n;
#if defined(MSG_NOSIGNAL)
        ssize_t r = ::send(s_, c, chunk, MSG_NOSIGNAL);
#else
        ssize_t r = ::send(s_, c, int(chunk), 0);
#endif
        if (r <= 0) throw NetError("send: " + last_error());
        c += r;
        n -= size_t(r);
    }
}

bool Socket::recv_exact(void* p, size_t n) {
    char* c = static_cast<char*>(p);
    size_t got = 0;
    while (got < n) {
        size_t chunk = (n - got) > (1u << 30) ? (1u << 30) : (n - got);
        ssize_t r = ::recv(s_, c + got, int(chunk), 0);
        if (r == 0) {
            if (got == 0) return false;
            throw NetError("connection closed mid-message");
        }
        if (r < 0) {
#ifndef _WIN32
            if (errno == EINTR) continue;
            if (errno == EAGAIN || errno == EWOULDBLOCK) {   // see set_send_timeout
                pollfd pfd{s_, POLLIN, 0};
                poll(&pfd, 1, -1);
                continue;
            }
#endif
            throw NetError("recv: " + last_error());
        }
        got += size_t(r);
    }
    return true;
}

void send_frame(Socket& s, uint16_t type, uint16_t flags, const Bytes& payload, std::mutex* mu) {
    Bytes h = encode_header(type, flags, payload.size());
    std::unique_lock<std::mutex> lk;
    if (mu) lk = std::unique_lock<std::mutex>(*mu);
    s.send_all(h.data(), h.size());
    if (!payload.empty()) s.send_all(payload.data(), payload.size());
}

void send_frame(Socket& s, uint16_t type, const Bytes& payload, std::mutex* mu) {
    send_frame(s, type, 0, payload, mu);
}

bool recv_frame(Socket& s, Frame& f, uint64_t max_payload) {
    uint8_t h[kHeaderSize];
    if (!s.recv_exact(h, kHeaderSize)) return false;
    Reader r(h, kHeaderSize);
    if (r.u32() != kMagic) throw ProtocolError("bad magic");
    f.type = r.u16();
    f.flags = r.u16();
    uint64_t len = r.u64();
    if (len > max_payload) throw ProtocolError("payload too large");
    f.payload.resize(size_t(len));
    if (len && !s.recv_exact(f.payload.data(), size_t(len)))
        throw NetError("connection closed mid-message");
    return true;
}

// ---- UDP discovery ----

UdpBroadcaster::UdpBroadcaster(uint16_t port) : port_(port) {
    net_init();
    s_ = ::socket(AF_INET, SOCK_DGRAM, 0);
    int one = 1;
    setsockopt(s_, SOL_SOCKET, SO_BROADCAST, reinterpret_cast<const char*>(&one), sizeof one);
}

UdpBroadcaster::~UdpBroadcaster() {
    if (s_ != Socket::invalid()) DM_CLOSE(s_);
}

// Sends to every interface's directed broadcast address, to loopback (for
// clients on this machine) and to 255.255.255.255. The limited broadcast
// alone is not enough: with a VPN up, macOS routes it into the tunnel, and
// Windows sends it out of one interface only, which may be a virtual one
// (Hyper-V's Default Switch) rather than the Wi-Fi.
void UdpBroadcaster::send(const std::string& text) {
    std::vector<in_addr> targets;
    in_addr a;
    a.s_addr = htonl(INADDR_LOOPBACK);
    targets.push_back(a);
    a.s_addr = htonl(INADDR_BROADCAST);
    targets.push_back(a);
#ifdef _WIN32
    ULONG size = 16 * 1024;
    std::vector<char> buf(size);
    const ULONG flags = GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST | GAA_FLAG_SKIP_DNS_SERVER;
    auto* adapters = reinterpret_cast<IP_ADAPTER_ADDRESSES*>(buf.data());
    ULONG r = GetAdaptersAddresses(AF_INET, flags, nullptr, adapters, &size);
    if (r == ERROR_BUFFER_OVERFLOW) {
        buf.resize(size);
        adapters = reinterpret_cast<IP_ADAPTER_ADDRESSES*>(buf.data());
        r = GetAdaptersAddresses(AF_INET, flags, nullptr, adapters, &size);
    }
    if (r == NO_ERROR) {
        for (auto* ad = adapters; ad; ad = ad->Next) {
            if (ad->OperStatus != IfOperStatusUp || ad->IfType == IF_TYPE_SOFTWARE_LOOPBACK) continue;
            for (auto* u = ad->FirstUnicastAddress; u; u = u->Next) {
                const unsigned len = u->OnLinkPrefixLength;
                if (u->Address.lpSockaddr->sa_family != AF_INET || len == 0 || len > 30) continue;
                const uint32_t ip = ntohl(reinterpret_cast<sockaddr_in*>(u->Address.lpSockaddr)->sin_addr.s_addr);
                const uint32_t host = 0xFFFFFFFFu >> len;
                a.s_addr = htonl(ip | host);
                targets.push_back(a);
            }
        }
    }
#else
    ifaddrs* ifs = nullptr;
    if (getifaddrs(&ifs) == 0) {
        for (ifaddrs* i = ifs; i; i = i->ifa_next) {
            if (!i->ifa_addr || i->ifa_addr->sa_family != AF_INET) continue;
            if (!(i->ifa_flags & IFF_UP) || !(i->ifa_flags & IFF_BROADCAST) || !i->ifa_broadaddr)
                continue;
            targets.push_back(reinterpret_cast<sockaddr_in*>(i->ifa_broadaddr)->sin_addr);
        }
        freeifaddrs(ifs);
    }
#endif
    for (auto& t : targets) {
        sockaddr_in to{};
        to.sin_family = AF_INET;
        to.sin_port = htons(port_);
        to.sin_addr = t;
        ::sendto(s_, text.data(), int(text.size()), 0, reinterpret_cast<sockaddr*>(&to), sizeof to);
    }
}

std::vector<Announcement> listen_for_announcements(uint16_t port, int timeout_ms) {
    net_init();
    std::vector<Announcement> found;
    socket_t s = ::socket(AF_INET, SOCK_DGRAM, 0);
    if (s == Socket::invalid()) return found;
    int one = 1;
    setsockopt(s, SOL_SOCKET, SO_REUSEADDR, reinterpret_cast<const char*>(&one), sizeof one);
#ifdef SO_REUSEPORT
    setsockopt(s, SOL_SOCKET, SO_REUSEPORT, &one, sizeof one);
#endif
    sockaddr_in a{};
    a.sin_family = AF_INET;
    a.sin_port = htons(port);
    a.sin_addr.s_addr = htonl(INADDR_ANY);
    if (::bind(s, reinterpret_cast<sockaddr*>(&a), sizeof a) != 0) {
        DM_CLOSE(s);
        return found;
    }
    std::set<std::string> seen;
    auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);
    for (;;) {
        auto left = std::chrono::duration_cast<std::chrono::milliseconds>(
                        deadline - std::chrono::steady_clock::now()).count();
        if (left <= 0) break;
#ifdef _WIN32
        fd_set rs;
        FD_ZERO(&rs);
        FD_SET(s, &rs);
        timeval tv{long(left / 1000), long((left % 1000) * 1000)};
        if (select(0, &rs, nullptr, nullptr, &tv) <= 0) break;
#else
        pollfd p{s, POLLIN, 0};
        if (poll(&p, 1, int(left)) <= 0) break;
#endif
        char buf[2048];
        sockaddr_in from{};
        socklen_t fl = sizeof from;
        ssize_t n = ::recvfrom(s, buf, sizeof buf - 1, 0, reinterpret_cast<sockaddr*>(&from), &fl);
        if (n <= 0) continue;
        std::string text(buf, size_t(n));
        std::istringstream in(text);
        std::string line;
        if (!std::getline(in, line) || line.rfind("DATAMANAGER-DISCOVERY 1", 0) != 0) continue;
        Announcement an;
        char ip[INET_ADDRSTRLEN] = {};
        inet_ntop(AF_INET, &from.sin_addr, ip, sizeof ip);
        an.address = ip;
        while (std::getline(in, line)) {
            auto eq = line.find('=');
            if (eq == std::string::npos) continue;
            std::string k = line.substr(0, eq), v = line.substr(eq + 1);
            if (k == "port") an.port = uint16_t(std::atoi(v.c_str()));
            else if (k == "name") an.name = v;
            else if (k == "projects") {
                std::string p;
                std::istringstream ps(v);
                while (std::getline(ps, p, ','))
                    if (!p.empty()) an.projects.push_back(p);
            }
        }
        // The same DM is heard via loopback and via each LAN interface;
        // identify it by name and port, not by sender address.
        std::string id = an.name + ":" + std::to_string(an.port);
        if (an.port && seen.insert(id).second) found.push_back(an);
    }
    DM_CLOSE(s);
    return found;
}

}  // namespace dm
