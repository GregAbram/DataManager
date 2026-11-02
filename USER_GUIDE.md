# User guide: Windows

From a GitHub clone to your data on screen and on a Quest.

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
  |   stores the data, serves it to apps,   |
  |   and keeps their playback in step      |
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
| **`abr_server`** | Browser tool for styling data for ABR. Publishes the result, called a state, through `dm` | `abr_server` |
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
               | network                  |             . optional:
               v                          v             . not built yet
        +-------------+            +-------------+      v
        |     dm      |            | local store |  +-------------+
        | (dm.exe)    |            | (files)     |  | external dm |
        +-------------+            +-------------+  +-------------+
```

| Mode | What it's for | Status |
|---|---|---|
| **External** | Live data, and apps sharing one playback. This guide uses this mode | Available |
| **Internal** | Playing stored data with no network and no `dm.exe` | Available |
| **Internal, connected to an external `dm`** | An app with its own copy of the data that also stays connected | Not built yet |

### Using this guide

Do [Part 1](#part-1-set-up) first, then [Part 2: PVLink](#part-2-pvlink),
[Part 3: ABR](#part-3-abr), or both. They can run at once on the same project.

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

The repository is private. You need a GitHub account that has been added to it.

```powershell
git clone -b unified https://github.com/GregAbram/DataManager.git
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

### Send data from ParaView

1. In ParaView, open **Tools > Manage Plugins > Load New**, choose
   `paraview\DMLink.py`, and tick **Auto Load**.
2. Build a pipeline. For example, **Sources > Wavelet**, then:
   1. Add a **DMLink Domain** filter. Set its host to `127.0.0.1`, its **Institution** to
      `Demo` and its **Project** to `wavelet`, and press **Apply**. Both names are
      required, and the store holds the project as `Demo/wavelet`.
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

To check that it arrived:

```powershell
build-win\dm.exe ls --store media\datasets
```

`Demo/wavelet` should be listed. To see its timesteps and items, name the project:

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

ABR shows nothing until a project has a state, which says how to style the data. You
make one in the browser with `abr_server`.

### Start `abr_server`

1. Edit the `[DataManager]` section of `abr_server\abr_server.cfg`:

   ```ini
   [DataManager]
   enabled = true
   host = host.docker.internal
   port = 9010
   project = Demo/wavelet
   ```

2. Start Docker Desktop, then run:

   ```powershell
   docker run -d --name abr -p 8000:8000 -v "$PWD\abr_server:/usr/local/abr_server" -v "$PWD\media:/media" gregabram/abr_server
   ```

3. Open <http://localhost:8000> and style your data. Each change is published to `dm`
   as you make it.

The server restores the project's saved state when it starts. If you change
`project`, restart it with `docker restart abr`.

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

## Playing over time

A project starts paused each time `dm` starts. All connected apps share one playback.
To play at 2 timesteps per second:

```powershell
build-win\dm_probe.exe --project Demo/wavelet --play --rate 2 --seconds 1
```

`--rate 0` plays as fast as the slowest responding app can keep up. A headset that
stops responding, for example when you take it off, is skipped after a couple of
seconds and rejoins when it's back.

## If something goes wrong

| What you see | What to try |
|---|---|
| `dm: bind port 9010: winsock error 10048` | Another `dm` is already running. Stop it, or find it with `Get-Process dm`. If stopping it says access is denied, use an administrator PowerShell |
| Nothing appears, on any app | Check `dm` is running, and that `dm.exe ls --store media\datasets` lists your project |
| Works in the Editor but not on Quest | Check the firewall rule, that the network is **Private**, and that the Quest is on the same network |
| "DataManager(s) announcing" warning in the log | Discovery needs exactly one `dm` on the network. Stop the extra one, or enter an address |
| ABR shows nothing, PVLink shows data | The project has no state yet. Style it at <http://localhost:8000>, and check `project` in `abr_server.cfg` |
| Browser edits don't reach the apps | Check `enabled = true` in `abr_server.cfg`, and that the firewall rule exists. Restart with `docker restart abr` |
| `docker: ... name "/abr" is already in use` | It's already created. Run `docker start abr` |
| ABR uses a project or settings you didn't choose, and its log says `Using external configuration file` | The `ABR_ROOT` environment variable points to an `abr.json`, which overrides the project's settings. Clear the variable, quit Unity Hub fully, including from the system tray, and reopen it |
| Wrong project shown | Apps show the most recently written project. Write to it again, or stop the others |
