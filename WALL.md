# Running ABR or PVLink on a Tiled Display Wall

The ABR and PVLink example apps can run across a tiled display wall such as
TACC's Rattler or Stallion: a **head node**, where people drive the app as
usual, and one process per **tile**, each drawing its piece of the head node's
view. They do it with the `com.tacc.wall` package from
[GregAbram/UnityWall](https://github.com/GregAbram/UnityWall), which also has
a demo with no data, an Apptainer runtime for Rocky 9, and test scripts. Its
README covers what every wall app shares: `wall.json`, starting the processes,
the displays, testing on one machine, and troubleshooting. This page covers
what is particular to ABR and PVLink.

To put an app of your own on a wall, start with UnityWall's
[QUICKSTART.md](https://github.com/GregAbram/UnityWall/blob/main/QUICKSTART.md):
add the package, **Tools > Wall > Prepare Scene**, try a wall on your own
desktop, and build for Linux. Its
[TACC_WALLS.md](https://github.com/GregAbram/UnityWall/blob/main/TACC_WALLS.md)
installs and runs it on Rattler or Stallion.

## What's different from other wall apps

- **Data.** Every process gets its data from the same DataManager (`dm`) and
  follows its clock, so time moves on every tile together. Give them all the
  same `-dm`. (The demo, with no data, follows the head node's clock instead.)
- **Controls.** The head node has the usual controls: drag to turn the data,
  scroll to zoom, the time bar and the state buttons. Tiles show none. **Q**
  on the head node quits the whole wall.
- **Builds.** **Tools > Example > Build Linux** in the ABR or PVLink example
  project builds a Linux player. It needs Unity's **Linux Build Support
  (Mono)**, which builds from Windows or Mac. Copy all of `Builds/Linux`.

## What you need

| What | Where it comes from |
| --- | --- |
| A Linux build of the app | **Tools > Example > Build Linux**, above |
| On Rocky or RHEL 9 (the TACC walls): the runtime image | UnityWall's `runtime`. Unity 6 players need glibc 2.35 and Rocky 9 has 2.34 |
| A `dm` on the wall's network | `scripts/build-linux.sh` builds one for Linux (it runs on Rocky 9 and newer) |
| A store with the content | A store as its author's `dm` wrote it (see [QUICKSTART.md](QUICKSTART.md)). ABR shows only states with ABR styling |
| `wall.json` | Describes the wall; see UnityWall's README |

## Starting a process

Each tile and the head node, on Rocky 9:

```
apptainer exec --nv unity-runtime.sif ./ABRExample.x86_64 \
  -wallConfig /path/to/wall.json -hostname r07 -dm <dm host> \
  -screen-fullscreen 1 -logFile r07.log
```

Besides the wall's own options (`-wallConfig`, `-hostname`, `-logFile`; see
UnityWall's README), the examples take:

| Option | Meaning |
| --- | --- |
| `-dm host[:port]` | The DataManager every process follows |
| `-store folder` | A store to serve in-process instead. With `-dm`, no local store is used unless this names one |

## Trying it on one machine

UnityWall's `scripts/start-wall-test.sh` runs the examples too, with a `dm`
serving a store. Add to its folder:

```
walltest/
  abr/      ABR's Builds/Linux folder, all of it
  pvlink/   PVLink's Builds/Linux folder, all of it
  dm        from scripts/build-linux.sh (build-linux/dm)
  store/    a store; for ABR, one with ABR styling
```

```bash
./start-wall-test.sh abr 3 3
```

Tested on rattler-dev (Rocky 9.2, GTX 980 Ti), 2026-12-11: ABR and PVLink with
two tiles, on the GPU display and over VNC, and ABR with 5 × 5 tiles on the
GPU display. The tiles started together, showed seamless pieces, turned with
the head node, and moved through time together.

Run on Rattler, 2026-12-11: ABR and PVLink across all 18 tiles, from
DisplayCluster's live wall file, with a `dm` on `rattler` serving a test store
(`WALL_ARGS="-dm rattler"`) and the head node on a VNC desktop. Every tile
connected to the head node and loaded its data from the `dm` (all 18 ABR
processes started at once, sharing one media folder), and the surface ran
seamlessly across the mullion between the two tiles it spanned. The procedure
is UnityWall's `TACC_WALLS.md`.

## If something goes wrong

Besides UnityWall's list:

**Different tiles show different times.**
They follow different DataManagers: give every process the same `-dm`.

**A tile shows nothing at all, though it's connected.**
Check it reaches the `dm` (its log says `connected, state …`), and, for ABR,
that the state has ABR styling.
