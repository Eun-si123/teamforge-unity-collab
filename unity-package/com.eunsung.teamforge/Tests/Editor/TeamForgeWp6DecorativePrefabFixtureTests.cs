using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeWp6DecorativePrefabFixtureTests
    {
        [Test]
        public void NativeSavedDecorativePrefabKeepsOrdinaryColliderAndRejectsInstanceCollider()
        {
            var name = "__TeamForgeDecorativePrefab_" + Guid.NewGuid().ToString("N");
            var folder = "Assets/" + name;
            var prefabPath = folder + "/Decorative.prefab";
            var scenePath = folder + "/Mixed.unity";
            var oldMode = EditorSettings.serializationMode;
            Scene scene = default;
            GameObject source = null;
            try
            {
                EditorSettings.serializationMode = SerializationMode.ForceText;
                Assert.That(AssetDatabase.CreateFolder("Assets", name), Is.Not.Empty);
                // EditMode can start with an untitled Scene. Use the same
                // disposable Single-mode setup as the other saved WP6 fixtures.
                scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.That(SceneManager.GetActiveScene(), Is.EqualTo(scene),
                    "The disposable Single-mode Scene must be the active witness source.");
                var ordinary = new GameObject("Ordinary collider");
                var collider = ordinary.AddComponent<BoxCollider>();
                collider.size = new Vector3(2f, 3f, 4f);
                var parent = new GameObject("Ordinary parent");
                var sibling = new GameObject("Existing sibling");
                sibling.transform.SetParent(parent.transform, false);

                // Match the same Scene, ordinary Collider and ID before decoration.
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                AssetDatabase.ImportAsset(scenePath, ImportAssetOptions.ForceSynchronousImport);
                Assert.That(TeamForgeBaselineFingerprint.TryCaptureActiveScene(
                    out var plainBaseline, out var plainError), Is.True, plainError);
                var metaHash = HashMeta(scenePath);
                Assert.That(TeamForgeWp6SerializedSceneWitness.TryCapture(
                    plainBaseline, metaHash, out var plainReceipt, out plainError), Is.True, plainError);
                Assert.That(plainReceipt.ColliderCount, Is.EqualTo(1));
                var plainId = plainReceipt.Source.Inventory.Observations.Single().ComponentId;

                source = new GameObject("Decorative root");
                var child = new GameObject("Decorative child");
                child.transform.SetParent(source.transform, false);
                child.AddComponent<MeshFilter>();
                child.AddComponent<MeshRenderer>();
                var prefab = PrefabUtility.SaveAsPrefabAsset(source, prefabPath);
                Assert.That(prefab, Is.Not.Null);
                Object.DestroyImmediate(source);
                source = null;
                var prefabGuid = AssetDatabase.AssetPathToGUID(prefabPath);
                Assert.That(prefabGuid, Has.Length.EqualTo(32));
                Assert.That(prefab.GetComponentsInChildren<Collider>(true).Length, Is.Zero);

                var decoration = PrefabUtility.InstantiatePrefab(prefab, parent.transform) as GameObject;
                Assert.That(decoration, Is.Not.Null);
                decoration.name = "Renamed decorative instance";
                decoration.transform.localPosition = new Vector3(1f, 2f, 3f);
                decoration.transform.SetSiblingIndex(0);
                PrefabUtility.RecordPrefabInstancePropertyModifications(decoration);
                PrefabUtility.RecordPrefabInstancePropertyModifications(decoration.transform);
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                var yaml = File.ReadAllText(scenePath);
                StringAssert.Contains("PrefabInstance:", yaml);
                StringAssert.Contains("m_SourcePrefab:", yaml);
                StringAssert.Contains(prefabGuid, yaml);
                Assert.That(TeamForgeWp6SceneInventory.TryCapture(scene, out var before, out var error),
                    Is.True, error);
                Assert.That(before.Observations.Count, Is.EqualTo(1));
                var ordinaryId = GlobalObjectId.GetGlobalObjectIdSlow(collider).ToString();
                Assert.That(before.Observations.Single().ComponentId, Is.EqualTo(ordinaryId));

                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                Assert.That(SceneManager.GetActiveScene(), Is.EqualTo(scene),
                    "The disposable Single-mode Scene must be the active witness source.");
                parent = scene.GetRootGameObjects().Single(root => root.name == "Ordinary parent");
                decoration = parent.transform.GetChild(0).gameObject;
                Assert.That(decoration.name, Is.EqualTo("Renamed decorative instance"));
                Assert.That(decoration.transform.localPosition, Is.EqualTo(new Vector3(1f, 2f, 3f)));
                Assert.That(AssetDatabase.GetAssetPath(PrefabUtility.GetCorrespondingObjectFromSource(decoration)),
                    Is.EqualTo(prefabPath));
                Assert.That(TeamForgeWp6SceneInventory.TryCapture(scene, out var after, out error),
                    Is.True, error);
                Assert.That(after.Observations.Single().ComponentId, Is.EqualTo(ordinaryId));
                Assert.That(scene.isDirty, Is.False);

                // Local inventory is not evidence that an unsigned Prefab dependency is safe.
                // This legacy witness only receives Scene and .meta digests, not a signed
                // Prefab witness. A future opt-in path with verified dependencies is separate.
                Assert.That(ordinaryId, Is.EqualTo(plainId));
                Assert.That(HashMeta(scenePath), Is.EqualTo(metaHash));
                Assert.That(TeamForgeBaselineFingerprint.TryCaptureActiveScene(
                    out var mixedBaseline, out error), Is.True, error);
                Assert.That(mixedBaseline.sha256, Is.Not.EqualTo(plainBaseline.sha256));
                Assert.That(TeamForgeWp6LoadedSceneSource.TryCapture(
                    mixedBaseline, metaHash, out var loaded, out error), Is.True, error);
                Assert.That(loaded.Inventory.Observations.Single().ComponentId, Is.EqualTo(plainId));
                Assert.That(TeamForgeWp6SerializedSceneWitness.TryCapture(
                    mixedBaseline, metaHash, out var unsignedReceipt, out error), Is.False);
                Assert.That(unsignedReceipt, Is.Null);
                StringAssert.Contains("Prefab", error);
                Assert.That(scene.isDirty, Is.False);

                var added = decoration.AddComponent<SphereCollider>();
                Assert.That(PrefabUtility.IsAddedComponentOverride(added), Is.True);
                Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                Assert.That(TeamForgeWp6SceneInventory.TryCapture(scene, out var refused, out error),
                    Is.False, "A Collider override on a Prefab instance must not disappear from inventory.");
                Assert.That(refused, Is.Null);
                StringAssert.Contains("Prefab Components", error);
            }
            finally
            {
                if (source != null) Object.DestroyImmediate(source);
                if (scene.IsValid() && scene.isLoaded)
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                EditorSettings.serializationMode = oldMode;
                if (AssetDatabase.IsValidFolder(folder)) AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void SavedRepeatedPrefabRootsKeepTheirOwnAliasAcrossReorderAndReload()
        {
            var folder = "Assets/__TeamForgeRepeatedPrefab_" + Guid.NewGuid().ToString("N");
            var prefabPath = folder + "/Decoration.prefab";
            var scenePath = folder + "/Repeated.unity";
            var previous = EditorSettings.serializationMode;
            Scene scene = default;
            GameObject source = null;
            try
            {
                EditorSettings.serializationMode = SerializationMode.ForceText;
                Assert.That(AssetDatabase.CreateFolder("Assets", Path.GetFileName(folder)), Is.Not.Empty);
                scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                source = new GameObject("Decoration");
                var prefab = PrefabUtility.SaveAsPrefabAsset(source, prefabPath);
                Assert.That(prefab, Is.Not.Null);
                Object.DestroyImmediate(source);
                source = null;
                var parent = new GameObject("Parent").transform;
                var first = (GameObject)PrefabUtility.InstantiatePrefab(prefab, parent);
                new GameObject("Ordinary sibling").transform.SetParent(parent, false);
                var second = (GameObject)PrefabUtility.InstantiatePrefab(prefab, parent);
                Assert.That(first, Is.Not.Null);
                Assert.That(second, Is.Not.Null);
                first.name = second.name = "Same name";
                PrefabUtility.RecordPrefabInstancePropertyModifications(first);
                PrefabUtility.RecordPrefabInstancePropertyModifications(second);
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                var a = GlobalObjectId.GetGlobalObjectIdSlow(first);
                var b = GlobalObjectId.GetGlobalObjectIdSlow(second);
                Assert.That(a.targetPrefabId, Is.Not.Zero);
                Assert.That(b.targetPrefabId, Is.Not.Zero);
                Assert.That(a.targetPrefabId, Is.Not.EqualTo(b.targetPrefabId));
                for (var pass = 0; pass < 2; pass++)
                {
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                    parent = scene.GetRootGameObjects().Single().transform;
                    Assert.That(parent.childCount, Is.EqualTo(3));
                    Assert.That(parent.GetChild(1).name, Is.EqualTo("Ordinary sibling"));
                    var yaml = File.ReadAllText(scenePath).Replace("\r\n", "\n");
                    AssertSavedAlias(parent, 0, pass == 0 ? a : b, prefabPath, yaml);
                    AssertSavedAlias(parent, 2, pass == 0 ? b : a, prefabPath, yaml);
                    Assert.That(scene.isDirty, Is.False);
                    if (pass != 0) break;
                    parent.GetChild(2).SetSiblingIndex(0);
                    parent.GetChild(1).SetSiblingIndex(2);
                    EditorSceneManager.MarkSceneDirty(scene);
                    Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                }
            }
            finally
            {
                if (source != null) Object.DestroyImmediate(source);
                if (scene.IsValid() && scene.isLoaded)
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                EditorSettings.serializationMode = previous;
                if (AssetDatabase.IsValidFolder(folder)) AssetDatabase.DeleteAsset(folder);
            }
        }

        // Test-owned ForceText fixture only, not a general YAML reader or admission rule.
        private static void AssertSavedAlias(Transform parent, int slot, GlobalObjectId expected,
            string sourcePath, string yaml)
        {
            var child = parent.GetChild(slot);
            Assert.That(child.name, Is.EqualTo("Same name"));
            Assert.That(GlobalObjectId.GetGlobalObjectIdSlow(child.gameObject), Is.EqualTo(expected));
            var source = PrefabUtility.GetCorrespondingObjectFromSource(child);
            Assert.That(AssetDatabase.GetAssetPath(source), Is.EqualTo(sourcePath));
            Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(source, out string guid, out long root), Is.True);
            var parentId = unchecked((long)GlobalObjectId.GetGlobalObjectIdSlow(parent).targetObjectId);
            var instance = unchecked((long)expected.targetPrefabId);
            var documents = yaml.Split(new[] { "\n--- !u!" }, StringSplitOptions.None);
            var parentDoc = documents.Single(d => d.StartsWith($"4 &{parentId}\n", StringComparison.Ordinal));
            var lines = parentDoc.Split('\n');
            var index = Array.IndexOf(lines, "  m_Children:");
            Assert.That(index, Is.GreaterThan(0));
            var token = lines[index + 1 + slot];
            const string prefix = "  - {fileID: ";
            StringAssert.StartsWith(prefix, token);
            var alias = token.Substring(prefix.Length).TrimEnd('}');
            var stub = documents.Single(d => d.StartsWith($"4 &{alias} stripped\n", StringComparison.Ordinal));
            StringAssert.Contains($"  m_PrefabInstance: {{fileID: {instance}}}", stub);
            StringAssert.Contains($"  m_CorrespondingSourceObject: {{fileID: {root}, guid: {guid},", stub);
            var instanceDoc = documents.Single(d => d.StartsWith($"1001 &{instance}\n", StringComparison.Ordinal));
            StringAssert.Contains($"    m_TransformParent: {{fileID: {parentId}}}", instanceDoc);
            StringAssert.Contains($"  m_SourcePrefab: {{fileID: 100100000, guid: {guid},", instanceDoc);
        }

        private static string HashMeta(string path)
        {
            using (var sha = SHA256.Create())
            using (var file = File.OpenRead(path + ".meta"))
                return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", string.Empty).ToLowerInvariant();
        }
    }
}
