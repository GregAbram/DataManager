using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.XR;
using TACC.Wall;

// The view shared by the examples.
//   Editor and iOS: a plain camera. Drag turns the data; scroll or pinch zooms.
//     An address box names the DataManager; left empty, it is found by discovery.
//   Quest: the camera follows the headset, and the data is placed in front of
//     you when the app starts. The DataManager is the one named in
//     /sdcard/DataManager/address.txt, else found by discovery. The right
//     thumbstick steps through time: right for the next timestep, left for the
//     previous. Up and down switch this headset to the previous or next of the
//     DataManager's states; a label in front of you names the state.
//   Everywhere: with a folder named store in the app's own folder, or on Quest
//     the shared /sdcard/DataManager/store (LocalStore), the data comes from it,
//     with no DataManager needed. With an address as well, that store caches
//     the DataManager at the address: what it sends is kept, and shown while it
//     can't be reached (SPEC.md 15).
//   Command line (desktop builds): -dm host[:port] names the DataManager, and
//     then no store is used unless -store <folder> names one (-store none:
//     never). -wallConfig wall.json runs the app on a tiled display wall
//     (com.tacc.wall, from GregAbram/UnityWall): the head node is driven as usual, and each tile shows
//     its piece of the head node's view, with no controls.
public class ExampleView : MonoBehaviour
{
    private const string AddressKey = "dm_address";
    private const float QuestDistance = 1f;

    [Tooltip("What drag turns, and what is placed in front of you on Quest.")]
    public Transform Content;

    // A renderer reports what it is doing here, for the address box.
    public Func<string> Status;
    // Something the user should know, such as cached data shown offline; on
    // Quest a label shows it whenever it changes. "" for nothing.
    public Func<string> Note;

    // The note for a store whose DataManager can't be reached, given the name
    // it reports: "host:port", or "discovery" when it was found by discovery
    // (a DataManager restarted on another machine is found again by itself).
    public static string OfflineNote(string offline) =>
        "Offline: showing cached data\n" + (offline == "discovery"
            ? "the DataManager can't be found"
            : offline + " can't be reached");

    // The user entered an address, while running.
    public event Action<string, int> AddressEntered;

    // A renderer with time sets these. The time bar (Play/Pause and a slider
    // over the timesteps) shows once there are two or more timesteps.
    public Func<double[]> Timesteps;     // sorted
    public Func<double> CurrentTime;     // time shown, NaN if none
    public Func<bool> Playing;
    public Action<double> MoveTo;
    public Action<bool> SetPlaying;

    // A renderer that can switch states sets these. Switching moves only this
    // app; other apps stay on the state they follow.
    public Func<string[]> StateNames;    // the DataManager's states, as last listed
    public Func<string> StateName;       // the state followed, "" until known
    public Action<string> SwitchState;
    public Action ListStates;            // asks for the list again

    private static bool IsQuest => Application.platform == RuntimePlatform.Android;

    private Camera view;
    private bool placed;
    private bool isTile;        // a wall tile: shows the head node's view, no controls
    private bool dragging;
    private Vector2 lastPointer;
    private float lastPinch;
    private string address;
    private int sliderIndex;
    private float heldUntil;   // the slider shows the user's choice until then
    private InputAction stick;  // Quest: the right thumbstick: time and states
    private int stickDirection; // ±1 time, ±2 state, 0 centred
    private float stickRepeatAt;
    private string shownState = "";
    private string shownNote = "";
    private TextMesh label;     // Quest: names the state for a few seconds
    private float labelUntil;

    // On Quest, a store every example app can use. Reading it needs All files
    // access, granted with adb (see the README).
    public const string SharedStore = "/sdcard/DataManager/store";

    // A store served in-process with no dm and no network (the internal
    // DataManager), or null to use a dm: a store in the app's own folder (on Quest
    // /sdcard/Android/data/<app id>/files/store), else on Quest the shared store.
    // Read this before the renderer starts.
    public static string LocalStore
    {
        get
        {
            var named = Arg("-store");
            if (named != null)
            {
                return named == "none" ? null : named;
            }
            if (Arg("-dm") != null)
            {
                return null;
            }
            var own = System.IO.Path.Combine(Application.persistentDataPath, "store");
            if (System.IO.Directory.Exists(own))
            {
                return own;
            }
            if (Application.platform != RuntimePlatform.Android || !System.IO.Directory.Exists(SharedStore))
            {
                return null;
            }
            if (CanRead(SharedStore))
            {
                return SharedStore;
            }
            Debug.LogWarning($"[Example] {SharedStore} is there but this app can't read it, so it looks " +
                $"for a DataManager instead. Grant All files access: adb shell appops set " +
                $"{Application.identifier} MANAGE_EXTERNAL_STORAGE allow");
            return null;
        }
    }

    // Without All files access, Android shows an app the folders in shared storage
    // but not the files in them.
    private static bool CanRead(string store)
    {
        try
        {
            foreach (var file in System.IO.Directory.EnumerateFiles(store, "*", System.IO.SearchOption.AllDirectories))
            {
                using (System.IO.File.OpenRead(file)) { }
                return true;
            }
        }
        catch (Exception)
        {
            return false;
        }
        // Empty, or only looks it: an empty store is fine, to be filled as a cache.
        return HasAllFilesAccess() == true;
    }

    // Android's All files access; null if it can't be told.
    private static bool? HasAllFilesAccess()
    {
        try
        {
            using (var env = new AndroidJavaClass("android.os.Environment"))
                return env.CallStatic<bool>("isExternalStorageManager");
        }
        catch (Exception)
        {
            return null;
        }
    }

    // On Quest, a DataManager address for every example app, so a lab can point
    // its headsets at its dm without rebuilding:
    //   adb shell "echo 10.0.0.49 > /sdcard/DataManager/address.txt"
    // The first line that isn't empty or a # comment: host or host:port.
    public const string AddressFile = "/sdcard/DataManager/address.txt";

    // The address to use, "" for none: the address file (Quest), else the one
    // typed in the app. With none, the renderer's own setting is kept (else
    // discovery). Read this before the renderer starts.
    public static string SavedHost => Split(Address).host;
    public static int SavedPort => Split(Address).port;

    private static string savedAddress;   // read once per launch
    private static string Address => savedAddress ?? (savedAddress = ReadAddress());

    // The value after `name` on the command line, or null.
    private static string Arg(string name)
    {
        var args = Environment.GetCommandLineArgs();
        for (var i = 1; i < args.Length - 1; i++)
        {
            if (args[i] == name)
            {
                return args[i + 1];
            }
        }
        return null;
    }

    private static string ReadAddress()
    {
        var named = Arg("-dm");
        if (named != null)
        {
            Debug.Log($"[Example] DataManager address {named}, from the command line");
            return named;
        }
        if (Application.platform == RuntimePlatform.Android)
        {
            if (System.IO.File.Exists(AddressFile))
            {
                try
                {
                    foreach (var line in System.IO.File.ReadAllLines(AddressFile))
                    {
                        var text = line.Trim();
                        if (text.Length > 0 && !text.StartsWith("#"))
                        {
                            Debug.Log($"[Example] DataManager address {text}, from {AddressFile}");
                            return text;
                        }
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[Example] can't read {AddressFile}: {e.Message}");
                }
            }
            else
            {
                WarnIfNoAllFilesAccess();
            }
        }
        return PlayerPrefs.GetString(AddressKey, "");
    }

    // Without All files access Android hides the files in /sdcard/DataManager,
    // so a missing address file or store may only be invisible.
    private static bool warnedAccess;

    private static void WarnIfNoAllFilesAccess()
    {
        if (warnedAccess || !System.IO.Directory.Exists("/sdcard/DataManager")) return;
        if (HasAllFilesAccess() != false) return;
        warnedAccess = true;
        Debug.LogWarning($"[Example] /sdcard/DataManager is there but this app can't read its files " +
            $"(address.txt, store). Grant All files access: adb shell appops set {Application.identifier} " +
            "MANAGE_EXTERNAL_STORAGE allow");
    }

    private static (string host, int port) Split(string text)
    {
        text = text.Trim();
        var colon = text.LastIndexOf(':');
        if (colon > 0 && int.TryParse(text[(colon + 1)..], out var port))
        {
            return (text[..colon], port);
        }
        return (text, 9010);
    }

    private void Awake()
    {
        view = Camera.main;
        address = PlayerPrefs.GetString(AddressKey, "");
        if (!IsQuest)
        {
            // Keep running unfocused: the data follows a shared clock, and with
            // several windows (a wall's tiles) only one can have focus.
            Application.runInBackground = true;
            // On a wall (com.tacc.wall); connecting happens in the background.
            var wall = TiledDisplayManager.Instance;
            if (wall.IsWall)
            {
                view.gameObject.AddComponent<WallView>().content = Content;
                isTile = wall.IsTile;
            }
        }
        if (IsQuest)
        {
            var pose = view.gameObject.AddComponent<TrackedPoseDriver>();
            pose.positionInput = new InputActionProperty(new InputAction(
                binding: "<XRHMD>/centerEyePosition", expectedControlType: "Vector3"));
            pose.rotationInput = new InputActionProperty(new InputAction(
                binding: "<XRHMD>/centerEyeRotation", expectedControlType: "Quaternion"));
            pose.ignoreTrackingState = true;

            stick = new InputAction(binding: "<XRController>{RightHand}/{Primary2DAxis}",
                expectedControlType: "Vector2");
            stick.Enable();
        }
    }

    private void OnDestroy()
    {
        stick?.Dispose();
    }

    private void Update()
    {
        if (IsQuest)
        {
            PlaceInFrontOnce();
            UseStick();
            ShowStateChanges();
            Measure();
        }
        else if (!isTile)
        {
            Turn();
            Zoom();
        }
    }

    // The headset's first pose arrives a few frames after the app starts.
    private void PlaceInFrontOnce()
    {
        var head = view.transform;
        if (placed || head.localPosition == Vector3.zero)
        {
            return;
        }
        var forward = Vector3.ProjectOnPlane(head.forward, Vector3.up).normalized;
        Content.position = head.position + forward * QuestDistance;
        placed = true;
    }

    // Right thumbstick: right steps to the next timestep, left to the previous;
    // a flick moves one step, holding repeats, and stepping stops Play. Up
    // switches to the previous state, down to the next, once per push.
    private void UseStick()
    {
        var v = stick?.ReadValue<Vector2>() ?? Vector2.zero;
        var horizontal = Mathf.Abs(v.x) >= Mathf.Abs(v.y);
        var a = horizontal ? v.x : v.y;
        var direction = a > 0.6f ? 1 : a < -0.6f ? -1 : 0;
        if (direction == 0)
        {
            if (v.magnitude < 0.3f)
            {
                stickDirection = 0;
            }
            return;
        }
        var code = horizontal ? direction : 2 * direction;
        var now = Time.unscaledTime;
        if (code == stickDirection && (!horizontal || now < stickRepeatAt))
        {
            return;
        }
        stickRepeatAt = now + (code == stickDirection ? 0.15f : 0.4f);
        stickDirection = code;
        if (horizontal)
        {
            Step(direction);
        }
        else
        {
            NextState(-direction);
        }
    }

    // The DataManager's states, sorted by name.
    private string[] SortedStates()
    {
        var names = (string[])(StateNames?.Invoke() ?? new string[0]).Clone();
        Array.Sort(names, StringComparer.OrdinalIgnoreCase);
        return names;
    }

    // Switches this app to the next (+1) or previous (-1) state, wrapping.
    private void NextState(int delta)
    {
        ListStates?.Invoke();   // so a state made since is there next time
        var names = SortedStates();
        var current = StateName?.Invoke() ?? "";
        if (names.Length == 0 || SwitchState == null)
        {
            ShowLabel("No states yet");
            return;
        }
        var i = Array.IndexOf(names, current);
        if (names.Length == 1 && i == 0)
        {
            ShowLabel($"{current}\n(the only state)");
            return;
        }
        var next = i < 0 ? 0 : (i + delta + names.Length) % names.Length;
        SwitchState(names[next]);
        ShowLabel($"{names[next]}\n{next + 1} of {names.Length}, loading");
    }

    // Names the state whenever it changes: on connecting, after a switch, or
    // when the DataManager's current state changes for an app following it.
    private void ShowStateChanges()
    {
        var name = StateName?.Invoke() ?? "";
        if (name != shownState && name.Length > 0)
        {
            shownState = name;
            var names = SortedStates();
            var i = Array.IndexOf(names, name);
            ShowLabel(i >= 0 && names.Length > 1 ? $"{name}\n{i + 1} of {names.Length}" : name);
        }
        var note = Note?.Invoke() ?? "";
        if (note != shownNote)
        {
            shownNote = note;
            if (note.Length > 0)
            {
                ShowLabel(note, 6f);
            }
        }
        if (label != null && label.gameObject.activeSelf && Time.unscaledTime > labelUntil)
        {
            label.gameObject.SetActive(false);
        }
    }

    // A label below the line of sight, following the head, for a few seconds.
    private void ShowLabel(string text, float seconds = 3f)
    {
        if (!IsQuest)
        {
            return;   // the state bar shows it
        }
        if (label == null)
        {
            var go = new GameObject("State label");
            go.transform.SetParent(view.transform, false);
            go.transform.localPosition = new Vector3(0f, -0.12f, 0.6f);
            label = go.AddComponent<TextMesh>();
            label.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            go.GetComponent<MeshRenderer>().sharedMaterial = label.font.material;
            label.fontSize = 64;
            label.characterSize = 0.004f;
            label.anchor = TextAnchor.MiddleCenter;
            label.alignment = TextAlignment.Center;
        }
        label.text = text;
        label.gameObject.SetActive(true);
        labelUntil = Time.unscaledTime + seconds;
    }

    // Moves every app following the state one timestep forward or back.
    private void Step(int direction)
    {
        var times = Timesteps?.Invoke();
        if (times == null || times.Length < 2 || MoveTo == null)
        {
            return;
        }
        if (Playing?.Invoke() ?? false)
        {
            SetPlaying?.Invoke(false);
        }
        if (Time.unscaledTime > heldUntil)
        {
            sliderIndex = IndexOf(times, CurrentTime?.Invoke() ?? double.NaN);
        }
        var next = Mathf.Clamp(sliderIndex + direction, 0, times.Length - 1);
        if (next != sliderIndex)
        {
            sliderIndex = next;
            heldUntil = Time.unscaledTime + 0.5f;
            MoveTo(times[next]);
            stepTarget = times[next];
            stepStarted = Time.realtimeSinceStartup;
        }
    }

    // Quest: logs memory every 10 s, and the time each thumbstick step takes to
    // show, with memory then (adb logcat -s Unity | grep Measure).
    private double stepTarget = double.NaN;
    private float stepStarted, nextMemoryLog;

    private void Measure()
    {
        var shown = CurrentTime?.Invoke() ?? double.NaN;
        if (!double.IsNaN(stepTarget) && shown == stepTarget)
        {
            Debug.Log($"[Measure] step to t={stepTarget:G4} took {Time.realtimeSinceStartup - stepStarted:F2} s; {Memory()}");
            stepTarget = double.NaN;
        }
        if (Time.realtimeSinceStartup >= nextMemoryLog)
        {
            nextMemoryLog = Time.realtimeSinceStartup + 10f;
            Debug.Log($"[Measure] t={shown:G4}; {Memory()}");
        }
    }

    // The process's physical memory now and at its peak (from Linux), the C#
    // heap, and Unity's own allocations, in MB.
    private static string Memory()
    {
        string rss = "?", peak = "?";
        try
        {
            foreach (var line in System.IO.File.ReadAllLines("/proc/self/status"))
            {
                if (line.StartsWith("VmRSS:")) rss = Kb(line);
                else if (line.StartsWith("VmHWM:")) peak = Kb(line);
            }
        }
        catch (Exception)
        {
        }
        long mb = 1024 * 1024;
        return $"resident {rss} MB, peak {peak} MB, C# heap {GC.GetTotalMemory(false) / mb} MB, " +
               $"Unity {UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / mb} MB";
    }

    private static string Kb(string line)
    {
        var parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 && long.TryParse(parts[1], out var kb) ? (kb / 1024).ToString() : "?";
    }

    private void Turn()
    {
        var pointer = Pointer.current;
        var touches = Touchscreen.current?.touches;
        if (pointer == null || (touches != null && CountTouches() > 1))
        {
            dragging = false;
            return;
        }
        var position = pointer.position.ReadValue();
        var pressed = pointer.press.isPressed && GUIUtility.hotControl == 0;
        if (pressed && dragging)
        {
            var delta = (position - lastPointer) * 0.3f;
            Content.Rotate(view.transform.up, -delta.x, Space.World);
            Content.Rotate(view.transform.right, delta.y, Space.World);
        }
        dragging = pressed;
        lastPointer = position;
    }

    private void Zoom()
    {
        var amount = (Mouse.current?.scroll.ReadValue().y ?? 0f) * 0.002f;
        if (CountTouches() == 2)
        {
            var touches = Touchscreen.current.touches;
            var pinch = Vector2.Distance(Touch(touches, 0), Touch(touches, 1));
            if (lastPinch > 0f)
            {
                amount = (pinch - lastPinch) * 0.005f;
            }
            lastPinch = pinch;
        }
        else
        {
            lastPinch = 0f;
        }
        var distance = Mathf.Clamp(view.transform.position.z + amount, -20f, -0.2f);
        view.transform.position = new Vector3(0f, 0f, distance);
    }

    private static int CountTouches()
    {
        var count = 0;
        if (Touchscreen.current != null)
        {
            foreach (var touch in Touchscreen.current.touches)
            {
                if (touch.press.isPressed)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static Vector2 Touch(UnityEngine.InputSystem.Utilities.ReadOnlyArray<UnityEngine.InputSystem.Controls.TouchControl> touches, int pressedIndex)
    {
        foreach (var touch in touches)
        {
            if (touch.press.isPressed && pressedIndex-- == 0)
            {
                return touch.position.ReadValue();
            }
        }
        return Vector2.zero;
    }

    private void OnGUI()
    {
        if (IsQuest || isTile)
        {
            return;
        }
        var scale = Mathf.Max(1f, Screen.dpi / 160f);
        GUI.matrix = Matrix4x4.Scale(Vector3.one * scale);
        GUILayout.BeginArea(new Rect(10, 40, Screen.width / scale - 20, 120));
        var note = Note?.Invoke() ?? "";
        GUILayout.Label((Status?.Invoke() ?? "") + (note.Length > 0 ? "; " + note.Replace("\n", " ") : ""));
        GUILayout.BeginHorizontal();
        GUILayout.Label("DataManager", GUILayout.ExpandWidth(false));
        address = GUILayout.TextField(address);
        if (GUILayout.Button("Connect", GUILayout.ExpandWidth(false)))
        {
            PlayerPrefs.SetString(AddressKey, address.Trim());
            PlayerPrefs.Save();
            var (host, port) = Split(address);
            AddressEntered?.Invoke(host, port);
        }
        GUILayout.EndHorizontal();
        StateBar();
        TimeBar();
        GUILayout.EndArea();
    }

    // The state followed, with buttons for the previous and next state.
    private void StateBar()
    {
        var name = StateName?.Invoke() ?? "";
        if (SwitchState == null || name.Length == 0)
        {
            return;
        }
        GUILayout.BeginHorizontal();
        GUILayout.Label("State", GUILayout.ExpandWidth(false));
        if (GUILayout.Button("<", GUILayout.Width(30)))
        {
            NextState(-1);
        }
        GUILayout.Label(name, GUILayout.ExpandWidth(false));
        if (GUILayout.Button(">", GUILayout.Width(30)))
        {
            NextState(1);
        }
        GUILayout.EndHorizontal();
    }

    // Play/Pause, and a slider that moves every app following the state to a
    // timestep. While the user drags, the slider shows their choice rather
    // than the time shown, which catches up a moment later.
    private void TimeBar()
    {
        var times = Timesteps?.Invoke();
        if (times == null || times.Length < 2 || MoveTo == null)
        {
            return;
        }
        if (GUIUtility.hotControl != 0)
        {
            heldUntil = Time.unscaledTime + 0.5f;
        }
        if (Time.unscaledTime > heldUntil)
        {
            sliderIndex = IndexOf(times, CurrentTime?.Invoke() ?? double.NaN);
        }
        sliderIndex = Mathf.Clamp(sliderIndex, 0, times.Length - 1);

        GUILayout.BeginHorizontal();
        var playing = Playing?.Invoke() ?? false;
        if (SetPlaying != null && GUILayout.Button(playing ? "Pause" : "Play", GUILayout.Width(60)))
        {
            SetPlaying(!playing);
        }
        var chosen = Mathf.RoundToInt(GUILayout.HorizontalSlider(sliderIndex, 0, times.Length - 1));
        if (chosen != sliderIndex)
        {
            sliderIndex = chosen;
            heldUntil = Time.unscaledTime + 0.5f;
            MoveTo(times[chosen]);
        }
        GUILayout.Label($"t = {times[sliderIndex]:G4}", GUILayout.Width(100));
        GUILayout.EndHorizontal();
    }

    // The last timestep at or before t (0 if none).
    private static int IndexOf(double[] times, double t)
    {
        if (double.IsNaN(t))
        {
            return 0;
        }
        var i = Array.BinarySearch(times, t);
        return i >= 0 ? i : Math.Max(0, ~i - 1);
    }
}
