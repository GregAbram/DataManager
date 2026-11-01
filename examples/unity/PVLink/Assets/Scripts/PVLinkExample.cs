using ParaViewLink;
using UnityEngine;

// All a PVLink app needs: a MeshReceiver, told which DataManager to use.
// With no address it finds one by discovery.
[DefaultExecutionOrder(-1000)]
[RequireComponent(typeof(MeshReceiver))]
public class PVLinkExample : MonoBehaviour
{
    private void Awake()
    {
        var receiver = GetComponent<MeshReceiver>();
        receiver.DataManagerHost = ExampleView.SavedHost;
        receiver.DataManagerPort = ExampleView.SavedPort;

        var view = FindAnyObjectByType<ExampleView>();
        view.Status = () => receiver.IsConnected ? "Connected" : "Looking for a DataManager";
        view.AddressEntered += receiver.ConnectToDataManager;
    }
}
