# System overview

This document describes the whole system that has grown around the
DataManager. It covers the pieces in this repository, and the apps and tools
that live in their own repositories. It starts with the big picture, then
describes each component. For the DataManager alone, see the
[README](README.md); for its protocol and store, [SPEC.md](SPEC.md); to set it
up step by step, the [user guide](USER_GUIDE.md); to view or author content on a
Windows or Mac laptop or a Quest, the [quick start](QUICKSTART.md).

---

## Part 1: The big picture

### What it does

You build a visualization in ParaView, on your own computer or on a TACC
compute node. Its geometry, over every time step, goes into a **DataManager**,
which stores it and serves it to apps built in Unity. The apps show it:

- on a desktop, in the Unity Editor or a built app;
- in **shared augmented reality** on Quest 3 headsets and iPhones, placed at
  the same spot in a real room for everyone, using AprilTags on the walls;
- either as ParaView colored it (**PVLink**) or styled with ABR's colormaps,
  glyphs and textures (**ABR**).

Everyone following the same **state** sees the same data and moves through
time together. You can also **talk to ParaView**: hold a button on the
headset, ask for a slice or streamlines, and a language model drives the
running ParaView, whose new geometry appears in the room.

### The pieces

```
  SOURCES                                CONTROL

  ParaView GUI (laptop or TACC node)     Voice
  + DMLink filters  ---------------+     headset mic, or a Mac's mic
  + pvbridge (Python from outside) |       -> voice server (Whisper + LLM)
        ^                          |       -> pvbridge -> ParaView
        | runs code                |
  pvbatch bake.py (a bake: every   |     Styling
  time step, written in one go) ---+     abr_server (browser) -> ABR part
                                   |       of a state
                                   v
  +---------------------------------------------------------------+
  |  DataManager (dm)                                             |
  |  projects of items over time, named states, shared clocks     |
  |  root  <-  cache  <-  cache ...   (a chain: lab, headset)     |
  +---------------------------------------------------------------+
            |  TCP 9010 (discovery on UDP 9011)
            v
  APPS (Unity)
  +-------------------+  +-------------------+  +--------------------+
  | Desktop           |  | PVAR (Quest,      |  | ABRAR (Quest,      |
  | PVLink example    |  | iPhone): PVLink   |  | iPhone): ABR in    |
  | ABR example       |  | in the room, plus |  | the room           |
  | (Editor or app)   |  | voice (hold X)    |  |                    |
  +-------------------+  +-------------------+  +--------------------+
                               ^                        ^
                               |  where the room is     |
                         AprilTags package: Survey measures the room once;
                         every app finds it from the wall tags
```

### Key ideas

- **Projects, items, time.** ParaView writes a **project**
  (`Institution/Name`, for example `GDA/bake`). A project holds **items**: the
  mesh data (`KeyData/<name>`), colormaps, bounds and visibility. Each item
  has a value at each **time step**. Items that don't change over time are
  stored once.
- **States and shared time.** A **state** is a named entry (`GDA-bake`) that
  lists the data to show and, optionally, how ABR styles it. One state is
  **current**, and apps follow it unless told otherwise. Each state has its
  own clock. Stepping or playing in one app moves every app on that state.
- **Roots and caches.** A dm either owns its store (a **root**) or is a
  **cache** of another dm (`--upstream host:port`). A cache keeps what its
  clients asked for, and goes on serving it when the upstream can't be
  reached. Every Quest app runs a cache inside itself, in
  `/sdcard/DataManager/store`, so a headset keeps showing data offline.
  Writes, from ParaView or abr_server, go to the root.
- **Finding a DataManager.** A dm announces itself on UDP 9011. An app with no
  address joins the only one it hears. In a room, the room's config names the
  DataManager (`host` or `host:port`), which is the choice when several are
  running or the network blocks broadcast.
- **Rooms.** Wall-mounted AprilTags (family tagStandard41h12) define a room.
  The **Survey** app measures them once, starting from a reference tag
  described in `room_base.json`, and writes `room_config.json`. Every other
  app on the headset uses that room. Apps place their data at a fixed point
  in room coordinates, so every viewer sees it in the same place.
- **One coordinate convention.** ParaView data is Z-up. In Unity, both PVLink
  and ABR show ParaView +Z as up (+Y) and fit the data's bounds into a
  container, 1 m across in the AR apps. In the room's frame the origin is on
  the floor below the reference tag, and PVAR and ABRAR centre the data at
  (0, 1.4, −2): 1.4 m up and 2 m out from the reference tag's wall.
- **Bakes.** Driving ParaView live is limited by how fast it can compute each
  step. A **bake** saves the ParaView state, then a background `pvbatch` writes
  every time step into a new project (`GDA/<name>`) and state (`GDA-<name>`).
  Apps then play it at full speed, and caches can hold all of it.

### Repositories

All are on GitHub under GregAbram.

| Repository | What it holds | Main docs |
|---|---|---|
| [DataManager](https://github.com/GregAbram/DataManager) | `dm` (C++ server and core library), `DMLink.py` (ParaView plugin), the Unity client package, PVLink for Unity, ABREngine, abr_server, example Unity projects | [README](README.md), [USER_GUIDE](USER_GUIDE.md), [QUICKSTART](QUICKSTART.md), [SPEC](SPEC.md) |
| [AprilTags](https://github.com/GregAbram/AprilTags) | Unity package `edu.tacc.apriltags`: room colocation from wall tags, Survey/Quest/iPhone building blocks | README, CHANGELOG |
| [AprilTag-UnityPackage](https://github.com/GregAbram/AprilTag-UnityPackage) | Fork of the AprilTag detector package it depends on | |
| [UnityWall](https://github.com/GregAbram/UnityWall) | Unity package `com.tacc.wall`: one app across a tiled display wall (head node and tiles); a demo with no data; an Apptainer runtime for Unity 6 on Rocky 9 | README |
| [Survey](https://github.com/GregAbram/Survey) | App that measures a room's tags | README, USER_GUIDE |
| [Locator](https://github.com/GregAbram/Locator) | Starter app for shared AR: finds the room, places content | README, USER_GUIDE |
| [PVAR](https://github.com/GregAbram/PVAR) | Locator + PVLink, with headset voice | README |
| [ABRAR](https://github.com/GregAbram/ABRAR) | Locator + ABR | README |
| [PVBridge](https://github.com/GregAbram/PVBridge) | pvbridge (Python into a live ParaView GUI) and the voice server | HANDOFF, voice/README, SPEC-pvlink-voice |
| [PVPlugins](https://github.com/GregAbram/PVPlugins) | ParaView plugins: Molar Point Sampler, AdvectionSampler, the fire-plume test data generator | README |

Apps pin each package by full commit hash in `Packages/manifest.json`.

### Ports

| Port | Who listens | Used by |
|---|---|---|
| 9010 TCP | dm | everything that talks to a DataManager: DMLink, apps, caches, abr_server, bakes |
| 9011 UDP | (broadcast by dm) | apps finding a DataManager |
| 9020 TCP | pvbridge, inside ParaView | the voice server (token `PVBRIDGE_TOKEN`) |
| 9030 TCP | voice server | PVAR's voice, talk.py (token `NLI_TOKEN`) |
| 8000 TCP | abr_server | your browser |

### Common setups

1. **All local.** ParaView with DMLink and pvbridge on a laptop. A root dm on
   a lab PC (`dm --store <store>`). The voice server on the laptop. Unity apps
   and the Quest reach the lab PC's dm, which the room's config names.
2. **ParaView on a TACC compute node.** The root dm runs on the node
   (`--host 127.0.0.1 --no-discovery`), next to the ParaView GUI in a DCV
   session. Compute nodes can't be reached directly, so an ssh tunnel from
   the laptop through the login node forwards pvbridge (9020) and the dm
   (9010). The lab PC's dm becomes a cache of the node's dm. Bakes run on the
   node, next to its dm. Step by step: `TACC.md` in the PVBridge repository.
3. **Showing stored data.** A root dm on a store that already holds the data,
   for example a bake copied home from the node. abr_server styles it; PVAR,
   ABRAR and the desktop examples show it. Headsets keep what they've shown.

---

## Part 2: The components

### DataManager (`dm`)

**What:** the server, and the core library (`dmcore`) it's built on. It
stores projects on disk, serves them over TCP, keeps states and their clocks,
and can cache another dm. The same library runs inside each Unity app (the
"internal" DataManager), with no network needed.

**Where:** `src/`, built with CMake (`build-win.bat` on Windows; on ls6 with
gcc 13 and static libstdc++). Tools: `dm ls` (list a store), `dm_probe`
(connect and report, used by bakes to confirm frames arrived), `dm_gen`.

**Run:**
- `dm --store DIR`: a root, listening on all interfaces, announcing on UDP
  9011.
- `dm --store DIR --upstream HOST:PORT`: a cache of another dm.
- `--host 127.0.0.1 --no-discovery` keeps a node's dm private to the node.

**Store layout:** one folder per project (`GDA/bake/KeyData/...`), plus
`.states/` (one JSON per state, and `current`), `.visassets/` (ABR's assets),
`.dm-id` (this store's identity), and in a cache `.dm-cache.json` (which root
each cached project and state came from).

**Docs:** [SPEC.md](SPEC.md) sections 5–7 (protocol, item types, store), 14
(states and time) and 15 (upstream and cache). [USER_GUIDE](USER_GUIDE.md):
"Chains and caching".

**Status:** caching implements link and write-through (SPEC 15.9 step 2), so
a cache only holds what its clients asked for. Indexing, fetching and pinning
whole projects (steps 3–5) aren't built yet.

### DMLink (`paraview/DMLink.py`)

**What:** a ParaView Python plugin adding filters that send a pipeline's data
to a dm as you step through time: a **DMLink Domain** filter (the project, its
institution and bounds) and **DMLink Sender** filters (each sends one item).

**Where:** load it in ParaView's Plugin Manager (tick Auto Load), or from
Python. It works in the GUI, pvbatch and pvserver.

**Docs:** [USER_GUIDE](USER_GUIDE.md), "Send data from ParaView".

### Unity client (`unity/com.tacc.datamanager`)

**What:** the Unity package ("DataManager Client") that connects an app to a
dm: discovery, the connection, states, time, and the internal DataManager
with its cache. It ships the native `dmcore` library for macOS, Windows and
Android (arm64).

**Docs:** SPEC.md section 9 (client behaviour), section 10 (library
boundary).

### PVLink for Unity (`pvlink/ParaViewLinkUnity`)

**What:** the Unity package ("ParaViewLink") that shows dm data the way
ParaView colored it: surfaces, lines and points, with ParaView's colormaps.
Its `MeshReceiver` component on a **SimContainer** object fits the data into
that object (longest side = 1 unit), turned so ParaView +Z is up (`UpAxis`).
It follows the current state's time. With picking on it is a pick source
(SPEC.md 17): a pick gives a data address (a particle, a streamline and its
point, or a surface cell), and highlights a particle or streamline alone.

**Docs:** [pvlink/README.md](pvlink/README.md) (what's current and what's
superseded in `pvlink/`, MeshReceiver's settings, ports).

### ABREngine (`abrengine`)

**What:** the Unity package that renders ABR styling: surfaces, lines,
ribbons, glyphs and volumes, from the ABR part of a state. `DMDataSource`
gets the data from the dm and fits the domain (`fitToBounds`, to −1..1). The
engine's `Data` child turns the data so ParaView +Z is up
(`ABRConfig.upAxis`, Z by default), matching PVLink.

**Picking:** `ABREngine.Instance.Picking` gives surfaces, ribbons and glyphs
colliders: a mesh collider for each surface and ribbon, and a small sphere for
each glyph drawn (not for glyphs Glyph Density or GlyphLod leave out).
The engine carries an `ABRPickSource` (SPEC.md 17.6), so the DataManager
package's `DMPicker` picks ABR as it picks PVLink: a glyph as its point, a ribbon
as its line and nearest point, a surface as its cell, all in the KeyData's
stored indices, and highlights by address. The older `ABRPicker` and
`ABRPickHandler` remain for existing scenes, marked obsolete. The ABR example
picks with `DMPicker` and `ReportValues`; the AR apps don't pick yet.

**Memory:** ABR keeps only the arrays its impressions and state use (plus
normals for surfaces); the others keep their names and ranges, and are read
from the DataManager (`GET_VALUES`) when a style change needs them, before ABR
renders (SPEC.md 17.7). `ABRConfig.dataManager.keepAllArrays` keeps everything.
Ribbons keep no CPU copy of their geometry.

**Glyph performance:**
- Only the glyphs **Glyph Density** keeps are sent to the GPU.
- **GlyphLod** keeps all glyphs within a per-frame triangle budget
  (`ABRConfig.glyphTriangleBudget`; by default 1.2 million on mobile and no
  limit on desktop). It picks the finest glyph mesh that fits, lowers the
  budget while frames run long, and thins density when even the coarsest
  mesh doesn't fit. It logs `[ABR GlyphLod]`.

**Docs:** [abrengine/README.md](abrengine/README.md),
[README_DOCUMENTATION.md](abrengine/README_DOCUMENTATION.md).

### abr_server

**What:** a Django web app (port 8000) for styling data in a browser: choose
what to show and its colormaps, glyphs, textures and sizes. Each edit is saved
into the current state's ABR part in the dm; **Save State As** makes a new
state. The VisAssets it uses are copied into the dm too.

**Run:** in Docker. abr_server reads datasets **from disk**, at
`/media/datasets`, so that folder must be the store the dm serves. With a
store elsewhere, mount it there too:

```powershell
docker run -d --name abr -p 8000:8000 `
  -v "<repo>\abr_server:/usr/local/abr_server" `
  -v "<repo>\media:/media" `
  -v "<the dm's store>:/media/datasets" gregabram/abr_server
```

`abr_server.cfg` names the dm (`host.docker.internal:9010` from inside
Docker).

**Docs:** [abr_server/README.md](abr_server/README.md),
[USER_GUIDE](USER_GUIDE.md) Part 3.

### Example Unity projects (`examples/unity`)

**What:** two one-scene projects, `PVLink` and `ABR`, that show a dm's data in
the Editor, on Quest and on iOS, and as Linux desktop players. They share
`com.tacc.dmexample` (view, address box, time bar, build menu). They load the
packages from this repo by relative path, so open them inside a checkout; the
wall package comes from UnityWall.

**Docs:** [examples/unity/README.md](examples/unity/README.md).

### Display walls (`com.tacc.wall`, in UnityWall)

**What:** runs one Unity app across a tiled display wall such as Rattler or
Stallion. A head node, driven as usual, and one process per tile; each tile
draws its off-axis piece of the head node's view, and the head node sends its
camera and content pose every frame. Adapted from ABR_Assets'
`TiledDisplayManager` and `CameraModel`; it needs no renderer. The ABR and
PVLink examples use it, following one `dm` for time; UnityWall's demo, with no
data, follows the head node's clock. On Rocky 9, Unity 6 players run through
UnityWall's Apptainer runtime. Run across Rattler's 18 tiles (ABR, PVLink and
UnityWall's demo); not yet on Stallion.
Frame swap sync is a separate MPI-based component.

**Docs:** [WALL.md](WALL.md) (ABR and PVLink), UnityWall's README.

### AprilTags package (`edu.tacc.apriltags`)

**What:** shared-room colocation for Quest 3 (MR Utility Kit passthrough
camera) and iPhone (AR Foundation). A `RoomAnchor` fits the room's frame to
the tags it sees. `RoomSurvey` learns tag positions. `SharedRoom` keeps one
room per Quest in `/sdcard/AprilTags`, which every app on the package uses.
It also provides room codes (QR) and app building blocks: scene builders,
Quest controls, and Quest rendering settings (MSAA, shadows, resolution
scale) applied on every Quest build.

**Version 0.8.0:** a new survey starts from the virtual room's reference
tags in `room_base.json`, so a room keeps the same frame however it's
surveyed. Snap-to-walls turns the learned tags about the anchor tag.

**Docs:** README (setup, room config reference, accuracy, Quest
performance), CHANGELOG.

### Survey and Locator

**Survey** measures a room: the tags, their size, and the room's name and
DataManager. It saves `room_config.json` and a room code. **Locator** is the
starter app: it finds the room and places `Room/Content`. PVAR and ABRAR are
built the same way.

**Docs:** each repo's README and USER_GUIDE. Survey's README explains the
`room_base.json` base config.

### PVAR

**What:** ParaView in shared AR: Locator plus PVLink. The data appears at
(0, 1.4, −2) in the room frame, in a 1 m SimContainer. It caches the room's
dm on the headset. The right thumbstick moves through time (left and right)
and between states (up and down; the label shows "name, N of M" in sorted
order). Hold **X** to speak to ParaView (`PVARVoice`): it reads
`pvar_voice.json` from the app's files folder (the service URL, token and
button).

**Docs:** README (using it, talking to ParaView, where the data goes,
building).

### ABRAR

**What:** ABR in shared AR: Locator plus ABREngine, at the same room position
and size as PVAR, caching the room's dm on the headset. Style the data in
abr_server and it updates live.

**Docs:** README (using it, where the data goes, the cache, glyph
performance, building).

### pvbridge (`PVBridge/pvbridge.py`)

**What:** lets outside programs run Python in a live ParaView GUI. Started
inside ParaView, it serves `POST /run` and `GET /status` on port 9020 (with a
bearer token) and a file mailbox in `~/.pvbridge`. A Qt timer runs each
request on ParaView's main thread and returns the output and, if asked, a
screenshot. `pvsend` is a command-line client.

**Docs:** PVBridge `HANDOFF.md`.

### Voice server (`PVBridge/voice`)

**What:** `nli_server.py` (port 9030) takes speech (audio from the headset, or
text from talk.py), transcribes it with Whisper, and asks a language model
what to do. The model has one tool, `run_paraview(code, screenshot)`, which
runs Python in ParaView through pvbridge. The reply comes back as text and a
spoken WAV.

**Parts:**
- `pvagent.py`: the tool loop and model backends.
- `models.json`: named models. `sn-gptoss120` is gpt-oss-120b on TACC's
  Sagebrush endpoint.
- `system_prompt_pvlink.md`: the instructions, reread on every request.
- `pvlink.py`: the `pvl_*` helpers, sent into ParaView whenever they change.
  They show, derive, trace streamlines from a chosen seed object, set
  properties, and bake.
- `bake.py`: the background bake.
- `stt_whisper.py`: local Whisper.
- `talk.py`: a Mac's microphone and speaker instead of the headset's, with
  the trigger word "please".

**Configuration:** `--dm` names the dm. `--config file.json` gives the
ParaView-side paths when ParaView runs elsewhere (`remote-ls6.json` for a TACC
node). Keys live in `~/.pvbridge/keys.env`, never in the repo.

**Docs:** `voice/README.md` (the service, front ends, keys, remote ParaView,
bakes), `SPEC-pvlink-voice.md`, `HANDOFF-windows.md` (moving the voice server to the
Windows machine, with GPU Whisper).

### PVPlugins

**What:** ParaView plugins: **Molar Point Sampler** (points sampled by
amount), **AdvectionSampler** (offline Lagrangian smoke points), and
`synthetic/make_fire_plume.py`, which makes the fire-plume test data used
throughout.

**Docs:** README.

---

## Part 3: Status of the documentation

Every component above has current documentation as of 2026-11-30, including
running on TACC (`TACC.md` in PVBridge). Older material that's kept for
reference is marked as superseded where it lives (for example in
`pvlink/README.md`).
