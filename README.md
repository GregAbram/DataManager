# DataManager

A data library and playback server shared by PVLink and ABR. ParaView
writes timesteps into a store; Unity and Unreal clients watch them live or
play them back later, over the network or in-process. The design is in
[SPEC.md](SPEC.md).

To get started, see the [user guide](USER_GUIDE.md).

## Layout

| Path | What it is |
|---|---|
| `include/dm/dm.h` | Public C API for engine clients (Unity via C#, Unreal directly) |
| `src/wire.*` | Message framing and encoding (SPEC 5) |
| `src/codec.*` | XXH3-128 hashing, 4-byte shuffle + zstd (SPEC 5.0.1, 8) |
| `src/store.*` | ABR-compatible store, timeline index, locking, ABR import (SPEC 7) |
| `src/hub.*` | Projects, shared playback, per-client tracking, flow control, ingest |
| `src/server.*` | TCP listener and UDP discovery |
| `src/client.*`, `src/capi.cpp` | Networked and in-process clients behind the C API |
| `tools/dm_main.cpp` | The `dm` executable |
| `tools/dm_probe.c` | Test client using only the C API |
| `paraview/DMLink.py` | The ParaView plugin (replaces PVLink.py and SendToABR.py); also a plain-Python source library and a command-line tool that streams an ABR project into a DataManager |
| `tests/unit_tests.cpp` | Unit tests |
| `tests/test_dmlink.py` | End-to-end test of the ParaView plugin (run with pvpython) |
| `third_party/` | xxHash 0.8.3, nlohmann/json 3.12.0 (zstd 1.5.7 is fetched by CMake) |
| `unity/com.tacc.datamanager` | Unity package that connects to a DataManager; ABREngine and PVLink both use it |
| `abrengine/` | ABR rendering in Unity (URP) |
| `pvlink/` | ParaView-type rendering: `ParaViewLinkUnity`, `ParaViewLinkUnreal`, and demos |
| `abr_server/` | Browser UI for editing ABR state, published through the DataManager |

## Unity packages

Every package in this repo matches the others at the same commit. Add them from
git, using one commit for all of them. The repository is private, so the machine
needs GitHub access to it:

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
```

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
```

## Status

Step 2 of the plan: core, `dm` and the C API build and pass the unit and
end-to-end tests on macOS, Windows (MSVC) and Android arm64 (Quest 3:
unit tests pass, `dm` serves over Wi-Fi, discovery works both ways). Not yet
built on Linux or iOS.

Step 3: the ParaView plugin works headless in pvpython 6.1.1 (all checks in
`tests/test_dmlink.py` pass); not yet tried in the ParaView GUI or against a
remote pvserver.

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
