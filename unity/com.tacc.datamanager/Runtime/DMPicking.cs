// Picking shared by every renderer (SPEC.md 17.6): a renderer turns a ray into
// a data address (17.2); DMPicker asks every renderer and calls the handlers;
// handlers read values through the DataManager (DMClient.GetValues), so the
// same handler works with PVLink, ABR, or both in one scene.
using System;
using System.Collections.Generic;
using UnityEngine;
#if DM_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace DataManager
{
    public enum DMPickKind
    {
        /// <summary>A point: a particle, a glyph.</summary>
        Point,
        /// <summary>A line (a polyline cell): a streamline.</summary>
        Line,
        /// <summary>A surface cell, hit in one of its triangles.</summary>
        Cell,
    }

    /// <summary>What was picked, in the terms of the KeyData as stored (SPEC.md 17.2).</summary>
    [Serializable]
    public struct DMDataAddress
    {
        /// <summary>The item's full address, e.g. "Org/Project/KeyData/Contour".</summary>
        public string Key;
        /// <summary>The time of the batch shown when it was picked (NaN for untimed).</summary>
        public double Time;
        /// <summary>The version shown, from that batch's manifest.</summary>
        public Hash128 Hash;
        public DMPickKind Kind;
        /// <summary>The point picked, or (Line, Cell) the nearest point to the hit.</summary>
        public int Point;
        /// <summary>Line, Cell: the cell's index among the item's cells.</summary>
        public int Cell;
        /// <summary>Cell: the three points of the triangle hit.</summary>
        public int[] Points;
        /// <summary>Cell: the hit's barycentric weights on Points.</summary>
        public float[] Weights;

        public override string ToString() =>
            Kind == DMPickKind.Point ? $"{Key} @ {Time}: point {Point}" : $"{Key} @ {Time}: {Kind.ToString().ToLower()} {Cell}, point {Point}";
    }

    /// <summary>One pick: what was hit, where, and whom to ask about it.</summary>
    public struct DMPick
    {
        public DMDataAddress Address;
        /// <summary>Where the ray hit, in world space.</summary>
        public Vector3 WorldPoint;
        /// <summary>How far along the ray.</summary>
        public float Distance;
        /// <summary>The client to read values from (GetValues, GetInfo).</summary>
        public DMClient Client;
        /// <summary>The renderer picked, for highlighting.</summary>
        public IDMPickSource Source;
    }

    /// <summary>A renderer that can be picked (PVLink's MeshReceiver, ABR's engine).</summary>
    public interface IDMPickSource
    {
        /// <summary>Whether it's picking now (some renderers need colliders built first).</summary>
        bool PickingEnabled { get; }
        /// <summary>The nearest item it shows along the ray. Hits either side of a surface.</summary>
        bool Raycast(Ray ray, out DMPick pick);
        /// <summary>Highlights what an address names, or stops: the smallest thing the
        /// renderer can (a point, a line), or else the whole item.</summary>
        void SetHighlight(DMDataAddress address, bool on);
        bool IsHighlighted(DMDataAddress address);
        void ClearHighlights();
    }

    /// <summary>Something done with each pick. Put it on a GameObject listed in a
    /// DMPicker's handlers, or add it with DMPicker.AddHandler.</summary>
    public abstract class DMPickHandler : MonoBehaviour
    {
        /// <summary>Called on the main thread, at once, for each pick. May be async:
        /// the picker doesn't wait for it.</summary>
        public abstract void OnPick(DMPick pick);
    }

    /// <summary>
    /// Picks the data under a ray: from the mouse (a button, with or without a
    /// modifier) or any ray given to Pick, such as a controller's. Asks every
    /// IDMPickSource in the scene, takes the nearest hit, and passes it to its
    /// handlers.
    /// </summary>
    public class DMPicker : MonoBehaviour
    {
        public enum Modifier { None, Ctrl, Alt, Shift }

        [Tooltip("Pick with the mouse. Off: only Pick(ray) picks.")]
        public bool UseMouse = true;
        [Tooltip("Mouse button: 0 left, 1 right, 2 middle.")]
        public int Button = 1;
        [Tooltip("Modifier key that must be held, and no other.")]
        public Modifier Hold = Modifier.None;
        [Tooltip("Camera for mouse rays; empty: the main camera.")]
        public Camera RayCamera;
        [Tooltip("GameObjects whose DMPickHandler components get each pick.")]
        public List<GameObject> Handlers = new List<GameObject>();

        /// <summary>Each pick, for code that would rather not be a component.</summary>
        public event Action<DMPick> Picked;

        private readonly List<DMPickHandler> _added = new List<DMPickHandler>();

        public void AddHandler(DMPickHandler h) { if (h != null && !_added.Contains(h)) _added.Add(h); }
        public void RemoveHandler(DMPickHandler h) => _added.Remove(h);

        /// <summary>Every pick source in the scene (enabled components only).</summary>
        public static List<IDMPickSource> Sources()
        {
            var list = new List<IDMPickSource>();
            foreach (var b in FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None))
                if (b is IDMPickSource s && b.isActiveAndEnabled) list.Add(s);
            return list;
        }

        /// <summary>Picks along a ray and calls the handlers. Returns whether anything was hit.</summary>
        public bool Pick(Ray ray)
        {
            bool found = false;
            var best = default(DMPick);
            foreach (var s in Sources())
            {
                if (!s.PickingEnabled || !s.Raycast(ray, out var p)) continue;
                if (!found || p.Distance < best.Distance)
                {
                    best = p;
                    found = true;
                }
            }
            if (!found) return false;
            foreach (var go in Handlers)
                if (go != null)
                    foreach (var h in go.GetComponents<DMPickHandler>()) Call(h, best);
            foreach (var h in _added.ToArray()) Call(h, best);
            Picked?.Invoke(best);
            return true;
        }

        private static void Call(DMPickHandler h, DMPick p)
        {
            try { h.OnPick(p); }
            catch (Exception e) { Debug.LogException(e); }
        }

        private void Update()
        {
            if (!UseMouse || !MousePressed(out Vector2 position)) return;
            var cam = RayCamera != null ? RayCamera : Camera.main;
            if (cam != null) Pick(cam.ScreenPointToRay(position));
        }

        private bool MousePressed(out Vector2 position)
        {
            position = default;
#if DM_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
            var mouse = Mouse.current;
            if (mouse == null) return false;   // no mouse (a headset)
            var b = Button == 0 ? mouse.leftButton : Button == 2 ? mouse.middleButton : mouse.rightButton;
            if (!b.wasPressedThisFrame) return false;
            var k = Keyboard.current;
            position = mouse.position.ReadValue();
            return Held(k != null && k.ctrlKey.isPressed, k != null && k.altKey.isPressed, k != null && k.shiftKey.isPressed);
#elif ENABLE_LEGACY_INPUT_MANAGER
            if (!Input.mousePresent || !Input.GetMouseButtonDown(Button)) return false;
            position = Input.mousePosition;
            return Held(Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl),
                        Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt),
                        Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift));
#else
            return false;   // no input system to read the mouse with
#endif
        }

        // The modifier asked for is held, and no other.
        private bool Held(bool ctrl, bool alt, bool shift)
        {
            switch (Hold)
            {
                case Modifier.Ctrl: return ctrl && !alt && !shift;
                case Modifier.Alt: return alt && !ctrl && !shift;
                case Modifier.Shift: return shift && !ctrl && !alt;
                default: return !ctrl && !alt && !shift;
            }
        }
    }
}
