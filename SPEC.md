# DataManager Specification

Status: **draft 0.7** (2026-11-03). Protocol version 2.0, store format version 1.

This document defines the DataManager (DM): a data library and playback
server shared by PVLink and ABR. It replaces PVLink's
`DataManager/datamanager.py` and the data loading, caching and socket
listening built into ABREngine.

Section 13 records decisions taken while drafting. Section 14 describes states
and time, protocol 2.0: a connection follows a named state and moves through
time with the other clients of that state. It replaces per-project playback
(5.5) and per-project ABR states (5.8, 6); where sections 1–13 disagree with it,
section 14 is what the code does.

Section 15 gives a DM an upstream: another DM whose data it caches, checks and
fetches only where it differs (its link is built; validation and fetching are
design). Section 16, a design not yet built, shares the placement of the data
in the room between collaborating apps. Section 17, also a design, lets apps
read data on demand and turns a pick in any renderer into an address of the
data picked.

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
- **Client**: follows a state (section 14) and displays the items it asks for,
  from any projects. Unity or Unreal apps.
- **Control**: a connection that saves states and sends time commands but
  displays nothing (abr_server, scripts, a remote panel). Any client may also
  send time commands.
- **DM**: owns the store, the states and each state's clock, and serves clients.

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

**Untimed item.** An item with no timeline: it has one current version (the
latest written wins, no history) and is part of every snapshot, whatever the
time. Used for things that describe the whole project rather than a moment in
it, such as colormaps and VisAssets (section 6), and for data that doesn't
change with time, such as DMLink's static items. A key is either timed or
untimed at any moment; the project's source can switch it (5.8). Untimed items
are written with `PUT` (5.8), not in source batches.

**Snapshot.** The set of `(key, version)` in effect at time *t*, over all items
of a project, timed items at *t* plus every untimed item. A snapshot is
complete: anything not in it does not exist at *t*.

**Batch.** The unit of transfer and display. A batch carries one snapshot,
plus the data for the versions the receiver does not already hold. A client
applies a batch atomically: it shows nothing from a batch until all of it is
ready (section 9).

## 4. Coordinates and units

Data on the wire and in the store is in **ParaView's coordinate frame**:
right-handed, ParaView's units, unmodified. Senders do **not** flip axes or
change winding order.

Each receiver converts to its engine's frame:

- Unity (left-handed, Y-up): negate z; reverse triangle winding. ParaView data is taken to be Z-up: the receiver turns it so ParaView +Z is Unity +Y (up) and ParaView +Y is Unity +Z (a +90 degree turn about x after negating z). A receiver setting shows Y-up data without the turn.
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
u16  type           message type, table in 5.9
u16  flags          bit 0: payload is zstd-compressed (5.0.1)
                    bit 1: payload was 4-byte shuffled before compression
                    bits 2-15: reserved, must be 0
u64  length         payload length in bytes, as sent (after compression)
u8[length] payload
```

A receiver that sees a bad magic number closes the connection.

#### 5.0.1 Compression

Compression applies to the whole payload of one message. It is used only if
both sides announced support in the handshake and the receiver asked for it
(`HELLO` capability bit 1). Senders compress only `ITEM` payloads above a
size threshold (default 64 KiB). Hashes (section 8) are always computed over
the **uncompressed** content.

Scheme: **4-byte byte-shuffle, then zstd level 1.** Shuffling regroups the
payload so that byte 0 of every 4-byte word comes first, then every byte 1,
and so on; a trailing remainder of fewer than 4 bytes is left in place. It
needs no knowledge of the payload layout and is always reversible. All
`KeyData` data is 4-byte values, where shuffling both improves the ratio and
speeds up compression. Measured on ABR sample data (one core, 2019 Intel
i9): 2.47× smaller, 473 MB/s compress, 1.3 GB/s decompress, against 2.31×,
300 MB/s and 800 MB/s for zstd level 1 alone. Expect less on noisy
simulation fields.

The DM compresses each version once and keeps the compressed form, keyed by
hash, for every client that asks for it. The store on disk stays
uncompressed (abr_server reads the `.bin` files directly).

When to ask for compression: clients on Wi-Fi or cellular (Quest, phones)
should; clients on the same machine as the DM should not. Over gigabit
Ethernet it is roughly break-even.

### 5.1 Handshake

The connecting side sends `HELLO` first. Nothing else may be sent before the
reply.

`HELLO` (type 1):
```
u16    protocol_major      2
u16    protocol_minor      0
u8     role                1 = source, 2 = client, 3 = control
u32    capabilities        bit 0: can decode zstd + shuffle (5.0.1)
                           bit 1: wants compressed ITEMs (clients only)
                           bit 2: uses upstream and cache messages (15.7)
                           bit 3 (WELCOME only): answers data access messages (17.5)
string peer_name           free text for logs, e.g. "Quest3-Greg"
string project             source: project to write (required)
                           client/control: unused, ""
string token               access token; "" if none (5.7)
string state               client/control: state to follow ("" = the DM's current state)
                           source: state to create or add this project to ("" = none) (14.3)
```

The DM replies with `WELCOME` or `REJECT`.

`WELCOME` (type 2):
```
u16    protocol_major
u16    protocol_minor
u32    capabilities        DM's capabilities (bit 0 as in HELLO)
u64    session_id
string name                source: the project written; client/control: the state followed
```

`REJECT` (type 3):
```
u16    code                1 = version mismatch, 2 = project locked by another writer,
                           3 = no such project, 4 = bad request,
                           5 = not authorised (5.7)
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
client. When the ack arrives, the DM sends the snapshot at the state's
*current* time. A state's clock does not move until every responding client
has acknowledged the current time (14.5), so in 2.0 a slow client slows the
other clients of its state rather than skipping times.

A client with a batch out and no progress for 2 s is **stalled**: playback at
rate 0 does not wait for it, and it is not sent `PLAYBACK_STATE` until it acks,
when it gets the current state. A client that takes more than 15 s to accept
1 MB is disconnected, whatever it accepts along the way; a large item to a slow
client that is still reading can take as long as it needs. Sending to one client
never delays another. Clients reconnect (section 9).

### 5.5 Playback control

**Protocol 1.0 only.** Replaced in 2.0 by states and time (14.5, 14.6):
`PLAY`, `PAUSE`, `STEP`, `SET_RATE`, `SET_LOOP`, `FOLLOW_LIVE` and
`SELECT_PROJECT` no longer exist, `SEEK` became `MOVE_TO` and `PLAYBACK_STATE`
became `TIME_STATE`. `LIST_PROJECTS` and `PROJECT_LIST` remain. The 1.0
description follows for reference.

Each project being served has one playback position, owned by the DM and
shared by every client watching that project.

Client or control → DM:

| Type | Message | Payload |
|---|---|---|
| 30 | `PLAY` | — |
| 31 | `PAUSE` | — |
| 32 | `SEEK` | `f64 time` |
| 33 | `STEP` | `i32 delta` (±timesteps, over the union of all items' entry times) |
| 34 | `SET_RATE` | `f64 timesteps_per_second` (0 = as fast as the slowest responsive client acks; a client with a batch out and no progress for 2 s is not waited for until it acks) |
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
changes. It always carries the latest values, so several quick changes can
arrive as one, and it can arrive between the frames of a batch. Times are the union of entry times over all items of the project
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

### 5.7 Access and remote clients

Protocol 1.0 has no authentication. `HELLO.token` is reserved: a 1.0 DM
accepts any value. A later minor version may configure the DM with a token
and reject mismatches with `REJECT` code 5; clients that already send a
token will then work unchanged.

Until then, the DM must not be exposed directly to the internet: anyone who
can connect can read every project and control playback. To reach a DM from
outside its network (for example a phone on cellular), use a VPN such as
Tailscale or WireGuard, which also provides a stable address to configure.
Discovery (5.6) does not work across such links; configure the address.

### 5.8 Untimed items

In 2.0, a `VisAsset/<uuid>` key from any connection is written to the store's
VisAssets, shared by every state (14.3); clients and control connections may
write nothing else. Sources may still write untimed items of their project, but
project items under `State/` and `VisAsset/` are no longer served (14.3). The
rest of this section is unchanged.

Any connection (source, client or control) may write the untimed items of the
project it is attached to. Writing does not need the project's writer lock
(7.6): the DM applies writes one at a time, in arrival order, and the last
write of a key wins.

```
PUT             (type 15)   u64 request_id, string key, u32 meta_length, meta,
                            u64 data_length, data
REMOVE_UNTIMED  (type 16)   u64 request_id, string key
PUT_STORED      (type 17)   u64 request_id, u16 status, string reason (if status != 0)
```

`status` 0 means stored (or unchanged: an identical version is a no-op);
1 means refused, for example an invalid key, or a connection with no project.
Like any other change, a stored write makes the DM send each client of the
project a new batch at the current time, with the changed item.

**Switching a key.** A `PUT` to a key with timed entries makes it untimed: its
timeline is dropped. A timed write (in a batch) to an untimed key makes it
timed: its untimed version is dropped. The timeline log keeps both kinds of
line, and on replay the latest kind wins. So a source can change its mind, for
example when a ParaView pipeline gains or loses time.

**No time yet.** While a state has no time (14.9), a client is sent its untimed
items alone, in a batch whose time is NaN, so a project whose items are all
untimed is shown.

### 5.9 Message type summary

| Type | Name | Direction |
|---|---|---|
| 1 | `HELLO` | peer → DM |
| 2 | `WELCOME` | DM → peer |
| 3 | `REJECT` | DM → peer |
| 4 | `ERROR` | either: `u16 code, string reason`; connection stays open |
| 5 | `PING` / 6 `PONG` | either; `u64 nonce` |
| 10–14 | source batch messages | source ↔ DM |
| 20–24 | client batch messages | DM ↔ client |
| 25–27 | `SET_ITEMS`, `GET_TIME_RANGE` → DM; `TIME_RANGE` → peer (14.6) | client/control |
| 32, 39 | `MOVE_TO`, `SWEEP` (14.6) | client/control → DM |
| 38, 41 | `LIST_PROJECTS` → DM; `PROJECT_LIST` → peer | client/control |
| 15–17 | untimed items: `PUT`, `REMOVE_UNTIMED` → DM; `PUT_STORED` → peer (5.8) | any role |
| 40 | `TIME_STATE` (14.6) | DM → client/control |
| 42–49 | states (14.6) | client/control ↔ DM |
| 50–99 | reserved: management/stats (section 11) | |
| 100–105 | upstream and cache: `GET_INDEX`, `INDEX`, `FETCH`, `FETCHED`, `FETCH_DONE`, `HAVE` (15.7) | cached DM ↔ upstream |
| 106–109 | data access: `GET_INFO`, `GET_VALUES` → DM; `INFO`, `VALUES` → client (17.5); clients also use `FETCH` | client ↔ DM |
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
| `VisAsset` | 0 | `{"uuid": ..., "type": ...}` (untimed) | File bundle (6.4). Key `VisAsset/<uuid>` |
| `State` | 1 | `{}` (untimed) | Protocol 1.0 only: key `State/abr`, the ABR state. Not served in 2.0, where states are stored by name (14.3) |

`KeyData` is the only geometry type. Both PVLink and ABR clients read it; ABR
clients ignore `Colormap` items and the `colorBy` hint, because their
appearance comes from the ABR state (`State/abr`) and its VisAssets. PVLink
clients ignore `State` and `VisAsset` items.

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
  "vectorArrayNames": ["Velocity", "Normals"],
  "colorBy": { "array": "Temperature", "colormap": "Colormap/Temperature" }
}
```

- `meshTopology`: ABR's `DataTopology`: 0 Triangles, 2 Quads, 3 Lines,
  4 LineStrip, 5 Points, 100 Voxels.
- `bounds`: in the ParaView frame (section 4), unlike today's `SendToABR.py`,
  which negates the centre's z.
- `dimensions`: voxel counts in x, y, z for `Voxels`; otherwise unused.
- **Normals** are an ordinary vector array named `Normals`, as existing ABR
  data already does. No normals array means the client computes its own.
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
                             (none for Points; see below)
f32[num_points]              one block per scalar array, in scalarArrayNames order
f32[num_points × 3]          one block per vector array, in vectorArrayNames order
```

For `Points`, every point is drawn once and there are no cells: senders write
`num_cells` and `num_cell_indices` as 0. A source that means to show only some
of its points sends only those. Receivers ignore cells on `Points` items, which
recordings made before this rule carry as `[1, i]` for every point.

For `Voxels`, `num_points` is the voxel count (product of `dimensions`),
there are no positions or cells, and arrays are in x-fastest order; the
voxel grid fills `bounds`. Volume rendering is **deferred**: the format is
defined so data can be stored now, but clients need not display it yet.

### 6.3 `Colormap` data

Unchanged from PVLink's colormap payload:

```
u32       name_length, u8[name_length] variable name (UTF-8)
f32       range_min
f32       range_max
i32       num_samples
f32[num_samples × 3]   RGB per sample, 0..1
```

The key is `Colormap/<variable name>`. DMLink writes colormaps untimed: a
ParaView color map applies at every time, and an untimed item colored by it
needs it at every time.

### 6.4 `VisAsset` data

A VisAsset is a directory of files (`artifact.json`, textures, meshes). The
item's data bundles them:

```
u32 file_count
file_count × { string relative_path ('/'-separated), u64 size, u8[size] bytes }
```

Clients unpack a bundle into their VisAsset folder
(`<media>/visassets/<uuid>/` for ABR) and load it from there. `VisAsset`
items are untimed: written once per project, they make a recording playable
with no other source of VisAssets.

### 6.5 Mapping from the current protocols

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
  .states/<name>.json             states (14.3)
  .states/current                 name of the current state
  .visassets/                     VisAssets for every state (14.3), as untimed items (7.5a):
    VisAsset/<uuid>.u.json, .u.bin
    .dm/timeline.log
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

`<t>` in file names is the time in fixed-point decimal with no exponent,
using `.` as the decimal mark and a leading `-` for negative times (e.g.
`12.5`, `0.000125`, `-3.5` giving `Name--3.5.tstep`). The exact float64 time
is `dm_time`, which is authoritative; nothing parses the time from the file
name. The name only needs to be unique and readable.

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
{"t": 12.5, "key": "KeyData/Contour", "hash": "9f...e1", "file": "KeyData/Contour-12.5"}
{"t": 13.0, "key": "KeyData/Contour", "absent": true, "file": "KeyData/Contour-13"}
```

`file` is the entry's path without extension, relative to the project
directory (`.tstep` and `.bin` are appended). It is stored rather than
derived from `t` because imported ABR files are named with rounded times
(`contour-0.111`).

It is the DM's index; the DM never needs to list directories while serving. A
truncated last line (crash during write) is ignored. If `timeline.log` is
missing or damaged, the core rebuilds it from the `.tstep` files, computing
hashes for files that lack `dm_hash`. This also makes any existing ABR media
directory usable as a store.

### 7.5a Untimed items

The current version of an untimed key is stored as `<key>.u.json` (meta, with
`dm_hash`) and `<key>.u.bin` (data), replaced in place by each write. Their
`timeline.log` lines carry `"untimed": true` and no `t`:

```json
{"untimed": true, "key": "State/abr", "hash": "5c...02", "file": "State/abr.u"}
{"untimed": true, "key": "VisAsset/0a1b...", "absent": true, "file": "VisAsset/0a1b....u"}
```

The last line for a key wins. Removing a key deletes its files.

### 7.6 Locking

A project has at most one writer: a connected source, or the GUI editing it.
The writer holds `.dm/lock`, an OS-level exclusive file lock, with
`{"holder": "...", "host": "...", "pid": ...}` written inside for diagnostics.
A second writer is refused (`REJECT` code 2 for sources). Untimed writes (5.8)
do not take this lock. Readers (serving,
playback) need no lock; they read only entries listed in `timeline.log`, and
writers append to the log only after the files are complete.

### 7.7 Importing existing data

- **ABR media directories**: usable in place (7.5). `format.json` is created
  with `"coordinate_frame": "unity-zneg"`. Existing overall `<Name>.json`
  headers are not trusted: the DM regenerates them from the timesteps (7.4).
  (The sample data in `ABRExample/.../GDA/series` has a malformed one, with
  ranges in `vectorArrayNames` and no counts.)
- **PVLink `datamanager.py` recordings** (`<project>/timesteps/NNNNNN/...`):
  converted by an import tool. Each timestep directory's `time.bin` gives the
  time; each payload file becomes an `ITEM` of the matching type, with PVLink
  `MESH` payloads converted to `KeyData` (6.5).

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
5. On disconnect (including the app being paused on Quest or sent to the
   background on a phone), discard connection state, reconnect with
   backoff, and expect a full snapshot.
6. When memory is short (phones especially), refuse items rather than fail:
   skip them and list them in `BATCH_ACK.dropped_keys`.
7. Convert coordinates to the engine's frame (section 4).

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

Build targets: Windows, macOS and Linux as shared libraries; Android
(arm64, for Quest and phones) as a shared library built with the NDK; **iOS
as a static library (`.a`)**, because Unity on iOS cannot load dynamic native
plugins. The Unity C# wrapper therefore imports from `"__Internal"` on iOS
and from the library name elsewhere (selected with `#if UNITY_IOS &&
!UNITY_EDITOR`). Unreal links the core statically on every platform.

## 11. Observability

The DM logs connects, disconnects, rejects and errors. It keeps, per client:
queue state, bytes/s, batches sent, timesteps skipped by flow control, and
dropped keys reported. Message types 50–99 are reserved for a management
connection to read these (and later, for the GUI to operate on a running DM).
Not part of protocol 1.0.

Planned later: a client may ask for a subset of each item's arrays (a
per-client "arrays to send"), so memory-limited clients such as phones
receive less. This needs version tracking per array rather than per item,
so it is deferred.

## 12. Changes required elsewhere

- **One ParaView plugin replaces `PVLink.py` and `SendToABR.py`**
  (`paraview/DMLink.py`). A ParaView session writes one project.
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
  accumulating per-timestep histograms, and its glob `Name*.tstep`, which
  also matches other items whose names start with `Name` (e.g. `Contour2`);
  it should be `Name-*.tstep`.
- **`datamanager.py`**: retired once the C++ DM passes the conformance tests.

## 13. Decisions taken during drafting

Reviewed and accepted 2026-10-13.

1. **One TCP port for all roles** (9010), instead of PVLink's separate source
   port 9000. The handshake makes a second port unnecessary.
2. **Sources can send `REMOVE`.** Clients need no remove message (snapshots
   imply deletion), but the store needs to learn that an item is gone, and
   only the source knows.
3. **At most one unacknowledged batch per client.** Simple and bounds
   latency; two in flight would improve throughput on high-latency links.
4. **Any client may control playback.** No ownership or permissions in 1.0.
5. **Coordinate frame is ParaView's**, with conversion in each receiver
   (section 4).
6. **Negative times are allowed in file names** with a leading `-` (7.3).
   `dm_time` is authoritative, so file names are never parsed.
7. **The sender converts cell data to point data.** `KeyData` has only point
   arrays; per-cell values are interpolated rather than flat-shaded.
8. **The GUI edits the store directly** through the core, under the project
   lock, not through a running DM.
9. **The store is uncompressed.** Compression is for transfer only in 1.0.
10. **The DM acknowledges sources after writing to disk**, not after an
    `fsync`. A power loss can lose the last few batches; `timeline.log`
    stays consistent.
11. **Compression is 4-byte shuffle + zstd level 1**, chosen per client,
    compressed once per version by the DM (5.0.1).
12. **Normals are the vector array named `Normals`**, not a separate field.
13. **`HELLO` carries a token field from 1.0**, ignored until authentication
    is added (5.7).
14. **Untimed items for state and VisAssets** (3, 5.8, 6.4): latest version
    wins, no history; written by any connection with `PUT`, without the
    writer lock; a key is timed or untimed at any moment, and the project's
    source can switch it (5.8). ABR state and
    VisAssets travel with the project, so recordings play anywhere.
    Section 14 plans to replace this for states and VisAssets.

---

## 14. States and time

**Status: implemented** (2026-11-03), protocol version 2.0. 14.10 records
details settled while implementing.

### 14.1 Goals

- A state is independent of where its data is. It references KeyData, which can
  come from several projects.
- A state reaches apps only after it has a name.
- Every connection references a state, and the clients of a state move through time
  together. Clients decide what time to show and how to move through it; the DM
  carries out those requests and keeps the clients of each state in step.

### 14.2 Assumption: one time frame

All datasets used together share one time frame: a time value means the same thing
in each. The DM compares times as plain numbers, and states have no offsets or
scales. Nothing enforces this. abr_server warns when data added to a state has a
time range that doesn't overlap the rest of the state.

### 14.3 States

A state is stored in the DM by name, outside any project.

- **Save As** in abr_server saves the state under a name and makes it the current
  state. Until a state has a name, nothing is sent to apps.
- After Save As, edits go live: each one saves to that name and reaches apps. Save
  As again makes a copy, which becomes current.
- A connection names the state it references. One that names none uses the DM's
  **current state**, the default. Save As moves connections on the default to the new
  state; connections that named a state stay on it.
- A connection can switch states. It gets that state's current time, and only the data
  it doesn't already hold.
- A DM serves any number of states at once, so separate rooms can share a DM.
- VisAssets are stored by UUID outside any project, shared by all states.
- A state's data references are full item addresses, as they are today:
  `Org/Project/KeyData/Name`.
- abr_server's `project` setting goes away. It reads the current state on startup.
- `State/abr` items in existing projects are ignored and not imported.

An app no longer chooses a project. It gets its state from the DM, and requests the
items that state references. It does the same when that state changes.

The DM doesn't read inside a state. A stored state has two parts, used by clients:

```json
{
  "data": ["Org/Project/*"],
  "abr": { }
}
```

- `data`: the items a PVLink app shows, by full address or `Org/Project/*`.
- `abr`: the ABR state, edited through abr_server. It's absent until someone styles it.

**States from ParaView.** DMLink Domain has an optional **State** field. Left empty, it
uses `Institution-Project`. DMLink creates that state if it doesn't exist, adds its
project to `data` if it isn't there, and leaves `abr` alone. A state it creates becomes
current if the DM has none. So a ParaView user who never opens abr_server still has a
state, and PVLink apps can use it.

Store layout additions, with dot names so they can't collide with an `Org`:

```
<store>/
  .states/<name>.json
  .states/current             name of the current state
  .visassets/                 untimed items VisAsset/<uuid> (7.5a)
```

### 14.4 Clients choose their items

A connection is no longer attached to one project for reading. A client declares
the items it wants, by full address, and can change them at any time:

- ABR: the KeyData its current state references, and the Colormap, Bounds and
  Visibility items that go with them.
- PVLink: the `data` list of its state, such as `Org/Project/*`.

`MANIFEST` and `ITEM` keys become full addresses. Per-client tracking (5.4) is
unchanged: the DM sends only what the client doesn't hold. Sources still write one
project under its writer lock (7.6).

### 14.5 Time

The DM holds **one current time per state**, and runs a state's clock only when a client
asks it to. Any client of the state may send a time command, and the latest one wins.
A watch-only setting in an app keeps it from sending any. A slow client only affects
clients of its own state.

| Command | Meaning |
|---|---|
| Move to *t* | Go to time *t* and stop, ending any sweep. Pausing is a move to the current time |
| Sweep *t0*, *t1*, *k*, *j*, *mode* | Go from *t0* to *t1* in *k* even intervals, at up to *j* per second |

Sweep modes at the end of the range: **stop** on the last interval, **loop** back to
*t0*, or **back and forth**. A sweep continues if the client that started it
disconnects, and stops when the state's last client leaves. The state keeps its current
time. `j` = 0 means as fast as the clients can go.

**Every client ready.** The DM doesn't move a state to a new time until every responding
client of that state has acknowledged the current one (5.3). So a slow client slows everyone, and
every interval is shown to every client. This replaces the flow control in 5.4, where
a slow client skips positions.

- A client making no progress for 2 s is **stalled** and isn't waited for, until it
  next acknowledges (as in 5.4).
- A new connection receives the current time and its data. It doesn't count towards
  "every client ready" until it has acknowledged that first batch.

**What an item shows.** An interval needn't match a timestep. At time *t*, an item
shows its nearest earlier timestep. It's hidden before its first timestep, and holds
its last one after that. If nothing changed for a client, it gets the new time with
no items.

**Time range.** A client gives a list of items, and the DM replies with the overall
range and the timesteps that exist. It's the union across the items, worked out on
request, so it's never stale. The time range isn't stored in a state.

**New data.** A write at the current time is sent to clients without any command, as
it is today (5.8). When a source writes a newer time, or the current state changes,
the DM sends a notice and clients decide what to do. To follow live data, a client
responds to the notice with a move to the new time.

### 14.6 Messages

| Type | Name | Direction | Payload |
|---|---|---|---|
| 25 | `SET_ITEMS` | client → DM | `u32 count`, then `count × string` address or `Org/Project/*` |
| 26 | `GET_TIME_RANGE` | client → DM | `u64 request_id, u32 count`, then `count × string` |
| 27 | `TIME_RANGE` | DM → client | `u64 request_id, f64 min, f64 max, u32 count`, then `count × f64` |
| 32 | `MOVE_TO` | client → DM | `f64 time` (was `SEEK`) |
| 39 | `SWEEP` | client → DM | `f64 t0, f64 t1, u32 intervals, f64 per_second, u8 mode` (0 stop, 1 loop, 2 back and forth) |
| 40 | `TIME_STATE` | DM → client | `f64 time, u8 sweeping` (was `PLAYBACK_STATE`). Sent after `WELCOME` and on any change |
| 48 | `SET_STATE` | client → DM | `string name` (empty: the current state). Switches this connection's state. `HELLO` gains the same field |
| 42 | `SAVE_STATE` | client → DM | `u64 request_id, string name`, UTF-8 JSON. Also makes it current |
| 43 | `SET_CURRENT_STATE` | client → DM | `u64 request_id, string name` |
| 44 | `LIST_STATES` | client → DM | — |
| 45 | `STATE_LIST` | DM → client | `string current, u32 count`, then `count × string` |
| 46 | `STATE` | DM → client | `string name`, UTF-8 JSON. This connection's state, sent after `WELCOME` and on any change |
| 47 | `DATA_NOTICE` | DM → client | `f64 newest_time` |
| 49 | `DELETE_STATE` | client → DM | `u64 request_id, string name`. Refused for the current state |

Removed: `PLAY`, `PAUSE`, `STEP`, `SET_RATE`, `SET_LOOP`, `FOLLOW_LIVE`
and `SELECT_PROJECT`. `LIST_PROJECTS` and `PROJECT_LIST` stay, for tools that browse a store. `PUT` (5.8)
writes VisAssets without a project.

Clients and the DM move to 2.0 together. There's no compatibility with 1.0, because
every client is in this repo.

### 14.7 Internal mode

An app with an internal DM (section 10) uses the same calls, and its clock works the
same way. A pre-installed store has to include the states and VisAssets it uses, so
an export copies `.states` and `.visassets` along with the projects.
An internal DM can also have an upstream, which keeps its store current (section 15).

### 14.8 What changes

| Component | Change |
|---|---|
| `dm` and `dmcore` | Sections 14.3–14.6. Store additions. Replaces per-project playback with a clock per state |
| C API and `DMClient` | The new messages. Rebuild the native libraries |
| `dm_probe` | New commands in place of `--play` and `--rate` |
| `abr_server` | Save As, a list of saved states, publishing to the current state, a time-range warning. Removes the `project` setting |
| ABREngine | Follows the current state, requests its items, loads data from several projects, and fits to the combined bounds |
| PVLink, Unity and Unreal | Takes its items from its state's `data`. Replaces `Project` with a state name. Playback calls change |
| `DMLink.py` | A **State** field on DMLink Domain, which creates or updates the state. abr_server's use of it for states changes |
| Examples and user guide | A state name setting, time controls, Save As steps |

### 14.9 Decided while implementing

1. **Time at DM startup.** A state starts with no time, and the DM sends no
   batches for it until it has one. It takes the time the first client to move
   to it was at (Save As, switching state, or the current state changing), or
   else the newest entry time of the items the first client asks for, or else
   the newest time a source writes to a project a client wants. The current
   time isn't saved across restarts.
2. **Combined bounds.** The union of the `Bounds/domain` of the projects a
   client's items come from, in ABR and in PVLink.
3. **Deleting and renaming states.** `DELETE_STATE` (type 49) deletes a state;
   the current state can't be deleted. abr_server offers it. There is no
   rename: Save As under the new name, then delete the old one.
4. **Static items from ParaView.** A DMLink Sender has a Time setting: Auto,
   Timed or Static. Static items are written untimed (5.8): sent once, again
   only when they change, and shown at every time. ParaView doesn't rerun a
   filter whose input doesn't change when the time changes, so as a timed item
   it would exist only from the time it was first written. Auto makes an item
   timed if its input has timesteps or something upstream is animated in
   ParaView's Animation View (or a Python animation cue exists), and static
   otherwise. A script that changes properties itself as it steps the time
   sets Time to Timed.

### 14.10 Implementation notes

- **Replies.** `SAVE_STATE`, `SET_CURRENT_STATE` and `DELETE_STATE` are
  answered with `PUT_STORED` (5.8) carrying their request id. `DELETE_STATE`
  is `u64 request_id, string name`. `GET_TIME_RANGE` for items with no times
  answers `min = max = 0` and no times.
- **State names**: one path part, no `/ \ : * ? " < > |` or control
  characters, not starting with `.` or a space, not ending with `.` or a space,
  at most 128 bytes. They are file names in `.states`.
- **No state yet.** Before any state exists, clients following the current
  state share an unnamed clock, so they can still ask for items and move
  through time together. The first state saved becomes current, and they move
  to it.
- **A missing state.** A connection may name a state that doesn't exist. It
  gets `STATE` with that name and empty JSON, and its content when someone
  saves it.
- **Sources and states.** A source's `HELLO.state` names a state the DM
  creates if needed, with `"<project>/*"` added to its `data` unless an entry
  already starts with `"<project>/"`. It becomes current if the DM has no
  current state. This is the only time the DM reads inside a state.
  DMLink sends `Institution-Project` when DMLink Domain's State is empty.
- **Who paces a state.** A client counts towards "every client ready" once it
  has asked for items and acknowledged a batch from that state, and while it is
  not stalled. Control connections never count.
- **Sweeps.** A stop-mode sweep reports `sweeping = 0` as it reaches its last
  interval. A sweep with `t0 = t1` or no intervals is a move to `t0`. With no
  client to wait for and `per_second = 0`, a sweep advances every 0.25 s.
- **Retired project items.** Items under `State/` and `VisAsset/` in a project
  are never served.
- **Clients.** ABR asks for the KeyData its ABR state names, each with its
  `Visibility` item and its project's `Bounds/domain`, and for the VisAssets the
  state uses from files: those named by data impression inputs and by
  gradients. It uses the ABR state of its DataManager state, or else one the
  app loaded itself. PVLink (Unity and Unreal) asks for its state's `data` list.
  Both name colormaps by project and variable, and follow live data by moving
  to the time in a `DATA_NOTICE` unless told not to.
- **abr_server** follows the current state over one control connection,
  loads its `abr` part when it changes, and saves each edit to it once it has a
  name. Save As keeps the state's `data`; a state with none gets
  `"<project>/*"` for each project its ABR state uses.

## 15. Upstream and cache

**Status:** step 2 of 15.9 (the link with write-through) implemented
2026-11-11, with listing and switching states (15.2a), status (15.6) and loop
refusal; validation, background fetching and the size cap are design.
Until validation (15.3), a link records each item at the time of the batch that
brought it, so the cache holds the times that were looked at, not the
upstream's whole timeline, and a `GET_TIME_RANGE` answered offline lists only
those.

### 15.1 Goals

- An app with an internal DM (14.7) can also have an **upstream**: another DM
  that holds the authoritative data. The internal DM keeps a copy, its
  **cache**, in its own store.
- The cache is always checked against the upstream when it can be reached, so
  an app never shows data that has since changed upstream, such as timesteps
  ParaView sent again with different coloring.
- Only what differs is transferred. Datasets of many GB are expected, and a
  headset fetches over Wi-Fi at tens of MB/s, so re-sending a whole dataset at
  each start isn't acceptable.
- With no upstream reachable, the app shows its cache, and says that it may be
  out of date.
- Any DM can have an upstream, `dm` included (`dm --upstream host:port`), so
  DMs can be chained: a desktop DM caching from one at a remote site, and
  headsets caching from the desktop.

The upstream is always right. A DM never writes data of its own into a cache,
so there is nothing to reconcile.

### 15.2 The link

The cached DM connects to its upstream as a **client** for each state its own
clients follow, following the same state name (or, for clients on the default,
the upstream's current state). Each such connection is a **link**; a DM with
clients of two states has two links, and closes one when the last client of
its state leaves or switches away (15.2a). Over a link it:

1. validates its cache (15.3),
2. receives live changes, as any client does (5.3), and stores them,
3. fetches what its cache lacks, in the background (15.4).

Its own clients keep talking to it, never to the upstream. They see one store
and one event stream whether the link is up or not.

**Time.** While the link is up, the upstream's clock is the state's clock: the
cached DM forwards its clients' `MOVE_TO` and `SWEEP` upstream and applies the
upstream's `TIME_STATE`, so every app following the state, cached or not, moves
together. While the link is down, the cached DM runs the clock itself (14.5).
When the link comes back, the upstream's time wins.

**States.** The upstream's `STATE` for the followed state replaces the cached
one, and the upstream's current state becomes the cached DM's current state.
A DM with an upstream forwards edits to states up rather than making them
itself (15.2a).

### 15.2a Chains

A DM's upstream may have an upstream of its own. The DM at the top, with none,
is the **root**; it holds the authoritative data. Everything in this section
applies at each link, with these rules so that a chain behaves like one DM:

- **Requests go up.** A DM answering `GET_INDEX` or `FETCH` (15.7) while its own
  link is up first brings the requested items up to date with its upstream,
  fetching what it lacks or holds stale, then answers. So a request from the
  bottom of a chain reaches the root when it needs to, and each DM on the way
  keeps a copy. With its link down, a DM answers from its cache and marks the
  answer stale.
- **Changes come down.** Each link is an ordinary client of the DM above, so
  live batches, `STATE` and `DATA_NOTICE` travel down the chain, and each DM
  stores them before passing them on.
- **Time goes to the root.** `MOVE_TO` and `SWEEP` are forwarded up to the root,
  whose clock is the state's clock everywhere; `TIME_STATE` comes back down. A
  part of the chain cut off from the root runs the clock of its topmost
  connected DM until it reconnects, when the root's time wins.
- **Writes go to the root.** A DM with an upstream forwards state edits
  (`SAVE_STATE`, `SET_CURRENT_STATE`, `DELETE_STATE`, `PUT` of VisAssets) up,
  and receives the result back down like any other change. It refuses sources,
  with a `REJECT` naming its upstream, so data never exists below the root
  without existing at the root.
- **Listing goes to the root.** While its link is up, a DM answers
  `LIST_STATES` by asking its upstream and relaying the answer, so an app at the
  bottom of a chain sees every state the root has. With its link down, it
  answers from its own `.states/`, and marks each state with how much of it the
  cache holds (15.7), so an app can show which states work offline.
- **Switching pulls a state down.** When a client sends `SET_STATE` for a state
  the DM has no link for, the DM opens one, which does the same at the DM above
  if it has none, up to the root. The client gets the state and its current time
  once they arrive, and the cache fills as in 15.4. With the link down, a DM
  switches to a state only if it holds it; otherwise it answers with a `STATE`
  whose JSON is empty, as for an unknown state.
- **Status covers the chain** (15.6). A DM is current only if every DM above it
  is: each link reports its own status down, and a DM reports the worst of its
  own and its upstream's, with the name of the DM that is offline and since when.
- **No loops.** Every DM has a random id, kept in its store. A link's `HELLO`
  carries the ids of the DMs below it, and the upstream's `WELCOME` the ids above
  it. A DM refuses a link that would put its own id on both sides.

### 15.2b Deleted projects and states

Removals inside a project reach a cache through batches (15.3, 5.8). A project
or state deleted outright (its directory and `.states` file removed while the
DM was stopped, to start a store afresh) is never mentioned again, so the
cache has to notice on its own:

- A cache records, in `<store>/.dm-cache.json`, each project it writes and
  each state it stores, with the id of the root they came from.
- When its default link comes up, it asks for the upstream's `LIST_PROJECTS`
  and `LIST_STATES`, and every `STATE_LIST` it relays is checked the same way.
  Projects and states recorded from this root that the root no longer lists
  are removed from the cache: the project's directory, the state's file, and
  `current` if it named that state. Clients then get a batch without those
  items, and clients of the removed state an empty `STATE`.
- Only a root's lists are complete, so a link whose upstream has an upstream
  of its own prunes nothing.
- Anything not recorded is never removed: data cached from another root (one
  store can serve several apps, each caching a different DataManager), data
  cached before this rule, and data from a root whose id changed (its
  `.dm-id` was deleted). Clearing those is done by hand.

### 15.3 Validation

The cached DM validates the items it **cares about**: every item its clients
have asked for (`SET_ITEMS`, 14.4) and the followed state's `data` list, so a
cache can be filled before an app asks.

It asks the upstream for an **index** of those items: every timeline entry
(7.5), with its time and hash, and every untimed version (7.5a). It compares it
with its own:

| Upstream | Cache | Action |
|---|---|---|
| entry at *t*, hash *h* | entry at *t*, hash *h* | current; nothing to do |
| entry at *t*, hash *h* | entry at *t*, other hash, or none | fetch it |
| no entry at *t* | entry at *t* | remove it |
| absent entry at *t* | anything else at *t* | record the absent entry |

Untimed items compare their one current version the same way. Entries are
matched by key and exact time (`dm_time`, 7.3), so a timestep sent again at the
same time with new content shows up as a new hash.

Until an entry is current, the cached DM still serves its cached version, and
reports the item as **stale** (15.6). A removed entry is removed at once.

A **digest** per project avoids most of the index: the hash of the project's
timeline, in log order. The cached DM sends the digest it last validated, and
an unchanged project answers with nothing but `unchanged`.

### 15.4 Fetching

Items are fetched by key and hash, and stored exactly as a source write would
store them (5.2, 7.3), so a cache is an ordinary store that any DM can serve or
copy.

Order:
1. The snapshot at the state's current time, so the app shows current data
   first.
2. Then timesteps by distance from the current time, ahead of a sweep's
   direction before behind it.
3. Then anything else.

The upstream already sends the link the snapshot at the current time as an
ordinary batch (5.3). To keep it from resending what the cache holds, the link
first tells the upstream what it has, which seeds the upstream's per-client map
(5.4). So a validated cache costs one index exchange, and an unchanged dataset
transfers nothing.

Background fetches yield to live batches. A fetch in progress isn't restarted
when the time moves; it's re-ordered.

### 15.5 Size

A cache has a size cap, set when the DM opens it. Over the cap, the DM drops the
timesteps of other states first, then those furthest from the current time. A
dropped entry leaves the timeline and is fetched again when needed. Entries at
the current time of a followed state are never dropped.

A state can be **pinned**: fully fetched and never dropped, for taking a headset
somewhere with no network.

Only the items for the current time are read into memory. A cache of many GB
needs disk space, not RAM.

### 15.6 Status

The cached DM reports, as a new event, to its own clients:

- `online`: link up, cache current.
- `syncing`: link up; items stale or missing, with counts and bytes to go.
- `offline`: no link; when it was last current, and how many items were stale
  then.

Apps show it, so stale data is never mistaken for current data.

### 15.7 Messages

| Type | Name | Direction | Payload |
|---|---|---|---|
| 100 | `GET_INDEX` | client → DM | `u64 request_id, u32 count`, then `count × string` address or `Org/Project/*`, then `u32 n`, then `n × { string project, u8[16] digest }` |
| 101 | `INDEX` | DM → client | `u64 request_id, u32 count`, then `count × { string key, u8 kind, f64 time, u8[16] hash }`, then `u32 n`, then `n × { string project, u8 unchanged, u8[16] digest }`. `kind`: 0 timed, 1 absent, 2 untimed |
| 102 | `FETCH` | client → DM | `u64 request_id, u32 count`, then `count × { string key, f64 time, u8[16] hash }` (time NaN for untimed) |
| 103 | `FETCHED` | DM → client | `u64 request_id, string key, f64 time`, then as `ITEM` (22) from the hash on; one per item found, then `FETCH_DONE` |
| 104 | `FETCH_DONE` | DM → client | `u64 request_id, u32 missing`, then `missing × { string key, f64 time }`, no longer upstream |
| 105 | `HAVE` | client → DM | `u32 count`, then `count × { string key, u8[16] hash }`. Seeds this connection's per-client map (5.4) |
| 50 | `UPSTREAM_STATUS` | DM → client | `u8 status, string offline, f64 since`: status 0 online, 1 syncing, 2 offline; the DM that can't be reached and when it last was (Unix seconds, 0 never). Sent by a DM with an upstream after `WELCOME` and on any change (15.6) |

They take a new range, so they don't reuse 1.0's numbers (5.5).
`HELLO` and `WELCOME` gain a final `u32 count`, then `count × u8[16]` DM ids:
in `HELLO`, the linking DM and those below it; in `WELCOME`, the upstream and
those above it (15.2a). Peers that aren't DMs send none.
`STATE_LIST` gains a final `count × u8`, one per name: 0 not held, 1 partly
held, 2 fully held, 3 pinned (15.5). A DM without an upstream sends 2 for every
state; one whose link is up relays its upstream's list with its own values.
`HELLO` capability bit 2 marks a client that can use these, so an upstream
without them is still usable: the link then receives batches only, and
validation and fetching fall back to whatever batches carry.

### 15.8 API

`dm_open_store` gains a variant with an upstream: a host and port, or "" for
discovery, and a size cap. The upstream is optional; with none, it behaves as
14.7. Unity's `DMClient.OpenStore` takes the same options. `dm` gains
`--upstream host:port` and `--cache-cap SIZE`.

### 15.9 Order of work

1. **Measure.** A synthetic store of a few GB over many timesteps, served by an
   internal DM on a Quest: memory, load time per timestep, rendering. Large data
   may need reading items without copying them, or lighter versions of
   KeyData for headsets, before caching matters.
2. **The link with write-through**: store what arrives, follow the upstream's
   state and time, fall back to the cache when offline, report status. A link
   per followed state; `LIST_STATES` and `SET_STATE` forwarded as in 15.2a.
3. **Validation and `HAVE`**: index, digests, removing stale entries, skipping
   what's held.
4. **Background fetching** in time order.
5. **Size cap, dropping and pinning.**

### 15.10 Open questions

- **Several apps, one cache.** On Quest the examples share
  `/sdcard/DataManager/store`. Two apps open on it at once would each run a
  link and write to it. Only one runs at a time on a headset; elsewhere a
  second opener should serve the cache without a link.
- **Discovery for the link.** An app with a cache can show data at once, so it
  can look for an upstream for longer, and keep looking, without delaying
  anything.
- **Naming a discovered upstream.** With discovery, `UPSTREAM_STATUS` names
  the upstream "discovery", so apps can only say "the DataManager can't be
  found". It should name the last DataManager found (`host:port`, marked as
  found by discovery), which tells a lab which machine went away. Discovery
  stays the right default: a DataManager restarted on another machine is
  found again by itself. Due with the next change to the core, since it
  means rebuilding the prebuilt libraries.
- **More than one DataManager on a network.** Discovery takes the first one
  heard, so a headset could link to the wrong one; a room code naming the
  address avoids it.
- **Projects without a state.** A cache filled through a state holds only that
  state's items. Copying whole projects, as a store export does, could be a
  separate request.

## 16. Shared spatial state

**Status: design** (2026-11-16). Not implemented.

### 16.1 Goals

- Several apps viewing a state together, such as headsets running PVAR or
  ABRAR in one room, share **where the data is**: its position, orientation and
  scale in the room. When one person moves the data, everyone sees it move.
- What is shared is the placement of the **computational space**, the
  coordinate system the data is in, not individual visualizations. Moving the
  space moves everything shown in it.
- Nothing new is needed for the room itself: the Locator (the AprilTags
  package) already gives every device the same room frame.
- The DM doesn't interpret what it shares. It distributes small named values,
  as it distributes a state's time (14.5).
- No geometry or data is synchronized, and the data's own coordinates are
  unchanged.

### 16.2 Shared values

A state holds any number of **shared values**: a name, and a value that is
UTF-8 JSON, normally under 1 KB. The DM keeps the latest value of each in
memory, and doesn't read inside it.

- **Delivery.** A client of the state is sent every value of the state when
  it attaches to it (after `STATE`), and each value again whenever it changes.
  As with `TIME_STATE`, a client is sent only the latest value of each name:
  a slow client skips intermediate values instead of queuing them, and never
  holds up other clients.
- **Updates.** Any client may set a value, unless another client holds its
  lease (16.3). The latest update wins.
- **Persistence.** The DM writes a state's values to
  `.states/<name>.values.json` (a JSON object, name to value) when a lease is
  released or expires, and when a value is set with no lease, at most once a
  second. It isn't part of the state's document, so saving a state
  (`SAVE_STATE`, from abr_server for example) never overwrites it, and a value
  changing never resends the state. A DM loads them when it first serves the
  state, so values survive a restart and reach clients that join later.
- **Deleting a state** deletes its values.

Values are not timed: a placement is the same at every time of the state.

### 16.3 Leases

Moving the data is one person at a time. A client asks the DM for a value's
**lease** before changing it continuously, and gives it back when done.

- `ACQUIRE` is granted when nobody holds the lease, or when the asker already
  does. Otherwise it is refused with the holder's peer name, so the app can
  say who is moving the data.
- While a client holds the lease, `SET_VALUE` for that name from other
  clients is refused (`ERROR`).
- `RELEASE` ends it. So does the holder disconnecting, and **5 s** with no
  `SET_VALUE` or `ACQUIRE` from the holder: a Quest taken off goes to sleep
  mid-gesture, and must not keep the space locked.
- Every `VALUE` names the current holder ("" for none), and the DM sends the
  value again when the holder changes, so every app can show who is moving
  the data.
- A value set without a lease is a one-off change, such as "put it back where
  it was", from a desktop app or a script.

### 16.4 Computational spaces

A **space** is a shared value named `space/<name>`. A state's main space is
`space/default`; a state that shows several independent things (two
simulations side by side, say) can name more.

```json
{ "position": [-2.0, 1.4, -2.0], "rotation": [0, 0, 0, 1], "scale": [0.5, 0.5, 0.5] }
```

- **Room frame.** Position, rotation (a quaternion, x y z w) and scale are in
  the room frame of the Locator: meters, origin at the first surveyed tag's
  center, +y up (AprilTags README). Each device's `RoomAnchor` maps that frame
  into its own scene, so the value is the same for everyone and no app
  converts coordinates.
- **What it places.** The object that places the data in each renderer:
  PVLink's `SimContainer` (the `MeshReceiver`'s object), ABR's engine object
  (`ABR` in ABRAR). In PVAR and ABRAR these are children of the room anchor,
  so their local transform is the room-frame transform.
- **Same placement, same data position.** If PVLink and ABR apps share a
  space, the same data point must land in the same place in both. PVLink fits
  the data's longest side to its container; ABR fits the data's bounds to
  -1..1 (with ABRAR's object at scale 0.5). Before PVAR and ABRAR share a
  space, the two fits are checked against each other, and one convention is
  chosen if they differ.
- **No room.** Apps without the Locator (the DataManager examples, the Editor)
  can ignore spaces, or treat their scene origin as the room.

### 16.5 Updates while moving

- The holder sends the value **continuously while moving**, at most **20 per
  second**, and once more with `final` set when the gesture ends, just before
  `RELEASE`.
- Receivers **ease** toward each new value over about 0.1 s, as `RoomAnchor`
  eases room corrections, so updates at 20 Hz look smooth at 72 fps.
- The holder applies its own movement directly, without waiting for the DM.

Time and space are kept apart because they behave differently: time is paced
by every client (14.5) and moves in steps; a space moves smoothly and is never
waited for.

### 16.6 Chains

With an upstream (15.2a), value changes go up and values come down, as time
does:

- `SET_VALUE`, `ACQUIRE` and `RELEASE` are forwarded up the link for the
  state to the root, which holds the leases. `VALUE` comes back down, and each
  DM keeps the latest values (and writes them to its store) as it passes them
  on.
- **Offline**, a cached DM keeps its own values and leases, so its apps can
  still move the data. When the link returns, the root's values win, as the
  root's time does.

### 16.7 Messages

| Type | Name | Direction | Payload |
|---|---|---|---|
| 51 | `SET_VALUE` | client → DM | `string name, u8 final`, UTF-8 JSON value |
| 52 | `VALUE` | DM → client | `string name, string holder` ("" for none), UTF-8 JSON value. Sent after `STATE` for each value, and on any change of value or holder |
| 53 | `ACQUIRE` | client → DM | `u64 request_id, string name`. Replied with `PUT_STORED` (0 granted; 1 refused, reason naming the holder) |
| 54 | `RELEASE` | client → DM | `string name` |

Clients that don't know these ignore `VALUE` (5.1), so they don't need a new
capability bit. A DM that doesn't know them ignores the other three, and the
app shows the data where its scene puts it.

### 16.8 API

- C API: `dm_set_value(c, name, json, final)`,
  `dm_acquire(c, name)` (a request id, answered by `DM_EV_PUT_STORED`),
  `dm_release(c, name)`, and the event `DM_EV_VALUE` (key: name, message:
  holder, meta: JSON).
- Unity, `DMClient`: `SetValue`, `Acquire`, `Release`, and the event
  `ValueChanged(name, json, holder)`.
- Unity, a reusable **`DMSharedTransform`** component in the DataManager
  package. Put on the placement object, it keeps that object's local transform
  and a space in step: it applies incoming values (easing), and while its
  `Moving` flag is set it holds the lease and sends updates. It is given the
  `DMClient` to use (PVLink: `MeshReceiver.Client`; ABR:
  `ABREngine.DataSource.Client`), so neither renderer depends on the other.
- **Moving the data** is the app's: PVAR and ABRAR would add controller grabs
  (one hand moves and turns, two hands scale), setting `Moving` while a grab
  lasts.

### 16.9 Order of work

1. **DM:** values per state, leases, delivery, persistence, chain forwarding;
   tests with two clients and with a chain.
2. **C API and `DMClient`**; the prebuilt libraries rebuilt.
3. **`DMSharedTransform`**, tried first with a desktop app moving a space and a
   headset following it.
4. **Controller grabs** in PVAR and ABRAR.
5. **PVLink and ABR fits** checked against each other (16.4), before the two
   share a space.

### 16.10 Open questions

- **Who may move the data.** Anyone with the app, for now. A presenter-only
  mode, where only some clients may acquire, could be a role in `HELLO`.
- **Taking over.** A lease ends only by release, disconnection or the 5 s
  timeout. A forced takeover ("let me show you") may be wanted.
- **Undo.** Values keep only the latest; "put it back" needs the earlier value,
  which an app could remember.

## 17. Data access and picking

**Status: design** (2026-11-30). Steps 1 to 5 of 17.8 are built
(2026-11-30): a DM answers `GET_INFO` and `GET_VALUES` from its store, for
networked and in-process clients, and sets `WELCOME` capability bit 3; the C
API (`dm_get_info`, `dm_get_values`), `DMClient` and the shared picking types
are in place, PVLink's `MeshReceiver` and ABR's `ABRPickSource` are pick
sources, and ABR keeps only the arrays it uses (17.7). `dm_fetch`
waits for `FETCH` (step 6). The rest is design.

### 17.1 Goals

- App code can **read data from a DM on demand**, not only receive what
  batches push: find out what arrays an item has, and read their values.
- A **pick** in any renderer (PVLink, ABR) gives a **data address** (17.2):
  which item, which version, and which point, line or cell. Both renderers
  give the same address for the same data, in the terms of the `KeyData` as
  stored, never of a renderer's meshes.
- **One pick handler works in every app.** Picking and its handlers live in
  the DataManager package, not in a renderer, and handlers read values from
  the DM, not from a renderer's memory. A handler written for a PVLink app
  runs unchanged in an ABR app, and in an app showing both.
- **Reading little costs little.** The values of a few arrays at a few points
  cost bytes, not the whole item: a streamline item can be 27 MB per
  timestep.
- **One API everywhere**: a client connected to a DM, an internal DM (14.7)
  and a cache (15) answer the same requests.
- **Read-only.** Nothing here changes data.

### 17.2 Data addresses

A data address names one element of one version of one item:

| Field | Meaning |
|---|---|
| `key` | The item's full address, `Org/Project/KeyData/Name` |
| `time` | The time of the batch the pick was made in (NaN for an untimed item) |
| `hash` | The version's hash, from that batch's `MANIFEST` (5.3) |
| `kind` | `point`, `line` or `cell` |
| `point` | The point: the one picked (`point`), the nearest point of the line to the hit (`line`), or the nearest of `points` (`cell`) |
| `cell` | `line`: the polyline's index in the item's cells (6.2); `cell`: the polygon's index |
| `points`, `weights` | `cell` only: the three points of the triangle hit (a polygon's fan triangle) and the hit's barycentric weights on them |

- **Indices are the stored ones**: `point` indexes positions and arrays in the
  order of 6.2, and `cell` counts cells in their stored order. A renderer that
  splits, renumbers or expands geometry (PVLink's chunks, tubes and sprites;
  ABR's per-line objects) maps back before it reports a pick (17.6).
- **The value at a surface hit** is the arrays at `points` combined with
  `weights`. Every array is a point array (6.1), so this is exact for what was
  stored.
- **An address is valid for its version.** Point and cell counts can change
  from one time to the next, so point 10 at one time is not point 10 at the
  next. Following a particle through time needs an ID array in the data (an
  ordinary scalar array such as `ParticleId`, written by the source), which the
  app reads like any other array. Streamlines from ParaView carry `SeedIds`.

### 17.3 Reading data

Three requests, from the cheapest:

1. **Info**: the version's header (6.1) and its data length. This is how an
   app discovers an item's topology, counts, bounds, and its array names and
   ranges, without transferring data.
2. **Values**: given arrays and points, their values. Points are given as a
   list of point indices, as a list of cells, which selects every point of
   those cells in order (all the points of one streamline, say), or as all
   points (whole arrays, as 17.7 needs). The reply lists the point indices it
   used, except for all points. The pseudo-array `@position` gives positions, in
   the ParaView frame (section 4).
3. **Fetch**: the whole item, decoded as a batch's `ITEM` is. This is 15.7's
   `FETCH`, which caches use too.

**Which version.** Every request names a key and a time, and may name a hash.
The DM resolves the version in effect at that time, as a snapshot does
(section 3; NaN for an untimed item). If a hash is given and the version found
has another one, the answer is `changed` and carries no data, so an app never
reads values from a version other than the one picked (for example after
ParaView sent that timestep again). An all-zero hash means "whatever is in
effect".

**What can be read.** Any item the DM holds, in any project, not only the
items of the state a client follows. This matches 5.7: anyone who can connect
can read every project.

**Size.** A `VALUES` reply is capped at 64 MiB; a larger request is refused
(`bad request`), and the app fetches the item instead.

**Statuses**, per item answered:

| Code | Meaning |
|---|---|
| 0 | OK |
| 1 | No such item |
| 2 | The item is absent at that time |
| 3 | `changed`: the version in effect has another hash |
| 4 | Not held: a cache without that version and with its link down (17.4) |
| 5 | Bad request: unknown array, an index out of range, or a reply too large |

### 17.4 Internal DMs, caches and chains

- **Internal** (14.7): the in-process DM answers from its store.
- **Cache** (15): answered from the cache when it holds the version asked for.
  Otherwise, with its link up, the request goes up (15.2a) and the answer comes
  back down. A fetched item is stored in the cache, as background fetching
  would store it (15.4); info and values answers aren't, since they're partial.
  With its link down, a cache answers from what it holds, and `not held` for
  the rest.
- A cache holding another version than the hash asked for treats it as not
  held and asks its upstream, so a pick made against current data is answered
  from current data.
- A cache also answers `not held` for an item absent at the time asked: its
  timeline records the times its clients looked at (15), so it can't tell
  absent from never fetched.
- Until forwarding up is built (17.8 step 6), a cache answers from what it
  holds with its link up too, and `not held` for the rest.

### 17.5 Messages

| Type | Name | Direction | Payload |
|---|---|---|---|
| 106 | `GET_INFO` | client → DM | `u64 request_id, u32 count`, then `count × { string key, f64 time, u8[16] hash }` |
| 107 | `INFO` | DM → client | `u64 request_id, u32 count`, then `count × { string key, f64 time, u8 status, u8[16] hash, u64 data_length, string meta }`, in the order asked. `hash`, `data_length` and `meta` are the version found: zero and empty unless status is 0 |
| 108 | `GET_VALUES` | client → DM | `u64 request_id, string key, f64 time, u8[16] hash, u32 n_arrays`, then `n_arrays × string` array name, then `u8 select` (0 points, 1 cells, 2 all points), `u32 n`, then `n × u32` point or cell indices (none for 2) |
| 109 | `VALUES` | DM → client | `u64 request_id, u8 status, u8[16] hash, u8 all, u32 n_points`, then `n_points × u32` point indices unless `all`, then `u32 n_arrays`, then for each array as asked: `string name, u8 components` (1 or 3), `f32[n_points × components]`. With a status other than 0, the hash is zero, `all` 0 and both counts 0 |
| 102–104 | `FETCH`, `FETCHED`, `FETCH_DONE` | as 15.7 | An all-zero hash in `FETCH` means the version in effect at `time` |

A DM that answers these sets `WELCOME` capability bit 3. Clients send them only
to such a DM; the API refuses at once otherwise. They are additive (5.1), so
protocol 2.0 peers that don't know them are unaffected.

### 17.6 API

**C**, alongside 10 and 16.8 (indicative):

```c
uint64_t dm_get_info(dm_client*, const char* const* keys, const double* times,
                     const uint8_t* hashes /* n × 16, or NULL */, uint32_t n);
uint64_t dm_get_values(dm_client*, const char* key, double time, const uint8_t* hash,
                       const char* const* arrays, uint32_t n_arrays,
                       int select_cells, const uint32_t* indices, uint32_t n);
uint64_t dm_fetch(dm_client*, const char* const* keys, const double* times,
                  const uint8_t* hashes, uint32_t n);   /* with FETCH, step 6 */
```

As built, `dm_get_info` and `dm_get_values` return 0 when the DM's `WELCOME`
lacked bit 3. `dm_event` gained `point_count`, `points`, `components` and
`values`, after `internal_` so earlier fields keep their offsets; it is 168
bytes on 64-bit targets. Copies of `dm.h` (the Unreal plugin's) must be
updated with the libraries, since `dm_poll` fills a whole `dm_event`.

Each returns a request id (0 if refused) answered by events: `DM_EV_INFO` (one
per item: key, time, code = status, hash, meta, `data_length`),
`DM_EV_VALUES` (code = status, hash; the point indices and the arrays' names,
components and floats), and `DM_EV_FETCHED` / `DM_EV_FETCH_DONE` (as
`DM_EV_ITEM`, then the keys not found). `dm_event` grows by the fields these
need; `dm_event_size` lets wrappers check.

**Unity**, `DMClient`:

- `GetInfo(key, time, hash)`, `GetValues(address or key/time/hash, arrays,
  points or cells)` and `Fetch(key, time, hash)`, each returning a request id
  answered by an event (`InfoReceived`, `ValuesReceived`, `ItemFetched`), and
  `Task` versions (`GetInfoAsync`, ...) that complete on the main thread, in
  `Dispatch`.
- `DMItemInfo`: status, hash, data length, and the parsed header: topology,
  point and cell counts, bounds, and each array's name, components and range.
- `DMValues`: status, the point indices, and per array its name, components
  and values.
- `DMDataAddress`: the fields of 17.2.

**Picking**, in the DataManager package, shared by every renderer:

```csharp
public enum DMPickKind { Point, Line, Cell }

public struct DMDataAddress            // 17.2
{
    public string Key; public double Time; public Hash128 Hash;
    public DMPickKind Kind;
    public int Point;                  // the point picked, or nearest the hit
    public int Cell;                   // Line, Cell
    public int[] Points;               // Cell: the triangle's three points
    public float[] Weights;            // Cell: barycentric weights on them
}

public struct DMPick
{
    public DMDataAddress Address;
    public Vector3 WorldPoint;
    public float Distance;             // along the ray
    public DMClient Client;            // to read from (PVLink: MeshReceiver.Client;
                                       // ABR: ABREngine.DataSource.Client)
    public IDMPickSource Source;       // the renderer picked, for highlighting
}

public interface IDMPickSource         // implemented by each renderer
{
    bool PickingEnabled { get; }       // e.g. colliders built
    bool Raycast(Ray ray, out DMPick pick);
    void SetHighlight(DMDataAddress address, bool on);
    bool IsHighlighted(DMDataAddress address);
    void ClearHighlights();
}

public abstract class DMPickHandler : MonoBehaviour
{
    public abstract void OnPick(DMPick pick);
}
```

- **`DMPicker`** is a component that casts a ray, from the mouse by default or
  from any `Ray` given to `Pick(ray)` (a controller's, in PVAR and ABRAR). It
  asks every enabled `IDMPickSource` in the scene, takes the nearest hit, and
  calls `OnPick` on its handlers: a list of GameObjects set in the Inspector
  (each one's `DMPickHandler` components), handlers added from code
  (`AddHandler`), and the C# event `Picked`. With PVLink and ABR in one scene,
  whichever is in front is picked.
- **Handlers are called on the main thread**, at once, with the address. They
  read values themselves (17.3), so a handler may be `async`; the pick doesn't
  wait for it.
- **Highlighting** is the handler's choice, through `pick.Source.SetHighlight`.
  A renderer highlights the smallest thing it can: a point (a PVLink sprite,
  an ABR glyph), a line, or else the whole item (a surface).
- **Sources** cast rays that hit either side of a surface
  (`Physics.queriesHitBackfaces`), since surfaces are drawn two-sided, and
  ignore colliders that aren't theirs, and items that are hidden. A non-data
  object in front of the data doesn't block a pick.
- `ABRPicker` and `ABRPickHandler` stay for existing scenes, unchanged
  apart from hitting either side of surfaces, and are marked obsolete.

A handler that reports every array's value at a pick, the same in any app:

```csharp
public class ReportValues : DMPickHandler
{
    public override async void OnPick(DMPick pick)
    {
        var a = pick.Address;
        var info = await pick.Client.GetInfoAsync(a.Key, a.Time, a.Hash);
        if (info.Status != DMStatus.OK) return;

        // A surface hit blends the triangle's three points; anything else is one point.
        int[] points = a.Kind == DMPickKind.Cell ? a.Points : new[] { a.Point };
        float[] weights = a.Kind == DMPickKind.Cell ? a.Weights : new[] { 1f };
        var values = await pick.Client.GetValuesAsync(a, info.ArrayNames, points);
        if (values.Status != DMStatus.OK) return;

        foreach (var arr in values.Arrays)
        {
            var v = new float[arr.Components];
            for (int i = 0; i < points.Length; i++)
                for (int c = 0; c < arr.Components; c++)
                    v[c] += weights[i] * arr.Values[i * arr.Components + c];
            Debug.Log($"{arr.Name} = {string.Join(", ", v)}");
        }
        pick.Source.SetHighlight(a, true);
    }
}
```

**Renderers** implement `IDMPickSource`, turning a ray into an address in
stored indices:

- **PVLink** (`MeshReceiver`):
  - **Points** are picked by a ray-to-point test over the item's positions,
    kept while picking is on (12 bytes a point), with no colliders. The nearest
    point whose drawn sphere the ray passes through wins.
  - **Lines** stay one mesh (tubes); their colliders find the triangle hit,
    and the line and its nearest point follow from small per-chunk tables
    (each line's first triangle and vertex, and its stored points).
  - **Surfaces** keep their colliders. Chunks keep each cell's first triangle
    and, when chunking renumbered them, a vertex-to-point table, so a hit
    triangle maps back to its cell and stored points.
  - **Highlighting** a point or a line is by vertex range, in the shaders: a
    point's 4 sprite vertices, a line's tube vertices, up to 16 ranges in each
    chunk, set per renderer. No object per line, so nothing extra is built or
    drawn per time step (chosen 2026-11-30 over one object per line). Point and
    line highlights last while their version is shown; a surface cell
    highlights the whole item.
  - Its own `Raycast`, `TryPick` and highlight calls (built 2026-11-30) become
    the source's.
- **ABR** already picks in stored indices: a glyph's id is its point's index
  in the dataset's vertex array, and a line's id its cell's index
  (`cellIndexCounts`), both in the `KeyData`'s order. Surfaces map the hit
  triangle back to its cell (Quads: two triangles a cell). Its source,
  `ABRPickSource`, sits on the engine's GameObject (ABREngine adds it), checks
  the hit triangle against the stored positions, takes a ribbon's nearest
  point from its cell, and highlights through the impressions' `setHilite`
  and `clearHilite`. ABR's data source keeps each item's version hash from
  the batch manifest (`VersionOf`), which addresses carry.

### 17.7 ABR keeps only what its state uses

PVLink keeps nothing but its GPU meshes, because its styling is decided in
ParaView: each `KeyData` arrives with its one colour-by array chosen, and its
geometry fixed. ABR's styling is decided in the app, and can change at any time
(abr_server edits the state live): which arrays drive colour, glyph choice,
size, ribbon width, pattern and glyph orientation, and geometry that depends on
them. So today ABR keeps every array of every item between time steps, in case
a style change needs it. With 17.3 it doesn't have to.

- **What ABR keeps**, per `KeyData`: positions, cells, `Normals` for
  surfaces, and the arrays its data impressions name (their `Variable`
  inputs), or the state loaded or waiting to be applied names. The rest is
  dropped when the item is decoded, with the item's native bytes, keeping
  their names and ranges. Arrays named by no impression are never kept.
  `ABRConfig.dataManager.keepAllArrays` keeps everything.
- **A style change naming an array not kept** reads it with `GET_VALUES` (all
  points, at the version shown): before each render, ABR checks that every
  variable an impression uses has its values, and if not, asks for them and
  renders when they arrive. With an internal DM or a cache on the device, as
  in PVAR and ABRAR, that is a local read. An array that can't be read (too
  large for one `VALUES` reply, 17.3, until `FETCH`; or an error) is shown as
  NaN, with a warning, so rendering never waits for ever.
- **GlyphLod's** automatic thinning restyles glyphs, but reads only what the
  glyph renderers and the kept arrays hold, so it never waits on the DM.
- **Ribbons** keep no geometry. Each line's mesh is written straight into
  Unity's mesh data, as surfaces are, and the arrays it was built from aren't
  kept. Meshes are non-readable unless picking is on. A style change that only
  changes a colormap or a range sets material properties, since the ribbon
  shader maps the packed values itself; one that changes a variable rebuilds
  the lines. (In the fire-plume bake, 353,728 streamline points held about
  195 MB on the CPU for a 27 MB item: the dataset, the ribbon arrays and
  Unity's readable copy of each mesh.)
- **Surfaces** already keep no geometry; their unused render-info fields go.
- Batches still carry whole items: the arrays ABR doesn't keep still cross the
  network once per version. A per-client choice of arrays (section 11) would
  save that too.

### 17.8 Order of work

1. **DM**: `GET_INFO` and `GET_VALUES` answered from a store, for networked
   and internal clients; tests, including `changed` and the size cap.
   *Done 2026-11-30* (`src/access.cpp`, `test_data_access`).
2. **C API and `DMClient`**, with the `Task` versions; the prebuilt libraries
   rebuilt (macOS, Windows, Android, iOS). **`DMPicker`**, `DMPick`,
   `DMPickHandler` and `IDMPickSource` in the DataManager package, and
   `ReportValues` in the examples' shared package (`com.tacc.dmexample`), so
   both examples use the same handler. *Done 2026-11-30* (`DMData.cs`,
   `DMPicking.cs`; `test_capi_data_access`). `DMPicker` reads the mouse with
   the Input System when the project has it (define `DM_INPUT_SYSTEM`), else
   the old input manager.
3. **PVLink's source**: ray-to-point picking for points, per-chunk tables
   from triangles to cells and points, highlighting by vertex range. The PVLink
   example uses `DMPicker` and `ReportValues`. *Done 2026-11-30*, checked
   against the fire-plume bake: a particle, a streamline point and a slice hit
   each map to the stored point, line or cell (positions read back with
   `GET_VALUES` land on the hit), and highlights draw only what was picked.
4. **ABR's source**, with `ABRPicker` and `ABRPickHandler` kept over it; the
   ABR example uses `DMPicker` and `ReportValues`, and reports what PVLink's
   does for the same data. *Done 2026-11-30*, checked on the fire-plume bake:
   the same streamline point gives the same address as in PVLink (line 7,
   point 2192); a glyph's stored position (from `GET_VALUES`) lands on its
   collider; a slice hit's blended stored positions land on the hit.
5. **ABR's memory** (17.7): ribbons straight into mesh data, non-readable
   unless picking (this part needs nothing above, and can come first); then
   keeping only the arrays the state uses, reading the others with
   `GET_VALUES`. Measured on a Quest before and after. *Done 2026-11-30*
   (ribbons `31dd90a`). On the fire-plume bake ABR keeps 1.1 of 14.4 MB of
   arrays at t=200; a style change to an array not kept reads it (equal to the
   DM's values) and re-renders, and later time steps keep it. Not yet
   measured on a Quest.
6. **Caches and chains**: forwarding up, with `FETCH` for clients built
   alongside background fetching (15.9 step 4).

### 17.9 Open questions

- **Scripts.** A Python client (or `dm_probe`) on the same requests would let
  notebooks and ParaView scripts read a DM's data, and look up what a headset
  picked.
- **Cell data.** Sources convert cell arrays to point arrays (6.1), so a cell's
  own value is gone; a surface pick gives interpolated values. Sending cell
  arrays as well would need a format change.
- **Sharing a selection.** Highlights are each app's own. Several headsets
  could share a selection as a shared value (16.2), such as
  `selection/default` holding data addresses.
- **Voxels.** An address for a voxel (its index, or i, j, k) waits for volume
  rendering.
- **Subsets of arrays in batches** (section 11) is the same idea applied to
  what batches carry; `GET_VALUES` doesn't need it.
