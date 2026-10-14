// C API (include/dm/dm.h) over ClientCore.
#include "dm/dm.h"

#include <cstring>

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
}  // namespace

extern "C" {

DM_API const char* dm_version(void) { return "0.1.0 (protocol 1.0)"; }

DM_API uint32_t dm_event_size(void) { return uint32_t(sizeof(dm_event)); }

DM_API dm_client* dm_connect(const char* host, uint16_t port, const char* project,
                             const char* peer_name, const char* token, uint32_t flags) {
    if (!host) return nullptr;
    Hello h;
    h.role = (flags & DM_CONTROL_ONLY) ? kRoleControl : kRoleClient;
    h.capabilities = kCapZstd | ((flags & DM_WANT_COMPRESSION) ? kCapWantsCompress : 0);
    h.project = project ? project : "";
    h.peer_name = peer_name ? peer_name : "";
    h.token = token ? token : "";
    auto* c = new dm_client;
    c->core = std::make_unique<RemoteClient>(host, port, h);
    return c;
}

DM_API dm_client* dm_open_store(const char* store_path, const char* project, double rate,
                                char* err, size_t err_len) {
    try {
        auto* c = new dm_client;
        c->core = std::make_unique<LocalClient>(store_path ? store_path : ".", project ? project : "",
                                                rate);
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
    ev->key = e->key.c_str();
    std::memcpy(ev->hash, e->hash.b, 16);
    ev->meta = e->meta.c_str();
    ev->meta_length = uint32_t(e->meta.size());
    ev->data = e->data.data();
    ev->data_length = e->data.size();
    ev->count = uint32_t(e->keys.size());
    ev->keys = e->key_ptrs.data();
    ev->hashes = e->hashes.data();
    ev->state.project = e->state.project.c_str();
    ev->state.playing = e->state.playing;
    ev->state.loop = e->state.loop;
    ev->state.follow_live = e->state.follow_live;
    ev->state.source_connected = e->state.source_connected;
    ev->state.time = e->state.time;
    ev->state.rate = e->state.rate;
    ev->state.min_time = e->state.min_time;
    ev->state.max_time = e->state.max_time;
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

DM_API int dm_play(dm_client* c) { return send_simple(c, kPlay, Writer()); }
DM_API int dm_pause(dm_client* c) { return send_simple(c, kPause, Writer()); }
DM_API int dm_seek(dm_client* c, double t) { Writer w; w.f64(t); return send_simple(c, kSeek, w); }
DM_API int dm_step(dm_client* c, int32_t d) { Writer w; w.i32(d); return send_simple(c, kStep, w); }
DM_API int dm_set_rate(dm_client* c, double r) { Writer w; w.f64(r); return send_simple(c, kSetRate, w); }
DM_API int dm_set_loop(dm_client* c, int l) { Writer w; w.u8(l ? 1 : 0); return send_simple(c, kSetLoop, w); }
DM_API int dm_follow_live(dm_client* c, int f) { Writer w; w.u8(f ? 1 : 0); return send_simple(c, kFollowLive, w); }
DM_API int dm_select_project(dm_client* c, const char* p) {
    Writer w;
    w.str(p ? p : "");
    return send_simple(c, kSelectProject, w);
}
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
