# DataManager

A data library and playback server shared by PVLink and ABR. ParaView
writes timesteps into a store; Unity and Unreal clients watch them live or
play them back later, over the network or in-process. The design is in
[SPEC.md](SPEC.md).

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
| `tools/dmsource.py` | Source protocol in pure Python (basis for the ParaView plugin); streams an ABR project into a DataManager |
| `tests/unit_tests.cpp` | Unit tests |
| `third_party/` | xxHash 0.8.3, nlohmann/json 3.12.0 (zstd 1.5.7 is fetched by CMake) |

## Build

```bash
cmake -S . -B build -G Ninja -DCMAKE_BUILD_TYPE=RelWithDebInfo
cmake --build build
```

Produces `build/dm`, `build/libdmcore` (shared; static on iOS),
`build/dm_probe` and `build/dm_tests`.

## Run

```bash
./build/dm --store ~/dm-store            # port 9010, announces on UDP 9011
./build/dm ls --store ~/dm-store         # list projects
./build/dm ls --store ~/dm-store Org/P   # timesteps and items of one project
```

An existing ABR media directory works as a store as-is: point `--store` at
its `datasets` directory.

Stream an ABR project in as a live source, and watch with the probe:

```bash
python3 tools/dmsource.py --project GDA/live --from-abr path/to/datasets/GDA/series
./build/dm_probe --project GDA/live --play --rate 10
./build/dm_probe --local ~/dm-store --project GDA/live --play   # in-process, no network
```

## Tests

```bash
./build/dm_tests                                   # core tests
DM_ABR_SAMPLE=path/to/datasets/GDA/series ./build/dm_tests   # plus ABR import
```

## Status

Step 2 of the plan: core, `dm` and the C API are working on macOS.
Not yet built or tested on Windows, Linux, Android or iOS.
