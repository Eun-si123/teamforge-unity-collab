using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Connection = EunSung.TeamForge.TeamForgeConnectionService;
using Hierarchy = EunSung.TeamForge.TeamForgeHierarchySyncService;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeColliderLiveE2ETests
    {
        private const string InstanceName = "Renamed left";
        private static readonly Vector3 PlacementScale = new Vector3(2f, 0.5f, 1.5f);
        private static readonly Vector3 ChildPlacementScale = new Vector3(0.5f, 2f, 1.25f);

        [Serializable]
        private sealed class PlacementReceipt
        {
            public string sessionId, operationId, guid;
            public string[] ids;
            public string rootSourceId;
            public string[] sourceIds;
            public long serverRevision;
        }

        private static void PreparePrefabFixture(string path)
        {
            var root = new GameObject("Pair");
            try
            {
                foreach (var side in new[] { -1, 1 })
                {
                    var child = new GameObject(side < 0 ? "Left" : "Right");
                    child.transform.SetParent(root.transform, false);
                    child.AddComponent<BoxCollider>().center = Vector3.right * side;
                    child.SetActive(side < 0); // Two different authored checkboxes under one disabled instance.
                }
                Assert.That(PrefabUtility.SaveAsPrefabAsset(root, path), Is.Not.Null);
            }
            finally { UnityEngine.Object.DestroyImmediate(root); }
        }

        private static long SourceId(GameObject source, string guid)
        {
            Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(source, out var actual, out long id), Is.True);
            Assert.That(actual, Is.EqualTo(guid));
            Assert.That(id, Is.Not.Zero);
            return id;
        }

        private static void CheckChild(GameObject child, string guid, long id, int side, bool activeMode = false)
        {
            var source = PrefabUtility.GetCorrespondingObjectFromSource(child);
            Assert.That(source, Is.Not.Null);
            Assert.That(SourceId(source, guid), Is.EqualTo(id), "Logical child bound to the wrong Prefab source.");
            Assert.That(source.activeSelf, Is.EqualTo(side < 0));
            Assert.That(child.activeSelf, Is.EqualTo(activeMode || source.activeSelf));
            Assert.That(child.GetComponent<BoxCollider>().center, Is.EqualTo(Vector3.right * side));
            Assert.That(child.name, Is.EqualTo(side < 0 ? (activeMode ? "Left" : InstanceName) : "Right"));
            Assert.That(child.transform.localScale, Is.EqualTo(side < 0 && !activeMode ? ChildPlacementScale : Vector3.one));
            Assert.That(source.transform.localScale, Is.EqualTo(Vector3.one));
            Assert.That(source.name, Is.EqualTo(side < 0 ? "Left" : "Right"));
        }

        private IEnumerator ExercisePrefabPlacement(string directory, string path)
        {
            var guid = AssetDatabase.AssetPathToGUID(path);
            GameObject Asset() => AssetDatabase.LoadAssetAtPath<GameObject>(path);
            var original = Asset();
            var rootSource = SourceId(original, guid);
            var sources = new[] { SourceId(original.transform.GetChild(0).gameObject, guid),
                SourceId(original.transform.GetChild(1).gameObject, guid) };
            Assert.That(sources[0], Is.Not.EqualTo(sources[1]));
            var ids = new string[2];
            string rootId = null;
            foreach (var role in new[] { "active-sender", "active-matching", "sender", "matching", "reordered" })
            {
                var activeMode = role.StartsWith("active-", StringComparison.Ordinal);
                var sender = role.EndsWith("sender", StringComparison.Ordinal);
                var matching = role.EndsWith("matching", StringComparison.Ordinal);
                Selection.activeObject = null;
                Connection.Disconnect();
                yield return Wait(() => Connection.State == TeamForgeConnectionState.Disconnected, 15, "Disconnect " + role);
                Assert.That(TeamForgeColliderSyncService.LeaveScene(false, out var error), Is.True, error);
                var scene = EditorSceneManager.OpenScene(path + ".unity", OpenSceneMode.Single);
                Assert.That(scene.rootCount, Is.EqualTo(1));
                if (role == "reordered")
                {
                    // Unique source names let Unity preserve file IDs on overwrite.
                    // Check both IDs independently before treating this as drift.
                    var contents = PrefabUtility.LoadPrefabContents(path);
                    try
                    {
                        contents.transform.GetChild(1).SetSiblingIndex(0);
                        Assert.That(PrefabUtility.SaveAsPrefabAsset(contents, path), Is.Not.Null);
                    }
                    finally { PrefabUtility.UnloadPrefabContents(contents); }
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                    Assert.That(SourceId(Asset(), guid), Is.EqualTo(rootSource));
                    Assert.That(SourceId(Asset().transform.GetChild(0).gameObject, guid), Is.EqualTo(sources[1]));
                    Assert.That(SourceId(Asset().transform.GetChild(1).gameObject, guid), Is.EqualTo(sources[0]));
                }
                var bytes = File.ReadAllBytes(path);
                var prefix = Path.Combine(directory, "prefab-" + role);
                WriteAtomic(prefix + "-start.json", "{}");
                yield return Wait(() => File.Exists(prefix + "-ready.json"), 15, "Prepare " + role);
                var setup = JsonUtility.FromJson<PlacementReceipt>(File.ReadAllText(prefix + "-ready.json"));
                Connection.Settings.SessionId = setup.sessionId;
                Connection.Settings.UserId = "ci-prefab-" + role;
                Connection.Settings.SaveSettings();
                Connection.Connect();
                yield return Wait(() => Connection.State == TeamForgeConnectionState.Connected &&
                    TeamForgeProjectService.RegistrySnapshotReceived && Hierarchy.SnapshotReady, 25, "Connect " + role);
                Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out error), Is.True, error);
                yield return Wait(() => TeamForgeColliderSyncService.Ready, 25, "Signed Scene admission " + role);
                Assert.That(Connection.PrefabInstanceCreateAvailable, Is.True);
                Assert.That(TeamForgeColliderSyncService.SceneId, Is.EqualTo(AssetDatabase.AssetPathToGUID(scene.path)));
                Assert.That(TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out _, out error), Is.True, error);
                Assert.That(scene.rootCount, Is.EqualTo(1));
                Assert.That(Connection.PrefabSourceOrderAvailable, Is.True);
                Assert.That(Connection.PrefabChildScaleAvailable, Is.True);
                Assert.That(Connection.PrefabChildActiveAvailable, Is.True);
                Assert.That(Connection.HierarchyActiveStateAvailable, Is.True);
                var conflicts = Hierarchy.ConflictCount;
                HierarchyAppliedMessage create = null;
                void Observe(string type, string json)
                {
                    if (type != "hierarchy_applied") return;
                    var applied = JsonUtility.FromJson<HierarchyAppliedMessage>(json);
                    if (applied.kind == "create_object") create = applied;
                }
                Connection.HierarchyMessageReceived += Observe;
                try
                {
                    if (sender)
                    {
                        var instance = (GameObject)PrefabUtility.InstantiatePrefab(Asset(), scene);
                        if (activeMode)
                        {
                            // Ordinary Inspector checkbox: enable only the originally
                            // inactive exact right child on the fresh native instance.
                            var right = instance.transform.GetChild(1).gameObject;
                            Undo.RecordObject(right, "Enable Prefab child");
                            right.SetActive(true);
                            PrefabUtility.RecordPrefabInstancePropertyModifications(right);
                        }
                        else
                        {
                            Undo.RecordObject(instance, "Disable Prefab instance");
                            instance.SetActive(false);
                            PrefabUtility.RecordPrefabInstancePropertyModifications(instance);
                            Undo.RecordObject(instance.transform, "Scale Prefab root");
                            instance.transform.localScale = PlacementScale;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(instance.transform);
                            var left = instance.transform.GetChild(0).gameObject;
                            Undo.RecordObject(left, "Rename Prefab child");
                            left.name = InstanceName;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(left);
                            Undo.RecordObject(left.transform, "Scale Prefab child");
                            left.transform.localScale = ChildPlacementScale;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(left.transform);
                        }
                        EditorSceneManager.MarkSceneDirty(scene);
                        yield return Wait(() => create != null && !Hierarchy.HasPendingOperation, 15, "First native placement");
                        Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(instance, out rootId), Is.True);
                        Assert.That(create.objectId, Is.EqualTo(rootId));
                        for (int i = 0; i < 2; i++)
                            Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(
                                instance.transform.GetChild(i).gameObject, out ids[i]), Is.True);
                        Assert.That(ids[0], Is.Not.EqualTo(ids[1]));
                    }
                    else
                    {
                        foreach (var id in ids.Append(rootId))
                            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(id, out _), Is.False);
                    }
                    WriteAtomic(prefix + "-admitted.json", JsonUtility.ToJson(new PlacementReceipt
                    {
                        guid = guid, ids = ids, operationId = create?.operationId,
                        rootSourceId = rootSource.ToString(CultureInfo.InvariantCulture),
                        sourceIds = sources.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray(),
                        serverRevision = TeamForgeAuthorityView.Current.SessionRevision,
                    }));
                    if (!sender)
                    {
                        yield return Wait(() => create != null && File.Exists(prefix + "-sent.json"), 15, "Receive " + role);
                        Assert.That(create.operationId, Is.EqualTo("place-" + role));
                    }
                    Assert.That(create.changedObjects, Has.Length.EqualTo(3));
                    if (activeMode)
                    {
                        Assert.That(create.changedObjects.Single(row => row.prefabChildActive).objectId, Is.EqualTo(ids[1]));
                        Assert.That(create.changedObjects.Any(row => row.prefabChildScale), Is.False);
                    }
                    else Assert.That(create.changedObjects.Single(row => row.prefabChildScale).objectId, Is.EqualTo(ids[0]));
                    CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
                    if (role == "reordered")
                    {
                        if (TeamForgeObjectIdentity.TryResolveGameObject(ids[0], out var misplaced))
                        {
                            var actual = SourceId(PrefabUtility.GetCorrespondingObjectFromSource(misplaced), guid);
                            Assert.Fail($"Reordered first placement bound {ids[0]} to {actual} instead of {sources[0]}. " +
                                $"Name {misplaced.name}, Box center {misplaced.GetComponent<BoxCollider>().center}.");
                        }
                        Assert.That(scene.rootCount, Is.EqualTo(1), "Reordered sources must not receive an instance by slot.");
                        foreach (var id in ids.Append(rootId))
                            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(id, out _), Is.False);
                        Assert.That(Hierarchy.ConflictCount, Is.EqualTo(conflicts + 1), Hierarchy.Status);
                        Assert.That(Hierarchy.Status, Does.Contain("Prefab"));
                        Debug.Log("Refused reordered Prefab before instantiation or logical ID binding.");
                        continue;
                    }
                    Assert.That(Hierarchy.ConflictCount, Is.EqualTo(conflicts), Hierarchy.Status);
                    Assert.That(scene.rootCount, Is.EqualTo(2), Hierarchy.Status);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out var root), Is.True);
                    Assert.That(PrefabUtility.IsOutermostPrefabInstanceRoot(root), Is.True);
                    Assert.That(root.activeSelf, Is.EqualTo(activeMode));
                    Assert.That(Asset().activeSelf, Is.True);
                    Assert.That(root.transform.GetChild(0).gameObject.activeSelf, Is.True);
                    Assert.That(root.transform.GetChild(0).gameObject.activeInHierarchy, Is.EqualTo(activeMode));
                    Assert.That(root.transform.localScale, Is.EqualTo(activeMode ? Vector3.one : PlacementScale));
                    Assert.That(Asset().transform.localScale, Is.EqualTo(Vector3.one));
                    for (int i = 0; i < 2; i++)
                    {
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(ids[i], out var child), Is.True);
                        Assert.That(child.transform.parent, Is.EqualTo(root.transform));
                        CheckChild(child, guid, sources[i], i == 0 ? -1 : 1, activeMode);
                    }
                    if (matching)
                    {
                        // Save a copy so the signed Session Scene is untouched.
                        // Reload it independently of the live hierarchy/ID registry.
                        var copyPath = path + (activeMode ? ".active-proof.unity" : ".scale-proof.unity");
                        Assert.That(AssetDatabase.LoadAssetAtPath<SceneAsset>(copyPath), Is.Null);
                        try
                        {
                            Assert.That(EditorSceneManager.SaveScene(scene, copyPath, true), Is.True);
                            var preview = EditorSceneManager.OpenPreviewScene(copyPath);
                            try
                            {
                                var savedRoot = preview.GetRootGameObjects().Single(PrefabUtility.IsOutermostPrefabInstanceRoot);
                                Assert.That(savedRoot.activeSelf, Is.EqualTo(activeMode));
                                Assert.That(savedRoot.transform.GetChild(0).gameObject.activeSelf, Is.True);
                                Assert.That(savedRoot.transform.localScale, Is.EqualTo(activeMode ? Vector3.one : PlacementScale));
                                Assert.That(SourceId(PrefabUtility.GetCorrespondingObjectFromSource(savedRoot), guid), Is.EqualTo(rootSource));
                                for (var i = 0; i < 2; i++)
                                    CheckChild(savedRoot.transform.GetChild(i).gameObject, guid, sources[i], i == 0 ? -1 : 1, activeMode);
                            }
                            finally { EditorSceneManager.ClosePreviewScene(preview); }
                        }
                        finally { AssetDatabase.DeleteAsset(copyPath); }
                        CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
                    }
                    Debug.Log("Verified first Prefab placement " + role + " on both logical IDs and original source file IDs.");
                }
                finally { Connection.HierarchyMessageReceived -= Observe; }
            }
        }
    }
}
