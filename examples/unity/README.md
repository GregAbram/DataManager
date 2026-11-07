# Unity examples

Two very small Unity projects that show data from a DataManager, each with one
scene that runs in the Editor, on Quest and on iOS:

| Project | Renderer |
|---|---|
| `PVLink` | ParaView-type rendering (`pvlink/ParaViewLinkUnity`) |
| `ABR` | ABR rendering (`abrengine`) |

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
  starts, and the DataManager is found on the LAN.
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

## Test

With a DataManager running, this checks that data appears, and saves what the
camera sees:

```bash
DM_TEST_ADDRESS=127.0.0.1 DM_TEST_SCREENSHOT=$PWD/shot.png Unity -batchmode \
  -projectPath examples/unity/PVLink -runTests -testPlatform PlayMode \
  -testResults results.xml -logFile test.log
```
