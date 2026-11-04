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
    // Optional: an ABR media project to import, e.g. .../datasets/GDA/series
    test_abr_import(argc > 1 ? argv[1] : std::getenv("DM_ABR_SAMPLE"));
    if (failures) {
        std::cerr << failures << " check(s) failed\n";
        return 1;
    }
    std::cout << "all tests passed\n";
    return 0;
}
