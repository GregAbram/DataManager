using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using DataManager;
using UnityEngine;
using UnityEngine.Rendering;

namespace ParaViewLink
{
    /// <summary>
    /// Shows a DataManager state (SPEC.md 14 in the DataManager repository) in
    /// the scene: every KeyData item its `data` list names becomes a mesh under
    /// this SimContainer, coloured by its colour-by array through the
    /// ScalarField material. The data can come from several projects.
    ///
    /// Data comes from a DataManager over the network (DataManagerHost, or
    /// discovery when empty) or, with LocalStorePath set, straight from a
    /// store on this device with no network. With CacheFromDataManager too,
    /// that store caches the DataManager: what it sends is kept, and shown
    /// while it can't be reached (SPEC.md 15).
    ///
    /// Each batch is applied whole: meshes are built on a worker thread,
    /// uploaded into hidden back buffers, revealed together in one frame, and
    /// only then acknowledged (SPEC.md 9).
    /// </summary>
    [AddComponentMenu("ParaViewLink/Mesh Receiver")]
    public class MeshReceiver : MonoBehaviour, IDMPickSource
    {
        // ───────────────────────────────────────────────── Inspector ────

        [Header("DataManager")]
        [Tooltip("DataManager address. Empty: use discovery and connect when exactly one DataManager is announcing.")]
        public string DataManagerHost = "";
        public int DataManagerPort = 9010;
        public int DiscoveryPort = 9011;
        [Tooltip("DataManager state to show. Empty: the DataManager's current state.")]
        public string State = "";
        [Tooltip("Ask for compressed data. Worth it on Wi-Fi or cellular; not for a DataManager on this machine.")]
        public bool Compress = true;
        [Tooltip("Serve a store on this device instead of connecting (in-process DataManager).")]
        public string LocalStorePath = "";
        [Tooltip("With LocalStorePath: the store caches the DataManager above (DataManagerHost, or discovery when empty), and is shown from while it can't be reached.")]
        public bool CacheFromDataManager = false;
        [Tooltip("Sweep through the data's timesteps, looping, once connected (otherwise it shows the state's current time).")]
        public bool PlayOnStart = false;
        [Tooltip("Timesteps per second for Play; 0 = as fast as every client of the state can go.")]
        public float PlaybackRate = 5f;
        [Tooltip("Move to the newest time whenever ParaView writes a newer one. Moves every client of the state.")]
        public bool FollowLive = true;

        [Header("Coordinates")]
        [Tooltip("Fit the domain bounds into this SimContainer: its longest side spans the container, keeping its proportions.")]
        public bool AutoComputeTransform = true;
        [Tooltip("Which ParaView axis is up in the data. Z (the convention, SPEC.md 4): ParaView +Z " +
                 "(height) becomes Unity +Y (up) and ParaView +Y becomes Unity +Z (forward). Y: for data " +
                 "made Y-up, shown without the turn.")]
        public DataUpAxis UpAxis = DataUpAxis.Z;

        public enum DataUpAxis { Y, Z }

        // Turns the data so its up axis is Unity's +Y. Vertices are already in Unity's
        // frame (z negated, SPEC.md 4): ParaView +Z is Unity -Z, and +90 degrees about
        // x takes -Z to +Y and +Y to +Z.
        private Quaternion UpRotation => UpAxis == DataUpAxis.Z ? Quaternion.Euler(90f, 0f, 0f) : Quaternion.identity;
        private DataUpAxis _appliedUpAxis = DataUpAxis.Z;

        [Header("Appearance")]
        [Tooltip("Base material using the ScalarField shader. One copy is made per variable.")]
        public Material BaseScalarMaterial;
        [Tooltip("Colour of items with no colour-by array.")]
        public Color SolidColor = new Color(0.8f, 0.8f, 0.8f);
        [Tooltip("Base material using the ScalarPoints shader, for points (drawn as spheres). " +
                 "Empty: the package's PVLink_ScalarPoints material. One copy is made per variable.")]
        public Material BasePointMaterial;
        [Tooltip("Typical radius of drawn points, as a fraction of the domain diagonal. Each item's " +
                 "points are sized from their spacing, within 1/4 to 4 times this.")]
        public float PointSize = 0.004f;
        [Tooltip("Radius of drawn lines, as a fraction of the domain diagonal.")]
        public float LineWidth = 0.0015f;

        [Tooltip("Vertices per GPU mesh; bigger items are split into chunks. 4,000,000 (112 MB) fits Quest's 128 MB buffer limit.")]
        public int MaxChunkVertices = 4_000_000;

        [Header("Picking")]
        [Tooltip("Give each mesh shown a collider, so it can be picked with a ray (see Raycast, TryGetItem). " +
                 "Colliders are baked on a worker thread: a mesh becomes pickable a moment after it appears.")]
        [SerializeField] private bool picking = false;
        [Tooltip("Colour that highlighted items (SetHighlight) are blended toward.")]
        public Color HighlightColor = Color.red;
        [Tooltip("How far highlighted items are blended toward HighlightColor.")]
        [Range(0f, 1f)] public float HighlightAmount = 0.6f;

        [Header("Debug")]
        public bool VerboseLogging = false;

        // ──────────────────────────────────────────── Public state ──────

        public bool IsConnected => _client != null && _client.IsConnected;
        public bool IsConnecting => _client != null && !_client.IsConnected || _discovering;
        /// <summary>The state's clock: its time, and whether a sweep is running.</summary>
        public DMTimeState Time => _client != null ? _client.Time : new DMTimeState { Time = double.NaN };
        /// <summary>The state shown: its name, JSON and data list.</summary>
        public DMState CurrentState => _client?.State;
        /// <summary>Every timestep of the data shown, sorted (empty until known).</summary>
        public double[] Timesteps { get; private set; } = new double[0];
        public double CurrentTime { get; private set; }
        public DMClient Client => _client;
        /// <summary>With a store caching a DataManager: whether it can be
        /// reached (null otherwise, or until known).</summary>
        public DMUpstreamStatus? UpstreamStatus => _client?.UpstreamStatus;

        /// <summary>Names of the DataManager's states, from the last ListStates
        /// (asked for on connecting; empty until they arrive).</summary>
        public string[] StateNames { get; private set; } = new string[0];
        /// <summary>Asks the DataManager for its states again; StateNames updates
        /// when they arrive.</summary>
        public void ListStates() => _client?.ListStates();
        /// <summary>Follows another state, "" for the DataManager's current one.
        /// Only this app switches; other apps stay on the state they follow.</summary>
        public void SetState(string state)
        {
            State = state ?? "";
            _client?.SetState(State);
        }

        /// <summary>
        /// Whether the meshes shown have colliders, so they can be picked with
        /// a ray. Can be changed at any time: turning it on bakes colliders for
        /// what is shown, turning it off removes them. Each new mesh gets its
        /// collider a moment after it appears, baked off the main thread. Meshes
        /// are kept readable only while picking is on (to save memory), so
        /// meshes shown before it was turned on become pickable when their data
        /// next changes.
        /// </summary>
        public bool Picking
        {
            get => picking;
            set
            {
                if (picking == value) return;
                picking = value;
                foreach (var p in _pairs.Values)
                {
                    RemoveColliders(p.Back);
                    if (picking) Bake(p.Front);
                    else RemoveColliders(p.Front);
                }
            }
        }

        /// <summary>
        /// The DataManager item shown by a GameObject, such as the one a ray hit
        /// (RaycastHit.collider.gameObject): its full key, e.g.
        /// <c>Org/Project/KeyData/Contour</c>.
        /// </summary>
        public bool TryGetItem(GameObject go, out string key)
        {
            key = null;
            return go != null && _itemByObject.TryGetValue(go, out key);
        }

        // ──────────────────────────────── Picking (SPEC.md 17.6) ───────

        /// <summary>Whether picking is on (IDMPickSource).</summary>
        public bool PickingEnabled => picking;

        /// <summary>
        /// The nearest item shown along a ray, as a data address in the
        /// KeyData's stored indices (IDMPickSource; DMPicker calls it). Surfaces
        /// and tubes are hit on either side, through their colliders; points
        /// by a ray-to-point test against the spheres drawn. Picking must be on
        /// when an item is built: one built before is pickable from its next
        /// version. Other colliders, and hidden items, don't stop the ray.
        /// </summary>
        public bool Raycast(Ray ray, out DMPick pick)
        {
            pick = default;
            bool found = false;
            bool backfaces = Physics.queriesHitBackfaces;
            Physics.queriesHitBackfaces = true;
            RaycastHit[] hits;
            try { hits = Physics.RaycastAll(ray, Mathf.Infinity); }
            finally { Physics.queriesHitBackfaces = backfaces; }
            Array.Sort(hits, (x, y) => x.distance.CompareTo(y.distance));
            foreach (var hit in hits)
                if (AddressOf(hit, out pick)) { found = true; break; }
            if (PickPoint(ray, found ? pick.Distance : float.PositiveInfinity, out var point))
            {
                pick = point;
                found = true;
            }
            return found;
        }

        /// <summary>
        /// Highlights what an address names, or stops (IDMPickSource): a point
        /// or a line alone, or else (a surface cell) the whole item. Point and
        /// line highlights last while that version of the item is shown, since
        /// the same index means something else in another version; item
        /// highlights last until turned off. At most 16 points or lines are
        /// highlighted in each chunk of an item.
        /// </summary>
        public void SetHighlight(DMDataAddress a, bool on)
        {
            if (string.IsNullOrEmpty(a.Key)) return;
            bool changed;
            if (a.Kind == DMPickKind.Cell) changed = on ? _highlighted.Add(a.Key) : _highlighted.Remove(a.Key);
            else
            {
                if (!_pairs.TryGetValue(a.Key, out var pair) || pair.Hash != a.Hash) return;   // not what's shown
                if (!_elements.TryGetValue(a.Key, out var set)) _elements[a.Key] = set = new HashSet<long>();
                long e = ElementKey(a);
                changed = on ? set.Add(e) : set.Remove(e);
            }
            if (changed) ApplyColorRanges();
        }

        public bool IsHighlighted(DMDataAddress a)
        {
            if (string.IsNullOrEmpty(a.Key)) return false;
            if (a.Kind == DMPickKind.Cell) return _highlighted.Contains(a.Key);
            return _pairs.TryGetValue(a.Key, out var pair) && pair.Hash == a.Hash &&
                   _elements.TryGetValue(a.Key, out var set) && set.Contains(ElementKey(a));
        }

        /// <summary>Highlights a whole item (by full key), or stops.</summary>
        public void SetItemHighlight(string key, bool on)
        {
            if (key != null && (on ? _highlighted.Add(key) : _highlighted.Remove(key))) ApplyColorRanges();
        }

        /// <summary>Turns every highlight off.</summary>
        public void ClearHighlights()
        {
            if (_highlighted.Count == 0 && _elements.Count == 0) return;
            _highlighted.Clear();
            _elements.Clear();
            ApplyColorRanges();
        }

        // A highlighted point or line: its kind and index in one number.
        private static long ElementKey(DMDataAddress a) =>
            a.Kind == DMPickKind.Line ? (1L << 40) | (uint)a.Cell : (uint)a.Point;

        // The address of a collider hit on a surface or tube chunk shown.
        private bool AddressOf(RaycastHit hit, out DMPick pick)
        {
            pick = default;
            var go = hit.collider != null ? hit.collider.gameObject : null;
            if (!TryGetItem(go, out var key) || !_pairs.TryGetValue(key, out var pair)) return false;
            ChunkObject chunk = null;
            foreach (var c in pair.Front.Chunks)
                if (c.Go == go) { chunk = c; break; }
            if (chunk == null || !chunk.Renderer.enabled || chunk.Map == null || chunk.Map.IsSprites) return false;
            if (!HitTriangle(chunk, hit, out int t, out int i0, out int i1, out int i2, out Vector3 w)) return false;
            var map = chunk.Map;
            int r = map.RunOfTriangle(t);
            if (r < 0) return false;
            var address = new DMDataAddress { Key = key, Time = CurrentTime, Hash = pair.Hash, Cell = map.RunCell[r] };
            int nearest = w.x >= w.y && w.x >= w.z ? i0 : w.y >= w.z ? i1 : i2;
            if (map.LinePoints != null)
            {
                // A tube: its line, and the line's point nearest the hit.
                address.Kind = DMPickKind.Line;
                int j = Mathf.Clamp((nearest - map.RunFirstVertex[r]) / KeyDataGeometry.TubeSides, 0, map.RunPointCount(r) - 1);
                address.Point = map.LinePoints[map.RunPoints[r] + j];
            }
            else
            {
                address.Kind = DMPickKind.Cell;
                int P(int v) => map.VertexPoint != null ? map.VertexPoint[v] : v;
                address.Points = new[] { P(i0), P(i1), P(i2) };
                address.Weights = new[] { w.x, w.y, w.z };
                address.Point = P(nearest);
            }
            pick = new DMPick { Address = address, WorldPoint = hit.point, Distance = hit.distance, Client = _client, Source = this };
            return true;
        }

        // The triangle a hit is on, in the chunk's mesh, with its vertices and
        // the hit's barycentric weights. PhysX's mesh cleaning can renumber a
        // collider's triangles, so hit.triangleIndex is used only if the hit
        // lies on that triangle; otherwise the mesh is searched.
        private static bool HitTriangle(ChunkObject c, RaycastHit hit, out int t, out int i0, out int i1, out int i2,
                                        out Vector3 w)
        {
            t = -1; i0 = i1 = i2 = 0; w = default;
            var mesh = c.Mesh;
            if (mesh == null || !mesh.isReadable) return false;
            Vector3 local = c.Go.transform.InverseTransformPoint(hit.point);
            using (var data = Mesh.AcquireReadOnlyMeshData(mesh))
            {
                var md = data[0];
                var vertices = md.GetVertexData<ScalarVertex>();
                int triangles = md.GetSubMesh(0).indexCount / 3;
                bool u16 = md.indexFormat == IndexFormat.UInt16;
                var ix16 = u16 ? md.GetIndexData<ushort>() : default;
                var ix32 = u16 ? default : md.GetIndexData<int>();
                int Index(int k) => u16 ? ix16[k] : ix32[k];

                // How far the hit is from triangle k, and its weights there.
                float Off(int k, out Vector3 bw)
                {
                    Vector3 a = vertices[Index(3 * k)].Position, b = vertices[Index(3 * k + 1)].Position,
                            d = vertices[Index(3 * k + 2)].Position;
                    bw = Barycentric(local, a, b, d);
                    Vector3 on = bw.x * a + bw.y * b + bw.z * d;
                    float size = (a - b).magnitude + (b - d).magnitude + (d - a).magnitude;
                    bool inside = bw.x >= -1e-3f && bw.y >= -1e-3f && bw.z >= -1e-3f;
                    return inside ? (on - local).magnitude / Mathf.Max(size, 1e-12f) : float.PositiveInfinity;
                }

                int k0 = hit.triangleIndex;
                if (k0 >= 0 && k0 < triangles && Off(k0, out w) < 0.01f) t = k0;
                else
                {
                    float best = 0.01f;
                    for (int k = 0; k < triangles; k++)
                    {
                        float off = Off(k, out var bw);
                        if (off < best) { best = off; t = k; w = bw; }
                    }
                }
                if (t < 0) return false;
                i0 = Index(3 * t); i1 = Index(3 * t + 1); i2 = Index(3 * t + 2);
                return true;
            }
        }

        private static Vector3 Barycentric(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 v0 = b - a, v1 = c - a, v2 = p - a;
            float d00 = Vector3.Dot(v0, v0), d01 = Vector3.Dot(v0, v1), d11 = Vector3.Dot(v1, v1);
            float d20 = Vector3.Dot(v2, v0), d21 = Vector3.Dot(v2, v1);
            float den = d00 * d11 - d01 * d01;
            if (Mathf.Abs(den) < 1e-30f) return new Vector3(1, 0, 0);
            float v = (d11 * d20 - d01 * d21) / den, u = (d00 * d21 - d01 * d20) / den;
            return new Vector3(1 - v - u, v, u);
        }

        // The nearest point sphere along a ray, closer than `limit` (world
        // distance): a ray-to-point test over each sprite chunk's centres.
        private bool PickPoint(Ray ray, float limit, out DMPick pick)
        {
            pick = default;
            bool found = false;
            foreach (var kv in _pairs)
            {
                var pair = kv.Value;
                if (pair.Shown == null || !pair.Shown.Sprites) continue;
                foreach (var c in pair.Front.Chunks)
                {
                    var map = c.Map;
                    if (map == null || !map.IsSprites || !c.Renderer.enabled) continue;
                    var toLocal = c.Go.transform.worldToLocalMatrix;
                    Vector3 o = toLocal.MultiplyPoint3x4(ray.origin), dir = toLocal.MultiplyVector(ray.direction);
                    float scale = dir.magnitude;   // local units per world unit (the scale is uniform)
                    if (scale < 1e-20f) continue;
                    dir /= scale;
                    float radius = pair.Shown.PointRadius;
                    for (int i = 0; i < map.Centers.Length; i++)
                    {
                        Vector3 to = map.Centers[i] - o;
                        float along = Vector3.Dot(to, dir);
                        if (along < 0) continue;
                        float r = map.Radii != null && map.Radii[i] > 0 ? map.Radii[i] : radius;
                        float d2 = (to - along * dir).sqrMagnitude;
                        if (d2 > r * r) continue;
                        float world = (along - Mathf.Sqrt(r * r - d2)) / scale;   // where the ray enters the sphere
                        if (world >= limit) continue;
                        limit = world;
                        found = true;
                        pick = new DMPick
                        {
                            Address = new DMDataAddress
                            {
                                Key = kv.Key, Time = CurrentTime, Hash = pair.Hash,
                                Kind = DMPickKind.Point, Point = map.FirstPoint + i, Cell = -1,
                            },
                            WorldPoint = ray.GetPoint(Mathf.Max(world, 0)),
                            Distance = Mathf.Max(world, 0),
                            Client = _client,
                            Source = this,
                        };
                    }
                }
            }
            return found;
        }

        /// <summary>Moves every client of the state to time t.</summary>
        public void MoveTo(double t) => _client?.MoveTo(t);
        public void Seek(double t) => MoveTo(t);
        /// <summary>Sweeps through every timestep, looping, at PlaybackRate.</summary>
        public void Play()
        {
            if (_client == null || Timesteps.Length < 2) return;
            _client.Sweep(Timesteps[0], Timesteps[Timesteps.Length - 1], Timesteps.Length - 1, PlaybackRate, DMSweepMode.Loop);
        }
        public void Pause() => _client?.Pause();
        /// <summary>Moves by `delta` timesteps from the current time.</summary>
        public void Step(int delta)
        {
            if (_client == null || Timesteps.Length == 0) return;
            int i = Array.BinarySearch(Timesteps, CurrentTime);
            if (i < 0) i = Math.Max(0, ~i - (delta > 0 ? 1 : 0));
            _client.MoveTo(Timesteps[Mathf.Clamp(i + delta, 0, Timesteps.Length - 1)]);
        }

        // ───────────────────────────────────────── Scene state ──────────

        // One GPU mesh of an item (MeshChunk): items too big for one buffer have several.
        private sealed class ChunkObject
        {
            public GameObject Go;
            public MeshRenderer Renderer;
            public Mesh Mesh;
            public bool Sprites;       // points: picked by a ray-to-point test, not a collider
            public Task Bake;          // baking Mesh for a collider, on a worker thread
            public PickMap Map;        // while picking: its stored cells and points (KeyDataGeometry)
        }

        // An item's front or back buffer: its transform, and its chunks as children.
        private sealed class MeshInstance
        {
            public GameObject Go;
            public readonly List<ChunkObject> Chunks = new List<ChunkObject>();
            public Vector3 Origin;     // of the vertices (BuiltMesh.Origin, Unit)
            public float Unit = 1f;
        }

        private sealed class MeshPair
        {
            public GameObject Parent;
            public MeshInstance Front, Back;
            public BuiltMesh Shown;
            public Hash128 Hash;       // the version shown, from its batch's manifest

            public void Swap()
            {
                (Front, Back) = (Back, Front);
                Front.Go.SetActive(true);
                Back.Go.SetActive(false);
            }
        }

        private DMClient _client;
        private bool _discovering;
        private bool _startedPlaying;
        private ulong _rangeRequest;
        private string[] _items = new string[0];
        private readonly Dictionary<string, Bounds> _domains = new Dictionary<string, Bounds>();   // per project, Unity frame
        private readonly Dictionary<string, MeshPair> _pairs = new Dictionary<string, MeshPair>();
        private readonly Dictionary<string, DMColormap> _colormaps = new Dictionary<string, DMColormap>();
        private readonly Dictionary<string, Texture2D> _textures = new Dictionary<string, Texture2D>();
        private readonly Dictionary<string, Material> _materials = new Dictionary<string, Material>();
        private readonly Dictionary<string, Material> _pointMaterials = new Dictionary<string, Material>();
        private readonly Dictionary<string, bool> _visible = new Dictionary<string, bool>();
        private readonly Dictionary<GameObject, string> _itemByObject = new Dictionary<GameObject, string>();
        private readonly HashSet<string> _highlighted = new HashSet<string>();
        // Highlighted points and lines (ElementKey) of the version shown, per item.
        private readonly Dictionary<string, HashSet<long>> _elements = new Dictionary<string, HashSet<long>>();
        // Meshes replaced while a bake still read them; destroyed when it ends.
        private readonly List<(Task bake, Mesh mesh)> _orphans = new List<(Task, Mesh)>();
        private Material _solidMaterial, _solidPointMaterial;
        private Texture2D _solidTexture;
        private Bounds _pvBounds;          // Unity frame
        private bool _haveBounds;
        private Vector3 _coordPos = Vector3.zero, _coordScale = Vector3.one;

        private DMBatch _pendingBatch;
        private Task<List<BuiltMesh>> _pendingBuild;

        private void Log(string m) { if (VerboseLogging) Debug.Log("[ParaViewLink] " + m); }

        private static void SafeDestroy(UnityEngine.Object o)
        {
            if (Application.isPlaying) Destroy(o); else DestroyImmediate(o);
        }

        // ───────────────────────────────────────── Lifecycle ────────────

        private void Awake()
        {
            Application.runInBackground = true;
            var mr = GetComponent<MeshRenderer>();
            if (mr != null) mr.enabled = false;   // the container cube is an editor handle only
        }

        private void OnEnable()
        {
            if (!string.IsNullOrEmpty(LocalStorePath) && CacheFromDataManager)
                Attach(DMClient.OpenStore(LocalStorePath, DataManagerHost, DataManagerPort, State,
                                          nativeKeyData: true, discoveryPort: DiscoveryPort));
            else if (!string.IsNullOrEmpty(LocalStorePath))
                Attach(DMClient.OpenStore(LocalStorePath, State, nativeKeyData: true));
            else if (!string.IsNullOrEmpty(DataManagerHost))
                ConnectToDataManager(DataManagerHost, DataManagerPort);
            else
                StartCoroutine(DiscoverAndConnect());
        }

        private void OnDisable()
        {
            StopAllCoroutines();
            DiscardPendingBuild();
            WaitForBakes();
            _client?.Dispose();
            _client = null;
            _pendingBatch = null;
            _pendingBuild = null;
            _discovering = false;
        }

        private IEnumerator DiscoverAndConnect()
        {
            _discovering = true;
            int lastCount = -1;
            while (_client == null)
            {
                var t = Task.Run(() => DMClient.Discover(DiscoveryPort, 3000));
                while (!t.IsCompleted) yield return null;
                var found = t.Result;
                if (found.Count == 1)
                {
                    Debug.Log($"[ParaViewLink] connecting to the discovered DataManager {found[0]}");
                    _discovering = false;
                    ConnectToDataManager(found[0].Address, found[0].Port);
                    yield break;
                }
                if (found.Count != lastCount)
                {
                    lastCount = found.Count;
                    Debug.LogWarning($"[ParaViewLink] {found.Count} DataManager(s) announcing; need exactly one " +
                                     "to auto-connect (set DataManagerHost, or call ConnectToDataManager). Still looking.");
                }
            }
            _discovering = false;
        }

        /// <summary>Lists DataManagers announcing on the LAN (blocks for timeoutMs).</summary>
        public List<DMAnnouncement> DiscoverDataManagers(int timeoutMs = 2500) =>
            DMClient.Discover(DiscoveryPort, timeoutMs);

        /// <summary>
        /// Serves a store on this device as a cache of the DataManager at
        /// host:port (host "": found by discovery), replacing the current
        /// connection: what the DataManager sends is kept in the store, and
        /// shown from it while it can't be reached (SPEC.md 15). Before the
        /// receiver is enabled this only records the settings, which
        /// OnEnable uses.
        /// </summary>
        public void CacheDataManager(string storePath, string host, int port)
        {
            LocalStorePath = storePath ?? "";
            DataManagerHost = host ?? "";
            DataManagerPort = port;
            CacheFromDataManager = true;
            if (!isActiveAndEnabled) return;
            OnDisable();
            OnEnable();
        }

        /// <summary>Connects (or re-connects) to a specific DataManager.</summary>
        public void ConnectToDataManager(string host, int port)
        {
            DataManagerHost = host;
            DataManagerPort = port;
            _client?.Dispose();
            Attach(DMClient.Connect(host, port, State, SystemInfo.deviceName, compress: Compress, nativeKeyData: true));
        }

        private void Attach(DMClient c)
        {
            _client = c;
            _startedPlaying = false;
            c.Connected += st =>
            {
                Debug.Log($"[ParaViewLink] connected to DataManager, state '{st}'");
                c.ListStates();
            };
            c.StateListReceived += (current, names) => StateNames = names;
            c.UpstreamStatusChanged += s => Debug.Log(s.IsOnline
                ? "[ParaViewLink] DataManager online; caching what it sends"
                : $"[ParaViewLink] DataManager {s.Offline} can't be reached; showing cached data");
            c.Disconnected += r => Debug.Log($"[ParaViewLink] DataManager connection lost ({r}); reconnecting");
            c.Rejected += (code, m) => Debug.LogWarning($"[ParaViewLink] DataManager refused the connection: {m}");
            c.Error += (code, m) => Debug.LogWarning($"[ParaViewLink] DataManager: {m}");
            c.StateChanged += st =>
            {
                if (!st.Exists) Debug.Log($"[ParaViewLink] DataManager state '{st.Name}' doesn't exist yet");
                // A state's data list: full addresses or Org/Project/* (SPEC.md 14.3).
                if (!SameItems(st.Data, _items))
                {
                    _items = st.Data;
                    c.SetItems(_items);
                    RequestRange();
                }
            };
            c.TimeRangeReceived += r =>
            {
                if (r.RequestId != _rangeRequest) return;
                Timesteps = r.Times;
                if (PlayOnStart && !_startedPlaying && Timesteps.Length > 1)
                {
                    _startedPlaying = true;
                    Play();
                }
            };
            c.DataNotice += t =>
            {
                RequestRange();
                if (FollowLive) c.MoveTo(t);
            };
            c.BatchReady += OnBatch;
        }

        private void RequestRange() => _rangeRequest = _client.GetTimeRange(_items);

        private static bool SameItems(string[] a, string[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        // A Visibility item names the KeyData of the same name in its project.
        private static string KeyDataFor(DMItem visibility) =>
            visibility.Project + "/KeyData/" + visibility.Name;

        // Colormaps are per variable, within a project.
        private static string ColormapKey(string project, string variable) => project + "/" + variable;

        private static Bounds? Union(Dictionary<string, Bounds> domains)
        {
            Bounds? all = null;
            foreach (var d in domains.Values)
            {
                if (all == null) all = d;
                else { var u = all.Value; u.Encapsulate(d); all = u; }
            }
            return all;
        }

        private void Update()
        {
            ApplyUpAxisIfChanged();
            FinishBakes();
            if (_client == null) return;
            if (_pendingBuild != null)
            {
                if (!_pendingBuild.IsCompleted) return;
                ApplyPendingBatch();
            }
            _client.Dispatch(1);
        }

        // ──────────────────────────────────────── Batches ───────────────

        private void OnBatch(DMBatch b)
        {
            // Colormaps in effect after this batch, for normalising colour values.
            var colormaps = new Dictionary<string, DMColormap>(_colormaps);
            foreach (var it in b.Items.Values)
                if (it.Colormap != null) colormaps[ColormapKey(it.Project, it.Name)] = it.Colormap;

            var domains = new Dictionary<string, Bounds>(_domains);
            foreach (var it in b.Items.Values)
                if (it.Bounds.HasValue) domains[it.Project] = DMConvert.Bounds(it.Bounds.Value);
            foreach (var key in b.Removed)
                if (key.EndsWith("/Bounds/domain")) domains.Remove(DMAddress.ProjectOf(key));
            Bounds? union = Union(domains);
            Bounds domain = union ?? _pvBounds;
            bool haveDomain = union.HasValue;

            // What to build: new or changed KeyData. A colormap whose range changed
            // needs no rebuild: ApplyColorRanges remaps in the shader.
            // Colormap keys are project/variable.
            // KeyData arrives as views of native memory (nativeKeyData): read in
            // place, released as soon as each mesh is built.
            var work = new List<KeyValuePair<string, DMKeyDataView>>();
            var workColorBy = new Dictionary<string, string>();
            foreach (var it in b.Items.Values)
                if (it.View != null)
                {
                    work.Add(new KeyValuePair<string, DMKeyDataView>(it.Key, it.View));
                    if (it.View.ColorBy != null) workColorBy[it.Key] = ColormapKey(it.Project, it.View.ColorBy);
                }
                else if (it.Type == "KeyData" && it.DecodeError != null)
                    Debug.LogWarning($"[ParaViewLink] {it.Key}: {it.DecodeError}");

            if (!haveDomain && work.Count > 0)
            {
                domain = DMConvert.Bounds(work[0].Value.Bounds);
                foreach (var w in work) domain.Encapsulate(DMConvert.Bounds(w.Value.Bounds));
            }
            float diag = haveDomain || work.Count > 0 ? domain.size.magnitude : 1f;
            float pointR = PointSize * diag, lineR = LineWidth * diag;

            // Meshes that get colliders stay within what PhysX can cook.
            int maxChunkVertices = picking ? Math.Min(MaxChunkVertices, KeyDataGeometry.PickingMaxVertices) : MaxChunkVertices;
            int maxChunkIndices = picking ? KeyDataGeometry.PickingMaxIndices : KeyDataGeometry.MaxChunkIndices;
            bool pickMaps = picking;
            _pendingBatch = b;
            _pendingBuild = Task.Run(() =>
            {
                var built = new List<BuiltMesh>();
                try
                {
                foreach (var w in work)
                {
                    var kd = w.Value;
                    Vector2? range = null;
                    workColorBy.TryGetValue(w.Key, out string cmKey);
                    if (cmKey != null && colormaps.TryGetValue(cmKey, out var cm))
                        range = new Vector2(cm.Min, cm.Max);
                    float r = kd.Topology == DMTopology.Points ? pointR : lineR;
                    BuiltMesh m;
                    try { m = KeyDataGeometry.Build(w.Key, kd, r, range, maxChunkVertices, maxChunkIndices, pickMaps); }
                    finally { kd.Native.Dispose(); }   // the native bytes are no longer needed
                    if (m != null)
                    {
                        m.ColorBy = cmKey;   // the project's colormap for this variable
                        built.Add(m);
                    }
                }
                }
                catch
                {
                    foreach (var m in built) m.Dispose();   // native arrays: free what was built
                    throw;
                }
                return built;
            });
        }

        // A build that will never be applied: free its native arrays when it ends.
        private void DiscardPendingBuild()
        {
            var task = _pendingBuild;
            if (task == null) return;
            task.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion)
                    foreach (var m in t.Result) m?.Dispose();
            });
        }

        private void ApplyPendingBatch()
        {
            var b = _pendingBatch;
            var task = _pendingBuild;
            _pendingBatch = null;
            _pendingBuild = null;
            var dropped = new List<string>();
            if (task.IsFaulted)
            {
                Debug.LogError($"[ParaViewLink] building batch {b.Id}: {task.Exception}");
                foreach (var it in b.Items.Values) if (it.Type == "KeyData") dropped.Add(it.Key);
            }

            // 1. Removals.
            foreach (var key in b.Removed)
            {
                DMAddress.Split(key, out string project, out string type, out string name);
                if (type == "KeyData" && _pairs.TryGetValue(key, out var pair))
                {
                    SetChunkCount(pair.Front, 0, key);   // frees their meshes
                    SetChunkCount(pair.Back, 0, key);
                    SafeDestroy(pair.Parent);
                    _pairs.Remove(key);
                    _highlighted.Remove(key);
                    _elements.Remove(key);
                }
                else if (type == "Visibility") _visible.Remove(project + "/KeyData/" + name);
                else if (type == "Colormap") _colormaps.Remove(ColormapKey(project, name));
                else if (type == "Bounds") _domains.Remove(project);
            }

            // 2. Domain (the union of the projects'), colormaps, visibility.
            bool domainChanged = false;
            foreach (var it in b.Items.Values)
            {
                if (it.Bounds.HasValue)
                {
                    _domains[it.Project] = DMConvert.Bounds(it.Bounds.Value);
                    domainChanged = true;
                }
                else if (it.Colormap != null) ApplyColormap(ColormapKey(it.Project, it.Name), it.Colormap);
                else if (it.Visible.HasValue) _visible[KeyDataFor(it)] = it.Visible.Value;
            }
            var union = Union(_domains);
            if (union.HasValue && (domainChanged || !_haveBounds || union.Value != _pvBounds))
            {
                _pvBounds = union.Value;
                _haveBounds = true;
                ComputeCoordTransform();
            }

            // 3. Meshes into back buffers, then reveal everything together.
            var swapped = new List<MeshPair>();
            var manifest = new Dictionary<string, Hash128>();
            foreach (var kv in b.Manifest) manifest[kv.Key] = kv.Value;
            if (!task.IsFaulted)
            {
                var built = task.Result;
                if (!_haveBounds && built.Count > 0 && AutoComputeTransform)
                {
                    _pvBounds = built[0].Bounds;
                    foreach (var m in built) _pvBounds.Encapsulate(m.Bounds);
                    _haveBounds = true;
                    ComputeCoordTransform();
                }
                foreach (var m in built)
                {
                    try
                    {
                        if (!_pairs.TryGetValue(m.Name, out var pair)) _pairs[m.Name] = pair = CreatePair(m.Name);
                        SetChunkCount(pair.Back, m.Chunks.Count, m.Name);
                        var material = m.ColorBy != null ? VarMaterial(m.ColorBy, m.Sprites) : SolidMaterial(m.Sprites);
                        for (int i = 0; i < m.Chunks.Count; i++)
                        {
                            var chunk = pair.Back.Chunks[i];
                            FreshMesh(chunk);
                            chunk.Sprites = m.Sprites;
                            Upload(chunk.Mesh, m.Chunks[i], keepReadable: picking && !m.Sprites);
                            chunk.Map = m.Chunks[i].Pick;
                            chunk.Renderer.sharedMaterial = material;
                            chunk.Renderer.shadowCastingMode = m.Sprites ? ShadowCastingMode.Off : ShadowCastingMode.On;
                        }
                        pair.Back.Origin = m.Origin;
                        pair.Back.Unit = m.Unit;
                        ApplyCoordTransform(pair.Back);
                        // Only what later batches need: the vertex arrays and the
                        // KeyData are dropped once uploaded.
                        pair.Shown = new BuiltMesh { Name = m.Name, ColorBy = m.ColorBy, ColorLo = m.ColorLo, ColorHi = m.ColorHi,
                                                     Sprites = m.Sprites, PointRadius = m.PointRadius };
                        // A new version: indices of the old one name other points and lines.
                        manifest.TryGetValue(m.Name, out var hash);
                        if (hash != pair.Hash) _elements.Remove(m.Name);
                        pair.Hash = hash;
                        swapped.Add(pair);
                    }
                    catch (Exception e)
                    {
                        Debug.LogError($"[ParaViewLink] {m.Name}: {e.Message}");
                        dropped.Add(m.Name);
                    }
                    finally
                    {
                        m.Dispose();   // uploaded (or failed): free the native arrays
                    }
                }
            }
            foreach (var p in swapped)
            {
                p.Swap();
                RemoveColliders(p.Back);   // hidden now, and the next batch overwrites it
                if (picking) Bake(p.Front);
            }
            foreach (var kv in _pairs)
            {
                bool visible = !_visible.TryGetValue(kv.Key, out var v) || v;
                foreach (var c in kv.Value.Front.Chunks) c.Renderer.enabled = visible;
            }
            ApplyColorRanges();

            CurrentTime = b.Time;
            if (VerboseLogging)
            {
                var chunks = new System.Text.StringBuilder();
                foreach (var p in swapped) chunks.Append(' ').Append(p.Front.Chunks.Count);
                Log($"batch {b.Id} t={b.Time}: {swapped.Count} mesh(es) updated (chunks:{chunks}), {b.Removed.Count} removed, {_pairs.Count} shown");
            }
            _client.Ack(b, dropped);
        }

        // ──────────────────────────────────── Meshes ────────────────────

        private const MeshUpdateFlags ApplyFlags =
            MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontResetBoneBounds;

        // keepReadable: false lets Unity free its CPU copy once the mesh is on the
        // GPU; picking needs it readable (Physics.BakeMesh).
        private static void Upload(Mesh mesh, MeshChunk m, bool keepReadable)
        {
            mesh.Clear();
            var array = Mesh.AllocateWritableMeshData(1);
            var md = array[0];
            int nv = m.VertexCount;
            bool u16 = nv <= 65535;
            if (m.Sprites.IsCreated)
            {
                md.SetVertexBufferParams(nv, SpriteVertex.Layout);
                md.GetVertexData<SpriteVertex>().CopyFrom(m.Sprites);
            }
            else
            {
                md.SetVertexBufferParams(nv, ScalarVertex.Layout);
                md.GetVertexData<ScalarVertex>().CopyFrom(m.Vertices);
            }
            md.SetIndexBufferParams(m.Indices.Length, u16 ? IndexFormat.UInt16 : IndexFormat.UInt32);
            if (u16)
            {
                var ix = md.GetIndexData<ushort>();
                for (int i = 0; i < m.Indices.Length; i++) ix[i] = (ushort)m.Indices[i];
            }
            else
            {
                md.GetIndexData<int>().CopyFrom(m.Indices);
            }
            md.subMeshCount = 1;
            md.SetSubMesh(0, new SubMeshDescriptor(0, m.Indices.Length) { bounds = m.LocalBounds, vertexCount = nv }, ApplyFlags);
            Mesh.ApplyAndDisposeWritableMeshData(array, mesh, ApplyFlags);
            mesh.bounds = m.LocalBounds;
            if (!keepReadable) mesh.UploadMeshData(true);
        }

        // Each shown mesh's colour-by values were normalised to the range it was
        // built with; remap them to its colormap's current range in the shader.
        // Highlights (SetHighlight) are set per renderer here too.
        private void ApplyColorRanges()
        {
            if (_block == null) _block = new MaterialPropertyBlock();
            foreach (var kv in _pairs)
            {
                var p = kv.Value;
                var s = p.Shown;
                float scale = 1f, offset = 0f;
                if (s?.ColorBy != null && _colormaps.TryGetValue(s.ColorBy, out var cm) && cm.Max - cm.Min > 1e-20f)
                {
                    float range = cm.Max - cm.Min;
                    scale = (s.ColorHi - s.ColorLo) / range;
                    offset = (s.ColorLo - cm.Min) / range;
                }
                _block.Clear();
                _block.SetFloat(ColorScaleId, scale);
                _block.SetFloat(ColorOffsetId, offset);
                if (s != null && s.Sprites) _block.SetFloat(PointRadiusId, s.PointRadius);
                _block.SetFloat(HighlightId, _highlighted.Contains(kv.Key) ? HighlightAmount : 0f);
                _block.SetColor(HighlightColorId, HighlightColor);
                _block.SetFloat(HighlightElementId, HighlightAmount);
                _elements.TryGetValue(kv.Key, out var elements);
                foreach (var c in p.Front.Chunks)
                {
                    int n = elements != null && c.Map != null ? HighlightRanges(c.Map, elements, _ranges) : 0;
                    _block.SetVectorArray(HighlightRangesId, _ranges);
                    _block.SetFloat(HighlightRangeCountId, n);
                    c.Renderer.SetPropertyBlock(_block);
                }
            }
        }

        // The vertex ranges of a chunk's highlighted points (4 vertices each)
        // and lines (TubeSides vertices a point), 16 at most (the shaders' limit).
        private static int HighlightRanges(PickMap map, HashSet<long> elements, Vector4[] ranges)
        {
            int n = 0;
            foreach (long e in elements)
            {
                if (n == ranges.Length) break;
                if (e >> 40 == 0)
                {
                    int p = (int)e - map.FirstPoint;
                    if (map.IsSprites && p >= 0 && p < map.Centers.Length) ranges[n++] = new Vector4(4 * p, 4 * p + 4, 0, 0);
                }
                else if (map.LinePoints != null)
                {
                    int cell = (int)(e & 0xffffffffL);
                    int r = Array.IndexOf(map.RunCell, cell);
                    if (r >= 0)
                        ranges[n++] = new Vector4(map.RunFirstVertex[r],
                                                  map.RunFirstVertex[r] + map.RunPointCount(r) * KeyDataGeometry.TubeSides, 0, 0);
                }
            }
            return n;
        }

        private readonly Vector4[] _ranges = new Vector4[16];
        private static readonly int HighlightRangesId = Shader.PropertyToID("_HighlightRanges");
        private static readonly int HighlightRangeCountId = Shader.PropertyToID("_HighlightRangeCount");
        private static readonly int HighlightElementId = Shader.PropertyToID("_HighlightElement");
        private static readonly int HighlightId = Shader.PropertyToID("_Highlight");
        private static readonly int HighlightColorId = Shader.PropertyToID("_HighlightColor");
        private static readonly int ColorScaleId = Shader.PropertyToID("_ColorScale");
        private static readonly int ColorOffsetId = Shader.PropertyToID("_ColorOffset");
        private static readonly int PointRadiusId = Shader.PropertyToID("_PointRadius");
        private MaterialPropertyBlock _block;   // made on first use: not allowed in a field initializer

        private MeshPair CreatePair(string name)
        {
            string label = name.Replace('/', '_');
            var parent = new GameObject(label + "_Pair");
            parent.transform.SetParent(transform, false);
            return new MeshPair { Parent = parent, Front = MakeInstance(label + "_A", parent), Back = MakeInstance(label + "_B", parent) };
        }

        // ──────────────────────────────────── Picking ───────────────────

        // Unity's defaults without UseFastMidphase: PhysX's fast midphase warns
        // and can crash cooking meshes of around 2 million triangles; the
        // standard one has no such limit and is fast enough for picking.
        private const MeshColliderCookingOptions CookingOptions =
            MeshColliderCookingOptions.CookForFasterSimulation | MeshColliderCookingOptions.EnableMeshCleaning |
            MeshColliderCookingOptions.WeldColocatedVertices;

        // Bakes the mesh for physics on a worker thread; FinishBakes attaches the
        // collider, which then costs almost nothing on the main thread.
        private static void Bake(MeshInstance inst)
        {
            foreach (var c in inst.Chunks)
            {
                if (c.Mesh == null || c.Mesh.vertexCount == 0) continue;
                // Built while picking was off: pickable from its next update.
                if (!c.Mesh.isReadable) continue;
                if (c.Mesh.GetIndexCount(0) / 3 > KeyDataGeometry.PickingMaxTriangles) continue;   // PhysX can crash cooking it
                if (c.Bake != null && !c.Bake.IsCompleted) continue;   // it attaches when it ends
                int id = c.Mesh.GetInstanceID();
                c.Bake = Task.Run(() => Physics.BakeMesh(id, false, CookingOptions));
            }
        }

        private void FinishBakes()
        {
            foreach (var p in _pairs.Values)
            {
                foreach (var inst in new[] { p.Front, p.Back })
                foreach (var c in inst.Chunks)
                {
                    if (c.Bake == null || !c.Bake.IsCompleted) continue;
                    if (c.Bake.IsFaulted)
                        Debug.LogWarning($"[ParaViewLink] baking a collider: {c.Bake.Exception?.GetBaseException().Message}");
                    c.Bake = null;
                    // Only the mesh shown is pickable; a bake that ended after a
                    // swap, or after picking was turned off, is dropped.
                    if (!picking || inst != p.Front) continue;
                    var collider = c.Go.GetComponent<MeshCollider>();
                    if (collider == null) collider = c.Go.AddComponent<MeshCollider>();
                    collider.cookingOptions = CookingOptions;   // as baked, so the bake is used
                    collider.sharedMesh = null;
                    collider.sharedMesh = c.Mesh;
                }
            }
            for (int i = _orphans.Count - 1; i >= 0; i--)
            {
                if (!_orphans[i].bake.IsCompleted) continue;
                SafeDestroy(_orphans[i].mesh);
                _orphans.RemoveAt(i);
            }
        }

        // Unity destroys the meshes when this is disabled or Play mode ends; a
        // bake still reading one would crash. Wait for them (briefly).
        private void WaitForBakes()
        {
            var running = new List<Task>();
            foreach (var p in _pairs.Values)
                foreach (var inst in new[] { p.Front, p.Back })
                    foreach (var c in inst.Chunks)
                        if (c.Bake != null && !c.Bake.IsCompleted) running.Add(c.Bake);
            foreach (var o in _orphans)
                if (!o.bake.IsCompleted) running.Add(o.bake);
            if (running.Count > 0)
            {
                try { Task.WaitAll(running.ToArray(), 10000); }
                catch (AggregateException) { }   // a failed bake has nothing left to wait for
            }
        }

        private static void RemoveColliders(MeshInstance inst)
        {
            foreach (var c in inst.Chunks)
            {
                var collider = c.Go.GetComponent<MeshCollider>();
                if (collider != null) SafeDestroy(collider);
            }
        }

        // Each upload goes into a new Mesh: one uploaded non-readable can't be
        // written again, and one still being baked must not change under the
        // bake (it is destroyed when the bake ends).
        private void FreshMesh(ChunkObject c)
        {
            FreeMesh(c);
            c.Mesh = new Mesh { name = c.Go.name };
            c.Go.GetComponent<MeshFilter>().sharedMesh = c.Mesh;
        }

        // Meshes aren't destroyed with their GameObjects. One still being baked
        // is destroyed when its bake ends.
        private void FreeMesh(ChunkObject c)
        {
            if (c.Bake != null && !c.Bake.IsCompleted) _orphans.Add((c.Bake, c.Mesh));
            else if (c.Mesh != null) SafeDestroy(c.Mesh);
            c.Bake = null;
            c.Mesh = null;
        }

        // Gives a buffer exactly n chunk objects (children named <buffer>_<i>).
        private void SetChunkCount(MeshInstance inst, int n, string key)
        {
            while (inst.Chunks.Count > n)
            {
                var c = inst.Chunks[inst.Chunks.Count - 1];
                inst.Chunks.RemoveAt(inst.Chunks.Count - 1);
                FreeMesh(c);
                _itemByObject.Remove(c.Go);
                SafeDestroy(c.Go);
            }
            while (inst.Chunks.Count < n)
            {
                var go = new GameObject(inst.Go.name + "_" + inst.Chunks.Count);
                go.transform.SetParent(inst.Go.transform, false);
                go.AddComponent<MeshFilter>();
                var c = new ChunkObject { Go = go, Renderer = go.AddComponent<MeshRenderer>() };
                inst.Chunks.Add(c);
                _itemByObject[go] = key;
            }
        }

        private static MeshInstance MakeInstance(string name, GameObject parent)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent.transform, false);
            go.SetActive(false);
            return new MeshInstance { Go = go };
        }

        // ──────────────────────────────────── Colour ────────────────────

        private void ApplyColormap(string variable, DMColormap cm)
        {
            _colormaps[variable] = cm;
            if (_textures.TryGetValue(variable, out var old) && old != null) SafeDestroy(old);
            var tex = new Texture2D(cm.Samples.Length, 1, TextureFormat.RGBA32, false)
            {
                name = "PVColormap_" + variable.Replace('/', '_'), wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear,
            };
            tex.SetPixels(cm.Samples);
            tex.Apply();
            _textures[variable] = tex;
            // Only materials already made: VarMaterial gives a new one the texture.
            if (_materials.TryGetValue(variable, out var m) && m != null) m.SetTexture("_Colormap", tex);
            if (_pointMaterials.TryGetValue(variable, out var pm) && pm != null) pm.SetTexture("_Colormap", tex);
        }

        // One material per variable, and per kind: surfaces and lines, or points.
        private Material VarMaterial(string variable, bool points = false)
        {
            var cache = points ? _pointMaterials : _materials;
            if (cache.TryGetValue(variable, out var m) && m != null) return m;
            m = NewMaterial((points ? "M_Points_" : "M_") + variable.Replace('/', '_'), points);
            if (m == null) return null;
            if (_textures.TryGetValue(variable, out var tex) && tex != null) m.SetTexture("_Colormap", tex);
            cache[variable] = m;
            return m;
        }

        private Material SolidMaterial(bool points = false)
        {
            var m = points ? _solidPointMaterial : _solidMaterial;
            if (m != null) return m;
            m = NewMaterial(points ? "M_Points_Solid" : "M_Solid", points);
            if (m == null) return null;
            if (_solidTexture == null)
            {
                _solidTexture = new Texture2D(1, 1, TextureFormat.RGBA32, false) { name = "PVSolid" };
                _solidTexture.SetPixel(0, 0, SolidColor);
                _solidTexture.Apply();
            }
            m.SetTexture("_Colormap", _solidTexture);
            if (points) _solidPointMaterial = m; else _solidMaterial = m;
            return m;
        }

        private Material NewMaterial(string name, bool points = false)
        {
            if (points)
            {
                // In Resources, so it (and its shader) is in every build.
                var basePoints = BasePointMaterial != null ? BasePointMaterial : Resources.Load<Material>(PointMaterialResource);
                if (basePoints != null) return new Material(basePoints) { name = name };
                Debug.LogError($"[ParaViewLink] no point material: BasePointMaterial not set and Resources/{PointMaterialResource} missing");
                return null;
            }
            if (BaseScalarMaterial != null) return new Material(BaseScalarMaterial) { name = name };
            var shader = Shader.Find("ParaViewLink/ScalarField") ?? Shader.Find("Unlit/Texture");
            if (shader == null)
            {
                Debug.LogError("[ParaViewLink] BaseScalarMaterial not set and no fallback shader found");
                return null;
            }
            return new Material(shader) { name = name };
        }

        /// <summary>The package's point material (Runtime/Resources).</summary>
        public const string PointMaterialResource = "PVLink_ScalarPoints";

        // ──────────────────────────────── Coordinates ───────────────────

        // Maps the domain onto the container's local unit cube; the container's
        // Transform supplies world position, rotation and size.
        private void ComputeCoordTransform()
        {
            if (!AutoComputeTransform) return;
            // One scale for every axis, from the longest side, so the data keeps
            // its proportions: it fits the container without being stretched.
            Vector3 size = _pvBounds.size;
            float longest = Mathf.Max(size.x, size.y, size.z, 1e-10f);
            _coordScale = Vector3.one / longest;
            _coordPos = -Vector3.Scale(_pvBounds.center, _coordScale);
            foreach (var p in _pairs.Values)
            {
                ApplyCoordTransform(p.Front);
                ApplyCoordTransform(p.Back);
            }
        }

        // The container's transform of the data (_coordPos, _coordScale), applied
        // to a mesh whose vertices are stored as (p - Origin) / Unit.
        private void ApplyCoordTransform(MeshInstance inst)
        {
            var t = inst.Go.transform;
            var up = UpRotation;
            t.localPosition = up * (_coordPos + Vector3.Scale(_coordScale, inst.Origin));
            t.localRotation = up;
            t.localScale = _coordScale * inst.Unit;
        }

        // Up Axis changed in the Inspector (also while playing): re-place every mesh.
        private void ApplyUpAxisIfChanged()
        {
            if (_appliedUpAxis == UpAxis) return;
            _appliedUpAxis = UpAxis;
            foreach (var p in _pairs.Values)
            {
                ApplyCoordTransform(p.Front);
                ApplyCoordTransform(p.Back);
            }
        }
    }
}
