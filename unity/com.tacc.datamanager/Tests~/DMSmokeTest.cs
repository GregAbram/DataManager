using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using DataManager;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

public static class DMSmokeTest
{
    static int failures;
    static void Fail(string m) { failures++; Debug.Log("[DMTEST] FAIL " + m); }

    public static void Run()
    {
        Debug.Log("[DMTEST] native " + DMClient.NativeVersion);
        string store = Environment.GetEnvironmentVariable("DM_TEST_STORE");
        string state = Environment.GetEnvironmentVariable("DM_TEST_STATE") ?? "";   // "": the store's current state
        RunOne(DMClient.OpenStore(store, state), "in-process");
        int port = int.Parse(Environment.GetEnvironmentVariable("DM_TEST_PORT") ?? "0");
        if (port > 0) RunOne(DMClient.Connect("127.0.0.1", port, state, "unity-smoke", compress: true), "network");
        Debug.Log("[DMTEST] failures " + failures);
        EditorApplication.Exit(failures == 0 ? 0 : 1);
    }

    static void RunOne(DMClient c, string label)
    {
        int batches = 0, items = 0, meshes = 0, removed = 0; long points = 0; bool started = false;
        var held = new Dictionary<string, Hash128>();
        var times = new HashSet<double>();
        c.Connected += s => Debug.Log($"[DMTEST] {label}: connected, state {s}");
        c.Rejected += (code, m) => Fail($"{label}: rejected {code} {m}");
        c.StateChanged += st =>
        {
            Debug.Log($"[DMTEST] {label}: state {st.Name}, data [{string.Join(", ", st.Data)}]");
            if (st.Data.Length == 0) Fail($"{label}: state {st.Name} names no data");
            c.SetItems(st.Data);
            c.GetTimeRange(st.Data);
        };
        c.TimeRangeReceived += r =>
        {
            if (started) return;
            started = true;
            Debug.Log($"[DMTEST] {label}: range=[{r.Min},{r.Max}], {r.Times.Length} timesteps");
            c.Sweep(r.Min, r.Max, Math.Max(1, r.Times.Length - 1), 50, DMSweepMode.Loop);
        };
        c.BatchReady += b =>
        {
            batches++; times.Add(b.Time);
            foreach (var k in b.Removed) { held.Remove(k); removed++; }
            foreach (var it in b.Items.Values)
            {
                items++;
                if (it.DecodeError != null) Fail($"{label}: {it.Key}: {it.DecodeError}");
                held[it.Key] = it.Hash;
                var kd = it.KeyData;
                if (kd == null) continue;
                points += kd.PointCount;
                if (kd.Positions.Length != 3 * kd.PointCount) Fail($"{label}: {it.Key} positions");
                if (kd.Topology == DMTopology.Triangles)
                {
                    var tris = DMConvert.Triangles(kd.Cells, kd.Meta.num_cells);
                    var verts = new Vector3[kd.PointCount];
                    for (int i = 0; i < verts.Length; i++) verts[i] = DMConvert.Point(kd.Positions, i);
                    var mesh = new Mesh { indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
                    mesh.vertices = verts; mesh.triangles = tris;
                    if (mesh.triangles.Length != tris.Length || tris.Length != 3 * kd.Meta.num_cells) Fail($"{label}: {it.Key} mesh");
                    UnityEngine.Object.DestroyImmediate(mesh);
                    meshes++;
                }
            }
            foreach (var kv in b.Manifest)
                if (!held.TryGetValue(kv.Key, out var h) || h != kv.Value) Fail($"{label}: batch {b.Id}: {kv.Key} not held at manifest version");
            if (held.Count != b.Manifest.Count) Fail($"{label}: batch {b.Id}: held {held.Count} != manifest {b.Manifest.Count}");
            c.Ack(b);
        };
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 4000) { c.Dispatch(4); Thread.Sleep(2); }
        c.Dispose();
        Debug.Log($"[DMTEST] {label}: batches={batches} distinct times={times.Count} items={items} meshes={meshes} removed={removed} points={points}");
        if (batches < 10) Fail($"{label}: only {batches} batches");
    }
}
