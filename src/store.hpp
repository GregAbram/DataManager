// On-disk store: ABR-compatible project directories plus a timeline index
// (SPEC.md section 7).
#pragma once

#include <filesystem>
#include <map>
#include <memory>
#include <set>
#include <shared_mutex>
#include <string>
#include <vector>

#include "wire.hpp"

namespace dm {

namespace fs = std::filesystem;

struct StoreError : std::runtime_error {
    using std::runtime_error::runtime_error;
};

// One timeline entry for one key.
struct Entry {
    double t = 0;
    bool absent = false;
    Hash128 hash;
    std::string meta_rel;   // meta file, relative to the project dir ("KeyData/a-0.5.tstep")
    std::string data_rel;   // data file ("KeyData/a-0.5.bin"); empty if absent
    uint64_t data_size = 0;
};

struct SnapshotItem {
    std::string key;
    Entry entry;
};

// Priority from SPEC.md section 6: metadata-like types first.
int type_priority(const std::string& key);

// Fixed-point decimal with no exponent, shortest form that round-trips.
std::string time_to_name(double t);

bool valid_key(const std::string& key);
bool valid_project_name(const std::string& name);

class ProjectStore {
public:
    // Opens (or with create=true, creates) <root>/<project>. Builds the
    // index from timeline.log, or by scanning files if there is none.
    static std::unique_ptr<ProjectStore> open(const fs::path& root, const std::string& project,
                                              bool create);
    // Opens (creating if needed) a directory that holds only untimed items,
    // such as <store>/.visassets (SPEC.md 14.3). Its name is not a project name.
    static std::unique_ptr<ProjectStore> open_untimed_dir(const fs::path& dir, const std::string& name);
    ~ProjectStore();

    const std::string& name() const { return name_; }
    const fs::path& dir() const { return dir_; }

    // ---- reading (thread-safe) ----
    std::vector<SnapshotItem> snapshot(double t) const;
    std::vector<double> times() const;       // sorted, unique
    // Entry times of one key (empty if none), sorted.
    std::vector<double> item_times(const std::string& key) const;
    // An entry of `key` with hash `h`, timed or untimed. False if none.
    bool find_entry(const std::string& key, const Hash128& h, Entry& out) const;
    // Timed and untimed keys.
    std::vector<std::string> keys() const;
    bool empty() const;
    double min_time() const;
    double max_time() const;
    // Reads meta (dm_* fields removed) and data for an entry. Applies the
    // coordinate-frame conversion for imported "unity-zneg" data.
    void read_item(const std::string& key, const Entry& e, std::string& meta, Bytes& data) const;
    // The version of `key` in effect at t (SPEC.md 17.3): an untimed key's
    // one version, whatever t; a timed key's from its timeline, where NaN
    // finds nothing. Returns kDataOk, kDataNoItem or kDataAbsent.
    int entry_at(const std::string& key, double t, Entry& out) const;
    // An entry's meta as read_item gives it, without its data.
    std::string read_meta(const std::string& key, const Entry& e) const;
    // Byte ranges (offset, length) of an entry's data, into `out` one after
    // another. False if the file is missing or shorter than a range. The
    // bytes are as stored: no frame conversion (see negates_z).
    bool read_data(const Entry& e, const std::vector<std::pair<uint64_t, uint64_t>>& ranges,
                   uint8_t* out) const;
    // Whether read_item negates z of this key's positions and vectors
    // (KeyData imported in ABR's z-negated frame, SPEC.md 7.2).
    bool negates_z(const std::string& key) const;

    // ---- writing (one writer; requires the lock) ----
    bool try_lock_writer(const std::string& holder);   // false if another process/thread holds it
    void unlock_writer();
    bool writer_locked() const { return lock_fd_ >= 0; }

    void begin_batch(double t);
    // Stages an item. Returns false if it equals the version already in effect at t.
    bool stage_item(const std::string& key, const std::string& meta, const uint8_t* data, size_t n);
    bool stage_remove(const std::string& key);
    // Makes the batch visible. Returns the number of entries added or replaced.
    size_t commit_batch();
    void abort_batch();

    // ---- untimed items (SPEC.md 5.8, 7.5a); no writer lock needed ----
    // Returns false (with err set) if refused; *changed says whether a new
    // version was recorded.
    bool put_untimed(const std::string& key, const std::string& meta, const uint8_t* data, size_t n,
                     bool* changed, std::string* err);
    bool remove_untimed(const std::string& key, bool* changed, std::string* err);

private:
    ProjectStore() = default;
    void load_index();
    void scan_files(std::map<std::string, std::vector<Entry>>& out, std::map<std::string, Entry>& untimed,
                    bool& had_static) const;
    void normalize_for_writing();
    static void insert_entry(std::map<std::string, std::vector<Entry>>& tl, const std::string& key,
                      const Entry& e);
    void rebuild_times();
    void write_overall_header(const std::string& key);
    void append_log(const std::vector<std::pair<std::string, Entry>>& entries);
    const Entry* current_at(const std::string& key, double t) const;

    std::string name_;
    fs::path dir_;
    std::string coordinate_frame_ = "paraview";

    mutable std::shared_mutex mu_;   // guards timelines_/times_ and file replacement
    std::map<std::string, std::vector<Entry>> timelines_;
    std::map<std::string, Entry> untimed_;
    std::set<double> times_;

    // writer state
    int lock_fd_ = -1;
#ifdef _WIN32
    void* lock_handle_ = nullptr;
#endif
    struct Staged {
        std::string key;
        Entry entry;
        std::string meta_tmp, data_tmp;   // empty for absent entries
    };
    bool in_batch_ = false;
    double batch_t_ = 0;
    std::vector<Staged> staged_;
};

// Lists projects under a store root: directories containing format.json,
// a .dm directory, or (ABR media) any of the known type directories.
std::vector<std::string> list_projects(const fs::path& root);

// Whether <root>/<name> is a project directory (the test list_projects uses).
bool is_project(const fs::path& root, const std::string& name);

}  // namespace dm
