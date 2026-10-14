// Managed client over the C API (SPEC.md sections 9 and 10).
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UnityEngine;

namespace DataManager
{
    public struct DMPlaybackState
    {
        public string Project;
        public bool Playing, Loop, FollowLive, SourceConnected;
        public double Time, Rate, MinTime, MaxTime;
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
    }

    /// <summary>
    /// A DataManager client. Native polling and item decoding run on a
    /// background thread; call <see cref="Dispatch"/> from the main thread
    /// (e.g. in Update) to receive events there.
    ///
    /// <code>
    /// client = DMClient.Connect("10.0.0.49", 9010, "Org/Run1", "Quest");
    /// client.BatchReady += batch => { Apply(batch); client.Ack(batch); };
    /// void Update() => client.Dispatch();
    /// </code>
    /// </summary>
    public sealed class DMClient : IDisposable
    {
        public event Action<string> Connected;              // project ("" if none yet)
        public event Action<string> Disconnected;           // reason; reconnects by itself
        public event Action<int, string> Rejected;
        public event Action<int, string> Error;
        public event Action<DMPlaybackState> PlaybackStateChanged;
        public event Action<DMBatch> BatchReady;
        public event Action<string[]> ProjectListReceived;
        /// <summary>Result of Put/RemoveUntimed: request id, stored, reason if refused.</summary>
        public event Action<ulong, bool, string> PutStored;

        public DMPlaybackState State { get; private set; }
        public bool IsConnected { get; private set; }
        public string Project { get; private set; } = "";

        private IntPtr _handle;
        private Thread _thread;
        private volatile bool _running;
        private readonly ConcurrentQueue<Action> _mainQueue = new ConcurrentQueue<Action>();
        private readonly object _nativeLock = new object();

        // background-thread state
        private DMBatch _building;
        private HashSet<string> _lastManifest = new HashSet<string>();

        public static string NativeVersion => DMNative.Str(DMNative.dm_version());

        // ------------------------------------------------------------- creation

        /// <summary>Connects to a DataManager; reconnects automatically.</summary>
        /// <param name="decodeKeyData">false: KeyData items keep their raw meta/data
        /// (DMItem.Data) for clients with their own decoder, such as ABR.</param>
        public static DMClient Connect(string host, int port = 9010, string project = "", string peerName = "",
                                       string token = "", bool compress = false, bool controlOnly = false,
                                       bool decodeKeyData = true)
        {
            CheckLayout();
            uint flags = (compress ? DMNative.WantCompression : 0) | (controlOnly ? DMNative.ControlOnly : 0);
            var h = DMNative.dm_connect(host, (ushort)port, project ?? "",
                                        string.IsNullOrEmpty(peerName) ? SystemInfo.deviceName : peerName,
                                        token ?? "", flags);
            if (h == IntPtr.Zero) throw new ArgumentException("dm_connect failed");
            return new DMClient(h, decodeKeyData);
        }

        /// <summary>Plays a project from a local store, in-process, no network.</summary>
        public static DMClient OpenStore(string storePath, string project, double rate = 5,
                                         bool decodeKeyData = true)
        {
            CheckLayout();
            var err = new byte[512];
            var h = DMNative.dm_open_store(storePath, project ?? "", rate, err, (UIntPtr)err.Length);
            if (h == IntPtr.Zero)
                throw new InvalidOperationException("dm_open_store: " + Encoding.UTF8.GetString(err).TrimEnd('\0'));
            return new DMClient(h, decodeKeyData);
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

        private readonly bool _decodeKeyData;

        private DMClient(IntPtr handle, bool decodeKeyData)
        {
            _handle = handle;
            _decodeKeyData = decodeKeyData;
            _running = true;
            _thread = new Thread(PollLoop) { IsBackground = true, Name = "DataManager poll" };
            _thread.Start();
        }

        public void Dispose()
        {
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

        public void Play() => Native(DMNative.dm_play);
        public void Pause() => Native(DMNative.dm_pause);
        public void Seek(double time) => Native(h => DMNative.dm_seek(h, time));
        public void Step(int delta) => Native(h => DMNative.dm_step(h, delta));
        public void SetRate(double timestepsPerSecond) => Native(h => DMNative.dm_set_rate(h, timestepsPerSecond));
        public void SetLoop(bool loop) => Native(h => DMNative.dm_set_loop(h, loop ? 1 : 0));
        public void FollowLive(bool follow) => Native(h => DMNative.dm_follow_live(h, follow ? 1 : 0));
        public void SelectProject(string project) => Native(h => DMNative.dm_select_project(h, project));
        public void ListProjects() => Native(DMNative.dm_list_projects);

        /// <summary>Writes the current version of an untimed item (SPEC.md 5.8),
        /// e.g. "State/abr". Returns a request id matched by <see cref="PutStored"/>,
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
                        try { after = Handle(ref ev); }
                        catch (Exception e) { Debug.LogException(e); }
                        finally { DMNative.dm_release(_handle, ref ev); }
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
                    string project = DMNative.Str(ev.message);
                    Post(() => { IsConnected = true; Project = project; Connected?.Invoke(project); });
                    break;
                }
                case DMNative.EvDisconnected:
                {
                    string reason = DMNative.Str(ev.message);
                    _building = null;   // a partial batch is never delivered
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
                case DMNative.EvPlaybackState:
                {
                    var s = ev.state;
                    var st = new DMPlaybackState
                    {
                        Project = DMNative.Str(s.project), Playing = s.playing != 0, Loop = s.loop != 0,
                        FollowLive = s.follow_live != 0, SourceConnected = s.source_connected != 0,
                        Time = s.time, Rate = s.rate, MinTime = s.min_time, MaxTime = s.max_time,
                    };
                    Post(() => { State = st; PlaybackStateChanged?.Invoke(st); });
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
                    var item = CopyItem(ref ev);
                    var batch = _building;
                    return () => { Decode(item); batch.Items[item.Key] = item; };
                }
                case DMNative.EvBatchEnd:
                {
                    var b = _building;
                    _building = null;
                    if (b == null || b.Id != ev.batch_id) break;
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
                    var names = new string[ev.count];
                    for (int i = 0; i < names.Length; i++)
                        names[i] = DMNative.Str(Marshal.ReadIntPtr(ev.keys, i * IntPtr.Size));
                    Post(() => ProjectListReceived?.Invoke(names));
                    break;
                }
            }
            return null;
        }

        private static DMItem CopyItem(ref DMNative.Event ev)
        {
            string key = DMNative.Str(ev.key);
            int slash = key.IndexOf('/');
            var item = new DMItem
            {
                Key = key,
                Type = slash < 0 ? key : key.Substring(0, slash),
                Name = slash < 0 ? "" : key.Substring(slash + 1),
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
