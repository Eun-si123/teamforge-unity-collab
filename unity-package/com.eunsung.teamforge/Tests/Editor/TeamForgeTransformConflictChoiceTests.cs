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

        // Put into another parent, by this user or by a teammate, it takes its pose along.
        [TestCase(true)]
        [TestCase(false)]
        [Category("Trial")] public void WhatIsPutElsewhereHasThePoseItWasPutThereWith(bool isOwn)
        {
            using (var scene = new ConflictScene())
            {
                var local = Capture(scene.Target);
                scene.ReceiveSnapshot(Pose(new Vector3(7, 11, 13)), 4);
                TeamForgeSharedEditorStateScope.SetSingleSelection(scene.Target);
                scene.ReceiveMoved(Pose(new Vector3(7, 11, 13)), 5);
                Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.EqualTo(1), "Only its place among others changed.");
                var moved = isOwn ? local : Pose(new Vector3(17, 19, 23));
                scene.ReceiveMoved(moved, 6);
                Assert.That(Capture(scene.Target).ApproximatelyEquals(local), Is.True);
                Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.EqualTo(isOwn ? 0 : 1));
                Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanUseSharedTransform, Is.EqualTo(!isOwn));
                if (isOwn) return;
                Assert.That(TeamForgeTransformSyncService.UseSharedTransformForActiveSelection(out var message), Is.True, message);
                Assert.That(Capture(scene.Target).ApproximatelyEquals(moved), Is.True);
            }
        }

        [TestCase("deselect")]
        [TestCase("lock_denied")]
        [TestCase("client_release")]
        [TestCase("lease_expired")]
        public void PeerLockCannotSettleAnUnsavedSnapshotChoice(string action)
        {
            using (var scene = new ConflictScene())
            using (TeamForgeTransformSyncService.SuppressSelectionLock())
            {
                TeamForgeSharedEditorStateScope.SetSingleSelection(scene.Target);
                var connection = typeof(TeamForgeConnectionService);
                connection.GetField("<State>k__BackingField", StaticNonPublic).SetValue(null, TeamForgeConnectionState.Connected);
                connection.GetField("<TransformSyncAvailable>k__BackingField", StaticNonPublic).SetValue(null, true);
                connection.GetField("<HierarchySyncAvailable>k__BackingField", StaticNonPublic).SetValue(null, false);
                connection.GetField("<ConnectionId>k__BackingField", StaticNonPublic).SetValue(null, "choice-local");
                typeof(TeamForgeAuthorityView).GetMethod("ObserveConnection", StaticNonPublic).Invoke(null, null);
                RequiredMethod("BeginTrackingSelection").Invoke(null, new object[] { false });
                Assert.That(RequiredField("_selectedObject").GetValue(null), Is.SameAs(scene.Target));
                var identity = TeamForgeTransformSyncService.ResolveTransformSelectionIdentity(scene.Target);
                var owner = new TeamForgeLockRecord
                {
                    sceneId = identity.SceneId, objectId = identity.ObjectId,
                    ownerUserId = "conflict-choice-peer", ownerConnectionId = "peer-connection",
                    ownerDisplayName = "Peer", ownerColor = "#3366FF",
                    expiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
                };
                // Edit after initial selection but before learning about the foreign lock.
                scene.Target.transform.localPosition = new Vector3(43, 47, 53);
                var local = Capture(scene.Target);
                scene.ReceiveSnapshot(Pose(new Vector3(7, 11, 13)), 4, owner);
                var newer = Pose(new Vector3(17, 19, 23));
                scene.ReceiveApplied(newer, 5);
                Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanKeepLocalTransform, Is.True);
                Assert.That(TeamForgeTransformSyncService.KeepLocalTransformForActiveSelection(out _), Is.False);
                Assert.That(Capture(scene.Target).ApproximatelyEquals(local), Is.True);

                if (action == "deselect")
                {
                    TeamForgeSharedEditorStateScope.SetSingleSelection(null);
                    RequiredMethod("OnSelectionChanged").Invoke(null, null);
                    TeamForgeSharedEditorStateScope.SetSingleSelection(scene.Target);
                }
                else if (action == "lock_denied")
                {
                    var denial = new LockDeniedMessage
                    {
                        type = action, protocolVersion = TeamForgeProtocol.Version,
                        requestId = "initial-request", reason = "locked_by_other_user", lockState = owner,
                    };
                    RequiredMethod("OnTransformMessageReceived").Invoke(null,
                        new object[] { action, TeamForgeProtocol.Serialize(denial) });
                }
                else
                {
                    var release = new LockReleasedMessage
                    {
                        type = "lock_released", protocolVersion = TeamForgeProtocol.Version,
                        sceneId = owner.sceneId, objectId = owner.objectId, reason = action,
                        previousOwnerUserId = owner.ownerUserId, previousOwnerConnectionId = owner.ownerConnectionId,
                    };
                    RequiredMethod("OnTransformMessageReceived").Invoke(null,
                        new object[] { release.type, TeamForgeProtocol.Serialize(release) });
                    Assert.That(TeamForgeTransformSyncService.Locks.TryGet(owner.sceneId, owner.objectId, out _), Is.False);
                }

                Assert.That(Capture(scene.Target).ApproximatelyEquals(local), Is.True);
                Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanKeepLocalTransform, Is.True);
                Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.EqualTo(1));
                Assert.That(TeamForgeTransformSyncService.UseSharedTransformForActiveSelection(out var result), Is.True, result);
                Assert.That(Capture(scene.Target).ApproximatelyEquals(newer), Is.True);
                Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.Zero);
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

        [TestCase(false)]
        [TestCase(true)]
        public void SettlingActiveTransformPreservesAnotherSelectedObjectsPendingMove(bool keepLocal)
        {
            using (var scene = new ConflictScene(includeOther: true))
            {
                var shared = Pose(new Vector3(7, 11, 13));
                var local = Capture(scene.Target);
                scene.ReceiveSnapshot(shared, 4);
                using (TeamForgeTransformSyncService.SuppressSelectionLock())
                {
                    Selection.objects = new UnityEngine.Object[] { scene.Target, scene.Other };
                    if (Selection.activeGameObject != scene.Target)
                        Selection.objects = new UnityEngine.Object[] { scene.Other, scene.Target };
                }
                Assert.That(Selection.activeGameObject, Is.SameAs(scene.Target));
                RequiredMethod("BeginTrackingSelection").Invoke(null, new object[] { false });
                var slots = (System.Collections.IList)RequiredField("SecondaryTargets").GetValue(null);
                Assert.That(slots.Count, Is.EqualTo(1));
                var before = Capture(scene.Other);
                using ((IDisposable)RequiredMethod("FocusOn").Invoke(null, new[] { slots[0] }))
                {
                    Assert.That(RequiredField("_selectedObject").GetValue(null), Is.SameAs(scene.Other));
                    RequiredField("_pendingLockRequestId").SetValue(null, "other-request");
                }
                scene.Other.transform.localPosition = new Vector3(47, 53, 59);
                var moved = Capture(scene.Other);

                string message;
                var resolved = keepLocal
                    ? TeamForgeTransformSyncService.KeepLocalTransformForActiveSelection(out message)
                    : TeamForgeTransformSyncService.UseSharedTransformForActiveSelection(out message);
                Assert.That(resolved, Is.True, message);
                Assert.That(Capture(scene.Target).ApproximatelyEquals(keepLocal ? local : shared), Is.True);
                Assert.That(TeamForgeTransformSyncService.TrackedObjects, Is.EquivalentTo(new[] { scene.Target, scene.Other }));
                Assert.That(Capture(scene.Other).ApproximatelyEquals(moved), Is.True);
                var pending = RequiredMethod("TargetForLockRequest").Invoke(null, new object[] { "other-request" });
                Assert.That(pending, Is.SameAs(slots[0]), "Deferred replies must still identify the moving object.");
                var identity = TeamForgeTransformSyncService.ResolveTransformSelectionIdentity(scene.Other);
                var denial = new LockDeniedMessage
                {
                    type = "lock_denied",
                    protocolVersion = TeamForgeProtocol.Version,
                    requestId = "other-request",
                    reason = "locked_by_other_user",
                    lockState = new TeamForgeLockRecord
                    {
                        sceneId = identity.SceneId,
                        objectId = identity.ObjectId,
                        ownerUserId = "other-peer",
                        ownerConnectionId = "other-connection",
                        ownerDisplayName = "Peer",
                        ownerColor = "#3366FF",
                        expiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
                    },
                };
                RequiredMethod("OnTransformMessageReceived").Invoke(null,
                    new object[] { "lock_denied", TeamForgeProtocol.Serialize(denial) });
                Assert.That(Capture(scene.Other).ApproximatelyEquals(before), Is.True,
                    "A refused move must return to the confirmed pose, not the unsent position.");
                Assert.That(Capture(scene.Target).ApproximatelyEquals(keepLocal ? local : shared), Is.True);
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

            internal GameObject Other { get; }

            internal ConflictScene(bool includeOther = false)
            {
                if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "__TeamForgeTransformConflictChoiceTests");
                _path = $"{Folder}/{Guid.NewGuid():N}.unity";
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Target = new GameObject("Conflict Choice Target");
                SceneManager.MoveGameObjectToScene(Target, scene);
                Target.transform.localPosition = new Vector3(2, 3, 5);
                if (includeOther)
                {
                    Other = new GameObject("Other Selected Target");
                    SceneManager.MoveGameObjectToScene(Other, scene);
                }
                Assert.That(EditorSceneManager.SaveScene(scene, _path), Is.True);
                _sceneId = AssetDatabase.AssetPathToGUID(_path);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(Target, out _objectId), Is.True);
                TeamForgeTransformSyncService.SelectionBaseline.Upsert(_sceneId, _objectId, string.Empty);
                if (includeOther)
                {
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(Other, out var otherId), Is.True);
                    TeamForgeTransformSyncService.SelectionBaseline.Upsert(_sceneId, otherId, string.Empty);
                }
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

            internal void ReceiveMoved(TeamForgeTransformState state, long revision) =>
                TeamForgeTransformSyncService.ApplyHierarchyAuthoritativeState(new[] { new TeamForgeHierarchyState
                    { SceneId = _sceneId, ObjectId = _objectId, Name = Target.name, ParentObjectId = string.Empty, Transform = state, HierarchyRevision = revision } }, _sceneId, null);

            internal void ReceiveSnapshot(TeamForgeTransformState state, long revision, params TeamForgeLockRecord[] locks) =>
                Invoke("HandleTransformSnapshot", JsonUtility.ToJson(new TransformSnapshotMessage
                {
                    type = "transform_snapshot",
                    serverRevision = revision,
                    transforms = new[] { Applied(state, revision) },
                    locks = locks,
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
