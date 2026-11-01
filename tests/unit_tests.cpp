// Unit tests for the core: codec, naming, store, and playback pacing over real
// sockets. No framework; exits non-zero on failure.
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdlib>
#include <cstdio>
#include <fstream>
#include <iostream>
#include <memory>
#include <mutex>
#include <random>
#include <thread>
#include <vector>

#include "codec.hpp"
#include "hub.hpp"
#include "net.hpp"
#include "server.hpp"
#include "store.hpp"
#include "nlohmann/json.hpp"

using namespace dm;
using json = nlohmann::json;

static int failures = 0;
#define CHECK(c)                                                                  \
    do {                                                                          \
        if (!(c)) {                                                               \
            std::cerr << __FILE__ << ":" << __LINE__ << ": CHECK failed: " #c "\n"; \
            ++failures;                                                           \
        }                                                                         \
    } while (0)

static fs::path temp_dir(const std::string& name) {
    fs::path p = fs::temp_directory_path() / ("dm_test_" + name + "_" + std::to_string(std::random_device{}()));
    fs::create_directories(p);
    return p;
}

static void test_codec() {
    std::mt19937 rng(1);
    for (size_t n : {0u, 1u, 3u, 4u, 5u, 1000u, 4097u}) {
        Bytes b(n);
        for (auto& x : b) x = uint8_t(rng());
        Bytes s = shuffle4(b.data(), b.size());
        CHECK(unshuffle4(s.data(), s.size()) == b);
        Bytes c = compress_payload(b);
        CHECK(decompress_payload(c.data(), c.size(), true) == b);
    }
    Bytes d = {1, 2, 3};
    Hash128 a = item_hash("{}", d.data(), d.size());
    Hash128 b = item_hash("{}", d.data(), d.size());
    Hash128 c = item_hash("{} ", d.data(), d.size());
    CHECK(a == b);
    CHECK(a != c);
    Hash128 r;
    CHECK(Hash128::from_hex(a.hex(), r) && r == a);
    // meta/data boundary is part of the hash
    Bytes e = {'x'};
    CHECK(item_hash("{}x", nullptr, 0) != item_hash("{}", e.data(), 1));
}

static void test_names() {
    CHECK(time_to_name(0) == "0");
    CHECK(time_to_name(12.5) == "12.5");
    CHECK(time_to_name(-3.5) == "-3.5");
    CHECK(time_to_name(0.000125) == "0.000125");
    CHECK(time_to_name(1e20) == "100000000000000000000");
    for (double t : {0.1, 1.0 / 3, 1e-9, 123456.789, -0.111}) {
        std::string s = time_to_name(t);
        CHECK(s.find('e') == std::string::npos);
        CHECK(std::stod(s) == t);
    }
    CHECK(valid_key("KeyData/a"));
    CHECK(valid_key("KeyData/a/b"));
    CHECK(!valid_key("KeyData"));
    CHECK(!valid_key("KeyData/../x"));
    CHECK(!valid_key("/KeyData/x"));
    CHECK(!valid_key("KeyData\\x"));
    CHECK(valid_project_name("GDA/series"));
    CHECK(!valid_project_name("../x"));
}

static std::string meta_for(const std::string& var, double lo, double hi) {
    return json({{"meshTopology", 5}, {"num_points", 1}, {"num_cells", 1}, {"num_cell_indices", 2},
                 {"scalarArrayNames", {var}}, {"scalarMins", {lo}}, {"scalarMaxes", {hi}},
                 {"vectorArrayNames", json::array()}})
        .dump();
}

static void test_store() {
    fs::path root = temp_dir("store");
    auto ps = ProjectStore::open(root, "Org/P", true);
    CHECK(ps->empty());
    CHECK(ps->try_lock_writer("test"));

    // A second handle on the same project cannot take the writer lock.
    auto other = ProjectStore::open(root, "Org/P", false);
    CHECK(!other->try_lock_writer("other"));

    Bytes d1 = {1, 2, 3, 4}, d2 = {5, 6, 7, 8};
    ps->begin_batch(0.0);
    CHECK(ps->stage_item("KeyData/a", meta_for("v", 0, 1), d1.data(), d1.size()));
    CHECK(ps->stage_item("Colormap/v", "{}", d2.data(), d2.size()));
    CHECK(ps->commit_batch() == 2);

    ps->begin_batch(1.0);
    // Unchanged item: nothing recorded.
    CHECK(!ps->stage_item("KeyData/a", meta_for("v", 0, 1), d1.data(), d1.size()));
    CHECK(ps->commit_batch() == 0);

    ps->begin_batch(2.0);
    CHECK(ps->stage_item("KeyData/a", meta_for("v", -5, 0.5), d2.data(), d2.size()));
    CHECK(ps->stage_remove("Colormap/v"));
    CHECK(ps->commit_batch() == 2);

    CHECK(ps->times() == std::vector<double>({0.0, 2.0}));
    auto s0 = ps->snapshot(0.5);
    CHECK(s0.size() == 2);
    auto s2 = ps->snapshot(2.0);
    CHECK(s2.size() == 1 && s2[0].key == "KeyData/a");
    CHECK(ps->snapshot(-1).empty());

    std::string meta;
    Bytes data;
    ps->read_item(s2[0].key, s2[0].entry, meta, data);
    CHECK(data == d2);
    CHECK(json::parse(meta).count("dm_hash") == 0);

    // Overall header has the union of ranges.
    json overall = json::parse(std::ifstream(root / "Org/P/KeyData/a.json"));
    CHECK(overall["scalarMins"][0].get<double>() == -5);
    CHECK(overall["scalarMaxes"][0].get<double>() == 1);

    // Replacing an entry at the same time.
    ps->begin_batch(2.0);
    CHECK(ps->stage_item("KeyData/a", meta_for("v", 0, 2), d1.data(), d1.size()));
    CHECK(ps->commit_batch() == 1);
    CHECK(ps->snapshot(2.0)[0].entry.hash == item_hash(meta_for("v", 0, 2), d1.data(), d1.size()));

    // Negative time.
    ps->begin_batch(-1.5);
    CHECK(ps->stage_item("KeyData/a", meta_for("v", 0, 1), d2.data(), d2.size()));
    CHECK(ps->commit_batch() == 1);
    CHECK(fs::exists(root / "Org/P/KeyData/a--1.5.tstep"));

    // Reopen from timeline.log.
    ps->unlock_writer();
    auto re = ProjectStore::open(root, "Org/P", false);
    CHECK(re->times() == ps->times());
    CHECK(re->snapshot(2.0)[0].entry.hash == ps->snapshot(2.0)[0].entry.hash);

    // Rebuild by scanning when timeline.log is missing.
    fs::remove(root / "Org/P/.dm/timeline.log");
    auto sc = ProjectStore::open(root, "Org/P", false);
    CHECK(sc->times() == ps->times());
    for (double t : ps->times()) {
        auto x = sc->snapshot(t), y = ps->snapshot(t);
        CHECK(x.size() == y.size());
        for (size_t i = 0; i < x.size() && i < y.size(); ++i) CHECK(x[i].entry.hash == y[i].entry.hash);
    }
    CHECK(list_projects(root) == std::vector<std::string>({"Org/P"}));
    fs::remove_all(root);
}

static void test_untimed() {
    fs::path root = temp_dir("untimed");
    auto ps = ProjectStore::open(root, "Org/U", true);
    CHECK(ps->try_lock_writer("test"));
    Bytes d = {1, 2, 3};
    ps->begin_batch(0.0);
    ps->stage_item("KeyData/a", meta_for("v", 0, 1), d.data(), d.size());
    ps->commit_batch();
    ps->begin_batch(5.0);
    ps->stage_item("KeyData/a", meta_for("v", 0, 2), d.data(), d.size());
    ps->commit_batch();

    bool changed = false;
    std::string err;
    std::string state = R"({"version":"0.2.0"})";
    CHECK(ps->put_untimed("State/abr", "{}", reinterpret_cast<const uint8_t*>(state.data()), state.size(), &changed, &err));
    CHECK(changed);
    CHECK(ps->put_untimed("State/abr", "{}", reinterpret_cast<const uint8_t*>(state.data()), state.size(), &changed, &err));
    CHECK(!changed);                                            // identical: no-op
    CHECK(!ps->put_untimed("KeyData/a", "{}", d.data(), d.size(), &changed, &err));   // timed key
    ps->begin_batch(6.0);
    bool threw = false;
    try { ps->stage_item("State/abr", "{}", d.data(), d.size()); } catch (const StoreError&) { threw = true; }
    CHECK(threw);                                               // untimed key in a batch
    ps->abort_batch();

    for (double t : {-1.0, 0.0, 5.0}) {                        // in every snapshot
        auto snap = ps->snapshot(t);
        CHECK(std::any_of(snap.begin(), snap.end(), [](const SnapshotItem& i) { return i.key == "State/abr"; }));
    }
    CHECK(ps->times() == std::vector<double>({0.0, 5.0}));     // untimed items add no times
    std::string meta;
    Bytes data;
    auto snap = ps->snapshot(0);
    auto it = std::find_if(snap.begin(), snap.end(), [](const SnapshotItem& i) { return i.key == "State/abr"; });
    ps->read_item(it->key, it->entry, meta, data);
    CHECK(std::string(data.begin(), data.end()) == state);

    std::string state2 = R"({"version":"0.2.1"})";
    CHECK(ps->put_untimed("State/abr", "{}", reinterpret_cast<const uint8_t*>(state2.data()), state2.size(), &changed, &err) && changed);
    Hash128 latest = item_hash("{}", reinterpret_cast<const uint8_t*>(state2.data()), state2.size());
    ps->unlock_writer();

    auto re = ProjectStore::open(root, "Org/U", false);         // from timeline.log: last write wins
    auto rs = re->snapshot(0);
    auto ri = std::find_if(rs.begin(), rs.end(), [](const SnapshotItem& i) { return i.key == "State/abr"; });
    CHECK(ri != rs.end() && ri->entry.hash == latest);
    fs::remove(root / "Org/U/.dm/timeline.log");
    auto sc = ProjectStore::open(root, "Org/U", false);         // rebuilt by scanning
    auto ss = sc->snapshot(0);
    CHECK(std::count_if(ss.begin(), ss.end(), [&](const SnapshotItem& i) { return i.key == "State/abr" && i.entry.hash == latest; }) == 1);
    CHECK(std::none_of(ss.begin(), ss.end(), [](const SnapshotItem& i) { return i.key.find(".u") != std::string::npos; }));

    auto w = ProjectStore::open(root, "Org/U", false);
    CHECK(w->remove_untimed("State/abr", &changed, &err) && changed);
    auto ws = w->snapshot(0);
    CHECK(std::none_of(ws.begin(), ws.end(), [](const SnapshotItem& i) { return i.key == "State/abr"; }));
    CHECK(!fs::exists(root / "Org/U/State/abr.u.json"));
    fs::remove_all(root);
}

// ---------------------------------------------------------------- playback pacing

using test_clock = std::chrono::steady_clock;

static double since(test_clock::time_point t) {
    return std::chrono::duration<double>(test_clock::now() - t).count();
}

static void sleep_s(double s) {
    std::this_thread::sleep_for(std::chrono::duration<double>(s));
}

// Polls until pred holds; false if it did not within the time.
template <class F>
static bool wait_until(double seconds, F pred) {
    auto start = test_clock::now();
    while (!pred()) {
        if (since(start) > seconds) return false;
        sleep_s(0.002);
    }
    return true;
}

static const char* const kPacedProject = "Org/Paced";

// A DataManager on a free local port, with a project of a few timesteps and
// playback at rate 0. A big item, at the first timestep, overfills socket buffers.
class TestServer {
public:
    explicit TestServer(const std::string& name, int send_timeout_seconds = 15, size_t big_item = 0)
        : root_(temp_dir(name)) {
        auto ps = ProjectStore::open(root_, kPacedProject, true);
        CHECK(ps->try_lock_writer("test"));
        for (int t = 0; t < 4; ++t) {
            Bytes d = {uint8_t(t), 2, 3, 4};
            ps->begin_batch(t);
            ps->stage_item("KeyData/a", meta_for("v", 0, t + 1), d.data(), d.size());
            if (t == 0 && big_item) {
                Bytes big(big_item);
                ps->stage_item("KeyData/big", meta_for("v", 0, 1), big.data(), big.size());
            }
            ps->commit_batch();
        }
        ps->unlock_writer();

        HubOptions ho;
        ho.store_root = root_;
        ho.default_rate = 0;
        hub_ = std::make_unique<Hub>(ho);
        std::mt19937 rng{std::random_device{}()};
        for (int attempt = 0; !server_; ++attempt) {
            ServerOptions so;
            so.host = "127.0.0.1";
            so.port = uint16_t(20000 + rng() % 40000);
            so.discovery = false;
            so.send_timeout_seconds = send_timeout_seconds;
            auto s = std::make_unique<Server>(*hub_, so);
            try {
                s->start();
                server_ = std::move(s);
            } catch (const NetError&) {
                if (attempt == 20) throw;
            }
        }
    }
    ~TestServer() {
        server_->stop();
        server_.reset();
        hub_.reset();
        std::error_code ec;
        fs::remove_all(root_, ec);
    }
    uint16_t port() const { return server_->port(); }
    int connections() const { return server_->connections(); }

private:
    fs::path root_;
    std::unique_ptr<Hub> hub_;
    std::unique_ptr<Server> server_;
};

static Socket connect_with_hello(uint16_t port, uint8_t role) {
    Socket s = Socket::connect_tcp("127.0.0.1", port, 2000);
    Hello h;
    h.role = role;
    h.peer_name = "unit_tests";
    h.project = kPacedProject;
    send_frame(s, kHello, encode_hello(h));
    return s;
}

// Reads everything and acks every batch, until told to hold its acks.
class TestClient {
public:
    TestClient(uint16_t port, uint8_t role = kRoleClient) : sock_(connect_with_hello(port, role)) {
        reader_ = std::thread([this] { read_loop(); });
    }
    ~TestClient() {
        sock_.shutdown();
        reader_.join();
    }

    void play() { send(kPlay, {}); }
    void pause() { send(kPause, {}); }
    void set_rate(double r) {
        Writer w;
        w.f64(r);
        send(kSetRate, w.buf);
    }

    void hold_acks() {
        std::lock_guard<std::mutex> lk(mu_);
        holding_ = true;
    }
    void release_acks() {
        uint64_t id;
        {
            std::lock_guard<std::mutex> lk(mu_);
            holding_ = false;
            id = held_batch_;
            held_batch_ = 0;
        }
        if (id) ack(id);
    }
    bool has_held_batch() {
        std::lock_guard<std::mutex> lk(mu_);
        return held_batch_ != 0;
    }

    size_t batches() {
        std::lock_guard<std::mutex> lk(mu_);
        return batch_ends_.size();
    }
    std::vector<test_clock::time_point> batch_ends() {
        std::lock_guard<std::mutex> lk(mu_);
        return batch_ends_;
    }
    size_t state_count() {
        std::lock_guard<std::mutex> lk(mu_);
        return state_count_;
    }
    PlaybackState state() {
        std::lock_guard<std::mutex> lk(mu_);
        return state_;
    }

private:
    void send(uint16_t type, const Bytes& payload) { send_frame(sock_, type, payload, &send_mu_); }
    void ack(uint64_t id) {
        Writer w;
        w.u64(id);
        w.u32(0);
        send(kBatchAck, w.buf);
    }
    void read_loop() {
        try {
            Frame f;
            while (recv_frame(sock_, f)) {
                if (f.type == kPlaybackState) {
                    PlaybackState s = decode_playback_state(f.payload);
                    std::lock_guard<std::mutex> lk(mu_);
                    state_ = s;
                    ++state_count_;
                } else if (f.type == kBatchEnd) {
                    uint64_t id = Reader(f.payload).u64();
                    bool hold;
                    {
                        std::lock_guard<std::mutex> lk(mu_);
                        batch_ends_.push_back(test_clock::now());
                        hold = holding_;
                        if (hold) held_batch_ = id;
                    }
                    if (!hold) ack(id);
                }
            }
        } catch (const std::exception&) {
            // Closed by the destructor or the server; the checks see it stop.
        }
    }

    Socket sock_;
    std::mutex send_mu_;
    std::mutex mu_;
    bool holding_ = false;
    uint64_t held_batch_ = 0;
    std::vector<test_clock::time_point> batch_ends_;
    size_t state_count_ = 0;
    PlaybackState state_;
    std::thread reader_;
};

// The longest time without a batch, from batch `from` on.
static double longest_gap(const std::vector<test_clock::time_point>& ends, size_t from) {
    double gap = 0;
    for (size_t i = from + 1; i < ends.size(); ++i)
        gap = std::max(gap, std::chrono::duration<double>(ends[i] - ends[i - 1]).count());
    return gap;
}

// A client that stops acking pauses the others for about 2 s, and gets what it
// missed when it acks.
static void test_stalled_client() {
    TestServer srv("stalled");
    TestClient a(srv.port()), b(srv.port());
    a.play();
    CHECK(wait_until(2, [&] { return a.batches() >= 5 && b.batches() >= 5; }));

    b.hold_acks();
    CHECK(wait_until(2, [&] { return b.has_held_batch(); }));
    sleep_s(1);   // well inside the pause; anything already sent has arrived
    size_t a_before = a.batches(), b_batches = b.batches(), b_states = b.state_count();

    CHECK(wait_until(3, [&] { return a.batches() > a_before; }));
    auto ends = a.batch_ends();
    if (ends.size() > a_before) {
        double pause = std::chrono::duration<double>(ends[a_before] - ends[a_before - 1]).count();
        std::cout << "  paced client paused " << pause << " s\n";
        CHECK(pause > 1.7 && pause < 3);
    }

    // No longer than that: the responsive client runs on while the other is stalled.
    size_t resumed_at = a_before;
    sleep_s(0.5);
    CHECK(a.batches() > resumed_at + 5);
    CHECK(longest_gap(a.batch_ends(), resumed_at) < 1);
    CHECK(b.batches() == b_batches);
    CHECK(b.state_count() == b_states);   // not sent playback state while stalled

    // A pause it did not hear about reaches it as soon as it acks.
    CHECK(b.state().playing);
    a.pause();
    CHECK(wait_until(1, [&] { return !a.state().playing; }));
    sleep_s(0.1);
    CHECK(b.state().playing);
    b.release_acks();
    CHECK(wait_until(1, [&] { return !b.state().playing; }));

    // Both are paced together again.
    size_t a_again = a.batches(), b_again = b.batches();
    a.play();
    CHECK(wait_until(1, [&] { return a.batches() > a_again + 5 && b.batches() > b_again + 5; }));
    CHECK(b.state().playing);
}

// A rate change is noticed during a wait at rate 0, not after it.
static void test_rate_change_during_wait() {
    TestServer srv("rate");
    TestClient control(srv.port(), kRoleControl), held(srv.port());
    held.hold_acks();   // the ticker waits on this client's ack
    control.play();
    CHECK(wait_until(2, [&] { return held.has_held_batch() && control.state().playing; }));

    std::vector<double> latencies;
    for (int round = 0; round < 5; ++round) {
        control.set_rate(0);
        CHECK(wait_until(1, [&] { return control.state().rate == 0; }));
        sleep_s(0.04);   // the ticker is in its wait
        double t = control.state().time;
        auto start = test_clock::now();
        control.set_rate(1000);
        CHECK(wait_until(1, [&] { return control.state().time != t; }));
        latencies.push_back(since(start));
    }
    std::sort(latencies.begin(), latencies.end());
    std::cout << "  rate change took effect in " << latencies[latencies.size() / 2] << " s\n";
    CHECK(latencies[latencies.size() / 2] < 0.1);   // the ticker's wait times out at 0.25 s
}

// Rate 0 needs a client to pace by; control connections are not.
static void test_control_only_does_not_advance() {
    TestServer srv("control");
    TestClient control(srv.port(), kRoleControl);
    control.play();
    CHECK(wait_until(1, [&] { return control.state().playing; }));
    double t = control.state().time;
    size_t states = control.state_count();
    sleep_s(0.75);
    CHECK(control.state().time == t);
    CHECK(control.state_count() == states);

    // A client joining starts it; the last one leaving stops it.
    {
        TestClient client(srv.port());
        CHECK(wait_until(1, [&] { return control.state().time != t; }));
    }
    CHECK(wait_until(1, [&] { return srv.connections() == 1; }));
    sleep_s(0.1);
    t = control.state().time;
    states = control.state_count();
    sleep_s(0.5);
    CHECK(control.state().time == t);
    CHECK(control.state_count() == states);
}

// A client that says HELLO and never reads fills its socket. The others carry on
// once it is stalled, and it is disconnected when the send times out.
static void test_client_that_never_reads() {
    CHECK(ServerOptions{}.send_timeout_seconds == 15);
    const int timeout = 4;   // longer than the 2 s it takes to count as stalled
    TestServer srv("never_reads", timeout, size_t(32) << 20);
    TestClient a(srv.port());
    a.play();
    CHECK(wait_until(5, [&] { return a.batches() >= 5; }));
    CHECK(srv.connections() == 1);

    auto start = test_clock::now();
    Socket silent = connect_with_hello(srv.port(), kRoleClient);
    CHECK(wait_until(1, [&] { return srv.connections() == 2; }));
    size_t a_at_connect = a.batches();

    CHECK(wait_until(timeout + 11, [&] { return srv.connections() == 1; }));
    double disconnected = since(start);
    std::cout << "  silent client disconnected after " << disconnected << " s\n";
    CHECK(disconnected > timeout - 0.5 && disconnected < timeout + 1);

    size_t a_gone = a.batches();
    CHECK(wait_until(1, [&] { return a.batches() > a_gone + 5; }));
    double gap = longest_gap(a.batch_ends(), a_at_connect - 1);
    std::cout << "  other client's longest wait " << gap << " s\n";
    CHECK(gap > 1.7 && gap < 3);   // stalled after 2 s, disconnected after 4 s
}

// With a timed rate nobody waits for a client's ack, so a client that never reads
// must not delay anyone at all, even in the 2 s before it counts as stalled: not
// the ticker, and not another client's control message.
static void test_client_that_never_reads_at_timed_rate() {
    const int timeout = 2;
    TestServer srv("never_reads_timed", timeout, size_t(32) << 20);
    TestClient a(srv.port());
    a.set_rate(10);
    a.play();
    CHECK(wait_until(5, [&] { return a.batches() >= 3; }));

    auto start = test_clock::now();
    Socket silent = connect_with_hello(srv.port(), kRoleClient);
    CHECK(wait_until(1, [&] { return srv.connections() == 2; }));
    size_t a_at_connect = a.batches();

    sleep_s(0.5);   // the silent client's socket is full by now, and it is not yet stalled
    a.set_rate(20);
    CHECK(wait_until(0.5, [&] { return a.state().rate == 20; }));

    CHECK(wait_until(timeout + 11, [&] { return srv.connections() == 1; }));
    double disconnected = since(start);
    std::cout << "  silent client disconnected after " << disconnected << " s\n";
    CHECK(disconnected > timeout - 0.5 && disconnected < timeout + 1);

    size_t a_gone = a.batches();
    CHECK(wait_until(1, [&] { return a.batches() > a_gone; }));
    double gap = longest_gap(a.batch_ends(), a_at_connect - 1);
    std::cout << "  other client's longest wait " << gap << " s\n";
    CHECK(gap < 0.75);
    CHECK(a.batches() > a_at_connect + 2 * size_t(timeout));
}

// A send fails on time when the peer is not reading, and a slow peer that is
// reading gets through a large send that takes longer than the timeout.
static void test_send_timeout() {
    Socket listener;
    uint16_t port = 0;
    std::mt19937 rng{std::random_device{}()};
    for (int attempt = 0; !listener.valid(); ++attempt) {
        port = uint16_t(20000 + rng() % 40000);
        try {
            listener = Socket::listen_tcp("127.0.0.1", port);
        } catch (const NetError&) {
            if (attempt == 20) throw;
        }
    }
    const int timeout = 1;
    Bytes big(size_t(32) << 20);

    // Reads nothing.
    {
        Socket peer = Socket::connect_tcp("127.0.0.1", port, 2000);
        Socket s = listener.accept(nullptr);
        s.set_send_timeout(timeout);
        Socket moved = std::move(s);   // the server moves it after setting the timeout
        auto start = test_clock::now();
        bool threw = false;
        try {
            moved.send_all(big.data(), big.size());
        } catch (const NetError&) {
            threw = true;
        }
        std::cout << "  send to a client not reading failed after " << since(start) << " s\n";
        CHECK(threw);
        CHECK(since(start) > timeout - 0.5 && since(start) < timeout + 1);
    }

    // Reads all of it, at a pace that takes longer than the timeout.
    {
        Socket peer = Socket::connect_tcp("127.0.0.1", port, 2000);
        Socket s = listener.accept(nullptr);
        s.set_send_timeout(timeout);
        size_t got = 0;
        std::thread slow([&] {
            std::vector<uint8_t> buf(size_t(1) << 20);
            try {
                while (got < big.size()) {
                    size_t n = std::min(buf.size(), big.size() - got);
                    if (!peer.recv_exact(buf.data(), n)) break;
                    got += n;
                    sleep_s(0.05);   // 20 MB/s: 1.6 s in all
                }
            } catch (const std::exception&) {
            }
        });
        auto start = test_clock::now();
        bool threw = false;
        try {
            s.send_all(big.data(), big.size());
        } catch (const NetError&) {
            threw = true;
        }
        double took = since(start);
        s.shutdown();
        slow.join();
        CHECK(!threw);
        CHECK(got == big.size());
        CHECK(took > timeout);
    }
}

// Imports a copy of ABR media data if the sample exists on this machine.
static void test_abr_import(const char* sample) {
    if (!sample || !fs::exists(sample)) {
        std::cout << "  (ABR import test skipped: no sample)\n";
        return;
    }
    fs::path root = temp_dir("abr");
    fs::create_directories(root / "GDA");
    fs::copy(sample, root / "GDA" / "series", fs::copy_options::recursive);
    auto ro = ProjectStore::open(root, "GDA/series", false);
    auto times = ro->times();
    CHECK(times.size() == 10);
    CHECK(ro->snapshot(0.5).size() == 4);   // contour + 3 static items
    auto snap = ro->snapshot(1.0);
    // Static items must come out z-negated relative to the files.
    for (auto& s : snap) {
        if (s.key != "KeyData/points") continue;
        std::string meta;
        Bytes data;
        ro->read_item(s.key, s.entry, meta, data);
        std::ifstream in(root / "GDA/series/KeyData/points.bin", std::ios::binary);
        Bytes raw((std::istreambuf_iterator<char>(in)), {});
        CHECK(raw.size() == data.size());
        const float* a = reinterpret_cast<const float*>(raw.data());
        const float* b = reinterpret_cast<const float*>(data.data());
        CHECK(a[0] == b[0] && a[1] == b[1] && a[2] == -b[2]);
    }
    // Taking the writer lock normalizes: static items become timesteps.
    auto w = ProjectStore::open(root, "GDA/series", false);
    CHECK(w->try_lock_writer("test"));
    CHECK(fs::exists(root / "GDA/series/KeyData/points-0.tstep"));
    CHECK(fs::exists(root / "GDA/series/.dm/timeline.log"));
    json fmt = json::parse(std::ifstream(root / "GDA/series/format.json"));
    CHECK(fmt["coordinate_frame"] == "unity-zneg");
    json overall = json::parse(std::ifstream(root / "GDA/series/KeyData/contour.json"));
    CHECK(overall["vectorArrayNames"].size() == 1 && overall["vectorArrayNames"][0] == "Normals");
    w->unlock_writer();
    auto again = ProjectStore::open(root, "GDA/series", false);
    CHECK(again->times() == times);
    fs::remove_all(root);
}

int main(int argc, char** argv) {
    test_codec();
    test_names();
    test_store();
    test_untimed();
    test_stalled_client();
    test_rate_change_during_wait();
    test_control_only_does_not_advance();
    test_client_that_never_reads();
    test_client_that_never_reads_at_timed_rate();
    test_send_timeout();
    // Optional: an ABR media project to import, e.g. .../datasets/GDA/series
    test_abr_import(argc > 1 ? argv[1] : std::getenv("DM_ABR_SAMPLE"));
    if (failures) {
        std::cerr << failures << " check(s) failed\n";
        return 1;
    }
    std::cout << "all tests passed\n";
    return 0;
}
