using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeHierarchyRecoveryTests
    {
        [TestCase("rename_object", false)]
        [TestCase("rename_object", true)]
        [TestCase("reparent_object", false)]
        [TestCase("reparent_object", true)]
        [TestCase("reorder_sibling", false)]
        [TestCase("reorder_sibling", true)]
        public void DelayedRejectionRestoresItsTargetAndPreservesLaterEditsAndUndo(string kind, bool protocolError)
        {
            using (var scenario = new RecoveryScene())
            {
                var originalTransform = TeamForgeTransformState.Capture(scenario.Target.transform);
                scenario.EditTarget(kind);
                scenario.SetPending(kind);
                scenario.MakeUnrelatedEdit();
                scenario.RejectPending(protocolError);

                scenario.AssertUnrelatedEditPreserved();
                Assert.That(scenario.Target.name, Is.EqualTo(scenario.Original.Name));
                Assert.That(scenario.Target.transform.parent, Is.Null);
                Assert.That(scenario.Target.transform.GetSiblingIndex(), Is.EqualTo(scenario.Original.SiblingIndex));
                Assert.That(originalTransform.ApproximatelyEquals(
                    TeamForgeTransformState.Capture(scenario.Target.transform)), Is.True);
                scenario.AssertUnrelatedEditPreserved();
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);

                // The user must still be able to Undo their unrelated edit.
                using (TeamForgeRemoteApplyScope.Enter()) Undo.PerformUndo();
                Assert.That(scenario.Decoy.transform.localPosition, Is.EqualTo(Vector3.zero));
                Assert.That(scenario.Box.center, Is.EqualTo(Vector3.zero));
            }
        }

        [TestCase("rename_object")]
        [TestCase("reparent_object")]
        [TestCase("reorder_sibling")]
        public void LocalSafetyRefusalAlsoPreservesUnrelatedEdit(string kind)
        {
            using (var scenario = new RecoveryScene())
            {
                scenario.EditTarget(kind);
                scenario.MakeUnrelatedEdit();
                Invoke("RevertUnsafeLocalChange", "Fixture foreign-lock refusal", scenario.SceneId, scenario.TargetId, kind == "reorder_sibling");
                Assert.That(scenario.Target.name, Is.EqualTo(scenario.Original.Name));
                Assert.That(scenario.Target.transform.parent, Is.Null);
                Assert.That(scenario.Target.transform.GetSiblingIndex(), Is.EqualTo(scenario.Original.SiblingIndex));
                scenario.AssertUnrelatedEditPreserved();
            }
        }

        [TestCase("reparent_object", "parent")]
        [TestCase("reorder_sibling", "parent")]
        [TestCase("reparent_object", "target")]
        [TestCase("reorder_sibling", "unlocked")]
        [TestCase("reorder_sibling", "target")]
        [TestCase("reparent_object", "missing-authority")]
        public void ParentEditRefusalPreservesReasonAndUnrelatedWork(string kind, string mode)
        {
            using (var scenario = new RecoveryScene())
            {
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(scenario.Parent, out var parentId), Is.True);
                var original = scenario.Original.Clone();
                if (kind == "reorder_sibling")
                {
                    scenario.Target.transform.SetParent(scenario.Parent.transform, false);
                    scenario.Decoy.transform.SetParent(scenario.Parent.transform, false);
                    original.ParentObjectId = parentId;
                    original.SiblingIndex = 0;
                    original.Transform = TeamForgeTransformState.Capture(scenario.Target.transform);
                    scenario.Registry.Upsert(original);
                    scenario.Target.transform.SetSiblingIndex(1);
                }
                else scenario.EditTarget(kind);

                var current = original.Clone();
                current.ParentObjectId = parentId;
                current.SiblingIndex = scenario.Target.transform.GetSiblingIndex();
                current.Transform = TeamForgeTransformState.Capture(scenario.Target.transform);
                var objects = new Dictionary<string, GameObject>
                {
                    [scenario.SceneId + "\n" + scenario.TargetId] = scenario.Target,
                };
                var locks = new List<TeamForgeLockRecord>();
                if (mode != "unlocked")
                {
                    locks.Add(new TeamForgeLockRecord
                    {
                        sceneId = scenario.SceneId, objectId = parentId,
                        ownerUserId = "fixture-user", ownerConnectionId = "fixture-parent-owner",
                        ownerDisplayName = "Parent owner", ownerColor = "#E57373",
                        expiresAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60000,
                    });
                }
                if (mode == "target")
                {
                    locks.Add(new TeamForgeLockRecord
                    {
                        sceneId = scenario.SceneId, objectId = scenario.TargetId,
                        ownerUserId = "fixture-user", ownerConnectionId = "fixture-target-owner",
                        ownerDisplayName = "Target owner", ownerColor = "#E57373",
                        expiresAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60000,
                    });
                }
                Assert.That(TeamForgeAuthorityView.ReplaceLocks(locks, out var lockError), Is.True, lockError);
                if (mode == "missing-authority") scenario.Registry.Remove(scenario.SceneId, scenario.TargetId, false);
                scenario.MakeUnrelatedEdit();
                // Something else that is not shared yet does not keep it there.
                if (kind == "reorder_sibling" && mode == "target") scenario.Target.name = "Not shared yet";
                var reason = kind == "reparent_object" ? "Reparent was blocked by another editor's parent lock."
                    : "Sibling reorder was blocked by another editor's parent lock.";
                var method = typeof(TeamForgeHierarchySyncService).GetMethod("RejectUnsafeParentEdit", BindingFlags.NonPublic | BindingFlags.Static);
                Assert.That(method, Is.Not.Null);
                var refused = (bool)method.Invoke(null, new object[] { objects, current, reason });
                Assert.That(refused, Is.EqualTo(mode != "unlocked"));
                if (mode == "unlocked")
                {
                    Assert.That(scenario.Target.transform.GetSiblingIndex(), Is.EqualTo(1));
                }
                else
                {
                    Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain(mode == "target" ? "Hierarchy edit is locked by Target owner." : reason));
                    if (mode == "missing-authority")
                    {
                        Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                        Assert.That(scenario.Target.transform.parent, Is.SameAs(scenario.Parent.transform));
                    }
                    else
                    {
                        Assert.That(scenario.Target.transform.parent, Is.EqualTo(kind == "reorder_sibling" ? scenario.Parent.transform : null));
                        Assert.That(scenario.Target.transform.GetSiblingIndex(), Is.EqualTo(original.SiblingIndex));
                    }
                }
                scenario.AssertUnrelatedEditPreserved();
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RejectedReparentRestoresLatestServerTransformInsteadOfOldHierarchyCoordinates(bool switchSelection)
        {
            using (var scenario = new RecoveryScene())
            {
                var latest = new TeamForgeTransformState
                {
                    LocalPosition = new Vector3(17, 19, 23),
                    LocalRotation = Quaternion.Euler(7, 11, 13),
                    LocalScale = new Vector3(2, 3, 4),
                };
                Selection.activeGameObject = scenario.Target;
                scenario.ObserveServerTransform(latest, 2);
                Assert.That(scenario.Registry.TryGet(scenario.SceneId, scenario.TargetId, out var cached), Is.True);
                Assert.That(cached.Transform.ApproximatelyEquals(latest), Is.True,
                    "The recovery cache must observe newer server Transform state before a reparent occurs.");
                scenario.EditTarget("reparent_object");
                scenario.SetPending("reparent_object");
                scenario.MakeUnrelatedEdit(switchSelection);
                scenario.RejectPending(false);

                Assert.That(scenario.Target.transform.parent, Is.Null);
                Assert.That(latest.ApproximatelyEquals(
                    TeamForgeTransformState.Capture(scenario.Target.transform)), Is.True,
                    "Rejected reparent must not restore stale coordinates from the old Hierarchy seed.");
                scenario.AssertUnrelatedEditPreserved(switchSelection ? scenario.Decoy : scenario.Target);
                if (!switchSelection)
                {
                    var confirmed = (TeamForgeTransformState)typeof(TeamForgeTransformSyncService)
                        .GetField("_lastConfirmedState", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
                    Assert.That(confirmed, Is.Not.Null);
                    Assert.That(confirmed.ApproximatelyEquals(latest), Is.True,
                        "Selected Transform recovery must retain the latest server-confirmed coordinates.");
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReceivedReparentAndInversePreserveWorldPoseUnderRotatedScaledParent(bool sourceFirst)
        {
            using (var scenario = new RecoveryScene())
            {
                var parent = scenario.Parent.transform;
                var mover = scenario.Target.transform;
                var twin = scenario.Decoy.transform;
                parent.localPosition = new Vector3(10, 0, 0);
                parent.localRotation = Quaternion.Euler(0, 0, 90);
                parent.localScale = Vector3.one * 2;
                mover.SetParent(parent, false);
                mover.localPosition = Vector3.right;
                mover.localRotation = Quaternion.identity;
                mover.localScale = Vector3.one * 0.5f;
                twin.SetParent(parent, false);
                twin.name = mover.name;
                twin.localPosition = new Vector3(3, 5, 7);
                var twinPose = TeamForgeTransformState.Capture(twin);
                var expectedWorld = new Vector3(10, 2, 0);
                var expectedRotation = Quaternion.Euler(0, 0, 90);
                Assert.That(EditorSceneManager.SaveScene(mover.gameObject.scene), Is.True);
                var path = mover.gameObject.scene.path;
                var parentId = CollaborativeId(parent.gameObject);
                var twinId = CollaborativeId(twin.gameObject);
                Assert.That(scenario.Registry.TryGet(scenario.SceneId, parentId, out var parentRow), Is.True);
                Assert.That(scenario.Registry.TryGet(scenario.SceneId, twinId, out var twinRow), Is.True);
                parentRow.Transform = TeamForgeTransformState.Capture(parent);
                parentRow.SiblingIndex = parent.GetSiblingIndex();
                scenario.Registry.Upsert(parentRow);
                twinRow.ParentObjectId = parentId;
                twinRow.Name = twin.name;
                twinRow.Transform = twinPose.Clone();
                twinRow.SiblingIndex = 1;
                scenario.Registry.Upsert(twinRow);
                var nested = scenario.Original.Clone();
                nested.ParentObjectId = parentId;
                nested.SiblingIndex = 0;
                nested.Transform = TeamForgeTransformState.Capture(mover);
                scenario.Registry.Upsert(nested);
                var root = nested.Clone();
                root.ParentObjectId = string.Empty;
                root.SiblingIndex = 1;
                root.Transform = new TeamForgeTransformState
                {
                    LocalPosition = expectedWorld, LocalRotation = expectedRotation, LocalScale = Vector3.one,
                };
                var apply = typeof(TeamForgeHierarchySyncService).GetMethod("ApplyRemoteAppliedMessage",
                    BindingFlags.NonPublic | BindingFlags.Static);
                Assert.That(apply, Is.Not.Null);
                // Exercise the receiving placement path, not local Undo or a
                // fabricated second live connection. Durable recovery is tested separately.
                var capability = typeof(TeamForgeConnectionService).GetField(
                    "<HierarchyReparentRecoveryAvailable>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static);
                Assert.That(capability, Is.Not.Null);
                var previous = capability.GetValue(null);
                try
                {
                    capability.SetValue(null, false);
                    for (var index = 0; index < 4; index++)
                    {
                        var detached = index % 2 == 0;
                        var row = (detached ? root : nested).Clone();
                        row.HierarchyRevision = index + 2;
                        var sibling = twinRow.Clone();
                        sibling.SiblingIndex = detached ? 0 : 1;
                        sibling.HierarchyRevision = row.HierarchyRevision;
                        var changed = sourceFirst && detached
                            ? new List<TeamForgeHierarchyState> { sibling, row }
                            : new List<TeamForgeHierarchyState> { row, sibling };
                        var args = new object[] { new HierarchyAppliedMessage
                        {
                            sceneId = scenario.SceneId, objectId = row.ObjectId, kind = "reparent_object",
                            deletedObjectIds = Array.Empty<string>(), baseRevision = row.HierarchyRevision - 1,
                            serverRevision = row.HierarchyRevision,
                        }, changed, null };
                        Assert.That((bool)apply.Invoke(null, args), Is.True, (string)args[2]);
                        scenario.Registry.Upsert(row);
                        scenario.Registry.Upsert(sibling);
                        Assert.That(mover.parent, Is.EqualTo(detached ? null : parent));
                        Assert.That(mover.GetSiblingIndex(), Is.EqualTo(row.SiblingIndex));
                        Assert.That(TeamForgeTransformState.Capture(mover).ApproximatelyEquals(row.Transform), Is.True);
                        Assert.That(Vector3.Distance(mover.position, expectedWorld), Is.LessThan(0.0001f));
                        Assert.That(Quaternion.Angle(mover.rotation, expectedRotation), Is.LessThan(0.01f));
                        Assert.That(Vector3.Distance(mover.lossyScale, Vector3.one), Is.LessThan(0.0001f));
                        Assert.That(twin.parent, Is.SameAs(parent));
                        Assert.That(twin.GetSiblingIndex(), Is.EqualTo(sibling.SiblingIndex));
                        Assert.That(TeamForgeTransformState.Capture(twin).ApproximatelyEquals(twinPose), Is.True);
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(row.ObjectId, out var live), Is.True);
                        Assert.That(live, Is.SameAs(mover.gameObject));
                    }
                    Assert.That(EditorSceneManager.SaveScene(mover.gameObject.scene), Is.True);
                    EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(nested.ObjectId, out var reopened), Is.True);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(twinId, out var reopenedTwin), Is.True);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(parentId, out var reopenedParent), Is.True);
                    Assert.That(reopened.transform.parent, Is.SameAs(reopenedParent.transform));
                    Assert.That(reopened.transform.GetSiblingIndex(), Is.Zero);
                    Assert.That(TeamForgeTransformState.Capture(reopened.transform).ApproximatelyEquals(nested.Transform), Is.True);
                    Assert.That(Vector3.Distance(reopened.transform.position, expectedWorld), Is.LessThan(0.0001f));
                    Assert.That(Quaternion.Angle(reopened.transform.rotation, expectedRotation), Is.LessThan(0.01f));
                    Assert.That(Vector3.Distance(reopened.transform.lossyScale, Vector3.one), Is.LessThan(0.0001f));
                    Assert.That(reopenedTwin.name, Is.EqualTo(reopened.name));
                    Assert.That(reopenedTwin.transform.parent, Is.SameAs(reopenedParent.transform));
                    Assert.That(reopenedTwin.transform.GetSiblingIndex(), Is.EqualTo(1));
                    Assert.That(TeamForgeTransformState.Capture(reopenedTwin.transform).ApproximatelyEquals(twinPose), Is.True);
                }
                finally { capability.SetValue(null, previous); }
            }
        }

        [TestCase(false, "none", true)]
        [TestCase(false, "remote", true)]
        [TestCase(true, "none", true)]
        [TestCase(false, "none", false)]
        [TestCase(false, "native", false)]
        [TestCase(false, "remote", false)]
        [TestCase(true, "none", false)]
        [TestCase(true, "native", false)]
        [TestCase(true, "remote", false)]
        public void ReceivedReparentPreservesUnrelatedNativeUndoAndRedo(bool detach, string delivery, bool completeUndo)
        {
            ExerciseIndependentUndo(detach, delivery, completeUndo, false);
        }

        [Test]
        public void CompleteObjectUndoRootOrderLimitationMatchesNativeControl()
        {
            // Unity's full-object Undo restores root order as well as position.
            // Actual 6.3 LTS native-only and receiving fixtures both reproduced
            // the drift after moving a different object to the root tail.
            // This is a characterization, NOT proof the resulting order is
            // collaboration-safe. Ordinary RecordObject tests above remain strict.
            var native = ExerciseIndependentUndo(true, "native", true, true);
            var remote = ExerciseIndependentUndo(true, "remote", true, true);
            Assert.That(native, Has.Length.EqualTo(3));
            Assert.That(native[0], Is.EqualTo("parent,twin,independent,mover"));
            Assert.That(native[1], Is.EqualTo("parent,twin,mover,independent"));
            Assert.That(remote, Is.EqualTo(native),
                "The full-object remote path must not add any divergence beyond the measured Unity behavior.");
        }

        private static string[] ExerciseIndependentUndo(bool detach, string delivery, bool completeUndo, bool characterizeRootOrder)
        {
            using (var scenario = new RecoveryScene())
            {
                var mover = scenario.Target.transform;
                var parent = scenario.Parent.transform;
                var twin = scenario.Decoy.transform;
                twin.name = mover.name;
                twin.localPosition = new Vector3(7, 11, 13);
                var unrelated = new GameObject("Independent local Undo target");
                parent.SetSiblingIndex(0);
                twin.SetSiblingIndex(1);
                unrelated.transform.SetSiblingIndex(2);
                mover.SetSiblingIndex(3);
                if (detach) mover.SetParent(parent, true);
                Assert.That(EditorSceneManager.SaveScene(mover.gameObject.scene), Is.True);
                var independentRow = scenario.RegisterExtraObject(unrelated);
                var parentId = CollaborativeId(parent.gameObject);
                var twinId = CollaborativeId(twin.gameObject);
                foreach (var transform in new[] { parent, twin, mover })
                {
                    Assert.That(scenario.Registry.TryGet(scenario.SceneId,
                        CollaborativeId(transform.gameObject), out var row), Is.True);
                    row.Name = transform.name;
                    row.ParentObjectId = transform.parent == null ? string.Empty : parentId;
                    row.SiblingIndex = transform.GetSiblingIndex();
                    row.Transform = TeamForgeTransformState.Capture(transform);
                    scenario.Registry.Upsert(row);
                }
                Assert.That(independentRow.SiblingIndex, Is.EqualTo(2));
                Assert.That(scenario.Registry.TryGet(scenario.SceneId, scenario.TargetId, out var before), Is.True);
                var accepted = before.Clone();
                accepted.ParentObjectId = detach ? string.Empty : parentId;
                accepted.SiblingIndex = detach ? 3 : 0;
                var world = mover.position;
                accepted.Transform = before.Transform.Clone();
                accepted.Transform.LocalPosition = detach ? world : parent.InverseTransformPoint(world);
                accepted.HierarchyRevision = 2;
                var twinPose = TeamForgeTransformState.Capture(twin);
                var original = unrelated.transform.localPosition;
                var edited = original + new Vector3(3, 5, 7);
                // Select before recording the edit: Unity can record a selection
                // group separately from the Transform edit. The no-receipt
                // variants prove the native Undo baseline by the same procedure.
                Selection.activeGameObject = unrelated;
                Undo.IncrementCurrentGroup();
                Undo.SetCurrentGroupName("Independent local edit");
                if (completeUndo) Undo.RegisterCompleteObjectUndo(unrelated.transform, "Independent local edit");
                else Undo.RecordObject(unrelated.transform, "Independent local edit");
                unrelated.transform.localPosition = edited;
                Undo.FlushUndoRecordObjects();

                var apply = typeof(TeamForgeHierarchySyncService).GetMethod("ApplyRemoteAppliedMessage",
                    BindingFlags.NonPublic | BindingFlags.Static);
                Assert.That(apply, Is.Not.Null);
                var capability = typeof(TeamForgeConnectionService).GetField(
                    "<HierarchyReparentRecoveryAvailable>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static);
                Assert.That(capability, Is.Not.Null);
                var previous = capability.GetValue(null);
                try
                {
                    capability.SetValue(null, false);
                    var args = new object[] { new HierarchyAppliedMessage
                    {
                        sceneId = scenario.SceneId, objectId = scenario.TargetId, kind = "reparent_object",
                        deletedObjectIds = Array.Empty<string>(), baseRevision = 1, serverRevision = 2,
                    }, new List<TeamForgeHierarchyState> { accepted }, null };
                    string RootOrder()
                    {
                        var roots = mover.gameObject.scene.GetRootGameObjects();
                        var labels = new List<string>();
                        foreach (var sceneRoot in roots)
                        {
                            var tr = sceneRoot.transform;
                            labels.Add(tr == mover ? "mover" : tr == twin ? "twin" :
                                tr == parent ? "parent" : sceneRoot == unrelated ? "independent" : "unexpected");
                        }
                        return string.Join(",", labels);
                    }
                    var orderBefore = RootOrder();
                    if (delivery == "remote")
                    {
                        Assert.That((bool)apply.Invoke(null, args), Is.True, (string)args[2]);
                        scenario.Registry.Upsert(accepted);
                    }
                    else if (delivery == "native")
                    {
                        // Native control uses the same affected-object history
                        // invalidation and placement writes, without the receipt.
                        using (TeamForgeRemoteApplyScope.Enter())
                        {
                            Undo.ClearUndo(mover);
                            Undo.ClearUndo(mover.gameObject);
                            mover.SetParent(detach ? null : parent, false);
                            accepted.Transform.WritePose(mover);
                            mover.SetSiblingIndex(accepted.SiblingIndex);
                            EditorSceneManager.MarkSceneDirty(mover.gameObject.scene);
                        }
                    }
                    var orderAfter = RootOrder();
                    var receive = delivery != "none";
                    var settled = receive ? accepted : before;
                    var settledParent = (detach != receive) ? parent : null;
                    // Do not clear or seed the Undo history after the remote move.
                    var directions = new List<bool>();
                    var rootOrders = new List<string>();
                    void Observe(in UndoRedoInfo info) => directions.Add(info.isRedo);
                    Undo.undoRedoEvent += Observe;
                    try
                    {
                        for (var step = 0; step < 3; step++)
                        {
                            if (step == 1) using (TeamForgeRemoteApplyScope.Enter()) Undo.PerformUndo();
                            if (step == 2) using (TeamForgeRemoteApplyScope.Enter()) Undo.PerformRedo();
                            Assert.That(unrelated.transform.localPosition, Is.EqualTo(step == 1 ? original : edited),
                                $"step={step}, receive={receive}, group={Undo.GetCurrentGroup()}, name={Undo.GetCurrentGroupName()}, events={string.Join(",", directions)}");
                            Assert.That(Selection.activeGameObject, Is.SameAs(unrelated));
                            Assert.That(mover.parent, Is.SameAs(settledParent));
                            var order = RootOrder();
                            rootOrders.Add(order);
                            if (!characterizeRootOrder || step == 0)
                                Assert.That(mover.GetSiblingIndex(), Is.EqualTo(settled.SiblingIndex),
                                    $"step={step}, delivery={delivery}, completeUndo={completeUndo}, before={orderBefore}, after={orderAfter}, now={order}");
                            else
                            {
                                // Record native order after Undo/Redo without
                                // treating that order drift as intended sharing.
                                Assert.That(order.Split(','), Is.EquivalentTo(new[] { "parent", "twin", "independent", "mover" }));
                            }
                            Assert.That(TeamForgeTransformState.Capture(mover).ApproximatelyEquals(settled.Transform), Is.True);
                            Assert.That(Vector3.Distance(mover.position, world), Is.LessThan(0.0001f));
                            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(scenario.TargetId, out var live), Is.True);
                            Assert.That(live, Is.SameAs(mover.gameObject));
                            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(twinId, out var liveTwin), Is.True);
                            Assert.That(liveTwin, Is.SameAs(twin.gameObject));
                            Assert.That(twin.name, Is.EqualTo(mover.name));
                            Assert.That(twin.parent, Is.Null);
                            Assert.That(twin.GetSiblingIndex(), Is.EqualTo(1));
                            if (!characterizeRootOrder || step == 0)
                                Assert.That(unrelated.transform.GetSiblingIndex(), Is.EqualTo(2),
                                    $"step={step}, delivery={delivery}, completeUndo={completeUndo}, before={orderBefore}, after={orderAfter}, now={order}");
                            Assert.That(TeamForgeTransformState.Capture(twin).ApproximatelyEquals(twinPose), Is.True);
                        }
                        Assert.That(directions, Is.EqualTo(new[] { false, true }));
                        return rootOrders.ToArray();
                    }
                    finally { Undo.undoRedoEvent -= Observe; }
                }
                finally
                {
                    capability.SetValue(null, previous);
                    Undo.ClearUndo(unrelated.transform);
                }
            }
        }

        [Test]
        public void CyclicLocalParentRefusesRecoveryWithoutChangingObjects()
        {
            using (var scenario = new RecoveryScene())
            {
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(scenario.Parent, out var parentId), Is.True);
                var state = scenario.Original.Clone();
                state.ParentObjectId = parentId;
                scenario.Registry.Upsert(state);
                scenario.Parent.transform.SetParent(scenario.Target.transform, true);
                scenario.SetPending("reparent_object");
                scenario.MakeUnrelatedEdit();
                scenario.RejectPending(false);
                Assert.That(scenario.Target.transform.parent, Is.Null);
                Assert.That(scenario.Parent.transform.parent, Is.SameAs(scenario.Target.transform));
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                scenario.AssertUnrelatedEditPreserved();
            }
        }

        [Test]
        public void ForeignSceneTargetRefusesRecoveryWithoutMovingItBackOrUndoingNeighbors()
        {
            using (var scenario = new RecoveryScene())
            {
                var foreign = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                SceneManager.MoveGameObjectToScene(scenario.Target, foreign);
                scenario.SetPending("rename_object");
                scenario.MakeUnrelatedEdit();
                scenario.RejectPending(false);
                Assert.That(scenario.Target.scene, Is.EqualTo(foreign));
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                scenario.AssertUnrelatedEditPreserved();
            }
        }

        [Test]
        public void RejectedRenameOfASavedPrefabInstanceRestoresItsSharedName()
        {
            var prefabPath = $"Assets/__TeamForgeHierarchyRecoveryTests/{Guid.NewGuid():N}.prefab";
            try
            {
                using (var scenario = new RecoveryScene())
                {
                    var asset = PrefabUtility.SaveAsPrefabAsset(scenario.Parent, prefabPath);
                    Assert.That(asset, Is.Not.Null);
                    var instance = (GameObject)PrefabUtility.InstantiatePrefab(asset, scenario.Target.scene);
                    Assert.That(EditorSceneManager.SaveScene(scenario.Target.scene), Is.True);
                    var state = scenario.RegisterExtraObject(instance);
                    instance.name = "Rejected Prefab rename";
                    scenario.SetPending("rename_object", state.ObjectId);
                    scenario.MakeUnrelatedEdit();
                    scenario.RejectPending(false);
                    Assert.That(instance.name, Is.EqualTo(state.Name),
                        "A Prefab instance's name is an ordinary override, so a rejected rename restores the shared one.");
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True);
                    scenario.AssertUnrelatedEditPreserved();
                }
            }
            finally
            {
                DeletePrefabFixture(prefabPath);
            }
        }

        [Test]
        public void OnlyTheOutermostRootOfASavedPrefabInstanceMayChangePlace()
        {
            var prefabPath = $"Assets/__TeamForgeHierarchyRecoveryTests/{Guid.NewGuid():N}.prefab";
            try
            {
                using (var scenario = new RecoveryScene())
                {
                    var child = new GameObject("Prefab Child");
                    child.transform.SetParent(scenario.Parent.transform, false);
                    var asset = PrefabUtility.SaveAsPrefabAsset(scenario.Parent, prefabPath);
                    Assert.That(asset, Is.Not.Null);
                    var instance = (GameObject)PrefabUtility.InstantiatePrefab(asset, scenario.Target.scene);
                    var inner = instance.transform.GetChild(0).gameObject;
                    Assert.That(EditorSceneManager.SaveScene(scenario.Target.scene), Is.True);

                    Assert.That(TeamForgeHierarchySyncService.HasPrefabDefinedPlacement(instance), Is.False);
                    Assert.That(TeamForgeHierarchySyncService.HasPrefabDefinedPlacement(inner), Is.True);
                    Assert.That(TeamForgeHierarchySyncService.HasPrefabDefinedPlacement(scenario.Target), Is.False);
                    Assert.That(TeamForgeHierarchySyncService.IsPrefabModeObject(instance), Is.False);
                    Assert.That(TeamForgeHierarchySyncService.IsPrefabModeObject(inner), Is.False);

                    var instanceState = scenario.RegisterExtraObject(instance);
                    var innerState = scenario.RegisterExtraObject(inner);
                    innerState.ParentObjectId = instanceState.ObjectId;
                    innerState.SiblingIndex = 0;
                    var objects = new Dictionary<string, GameObject>(StringComparer.Ordinal)
                    {
                        [scenario.SceneId + "\n" + instanceState.ObjectId] = instance,
                        [scenario.SceneId + "\n" + innerState.ObjectId] = inner,
                    };
                    Assert.That(ValidateEditableTarget(objects, instanceState, true, out _), Is.True,
                        "The instance root can be moved, reordered or deleted like any object.");
                    Assert.That(ValidateEditableTarget(objects, innerState, false, out _), Is.True,
                        "Any object in the instance can take a name, active state or settings override.");
                    Assert.That(ValidateEditableTarget(objects, innerState, true, out var placementError), Is.False);
                    Assert.That(placementError, Does.Contain("Prefab"));
                }
            }
            finally
            {
                DeletePrefabFixture(prefabPath);
            }
        }

        [Test]
        public void RemoteRenameInsideAPrefabInstanceIsRecordedButARemoteReparentIsRefused()
        {
            var prefabPath = $"Assets/__TeamForgeHierarchyRecoveryTests/{Guid.NewGuid():N}.prefab";
            try
            {
                using (var scenario = new RecoveryScene())
                {
                    var child = new GameObject("Prefab Child");
                    child.transform.SetParent(scenario.Parent.transform, false);
                    var asset = PrefabUtility.SaveAsPrefabAsset(scenario.Parent, prefabPath);
                    Assert.That(asset, Is.Not.Null);
                    var instance = (GameObject)PrefabUtility.InstantiatePrefab(asset, scenario.Target.scene);
                    var inner = instance.transform.GetChild(0).gameObject;
                    Assert.That(EditorSceneManager.SaveScene(scenario.Target.scene), Is.True);
                    var instanceState = scenario.RegisterExtraObject(instance);
                    var renamed = scenario.RegisterExtraObject(inner).Clone();
                    renamed.ParentObjectId = instanceState.ObjectId;
                    renamed.SiblingIndex = 0;
                    renamed.Name = "Shared inner name";

                    Assert.That(EnsureAndApplyObject(renamed, out var applyError), Is.True, applyError);
                    Assert.That(inner.name, Is.EqualTo("Shared inner name"));
                    var source = PrefabUtility.GetCorrespondingObjectFromSource(inner);
                    Assert.That(Array.Exists(PrefabUtility.GetPropertyModifications(instance), modification =>
                        modification.target == source && modification.propertyPath == "m_Name" &&
                        modification.value == "Shared inner name"), Is.True,
                        "The remote name must be saved as a Prefab override, not lost on the next Prefab refresh.");

                    var moved = renamed.Clone();
                    moved.ParentObjectId = scenario.TargetId;
                    Assert.That(EnsureAndApplyObject(moved, out var moveError), Is.False);
                    Assert.That(moveError, Does.Contain("Prefab"));
                    Assert.That(inner.transform.parent, Is.SameAs(instance.transform));
                }
            }
            finally
            {
                DeletePrefabFixture(prefabPath);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CatchUpDeletionOfAWholeSavedPrefabInstanceWorksInEitherOrder(bool innerFirst)
        {
            WithSavedPrefabInstance((scenario, instance, inner) =>
            {
                var rows = new[] { Tombstone(scenario, instance), Tombstone(scenario, inner) };
                if (innerFirst) Array.Reverse(rows);
                Assert.That(ApplyTombstones(rows, out var error), Is.True, error);
                Assert.That(instance == null, Is.True, "The whole instance is removed once, from its root.");
                Assert.That(inner == null, Is.True);
            });
        }

        [Test]
        public void CatchUpDeletionOfOnlyAnObjectInsideAPrefabInstanceIsRefusedBeforeAnythingIsRemoved()
        {
            WithSavedPrefabInstance((scenario, instance, inner) =>
            {
                var plain = new GameObject("Plain deletion");
                SceneManager.MoveGameObjectToScene(plain, scenario.Target.scene);
                Assert.That(ApplyTombstones(new[] { Tombstone(scenario, plain), Tombstone(scenario, inner) }, out var error), Is.False);
                Assert.That(error, Does.Contain("Prefab instance"));
                Assert.That(plain != null && inner != null && instance != null, Is.True,
                    "A refused deletion must not leave the Scene half applied.");
            });
        }

        [Test]
        public void NativeDeletionCheckAcceptsOnlyAWholeCoveredPrefabInstance()
        {
            WithSavedPrefabInstance((scenario, instance, inner) =>
            {
                var ids = new HashSet<string>(StringComparer.Ordinal) { CollaborativeId(instance), CollaborativeId(inner) };
                Assert.That(ValidateNativeDeletion(instance, ids, out var wholeError), Is.True, wholeError);
                Assert.That(ValidateNativeDeletion(inner, ids, out var coveredError), Is.True, coveredError);
                Assert.That(ValidateNativeDeletion(inner, new HashSet<string>(StringComparer.Ordinal) { CollaborativeId(inner) },
                    out var innerOnlyError), Is.False);
                Assert.That(innerOnlyError, Does.Contain("Prefab instance"));

                var localAddition = new GameObject("Local addition");
                localAddition.transform.SetParent(instance.transform, false);
                Assert.That(ValidateNativeDeletion(instance, ids, out var localError), Is.False,
                    "An object added only locally under the instance is not part of the shared deletion.");
                Assert.That(localError, Does.Contain("outside the committed subtree"));
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PrefabDeletionPreservesLocalOnlyDescendantsWithoutPrimitiveCapability(bool live)
        {
            var capability = typeof(TeamForgeConnectionService).GetField(
                "<PrimitiveTemplateSyncAvailable>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(capability, Is.Not.Null);
            var previous = capability.GetValue(null);
            try
            {
                capability.SetValue(null, false);
                WithSavedPrefabInstance((scenario, instance, inner) =>
                {
                    var rows = new[] { Tombstone(scenario, inner), Tombstone(scenario, instance) };
                    var local = new GameObject("Unpublished Prefab addition");
                    local.transform.SetParent(instance.transform, false);
                    var accepted = ApplyDeletion(scenario, live, rows, out var error);
                    if (live)
                    {
                        Assert.That(accepted, Is.True, error);
                        Assert.That(instance == null && local != null && local.transform.parent == null, Is.True);
                        return;
                    }
                    Assert.That(accepted, Is.False);
                    Assert.That(error, Does.Contain("outside the committed subtree"));
                    Assert.That(instance != null && inner != null && local != null, Is.True);
                    Assert.That(scenario.Decoy != null, Is.True);

                    UnityEngine.Object.DestroyImmediate(local);
                    Assert.That(ApplyDeletion(scenario, live, rows, out error), Is.True, error);
                    Assert.That(instance == null && inner == null, Is.True);
                    Assert.That(scenario.Decoy != null, Is.True);
                });
            }
            finally
            {
                capability.SetValue(null, previous);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PlainParentDeletionPreservesAnUnpublishedPrefabMove(bool live)
        {
            var capability = typeof(TeamForgeConnectionService).GetField(
                "<PrimitiveTemplateSyncAvailable>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(capability, Is.Not.Null);
            var previous = capability.GetValue(null);
            try
            {
                capability.SetValue(null, false);
                WithSavedPrefabInstance((scenario, instance, inner) =>
                {
                    // A local, not-yet-shared move places an existing Prefab
                    // under an ordinary shared Scene root. Neither Prefab ID is deleted.
                    instance.transform.SetParent(scenario.Target.transform, false);
                    scenario.Decoy.transform.SetParent(scenario.Target.transform, false);
                    var rows = new[] { Tombstone(scenario, scenario.Target), Tombstone(scenario, scenario.Decoy) };
                    if (!live) Array.Reverse(rows);
                    var accepted = ApplyDeletion(scenario, live, rows, out var error);
                    if (live)
                    {
                        Assert.That(accepted, Is.True, error);
                        Assert.That(scenario.Target == null && scenario.Decoy == null && inner != null && instance.transform.parent == null, Is.True);
                        return;
                    }
                    Assert.That(accepted, Is.False);
                    Assert.That(error, Does.Contain("outside the committed subtree"));
                    Assert.That(scenario.Decoy != null && scenario.Target != null && instance != null && inner != null, Is.True);
                    Assert.That(instance.transform.parent, Is.SameAs(scenario.Target.transform));

                    // Preserve the local work, then retry the same authoritative deletion.
                    instance.transform.SetParent(null, false);
                    Assert.That(ApplyDeletion(scenario, live, rows, out error), Is.True, error);
                    Assert.That(scenario.Decoy == null && scenario.Target == null, Is.True);
                    Assert.That(instance != null && inner != null, Is.True);
                });
            }
            finally { capability.SetValue(null, previous); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PlainParentDeletionPreservesALocalOnlyChild(bool live)
        {
            using (var scenario = new RecoveryScene())
            {
                var localChild = new GameObject("Unpublished child");
                localChild.transform.SetParent(scenario.Target.transform, false);
                scenario.Decoy.transform.SetParent(scenario.Target.transform, false);
                var rows = new[] { Tombstone(scenario, scenario.Target), Tombstone(scenario, scenario.Decoy) };
                if (!live) Array.Reverse(rows);
                var accepted = ApplyDeletion(scenario, live, rows, out var error);
                if (live)
                {
                    Assert.That(accepted, Is.True, error);
                    Assert.That(scenario.Target == null && scenario.Decoy == null && localChild != null && localChild.transform.parent == null, Is.True);
                    return;
                }
                Assert.That(accepted, Is.False);
                Assert.That(error, Does.Contain("outside the committed subtree"));
                Assert.That(scenario.Target != null && scenario.Decoy != null && localChild != null, Is.True);

                localChild.transform.SetParent(null, false);
                Assert.That(ApplyDeletion(scenario, live, rows, out error), Is.True, error);
                Assert.That(scenario.Target == null && scenario.Decoy == null, Is.True);
                Assert.That(localChild != null, Is.True);
            }
        }

        private static bool ApplyDeletion(RecoveryScene scenario, bool live, TeamForgeHierarchyTombstoneRecord[] deleted, out string applyError)
        {
            if (!live) return ApplyTombstones(deleted, out applyError);
            var method = typeof(TeamForgeHierarchySyncService).GetMethod("ApplyRemoteAppliedMessage",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(method, Is.Not.Null);
            var message = new HierarchyAppliedMessage
            {
                sceneId = scenario.SceneId, kind = "delete_object",
                deletedObjectIds = Array.ConvertAll(deleted, row => row.objectId),
                componentTopologyChanged = false,
            };
            var args = new object[] { message, new List<TeamForgeHierarchyState>(), null };
            var result = (bool)method.Invoke(null, args);
            applyError = (string)args[2];
            return result;
        }

        private static void WithSavedPrefabInstance(Action<RecoveryScene, GameObject, GameObject> body)
        {
            var prefabPath = $"Assets/__TeamForgeHierarchyRecoveryTests/{Guid.NewGuid():N}.prefab";
            try
            {
                using (var scenario = new RecoveryScene())
                {
                    var child = new GameObject("Prefab Child");
                    child.transform.SetParent(scenario.Parent.transform, false);
                    var asset = PrefabUtility.SaveAsPrefabAsset(scenario.Parent, prefabPath);
                    Assert.That(asset, Is.Not.Null);
                    var instance = (GameObject)PrefabUtility.InstantiatePrefab(asset, scenario.Target.scene);
                    var inner = instance.transform.GetChild(0).gameObject;
                    Assert.That(EditorSceneManager.SaveScene(scenario.Target.scene), Is.True);
                    body(scenario, instance, inner);
                }
            }
            finally
            {
                DeletePrefabFixture(prefabPath);
            }
        }

        private static string CollaborativeId(GameObject target)
        {
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(target, out var id), Is.True);
            return id;
        }

        private static TeamForgeHierarchyTombstoneRecord Tombstone(RecoveryScene scenario, GameObject target) =>
            new TeamForgeHierarchyTombstoneRecord
            {
                sceneId = scenario.SceneId, objectId = CollaborativeId(target), deletedRevision = 2,
                deletedByUserId = "fixture-remote", serverTimestampUnixMs = 1,
            };

        private static bool ApplyTombstones(TeamForgeHierarchyTombstoneRecord[] rows, out string error)
        {
            var method = typeof(TeamForgeHierarchySyncService).GetMethod("TryApplyAuthoritativeTombstones", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(method, Is.Not.Null);
            var args = new object[] { rows, null };
            bool result;
            using (TeamForgeRemoteApplyScope.Enter()) result = (bool)method.Invoke(null, args);
            error = (string)args[1];
            return result;
        }

        private static bool ValidateNativeDeletion(GameObject owner, HashSet<string> ids, out string error)
        {
            var method = typeof(TeamForgeHierarchySyncService).GetMethod("ValidateNativeDeletion", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(method, Is.Not.Null);
            var args = new object[] { owner, ids, null };
            var result = (bool)method.Invoke(null, args);
            error = (string)args[2];
            return result;
        }

        private static bool ValidateEditableTarget(Dictionary<string, GameObject> objects, TeamForgeHierarchyState state,
            bool changesPlacement, out string error)
        {
            var method = typeof(TeamForgeHierarchySyncService).GetMethod("ValidateEditableTarget", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(method, Is.Not.Null);
            var args = new object[] { objects, state, changesPlacement, null };
            var result = (bool)method.Invoke(null, args);
            error = (string)args[3];
            return result;
        }

        private static bool EnsureAndApplyObject(TeamForgeHierarchyState state, out string error)
        {
            var method = typeof(TeamForgeHierarchySyncService).GetMethod("EnsureAndApplyObject", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(method, Is.Not.Null);
            var args = new object[] { state, null, null, false };
            var result = (bool)method.Invoke(null, args);
            error = (string)args[2];
            return result;
        }

        private static void DeletePrefabFixture(string prefabPath)
        {
            AssetDatabase.DeleteAsset(prefabPath);
            const string folder = "Assets/__TeamForgeHierarchyRecoveryTests";
            if (AssetDatabase.IsValidFolder(folder) && AssetDatabase.FindAssets(string.Empty, new[] { folder }).Length == 0)
                AssetDatabase.DeleteAsset(folder);
        }

        [TestCase("delete_object")]
        [TestCase("create_object")]
        public void DestructiveOrUnverifiedRejectionPreservesLocalDataAndPausesHierarchy(string kind)
        {
            using (var scenario = new RecoveryScene())
            {
                if (kind == "delete_object")
                {
                    Undo.IncrementCurrentGroup();
                    Undo.DestroyObjectImmediate(scenario.Target);
                }
                else
                {
                    scenario.Registry.Remove(scenario.SceneId, scenario.TargetId, false);
                }
                scenario.SetPending(kind);
                scenario.MakeUnrelatedEdit();
                scenario.RejectPending(false);

                scenario.AssertUnrelatedEditPreserved();
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False,
                    "Unsafe recovery must pause instead of publishing the unresolved local Scene again.");
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("reconnect"));
                if (kind == "delete_object") Assert.That(scenario.Target == null, Is.True);
                else Assert.That(scenario.Target, Is.Not.Null);

                Invoke("Update");
                scenario.AssertUnrelatedEditPreserved();
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SavedDeletionCapacityRefusalStopsWithoutAutomaticReconnectOrUnrelatedUndo(bool protocolError)
        {
            using (var scenario = new RecoveryScene())
            {
                var service = typeof(TeamForgeHierarchySyncService);
                const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
                var names = new[] { "_isPauseFinal", "_pausePreservesKnownBaseline", "_rejoinAfterPauseAt", "<IsStopped>k__BackingField", "_recoveryBlocked", "_receivedSnapshot" };
                var oldValues = Array.ConvertAll(names, name => service.GetField(name, flags).GetValue(null));
                var shared = service.GetNestedType("LastShared", BindingFlags.NonPublic);
                var baselineRows = (Dictionary<string, TeamForgeHierarchyState>)shared.GetField("Rows", flags).GetValue(null);
                var baselineScenes = (HashSet<string>)shared.GetField("SceneIds", flags).GetValue(null);
                var baselineDeleting = (HashSet<string>)shared.GetField("OwnDeletions", flags).GetValue(null);
                var baselineCreating = (HashSet<string>)shared.GetField("OwnCreation", flags).GetValue(null);
                var baselineEditing = (Dictionary<string, HierarchyOperationMessage>)shared.GetField("OwnEdits", flags).GetValue(null);
                var oldRows = new Dictionary<string, TeamForgeHierarchyState>(baselineRows);
                var oldScenes = new HashSet<string>(baselineScenes);
                var oldDeleting = new HashSet<string>(baselineDeleting);
                var oldCreating = new HashSet<string>(baselineCreating);
                var oldEditing = new Dictionary<string, HierarchyOperationMessage>(baselineEditing);
                var holds = (System.Collections.IDictionary)service.GetField("DeletionHistoryHolds", flags).GetValue(null);
                var oldHolds = new List<System.Collections.DictionaryEntry>();
                foreach (System.Collections.DictionaryEntry entry in holds) oldHolds.Add(entry);
                try
                {
                    holds.Clear();
                    baselineRows.Clear(); baselineScenes.Clear();
                    baselineDeleting.Clear(); baselineCreating.Clear(); baselineEditing.Clear();
                    SetField("_isPauseFinal", false);
                    SetField("_pausePreservesKnownBaseline", false);
                    SetField("_recoveryBlocked", false);
                    SetField("_receivedSnapshot", true);
                    SetField("_rejoinAfterPauseAt", 0d);
                    Invoke("SetStopped", false);
                    var child = new GameObject("Saved child");
                    child.transform.SetParent(scenario.Target.transform, false);
                    Assert.That(EditorSceneManager.SaveScene(scenario.Target.scene), Is.True);
                    var childRow = scenario.RegisterExtraObject(child);
                    childRow.ParentObjectId = scenario.TargetId;
                    scenario.Registry.Upsert(childRow);
                    var incoming = new List<TeamForgeHierarchyState> { scenario.Original, childRow };
                    var match = service.GetMethod("DeletionHistoryHoldsMatchSnapshot", flags);
                    Undo.IncrementCurrentGroup();
                    Undo.DestroyObjectImmediate(scenario.Target);
                    scenario.SetPending("delete_object");
                    scenario.MakeUnrelatedEdit();
                    scenario.RejectPending(protocolError, "hierarchy_tombstone_limit");

                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                    Assert.That(TeamForgeHierarchySyncService.IsStopped, Is.True);
                    Assert.That((double)service.GetField("_rejoinAfterPauseAt", flags).GetValue(null), Is.Zero);
                    Assert.That(TeamForgeHierarchySyncService.WhyStopped(false), Does.Contain("not committed"));
                    Assert.That(TeamForgeHierarchySyncService.WhyStopped(true), Does.Contain("반영되지 않았습니다"));
                    Assert.That(scenario.Registry.Contains(scenario.SceneId, scenario.TargetId), Is.True);
                    Assert.That(scenario.Target == null, Is.True);
                    Assert.That(holds.Count, Is.EqualTo(2), "The rejected shared subtree must be retained.");
                    Assert.That((bool)service.GetField("_pausePreservesKnownBaseline", flags).GetValue(null), Is.True);
                    Invoke("NoteLastShared");
                    var heldKey = scenario.SceneId + "\n" + scenario.TargetId;
                    Assert.That(baselineScenes.Contains(scenario.SceneId), Is.True);
                    Assert.That(baselineRows.ContainsKey(heldKey), Is.True, "Keep the last shared object despite its local deletion.");
                    Assert.That(baselineRows.ContainsKey(scenario.SceneId + "\n" + childRow.ObjectId), Is.True);
                    Assert.That(baselineDeleting.Contains(heldKey), Is.False, "A known rejection is not an outstanding delete.");
                    Assert.That((bool)match.Invoke(null, new object[] { incoming, Array.Empty<TeamForgeHierarchyTombstoneRecord>() }), Is.False);
                    scenario.AssertUnrelatedEditPreserved();

                    // A late repeated reply must not schedule a reconnect or touch local work.
                    var heldStatus = TeamForgeHierarchySyncService.Status;
                    scenario.RejectPending(protocolError, "hierarchy_tombstone_limit");
                    Invoke("RejoinAfterPause");
                    Assert.That(TeamForgeHierarchySyncService.Status, Is.EqualTo(heldStatus));
                    Assert.That(TeamForgeHierarchySyncService.IsStopped, Is.True);
                    Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
                    scenario.AssertUnrelatedEditPreserved();
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.PerformUndo();
                    Assert.That(scenario.Decoy.transform.localPosition, Is.EqualTo(Vector3.zero));
                    Assert.That(scenario.Target == null, Is.True);

                    // Transport transition by itself neither restores nor forgets.
                    Invoke("SetStopped", false);
                    Invoke("ForgetDeletionHistoryHoldsOfAnotherSession", TeamForgeConnectionService.SessionIdentity);
                    Assert.That(holds.Count, Is.EqualTo(2));
                    Assert.That((bool)match.Invoke(null, new object[] { incoming, Array.Empty<TeamForgeHierarchyTombstoneRecord>() }), Is.False);
                    // An affirmative match may follow verified tombstones; the
                    // hold itself remains until the normal snapshot applies.
                    var deleted = new[] {
                        new TeamForgeHierarchyTombstoneRecord { sceneId = scenario.SceneId, objectId = scenario.TargetId },
                        new TeamForgeHierarchyTombstoneRecord { sceneId = scenario.SceneId, objectId = childRow.ObjectId },
                    };
                    Assert.That((bool)match.Invoke(null, new object[] { new List<TeamForgeHierarchyState>(), deleted }), Is.True);
                    Assert.That(holds.Count, Is.EqualTo(2));

                    // The user's own Undo restores both exact saved identities.
                    // An unrelated local edit made afterwards must not prevent
                    // the hold's identity check, or be undone by that check.
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.PerformUndo();
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(scenario.TargetId, out var restored), Is.True);
                    Assert.That(restored, Is.Not.Null);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(childRow.ObjectId, out var restoredChild), Is.True);
                    Assert.That(restoredChild.transform.parent, Is.SameAs(restored.transform));
                    scenario.MakeUnrelatedEdit();
                    Assert.That((bool)match.Invoke(null, new object[] { incoming, Array.Empty<TeamForgeHierarchyTombstoneRecord>() }), Is.True);
                    scenario.AssertUnrelatedEditPreserved();
                    Assert.That(holds.Count, Is.EqualTo(2), "Only successful snapshot application clears the hold.");

                    // An unrelated final recovery failure must still invalidate
                    // baseline preservation. A later capacity reply cannot retrofit it.
                    Invoke("PauseHierarchyRecovery", "Unrelated final recovery failure", false);
                    Assert.That((bool)service.GetField("_pausePreservesKnownBaseline", flags).GetValue(null), Is.False);
                    baselineRows.Clear(); baselineScenes.Clear();
                    Invoke("NoteLastShared");
                    Assert.That(baselineScenes.Contains(scenario.SceneId), Is.False);
                    Invoke("PauseHierarchyRecoveryCore", "Specific refusal while already paused", false, true);
                    Assert.That((bool)service.GetField("_pausePreservesKnownBaseline", flags).GetValue(null), Is.False);
                    SetField("_recoveryBlocked", false);
                    SetField("_receivedSnapshot", false);
                    Invoke("PauseHierarchyRecoveryCore", "Specific refusal before the first snapshot", false, true);
                    Assert.That((bool)service.GetField("_pausePreservesKnownBaseline", flags).GetValue(null), Is.False);
                    Invoke("ForgetDeletionHistoryHoldsOfAnotherSession", "fixture different session");
                    Assert.That(holds.Count, Is.Zero);
                }
                finally
                {
                    holds.Clear();
                    foreach (var entry in oldHolds) holds.Add(entry.Key, entry.Value);
                    baselineRows.Clear(); foreach (var pair in oldRows) baselineRows.Add(pair.Key, pair.Value);
                    baselineScenes.Clear(); baselineScenes.UnionWith(oldScenes);
                    baselineDeleting.Clear(); baselineDeleting.UnionWith(oldDeleting);
                    baselineCreating.Clear(); baselineCreating.UnionWith(oldCreating);
                    baselineEditing.Clear(); foreach (var pair in oldEditing) baselineEditing.Add(pair.Key, pair.Value);
                    for (var index = 0; index < names.Length; index++) SetField(names[index], oldValues[index]);
                }
            }
        }

        [Test]
        public void MissingAuthoritativeParentPausesWithoutFabricatingObjectsOrUndoingNeighbors()
        {
            using (var scenario = new RecoveryScene())
            {
                var authoritative = scenario.Original.Clone();
                authoritative.ParentObjectId = "GlobalObjectId_V1-2-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-987654-0";
                scenario.Registry.Upsert(authoritative);
                scenario.EditTarget("reparent_object");
                scenario.SetPending("reparent_object");
                scenario.MakeUnrelatedEdit();
                scenario.RejectPending(false);

                Assert.That(scenario.Target.transform.parent, Is.SameAs(scenario.Parent.transform));
                scenario.AssertUnrelatedEditPreserved();
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);

                // Disconnect clears the transient pause; a new verified
                // snapshot is still required before collaboration becomes ready.
                Invoke("OnConnectionChanged");
                SetField("_wasConnected", true);
                SetField("_receivedSnapshot", true);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True);
            }
        }

        [Test]
        public void ReconnectSnapshotKeepsAnUnsharedLocalRename()
        {
            using (var scenario = new RecoveryScene())
            {
                // Model a failed send: the local rename was never acknowledged.
                // Reconnecting must not mistake the stale server snapshot for permission
                // to overwrite that unsaved Scene change.
                scenario.EditTarget("rename_object");
                // Preserve an unrelated component edit without changing a hierarchy field
                // that could independently cause snapshot rejection.
                Undo.IncrementCurrentGroup();
                Undo.RegisterCompleteObjectUndo(scenario.Box, "Unrelated component edit");
                scenario.Box.center = new Vector3(3, 7, 11);
                Undo.FlushUndoRecordObjects();
                Selection.activeGameObject = scenario.Decoy;
                var authoritative = new List<TeamForgeHierarchyObjectRecord>();
                foreach (var target in new[] { scenario.Target, scenario.Parent, scenario.Decoy })
                {
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var id), Is.True);
                    Assert.That(scenario.Registry.TryGet(scenario.SceneId, id, out var state), Is.True);
                    authoritative.Add(state.ToRecord());
                }

                scenario.SetPending("rename_object");
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.True);
                Assert.That(scenario.Target.scene.isDirty, Is.True,
                    "The reconnect safety gate must see a genuinely dirty Scene, not a clean checkout.");
                // The service starts in a simulated connected epoch; force the
                // *observed* authority offline so this cannot accidentally pass
                // (or fail) depending on a real Editor's previous connection.
                // RecoveryScene's shared state scope restores the original
                // ConnectionService fields and Authority view on disposal.
                var connectionState = typeof(TeamForgeConnectionService).GetField(
                    "<State>k__BackingField", BindingFlags.NonPublic | BindingFlags.Static);
                Assert.That(connectionState, Is.Not.Null);
                connectionState.SetValue(null, TeamForgeConnectionState.Disconnected);
                var observeConnection = typeof(TeamForgeAuthorityView).GetMethod(
                    "ObserveConnection", BindingFlags.NonPublic | BindingFlags.Static);
                Assert.That(observeConnection, Is.Not.Null);
                observeConnection.Invoke(null, null);
                Assert.That(TeamForgeAuthorityView.Current.IsConnected, Is.False);
                Invoke("OnConnectionChanged");
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
                SetField("_wasConnected", true);
                Invoke("HandleHierarchySnapshot", new HierarchySnapshotMessage
                {
                    type = "hierarchy_snapshot",
                    protocolVersion = TeamForgeProtocol.Version,
                    serverRevision = 1,
                    sceneIds = new[] { scenario.SceneId },
                    objects = authoritative.ToArray(),
                    tombstones = Array.Empty<TeamForgeHierarchyTombstoneRecord>(),
                });

                // The Session still has what this Editor last saw, so the name is
                // this Editor's own change and is shared next (#1143).
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.Target.name, Is.EqualTo("Rejected local name"));
                Assert.That(scenario.Box.center, Is.EqualTo(new Vector3(3, 7, 11)));
                Assert.That(Selection.activeGameObject, Is.SameAs(scenario.Decoy));
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
            }
        }

        private static void Invoke(string name, params object[] args)
        {
            var method = typeof(TeamForgeHierarchySyncService).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(method, Is.Not.Null, name);
            method.Invoke(null, args);
        }

        private static void SetField(string name, object value)
        {
            var field = typeof(TeamForgeHierarchySyncService).GetField(name, BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(field, Is.Not.Null, name);
            field.SetValue(null, value);
        }

        private sealed class RecoveryScene : IDisposable
        {
            private const string Folder = "Assets/__TeamForgeHierarchyRecoveryTests";
            private readonly TeamForgeSharedEditorStateScope _shared = new TeamForgeSharedEditorStateScope();
            private readonly string _path;
            private readonly Scene _scene;
            private readonly int _undoStartGroup;
            private readonly FieldInfo _statusField;
            private readonly object _oldStatus;
            private readonly FieldInfo _conflictField;
            private readonly object _oldConflict;
            private readonly Dictionary<string, TeamForgePendingHierarchyOperation> _requests;
            private readonly string _operationId = Guid.NewGuid().ToString("N");
            private readonly string _requestId = Guid.NewGuid().ToString("N");
            private readonly List<string> _registeredIds = new List<string>();
            private readonly HashSet<string> _authoritativeScenes;

            internal GameObject Target { get; }
            internal GameObject Parent { get; }
            internal GameObject Decoy { get; }
            internal BoxCollider Box { get; }
            internal string SceneId { get; }
            internal string TargetId { get; }
            internal TeamForgeHierarchyState Original { get; }
            internal TeamForgeHierarchyRegistry Registry { get; }

            internal RecoveryScene()
            {
                Undo.IncrementCurrentGroup();
                _undoStartGroup = Undo.GetCurrentGroup();
                SetField("_wasConnected", false);
                var service = typeof(TeamForgeHierarchySyncService);
                _statusField = service.GetField("_status", BindingFlags.NonPublic | BindingFlags.Static);
                _oldStatus = _statusField.GetValue(null);
                _conflictField = service.GetField("_conflictCount", BindingFlags.NonPublic | BindingFlags.Static);
                _oldConflict = _conflictField.GetValue(null);
                Registry = (TeamForgeHierarchyRegistry)service.GetField("Authoritative", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
                _authoritativeScenes = (HashSet<string>)service.GetField("AuthoritativeSceneIds", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
                _requests = (Dictionary<string, TeamForgePendingHierarchyOperation>)service.GetField("PendingByRequestId", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);

                if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "__TeamForgeHierarchyRecoveryTests");
                _path = $"{Folder}/{Guid.NewGuid():N}.unity";
                _scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Target = NewObject("Recovery Target");
                Target.transform.localPosition = new Vector3(2, 3, 5);
                Box = Target.AddComponent<BoxCollider>();
                Parent = NewObject("Alternate Parent");
                Parent.transform.localPosition = new Vector3(31, 37, 41);
                Decoy = NewObject("Unrelated Edit");
                Assert.That(EditorSceneManager.SaveScene(_scene, _path), Is.True);
                SceneId = AssetDatabase.AssetPathToGUID(_path);
                _authoritativeScenes.Add(SceneId);

                foreach (var target in new[] { Target, Parent, Decoy })
                {
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var id), Is.True);
                    _registeredIds.Add(id);
                    var state = new TeamForgeHierarchyState
                    {
                        SceneId = SceneId, ObjectId = id, Name = target.name,
                        ParentObjectId = string.Empty, SiblingIndex = target.transform.GetSiblingIndex(),
                        Transform = TeamForgeTransformState.Capture(target.transform),
                        CreatedRevision = 1, HierarchyRevision = 1,
                    };
                    Registry.Upsert(state);
                    TeamForgeTransformSyncService.SelectionBaseline.Upsert(SceneId, id, string.Empty);
                    if (target == Target) { TargetId = id; Original = state; }
                }
                SetField("_wasConnected", true);
                SetField("_receivedSnapshot", true);
                SetField("_pendingOperation", null);
            }

            internal void EditTarget(string kind)
            {
                Undo.IncrementCurrentGroup();
                if (kind == "rename_object")
                {
                    Undo.RegisterCompleteObjectUndo(Target, "Rejected rename");
                    Target.name = "Rejected local name";
                }
                else if (kind == "reparent_object") Undo.SetTransformParent(Target.transform, Parent.transform, "Rejected reparent");
                else
                {
                    Undo.RegisterCompleteObjectUndo(Target.transform, "Rejected order");
                    Target.transform.SetSiblingIndex(2);
                }
                Undo.FlushUndoRecordObjects();
            }

            internal void SetPending(string kind, string targetId = null)
            {
                var pending = new TeamForgePendingHierarchyOperation(_operationId, _requestId, SceneId, targetId ?? TargetId, kind);
                SetField("_pendingOperation", pending);
                _requests[_requestId] = pending;
            }

            internal void MakeUnrelatedEdit(bool switchSelection = true)
            {
                Undo.IncrementCurrentGroup();
                if (Box != null) Undo.RegisterCompleteObjectUndo(new Object[] { Decoy.transform, Box }, "Unrelated later edit");
                else Undo.RegisterCompleteObjectUndo(Decoy.transform, "Unrelated later edit");
                Decoy.transform.localPosition = new Vector3(101, 103, 107);
                if (Box != null) Box.center = new Vector3(3, 7, 11);
                Undo.FlushUndoRecordObjects();
                if (switchSelection) Selection.activeGameObject = Decoy;
            }

            internal void AssertUnrelatedEditPreserved(GameObject expectedSelection = null)
            {
                Assert.That(Decoy.transform.localPosition, Is.EqualTo(new Vector3(101, 103, 107)),
                    "Recovery must not Undo an unrelated edit made while the rejected request was in flight.");
                if (Box != null) Assert.That(Box.center, Is.EqualTo(new Vector3(3, 7, 11)));
                Assert.That(Selection.activeGameObject, Is.SameAs(expectedSelection ?? Decoy));
            }

            internal TeamForgeHierarchyState RegisterExtraObject(GameObject target)
            {
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var id), Is.True);
                _registeredIds.Add(id);
                var state = new TeamForgeHierarchyState
                {
                    SceneId = SceneId, ObjectId = id, Name = target.name,
                    ParentObjectId = string.Empty, SiblingIndex = target.transform.GetSiblingIndex(),
                    Transform = TeamForgeTransformState.Capture(target.transform),
                    CreatedRevision = 1, HierarchyRevision = 1,
                };
                Registry.Upsert(state);
                return state;
            }

            internal void RejectPending(bool protocolError, string reason = "fixture_rejection")
            {
                if (protocolError) Invoke("OnProtocolErrorReceived", new ProtocolErrorMessage { requestId = _requestId, code = reason });
                else Invoke("HandleHierarchyConflict", new HierarchyConflictMessage
                {
                    requestId = _requestId, operationId = _operationId, serverRevision = 2,
                    reason = reason, detail = "Deterministic delayed conflict fixture",
                });
            }

            internal void ObserveServerTransform(TeamForgeTransformState state, long revision)
            {
                var method = typeof(TeamForgeTransformSyncService).GetMethod("HandleTransformApplied", BindingFlags.NonPublic | BindingFlags.Static);
                method.Invoke(null, new object[] { new TransformAppliedMessage
                {
                    type = "transform_applied", operationId = Guid.NewGuid().ToString("N"),
                    userId = "fixture-server-authority", sceneId = SceneId, objectId = TargetId,
                    baseRevision = revision - 1, serverRevision = revision,
                    localPosition = state.PositionDto(), localRotation = state.RotationDto(), localScale = state.ScaleDto(),
                } });
            }

            private GameObject NewObject(string name)
            {
                var target = new GameObject(name);
                SceneManager.MoveGameObjectToScene(target, _scene);
                return target;
            }

            public void Dispose()
            {
                SetField("_wasConnected", false);
                // Test isolation only: every group since construction belongs
                // to this fixture. Product recovery never rewinds global Undo.
                using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(_undoStartGroup);
                _requests.Remove(_requestId);
                _authoritativeScenes.Remove(SceneId);
                foreach (var id in _registeredIds) Registry.Remove(SceneId, id, false);
                foreach (var target in new[] { Target, Parent, Decoy })
                {
                    if (target == null) continue;
                    Undo.ClearUndo(target);
                    Undo.ClearUndo(target.transform);
                }
                if (Box != null) Undo.ClearUndo(Box);
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(_path);
                if (AssetDatabase.IsValidFolder(Folder) && AssetDatabase.FindAssets(string.Empty, new[] { Folder }).Length == 0)
                    AssetDatabase.DeleteAsset(Folder);
                _shared.Dispose();
                _statusField.SetValue(null, _oldStatus);
                _conflictField.SetValue(null, _oldConflict);
            }
        }
    }
}
