// Unit tests for the core: codec, naming, store. No framework; exits non-zero on failure.
#include <algorithm>
#include <cmath>
#include <cstdlib>
#include <cstdio>
#include <fstream>
#include <iostream>
#include <random>

#include "codec.hpp"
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
    // Optional: an ABR media project to import, e.g. .../datasets/GDA/series
    test_abr_import(argc > 1 ? argv[1] : std::getenv("DM_ABR_SAMPLE"));
    if (failures) {
        std::cerr << failures << " check(s) failed\n";
        return 1;
    }
    std::cout << "all tests passed\n";
    return 0;
}
