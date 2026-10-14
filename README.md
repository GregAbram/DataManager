# ABREngine Unity Package

Scripts, Shaders, and other assets to work with the Artifact-Based Rendering Engine.

## Installation

Please refer to <./README_INSTALL.md>.

## Data: the DataManager

ABR gets its data from a DataManager (the `DataManager` repository; see its
SPEC.md), which ParaView writes into with the DMLink plugin. The project must
also include the `com.tacc.datamanager` package, e.g. in `Packages/manifest.json`:

    "com.tacc.datamanager": "file:/path/to/DataManager/unity/com.tacc.datamanager"

Configure the source in ABRConfig (`dataManager`) or in `abr.json`:

    "dataManager": { "host": "10.0.0.49", "port": 9010, "project": "GDA/series" }
    "dataManager": { "discovery": true }
    "dataManager": { "store": "media/datasets", "project": "GDA/series" }

The last form plays a store in-process with no network; an existing ABR media
`datasets` directory works as a store. Data paths are the project plus the
item key (`GDA/series` + `KeyData/contour` = `GDA/series/KeyData/contour`), as
in ABR states. `SetCurrentTime`/`SetScaleTime` seek the DataManager.

## Documentation

[Documentation for the UnityPackage is available](https://ivlab.github.io/ABREngine-UnityPackage).
