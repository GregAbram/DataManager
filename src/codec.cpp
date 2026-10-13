#include "codec.hpp"

#define XXH_INLINE_ALL
#include "xxhash/xxhash.h"
#include <zstd.h>

namespace dm {

Hash128 item_hash(const std::string& meta, const uint8_t* data, size_t n) {
    XXH3_state_t* st = XXH3_createState();
    XXH3_128bits_reset(st);
    uint32_t ml = uint32_t(meta.size());
    uint64_t dl = uint64_t(n);
    XXH3_128bits_update(st, &ml, 4);
    XXH3_128bits_update(st, meta.data(), meta.size());
    XXH3_128bits_update(st, &dl, 8);
    if (n) XXH3_128bits_update(st, data, n);
    XXH128_hash_t h = XXH3_128bits_digest(st);
    XXH3_freeState(st);
    // Canonical (big-endian) form, so the hex string matches xxhsum's.
    XXH128_canonical_t c;
    XXH128_canonicalFromHash(&c, h);
    Hash128 out;
    std::memcpy(out.b, c.digest, 16);
    return out;
}

Bytes shuffle4(const uint8_t* p, size_t n) {
    Bytes out(n);
    size_t words = n / 4;
    for (size_t b = 0; b < 4; ++b) {
        uint8_t* dst = out.data() + b * words;
        for (size_t i = 0; i < words; ++i) dst[i] = p[i * 4 + b];
    }
    std::memcpy(out.data() + words * 4, p + words * 4, n - words * 4);
    return out;
}

Bytes unshuffle4(const uint8_t* p, size_t n) {
    Bytes out(n);
    size_t words = n / 4;
    for (size_t b = 0; b < 4; ++b) {
        const uint8_t* src = p + b * words;
        for (size_t i = 0; i < words; ++i) out[i * 4 + b] = src[i];
    }
    std::memcpy(out.data() + words * 4, p + words * 4, n - words * 4);
    return out;
}

Bytes compress_payload(const Bytes& raw) {
    Bytes sh = shuffle4(raw.data(), raw.size());
    Bytes out(ZSTD_compressBound(sh.size()));
    size_t r = ZSTD_compress(out.data(), out.size(), sh.data(), sh.size(), 1);
    if (ZSTD_isError(r)) throw std::runtime_error(std::string("zstd: ") + ZSTD_getErrorName(r));
    out.resize(r);
    return out;
}

Bytes decompress_payload(const uint8_t* p, size_t n, bool shuffled) {
    unsigned long long size = ZSTD_getFrameContentSize(p, n);
    if (size == ZSTD_CONTENTSIZE_ERROR || size == ZSTD_CONTENTSIZE_UNKNOWN)
        throw ProtocolError("zstd payload without content size");
    Bytes out(static_cast<size_t>(size));
    size_t r = ZSTD_decompress(out.data(), out.size(), p, n);
    if (ZSTD_isError(r) || r != size) throw ProtocolError("zstd decompression failed");
    if (shuffled) return unshuffle4(out.data(), out.size());
    return out;
}

}  // namespace dm
