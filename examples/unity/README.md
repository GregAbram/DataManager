# Unity examples

Two very small Unity projects that show data from a DataManager, each with one
scene that runs in the Editor, on Quest and on iOS:

| Project | Renderer |
|---|---|
| `PVLink` | ParaView-type rendering (`pvlink/ParaViewLinkUnity`) |
| `ABR` | ABR rendering (`abrengine`) |

Both also run across a tiled display wall, with the `com.tacc.wall` package
from [GregAbram/UnityWall](https://github.com/GregAbram/UnityWall), which
also has a wall demo with no data; see [WALL.md](../../WALL.md).

Each project's own code is a few lines in `Assets/Scripts`. What they share (the
view, the address box, and the build settings) is in `com.tacc.dmexample`. AR
examples, placed in a room by AprilTags, are in a separate repo.

Open a project with Unity 6000.3.10f1. Its packages load from this repo, so
keep the repo's folders as they are.

## Running

The [user guide](../../USER_GUIDE.md) goes through this from the start, on Windows.
Start a DataManager with a project in its store, then:

- **Editor:** open `Assets/Scenes/Example.unity` and press Play. Drag to turn the
  data; scroll to zoom. Leave the address empty to find the DataManager on the
  LAN, or enter `host` or `host:port` and press Connect.
- **Quest:** run **Tools > Example > Build Quest**, then install
  `Builds/Quest/<name>.apk`. The data appears 1 m in front of you when the app
  starts, and the DataManager is found on the LAN. To name one instead (a
  network that blocks discovery, or a lab with several), put its address in
  `/sdcard/DataManager/address.txt`, which both apps read; no rebuild needed:

  ```bat
  adb shell "mkdir -p /sdcard/DataManager; echo 10.0.0.49 > /sdcard/DataManager/address.txt"
  ```

  Use `host` or `host:port`; lines starting with `#` are comments. Each app
  needs All files access to read it (see Without a DataManager); a store on the
  headset still comes first.
- **iOS:** run **Tools > Example > Build iOS** on a Mac, then build `Builds/iOS` in
  Xcode. Drag to turn the data; pinch to zoom. Enter the DataManager's address:
  iOS blocks LAN discovery unless an app has Apple's multicast entitlement.

ABR needs a state with ABR styling; `abr_server` adds it to the current state.

In the Editor and on iOS, a time bar under the address box appears once the data
has two or more timesteps. **Play** steps every app following the state through
them, looping, and **Pause** stops where it is; the slider moves every app to a
timestep. The time is the DataManager's, so a slider in one app moves the
others too. On Quest, the right thumbstick steps through the timesteps: right
for the next, left for the previous; holding it repeats.

In the Editor and desktop builds, **right-click** picks. PVLink uses the
DataManager package's `DMPicker` with the shared `ReportValues` handler
(`com.tacc.dmexample`): it toggles the highlight (red) on the particle,
streamline or surface clicked, and reports every array's value there, read
from the DataManager, on the status line and in the console. ABR does the
same with the same two components, picking glyphs, ribbons and surfaces through
the engine's `ABRPickSource`; the same particle or streamline gives the same
report in both. Picking is off on Quest.

## Without a DataManager

An app with a store of its own serves it itself (the internal DataManager), with
no `dm` and no network. Copy a whole store, including `.states` and
`.visassets`, for example the `media\datasets` that `dm` serves. Time works the
same, but only this app follows it. Remove the store to go back to using `dm`.

- **Quest:** both examples use `/sdcard/DataManager/store`. Copy a store there
  once, and give each app All files access, which reading it needs:

  ```bat
  adb push media\datasets /sdcard/DataManager/store
  adb shell appops set edu.utexas.tacc.pvlinkexample MANAGE_EXTERNAL_STORAGE allow
  adb shell appops set edu.utexas.tacc.abrexample MANAGE_EXTERNAL_STORAGE allow
  ```

  Grant it again after installing an app afresh. An app that can't read the
  store says so in its log and looks for `dm` instead. A store in the app's own
  folder, `/sdcard/Android/data/<app id>/files/store`, comes first, for one app
  only.

- **Editor:** the folder is `store` in Unity's `Application.persistentDataPath`.

### Caching a DataManager

With a store **and** an address (on Quest, `address.txt`), the store caches
the DataManager at that address: everything it sends is kept in the store, and
shown from it when that DataManager can't be reached, such as away from the lab
network. A label then says the data shown is cached. Time, states and Play still
go through the DataManager while it's reachable, so the headset stays in step
with everyone else. An empty store is fine; it fills as you look at the data:

```bat
adb shell mkdir -p /sdcard/DataManager/store
```

Only timesteps you have looked at are cached so far (SPEC.md 15.9, step 2).

## Test

With a DataManager running, this checks that data appears, and saves what the
camera sees:

```bash
DM_TEST_ADDRESS=127.0.0.1 DM_TEST_SCREENSHOT=$PWD/shot.png Unity -batchmode \
  -projectPath examples/unity/PVLink -runTests -testPlatform PlayMode \
  -testResults results.xml -logFile test.log
```
