#include "wire.hpp"
#include "codec.hpp"

namespace dm {

static_assert(sizeof(double) == 8 && sizeof(float) == 4, "unexpected float sizes");
#if defined(__BYTE_ORDER__) && __BYTE_ORDER__ != __ORDER_LITTLE_ENDIAN__
#error "DataManager assumes a little-endian target"
#endif

std::string Hash128::hex() const {
    static const char* d = "0123456789abcdef";
    std::string s(32, '0');
    for (int i = 0; i < 16; ++i) {
        s[2 * i] = d[b[i] >> 4];
        s[2 * i + 1] = d[b[i] & 15];
    }
    return s;
}

bool Hash128::from_hex(const std::string& s, Hash128& out) {
    if (s.size() != 32) return false;
    auto v = [](char c) -> int {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
    };
    for (int i = 0; i < 16; ++i) {
        int hi = v(s[2 * i]), lo = v(s[2 * i + 1]);
        if (hi < 0 || lo < 0) return false;
        out.b[i] = uint8_t(hi << 4 | lo);
    }
    return true;
}

Bytes encode_header(uint16_t type, uint16_t flags, uint64_t length) {
    Writer w;
    w.u32(kMagic);
    w.u16(type);
    w.u16(flags);
    w.u64(length);
    return w.buf;
}

void decode_payload(Frame& f) {
    if (f.flags & kFlagZstd) {
        f.payload = decompress_payload(f.payload.data(), f.payload.size(), f.flags & kFlagShuffled);
        f.flags = 0;
    }
}

Bytes encode_src_item(const std::string& key, const std::string& meta, const uint8_t* data, size_t n) {
    Writer w;
    w.buf.reserve(key.size() + meta.size() + n + 20);
    w.str(key);
    w.u32(uint32_t(meta.size()));
    w.raw(meta.data(), meta.size());
    w.u64(n);
    w.raw(data, n);
    return w.buf;
}

Bytes encode_client_item(const std::string& key, const Hash128& h, const std::string& meta,
                         const uint8_t* data, size_t n) {
    Writer w;
    w.buf.reserve(key.size() + meta.size() + n + 36);
    w.str(key);
    w.hash(h);
    w.u32(uint32_t(meta.size()));
    w.raw(meta.data(), meta.size());
    w.u64(n);
    w.raw(data, n);
    return w.buf;
}

static void read_meta_data(Reader& r, ItemBody& b) {
    uint32_t ml = r.u32();
    const uint8_t* m = r.take(ml);
    b.meta.assign(reinterpret_cast<const char*>(m), ml);
    uint64_t dl = r.u64();
    const uint8_t* d = r.take(size_t(dl));
    b.data.assign(d, d + dl);
}

ItemBody decode_src_item(const Bytes& payload) {
    Reader r(payload);
    ItemBody b;
    b.key = r.str();
    read_meta_data(r, b);
    return b;
}

ItemBody decode_client_item(const Bytes& payload) {
    Reader r(payload);
    ItemBody b;
    b.key = r.str();
    b.hash = r.hash();
    read_meta_data(r, b);
    return b;
}

Bytes encode_hello(const Hello& h) {
    Writer w;
    w.u16(h.major);
    w.u16(h.minor);
    w.u8(h.role);
    w.u32(h.capabilities);
    w.str(h.peer_name);
    w.str(h.project);
    w.str(h.token);
    return w.buf;
}

Hello decode_hello(const Bytes& payload) {
    Reader r(payload);
    Hello h;
    h.major = r.u16();
    h.minor = r.u16();
    h.role = r.u8();
    h.capabilities = r.u32();
    h.peer_name = r.str();
    h.project = r.str();
    h.token = r.str();
    return h;
}

Bytes encode_playback_state(const PlaybackState& s) {
    Writer w;
    w.str(s.project);
    w.u8(s.playing);
    w.f64(s.time);
    w.f64(s.rate);
    w.u8(s.loop);
    w.u8(s.follow_live);
    w.f64(s.min_time);
    w.f64(s.max_time);
    w.u8(s.source_connected);
    return w.buf;
}

PlaybackState decode_playback_state(const Bytes& payload) {
    Reader r(payload);
    PlaybackState s;
    s.project = r.str();
    s.playing = r.u8();
    s.time = r.f64();
    s.rate = r.f64();
    s.loop = r.u8();
    s.follow_live = r.u8();
    s.min_time = r.f64();
    s.max_time = r.f64();
    s.source_connected = r.u8();
    return s;
}

}  // namespace dm
