using UnityEditor;
using UnityEngine;
public static class DMPluginSetup
{
    const string Root = "Packages/com.tacc.datamanager/Plugins/";
    static PluginImporter Get(string p) { AssetDatabase.ImportAsset(Root + p, ImportAssetOptions.ForceUpdate); return (PluginImporter)AssetImporter.GetAtPath(Root + p); }
    public static void Run()
    {
        var mac = Get("macOS/libdmcore.dylib");
        mac.SetCompatibleWithAnyPlatform(false);
        mac.SetCompatibleWithEditor(true); mac.SetEditorData("OS", "OSX"); mac.SetEditorData("CPU", "AnyCPU");
        mac.SetCompatibleWithPlatform(BuildTarget.StandaloneOSX, true); mac.SetPlatformData(BuildTarget.StandaloneOSX, "CPU", "AnyCPU");
        mac.SaveAndReimport();
        var win = Get("Windows/x86_64/dmcore.dll");
        win.SetCompatibleWithAnyPlatform(false);
        win.SetCompatibleWithEditor(true); win.SetEditorData("OS", "Windows"); win.SetEditorData("CPU", "x86_64");
        win.SetCompatibleWithPlatform(BuildTarget.StandaloneWindows64, true);
        win.SaveAndReimport();
        var and = Get("Android/arm64-v8a/libdmcore.so");
        and.SetCompatibleWithAnyPlatform(false);
        and.SetCompatibleWithPlatform(BuildTarget.Android, true); and.SetPlatformData(BuildTarget.Android, "CPU", "ARM64");
        and.SaveAndReimport();
        Debug.Log("[DMSETUP] done");
        EditorApplication.Exit(0);
    }
}
