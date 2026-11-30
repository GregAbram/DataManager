#include "store.hpp"

#include <algorithm>
#include <clocale>
#include <cmath>
#include <cstdio>
#include <fstream>
#include <locale>
#include <mutex>
#include <regex>
#include <sstream>

#include "codec.hpp"
#include "nlohmann/json.hpp"

#ifdef _WIN32
#include <windows.h>
#else
#include <cerrno>
#include <fcntl.h>
#include <sys/file.h>
#include <unistd.h>
#endif

namespace dm {

using json = nlohmann::json;

static const char* kTypeDirs[] = {"KeyData", "Colormap", "Bounds", "Visibility"};

// ---------------------------------------------------------------- helpers

int type_priority(const std::string& key) {
    auto slash = key.find('/');
    std::string type = key.substr(0, slash);
    if (type == "Colormap" || type == "Bounds" || type == "Visibility") return 0;
    return 1;
}

static double parse_double(const std::string& s, bool* ok) {
    std::istringstream in(s);
    in.imbue(std::locale::classic());
    double v = 0;
    in >> v;
    *ok = !in.fail() && in.eof();
    return v;
}

static std::string format_fixed(double v, int prec) {
    char buf[512];
    std::snprintf(buf, sizeof buf, "%.*f", prec, v);
    std::string s(buf);
    // snprintf honours the C locale's decimal mark; force '.'.
    const char* dp = std::localeconv()->decimal_point;
    if (dp && dp[0] && dp[0] != '.') std::replace(s.begin(), s.end(), dp[0], '.');
    return s;
}

std::string time_to_name(double t) {
    if (t == 0 || std::isnan(t)) return "0";
    double a = std::fabs(t);
    std::string s;
    for (int p = 0; p <= 40; ++p) {
        std::string c = format_fixed(a, p);
        bool ok;
        if (parse_double(c, &ok) == a && ok) { s = c; break; }
    }
    if (s.empty()) {
        s = format_fixed(a, 340);
        while (s.size() > 1 && s.back() == '0') s.pop_back();
        if (s.back() == '.') s.pop_back();
    }
    return t < 0 ? "-" + s : s;
}

static bool valid_path_part(const std::string& p) {
    return !p.empty() && p != "." && p != ".." && p[0] != '.';
}

static bool valid_rel_path(const std::string& s, size_t min_parts) {
    if (s.empty() || s.find('\\') != std::string::npos || s.find(':') != std::string::npos ||
        s.find('\0') != std::string::npos)
        return false;
    size_t parts = 0, start = 0;
    for (;;) {
        size_t e = s.find('/', start);
        std::string part = s.substr(start, e == std::string::npos ? std::string::npos : e - start);
        if (!valid_path_part(part)) return false;
        ++parts;
        if (e == std::string::npos) break;
        start = e + 1;
    }
    return parts >= min_parts;
}

bool valid_key(const std::string& key) { return valid_rel_path(key, 2); }
bool valid_project_name(const std::string& name) { return valid_rel_path(name, 1); }

static std::string read_file_text(const fs::path& p) {
    std::ifstream in(p, std::ios::binary);
    if (!in) throw StoreError("cannot read " + p.string());
    std::ostringstream ss;
    ss << in.rdbuf();
    return ss.str();
}

static Bytes read_file_bytes(const fs::path& p) {
    std::ifstream in(p, std::ios::binary | std::ios::ate);
    if (!in) throw StoreError("cannot read " + p.string());
    auto n = in.tellg();
    Bytes b(static_cast<size_t>(n));
    in.seekg(0);
    if (n > 0) in.read(reinterpret_cast<char*>(b.data()), n);
    return b;
}

static void write_file(const fs::path& p, const void* data, size_t n) {
    std::ofstream out(p, std::ios::binary | std::ios::trunc);
    if (!out) throw StoreError("cannot write " + p.string());
    out.write(static_cast<const char*>(data), std::streamsize(n));
    if (!out) throw StoreError("write failed " + p.string());
}

static void write_file(const fs::path& p, const std::string& s) { write_file(p, s.data(), s.size()); }

static std::string rel_string(const fs::path& p) { return p.generic_string(); }

// Removes dm_* bookkeeping fields from a stored meta document.
static std::string served_meta(const std::string& stored) {
    json j = json::parse(stored, nullptr, false);
    if (j.is_discarded() || !j.is_object()) return stored;
    j.erase("dm_hash");
    j.erase("dm_time");
    j.erase("dm_absent");
    return j.dump();
}

// Negates the bounds centre's z in a KeyData header (see convert_unity_zneg).
static void negate_bounds_z(json& j) {
    if (j.contains("bounds") && j["bounds"].contains("m_Center"))
        j["bounds"]["m_Center"]["z"] = -j["bounds"]["m_Center"].value("z", 0.0);
}

// Negates z of positions, vector arrays and bounds centre for KeyData stored
// by SendToABR.py in its z-negated frame (SPEC.md 7.2).
static void convert_unity_zneg(std::string& meta, Bytes& data) {
    json j = json::parse(meta, nullptr, false);
    if (j.is_discarded() || !j.is_object()) return;
    try {
        int topo = j.value("meshTopology", 0);
        uint64_t np = j.value("num_points", 0);
        uint64_t nci = j.value("num_cell_indices", 0);
        size_t ns = j.contains("scalarArrayNames") ? j["scalarArrayNames"].size() : 0;
        size_t nv = j.contains("vectorArrayNames") ? j["vectorArrayNames"].size() : 0;
        size_t need = 4 * ((topo == 100 ? 0 : 3 * np) + nci + ns * np + nv * 3 * np);
        if (need > data.size()) return;   // malformed header: leave untouched
        float* f = reinterpret_cast<float*>(data.data());
        size_t off = 0;
        if (topo != 100) {
            for (uint64_t i = 0; i < np; ++i) f[3 * i + 2] = -f[3 * i + 2];
            off += 3 * np;
        }
        off += nci + ns * np;
        for (size_t v = 0; v < nv; ++v) {
            float* a = f + off + v * 3 * np;
            for (uint64_t i = 0; i < np; ++i) a[3 * i + 2] = -a[3 * i + 2];
        }
        negate_bounds_z(j);
        meta = j.dump();
    } catch (const json::exception&) {
    }
}

// ---------------------------------------------------------------- ProjectStore

std::unique_ptr<ProjectStore> ProjectStore::open(const fs::path& root, const std::string& project,
                                                 bool create) {
    if (!valid_project_name(project)) throw StoreError("invalid project name: " + project);
    std::unique_ptr<ProjectStore> ps(new ProjectStore());
    ps->name_ = project;
    ps->dir_ = root / fs::path(project);
    if (!fs::exists(ps->dir_)) {
        if (!create) throw StoreError("no such project: " + project);
        fs::create_directories(ps->dir_);
    }
    ps->load_index();
    return ps;
}

std::unique_ptr<ProjectStore> ProjectStore::open_untimed_dir(const fs::path& dir, const std::string& name) {
    std::unique_ptr<ProjectStore> ps(new ProjectStore());
    ps->name_ = name;
    ps->dir_ = dir;
    fs::create_directories(dir);
    ps->load_index();
    return ps;
}

ProjectStore::~ProjectStore() {
    abort_batch();
    unlock_writer();
}

void ProjectStore::load_index() {
    fs::path fmt = dir_ / "format.json";
    if (fs::exists(fmt)) {
        json j = json::parse(read_file_text(fmt), nullptr, false);
        if (j.is_object()) coordinate_frame_ = j.value("coordinate_frame", "paraview");
    }
    std::map<std::string, std::vector<Entry>> tl;
    std::map<std::string, Entry> untimed;
    fs::path log = dir_ / ".dm" / "timeline.log";
    if (fs::exists(log)) {
        std::ifstream in(log);
        std::string line;
        while (std::getline(in, line)) {
            json j = json::parse(line, nullptr, false);
            if (j.is_discarded() || !j.is_object()) continue;   // e.g. truncated last line
            Entry e;
            std::string key = j.value("key", "");
            std::string file = j.value("file", "");
            if (!valid_key(key) || file.empty()) continue;
            if (j.value("untimed", false))
            {
                if (j.value("absent", false)) { untimed.erase(key); continue; }
                Entry u;
                if (!Hash128::from_hex(j.value("hash", ""), u.hash)) continue;
                u.meta_rel = file + ".json";
                u.data_rel = file + ".bin";
                std::error_code ec;
                u.data_size = fs::file_size(dir_ / u.data_rel, ec);
                tl.erase(key);   // a key switched to untimed loses its timeline (5.8)
                untimed[key] = u;
                continue;
            }
            untimed.erase(key);   // and one switched to timed, its untimed version
            e.t = j.value("t", 0.0);
            e.absent = j.value("absent", false);
            e.meta_rel = file + ".tstep";
            if (!e.absent) {
                if (!Hash128::from_hex(j.value("hash", ""), e.hash)) continue;
                e.data_rel = file + ".bin";
                std::error_code ec;
                e.data_size = fs::file_size(dir_ / e.data_rel, ec);
                if (ec) e.data_size = 0;
            }
            insert_entry(tl, key, e);
        }
    } else {
        bool had_static = false;
        scan_files(tl, untimed, had_static);
        // Data with neither format.json nor a timeline was written by
        // ABREngine/SendToABR.py, in its z-negated frame (SPEC.md 7.2).
        if (!fs::exists(fmt) && !tl.empty()) coordinate_frame_ = "unity-zneg";
    }
    std::unique_lock<std::shared_mutex> lk(mu_);
    timelines_ = std::move(tl);
    untimed_ = std::move(untimed);
    rebuild_times();
}

void ProjectStore::insert_entry(std::map<std::string, std::vector<Entry>>& tl,
                                const std::string& key, const Entry& e) {
    auto& v = tl[key];
    auto it = std::lower_bound(v.begin(), v.end(), e.t,
                               [](const Entry& a, double t) { return a.t < t; });
    if (it != v.end() && it->t == e.t)
        *it = e;
    else
        v.insert(it, e);
}

void ProjectStore::rebuild_times() {
    times_.clear();
    for (auto& kv : timelines_)
        for (auto& e : kv.second) times_.insert(e.t);
}

void ProjectStore::scan_files(std::map<std::string, std::vector<Entry>>& out,
                              std::map<std::string, Entry>& untimed, bool& had_static) const {
    static const std::regex tstep_re(R"(^(.*?)-(-?[0-9]+(?:\.[0-9]+)?)$)");
    std::error_code ec;
    for (auto& top : fs::directory_iterator(dir_, ec)) {
        if (!top.is_directory()) continue;
        std::string type = top.path().filename().string();
        if (!valid_path_part(type)) continue;
        std::vector<fs::path> jsons;
        for (auto& f : fs::recursive_directory_iterator(top.path(), ec)) {
            if (!f.is_regular_file()) continue;
            fs::path p = f.path();
            std::string ext = p.extension().string();
            if (ext == ".json") {
                std::string stem = p.stem().string();
                if (stem.size() > 2 && stem.compare(stem.size() - 2, 2, ".u") == 0) {
                    // Untimed item: <Name>.u.json + <Name>.u.bin (7.5a)
                    fs::path rel_dir = fs::relative(p.parent_path(), dir_);
                    std::string key = rel_string(rel_dir / stem.substr(0, stem.size() - 2));
                    fs::path bin = p.parent_path() / (stem + ".bin");
                    if (!valid_key(key) || !fs::exists(bin)) continue;
                    try {
                        std::string stored = read_file_text(p);
                        json j = json::parse(stored, nullptr, false);
                        Entry u;
                        u.meta_rel = rel_string(rel_dir / p.filename());
                        u.data_rel = rel_string(rel_dir / bin.filename());
                        u.data_size = fs::file_size(bin);
                        if (!(j.is_object() && j.contains("dm_hash") &&
                              Hash128::from_hex(j["dm_hash"].get<std::string>(), u.hash))) {
                            Bytes d = read_file_bytes(bin);
                            u.hash = item_hash(served_meta(stored), d.data(), d.size());
                        }
                        untimed[key] = u;
                    } catch (const std::exception&) {
                    }
                    continue;
                }
                jsons.push_back(p);
                continue;
            }
            if (ext != ".tstep") continue;
            std::smatch m;
            std::string stem = p.stem().string();
            if (!std::regex_match(stem, m, tstep_re)) continue;
            fs::path rel_dir = fs::relative(p.parent_path(), dir_);
            std::string key = rel_string(rel_dir / m[1].str());
            if (!valid_key(key)) continue;
            bool ok;
            double t = parse_double(m[2].str(), &ok);
            if (!ok) continue;
            try {
                std::string stored = read_file_text(p);
                json j = json::parse(stored, nullptr, false);
                Entry e;
                e.t = (j.is_object() && j.contains("dm_time")) ? j["dm_time"].get<double>() : t;
                e.absent = j.is_object() && j.value("dm_absent", false);
                e.meta_rel = rel_string(rel_dir / p.filename());
                if (!e.absent) {
                    fs::path bin = p;
                    bin.replace_extension(".bin");
                    if (!fs::exists(bin)) continue;
                    e.data_rel = rel_string(rel_dir / bin.filename());
                    e.data_size = fs::file_size(bin);
                    if (!(j.is_object() && j.contains("dm_hash") &&
                          Hash128::from_hex(j["dm_hash"].get<std::string>(), e.hash))) {
                        Bytes d = read_file_bytes(bin);
                        e.hash = item_hash(served_meta(stored), d.data(), d.size());
                    }
                }
                insert_entry(out, key, e);
            } catch (const std::exception&) {
                continue;
            }
        }
        // Static ABR items: Name.json + Name.bin with no timesteps.
        for (auto& p : jsons) {
            if (p.stem().string().size() > 2 && p.filename().string().find(".u.json") != std::string::npos) continue;
            fs::path rel_dir = fs::relative(p.parent_path(), dir_);
            std::string key = rel_string(rel_dir / p.stem());
            if (!valid_key(key) || out.count(key)) continue;
            fs::path bin = p;
            bin.replace_extension(".bin");
            if (!fs::exists(bin)) continue;
            try {
                Entry e;
                e.t = 0;
                e.meta_rel = rel_string(rel_dir / p.filename());
                e.data_rel = rel_string(rel_dir / bin.filename());
                e.data_size = fs::file_size(bin);
                Bytes d = read_file_bytes(bin);
                e.hash = item_hash(served_meta(read_file_text(p)), d.data(), d.size());
                insert_entry(out, key, e);
                had_static = true;
            } catch (const std::exception&) {
            }
        }
    }
}

const Entry* ProjectStore::current_at(const std::string& key, double t) const {
    auto it = timelines_.find(key);
    if (it == timelines_.end()) return nullptr;
    auto& v = it->second;
    auto e = std::upper_bound(v.begin(), v.end(), t,
                              [](double t, const Entry& a) { return t < a.t; });
    if (e == v.begin()) return nullptr;
    return &*(e - 1);
}

bool ProjectStore::find_entry(const std::string& key, const Hash128& h, Entry& out) const {
    std::shared_lock<std::shared_mutex> lk(mu_);
    auto u = untimed_.find(key);
    if (u != untimed_.end() && u->second.hash == h) {
        out = u->second;
        return true;
    }
    auto it = timelines_.find(key);
    if (it == timelines_.end()) return false;
    for (auto& e : it->second)
        if (!e.absent && e.hash == h) {
            out = e;
            return true;
        }
    return false;
}

std::vector<SnapshotItem> ProjectStore::snapshot(double t) const {
    std::shared_lock<std::shared_mutex> lk(mu_);
    std::vector<SnapshotItem> out;
    for (auto& kv : timelines_) {
        const Entry* e = current_at(kv.first, t);
        if (e && !e->absent) out.push_back({kv.first, *e});
    }
    for (auto& kv : untimed_) out.push_back({kv.first, kv.second});
    return out;
}

std::vector<double> ProjectStore::times() const {
    std::shared_lock<std::shared_mutex> lk(mu_);
    return std::vector<double>(times_.begin(), times_.end());
}

std::vector<double> ProjectStore::item_times(const std::string& key) const {
    std::shared_lock<std::shared_mutex> lk(mu_);
    std::vector<double> out;
    auto it = timelines_.find(key);
    if (it != timelines_.end())
        for (auto& e : it->second) out.push_back(e.t);
    return out;
}

std::vector<std::string> ProjectStore::keys() const {
    std::shared_lock<std::shared_mutex> lk(mu_);
    std::vector<std::string> out;
    for (auto& kv : timelines_) out.push_back(kv.first);
    for (auto& kv : untimed_) out.push_back(kv.first);
    return out;
}

bool ProjectStore::empty() const {
    std::shared_lock<std::shared_mutex> lk(mu_);
    return times_.empty();
}

double ProjectStore::min_time() const {
    std::shared_lock<std::shared_mutex> lk(mu_);
    return times_.empty() ? 0 : *times_.begin();
}

double ProjectStore::max_time() const {
    std::shared_lock<std::shared_mutex> lk(mu_);
    return times_.empty() ? 0 : *times_.rbegin();
}

void ProjectStore::read_item(const std::string& key, const Entry& e, std::string& meta,
                             Bytes& data) const {
    std::shared_lock<std::shared_mutex> lk(mu_);
    meta = served_meta(read_file_text(dir_ / e.meta_rel));
    data = read_file_bytes(dir_ / e.data_rel);
    lk.unlock();
    if (coordinate_frame_ == "unity-zneg" && key.rfind("KeyData/", 0) == 0)
        convert_unity_zneg(meta, data);
}

int ProjectStore::entry_at(const std::string& key, double t, Entry& out) const {
    std::shared_lock<std::shared_mutex> lk(mu_);
    auto u = untimed_.find(key);
    if (u != untimed_.end()) {
        out = u->second;
        return kDataOk;
    }
    if (!timelines_.count(key)) return kDataNoItem;
    const Entry* e = std::isnan(t) ? nullptr : current_at(key, t);
    if (!e || e->absent) return kDataAbsent;
    out = *e;
    return kDataOk;
}

bool ProjectStore::negates_z(const std::string& key) const {
    return coordinate_frame_ == "unity-zneg" && key.rfind("KeyData/", 0) == 0;
}

std::string ProjectStore::read_meta(const std::string& key, const Entry& e) const {
    std::shared_lock<std::shared_mutex> lk(mu_);
    std::string meta = served_meta(read_file_text(dir_ / e.meta_rel));
    lk.unlock();
    if (negates_z(key)) {
        json j = json::parse(meta, nullptr, false);
        if (j.is_object()) {
            negate_bounds_z(j);
            meta = j.dump();
        }
    }
    return meta;
}

bool ProjectStore::read_data(const Entry& e, const std::vector<std::pair<uint64_t, uint64_t>>& ranges,
                             uint8_t* out) const {
    std::shared_lock<std::shared_mutex> lk(mu_);   // a writer may be replacing the file
    std::ifstream in(dir_ / e.data_rel, std::ios::binary);
    if (!in) return false;
    in.seekg(0, std::ios::end);
    uint64_t size = uint64_t(in.tellg());
    for (auto& r : ranges) {
        if (r.first > size || r.second > size - r.first) return false;
        in.seekg(std::streamoff(r.first));
        in.read(reinterpret_cast<char*>(out), std::streamsize(r.second));
        if (!in) return false;
        out += r.second;
    }
    return true;
}

// ---------------------------------------------------------------- writer

bool ProjectStore::try_lock_writer(const std::string& holder) {
    if (writer_locked()) return false;   // another session in this process holds it
    fs::create_directories(dir_ / ".dm");
    fs::path lp = dir_ / ".dm" / "lock";
    json info = {{"holder", holder}};
#ifdef _WIN32
    HANDLE h = CreateFileW(lp.wstring().c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
                           OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    std::string s = info.dump();
    DWORD w;
    SetEndOfFile(h);
    WriteFile(h, s.data(), DWORD(s.size()), &w, nullptr);
    lock_handle_ = h;
    lock_fd_ = 1;
    info["pid"] = int(GetCurrentProcessId());
#else
    int fd = ::open(lp.c_str(), O_RDWR | O_CREAT, 0644);
    if (fd < 0) return false;
    if (flock(fd, LOCK_EX | LOCK_NB) != 0) {
        // Held by another writer. Some filesystems, such as Android's shared
        // storage (/sdcard), can't lock at all: write unlocked there.
        if (errno == EWOULDBLOCK || errno == EAGAIN || errno == EINTR) {
            ::close(fd);
            return false;
        }
    }
    info["pid"] = int(getpid());
    char host[256] = {};
    gethostname(host, sizeof host - 1);
    info["host"] = host;
    std::string s = info.dump();
    if (ftruncate(fd, 0) == 0 && ::write(fd, s.data(), s.size()) < 0) {
        // diagnostics only
    }
    lock_fd_ = fd;
#endif
    try {
        normalize_for_writing();
    } catch (...) {
        unlock_writer();
        throw;
    }
    return true;
}

void ProjectStore::unlock_writer() {
    if (!writer_locked()) return;
#ifdef _WIN32
    CloseHandle(static_cast<HANDLE>(lock_handle_));
    lock_handle_ = nullptr;
#else
    flock(lock_fd_, LOCK_UN);
    ::close(lock_fd_);
#endif
    lock_fd_ = -1;
}

// Called once a writer holds the lock: makes sure format.json and
// timeline.log exist and that static ABR items are converted to timesteps,
// so that overall <Name>.json headers can be rewritten freely.
void ProjectStore::normalize_for_writing() {
    fs::path fmt = dir_ / "format.json";
    fs::path log = dir_ / ".dm" / "timeline.log";
    bool imported = !fs::exists(log) && !timelines_.empty();
    if (!fs::exists(fmt)) {
        coordinate_frame_ = imported ? "unity-zneg" : "paraview";
        json j = {{"format", "dm-store"},
                  {"version", 1},
                  {"project", name_},
                  {"coordinate_frame", coordinate_frame_}};
        write_file(fmt, j.dump(2) + "\n");
    }
    if (fs::exists(log)) return;

    std::unique_lock<std::shared_mutex> lk(mu_);
    for (auto& kv : timelines_) {
        for (auto& e : kv.second) {
            if (e.meta_rel.size() < 5 || e.meta_rel.compare(e.meta_rel.size() - 5, 5, ".json") != 0)
                continue;
            // Static item: move Name.json/.bin to Name-0.tstep/.bin.
            fs::path meta = dir_ / e.meta_rel;
            fs::path stem = meta;
            stem.replace_extension("");
            fs::path tstep = stem.string() + "-0.tstep";
            fs::path bin = stem.string() + "-0.bin";
            json j = json::parse(read_file_text(meta), nullptr, false);
            if (!j.is_object()) j = json::object();
            j["dm_hash"] = e.hash.hex();
            j["dm_time"] = 0.0;
            write_file(tstep, j.dump());
            fs::rename(dir_ / e.data_rel, bin);
            e.meta_rel = rel_string(fs::relative(tstep, dir_));
            e.data_rel = rel_string(fs::relative(bin, dir_));
        }
    }
    fs::create_directories(log.parent_path());
    {
        std::ofstream out(log, std::ios::trunc);
        for (auto& kv : untimed_) {
            json j = {{"untimed", true}, {"key", kv.first}, {"hash", kv.second.hash.hex()},
                      {"file", kv.second.meta_rel.substr(0, kv.second.meta_rel.size() - 5)}};
            out << j.dump() << "\n";
        }
        for (auto& kv : timelines_)
            for (auto& e : kv.second) {
                json j = {{"t", e.t}, {"key", kv.first},
                          {"file", e.meta_rel.substr(0, e.meta_rel.size() - 6)}};
                if (e.absent) j["absent"] = true;
                else j["hash"] = e.hash.hex();
                out << j.dump() << "\n";
            }
    }
    std::vector<std::string> keys;
    for (auto& kv : timelines_) keys.push_back(kv.first);
    lk.unlock();
    for (auto& k : keys) write_overall_header(k);
}

void ProjectStore::begin_batch(double t) {
    if (!writer_locked()) throw StoreError("project not locked for writing");
    abort_batch();
    in_batch_ = true;
    batch_t_ = t;
}

bool ProjectStore::stage_item(const std::string& key, const std::string& meta, const uint8_t* data,
                              size_t n) {
    if (!in_batch_) throw StoreError("item outside a batch");
    if (!valid_key(key)) throw StoreError("invalid key: " + key);
    Hash128 h = item_hash(meta, data, n);
    // Later items for the same key in one batch replace earlier ones.
    for (auto it = staged_.begin(); it != staged_.end(); ++it)
        if (it->key == key) {
            if (!it->meta_tmp.empty()) fs::remove(it->meta_tmp);
            if (!it->data_tmp.empty()) fs::remove(it->data_tmp);
            staged_.erase(it);
            break;
        }
    {
        std::shared_lock<std::shared_mutex> lk(mu_);
        const Entry* cur = current_at(key, batch_t_);
        if (cur && !cur->absent && cur->hash == h) return false;
    }
    json j = json::parse(meta, nullptr, false);
    if (j.is_discarded() || !j.is_object()) throw StoreError("item meta is not a JSON object: " + key);
    j["dm_hash"] = h.hex();
    j["dm_time"] = batch_t_;

    std::string stem = key + "-" + time_to_name(batch_t_);
    fs::path base = dir_ / fs::path(stem);
    fs::create_directories(base.parent_path());
    Staged s;
    s.key = key;
    s.meta_tmp = base.string() + ".tstep.tmp";
    s.data_tmp = base.string() + ".bin.tmp";
    write_file(s.meta_tmp, j.dump());
    write_file(s.data_tmp, data, n);
    s.entry.t = batch_t_;
    s.entry.hash = h;
    s.entry.meta_rel = stem + ".tstep";
    s.entry.data_rel = stem + ".bin";
    s.entry.data_size = n;
    staged_.push_back(std::move(s));
    return true;
}

bool ProjectStore::stage_remove(const std::string& key) {
    if (!in_batch_) throw StoreError("remove outside a batch");
    if (!valid_key(key)) throw StoreError("invalid key: " + key);
    for (auto it = staged_.begin(); it != staged_.end(); ++it)
        if (it->key == key) {
            if (!it->meta_tmp.empty()) fs::remove(it->meta_tmp);
            if (!it->data_tmp.empty()) fs::remove(it->data_tmp);
            staged_.erase(it);
            break;
        }
    {
        std::shared_lock<std::shared_mutex> lk(mu_);
        const Entry* cur = current_at(key, batch_t_);
        if (!cur || cur->absent) return false;
    }
    std::string stem = key + "-" + time_to_name(batch_t_);
    fs::path base = dir_ / fs::path(stem);
    fs::create_directories(base.parent_path());
    Staged s;
    s.key = key;
    s.meta_tmp = base.string() + ".tstep.tmp";
    json j = {{"dm_absent", true}, {"dm_time", batch_t_}};
    write_file(s.meta_tmp, j.dump());
    s.entry.t = batch_t_;
    s.entry.absent = true;
    s.entry.meta_rel = stem + ".tstep";
    staged_.push_back(std::move(s));
    return true;
}

void ProjectStore::append_log(const std::vector<std::pair<std::string, Entry>>& entries) {
    std::ofstream out(dir_ / ".dm" / "timeline.log", std::ios::app);
    for (auto& [key, e] : entries) {
        json j = {{"t", e.t}, {"key", key},
                  {"file", e.meta_rel.substr(0, e.meta_rel.size() - 6)}};
        if (e.absent) j["absent"] = true;
        else j["hash"] = e.hash.hex();
        out << j.dump() << "\n";
    }
    out.flush();
    if (!out) throw StoreError("cannot append to timeline.log");
}

size_t ProjectStore::commit_batch() {
    if (!in_batch_) return 0;
    std::vector<std::pair<std::string, Entry>> added;
    {
        std::unique_lock<std::shared_mutex> lk(mu_);
        for (auto& s : staged_) {
            // An untimed key written in a batch becomes timed: its untimed
            // version is dropped (5.8).
            auto u = untimed_.find(s.key);
            if (u != untimed_.end()) {
                std::error_code ec;
                fs::remove(dir_ / u->second.meta_rel, ec);
                fs::remove(dir_ / u->second.data_rel, ec);
                untimed_.erase(u);
            }
            fs::path meta = dir_ / s.entry.meta_rel;
            fs::rename(s.meta_tmp, meta);
            fs::path bin = meta;
            bin.replace_extension(".bin");
            if (!s.data_tmp.empty()) fs::rename(s.data_tmp, bin);
            else fs::remove(bin);   // absent replacing a present entry at the same time
            insert_entry(timelines_, s.key, s.entry);
            added.emplace_back(s.key, s.entry);
        }
        if (!added.empty()) append_log(added);
        rebuild_times();
    }
    staged_.clear();
    in_batch_ = false;
    std::set<std::string> keys;
    for (auto& a : added) keys.insert(a.first);
    for (auto& k : keys) write_overall_header(k);
    return added.size();
}

void ProjectStore::abort_batch() {
    for (auto& s : staged_) {
        std::error_code ec;
        if (!s.meta_tmp.empty()) fs::remove(s.meta_tmp, ec);
        if (!s.data_tmp.empty()) fs::remove(s.data_tmp, ec);
    }
    staged_.clear();
    in_batch_ = false;
}

// <Name>.json: for KeyData, the newest version's header with scalar ranges
// widened to cover every stored timestep (SPEC.md 7.4).
void ProjectStore::write_overall_header(const std::string& key) {
    std::vector<Entry> entries;
    {
        std::shared_lock<std::shared_mutex> lk(mu_);
        auto it = timelines_.find(key);
        if (it == timelines_.end()) return;
        entries = it->second;
    }
    fs::path out = dir_ / fs::path(key + ".json");
    if (key.rfind("KeyData/", 0) != 0) {
        write_file(out, json({{"type", key.substr(0, key.find('/'))}}).dump());
        return;
    }
    json latest;
    std::map<std::string, std::pair<double, double>> ranges;
    for (auto& e : entries) {
        if (e.absent) continue;
        json j = json::parse(read_file_text(dir_ / e.meta_rel), nullptr, false);
        if (!j.is_object()) continue;
        latest = j;
        try {
            auto& names = j.at("scalarArrayNames");
            auto& mins = j.at("scalarMins");
            auto& maxs = j.at("scalarMaxes");
            for (size_t i = 0; i < names.size() && i < mins.size() && i < maxs.size(); ++i) {
                std::string n = names[i].get<std::string>();
                double lo = mins[i].get<double>(), hi = maxs[i].get<double>();
                auto r = ranges.find(n);
                if (r == ranges.end()) ranges[n] = {lo, hi};
                else r->second = {std::min(r->second.first, lo), std::max(r->second.second, hi)};
            }
        } catch (const json::exception&) {
        }
    }
    if (latest.is_null()) return;
    latest.erase("dm_hash");
    latest.erase("dm_time");
    try {
        auto& names = latest.at("scalarArrayNames");
        json mins = json::array(), maxs = json::array();
        for (auto& n : names) {
            auto& r = ranges[n.get<std::string>()];
            mins.push_back(r.first);
            maxs.push_back(r.second);
        }
        latest["scalarMins"] = mins;
        latest["scalarMaxes"] = maxs;
    } catch (const json::exception&) {
    }
    std::string tmp = out.string() + ".tmp";
    write_file(tmp, latest.dump());
    fs::rename(tmp, out);
}

// ---------------------------------------------------------------- untimed items

bool ProjectStore::put_untimed(const std::string& key, const std::string& meta, const uint8_t* data,
                               size_t n, bool* changed, std::string* err) {
    *changed = false;
    if (!valid_key(key)) { *err = "invalid key: " + key; return false; }
    json j = json::parse(meta.empty() ? std::string("{}") : meta, nullptr, false);
    if (j.is_discarded() || !j.is_object()) { *err = "meta is not a JSON object"; return false; }
    Hash128 h = item_hash(meta, data, n);
    {
        std::shared_lock<std::shared_mutex> lk(mu_);
        auto it = untimed_.find(key);
        if (it != untimed_.end() && it->second.hash == h) return true;   // unchanged
    }
    j["dm_hash"] = h.hex();
    fs::path base = dir_ / fs::path(key + ".u");
    fs::create_directories(base.parent_path());
    std::string meta_tmp = base.string() + ".json.tmp", data_tmp = base.string() + ".bin.tmp";
    write_file(meta_tmp, j.dump());
    write_file(data_tmp, data, n);
    Entry e;
    e.hash = h;
    e.meta_rel = key + ".u.json";
    e.data_rel = key + ".u.bin";
    e.data_size = n;
    std::unique_lock<std::shared_mutex> lk(mu_);
    // A key with timed entries becomes untimed: its timeline is dropped (5.8).
    auto tl = timelines_.find(key);
    if (tl != timelines_.end()) {
        std::error_code ec;
        for (auto& old : tl->second) {
            fs::remove(dir_ / old.meta_rel, ec);
            if (!old.data_rel.empty()) fs::remove(dir_ / old.data_rel, ec);
        }
        fs::remove(dir_ / fs::path(key + ".json"), ec);   // its overall header (7.4)
        timelines_.erase(tl);
        rebuild_times();
    }
    fs::rename(meta_tmp, dir_ / e.meta_rel);
    fs::rename(data_tmp, dir_ / e.data_rel);
    untimed_[key] = e;
    fs::create_directories(dir_ / ".dm");
    std::ofstream out(dir_ / ".dm" / "timeline.log", std::ios::app);
    out << json({{"untimed", true}, {"key", key}, {"hash", h.hex()}, {"file", key + ".u"}}).dump() << "\n";
    *changed = true;
    return true;
}

bool ProjectStore::remove_untimed(const std::string& key, bool* changed, std::string* err) {
    *changed = false;
    if (!valid_key(key)) { *err = "invalid key: " + key; return false; }
    std::unique_lock<std::shared_mutex> lk(mu_);
    auto it = untimed_.find(key);
    if (it == untimed_.end()) return true;
    std::error_code ec;
    fs::remove(dir_ / it->second.meta_rel, ec);
    fs::remove(dir_ / it->second.data_rel, ec);
    untimed_.erase(it);
    std::ofstream out(dir_ / ".dm" / "timeline.log", std::ios::app);
    out << json({{"untimed", true}, {"key", key}, {"absent", true}, {"file", key + ".u"}}).dump() << "\n";
    *changed = true;
    return true;
}

// ---------------------------------------------------------------- listing

static bool is_project_dir(const fs::path& d) {
    if (fs::exists(d / "format.json") || fs::exists(d / ".dm")) return true;
    for (auto t : kTypeDirs)
        if (fs::is_directory(d / t)) return true;
    return false;
}

static void walk_projects(const fs::path& root, const fs::path& d, int depth,
                          std::vector<std::string>& out) {
    std::error_code ec;
    if (d != root && is_project_dir(d)) {
        out.push_back(rel_string(fs::relative(d, root)));
        return;
    }
    if (depth == 0) return;
    for (auto& e : fs::directory_iterator(d, ec)) {
        if (!e.is_directory()) continue;
        std::string n = e.path().filename().string();
        if (n.empty() || n[0] == '.') continue;
        walk_projects(root, e.path(), depth - 1, out);
    }
}

bool is_project(const fs::path& root, const std::string& name) {
    if (!valid_project_name(name)) return false;
    std::error_code ec;
    fs::path d = root / fs::path(name);
    return fs::is_directory(d, ec) && is_project_dir(d);
}

std::vector<std::string> list_projects(const fs::path& root) {
    std::vector<std::string> out;
    if (fs::is_directory(root)) walk_projects(root, root, 6, out);
    std::sort(out.begin(), out.end());
    return out;
}

}  // namespace dm
