using System;
using System.Collections.Generic;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace IVLab.ABREngine
{
    /// <summary>
    /// Picks ABR data with the mouse: a click casts a ray from the main camera
    /// and, if it hits a surface, glyph or line, calls <c>onPick</c> on each
    /// listener's <see cref="ABRPickHandler"/>. Needs colliders, so it only
    /// finds anything while <c>ABREngine.Instance.Picking</c> is on.
    /// </summary>
    [Obsolete("Use DataManager.DMPicker: ABREngine's ABRPickSource gives data addresses shared with PVLink (SPEC.md 17.6).")]
    public class ABRPicker : MonoBehaviour
    {
        public List<GameObject> listeners = new List<GameObject>();

        [Tooltip("Mouse button that picks: 0 left, 1 right, 2 middle.")]
        public int button = 1;
        [Tooltip("Modifier that must be held, and no other: n none, c ctrl, a alt, s shift.")]
        public char modifier = 'n'; // n = none, c = ctrl, a = alt, s = shift

        public struct ABRPick
        {
            public Vector3 point;
            public Vector3 barycentric_weights;   // surfaces: of the picked triangle's corners
            public GameObject abrGameObject;
            public Guid guid;
            public int id;                        // surfaces: triangle index; glyphs and lines: which one
            public RawDataset dataset;
        };

        [Obsolete("Use DataManager.DMPickHandler (SPEC.md 17.6).")]
        public class ABRPickHandler : MonoBehaviour
        {
            public virtual  void onPick(ABRPick pick) { Debug.Log("baseclass pick"); }
        }

        /// <summary>Picks at the mouse, from the main camera.</summary>
        public void Raycast()
        {
            if (Camera.main == null)
                return;
#if ENABLE_INPUT_SYSTEM
            Vector2 mousePosition = Mouse.current.position.ReadValue();
#else
            Vector3 mousePosition = Input.mousePosition;
#endif
            Raycast(Camera.main.ScreenPointToRay(mousePosition));
        }

        /// <summary>
        /// Picks along a ray from anywhere (the mouse, a controller): if it
        /// hits a surface, glyph or line, calls the listeners and returns true.
        /// </summary>
        public bool Raycast(Ray ray)
        {
            // Surfaces are drawn two-sided: hit the back of their triangles too.
            bool backfaces = Physics.queriesHitBackfaces;
            Physics.queriesHitBackfaces = true;
            bool hitSomething;
            RaycastHit hit;
            try { hitSomething = Physics.Raycast(ray, out hit); }
            finally { Physics.queriesHitBackfaces = backfaces; }
            if (hitSomething)
            {
                ABRPick abrPick = new ABRPick();
                abrPick.point = hit.point;

                GameObject abrGO = hit.collider.gameObject;

                if (! abrGO.TryGetComponent<IVLab.ABREngine.InstanceId>(out IVLab.ABREngine.InstanceId pickId))
                {
                    return false;
                }

                if (abrGO.name.Contains("ABR Surface"))
                {
                    abrPick.abrGameObject = abrGO;
                    abrPick.id = hit.triangleIndex;
                    abrPick.barycentric_weights = hit.barycentricCoordinate;
                }
                else if (abrGO.name.Contains("ABR Glyph"))
                {
                    abrPick.id = pickId.id;
                    abrPick.abrGameObject = abrGO.transform.parent.parent.gameObject;
                }
                else if (abrGO.name.Contains("ABR Line"))
                {
                    abrPick.id = pickId.id;
                    abrPick.abrGameObject = abrGO.transform.parent.parent.gameObject;
                }
                else
                {
                    Debug.Log("Its not an ABR object");
                    return false;
                }

                if (! abrPick.abrGameObject.TryGetComponent<EncodedGameObject>(out EncodedGameObject ego))
                {
                    Debug.Log("picked an ABR object that does not have a EGO");
                    return false;
                }

                abrPick.guid = ego.Uuid;

                IDataImpression idi = ABREngine.Instance.GetDataImpression(ego.Uuid);
                if (idi == null)
                {
                    Debug.Log("No data impression found for pick");
                    return false;
                }

                if (ABREngine.Instance.Data.TryGetRawDataset(idi.GetKeyData()?.Path, out abrPick.dataset))
                {
                    Debug.Log("Picked dataset: " + abrPick.dataset.dataPath);
                }
                else
                {
                    Debug.Log("Picked dataset not found");
                }

                if (listeners != null)
                    foreach (GameObject listener in listeners)
                    {
                        ABRPickHandler handler = listener != null ? listener.GetComponent<ABRPickHandler>() : null;
                        if (handler != null)
                            handler.onPick(abrPick);
                    }
                return true;
            }
            return false;
        }

        void Update()
        {
            bool b = false;
#if ENABLE_INPUT_SYSTEM
            // No mouse (e.g. a Quest): nothing to pick with.
            var mouse = Mouse.current;
            if (mouse == null)
                return;
            // Numbered as Input.GetMouseButtonDown numbers them.
            switch (button)
            {
                case 0: b = mouse.leftButton.wasPressedThisFrame; break;
                case 1: b = mouse.rightButton.wasPressedThisFrame; break;
                case 2: b = mouse.middleButton.wasPressedThisFrame; break;
            }

            var keyboard = Keyboard.current;
            bool c = keyboard != null && keyboard.ctrlKey.isPressed;
            bool a = keyboard != null && keyboard.altKey.isPressed;
            bool s = keyboard != null && keyboard.shiftKey.isPressed;
#else
            b = Input.GetMouseButtonDown(button);
            bool c = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            bool a = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            bool s = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
#endif
            if (b &&
                ((modifier == 'n' && !c && !a && !s) ||
                 (modifier == 'c' &&  c && !a && !s) ||
                 (modifier == 'a' && !c &&  a && !s) ||
                 (modifier == 's' && !c && !a &&  s)))
            {
                Raycast();
            }
        }
    }
}
