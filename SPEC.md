# DataManager Specification

Status: **draft 0.2** (2026-10-13). Protocol version 1.0, store format version 1.

This document defines the DataManager (DM): a data library and playback
server shared by PVLink and ABR. It replaces PVLink's
`DataManager/datamanager.py` and the data loading, caching and socket
listening built into ABREngine.

Section 13 lists decisions made while writing this draft that were not
explicitly agreed; review those first.

---

## 1. Purpose and scope

The DM's primary job is to **keep every timestep of data it receives** so the
data can be explored later without ParaView. Forwarding live ParaView data to
connected clients as it arrives is a secondary capability built on the same
machinery: in live mode the DM stores each batch and serves it at the same
time.

One C++ core implements everything in this document. It is used by:

| Host | Use |
|---|---|
| `dm` desktop executable | Live ingest from ParaView, serving clients over the network, recording, replay |
| Unity (C# wrapper over the C API) | In-process playback of a store with no network (standalone builds) |
| Unreal (direct link) | Same as Unity |
| Store management GUI | Offline browsing and editing of stores |

The sender is a single ParaView plugin (section 12) that implements only the
source side of the wire protocol (section 5.2); it does not use the core.

## 2. Roles

- **Source**: writes data into a project. Normally the ParaView plugin
  (section 12).
- **Client**: watches a project and displays it. Unity or Unreal apps.
- **Control**: a client that sends playback commands but displays nothing
  (scripts, a remote panel). Any client may also send playback commands.
- **DM**: owns the store and the playback position, and serves clients.

A connection declares its role in its handshake (section 5.1).

## 3. Concepts

**Project.** A named, independent collection of data. The name is a
`/`-separated path; ABR uses `Org/Project`. A project maps to one directory in
the store (section 7). A project has at most one writer at a time (section
7.6).

**Item.** One named piece of data within a project, identified by its **key**:
`<Type>/<Name>`, for example `KeyData/Contour` or `Colormap/Temperature`.
`<Name>` may itself contain `/`. Item types are listed in section 6.

**Version.** One specific content of an item. Identified by its **hash**
(section 8). Two versions with equal hashes are byte-identical.

**Time.** A float64 simulation time, as ParaView reports it
(`UPDATE_TIME_STEP`). Data without time uses `0.0`.

**Timeline.** Per item, a list of `(time, version-or-absent)` entries sorted by
time. Items are **sample-and-hold**: the version in effect at time *t* is the
one from the latest entry with time ≤ *t*. An *absent* entry means the item
does not exist from that time until its next entry. Before an item's first
entry it does not exist.

Different items have independent timelines. For example, A may have entries at
times a, c, e while B has entries at b, d.

**Snapshot.** The set of `(key, version)` in effect at time *t*, over all items
of a project. A snapshot is complete: anything not in it does not exist at
*t*.

**Batch.** The unit of transfer and display. A batch carries one snapshot,
plus the data for the versions the receiver does not already hold. A client
applies a batch atomically: it shows nothing from a batch until all of it is
ready (section 9).

## 4. Coordinates and units

Data on the wire and in the store is in **ParaView's coordinate frame**:
right-handed, ParaView's units, unmodified. Senders do **not** flip axes or
change winding order.

Each receiver converts to its engine's frame:

- Unity (left-handed, Y-up): negate z; reverse triangle winding.
- Unreal (left-handed, Z-up, centimetres): engine-specific mapping, defined
  in the Unreal client.

This keeps the store engine-neutral. It is a change for ABR:
`SendToABR.py` currently negates z before sending, and existing ABR media
directories hold z-negated data. Stores record their frame in `format.json`
(section 7.2) so imported ABR data is converted correctly.

## 5. Wire protocol

### 5.0 Transport and framing

TCP. One listening port (default **9010**) serves all roles; the handshake
says which role a connection has. UDP **9011** is used for discovery (section
5.6).

All integers and floats are **little-endian**. Strings are `u32 length` +
UTF-8 bytes, no terminator.

Every message is a 16-byte header plus a payload:

```
u32  magic          'DMGR' = bytes 44 4D 47 52
u16  type           message type, table in 5.7
u16  flags          bit 0: payload is zstd-compressed (5.0.1)
                    bits 1-15: reserved, must be 0
u64  length         payload length in bytes, as sent (after compression)
u8[length] payload
```

A receiver that sees a bad magic number closes the connection.

#### 5.0.1 Compression

Compression applies to the whole payload of one message. It is used only if
both sides announced support in the handshake. Senders should compress only
`ITEM` payloads above a size threshold (default 64 KiB). Hashes (section 8)
are always computed over the **uncompressed** content.

### 5.1 Handshake

The connecting side sends `HELLO` first. Nothing else may be sent before the
reply.

`HELLO` (type 1):
```
u16    protocol_major      1
u16    protocol_minor      0
u8     role                1 = source, 2 = client, 3 = control
u32    capabilities        bit 0: supports zstd
string peer_name           free text for logs, e.g. "Quest3-Greg"
string project             source: project to write (required)
                           client/control: project to watch ("" = DM default)
```

The DM replies with `WELCOME` or `REJECT`.

`WELCOME` (type 2):
```
u16    protocol_major
u16    protocol_minor
u32    capabilities        DM's capabilities; compression used only if both set bit 0
u64    session_id
string project             project actually attached to
```

`REJECT` (type 3):
```
u16    code                1 = version mismatch, 2 = project locked by another writer,
                           3 = no such project, 4 = bad request
string reason              human-readable
```
The DM closes the connection after sending `REJECT`.

**Versioning.** Major versions must match. Minor versions are additive: a
newer minor may add message types, item types or flags; receivers ignore
message types they do not know (they can skip them using `length`).

### 5.2 Source → DM (ingest)

A source sends batches. A source batch describes changes; the DM turns it into
timeline entries.

```
BATCH_BEGIN   (type 10)   u64 batch_seq, f64 time
ITEM          (type 11)   (see below), zero or more
REMOVE        (type 12)   string key, zero or more
BATCH_END     (type 13)   u64 batch_seq
```

`ITEM` payload:
```
string key           "<Type>/<Name>"
u32    meta_length
u8[]   meta          UTF-8 JSON, type-specific (section 6)
u64    data_length
u8[]   data          type-specific binary (section 6)
```
(On the DM → client side, `ITEM` additionally carries the hash; see 5.3.)

Rules:
- Items not mentioned in a batch keep their current version.
- A source **may** resend unchanged items. The DM hashes every incoming item
  and, if the hash equals the item's current version, records nothing. A
  sender can therefore be simple and resend everything each batch.
- `REMOVE` adds an *absent* entry for the key at the batch's time.
- `time` should not decrease within a session. If it does (e.g. ParaView
  restarted an animation), the incoming item **replaces** any existing entry
  for that item at exactly that time, and is otherwise inserted in time order.

After storing the batch, the DM replies:

`BATCH_STORED` (type 14): `u64 batch_seq, u16 status` (0 = OK, nonzero =
error; a `string reason` follows when nonzero).

The DM acknowledges once the batch is **on disk**, not once clients have
received it. Slow clients never hold up ParaView.

### 5.3 DM → client (serving)

The DM sends a client one batch at a time:

```
BATCH_BEGIN   (type 20)   u64 batch_id, f64 time
MANIFEST      (type 21)   u32 count, then count × { string key, u8[16] hash }
ITEM          (type 22)   string key, u8[16] hash, u32 meta_length, meta,
                          u64 data_length, data  — zero or more
BATCH_END     (type 23)   u64 batch_id
```

- `MANIFEST` is the complete snapshot at `time`.
- `ITEM` is sent only for versions the client does not hold (5.4).
- Order of `ITEM`s: first items whose type has priority 0 (section 6) in any
  order, then the rest in **increasing data size**. `BATCH_END` is always last.

The client replies after the batch is **shown** (or has failed):

`BATCH_ACK` (type 24):
```
u64    batch_id
u32    dropped_count
string dropped_keys[dropped_count]   keys the client failed to decode or
                                     could not keep (e.g. out of memory)
```

### 5.4 Per-client tracking

For each connected client, the DM keeps a map **key → hash held**.

To send a batch at time *t*:
1. Compute the snapshot S at *t*.
2. For each `(key, hash)` in S whose hash differs from the map, send `ITEM`.
3. After the client's `BATCH_ACK`, set the map to S, then remove each
   `dropped_keys` entry from the map (so it is resent next time).

The client, on `BATCH_END`, makes its display match the `MANIFEST`: keeps
listed items, replaces changed ones, and discards everything not listed.

Consequences:
- Seeking in either direction works without special cases.
- A new or reconnecting client has an empty map and receives the full
  snapshot. This is how catch-up works.
- On disconnect, the DM discards the client's map.

**Flow control.** The DM keeps at most **one unacknowledged batch** per
client. When the ack arrives, the DM sends the snapshot at the *current*
playback position, skipping any positions the client missed. A slow client
therefore shows fewer timesteps, never falls further behind, and never slows
other clients.

### 5.5 Playback control

Each project being served has one playback position, owned by the DM and
shared by every client watching that project.

Client or control → DM:

| Type | Message | Payload |
|---|---|---|
| 30 | `PLAY` | — |
| 31 | `PAUSE` | — |
| 32 | `SEEK` | `f64 time` |
| 33 | `STEP` | `i32 delta` (±timesteps, over the union of all items' entry times) |
| 34 | `SET_RATE` | `f64 timesteps_per_second` (0 = as fast as the slowest client acks) |
| 35 | `SET_LOOP` | `u8 loop` |
| 36 | `FOLLOW_LIVE` | `u8 follow` — when on, the position tracks the newest time a source has written |
| 37 | `SELECT_PROJECT` | `string project` — switch this connection to another project; the client's map is cleared |
| 38 | `LIST_PROJECTS` | — |

DM → client:

| Type | Message | Payload |
|---|---|---|
| 40 | `PLAYBACK_STATE` | `string project, u8 playing, f64 time, f64 rate, u8 loop, u8 follow_live, f64 min_time, f64 max_time, u8 source_connected` |
| 41 | `PROJECT_LIST` | `u32 count`, then `count × string` |

The DM sends `PLAYBACK_STATE` right after `WELCOME` and whenever any field
changes. Times are the union of entry times over all items of the project
("timesteps"). `STEP` and `SET_RATE` count in those timesteps.

Default state for a project: paused at its latest time; `follow_live` on
while a source is connected.

### 5.6 Discovery

The DM broadcasts a UTF-8 text datagram to UDP port 9011 every 2 seconds:

```
DATAMANAGER-DISCOVERY 1
port=9010
name=<host name or --name>
projects=<comma-separated project names, may be empty>
```

A client identifies the DM by the datagram's source address plus `port`. If
exactly one DM is heard, the client may connect automatically. Clients must
also accept a manually configured address, because broadcasts do not cross
subnets or VPNs and are often blocked on managed Wi-Fi.

### 5.7 Message type summary

| Type | Name | Direction |
|---|---|---|
| 1 | `HELLO` | peer → DM |
| 2 | `WELCOME` | DM → peer |
| 3 | `REJECT` | DM → peer |
| 4 | `ERROR` | either: `u16 code, string reason`; connection stays open |
| 5 | `PING` / 6 `PONG` | either; `u64 nonce` |
| 10–14 | source batch messages | source ↔ DM |
| 20–24 | client batch messages | DM ↔ client |
| 30–38 | playback control | client/control → DM |
| 40–41 | playback state | DM → client/control |
| 50–99 | reserved: management/stats (section 11) | |
| 1000+ | reserved: experimental | |

## 6. Item types

The DM treats `meta` and `data` as opaque, except where noted (ranges, 7.4).
Types listed here are the ones receivers are expected to understand.

| Type | Priority | `meta` | `data` |
|---|---|---|---|
| `KeyData` | 1 | JSON header (6.1) | Binary layout (6.2) |
| `Colormap` | 0 | `{}` | PVLink colormap payload (layout below) |
| `Bounds` | 0 | `{}` | f32×6 `[xmin, xmax, ymin, ymax, zmin, zmax]`. Key `Bounds/domain` |
| `Visibility` | 0 | `{}` | u8 visible. Key `Visibility/<KeyData name>` |

`KeyData` is the only geometry type. Both PVLink and ABR clients read it; ABR
clients ignore `Colormap` items and the `colorBy` hint, because their
appearance comes from abr_server.

Priority 0 items are sent before priority 1 items in each batch (5.3), because
other items depend on them.

A client that receives an item type or topology it does not display (for
example `Voxels` before volume support exists) still counts it as held: it
does **not** list it in `BATCH_ACK.dropped_keys`, which would make the DM
resend it every batch. `dropped_keys` is only for failures.

### 6.1 `KeyData` header

ABR's `RawDataset.JsonHeader`, with time fields removed (time is carried by
the protocol) and two optional fields added:

```json
{
  "meshTopology": 0,
  "num_points": 1200,
  "num_cells": 2000,
  "num_cell_indices": 8000,
  "dimensions": [0, 0, 0],
  "bounds": { "m_Center": {"x":0,"y":0,"z":0}, "m_Extent": {"x":1,"y":1,"z":1} },
  "scalarArrayNames": ["Temperature"],
  "scalarMins": [270.0],
  "scalarMaxes": [310.0],
  "vectorArrayNames": ["Velocity"],
  "hasNormals": true,
  "colorBy": { "array": "Temperature", "colormap": "Colormap/Temperature" }
}
```

- `meshTopology`: ABR's `DataTopology`: 0 Triangles, 2 Quads, 3 Lines,
  4 LineStrip, 5 Points, 100 Voxels.
- `bounds`: in the ParaView frame (section 4), unlike today's `SendToABR.py`,
  which negates the centre's z.
- `dimensions`: voxel counts in x, y, z for `Voxels`; otherwise unused.
- `hasNormals` (optional, default false): per-point normals are present at
  the end of `data` (6.2).
- `colorBy` (optional): the array the source was coloured by in ParaView and
  the `Colormap` item to use with it. Absent means "no colouring chosen".
- Only point-associated arrays are sent. The sender converts cell data to
  point data first (cell values become interpolated, not
  flat-shaded).
- Arrays that are neither 1-component nor 3-component are not sent.

### 6.2 `KeyData` binary layout

In order, all little-endian:

```
f32[num_points × 3]          vertex positions        (omitted for Voxels)
i32[num_cell_indices]        cells, VTK legacy format: for each cell, its
                             point count followed by that many point indices
                             (Points: each cell is [1, i])
f32[num_points]              one block per scalar array, in scalarArrayNames order
f32[num_points × 3]          one block per vector array, in vectorArrayNames order
f32[num_points × 3]          normals                 (only if hasNormals)
```

For `Voxels`, `num_points` is the voxel count (product of `dimensions`),
there are no positions or cells, and arrays are in x-fastest order; the
voxel grid fills `bounds`. Volume rendering is **deferred**: the format is
defined so data can be stored now, but clients need not display it yet.

Normals are placed last so files written before this addition (existing ABR
media) remain valid with `hasNormals` absent.

### 6.3 `Colormap` data

Unchanged from PVLink's colormap payload:

```
u32       name_length, u8[name_length] variable name (UTF-8)
f32       range_min
f32       range_max
i32       num_samples
f32[num_samples × 3]   RGB per sample, 0..1
```

The key is `Colormap/<variable name>`.

### 6.4 Mapping from the current protocols

PVLink: `PROJECT` → the handshake's project; `TIME` → `BATCH_BEGIN.time`;
`UPDATE` → `BATCH_END`; `MESH` → `KeyData` (triangles, one scalar array,
normals, `colorBy`); `COLORMAP`, `BOUNDS`, `VISIBILITY` → items of the same
names.

`SendToABR.py`: label `Org/Project/KeyData/Name` → project `Org/Project`, key
`KeyData/Name`; JSON + binary → `KeyData` `meta` + `data`; `update` →
`BATCH_END`.

## 7. Store

### 7.1 Layout

A store is a directory. Each project is a subdirectory at its project path.
The layout extends ABR's media directory format, so abr_server reads a store
without modification (apart from the fixes in 12).

```
<store>/
  <Org>/<Project>/
    format.json
    .dm/
      timeline.log
      lock
    KeyData/
      <Name>.json                 overall header (7.4)
      <Name>-<t>.tstep            per-timestep header (JSON)
      <Name>-<t>.bin              per-timestep data
    Colormap/ Bounds/ Visibility/
      (same pattern)
```

For ABR compatibility, the project directory of an ABR project
`Org/Project` is `<store>/Org/Project`, and an abr_server pointed at
`<store>` as its `datasets` directory sees the same paths it sees today.

### 7.2 `format.json`

```json
{
  "format": "dm-store",
  "version": 1,
  "project": "Org/Project",
  "coordinate_frame": "paraview",
  "created": "2026-10-13T12:00:00Z"
}
```

`coordinate_frame` is `"paraview"` for data written by the DM, or
`"unity-zneg"` for imported pre-DM ABR data whose z was negated by
`SendToABR.py`. The core converts `"unity-zneg"` data to the ParaView frame
when reading.

### 7.3 Per-timestep files

`<Name>-<t>.tstep` holds the item's `meta` JSON with two added fields:

```json
{ "...meta fields...": "...", "dm_hash": "<32 lowercase hex chars>", "dm_time": 12.5 }
```

`<Name>-<t>.bin` holds `data` exactly as received (uncompressed).

An **absent** entry is a `.tstep` file containing
`{"dm_absent": true, "dm_time": <t>}` and no `.bin`.

`<t>` in file names is the time in fixed-point decimal with no exponent and
no sign, using `.` as the decimal mark (e.g. `12.5`, `0.000125`). The exact
float64 time is `dm_time`, which is authoritative; the file name exists for
ABR and abr_server compatibility. See 13 for negative times.

### 7.4 Overall header `<Name>.json`

For `KeyData` items: the ABR `JsonHeader` of the latest version, except that
`scalarMins` / `scalarMaxes` are the **minimum / maximum over every timestep
stored so far**, so colormaps and abr_server histograms stay stable across
time. The DM updates this file when a new version widens a range. Variables
are matched by name across timesteps; a variable missing in some timesteps
contributes only where it is present.

For other types: `{"type": "<Type>"}`.

### 7.5 `timeline.log`

Append-only, one JSON object per line, written after the corresponding files:

```json
{"t": 12.5, "key": "KeyData/Contour", "hash": "9f...e1"}
{"t": 13.0, "key": "KeyData/Contour", "absent": true}
```

It is the DM's index; the DM never needs to list directories while serving. A
truncated last line (crash during write) is ignored. If `timeline.log` is
missing or damaged, the core rebuilds it from the `.tstep` files, computing
hashes for files that lack `dm_hash`. This also makes any existing ABR media
directory usable as a store.

### 7.6 Locking

A project has at most one writer: a connected source, or the GUI editing it.
The writer holds `.dm/lock`, an OS-level exclusive file lock, with
`{"holder": "...", "host": "...", "pid": ...}` written inside for diagnostics.
A second writer is refused (`REJECT` code 2 for sources). Readers (serving,
playback) need no lock; they read only entries listed in `timeline.log`, and
writers append to the log only after the files are complete.

### 7.7 Importing existing data

- **ABR media directories**: usable in place (7.5). `format.json` is created
  with `"coordinate_frame": "unity-zneg"`.
- **PVLink `datamanager.py` recordings** (`<project>/timesteps/NNNNNN/...`):
  converted by an import tool. Each timestep directory's `time.bin` gives the
  time; each payload file becomes an `ITEM` of the matching type, with PVLink
  `MESH` payloads converted to `KeyData` (6.4).

## 8. Hashing

Version hash = **XXH3-128** over the uncompressed:

```
u32 meta_length, meta bytes, u64 data_length, data bytes
```

The DM computes it once, when an item arrives (or when importing), and stores
it in the `.tstep` file and `timeline.log`. Serving only compares stored
hashes. Written as 32 lowercase hex characters in JSON; as 16 raw bytes on the
wire.

Identical data with differently ordered JSON `meta` hashes differently. That
only costs an extra stored copy; correctness is unaffected.

## 9. Client behaviour

Clients must:

1. Decode `ITEM` payloads on a worker thread as they arrive.
2. Apply results to the engine on the main thread in small amounts per frame
   (Unity: `Mesh.AllocateWritableMeshData` filled off-thread,
   `Mesh.ApplyAndDisposeWritableMeshData` on the main thread), building new
   objects **hidden**.
3. On `BATCH_END`, once everything is applied, reveal the new batch and
   remove items not in the `MANIFEST`, in a single frame.
4. Then send `BATCH_ACK`, listing any keys that failed.
5. On disconnect (including the app being paused on Quest), discard
   connection state, reconnect with backoff, and expect a full snapshot.
6. Convert coordinates to the engine's frame (section 4).

ABR specifics: after a batch is revealed, the client calls the equivalent of
`ABREngine.Render()` for impressions whose `KeyData` changed. Loading an ABR
state that names `KeyData` not yet received leaves those impressions pending;
they render when the data arrives.

## 10. Core library boundary

The core is C++ with a flat C API (`extern "C"`), no C++ types across the
boundary. The engines **poll** from their main thread; the core never calls
into engine code from its own threads. Data crosses the boundary as
pointer + length; the caller copies, then releases.

Indicative shape (to be fixed in step 2):

```c
dm_handle*  dm_open_store(const char* path);
dm_handle*  dm_connect(const char* host, uint16_t port, const dm_hello* hello);
int         dm_poll(dm_handle*, dm_event* out);     /* 0 = nothing pending */
void        dm_release(dm_handle*, dm_event*);
int         dm_ack(dm_handle*, uint64_t batch_id, const char** dropped, uint32_t n);
int         dm_play / dm_pause / dm_seek / ...      /* playback control */
void        dm_close(dm_handle*);
```

`dm_open_store` and `dm_connect` give the engine the same event stream, so
in-process playback and networked playback use identical client code.

## 11. Observability

The DM logs connects, disconnects, rejects and errors. It keeps, per client:
queue state, bytes/s, batches sent, timesteps skipped by flow control, and
dropped keys reported. Message types 50–99 are reserved for a management
connection to read these (and later, for the GUI to operate on a running DM).
Not part of protocol 1.0.

## 12. Changes required elsewhere

- **One ParaView plugin replaces `PVLink.py` and `SendToABR.py`.**
  - One connection manager, based on PVLink's: handshake and project, one
    batch per pipeline update, `BATCH_END` from the render-end observer, no
    waiting on clients (the DM acks on store). Connection settings live in
    one place instead of in `PVLinkDomainBoundsFilter`.
  - One sender filter producing `KeyData`: every topology `SendToABR.py`
    handles (points, lines, line strips, triangles, quads), plus voxels.
    Properties: item name, **arrays to send** (default all), colour-by array,
    compute normals.
  - Colormap of the colour-by array and the domain bounds always sent as
    their own items; visibility from the Pipeline Browser eye icon.
  - No z negation (section 4).
- **ABREngine**: replace `SocketDataListener` (server) with the client
  (section 9) via the C# wrapper; remove `MediaDataLoader`, `HttpDataLoader`,
  `ResourcesDataLoader`, `CacheRawDataset` and file-based
  `RawDataset.UpdateTimestep` loading; rename the C# `DataManager` class to
  `DataStore`; z-negation moves into the client.
- **PVLink Unity / Unreal receivers**: become clients of this protocol and
  decode `KeyData` in place of PVLink's mesh payload. They must add **points
  and lines** (including line strips and quads), not just triangles. Unity's
  point and line topologies draw 1-pixel primitives (and points have no size
  control on Quest), so visible points and lines need generated geometry
  (billboards/instancing, ribbons or tubes). Volumes (`Voxels`) deferred.
- **abr_server**: point its `datasets` directory at the store; fix
  `histogram_timesteps` (`api/views.py`), which overwrites instead of
  accumulating per-timestep histograms.
- **`datamanager.py`**: retired once the C++ DM passes the conformance tests.

## 13. Decisions made in this draft that need review

1. **One TCP port for all roles** (9010), instead of PVLink's separate source
   port 9000. The handshake makes a second port unnecessary.
2. **Sources can send `REMOVE`.** The client side needs no remove message
   (snapshots imply deletion), but the store needs to learn that an item is
   gone, and only the source knows.
3. **At most one unacknowledged batch per client.** Simple and bounds
   latency; allowing two in flight would improve throughput on high-latency
   links.
4. **Any client may control playback.** No ownership or permissions in 1.0.
5. **Coordinate frame is ParaView's**, with conversion in each receiver
   (section 4).
6. **Negative times.** ABR's file-name parser splits on `-`, so negative
   times (and exponents) break it. This draft forbids a sign in file names but
   does not say how to name a negative time. Options: shift times so the
   minimum is 0 (recorded in `format.json`), or fix the ABR parser and allow
   `-` (ABREngine no longer reads these files anyway; only abr_server does).
   Note that today's ABR parser also truncates fractional times: it splits
   the file name on `.` first, so `Name-12.5.tstep` reads as time 12. That
   stops mattering once ABREngine reads from the DM, since `dm_time` is
   authoritative.
7. *(Resolved: the sender converts cell data to point data; `KeyData` has
   only point arrays. Per-cell values are interpolated rather than
   flat-shaded.)*
8. **The GUI edits the store directly** through the core, under the project
   lock, not through a running DM.
9. **The store is uncompressed.** Compression is for transfer only in 1.0.
10. **The DM acknowledges sources after writing to disk**, not after an
    `fsync`. A power loss can lose the last few batches; `timeline.log`
    stays consistent.
