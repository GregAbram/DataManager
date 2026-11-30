// Data access (SPEC.md 17): GET_INFO and GET_VALUES answered from the store,
// for networked and in-process clients alike (both reach ClientSession::on_frame).
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstring>

#include "hub.hpp"
#include "nlohmann/json.hpp"

namespace dm {

using json = nlohmann::json;

namespace {

bool is_zero(const Hash128& h) {
    for (uint8_t b : h.b)
        if (b) return false;
    return true;
}

constexpr int kTopoPoints = 5, kTopoVoxels = 100;

// A KeyData's layout (SPEC.md 6.1, 6.2), from its header.
struct Layout {
    int topology = 0;
    uint64_t points = 0, cell_indices = 0;
    std::vector<std::string> scalars, vectors;

    bool parse(const std::string& meta) {
        json j = json::parse(meta, nullptr, false);
        if (!j.is_object()) return false;
        try {
            topology = j.value("meshTopology", 0);
            points = j.value("num_points", uint64_t(0));
            cell_indices = j.value("num_cell_indices", uint64_t(0));
            if (j.contains("scalarArrayNames")) scalars = j["scalarArrayNames"].get<std::vector<std::string>>();
            if (j.contains("vectorArrayNames")) vectors = j["vectorArrayNames"].get<std::vector<std::string>>();
        } catch (const json::exception&) {
            return false;
        }
        return true;
    }
    bool has_positions() const { return topology != kTopoVoxels; }
    uint64_t positions_offset() const { return 0; }
    uint64_t cells_offset() const { return has_positions() ? 12 * points : 0; }
    uint64_t scalar_offset(size_t s) const { return cells_offset() + 4 * cell_indices + 4 * s * points; }
    uint64_t vector_offset(size_t v) const { return scalar_offset(scalars.size()) + 12 * v * points; }
    uint64_t size() const { return vector_offset(vectors.size()); }
};

// One array asked for: where it is and how many floats a point.
struct ArrayRef {
    std::string name;
    uint64_t offset = 0;
    uint8_t components = 0;
};

void write_failed_values(Writer& w, uint64_t id, int status) {
    w.u64(id);
    w.u8(uint8_t(status));
    w.hash(Hash128{});
    w.u8(0);    // all
    w.u32(0);   // points
    w.u32(0);   // arrays
}

}  // namespace

int Hub::resolve(const std::string& addr, double t, const Hash128& h,
                 std::shared_ptr<ProjectStore>& store, std::string& key, Entry& e) {
    // A cache that lacks the version, or holds another one, can't say what its
    // upstream has: "not held" (SPEC.md 17.4). Forwarding up comes with 17.8 step 6.
    int missing = upstream_ ? kDataNotHeld : kDataNoItem;
    std::string project;
    if (addr.rfind("VisAsset/", 0) == 0) {
        store = visassets();
        key = addr;
    } else if (split_address(addr, project, key)) {
        store = this->store(project, false);
    } else {
        return missing;
    }
    if (!store) return missing;
    int status = store->entry_at(key, t, e);
    if (status == kDataNoItem) return missing;
    if (status == kDataAbsent) return upstream_ ? kDataNotHeld : kDataAbsent;
    if (!is_zero(h) && e.hash != h) return upstream_ ? kDataNotHeld : kDataChanged;
    return kDataOk;
}

Bytes Hub::answer_info(const Bytes& request) {
    Reader r(request);
    uint64_t id = r.u64();
    uint32_t count = r.u32();
    Writer w;
    w.u64(id);
    w.u32(count);
    for (uint32_t i = 0; i < count; ++i) {
        std::string addr = r.str();
        double t = r.f64();
        Hash128 h = r.hash();
        std::shared_ptr<ProjectStore> store;
        std::string key;
        Entry e;
        int status = resolve(addr, t, h, store, key, e);
        std::string meta;
        if (status == kDataOk) {
            try {
                meta = store->read_meta(key, e);
            } catch (const std::exception& ex) {
                log("GET_INFO " + addr + ": " + ex.what());
                status = upstream_ ? kDataNotHeld : kDataNoItem;
            }
        }
        w.str(addr);
        w.f64(t);
        w.u8(uint8_t(status));
        w.hash(status == kDataOk ? e.hash : Hash128{});
        w.u64(status == kDataOk ? e.data_size : 0);
        w.str(status == kDataOk ? meta : std::string());   // u32 length + meta
    }
    return w.buf;
}

Bytes Hub::answer_values(const Bytes& request) {
    Reader r(request);
    uint64_t id = r.u64();
    std::string addr = r.str();
    double t = r.f64();
    Hash128 h = r.hash();
    uint32_t n_arrays = r.u32();
    std::vector<std::string> names(n_arrays);
    for (auto& n : names) n = r.str();
    uint8_t select = r.u8();
    uint32_t n = r.u32();
    if (select == kSelectAll && n != 0) throw ProtocolError("GET_VALUES: indices with all points");
    std::vector<uint32_t> indices(n);
    for (auto& i : indices) i = r.u32();

    Writer w;
    auto fail = [&](int status, const std::string& why) {
        if (!why.empty()) log("GET_VALUES " + addr + ": " + why, true);
        write_failed_values(w, id, status);
        return w.buf;
    };

    std::shared_ptr<ProjectStore> store;
    std::string key;
    Entry e;
    int status = resolve(addr, t, h, store, key, e);
    if (status != kDataOk) return fail(status, "");
    if (key.rfind("KeyData/", 0) != 0) return fail(kDataBadRequest, "not KeyData");

    Layout lay;
    try {
        if (!lay.parse(store->read_meta(key, e))) return fail(kDataBadRequest, "unreadable header");
    } catch (const std::exception& ex) {
        return fail(upstream_ ? kDataNotHeld : kDataNoItem, ex.what());
    }
    if (lay.size() > e.data_size) return fail(kDataBadRequest, "header doesn't match the data");

    // The arrays asked for.
    std::vector<ArrayRef> arrays;
    for (auto& name : names) {
        ArrayRef a{name, 0, 0};
        if (name == "@position") {
            if (!lay.has_positions()) return fail(kDataBadRequest, "no positions");
            a.offset = lay.positions_offset();
            a.components = 3;
        } else {
            for (size_t s = 0; s < lay.scalars.size() && !a.components; ++s)
                if (lay.scalars[s] == name) a = {name, lay.scalar_offset(s), 1};
            for (size_t v = 0; v < lay.vectors.size() && !a.components; ++v)
                if (lay.vectors[v] == name) a = {name, lay.vector_offset(v), 3};
            if (!a.components) return fail(kDataBadRequest, "no array " + name);
        }
        arrays.push_back(a);
    }

    // The points: as listed, every point of the listed cells, or all.
    bool all = select == kSelectAll;
    std::vector<uint32_t> points;
    if (select == kSelectPoints) {
        for (uint32_t p : indices)
            if (p >= lay.points) return fail(kDataBadRequest, "point out of range");
        points = indices;
    } else if (select == kSelectCells) {
        if (lay.topology == kTopoPoints || lay.topology == kTopoVoxels || lay.cell_indices == 0)
            return fail(kDataBadRequest, "no cells");
        std::vector<int32_t> cells(lay.cell_indices);
        if (!store->read_data(e, {{lay.cells_offset(), 4 * lay.cell_indices}},
                              reinterpret_cast<uint8_t*>(cells.data())))
            return fail(kDataBadRequest, "can't read cells");
        std::vector<uint64_t> starts;   // where each cell's count is
        for (uint64_t c = 0; c < cells.size(); c += uint64_t(std::max(cells[c], 0)) + 1) starts.push_back(c);
        for (uint32_t c : indices) {
            if (c >= starts.size()) return fail(kDataBadRequest, "cell out of range");
            uint64_t at = starts[c];
            int32_t k = cells[at];
            if (at + uint64_t(k) >= cells.size()) return fail(kDataBadRequest, "cells malformed");
            for (int32_t j = 1; j <= k; ++j) {
                int32_t p = cells[at + j];
                if (p < 0 || uint64_t(p) >= lay.points) return fail(kDataBadRequest, "cells malformed");
                points.push_back(uint32_t(p));
            }
        }
    } else if (!all) {
        return fail(kDataBadRequest, "unknown selection");
    }
    uint64_t n_points = all ? lay.points : points.size();

    // Size of the reply (17.3).
    uint64_t bytes = 64 + (all ? 0 : 4 * n_points);
    for (auto& a : arrays) bytes += a.name.size() + 5 + 4ull * a.components * n_points;
    if (bytes > opts_.values_reply_cap) return fail(kDataBadRequest, "reply too large");
    if (n_points > UINT32_MAX) return fail(kDataBadRequest, "too many points");

    w.u64(id);
    w.u8(kDataOk);
    w.hash(e.hash);
    w.u8(all ? 1 : 0);
    w.u32(uint32_t(n_points));
    if (!all)
        for (uint32_t p : points) w.u32(p);
    w.u32(uint32_t(arrays.size()));
    bool negate = store->negates_z(key);
    for (auto& a : arrays) {
        w.str(a.name);
        w.u8(a.components);
        uint64_t stride = 4ull * a.components;
        size_t at = w.buf.size();
        w.buf.resize(at + stride * n_points);
        uint8_t* out = w.buf.data() + at;
        // A whole array is one read; a few points, a read each; many, the
        // whole array once and pick from it.
        bool ok;
        if (all) {
            ok = store->read_data(e, {{a.offset, stride * lay.points}}, out);
        } else if (n_points * 16 < lay.points) {
            std::vector<std::pair<uint64_t, uint64_t>> ranges;
            ranges.reserve(points.size());
            for (uint32_t p : points) ranges.push_back({a.offset + stride * p, stride});
            ok = store->read_data(e, ranges, out);
        } else {
            Bytes whole(stride * lay.points);
            ok = store->read_data(e, {{a.offset, whole.size()}}, whole.data());
            for (size_t i = 0; ok && i < points.size(); ++i)
                std::memcpy(out + stride * i, whole.data() + stride * points[i], stride);
        }
        if (!ok) {
            w.buf.clear();
            return fail(kDataBadRequest, "can't read " + a.name);
        }
        if (negate && a.components == 3) {
            float* f = reinterpret_cast<float*>(out);
            for (uint64_t i = 0; i < n_points; ++i) f[3 * i + 2] = -f[3 * i + 2];
        }
    }
    return w.buf;
}

}  // namespace dm
