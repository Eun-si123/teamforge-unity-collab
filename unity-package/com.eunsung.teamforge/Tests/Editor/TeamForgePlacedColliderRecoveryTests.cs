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
            ReopenSignedInspectorEdits(false);
        }

        [Test]
        public void SignedDraftReopensCapsuleCenterAndCompleteShapeOnTheSameInstance()
        {
            ReopenSignedInspectorEdits(true);
        }

        [Test]
        public void SignedDraftReopensOrdinarySceneCapsuleWithoutChangingItsTwin()
        {
            ReopenSignedInspectorEdits(true, true);
        }

        [Test]
        public void SignedDraftReopensDisabledSceneCapsuleWithHostGeometryWithoutChangingItsTwin()
        {
            ReopenSignedInspectorEdits(capsule: true, directScene: true, guestTogglesEnabled: true);
        }

        [Test]
        public void SignedDraftReopensDisabledPlacedCapsuleWithHostGeometryWithoutChangingItsTwinOrSource()
        {
            ReopenSignedInspectorEdits(capsule: true, directScene: false, guestTogglesEnabled: true);
        }

        [Test]
        public void SignedDraftReopensPlacedRotationEulerHintAndPositionWithoutChangingItsTwinOrSource()
        {
            ReopenSignedInspectorEdits(capsule: false, transformEdit: true);
        }

        private static void ReopenSignedInspectorEdits(bool capsule, bool directScene = false, bool guestTogglesEnabled = false, bool transformEdit = false)
        {
            if (!Application.isBatchMode || Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") < 0)
                Assert.Ignore("Requires the source checkout and its staged Node test peer.");

            var name = (directScene ? "__TeamForgeSceneColliderRecovery_" : "__TeamForgeColliderRecovery_") + Guid.NewGuid().ToString("N");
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
                if (capsule)
                {
                    var c = original.AddComponent<CapsuleCollider>();
                    c.radius = 0.5f;
                    c.height = 2f;
                    c.direction = 1;
                }
                else original.AddComponent<BoxCollider>();
                var source = PrefabUtility.SaveAsPrefabAsset(original, prefabPath);
                Assert.That(source, Is.Not.Null);
                UnityEngine.Object.DestroyImmediate(original);
                GameObject CreateInstance()
                {
                    if (!directScene) return (GameObject)PrefabUtility.InstantiatePrefab(source, scene);
                    var actor = new GameObject("Plain Capsule");
                    var c = actor.AddComponent<CapsuleCollider>();
                    c.radius = 0.5f;
                    c.height = 2f;
                    c.direction = 1;
                    return actor;
                }
                var instance = CreateInstance();
                var sibling = CreateInstance();
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                var id = GlobalObjectId.GetGlobalObjectIdSlow(instance.GetComponent<Collider>());
                var otherId = GlobalObjectId.GetGlobalObjectIdSlow(sibling.GetComponent<Collider>());
                if (directScene)
                {
                    Assert.That(id.targetPrefabId, Is.Zero);
                    Assert.That(otherId.targetPrefabId, Is.Zero);
                    Assert.That(id.targetObjectId, Is.Not.Zero);
                    Assert.That(otherId.targetObjectId, Is.Not.EqualTo(id.targetObjectId));
                }
                else
                {
                    Assert.That(id.targetPrefabId, Is.Not.Zero);
                    Assert.That(otherId.targetPrefabId, Is.Not.EqualTo(id.targetPrefabId));
                }
                var sceneGuid = AssetDatabase.AssetPathToGUID(scenePath);
                File.Copy(scenePath, Path.Combine(staging, "Base.unity"));
                File.Copy(scenePath + ".meta", Path.Combine(staging, "Instance.unity.meta"));
                File.Copy(prefabPath, Path.Combine(staging, "Source.prefab"));
                File.Copy(prefabPath + ".meta", Path.Combine(staging, "Source.prefab.meta"));
                var center = new Vector3(-1.25f, 0f, 0f);
                var size = new Vector3(1f, 4f, 1f);

                Collider Lookup(GlobalObjectId expected)
                {
                    var obj = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(expected) as Collider;
                    Assert.That(obj, Is.Not.Null);
                    Assert.That(GlobalObjectId.GetGlobalObjectIdSlow(obj), Is.EqualTo(expected));
                    if (directScene) Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(obj), Is.Null);
                    else Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(obj), Is.EqualTo(source.GetComponent<Collider>()));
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
                var turnHint = new Vector3(0f, 90f, 0f);
                var turn = Quaternion.Euler(turnHint);
                var move = new Vector3(3f, -2f, 0f);
                void Check(Collider collider, bool edited)
                {
                    Assert.That(collider.enabled, Is.EqualTo(!(edited && guestTogglesEnabled)));
                    if (transformEdit)
                    {
                        var tr = collider.transform;
                        Assert.That(tr.localPosition, Is.EqualTo(edited ? move : Vector3.zero));
                        Assert.That(Quaternion.Angle(tr.localRotation, edited ? turn : Quaternion.identity), Is.LessThan(0.1f));
                        using (var inspector = new SerializedObject(tr))
                            Assert.That(inspector.FindProperty("m_LocalEulerAnglesHint").vector3Value, Is.EqualTo(edited ? turnHint : Vector3.zero));
                        edited = false; // Collider itself is never edited on the Transform path.
                    }
                    var expectedCenter = edited ? center : Vector3.zero;
                    if (capsule)
                    {
                        var c = (CapsuleCollider)collider;
                        Assert.That(c.center, Is.EqualTo(expectedCenter));
                        Assert.That(c.radius, Is.EqualTo(edited ? 0.75f : 0.5f));
                        Assert.That(c.height, Is.EqualTo(edited ? 4f : 2f));
                        Assert.That(c.direction, Is.EqualTo(edited ? 2 : 1));
                    }
                    else
                    {
                        var box = (BoxCollider)collider;
                        Assert.That(box.center, Is.EqualTo(expectedCenter));
                        Assert.That(box.size, Is.EqualTo(edited ? size : Vector3.one));
                    }
                }
                void Edit(bool guest, string output)
                {
                    Reopen("Base.unity");
                    var collider = Lookup(id);
                    Check(collider, false);
                    UnityEngine.Object target = transformEdit ? (UnityEngine.Object)collider.transform : collider;
                    using (var inspector = new SerializedObject(target))
                    {
                        if (transformEdit && guest)
                        {
                            inspector.FindProperty("m_LocalRotation").quaternionValue = turn;
                            inspector.FindProperty("m_LocalEulerAnglesHint").vector3Value = turnHint;
                        }
                        else if (transformEdit) inspector.FindProperty("m_LocalPosition").vector3Value = move;
                        else if (guest && guestTogglesEnabled) inspector.FindProperty("m_Enabled").boolValue = false;
                        else if (guest) inspector.FindProperty("m_Center").vector3Value = center;
                        else if (capsule)
                        {
                            if (guestTogglesEnabled) inspector.FindProperty("m_Center").vector3Value = center;
                            inspector.FindProperty("m_Radius").floatValue = 0.75f;
                            inspector.FindProperty("m_Height").floatValue = 4f;
                            inspector.FindProperty("m_Direction").intValue = 2;
                        }
                        else inspector.FindProperty("m_Size").vector3Value = size;
                        Assert.That(inspector.ApplyModifiedProperties(), Is.True);
                    }
                    if (!directScene) PrefabUtility.RecordPrefabInstancePropertyModifications(target);
                    Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                    File.Copy(scenePath, Path.Combine(staging, output));
                }
                Edit(true, "Guest.unity");
                Edit(false, "Host.unity");
                RecoverSignedDraft(name);
                Reopen("Candidate.unity");
                Check(Lookup(id), true);
                Check(Lookup(otherId), false);
                Check(source.GetComponent<Collider>(), false);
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

        internal static void RecoverSignedDraft(string name)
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
