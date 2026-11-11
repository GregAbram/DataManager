// dm_gen: writes a synthetic project into a store, for measuring large data.
//
//   dm_gen --store DIR --project Org/Name --mb M --steps N [--state NAME]
//
// Each of the N timesteps is a rippling surface whose KeyData is about M MB:
// positions, triangles, a scalar "Height" and "Normals", as DMLink writes them
// (SPEC.md 6.1, 6.2). Also writes Bounds/domain, Visibility/Surface and an
// untimed Colormap/Height. With --state, writes a state listing the project,
// with ABR styling for the surface that uses VisAssets the store already has
// (copy .visassets from a store abr_server has used).
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iostream>
#include <string>
#include <vector>

#include "store.hpp"
#include "nlohmann/json.hpp"

using dm::ProjectStore;
using json = nlohmann::json;

static void usage() {
    std::cerr << "usage: dm_gen --store DIR --project Org/Name --mb M --steps N [--state NAME]\n";
}

template <typename T>
static void put(std::vector<uint8_t>& buf, size_t& off, T v) {
    std::memcpy(buf.data() + off, &v, sizeof v);
    off += sizeof v;
}

int main(int argc, char** argv) {
    std::string store, project, state;
    double mb = 0;
    int steps = 0;
    for (int i = 1; i < argc; i++) {
        std::string a = argv[i];
        auto next = [&]() -> std::string {
            if (i + 1 >= argc) { usage(); std::exit(2); }
            return argv[++i];
        };
        if (a == "--store") store = next();
        else if (a == "--project") project = next();
        else if (a == "--mb") mb = std::atof(next().c_str());
        else if (a == "--steps") steps = std::atoi(next().c_str());
        else if (a == "--state") state = next();
        else { usage(); return 2; }
    }
    if (store.empty() || project.empty() || mb <= 0 || steps <= 0) { usage(); return 2; }

    // Per vertex: position 12, two triangles of [3, a, b, c] 32, Height 4,
    // Normals 12: 60 bytes.
    const size_t w = std::max<size_t>(2, size_t(std::sqrt(mb * 1e6 / 60.0)));
    const size_t n = w * w;
    const size_t tris = 2 * (w - 1) * (w - 1);
    const size_t cell_indices = 4 * tris;
    const size_t bytes = 4 * (3 * n + cell_indices + n + 3 * n);

    auto ps = ProjectStore::open(store, project, true);
    if (!ps->try_lock_writer("dm_gen")) {
        std::cerr << "dm_gen: " << project << " is locked by another writer\n";
        return 1;
    }

    // The cells don't change: write them once, between positions and Height.
    std::vector<uint8_t> buf(bytes);
    const size_t pos_off = 0, cell_off = 12 * n, height_off = cell_off + 4 * cell_indices,
                 normal_off = height_off + 4 * n;
    size_t off = cell_off;
    for (size_t r = 0; r + 1 < w; r++) {
        for (size_t c = 0; c + 1 < w; c++) {
            int32_t a = int32_t(r * w + c), b = a + 1, d = int32_t(a + w), e = d + 1;
            put<int32_t>(buf, off, 3); put(buf, off, a); put(buf, off, d); put(buf, off, b);
            put<int32_t>(buf, off, 3); put(buf, off, b); put(buf, off, d); put(buf, off, e);
        }
    }

    // A 2 x 2 surface in x and y, rippling in z by up to 0.2.
    const float amp = 0.2f, freq = 6.0f;
    const float pi = 3.14159265f;
    for (int s = 0; s < steps; s++) {
        const double t = s;
        const float phase = 2 * pi * float(s) / float(steps);
        size_t po = pos_off, ho = height_off, no = normal_off;
        for (size_t r = 0; r < w; r++) {
            const float y = -1 + 2 * float(r) / float(w - 1);
            for (size_t c = 0; c < w; c++) {
                const float x = -1 + 2 * float(c) / float(w - 1);
                const float rad = std::sqrt(x * x + y * y);
                const float z = amp * std::sin(freq * rad - phase);
                // Normal of z = f(x, y): (-dz/dx, -dz/dy, 1), normalized.
                const float dr = amp * freq * std::cos(freq * rad - phase);
                const float dx = rad > 1e-6f ? dr * x / rad : 0, dy = rad > 1e-6f ? dr * y / rad : 0;
                const float len = std::sqrt(dx * dx + dy * dy + 1);
                put(buf, po, x); put(buf, po, y); put(buf, po, z);
                put(buf, ho, z);
                put(buf, no, -dx / len); put(buf, no, -dy / len); put(buf, no, 1 / len);
            }
        }
        json meta = {
            {"bounds", {{"m_Center", {{"x", 0.0}, {"y", 0.0}, {"z", 0.0}}},
                        {"m_Extent", {{"x", 1.0}, {"y", 1.0}, {"z", amp}}}}},
            {"colorBy", {{"array", "Height"}, {"colormap", "Colormap/Height"}}},
            {"dimensions", {0, 0, 0}},
            {"meshTopology", 0},
            {"num_cell_indices", cell_indices},
            {"num_cells", tris},
            {"num_points", n},
            {"scalarArrayNames", {"Height"}},
            {"scalarMaxes", {amp}},
            {"scalarMins", {-amp}},
            {"vectorArrayNames", {"Normals"}},
        };
        ps->begin_batch(t);
        ps->stage_item("KeyData/Surface", meta.dump(), buf.data(), buf.size());
        if (s == 0) {
            const float b[6] = {-1, 1, -1, 1, -amp, amp};
            ps->stage_item("Bounds/domain", "{}", reinterpret_cast<const uint8_t*>(b), sizeof b);
            const uint8_t vis = 1;
            ps->stage_item("Visibility/Surface", "{}", &vis, 1);
        }
        ps->commit_batch();
        std::printf("t=%g: %.1f MB, %zu points, %zu triangles\n", t, bytes / 1e6, n, tris);
        std::fflush(stdout);
    }

    // Colormap/Height (SPEC.md 6.3): blue to white to red.
    {
        const std::string var = "Height";
        const int samples = 256;
        std::vector<uint8_t> cm(4 + var.size() + 12 + 12 * samples);
        size_t o = 0;
        put<uint32_t>(cm, o, uint32_t(var.size()));
        std::memcpy(cm.data() + o, var.data(), var.size());
        o += var.size();
        put(cm, o, -amp); put(cm, o, amp); put<int32_t>(cm, o, samples);
        for (int i = 0; i < samples; i++) {
            const float u = float(i) / (samples - 1);
            const float rr = u < 0.5f ? 2 * u : 1, g = u < 0.5f ? 2 * u : 2 - 2 * u, bb = u < 0.5f ? 1 : 2 - 2 * u;
            put(cm, o, rr); put(cm, o, g); put(cm, o, bb);
        }
        bool changed = false;
        std::string err;
        if (!ps->put_untimed("Colormap/Height", "{}", cm.data(), cm.size(), &changed, &err))
            std::cerr << "dm_gen: Colormap/Height: " << err << "\n";
    }
    ps->unlock_writer();

    if (!state.empty()) {
        // ABR styling: one surface, coloured by Height with a colormap that
        // abr_server's sample VisAssets include.
        const std::string id = "5e1f0c3a-0d5b-4c1e-9a8e-6b7d1f2a3c4d";
        json abr = {
            {"version", "0.2.0"},
            {"impressions", {{id, {
                {"plateType", "Surfaces"},
                {"uuid", id},
                {"name", "Surface"},
                {"inputValues", {
                    {"Key Data", {{"inputType", "IVLab.ABREngine.SurfaceKeyData"}, {"parameterName", "Key Data"},
                                  {"inputGenre", "KeyData"}, {"inputValue", project + "/KeyData/Surface"}}},
                    {"Colormap", {{"inputType", "IVLab.ABREngine.ColormapVisAsset"}, {"parameterName", "Color"},
                                  {"inputGenre", "VisAsset"}, {"inputValue", "7cc1883e-8bd8-11ea-9265-005056bae6d8"}}},
                    {"Color Variable", {{"inputType", "IVLab.ABREngine.ScalarDataVariable"}, {"parameterName", "Color"},
                                        {"inputGenre", "Variable"}, {"inputValue", project + "/ScalarVar/Height"}}},
                }},
            }}}},
        };
        json doc = {{"data", {project + "/*"}}, {"abr", abr}};
        dm::fs::create_directories(dm::fs::path(store) / ".states");
        std::ofstream(dm::fs::path(store) / ".states" / (state + ".json")) << doc.dump(2);
        std::printf("state %s\n", state.c_str());
    }
    return 0;
}
