using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge.Tests
{
    // A Transform confirmed while its Scene is closed reaches the Scene when
    // it is opened again instead of being lost.
    public sealed class TeamForgeTransformClosedSceneTests
    {
        private const BindingFlags StaticNonPublic = BindingFlags.Static | BindingFlags.NonPublic;
        private const string Folder = "Assets/__TeamForgeTransformClosedSceneTests";
        private const string TargetName = "Closed Scene Target";

        [TestCase(false)]
        [TestCase(true)]
        public void ReopenedSceneAppliesHeldTransformOnlyWhenTheLocalPoseIsClean(bool dirtyBeforeReplay) =>
            CheckReopening(dirtyBeforeReplay, false);

        [Test]
        public void ReopenedHierarchyDoesNotOverwritePoseProtectedByTransformReplay() =>
            CheckReopening(true, true);

        private static void CheckReopening(bool dirtyBeforeReplay, bool reconcileHierarchy)
        {
            using (var shared = new TeamForgeSharedEditorStateScope())
            {
                if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "__TeamForgeTransformClosedSceneTests");
                var path = $"{Folder}/{Guid.NewGuid():N}.unity";
                GameObject reopenedTarget = null;
                var sceneId = string.Empty;
                var objectId = string.Empty;
                try
                {
                    var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    var target = new GameObject(TargetName);
                    SceneManager.MoveGameObjectToScene(target, scene);
                    target.transform.localPosition = new Vector3(2, 3, 5);
                    var laterRemoved = new GameObject("Removed before reopen");
                    SceneManager.MoveGameObjectToScene(laterRemoved, scene);
                    Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(laterRemoved, out var missing), Is.True);
                    UnityEngine.Object.DestroyImmediate(laterRemoved);
                    Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
                    sceneId = AssetDatabase.AssetPathToGUID(path);
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out objectId), Is.True);
                    TeamForgeTransformSyncService.SelectionBaseline.Upsert(sceneId, objectId, string.Empty);

                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    var older = Pose(new Vector3(7, 11, 13));
                    var newest = Pose(new Vector3(17, 19, 23));
                    Receive(Applied(sceneId, objectId, newest, 3));
                    Receive(Applied(sceneId, missing, newest, 4));
                    Receive(Applied(sceneId, objectId, older, 2));
                    Assert.That(TeamForgeTransformSyncService.ClosedSceneTransformCount, Is.EqualTo(2),
                        "One held update each for the present and missing objects.");

                    var queue = (System.Collections.IDictionary)typeof(TeamForgeTransformSyncService)
                        .GetField("ClosedSceneTransforms", StaticNonPublic).GetValue(null);
                    var savedQueue = dirtyBeforeReplay ? new System.Collections.Hashtable(queue) : null;
                    if (savedQueue != null) queue.Clear();
                    var reopened = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                    reopenedTarget = reopened.GetRootGameObjects().Single(root => root.name == TargetName);

                    var expected = newest;
                    if (savedQueue != null)
                    {
                        // Stage an earlier sceneOpened callback without relying on
                        // global event subscriber order in the Editor test runner.
                        reopenedTarget.transform.localPosition = new Vector3(31, 37, 41);
                        EditorSceneManager.MarkSceneDirty(reopened);
                        Assert.That(reopened.isDirty, Is.True);
                        var conflictsBeforeReplay = TeamForgeTransformSyncService.SnapshotConflictCount;
                        expected = TeamForgeTransformState.Capture(reopenedTarget.transform);
                        foreach (System.Collections.DictionaryEntry entry in savedQueue) queue.Add(entry.Key, entry.Value);
                        typeof(TeamForgeTransformSyncService).GetMethod("OnSceneOpened", StaticNonPublic)
                            .Invoke(null, new object[] { reopened, OpenSceneMode.Single });
                        Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.EqualTo(conflictsBeforeReplay + 1));
                    }
                    Assert.That(TeamForgeTransformState.Capture(reopenedTarget.transform).ApproximatelyEquals(expected),
                        Is.True, "Only a clean local pose can be safely replaced on reopen.");
                    if (reconcileHierarchy)
                        ReconcileHierarchyAndAssertProtected(reopened, sceneId, objectId, reopenedTarget, expected, newest);
                    Assert.That(TeamForgeTransformSyncService.ClosedSceneTransformCount, Is.Zero);
                    Assert.That(TeamForgeDiagnostics.Snapshot(),
                        Does.Contain($"Applied {(dirtyBeforeReplay ? 0 : 1)} Transform change(s) confirmed while {reopened.name} was closed."));
                    Assert.That(TeamForgeDiagnostics.Snapshot(),
                        Does.Not.Contain($"Applied 2 Transform change(s) confirmed while {reopened.name} was closed."));
                }
                finally
                {
                    if (!string.IsNullOrEmpty(sceneId) && !string.IsNullOrEmpty(objectId))
                    {
                        var registry = (TeamForgeTransformConflictRecoveryRegistry)typeof(TeamForgeTransformSyncService)
                            .GetField("RecoverableTransformConflicts", StaticNonPublic).GetValue(null);
                        registry.Remove(sceneId, objectId);
                    }
                    ((System.Collections.IDictionary)typeof(TeamForgeTransformSyncService)
                        .GetField("ClosedSceneTransforms", StaticNonPublic)
                        .GetValue(null)).Clear();
                    if (reopenedTarget != null)
                    {
                        Undo.ClearUndo(reopenedTarget);
                        Undo.ClearUndo(reopenedTarget.transform);
                    }
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    AssetDatabase.DeleteAsset(path);
                    if (AssetDatabase.IsValidFolder(Folder) && AssetDatabase.FindAssets(string.Empty, new[] { Folder }).Length == 0)
                        AssetDatabase.DeleteAsset(Folder);
                }
            }
        }

        private static void ReconcileHierarchyAndAssertProtected(
            Scene scene, string sceneId, string objectId, GameObject target,
            TeamForgeTransformState localPose, TeamForgeTransformState sharedPose)
        {
            var hierarchy = typeof(TeamForgeHierarchySyncService);
            var registry = (TeamForgeHierarchyRegistry)hierarchy
                .GetField("Authoritative", StaticNonPublic).GetValue(null);
            var byKey = (System.Collections.IDictionary)hierarchy
                .GetField("LocalObjectByKey", StaticNonPublic).GetValue(null);
            try
            {
                registry.Upsert(new TeamForgeHierarchyState
                {
                    SceneId = sceneId, ObjectId = objectId, Name = "Teammate rename",
                    ParentObjectId = string.Empty, SiblingIndex = 0, Transform = sharedPose,
                });
                var args = new object[] { scene, sceneId, null };
                Assert.That(hierarchy.GetMethod("ReconcileReopenedScene", StaticNonPublic)
                    .Invoke(null, args), Is.EqualTo(true), args[2] as string);
                Assert.That(target.name, Is.EqualTo("Teammate rename"));
                Assert.That(TeamForgeTransformState.Capture(target.transform).ApproximatelyEquals(localPose),
                    Is.True, "Hierarchy replay must not overwrite the pose held for the user choice.");
            }
            finally
            {
                registry.Remove(sceneId, objectId, false);
                byKey.Remove(sceneId + "\n" + objectId);
            }
        }

        private static TransformAppliedMessage Applied(
            string sceneId,
            string objectId,
            TeamForgeTransformState state,
            long revision) => new TransformAppliedMessage
        {
            type = "transform_applied",
            operationId = Guid.NewGuid().ToString("N"),
            userId = "closed-scene-peer",
            sceneId = sceneId,
            objectId = objectId,
            baseRevision = revision - 1,
            serverRevision = revision,
            localPosition = state.PositionDto(),
            localRotation = state.RotationDto(),
            localScale = state.ScaleDto(),
        };

        private static void Receive(TransformAppliedMessage message)
        {
            var method = typeof(TeamForgeTransformSyncService).GetMethod("HandleTransformApplied", StaticNonPublic);
            Assert.That(method, Is.Not.Null);
            method.Invoke(null, new object[] { message });
        }

        private static TeamForgeTransformState Pose(Vector3 position) => new TeamForgeTransformState
        {
            LocalPosition = position,
            LocalRotation = Quaternion.Euler(position.z, position.x, position.y),
            LocalScale = Vector3.one,
        };
    }
}
