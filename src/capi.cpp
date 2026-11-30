// C API (include/dm/dm.h) over ClientCore.
#include "dm/dm.h"

#include <cstring>
#include <functional>

#include "client.hpp"

using namespace dm;

struct dm_client {
    std::unique_ptr<ClientCore> core;
};

namespace {
struct Holder {
    std::unique_ptr<Event> ev;
};

int send_simple(dm_client* c, uint16_t type, const Writer& w) {
    if (!c || !c->core) return -1;
    return c->core->send(type, w.buf) ? 0 : -1;
}

void copy_err(char* err, size_t len, const char* msg) {
    if (err && len) {
        std::strncpy(err, msg, len - 1);
        err[len - 1] = 0;
    }
}

Writer string_list(const char* const* items, uint32_t n) {
    Writer w;
    w.u32(items ? n : 0);
    for (uint32_t i = 0; items && i < n; ++i) w.str(items[i] ? items[i] : "");
    return w;
}

uint64_t send_request(dm_client* c, uint16_t type, const std::function<void(Writer&)>& body) {
    if (!c || !c->core) return 0;
    uint64_t id = c->core->next_request_id();
    Writer w;
    w.u64(id);
    body(w);
    return c->core->send(type, w.buf) ? id : 0;
}

}  // namespace

extern "C" {

DM_API const char* dm_version(void) { return "0.2.0 (protocol 2.0)"; }

DM_API uint32_t dm_event_size(void) { return uint32_t(sizeof(dm_event)); }

DM_API dm_client* dm_connect(const char* host, uint16_t port, const char* state,
                             const char* peer_name, const char* token, uint32_t flags) {
    if (!host) return nullptr;
    Hello h;
    h.role = (flags & DM_CONTROL_ONLY) ? kRoleControl : kRoleClient;
    h.capabilities = kCapZstd | ((flags & DM_WANT_COMPRESSION) ? kCapWantsCompress : 0);
    h.state = state ? state : "";
    h.peer_name = peer_name ? peer_name : "";
    h.token = token ? token : "";
    auto* c = new dm_client;
    c->core = std::make_unique<RemoteClient>(host, port, h);
    return c;
}

DM_API dm_client* dm_open_store(const char* store_path, const char* state, char* err, size_t err_len) {
    try {
        auto* c = new dm_client;
        c->core = std::make_unique<LocalClient>(store_path ? store_path : ".", state ? state : "");
        return c;
    } catch (const std::exception& e) {
        copy_err(err, err_len, e.what());
        return nullptr;
    }
}

DM_API dm_client* dm_open_store_upstream(const char* store_path, const char* state,
                                         const char* upstream_host, uint16_t upstream_port,
                                         uint16_t discovery_port, char* err, size_t err_len) {
    try {
        std::string host = upstream_host ? upstream_host : "";
        auto* c = new dm_client;
        c->core = std::make_unique<LocalClient>(store_path ? store_path : ".", state ? state : "", host,
                                                upstream_port, host.empty(),
                                                discovery_port ? discovery_port : 9011);
        return c;
    } catch (const std::exception& e) {
        copy_err(err, err_len, e.what());
        return nullptr;
    }
}

DM_API int dm_poll(dm_client* c, dm_event* ev) {
    if (!c || !c->core || !ev) return 0;
    auto e = c->core->pop();
    if (!e) return 0;
    std::memset(ev, 0, sizeof *ev);
    ev->type = e->type;
    ev->code = e->code;
    ev->batch_id = e->batch_id;
    ev->time = e->time;
    ev->time_max = e->time_max;
    ev->key = e->key.c_str();
    std::memcpy(ev->hash, e->hash.b, 16);
    ev->meta = e->meta.c_str();
    ev->meta_length = uint32_t(e->meta.size());
    ev->data = e->data.data();
    ev->data_length = e->data.size();
    ev->count = uint32_t(e->keys.size());
    ev->keys = e->key_ptrs.data();
    ev->hashes = e->hashes.data();
    ev->times = e->times.data();
    if (e->type == DM_EV_TIME_RANGE) ev->count = uint32_t(e->times.size());
    if (e->type == DM_EV_INFO) {
        ev->count = e->count;
        ev->data = nullptr;
        ev->data_length = e->length;
    }
    if (e->type == DM_EV_VALUES) {
        ev->point_count = e->count;
        ev->points = e->all ? nullptr : e->points.data();
        ev->components = e->components.data();
        ev->values = e->array_ptrs.data();
    }
    ev->message = e->message.c_str();
    ev->internal_ = new Holder{std::move(e)};
    return 1;
}

DM_API void dm_release(dm_client*, dm_event* ev) {
    if (!ev || !ev->internal_) return;
    delete static_cast<Holder*>(ev->internal_);
    std::memset(ev, 0, sizeof *ev);
}

DM_API int dm_ack(dm_client* c, uint64_t batch_id, const char* const* dropped, uint32_t n) {
    Writer w;
    w.u64(batch_id);
    w.u32(dropped ? n : 0);
    for (uint32_t i = 0; dropped && i < n; ++i) w.str(dropped[i] ? dropped[i] : "");
    return send_simple(c, kBatchAck, w);
}

DM_API int dm_set_items(dm_client* c, const char* const* items, uint32_t n) {
    return send_simple(c, kSetItems, string_list(items, n));
}

DM_API uint64_t dm_get_time_range(dm_client* c, const char* const* items, uint32_t n) {
    Writer list = string_list(items, n);
    return send_request(c, kGetTimeRange, [&](Writer& w) { w.raw(list.buf.data(), list.buf.size()); });
}

DM_API int dm_move_to(dm_client* c, double t) { Writer w; w.f64(t); return send_simple(c, kMoveTo, w); }

DM_API int dm_sweep(dm_client* c, double t0, double t1, uint32_t intervals, double per_second, int mode) {
    Writer w;
    w.f64(t0);
    w.f64(t1);
    w.u32(intervals);
    w.f64(per_second);
    w.u8(uint8_t(mode));
    return send_simple(c, kSweep, w);
}

DM_API int dm_set_state(dm_client* c, const char* state) {
    Writer w;
    w.str(state ? state : "");
    return send_simple(c, kSetState, w);
}

DM_API uint64_t dm_save_state(dm_client* c, const char* state, const char* json) {
    if (!state || !json) return 0;
    return send_request(c, kSaveState, [&](Writer& w) { w.str(state); w.str(json); });
}

DM_API uint64_t dm_set_current_state(dm_client* c, const char* state) {
    if (!state) return 0;
    return send_request(c, kSetCurrentState, [&](Writer& w) { w.str(state); });
}

DM_API uint64_t dm_delete_state(dm_client* c, const char* state) {
    if (!state) return 0;
    return send_request(c, kDeleteState, [&](Writer& w) { w.str(state); });
}

DM_API int dm_list_states(dm_client* c) { return send_simple(c, kListStates, Writer()); }
DM_API int dm_list_projects(dm_client* c) { return send_simple(c, kListProjects, Writer()); }

DM_API uint64_t dm_put(dm_client* c, const char* key, const char* meta, uint32_t meta_length,
                       const uint8_t* data, uint64_t data_length) {
    if (!c || !c->core || !key) return 0;
    uint64_t id = c->core->next_request_id();
    Writer w;
    w.buf.reserve(size_t(data_length) + meta_length + 64);
    w.u64(id);
    w.str(key);
    w.u32(meta ? meta_length : 0);
    if (meta) w.raw(meta, meta_length);
    w.u64(data ? data_length : 0);
    if (data) w.raw(data, size_t(data_length));
    return c->core->send(kPut, w.buf) ? id : 0;
}

DM_API uint64_t dm_remove_untimed(dm_client* c, const char* key) {
    if (!c || !c->core || !key) return 0;
    uint64_t id = c->core->next_request_id();
    Writer w;
    w.u64(id);
    w.str(key);
    return c->core->send(kRemoveUntimed, w.buf) ? id : 0;
}

namespace {
bool has_data_access(dm_client* c) {
    return c && c->core && (c->core->dm_capabilities() & kCapDataAccess);
}
void put_hash(Writer& w, const uint8_t* h) {
    Hash128 x;
    if (h) std::memcpy(x.b, h, 16);
    w.hash(x);
}
}  // namespace

DM_API uint64_t dm_get_info(dm_client* c, const char* const* keys, const double* times,
                            const uint8_t* hashes, uint32_t n) {
    if (!has_data_access(c) || (n && (!keys || !times))) return 0;
    return send_request(c, kGetInfo, [&](Writer& w) {
        w.u32(n);
        for (uint32_t i = 0; i < n; ++i) {
            w.str(keys[i] ? keys[i] : "");
            w.f64(times[i]);
            put_hash(w, hashes ? hashes + 16 * size_t(i) : nullptr);
        }
    });
}

DM_API uint64_t dm_get_values(dm_client* c, const char* key, double time, const uint8_t* hash,
                              const char* const* arrays, uint32_t n_arrays, int select,
                              const uint32_t* indices, uint32_t n) {
    if (!has_data_access(c) || !key || (n_arrays && !arrays)) return 0;
    if (select == DM_SELECT_ALL) n = 0;
    if (n && !indices) return 0;
    return send_request(c, kGetValues, [&](Writer& w) {
        w.str(key);
        w.f64(time);
        put_hash(w, hash);
        w.u32(n_arrays);
        for (uint32_t i = 0; i < n_arrays; ++i) w.str(arrays[i] ? arrays[i] : "");
        w.u8(uint8_t(select));
        w.u32(n);
        for (uint32_t i = 0; i < n; ++i) w.u32(indices[i]);
    });
}

DM_API void dm_close(dm_client* c) {
    if (!c) return;
    if (c->core) c->core->close();
    delete c;
}

DM_API int dm_discover(uint16_t port, int timeout_ms, char* buf, size_t len) {
    auto found = listen_for_announcements(port, timeout_ms);
    std::string out;
    for (auto& a : found) {
        std::string projects;
        for (auto& p : a.projects) projects += (projects.empty() ? "" : ",") + p;
        out += a.address + "\t" + std::to_string(a.port) + "\t" + a.name + "\t" + projects + "\n";
    }
    copy_err(buf, len, out.c_str());
    return int(found.size());
}

}  // extern "C"
