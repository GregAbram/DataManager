// Unit tests for the core: codec, naming, store, states, and time over real
// sockets. No framework; exits non-zero on failure.
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdlib>
#include <cstdio>
#include <fstream>
#include <iostream>
#include <map>
#include <memory>
#include <mutex>
#include <random>
#include <cstring>
#include <thread>
#include <tuple>
#include <vector>

#include "codec.hpp"
#include "dm/dm.h"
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

// ---------------------------------------------------------------- states and time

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
static const char* const kSecondProject = "Org/Second";

// Hub-level states (SPEC.md 14.3): naming, the current state, DMLink's
// project adding, deletion, and persistence.
// A source switches a key between timed and untimed (SPEC.md 5.8): an untimed
// write drops its timeline, a timed write drops its untimed version, the
// latest kind wins after a reopen.
static void test_switching() {
    fs::path root = temp_dir("switching");
    auto ps = ProjectStore::open(root, "Org/S", true);
    CHECK(ps->try_lock_writer("test"));
    Bytes d = {1, 2, 3}, e = {4, 5, 6, 7};
    auto has = [](const std::vector<SnapshotItem>& snap, const char* key, Hash128* h = nullptr) {
        auto it = std::find_if(snap.begin(), snap.end(), [&](const SnapshotItem& i) { return i.key == key; });
        if (it != snap.end() && h) *h = it->entry.hash;
        return it != snap.end();
    };
    for (double t : {2.0, 4.0}) {
        ps->begin_batch(t);
        ps->stage_item("KeyData/s", meta_for("v", 0, t), d.data(), d.size());
        ps->stage_item("KeyData/other", meta_for("v", 0, t), d.data(), d.size());
        ps->commit_batch();
    }
    CHECK(!has(ps->snapshot(1.0), "KeyData/s"));                // timed: not before its first entry

    bool changed = false;
    std::string err;
    CHECK(ps->put_untimed("KeyData/s", "{}", e.data(), e.size(), &changed, &err) && changed);
    Hash128 h, hu = item_hash("{}", e.data(), e.size());
    for (double t : {1.0, 2.0, 9.0})                            // now at every time
        CHECK(has(ps->snapshot(t), "KeyData/s", &h) && h == hu);
    CHECK(ps->item_times("KeyData/s").empty());
    CHECK(!fs::exists(root / "Org/S/KeyData/s-2.tstep") && !fs::exists(root / "Org/S/KeyData/s.json"));
    CHECK(ps->times() == std::vector<double>({2.0, 4.0}));     // KeyData/other keeps them
    {
        auto re = ProjectStore::open(root, "Org/S", false);
        CHECK(re->item_times("KeyData/s").empty() && has(re->snapshot(1.0), "KeyData/s"));
    }

    ps->begin_batch(3.0);                                       // back to timed
    ps->stage_item("KeyData/s", meta_for("v", 0, 3), d.data(), d.size());
    ps->commit_batch();
    CHECK(!has(ps->snapshot(1.0), "KeyData/s") && has(ps->snapshot(3.0), "KeyData/s"));
    CHECK(ps->item_times("KeyData/s") == std::vector<double>({3.0}));
    CHECK(!fs::exists(root / "Org/S/KeyData/s.u.bin"));
    ps->unlock_writer();
    auto re = ProjectStore::open(root, "Org/S", false);
    CHECK(!has(re->snapshot(1.0), "KeyData/s") && re->item_times("KeyData/s") == std::vector<double>({3.0}));
}

static void test_states() {
    fs::path root = temp_dir("states");
    {
        HubOptions ho;
        ho.store_root = root;
        Hub hub(ho);
        std::string err;
        CHECK(hub.current_state().empty());
        CHECK(!hub.save_state("a/b", "{}", err));
        CHECK(!hub.save_state(".hidden", "{}", err));
        CHECK(!hub.save_state("a", "[1]", err));          // not an object
        CHECK(!hub.save_state("a", "{oops", err));
        CHECK(hub.save_state("a", R"({"data":[],"abr":{}})", err));
        CHECK(hub.current_state() == "a");
        CHECK(hub.states() == std::vector<std::string>({"a"}));
        CHECK(json::parse(hub.state_json("a"))["abr"].is_object());

        hub.add_project_to_state("Org-P", "Org/P");
        CHECK(hub.current_state() == "a");                  // there was one already
        json b = json::parse(hub.state_json("Org-P"));
        CHECK(b["data"] == json::array({"Org/P/*"}));
        CHECK(!b.contains("abr"));
        hub.add_project_to_state("Org-P", "Org/P");         // already there: unchanged
        hub.add_project_to_state("Org-P", "Org/Q");
        CHECK(json::parse(hub.state_json("Org-P"))["data"] == json::array({"Org/P/*", "Org/Q/*"}));

        CHECK(!hub.delete_state("a", err));                 // current
        CHECK(hub.set_current_state("Org-P", err));
        CHECK(!hub.set_current_state("nope", err));
        CHECK(hub.delete_state("a", err));
        CHECK(hub.state_json("a").empty());
        CHECK(hub.states() == std::vector<std::string>({"Org-P"}));

        // Addresses split at the project, whatever the depth of the item name.
        hub.store("Org/P", true);
        std::string p, k;
        CHECK(hub.split_address("Org/P/KeyData/x/y", p, k) && p == "Org/P" && k == "KeyData/x/y");
        CHECK(!hub.split_address("Org/Nope/KeyData/x", p, k));
    }
    {
        HubOptions ho;
        ho.store_root = root;
        Hub hub(ho);
        CHECK(hub.current_state() == "Org-P");              // persisted
        CHECK(list_projects(root) == std::vector<std::string>({"Org/P"}) || list_projects(root).empty());
        // A store with no state: DMLink's first write makes its state current.
        fs::path root2 = temp_dir("states2");
        HubOptions h2;
        h2.store_root = root2;
        Hub fresh(h2);
        fresh.add_project_to_state("Org-Q", "Org/Q");
        CHECK(fresh.current_state() == "Org-Q");
        fs::remove_all(root2);
    }
    fs::remove_all(root);
}

static void write_steps(const fs::path& root, const std::string& project, const std::string& key,
                        const std::vector<double>& times, size_t big_item = 0) {
    auto ps = ProjectStore::open(root, project, true);
    CHECK(ps->try_lock_writer("test"));
    for (double t : times) {
        Bytes d = {uint8_t(t), 2, 3, 4};
        ps->begin_batch(t);
        ps->stage_item(key, meta_for("v", 0, t + 1), d.data(), d.size());
        if (t == times.front() && big_item) {
            Bytes big(big_item);
            ps->stage_item("KeyData/big", meta_for("v", 0, 1), big.data(), big.size());
        }
        ps->commit_batch();
    }
    ps->unlock_writer();
}

static Hash128 step_hash(double t) {
    Bytes d = {uint8_t(t), 2, 3, 4};
    return item_hash(meta_for("v", 0, t + 1), d.data(), d.size());
}

// A DataManager on a free local port. Project Org/Paced has KeyData/a at times
// 0..3 (and a big item at 0 that overfills socket buffers); Org/Second has
// KeyData/b at 0.5 and 7. The current state "paced" shows Org/Paced.
class TestServer {
public:
    explicit TestServer(const std::string& name, int send_timeout_seconds = 15, size_t big_item = 0,
                        bool with_state = true)
        : root_(temp_dir(name)) {
        write_steps(root_, kPacedProject, "KeyData/a", {0, 1, 2, 3}, big_item);
        write_steps(root_, kSecondProject, "KeyData/b", {0.5, 7});

        HubOptions ho;
        ho.store_root = root_;
        hub_ = std::make_unique<Hub>(ho);
        std::string err;
        if (with_state) CHECK(hub_->save_state("paced", R"({"data":["Org/Paced/*"]})", err));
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
    Hub& hub() { return *hub_; }

private:
    fs::path root_;
    std::unique_ptr<Hub> hub_;
    std::unique_ptr<Server> server_;
};

static Bytes string_list(const std::vector<std::string>& v) {
    Writer w;
    w.u32(uint32_t(v.size()));
    for (auto& s : v) w.str(s);
    return w.buf;
}

static const std::vector<std::string> kPacedItems = {"Org/Paced/*"};

static Socket connect_with_hello(uint16_t port, uint8_t role, const std::string& state = "",
                                 const std::vector<std::string>& items = kPacedItems) {
    Socket s = Socket::connect_tcp("127.0.0.1", port, 2000);
    Hello h;
    h.role = role;
    h.peer_name = "unit_tests";
    h.state = state;
    send_frame(s, kHello, encode_hello(h));
    if (role == kRoleClient && !items.empty()) send_frame(s, kSetItems, string_list(items));
    return s;
}

// Reads everything and acks every batch, until told to hold its acks.
class TestClient {
public:
    TestClient(uint16_t port, uint8_t role = kRoleClient, const std::string& state = "",
               const std::vector<std::string>& items = kPacedItems)
        : sock_(connect_with_hello(port, role, state, items)) {
        reader_ = std::thread([this] { read_loop(); });
    }
    ~TestClient() {
        sock_.shutdown();
        reader_.join();
    }

    void set_items(const std::vector<std::string>& v) { send(kSetItems, string_list(v)); }
    void move_to(double t) {
        Writer w;
        w.f64(t);
        send(kMoveTo, w.buf);
    }
    void sweep(double t0, double t1, uint32_t k, double j, uint8_t mode) {
        Writer w;
        w.f64(t0);
        w.f64(t1);
        w.u32(k);
        w.f64(j);
        w.u8(mode);
        send(kSweep, w.buf);
    }
    void set_state(const std::string& name) {
        Writer w;
        w.str(name);
        send(kSetState, w.buf);
    }
    void save_state(const std::string& name, const std::string& text) {
        Writer w;
        w.u64(++request_);
        w.str(name);
        w.str(text);
        send(kSaveState, w.buf);
    }
    void get_time_range(const std::vector<std::string>& v) {
        Writer w;
        w.u64(++request_);
        Bytes l = string_list(v);
        w.raw(l.data(), l.size());
        send(kGetTimeRange, w.buf);
    }
    void put(const std::string& key, const Bytes& data) {
        Writer w;
        w.u64(++request_);
        w.str(key);
        w.u32(2);
        w.raw("{}", 2);
        w.u64(data.size());
        w.raw(data.data(), data.size());
        send(kPut, w.buf);
    }

    void request(uint16_t type, const Bytes& payload) { send(type, payload); }
    // Waits up to 5 s for the next reply of a type (INFO, VALUES).
    bool next_reply(uint16_t type, Bytes& out) {
        for (int i = 0; i < 500; ++i) {
            {
                std::lock_guard<std::mutex> lk(mu_);
                auto& q = replies_[type];
                if (!q.empty()) {
                    out = q.front();
                    q.erase(q.begin());
                    return true;
                }
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        }
        return false;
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
    std::vector<double> batch_times() {
        std::lock_guard<std::mutex> lk(mu_);
        return batch_times_;
    }
    size_t time_state_count() {
        std::lock_guard<std::mutex> lk(mu_);
        return time_states_;
    }
    double time() {
        std::lock_guard<std::mutex> lk(mu_);
        return time_;
    }
    bool sweeping() {
        std::lock_guard<std::mutex> lk(mu_);
        return sweeping_;
    }
    std::string state_name() {
        std::lock_guard<std::mutex> lk(mu_);
        return state_name_;
    }
    std::map<std::string, Hash128> manifest() {   // of the last batch
        std::lock_guard<std::mutex> lk(mu_);
        return manifest_;
    }
    std::vector<std::pair<std::string, Hash128>> items_received() {
        std::lock_guard<std::mutex> lk(mu_);
        return items_;
    }
    std::vector<double> notices() {
        std::lock_guard<std::mutex> lk(mu_);
        return notices_;
    }
    std::vector<double> range() {
        std::lock_guard<std::mutex> lk(mu_);
        return range_;
    }
    std::vector<int> stored() {   // PUT_STORED statuses
        std::lock_guard<std::mutex> lk(mu_);
        return stored_;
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
            std::map<std::string, Hash128> building;
            double building_t = 0;
            while (recv_frame(sock_, f)) {
                decode_payload(f);
                Reader r(f.payload);
                std::lock_guard<std::mutex> lk(mu_);
                switch (f.type) {
                case kTimeState:
                    time_ = r.f64();
                    sweeping_ = r.u8() != 0;
                    ++time_states_;
                    break;
                case kState: state_name_ = r.str(); break;
                case kDataNotice: notices_.push_back(r.f64()); break;
                case kTimeRange: {
                    r.u64();
                    range_.clear();
                    range_.push_back(r.f64());
                    range_.push_back(r.f64());
                    uint32_t n = r.u32();
                    for (uint32_t i = 0; i < n; ++i) range_.push_back(r.f64());
                    break;
                }
                case kPutStored:
                    r.u64();
                    stored_.push_back(r.u16());
                    break;
                case kInfo:
                case kValues: replies_[f.type].push_back(f.payload); break;
                case kBatchBegin:
                    r.u64();
                    building_t = r.f64();
                    building.clear();
                    break;
                case kManifest: {
                    uint32_t n = r.u32();
                    for (uint32_t i = 0; i < n; ++i) {
                        std::string k = r.str();
                        building[k] = r.hash();
                    }
                    break;
                }
                case kItem: {
                    ItemBody b = decode_client_item(f.payload);
                    items_.push_back({b.key, b.hash});
                    break;
                }
                case kBatchEnd: {
                    uint64_t id = r.u64();
                    manifest_ = building;
                    batch_times_.push_back(building_t);
                    batch_ends_.push_back(test_clock::now());
                    if (holding_) held_batch_ = id;
                    else {
                        Writer w;
                        w.u64(id);
                        w.u32(0);
                        send_frame(sock_, kBatchAck, w.buf, &send_mu_);
                    }
                    break;
                }
                default: break;
                }
            }
        } catch (const std::exception&) {
            // Closed by the destructor or the server; the checks see it stop.
        }
    }

    Socket sock_;
    std::mutex send_mu_;
    std::mutex mu_;
    uint64_t request_ = 0;
    bool holding_ = false;
    uint64_t held_batch_ = 0;
    std::vector<test_clock::time_point> batch_ends_;
    std::vector<double> batch_times_;
    std::map<std::string, Hash128> manifest_;
    std::vector<std::pair<std::string, Hash128>> items_;
    std::vector<double> notices_, range_;
    std::vector<int> stored_;
    std::map<uint16_t, std::vector<Bytes>> replies_;
    size_t time_states_ = 0;
    double time_ = kNoTime;
    bool sweeping_ = false;
    std::string state_name_;
    std::thread reader_;
};

// A source writing one project, for live-data tests.
class TestSource {
public:
    TestSource(uint16_t port, const std::string& project, const std::string& state)
        : sock_(Socket::connect_tcp("127.0.0.1", port, 2000)) {
        Hello h;
        h.role = kRoleSource;
        h.peer_name = "unit_tests";
        h.project = project;
        h.state = state;
        send_frame(sock_, kHello, encode_hello(h));
        Frame f;
        CHECK(recv_frame(sock_, f) && f.type == kWelcome);
    }
    bool write(double t, const std::string& key, uint8_t v) {
        Writer b;
        b.u64(++seq_);
        b.f64(t);
        send_frame(sock_, kSrcBatchBegin, b.buf);
        Bytes d = {v, 2, 3, 4};
        send_frame(sock_, kSrcItem, encode_src_item(key, meta_for("v", 0, 1), d.data(), d.size()));
        Writer e;
        e.u64(seq_);
        send_frame(sock_, kSrcBatchEnd, e.buf);
        Frame f;
        if (!recv_frame(sock_, f) || f.type != kBatchStored) return false;
        Reader r(f.payload);
        r.u64();
        return r.u16() == 0;
    }

private:
    Socket sock_;
    uint64_t seq_ = 0;
};

// The longest time without a batch, from batch `from` on.
static double longest_gap(const std::vector<test_clock::time_point>& ends, size_t from) {
    double gap = 0;
    for (size_t i = from + 1; i < ends.size(); ++i)
        gap = std::max(gap, std::chrono::duration<double>(ends[i] - ends[i - 1]).count());
    return gap;
}

// A state starts at the newest time of its data; moves show sample-and-hold
// versions, and nothing before an item's first timestep.
static void test_move_to() {
    TestServer srv("move");
    TestClient a(srv.port());
    CHECK(wait_until(2, [&] { return a.batches() >= 1; }));
    CHECK(a.batch_times().front() == 3);
    CHECK(a.state_name() == "paced");
    CHECK(a.manifest().count("Org/Paced/KeyData/a") == 1);
    CHECK(a.manifest().count("Org/Paced/KeyData/big") == 0);   // no big item in this server

    a.move_to(1.5);
    CHECK(wait_until(1, [&] { return a.batches() >= 2; }));
    CHECK(a.batch_times().back() == 1.5);
    CHECK(a.manifest()["Org/Paced/KeyData/a"] == step_hash(1));
    CHECK(wait_until(1, [&] { return a.time() == 1.5 && !a.sweeping(); }));

    a.move_to(-1);
    CHECK(wait_until(1, [&] { return a.batches() >= 3; }));
    CHECK(a.manifest().empty());

    // Moving to the same time again changes nothing and sends nothing.
    size_t n = a.batches();
    a.move_to(-1);
    sleep_s(0.2);
    CHECK(a.batches() == n);
}

// Sweeps visit every interval, in each mode, at the requested rate.
static void test_sweeps() {
    TestServer srv("sweeps");
    TestClient a(srv.port());
    CHECK(wait_until(2, [&] { return a.batches() >= 1; }));

    size_t from = a.batches();
    auto start = test_clock::now();
    a.sweep(0, 3, 6, 10, kSweepStop);
    CHECK(wait_until(3, [&] { return a.batches() >= from + 7 && !a.sweeping(); }));
    double took = since(start);
    auto times = a.batch_times();
    std::vector<double> got(times.begin() + long(from), times.end());
    CHECK(got == std::vector<double>({0, 0.5, 1, 1.5, 2, 2.5, 3}));
    CHECK(took > 0.55);                // 6 intervals at 10 per second
    CHECK(a.time() == 3);
    sleep_s(0.3);
    CHECK(a.batches() == from + 7);    // stopped

    from = a.batches();
    a.sweep(0, 1, 2, 0, kSweepBounce);
    CHECK(wait_until(2, [&] { return a.batches() >= from + 7; }));
    a.move_to(0);                      // ends the sweep
    times = a.batch_times();
    got.assign(times.begin() + long(from), times.begin() + long(from) + 7);
    CHECK(got == std::vector<double>({0, 0.5, 1, 0.5, 0, 0.5, 1}));
    CHECK(wait_until(1, [&] { return !a.sweeping(); }));
    a.move_to(2);   // so the loop's first position is a change
    CHECK(wait_until(1, [&] { return a.batch_times().back() == 2; }));

    from = a.batches();
    a.sweep(0, 1, 2, 0, kSweepLoop);
    CHECK(wait_until(2, [&] { return a.batches() >= from + 5; }));
    a.move_to(0);
    times = a.batch_times();
    got.assign(times.begin() + long(from), times.begin() + long(from) + 5);
    CHECK(got == std::vector<double>({0, 0.5, 1, 0, 0.5}));
}

// Every client ready: a client that stops acking holds the others for about 2 s,
// until it counts as stalled; it gets the current time when it acks.
static void test_stalled_client() {
    TestServer srv("stalled");
    TestClient a(srv.port()), b(srv.port());
    CHECK(wait_until(2, [&] { return a.batches() >= 1 && b.batches() >= 1; }));
    a.sweep(0, 3, 3000, 0, kSweepLoop);
    CHECK(wait_until(2, [&] { return a.batches() >= 5 && b.batches() >= 5; }));

    b.hold_acks();
    CHECK(wait_until(2, [&] { return b.has_held_batch(); }));
    sleep_s(1);   // well inside the pause; anything already sent has arrived
    size_t a_before = a.batches(), b_batches = b.batches(), b_times = b.time_state_count();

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
    CHECK(b.time_state_count() == b_times);   // not sent TIME_STATE while stalled

    // A stop it did not hear about reaches it as soon as it acks.
    CHECK(b.sweeping());
    a.move_to(1);
    CHECK(wait_until(1, [&] { return !a.sweeping(); }));
    sleep_s(0.1);
    CHECK(b.sweeping());
    b.release_acks();
    CHECK(wait_until(1, [&] { return !b.sweeping() && b.time() == 1; }));

    // Both are paced together again, and see every interval.
    size_t a_again = a.batches(), b_again = b.batches();
    a.sweep(0, 3, 30, 0, kSweepStop);
    CHECK(wait_until(3, [&] { return a.batches() >= a_again + 31 && b.batches() >= b_again + 31; }));
    auto at = a.batch_times(), bt = b.batch_times();
    CHECK(std::vector<double>(at.end() - 31, at.end()) == std::vector<double>(bt.end() - 31, bt.end()));
}

// A new connection doesn't hold anyone up until it has acknowledged its first
// batch.
static void test_joining_and_leaving() {
    TestServer srv("joining");
    TestClient a(srv.port());
    CHECK(wait_until(2, [&] { return a.batches() >= 1; }));
    {
        TestClient b(srv.port());
        b.hold_acks();   // never acks its first batch
        CHECK(wait_until(2, [&] { return b.has_held_batch(); }));
        size_t from = a.batches();
        a.sweep(0, 3, 3000, 0, kSweepLoop);
        CHECK(wait_until(0.5, [&] { return a.batches() > from + 20; }));
        a.move_to(0);
    }
}

// A sweep continues when the client that started it leaves, and stops when
// the state's last client does.
static void test_sweep_stops_with_last_client() {
    TestServer srv("last_client");
    {
        TestClient a(srv.port());
        CHECK(wait_until(2, [&] { return a.batches() >= 1; }));
        a.sweep(0, 3, 3000, 0, kSweepLoop);
        CHECK(wait_until(1, [&] { return a.sweeping(); }));
    }
    CHECK(wait_until(1, [&] { return srv.connections() == 0; }));
    CHECK(wait_until(1, [&] { return !srv.hub().clock("paced")->sweeping(); }));
}

// Items from several projects, Save As moving clients on the current state,
// each state with its own clock, and switching keeping what the client holds.
static void test_projects_and_states() {
    TestServer srv("projects");
    TestClient a(srv.port(), kRoleClient, "", {"Org/Paced/KeyData/a", "Org/Second/*"});
    CHECK(wait_until(2, [&] { return a.batches() >= 1; }));
    CHECK(a.batch_times().front() == 7);   // the newest of either project
    auto m = a.manifest();
    CHECK(m.size() == 2 && m.count("Org/Paced/KeyData/a") && m.count("Org/Second/KeyData/b"));

    TestClient pinned(srv.port(), kRoleClient, "paced");   // names its state
    CHECK(wait_until(2, [&] { return pinned.batches() >= 1; }));

    a.move_to(3);
    CHECK(wait_until(1, [&] { return a.batch_times().back() == 3; }));
    size_t items_before = a.items_received().size(), batches_before = a.batches();
    a.save_state("copy", R"({"data":["Org/Paced/*"]})");
    CHECK(wait_until(1, [&] { return a.state_name() == "copy" && a.stored() == std::vector<int>({0}); }));
    CHECK(srv.hub().current_state() == "copy");
    CHECK(srv.hub().clock("copy")->time() == 3);   // the time it was saved from
    sleep_s(0.2);
    CHECK(a.items_received().size() == items_before);   // already holds everything at 3
    CHECK(a.batches() == batches_before);
    CHECK(pinned.state_name() == "paced");              // named its state: stays

    a.move_to(0);
    CHECK(wait_until(1, [&] { return a.batch_times().back() == 0; }));
    CHECK(srv.hub().clock("paced")->time() == 3);       // its own clock
    CHECK(pinned.batch_times().back() == 3);
    CHECK(a.items_received().back().second == step_hash(0));

    // Switching back: the paced clock's time, and what it lacks there (it holds
    // a at 0, and b doesn't exist before 0.5).
    size_t got = a.items_received().size();
    a.set_state("paced");
    CHECK(wait_until(1, [&] { return a.state_name() == "paced" && a.batch_times().back() == 3; }));
    auto recv = a.items_received();
    CHECK(recv.size() == got + 2);
}

// Time ranges, data notices, live writes at the current time, and DMLink's
// source state.
static void test_ranges_and_live_data() {
    TestServer srv("live");
    TestClient a(srv.port());
    CHECK(wait_until(2, [&] { return a.batches() >= 1; }));
    a.get_time_range({"Org/Paced/*", "Org/Second/KeyData/b"});
    CHECK(wait_until(1, [&] { return !a.range().empty(); }));
    CHECK(a.range() == std::vector<double>({0, 7, 0, 0.5, 1, 2, 3, 7}));

    TestSource src(srv.port(), kPacedProject, "live");
    CHECK(json::parse(srv.hub().state_json("live"))["data"] == json::array({"Org/Paced/*"}));
    CHECK(srv.hub().current_state() == "paced");   // there was one already

    CHECK(src.write(10, "KeyData/a", 10));
    CHECK(wait_until(1, [&] { return a.notices() == std::vector<double>({10}); }));
    sleep_s(0.1);
    CHECK(a.batch_times().back() == 3);            // the client decides whether to follow

    a.move_to(10);
    CHECK(wait_until(1, [&] { return a.batch_times().back() == 10; }));
    size_t n = a.batches();
    CHECK(src.write(10, "KeyData/a", 11));          // a new version at the current time
    CHECK(wait_until(1, [&] { return a.batches() > n; }));
    Bytes d = {11, 2, 3, 4};
    CHECK(a.manifest()["Org/Paced/KeyData/a"] == item_hash(meta_for("v", 0, 1), d.data(), d.size()));
    CHECK(a.notices().size() == 1);                 // nothing newer than 10
}

// Before any state exists, clients still choose items and move through time,
// together, on an unnamed clock; the first state saved takes them along.
static void test_no_state_yet() {
    TestServer srv("no_state", 15, 0, false);
    TestClient a(srv.port()), b(srv.port());
    CHECK(wait_until(2, [&] { return a.batches() >= 1 && b.batches() >= 1; }));
    CHECK(a.state_name().empty() && a.batch_times().back() == 3);
    a.move_to(1);
    CHECK(wait_until(1, [&] { return b.batch_times().back() == 1; }));
    std::string err;
    CHECK(srv.hub().save_state("first", R"({"data":["Org/Paced/*"]})", err));
    CHECK(wait_until(1, [&] { return a.state_name() == "first" && b.state_name() == "first"; }));
    CHECK(srv.hub().clock("first")->time() == 1);   // from the unnamed clock
}

// VisAssets are stored once for every state; clients write nothing else.
static void test_visassets() {
    TestServer srv("visassets");
    TestClient writer(srv.port(), kRoleControl);
    TestClient reader(srv.port(), kRoleClient, "", {"Org/Paced/*", "VisAsset/*"});
    CHECK(wait_until(2, [&] { return reader.batches() >= 1; }));
    writer.put("VisAsset/0a1b", {1, 2, 3});
    writer.put("KeyData/x", {1});
    CHECK(wait_until(1, [&] { return writer.stored().size() == 2; }));
    CHECK(writer.stored() == std::vector<int>({0, 1}));
    CHECK(wait_until(1, [&] { return reader.manifest().count("VisAsset/0a1b") == 1; }));
    TestClient other(srv.port(), kRoleClient, "", {"VisAsset/0a1b"});
    CHECK(wait_until(1, [&] { return other.manifest().count("VisAsset/0a1b") == 1; }));
}

// A client that says HELLO and never reads fills its socket. It never acked a
// batch, so it holds nobody up, and it is disconnected when the send times out.
static void test_client_that_never_reads() {
    CHECK(ServerOptions{}.send_timeout_seconds == 15);
    const int timeout = 4;
    TestServer srv("never_reads", timeout, size_t(32) << 20);
    TestClient a(srv.port());
    CHECK(wait_until(5, [&] { return a.batches() >= 1; }));
    a.sweep(0, 3, 3000, 0, kSweepLoop);
    CHECK(wait_until(5, [&] { return a.batches() >= 5; }));
    CHECK(srv.connections() == 1);

    auto start = test_clock::now();
    Socket silent = connect_with_hello(srv.port(), kRoleClient);
    CHECK(wait_until(1, [&] { return srv.connections() == 2; }));
    size_t a_at_connect = a.batches();

    sleep_s(0.5);   // the silent client's socket is full by now
    a.sweep(0, 3, 3000, 0, kSweepBounce);   // a command is not held up by it
    CHECK(wait_until(0.5, [&] { return a.time_state_count() > 0 && a.sweeping(); }));

    CHECK(wait_until(timeout + 11, [&] { return srv.connections() == 1; }));
    double disconnected = since(start);
    std::cout << "  silent client disconnected after " << disconnected << " s\n";
    CHECK(disconnected > timeout - 0.5 && disconnected < timeout + 1);

    double gap = longest_gap(a.batch_ends(), a_at_connect - 1);
    std::cout << "  other client's longest wait " << gap << " s\n";
    CHECK(gap < 0.75);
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


// ------------------------------------------------------------ data access (SPEC.md 17)

// A KeyData of two triangles over four points, with a scalar and a vector
// array whose values are set by `k`: temp = 10k + i, vel = (i, k, -i).
static void access_item(float k, std::string& meta, Bytes& data) {
    meta = json({{"meshTopology", 0}, {"num_points", 4}, {"num_cells", 2}, {"num_cell_indices", 8},
                 {"scalarArrayNames", {"temp"}}, {"scalarMins", {0}}, {"scalarMaxes", {50}},
                 {"vectorArrayNames", {"vel"}},
                 {"bounds", {{"m_Center", {{"x", 0.5}, {"y", 0.5}, {"z", 2.0}}},
                             {"m_Extent", {{"x", 0.5}, {"y", 0.5}, {"z", 0.0}}}}}})
               .dump();
    Writer w;
    const float pos[4][3] = {{0, 0, 2}, {1, 0, 2}, {1, 1, 2}, {0, 1, 2}};
    for (auto& p : pos)
        for (float c : p) w.raw(&c, 4);
    for (int32_t c : {3, 0, 1, 2, 3, 0, 2, 3}) w.i32(c);
    for (int i = 0; i < 4; ++i) {
        float v = 10 * k + float(i);
        w.raw(&v, 4);
    }
    for (int i = 0; i < 4; ++i) {
        float v[3] = {float(i), k, -float(i)};
        w.raw(v, 12);
    }
    data = w.buf;
}

// Org/Access: KeyData/tri at times 0 (k = 1) and 1 (k = 2), absent from 3;
// KeyData/pts, points with no cells, at 0; Colormap/temp untimed.
static void write_access_project(const fs::path& root, Hash128& h0, Hash128& h1) {
    auto ps = ProjectStore::open(root, "Org/Access", true);
    CHECK(ps->try_lock_writer("test"));
    std::string meta;
    Bytes data;
    access_item(1, meta, data);
    h0 = item_hash(meta, data.data(), data.size());
    ps->begin_batch(0);
    ps->stage_item("KeyData/tri", meta, data.data(), data.size());
    std::string pm = json({{"meshTopology", 5}, {"num_points", 2}, {"num_cells", 0}, {"num_cell_indices", 0},
                           {"scalarArrayNames", {"s"}}, {"vectorArrayNames", json::array()}})
                         .dump();
    Bytes pd(4 * (6 + 2), 0);
    ps->stage_item("KeyData/pts", pm, pd.data(), pd.size());
    ps->commit_batch();
    access_item(2, meta, data);
    h1 = item_hash(meta, data.data(), data.size());
    ps->begin_batch(1);
    ps->stage_item("KeyData/tri", meta, data.data(), data.size());
    ps->commit_batch();
    ps->begin_batch(3);
    ps->stage_remove("KeyData/tri");
    ps->commit_batch();
    ps->unlock_writer();
    Bytes cm = {1, 2, 3};
    bool changed = false;
    std::string err;
    CHECK(ps->put_untimed("Colormap/temp", "{}", cm.data(), cm.size(), &changed, &err));
}

struct InfoReply {
    std::string key;
    double t = 0;
    int status = -1;
    Hash128 hash;
    uint64_t length = 0;
    std::string meta;
};

static Bytes info_request(uint64_t id, const std::vector<std::tuple<std::string, double, Hash128>>& items) {
    Writer w;
    w.u64(id);
    w.u32(uint32_t(items.size()));
    for (auto& it : items) {
        w.str(std::get<0>(it));
        w.f64(std::get<1>(it));
        w.hash(std::get<2>(it));
    }
    return w.buf;
}

static std::vector<InfoReply> parse_info(const Bytes& b, uint64_t& id) {
    Reader r(b);
    id = r.u64();
    std::vector<InfoReply> out(r.u32());
    for (auto& i : out) {
        i.key = r.str();
        i.t = r.f64();
        i.status = r.u8();
        i.hash = r.hash();
        i.length = r.u64();
        i.meta = r.str();
    }
    CHECK(r.remaining() == 0);
    return out;
}

struct ValuesReply {
    uint64_t id = 0;
    int status = -1;
    Hash128 hash;
    bool all = false;
    uint32_t n = 0;
    std::vector<uint32_t> points;
    std::map<std::string, std::pair<int, std::vector<float>>> arrays;   // components, values
};

static Bytes values_request(uint64_t id, const std::string& key, double t, const Hash128& h,
                            const std::vector<std::string>& names, uint8_t select,
                            const std::vector<uint32_t>& indices) {
    Writer w;
    w.u64(id);
    w.str(key);
    w.f64(t);
    w.hash(h);
    w.u32(uint32_t(names.size()));
    for (auto& n : names) w.str(n);
    w.u8(select);
    w.u32(uint32_t(indices.size()));
    for (uint32_t i : indices) w.u32(i);
    return w.buf;
}

static ValuesReply parse_values(const Bytes& b) {
    Reader r(b);
    ValuesReply v;
    v.id = r.u64();
    v.status = r.u8();
    v.hash = r.hash();
    v.all = r.u8() != 0;
    v.n = r.u32();
    if (!v.all)
        for (uint32_t i = 0; i < v.n; ++i) v.points.push_back(r.u32());
    uint32_t na = r.u32();
    for (uint32_t a = 0; a < na; ++a) {
        std::string name = r.str();
        int comps = r.u8();
        std::vector<float> f(size_t(comps) * v.n);
        std::memcpy(f.data(), r.take(f.size() * 4), f.size() * 4);
        v.arrays[name] = {comps, f};
    }
    CHECK(r.remaining() == 0);
    return v;
}

class CaptureSink : public Sink {
public:
    void send(uint16_t type, uint16_t, const Bytes& payload) override {
        std::lock_guard<std::mutex> lk(mu_);
        frames_.push_back({type, payload});
    }
    void close() override {}
    std::vector<std::pair<uint16_t, Bytes>> frames() {
        std::lock_guard<std::mutex> lk(mu_);
        return frames_;
    }

private:
    std::mutex mu_;
    std::vector<std::pair<uint16_t, Bytes>> frames_;
};

static void test_data_access() {
    fs::path root = temp_dir("access");
    Hash128 h0, h1, other;
    write_access_project(root, h0, h1);
    other.b[0] = 0x5a;
    const std::string tri = "Org/Access/KeyData/tri";
    {
        HubOptions ho;
        ho.store_root = root;
        Hub hub(ho);
        uint64_t id = 0;

        // Info: the version in effect at a time, its header, and each status.
        auto info = parse_info(hub.answer_info(info_request(7, {
            {tri, 0.5, Hash128{}},                   // k = 1, in effect from 0
            {tri, 1, h1},                            // the hash picked
            {tri, 1, h0},                            // changed since
            {tri, -1, Hash128{}},                    // before its first entry
            {tri, 5, Hash128{}},                     // removed at 3
            {"Org/Access/KeyData/nope", 0, Hash128{}},
            {"Org/Nope/KeyData/tri", 0, Hash128{}},
            {"Org/Access/Colormap/temp", kNoTime, Hash128{}},   // untimed
            {tri, kNoTime, Hash128{}},               // timed, asked with no time
        })), id);
        CHECK(id == 7 && info.size() == 9);
        CHECK(info[0].status == kDataOk && info[0].hash == h0 && info[0].key == tri && info[0].t == 0.5);
        json m = json::parse(info[0].meta);
        CHECK(m["scalarArrayNames"] == json::array({"temp"}) && m["num_points"] == 4);
        CHECK(!m.contains("dm_hash") && !m.contains("dm_time"));
        CHECK(info[0].length == 4 * (12 + 8 + 4 + 12));
        CHECK(info[1].status == kDataOk && info[1].hash == h1);
        CHECK(info[2].status == kDataChanged && info[2].meta.empty());
        CHECK(info[3].status == kDataAbsent);
        CHECK(info[4].status == kDataAbsent);
        CHECK(info[5].status == kDataNoItem);
        CHECK(info[6].status == kDataNoItem);
        CHECK(info[7].status == kDataOk && info[7].meta == "{}");
        CHECK(info[8].status == kDataAbsent);

        // Values at listed points, in the order asked, with positions.
        auto v = parse_values(hub.answer_values(values_request(9, tri, 1, h1, {"temp", "vel", "@position"},
                                                               kSelectPoints, {3, 1})));
        CHECK(v.id == 9 && v.status == kDataOk && v.hash == h1 && !v.all && v.n == 2);
        CHECK(v.points == std::vector<uint32_t>({3, 1}));
        CHECK(v.arrays["temp"] == std::make_pair(1, std::vector<float>({23, 21})));
        CHECK(v.arrays["vel"] == std::make_pair(3, std::vector<float>({3, 2, -3, 1, 2, -1})));
        CHECK(v.arrays["@position"] == std::make_pair(3, std::vector<float>({0, 1, 2, 1, 0, 2})));

        // Every point of the listed cells, in order.
        v = parse_values(hub.answer_values(values_request(10, tri, 0, Hash128{}, {"temp"}, kSelectCells, {1, 0})));
        CHECK(v.status == kDataOk && v.points == std::vector<uint32_t>({0, 2, 3, 0, 1, 2}));
        CHECK(v.arrays["temp"].second == std::vector<float>({10, 12, 13, 10, 11, 12}));

        // All points: no index list.
        v = parse_values(hub.answer_values(values_request(11, tri, 0, Hash128{}, {"vel"}, kSelectAll, {})));
        CHECK(v.status == kDataOk && v.all && v.n == 4 && v.points.empty());
        CHECK(v.arrays["vel"].second.size() == 12 && v.arrays["vel"].second[4] == 1);

        // Refusals.
        auto status = [&](const Bytes& req) { return parse_values(hub.answer_values(req)).status; };
        CHECK(status(values_request(1, tri, 1, h0, {"temp"}, kSelectPoints, {0})) == kDataChanged);
        CHECK(status(values_request(1, tri, 5, Hash128{}, {"temp"}, kSelectPoints, {0})) == kDataAbsent);
        CHECK(status(values_request(1, tri, 1, Hash128{}, {"nope"}, kSelectPoints, {0})) == kDataBadRequest);
        CHECK(status(values_request(1, tri, 1, Hash128{}, {"temp"}, kSelectPoints, {4})) == kDataBadRequest);
        CHECK(status(values_request(1, tri, 1, Hash128{}, {"temp"}, kSelectCells, {2})) == kDataBadRequest);
        CHECK(status(values_request(1, tri, 1, Hash128{}, {"temp"}, 9, {})) == kDataBadRequest);
        CHECK(status(values_request(1, "Org/Access/KeyData/pts", 0, Hash128{}, {"s"}, kSelectCells, {0})) ==
              kDataBadRequest);
        CHECK(status(values_request(1, "Org/Access/Colormap/temp", kNoTime, Hash128{}, {"temp"}, kSelectAll, {})) ==
              kDataBadRequest);
        auto failed = parse_values(hub.answer_values(values_request(3, tri, 1, Hash128{}, {"nope"}, kSelectAll, {})));
        CHECK(failed.id == 3 && failed.n == 0 && failed.arrays.empty());
        // A malformed request is a protocol error, as for any message.
        bool threw = false;
        try {
            hub.answer_values(Bytes{1, 2, 3});
        } catch (const ProtocolError&) {
            threw = true;
        }
        CHECK(threw);

        // In-process: WELCOME announces data access; requests go through on_frame.
        auto sink = std::make_shared<CaptureSink>();
        Hello hello;
        hello.peer_name = "in-process";
        Hub::Rejection rej;
        auto session = hub.accept_client(sink, hello, "in-process", rej);
        CHECK(session != nullptr);
        Frame f;
        f.type = kGetValues;
        f.payload = values_request(21, tri, 0, Hash128{}, {"temp"}, kSelectPoints, {2});
        session->on_frame(f);
        bool welcomed = false, answered = false;
        for (auto& fr : sink->frames()) {
            if (fr.first == kWelcome) {
                Reader r(fr.second);
                r.u16();
                r.u16();
                welcomed = (r.u32() & kCapDataAccess) != 0;
            }
            if (fr.first == kValues) {
                auto a = parse_values(fr.second);
                answered = a.id == 21 && a.arrays["temp"].second == std::vector<float>({12});
            }
        }
        CHECK(welcomed && answered);
        session->close();
    }
    {
        // The size cap.
        HubOptions ho;
        ho.store_root = root;
        ho.values_reply_cap = 100;
        Hub hub(ho);
        CHECK(parse_values(hub.answer_values(values_request(1, tri, 0, Hash128{}, {"vel"}, kSelectAll, {}))).status ==
              kDataBadRequest);
        CHECK(parse_values(hub.answer_values(values_request(1, tri, 0, Hash128{}, {"temp"}, kSelectPoints, {1})))
                  .status == kDataOk);
    }
    {
        // A cache (a DM with an upstream, here one that can't be reached)
        // answers what it holds, and "not held" for what it doesn't or holds
        // in another version: only the upstream knows (SPEC.md 17.4).
        HubOptions ho;
        ho.store_root = root;
        ho.upstream_host = "127.0.0.1";
        ho.upstream_port = 1;
        Hub hub(ho);
        uint64_t id = 0;
        auto info = parse_info(hub.answer_info(info_request(1, {{tri, 0, Hash128{}},
                                                                {tri, 1, h0},
                                                                {"Org/Access/KeyData/nope", 0, Hash128{}},
                                                                {tri, 5, Hash128{}}})),
                               id);
        CHECK(info.size() == 4 && info[0].status == kDataOk && info[0].hash == h0);
        CHECK(info[1].status == kDataNotHeld && info[2].status == kDataNotHeld && info[3].status == kDataNotHeld);
        CHECK(parse_values(hub.answer_values(values_request(1, tri, 0, Hash128{}, {"temp"}, kSelectPoints, {0})))
                  .arrays["temp"].second == std::vector<float>({10}));
    }
    fs::remove_all(root);

    // Networked, through the server.
    TestServer server("access_net");
    Hash128 n0, n1;
    write_access_project(fs::path(server.hub().options().store_root), n0, n1);
    TestClient c(server.port());
    c.request(kGetInfo, info_request(31, {{tri, 1, Hash128{}}}));
    Bytes reply;
    CHECK(c.next_reply(kInfo, reply));
    uint64_t id = 0;
    auto info = parse_info(reply, id);
    CHECK(id == 31 && info.size() == 1 && info[0].status == kDataOk && info[0].hash == n1);
    c.request(kGetValues, values_request(32, tri, 1, n1, {"temp"}, kSelectCells, {0}));
    CHECK(c.next_reply(kValues, reply));
    auto v = parse_values(reply);
    CHECK(v.id == 32 && v.arrays["temp"].second == std::vector<float>({20, 21, 22}));
}

// The C API's data access calls (SPEC.md 17.6), in-process and networked.
struct PolledInfo {
    uint64_t id = 0;
    uint32_t count = 0;
    std::string key, meta;
    double time = 0;
    int status = -1;
    Hash128 hash;
    uint64_t length = 0;
};
struct PolledValues {
    uint64_t id = 0;
    int status = -1;
    Hash128 hash;
    bool all = false;
    std::vector<uint32_t> points;
    std::map<std::string, std::pair<int, std::vector<float>>> arrays;
};

// Polls until `want` INFO events and/or one VALUES event have arrived (5 s at most).
static void poll_data(dm_client* c, size_t want_info, bool want_values, std::vector<PolledInfo>& info,
                      std::vector<PolledValues>& values, bool& connected) {
    for (int i = 0; i < 500; ++i) {   // polls at least once
        dm_event ev;
        while (dm_poll(c, &ev)) {
            if (ev.type == DM_EV_CONNECTED) connected = true;
            if (ev.type == DM_EV_INFO) {
                PolledInfo p;
                p.id = ev.batch_id;
                p.count = ev.count;
                p.key = ev.key;
                p.time = ev.time;
                p.status = ev.code;
                std::memcpy(p.hash.b, ev.hash, 16);
                p.length = ev.data_length;
                p.meta = std::string(ev.meta, ev.meta_length);
                info.push_back(p);
            }
            if (ev.type == DM_EV_VALUES) {
                PolledValues v;
                v.id = ev.batch_id;
                v.status = ev.code;
                std::memcpy(v.hash.b, ev.hash, 16);
                v.all = ev.points == nullptr;
                if (ev.points) v.points.assign(ev.points, ev.points + ev.point_count);
                for (uint32_t a = 0; a < ev.count; ++a) {
                    size_t n = size_t(ev.point_count) * ev.components[a];
                    v.arrays[ev.keys[a]] = {ev.components[a], std::vector<float>(ev.values[a], ev.values[a] + n)};
                }
                values.push_back(v);
            }
            dm_release(c, &ev);
        }
        if (info.size() >= want_info && (!want_values || !values.empty())) break;
        std::this_thread::sleep_for(std::chrono::milliseconds(10));
    }
}

static void check_capi_data_access(dm_client* c, const Hash128& h0, const Hash128& h1, const char* label) {
    std::vector<PolledInfo> info;
    std::vector<PolledValues> values;
    bool connected = false;
    // Requests before the DM has welcomed us are refused: it may not answer them.
    for (int i = 0; i < 500 && !connected; ++i) {
        poll_data(c, 0, false, info, values, connected);
        if (!connected) std::this_thread::sleep_for(std::chrono::milliseconds(10));
    }
    CHECK(connected);

    const char* keys[] = {"Org/Access/KeyData/tri", "Org/Access/KeyData/tri", "Org/Access/KeyData/nope"};
    double times[] = {0.5, 1, 0};
    uint8_t hashes[48] = {};
    std::memcpy(hashes + 16, h0.b, 16);   // at 1 the version is h1: changed
    uint64_t id = dm_get_info(c, keys, times, hashes, 3);
    CHECK(id > 0);
    poll_data(c, 3, false, info, values, connected);
    CHECK(info.size() == 3);
    if (info.size() == 3) {
        CHECK(info[0].id == id && info[0].count == 3 && info[0].key == keys[0] && info[0].time == 0.5);
        CHECK(info[0].status == DM_DATA_OK && info[0].hash == h0 && info[0].length == 4 * (12 + 8 + 4 + 12));
        CHECK(json::parse(info[0].meta)["vectorArrayNames"] == json::array({"vel"}));
        CHECK(info[1].status == DM_DATA_CHANGED && info[1].meta.empty() && info[1].length == 0);
        CHECK(info[2].status == DM_DATA_NO_ITEM);
    }

    const char* arrays[] = {"temp", "vel", "@position"};
    uint32_t cells[] = {1};
    id = dm_get_values(c, "Org/Access/KeyData/tri", 1, h1.b, arrays, 3, DM_SELECT_CELLS, cells, 1);
    CHECK(id > 0);
    poll_data(c, 0, true, info, values, connected);
    CHECK(values.size() == 1);
    if (!values.empty()) {
        auto& v = values[0];
        CHECK(v.id == id && v.status == DM_DATA_OK && v.hash == h1 && !v.all);
        CHECK(v.points == std::vector<uint32_t>({0, 2, 3}));
        CHECK(v.arrays["temp"] == std::make_pair(1, std::vector<float>({20, 22, 23})));
        CHECK(v.arrays["vel"].first == 3 && v.arrays["vel"].second.size() == 9 && v.arrays["vel"].second[3] == 2);
        CHECK(v.arrays["@position"].second == std::vector<float>({0, 0, 2, 1, 1, 2, 0, 1, 2}));
    }
    values.clear();
    id = dm_get_values(c, "Org/Access/KeyData/tri", 0, nullptr, arrays, 1, DM_SELECT_ALL, nullptr, 0);
    poll_data(c, 0, true, info, values, connected);
    CHECK(values.size() == 1 && values[0].all && values[0].arrays["temp"].second.size() == 4);
    values.clear();
    id = dm_get_values(c, "Org/Access/KeyData/tri", 0, nullptr, arrays + 1, 1, DM_SELECT_POINTS, cells, 1);
    poll_data(c, 0, true, info, values, connected);
    CHECK(values.size() == 1 && values[0].points == std::vector<uint32_t>({1}) &&
          values[0].arrays["vel"].second == std::vector<float>({1, 1, -1}));
    // Refused by the API itself.
    CHECK(dm_get_values(c, nullptr, 0, nullptr, arrays, 1, DM_SELECT_ALL, nullptr, 0) == 0);
    CHECK(dm_get_values(c, "Org/Access/KeyData/tri", 0, nullptr, arrays, 1, DM_SELECT_POINTS, nullptr, 2) == 0);
    if (failures) std::cerr << "  (in " << label << ")\n";
}

static void test_capi_data_access() {
    fs::path root = temp_dir("capi_access");
    Hash128 h0, h1;
    write_access_project(root, h0, h1);
    char err[256] = {};
    dm_client* local = dm_open_store(root.string().c_str(), "", err, sizeof err);
    CHECK(local != nullptr);
    if (local) {
        check_capi_data_access(local, h0, h1, "dm_open_store");
        dm_close(local);
    }
    fs::remove_all(root);

    TestServer server("capi_access_net");
    Hash128 n0, n1;
    write_access_project(fs::path(server.hub().options().store_root), n0, n1);
    dm_client* remote = dm_connect("127.0.0.1", server.port(), "", "unit_tests", "", 0);
    CHECK(remote != nullptr);
    if (remote) {
        check_capi_data_access(remote, n0, n1, "dm_connect");
        dm_close(remote);
    }
}

int main(int argc, char** argv) {
    test_codec();
    test_names();
    test_store();
    test_untimed();
    test_switching();
    test_states();
    test_move_to();
    test_sweeps();
    test_stalled_client();
    test_joining_and_leaving();
    test_sweep_stops_with_last_client();
    test_projects_and_states();
    test_ranges_and_live_data();
    test_no_state_yet();
    test_visassets();
    test_client_that_never_reads();
    test_send_timeout();
    test_data_access();
    test_capi_data_access();
    // Optional: an ABR media project to import, e.g. .../datasets/GDA/series
    test_abr_import(argc > 1 ? argv[1] : std::getenv("DM_ABR_SAMPLE"));
    if (failures) {
        std::cerr << failures << " check(s) failed\n";
        return 1;
    }
    std::cout << "all tests passed\n";
    return 0;
}
