// Managed client over the C API (SPEC.md sections 9 and 10).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace DataManager
{
    /// <summary>The clock of the state this client follows (SPEC.md 14.5).</summary>
    public struct DMTimeState
    {
        public double Time;     // NaN until the state has a time
        public bool Sweeping;
        public bool HasTime => !double.IsNaN(Time);
    }

    public enum DMSweepMode { Stop = 0, Loop = 1, BackAndForth = 2 }

    /// <summary>From a store with an upstream (SPEC.md 15.6): whether what is
    /// shown is current.</summary>
    public struct DMUpstreamStatus
    {
        public enum Kind { Online = 0, Syncing = 1, Offline = 2 }
        public Kind State;
        public string Offline;    // the DataManager that can't be reached ("host:port")
        public double LastOnline; // Unix seconds it was last reached; 0 never
        public bool IsOnline => State == Kind.Online;
    }

    /// <summary>Reply to <see cref="DMClient.GetTimeRange"/>.</summary>
    public struct DMTimeRange
    {
        public ulong RequestId;
        public double Min, Max;
        public double[] Times;  // every entry time, sorted; empty if the items have none
    }

    /// <summary>A state (SPEC.md 14.3): its name and JSON, and the `data` list from it.</summary>
    public class DMState
    {
        public string Name = "";
        public string Json = "";       // "" if the state doesn't exist (yet)
        public bool Exists => Json.Length > 0;
        public string[] Data = new string[0];

        [Serializable] private class DataOnly { public string[] data; }

        public static DMState From(string name, string json)
        {
            var s = new DMState { Name = name ?? "", Json = json ?? "" };
            if (s.Exists)
            {
                try { s.Data = JsonUtility.FromJson<DataOnly>(s.Json)?.data ?? new string[0]; }
                catch (Exception) { s.Data = new string[0]; }
            }
            return s;
        }
    }

    public struct DMAnnouncement
    {
        public string Address;
        public int Port;
        public string Name;
        public string[] Projects;
        public override string ToString() => $"{Name} ({Address}:{Port})";
    }

    /// <summary>
    /// One complete batch: the snapshot at <see cref="Time"/>. <see cref="Items"/>
    /// holds only what is new or changed for this client; <see cref="Removed"/>
    /// lists what the previous batch had and this one does not. Apply it, then
    /// call <see cref="DMClient.Ack"/> (SPEC.md 5.3, 9).
    /// </summary>
    public class DMBatch
    {
        public ulong Id;
        public double Time;
        public readonly List<KeyValuePair<string, Hash128>> Manifest = new List<KeyValuePair<string, Hash128>>();
        public readonly Dictionary<string, DMItem> Items = new Dictionary<string, DMItem>();
        public readonly List<string> Removed = new List<string>();

        /// <summary>Releases every item's native bytes (nativeKeyData) not yet
        /// released. Call once the batch has been applied or dropped.</summary>
        public void ReleaseNative()
        {
            foreach (var it in Items.Values) it.Native?.Dispose();
        }
    }

    /// <summary>
    /// A DataManager client. Native polling and item decoding run on a
    /// background thread; call <see cref="Dispatch"/> from the main thread
    /// (e.g. in Update) to receive events there.
    ///
    /// A client follows a state (the DataManager's current one by default),
    /// says which items it wants, and moves through time with the other clients
    /// of that state (SPEC.md 14).
    ///
    /// <code>
    /// client = DMClient.Connect("10.0.0.49", 9010, peerName: "Quest");
    /// client.StateChanged += s => client.SetItems(s.Data);
    /// client.BatchReady += batch => { Apply(batch); client.Ack(batch); };
    /// void Update() => client.Dispatch();
    /// </code>
    /// </summary>
    public sealed class DMClient : IDisposable
    {
        public event Action<string> Connected;              // state followed ("" if none yet)
        public event Action<string> Disconnected;           // reason; reconnects by itself
        public event Action<int, string> Rejected;
        public event Action<int, string> Error;
        public event Action<DMState> StateChanged;          // on connecting and on any change
        public event Action<DMTimeState> TimeStateChanged;
        public event Action<DMBatch> BatchReady;
        public event Action<string[]> ProjectListReceived;
        public event Action<string, string[]> StateListReceived;   // current, all names
        public event Action<DMTimeRange> TimeRangeReceived;
        /// <summary>Answers to GetInfo, one per item asked for (SPEC.md 17).</summary>
        public event Action<DMItemInfo> InfoReceived;
        /// <summary>Answers to GetValues (SPEC.md 17).</summary>
        public event Action<DMValues> ValuesReceived;
        /// <summary>Newest time written to a project this client wants. To follow
        /// live data, move to it.</summary>
        public event Action<double> DataNotice;
        /// <summary>Only from a store opened with an upstream: on opening and on
        /// any change. While offline, the cached data is shown.</summary>
        public event Action<DMUpstreamStatus> UpstreamStatusChanged;
        public DMUpstreamStatus? UpstreamStatus { get; private set; }
        /// <summary>Result of Put, RemoveUntimed, SaveState, SetCurrentState or
        /// DeleteState: request id, done, reason if refused.</summary>
        public event Action<ulong, bool, string> PutStored;

        public DMTimeState Time { get; private set; } = new DMTimeState { Time = double.NaN };
        public DMState State { get; private set; } = new DMState();
        public bool IsConnected { get; private set; }

        private IntPtr _handle;
        private Thread _thread;
        private volatile bool _running;
        private readonly ConcurrentQueue<Action> _mainQueue = new ConcurrentQueue<Action>();
        private readonly object _nativeLock = new object();

        // background-thread state
        private DMBatch _building;
        private readonly Dictionary<ulong, List<DMItemInfo>> _infoParts = new Dictionary<ulong, List<DMItemInfo>>();
        private HashSet<string> _lastManifest = new HashSet<string>();

        public static string NativeVersion => DMNative.Str(DMNative.dm_version());

        // ------------------------------------------------------------- creation

        /// <summary>Connects to a DataManager; reconnects automatically.</summary>
        /// <param name="decodeKeyData">false: KeyData items keep their raw meta/data
        /// (DMItem.Data) for clients with their own decoder, such as ABR.</param>
        /// <param name="nativeKeyData">KeyData items are not copied into C# at all:
        /// DMItem.Native holds their bytes in the native library and DMItem.View
        /// reads them in place. The receiver disposes Native once it has read it
        /// (or calls DMBatch.ReleaseNative). Overrides decodeKeyData.</param>
        /// <param name="state">The state to follow; "" for the DataManager's current one.</param>
        public static DMClient Connect(string host, int port = 9010, string state = "", string peerName = "",
                                       string token = "", bool compress = false, bool controlOnly = false,
                                       bool decodeKeyData = true, bool nativeKeyData = false)
        {
            CheckLayout();
            uint flags = (compress ? DMNative.WantCompression : 0) | (controlOnly ? DMNative.ControlOnly : 0);
            var h = DMNative.dm_connect(host, (ushort)port, state ?? "",
                                        string.IsNullOrEmpty(peerName) ? SystemInfo.deviceName : peerName,
                                        token ?? "", flags);
            if (h == IntPtr.Zero) throw new ArgumentException("dm_connect failed");
            return new DMClient(h, decodeKeyData, nativeKeyData);
        }

        /// <summary>Serves a local store in-process, with no network (SPEC.md 14.7).</summary>
        public static DMClient OpenStore(string storePath, string state = "", bool decodeKeyData = true,
                                         bool nativeKeyData = false)
        {
            CheckLayout();
            var err = new byte[512];
            var h = DMNative.dm_open_store(storePath, state ?? "", err, (UIntPtr)err.Length);
            if (h == IntPtr.Zero)
                throw new InvalidOperationException("dm_open_store: " + Encoding.UTF8.GetString(err).TrimEnd('\0'));
            return new DMClient(h, decodeKeyData, nativeKeyData);
        }

        /// <summary>
        /// Serves a local store in-process that caches an upstream DataManager
        /// (SPEC.md 15): what the upstream sends is kept in the store, and shown
        /// from it while the upstream can't be reached. upstreamHost "" finds
        /// one by discovery. Time commands and state changes go to the upstream.
        /// </summary>
        public static DMClient OpenStore(string storePath, string upstreamHost, int upstreamPort,
                                         string state = "", bool decodeKeyData = true,
                                         bool nativeKeyData = false, int discoveryPort = 9011)
        {
            CheckLayout();
            var err = new byte[512];
            var h = DMNative.dm_open_store_upstream(storePath, state ?? "", upstreamHost ?? "",
                                                    (ushort)upstreamPort, (ushort)discoveryPort,
                                                    err, (UIntPtr)err.Length);
            if (h == IntPtr.Zero)
                throw new InvalidOperationException("dm_open_store_upstream: " +
                                                    Encoding.UTF8.GetString(err).TrimEnd('\0'));
            return new DMClient(h, decodeKeyData, nativeKeyData);
        }

        /// <summary>Listens for DataManager announcements (blocks for timeoutMs).</summary>
        public static List<DMAnnouncement> Discover(int discoveryPort = 9011, int timeoutMs = 2500)
        {
            var buf = new byte[16384];
            DMNative.dm_discover((ushort)discoveryPort, timeoutMs, buf, (UIntPtr)buf.Length);
            var list = new List<DMAnnouncement>();
            foreach (var line in Encoding.UTF8.GetString(buf).TrimEnd('\0').Split('\n'))
            {
                var f = line.Split('\t');
                if (f.Length < 4) continue;
                list.Add(new DMAnnouncement
                {
                    Address = f[0], Port = int.Parse(f[1]), Name = f[2],
                    Projects = f[3].Length > 0 ? f[3].Split(',') : new string[0],
                });
            }
            return list;
        }

        private static void CheckLayout()
        {
            int managed = Marshal.SizeOf<DMNative.Event>();
            uint native = DMNative.dm_event_size();
            if (managed != native)
                throw new InvalidOperationException(
                    $"DataManager: dm_event is {native} bytes natively but {managed} in C#; the plugin and bindings disagree");
        }

        private readonly bool _decodeKeyData, _nativeKeyData;

        private DMClient(IntPtr handle, bool decodeKeyData, bool nativeKeyData)
        {
            _handle = handle;
            _decodeKeyData = decodeKeyData;
            _nativeKeyData = nativeKeyData;
            _running = true;
            _thread = new Thread(PollLoop) { IsBackground = true, Name = "DataManager poll" };
            _thread.Start();
        }

        public void Dispose()
        {
            List<Waiting> waiting;
            lock (_waitLock)
            {
                waiting = new List<Waiting>(_waiting.Values);
                _waiting.Clear();
            }
            foreach (var w in waiting) w.Cancel();   // awaiting a closed client: canceled
            _running = false;
            _thread?.Join(2000);
            _thread = null;
            lock (_nativeLock)
            {
                if (_handle != IntPtr.Zero) DMNative.dm_close(_handle);
                _handle = IntPtr.Zero;
            }
        }

        // ------------------------------------------------------------- main thread

        /// <summary>Raises pending events on the calling (main) thread. At most
        /// maxBatches batches are delivered per call so a frame is not flooded.</summary>
        public void Dispatch(int maxBatches = 1)
        {
            int batches = 0;
            while (batches < maxBatches && _mainQueue.TryDequeue(out var a))
            {
                if (a.Target is BatchDelivery) batches++;
                a();
            }
        }

        private sealed class BatchDelivery
        {
            public DMClient Client;
            public DMBatch Batch;
            public void Deliver() => Client.BatchReady?.Invoke(Batch);
        }

        /// <summary>Acknowledges a batch once it is shown. Keys listed in
        /// dropped could not be applied and will be resent.</summary>
        public void Ack(DMBatch batch, IList<string> dropped = null)
        {
            batch.ReleaseNative();   // shown: native bytes the receiver kept are no longer needed
            var ptrs = new IntPtr[dropped?.Count ?? 0];
            try
            {
                for (int i = 0; i < ptrs.Length; i++) ptrs[i] = StringToUtf8(dropped[i]);
                Native(h => DMNative.dm_ack(h, batch.Id, ptrs, (uint)ptrs.Length));
            }
            finally
            {
                foreach (var p in ptrs) if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
            }
        }

        /// <summary>The items to receive (SPEC.md 14.4): full addresses such as
        /// "Org/Project/KeyData/Name", "Org/Project/*" for a whole project,
        /// "VisAsset/&lt;uuid&gt;" or "VisAsset/*". Replaces the previous list.
        /// No batches arrive until this is called.</summary>
        public void SetItems(IEnumerable<string> items)
        {
            WithStrings(items, (p, n) => { Native(h => DMNative.dm_set_items(h, p, n)); return 0UL; });
        }

        /// <summary>Asks for the time range of items given as for SetItems. Returns
        /// a request id matched by <see cref="TimeRangeReceived"/>, or 0 if not connected.</summary>
        public ulong GetTimeRange(IEnumerable<string> items)
        {
            return WithStrings(items, (p, n) =>
            {
                lock (_nativeLock) return _handle == IntPtr.Zero ? 0 : DMNative.dm_get_time_range(_handle, p, n);
            });
        }

        // ------------------------------------------------------------- data access (SPEC.md 17)

        /// <summary>The version of an item (full address) in effect at a time
        /// (NaN for an untimed item), with its header: which arrays it has,
        /// their ranges, its point and cell counts. A hash (default: any)
        /// names the version expected; another answers Changed. Returns a
        /// request id matched by <see cref="InfoReceived"/>, or 0 if not
        /// connected or the DataManager doesn't answer data access.</summary>
        public ulong GetInfo(string key, double time, Hash128 hash = default) =>
            GetInfo(new[] { key }, new[] { time }, new[] { hash });

        /// <summary>As GetInfo, for several items: one InfoReceived each, in order.</summary>
        public ulong GetInfo(IList<string> keys, IList<double> times, IList<Hash128> hashes = null)
        {
            int n = keys?.Count ?? 0;
            if (times == null || times.Count != n || (hashes != null && hashes.Count != n))
                throw new ArgumentException("GetInfo: keys, times and hashes must have one entry each");
            var t = new double[n];
            for (int i = 0; i < n; i++) t[i] = times[i];
            byte[] hb = null;
            if (hashes != null)
            {
                hb = new byte[16 * n];
                for (int i = 0; i < n; i++) WriteHash(hashes[i], hb, 16 * i);
            }
            return WithStrings(keys, (p, count) =>
            {
                lock (_nativeLock) return _handle == IntPtr.Zero ? 0 : DMNative.dm_get_info(_handle, p, t, hb, count);
            });
        }

        /// <summary>Values of arrays of a KeyData item ("@position" for its
        /// positions) at the points chosen: the indices given, every point of
        /// the cells given, or all points. Returns a request id matched by
        /// <see cref="ValuesReceived"/>, or 0 as for GetInfo.</summary>
        public ulong GetValues(string key, double time, Hash128 hash, IList<string> arrays, DMSelect select,
                               IList<int> indices = null)
        {
            var idx = new uint[select == DMSelect.All || indices == null ? 0 : indices.Count];
            for (int i = 0; i < idx.Length; i++) idx[i] = (uint)indices[i];
            byte[] hb = null;
            if (hash != default)
            {
                hb = new byte[16];
                WriteHash(hash, hb, 0);
            }
            return WithStrings(arrays, (p, n) =>
            {
                lock (_nativeLock)
                    return _handle == IntPtr.Zero ? 0 :
                        DMNative.dm_get_values(_handle, key ?? "", time, hb, p, n, (int)select, idx, (uint)idx.Length);
            });
        }

        /// <summary>Values of arrays at points of the version a pick named.</summary>
        public ulong GetValues(DMDataAddress at, IList<string> arrays, IList<int> points) =>
            GetValues(at.Key, at.Time, at.Hash, arrays, DMSelect.Points, points);

        /// <summary>GetInfo for one item, awaited. Completes on the main
        /// thread, in Dispatch; Status is Refused if it couldn't be asked.</summary>
        public async Task<DMItemInfo> GetInfoAsync(string key, double time, Hash128 hash = default) =>
            (await GetInfoAsync(new[] { key }, new[] { time }, new[] { hash }))[0];

        /// <summary>GetInfo for several items, awaited: their answers in order.</summary>
        public Task<DMItemInfo[]> GetInfoAsync(IList<string> keys, IList<double> times, IList<Hash128> hashes = null)
        {
            ulong id = GetInfo(keys, times, hashes);
            if (id != 0) return Await<DMItemInfo[]>(id);
            var refused = new DMItemInfo[keys?.Count ?? 0];
            for (int i = 0; i < refused.Length; i++)
                refused[i] = new DMItemInfo { Key = keys[i], Time = times[i], Status = DMDataStatus.Refused };
            return Task.FromResult(refused);
        }

        /// <summary>GetValues, awaited. Completes on the main thread, in
        /// Dispatch; Status is Refused if it couldn't be asked.</summary>
        public Task<DMValues> GetValuesAsync(string key, double time, Hash128 hash, IList<string> arrays,
                                             DMSelect select, IList<int> indices = null)
        {
            ulong id = GetValues(key, time, hash, arrays, select, indices);
            return id != 0 ? Await<DMValues>(id) : Task.FromResult(new DMValues { Status = DMDataStatus.Refused });
        }

        /// <summary>GetValues at points of the version a pick named, awaited.</summary>
        public Task<DMValues> GetValuesAsync(DMDataAddress at, IList<string> arrays, IList<int> points) =>
            GetValuesAsync(at.Key, at.Time, at.Hash, arrays, DMSelect.Points, points);

        private static unsafe void WriteHash(Hash128 h, byte[] to, int at)
        {
            // Hash128 is two ulongs, as DMClient builds it from the event's bytes.
            fixed (byte* p = &to[at]) *(Hash128*)p = h;
        }

        // Awaited requests. A reply is completed on the main thread (Post); one
        // that comes before anyone waits for it (asked from another thread) is
        // kept for a while.
        private sealed class Waiting
        {
            public Action<object> Set;
            public Action Cancel;
        }
        private readonly object _waitLock = new object();
        private readonly Dictionary<ulong, Waiting> _waiting = new Dictionary<ulong, Waiting>();
        private readonly Dictionary<ulong, object> _early = new Dictionary<ulong, object>();
        private readonly Queue<ulong> _earlyOrder = new Queue<ulong>();

        private Task<T> Await<T>(ulong id)
        {
            lock (_waitLock)
            {
                if (_early.TryGetValue(id, out var r))
                {
                    _early.Remove(id);
                    return Task.FromResult((T)r);
                }
                var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiting[id] = new Waiting { Set = o => tcs.TrySetResult((T)o), Cancel = () => tcs.TrySetCanceled() };
                return tcs.Task;
            }
        }

        private void Complete(ulong id, object result)   // main thread
        {
            Waiting w;
            lock (_waitLock)
            {
                if (_waiting.TryGetValue(id, out w)) _waiting.Remove(id);
                else
                {
                    _early[id] = result;
                    _earlyOrder.Enqueue(id);
                    while (_earlyOrder.Count > 64) _early.Remove(_earlyOrder.Dequeue());
                }
            }
            w?.Set(result);
        }

        /// <summary>Moves every client of this state to time t, ending any sweep.
        /// Pausing is a move to the current time.</summary>
        public void MoveTo(double time) => Native(h => DMNative.dm_move_to(h, time));

        /// <summary>Goes from t0 to t1 in `intervals` even steps, at up to
        /// perSecond per second (0: as fast as every client can go).</summary>
        public void Sweep(double t0, double t1, int intervals, double perSecond, DMSweepMode mode = DMSweepMode.Stop)
            => Native(h => DMNative.dm_sweep(h, t0, t1, (uint)Math.Max(0, intervals), perSecond, (int)mode));

        /// <summary>Stops a sweep where it is.</summary>
        public void Pause()
        {
            if (Time.HasTime) MoveTo(Time.Time);
        }

        /// <summary>Follows another state; "" for the DataManager's current one.</summary>
        public void SetState(string state) => Native(h => DMNative.dm_set_state(h, state ?? ""));

        /// <summary>Saves JSON as the named state and makes it the current one.
        /// Returns a request id matched by <see cref="PutStored"/>.</summary>
        public ulong SaveState(string state, string json)
        {
            lock (_nativeLock) return _handle == IntPtr.Zero ? 0 : DMNative.dm_save_state(_handle, state, json);
        }

        public ulong SetCurrentState(string state)
        {
            lock (_nativeLock) return _handle == IntPtr.Zero ? 0 : DMNative.dm_set_current_state(_handle, state);
        }

        public ulong DeleteState(string state)
        {
            lock (_nativeLock) return _handle == IntPtr.Zero ? 0 : DMNative.dm_delete_state(_handle, state);
        }

        public void ListStates() => Native(DMNative.dm_list_states);
        public void ListProjects() => Native(DMNative.dm_list_projects);

        private static ulong WithStrings(IEnumerable<string> items, Func<IntPtr[], uint, ulong> f)
        {
            var list = new List<string>(items ?? new string[0]);
            var ptrs = new IntPtr[list.Count];
            try
            {
                for (int i = 0; i < ptrs.Length; i++) ptrs[i] = StringToUtf8(list[i]);
                return f(ptrs, (uint)ptrs.Length);
            }
            finally
            {
                foreach (var p in ptrs) if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
            }
        }

        /// <summary>Writes a VisAsset, "VisAsset/&lt;uuid&gt;", for every state
        /// (SPEC.md 5.8, 14.3). Returns a request id matched by <see cref="PutStored"/>,
        /// or 0 if not connected.</summary>
        public ulong Put(string key, string metaJson, byte[] data)
        {
            var meta = Encoding.UTF8.GetBytes(string.IsNullOrEmpty(metaJson) ? "{}" : metaJson);
            data = data ?? new byte[0];
            lock (_nativeLock)
                return _handle == IntPtr.Zero ? 0 : DMNative.dm_put(_handle, key, meta, (uint)meta.Length, data, (ulong)data.LongLength);
        }

        public ulong RemoveUntimed(string key)
        {
            lock (_nativeLock)
                return _handle == IntPtr.Zero ? 0 : DMNative.dm_remove_untimed(_handle, key);
        }

        private void Native(Func<IntPtr, int> f)
        {
            lock (_nativeLock)
            {
                if (_handle != IntPtr.Zero) f(_handle);
            }
        }

        private static IntPtr StringToUtf8(string s)
        {
            var b = Encoding.UTF8.GetBytes((s ?? "") + "\0");
            var p = Marshal.AllocHGlobal(b.Length);
            Marshal.Copy(b, 0, p, b.Length);
            return p;
        }

        // ------------------------------------------------------------- background thread

        private void PollLoop()
        {
            var ev = new DMNative.Event();
            while (_running)
            {
                bool got;
                Action after = null;   // work done after the native event is released
                lock (_nativeLock)
                {
                    got = _handle != IntPtr.Zero && DMNative.dm_poll(_handle, ref ev) != 0;
                    if (got)
                    {
                        _keepEvent = false;
                        try { after = Handle(ref ev); }
                        catch (Exception e) { Debug.LogException(e); }
                        // An item kept native (nativeKeyData) owns its event now.
                        finally { if (!_keepEvent) DMNative.dm_release(_handle, ref ev); }
                    }
                }
                try { after?.Invoke(); }
                catch (Exception e) { Debug.LogException(e); }
                if (!got) Thread.Sleep(2);
            }
        }

        private void Post(Action a) => _mainQueue.Enqueue(a);

        // Copies what it needs out of the native event. Anything slow (item
        // decoding) is returned as an action to run once the event is released,
        // so Ack and playback calls are not held up by the native lock.
        private Action Handle(ref DMNative.Event ev)
        {
            switch (ev.type)
            {
                case DMNative.EvConnected:
                {
                    string state = DMNative.Str(ev.message);
                    Post(() => { IsConnected = true; Connected?.Invoke(state); });
                    break;
                }
                case DMNative.EvDisconnected:
                {
                    string reason = DMNative.Str(ev.message);
                    _building?.ReleaseNative();
                    _building = null;   // a partial batch is never delivered
                    _lastManifest = new HashSet<string>();   // a reconnect starts from nothing
                    Post(() => { IsConnected = false; Disconnected?.Invoke(reason); });
                    break;
                }
                case DMNative.EvRejected:
                {
                    int code = ev.code; string msg = DMNative.Str(ev.message);
                    Post(() => Rejected?.Invoke(code, msg));
                    break;
                }
                case DMNative.EvError:
                {
                    int code = ev.code; string msg = DMNative.Str(ev.message);
                    Post(() => Error?.Invoke(code, msg));
                    break;
                }
                case DMNative.EvTimeState:
                {
                    var ts = new DMTimeState { Time = ev.time, Sweeping = ev.code != 0 };
                    Post(() => { Time = ts; TimeStateChanged?.Invoke(ts); });
                    break;
                }
                case DMNative.EvState:
                {
                    var st = DMState.From(DMNative.Str(ev.key), ev.meta_length > 0 ? DMNative.Str(ev.meta) : "");
                    Post(() => { State = st; StateChanged?.Invoke(st); });
                    break;
                }
                case DMNative.EvStateList:
                {
                    string current = DMNative.Str(ev.message);
                    var names = Strings(ev.keys, ev.count);
                    Post(() => StateListReceived?.Invoke(current, names));
                    break;
                }
                case DMNative.EvTimeRange:
                {
                    var r = new DMTimeRange { RequestId = ev.batch_id, Min = ev.time, Max = ev.time_max,
                                              Times = new double[ev.count] };
                    if (ev.count > 0) Marshal.Copy(ev.times, r.Times, 0, (int)ev.count);
                    Post(() => TimeRangeReceived?.Invoke(r));
                    break;
                }
                case DMNative.EvInfo:
                {
                    var info = new DMItemInfo
                    {
                        RequestId = ev.batch_id,
                        Key = DMNative.Str(ev.key),
                        Time = ev.time,
                        Status = (DMDataStatus)ev.code,
                        Hash = new Hash128(ev.hash0, ev.hash1),
                        DataLength = (long)ev.data_length,
                        Meta = ev.meta_length > 0 ? DMNative.Str(ev.meta) : "",
                    };
                    DMAddress.Split(info.Key, out _, out string type, out _);
                    if (info.IsOK && type == "KeyData")
                    {
                        try { info.Header = JsonUtility.FromJson<DMKeyDataMeta>(info.Meta); }
                        catch (Exception) { info.Header = null; }
                    }
                    // One event per item: answer the request once it has them all.
                    if (!_infoParts.TryGetValue(info.RequestId, out var parts))
                        _infoParts[info.RequestId] = parts = new List<DMItemInfo>();
                    parts.Add(info);
                    if (parts.Count >= ev.count)
                    {
                        _infoParts.Remove(info.RequestId);
                        var all = parts.ToArray();
                        Post(() =>
                        {
                            foreach (var i in all) InfoReceived?.Invoke(i);
                            Complete(all[0].RequestId, all);
                        });
                    }
                    break;
                }
                case DMNative.EvValues:
                {
                    var v = new DMValues
                    {
                        RequestId = ev.batch_id,
                        Status = (DMDataStatus)ev.code,
                        Hash = new Hash128(ev.hash0, ev.hash1),
                        All = ev.points == IntPtr.Zero,
                        PointCount = (int)ev.point_count,
                    };
                    if (!v.All && ev.point_count > 0)
                    {
                        v.Points = new int[ev.point_count];
                        Marshal.Copy(ev.points, v.Points, 0, v.Points.Length);   // uint32 indices, < 2^31
                    }
                    var names = Strings(ev.keys, ev.count);
                    v.Arrays = new DMArrayValues[names.Length];
                    for (int a = 0; a < names.Length; a++)
                    {
                        int c = Marshal.ReadByte(ev.components, a);
                        var values = new float[(long)ev.point_count * c];
                        if (values.Length > 0)
                            Marshal.Copy(Marshal.ReadIntPtr(ev.values, a * IntPtr.Size), values, 0, values.Length);
                        v.Arrays[a] = new DMArrayValues { Name = names[a], Components = c, Values = values };
                    }
                    Post(() =>
                    {
                        ValuesReceived?.Invoke(v);
                        Complete(v.RequestId, v);
                    });
                    break;
                }
                case DMNative.EvDataNotice:
                {
                    double t = ev.time;
                    Post(() => DataNotice?.Invoke(t));
                    break;
                }
                case DMNative.EvUpstreamStatus:
                {
                    var s = new DMUpstreamStatus
                    {
                        State = (DMUpstreamStatus.Kind)ev.code,
                        Offline = DMNative.Str(ev.message),
                        LastOnline = ev.time,
                    };
                    Post(() => { UpstreamStatus = s; UpstreamStatusChanged?.Invoke(s); });
                    break;
                }
                case DMNative.EvBatchBegin:
                    _building = new DMBatch { Id = ev.batch_id, Time = ev.time };
                    break;
                case DMNative.EvManifest:
                    if (_building == null) break;
                    for (int i = 0; i < ev.count; i++)
                    {
                        string key = DMNative.Str(Marshal.ReadIntPtr(ev.keys, i * IntPtr.Size));
                        ulong h0 = (ulong)Marshal.ReadInt64(ev.hashes, 16 * i);
                        ulong h1 = (ulong)Marshal.ReadInt64(ev.hashes, 16 * i + 8);
                        _building.Manifest.Add(new KeyValuePair<string, Hash128>(key, new Hash128(h0, h1)));
                    }
                    break;
                case DMNative.EvItem:
                {
                    if (_building == null) break;
                    if (_nativeKeyData && DMNative.Str(ev.key).Contains("/KeyData/"))
                    {
                        var native = new DMNativeData(ev);
                        _keepEvent = true;
                        var kept = NewItem(ref ev);
                        kept.Native = native;
                        var into = _building;
                        return () => { MakeView(kept); into.Items[kept.Key] = kept; };
                    }
                    var item = CopyItem(ref ev);
                    var batch = _building;
                    return () => { Decode(item); batch.Items[item.Key] = item; };
                }
                case DMNative.EvBatchEnd:
                {
                    var b = _building;
                    _building = null;
                    if (b == null || b.Id != ev.batch_id)
                    {
                        b?.ReleaseNative();
                        break;
                    }
                    var now = new HashSet<string>();
                    foreach (var kv in b.Manifest) now.Add(kv.Key);
                    foreach (var k in _lastManifest)
                        if (!now.Contains(k)) b.Removed.Add(k);
                    _lastManifest = now;
                    Post(new BatchDelivery { Client = this, Batch = b }.Deliver);
                    break;
                }
                case DMNative.EvPutStored:
                {
                    ulong id = ev.batch_id; bool ok = ev.code == 0; string msg = DMNative.Str(ev.message);
                    Post(() => PutStored?.Invoke(id, ok, msg));
                    break;
                }
                case DMNative.EvProjectList:
                {
                    var names = Strings(ev.keys, ev.count);
                    Post(() => ProjectListReceived?.Invoke(names));
                    break;
                }
            }
            return null;
        }

        private static string[] Strings(IntPtr keys, uint count)
        {
            var names = new string[count];
            for (int i = 0; i < names.Length; i++)
                names[i] = DMNative.Str(Marshal.ReadIntPtr(keys, i * IntPtr.Size));
            return names;
        }

        private bool _keepEvent;   // poll thread: Handle kept the event (native item)

        // Reads a native item's header and checks its size; on failure the item
        // carries DecodeError and its bytes are released at once.
        private static void MakeView(DMItem item)
        {
            try
            {
                item.View = DMKeyDataView.From(item.Meta, item.Native);
            }
            catch (Exception e)
            {
                item.DecodeError = e.Message;
                item.Native.Dispose();
            }
        }

        private static DMItem NewItem(ref DMNative.Event ev)
        {
            string key = DMNative.Str(ev.key);
            DMAddress.Split(key, out string project, out string type, out string name);
            return new DMItem
            {
                Key = key,
                Project = project,
                Type = type,
                Name = name,
                Hash = new Hash128(ev.hash0, ev.hash1),
                Meta = ev.meta_length > 0 ? DMNative.Str(ev.meta) : "{}",
            };
        }

        private static DMItem CopyItem(ref DMNative.Event ev)
        {
            string key = DMNative.Str(ev.key);
            DMAddress.Split(key, out string project, out string type, out string name);
            var item = new DMItem
            {
                Key = key,
                Project = project,
                Type = type,
                Name = name,
                Hash = new Hash128(ev.hash0, ev.hash1),
                Meta = ev.meta_length > 0 ? DMNative.Str(ev.meta) : "{}",
            };
            if (ev.data_length > int.MaxValue)
            {
                item.DecodeError = "item larger than 2 GB";
                return item;
            }
            item.Data = new byte[(int)ev.data_length];
            if (item.Data.Length > 0) Marshal.Copy(ev.data, item.Data, 0, item.Data.Length);
            return item;
        }

        private void Decode(DMItem item)
        {
            if (item.Data == null) return;
            if (item.Type == "KeyData" && !_decodeKeyData) return;
            try
            {
                switch (item.Type)
                {
                    case "KeyData":
                        item.KeyData = DMKeyData.Decode(item.Meta, item.Data);
                        item.Data = null;
                        break;
                    case "Colormap":
                        item.Colormap = DMColormap.Decode(item.Data);
                        break;
                    case "Bounds":
                        if (item.Data.Length >= 24)
                        {
                            var f = new float[6];
                            Buffer.BlockCopy(item.Data, 0, f, 0, 24);
                            var b = new Bounds();
                            b.SetMinMax(new Vector3(f[0], f[2], f[4]), new Vector3(f[1], f[3], f[5]));
                            item.Bounds = b;
                        }
                        break;
                    case "Visibility":
                        item.Visible = item.Data.Length > 0 && item.Data[0] != 0;
                        break;
                    case "State":
                        item.Text = Encoding.UTF8.GetString(item.Data);
                        break;
                    case "VisAsset":
                        item.Files = DMBundle.Unpack(item.Data);
                        item.Data = null;
                        break;
                }
            }
            catch (Exception e)
            {
                item.DecodeError = e.Message;
            }
        }
    }
}
