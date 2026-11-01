using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.XR;

// The view shared by the examples.
//   Editor and iOS: a plain camera. Drag turns the data; scroll or pinch zooms.
//     An address box names the DataManager; left empty, it is found by discovery.
//   Quest: the camera follows the headset, and the data is placed in front of
//     you when the app starts. The DataManager is found by discovery.
public class ExampleView : MonoBehaviour
{
    private const string AddressKey = "dm_address";
    private const float QuestDistance = 1f;

    [Tooltip("What drag turns, and what is placed in front of you on Quest.")]
    public Transform Content;

    // A renderer reports what it is doing here, for the address box.
    public Func<string> Status;

    // The user entered an address, while running.
    public event Action<string, int> AddressEntered;

    private static bool IsQuest => Application.platform == RuntimePlatform.Android;

    private Camera view;
    private bool placed;
    private bool dragging;
    private Vector2 lastPointer;
    private float lastPinch;
    private string address;

    // The saved address, "" for discovery. Read this before the renderer starts.
    public static string SavedHost => Split(PlayerPrefs.GetString(AddressKey, "")).host;
    public static int SavedPort => Split(PlayerPrefs.GetString(AddressKey, "")).port;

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
        if (IsQuest)
        {
            var pose = view.gameObject.AddComponent<TrackedPoseDriver>();
            pose.positionInput = new InputActionProperty(new InputAction(
                binding: "<XRHMD>/centerEyePosition", expectedControlType: "Vector3"));
            pose.rotationInput = new InputActionProperty(new InputAction(
                binding: "<XRHMD>/centerEyeRotation", expectedControlType: "Quaternion"));
            pose.ignoreTrackingState = true;
        }
    }

    private void Update()
    {
        if (IsQuest)
        {
            PlaceInFrontOnce();
        }
        else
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
        if (IsQuest)
        {
            return;
        }
        var scale = Mathf.Max(1f, Screen.dpi / 160f);
        GUI.matrix = Matrix4x4.Scale(Vector3.one * scale);
        GUILayout.BeginArea(new Rect(10, 40, Screen.width / scale - 20, 80));
        GUILayout.Label(Status?.Invoke() ?? "");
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
        GUILayout.EndArea();
    }
}
