using ParaViewLink;
using UnityEditor;
using UnityEngine;

// Menu: Tools > Example. Batchmode:
//   -buildTarget Android -executeMethod PVLinkExampleSetup.BuildQuest
//   -buildTarget iOS -executeMethod PVLinkExampleSetup.BuildIOS
public static class PVLinkExampleSetup
{
    private const string ScalarMaterial = "Packages/com.paraviewlink.unity/Materials/M_ScalarField.mat";

    [MenuItem("Tools/Example/Create Scene")]
    public static void CreateScene() => ExampleSetup.CreateScene(() =>
    {
        // The data is fitted into this 1 m cube, which is hidden when running.
        var container = GameObject.CreatePrimitive(PrimitiveType.Cube);
        container.name = "SimContainer";
        Object.DestroyImmediate(container.GetComponent<Collider>());
        container.AddComponent<SimContainerObject>();
        var receiver = container.AddComponent<MeshReceiver>();
        receiver.BaseScalarMaterial = AssetDatabase.LoadAssetAtPath<Material>(ScalarMaterial);
        receiver.PlayOnStart = true;
        container.AddComponent<PVLinkExample>();
        return container.transform;
    });

    [MenuItem("Tools/Example/Build Quest")]
    public static void BuildQuest() => ExampleSetup.BuildQuest("PVLinkExample");

    [MenuItem("Tools/Example/Build iOS")]
    public static void BuildIOS() => ExampleSetup.BuildIOS("PVLinkExample");

    [MenuItem("Tools/Example/Build Linux")]
    public static void BuildLinux() => ExampleSetup.BuildLinux("PVLinkExample");
}
