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
        private enum RecoveryEdit { Intensity, IntensityWithCamera, Range, OrthographicSize, OrthographicNearClip, OrthographicFarClip, CameraAndSiblingLight }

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

        private static void CheckOrdinaryRecovery(RecoveryEdit edit)
        {
            bool editNearClip = edit == RecoveryEdit.OrthographicNearClip;
            bool editFarClip = edit == RecoveryEdit.OrthographicFarClip;
            bool editOrthoCamera = edit == RecoveryEdit.OrthographicSize || editNearClip || editFarClip;
            bool siblingLight = edit == RecoveryEdit.CameraAndSiblingLight;
            bool editCamera = editOrthoCamera || siblingLight;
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
                    var target = (editOrthoCamera || (siblingLight && guest)) ? GlobalObjectId.GlobalObjectIdentifierToObjectSlow(cameraId) : Find(id);
                    Assert.That(target, Is.Not.Null);
                    using (var obj = new SerializedObject(target))
                    {
                        if (guest) obj.FindProperty("m_Enabled").boolValue = false;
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
                Assert.That(Find(id).intensity, Is.EqualTo(editRange || editOrthoCamera ? 1.5f : 3.75f));
                Assert.That(Find(id).range, Is.EqualTo(editRange ? 15.75f : 10f));
                Assert.That(Find(twinId).range, Is.EqualTo(10f));
                Assert.That(Find(twinId).enabled, Is.True);
                Assert.That(Find(twinId).intensity, Is.EqualTo(1.5f));
                if (withCamera)
                {
                    var reopened = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(cameraId) as Camera;
                    Assert.That(reopened, Is.Not.Null);
                    if (!editOrthoCamera) Assert.That(reopened.fieldOfView, Is.EqualTo(63.25f));
                    if (siblingLight)
                    {
                        var other = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(twinCameraId) as Camera;
                        Assert.That(other, Is.Not.Null);
                        Assert.That(other.gameObject, Is.EqualTo(Find(twinId).gameObject));
                        Assert.That(reopened.gameObject, Is.EqualTo(Find(id).gameObject));
                        Assert.That(other.gameObject.name, Is.EqualTo(reopened.gameObject.name));
                        Assert.That(reopened.orthographic, Is.False);
                        Assert.That(reopened.enabled, Is.False);
                        Assert.That(other.enabled, Is.True);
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
