using System;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeSceneLightRecoveryTests
    {
        private enum RecoveryEdit { Intensity, IntensityWithCamera, Range, OrthographicSize, OrthographicNearClip, OrthographicFarClip, CameraAndSiblingLight, PerspectiveFieldOfView, PerspectiveFovAndNear, PerspectiveFovAndFar }

        [Test]
        public void SignedDraftReopensDisabledPointLightWithPeerIntensityWithoutChangingItsTwin()
        {
            CheckOrdinaryRecovery(RecoveryEdit.Intensity);
        }

        [Test]
        public void SignedDraftRescuesLightInSceneWithUnchangedNativeCamera()
        {
            CheckOrdinaryRecovery(RecoveryEdit.IntensityWithCamera);
        }

        [Test]
        public void SignedDraftReopensDisabledPointLightWithPeerRangeWithoutChangingItsTwin()
        {
            CheckOrdinaryRecovery(RecoveryEdit.Range);
        }

        [Test]
        public void SignedDraftReopensDisabledOrthographicCameraWithPeerSizeWithoutChangingItsTwin()
        {
            CheckOrdinaryRecovery(RecoveryEdit.OrthographicSize);
        }

        [Test]
        public void SignedDraftReopensDisabledOrthographicCameraWithPeerNearClipWithoutChangingItsTwin()
        {
            CheckOrdinaryRecovery(RecoveryEdit.OrthographicNearClip);
        }

        [Test]
        public void SignedDraftReopensDisabledOrthographicCameraWithPeerFarClipWithoutChangingItsTwin()
        {
            CheckOrdinaryRecovery(RecoveryEdit.OrthographicFarClip);
        }

        [Test]
        public void SignedDraftReopensDisabledPerspectiveCameraAndPeerLightOnSameObjectWithoutChangingItsTwin()
        {
            CheckOrdinaryRecovery(RecoveryEdit.CameraAndSiblingLight);
        }


        [Test]
        public void SignedDraftReopensDisabledPerspectiveCameraWithPeerFieldOfViewWithoutChangingItsTwin()
        {
            CheckOrdinaryRecovery(RecoveryEdit.PerspectiveFieldOfView);
        }

        [Test]
        public void SignedDraftReopensPerspectiveFieldOfViewAndNearClipWithoutChangingItsTwin()
        {
            CheckOrdinaryRecovery(RecoveryEdit.PerspectiveFovAndNear);
        }

        [Test]
        public void SignedDraftReopensPerspectiveFieldOfViewAndFarClipWithoutChangingItsTwin()
        {
            CheckOrdinaryRecovery(RecoveryEdit.PerspectiveFovAndFar);
        }

        [Test]
        public void NativePerspectiveCameraDonorsPreserveExactIdentityAndChangeOnlyTheirOwnField()
        {
            var name = "__TeamForgePerspectiveDonors_" + Guid.NewGuid().ToString("N");
            var dir = Path.Combine("Library", name);
            var folder = "Assets/" + name;
            var scenePath = folder + "/Scene.unity";
            var previousSerialization = EditorSettings.serializationMode;
            try
            {
                EditorSettings.serializationMode = SerializationMode.ForceText;
                Directory.CreateDirectory(dir);
                Assert.That(AssetDatabase.CreateFolder("Assets", name), Is.Not.Empty);
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Camera MakeCamera(float fov)
                {
                    var camera = new GameObject("Same Camera").AddComponent<Camera>();
                    camera.orthographic = false;
                    camera.usePhysicalProperties = false;
                    camera.fieldOfView = fov;
                    camera.nearClipPlane = 0.3f;
                    camera.farClipPlane = 300f;
                    return camera;
                }
                var target = MakeCamera(60f);
                var twin = MakeCamera(35f);
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                var targetId = GlobalObjectId.GetGlobalObjectIdSlow(target);
                var twinId = GlobalObjectId.GetGlobalObjectIdSlow(twin);
                var targetOwnerId = GlobalObjectId.GetGlobalObjectIdSlow(target.gameObject);
                var twinOwnerId = GlobalObjectId.GetGlobalObjectIdSlow(twin.gameObject);
                Assert.That(targetId, Is.Not.EqualTo(twinId));
                Assert.That(targetOwnerId, Is.Not.EqualTo(twinOwnerId));
                var guid = AssetDatabase.AssetPathToGUID(scenePath);
                var meta = File.ReadAllBytes(scenePath + ".meta");
                Assert.That(targetId.assetGUID.ToString(), Is.EqualTo(guid));
                long localId = unchecked((long)targetId.targetObjectId);
                File.Copy(scenePath, Path.Combine(dir, "Base.unity"));

                Camera Resolve(GlobalObjectId componentId, GlobalObjectId ownerId, bool physical = false)
                {
                    var camera = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(componentId) as Camera;
                    Assert.That(camera, Is.Not.Null);
                    Assert.That(GlobalObjectId.GetGlobalObjectIdSlow(camera), Is.EqualTo(componentId));
                    Assert.That(GlobalObjectId.GetGlobalObjectIdSlow(camera.gameObject), Is.EqualTo(ownerId));
                    Assert.That(camera.gameObject.activeSelf, Is.True);
                    Assert.That(camera.orthographic, Is.False);
                    Assert.That(camera.usePhysicalProperties, Is.EqualTo(physical));
                    return camera;
                }
                void Reopen(string donor)
                {
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    File.Copy(Path.Combine(dir, donor), scenePath, true);
                    AssetDatabase.ImportAsset(scenePath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                    scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                    Assert.That(AssetDatabase.AssetPathToGUID(scenePath), Is.EqualTo(guid));
                    CollectionAssert.AreEqual(meta, File.ReadAllBytes(scenePath + ".meta"));
                }
                void Verify(float fov, bool enabled, float nearClip = 0.3f, float farClip = 300f)
                {
                    var actual = Resolve(targetId, targetOwnerId);
                    var other = Resolve(twinId, twinOwnerId);
                    Assert.That(actual, Is.Not.EqualTo(other));
                    Assert.That(actual.gameObject.name, Is.EqualTo(other.gameObject.name));
                    Assert.That(actual.fieldOfView, Is.EqualTo(fov));
                    Assert.That(actual.enabled, Is.EqualTo(enabled));
                    Assert.That(actual.nearClipPlane, Is.EqualTo(nearClip));
                    Assert.That(actual.farClipPlane, Is.EqualTo(farClip));
                    Assert.That(other.nearClipPlane, Is.EqualTo(0.3f));
                    Assert.That(other.farClipPlane, Is.EqualTo(300f));
                    Assert.That(other.fieldOfView, Is.EqualTo(35f));
                    Assert.That(other.enabled, Is.True);
                }
                void Author(string donor, string property, float fov, bool enabled, float nearClip = 0.3f, float farClip = 300f)
                {
                    Reopen("Base.unity");
                    Verify(60f, true);
                    using (var obj = new SerializedObject(Resolve(targetId, targetOwnerId)))
                    {
                        var value = obj.FindProperty(property);
                        Assert.That(value, Is.Not.Null, property);
                        if (property == "m_Enabled") value.boolValue = enabled;
                        else if (property == "near clip plane") value.floatValue = nearClip;
                        else if (property == "far clip plane") value.floatValue = farClip;
                        else if (property == "field of view") value.floatValue = fov;
                        else Assert.Fail("Unexpected donor field: " + property);
                        Assert.That(obj.ApplyModifiedProperties(), Is.True);
                    }
                    Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                    File.Copy(scenePath, Path.Combine(dir, donor));
                    Reopen(donor);
                    Verify(fov, enabled, nearClip, farClip);
                }
                Author("Guest.unity", "field of view", 72f, true);
                Author("Host.unity", "m_Enabled", 60f, false);
                Author("DivergentHost.unity", "field of view", 48f, true);
                Author("NearClip.unity", "near clip plane", 60f, true, 1.25f);
                Author("DivergentNearClip.unity", "near clip plane", 60f, true, 2.5f);
                Author("FarClip.unity", "far clip plane", 60f, true, farClip: 128.5f);
                Author("DivergentFarClip.unity", "far clip plane", 60f, true, farClip: 250f);

                string[] CameraLines(string donor)
                {
                    var lines = File.ReadAllLines(Path.Combine(dir, donor));
                    var start = Array.IndexOf(lines, "--- !u!20 &" + localId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    Assert.That(start, Is.GreaterThanOrEqualTo(0), donor);
                    int end = start + 1;
                    while (end < lines.Length && !lines[end].StartsWith("--- !u!", StringComparison.Ordinal)) end++;
                    var result = new string[end - start];
                    Array.Copy(lines, start, result, 0, result.Length);
                    Assert.That(result[1], Is.EqualTo("Camera:"));
                    return result;
                }
                // Compare the actual serialized projection marker to a physical
                // Camera authored from the same baseline, not an assumed enum value.
                Reopen("Base.unity");
                var physical = Resolve(targetId, targetOwnerId);
                physical.usePhysicalProperties = true;
                EditorSceneManager.MarkSceneDirty(scene);
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                File.Copy(scenePath, Path.Combine(dir, "Physical.unity"));
                Reopen("Physical.unity");
                Resolve(targetId, targetOwnerId, true);
                var untouchedTwin = Resolve(twinId, twinOwnerId);
                Assert.That(untouchedTwin.fieldOfView, Is.EqualTo(35f));
                Assert.That(untouchedTwin.enabled, Is.True);

                string ProjectionLine(string donor)
                {
                    var hits = Array.FindAll(CameraLines(donor), line =>
                        line.StartsWith("  ", StringComparison.Ordinal) &&
                        !line.StartsWith("   ", StringComparison.Ordinal) &&
                        line.IndexOf("projectionmatrixmode:", StringComparison.OrdinalIgnoreCase) >= 0);
                    Assert.That(hits.Length, Is.EqualTo(1), donor);
                    return hits[0];
                }
                var implicitMode = ProjectionLine("Base.unity");
                var physicalMode = ProjectionLine("Physical.unity");
                TestContext.WriteLine("Native projection contrast: " + implicitMode.Trim() + " -> " + physicalMode.Trim());
                Assert.That(implicitMode, Is.Not.EqualTo(physicalMode));
                foreach (var donor in new[] { "Guest.unity", "Host.unity", "DivergentHost.unity", "NearClip.unity", "DivergentNearClip.unity", "FarClip.unity", "DivergentFarClip.unity" })
                    Assert.That(ProjectionLine(donor), Is.EqualTo(implicitMode), donor);
                var baseline = CameraLines("Base.unity");
                foreach (var line in baseline)
                    if (line.IndexOf("ProjectionMatrixMode", StringComparison.OrdinalIgnoreCase) >= 0 || line.StartsWith("  field of view:", StringComparison.Ordinal) ||
                        line.StartsWith("  orthographic:", StringComparison.Ordinal))
                        TestContext.WriteLine("Perspective donor baseline: " + line.Trim());
                void OnlyChanged(string donor, string key, string expected)
                {
                    var lines = CameraLines(donor);
                    Assert.That(lines.Length, Is.EqualTo(baseline.Length));
                    int changes = 0;
                    for (int i = 0; i < lines.Length; i++)
                    {
                        if (lines[i] == baseline[i]) continue;
                        changes++;
                        TestContext.WriteLine(donor + " Camera change: " + baseline[i].Trim() + " -> " + lines[i].Trim());
                        Assert.That(baseline[i].StartsWith("  " + key + ": ", StringComparison.Ordinal), Is.True);
                        Assert.That(lines[i], Is.EqualTo("  " + key + ": " + expected));
                    }
                    Assert.That(changes, Is.EqualTo(1), donor);
                }
                OnlyChanged("Guest.unity", "field of view", "72");
                OnlyChanged("Host.unity", "m_Enabled", "0");
                OnlyChanged("DivergentHost.unity", "field of view", "48");
                OnlyChanged("NearClip.unity", "near clip plane", "1.25");
                OnlyChanged("DivergentNearClip.unity", "near clip plane", "2.5");
                OnlyChanged("FarClip.unity", "far clip plane", "128.5");
                OnlyChanged("DivergentFarClip.unity", "far clip plane", "250");
                // This is native donor evidence only, not a recovery or live synchronization claim.
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                if (AssetDatabase.IsValidFolder(folder)) AssetDatabase.DeleteAsset(folder);
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                EditorSettings.serializationMode = previousSerialization;
            }
        }

        private static void CheckOrdinaryRecovery(RecoveryEdit edit)
        {
            bool editNearClip = edit == RecoveryEdit.OrthographicNearClip;
            bool editFarClip = edit == RecoveryEdit.OrthographicFarClip;
            bool editOrthoCamera = edit == RecoveryEdit.OrthographicSize || editNearClip || editFarClip;
            bool siblingLight = edit == RecoveryEdit.CameraAndSiblingLight;
            bool fovAndNear = edit == RecoveryEdit.PerspectiveFovAndNear;
            bool fovAndFar = edit == RecoveryEdit.PerspectiveFovAndFar;
            bool fovAndClip = fovAndNear || fovAndFar;
            bool editFov = edit == RecoveryEdit.PerspectiveFieldOfView || fovAndClip;
            bool editCamera = editOrthoCamera || siblingLight || editFov;
            bool editRange = edit == RecoveryEdit.Range;
            bool withCamera = edit != RecoveryEdit.Intensity;
            if (!Application.isBatchMode || Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") < 0)
                Assert.Ignore("Requires the source checkout and its staged Node test peer.");
            var name = "__TeamForgeSceneLightRecovery_" + Guid.NewGuid().ToString("N");
            var dir = Path.Combine("Library", name);
            var folder = "Assets/" + name;
            var scenePath = folder + "/Instance.unity";
            var prefabPath = folder + "/Source.prefab";
            var previousSerialization = EditorSettings.serializationMode;
            try
            {
                EditorSettings.serializationMode = SerializationMode.ForceText;
                Directory.CreateDirectory(dir);
                Assert.That(AssetDatabase.CreateFolder("Assets", name), Is.Not.Empty);
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Light MakeLight()
                {
                    var light = new GameObject("Lamp").AddComponent<Light>();
                    light.type = LightType.Point;
                    light.intensity = 1.5f;
                    light.range = 10f;
                    return light;
                }
                var lamp = MakeLight();
                var twin = MakeLight();
                var camera = withCamera ? (editCamera ? lamp.gameObject : new GameObject("Main Camera")).AddComponent<Camera>() : null;
                var twinCamera = editCamera ? twin.gameObject.AddComponent<Camera>() : null;
                if (editOrthoCamera)
                {
                    foreach (var view in new[] { camera, twinCamera })
                    {
                        view.orthographic = true;
                        view.orthographicSize = 5f;
                        view.nearClipPlane = 0.3f;
                        view.farClipPlane = 1000f;
                    }
                }
                if (editFov)
                {
                    camera.usePhysicalProperties = twinCamera.usePhysicalProperties = false;
                    camera.orthographic = twinCamera.orthographic = false;
                    twinCamera.fieldOfView = 35f;
                    if (fovAndClip)
                    {
                        camera.nearClipPlane = 0.3f;
                        twinCamera.nearClipPlane = 0.65f;
                        camera.farClipPlane = 1000f;
                        twinCamera.farClipPlane = fovAndFar ? 750f : 1000f;
                    }
                }
                if (camera != null && !editOrthoCamera) camera.fieldOfView = 63.25f;
                var source = PrefabUtility.SaveAsPrefabAsset(lamp.gameObject, prefabPath);
                Assert.That(source, Is.Not.Null);
                // SaveAsPrefabAsset does not connect the scene object to the asset.
                Assert.That(PrefabUtility.IsPartOfPrefabInstance(lamp), Is.False);
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                var id = GlobalObjectId.GetGlobalObjectIdSlow(lamp);
                var cameraId = withCamera ? GlobalObjectId.GetGlobalObjectIdSlow(camera) : default;
                var twinId = GlobalObjectId.GetGlobalObjectIdSlow(twin);
                var twinCameraId = editCamera ? GlobalObjectId.GetGlobalObjectIdSlow(twinCamera) : default;
                Assert.That(id.targetObjectId, Is.Not.EqualTo(twinId.targetObjectId));
                var sceneGuid = AssetDatabase.AssetPathToGUID(scenePath);
                File.Copy(scenePath, Path.Combine(dir, "Base.unity"));
                File.Copy(scenePath + ".meta", Path.Combine(dir, "Instance.unity.meta"));
                File.Copy(prefabPath, Path.Combine(dir, "Source.prefab"));
                File.Copy(prefabPath + ".meta", Path.Combine(dir, "Source.prefab.meta"));
                Light Find(GlobalObjectId key)
                {
                    var result = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(key) as Light;
                    Assert.That(result, Is.Not.Null);
                    Assert.That(GlobalObjectId.GetGlobalObjectIdSlow(result), Is.EqualTo(key));
                    return result;
                }
                void Reopen(string donor)
                {
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    File.Copy(Path.Combine(dir, donor), scenePath, true);
                    AssetDatabase.ImportAsset(scenePath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                    scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                    Assert.That(AssetDatabase.AssetPathToGUID(scenePath), Is.EqualTo(sceneGuid));
                }
                void Edit(bool guest, string donor)
                {
                    Reopen("Base.unity");
                    var target = (editOrthoCamera || editFov || (siblingLight && guest)) ? GlobalObjectId.GlobalObjectIdentifierToObjectSlow(cameraId) : Find(id);
                    Assert.That(target, Is.Not.Null);
                    using (var obj = new SerializedObject(target))
                    {
                        if (fovAndClip)
                            obj.FindProperty(guest ? "field of view" : fovAndNear ? "near clip plane" : "far clip plane").floatValue = guest ? 72f : fovAndNear ? 1.25f : 128.5f;
                        else if (guest) obj.FindProperty("m_Enabled").boolValue = false;
                        else if (editFov) obj.FindProperty("field of view").floatValue = 72f;
                        else if (editNearClip) obj.FindProperty("near clip plane").floatValue = 1.25f;
                        else if (editFarClip) obj.FindProperty("far clip plane").floatValue = 128.5f;
                        else if (editOrthoCamera) obj.FindProperty("orthographic size").floatValue = 8.75f;
                        else if (editRange) obj.FindProperty("m_Range").floatValue = 15.75f;
                        else obj.FindProperty("m_Intensity").floatValue = 3.75f;
                        Assert.That(obj.ApplyModifiedProperties(), Is.True);
                    }
                    Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                    File.Copy(scenePath, Path.Combine(dir, donor));
                }
                Edit(true, "Guest.unity");
                Edit(false, "Host.unity");
                TeamForgePlacedColliderRecoveryTests.RecoverSignedDraft(name);
                Reopen("Candidate.unity");
                Assert.That(Find(id).type, Is.EqualTo(LightType.Point));
                Assert.That(Find(id).enabled, Is.EqualTo(editCamera));
                Assert.That(Find(id).intensity, Is.EqualTo(editRange || editOrthoCamera || editFov ? 1.5f : 3.75f));
                Assert.That(Find(id).range, Is.EqualTo(editRange ? 15.75f : 10f));
                Assert.That(Find(twinId).range, Is.EqualTo(10f));
                Assert.That(Find(twinId).enabled, Is.True);
                Assert.That(Find(twinId).intensity, Is.EqualTo(1.5f));
                if (withCamera)
                {
                    var reopened = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(cameraId) as Camera;
                    Assert.That(reopened, Is.Not.Null);
                    if (!editOrthoCamera) Assert.That(reopened.fieldOfView, Is.EqualTo(editFov ? 72f : 63.25f));
                    if (siblingLight || editFov)
                    {
                        var other = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(twinCameraId) as Camera;
                        Assert.That(other, Is.Not.Null);
                        Assert.That(other.gameObject, Is.EqualTo(Find(twinId).gameObject));
                        Assert.That(reopened.gameObject, Is.EqualTo(Find(id).gameObject));
                        Assert.That(other.gameObject.name, Is.EqualTo(reopened.gameObject.name));
                        Assert.That(reopened.orthographic, Is.False);
                        Assert.That(reopened.enabled, Is.EqualTo(fovAndClip));
                        Assert.That(other.enabled, Is.True);
                        if (editFov)
                        {
                            Assert.That(reopened.usePhysicalProperties, Is.False);
                            Assert.That(other.usePhysicalProperties, Is.False);
                            Assert.That(other.fieldOfView, Is.EqualTo(35f));
                            if (fovAndClip)
                            {
                                Assert.That(reopened.nearClipPlane, Is.EqualTo(fovAndNear ? 1.25f : 0.3f));
                                Assert.That(other.nearClipPlane, Is.EqualTo(0.65f));
                                Assert.That(reopened.farClipPlane, Is.EqualTo(fovAndFar ? 128.5f : 1000f));
                                Assert.That(other.farClipPlane, Is.EqualTo(fovAndFar ? 750f : 1000f));
                            }
                        }
                    }
                    if (editOrthoCamera)
                    {
                        var other = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(twinCameraId) as Camera;
                        Assert.That(other, Is.Not.Null);
                        Assert.That(other.gameObject.name, Is.EqualTo(reopened.gameObject.name));
                        Assert.That(other, Is.Not.EqualTo(reopened));
                        Assert.That(reopened.enabled, Is.False);
                        Assert.That(reopened.orthographic, Is.True);
                        Assert.That(reopened.orthographicSize, Is.EqualTo(edit == RecoveryEdit.OrthographicSize ? 8.75f : 5f));
                        Assert.That(reopened.nearClipPlane, Is.EqualTo(editNearClip ? 1.25f : 0.3f));
                        Assert.That(reopened.farClipPlane, Is.EqualTo(editFarClip ? 128.5f : 1000f));
                        Assert.That(other.nearClipPlane, Is.EqualTo(0.3f));
                        Assert.That(other.farClipPlane, Is.EqualTo(1000f));
                        Assert.That(other.enabled, Is.True);
                        Assert.That(other.orthographic, Is.True);
                        Assert.That(other.orthographicSize, Is.EqualTo(5f));
                    }
                }
                Assert.That(scene.isDirty, Is.False);
                foreach (var suffix in new[] { "", ".meta" })
                    CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(dir, "Source.prefab" + suffix)), File.ReadAllBytes(prefabPath + suffix));
                CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(dir, "Instance.unity.meta")), File.ReadAllBytes(scenePath + ".meta"));
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                if (AssetDatabase.IsValidFolder(folder)) AssetDatabase.DeleteAsset(folder);
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                EditorSettings.serializationMode = previousSerialization;
            }
        }
    }
}
