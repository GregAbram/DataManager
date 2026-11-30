# PVLink

PVLink shows ParaView data in Unity (and, in progress, Unreal) the way ParaView
colored it: surfaces, lines and points with ParaView's colormaps, no separate
styling step. The data comes from a **DataManager** (`dm`, in this
repository), which ParaView writes to through the **DMLink** plugin
(`paraview/DMLink.py`). For how PVLink fits into the whole system, see
[OVERVIEW.md](../OVERVIEW.md); for the DataManager's protocol and store,
[SPEC.md](../SPEC.md).

```
ParaView + DMLink.py  --TCP 9010-->  dm  --TCP 9010-->  Unity app: com.tacc.datamanager
                                     |                  + ParaViewLink (MeshReceiver)
                                     +-- UDP 9011: discovery broadcast
```

Apps don't talk to ParaView. They follow a DataManager **state** and its time,
so the same app shows live ParaView data, a stored project or a bake, and every
app on a state steps through time together.

## What's here

| Path | Status | What it is |
|---|---|---|
| `ParaViewLinkUnity/` | **Current** | The Unity package `com.paraviewlink.unity` ("ParaViewLink"): `MeshReceiver`, `SimContainerObject`, shaders and materials. Needs `com.tacc.datamanager` (`unity/` in this repository). |
| `Demos/Unity/` | Current | A small URP demo project using both packages by relative path. The [example projects](../examples/unity/README.md) are the maintained starting point. |
| `ParaViewLinkUnreal/` | In progress | The Unreal plugin, being moved onto the DataManager library (`dmcore`, prebuilt under `Source/ThirdParty/DataManager`). |
| `Demos/Unreal/` | In progress | An XR template UE5 project with the plugin. |
| `PVLink.py`, `DataManager/datamanager.py`, `Test/`, `*.pvsm` | **Superseded** | The original stand-alone PVLink: a ParaView plugin and a Python relay with its own protocol (ParaView on port 9000, clients on 9010). Replaced by `paraview/DMLink.py` and `dm`; kept for reference. |

## Using it in Unity

1. **Add both packages** to `Packages/manifest.json`, from GitHub pinned to a
   commit, or by `file:` path inside a checkout:
   ```json
   "com.tacc.datamanager": "https://github.com/GregAbram/DataManager.git?path=unity/com.tacc.datamanager#<commit>",
   "com.paraviewlink.unity": "https://github.com/GregAbram/DataManager.git?path=pvlink/ParaViewLinkUnity#<commit>"
   ```
   The repository is private, so Unity needs your GitHub sign-in to fetch them.
2. **Add a container:** **Tools > ParaViewLink > Create SimContainer Prefab**
   makes `Assets/ParaViewLink/SimContainer.prefab`, a cube with a
   `SimContainerObject`, a `MeshReceiver` and `M_ScalarField`. Or add those two
   components to your own object. The container's transform (position,
   rotation, scale) is where the data goes.
3. **Point it at a DataManager:** leave `DataManagerHost` empty to join the only
   DataManager announcing on the network, or set the address.
4. **Send data** from ParaView with DMLink (the [user guide](../USER_GUIDE.md),
   "Send data from ParaView"), or serve a stored project. Press Play.

## MeshReceiver settings

| Setting | Default | What it does |
|---|---|---|
| `DataManagerHost` / `DataManagerPort` | empty / 9010 | The DataManager. Empty host: discovery, connecting when exactly one is announcing. |
| `DiscoveryPort` | 9011 | Where discovery broadcasts arrive. |
| `State` | empty | The state to show; empty follows the DataManager's current state. |
| `Compress` | on | Ask for compressed data: worth it on Wi-Fi, not for a DataManager on the same machine. |
| `LocalStorePath` | empty | Serve a store on this device instead of connecting (the in-process DataManager). |
| `CacheFromDataManager` | off | With `LocalStorePath`: the store caches the DataManager above, and is shown from while it can't be reached. The AR apps use this on Quest (`/sdcard/DataManager/store`). |
| `PlayOnStart` / `PlaybackRate` | off / 5 | Loop through the time steps once connected, at this many steps a second (0: as fast as every app on the state can go). |
| `FollowLive` | on | Move to the newest time whenever ParaView writes a newer one (moves every app on the state). |
| `AutoComputeTransform` | on | Fit the data's bounds into the container: its longest side spans the container's unit cube, keeping proportions. |
| `UpAxis` | Z | ParaView +Z (height) becomes Unity +Y (up). Y: data already Y-up. ABREngine's `ABRConfig.upAxis` does the same, so PVLink and ABR apps agree. |
| `BaseScalarMaterial` | | Material with the ScalarField shader (`Materials/M_ScalarField.mat`); one copy per colored variable. |
| `BasePointMaterial`, `PointSize`, `LineWidth` | | Points drawn as sprites, and line radius, as fractions of the domain diagonal. |
| `MaxChunkVertices` | 4,000,000 | Bigger items are split into chunks (fits Quest's 128 MB buffer limit). |
| `picking` | off | Give each mesh a collider so it can be picked with a ray (`TryPick`, `TryGetItem`). |
| `HighlightColor` / `HighlightAmount` | red / 0.6 | What highlighted items are blended toward, and how far. |
| `VerboseLogging` | off | Per-message logging. |

From code: `Play()`, `Pause()`, `Step(n)`, `ListStates()` and `SetState(name)`,
plus `Time`, `CurrentState`, `IsConnected` and the underlying `Client`
(`DMClient`).

Picking, with `picking` on: `TryPick(hit, out pick)` takes a `Physics.Raycast`
hit and gives the item (`pick.Item`, its full key), the point, and the value of
the item's colour-by variable there (`pick.ColorBy`, `pick.Value`, when
`pick.HasValue`). `SetHighlight(key, on)`, `ToggleHighlight(key)` and
`ClearHighlights()` highlight whole items; a highlight stays on as time moves
on. Points aren't pickable.

## Ports and discovery

| Port | Who listens | Used for |
|---|---|---|
| 9010 TCP | `dm` | Everything: DMLink writing, apps reading, caches, abr_server. |
| 9011 UDP | apps | `dm` broadcasts `DATAMANAGER-DISCOVERY 1` with its port, name and projects every 2 seconds (SPEC.md 5.6). |

Broadcasts don't cross subnets or VPNs and are often blocked on managed Wi-Fi;
set the address there. The protocol has no authentication yet, so don't
expose a `dm` to the internet (SPEC.md 5.7).
