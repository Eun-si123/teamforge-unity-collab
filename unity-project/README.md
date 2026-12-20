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

Only this validation project declares Universal RP and High Definition RP. The realtime EditMode suite
uses `-teamforgeCiE2E -teamforgePrimitiveE2E` on a disposable checkout with Node and the server
and project-peer dependencies already staged. The two
`TeamForge.Validation.UrpSurfaceTests.MenuSurfaceRoundTripsInUniversalRenderer`
cases can also run with a Unity 6.3 LTS Editor from the repository root on a
fresh disposable copy, without a running Coordinator or Node.

```sh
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

## HDRP menu measurement

Run the same command on a fresh disposable checkout with the filter
`TeamForge.Validation.HdrpSurfaceTests.MeasureMenuSurfaceInHighDefinition`.
The fixture selects a real HDRenderPipelineAsset, loads its Editor resources
and records the material path, shader, material and mesh IDs, rendering layer
mask, probe settings and MeshCollider. It compares the menu, both factories
and saved scene without assuming the URP mask or enabling HDRP sharing.
A headless run covers Editor defaults, not GPU output.
