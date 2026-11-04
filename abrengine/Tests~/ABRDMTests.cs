using System;
using System.Collections;
using System.IO;
using System.Linq;
using IVLab.ABREngine;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

public class ABRDMTests
{
    // ABR_ROOT: a root with media/ and state.json; ABR starts from DM_TEST_NODATA_ROOT
    // (abr.json without a data source) so the state can be loaded before any data.
    static string Root => Environment.GetEnvironmentVariable("ABR_ROOT");
    const string P = "GDA/series/KeyData/";

    static IEnumerator WaitFor(Func<bool> cond, float seconds, string what)
    {
        float end = Time.realtimeSinceStartup + seconds;
        while (!cond())
        {
            if (Time.realtimeSinceStartup > end) Assert.Fail("timed out waiting for " + what);
            yield return null;
        }
    }

    static int FileNumPoints(string stem) =>
        (int)JObject.Parse(File.ReadAllText(Path.Combine(Root, "media/datasets", P + stem + ".tstep")))["num_points"];

    static int RawPoints(string name) =>
        ABREngine.Instance.Data.TryGetRawDataset(P + name, out var r) ? r.vertexArray.Length : -1;

    static int Linked(string name) => ABREngine.Instance.GetDataImpressions(P + name).Count;

    [UnityTest]
    public IEnumerator StreamsSeriesIntoState()
    {
        string root = Root;
        Assert.IsNotNull(root, "ABR_ROOT must be set");
        Environment.SetEnvironmentVariable("ABR_ROOT", Environment.GetEnvironmentVariable("DM_TEST_NODATA_ROOT"));
        var cam = new GameObject("Main Camera").AddComponent<Camera>();
        cam.tag = "MainCamera";
        var go = new GameObject("ABR");
        go.SetActive(false);
        var engine = go.AddComponent<ABREngine>();
        engine.Config = ScriptableObject.CreateInstance<ABRConfig>();
        go.SetActive(true);
        Environment.SetEnvironmentVariable("ABR_ROOT", root);
        yield return WaitFor(() => ABREngine.Instance != null && ABREngine.Instance.IsInitialized, 20, "ABREngine");
        Assert.IsNull(ABREngine.Instance.DataSource, "no data source configured yet");

        // 1. State first: impressions exist but have no data to link to.
        ABREngine.Instance.LoadState<PathStateFileLoader>(Path.Combine(root, "state.json"));
        yield return null;
        Assert.AreEqual(0, Linked("contour"), "before data: contour impression not linked");

        // 2. Data source starts (in-process store with no DataManager state): it
        // asks for what the loaded state uses, and re-applies it as data arrives.
        ABREngine.Instance.SetDataSource(new ABRConfig.DataManagerOptions
        {
            store = Path.Combine(root, "media/datasets"),
        });
        var src = ABREngine.Instance.DataSource;
        yield return WaitFor(() => src.Client.IsConnected && RawPoints("contour") > 0, 20, "first batch");
        yield return null;
        Assert.Greater(Linked("contour"), 0, "after data: contour impression linked");
        Assert.Greater(Linked("lines"), 0, "after data: lines impression linked");

        // 3. Newest time of the data first (t=1).
        Assert.AreEqual(1.0, src.CurrentTime, 1e-9);
        Assert.AreEqual(FileNumPoints("contour-1.000"), RawPoints("contour"), "contour at t=1");
        foreach (var n in new[] { "lines", "points" })
            Assert.Greater(RawPoints(n), 0, n + " present");
        // Only what the state uses is asked for (SPEC.md 14.4).
        Assert.AreEqual(-1, RawPoints("slice"), "slice: in the project, not used by the state, not sent");

        // 4. Same frame ABR always had: the files are z-negated, the DataManager
        // converts them to ParaView's frame, ABR negates back.
        var pts = File.ReadAllBytes(Path.Combine(root, "media/datasets", P + "points.bin"));
        ABREngine.Instance.Data.TryGetRawDataset(P + "points", out var praw);
        Assert.AreEqual(BitConverter.ToSingle(pts, 8), praw.vertexArray[0].z, 1e-6, "points z as in the ABR file");

        // 5. Time: sample-and-hold picks the 0.444 version at t=0.5.
        ABREngine.Instance.SetCurrentTime(0.5f);
        yield return WaitFor(() => Math.Abs(src.CurrentTime - 0.5) < 1e-9, 20, "seek to 0.5");
        Assert.AreEqual(FileNumPoints("contour-0.444"), RawPoints("contour"), "contour at t=0.5");
        Assert.AreEqual(0.5f, ABREngine.Instance.GetCurrentTime(), 1e-6);

        ABREngine.Instance.SetScaleTime(0f);
        yield return WaitFor(() => Math.Abs(src.CurrentTime) < 1e-9, 20, "seek to 0");
        Assert.AreEqual(FileNumPoints("contour-0.000"), RawPoints("contour"), "contour at t=0");
        Assert.Greater(Linked("contour"), 0, "still linked after replacing data");

        // 6. Impressions produced geometry.
        yield return null;
        int meshVerts = go.GetComponentsInChildren<MeshFilter>(true).Sum(f => f.sharedMesh != null ? f.sharedMesh.vertexCount : 0);
        Debug.Log($"[ABRDMTEST] rendered vertices: {meshVerts}");
        Assert.Greater(meshVerts, 0, "impressions produced meshes");

        // 7. Items that become absent (SPEC.md 3): the ParaView test project has
        // Contour1 and isolines absent at t=1. Impressions draw nothing then,
        // without errors, and get their data back when it returns.
        const string Q = "Test/pv/KeyData/";
        Func<string, int> qpoints = n => ABREngine.Instance.Data.TryGetRawDataset(Q + n, out var r) ? r.vertexArray.Length : -1;
        ABREngine.Instance.SetDataSource(new ABRConfig.DataManagerOptions
        {
            store = Path.Combine(root, "pvstore"),
        });
        src = ABREngine.Instance.DataSource;
        ABREngine.Instance.LoadState<PathStateFileLoader>(Path.Combine(root, "pvstate.json"));
        yield return WaitFor(() => src.Client.IsConnected && src.CurrentTime == 1.0 && qpoints("MaskPoints1") > 0, 20, "Test/pv at t=1");
        ABREngine.Instance.SetCurrentTime(0.5f);
        yield return WaitFor(() => Math.Abs(src.CurrentTime - 0.5) < 1e-9 && qpoints("Contour1") > 0, 20, "Test/pv at t=0.5");
        Assert.Greater(ABREngine.Instance.GetDataImpressions(Q + "Contour1").Count, 0, "Contour1 impression linked");
        ABREngine.Instance.SetCurrentTime(1f);
        yield return WaitFor(() => Math.Abs(src.CurrentTime - 1) < 1e-9, 20, "Test/pv back at t=1");
        yield return null;
        Assert.AreEqual(0, qpoints("Contour1"), "Contour1 absent at t=1: empty data");
        Assert.AreEqual(0, qpoints("isolines"), "isolines absent at t=1: empty data");
        Assert.Greater(ABREngine.Instance.GetDataImpressions(Q + "Contour1").Count, 0, "still linked while absent");
        ABREngine.Instance.SetCurrentTime(0.25f);
        yield return WaitFor(() => Math.Abs(src.CurrentTime - 0.25) < 1e-9, 20, "Test/pv at t=0.25");
        Assert.Greater(qpoints("Contour1"), 0, "Contour1 back at t=0.25");
        Assert.Greater(qpoints("isolines"), 0, "isolines back at t=0.25");

        // 8. State and VisAssets through the DataManager (SPEC.md 14.3): no state
        // loaded locally and the state's colormap VisAsset removed from the media
        // folder. The VisAsset is written for every state, the ABR state is saved
        // as a DataManager state, and both arrive with the data.
        const string Uuid = "48b0572c-034d-11eb-b837-005056bae6d8";
        string vaDir = Path.Combine(root, "media/visassets", Uuid);
        ABREngine.Instance.ClearState();
        if (Directory.Exists(vaDir)) Directory.Delete(vaDir, true);
        string statestore = Path.Combine(root, "statestore");
        if (Directory.Exists(Path.Combine(statestore, ".states"))) Directory.Delete(Path.Combine(statestore, ".states"), true);
        if (Directory.Exists(Path.Combine(statestore, ".visassets"))) Directory.Delete(Path.Combine(statestore, ".visassets"), true);
        ABREngine.Instance.SetDataSource(new ABRConfig.DataManagerOptions
        {
            store = statestore,
        });
        src = ABREngine.Instance.DataSource;
        yield return WaitFor(() => src.Client.IsConnected, 20, "statestore connected");
        Assert.AreEqual(0, Linked("contour"), "no state yet");
        int stored = 0;
        src.Client.PutStored += (id, ok, why) => { Assert.IsTrue(ok, why); stored++; };
        src.Client.Put("VisAsset/" + Uuid, "{\"uuid\":\"" + Uuid + "\"}",
                       DataManager.DMBundle.PackDirectory(Path.Combine(root, "visasset-src", Uuid)));
        var doc = new JObject
        {
            ["data"] = new JArray("GDA/series/*"),
            ["abr"] = JObject.Parse(File.ReadAllText(Path.Combine(root, "state.json"))),
        };
        src.Client.SaveState("series", doc.ToString());
        yield return WaitFor(() => stored == 2 && Linked("contour") > 0 && RawPoints("contour") > 0, 20,
                             "state and VisAsset applied");
        Assert.AreEqual("series", src.State.Name, "following the saved state");
        Assert.IsTrue(File.Exists(Path.Combine(vaDir, "artifact.json")), "VisAsset unpacked into the media folder");
        Assert.IsTrue(ABREngine.Instance.VisAssets.TryGetVisAsset(new Guid(Uuid), out IVisAsset _), "VisAsset loaded");
        Assert.Greater(Linked("lines"), 0, "state from the DataManager linked to its data");

        // Moving in time does not re-apply the state: it is unchanged.
        var stateBefore = ABREngine.Instance.State;
        ABREngine.Instance.SetCurrentTime(0.5f);
        yield return WaitFor(() => Math.Abs(src.CurrentTime - 0.5) < 1e-9, 20, "seek with state");
        Assert.AreSame(stateBefore, ABREngine.Instance.State, "state not reloaded by a seek");
    }
}
