using IVLab.ABREngine;
using UnityEditor;
using UnityEngine;

// Menu: Tools > Example. Batchmode:
//   -buildTarget Android -executeMethod ABRExampleSetup.BuildQuest
//   -buildTarget iOS -executeMethod ABRExampleSetup.BuildIOS
public static class ABRExampleSetup
{
    private const string ConfigPath = "Assets/ABRConfig.asset";

    [MenuItem("Tools/Example/Create Scene")]
    public static void CreateScene() => ExampleSetup.CreateScene(() =>
    {
        // The engine fits the data to -1..1, so a scale of 0.5 makes it 1 m across.
        var abr = new GameObject("ABR");
        abr.transform.localScale = Vector3.one * 0.5f;
        abr.AddComponent<ABRExample>();
        abr.AddComponent<ABREngine>().Config = LoadOrCreateConfig();
        return abr.transform;
    });

    [MenuItem("Tools/Example/Build Quest")]
    public static void BuildQuest() => ExampleSetup.BuildQuest("ABRExample");

    [MenuItem("Tools/Example/Build iOS")]
    public static void BuildIOS() => ExampleSetup.BuildIOS("ABRExample");

    [MenuItem("Tools/Example/Build Linux")]
    public static void BuildLinux() => ExampleSetup.BuildLinux("ABRExample");

    private static ABRConfig LoadOrCreateConfig()
    {
        var config = AssetDatabase.LoadAssetAtPath<ABRConfig>(ConfigPath);
        if (config != null)
        {
            return config;
        }
        config = ScriptableObject.CreateInstance<ABRConfig>();
        config.mediaPath = "";   // persistentDataPath/media
        config.serverUrl = "";
        config.stateFile = "";
        config.loadStateOnStart = "";
        config.defaultGlyph = Resources.Load<GameObject>("DefaultSphere");
        config.defaultColor = Color.white;
        config.hiliteColor = Color.red;
        config.defaultNanColor = Color.yellow;
        config.scale = 1;
        config.dataManager = new ABRConfig.DataManagerOptions { discovery = true, fitToBounds = true };
        config.picking = false;
        AssetDatabase.CreateAsset(config, ConfigPath);
        return config;
    }
}
