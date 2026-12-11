/* DMDataSource.cs
 *
 * Copyright (c) 2026 University of Texas at Austin
 * Authors: Greg Abram <gda@tacc.utexas.edu>
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DataManager;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace IVLab.ABREngine
{
    /// <summary>
    /// Feeds ABR from a DataManager (see SPEC.md in the DataManager
    /// repository): over the network, by discovery, or in-process from a
    /// local store.
    ///
    /// ABR follows a DataManager state (SPEC.md 14): the current one, or the
    /// one named in the configuration. The state's `abr` part is the ABR state.
    /// From the ABR state (that one, or one the app loaded itself) this source
    /// asks for the KeyData it references, with their Visibility and their
    /// projects' Bounds/domain, and the VisAssets it uses.
    /// Item addresses are ABR data paths, so `GDA/series/KeyData/contour` is
    /// both. VisAssets arrive as `VisAsset/&lt;uuid&gt;` file bundles and are
    /// unpacked into the media folder's VisAsset directory (SPEC.md 6.4). Each
    /// batch is converted to RawDatasets on a worker thread, then applied,
    /// rendered and acknowledged on the main thread.
    /// </summary>
    public class DMDataSource : IDisposable
    {
        public DMClient Client { get; private set; }

        /// <summary>Time of the batch currently shown.</summary>
        public double CurrentTime { get; private set; }

        /// <summary>The version (hash) of an item shown, from its batch's
        /// manifest; default if it isn't shown. Picks name it (SPEC.md 17.2).</summary>
        public Hash128 VersionOf(string key) => key != null && _versions.TryGetValue(key, out var h) ? h : default;
        private Dictionary<string, Hash128> _versions = new Dictionary<string, Hash128>();

        /// <summary>Time range of the data the state uses (NaN until known).</summary>
        public double MinTime { get; private set; } = double.NaN;
        public double MaxTime { get; private set; } = double.NaN;

        /// <summary>Times of the data the state uses, sorted (empty until known).</summary>
        public double[] Timesteps { get; private set; } = new double[0];

        /// <summary>The DataManager state followed, and its `data` list.</summary>
        public DMState State => Client?.State;

        /// <summary>Names of the DataManager's states, from the last ListStates
        /// (asked for on connecting; empty until they arrive).</summary>
        public string[] StateNames { get; private set; } = new string[0];
        /// <summary>Asks the DataManager for its states again; StateNames updates
        /// when they arrive.</summary>
        public void ListStates() => Client?.ListStates();
        /// <summary>Follows another state, "" for the DataManager's current one.
        /// Only this app switches; other apps stay on the state they follow.</summary>
        public void SetState(string state)
        {
            _opts.state = state ?? "";
            Client?.SetState(_opts.state);
        }

        private readonly ABRConfig.DataManagerOptions _opts;
        private Task<List<DMAnnouncement>> _discovery;
        private float _nextDiscovery;

        private DMBatch _pendingBatch;
        private Task<List<Built>> _pendingBuild;
        private List<Guid> _pendingVisAssets;       // VisAssets written for the pending batch

        private string[] _items = new string[0];    // asked for with SetItems
        private string _stateToApply;               // ABR state waiting for its data and VisAssets
        private float _applyBy;                     // apply it by then even if no batch came
        private string _appliedState;               // last ABR state applied (or published) from here
        private JToken _engineState;                // the state ABREngine has loaded, from anywhere
        private readonly Dictionary<string, Bounds> _bounds = new Dictionary<string, Bounds>();
        private ulong _rangeRequest;

        private struct Built
        {
            public string Path;
            public RawDataset Data;
            public string Error;
        }

        /// <summary>Starts a source from the configuration, or returns null if none is configured.</summary>
        public static DMDataSource Start(ABRConfig config)
        {
            var o = config.dataManager;
            if (o == null || (!o.discovery && string.IsNullOrEmpty(o.host) && string.IsNullOrEmpty(o.store)))
                return null;
            return new DMDataSource(o, config.abr_root);
        }

        private DMDataSource(ABRConfig.DataManagerOptions o, string abrRoot)
        {
            _opts = o;
            var engine = ABREngine.Instance;
            if (engine != null)
            {
                _engineState = engine.State;   // loaded before this source started, if any
                engine.OnStateChanged += OnEngineState;
            }
            if (!string.IsNullOrEmpty(o.store))
            {
                string store = Path.IsPathRooted(o.store) || abrRoot == null ? o.store : Path.Combine(abrRoot, o.store);
                if (o.cache)
                {
                    Debug.Log($"[ABR DataManager] store {store} caching {(string.IsNullOrEmpty(o.host) ? "a discovered DataManager" : o.host + ":" + o.port)}, state '{o.state}'");
                    Attach(DMClient.OpenStore(store, o.host ?? "", o.port, o.state ?? "", nativeKeyData: true,
                                              discoveryPort: o.discoveryPort));
                }
                else
                {
                    Debug.Log($"[ABR DataManager] serving store {store}, state '{o.state}'");
                    Attach(DMClient.OpenStore(store, o.state ?? "", nativeKeyData: true));
                }
            }
            else if (!string.IsNullOrEmpty(o.host))
            {
                Connect(o.host, o.port);
            }
            else
            {
                Debug.Log($"[ABR DataManager] looking for a DataManager on UDP {o.discoveryPort}");
            }
        }

        public void Connect(string host, int port)
        {
            Client?.Dispose();
            Debug.Log($"[ABR DataManager] connecting to {host}:{port}, state '{_opts.state}'");
            Attach(DMClient.Connect(host, port, _opts.state ?? "", "ABR " + SystemInfo.deviceName,
                                    compress: _opts.compress, nativeKeyData: true));
        }

        private void Attach(DMClient c)
        {
            Client = c;
            c.Connected += s =>
            {
                Debug.Log($"[ABR DataManager] connected, state '{s}'");
                c.ListStates();
            };
            c.StateListReceived += (current, names) => StateNames = names;
            c.UpstreamStatusChanged += s => Debug.Log(s.IsOnline
                ? "[ABR DataManager] online; caching what it sends"
                : $"[ABR DataManager] {s.Offline} can't be reached; showing cached data");
            c.Disconnected += r => Debug.Log($"[ABR DataManager] connection lost ({r}); reconnecting");
            c.Rejected += (code, m) => Debug.LogWarning($"[ABR DataManager] refused: {m}");
            c.Error += (code, m) => Debug.LogWarning($"[ABR DataManager] {m}");
            c.StateChanged += OnState;
            c.BatchReady += OnBatch;
            c.TimeRangeReceived += r =>
            {
                if (r.RequestId != _rangeRequest) return;
                MinTime = r.Times.Length > 0 ? r.Min : double.NaN;
                MaxTime = r.Times.Length > 0 ? r.Max : double.NaN;
                Timesteps = r.Times;
            };
            c.DataNotice += t =>
            {
                RequestTimeRange();
                if (_opts.followLive) c.MoveTo(t);
            };
        }

        public void Dispose()
        {
            var engine = ABREngine.Instance;
            if (engine != null) engine.OnStateChanged -= OnEngineState;
            Client?.Dispose();
            Client = null;
        }

        /// <summary>Called every frame by ABREngine.</summary>
        public void Update()
        {
            if (Client == null)
            {
                PollDiscovery();
                return;
            }
            if (_pendingBuild != null)
            {
                if (!_pendingBuild.IsCompleted) return;
                ApplyPending();
            }
            if (_stateToApply != null && Time.realtimeSinceStartup >= _applyBy) ApplyState();
            Client.Dispatch(1);
        }

        private void PollDiscovery()
        {
            if (!_opts.discovery) return;
            if (_discovery == null)
            {
                if (Time.realtimeSinceStartup < _nextDiscovery) return;
                int port = _opts.discoveryPort;
                _discovery = Task.Run(() => DMClient.Discover(port, 2500));
                return;
            }
            if (!_discovery.IsCompleted) return;
            var found = _discovery.IsFaulted ? new List<DMAnnouncement>() : _discovery.Result;
            _discovery = null;
            _nextDiscovery = Time.realtimeSinceStartup + 1f;
            if (found.Count == 1) Connect(found[0].Address, found[0].Port);
            else if (found.Count > 1)
                Debug.LogWarning($"[ABR DataManager] {found.Count} DataManagers announcing; set dataManager.host to choose one");
        }

        // ------------------------------------------------------------ state

        /// <summary>
        /// VisAssets an ABR state uses that live in files: those named by data
        /// impression inputs and by gradients, less gradients and local
        /// VisAssets, which the state itself holds.
        /// </summary>
        public static SortedSet<string> FileVisAssets(JToken abr)
        {
            var uuids = new SortedSet<string>();
            if (abr == null || abr.Type != JTokenType.Object) return uuids;
            foreach (var input in abr.SelectTokens("impressions.*.inputValues.*"))
                if ((string)input["inputGenre"] == "VisAsset" && input["inputValue"]?.Type == JTokenType.String)
                    uuids.Add((string)input["inputValue"]);
            foreach (var v in abr.SelectTokens("visAssetGradients.*.visAssets[*]"))
                if (v.Type == JTokenType.String) uuids.Add((string)v);
            foreach (var section in new[] { "visAssetGradients", "localVisAssets" })
                if (abr[section] is JObject o)
                    foreach (var p in o.Properties()) uuids.Remove(p.Name);
            return uuids;
        }

        /// <summary>
        /// The items an ABR state needs (SPEC.md 14.4): every KeyData path it
        /// names, with its Visibility and its project's Bounds/domain, and the
        /// VisAssets it uses from files.
        /// </summary>
        public static List<string> ItemsFor(JToken abr)
        {
            var items = new SortedSet<string>();
            if (abr == null || abr.Type != JTokenType.Object) return items.ToList();
            foreach (var v in abr.SelectTokens("$..*").OfType<JValue>())
            {
                if (v.Type != JTokenType.String) continue;
                string path = (string)v;
                if (!DataPath.FollowsConvention(path, DataPath.DataPathType.KeyData)) continue;
                items.Add(path);
                DMAddress.Split(path, out string project, out _, out string name);
                items.Add(project + "/Visibility/" + name);
                items.Add(project + "/Bounds/domain");
            }
            foreach (var u in FileVisAssets(abr)) items.Add("VisAsset/" + u);
            return items.ToList();
        }

        // Writes a file other processes may be reading at the same moment (on a
        // wall, every tile shares one media folder): leaves one that already
        // holds these bytes alone, and otherwise writes a temporary file and
        // renames it into place, so no reader ever sees it half written.
        private static void WriteShared(string path, byte[] bytes)
        {
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length == bytes.Length &&
                    File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                {
                    return;
                }
            }
            catch (IOException) { }   // being replaced right now: write ours
            string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(tmp, bytes);
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch (IOException)
            {
                // Another process put it there first: replace that one.
                try { File.Replace(tmp, path, null); }
                catch { File.Delete(tmp); throw; }
            }
        }

        private bool VisAssetsOnDisk(JToken abr)
        {
            string dir = Path.Combine(ABREngine.Instance.MediaPath, ABRConfig.Consts.VisAssetFolder);
            return FileVisAssets(abr).All(u => Directory.Exists(Path.Combine(dir, u)));
        }

        private void OnState(DMState st)
        {
            JToken abr = null;
            if (st.Exists)
            {
                try { abr = JObject.Parse(st.Json)["abr"]; }
                catch (Exception e) { Debug.LogWarning($"[ABR DataManager] state '{st.Name}' is not valid JSON: {e.Message}"); }
            }
            string abrText = abr != null && abr.Type == JTokenType.Object ? abr.ToString() : null;
            if (abrText == null)
            {
                _stateToApply = null;
                if (_appliedState != null)
                {
                    _appliedState = null;
                    ABREngine.Instance.ClearState();
                }
                SetItemsFor(_engineState);   // a state the app loaded itself, if any
                if (!st.Exists) Debug.Log($"[ABR DataManager] state '{st.Name}' doesn't exist yet");
                else Debug.Log($"[ABR DataManager] state '{st.Name}' has no ABR styling yet; style it with abr_server");
                return;
            }
            if (abrText == _appliedState) return;
            bool newItems = SetItemsFor(abr);
            // New data or VisAssets: apply once their batch is in, so VisAssets
            // are on disk and data impressions link to their data directly. A
            // batch that changes nothing never comes, hence the time limit.
            _stateToApply = abrText;
            _applyBy = Time.realtimeSinceStartup + (newItems || !VisAssetsOnDisk(abr) ? 2f : 0f);
        }

        // An ABR state loaded by anyone (this source or the app): ask for what it uses.
        private void OnEngineState(JObject state)
        {
            _engineState = state;
            if (_stateToApply == null && Client != null) SetItemsFor(state);
        }

        private bool SetItemsFor(JToken abr)
        {
            var items = ItemsFor(abr).ToArray();
            if (items.SequenceEqual(_items)) return false;
            _items = items;
            Client.SetItems(items);
            RequestTimeRange();
            return true;
        }

        private void ApplyState()
        {
            string s = _stateToApply;
            _stateToApply = null;
            if (s == null || s == _appliedState) return;
            _appliedState = s;
            ABREngine.Instance.LoadState<TextStateFileLoader>(s);
        }

        /// <summary>
        /// Sweeps every client of the state through its timesteps, looping,
        /// at `perSecond` timesteps a second.
        /// </summary>
        public void Play(double perSecond = 5)
        {
            if (Client == null || Timesteps.Length < 2) return;
            Client.Sweep(Timesteps[0], Timesteps[Timesteps.Length - 1], Timesteps.Length - 1, perSecond, DMSweepMode.Loop);
        }

        /// <summary>Stops a sweep where it is.</summary>
        public void Pause() => Client?.Pause();

        private void RequestTimeRange() => _rangeRequest = Client.GetTimeRange(
            _items.Where(i => i.Contains("/KeyData/")));

        /// <summary>
        /// Saves `abrStateJson` as the ABR part of the state followed, for
        /// every client of it, keeping its `data`. Returns false if not
        /// connected or there is no state to save to (use abr_server's Save As).
        /// </summary>
        public bool PublishState(string abrStateJson)
        {
            var st = Client?.State;
            if (st == null || string.IsNullOrEmpty(st.Name) || abrStateJson == null) return false;
            JObject doc;
            try { doc = st.Exists ? JObject.Parse(st.Json) : new JObject(); }
            catch (Exception) { doc = new JObject(); }
            if (doc["data"] == null) doc["data"] = new JArray();
            doc["abr"] = JObject.Parse(abrStateJson);
            _appliedState = doc["abr"].ToString();   // do not re-apply our own state when it comes back
            return Client.SaveState(st.Name, doc.ToString()) != 0;
        }

        // ------------------------------------------------------------ batches

        private void OnBatch(DMBatch b)
        {
            // Only the arrays the impressions and the state use are read (SPEC.md 17.7).
            var used = _opts.keepAllArrays ? null : UsedArrays();
            var items = new List<DMItem>();
            var visAssets = new List<DMItem>();
            foreach (var it in b.Items.Values)
            {
                if (it.Type == "KeyData" && it.View != null) items.Add(it);   // read in place (nativeKeyData)
                else if (it.Type == "KeyData" && it.DecodeError != null) Debug.LogWarning($"[ABR DataManager] {it.Key}: {it.DecodeError}");
                else if (it.Type == "VisAsset" && it.Files != null) visAssets.Add(it);
                else if (it.Type == "Bounds" && it.Bounds != null) _bounds[it.Project] = it.Bounds.Value;
            }
            foreach (var key in b.Removed)
                if (key.EndsWith("/Bounds/domain")) _bounds.Remove(DMAddress.ProjectOf(key));
            if (_opts.fitToBounds) FitTo(_bounds.Values);
            string visAssetDir = Path.Combine(ABREngine.Instance.MediaPath, ABRConfig.Consts.VisAssetFolder);
            var written = new List<Guid>();
            _pendingVisAssets = written;
            _pendingBatch = b;
            _pendingBuild = Task.Run(() =>
            {
                // VisAssets first: the state loaded after them refers to them.
                foreach (var va in visAssets)
                {
                    try
                    {
                        if (!Guid.TryParse(va.Name, out Guid uuid)) throw new FormatException("not a VisAsset uuid");
                        string dir = Path.Combine(visAssetDir, va.Name);
                        foreach (var f in va.Files)
                        {
                            string path = Path.GetFullPath(Path.Combine(dir, f.Key));
                            if (!path.StartsWith(Path.GetFullPath(dir))) continue;   // no escaping the folder
                            Directory.CreateDirectory(Path.GetDirectoryName(path));
                            WriteShared(path, f.Value);
                        }
                        lock (written) written.Add(uuid);
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[ABR DataManager] {va.Key}: {e.Message}");
                    }
                }

                var built = new List<Built>();
                foreach (var it in items)
                {
                    var r = new Built { Path = it.Key };
                    try { r.Data = ToRawDataset(it.Meta, it.View, used == null ? null : KeepFor(used, it.Project, it.View.Topology)); }
                    catch (Exception e) { r.Error = e.Message; }
                    finally { it.Native.Dispose(); }   // the native bytes are no longer needed
                    built.Add(r);
                }
                return built;
            });
        }

        private void ApplyPending()
        {
            var b = _pendingBatch;
            var task = _pendingBuild;
            _pendingBatch = null;
            _pendingBuild = null;
            var store = ABREngine.Instance.Data;
            var changed = new List<string>();
            bool newData = false;

            foreach (var key in b.Removed)
            {
                if (!key.Contains("/KeyData/")) continue;
                store.SetRawDatasetAbsent(key);
                changed.Add(key);
            }
            if (task.IsFaulted)
            {
                Debug.LogError($"[ABR DataManager] batch {b.Id}: {task.Exception}");
            }
            else
            {
                foreach (var r in task.Result)
                {
                    if (r.Error != null)
                    {
                        // Not reported as dropped: a malformed item would only be resent.
                        Debug.LogWarning($"[ABR DataManager] {r.Path}: {r.Error}");
                        continue;
                    }
                    newData |= store.ReplaceRawDataset(r.Path, r.Data);
                    changed.Add(r.Path);
                }
            }

            // The version and time shown, before anything renders: arrays read
            // for them on demand (EnsureArrays) must come from this version.
            CurrentTime = b.Time;
            var versions = new Dictionary<string, Hash128>();
            foreach (var kv in b.Manifest) versions[kv.Key] = kv.Value;
            _versions = versions;

            foreach (var path in changed)
                foreach (var di in ABREngine.Instance.GetDataImpressions(path))
                    di.RenderHints.DataChanged = true;

            // VisAssets already in use are reloaded from their new files.
            foreach (var uuid in _pendingVisAssets ?? new List<Guid>())
                if (ABREngine.Instance.VisAssets.TryGetVisAsset(uuid, out IVisAsset _))
                    ABREngine.Instance.VisAssets.LoadVisAsset(uuid, true);

            if (_stateToApply != null) ApplyState();   // after the data and VisAssets it uses
            // Impressions created before their data arrived have no KeyData yet:
            // re-apply the state so they pick it up.
            else if (newData && ABREngine.Instance.State != null) ABREngine.Instance.ReapplyState();
            else if (changed.Count > 0 || (_pendingVisAssets?.Count ?? 0) > 0) ABREngine.Instance.Render();
            _pendingVisAssets = null;

            Client.Ack(b);
        }

        // ------------------------------------------------------- arrays (SPEC.md 17.7)

        // Arrays kept for surfaces, which read their normals by name.
        private static readonly string[] SurfaceArrays = { "Normals", "Normals_" };

        // The array names in use, per project: the variables of every data
        // impression, and of the state loaded or waiting to be applied
        // (impressions it will create may not exist yet).
        private Dictionary<string, HashSet<string>> UsedArrays()
        {
            var used = new Dictionary<string, HashSet<string>>();
            void Add(string variablePath)
            {
                if (string.IsNullOrEmpty(variablePath)) return;
                string project = DataPath.GetDatasetPath(variablePath);
                if (!used.TryGetValue(project, out var names)) used[project] = names = new HashSet<string>();
                names.Add(DataPath.GetName(variablePath));
            }
            foreach (var idi in ABREngine.Instance.GetAllDataImpressions() ?? new List<IDataImpression>())
                foreach (var v in Variables(idi)) Add(v.Path);
            foreach (var state in new[] { _engineState, ParseOrNull(_stateToApply) })
                if (state is JContainer container)
                    foreach (var o in container.DescendantsAndSelf().OfType<JObject>())
                        if ((string)o["inputGenre"] == "Variable") Add((string)o["inputValue"]);
            return used;
        }

        private static JToken ParseOrNull(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try { return JToken.Parse(json); }
            catch (Exception) { return null; }
        }

        private static HashSet<string> KeepFor(Dictionary<string, HashSet<string>> used, string project, DMTopology topology)
        {
            var keep = new HashSet<string>();
            if (topology == DMTopology.Triangles || topology == DMTopology.Quads) keep.UnionWith(SurfaceArrays);
            if (project != null && used.TryGetValue(project, out var names)) keep.UnionWith(names);
            return keep;
        }

        // An impression's scalar and vector variables (its fields, on any base
        // class): each one's path and whether it belongs to a KeyData.
        private static IEnumerable<(string Path, Func<IKeyData, bool> IsPartOf)> Variables(IDataImpression idi)
        {
            for (var t = idi.GetType(); t != null && t != typeof(object); t = t.BaseType)
                foreach (var f in t.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                                              System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly))
                {
                    var value = f.GetValue(idi);
                    if (value is ScalarDataVariable s) yield return (s.Path, s.IsPartOf);
                    else if (value is VectorDataVariable v) yield return (v.Path, v.IsPartOf);
                }
        }

        private readonly HashSet<string> _fetching = new HashSet<string>();   // "key\nname" being read

        /// <summary>
        /// Whether every array the impressions use has its values here. If not,
        /// reads the missing ones from the DataManager (GET_VALUES, all points,
        /// at the version shown) and returns false; ABREngine.Render waits, and
        /// renders again when they arrive. An array that can't be read is
        /// filled with NaN, so nothing waits for ever.
        /// </summary>
        public bool EnsureArrays()
        {
            if (_opts.keepAllArrays || Client == null) return true;
            var engine = ABREngine.Instance;
            var missing = new Dictionary<string, (RawDataset ds, List<string> names)>();
            foreach (var idi in engine.GetAllDataImpressions() ?? new List<IDataImpression>())
            {
                var kd = idi.GetKeyData();
                if (kd == null || !engine.Data.TryGetRawDataset(kd.Path, out RawDataset ds) || ds == null) continue;
                foreach (var v in Variables(idi))
                {
                    string name = DataPath.GetName(v.Path);
                    if (!v.IsPartOf(kd) || ds.HasArrayValues(name)) continue;
                    if (!missing.TryGetValue(kd.Path, out var m)) missing[kd.Path] = m = (ds, new List<string>());
                    if (!m.names.Contains(name)) m.names.Add(name);
                }
            }
            if (missing.Count == 0) return true;
            foreach (var kv in missing) FetchArrays(kv.Key, kv.Value.ds, kv.Value.names);
            return false;
        }

        private async void FetchArrays(string key, RawDataset ds, List<string> names)
        {
            names = names.Where(n => _fetching.Add(key + "\n" + n)).ToList();
            if (names.Count == 0) return;   // already on their way
            DMValues values = null;
            try { values = await Client.GetValuesAsync(key, CurrentTime, VersionOf(key), names, DMSelect.All); }
            catch (Exception) { }           // the client closed
            foreach (var n in names) _fetching.Remove(key + "\n" + n);
            var engine = ABREngine.Instance;
            if (engine == null) return;
            // Another version arrived meanwhile: it is asked for when it renders.
            if (!engine.Data.TryGetRawDataset(key, out RawDataset now) || !ReferenceEquals(now, ds))
            {
                engine.Render();
                return;
            }
            foreach (var n in names)
            {
                var a = values != null && values.IsOK ? values[n] : null;
                bool scalar = ds.scalarArrayNames != null && Array.IndexOf(ds.scalarArrayNames, n) >= 0;
                if (a != null && a.Components == 1 && scalar)
                {
                    ds.SetScalarArray(n, a.Values);
                    continue;
                }
                if (a != null && a.Components == 3 && !scalar)
                {
                    ds.SetVectorArray(n, RawDataset.ZNegated(a.Values));
                    continue;
                }
                Debug.LogWarning($"[ABR DataManager] {key}: can't read array {n} ({values?.Status.ToString() ?? "no answer"}); showing it as NaN");
                if (scalar)
                {
                    var nan = new float[ds.PointCount];
                    for (int i = 0; i < nan.Length; i++) nan[i] = float.NaN;
                    ds.SetScalarArray(n, nan);
                }
                else
                {
                    var nan = new Vector3[ds.PointCount];
                    for (int i = 0; i < nan.Length; i++) nan[i] = new Vector3(float.NaN, float.NaN, float.NaN);
                    ds.SetVectorArray(n, nan);
                }
            }
            foreach (var di in engine.GetDataImpressions(key)) di.RenderHints.DataChanged = true;
            engine.Render();
        }

        // Before the data is built, which applies Config.center and scale. With
        // data from several projects, the union of their domains (SPEC.md 14.9).
        private static void FitTo(IEnumerable<Bounds> domains)
        {
            Bounds? all = null;
            foreach (var d in domains)
            {
                if (all == null) all = d;
                else { var u = all.Value; u.Encapsulate(d); all = u; }
            }
            if (all == null) return;
            Bounds domain = all.Value;
            float longest = Mathf.Max(domain.size.x, Mathf.Max(domain.size.y, domain.size.z));
            if (longest <= 0) return;
            ABRConfig config = ABREngine.Instance.Config;
            // The domain is in the ParaView frame; ABR's positions have z negated.
            config.center = new Vector3(domain.center.x, domain.center.y, -domain.center.z);
            config.scale = 2.0 / longest;
        }
        /// <summary>
        /// KeyData (ParaView frame, SPEC.md 4) → RawDataset in the frame ABR
        /// has always received: positions with z negated, as SendToABR.py used
        /// to do. Vectors stay in the ParaView frame; RawDataset negates their z
        /// when it decodes them.
        /// </summary>
        public static RawDataset ToRawDataset(string meta, DMKeyDataView view, ICollection<string> keep = null)
        {
            var hdr = JsonUtility.FromJson<RawDataset.JsonHeader>(meta);
            var c = hdr.bounds.center;
            hdr.bounds.center = new Vector3(c.x, c.y, -c.z);
            return new RawDataset(hdr, view, keep);   // checked against the header by the view
        }

        /// <summary>The same, from bytes copied into C# (for KeyData not read in place).</summary>
        public static RawDataset ToRawDataset(string meta, byte[] data)
        {
            var hdr = JsonUtility.FromJson<RawDataset.JsonHeader>(meta);
            bool voxels = hdr.meshTopology == DataTopology.Voxels;
            // A volume has no positions; its arrays have one value per grid point.
            int n = voxels && hdr.dimensions?.Length == 3
                ? hdr.dimensions[0] * hdr.dimensions[1] * hdr.dimensions[2] : hdr.num_points;
            int ns = hdr.scalarArrayNames?.Length ?? 0, nv = hdr.vectorArrayNames?.Length ?? 0;
            long need = 4L * ((voxels ? 0 : 3L * n) + hdr.num_cell_indices + (long)ns * n + 3L * nv * n);
            if (need != data.LongLength)
                throw new FormatException($"KeyData size {data.LongLength} != {need} expected from its header");
            var f = new float[data.Length / 4];
            Buffer.BlockCopy(data, 0, f, 0, data.Length);
            long off = 0;
            if (!voxels)
            {
                for (long i = 0; i < n; i++) f[off + 3 * i + 2] = -f[off + 3 * i + 2];
                off += 3L * n;
            }
            var bytes = new byte[data.Length];
            Buffer.BlockCopy(f, 0, bytes, 0, data.Length);
            var c = hdr.bounds.center;
            hdr.bounds.center = new Vector3(c.x, c.y, -c.z);
            return new RawDataset(hdr, bytes);
        }
    }
}
