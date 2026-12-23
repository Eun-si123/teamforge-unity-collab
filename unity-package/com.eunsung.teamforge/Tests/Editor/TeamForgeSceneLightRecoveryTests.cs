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
        [Test]
        public void SignedDraftReopensDisabledPointLightWithPeerIntensityWithoutChangingItsTwin()
        {
            CheckOrdinaryLightRecovery(false);
        }

        [Test]
        public void SignedDraftRescuesLightInSceneWithUnchangedNativeCamera()
        {
            CheckOrdinaryLightRecovery(true);
        }

        [Test]
        public void SignedDraftReopensDisabledPointLightWithPeerRangeWithoutChangingItsTwin()
        {
            CheckOrdinaryLightRecovery(true, true);
        }

        private static void CheckOrdinaryLightRecovery(bool withCamera, bool editRange = false)
        {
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
                var camera = withCamera ? new GameObject("Main Camera").AddComponent<Camera>() : null;
                if (camera != null) camera.fieldOfView = 63.25f;
                var source = PrefabUtility.SaveAsPrefabAsset(lamp.gameObject, prefabPath);
                Assert.That(source, Is.Not.Null);
                // SaveAsPrefabAsset does not connect the scene object to the asset.
                Assert.That(PrefabUtility.IsPartOfPrefabInstance(lamp), Is.False);
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                var id = GlobalObjectId.GetGlobalObjectIdSlow(lamp);
                var cameraId = withCamera ? GlobalObjectId.GetGlobalObjectIdSlow(camera) : default;
                var twinId = GlobalObjectId.GetGlobalObjectIdSlow(twin);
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
                    using (var obj = new SerializedObject(Find(id)))
                    {
                        if (guest) obj.FindProperty("m_Enabled").boolValue = false;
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
                Assert.That(Find(id).enabled, Is.False);
                Assert.That(Find(id).intensity, Is.EqualTo(editRange ? 1.5f : 3.75f));
                Assert.That(Find(id).range, Is.EqualTo(editRange ? 15.75f : 10f));
                Assert.That(Find(twinId).range, Is.EqualTo(10f));
                Assert.That(Find(twinId).enabled, Is.True);
                Assert.That(Find(twinId).intensity, Is.EqualTo(1.5f));
                if (withCamera)
                {
                    var reopened = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(cameraId) as Camera;
                    Assert.That(reopened, Is.Not.Null);
                    Assert.That(reopened.fieldOfView, Is.EqualTo(63.25f));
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
