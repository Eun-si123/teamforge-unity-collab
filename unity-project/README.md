# TeamForge 0.5.1 validation project

This minimal project pins Unity `6000.3.21f1` and loads
`unity-package/com.eunsung.teamforge` through the relative `file:` reference
in `Packages/manifest.json`.

Realtime Protocol, Project Transfer Protocol, and Manifest Schema remain 1.
Run the EditMode suite with:

```powershell
& '<candidate>\scripts\teamforge.ps1' unity-test
```

or use **Window > General > Test Runner** and
`EunSung.TeamForge.Editor.Tests`.

This project is a test fixture, not the normal Guest bootstrap destination.
The exact 0.5.1 Unity Compile/EditMode result and the two-PC Windows field result
must be reported separately. Do not infer either from Node/static validation.

## URP stock surface verification

The project does not list Universal RP and High Definition RP, because they more than double the time of
every other test. `node scripts/add-render-pipelines.mjs` adds both, ProBuilder, Timeline, Visual Scripting and the importers of Aseprite, `.psb` and `.glb` files, and the tests in `Assets/SurfacePipelines`
exist only then. In CI, Unity 6000.3.28f1 runs with them. The realtime EditMode suite
uses `-teamforgeCiE2E -teamforgePrimitiveE2E` on a disposable checkout with Node and the server
and project-peer dependencies already staged. The two
`TeamForge.Validation.UrpSurfaceTests.MenuSurfaceRoundTripsInUniversalRenderer`
cases can also run with a Unity 6.3 LTS Editor from the repository root on a
fresh disposable copy, without a running Coordinator.

```sh
node scripts/add-render-pipelines.mjs
"$UNITY_EDITOR" -batchmode -nographics -projectPath "$PWD/unity-project" \
  -runTests -testPlatform EditMode -teamforgeCiE2E -teamforgePrimitiveE2E \
  -testFilter TeamForge.Validation.UrpSurfaceTests.MenuSurfaceRoundTripsInUniversalRenderer \
  -testResults "$PWD/urp-results.xml" -logFile "$PWD/urp-editor.log"
```

Check both named cases for Passed and the Editor log for the resolved URP
version, Lit asset path, mask, engine mesh IDs and one matching MeshCollider
after reload. The separate `MenuSurfacesReachPeerAndMaterializeFromSnapshot`
case needs the realtime suite environment. It uses an independent Node
participant, a late join, the returning observer and the same Editor
rejoining an untouched Scene. Unity can generate global pipeline resources
during the run. Use a disposable checkout.

## HDRP stock surface verification

Run the same command on a fresh disposable checkout with the filter
`TeamForge.Validation.HdrpSurfaceTests.MenuSurfaceRoundTripsInHighDefinition`.
The fixture selects a real HDRenderPipelineAsset, loads its Editor resources
and verifies the package DefaultHDMaterial, HDRP/Lit shader, mesh IDs,
rendering layer mask 1 and matching MeshCollider through scene reload.
The HDRP fixture also runs the same live and reconnect test in the realtime
suite. These tests check asset and renderer state without comparing pixels.
