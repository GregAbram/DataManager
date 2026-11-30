using DataManager;
using ParaViewLink;
using UnityEngine;
using UnityEngine.InputSystem;

// All a PVLink app needs: a MeshReceiver, told which DataManager to use.
// With a store in the app's folder it serves that itself; otherwise, with no
// address, it finds a DataManager by discovery.
// In the Editor and on desktop, right-click a mesh to highlight it (or stop)
// and see which item it shows, with its colour-by value at that point
// (picking; off on Quest, where nothing picks).
[DefaultExecutionOrder(-1000)]
[RequireComponent(typeof(MeshReceiver))]
public class PVLinkExample : MonoBehaviour
{
    private MeshReceiver receiver;
    private string picked = "";

    private void Awake()
    {
        receiver = GetComponent<MeshReceiver>();
        // An address from the address file or typed in the app; else the
        // receiver's own (Inspector) setting, else discovery.
        if (ExampleView.SavedHost.Length > 0)
        {
            receiver.DataManagerHost = ExampleView.SavedHost;
            receiver.DataManagerPort = ExampleView.SavedPort;
        }
        var store = ExampleView.LocalStore;
        receiver.LocalStorePath = store ?? "";
        // A store and an address: the store caches that DataManager.
        receiver.CacheFromDataManager = store != null && ExampleView.SavedHost.Length > 0;
        receiver.Picking = Application.platform != RuntimePlatform.Android;

        var view = FindAnyObjectByType<ExampleView>();
        view.Status = () => (store != null ? (receiver.CacheFromDataManager ? "Caching in " : "Local store ") + store
            : receiver.IsConnected ? "Connected" : "Looking for a DataManager") + picked;
        view.Note = () => receiver.Client?.UpstreamStatus is DMUpstreamStatus s && !s.IsOnline
            ? ExampleView.OfflineNote(s.Offline) : "";
        view.AddressEntered += receiver.ConnectToDataManager;

        // States: the thumbstick's up and down on Quest, < and > elsewhere.
        view.StateNames = () => receiver.StateNames;
        view.StateName = () => receiver.CurrentState?.Name ?? "";
        view.SwitchState = receiver.SetState;
        view.ListStates = receiver.ListStates;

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

    private void Update()
    {
        var mouse = Mouse.current;
        if (!receiver.Picking || mouse == null || !mouse.rightButton.wasPressedThisFrame || Camera.main == null)
        {
            return;
        }
        var ray = Camera.main.ScreenPointToRay(mouse.position.ReadValue());
        if (Physics.Raycast(ray, out var hit) && receiver.TryPick(hit, out var pick))
        {
            bool on = receiver.ToggleHighlight(pick.Item);
            picked = "; picked " + pick.Item.Substring(pick.Item.LastIndexOf('/') + 1) +
                     (pick.HasValue ? $", {pick.ColorBy} = {pick.Value:G4}" : "") +
                     (on ? "" : " (highlight off)");
            Debug.Log($"[PVLinkExample] picked {pick.Item} at {pick.Point}" +
                      (pick.HasValue ? $": {pick.ColorBy} = {pick.Value}" : "") + (on ? ", highlighted" : ", highlight off"));
        }
        else
        {
            picked = "; picked nothing";
            Debug.Log($"[PVLinkExample] picked nothing ({FindObjectsByType<MeshCollider>(FindObjectsSortMode.None).Length} colliders)");
        }
    }
}
