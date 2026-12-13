using System;
using System.IO;
using System.Globalization;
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
            VerifyRepeatedPlacement(false);
        }

        [Test]
        public void SavedRepeatedSceneRootPrefabsKeepDirectInstanceSlotsAcrossReorderAndReload()
        {
            VerifyRepeatedPlacement(true);
        }

        private static void VerifyRepeatedPlacement(bool sceneRoots)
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
                if (sceneRoots && Application.isBatchMode &&
                    Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") >= 0)
                {
                    // Only the source exists. Do not sign a synthetic placement to learn its identity.
                    Assert.That(scene.rootCount, Is.Zero);
                    Assert.That(File.Exists(scenePath), Is.False);
                    Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(prefab, out string guid, out long go), Is.True);
                    Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(prefab.transform, out string trGuid, out long tr), Is.True);
                    Assert.That(guid, Is.EqualTo(trGuid));
                    string Source() => string.Join("|", HashFile(prefabPath), HashFile(prefabPath + ".meta"),
                        guid, go.ToString(CultureInfo.InvariantCulture), tr.ToString(CultureInfo.InvariantCulture));
                    var before = Source();
                    Assert.That(RunSignedProbe(folder, guid, true), Is.EqualTo(before));
                    Assert.That(Source(), Is.EqualTo(before));
                    Assert.That(scene.rootCount, Is.Zero);
                    Assert.That(File.Exists(scenePath), Is.False);
                    Debug.Log("TeamForge verified signed Prefab root IDs before the first placement.");
                }
                var parent = sceneRoots ? null : new GameObject("Parent").transform;
                GameObject CreateInstance() => (GameObject)(sceneRoots
                    ? PrefabUtility.InstantiatePrefab(prefab, scene)
                    : PrefabUtility.InstantiatePrefab(prefab, parent));
                var first = CreateInstance();
                var ordinary = new GameObject("Ordinary sibling");
                if (!sceneRoots) ordinary.transform.SetParent(parent, false);
                var second = CreateInstance();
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
                string beforeSwap = null;
                for (var pass = 0; pass < 2; pass++)
                {
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                    parent = sceneRoots ? null : scene.GetRootGameObjects().Single().transform;
                    var siblings = Siblings(scene, parent);
                    Assert.That(siblings.Length, Is.EqualTo(3));
                    Assert.That(siblings[1].name, Is.EqualTo("Ordinary sibling"));
                    var yaml = File.ReadAllText(scenePath).Replace("\r\n", "\n");
                    if (sceneRoots)
                    {
                        StringAssert.Contains("\nSceneRoots:\n", yaml);
                        Assert.That(GlobalObjectId.GetGlobalObjectIdSlow(siblings[0].gameObject),
                            Is.EqualTo(pass == 0 ? a : b));
                        Assert.That(GlobalObjectId.GetGlobalObjectIdSlow(siblings[2].gameObject),
                            Is.EqualTo(pass == 0 ? b : a));
                    }
                    else
                    {
                        AssertSavedAlias(parent, 0, pass == 0 ? a : b, prefabPath, yaml);
                        AssertSavedAlias(parent, 2, pass == 0 ? b : a, prefabPath, yaml);
                    }
                    Assert.That(scene.isDirty, Is.False);
                    if (Application.isBatchMode && Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") >= 0)
                    {
                        var live = CompareSignedPlacement(scene, parent, folder);
                        if (pass == 0) beforeSwap = live;
                        else
                        {
                            Assert.That(live, Is.Not.EqualTo(beforeSwap),
                                "Reordering two instances of one Prefab must change the placement, independent of file hashes.");
                            Debug.Log(sceneRoots
                                ? "TeamForge signed SceneRoots Prefab placement verified before and after reordering."
                                : "TeamForge signed saved/loaded Prefab placement verified before and after reordering.");
                        }
                    }
                    if (pass != 0) break;
                    siblings[2].SetSiblingIndex(0);
                    siblings[0].SetSiblingIndex(2);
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

        private static Transform[] Siblings(Scene scene, Transform parent)
        {
            if (parent != null)
                return Enumerable.Range(0, parent.childCount).Select(i => parent.GetChild(i)).ToArray();
            return scene.GetRootGameObjects().Select(go => go.transform).OrderBy(tr => tr.GetSiblingIndex()).ToArray();
        }

        // Only the disposable primary CI fixture. Compare a separately signed
        // publication of these four files, not user input or a remote session.
        private static string CompareSignedPlacement(Scene scene, Transform parent, string folder)
        {
            var prefab = folder + "/Decoration.prefab";
            var path = folder + "/Repeated.unity";
            var sceneGuid = AssetDatabase.AssetPathToGUID(path);
            string Files() => string.Join("|", HashFile(path), HashFile(path + ".meta"),
                HashFile(prefab), HashFile(prefab + ".meta"));
            void CheckClean()
            {
                Assert.That(scene.IsValid() && scene.isLoaded && !scene.isDirty, Is.True);
                Assert.That(SceneManager.GetActiveScene(), Is.EqualTo(scene));
                Assert.That(scene.path, Is.EqualTo(path));
                Assert.That(AssetDatabase.AssetPathToGUID(path), Is.EqualTo(sceneGuid));
                Assert.That(Siblings(scene, parent).Length, Is.EqualTo(3));
            }
            CheckClean();
            var before = Files();
            var output = RunSignedProbe(folder, sceneGuid, false);
            CheckClean();
            string Id(Object obj)
            {
                var id = GlobalObjectId.GetGlobalObjectIdSlow(obj);
                Assert.That(id.assetGUID.ToString(), Is.EqualTo(sceneGuid));
                Assert.That(id.targetPrefabId, Is.Zero);
                return unchecked((long)id.targetObjectId).ToString(CultureInfo.InvariantCulture);
            }
            var owner = parent == null ? "0|" : Id(parent) + "|" + Id(parent.gameObject);
            var siblings = Siblings(scene, parent);
            var rows = new string[3];
            for (var i = 0; i < rows.Length; i++)
            {
                var child = siblings[i];
                Assert.That(child.GetSiblingIndex(), Is.EqualTo(i));
                var prefix = i.ToString(CultureInfo.InvariantCulture) + "|" + owner + "|";
                if (i == 1)
                {
                    rows[i] = prefix + "||||" + Id(child) + "|" + Id(child.gameObject);
                    continue;
                }
                var instance = GlobalObjectId.GetGlobalObjectIdSlow(child.gameObject);
                Assert.That(instance.assetGUID.ToString(), Is.EqualTo(sceneGuid));
                var source = PrefabUtility.GetCorrespondingObjectFromSource(child);
                Assert.That(AssetDatabase.GetAssetPath(source), Is.EqualTo(prefab));
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(source, out string guid, out long tr), Is.True);
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(source.gameObject, out string goGuid, out long go), Is.True);
                Assert.That(goGuid, Is.EqualTo(guid));
                rows[i] = prefix + unchecked((long)instance.targetPrefabId).ToString(CultureInfo.InvariantCulture)
                    + "|" + guid + "|" + tr.ToString(CultureInfo.InvariantCulture)
                    + "|" + go.ToString(CultureInfo.InvariantCulture) + "||";
            }
            CheckClean();
            Assert.That(Files(), Is.EqualTo(before));
            var live = string.Join("\n", rows);
            Assert.That(output, Is.EqualTo(before + "\n" + live));
            return live;
        }

        private static string RunSignedProbe(string folder, string guid, bool assetOnly)
        {
            var root = Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));
            var start = new System.Diagnostics.ProcessStartInfo
            {
                FileName = Path.Combine(root, "test-results", "host-bridge-node", "node"),
                WorkingDirectory = Path.GetDirectoryName(Application.dataPath),
                Arguments = "../project-peer/scripts/ci-wp6-repeated-prefab.mjs " + folder + " " + guid + (assetOnly ? " asset" : ""),
                UseShellExecute = false,
                RedirectStandardOutput = true
            };
            start.EnvironmentVariables.Clear();
            string output;
            using (var child = System.Diagnostics.Process.Start(start))
            {
                var read = child.StandardOutput.ReadToEndAsync();
                if (!child.WaitForExit(30000))
                {
                    child.Kill();
                    Assert.Fail("Signed placement fixture timed out.");
                }
                Assert.That(child.ExitCode, Is.Zero);
                output = read.GetAwaiter().GetResult().Replace("\r\n", "\n").TrimEnd('\n');
            }
            return output;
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

        private static string HashMeta(string path) => HashFile(path + ".meta");

        private static string HashFile(string path)
        {
            using (var sha = SHA256.Create())
            using (var file = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", string.Empty).ToLowerInvariant();
        }
    }
}
