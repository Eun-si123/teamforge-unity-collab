using System;
using System.Diagnostics;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgePlacedColliderRecoveryTests
    {
        [Test]
        public void SignedDraftReopensBothInspectorEditsOnTheSamePlacedCollider()
        {
            if (!Application.isBatchMode || Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") < 0)
                Assert.Ignore("Requires the source checkout and its staged Node test peer.");

            var name = "__TeamForgeColliderRecovery_" + Guid.NewGuid().ToString("N");
            var folder = "Assets/" + name;
            var staging = Path.Combine("Library", name);
            var scenePath = folder + "/Instance.unity";
            var prefabPath = folder + "/Source.prefab";
            var oldMode = EditorSettings.serializationMode;
            try
            {
                EditorSettings.serializationMode = SerializationMode.ForceText;
                Directory.CreateDirectory(staging);
                Assert.That(AssetDatabase.CreateFolder("Assets", name), Is.Not.Empty);
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var original = new GameObject("Source");
                original.AddComponent<BoxCollider>();
                var source = PrefabUtility.SaveAsPrefabAsset(original, prefabPath);
                Assert.That(source, Is.Not.Null);
                UnityEngine.Object.DestroyImmediate(original);
                var instance = (GameObject)PrefabUtility.InstantiatePrefab(source, scene);
                var sibling = (GameObject)PrefabUtility.InstantiatePrefab(source, scene);
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                var id = GlobalObjectId.GetGlobalObjectIdSlow(instance.GetComponent<BoxCollider>());
                var otherId = GlobalObjectId.GetGlobalObjectIdSlow(sibling.GetComponent<BoxCollider>());
                Assert.That(id.targetPrefabId, Is.Not.Zero);
                Assert.That(otherId.targetPrefabId, Is.Not.EqualTo(id.targetPrefabId));
                var sceneGuid = AssetDatabase.AssetPathToGUID(scenePath);
                File.Copy(scenePath, Path.Combine(staging, "Base.unity"));
                File.Copy(scenePath + ".meta", Path.Combine(staging, "Instance.unity.meta"));
                File.Copy(prefabPath, Path.Combine(staging, "Source.prefab"));
                File.Copy(prefabPath + ".meta", Path.Combine(staging, "Source.prefab.meta"));
                var center = new Vector3(-1.25f, 0f, 0f);
                var size = new Vector3(1f, 4f, 1f);

                BoxCollider Lookup(GlobalObjectId expected)
                {
                    var obj = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(expected) as BoxCollider;
                    Assert.That(obj, Is.Not.Null);
                    Assert.That(GlobalObjectId.GetGlobalObjectIdSlow(obj), Is.EqualTo(expected));
                    Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(obj), Is.EqualTo(source.GetComponent<BoxCollider>()));
                    return obj;
                }
                void Reopen(string saved)
                {
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    File.Copy(Path.Combine(staging, saved), scenePath, true);
                    AssetDatabase.ImportAsset(scenePath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                    scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                    Assert.That(AssetDatabase.AssetPathToGUID(scenePath), Is.EqualTo(sceneGuid));
                }
                void Edit(string field, Vector3 value, string output)
                {
                    Reopen("Base.unity");
                    var box = Lookup(id);
                    Assert.That(box.center, Is.EqualTo(Vector3.zero));
                    Assert.That(box.size, Is.EqualTo(Vector3.one));
                    using (var inspector = new SerializedObject(box))
                    {
                        inspector.FindProperty(field).vector3Value = value;
                        Assert.That(inspector.ApplyModifiedProperties(), Is.True);
                    }
                    PrefabUtility.RecordPrefabInstancePropertyModifications(box);
                    Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                    File.Copy(scenePath, Path.Combine(staging, output));
                }
                Edit("m_Center", center, "Guest.unity");
                Edit("m_Size", size, "Host.unity");
                RecoverSignedDraft(name);
                Reopen("Candidate.unity");
                Assert.That(Lookup(id).center, Is.EqualTo(center));
                Assert.That(Lookup(id).size, Is.EqualTo(size));
                Assert.That(Lookup(otherId).center, Is.EqualTo(Vector3.zero));
                Assert.That(Lookup(otherId).size, Is.EqualTo(Vector3.one));
                Assert.That(source.GetComponent<BoxCollider>().center, Is.EqualTo(Vector3.zero));
                Assert.That(source.GetComponent<BoxCollider>().size, Is.EqualTo(Vector3.one));
                CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(staging,"Source.prefab")), File.ReadAllBytes(prefabPath));
                CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(staging,"Instance.unity.meta")), File.ReadAllBytes(scenePath+".meta"));
                Assert.That(scene.isDirty, Is.False);
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                if (AssetDatabase.IsValidFolder(folder)) AssetDatabase.DeleteAsset(folder);
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                EditorSettings.serializationMode = oldMode;
            }
        }

        private static void RecoverSignedDraft(string name)
        {
            var root = Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));
            var start = new ProcessStartInfo {
                FileName = Path.Combine(root, "test-results", "host-bridge-node", "node"),
                WorkingDirectory = Path.GetDirectoryName(Application.dataPath),
                Arguments = "--test --test-name-pattern=Editor-authored ../project-peer/test/detached-saved-work-recovery.test.mjs",
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.EnvironmentVariables.Clear();
            start.EnvironmentVariables["TEAMFORGE_CI_COLLIDER_RECOVERY"] = name;
            using (var child = Process.Start(start))
            {
                var output = child.StandardOutput.ReadToEndAsync();
                var error = child.StandardError.ReadToEndAsync();
                if (!child.WaitForExit(60000)) { child.Kill(); Assert.Fail("Detached recovery bridge timed out."); }
                Assert.That(child.ExitCode, Is.Zero, output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult());
            }
        }
    }
}
