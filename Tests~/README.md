# DataManager integration test

PlayMode test for ABR's DataManager data source. Copy `ABRDMTests.cs` and
`ABRDMTests.asmdef` into a project's `Assets/Tests/` (the project needs this
package, `com.tacc.datamanager` and `com.unity.test-framework`), then:

    ABR_ROOT=<root> DM_TEST_NODATA_ROOT=<root-nodata> \
      Unity -batchmode -projectPath <proj> -runTests -testPlatform PlayMode -testResults results.xml

- `<root>`: `media/` (ABR media with `datasets/GDA/series`, e.g. the ABRExample
  media), `state.json` (ABRExample.json), `pvstore/Test/pv` (the DataManager's
  DMLink test project) and `pvstate.json` (state.json with paths mapped to Test/pv).
- `<root-nodata>`: `abr.json` with `mediaDirectory` pointing at `<root>/media`
  and no `dataManager` section.
