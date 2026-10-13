# Package tests

Editor scripts run in batch mode against a scratch project whose
`Packages/manifest.json` references this package (`file:` path).
Copy them into the project's `Assets/Editor/`.

- `DMSmokeTest.cs`: plays a project in-process and over the network,
  checking every batch (decoding, held state vs. manifest, Unity meshes).

      DM_TEST_STORE=<store> DM_TEST_PROJECT=<project> DM_TEST_PORT=<dm port or 0> \
        Unity -batchmode -nographics -projectPath <proj> -executeMethod DMSmokeTest.Run -logFile log.txt

  then `grep '\[DMTEST\]' log.txt`.
- `DMPluginSetup.cs`: sets the native libraries' platform import settings
  (run once after replacing a library).
