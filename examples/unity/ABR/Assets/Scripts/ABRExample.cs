using IVLab.ABREngine;
using UnityEngine;

// All an ABR app needs: an ABREngine, told which DataManager to use.
// With no address it finds one by discovery. Runs before the engine starts.
[DefaultExecutionOrder(-1000)]
public class ABRExample : MonoBehaviour
{
    private void Awake()
    {
        var engine = GetComponent<ABREngine>();
        // A copy, so running doesn't change the asset in the project.
        engine.Config = Instantiate(engine.Config);
        engine.Config.dataManager.host = ExampleView.SavedHost;
        engine.Config.dataManager.port = ExampleView.SavedPort;

        var view = FindAnyObjectByType<ExampleView>();
        view.AddressEntered += (host, port) => engine.SetDataSource(new ABRConfig.DataManagerOptions
        {
            host = host,
            port = port,
            discovery = host.Length == 0,
            fitToBounds = true,
            followLive = true,
        });
    }
}
