// Wire protocol: byte encoding, message types and framing (SPEC.md section 5).
#pragma once

#include <cstdint>
#include <cstring>
#include <stdexcept>
#include <string>
#include <vector>

namespace dm {

using Bytes = std::vector<uint8_t>;

struct ProtocolError : std::runtime_error {
    using std::runtime_error::runtime_error;
};

// 128-bit content hash (SPEC.md section 8).
struct Hash128 {
    uint8_t b[16] = {};
    bool operator==(const Hash128& o) const { return std::memcmp(b, o.b, 16) == 0; }
    bool operator!=(const Hash128& o) const { return !(*this == o); }
    bool operator<(const Hash128& o) const { return std::memcmp(b, o.b, 16) < 0; }
    std::string hex() const;
    static bool from_hex(const std::string& s, Hash128& out);
};

constexpr uint32_t kMagic = 0x52474D44;   // bytes 'D','M','G','R' little-endian
constexpr uint16_t kProtocolMajor = 2;
constexpr uint16_t kProtocolMinor = 0;
constexpr size_t   kHeaderSize = 16;

enum Flags : uint16_t {
    kFlagZstd     = 1u << 0,
    kFlagShuffled = 1u << 1,
};

enum Capability : uint32_t {
    kCapZstd          = 1u << 0,   // can decode shuffle + zstd
    kCapWantsCompress = 1u << 1,   // client asks for compressed ITEMs
    kCapDataAccess    = 1u << 3,   // WELCOME: answers GET_INFO and GET_VALUES (SPEC.md 17.5)
};

enum Role : uint8_t { kRoleSource = 1, kRoleClient = 2, kRoleControl = 3 };

enum RejectCode : uint16_t {
    kRejectVersion = 1, kRejectLocked = 2, kRejectNoProject = 3,
    kRejectBadRequest = 4, kRejectUnauthorised = 5,
};

enum MsgType : uint16_t {
    kHello = 1, kWelcome = 2, kReject = 3, kError = 4, kPing = 5, kPong = 6,

    kSrcBatchBegin = 10, kSrcItem = 11, kSrcRemove = 12, kSrcBatchEnd = 13,
    kBatchStored = 14,

    kPut = 15, kRemoveUntimed = 16, kPutStored = 17,

    kBatchBegin = 20, kManifest = 21, kItem = 22, kBatchEnd = 23, kBatchAck = 24,
    kSetItems = 25, kGetTimeRange = 26, kTimeRange = 27,

    // States and time (SPEC.md 14). Replies to SAVE_STATE, SET_CURRENT_STATE
    // and DELETE_STATE are PUT_STORED with the request id.
    kMoveTo = 32, kListProjects = 38, kSweep = 39,
    kTimeState = 40, kProjectList = 41,
    kSaveState = 42, kSetCurrentState = 43, kListStates = 44, kStateList = 45,
    kState = 46, kDataNotice = 47, kSetState = 48, kDeleteState = 49,

    // Upstream and cache (SPEC.md 15).
    kUpstreamStatus = 50,

    // Data access (SPEC.md 17.5).
    kGetInfo = 106, kInfo = 107, kGetValues = 108, kValues = 109,
};

// Per-item status in INFO and VALUES (SPEC.md 17.3).
enum DataStatus : uint8_t {
    kDataOk = 0, kDataNoItem = 1, kDataAbsent = 2, kDataChanged = 3, kDataNotHeld = 4,
    kDataBadRequest = 5,
};

// GET_VALUES selections (SPEC.md 17.5).
enum ValuesSelect : uint8_t { kSelectPoints = 0, kSelectCells = 1, kSelectAll = 2 };

// UPSTREAM_STATUS values (SPEC.md 15.6).
enum UpstreamState : uint8_t { kUpstreamOnline = 0, kUpstreamSyncing = 1, kUpstreamOffline = 2 };

enum SweepMode : uint8_t { kSweepStop = 0, kSweepLoop = 1, kSweepBounce = 2 };

// Little-endian writer.
class Writer {
public:
    Bytes buf;
    void u8(uint8_t v) { buf.push_back(v); }
    void u16(uint16_t v) { put(&v, 2); }
    void u32(uint32_t v) { put(&v, 4); }
    void u64(uint64_t v) { put(&v, 8); }
    void i32(int32_t v) { put(&v, 4); }
    void f64(double v) { put(&v, 8); }
    void str(const std::string& s) { u32(uint32_t(s.size())); raw(s.data(), s.size()); }
    void hash(const Hash128& h) { raw(h.b, 16); }
    void raw(const void* p, size_t n) {
        const uint8_t* c = static_cast<const uint8_t*>(p);
        buf.insert(buf.end(), c, c + n);
    }
private:
    // All supported targets are little-endian; static_assert-equivalent check in wire.cpp.
    void put(const void* p, size_t n) { raw(p, n); }
};

// Little-endian reader over a byte range; throws ProtocolError on overrun.
class Reader {
public:
    Reader(const uint8_t* p, size_t n) : p_(p), n_(n) {}
    explicit Reader(const Bytes& b) : Reader(b.data(), b.size()) {}
    uint8_t u8() { uint8_t v; get(&v, 1); return v; }
    uint16_t u16() { uint16_t v; get(&v, 2); return v; }
    uint32_t u32() { uint32_t v; get(&v, 4); return v; }
    uint64_t u64() { uint64_t v; get(&v, 8); return v; }
    int32_t i32() { int32_t v; get(&v, 4); return v; }
    double f64() { double v; get(&v, 8); return v; }
    std::string str() {
        uint32_t n = u32();
        need(n);
        std::string s(reinterpret_cast<const char*>(p_ + off_), n);
        off_ += n;
        return s;
    }
    Hash128 hash() { Hash128 h; get(h.b, 16); return h; }
    // Returns a pointer into the underlying buffer and advances.
    const uint8_t* take(size_t n) { need(n); const uint8_t* r = p_ + off_; off_ += n; return r; }
    size_t remaining() const { return n_ - off_; }
private:
    void need(size_t n) {
        if (n > n_ - off_) throw ProtocolError("message truncated");
    }
    void get(void* dst, size_t n) { need(n); std::memcpy(dst, p_ + off_, n); off_ += n; }
    const uint8_t* p_;
    size_t n_, off_ = 0;
};

struct Frame {
    uint16_t type = 0;
    uint16_t flags = 0;
    Bytes payload;   // as received (possibly compressed) until decode_payload()
};

// Encodes the 16-byte header for a payload.
Bytes encode_header(uint16_t type, uint16_t flags, uint64_t length);

// Undoes compression/shuffling in place according to frame.flags.
void decode_payload(Frame& f);

// Item payload shared by source ITEM (no hash) and client ITEM (with hash).
struct ItemBody {
    std::string key;
    Hash128 hash;          // client ITEM only
    std::string meta;      // UTF-8 JSON
    Bytes data;
};
Bytes encode_src_item(const std::string& key, const std::string& meta, const uint8_t* data, size_t n);
Bytes encode_client_item(const std::string& key, const Hash128& h, const std::string& meta,
                         const uint8_t* data, size_t n);
ItemBody decode_src_item(const Bytes& payload);
ItemBody decode_client_item(const Bytes& payload);

struct Hello {
    uint16_t major = kProtocolMajor, minor = kProtocolMinor;
    uint8_t role = kRoleClient;
    uint32_t capabilities = 0;
    std::string peer_name, project, token;
    // Client/control: the state to follow ("" = the DM's current state).
    // Source: a state to create or add this project to ("" = none).
    std::string state;
    // A DM linking to its upstream: its own id and those of the DMs below it
    // (SPEC.md 15.2a). Empty for peers that aren't DMs.
    std::vector<Hash128> dm_ids;
};
Bytes encode_hello(const Hello& h);
Hello decode_hello(const Bytes& payload);

// Valid state names: one path part (no '/'), not starting with '.', at most 128 bytes.
bool valid_state_name(const std::string& name);

}  // namespace dm
