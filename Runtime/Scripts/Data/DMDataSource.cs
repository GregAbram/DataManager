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
using System.Threading.Tasks;
using DataManager;
using UnityEngine;

namespace IVLab.ABREngine
{
    /// <summary>
    /// Feeds ABR from a DataManager (see SPEC.md in the DataManager
    /// repository): over the network, by discovery, or in-process from a
    /// local store. Each batch is converted to RawDatasets on a worker thread,
    /// then applied, rendered and acknowledged on the main thread.
    ///
    /// Data paths are the DataManager project plus the item key, so project
    /// `GDA/series` and key `KeyData/contour` become `GDA/series/KeyData/contour`.
    /// Only KeyData items are used; colormaps and the rest of an item's
    /// appearance come from the ABR state.
    /// </summary>
    public class DMDataSource : IDisposable
    {
        public DMClient Client { get; private set; }

        /// <summary>Time of the batch currently shown.</summary>
        public double CurrentTime { get; private set; }

        private readonly ABRConfig.DataManagerOptions _opts;
        private Task<List<DMAnnouncement>> _discovery;
        private float _nextDiscovery;

        private DMBatch _pendingBatch;
        private Task<List<Built>> _pendingBuild;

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
            if (!string.IsNullOrEmpty(o.store))
            {
                string store = Path.IsPathRooted(o.store) || abrRoot == null ? o.store : Path.Combine(abrRoot, o.store);
                Debug.Log($"[ABR DataManager] playing store {store}, project '{o.project}'");
                Attach(DMClient.OpenStore(store, o.project ?? "", o.rate, decodeKeyData: false));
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
            Debug.Log($"[ABR DataManager] connecting to {host}:{port}, project '{_opts.project}'");
            Attach(DMClient.Connect(host, port, _opts.project ?? "", "ABR " + SystemInfo.deviceName,
                                    compress: _opts.compress, decodeKeyData: false));
        }

        private void Attach(DMClient c)
        {
            Client = c;
            c.Connected += p => Debug.Log($"[ABR DataManager] connected, project '{p}'");
            c.Disconnected += r => Debug.Log($"[ABR DataManager] connection lost ({r}); reconnecting");
            c.Rejected += (code, m) => Debug.LogWarning($"[ABR DataManager] refused: {m}");
            c.Error += (code, m) => Debug.LogWarning($"[ABR DataManager] {m}");
            c.BatchReady += OnBatch;
        }

        public void Dispose()
        {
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

        // ------------------------------------------------------------ batches

        private string PathOf(string key) => (Client.Project ?? "") + "/" + key;

        private void OnBatch(DMBatch b)
        {
            var items = new List<DMItem>();
            foreach (var it in b.Items.Values)
                if (it.Type == "KeyData" && it.Data != null) items.Add(it);
            string project = Client.Project ?? "";
            _pendingBatch = b;
            _pendingBuild = Task.Run(() =>
            {
                var built = new List<Built>();
                foreach (var it in items)
                {
                    var r = new Built { Path = project + "/" + it.Key };
                    try { r.Data = ToRawDataset(it.Meta, it.Data); }
                    catch (Exception e) { r.Error = e.Message; }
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
                if (!key.StartsWith("KeyData/")) continue;
                string path = PathOf(key);
                store.SetRawDatasetAbsent(path);
                changed.Add(path);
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

            foreach (var path in changed)
                foreach (var di in ABREngine.Instance.GetDataImpressions(path))
                    di.RenderHints.DataChanged = true;

            // Impressions created before their data arrived have no KeyData yet:
            // re-apply the state so they pick it up.
            if (newData && ABREngine.Instance.State != null) ABREngine.Instance.ReapplyState();
            else if (changed.Count > 0) ABREngine.Instance.Render();

            CurrentTime = b.Time;
            Client.Ack(b);
        }

        /// <summary>
        /// KeyData (ParaView frame, SPEC.md 4) → RawDataset in the frame ABR
        /// has always received: positions with z negated, as SendToABR.py used
        /// to do. Vectors stay in the ParaView frame; RawDataset negates their z
        /// when it decodes them.
        /// </summary>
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
