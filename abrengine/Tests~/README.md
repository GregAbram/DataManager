# DataManager integration test

PlayMode test for ABR's DataManager data source. Copy `ABRDMTests.cs` and
`ABRDMTests.asmdef` into a project's `Assets/Tests/` (the project needs this
package, `com.tacc.datamanager` and `com.unity.test-framework`), then:

    ABR_ROOT=<root> DM_TEST_NODATA_ROOT=<root-nodata> \
      Unity -batchmode -projectPath <proj> -runTests -testPlatform PlayMode -testResults results.xml

- `<root>`: `media/` (ABR media with `datasets/GDA/series`, e.g. the ABRExample
  media), `state.json` (ABRExample.json), `pvstore/Test/pv` (the DataManager's
  DMLink test project) and `pvstate.json` (state.json with paths mapped to Test/pv).
- `<root>/statestore/GDA/series`: a second copy of the series data, and
  `<root>/visasset-src/48b0572c-034d-11eb-b837-005056bae6d8/` (the state's
  colormap VisAsset), for the state and VisAsset step. The test saves a
  DataManager state there, in `statestore/.states`, and removes it on the next run.
- `<root-nodata>`: `abr.json` with `mediaDirectory` pointing at `<root>/media`
  and no `dataManager` section.
