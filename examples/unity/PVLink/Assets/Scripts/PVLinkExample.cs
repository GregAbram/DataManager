using ParaViewLink;
using UnityEngine;

// All a PVLink app needs: a MeshReceiver, told which DataManager to use.
// With a store in the app's folder it serves that itself; otherwise, with no
// address, it finds a DataManager by discovery.
[DefaultExecutionOrder(-1000)]
[RequireComponent(typeof(MeshReceiver))]
public class PVLinkExample : MonoBehaviour
{
    private void Awake()
    {
        var receiver = GetComponent<MeshReceiver>();
        receiver.DataManagerHost = ExampleView.SavedHost;
        receiver.DataManagerPort = ExampleView.SavedPort;
        var store = ExampleView.LocalStore;
        receiver.LocalStorePath = store ?? "";

        var view = FindAnyObjectByType<ExampleView>();
        view.Status = () => store != null ? "Local store " + store
            : receiver.IsConnected ? "Connected" : "Looking for a DataManager";
        view.AddressEntered += receiver.ConnectToDataManager;

        // The time bar: Play sweeps every app following the state through its timesteps.
        view.Timesteps = () => receiver.Timesteps;
        view.CurrentTime = () => receiver.CurrentTime;
        view.Playing = () => receiver.Time.Sweeping;
        view.MoveTo = receiver.MoveTo;
        view.SetPlaying = play =>
        {
            if (play) receiver.Play();
            else receiver.Pause();
        };
    }
}
