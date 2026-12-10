# How to Set Up ABR on Your Own Laptop

This guide sets up ABR on a Windows or Mac laptop with the DataManager: ParaView
sends data to a server called `dm`, you style it in a browser with `abr_server`,
and the ABR example in Unity shows it. Everything comes from one GitHub
repository, `GregAbram/DataManager`; the older setup with SendToABR.py, RunAPI and
abr.json is replaced.

For more detail, including PVLink, Quest headsets and caching, see the
[user guide](USER_GUIDE.md).

## What you will run

Four pieces run on the laptop at once: `dm`, ParaView, `abr_server` in Docker, and
Unity.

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
whichever state is current.

## Install

Install these first. Unity's first import and the build tools are the largest
downloads.

| What | Windows | Mac | Used for |
| --- | --- | --- | --- |
| [Git](https://git-scm.com/downloads) | Git for Windows | Comes with the Xcode Command Line Tools | Getting the code |
| Build tools | Visual Studio 2022 Build Tools, with **Desktop development with C++** (includes CMake and Ninja) | Xcode Command Line Tools (`xcode-select --install`), plus `brew install cmake ninja` | Building `dm` |
| [ParaView](https://www.paraview.org/download/) | 6.1.1 (the version tested) | 6.1.1 | Sending data |
| Unity Hub | Unity **6000.3.10f1** | Unity **6000.3.10f1** | Running the ABR app |
| [Docker Desktop](https://www.docker.com/products/docker-desktop/) | Yes | Yes | Running `abr_server` |

Android Build Support in Unity is only needed to build for a Quest headset.

## Get the code

The repository, `GregAbram/DataManager`, is public, so no GitHub account is
needed. Clone it and make the folder your data is stored in:

```
git clone https://github.com/GregAbram/DataManager.git
cd DataManager
mkdir media/datasets
```

On Windows, write `media\datasets`. Every later command runs from this
`DataManager` folder. `media/datasets` must stay where it is: `abr_server` reads
your data from it.

## Build and start the DataManager

`dm` stores what ParaView sends and serves it to `abr_server` and to Unity. You
build it once; the first build downloads zstd, so you need internet access.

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

## Send data from ParaView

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

## Style the data in the browser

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

## See it in Unity

The ABR example is a one-scene Unity project in the repository. It loads
ABREngine and the DataManager package from the same clone, so there is nothing
else to install.

1. In Unity Hub, choose **Add > Add project from disk** and pick
   `examples/unity/ABR`. The first open takes several minutes.
2. Open `Assets/Scenes/Example.unity` and press **Play**. It finds the `dm` on
   your laptop by itself; if it doesn't, type `localhost` in the address box.

Your data appears with your styling, and browser edits appear as you make them.

| To | Do |
| --- | --- |
| Turn the data | Left-drag |
| Zoom | Scroll |
| Move through time | The time bar under the address box, shown when the data has two or more time steps: **Play**, **Pause** or the slider |
| Pick | Right-click a glyph, ribbon or surface: it turns red, and every value there shows on the status line and in the Console. Right-click again to clear it |

On the first run ABR logs an error that it can't find a backup schema, then
makes one; ignore it.

## Use ParaView's styling instead: PVLink

PVLink shows the data as ParaView colours it, so there is no browser step and no
`abr_server` or Docker. You style the data in ParaView, with its colour-by array
and colormap, and the app shows that.

| | PVLink | ABR |
| --- | --- | --- |
| Where you style the data | ParaView | The browser, with `abr_server` |
| Looks | Colours and geometry as in ParaView; points as spheres, lines as tubes | ABR's colormaps, glyphs, ribbons and textures |
| What it needs | `dm` and ParaView with DMLink | `dm`, ParaView with DMLink, and `abr_server` in Docker |
| Shows data | As soon as ParaView sends it | Once the state has ABR styling |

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

## If something goes wrong

| What you see | What to try |
| --- | --- |
| Nothing appears | Check `dm` is running, and that `dm ls --store media/datasets` lists your project and a current state, marked `*` |
| ABR shows nothing, but the data is in `dm` | The state has no ABR styling yet: style it at <http://localhost:8000> |
| Browser edits don't reach Unity | Check `enabled = true` in `abr_server.cfg`, then `docker restart abr`. On Windows, check the firewall rule |
| `docker: ... name "/abr" is already in use` | It's already created: `docker start abr` |
| `dm: bind port 9010` error | Another `dm` is already running. Stop it |
| "DataManager(s) announcing" in the Unity log | Unity found more than one `dm` on the network. Stop the extra one, or type `localhost` in the address box |
| ABR uses settings you didn't choose; its log says `Using external configuration file` | The `ABR_ROOT` environment variable points to an old `abr.json`. Clear it, quit Unity Hub fully and reopen it |
| Wrong data shown | Apps follow the current state. Open the one you want in `abr_server`'s state list, which makes it current |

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
