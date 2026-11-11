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
    /// store on this device with no network.
    ///
    /// Each batch is applied whole: meshes are built on a worker thread,
    /// uploaded into hidden back buffers, revealed together in one frame, and
    /// only then acknowledged (SPEC.md 9).
    /// </summary>
    [AddComponentMenu("ParaViewLink/Mesh Receiver")]
    public class MeshReceiver : MonoBehaviour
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
        [Tooltip("Sweep through the data's timesteps, looping, once connected (otherwise it shows the state's current time).")]
        public bool PlayOnStart = false;
        [Tooltip("Timesteps per second for Play; 0 = as fast as every client of the state can go.")]
        public float PlaybackRate = 5f;
        [Tooltip("Move to the newest time whenever ParaView writes a newer one. Moves every client of the state.")]
        public bool FollowLive = true;

        [Header("Coordinates")]
        [Tooltip("Fit the domain bounds into this SimContainer: its longest side spans the container, keeping its proportions.")]
        public bool AutoComputeTransform = true;

        [Header("Appearance")]
        [Tooltip("Base material using the ScalarField shader. One copy is made per variable.")]
        public Material BaseScalarMaterial;
        [Tooltip("Colour of items with no colour-by array.")]
        public Color SolidColor = new Color(0.8f, 0.8f, 0.8f);
        [Tooltip("Half-size of drawn points, as a fraction of the domain diagonal.")]
        public float PointSize = 0.004f;
        [Tooltip("Radius of drawn lines, as a fraction of the domain diagonal.")]
        public float LineWidth = 0.0015f;

        [Header("Picking")]
        [Tooltip("Give each mesh shown a collider, so it can be picked with a ray (see TryGetItem). " +
                 "Colliders are baked on a worker thread: a mesh becomes pickable a moment after it appears.")]
        [SerializeField] private bool picking = false;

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
                    RemoveCollider(p.Back);
                    if (picking) Bake(p.Front);
                    else RemoveCollider(p.Front);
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

        private sealed class MeshInstance
        {
            public GameObject Go;
            public MeshRenderer Renderer;
            public Mesh Mesh;
            public Task Bake;          // baking Mesh for a collider, on a worker thread
            public Vector3 Origin;     // of the mesh's vertices (BuiltMesh.Origin, Unit)
            public float Unit = 1f;
        }

        private sealed class MeshPair
        {
            public GameObject Parent;
            public MeshInstance Front, Back;
            public BuiltMesh Shown;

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
        private readonly Dictionary<string, bool> _visible = new Dictionary<string, bool>();
        private readonly Dictionary<GameObject, string> _itemByObject = new Dictionary<GameObject, string>();
        // Meshes replaced while a bake still read them; destroyed when it ends.
        private readonly List<(Task bake, Mesh mesh)> _orphans = new List<(Task, Mesh)>();
        private Material _solidMaterial;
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
            if (!string.IsNullOrEmpty(LocalStorePath))
                Attach(DMClient.OpenStore(LocalStorePath, State));
            else if (!string.IsNullOrEmpty(DataManagerHost))
                ConnectToDataManager(DataManagerHost, DataManagerPort);
            else
                StartCoroutine(DiscoverAndConnect());
        }

        private void OnDisable()
        {
            StopAllCoroutines();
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

        /// <summary>Connects (or re-connects) to a specific DataManager.</summary>
        public void ConnectToDataManager(string host, int port)
        {
            DataManagerHost = host;
            DataManagerPort = port;
            _client?.Dispose();
            Attach(DMClient.Connect(host, port, State, SystemInfo.deviceName, compress: Compress));
        }

        private void Attach(DMClient c)
        {
            _client = c;
            _startedPlaying = false;
            c.Connected += st => Debug.Log($"[ParaViewLink] connected to DataManager, state '{st}'");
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
            var work = new List<KeyValuePair<string, DMKeyData>>();
            var workColorBy = new Dictionary<string, string>();
            foreach (var it in b.Items.Values)
                if (it.KeyData != null)
                {
                    work.Add(new KeyValuePair<string, DMKeyData>(it.Key, it.KeyData));
                    if (it.KeyData.ColorBy != null) workColorBy[it.Key] = ColormapKey(it.Project, it.KeyData.ColorBy);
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

            _pendingBatch = b;
            _pendingBuild = Task.Run(() =>
            {
                var built = new List<BuiltMesh>();
                foreach (var w in work)
                {
                    var kd = w.Value;
                    Vector2? range = null;
                    workColorBy.TryGetValue(w.Key, out string cmKey);
                    if (cmKey != null && colormaps.TryGetValue(cmKey, out var cm))
                        range = new Vector2(cm.Min, cm.Max);
                    float r = kd.Topology == DMTopology.Points ? pointR : lineR;
                    var m = KeyDataGeometry.Build(w.Key, kd, r, range);
                    if (m != null)
                    {
                        m.ColorBy = cmKey;   // the project's colormap for this variable
                        built.Add(m);
                    }
                }
                return built;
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
                    _itemByObject.Remove(pair.Front.Go);
                    _itemByObject.Remove(pair.Back.Go);
                    // Meshes aren't destroyed with their GameObjects. One still
                    // being baked is destroyed when its bake ends.
                    foreach (var inst in new[] { pair.Front, pair.Back })
                    {
                        if (inst.Bake != null && !inst.Bake.IsCompleted) _orphans.Add((inst.Bake, inst.Mesh));
                        else SafeDestroy(inst.Mesh);
                    }
                    SafeDestroy(pair.Parent);
                    _pairs.Remove(key);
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
                        FreshMesh(pair.Back);
                        Upload(pair.Back.Mesh, m, keepReadable: picking);
                        pair.Back.Origin = m.Origin;
                        pair.Back.Unit = m.Unit;
                        pair.Back.Renderer.sharedMaterial = m.ColorBy != null ? VarMaterial(m.ColorBy) : SolidMaterial();
                        ApplyCoordTransform(pair.Back);
                        // Only what later batches need: the vertex arrays and the
                        // KeyData are dropped once uploaded.
                        pair.Shown = new BuiltMesh { Name = m.Name, ColorBy = m.ColorBy, ColorLo = m.ColorLo, ColorHi = m.ColorHi };
                        swapped.Add(pair);
                    }
                    catch (Exception e)
                    {
                        Debug.LogError($"[ParaViewLink] {m.Name}: {e.Message}");
                        dropped.Add(m.Name);
                    }
                }
            }
            foreach (var p in swapped)
            {
                p.Swap();
                RemoveCollider(p.Back);   // hidden now, and the next batch overwrites it
                if (picking) Bake(p.Front);
            }
            foreach (var kv in _pairs)
                kv.Value.Front.Renderer.enabled = !_visible.TryGetValue(kv.Key, out var v) || v;
            ApplyColorRanges();

            CurrentTime = b.Time;
            Log($"batch {b.Id} t={b.Time}: {swapped.Count} mesh(es) updated, {b.Removed.Count} removed, {_pairs.Count} shown");
            _client.Ack(b, dropped);
        }

        // ──────────────────────────────────── Meshes ────────────────────

        private const MeshUpdateFlags ApplyFlags =
            MeshUpdateFlags.DontValidateIndices | MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontResetBoneBounds;

        // keepReadable: false lets Unity free its CPU copy once the mesh is on the
        // GPU; picking needs it readable (Physics.BakeMesh).
        private static void Upload(Mesh mesh, BuiltMesh m, bool keepReadable)
        {
            mesh.Clear();
            var array = Mesh.AllocateWritableMeshData(1);
            var md = array[0];
            bool u16 = m.Vertices.Length <= 65535;
            md.SetVertexBufferParams(m.Vertices.Length, ScalarVertex.Layout);
            md.SetIndexBufferParams(m.Indices.Length, u16 ? IndexFormat.UInt16 : IndexFormat.UInt32);
            md.GetVertexData<ScalarVertex>().CopyFrom(m.Vertices);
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
            md.SetSubMesh(0, new SubMeshDescriptor(0, m.Indices.Length) { bounds = m.LocalBounds, vertexCount = m.Vertices.Length }, ApplyFlags);
            Mesh.ApplyAndDisposeWritableMeshData(array, mesh, ApplyFlags);
            mesh.bounds = m.LocalBounds;
            if (!keepReadable) mesh.UploadMeshData(true);
        }

        // Each shown mesh's colour-by values were normalised to the range it was
        // built with; remap them to its colormap's current range in the shader.
        private void ApplyColorRanges()
        {
            if (_block == null) _block = new MaterialPropertyBlock();
            foreach (var p in _pairs.Values)
            {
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
                p.Front.Renderer.SetPropertyBlock(_block);
            }
        }

        private static readonly int ColorScaleId = Shader.PropertyToID("_ColorScale");
        private static readonly int ColorOffsetId = Shader.PropertyToID("_ColorOffset");
        private MaterialPropertyBlock _block;   // made on first use: not allowed in a field initializer

        private MeshPair CreatePair(string name)
        {
            string label = name.Replace('/', '_');
            var parent = new GameObject(label + "_Pair");
            parent.transform.SetParent(transform, false);
            var pair = new MeshPair { Parent = parent, Front = MakeInstance(label + "_A", parent), Back = MakeInstance(label + "_B", parent) };
            _itemByObject[pair.Front.Go] = name;
            _itemByObject[pair.Back.Go] = name;
            return pair;
        }

        // ──────────────────────────────────── Picking ───────────────────

        // Bakes the mesh for physics on a worker thread; FinishBakes attaches the
        // collider, which then costs almost nothing on the main thread.
        private static void Bake(MeshInstance inst)
        {
            if (inst.Mesh == null || inst.Mesh.vertexCount == 0) return;
            if (!inst.Mesh.isReadable) return;   // uploaded while picking was off: pickable from the next update
            if (inst.Bake != null && !inst.Bake.IsCompleted) return;   // it attaches when it ends
            int id = inst.Mesh.GetInstanceID();
            inst.Bake = Task.Run(() => Physics.BakeMesh(id, false));
        }

        private void FinishBakes()
        {
            foreach (var p in _pairs.Values)
            {
                foreach (var inst in new[] { p.Front, p.Back })
                {
                    if (inst.Bake == null || !inst.Bake.IsCompleted) continue;
                    if (inst.Bake.IsFaulted)
                        Debug.LogWarning($"[ParaViewLink] baking a collider: {inst.Bake.Exception?.GetBaseException().Message}");
                    inst.Bake = null;
                    // Only the mesh shown is pickable; a bake that ended after a
                    // swap, or after picking was turned off, is dropped.
                    if (!picking || inst != p.Front) continue;
                    var collider = inst.Go.GetComponent<MeshCollider>();
                    if (collider == null) collider = inst.Go.AddComponent<MeshCollider>();
                    collider.sharedMesh = null;
                    collider.sharedMesh = inst.Mesh;
                }
            }
            for (int i = _orphans.Count - 1; i >= 0; i--)
            {
                if (!_orphans[i].bake.IsCompleted) continue;
                SafeDestroy(_orphans[i].mesh);
                _orphans.RemoveAt(i);
            }
        }

        private static void RemoveCollider(MeshInstance inst)
        {
            var collider = inst.Go.GetComponent<MeshCollider>();
            if (collider != null) SafeDestroy(collider);
        }

        // Each upload goes into a new Mesh: one uploaded non-readable can't be
        // written again, and one still being baked must not change under the
        // bake (it is destroyed when the bake ends).
        private void FreshMesh(MeshInstance inst)
        {
            if (inst.Bake != null && !inst.Bake.IsCompleted)
            {
                _orphans.Add((inst.Bake, inst.Mesh));
                inst.Bake = null;
            }
            else if (inst.Mesh != null)
            {
                SafeDestroy(inst.Mesh);
            }
            inst.Mesh = new Mesh { name = inst.Go.name };
            inst.Go.GetComponent<MeshFilter>().sharedMesh = inst.Mesh;
        }

        private static MeshInstance MakeInstance(string name, GameObject parent)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent.transform, false);
            go.AddComponent<MeshFilter>().sharedMesh = new Mesh { name = name };
            var r = go.AddComponent<MeshRenderer>();
            go.SetActive(false);
            return new MeshInstance { Go = go, Renderer = r, Mesh = go.GetComponent<MeshFilter>().sharedMesh };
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
            VarMaterial(variable)?.SetTexture("_Colormap", tex);
        }

        private Material VarMaterial(string variable)
        {
            if (_materials.TryGetValue(variable, out var m) && m != null) return m;
            m = NewMaterial("M_" + variable.Replace('/', '_'));
            if (m == null) return null;
            if (_textures.TryGetValue(variable, out var tex) && tex != null) m.SetTexture("_Colormap", tex);
            _materials[variable] = m;
            return m;
        }

        private Material SolidMaterial()
        {
            if (_solidMaterial != null) return _solidMaterial;
            _solidMaterial = NewMaterial("M_Solid");
            if (_solidMaterial == null) return null;
            var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false) { name = "PVSolid" };
            tex.SetPixel(0, 0, SolidColor);
            tex.Apply();
            _solidMaterial.SetTexture("_Colormap", tex);
            return _solidMaterial;
        }

        private Material NewMaterial(string name)
        {
            if (BaseScalarMaterial != null) return new Material(BaseScalarMaterial) { name = name };
            var shader = Shader.Find("ParaViewLink/ScalarField") ?? Shader.Find("Unlit/Texture");
            if (shader == null)
            {
                Debug.LogError("[ParaViewLink] BaseScalarMaterial not set and no fallback shader found");
                return null;
            }
            return new Material(shader) { name = name };
        }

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
            t.localPosition = _coordPos + Vector3.Scale(_coordScale, inst.Origin);
            t.localRotation = Quaternion.identity;
            t.localScale = _coordScale * inst.Unit;
        }
    }
}
