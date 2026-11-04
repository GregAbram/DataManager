/* dm_probe: a test client written only against the public C API.
 *
 *   dm_probe [--host H] [--port N] [--state S] [--items A,B,...] [--project P]
 *            [--compress] [--local STORE] [--seconds S] [--move T]
 *            [--sweep T0,T1,K,J[,MODE]] [--range] [--list-states] [--dump DIR]
 *            [--quiet] [--ack-delay MS] [--discover DISCOVERY_PORT]
 *
 * Follows a state (--state, or the DM's current one) and asks for --items
 * (as for dm_set_items), every item of --project P, or else the `data` list
 * of the state. Prints every event, acknowledges batches, and with
 * --dump writes each received item to DIR/<key with '/' -> '_'>@<hash>.bin
 * and .json. MODE is 0 stop, 1 loop, 2 back and forth.
 */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#include "dm/dm.h"

#ifdef _WIN32
#include <windows.h>
static void sleep_ms(int ms) { Sleep(ms); }
#else
#include <unistd.h>
static void sleep_ms(int ms) { usleep(ms * 1000); }
#endif

static double now_s(void) {
    struct timespec ts;
    timespec_get(&ts, TIME_UTC);
    return ts.tv_sec + ts.tv_nsec / 1e9;
}

static void hex(const uint8_t* h, char* out) {
    static const char* d = "0123456789abcdef";
    for (int i = 0; i < 16; ++i) {
        out[2 * i] = d[h[i] >> 4];
        out[2 * i + 1] = d[h[i] & 15];
    }
    out[32] = 0;
}

static void dump_item(const char* dir, const dm_event* ev) {
    char name[1024], path[2048], hx[33];
    size_t i;
    hex(ev->hash, hx);
    snprintf(name, sizeof name, "%s", ev->key);
    for (i = 0; name[i]; ++i)
        if (name[i] == '/') name[i] = '_';
    snprintf(path, sizeof path, "%s/%s@%s.bin", dir, name, hx);
    FILE* f = fopen(path, "wb");
    if (f) { fwrite(ev->data, 1, (size_t)ev->data_length, f); fclose(f); }
    snprintf(path, sizeof path, "%s/%s@%s.json", dir, name, hx);
    f = fopen(path, "wb");
    if (f) { fwrite(ev->meta, 1, ev->meta_length, f); fclose(f); }
}

#define MAX_ITEMS 64

/* Splits a comma-separated list in place. */
static uint32_t split_list(char* s, const char** out) {
    uint32_t n = 0;
    char* tok = strtok(s, ",");
    while (tok && n < MAX_ITEMS) {
        out[n++] = tok;
        tok = strtok(NULL, ",");
    }
    return n;
}

/* The strings of a state's "data" array, crudely: enough for a probe. */
static uint32_t state_data(const char* json, char* buf, size_t len, const char** out) {
    const char* p = json ? strstr(json, "\"data\"") : NULL;
    uint32_t n = 0;
    size_t used = 0;
    if (!p || !(p = strchr(p, '['))) return 0;
    for (++p; *p && *p != ']' && n < MAX_ITEMS; ++p) {
        if (*p != '"') continue;
        const char* e = strchr(p + 1, '"');
        if (!e || used + (size_t)(e - p) >= len) break;
        memcpy(buf + used, p + 1, (size_t)(e - p - 1));
        buf[used + (size_t)(e - p - 1)] = 0;
        out[n++] = buf + used;
        used += (size_t)(e - p);
        p = e;
    }
    return n;
}

int main(int argc, char** argv) {
    const char *host = "127.0.0.1", *state = "", *local = NULL, *dump = NULL;
    const char* items[MAX_ITEMS];
    char items_buf[4096] = "", project_item[1024] = "", sweep_arg[256] = "", data_buf[8192];
    uint32_t n_items = 0;
    int port = 9010, compress = 0, quiet = 0, do_move = 0, do_range = 0, list_states = 0, ack_delay_ms = 0;
    double seconds = 5, move_t = 0;
    int i;
    for (i = 1; i < argc; ++i) {
        const char* a = argv[i];
        if (!strcmp(a, "--host") && i + 1 < argc) host = argv[++i];
        else if (!strcmp(a, "--port") && i + 1 < argc) port = atoi(argv[++i]);
        else if (!strcmp(a, "--state") && i + 1 < argc) state = argv[++i];
        else if (!strcmp(a, "--items") && i + 1 < argc) {
            snprintf(items_buf, sizeof items_buf, "%s", argv[++i]);
            n_items = split_list(items_buf, items);
        }
        else if (!strcmp(a, "--project") && i + 1 < argc) {
            snprintf(project_item, sizeof project_item, "%s/*", argv[++i]);
            items[0] = project_item;
            n_items = 1;
        }
        else if (!strcmp(a, "--local") && i + 1 < argc) local = argv[++i];
        else if (!strcmp(a, "--seconds") && i + 1 < argc) seconds = atof(argv[++i]);
        else if (!strcmp(a, "--move") && i + 1 < argc) { do_move = 1; move_t = atof(argv[++i]); }
        else if (!strcmp(a, "--sweep") && i + 1 < argc) snprintf(sweep_arg, sizeof sweep_arg, "%s", argv[++i]);
        else if (!strcmp(a, "--range")) do_range = 1;
        else if (!strcmp(a, "--list-states")) list_states = 1;
        else if (!strcmp(a, "--dump") && i + 1 < argc) dump = argv[++i];
        else if (!strcmp(a, "--ack-delay") && i + 1 < argc) ack_delay_ms = atoi(argv[++i]);
        else if (!strcmp(a, "--compress")) compress = 1;
        else if (!strcmp(a, "--quiet")) quiet = 1;
        else if (!strcmp(a, "--discover") && i + 1 < argc) {
            char buf[4096];
            int n = dm_discover((uint16_t)atoi(argv[++i]), 3000, buf, sizeof buf);
            printf("DISCOVERED %d\n%s", n, buf);
            return 0;
        }
        else { fprintf(stderr, "unknown argument %s\n", a); return 2; }
    }
    int fixed_items = n_items > 0;

    dm_client* c;
    if (local) {
        char err[256] = "";
        c = dm_open_store(local, state, err, sizeof err);
        if (!c) { fprintf(stderr, "dm_open_store: %s\n", err); return 1; }
    } else {
        c = dm_connect(host, (uint16_t)port, state, "dm_probe", "", compress ? DM_WANT_COMPRESSION : 0);
    }

    int controls_sent = 0;
    unsigned long long n_recv = 0, bytes = 0, batches = 0;
    double start = now_s();
    while (now_s() - start < seconds) {
        dm_event ev;
        if (!dm_poll(c, &ev)) {
            sleep_ms(2);
            continue;
        }
        switch (ev.type) {
        case DM_EV_CONNECTED:
            printf("CONNECTED state=%s\n", ev.message);
            if (local) break;   /* in-process: items are set when STATE arrives */
            /* fall through */
        case DM_EV_STATE:
            if (ev.type == DM_EV_STATE && !quiet)
                printf("STATE %s %s\n", ev.key, ev.meta_length ? ev.meta : "(none)");
            if (ev.type == DM_EV_STATE && !fixed_items) n_items = state_data(ev.meta, data_buf, sizeof data_buf, items);
            if (fixed_items || ev.type == DM_EV_STATE) dm_set_items(c, items, n_items);
            if (!controls_sent && (fixed_items || ev.type == DM_EV_STATE)) {
                controls_sent = 1;
                if (list_states) dm_list_states(c);
                if (do_range) dm_get_time_range(c, items, n_items);
                if (do_move) dm_move_to(c, move_t);
                if (sweep_arg[0]) {
                    double t0 = 0, t1 = 0, j = 0;
                    unsigned k = 0;
                    int mode = 0;
                    sscanf(sweep_arg, "%lf,%lf,%u,%lf,%d", &t0, &t1, &k, &j, &mode);
                    dm_sweep(c, t0, t1, k, j, mode);
                }
            }
            break;
        case DM_EV_DISCONNECTED: printf("DISCONNECTED %s\n", ev.message); break;
        case DM_EV_REJECTED: printf("REJECTED %d %s\n", ev.code, ev.message); break;
        case DM_EV_ERROR: printf("ERROR %d %s\n", ev.code, ev.message); break;
        case DM_EV_TIME_STATE:
            if (!quiet) printf("TIME t=%g sweeping=%d\n", ev.time, ev.code);
            break;
        case DM_EV_TIME_RANGE:
            printf("RANGE [%g, %g] %u time(s)\n", ev.time, ev.time_max, ev.count);
            break;
        case DM_EV_DATA_NOTICE:
            if (!quiet) printf("NOTICE newest=%g\n", ev.time);
            break;
        case DM_EV_STATE_LIST:
            printf("STATES current=%s:", ev.message);
            for (uint32_t k = 0; k < ev.count; ++k) printf(" %s", ev.keys[k]);
            printf("\n");
            break;
        case DM_EV_PUT_STORED:
            printf("STORED %llu %s %s\n", (unsigned long long)ev.batch_id, ev.code ? "refused" : "ok", ev.message);
            break;
        case DM_EV_BATCH_BEGIN:
            if (!quiet) printf("BATCH %llu t=%g\n", (unsigned long long)ev.batch_id, ev.time);
            break;
        case DM_EV_MANIFEST:
            if (!quiet) {
                printf("  MANIFEST %u:", ev.count);
                for (uint32_t k = 0; k < ev.count; ++k) printf(" %s", ev.keys[k]);
                printf("\n");
            }
            break;
        case DM_EV_ITEM: {
            char hx[33];
            hex(ev.hash, hx);
            n_recv++;
            bytes += ev.data_length;
            if (!quiet)
                printf("  ITEM %s %.8s meta=%u data=%llu\n", ev.key, hx, ev.meta_length,
                       (unsigned long long)ev.data_length);
            if (dump) dump_item(dump, &ev);
            break;
        }
        case DM_EV_BATCH_END:
            batches++;
            if (!quiet) printf("  END %llu\n", (unsigned long long)ev.batch_id);
            if (ack_delay_ms) sleep_ms(ack_delay_ms);   /* simulate a slow client */
            dm_ack(c, ev.batch_id, NULL, 0);
            break;
        case DM_EV_PROJECT_LIST:
            printf("PROJECTS");
            for (uint32_t k = 0; k < ev.count; ++k) printf(" %s", ev.keys[k]);
            printf("\n");
            break;
        }
        dm_release(c, &ev);
    }
    printf("SUMMARY batches=%llu items=%llu bytes=%llu\n", batches, n_recv, bytes);
    dm_close(c);
    return 0;
}
