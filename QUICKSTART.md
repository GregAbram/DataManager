# Quick Start: ABR and PVLink

ABR and PVLink are two packages for showing scientific data in Unity (and, soon,
Unreal Engine) applications. They inject data, often prepared in ParaView, into
independently developed VR and AR applications at run time: the applications are
built with no knowledge of the data they will show. This guide uses the example
app that comes with each package, on a Windows or Mac laptop or a Quest headset.

Both get their data from the DataManager, and in both you turn, zoom, play through
time and pick the same way. They differ in where the look of the data comes from:

| | ABR | PVLink |
| --- | --- | --- |
| The look comes from | ABR styling, made in a browser with `abr_server` and saved with the data | ParaView: the colours, colormaps and geometry it sends |
| How it can look | ABR's colormaps, glyphs, ribbons and textures, designed for VR and AR | As in ParaView; points as spheres, lines as tubes |
| What it shows | States that have ABR styling | Any state, as soon as ParaView sends it |
| Best when | You want a designed, expressive look | You want what you see in ParaView, with no extra step |

Both can show the same data, side by side if you like. A store made for ABR also
works in PVLink, with ParaView's colours.

There are two ways to use either app, and they need very different amounts of
setup:

| | View content someone made | Author your own content |
| --- | --- | --- |
| What you do | Open a store (a folder of data, states and styling) in the ABR or PVLink app, then turn it, zoom, step through time and pick | Send data from ParaView and see it in the app; for ABR, style it in a browser |
| What you need | Unity and the example app; nothing else | Unity, ParaView with DMLink and a DataManager server (`dm`); for ABR, also `abr_server` in Docker |
| Where it's described | [Part 1](#part-1-view-content-someone-made) | [Part 2](#part-2-author-your-own-content) |

Everything comes from one public GitHub repository, `GregAbram/DataManager`. The
older setup with SendToABR.py, RunAPI and abr.json is replaced. For more detail,
including Quest headsets and caching, see the [user guide](USER_GUIDE.md).

## Install

| What | Windows | Mac | Needed for |
| --- | --- | --- | --- |
| [Git](https://git-scm.com/downloads) | Git for Windows | Comes with the Xcode Command Line Tools | Both |
| Unity Hub | Unity **6000.3.10f1** | Unity **6000.3.10f1** | Both |
| Build tools | Visual Studio 2022 Build Tools | Xcode tools, CMake, Ninja | Authoring, or serving a store (Part 1, C) |
| [ParaView](https://www.paraview.org/download/) | 6.1.1 (the version tested) | 6.1.1 | Authoring |
| [Docker Desktop](https://www.docker.com/products/docker-desktop/) | Yes | Yes | Authoring with ABR styling |

How to install the build tools is under
[Build and start the DataManager](#build-and-start-the-datamanager).

Android Build Support in Unity is needed only for a Quest headset: to build for
it, and for the `adb` that loads content onto it.

## Get the code

The repository is public, so no GitHub account is needed:

```
git clone https://github.com/GregAbram/DataManager.git
cd DataManager
```

Every later command runs from this `DataManager` folder.

## Part 1: View content someone made

Content comes as a **store**: a folder holding one or more projects of data, the
states that say what to show, and, for ABR, the styling and the VisAssets it uses
(in the hidden `.states` and `.visassets` folders inside it). The `media/datasets`
folder an author's `dm` serves is a store; copy the whole folder, so the hidden
folders come with it.

ABR shows a state only if it has ABR styling, which its author added with
`abr_server`. PVLink shows any state, with the colours ParaView sent.

Open the example project first:

1. In Unity Hub, choose **Add > Add project from disk** and pick
   `examples/unity/ABR` (or `examples/unity/PVLink`). The first open takes several
   minutes.
2. Open `Assets/Scenes/Example.unity`.

Then use one of these three ways in. A runs the app entirely on its own; B and
C share one DataManager among several people's apps, which move through time
together.

### A. Load a store into the app's own DataManager

Each app has a DataManager built in (the "internal DataManager"). Give it a store
and the app runs entirely on its own: no `dm`, no network, no ParaView, no
`abr_server`. This works the same on a laptop and on a Quest headset.

The app never has to be rebuilt for new content. The same build shows whatever
store you load into it, and one store can hold many projects and states, so a
single install can carry several pieces of content at once.

```
  +---------------------------------------------------+
  | ABR or PVLink app (laptop, or a Quest headset)    |
  |  the same build for any content                   |
  |                                                   |
  |   renderer (ABREngine or PVLink)                  |
  |        |                                          |
  |        v                                          |
  |   internal DataManager (inside the app)           |
  |        |                                          |
  |        v                                          |
  |   store, loaded separately                        |
  |   (projects, states, ABR styling, VisAssets)      |
  +---------------------------------------------------+
               ^
               | copy a store in: a folder copy on a
               | laptop, adb push to a headset

     no dm, no network, no ParaView, no abr_server;
     time, play and pause are this app's own
```

#### What to load

A store as its author's `dm` wrote it, usually the whole `media/datasets` folder,
copied as one folder with its hidden `.states` and `.visassets` folders. To put
several pieces of content in one store, the author sends them all to the same
`dm`, as different projects and states.

#### Load it on a laptop

Copy the store, as a folder named `store`, into the app's data folder. That is
the app's name, `ABRExample` or `PVLinkExample`, inside a folder that depends on
the system:

- Windows: `%USERPROFILE%\AppData\LocalLow\DefaultCompany\`
- Mac: `~/Library/Application Support/DefaultCompany/`
- Linux: `~/.config/unity3d/DefaultCompany/`

For example, the ABR example on Windows reads
`%USERPROFILE%\AppData\LocalLow\DefaultCompany\ABRExample\store`.

Create the folders above `store` if they aren't there yet. On a Mac, `~/Library`
is hidden in Finder: use **Go > Go to Folder** and paste the path. In Windows
Explorer, turn on **View > Show > Hidden items** to check `.states` came along.

#### Load it on a Quest headset

Copy the store to `/sdcard/DataManager/store` with `adb`, over USB, with the
headset in developer mode. Every example app on the headset reads that one
store. `adb` comes with Unity's Android support:

- Windows: `C:\Program Files\Unity\Hub\Editor\6000.3.10f1\Editor\Data\PlaybackEngines\AndroidPlayer\SDK\platform-tools\adb.exe`
- Mac: `/Applications/Unity/Hub/Editor/6000.3.10f1/PlaybackEngines/AndroidPlayer/SDK/platform-tools/adb`

From the folder holding the store (here `media/datasets`; write `media\datasets`
on Windows), remove any older store, then copy the new one:

```
adb shell rm -rf /sdcard/DataManager/store
adb push media/datasets /sdcard/DataManager/store
```

Each app needs All files access to read it. Grant it once per app, and again
after installing an app afresh:

```
adb shell appops set edu.utexas.tacc.abrexample MANAGE_EXTERNAL_STORAGE allow
adb shell appops set edu.utexas.tacc.pvlinkexample MANAGE_EXTERNAL_STORAGE allow
```

An app that can't read the store says so in its log and looks for a `dm` on the
network instead. To give one app a store of its own instead, push it to
`/sdcard/Android/data/<app id>/files/store`; that store comes first, and needs no
All files access.

#### Choose what to show

The app starts on the store's current state, the one its author left current.
To move between the store's states, use the **<** and **>** buttons on the State
bar on a laptop, or push the right thumbstick up or down on a Quest. Time is the
app's own: Play, Pause and the time bar move only this app.

#### Change or remove it

To load new content, replace the store folder and restart the app. To go back to
using a `dm`, remove the store. If an address is also saved in the app's address
box (on a Quest, in `/sdcard/DataManager/address.txt`), the store becomes a cache
of that `dm` instead (see "Caching a DataManager" in the
[examples README](examples/unity/README.md)); clear the address to use the store
alone.

### B. A DataManager that's already running

One `dm` serves the store to every app connected to it. Each person runs their own
app, but all of them follow the same state on the same clock: play, pause or step
in any one, and every app on that state moves with it.

```
                  +--------------------------------------+
                  | dm, serving the store                |
                  | (a lab machine; or your own, see C)  |
                  | one state, one shared clock          |
                  +--------------------------------------+
                                     |
                                     | network
         +-----------------+---------+-------+-----------------+
         |                 |                 |                 |
         v                 v                 v                 v
  +-------------+   +-------------+   +-------------+   +-------------+
  | ABR example |   | PVLink      |   | ABR example |   | PVLink      |
  | on a        |   | example on  |   | on a Quest  |   | example on  |
  | computer    |   | a computer  |   |             |   | a Quest     |
  +-------------+   +-------------+   +-------------+   +-------------+

     every app shows the same time step; a time change in one
     reaches all of them
```

If a lab machine runs a `dm` with the content, press **Play**. With the address box
empty, the app joins the only `dm` announcing on the network. Otherwise type its
address (`host` or `host:port`) and press **Connect**.

### C. Your own `dm` serving the store

To share a store the same way (the picture under B) with no lab machine, for
example the ABR and PVLink examples side by side, or a headset beside the laptop,
serve it with your own `dm`. Build it as in [Part 2](#build-and-start-the-datamanager), then:

```
build-win\dm.exe --store <the store folder>      (Windows)
build/dm --store <the store folder>              (Mac)
```

Press **Play** in each app: they find it by themselves. For a headset or another
computer to reach it, let `dm` through the firewall as in Part 2.

### Using the app

| To | Do |
| --- | --- |
| Turn the data | Left-drag |
| Zoom | Scroll |
| Move through time | The time bar under the address box, shown when the data has two or more time steps: **Play**, **Pause** or the slider |
| Pick | Right-click a glyph, ribbon or surface: it turns red, and every value there shows on the status line and in the Console. Right-click again to clear it |

On the first run ABR logs an error that it can't find a backup schema, then
makes one; ignore it.

## Part 2: Author your own content

You send data from ParaView to your own `dm`, style it in the browser with
`abr_server`, and see the result in Unity as you work. Four pieces run on the
laptop at once:

```
  +----------------------------+        +---------------------------------+
  | ParaView with DMLink       |        | Browser and abr_server (Docker) |
  |  DMLink Domain and Sender  |        |  styles the data; saved in the  |
  |  filters send each time    |        |  state                          |
  |  step to dm                |        |  reads data from media/datasets |
  +----------------------------+        +---------------------------------+
               |                                        |
               | data, port 9010                        | styling
               v                                        v
        +-----------------------------------------------------+
        | dm, the DataManager                                 |
        |  stores the data in media/datasets                  |
        |  keeps states and moves every app through time      |
        |  together                                           |
        +-----------------------------------------------------+
                                  |
                                  | data and styling
                                  v
        +-----------------------------------------------------+
        | ABR example in Unity                                |
        |  shows the data with the state's styling            |
        |  drag to turn, scroll to zoom, right-click to pick  |
        +-----------------------------------------------------+
```

ParaView and the browser both write to `dm`; Unity reads from it, and follows
whichever state is current. What you make is a store, `media/datasets`, that
others can view as in Part 1.

Make the folder your data is stored in:

```
mkdir media/datasets
```

On Windows, write `media\datasets`. It must stay where it is: `abr_server` reads
your data from it.

### Build and start the DataManager

`dm` stores what ParaView sends and serves it to `abr_server` and to Unity. You
build it once; the first build downloads zstd, so you need internet access.

First install the build tools:

- **Windows:** Visual Studio 2022 Build Tools, with the **Desktop development
  with C++** workload, which includes CMake and Ninja.
- **Mac:** the Xcode Command Line Tools, then CMake and Ninja with
  [Homebrew](https://brew.sh):

  ```
  xcode-select --install
  brew install cmake ninja
  ```

**Windows.** Open a **Command Prompt** (not PowerShell), set up the build tools,
then build:

```
call "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build\vcvars64.bat"
cmake -S . -B build-win -G Ninja -DCMAKE_BUILD_TYPE=RelWithDebInfo
cmake --build build-win
```

Then, in an **administrator** PowerShell in the same folder, let it through the
firewall (needed for Docker and headsets to reach it; your network must be set to
Private):

```
New-NetFirewallRule -DisplayName "DataManager" -Direction Inbound -Action Allow -Profile Private -Program "$PWD\build-win\dm.exe"
```

**Mac.** In Terminal:

```
cmake -S . -B build -G Ninja -DCMAKE_BUILD_TYPE=RelWithDebInfo
cmake --build build
```

With the macOS firewall on, allow `dm` in System Settings > Network > Firewall >
Options if other machines must reach it. Everything on the same laptop works
without it.

**Start it** in its own window and leave it running:

```
build-win\dm.exe --store media\datasets      (Windows)
build/dm --store media/datasets              (Mac)
```

### Send data from ParaView

The DMLink filters send a pipeline's data to `dm` as you step through time. They
take any ParaView output: surfaces are sent as triangles with normals, and lines
and points as they are, so no Tetrahedralize or unstructured grid is needed.

1. In ParaView, open **Tools > Manage Plugins > Load New**, choose
   `paraview/DMLink.py` from the repository, and tick **Auto Load**.
2. Build a pipeline. For a first test, **Sources > Wavelet**, then:
    1. Add a **DMLink Domain** filter. Set its host to `127.0.0.1`,
       **Institution** to `Demo` and **Project** to `wavelet`, and press
       **Apply**. These names are how the data appears in ABR, as
       `Demo/wavelet`.
    2. Add a **Contour** filter after it, on `RTData` at `150`, and press
       **Apply**.
    3. Add a **DMLink Sender** filter after the Contour, and press **Apply**.
       Each Sender sends one item.
3. With time-varying data, step through the animation: each time step is stored.
   Data with no time is sent once, and again when it changes.

To check it arrived: `build/dm ls --store media/datasets` (on Windows
`build-win\dm.exe ls --store media\datasets`) lists `Demo/wavelet` and, under
`states:`, `* Demo-wavelet`, the current state.

### Style the data in the browser

ABR shows nothing until the state has ABR styling, which you add in the browser
with `abr_server`. It runs in Docker and reads your data from `media/datasets`.

1. `abr_server/abr_server.cfg` already points at the DataManager on this laptop
   (`host = host.docker.internal`, `port = 9010`). Change `host` only if `dm`
   runs on another computer.
2. Start Docker Desktop, then start `abr_server`. Docker downloads its image,
   `gregabram/abr_server`, the first time.
    - Windows, in PowerShell from the `DataManager` folder:
      `docker run -d --name abr -p 8000:8000 -v "$PWD\abr_server:/usr/local/abr_server" -v "$PWD\media:/media" gregabram/abr_server`
    - Mac, from the `abr_server` folder: `./run.sh ../media`
3. Open <http://localhost:8000>. The current state's name, `Demo-wavelet`, is at
   the top. Choose what to show and its colormaps, glyphs and textures; each
   change is saved to the state as you make it.

**Save State As**, in the ABR menu at the top left, saves the styling under a new
name and makes it current. The folder button lists saved states to open or
delete. To stop `abr_server`: `docker rm -f abr`.

On its first start `abr_server` makes its own secret key, kept in
`abr_server/.secret_key` and never committed, so there is nothing to set up. To
supply one instead, see "Secret key" in [abr_server/README.md](abr_server/README.md).

### See it in Unity

Open the ABR example as in Part 1, with no `store` folder in its data folder, and
press **Play**. It finds your `dm` by itself; if it doesn't, type `localhost` in the
address box. Your data appears with your styling, and browser edits appear as you
make them. The controls are the ones in [Using the app](#using-the-app).

### Use ParaView's styling instead: PVLink

PVLink shows the data as ParaView colours it, so there is no browser step and no
`abr_server` or Docker. You style the data in ParaView, with its colour-by array
and colormap, and the app shows that.

The table at the top of this guide compares the two.

To run it, after **Build and start the DataManager** and **Send data from
ParaView**:

1. In Unity Hub, choose **Add > Add project from disk** and pick
   `examples/unity/PVLink`. The first open takes several minutes.
2. Open `Assets/Scenes/Example.unity` and press **Play**. The data appears with
   ParaView's colours.
3. Leave it playing and change something in ParaView: set the DMLink Sender's
   colouring to another array, or change the Contour value and press **Apply**.
   The change appears in Unity.

Dragging, zooming, the time bar and right-click picking work as in the ABR
example, and a pick reports the same values. The PVLink and ABR examples can run
at the same time on the same data.

### Share what you made

Your content is the store, `media/datasets`. Copy the whole folder to others: they
view it as in Part 1, with nothing but the app.

## If something goes wrong

**Nothing appears, with the store inside the app (Part 1, A).** Check the folder
is named `store` and sits in the app's data folder, and that it holds `.states`:
copy the whole store folder, hidden folders included.

**Nothing appears, with a `dm`.** Check `dm` is running, and that
`dm ls --store <the store>` lists your project and a current state, marked `*`.

**ABR shows nothing, but the data is in `dm`.** The state has no ABR styling yet:
style it at <http://localhost:8000>.

**Browser edits don't reach Unity.** Check `enabled = true` in `abr_server.cfg`,
then `docker restart abr`. On Windows, check the firewall rule.

**`docker: ... name "/abr" is already in use`.** It's already created:
`docker start abr`.

**`dm: bind port 9010` error.** Another `dm` is already running. Stop it.

**"DataManager(s) announcing" in the Unity log.** Unity found more than one `dm` on
the network. Stop the extra one, or type `localhost` in the address box.

**ABR uses settings you didn't choose; its log says `Using external configuration
file`.** The `ABR_ROOT` environment variable points to an old `abr.json`. Clear
it, quit Unity Hub fully and reopen it.

**Wrong data shown.** Apps start on the current state. Move to the one you want
with the State bar's **<** and **>** (on a Quest, the right thumbstick up or
down), or, when authoring, open it in `abr_server`'s state list, which makes it
current for every app.

## If you used the older setup

| Older setup | Now |
| --- | --- |
| GitLab `abrengine` and `abrunitytools`, VPN or Box copies | GitHub `GregAbram/DataManager`, one clone |
| SendToABR.py plugin | DMLink.py: DMLink Domain and DMLink Sender filters |
| RunAPI and a media folder from Box | `dm --store media/datasets` and `abr_server` in Docker |
| `abr.json` in your home folder | Not needed; an `ABR_ROOT` variable left over from it overrides the example's settings |
| Triangles in an unstructured grid only | Any ParaView output: surfaces, lines and points |
| The Sculpting Vis build (ABR-DT) | `examples/unity/ABR` in the Unity Editor |

The full reference, including PVLink, Quest headsets and caching, is
[USER_GUIDE.md](USER_GUIDE.md).
