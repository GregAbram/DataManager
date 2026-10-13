// Content hashing, 4-byte shuffling and zstd compression (SPEC.md 5.0.1, 8).
#pragma once

#include "wire.hpp"

namespace dm {

// XXH3-128 over: u32 meta_length, meta, u64 data_length, data.
Hash128 item_hash(const std::string& meta, const uint8_t* data, size_t n);

// Byte 0 of every 4-byte word first, then byte 1, ...; a tail of < 4 bytes stays in place.
Bytes shuffle4(const uint8_t* p, size_t n);
Bytes unshuffle4(const uint8_t* p, size_t n);

// Shuffle then zstd level 1 (the spec's scheme). Returns the compressed bytes.
Bytes compress_payload(const Bytes& raw);
// Inverse of compress_payload for a payload whose flags say zstd (+ shuffled).
Bytes decompress_payload(const uint8_t* p, size_t n, bool shuffled);

}  // namespace dm
