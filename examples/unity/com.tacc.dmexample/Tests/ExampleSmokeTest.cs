using System;
using System.Collections;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

// Opens the example against a running DataManager and waits for data to appear.
// Set DM_TEST_ADDRESS to name the DataManager (empty: discovery), and
// DM_TEST_SCREENSHOT to save what the camera sees to a PNG.
public class ExampleSmokeTest
{
    private const float TimeoutSeconds = 60f;

    [UnityTest]
    public IEnumerator DataAppears()
    {
        // This checks for data; ABR logs an error on first run, then makes its schema backup.
        LogAssert.ignoreFailingMessages = true;
        PlayerPrefs.SetString("dm_address", Environment.GetEnvironmentVariable("DM_TEST_ADDRESS") ?? "");
        SceneManager.LoadScene(0);
        yield return null;

        var waited = 0f;
        while (CountDataMeshes() == 0 && waited < TimeoutSeconds)
        {
            waited += Time.unscaledDeltaTime;
            yield return null;
        }
        Assert.Greater(CountDataMeshes(), 0, $"No data appeared in {TimeoutSeconds} s");

        // Let materials and colormaps arrive.
        for (var end = Time.realtimeSinceStartup + 5f; Time.realtimeSinceStartup < end;)
        {
            yield return null;
        }
        Screenshot(Environment.GetEnvironmentVariable("DM_TEST_SCREENSHOT"));
    }

    private static int CountDataMeshes()
    {
        var content = UnityEngine.Object.FindAnyObjectByType<ExampleView>().Content;
        return content.GetComponentsInChildren<MeshRenderer>()
            .Where(r => r.enabled && r.transform != content)
            .Select(r => r.GetComponent<MeshFilter>())
            .Count(f => f != null && f.sharedMesh != null && f.sharedMesh.vertexCount > 0);
    }

    private static void Screenshot(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }
        var camera = Camera.main;
        var target = new RenderTexture(1024, 768, 24);
        camera.targetTexture = target;
        camera.Render();
        camera.targetTexture = null;
        RenderTexture.active = target;
        var image = new Texture2D(1024, 768, TextureFormat.RGB24, false);
        image.ReadPixels(new Rect(0, 0, 1024, 768), 0, 0);
        RenderTexture.active = null;
        File.WriteAllBytes(path, image.EncodeToPNG());
    }
}
