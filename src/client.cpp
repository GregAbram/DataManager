#include "client.hpp"

#include <chrono>
#include <cstring>

namespace dm {

// ================================================================ ClientCore

void ClientCore::push(std::unique_ptr<Event> e) {
    std::lock_guard<std::mutex> lk(qmu_);
    queue_.push_back(std::move(e));
}

std::unique_ptr<Event> ClientCore::pop() {
    std::lock_guard<std::mutex> lk(qmu_);
    if (queue_.empty()) return nullptr;
    auto e = std::move(queue_.front());
    queue_.pop_front();
    return e;
}

static void fill_keys(Event& e) {
    e.key_ptrs.clear();
    for (auto& k : e.keys) e.key_ptrs.push_back(k.c_str());
}

void ClientCore::handle_frame(Frame& f) {
    decode_payload(f);
    Reader r(f.payload);
    auto e = std::make_unique<Event>();
    switch (f.type) {
    case kWelcome:
        e->type = 1;
        r.u16();
        r.u16();
        caps_ = r.u32();
        r.u64();
        e->message = r.str();
        break;
    case kReject:
        e->type = 3;
        e->code = r.u16();
        e->message = r.str();
        break;
    case kError:
        e->type = 4;
        e->code = r.u16();
        e->message = r.str();
        break;
    case kTimeState:
        e->type = 5;
        e->time = r.f64();
        e->code = r.u8();
        break;
    case kState:
        e->type = 12;
        e->key = r.str();
        e->meta = r.str();
        break;
    case kStateList: {
        e->type = 13;
        e->message = r.str();
        uint32_t n = r.u32();
        for (uint32_t i = 0; i < n; ++i) e->keys.push_back(r.str());
        fill_keys(*e);
        break;
    }
    case kTimeRange: {
        e->type = 14;
        e->batch_id = r.u64();
        e->time = r.f64();
        e->time_max = r.f64();
        uint32_t n = r.u32();
        e->times.reserve(n);
        for (uint32_t i = 0; i < n; ++i) e->times.push_back(r.f64());
        break;
    }
    case kDataNotice:
        e->type = 15;
        e->time = r.f64();
        break;
    case kUpstreamStatus:
        e->type = 16;
        e->code = r.u8();
        e->message = r.str();
        e->time = r.f64();
        break;
    case kBatchBegin:
        e->type = 6;
        e->batch_id = r.u64();
        e->time = r.f64();
        break;
    case kManifest: {
        e->type = 7;
        uint32_t n = r.u32();
        e->keys.reserve(n);
        e->hashes.reserve(size_t(n) * 16);
        for (uint32_t i = 0; i < n; ++i) {
            e->keys.push_back(r.str());
            Hash128 h = r.hash();
            e->hashes.insert(e->hashes.end(), h.b, h.b + 16);
        }
        fill_keys(*e);
        break;
    }
    case kItem: {
        e->type = 8;
        ItemBody b = decode_client_item(f.payload);
        e->key = std::move(b.key);
        e->hash = b.hash;
        e->meta = std::move(b.meta);
        e->data = std::move(b.data);
        break;
    }
    case kBatchEnd:
        e->type = 9;
        e->batch_id = r.u64();
        break;
    case kPutStored:
        e->type = 11;
        e->batch_id = r.u64();
        e->code = r.u16();
        if (e->code != 0 && r.remaining() >= 4) e->message = r.str();
        break;
    case kProjectList: {
        e->type = 10;
        uint32_t n = r.u32();
        for (uint32_t i = 0; i < n; ++i) e->keys.push_back(r.str());
        fill_keys(*e);
        break;
    }
    case kInfo: {
        // One event per item (DM_EV_INFO).
        uint64_t id = r.u64();
        uint32_t n = r.u32();
        for (uint32_t i = 0; i < n; ++i) {
            auto it = std::make_unique<Event>();
            it->type = 17;
            it->batch_id = id;
            it->count = n;
            it->key = r.str();
            it->time = r.f64();
            it->code = r.u8();
            it->hash = r.hash();
            it->length = r.u64();
            it->meta = r.str();
            push(std::move(it));
        }
        return;
    }
    case kValues: {
        e->type = 18;
        e->batch_id = r.u64();
        e->code = r.u8();
        e->hash = r.hash();
        e->all = r.u8() != 0;
        uint32_t np = r.u32();
        if (!e->all) {
            e->points.resize(np);
            for (auto& p : e->points) p = r.u32();
        }
        uint32_t na = r.u32();
        for (uint32_t a = 0; a < na; ++a) {
            e->keys.push_back(r.str());
            uint8_t c = r.u8();
            e->components.push_back(c);
            std::vector<float> v(size_t(np) * c);
            if (!v.empty()) std::memcpy(v.data(), r.take(v.size() * 4), v.size() * 4);   // aligned copy
            e->arrays.push_back(std::move(v));
        }
        for (auto& v : e->arrays) e->array_ptrs.push_back(v.data());
        e->count = np;   // point count
        fill_keys(*e);
        break;
    }
    default:
        return;   // PONG and unknown types
    }
    push(std::move(e));
}

// ================================================================ RemoteClient

RemoteClient::RemoteClient(std::string host, uint16_t port, Hello hello)
    : host_(std::move(host)), port_(port), hello_(std::move(hello)) {
    thread_ = std::thread([this] { run(); });
}

RemoteClient::~RemoteClient() { close(); }

void RemoteClient::close() {
    if (closing_.exchange(true)) {
        if (thread_.joinable()) thread_.join();
        return;
    }
    {
        std::lock_guard<std::mutex> lk(sock_mu_);
        if (sock_) sock_->shutdown();
    }
    wake_.notify_all();
    if (thread_.joinable()) thread_.join();
}

bool RemoteClient::send(uint16_t type, const Bytes& payload) {
    std::shared_ptr<Socket> s;
    {
        std::lock_guard<std::mutex> lk(sock_mu_);
        s = sock_;
    }
    if (!s) return false;
    try {
        send_frame(*s, type, 0, payload, &send_mu_);
        return true;
    } catch (const std::exception&) {
        return false;
    }
}

void RemoteClient::run() {
    int backoff_ms = 500;
    while (!closing_) {
        std::string reason;
        bool rejected_for_good = false;
        try {
            auto s = std::make_shared<Socket>(Socket::connect_tcp(host_, port_, 3000));
            send_frame(*s, kHello, 0, encode_hello(hello_));
            {
                std::lock_guard<std::mutex> lk(sock_mu_);
                sock_ = s;
            }
            if (closing_) s->shutdown();
            Frame f;
            bool first = true;
            while (recv_frame(*s, f)) {
                if (first) {
                    first = false;
                    if (f.type == kReject) {
                        Reader r(f.payload);
                        uint16_t code = r.u16();
                        rejected_for_good = code == kRejectVersion || code == kRejectUnauthorised;
                    } else {
                        backoff_ms = 500;
                    }
                }
                handle_frame(f);
            }
            reason = "connection closed";
        } catch (const std::exception& e) {
            reason = e.what();
        }
        {
            std::lock_guard<std::mutex> lk(sock_mu_);
            sock_.reset();
        }
        if (closing_) break;
        auto ev = std::make_unique<Event>();
        ev->type = 2;
        ev->message = reason;
        push(std::move(ev));
        if (rejected_for_good) break;
        std::unique_lock<std::mutex> lk(sock_mu_);
        wake_.wait_for(lk, std::chrono::milliseconds(backoff_ms), [&] { return closing_.load(); });
        backoff_ms = std::min(backoff_ms * 2, 10000);
    }
}

// ================================================================ LocalClient

namespace {
// Delivers the hub's frames straight into the client's event queue.
class LocalSink : public Sink {
public:
    explicit LocalSink(ClientCore* c) : c_(c) {}
    void send(uint16_t type, uint16_t flags, const Bytes& payload) override {
        Frame f;
        f.type = type;
        f.flags = flags;
        f.payload = payload;
        c_->handle_frame(f);
    }
    void close() override {}

private:
    ClientCore* c_;
};
}  // namespace

LocalClient::LocalClient(const std::string& store, const std::string& state, const std::string& upstream_host,
                         uint16_t upstream_port, bool upstream_discovery, uint16_t discovery_port) {
    HubOptions o;
    o.store_root = store;
    o.upstream_host = upstream_host;
    o.upstream_port = upstream_port;
    o.upstream_discovery = upstream_discovery;
    o.discovery_port = discovery_port;
    hub_ = std::make_unique<Hub>(o);
    Hello h;
    h.role = kRoleClient;
    h.state = state;
    h.peer_name = "local";
    Hub::Rejection rej{0, ""};
    session_ = hub_->accept_client(std::make_shared<LocalSink>(this), h, "in-process", rej);
    if (!session_) throw std::runtime_error(rej.reason);
}

LocalClient::~LocalClient() { close(); }

void LocalClient::close() {
    if (session_) {
        session_->close();
        session_.reset();
    }
    if (hub_) {
        hub_->shutdown();
        hub_.reset();
    }
}

bool LocalClient::send(uint16_t type, const Bytes& payload) {
    if (!session_) return false;
    Frame f;
    f.type = type;
    f.payload = payload;
    session_->on_frame(f);
    return true;
}

}  // namespace dm
