using DataManager;
using IVLab.ABREngine;
using UnityEngine;

// All an ABR app needs: an ABREngine, told which DataManager to use.
// With a store in the app's folder it serves that itself; otherwise, with no
// address, it finds a DataManager by discovery. Runs before the engine starts.
[DefaultExecutionOrder(-1000)]
public class ABRExample : MonoBehaviour
{
    private void Awake()
    {
        var engine = GetComponent<ABREngine>();
        // A copy, so running doesn't change the asset in the project.
        engine.Config = Instantiate(engine.Config);
        // An address from the address file or typed in the app; else the
        // config's own setting, else discovery.
        if (ExampleView.SavedHost.Length > 0)
        {
            engine.Config.dataManager.host = ExampleView.SavedHost;
            engine.Config.dataManager.port = ExampleView.SavedPort;
        }
        // A store in the app's folder is served in-process, with no DataManager.
        engine.Config.dataManager.store = ExampleView.LocalStore ?? "";
        // A store and an address: the store caches that DataManager.
        engine.Config.dataManager.cache = engine.Config.dataManager.store.Length > 0 && ExampleView.SavedHost.Length > 0;
        // Picking: right-click a glyph, ribbon or surface. The DataManager
        // package's DMPicker finds ABR's pick source on the engine, and the
        // shared ReportValues handler (com.tacc.dmexample) highlights what was
        // picked and reports every array's value there, read from the
        // DataManager, as in the PVLink example (SPEC.md 17). Off on Quest,
        // where there's no mouse; colliders also take most of an update for
        // large data.
        engine.Config.picking = Application.platform != RuntimePlatform.Android;
        ReportValues picks = null;
        if (engine.Config.picking)
        {
            picks = gameObject.AddComponent<ReportValues>();
            gameObject.AddComponent<DMPicker>().Handlers.Add(gameObject);
        }

        var view = FindAnyObjectByType<ExampleView>();
        view.AddressEntered += (host, port) => engine.SetDataSource(new ABRConfig.DataManagerOptions
        {
            host = host,
            port = port,
            discovery = host.Length == 0,
            fitToBounds = true,
            followLive = true,
        });

        view.Note = () => engine.DataSource?.Client?.UpstreamStatus is DMUpstreamStatus s && !s.IsOnline
            ? ExampleView.OfflineNote(s.Offline) : picks?.Last ?? "";

        // States: the thumbstick's up and down on Quest, < and > elsewhere.
        view.StateNames = () => engine.DataSource?.StateNames ?? new string[0];
        view.StateName = () => engine.DataSource?.State?.Name ?? "";
        view.SwitchState = s => engine.DataSource?.SetState(s);
        view.ListStates = () => engine.DataSource?.ListStates();

        // The time bar: Play sweeps every app following the state through its timesteps.
        // The data source is read each time, since a new address replaces it.
        view.Timesteps = () => engine.DataSource?.Timesteps;
        view.CurrentTime = () => engine.DataSource?.CurrentTime ?? double.NaN;
        view.Playing = () => engine.DataSource?.Client?.Time.Sweeping ?? false;
        view.MoveTo = t => engine.DataSource?.Client?.MoveTo(t);
        view.SetPlaying = play =>
        {
            if (play) engine.DataSource?.Play();
            else engine.DataSource?.Pause();
        };
    }
}
