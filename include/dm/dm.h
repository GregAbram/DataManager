/* DataManager client API (SPEC.md section 10).
 *
 * A dm_client delivers the same event stream whether it is connected to a
 * DataManager over the network (dm_connect) or playing a store in-process
 * (dm_open_store). Engines call dm_poll from their main thread; the library
 * never calls back into engine code from its own threads.
 *
 * Every event obtained from dm_poll must be given back with dm_release. Its
 * pointers stay valid until then.
 */
#ifndef DM_DM_H
#define DM_DM_H

#include <stddef.h>
#include <stdint.h>

#if defined(_WIN32) && !defined(DM_STATIC_INTERNAL)
#  ifdef DM_BUILDING_LIBRARY
#    define DM_API __declspec(dllexport)
#  else
#    define DM_API __declspec(dllimport)
#  endif
#elif defined(__GNUC__)
#  define DM_API __attribute__((visibility("default")))
#else
#  define DM_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct dm_client dm_client;

/* Protocol 2.0 (SPEC.md 14): a connection follows a state, chooses the items
 * it wants, and moves through time with the other clients of that state. */
enum dm_event_type {
    DM_EV_NONE           = 0,
    DM_EV_CONNECTED      = 1,   /* message: state followed ("" if the DM has none yet) */
    DM_EV_DISCONNECTED   = 2,   /* message: reason; the client reconnects by itself */
    DM_EV_REJECTED       = 3,   /* code, message (REJECT codes, SPEC.md 5.1) */
    DM_EV_ERROR          = 4,   /* code, message */
    DM_EV_TIME_STATE     = 5,   /* time (NaN until the state has one), code: 1 while sweeping */
    DM_EV_BATCH_BEGIN    = 6,   /* batch_id, time */
    DM_EV_MANIFEST       = 7,   /* count, keys, hashes: the complete snapshot. Keys are full
                                   addresses: "Org/Project/KeyData/Name", "VisAsset/<uuid>" */
    DM_EV_ITEM           = 8,   /* key, hash, meta, data */
    DM_EV_BATCH_END      = 9,   /* batch_id: apply the batch, then dm_ack */
    DM_EV_PROJECT_LIST   = 10,  /* count, keys: project names */
    DM_EV_PUT_STORED     = 11,  /* batch_id: the request id from dm_put, dm_remove_untimed,
                                   dm_save_state, dm_set_current_state or dm_delete_state;
                                   code: 0 done, 1 refused; message: reason */
    DM_EV_STATE          = 12,  /* key: state name ("" if none); meta: its JSON ("" if it
                                   doesn't exist). Sent on connecting and on any change */
    DM_EV_STATE_LIST     = 13,  /* message: current state; count, keys: state names */
    DM_EV_TIME_RANGE     = 14,  /* batch_id: request id; time, time_max: overall range;
                                   count, times: every entry time, sorted */
    DM_EV_DATA_NOTICE    = 15,  /* time: newest time written to a project this client wants */
    DM_EV_UPSTREAM_STATUS = 16, /* from a DataManager with an upstream (SPEC.md 15.6); code:
                                   0 online, 1 syncing, 2 offline; message: the DataManager
                                   that is offline; time: when it was last reached (Unix
                                   seconds, 0 never) */
    DM_EV_INFO           = 17,  /* SPEC.md 17: one per item asked for by dm_get_info, in order.
                                   batch_id: request id; count: items in the request; key,
                                   time: as asked; code: status (DM_DATA_*); hash, meta,
                                   data_length: the version found (zero and "" unless OK) */
    DM_EV_VALUES         = 18   /* SPEC.md 17: the answer to dm_get_values. batch_id: request
                                   id; code: status (DM_DATA_*); hash: the version read;
                                   point_count, points (NULL when all points were asked
                                   for); count, keys: the arrays' names, as asked;
                                   components, values: each array's 1 or 3 floats a point */
};

/* Sweep modes for dm_sweep. */
#define DM_SWEEP_STOP   0   /* stop on the last interval */
#define DM_SWEEP_LOOP   1   /* back to t0 */
#define DM_SWEEP_BOUNCE 2   /* back and forth */

typedef struct dm_event {
    int32_t type;            /* enum dm_event_type */
    int32_t code;            /* REJECTED / ERROR / PUT_STORED; TIME_STATE: sweeping */
    uint64_t batch_id;       /* BATCH_BEGIN / BATCH_END; request id for PUT_STORED / TIME_RANGE */
    double time;             /* BATCH_BEGIN, TIME_STATE, DATA_NOTICE; TIME_RANGE: minimum */
    double time_max;         /* TIME_RANGE: maximum */

    const char* key;         /* ITEM: full address; STATE: state name */
    uint8_t hash[16];        /* ITEM */
    const char* meta;        /* ITEM: UTF-8 JSON; STATE: the state's JSON. NUL-terminated */
    uint32_t meta_length;
    const uint8_t* data;     /* ITEM: binary payload */
    uint64_t data_length;

    uint32_t count;              /* MANIFEST / PROJECT_LIST / STATE_LIST / TIME_RANGE */
    const char* const* keys;     /* count entries */
    const uint8_t* hashes;       /* MANIFEST: count * 16 bytes */
    const double* times;         /* TIME_RANGE: count entries */

    const char* message;         /* CONNECTED / DISCONNECTED / REJECTED / ERROR / STATE_LIST */

    void* internal_;             /* owned by the library */

    /* VALUES (SPEC.md 17), after internal_ so the fields above keep their places. */
    uint32_t point_count;        /* the points the values are for */
    const uint32_t* points;      /* their indices; NULL when all points were asked for */
    const uint8_t* components;   /* per array (count entries): 1 or 3 */
    const float* const* values;  /* per array (count entries): point_count × components floats */
} dm_event;

/* Connection flags for dm_connect. */
#define DM_WANT_COMPRESSION 1u   /* ask for compressed items (Wi-Fi, cellular) */
#define DM_CONTROL_ONLY     2u   /* control role: state and time messages only, no batches */

DM_API const char* dm_version(void);

/* sizeof(dm_event), so bindings in other languages can check their layout. */
DM_API uint32_t dm_event_size(void);

/* Connects to a DataManager; reconnects automatically after a disconnect.
 * state may be NULL or "" to follow the DataManager's current state. Never
 * returns NULL for valid arguments: connection results arrive as events. */
DM_API dm_client* dm_connect(const char* host, uint16_t port, const char* state,
                             const char* peer_name, const char* token, uint32_t flags);

/* Serves a local store in-process, with no network (SPEC.md 14.7). state as
 * for dm_connect. Returns NULL and fills err (if given) on failure. */
DM_API dm_client* dm_open_store(const char* store_path, const char* state, char* err, size_t err_len);

/* As dm_open_store, with an upstream DataManager whose data the store caches
 * (SPEC.md 15): upstream_host and upstream_port, or NULL or "" to find one by
 * discovery on discovery_port. The cached data is shown while the upstream
 * can't be reached; DM_EV_UPSTREAM_STATUS says which. */
DM_API dm_client* dm_open_store_upstream(const char* store_path, const char* state,
                                         const char* upstream_host, uint16_t upstream_port,
                                         uint16_t discovery_port, char* err, size_t err_len);

/* Returns 1 and fills *ev if an event was pending, 0 otherwise. */
DM_API int dm_poll(dm_client* c, dm_event* ev);
DM_API void dm_release(dm_client* c, dm_event* ev);

/* Acknowledges a batch once it is shown (SPEC.md 5.3). dropped lists keys
 * that failed to decode or could not be kept; they are resent. */
DM_API int dm_ack(dm_client* c, uint64_t batch_id, const char* const* dropped, uint32_t n_dropped);

/* The items this client wants (SPEC.md 14.4): full addresses such as
 * "Org/Project/KeyData/Name" or "VisAsset/<uuid>". A name of "*" in place of
 * the item path means all of them: every item of project Org/Project, or every
 * VisAsset. Replaces the previous list. No batches arrive until this is called. */
DM_API int dm_set_items(dm_client* c, const char* const* items, uint32_t n);

/* Asks for the time range of items given as for dm_set_items. Returns a request
 * id (> 0) matched by a later DM_EV_TIME_RANGE, or 0 if not connected. */
DM_API uint64_t dm_get_time_range(dm_client* c, const char* const* items, uint32_t n);

/* Time (SPEC.md 14.5), for every client of this connection's state. Return 0 on
 * success, -1 if not connected. Pausing is a move to the current time. */
DM_API int dm_move_to(dm_client* c, double time);
DM_API int dm_sweep(dm_client* c, double t0, double t1, uint32_t intervals, double per_second, int mode);

/* States (SPEC.md 14.3). dm_set_state switches this connection ("" or NULL:
 * follow the current state). dm_save_state stores JSON under a name and makes
 * it current; it, dm_set_current_state and dm_delete_state return a request id
 * matched by DM_EV_PUT_STORED, or 0 if not connected. */
DM_API int dm_set_state(dm_client* c, const char* state);
DM_API uint64_t dm_save_state(dm_client* c, const char* state, const char* json);
DM_API uint64_t dm_set_current_state(dm_client* c, const char* state);
DM_API uint64_t dm_delete_state(dm_client* c, const char* state);
DM_API int dm_list_states(dm_client* c);
DM_API int dm_list_projects(dm_client* c);

/* Untimed items (SPEC.md 5.8). From a client, only "VisAsset/<uuid>", which is
 * stored for every state. Returns a request id (> 0) matched by a later
 * DM_EV_PUT_STORED event, or 0 if not connected. */
DM_API uint64_t dm_put(dm_client* c, const char* key, const char* meta, uint32_t meta_length,
                       const uint8_t* data, uint64_t data_length);
DM_API uint64_t dm_remove_untimed(dm_client* c, const char* key);

/* Data access (SPEC.md 17): read data on demand. Each returns a request id
 * (> 0), or 0 if not connected or the DataManager doesn't answer these
 * (WELCOME capability bit 3). A hash (16 bytes, or NULL) names the version
 * expected: a different version answers DM_DATA_CHANGED.
 *
 * dm_get_info: the version of each item (full address) in effect at its time
 * (NaN for an untimed item), with its header: one DM_EV_INFO per item.
 * hashes: n × 16 bytes, or NULL.
 *
 * dm_get_values: arrays of one KeyData item ("@position" for positions) at
 * points chosen by `select`: DM_SELECT_POINTS (indices are points),
 * DM_SELECT_CELLS (every point of the cells listed, in order) or DM_SELECT_ALL
 * (no indices). Answered by DM_EV_VALUES. */
enum dm_data_status {
    DM_DATA_OK = 0, DM_DATA_NO_ITEM = 1, DM_DATA_ABSENT = 2, DM_DATA_CHANGED = 3,
    DM_DATA_NOT_HELD = 4, DM_DATA_BAD_REQUEST = 5
};
enum dm_select { DM_SELECT_POINTS = 0, DM_SELECT_CELLS = 1, DM_SELECT_ALL = 2 };
DM_API uint64_t dm_get_info(dm_client* c, const char* const* keys, const double* times,
                            const uint8_t* hashes, uint32_t n);
DM_API uint64_t dm_get_values(dm_client* c, const char* key, double time, const uint8_t* hash,
                              const char* const* arrays, uint32_t n_arrays, int select,
                              const uint32_t* indices, uint32_t n);

DM_API void dm_close(dm_client* c);

/* Listens for DataManager announcements (SPEC.md 5.6) for timeout_ms.
 * Writes one line per DataManager into buf: "address\tport\tname\tprojects\n"
 * (projects comma-separated). Returns the number found. */
DM_API int dm_discover(uint16_t discovery_port, int timeout_ms, char* buf, size_t buf_len);

#ifdef __cplusplus
}
#endif

#endif /* DM_DM_H */
