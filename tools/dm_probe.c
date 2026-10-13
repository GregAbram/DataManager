/* dm_probe: a test client written only against the public C API.
 *
 *   dm_probe [--host H] [--port N] [--project P] [--compress] [--local STORE]
 *            [--seconds S] [--play] [--rate R] [--seek T] [--dump DIR] [--quiet]
 *            [--ack-delay MS] [--discover DISCOVERY_PORT]
 *
 * Prints every event, acknowledges batches, and with --dump writes each
 * received item to DIR/<key with '/' -> '_'>@<hash>.bin and .json.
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

int main(int argc, char** argv) {
    const char *host = "127.0.0.1", *project = "", *local = NULL, *dump = NULL;
    int port = 9010, compress = 0, play = 0, quiet = 0, do_seek = 0, ack_delay_ms = 0;
    double seconds = 5, rate = -1, seek_t = 0;
    int i;
    for (i = 1; i < argc; ++i) {
        const char* a = argv[i];
        if (!strcmp(a, "--host") && i + 1 < argc) host = argv[++i];
        else if (!strcmp(a, "--port") && i + 1 < argc) port = atoi(argv[++i]);
        else if (!strcmp(a, "--project") && i + 1 < argc) project = argv[++i];
        else if (!strcmp(a, "--local") && i + 1 < argc) local = argv[++i];
        else if (!strcmp(a, "--seconds") && i + 1 < argc) seconds = atof(argv[++i]);
        else if (!strcmp(a, "--rate") && i + 1 < argc) rate = atof(argv[++i]);
        else if (!strcmp(a, "--seek") && i + 1 < argc) { do_seek = 1; seek_t = atof(argv[++i]); }
        else if (!strcmp(a, "--dump") && i + 1 < argc) dump = argv[++i];
        else if (!strcmp(a, "--ack-delay") && i + 1 < argc) ack_delay_ms = atoi(argv[++i]);
        else if (!strcmp(a, "--compress")) compress = 1;
        else if (!strcmp(a, "--play")) play = 1;
        else if (!strcmp(a, "--quiet")) quiet = 1;
        else if (!strcmp(a, "--discover") && i + 1 < argc) {
            char buf[4096];
            int n = dm_discover((uint16_t)atoi(argv[++i]), 3000, buf, sizeof buf);
            printf("DISCOVERED %d\n%s", n, buf);
            return 0;
        }
        else { fprintf(stderr, "unknown argument %s\n", a); return 2; }
    }

    dm_client* c;
    if (local) {
        char err[256] = "";
        c = dm_open_store(local, project, rate >= 0 ? rate : 5, err, sizeof err);
        if (!c) { fprintf(stderr, "dm_open_store: %s\n", err); return 1; }
    } else {
        c = dm_connect(host, (uint16_t)port, project, "dm_probe", "", compress ? DM_WANT_COMPRESSION : 0);
    }

    int controls_sent = 0;
    unsigned long long items = 0, bytes = 0, batches = 0;
    double start = now_s();
    while (now_s() - start < seconds) {
        dm_event ev;
        if (!dm_poll(c, &ev)) {
            sleep_ms(2);
            continue;
        }
        switch (ev.type) {
        case DM_EV_CONNECTED:
            printf("CONNECTED project=%s\n", ev.message);
            if (!controls_sent) {
                controls_sent = 1;
                if (rate >= 0 && !local) dm_set_rate(c, rate);
                if (do_seek) dm_seek(c, seek_t);
                if (play) dm_play(c);
            }
            break;
        case DM_EV_DISCONNECTED: printf("DISCONNECTED %s\n", ev.message); break;
        case DM_EV_REJECTED: printf("REJECTED %d %s\n", ev.code, ev.message); break;
        case DM_EV_ERROR: printf("ERROR %d %s\n", ev.code, ev.message); break;
        case DM_EV_PLAYBACK_STATE:
            if (!quiet)
                printf("STATE project=%s playing=%d t=%g rate=%g range=[%g,%g] live=%d source=%d\n",
                       ev.state.project, ev.state.playing, ev.state.time, ev.state.rate,
                       ev.state.min_time, ev.state.max_time, ev.state.follow_live,
                       ev.state.source_connected);
            if (local && !controls_sent) {
                controls_sent = 1;
                if (do_seek) dm_seek(c, seek_t);
                if (play) dm_play(c);
            }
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
            items++;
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
    printf("SUMMARY batches=%llu items=%llu bytes=%llu\n", batches, items, bytes);
    dm_close(c);
    return 0;
}
