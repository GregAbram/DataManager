using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Callbacks;
using UnityEditor.SceneManagement;
using UnityEditor.XR.Management;
using UnityEditor.XR.Management.Metadata;
using UnityEditor.XR.OpenXR.Features;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.XR.Management;
using UnityEngine.XR.OpenXR;
#if UNITY_IOS
using UnityEditor.iOS.Xcode;
#endif

// The scene and build settings shared by the examples. Each project calls these
// with its own name and content; see its Assets/Editor folder.
public static class ExampleSetup
{
    private const string ScenePath = "Assets/Scenes/Example.unity";
    private const string AppleTeamId = "MQSWMVW9A8";

    // A camera, a light, the view, and whatever the project adds. Replaces the scene.
    public static void CreateScene(Func<Transform> addContent)
    {
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        var camera = new GameObject("Main Camera") { tag = "MainCamera" }.AddComponent<Camera>();
        camera.transform.position = new Vector3(0f, 0f, -2f);
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = new Color(0.1f, 0.1f, 0.12f);
        camera.nearClipPlane = 0.05f;
        camera.gameObject.AddComponent<UnityEngine.Rendering.Universal.UniversalAdditionalCameraData>();

        var light = new GameObject("Light").AddComponent<Light>();
        light.type = LightType.Directional;
        light.transform.rotation = Quaternion.Euler(50f, -30f, 0f);

        var view = new GameObject("Example View").AddComponent<ExampleView>();
        view.Content = addContent();

        Directory.CreateDirectory(Path.GetDirectoryName(ScenePath));
        EditorSceneManager.SaveScene(scene, ScenePath);
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
    }

    public static void BuildQuest(string name)
    {
        PlayerSettings.productName = name;
        var android = NamedBuildTarget.Android;
        PlayerSettings.SetApplicationIdentifier(android, BundleId(name));
        PlayerSettings.SetScriptingBackend(android, ScriptingImplementation.IL2CPP);
        PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
        PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel32;
        PlayerSettings.Android.forceInternetPermission = true;
        PlayerSettings.colorSpace = ColorSpace.Linear;
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, new[] { GraphicsDeviceType.Vulkan });
        ConfigureOpenXR();
        Build(BuildTarget.Android, $"Builds/Quest/{name}.apk");
    }

    public static void BuildIOS(string name)
    {
        PlayerSettings.productName = name;
        var ios = NamedBuildTarget.iOS;
        PlayerSettings.SetApplicationIdentifier(ios, BundleId(name));
        PlayerSettings.SetScriptingBackend(ios, ScriptingImplementation.IL2CPP);
        PlayerSettings.iOS.appleEnableAutomaticSigning = true;
        PlayerSettings.iOS.appleDeveloperTeamID = AppleTeamId;
        PlayerSettings.iOS.targetOSVersionString = "13.0";
        PlayerSettings.colorSpace = ColorSpace.Linear;
        Build(BuildTarget.iOS, "Builds/iOS");
    }

    // A desktop Linux player (x86_64, Mono), for a Linux workstation or each
    // node of a display wall. Graphics APIs stay Unity's defaults for Linux.
    public static void BuildLinux(string name)
    {
        PlayerSettings.productName = name;
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, ScriptingImplementation.Mono2x);
        PlayerSettings.runInBackground = true;   // a wall's tiles are never focused
        PlayerSettings.colorSpace = ColorSpace.Linear;
        Build(BuildTarget.StandaloneLinux64, $"Builds/Linux/{name}.x86_64");
    }

    private static string BundleId(string name) => $"edu.utexas.tacc.{name.ToLowerInvariant()}";

    private static void Build(BuildTarget target, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        // A stack trace with every plain log message is slow on a device and
        // buries the messages; warnings and errors keep theirs.
        PlayerSettings.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { ScenePath },
            locationPathName = path,
            target = target,
        });
        if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded)
        {
            throw new Exception($"Build failed: {report.summary.result}, {report.summary.totalErrors} errors");
        }
    }

    // OpenXR with Unity's own Meta Quest support; no Meta SDK is needed for a headset view.
    private static void ConfigureOpenXR()
    {
        const BuildTargetGroup group = BuildTargetGroup.Android;
        const string settingsPath = "Assets/XR/XRGeneralSettingsPerBuildTarget.asset";

        var perTarget = AssetDatabase.LoadAssetAtPath<XRGeneralSettingsPerBuildTarget>(settingsPath);
        if (perTarget == null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
            perTarget = ScriptableObject.CreateInstance<XRGeneralSettingsPerBuildTarget>();
            AssetDatabase.CreateAsset(perTarget, settingsPath);
            EditorBuildSettings.AddConfigObject(XRGeneralSettings.k_SettingsKey, perTarget, true);
        }
        if (!perTarget.HasManagerSettingsForBuildTarget(group))
        {
            perTarget.CreateDefaultManagerSettingsForBuildTarget(group);
        }
        perTarget.SettingsForBuildTarget(group).InitManagerOnStart = true;
        var manager = perTarget.ManagerSettingsForBuildTarget(group);
        if (!XRPackageMetadataStore.IsLoaderAssigned("UnityEngine.XR.OpenXR.OpenXRLoader", group))
        {
            XRPackageMetadataStore.AssignLoader(manager, "UnityEngine.XR.OpenXR.OpenXRLoader", group);
        }

        FeatureHelpers.RefreshFeatures(group);
        var features = OpenXRSettings.GetSettingsForBuildTargetGroup(group).GetFeatures();
        var quest = features.FirstOrDefault(f => f.GetType().Name == "MetaQuestFeature");
        if (quest == null)
        {
            throw new Exception("OpenXR's Meta Quest feature was not found");
        }
        quest.enabled = true;
        // The controllers: Quest 2 (Touch), Quest 3 (Touch Plus) and Touch Pro.
        string[] controllers = { "OculusTouchControllerProfile", "MetaQuestTouchPlusControllerProfile", "MetaQuestTouchProControllerProfile" };
        foreach (var feature in features.Where(f => controllers.Contains(f.GetType().Name)))
        {
            feature.enabled = true;
        }
        EditorUtility.SetDirty(perTarget);
        AssetDatabase.SaveAssets();
    }

#if UNITY_IOS
    // iOS asks before an app may reach machines on the local network.
    [PostProcessBuild]
    private static void AddLocalNetworkDescription(BuildTarget target, string path)
    {
        var plistPath = Path.Combine(path, "Info.plist");
        var plist = new PlistDocument();
        plist.ReadFromFile(plistPath);
        plist.root.SetString("NSLocalNetworkUsageDescription", "Connects to a DataManager on your network.");
        plist.WriteToFile(plistPath);
    }
#endif
}

// Quest: the examples share a store in /sdcard/DataManager, and reading files
// there needs All files access. Declared here; granted with adb (see the README).
public class ExampleAllFilesAccess : UnityEditor.Android.IPostGenerateGradleAndroidProject
{
    private const string Permission = "android.permission.MANAGE_EXTERNAL_STORAGE";

    public int callbackOrder => 0;

    public void OnPostGenerateGradleAndroidProject(string path)
    {
        var manifest = Path.Combine(path, "src", "main", "AndroidManifest.xml");
        var text = File.ReadAllText(manifest);
        if (text.Contains(Permission))
        {
            return;
        }
        var at = text.IndexOf("<application", StringComparison.Ordinal);
        text = text.Insert(at, $"<uses-permission android:name=\"{Permission}\" />\n  ");
        File.WriteAllText(manifest, text);
    }
}
