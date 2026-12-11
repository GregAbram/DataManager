# DataManager

This project brings data from scientific visualization tools into VR and AR
applications built in Unity and, soon, Unreal Engine. Its center is the
**DataManager**: a data store that receives data from visualization tools such
as ParaView, and serves it to collaborative VR and AR applications through
plugins for those engines.

```
  Upstream: data sources                 Styling

  +-----------------------+              +-----------------------+
  | ParaView              |              | abr_server            |
  | DMLink.py filters     |              | colormaps, glyphs,    |
  | (GUI or pvserver)     |              | textures, in a browser|
  +-----------------------+              +-----------------------+
             |                                       |
             | timesteps                             | states
             v                                       v
  +---------------------------------------------------------------+
  |                     DataManager (dm)                          |
  |  stores data by project and time, keeps named states, and     |
  |  keeps every app on a state at the same time                  |
  +---------------------------------------------------------------+
             |                                       |
             | data, states and time                 |
             v                                       v
  +-----------------------+              +-----------------------+
  | PVLink                |              | ABREngine             |
  | ParaView's look       |              | ABR's styled look     |
  | Unity, Unreal (soon)  |              | Unity                 |
  +-----------------------+              +-----------------------+

  Downstream: VR, AR and desktop apps, on Quest, phones and PCs
```

### The parts

- **Upstream, ParaView.** `DMLink.py` adds filters to ParaView that send a
  pipeline's data to a DataManager as you step through time: from the
  ParaView GUI, or from pvserver on a remote compute node. It also streams
  existing ABR datasets in from the command line.
- **The DataManager.** `dm` stores each project's timesteps on disk and serves
  them over the network. Apps follow a **state**, a named list of the data to
  show with its ABR styling, and every app on a state moves through time
  together: one person steps or plays, and every headset and screen follows.
  The same library also runs inside an app, with no server and no network, and
  a DataManager can cache another one, so a lab or a headset keeps a copy that
  it goes on showing offline.
- **Downstream, the engine plugins.** A Unity package connects an app to a
  DataManager. On top of it, **PVLink** shows the data as ParaView colored it,
  and **ABREngine** shows it styled with colormaps, glyphs and textures chosen
  in `abr_server`. PVLink for Unreal is on its way.
- **Styling, `abr_server`.** A browser tool that styles data for ABR and saves
  the result as a state in the DataManager, which every ABR app on that state
  picks up.

### Where to start

- For the whole system, including the AR apps, voice control of ParaView and
  the other repositories: [OVERVIEW.md](OVERVIEW.md).
- To view ABR or PVLink content on a laptop or a Quest, with nothing else running, or to author your own: the [quick start](QUICKSTART.md).
- To run ABR or PVLink across a tiled display wall, or try one on a single Linux machine: [WALL.md](WALL.md).
- To set it up and see your data on a Quest: the [user guide](USER_GUIDE.md)
  (Windows).
- To try it in Unity: the [example projects](examples/unity/README.md).
- For how it works, its protocol and its store: [SPEC.md](SPEC.md).
- To build from source: [Build](#build), below.

## Layout

| Path | What it is |
|---|---|
| `include/dm/dm.h` | Public C API for engine clients (Unity via C#, Unreal directly) |
| `src/wire.*` | Message framing and encoding (SPEC 5) |
| `src/codec.*` | XXH3-128 hashing, 4-byte shuffle + zstd (SPEC 5.0.1, 8) |
| `src/store.*` | ABR-compatible store, timeline index, locking, ABR import (SPEC 7) |
| `src/hub.*` | Projects, states and their clocks, per-client tracking, flow control, ingest |
| `src/upstream.*` | Links to an upstream DataManager, cached in this one's store (SPEC 15) |
| `src/server.*` | TCP listener and UDP discovery |
| `src/client.*`, `src/capi.cpp` | Networked and in-process clients behind the C API |
| `tools/dm_main.cpp` | The `dm` executable |
| `tools/dm_probe.c` | Test client using only the C API |
| `paraview/DMLink.py` | The ParaView plugin (replaces PVLink.py and SendToABR.py); also a plain-Python source library and a command-line tool that streams an ABR project into a DataManager |
| `tests/unit_tests.cpp` | Unit tests |
| `tests/test_dmlink.py` | End-to-end test of the ParaView plugin (run with pvpython) |
| `tests/test_upstream.py` | End-to-end test of a chain of three DataManagers |
| `third_party/` | xxHash 0.8.3, nlohmann/json 3.12.0 (zstd 1.5.7 is fetched by CMake) |
| `unity/com.tacc.datamanager` | Unity package that connects to a DataManager; ABREngine and PVLink both use it |
| `abrengine/` | ABR rendering in Unity (URP) |
| `pvlink/` | ParaView-type rendering: `ParaViewLinkUnity`, `ParaViewLinkUnreal`, and demos |
| `abr_server/` | Browser UI for editing ABR state, published through the DataManager |

## Unity packages

Every package in this repo matches the others at the same commit. Add them from
git, using one commit for all of them. The repository is public, so Unity
fetches them with no sign-in:

```
https://github.com/GregAbram/DataManager.git?path=unity/com.tacc.datamanager#<commit>
https://github.com/GregAbram/DataManager.git?path=abrengine#<commit>
https://github.com/GregAbram/DataManager.git?path=pvlink/ParaViewLinkUnity#<commit>
```

Or, while developing, add them from disk, with `file:` paths in `manifest.json`
relative to the project's `Packages` folder. Unity picks up pulled changes when
you return to the Editor. On Windows, close the Editor before pulling a change
to the native library.

## Build

The DataManager is C++ (`src/`), and builds into:

| What | File | Used by |
|---|---|---|
| **`dmcore`**, the DataManager library | `dmcore.dll` (Windows), `libdmcore.so` (Linux, Android), `libdmcore.dylib` (macOS), `libdmcore.a` (iOS, static) | The engine plugins. It exports the plain C API in `include/dm/dm.h`. Unity reaches it through C# wrappers in `unity/com.tacc.datamanager` (`DMNative.cs` declares the C functions, `DMClient.cs` turns them into C# events); Unreal calls the C API directly. In an app it is either a client of a `dm`, or a whole DataManager running in-process (a store on the device, possibly caching a `dm`) |
| **`dm`**, the server | `dm.exe` (Windows), `dm` (macOS, Linux) | Run on a desktop or server: stores what ParaView sends and serves it to apps. Built from the same core as `dmcore` |
| `dm_probe`, `dm_tests` | | A test client using only the C API, and the unit tests |

Nothing else needs building: `DMLink.py` and `abr_server` are Python, and the
Unity packages are C#, compiled by Unity. The Unity package and the Unreal
plugin carry prebuilt copies of `dmcore` for each platform (see [Prebuilt libraries](#prebuilt-libraries)), so
you only build `dmcore` after changing `src/`. You build `dm` to run a server.

```bash
cmake -S . -B build -G Ninja -DCMAKE_BUILD_TYPE=RelWithDebInfo
cmake --build build
```

Produces `build/dm`, `build/libdmcore` (shared; static on iOS),
`build/dm_probe` and `build/dm_tests`.

### Android (Quest, phones)

With the NDK that ships with Unity (r27c in Unity 6000.3). On Windows, reach
the NDK through a path **without spaces**: CMake 3.22 otherwise shortens
`clang++.exe` to an 8.3 name (`CLANG_~1.EXE`), clang then links in C mode, and
every C++ symbol is undefined. A directory junction is enough:

```bat
mklink /J %USERPROFILE%\ndk-r27c "C:\Program Files\Unity\Hub\Editor\6000.3.10f1\Editor\Data\PlaybackEngines\AndroidPlayer\NDK"
```

```bash
cmake -S . -B build-android -G Ninja -DCMAKE_BUILD_TYPE=Release \
  -DCMAKE_TOOLCHAIN_FILE=$NDK/build/cmake/android.toolchain.cmake \
  -DANDROID_ABI=arm64-v8a -DANDROID_PLATFORM=android-29 -DANDROID_STL=c++_static
cmake --build build-android
```

Unity's Android SDK has a usable CMake (`SDK/cmake/3.22.1/bin`, with Ninja).
To run the tools on a headset: `adb push` them to `/data/local/tmp/dm` and run
with `LD_LIBRARY_PATH=.` (dm_probe links libdmcore.so).

### Linux

`scripts/build-linux.sh` builds in a Rocky Linux 9 container (Docker, x86_64)
and runs the tests there. Rocky 9's glibc 2.34 is older than that of the
systems it targets, so what it builds runs on Rocky/RHEL 9, including the TACC
display walls, and on Ubuntu 22.04 and later. The C++ runtime is linked in, and
the script fails if anything needs a newer glibc. It produces
`build-linux/libdmcore.so`, `build-linux/dm` and the test tools; `--plugin`
also copies `libdmcore.so` into the Unity package.

On a Linux machine with gcc 11 or later, the plain build above works too, for a
`dm` to run there. On TACC's ls6, use gcc 13 and link the C++ runtime
statically (see PVBridge's `TACC.md`).

### Windows

Visual Studio 2022 Build Tools (Desktop development with C++) provides MSVC,
CMake and Ninja. From a "x64 Native Tools" prompt (or after `vcvars64.bat`):

```bat
cmake -S . -B build-win -G Ninja -DCMAKE_BUILD_TYPE=RelWithDebInfo
cmake --build build-win
```

Produces `dmcore.dll` (what the Unity Editor on Windows loads), `dm.exe`,
`dm_probe.exe` and `dm_tests.exe`.

### Prebuilt libraries

`unity/com.tacc.datamanager/Plugins` and
`pvlink/ParaViewLinkUnreal/Source/ThirdParty/DataManager/lib` hold prebuilt
copies of `dmcore`, which do not update when `src/` changes. Rebuild them with
`-DDM_BUILD_TOOLS=OFF -DDM_BUILD_TESTS=OFF` and copy them to both places:

| Platform | Options | Notes |
|---|---|---|
| Windows | Release, `-DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded` | |
| Linux (Unity only) | `scripts/build-linux.sh --plugin` | x86_64; runs on glibc 2.34 and later |
| macOS | Release, `-DCMAKE_OSX_ARCHITECTURES="x86_64;arm64" -DCMAKE_OSX_DEPLOYMENT_TARGET=11.0` | |
| Android | As above, under Android | Then `llvm-strip --strip-unneeded` |
| iOS (Unity only) | Release, `-DCMAKE_SYSTEM_NAME=iOS -DCMAKE_OSX_SYSROOT=iphoneos -DCMAKE_OSX_ARCHITECTURES=arm64 -DCMAKE_OSX_DEPLOYMENT_TARGET=13.0` | Then merge in zstd: `libtool -static -o libdmcore.a build-ios/libdmcore.a build-ios/_deps/zstd-build/lib/libzstd.a` |

### Firewalls

Windows Defender Firewall blocks inbound connections to `dm.exe` until it is
allowed (discovery broadcasts still go out, so clients see it but time out
connecting). From an administrator PowerShell:

```powershell
New-NetFirewallRule -DisplayName "DataManager" -Direction Inbound -Action Allow -Profile Private -Program "C:\path\to\build-win\dm.exe"
```

The network must be set to Private for that rule to apply.

### macOS firewall

With the macOS firewall on, a freshly built, unsigned `dm` cannot accept
connections from other machines (connections are reset; discovery replies
are not received). Allow it in System Settings → Network → Firewall →
Options, or run clients on the same machine.

The firewall tracks programs by code signature, so an unsigned build loses
that permission when it is rebuilt. Configure with a signing identity and
every build is signed after linking, keeping the permission:

```bash
cmake -S . -B build -DDM_CODESIGN_IDENTITY="Apple Development: you@example.com (ID)"
```

(`security find-identity -v -p codesigning` lists usable identities.)

## Run

```bash
./build/dm --store ~/dm-store            # port 9010, announces on UDP 9011
./build/dm ls --store ~/dm-store         # list projects and states
./build/dm ls --store ~/dm-store Org/P   # timesteps and items of one project
./build/dm --store ~/dm-cache --port 9020 --upstream otherhost   # cache otherhost's dm
```

A `dm` with `--upstream` serves the upstream's states and data, keeps what it
receives in its own store, and serves that while the upstream can't be reached.
Time and state changes go to the upstream; data from ParaView is refused (send
it to the upstream). Apps get the same from `dm_open_store_upstream` (Unity:
`DMClient.OpenStore(store, host, port)`). See SPEC.md 15 and the user guide's
"Chains and caching".

An existing ABR media directory works as a store as-is: point `--store` at
its `datasets` directory.

Apps follow a state, a named list of data plus its ABR styling, and move
through time with the other apps on it (SPEC.md 14). Stream an ABR project in
as a live source, which makes state `GDA-live`, and watch with the probe:

```bash
python3 paraview/DMLink.py --institution GDA --project live --from-abr path/to/datasets/GDA/series
./build/dm_probe --state GDA-live --sweep 0,1,10,10,1   # times 0 to 1 in 10 steps, 10 per second, looping
./build/dm_probe --local ~/dm-store --state GDA-live    # in-process, no network
```

## ParaView plugin

Tools → Manage Plugins → Load New… → `paraview/DMLink.py`, tick Auto Load.
On a remote pvserver, load it on the server as well. Then:

```
Reader → DMLink Domain → … → Contour → DMLink Sender
                           → Slice   → DMLink Sender
```

- **DMLink Domain**: DataManager host, TCPPort (9010), and the required
  Institution and Project, stored as `Institution/Project`; sends the
  domain bounds. One project per ParaView session. The optional State
  names the DataManager state that shows the project (default
  `Institution-Project`), which is created if needed.
- **DMLink Sender**: sends its input as one KeyData item, named after
  ItemName or after its input (e.g. `Contour1`). Points, lines and surfaces;
  cell data becomes point data; normals computed for surfaces; Arrays
  chooses which arrays (default all); the display's color-by array and
  colormap and its visibility are sent too.

Everything that changes during one render is stored as one batch at the
animation time. If the DataManager is unreachable, batches are queued
(`DMLINK_BACKLOG_MB`, default 1024) and stored at their own times once it
is back. Deleting a sender removes its item from that time on.
`DMLINK_VERBOSE=1` logs each batch.

## Tests

```bash
./build/dm_tests                                   # core tests
DM_ABR_SAMPLE=path/to/datasets/GDA/series ./build/dm_tests   # plus ABR import
pvpython --force-offscreen-rendering tests/test_dmlink.py     # ParaView plugin, end to end
python3 tests/test_abr_states.py                              # abr_server's state link, end to end
python3 tests/test_upstream.py                                # a chain of three dm, end to end
```

`ctest` in the build directory runs all but the ParaView test.

## Status

As of December 2026 (protocol 2.0: states and time, SPEC 14):

- **Core, `dm` and the C API** build and pass their tests on macOS and Windows
  (MSVC), and on Linux x86_64 (Rocky 9, in a container), and run on Android
  arm64 (Quest 3). The iOS library builds, but hasn't been tried on a device
  with protocol 2.0. On Linux, the ABR and PVLink examples run as desktop
  players: on Rocky 9 through UnityWall's Apptainer runtime, and across a
  tiled display wall (tested on rattler-dev; see [WALL.md](WALL.md)).
- **ParaView:** DMLink sends from the ParaView GUI and from pvserver on a
  remote compute node (LS6, through an SSH tunnel), and its end-to-end test
  passes in pvpython.
- **Unity:** PVLink and ABR run in the Editor and on Quest 3, from a `dm`, from
  a store on the headset, or caching a `dm` and showing the cache offline.
  Large data is read without copies and split into meshes under Quest's
  buffer limit; the Quest draws about 2-3 million triangles per timestep at
  full frame rate.
- **Upstream and cache (SPEC 15):** step 2 of 15.9 is done. The cache holds
  only what has been looked at; validation, background fetching and a size
  cap are designed but not built.
- **Unreal:** PVLink for Unreal is updated for protocol 2.0 but not yet built
  or run against it.

The protocol 1.0 version is tagged `protocol-1.0`.

## License

GPLv3 or later; see [LICENSE.txt](LICENSE.txt). `abr_server/`, `abrengine/` and
the Unity packages carry their own copy of the same license.

Third-party components keep their own licenses, which are compatible with it:

- `third_party/`: xxHash (BSD 2-Clause), nlohmann/json (MIT) and zstd (BSD; its
  source is fetched by CMake, its license is in `third_party/zstd/`). The `dmcore`
  libraries in the Unity package and the Unreal plugin include xxHash and zstd.
- `abr_server/THIRD-PARTY.txt` and `abrengine/THIRD-PARTY.txt` list the
  components those folders use.
- Unity and Unreal Engine are not covered, nor is engine or template content in
  `pvlink/Demos`, such as `Demos/Unreal/Content/XRFramework`, which stays under
  its publisher's terms.
