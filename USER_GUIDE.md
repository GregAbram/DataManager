# User guide: Windows

From a GitHub clone to your data on screen and on a Quest. This is the full
reference; for a shorter path on Windows or Mac, or to view content someone
else made, see the [quick start](QUICKSTART.md).

## Overview

ParaView sends data to a server called `dm`, which stores it and serves it to any
number of apps. Each app renders the data in one of two ways:

| Path | Looks | Set up in |
|---|---|---|
| **PVLink** | Colors and geometry as they are in ParaView | ParaView |
| **ABR** | Styled with colormaps, glyphs and textures | A browser, using `abr_server` |

```
  +--------------+             +--------------+
  | ParaView     |             | Browser      |
  |              |             |              |
  |  DMLink.py   |             |  abr_server  |
  +--------------+             +--------------+
       |                               |
       | data                          | state and VisAssets
       v                               v
  +-----------------------------------------+
  |                   dm                    |
  |   stores the data and states, serves    |
  |   apps, and keeps their time in step    |
  +-----------------------------------------+
       |                               |
       | data                          | data, state and VisAssets
       v                               v
  +-------------------+         +-------------------+
  | PVLink app        |         | ABR app           |
  | Unity or Unreal   |         | Unity only        |
  |                   |         |                   |
  | PVLink            |         | ABREngine         |
  | connection to dm  |         | connection to dm  |
  +-------------------+         +-------------------+
```

### Components

| Component | What it does | In this repo |
|---|---|---|
| **`dm`** | The server. Stores data and serves it to apps over the network | `src`, `tools`; you build `dm.exe` |
| **`DMLink.py`** | ParaView plugin that sends your pipeline's data to `dm` | `paraview` |
| **DataManager Unity package** | Connects a Unity app to `dm`. Both renderers use it | `unity/com.tacc.datamanager` |
| **PVLink** | ParaView-type rendering, for Unity and for Unreal | `pvlink` |
| **ABREngine** | ABR rendering in Unity | `abrengine` |
| **`abr_server`** | Browser tool for styling data for ABR. Saves the result as part of a state in `dm` | `abr_server` |
| **Examples** | One small Unity project per renderer, used in this guide | `examples/unity` |

### How an app reaches the data

An app contains a renderer and the DataManager library, `dmcore`. Unity apps can use
PVLink or ABREngine; Unreal apps use PVLink. The library works in one of two ways:

```
  External DataManager              Internal DataManager

  +-------------------------+       +-------------------------+
  | Unity or Unreal app     |       | Unity or Unreal app     |
  |                         |       |                         |
  |   PVLink or ABREngine   |       |   PVLink or ABREngine   |
  |            |            |       |            |            |
  |            v            |       |            v            |
  |   dmcore, as a client   |       |   dmcore, as a dm       |
  +------------|------------+       +-----|-------------.-----+
               |                          |             .
               | network                  |             . optional: an
               v                          v             . upstream it caches
        +-------------+            +-------------+      v
        |     dm      |            | local store |  +-------------+
        | (dm.exe)    |            | (files)     |  | external dm |
        +-------------+            +-------------+  +-------------+
```

| Mode | What it's for | Status |
|---|---|---|
| **External** | Live data, and apps moving through time together. This guide uses this mode | Available |
| **Internal** | Showing stored data with no network and no `dm.exe` | Available |
| **Internal, caching an external `dm`** | An app with its own copy of the data that stays in step with the `dm` while it can reach it, and shows the copy when it can't. See [Chains and caching](#chains-and-caching) | Available; the copy holds only what has been looked at |

### States

Apps don't choose data themselves: they follow a **state**, a named entry in `dm`
that lists the data to show and how ABR styles it. Each state has its own time,
shared by every app that follows it. One state is **current**, and apps follow it
unless told otherwise.

- ParaView makes a state for each project it writes, named `Institution-Project`
  (`Demo-wavelet` below), listing that project's data. PVLink apps show it with no
  other step. The first state made becomes current.
- `abr_server` adds ABR styling to the current state. **Save As** names a new state
  and makes it current. A state can use data from several projects.

### Using this guide

Do [Part 1](#part-1-set-up) first, then [Part 2: PVLink](#part-2-pvlink),
[Part 3: ABR](#part-3-abr), or both. They can run at once on the same state.

## Part 1: Set up

### Install

- [Git](https://git-scm.com/download/win)
- Visual Studio 2022 Build Tools, with **Desktop development with C++**. This
  includes CMake and Ninja.
- [ParaView](https://www.paraview.org/download/) (tested with 6.1.1)
- Unity Hub, with Unity **6000.3.10f1** and **Android Build Support**, including
  OpenJDK and the Android SDK & NDK. Android is only needed for Quest.
- [Docker Desktop](https://www.docker.com/products/docker-desktop/), only needed for ABR

### Clone

The repository is public, so anyone can clone it:

```powershell
git clone https://github.com/GregAbram/DataManager.git
cd DataManager
mkdir media\datasets
```

The remaining commands run from this `DataManager` folder. `media\datasets` is
where your data is stored.

### Build `dm`

The compiler, CMake and Ninja all come with Visual Studio Build Tools, so you don't
need to install them separately. They aren't available in a normal window until you
set them up, though.

Open a **Command Prompt** (not PowerShell), and set up the tools:

```bat
call "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat"
```

It prints a short Visual Studio banner. You need this line again in each new window.
If you installed the full Visual Studio instead of Build Tools, replace `BuildTools`
in the path with your edition, such as `Community`.

Then, in the same window, go to the `DataManager` folder and build. The first command
downloads zstd, so you need internet access:

```bat
cmake -S . -B build-win -G Ninja -DCMAKE_BUILD_TYPE=RelWithDebInfo
cmake --build build-win
```

If CMake reports that it can't find Ninja or `CMAKE_C_COMPILER not set`, the setup line
didn't run in that window. Run it, delete the partial build with
`rmdir /s /q build-win`, and build again.

### Allow `dm` through the firewall

A Quest or a Docker container can't reach `dm` without this. In an **administrator**
PowerShell, from the `DataManager` folder:

```powershell
New-NetFirewallRule -DisplayName "DataManager" -Direction Inbound -Action Allow -Profile Private -Program "$PWD\build-win\dm.exe"
```

Your network must be set to **Private** in Windows for this rule to apply.

### Start `dm`

In its own window, and leave it running:

```powershell
build-win\dm.exe --store media\datasets
```

A `dm` can also cache another `dm`; see [Chains and caching](#chains-and-caching).

### Send data from ParaView

1. In ParaView, open **Tools > Manage Plugins > Load New**, choose
   `paraview\DMLink.py`, and tick **Auto Load**.
2. Build a pipeline. For example, **Sources > Wavelet**, then:
   1. Add a **DMLink Domain** filter. Set its host to `127.0.0.1`, its **Institution** to
      `Demo` and its **Project** to `wavelet`, and press **Apply**. Both names are
      required, and the store holds the project as `Demo/wavelet`. Its optional
      **State** names the state that shows it; left empty, it's `Demo-wavelet`.
   2. Add a **Calculator** filter after it. Set **Result Array Name** to `X` and the
      expression to `coordsX`, and press **Apply**.
   3. Add a second **Calculator** after the first. Set **Result Array Name** to `Y` and
      the expression to `coordsY`, and press **Apply**.
   4. Add a **Contour** filter after the second Calculator. Set **Contour By** to
      `RTData` and the isosurface value to `150`, and press **Apply**.
   5. Add a **DMLink Sender** filter after the Contour, and press **Apply**.
   6. With the DMLink Sender selected, set its coloring to `X`, using the **Coloring**
      drop-down in the toolbar or Properties panel. Its colors are sent with the data.
3. To see it change over time, step through the animation. Each timestep is stored.

   A DMLink Sender's **Time** setting says how its item goes over time. **Auto**
   (the default) sends it timed if its input has timesteps or is animated in the
   Animation View: each version is stored at the time ParaView shows. Otherwise it
   sends it **Static**: once, again only when it changes, and shown at every time,
   as for streamlines of a field that doesn't change. Choose **Timed** for a Python
   script that changes properties itself as it steps the time.

To check that it arrived:

```powershell
build-win\dm.exe ls --store media\datasets
```

`Demo/wavelet` should be listed, and under `states:`, `* Demo-wavelet` (the `*` marks
the current state). To see the project's timesteps and items, name it:

```powershell
build-win\dm.exe ls --store media\datasets Demo/wavelet
```

## Part 2: PVLink

### In the Editor

1. In Unity Hub, choose **Add > Add project from disk** and pick
   `examples\unity\PVLink`. The first open takes several minutes.
2. Open `Assets\Scenes\Example.unity` and press **Play**.

The data appears in the Game view. Drag to turn it and scroll to zoom. The box at the
top finds `dm` by itself when left empty. To name a machine, enter `host` or
`host:port` and press **Connect**.

Now change the data live. Leave Unity playing, and in ParaView:

1. Select the DMLink Sender and set its coloring to `Y`. The colors change in the Game
   view.
2. Select the Contour, change its isosurface value, for example to `200`, and press
   **Apply**. The surface changes in the Game view.

### On Quest

Close the project in Unity, then build it:

```powershell
$unity = "C:\Program Files\Unity\Hub\Editor\6000.3.10f1\Editor\Unity.exe"
& $unity -batchmode -quit -nographics -buildTarget Android -projectPath "$PWD\examples\unity\PVLink" -executeMethod PVLinkExampleSetup.BuildQuest -logFile "$PWD\quest.log" | Out-Null
```

Then [install it](#install-on-a-quest) from
`examples\unity\PVLink\Builds\Quest\PVLinkExample.apk`.

## Part 3: ABR

ABR shows nothing until its state has ABR styling. You add it in the browser with
`abr_server`.

### Start `abr_server`

1. `abr_server\abr_server.cfg` is already set to use the DataManager on this
   computer from inside Docker:

   ```ini
   [DataManager]
   enabled = true
   host = host.docker.internal
   port = 9010
   ```

   Change `host` if the DataManager runs on another computer.

2. Start Docker Desktop, then run:

   ```powershell
   docker run -d --name abr -p 8000:8000 -v "$PWD\abr_server:/usr/local/abr_server" -v "$PWD\media:/media" gregabram/abr_server
   ```

   This runs the code in your clone's `abr_server` folder: the image,
   `gregabram/abr_server` from Docker Hub, only supplies Ubuntu, Python and the
   Python packages, and Docker downloads it on first use. To build the image
   yourself instead, for example after `abr_server\requirements.txt` changes:

   ```powershell
   docker build -t abr_server abr_server
   ```

   Then run the same `docker run` command with `abr_server` in place of
   `gregabram/abr_server` at the end. To switch images, first remove the old
   container with `docker rm -f abr`.

   On its first start `abr_server` makes its own secret key, kept in
   `abr_server\.secret_key` and never committed; there is nothing to set up.
   See `abr_server\README.md`, "Secret key", to supply one instead.

3. Open <http://localhost:8000>. The name of the current state, `Demo-wavelet`, is at
   the top. Style your data: each change is saved to that state as you make it, and
   reaches every ABR app following it.

In the ABR menu (the ABR button at the top left), **Save State As** saves what you see
under a new name and makes it current, so every app following the current state
moves to it. Your later edits go to the new state. The folder button lists the saved
states, to open or delete one. Opening a state makes it current. A state's styling
can use data from several projects: they're assumed to share one time frame, and
`abr_server` warns if their times don't overlap.

### In the Editor

1. In Unity Hub, choose **Add > Add project from disk** and pick
   `examples\unity\ABR`. The first open takes several minutes.
2. Open `Assets\Scenes\Example.unity` and press **Play**.

The data appears with your styling, and changes in the browser appear as you make
them. Drag, scroll and the address box work as they do for PVLink. On the first run,
ABR logs an error that it can't find a backup schema, then makes one. You can ignore
that.

### On Quest

Close the project in Unity, then build it:

```powershell
$unity = "C:\Program Files\Unity\Hub\Editor\6000.3.10f1\Editor\Unity.exe"
& $unity -batchmode -quit -nographics -buildTarget Android -projectPath "$PWD\examples\unity\ABR" -executeMethod ABRExampleSetup.BuildQuest -logFile "$PWD\quest.log" | Out-Null
```

Then [install it](#install-on-a-quest) from
`examples\unity\ABR\Builds\Quest\ABRExample.apk`.

## Install on a Quest

1. Turn on developer mode for the headset in the Meta Horizon phone app.
2. Connect the Quest by USB and accept the prompt inside the headset.
3. Install, using the `adb` that comes with Unity, and with the path of your `.apk`:

   ```powershell
   $adb = "C:\Program Files\Unity\Hub\Editor\6000.3.10f1\Editor\Data\PlaybackEngines\AndroidPlayer\SDK\platform-tools\adb.exe"
   & $adb devices
   & $adb install -r examples\unity\PVLink\Builds\Quest\PVLinkExample.apk
   ```

   `devices` should list the headset.
4. In the headset, open **Library > Unknown Sources** and start the app.

The Quest must be on the same network as `dm`, which it finds by itself. The data
appears 1 m in front of you when the app starts, so face where you want it first.

To name the `dm` instead of finding it, on a network that blocks discovery or
in a lab with several, put its address in a file on the headset; both example
apps read it, so no rebuild is needed:

```powershell
& $adb shell "mkdir -p /sdcard/DataManager; echo 10.0.0.49 > /sdcard/DataManager/address.txt"
```

Reading `/sdcard/DataManager` (the address file, and a store there) needs **All
files access**, granted once per app, and again after installing it afresh:

```powershell
& $adb shell appops set edu.utexas.tacc.pvlinkexample MANAGE_EXTERNAL_STORAGE allow
& $adb shell appops set edu.utexas.tacc.abrexample MANAGE_EXTERNAL_STORAGE allow
```

## Moving through time

Every app following a state shows the same time, and any of them can move it. A state
starts at the newest time of its data each time `dm` starts. When ParaView writes a
newer timestep, the example apps move to it.

To go through the times 0 to 1 in 10 steps at 2 steps per second, once:

```powershell
build-win\dm_probe.exe --sweep 0,1,10,2 --seconds 1
```

Add `,1` after the rate to loop, or `,2` to go back and forth. A rate of `0` goes as
fast as the slowest app can show each step. Every app shows every step: a slow app
slows the others. A headset that stops responding, for example when you take it
off, isn't waited for after a couple of seconds, and catches up when it's back. To go
to one time, use `--move 0.5`. `dm_probe` acts on the current state, or the one given
with `--state`.

## Chains and caching

A `dm` or an app can have an **upstream**: another `dm` whose data it keeps a
copy of, its **cache**, in its own store. It serves the cache to its own apps
and stays in step with the upstream while it can reach it. When it can't, it
goes on serving the cache. The `dm` at the top of a chain, with no upstream, is
the **root**, and it holds the real data. For example:

```
  remote site            your lab                        headsets

  +----------+           +-----------------------+       +------------------+
  | dm       | <-------- | dm --upstream remote  | <---- | app with a store |
  | (root)   |  network  | cache in its store    |       | and address.txt  |
  +----------+           +-----------------------+       +------------------+
       ^                          ^
       |                          |
    ParaView                desktop apps
```

Each arrow points up the chain. Data, states and time come down it.

### What goes where

- **Data and states come down.** Each `dm` stores what it receives before
  passing it on, and it gets only the states its own apps follow.
- **Time goes up to the root.** Moves and Play from any app go to the root,
  and the time comes back down, so every app on a state moves together,
  wherever it is in the chain. The root waits for the slowest app anywhere in
  the chain, as on one `dm`.
- **Changes go up to the root.** ParaView and `abr_server` write to the root
  only: a `dm` with an upstream refuses data sent to it. State edits made
  through a cache, such as making a state current, are passed up to the root,
  and are refused while it can't be reached.
- **Lists come from the root.** An app sees every state the root has, and can
  switch to any of them; the cache fetches that state's data as it's shown.

### Set one up

**A `dm`:** start it with its own store and the upstream's address:

```powershell
build-win\dm.exe --store cache --upstream 10.0.0.49
```

Use `host:port` if the upstream isn't on port 9010. An empty folder is fine as
a store. A `dm` with an upstream only connects out to it, so it needs no new
firewall rule for that; its own apps reach it as they reach any `dm`.

**An app on Quest:** give it a store and an address. Both example apps use
`/sdcard/DataManager/store` and `/sdcard/DataManager/address.txt` (see
[Install on a Quest](#install-on-a-quest)):

```powershell
adb shell mkdir -p /sdcard/DataManager/store
adb shell "echo 10.0.0.49 > /sdcard/DataManager/address.txt"
```

**An app of your own:** in Unity, `DMClient.OpenStore(store, host, port)`; in
PVLink, set the Mesh Receiver's **Local Store Path** and tick **Cache From Data
Manager**; in ABR, set `dataManager.store` and `dataManager.cache`.

### Offline

When the upstream, or any `dm` above it, can't be reached:

- The app shows the cached data, and says so. The example apps show a label,
  "Offline: showing cached data", naming the `dm` that can't be reached. Apps of
  your own get `DMClient.UpstreamStatusChanged`.
- Time works, but only for the apps on this `dm`.
- **Only what has been looked at is cached:** the timesteps shown while the
  upstream could be reached, for the states shown. Step through a state before
  taking a headset away from the network. Fetching whole states in the
  background is planned (SPEC.md 15.9).
- State edits are refused until the upstream is back.

When the upstream is back, the cache catches up by itself, and the root's time
wins.

## If something goes wrong

| What you see | What to try |
|---|---|
| `dm: bind port 9010: winsock error 10048` | Another `dm` is already running. Stop it, or find it with `Get-Process dm`. If stopping it says access is denied, use an administrator PowerShell |
| Nothing appears, on any app | Check `dm` is running, and that `dm.exe ls --store media\datasets` lists your project and a current state (marked `*`) |
| Works in the Editor but not on Quest | Check the firewall rule, that the network is **Private**, and that the Quest is on the same network |
| "DataManager(s) announcing" warning in the log | Discovery needs exactly one `dm` on the network. Stop the extra one, or enter an address |
| ABR shows nothing, PVLink shows data | The state has no ABR styling yet. Style it at <http://localhost:8000> |
| Browser edits don't reach the apps | Check `enabled = true` in `abr_server.cfg`, and that the firewall rule exists. Restart with `docker restart abr` |
| `docker: ... name "/abr" is already in use` | It's already created. Run `docker start abr` |
| ABR uses a state or settings you didn't choose, and its log says `Using external configuration file` | The `ABR_ROOT` environment variable points to an `abr.json`, which overrides the project's settings. Clear the variable, quit Unity Hub fully, including from the system tray, and reopen it |
| Wrong data shown | Apps follow the current state. Open the one you want in `abr_server`'s state list, which makes it current |
| ParaView or `abr_server` is refused with "this DataManager caches ..." | That `dm` has an upstream. Send to the upstream, the root of the chain, instead |
| A cache shows old timesteps, or "Offline: showing cached data" | It can't reach its upstream, or a `dm` above it can't. The `dm` log, or `adb logcat -s DataManager` on Quest, says which and why. Check that `dm` is running and its firewall rule |
| A Quest's cache stays empty | The app needs All files access to write `/sdcard/DataManager/store` (see [Install on a Quest](#install-on-a-quest)). `adb logcat -s DataManager` shows the internal `dm`'s errors |
| A `dm` log says a link "would make a loop" | Its upstream is below it in the chain. Point it at a `dm` above it |
