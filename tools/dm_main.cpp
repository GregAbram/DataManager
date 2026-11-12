// dm: the DataManager executable.
//
//   dm [options]              serve the store (sources write, clients watch)
//   dm ls [options] [project] list projects and states, or one project's items and times
//
// Options:
//   --store DIR            store root (default ./store)
//   --host ADDR            listen address (default 0.0.0.0)
//   --port N               TCP port for all roles (default 9010)
//   --discovery-port N     UDP announce port (default 9011)
//   --no-discovery         do not announce
//   --name NAME            name to announce (default host name)
//   --compress-threshold N minimum item size to compress, bytes (default 65536)
//   --upstream HOST[:PORT] cache another DataManager's data in this store and serve
//                          it, also while that one can't be reached (SPEC.md 15)
//   -v, --verbose          log every batch

#include <atomic>
#include <csignal>
#include <cstdlib>
#include <iostream>
#include <thread>

#include "hub.hpp"
#include "server.hpp"

using namespace dm;

static std::atomic<bool> g_stop{false};

static void usage() {
    std::cerr << "usage: dm [ls] [--store DIR] [--host ADDR] [--port N] [--discovery-port N]\n"
                 "          [--no-discovery] [--name NAME] [--compress-threshold N]\n"
                 "          [--upstream HOST[:PORT]] [-v]\n"
                 "          [project]   (ls only)\n";
}

static int list(const fs::path& root, const std::string& project) {
    if (project.empty()) {
        for (auto& p : list_projects(root)) std::cout << p << "\n";
        HubOptions o;
        o.store_root = root;
        Hub hub(o);
        auto states = hub.states();
        if (!states.empty()) {
            std::string cur = hub.current_state();
            std::cout << "states:\n";
            for (auto& s : states) std::cout << (s == cur ? "* " : "  ") << s << "\n";
        }
        return 0;
    }
    auto ps = ProjectStore::open(root, project, false);
    auto times = ps->times();
    std::cout << "project " << project << ": " << times.size() << " timestep(s)";
    if (!times.empty())
        std::cout << " from " << time_to_name(times.front()) << " to " << time_to_name(times.back());
    std::cout << "\n";
    for (double t : times) {
        auto snap = ps->snapshot(t);
        std::cout << "  t=" << time_to_name(t) << ":";
        for (auto& s : snap)
            std::cout << " " << s.key << "(" << s.entry.hash.hex().substr(0, 8) << ", "
                      << s.entry.data_size << "B)";
        std::cout << "\n";
    }
    return 0;
}

int main(int argc, char** argv) {
    HubOptions hub_opts;
    hub_opts.store_root = "store";
    ServerOptions srv_opts;
    bool ls = false;
    std::string ls_project;

    for (int i = 1; i < argc; ++i) {
        std::string a = argv[i];
        auto next = [&]() -> std::string {
            if (i + 1 >= argc) {
                usage();
                std::exit(2);
            }
            return argv[++i];
        };
        if (a == "ls" && i == 1) ls = true;
        else if (a == "--store") hub_opts.store_root = next();
        else if (a == "--host") srv_opts.host = next();
        else if (a == "--port") srv_opts.port = uint16_t(std::stoi(next()));
        else if (a == "--discovery-port") srv_opts.discovery_port = uint16_t(std::stoi(next()));
        else if (a == "--no-discovery") srv_opts.discovery = false;
        else if (a == "--name") srv_opts.name = next();
        else if (a == "--compress-threshold") hub_opts.compress_threshold = std::stoul(next());
        else if (a == "--upstream") {
            std::string u = next();
            auto colon = u.rfind(':');
            if (colon != std::string::npos && u.find(']') == std::string::npos && colon + 1 < u.size()) {
                hub_opts.upstream_port = uint16_t(std::stoi(u.substr(colon + 1)));
                u = u.substr(0, colon);
            }
            hub_opts.upstream_host = u;
        }
        else if (a == "-v" || a == "--verbose") hub_opts.verbose = true;
        else if (a == "-h" || a == "--help") { usage(); return 0; }
        else if (ls && a[0] != '-') ls_project = a;
        else { usage(); return 2; }
    }

    try {
        if (ls) return list(hub_opts.store_root, ls_project);

        Hub hub(hub_opts);
        Server server(hub, srv_opts);
        server.start();
        hub.log("store " + fs::absolute(hub_opts.store_root).string());
        std::signal(SIGINT, [](int) { g_stop = true; });
        std::signal(SIGTERM, [](int) { g_stop = true; });
#ifdef SIGPIPE
        std::signal(SIGPIPE, SIG_IGN);
#endif
        while (!g_stop) std::this_thread::sleep_for(std::chrono::milliseconds(100));
        hub.log("shutting down");
        server.stop();
        hub.shutdown();
    } catch (const std::exception& e) {
        std::cerr << "dm: " << e.what() << "\n";
        return 1;
    }
    return 0;
}
