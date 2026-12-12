using System;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge.Tests
{
    // A snapshot that meets an unsaved local pose keeps it and holds the shared
    // one; the user then settles the object in place, without a reconnect.
    public sealed class TeamForgeTransformConflictChoiceTests
    {
        private const BindingFlags StaticNonPublic = BindingFlags.Static | BindingFlags.NonPublic;
        private const string Folder = "Assets/__TeamForgeTransformConflictChoiceTests";

        [Test]
        public void RegistryMovesAnUnsavedLocalConflictToKeepingLocalAndHoldsTheNewestSharedPose()
        {
            var registry = new TeamForgeTransformConflictRecoveryRegistry();
            registry.MarkUnsavedLocal(Message("scene", "object", 5));
            registry.DeferAuthoritativeTransform(Message("scene", "object", 4));

            Assert.That(registry.IsUnsavedLocal("scene", "object"), Is.True);
            Assert.That(registry.IsKeepingLocal("scene", "object"), Is.False);
            Assert.That(registry.IsLockRequired("scene", "object"), Is.False);
            Assert.That(registry.TryGetDeferredAuthoritativeTransform("scene", "object", out var held), Is.True);
            Assert.That(held.serverRevision, Is.EqualTo(5), "An older shared pose never replaces a newer one.");

            Assert.That(registry.BeginKeepingLocal("scene", "object"), Is.True);
            Assert.That(registry.BeginKeepingLocal("scene", "object"), Is.False, "Only an unsaved-local conflict can be kept.");
            registry.DeferAuthoritativeTransform(Message("scene", "object", 8));
            Assert.That(registry.IsUnsavedLocal("scene", "object"), Is.False);
            Assert.That(registry.IsKeepingLocal("scene", "object"), Is.True);
            Assert.That(registry.TryGetDeferredAuthoritativeTransform("scene", "object", out held), Is.True);
            Assert.That(held.serverRevision, Is.EqualTo(8));

            registry.MarkLockRequired("scene", "object");
            Assert.That(registry.IsKeepingLocal("scene", "object"), Is.False, "A conflict is in one state at a time.");
            registry.Remove("scene", "object");
            Assert.That(registry.TryGetDeferredAuthoritativeTransform("scene", "object", out _), Is.False);

            registry.DeferAuthoritativeTransform(Message("other", "object", 1));
            Assert.That(registry.TryGetDeferredAuthoritativeTransform("other", "object", out _), Is.False,
                "A Transform for an object with no recoverable conflict is not held.");
        }

        [Test]
        public void UseSharedTransformReplacesTheUnsavedLocalPoseWithoutReconnecting()
        {
            using (var scene = new ConflictScene())
            {
                var local = TeamForgeTransformState.Capture(scene.Target.transform);
                var shared = Pose(new Vector3(7, 11, 13));
                scene.ReceiveSnapshot(shared, 4);

                Assert.That(Capture(scene.Target).ApproximatelyEquals(local), Is.True,
                    "The snapshot never overwrites an unsaved local pose.");
                Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.EqualTo(1));

                TeamForgeSharedEditorStateScope.SetSingleSelection(scene.Target);
                Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanUseSharedTransform, Is.True);
                Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanKeepLocalTransform, Is.True);

                var newer = Pose(new Vector3(17, 19, 23));
                scene.ReceiveApplied(newer, 5);
                Assert.That(Capture(scene.Target).ApproximatelyEquals(local), Is.True,
                    "A later remote move only replaces the held shared pose.");

                Assert.That(TeamForgeTransformSyncService.UseSharedTransformForActiveSelection(out var message), Is.True,
                    message);
                Assert.That(Capture(scene.Target).ApproximatelyEquals(newer), Is.True);
                Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.Zero);
                Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanUseSharedTransform, Is.False);
                Assert.That(TeamForgeTransformSyncService.UseSharedTransformForActiveSelection(out _), Is.False,
                    "A settled object has nothing left to settle.");
            }
        }

        [Test]
        public void ConflictingParentCannotConsumeTheUnsavedPoseChoice()
        {
            using (var scene = new ConflictScene())
            {
                var local = Capture(scene.Target);
                scene.ReceiveSnapshot(Pose(new Vector3(7, 11, 13)), 4);
                TeamForgeSharedEditorStateScope.SetSingleSelection(scene.Target);
                var identity = TeamForgeTransformSyncService.ResolveTransformSelectionIdentity(scene.Target);
                Assert.That(identity.Rejection, Is.EqualTo(TeamForgeTransformSelectionRejection.ProtectedConflict));
                var baseline = TeamForgeTransformSyncService.SelectionBaseline;
                baseline.Upsert(identity.SceneId, identity.ObjectId, "other-parent");
                try
                {
                    Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanKeepLocalTransform, Is.False);
                    Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanUseSharedTransform, Is.False);
                    Assert.That(TeamForgeTransformSyncService.KeepLocalTransformForActiveSelection(out _), Is.False);
                    Assert.That(TeamForgeTransformSyncService.UseSharedTransformForActiveSelection(out _), Is.False);
                    Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.EqualTo(1));
                    Assert.That(Capture(scene.Target).ApproximatelyEquals(local), Is.True);
                }
                finally
                {
                    baseline.Upsert(identity.SceneId, identity.ObjectId, identity.ParentObjectId);
                }
                Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanKeepLocalTransform, Is.True);
                Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanUseSharedTransform, Is.True);
            }
        }

        [Test]
        public void KeepLocalTransformHoldsRemoteMovesAndMeasuresTheLocalPoseAgainstSharedOnLockGrant()
        {
            using (var scene = new ConflictScene())
            {
                var local = TeamForgeTransformState.Capture(scene.Target.transform);
                scene.ReceiveSnapshot(Pose(new Vector3(7, 11, 13)), 4);
                TeamForgeSharedEditorStateScope.SetSingleSelection(scene.Target);

                Assert.That(TeamForgeTransformSyncService.KeepLocalTransformForActiveSelection(out var message), Is.True,
                    message);
                Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.Zero);
                Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanKeepLocalTransform, Is.False);
                Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanUseSharedTransform, Is.True,
                    "The user can still change their mind before the lock is granted.");

                var newer = Pose(new Vector3(17, 19, 23));
                scene.ReceiveApplied(newer, 5);
                Assert.That(Capture(scene.Target).ApproximatelyEquals(local), Is.True,
                    "Whoever moves the object next does not decide for the user.");

                RequiredMethod("MeasureKeptLocalTransformAgainstShared").Invoke(null, null);
                var observed = (TeamForgeTransformState)RequiredField("_lastObservedState").GetValue(null);
                var confirmed = (TeamForgeTransformState)RequiredField("_lastConfirmedState").GetValue(null);
                Assert.That(observed.ApproximatelyEquals(newer), Is.True,
                    "The newest shared pose is the base the kept local pose is sent over.");
                Assert.That(confirmed.ApproximatelyEquals(newer), Is.True);
                Assert.That(Capture(scene.Target).ApproximatelyEquals(local), Is.True);
                Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanUseSharedTransform, Is.False,
                    "Once measured, the kept pose travels as an ordinary edit.");
            }
        }

        private static TransformAppliedMessage Message(string sceneId, string objectId, long revision) =>
            new TransformAppliedMessage { sceneId = sceneId, objectId = objectId, serverRevision = revision };

        private static TeamForgeTransformState Capture(GameObject target) =>
            TeamForgeTransformState.Capture(target.transform);

        private static TeamForgeTransformState Pose(Vector3 position) => new TeamForgeTransformState
        {
            LocalPosition = position,
            LocalRotation = Quaternion.Euler(position.z, position.x, position.y),
            LocalScale = Vector3.one,
        };

        private static MethodInfo RequiredMethod(string name)
        {
            var method = typeof(TeamForgeTransformSyncService).GetMethod(name, StaticNonPublic);
            Assert.That(method, Is.Not.Null, name);
            return method;
        }

        private static FieldInfo RequiredField(string name)
        {
            var field = typeof(TeamForgeTransformSyncService).GetField(name, StaticNonPublic);
            Assert.That(field, Is.Not.Null, name);
            return field;
        }

        private sealed class ConflictScene : IDisposable
        {
            private readonly TeamForgeSharedEditorStateScope _shared = new TeamForgeSharedEditorStateScope();
            private readonly string _path;
            private readonly string _sceneId;
            private readonly string _objectId;

            internal GameObject Target { get; }

            internal ConflictScene()
            {
                if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "__TeamForgeTransformConflictChoiceTests");
                _path = $"{Folder}/{Guid.NewGuid():N}.unity";
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Target = new GameObject("Conflict Choice Target");
                SceneManager.MoveGameObjectToScene(Target, scene);
                Target.transform.localPosition = new Vector3(2, 3, 5);
                Assert.That(EditorSceneManager.SaveScene(scene, _path), Is.True);
                _sceneId = AssetDatabase.AssetPathToGUID(_path);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(Target, out _objectId), Is.True);
                TeamForgeTransformSyncService.SelectionBaseline.Upsert(_sceneId, _objectId, string.Empty);
                Registry().Clear();

                // The unsaved local edit the snapshot meets.
                Target.transform.localPosition = new Vector3(31, 37, 41);
                EditorSceneManager.MarkSceneDirty(scene);
                Assert.That(scene.isDirty, Is.True);
            }

            internal TransformAppliedMessage Applied(TeamForgeTransformState state, long revision) =>
                new TransformAppliedMessage
                {
                    type = "transform_applied",
                    operationId = Guid.NewGuid().ToString("N"),
                    userId = "conflict-choice-peer",
                    sceneId = _sceneId,
                    objectId = _objectId,
                    baseRevision = revision - 1,
                    serverRevision = revision,
                    localPosition = state.PositionDto(),
                    localRotation = state.RotationDto(),
                    localScale = state.ScaleDto(),
                };

            internal void ReceiveApplied(TeamForgeTransformState state, long revision) =>
                Invoke("HandleTransformApplied", Applied(state, revision));

            internal void ReceiveSnapshot(TeamForgeTransformState state, long revision) =>
                Invoke("HandleTransformSnapshot", JsonUtility.ToJson(new TransformSnapshotMessage
                {
                    type = "transform_snapshot",
                    serverRevision = revision,
                    transforms = new[] { Applied(state, revision) },
                    locks = Array.Empty<TeamForgeLockRecord>(),
                }));

            private static void Invoke(string name, object argument) =>
                RequiredMethod(name).Invoke(null, new[] { argument });

            private static TeamForgeTransformConflictRecoveryRegistry Registry() =>
                (TeamForgeTransformConflictRecoveryRegistry)RequiredField("RecoverableTransformConflicts").GetValue(null);

            public void Dispose()
            {
                Registry().Clear();
                TeamForgeSharedEditorStateScope.SetSingleSelection(null);
                if (Target != null)
                {
                    Undo.ClearUndo(Target);
                    Undo.ClearUndo(Target.transform);
                }
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(_path);
                if (AssetDatabase.IsValidFolder(Folder) && AssetDatabase.FindAssets(string.Empty, new[] { Folder }).Length == 0)
                    AssetDatabase.DeleteAsset(Folder);
                _shared.Dispose();
            }
        }
    }
}
