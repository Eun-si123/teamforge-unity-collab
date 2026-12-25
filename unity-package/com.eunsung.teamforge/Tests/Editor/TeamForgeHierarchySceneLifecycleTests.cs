using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeHierarchySceneLifecycleTests
    {
        [Test]
        public void CapturedSavedHierarchyKeepsParentIdsAndInactiveChildren()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var child = scenario.FirstRoot.transform.GetChild(0).gameObject;
                child.SetActive(false);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(child, out var childId), Is.True);
                var method = typeof(TeamForgeHierarchySyncService).GetMethod(
                    "TryCaptureScene", BindingFlags.Static | BindingFlags.NonPublic);
                Assert.That(method, Is.Not.Null);
                var arguments = new object[] { scenario.FirstRoot.scene, true, null, null, null };

                Assert.That((bool)method.Invoke(null, arguments), Is.True, arguments[4] as string);

                var states = (List<TeamForgeHierarchyState>)arguments[2];
                var objects = (Dictionary<string, GameObject>)arguments[3];
                Assert.That(states, Has.Count.EqualTo(2));
                var rootState = states.Find(state => state.ObjectId == scenario.FirstRootId);
                var childState = states.Find(state => state.ObjectId == childId);
                Assert.That(rootState, Is.Not.Null);
                Assert.That(childState, Is.Not.Null);
                Assert.That(rootState.ParentObjectId, Is.Empty);
                Assert.That(childState.ParentObjectId, Is.EqualTo(scenario.FirstRootId));
                Assert.That(objects[scenario.FirstSceneId + "\n" + childId], Is.SameAs(child));
                Assert.That(objects[scenario.FirstSceneId + "\n" + scenario.FirstRootId], Is.SameAs(scenario.FirstRoot));
                Assert.That(child.activeSelf, Is.False, "Capturing a snapshot must not activate an inactive child.");
            }
        }

        [TestCase("accepted")]
        [TestCase("conflict")]
        [TestCase("error")]
        public void SavedAdditiveScenesSeedInBoundedBatches(string lastResult)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                for (var index = 0; index < 17; index++) scenario.AddCleanSeedScene();
                var hierarchy = typeof(TeamForgeHierarchySyncService);
                Invoke(hierarchy, "TrySeedMissingCleanScenes");
                Assert.That(scenario.SentSeeds, Has.Count.EqualTo(16));
                foreach (var seed in scenario.SentSeeds) Assert.That(seed.objects, Has.Length.EqualTo(1));
                Invoke(hierarchy, "TrySeedMissingCleanScenes");
                Assert.That(scenario.SentSeeds, Has.Count.EqualTo(16), "A second scene event must not exceed the in-flight limit.");

                for (var index = 0; index < 15; index++) scenario.FinishSeed(index, "accepted");
                Assert.That(scenario.SentSeeds, Has.Count.EqualTo(16), "Wait for the first batch to drain.");
                scenario.FinishSeed(15, lastResult);
                Assert.That(scenario.SentSeeds, Has.Count.EqualTo(17));
                Assert.That(scenario.SentSeeds[16].sceneId, Is.Not.EqualTo(scenario.SentSeeds[15].sceneId));
                scenario.FinishSeed(16, "accepted");
                Assert.That(scenario.SentSeeds, Has.Count.EqualTo(17), "A refused Scene must not be sent in a loop.");
                var pending = (IDictionary)Field(hierarchy, "PendingSeeds").GetValue(null);
                Assert.That(pending.Count, Is.Zero);
                var seeded = (HashSet<string>)Field(hierarchy, "AuthoritativeSceneIds").GetValue(null);
                Assert.That(seeded.Contains(scenario.SentSeeds[15].sceneId), Is.EqualTo(lastResult == "accepted"));
                Assert.That(seeded.Contains(scenario.SentSeeds[16].sceneId), Is.True);
            }
        }

        [Test]
        public void MissingSeedReplyIsVisibleWithoutResendingAndLateAckIsAccepted()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                scenario.AddCleanSeedScene();
                var hierarchy = typeof(TeamForgeHierarchySyncService);
                Invoke(hierarchy, "TrySeedMissingCleanScenes");
                Assert.That(scenario.SentSeeds, Has.Count.EqualTo(1));
                var seed = scenario.SentSeeds[0];
                var pending = (IDictionary)Field(hierarchy, "PendingSeeds").GetValue(null);
                var check = hierarchy.GetMethod("CheckSeedReplyDelay", BindingFlags.Static | BindingFlags.NonPublic);
                var sentAt = (double)pending[seed.requestId].GetType().GetProperty("SentAt").GetValue(pending[seed.requestId]);
                var delay = (double)Field(hierarchy, "SeedReplyDelaySeconds").GetRawConstantValue();
                const string warning = "A Hierarchy baseline reply is delayed";
                var notifications = 0;
                void OnChanged() => notifications++;
                TeamForgeHierarchySyncService.Changed += OnChanged;
                try
                {
                    check.Invoke(null, new object[] { sentAt + delay - 0.25 });
                    Assert.That(TeamForgeHierarchySyncService.Status, Does.Not.Contain(warning));
                    check.Invoke(null, new object[] { sentAt + delay + 0.25 });
                    check.Invoke(null, new object[] { sentAt + delay + 1 });
                    Assert.That(notifications, Is.EqualTo(1));
                    scenario.SetStatus("Another Scene was updated.");
                    Assert.That(TeamForgeHierarchySyncService.Status, Does.StartWith("Another Scene was updated.").And.Contain(warning));
                    Assert.That(pending.Contains(seed.requestId), Is.True);
                    Assert.That(scenario.SentSeeds, Has.Count.EqualTo(1));
                    Assert.That(scenario.SentOperations, Is.Empty);
                    scenario.FinishSeed(0, "accepted");
                    Assert.That(pending.Count, Is.Zero);
                    Assert.That(TeamForgeHierarchySyncService.Status, Does.Not.Contain(warning));
                    Assert.That(scenario.SentSeeds, Has.Count.EqualTo(1));
                    Assert.That(scenario.Registry.SceneSnapshot(seed.sceneId), Has.Count.EqualTo(1));
                }
                finally
                {
                    TeamForgeHierarchySyncService.Changed -= OnChanged;
                }
            }
        }

        [Test]
        public void SeedRevisionConflictRetriesOnceAtTheNewRevisionWithoutBlockingOtherScenes()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                for (var index = 0; index < 17; index++) scenario.AddCleanSeedScene();
                Invoke(typeof(TeamForgeHierarchySyncService), "TrySeedMissingCleanScenes");
                Assert.That(scenario.SentSeeds, Has.Count.EqualTo(16));
                for (var index = 0; index < 15; index++) scenario.FinishSeed(index, "accepted");
                var original = scenario.SentSeeds[15];
                scenario.FinishSeed(15, "stale");
                Assert.That(scenario.SentSeeds, Has.Count.EqualTo(18));
                var retry = scenario.SentSeeds.FindIndex(16, seed => seed.sceneId == original.sceneId);
                Assert.That(retry, Is.InRange(16, 17));
                Assert.That(scenario.SentSeeds[retry].requestId, Is.Not.EqualTo(original.requestId));
                Assert.That(scenario.SentSeeds[retry].baseRevision, Is.EqualTo(original.baseRevision + 1));
                scenario.FinishSeed(retry, "stale");
                scenario.FinishSeed(retry == 16 ? 17 : 16, "accepted");
                Assert.That(scenario.SentSeeds, Has.Count.EqualTo(18), "Do not loop on a moving revision.");
            }
        }

        [Test]
        public void ClosingSavedSceneDoesNotPublishObjectDeletion()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                scenario.CloseFirstScene();
                scenario.Update();

                Assert.That(scenario.SentOperations, Is.Empty,
                    "Unloading a Scene must not publish deletion of its authoritative roots or children.");
                Assert.That(scenario.Registry.Contains(scenario.FirstSceneId, scenario.FirstRootId), Is.True);
                Assert.That(scenario.Registry.Count, Is.EqualTo(3));
                Assert.That(scenario.Registry.TombstoneCount, Is.Zero);
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True);
            }
        }

        [Test]
        public void DeletingLastLoadedRootStillPublishesSubtreeDeletion()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                Object.DestroyImmediate(scenario.FirstRoot);
                // Deliver the same notification without waiting for an Editor frame.
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();

                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                var operation = scenario.SentOperations[0];
                Assert.That(operation.kind, Is.EqualTo("delete_object"));
                Assert.That(operation.sceneId, Is.EqualTo(scenario.FirstSceneId));
                Assert.That(operation.objectId, Is.EqualTo(scenario.FirstRootId));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MovingAChildOutBeforeDeletingItsParentInOneScanSharesTheMoveFirst(bool recovery)
        {
            using (new NegotiatedCapability("HierarchyReparentRecoveryAvailable", recovery))
            using (var scenario = new SceneLifecycleScenario())
            {
                var child = scenario.FirstRoot.transform.GetChild(0);
                child.SetParent(null, false);
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    Undo.DestroyObjectImmediate(scenario.FirstRoot);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    scenario.Update();

                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), TeamForgeHierarchySyncService.Status);
                    Assert.That(scenario.SentOperations[0].kind, Is.EqualTo("reparent_object"));
                    Assert.That(scenario.SentOperations[0].objectId, Is.EqualTo(scenario.FirstChildId));
                    Assert.That(scenario.SentOperations[0].parentObjectId, Is.Empty);
                    Accept(scenario, scenario.SentOperations[0]);
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), TeamForgeHierarchySyncService.Status);
                    Assert.That(scenario.SentOperations[1].kind, Is.EqualTo("delete_object"));
                    Assert.That(scenario.SentOperations[1].objectId, Is.EqualTo(scenario.FirstRootId));
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True);
                    Assert.That(child != null && child.parent == null && scenario.FirstRoot == null, Is.True);
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.PerformUndo();
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(scenario.FirstRootId, out var root), Is.True);
                    Assert.That(root.transform.childCount, Is.Zero);
                    Assert.That(child != null && child.parent == null, Is.True);
                }
                finally
                {
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                }
            }
        }

        [Test]
        public void FormerParentDeleteWaitsForAnAlreadyPendingChildMove()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var recovery = Field(typeof(TeamForgeConnectionService), "<HierarchyReparentRecoveryAvailable>k__BackingField");
                var previous = recovery.GetValue(null);
                try
                {
                    recovery.SetValue(null, false);
                    var child = scenario.FirstRoot.transform.GetChild(0);
                    child.SetParent(null, false);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var move = scenario.SentOperations[0];
                    Assert.That(move.kind, Is.EqualTo("reparent_object"));
                    Assert.That(move.objectId, Is.EqualTo(scenario.FirstChildId));
                    Object.DestroyImmediate(scenario.FirstRoot);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.True);

                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstChildId, out var original), Is.True);
                    var accepted = original.Clone();
                    accepted.ParentObjectId = string.Empty;
                    accepted.SiblingIndex = move.siblingIndex;
                    accepted.HierarchyRevision = move.baseRevision + 1;
                    var receipt = new HierarchyAppliedMessage
                    {
                        type = "hierarchy_applied", operationId = move.operationId, requestId = move.requestId,
                        userId = move.userId, kind = move.kind, sceneId = move.sceneId, objectId = move.objectId,
                        baseRevision = move.baseRevision, serverRevision = accepted.HierarchyRevision,
                        changedObjects = new[] { accepted.ToRecord() }, deletedObjectIds = Array.Empty<string>()
                    };
                    typeof(TeamForgeHierarchySyncService).GetMethod("HandleHierarchyApplied", BindingFlags.Static | BindingFlags.NonPublic)
                        .Invoke(null, new object[] { receipt });
                    scenario.Update();
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(2));
                    Assert.That(scenario.SentOperations[1].kind, Is.EqualTo("delete_object"));
                    Assert.That(scenario.SentOperations[1].objectId, Is.EqualTo(scenario.FirstRootId));
                    Assert.That(child != null && child.parent == null, Is.True);
                }
                finally { recovery.SetValue(null, previous); }
            }
        }

        [TestCase("target", true)]
        [TestCase("additive", true)]
        [TestCase("descendant", true)]
        [TestCase("parent", true)]
        [TestCase("own", false)]
        [TestCase("unrelated", false)]
        public void MixedDeletionSharesWhatIsFreeAndTheRestLater(string locked, bool waits)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var additive = locked == "additive";
                var first = additive ? scenario.FirstRoot : scenario.SecondRoot;
                var firstId = additive ? scenario.FirstRootId : scenario.SecondRootId;
                var scene = scenario.SecondRoot.scene;
                var second = new GameObject("Other root");
                if (second.scene != scene) SceneManager.MoveGameObjectToScene(second, scene);
                var child = new GameObject("Child");
                if (child.scene != scene) SceneManager.MoveGameObjectToScene(child, scene);
                child.transform.SetParent(second.transform, false);
                scenario.SaveSecondGroup(second, child);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(second, out var secondId), Is.True);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(child, out var childId), Is.True);
                var locks = TeamForgeTransformSyncService.Locks;
                Assert.That(locks.Upsert(new TeamForgeLockRecord
                {
                    sceneId = locked == "unrelated" ? scenario.FirstSceneId : scenario.SecondSceneId,
                    objectId = locked == "unrelated" ? scenario.FirstRootId : locked == "descendant" ? childId : secondId,
                    ownerUserId = "scene-lifecycle-editor",
                    ownerConnectionId = locked == "own" ? TeamForgeConnectionService.ConnectionId : "other-connection",
                    ownerDisplayName = "Editor", ownerColor = "#3366FF",
                    expiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
                }, out var error), Is.True, error);
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    Undo.DestroyObjectImmediate(first);
                    Undo.DestroyObjectImmediate(locked == "parent" ? child : second);
                    Undo.CollapseUndoOperations(group);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    Assert.That(scenario.SentOperations[0].kind, Is.EqualTo("delete_object"));
                    Assert.That(scenario.SentOperations[0].objectId, Is.EqualTo(firstId));
                    if (!waits) return;
                    Accept(scenario, scenario.SentOperations[0]);
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    Assert.That(first == null && child == null, Is.True);
                    Assert.That(second == null, Is.EqualTo(locked != "parent"));
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    TeammateLetsGo(scenario.SecondSceneId, locked == "descendant" ? childId : secondId);
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), TeamForgeHierarchySyncService.Status);
                    Assert.That(scenario.SentOperations[1].kind, Is.EqualTo("delete_object"));
                    Assert.That(scenario.SentOperations[1].objectId, Is.EqualTo(locked == "parent" ? childId : secondId));
                }
                finally
                {
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MixedLocalDeletionPausesBeforePublishingEitherRootAndLeavesUndoIntact(bool cubeFirst)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var capability = Field(typeof(TeamForgeConnectionService), "<PrimitiveTemplateSyncAvailable>k__BackingField");
                var previous = capability.GetValue(null);
                var cube = scenario.AddSavedSharedCube(cubeFirst);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(cube, out var cubeId), Is.True);
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    capability.SetValue(null, true);
                    Undo.DestroyObjectImmediate(scenario.FirstRoot);
                    Undo.DestroyObjectImmediate(cube);
                    Undo.CollapseUndoOperations(group);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();

                    Assert.That(scenario.SentOperations, Is.Empty);
                    Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
                    Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("Restore the native deletion"));
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                    Assert.That(scenario.FirstRoot == null && cube == null && scenario.SecondRoot != null, Is.True);
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.PerformUndo();
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(cubeId, out var restored), Is.True);
                    Assert.That(restored.GetComponent<BoxCollider>(), Is.Not.Null);
                    Assert.That(restored.transform.GetSiblingIndex(), Is.EqualTo(cubeFirst ? 0 : 1));
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(scenario.FirstRootId, out var root), Is.True);
                    Assert.That(root.transform.childCount, Is.EqualTo(1));
                }
                finally
                {
                    capability.SetValue(null, previous);
                    // Restore only this fixture's Undo group if an assertion failed before Undo.
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MixedAdditiveDeletionStopsBeforeEitherScenePublishesAndOneUndoRestoresBoth(bool cubeInSecond)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var capability = Field(typeof(TeamForgeConnectionService), "<PrimitiveTemplateSyncAvailable>k__BackingField");
                var previous = capability.GetValue(null);
                var cube = scenario.AddSavedSharedCube(false, cubeInSecond);
                var plain = cubeInSecond ? scenario.FirstRoot : scenario.SecondRoot;
                var plainId = cubeInSecond ? scenario.FirstRootId : scenario.SecondRootId;
                var plainScene = plain.scene;
                var cubeScene = cube.scene;
                Assert.That(cubeScene, Is.Not.EqualTo(plainScene));
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(cube, out var cubeId), Is.True);
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    capability.SetValue(null, true);
                    Undo.DestroyObjectImmediate(plain);
                    Undo.DestroyObjectImmediate(cube);
                    Undo.CollapseUndoOperations(group);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    scenario.Update();

                    Assert.That(scenario.SentOperations, Is.Empty);
                    Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
                    Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("Restore the native deletion"));
                    Assert.That(scenario.Registry.TombstoneCount, Is.Zero);
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.PerformUndo();
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(plainId, out var restoredPlain), Is.True);
                    Assert.That(restoredPlain.scene, Is.EqualTo(plainScene));
                    Assert.That(restoredPlain.transform.childCount, Is.EqualTo(cubeInSecond ? 1 : 0));
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(cubeId, out var restoredCube), Is.True);
                    Assert.That(restoredCube.scene, Is.EqualTo(cubeScene));
                    Assert.That(restoredCube.GetComponent<BoxCollider>(), Is.Not.Null);
                }
                finally
                {
                    capability.SetValue(null, previous);
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                }
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AdditiveDeleteWaitsOnlyWhenTheUnadmittedSceneAlsoLostATarget(bool bothMissing)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var hierarchy = typeof(TeamForgeHierarchySyncService);
                var connection = typeof(TeamForgeConnectionService);
                var availability = Field(connection, "<ComponentPropertySyncAvailable>k__BackingField");
                var required = Field(connection, "<RequiredComponentSceneId>k__BackingField");
                var ready = Field(hierarchy, "_colliderSceneReady");
                var oldAvailable = availability.GetValue(null);
                var oldRequired = required.GetValue(null);
                var oldReady = ready.GetValue(null);
                try
                {
                    availability.SetValue(null, true);
                    required.SetValue(null, scenario.SecondSceneId);
                    Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(scenario.SecondSceneId), Is.False);
                    Object.DestroyImmediate(scenario.FirstRoot);
                    if (bothMissing) Object.DestroyImmediate(scenario.SecondRoot);
                    Invoke(hierarchy, "OnHierarchyChanged");
                    scenario.Update();

                    if (bothMissing)
                    {
                        Assert.That(scenario.SentOperations, Is.Empty);
                        Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True);
                        required.SetValue(null, string.Empty);
                        Invoke(hierarchy, "OnColliderSceneChanged");
                        scenario.Update();
                    }
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    Assert.That(scenario.SentOperations[0].kind, Is.EqualTo("delete_object"));
                    if (!bothMissing) Assert.That(scenario.SentOperations[0].sceneId, Is.EqualTo(scenario.FirstSceneId));
                }
                finally
                {
                    availability.SetValue(null, oldAvailable);
                    required.SetValue(null, oldRequired);
                    ready.SetValue(null, oldReady);
                }
            }
        }

        [Test]
        public void ClosedSceneDoesNotPreventChangesInAnotherLoadedScene()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                scenario.CloseFirstScene();
                scenario.SecondRoot.name = "Renamed in the loaded Scene";
                scenario.Update();

                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                var operation = scenario.SentOperations[0];
                Assert.That(operation.kind, Is.EqualTo("rename_object"));
                Assert.That(operation.sceneId, Is.EqualTo(scenario.SecondSceneId));
                Assert.That(operation.objectId, Is.EqualTo(scenario.SecondRootId));
                Assert.That(operation.name, Is.EqualTo(scenario.SecondRoot.name));
            }
        }

        [Test]
        public void TeammateRenameWhileTheSceneIsClosedIsAppliedWhenItReopens()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                scenario.CloseFirstScene();
                scenario.ReceiveTeammateChange("rename_object", scenario.FirstRootId,
                    scenario.SharedFirstRootRenamed("Renamed while closed"));

                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True,
                    "A change to a closed Session Scene is recorded, not refused.");
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var shared), Is.True);
                Assert.That(shared.Name, Is.EqualTo("Renamed while closed"));

                var root = scenario.OpenFirstScene();
                Assert.That(root.name, Is.EqualTo("First Scene Root"), "The Scene file still has the old name.");
                scenario.Update();

                Assert.That(root.name, Is.EqualTo("Renamed while closed"));
                Assert.That(scenario.SentOperations, Is.Empty,
                    "The old name read from disk must not be published over the teammate's rename.");
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True);
                Assert.That(TeamForgeHierarchySyncService.ReopenedScenesAwaitingReconcile, Is.Zero);
            }
        }

        [Test]
        public void ComparisonRequiresRegisteredSelectionWithCurrentHierarchyAndTransform()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var child = scenario.FirstRoot.transform.GetChild(0);
                bool IsCurrent() => TeamForgeHierarchySyncService.TryGetComparisonPlacement(
                    scenario.FirstSceneId, scenario.FirstChildId, child.gameObject, out _);
                Assert.That(IsCurrent(), Is.True);
                Assert.That(TeamForgeHierarchySyncService.TryGetComparisonPlacement(
                    scenario.SecondSceneId, scenario.FirstChildId, child.gameObject, out _), Is.False);
                child.localPosition = new Vector3(1, 2, 3);
                Assert.That(IsCurrent(), Is.False, "A locally changed pose must not look confirmed.");
                child.localPosition = Vector3.zero;
                child.name = "Local rename";
                Assert.That(IsCurrent(), Is.False, "A local rename must not look confirmed.");
                Assert.That(scenario.SentOperations, Is.Empty);
            }
        }

        [Test]
        public void LiveReparentKeepsTheStationarySiblingsPersonalPositionUndo()
        {
            using (var scenario = new SceneLifecycleScenario())
                scenario.CheckShiftedSiblingPositionUndo(false);
        }

        [Test]
        public void UnrelatedSceneRequestKeepsStationarySiblingPositionUndoDuringReparent()
        {
            using (var scenario = new SceneLifecycleScenario())
                scenario.CheckShiftedSiblingPositionUndo(true);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LiveReparentInsertsAtTheSameIndexAmongTwoExistingSiblings(bool asRoot)
        {
            using (var scenario = new SceneLifecycleScenario())
                scenario.CheckLiveReparentAtUnchangedIndex(asRoot);
        }

        [Test]
        public void InitialChildExchangeKeepsTheStationaryTailAndDoesNotEchoAReorder()
        {
            using (var scenario = new SceneLifecycleScenario())
                scenario.CheckExchangedChildren(false, initial: true);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InitialSnapshotRefusesBeforeRenamingAnotherLoadedScene(bool undefinedTag)
        {
            using (new FrozenTags())
            using (var scenario = new SceneLifecycleScenario())
            {
                var first = scenario.FirstRoot.scene;
                var reason = "Saved baseline object";
                if (undefinedTag)
                {
                    Field(typeof(TeamForgeConnectionService), "<HierarchyObjectSettingsAvailable>k__BackingField").SetValue(null, true);
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstChildId, out var child), Is.True);
                    child.Tag = "TeamForgeUndefinedTag" + Guid.NewGuid().ToString("N");
                    reason = child.Tag;
                    scenario.Registry.Upsert(child);
                }
                else
                {
                    Object.DestroyImmediate(scenario.FirstRoot.transform.GetChild(0).gameObject);
                    Assert.That(EditorSceneManager.SaveScene(first), Is.True);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(scenario.FirstChildId, out _), Is.False);
                }
                Assert.That(first.isDirty, Is.False);
                var target = scenario.SecondRoot;
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    Undo.RegisterCompleteObjectUndo(target, "Personal rename before joining");
                    target.name = "Saved local name";
                    Undo.FlushUndoRecordObjects();
                    scenario.SaveSecondGroup(target);
                    Assert.That(target.scene.isDirty, Is.False);
                    Assert.That(scenario.Registry.TryGet(scenario.SecondSceneId, scenario.SecondRootId, out var other), Is.True);
                    other.Name = "Shared rename";
                    scenario.Registry.Upsert(other);

                    // The second Scene's row is last, so the reverse apply pass would touch it first.
                    scenario.ReceiveFirstSnapshot(reason);
                    Assert.That(target.name, Is.EqualTo("Saved local name"));
                    Assert.That(target.scene.isDirty, Is.False);
                    Assert.That(first.isDirty, Is.False);
                    Assert.That(scenario.SentOperations, Is.Empty);
                    Assert.That(scenario.SentSeeds, Is.Empty);
                }
                finally
                {
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                }
                Assert.That(target.name, Is.EqualTo("Second Scene Root"), "A refused join must not clear personal Undo.");
            }
        }

        [Test]
        public void InitialSnapshotOrdersNewRootsWithoutOpeningAClosedScene()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                scenario.CloseFirstScene();
                var ids = new List<string>();
                try
                {
                    for (var index = 1; index <= 3; index++)
                    {
                        var id = "tf:" + Guid.NewGuid().ToString("N");
                        ids.Add(id);
                        scenario.Registry.Upsert(new TeamForgeHierarchyState
                        {
                            SceneId = scenario.SecondSceneId, ObjectId = id,
                            Name = "New root " + index, ParentObjectId = string.Empty,
                            SiblingIndex = index, CreatedRevision = index, HierarchyRevision = index,
                            Transform = TeamForgeTransformState.Capture(scenario.SecondRoot.transform),
                        });
                    }
                    scenario.ReceiveFirstSnapshot();
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(scenario.FirstRootId, out _), Is.False);
                    Assert.That(scenario.Registry.Contains(scenario.FirstSceneId, scenario.FirstRootId), Is.True);
                    Assert.That(scenario.SecondRoot.scene.rootCount, Is.EqualTo(4));
                    Assert.That(scenario.SecondRoot.transform.GetSiblingIndex(), Is.Zero);
                    for (var index = 0; index < ids.Count; index++)
                    {
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(ids[index], out var actual), Is.True);
                        Assert.That(actual.scene, Is.EqualTo(scenario.SecondRoot.scene));
                        Assert.That(actual.transform.GetSiblingIndex(), Is.EqualTo(index + 1));
                    }
                }
                finally
                {
                    foreach (var id in ids) TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(id);
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReopenedChildExchangeRespectsLocalSiblingsBeforeAnyMove(bool extraLocalSibling)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                scenario.CheckExchangedChildren(extraLocalSibling);
            }
        }

        [Test]
        public void DirtyReopenedSceneKeepsALocalOnlyFirstSibling()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var root = scenario.ReopenFirstRoot();
                var original = root.transform.GetChild(0);
                var local = new GameObject("Unsaved first sibling");
                SceneManager.MoveGameObjectToScene(local, root.scene);
                local.transform.SetParent(root.transform, false);
                local.transform.SetSiblingIndex(0);
                EditorSceneManager.MarkSceneDirty(root.scene);
                scenario.Update();

                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("unsaved work"));
                Assert.That(root.transform.GetChild(0), Is.EqualTo(local.transform));
                Assert.That(root.transform.GetChild(1), Is.EqualTo(original));
                Assert.That(scenario.SentOperations, Is.Empty);
            }
        }

        [Test]
        public void MissingLogicalParentRefusesBeforeAnyReopenedRename()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                scenario.CloseFirstScene();
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstChildId, out var row), Is.True);
                row.ParentObjectId = "tf:" + Guid.NewGuid().ToString("N");
                scenario.Registry.Upsert(row);
                scenario.Registry.Upsert(scenario.SharedFirstRootRenamed("Should not be applied"));
                var root = scenario.OpenFirstScene();
                scenario.Update();

                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("missing or ambiguous"));
                Assert.That(root.name, Is.EqualTo("First Scene Root"));
                Assert.That(root.scene.isDirty, Is.False);
                Assert.That(scenario.SentOperations, Is.Empty);
            }
        }

        [Test]
        public void ReversedAncestryCannotMutateTheReopenedSceneBeforeRefusal()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                scenario.CloseFirstScene();
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstChildId, out var row), Is.True);
                row.ParentObjectId = string.Empty;
                scenario.Registry.Upsert(row);
                var parent = scenario.SharedFirstRootRenamed("Should not be applied");
                parent.ParentObjectId = scenario.FirstChildId;
                scenario.Registry.Upsert(parent);
                var root = scenario.OpenFirstScene();
                scenario.Update();

                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                Assert.That(root.name, Is.EqualTo("First Scene Root"));
                Assert.That(root.transform.childCount, Is.EqualTo(1));
                Assert.That(root.scene.isDirty, Is.False);
                Assert.That(scenario.SentOperations, Is.Empty);
            }
        }

        [Test]
        public void SharedRenameLostByClosingWithoutSavingIsRestoredOnReopen()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                scenario.ReceiveTeammateChange("rename_object", scenario.FirstRootId,
                    scenario.SharedFirstRootRenamed("Renamed while open"));
                Assert.That(scenario.FirstRoot.name, Is.EqualTo("Renamed while open"));

                scenario.CloseFirstScene();
                var root = scenario.OpenFirstScene();
                Assert.That(root.name, Is.EqualTo("First Scene Root"));
                scenario.Update();

                Assert.That(root.name, Is.EqualTo("Renamed while open"));
                Assert.That(scenario.SentOperations, Is.Empty);
            }
        }

        [Test]
        public void TeammateDeletionWhileTheSceneIsClosedIsAppliedWhenItReopens()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                scenario.CloseFirstScene();
                scenario.ReceiveTeammateChange("delete_object", scenario.FirstChildId, null, scenario.FirstChildId);
                Assert.That(scenario.Registry.Contains(scenario.FirstSceneId, scenario.FirstChildId), Is.False);

                var root = scenario.OpenFirstScene();
                Assert.That(root.transform.childCount, Is.EqualTo(1));
                scenario.Update();

                Assert.That(root.transform.childCount, Is.Zero);
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(scenario.FirstChildId, out _), Is.False);
                Assert.That(scenario.SentOperations, Is.Empty,
                    "The deleted child read from disk must not be shared again as a new object.");
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True);
            }
        }

        [Test]
        public void ReopenedLocalPoseWithoutHeldTransformIsNotReplacedByHierarchy()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                scenario.CloseFirstScene();
                scenario.ReceiveTeammateChange("rename_object", scenario.FirstRootId,
                    scenario.SharedFirstRootRenamed("Renamed while closed"));
                var root = scenario.OpenFirstScene();
                var local = new Vector3(31, 37, 41);
                root.transform.localPosition = local;
                EditorSceneManager.MarkSceneDirty(root.scene);
                scenario.Update();

                Assert.That(root.transform.localPosition, Is.EqualTo(local));
                Assert.That(root.name, Is.EqualTo("First Scene Root"));
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("shared pose"));
                Assert.That(TeamForgeHierarchySyncService.ReopenedScenesAwaitingReconcile, Is.EqualTo(1),
                    "The unresolved reopen still owns later Transform receipts.");
                Assert.That(scenario.SentOperations, Is.Empty);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReopenedLocalPoseSurvivesClosedSceneDeletionOrReparent(bool reparent)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                scenario.CloseFirstScene();
                if (reparent)
                {
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstChildId, out var moved), Is.True);
                    moved.ParentObjectId = string.Empty;
                    moved.SiblingIndex = 1;
                    scenario.ReceiveTeammateChange("reparent_object", scenario.FirstChildId, moved);
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstChildId, out var accepted), Is.True);
                    Assert.That(accepted.ParentObjectId, Is.Empty);
                }
                else
                {
                    scenario.ReceiveTeammateChange("delete_object", scenario.FirstChildId, null, scenario.FirstChildId);
                    Assert.That(scenario.Registry.IsTombstoned(scenario.FirstSceneId, scenario.FirstChildId), Is.True);
                }

                var root = scenario.OpenFirstScene();
                var child = root.transform.GetChild(0);
                var local = new Vector3(31, 37, 41);
                child.localPosition = local;
                EditorSceneManager.MarkSceneDirty(root.scene);
                Assert.That(TeamForgeHierarchySyncService.ReopenedScenesAwaitingReconcile, Is.EqualTo(1));
                scenario.Update();

                Assert.That(child != null, Is.True, "No deletion before preserving a reopened edit.");
                Assert.That(child.parent, Is.EqualTo(root.transform));
                Assert.That(child.localPosition, Is.EqualTo(local));
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("unsaved work"));
                Assert.That(scenario.SentOperations, Is.Empty);
            }
        }

        [TestCase(true, false, false)]
        [TestCase(false, false, false)]
        [TestCase(false, true, false)]
        [TestCase(true, false, true)]
        public void MovingSharedRootBetweenScenesKeepsTheOldOneUntilTheNewOneIsShared(
            bool originAwaitingAdmission, bool unsavedDestination, bool reopenOrigin)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var connection = typeof(TeamForgeConnectionService);
                Field(connection, "<ComponentPropertySyncAvailable>k__BackingField").SetValue(null, true);
                Field(connection, "<RequiredComponentSceneId>k__BackingField")
                    .SetValue(null, originAwaitingAdmission ? scenario.FirstSceneId : string.Empty);
                Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(scenario.FirstSceneId),
                    Is.EqualTo(!originAwaitingAdmission));
                Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(scenario.SecondSceneId), Is.True);

                var movedRoot = reopenOrigin ? scenario.ReopenFirstRoot() : scenario.FirstRoot;
                var destination = unsavedDestination
                    ? EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive)
                    : scenario.SecondRoot.scene;
                var child = movedRoot.transform.GetChild(0);
                SceneManager.MoveGameObjectToScene(movedRoot, destination);
                scenario.SecondRoot.name = "Separate local edit";
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();

                if (reopenOrigin)
                {
                    // Its file is read again first, and that needs what was moved out.
                    Assert.That(scenario.SentOperations, Is.Empty);
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                    Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("Hierarchy is paused"));
                }
                else
                {
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), TeamForgeHierarchySyncService.Status);
                    Assert.That(scenario.SentOperations[0].sceneId, Is.EqualTo(scenario.SecondSceneId));
                    Assert.That(scenario.SentOperations[0].kind, Is.EqualTo(unsavedDestination ? "rename_object" : "create_object"));
                }
                Assert.That(scenario.Registry.Contains(scenario.FirstSceneId, scenario.FirstRootId), Is.True);
                Assert.That(scenario.Registry.Count, Is.EqualTo(3));
                Assert.That(scenario.Registry.TombstoneCount, Is.Zero);
                Assert.That(movedRoot.scene, Is.EqualTo(destination));
                Assert.That(child.parent, Is.EqualTo(movedRoot.transform));
                Assert.That(scenario.SecondRoot.name, Is.EqualTo("Separate local edit"));
            }
        }

        [Test]
        public void NativeCubeIsPreservedLocallyInsteadOfPublishingAnInvisibleRemoteObject()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                if (cube.scene != scenario.SecondRoot.scene)
                    SceneManager.MoveGameObjectToScene(cube, scenario.SecondRoot.scene);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();

                Assert.That(scenario.SentOperations, Is.Empty,
                    "Generic Hierarchy must never publish a native Mesh/Collider as Transform only.");
                Assert.That(cube, Is.Not.Null, "The original local object must not be deleted.");
                Assert.That(cube.GetComponent<MeshFilter>(), Is.Not.Null);
                Assert.That(cube.GetComponent<MeshRenderer>(), Is.Not.Null);
                Assert.That(cube.GetComponent<BoxCollider>(), Is.Not.Null);
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("NOT shared"));
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
            }
        }

        [Test]
        public void UnsupportedNativeCubeDoesNotStarveIndependentEmptyCreation()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                if (cube.scene != scenario.SecondRoot.scene)
                    SceneManager.MoveGameObjectToScene(cube, scenario.SecondRoot.scene);
                var empty = new GameObject("Independent Shared Empty");
                if (empty.scene != scenario.SecondRoot.scene)
                    SceneManager.MoveGameObjectToScene(empty, scenario.SecondRoot.scene);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();

                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                Assert.That(scenario.SentOperations[0].name, Is.EqualTo("Independent Shared Empty"),
                    "An unsupported Cube must not starve a distinct representable operation.");
                Assert.That(cube.GetComponent<BoxCollider>(), Is.Not.Null,
                    "The native Cube must remain intact until a component-aware sync is available.");
            }
        }

        [Test]
        public void UnsupportedLocalObjectDoesNotMoveAnInsertionPastItsSharedSibling()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var shared = scenario.SecondRoot;
                var scene = shared.scene;
                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                if (cube.scene != scene) SceneManager.MoveGameObjectToScene(cube, scene);
                cube.transform.SetSiblingIndex(0);
                var local = new GameObject("Insert before shared");
                if (local.scene != scene) SceneManager.MoveGameObjectToScene(local, scene);
                local.transform.SetSiblingIndex(1);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();

                Assert.That(scenario.SentOperations, Is.Empty,
                    "The local-only Cube cannot turn a before-shared insert into a remote append.");
                Assert.That(local.transform.GetSiblingIndex(), Is.EqualTo(1));
                Assert.That(shared.transform.GetSiblingIndex(), Is.EqualTo(2));
                Assert.That(cube.GetComponent<BoxCollider>(), Is.Not.Null);
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("local-only object"));

                Object.DestroyImmediate(cube);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                Assert.That(scenario.SentOperations[0].name, Is.EqualTo(local.name));
                Assert.That(scenario.SentOperations[0].siblingIndex, Is.Zero);
            }
        }

        [TestCase("rename")]
        [TestCase("wrapped")]
        [TestCase("active")]
        [TestCase("create")]
        [TestCase("undo")]
        [TestCase("delete")]
        public void LocalPrefabKeepsIndependentHierarchyEditsAvailable(string edit)
        {
            var path = $"Assets/__TeamForgeLocalPrefab_{Guid.NewGuid():N}.prefab";
            var connection = typeof(TeamForgeConnectionService);
            var active = Field(connection, "<HierarchyActiveStateAvailable>k__BackingField");
            var rename = Field(connection, "<HierarchyRenameRecoveryAvailable>k__BackingField");
            var wasActive = active.GetValue(null);
            var wasRename = rename.GetValue(null);
            try
            {
                using (var scenario = new SceneLifecycleScenario())
                {
                    rename.SetValue(null, false);
                    active.SetValue(null, true);
                    var shared = scenario.SecondRoot;
                    var scene = shared.scene;
                    Assert.That(scenario.Registry.TryGet(scenario.SecondSceneId, scenario.SecondRootId, out var state), Is.True);
                    state.ActiveState = TeamForgeHierarchyState.Active;
                    scenario.Registry.Upsert(state);
                    // A Transform-only instance still carries a link to its asset.
                    var prefab = PrefabUtility.SaveAsPrefabAsset(scenario.FirstRoot, path);
                    Assert.That(prefab, Is.Not.Null);
                    var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
                    Assert.That(PrefabUtility.IsOutermostPrefabInstanceRoot(instance), Is.True);
                    var tree = instance;
                    if (edit == "wrapped")
                    {
                        tree = new GameObject("Local group");
                        if (tree.scene != scene) SceneManager.MoveGameObjectToScene(tree, scene);
                        instance.transform.SetParent(tree.transform, false);
                        instance.SetActive(false);
                    }
                    tree.transform.SetSiblingIndex(0);
                    if (edit == "undo")
                    {
                        Undo.IncrementCurrentGroup();
                        Undo.RegisterCreatedObjectUndo(instance, "Place local Prefab");
                        Undo.IncrementCurrentGroup();
                    }
                    void Scan()
                    {
                        Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                        scenario.Update();
                        Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    }
                    Scan();
                    Assert.That(scenario.SentOperations, Is.Empty, "No empty replica, partial parent or shifted sibling.");
                    Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("Prefab"));
                    Assert.That(instance.transform.childCount, Is.EqualTo(1));
                    Assert.That(shared.transform.GetSiblingIndex(), Is.EqualTo(1));
                    var expected = "rename_object";
                    switch (edit)
                    {
                        case "active":
                            shared.SetActive(false);
                            expected = "set_active_state";
                            break;
                        case "create":
                        case "undo":
                            var local = new GameObject("Supported addition");
                            if (local.scene != scene) SceneManager.MoveGameObjectToScene(local, scene);
                            if (edit == "create") local.transform.SetParent(shared.transform, false);
                            else
                            {
                                Scan();
                                Assert.That(scenario.SentOperations, Is.Empty, "Do not submit an index that counts the Prefab.");
                                Undo.PerformUndo();
                                Assert.That(instance == null, Is.True);
                            }
                            expected = "create_object";
                            break;
                        case "delete":
                            Object.DestroyImmediate(shared);
                            expected = "delete_object";
                            break;
                        default:
                            shared.name = "Independent rename";
                            break;
                    }
                    Scan();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.kind, Is.EqualTo(expected));
                    if (expected == "create_object")
                    {
                        Assert.That(sent.name, Is.EqualTo("Supported addition"));
                        Assert.That(sent.parentObjectId, Is.EqualTo(edit == "create" ? scenario.SecondRootId : string.Empty));
                        Assert.That(sent.siblingIndex, Is.EqualTo(edit == "create" ? 0 : 1));
                    }
                    else Assert.That(sent.objectId, Is.EqualTo(scenario.SecondRootId));
                    if (edit == "undo") return;
                    Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(instance), Is.EqualTo(prefab));
                    Assert.That(instance.activeSelf, Is.EqualTo(edit != "wrapped"));
                    Assert.That(tree.transform.GetSiblingIndex(), Is.Zero);
                }
            }
            finally
            {
                active.SetValue(null, wasActive);
                rename.SetValue(null, wasRename);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NewRectTransformStaysLocalWithoutBlockingIndependentCreates(bool inactiveChild)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var layout = new GameObject("UI layout", typeof(RectTransform));
                var root = inactiveChild ? new GameObject("UI group") : layout;
                if (root.scene != scenario.SecondRoot.scene)
                    SceneManager.MoveGameObjectToScene(root, scenario.SecondRoot.scene);
                if (inactiveChild)
                {
                    layout.transform.SetParent(root.transform, false);
                    layout.SetActive(false);
                }
                var rect = (RectTransform)layout.transform;
                rect.sizeDelta = new Vector2(173, 81);
                rect.pivot = new Vector2(0.25f, 0.75f);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();

                Assert.That(scenario.SentOperations, Is.Empty, "Do not create a partial parent or an empty UI replica.");
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("RectTransform"));
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);

                var empty = new GameObject("Independent empty");
                if (empty.scene != scenario.SecondRoot.scene)
                    SceneManager.MoveGameObjectToScene(empty, scenario.SecondRoot.scene);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();

                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                Assert.That(scenario.SentOperations[0].kind, Is.EqualTo("create_object"));
                Assert.That(scenario.SentOperations[0].name, Is.EqualTo(empty.name));
                Assert.That(layout.transform, Is.SameAs(rect));
                Assert.That(rect.sizeDelta, Is.EqualTo(new Vector2(173, 81)));
                Assert.That(rect.pivot, Is.EqualTo(new Vector2(0.25f, 0.75f)));
                Assert.That(layout.activeSelf, Is.EqualTo(!inactiveChild));
                if (inactiveChild) Assert.That(rect.parent, Is.SameAs(root.transform));
            }
        }

        // With every Editor able to build one, an empty UI container is shared
        // on creation, placed by its layout; a UI object with more Components
        // still stays local (#1143).
        [Test]
        public void NewEmptyUiContainerIsSharedWithItsLayoutWhenEveryEditorCanBuildIt()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var connection = typeof(TeamForgeConnectionService);
                var fields = new[]
                {
                    Field(connection, "<RectTransformLayoutAvailable>k__BackingField"),
                    Field(connection, "<RectTransformCreateAvailable>k__BackingField"),
                };
                var saved = Array.ConvertAll(fields, field => field.GetValue(null));
                try
                {
                    foreach (var field in fields) field.SetValue(null, true);
                    var visual = new GameObject("Local visual UI", typeof(RectTransform), typeof(BoxCollider));
                    if (visual.scene != scenario.SecondRoot.scene)
                        SceneManager.MoveGameObjectToScene(visual, scenario.SecondRoot.scene);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Is.Empty, "A UI object with other Components stays local.");

                    var container = new GameObject("Header", typeof(RectTransform));
                    if (container.scene != scenario.SecondRoot.scene)
                        SceneManager.MoveGameObjectToScene(container, scenario.SecondRoot.scene);
                    container.transform.SetSiblingIndex(visual.transform.GetSiblingIndex());
                    var rect = (RectTransform)container.transform;
                    rect.anchorMin = new Vector2(0f, 1f);
                    rect.anchorMax = new Vector2(1f, 1f);
                    rect.pivot = new Vector2(0.5f, 1f);
                    rect.sizeDelta = new Vector2(-20f, 60f);
                    rect.anchoredPosition3D = new Vector3(0f, -40f, 0f);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();

                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.kind, Is.EqualTo("create_object"));
                    Assert.That(sent.name, Is.EqualTo("Header"));
                    Assert.That(sent.hasRectLayout, Is.True);
                    Assert.That(sent.rectLayout.sizeDelta.x, Is.EqualTo(-20f));
                    Assert.That(sent.rectLayout.pivot.y, Is.EqualTo(1f));
                    Assert.That(sent.rectLayout.anchorMax.x, Is.EqualTo(1f));
                }
                finally
                {
                    for (var index = 0; index < fields.Length; index++) fields[index].SetValue(null, saved[index]);
                }
            }
        }

        // With every Editor able to build one, a Light from Unity's Light menu
        // is shared on creation with its Inspector values; an Area Light,
        // which TeamForge cannot describe, stays local (#1143).
        [Test]
        public void NewLightIsSharedWithItsValuesWhenEveryEditorCanBuildIt()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var field = Field(typeof(TeamForgeConnectionService), "<LightCreateAvailable>k__BackingField");
                var saved = field.GetValue(null);
                try
                {
                    field.SetValue(null, true);
                    var area = new GameObject("Local area light", typeof(Light));
                    area.GetComponent<Light>().type = LightType.Rectangle;
                    if (area.scene != scenario.SecondRoot.scene)
                        SceneManager.MoveGameObjectToScene(area, scenario.SecondRoot.scene);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Is.Empty, "An Area Light stays local.");

                    var spot = new GameObject("Spot Light", typeof(Light));
                    if (spot.scene != scenario.SecondRoot.scene)
                        SceneManager.MoveGameObjectToScene(spot, scenario.SecondRoot.scene);
                    spot.transform.SetSiblingIndex(area.transform.GetSiblingIndex());
                    var light = spot.GetComponent<Light>();
                    light.type = LightType.Spot;
                    light.color = new Color(1f, 0.5f, 0.25f);
                    light.intensity = 3f;
                    light.range = 12f;
                    light.spotAngle = 45f;
                    light.shadows = LightShadows.Hard;
                    light.lightmapBakeType = LightmapBakeType.Mixed;
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();

                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.kind, Is.EqualTo("create_object"));
                    Assert.That(sent.name, Is.EqualTo("Spot Light"));
                    Assert.That(sent.hasLight, Is.True);
                    Assert.That(sent.light.type, Is.EqualTo("spot"));
                    Assert.That(sent.light.color.g, Is.EqualTo(0.5f));
                    Assert.That(sent.light.intensity, Is.EqualTo(3f));
                    Assert.That(sent.light.range, Is.EqualTo(12f));
                    Assert.That(sent.light.spotAngle, Is.EqualTo(45f));
                    Assert.That(sent.light.shadows, Is.EqualTo("hard"));
                    Assert.That(sent.light.mode, Is.EqualTo("mixed"));
                }
                finally
                {
                    field.SetValue(null, saved);
                }
            }
        }

        [Test]
        public void TeammatesLightIsBuiltWithItsValues()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var field = Field(typeof(TeamForgeConnectionService), "<LightCreateAvailable>k__BackingField");
                var saved = field.GetValue(null);
                try
                {
                    field.SetValue(null, true);
                    const string id = "tf:abcdefabcdefabcdefabcdefabcdef02";
                    scenario.ReceiveTeammateChange("create_object", id, new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = id, Name = "Directional Light",
                        ParentObjectId = scenario.FirstRootId, SiblingIndex = scenario.FirstRoot.transform.childCount,
                        Transform = new TeamForgeTransformState { LocalRotation = Quaternion.Euler(50f, -30f, 0f) },
                        Light = new TeamForgeLightSettings
                        {
                            Type = TeamForgeLightSettings.Directional, LightColor = new Color(1f, 0.9568627f, 0.8392157f),
                            Intensity = 1f, Range = 10f, SpotAngle = 30f, Shadows = "soft", Mode = "mixed",
                        },
                    });
                    scenario.Update();

                    var built = scenario.FirstRoot.transform.Find("Directional Light");
                    Assert.That(built, Is.Not.Null);
                    var light = built.GetComponent<Light>();
                    Assert.That(light, Is.Not.Null, "an empty GameObject would light nothing");
                    Assert.That(light.type, Is.EqualTo(LightType.Directional));
                    Assert.That(light.color.b, Is.EqualTo(0.8392157f).Within(1e-6f));
                    Assert.That(light.intensity, Is.EqualTo(1f));
                    Assert.That(light.shadows, Is.EqualTo(LightShadows.Soft));
                    Assert.That(light.lightmapBakeType, Is.EqualTo(LightmapBakeType.Mixed));
                }
                finally
                {
                    field.SetValue(null, saved);
                }
            }
        }

        private static TeamForgeHierarchyState SharedPointLight(SceneLifecycleScenario scenario, string id, float intensity) =>
            new TeamForgeHierarchyState
            {
                SceneId = scenario.FirstSceneId, ObjectId = id, Name = "Point Light",
                ParentObjectId = scenario.FirstRootId, SiblingIndex = 0,
                Transform = new TeamForgeTransformState(),
                Light = new TeamForgeLightSettings
                {
                    Type = TeamForgeLightSettings.Point, LightColor = Color.white, Intensity = intensity,
                    Range = 10f, SpotAngle = 30f, Shadows = "none", Mode = "realtime",
                },
            };

        // A value changed on a shared Light goes to teammates as set_light,
        // and a teammate's change reaches this Light (#1143).
        [Test]
        public void SharedLightValueChangesTravelBothWays()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var connection = typeof(TeamForgeConnectionService);
                var fields = new[]
                {
                    Field(connection, "<LightCreateAvailable>k__BackingField"),
                    Field(connection, "<LightEditAvailable>k__BackingField"),
                };
                var saved = Array.ConvertAll(fields, field => field.GetValue(null));
                try
                {
                    foreach (var field in fields) field.SetValue(null, true);
                    const string id = "tf:abcdefabcdefabcdefabcdefabcdef03";
                    var created = SharedPointLight(scenario, id, 1f);
                    created.SiblingIndex = scenario.FirstRoot.transform.childCount;
                    scenario.ReceiveTeammateChange("create_object", id, created);
                    scenario.Update();
                    var light = scenario.FirstRoot.transform.Find("Point Light").GetComponent<Light>();
                    Assert.That(light.intensity, Is.EqualTo(1f));

                    var teammate = SharedPointLight(scenario, id, 2.5f);
                    teammate.SiblingIndex = created.SiblingIndex;
                    scenario.ReceiveTeammateChange("set_light", id, teammate);
                    scenario.Update();
                    Assert.That(light.intensity, Is.EqualTo(2.5f), "a teammate's change reaches this Light");
                    Assert.That(scenario.SentOperations, Is.Empty);

                    light.intensity = 4f;
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.kind, Is.EqualTo("set_light"));
                    Assert.That(sent.objectId, Is.EqualTo(id));
                    Assert.That(sent.hasLight, Is.True);
                    Assert.That(sent.light.intensity, Is.EqualTo(4f));
                    Assert.That(sent.light.type, Is.EqualTo("point"));
                }
                finally
                {
                    for (var index = 0; index < fields.Length; index++) fields[index].SetValue(null, saved[index]);
                }
            }
        }

        // A Light saved in the Scene is captured with its values for the seed,
        // takes a teammate's change, and sends its own as set_light (#1143).
        [Test]
        public void SavedSceneLightValuesAreSeededAndTravelBothWays()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var connection = typeof(TeamForgeConnectionService);
                var fields = new[]
                {
                    Field(connection, "<LightCreateAvailable>k__BackingField"),
                    Field(connection, "<LightEditAvailable>k__BackingField"),
                };
                var saved = Array.ConvertAll(fields, field => field.GetValue(null));
                try
                {
                    var light = scenario.FirstRoot.AddComponent<Light>();
                    light.type = LightType.Point;
                    light.intensity = 1f;
                    var capture = typeof(TeamForgeHierarchySyncService).GetMethod(
                        "TryCaptureScene", BindingFlags.Static | BindingFlags.NonPublic);
                    Assert.That(capture, Is.Not.Null);
                    var arguments = new object[] { scenario.FirstRoot.scene, true, null, null, null };
                    Assert.That((bool)capture.Invoke(null, arguments), Is.True, arguments[4] as string);
                    var captured = ((List<TeamForgeHierarchyState>)arguments[2]).Find(state => state.ObjectId == scenario.FirstRootId);
                    Assert.That(captured.Light, Is.Null, "without Light editing a saved Light is not reported");

                    foreach (var field in fields) field.SetValue(null, true);
                    arguments = new object[] { scenario.FirstRoot.scene, true, null, null, null };
                    Assert.That((bool)capture.Invoke(null, arguments), Is.True, arguments[4] as string);
                    captured = ((List<TeamForgeHierarchyState>)arguments[2]).Find(state => state.ObjectId == scenario.FirstRootId);
                    Assert.That(captured.Light, Is.Not.Null);
                    Assert.That(captured.Light.Intensity, Is.EqualTo(1f));
                    Assert.That(captured.ToRecord().hasLight, Is.True);

                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var state), Is.True);
                    var teammate = state.Clone();
                    teammate.Light = captured.Light.Clone();
                    teammate.Light.Intensity = 2.5f;
                    scenario.ReceiveTeammateChange("set_light", scenario.FirstRootId, teammate);
                    scenario.Update();
                    Assert.That(light.intensity, Is.EqualTo(2.5f), "a teammate's change reaches the saved Light");
                    Assert.That(scenario.SentOperations, Is.Empty);

                    light.intensity = 4f;
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.kind, Is.EqualTo("set_light"));
                    Assert.That(sent.objectId, Is.EqualTo(scenario.FirstRootId));
                    Assert.That(sent.light.intensity, Is.EqualTo(4f));
                }
                finally
                {
                    for (var index = 0; index < fields.Length; index++) fields[index].SetValue(null, saved[index]);
                }
            }
        }

        // A teammate's new Camera is built with its values and Audio Listener;
        // a saved Camera is seeded with its values, takes a teammate's change
        // and sends its own as set_camera (#1143).
        [Test]
        public void CamerasAreBuiltSeededAndChangedBothWays()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var field = Field(typeof(TeamForgeConnectionService), "<CameraAvailable>k__BackingField");
                var saved = field.GetValue(null);
                try
                {
                    field.SetValue(null, true);
                    const string id = "tf:abcdefabcdefabcdefabcdefabcdef03";
                    scenario.ReceiveTeammateChange("create_object", id, new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = id, Name = "Camera",
                        ParentObjectId = scenario.FirstRootId, SiblingIndex = scenario.FirstRoot.transform.childCount,
                        Transform = new TeamForgeTransformState(),
                        Camera = new TeamForgeCameraSettings
                        {
                            Orthographic = true, FieldOfView = 60f, OrthographicSize = 7f, NearClipPlane = 0.3f,
                            FarClipPlane = 500f, ClearFlags = "solidColor", Background = new Color(0.1f, 0.2f, 0.3f, 1f),
                            Depth = 2f, AudioListener = true,
                        },
                    });
                    scenario.Update();
                    var built = scenario.FirstRoot.transform.Find("Camera");
                    Assert.That(built, Is.Not.Null);
                    var builtCamera = built.GetComponent<Camera>();
                    Assert.That(builtCamera, Is.Not.Null, "an empty GameObject would render nothing");
                    Assert.That(builtCamera.orthographic, Is.True);
                    Assert.That(builtCamera.orthographicSize, Is.EqualTo(7f));
                    Assert.That(builtCamera.farClipPlane, Is.EqualTo(500f));
                    Assert.That(builtCamera.clearFlags, Is.EqualTo(CameraClearFlags.SolidColor));
                    Assert.That(builtCamera.backgroundColor.b, Is.EqualTo(0.3f).Within(1e-6f));
                    Assert.That(built.GetComponent<AudioListener>(), Is.Not.Null);

                    var camera = scenario.FirstRoot.AddComponent<Camera>();
                    camera.fieldOfView = 50f;
                    var capture = typeof(TeamForgeHierarchySyncService).GetMethod(
                        "TryCaptureScene", BindingFlags.Static | BindingFlags.NonPublic);
                    Assert.That(capture, Is.Not.Null);
                    var arguments = new object[] { scenario.FirstRoot.scene, true, null, null, null };
                    Assert.That((bool)capture.Invoke(null, arguments), Is.True, arguments[4] as string);
                    var captured = ((List<TeamForgeHierarchyState>)arguments[2]).Find(state => state.ObjectId == scenario.FirstRootId);
                    Assert.That(captured.Camera, Is.Not.Null);
                    Assert.That(captured.Camera.FieldOfView, Is.EqualTo(50f));
                    Assert.That(captured.ToRecord().hasCamera, Is.True);

                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var state), Is.True);
                    var teammate = state.Clone();
                    teammate.Camera = captured.Camera.Clone();
                    teammate.Camera.FieldOfView = 70f;
                    scenario.ReceiveTeammateChange("set_camera", scenario.FirstRootId, teammate);
                    scenario.Update();
                    Assert.That(camera.fieldOfView, Is.EqualTo(70f), "a teammate's change reaches the saved Camera");
                    Assert.That(scenario.SentOperations, Is.Empty);

                    camera.fieldOfView = 40f;
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.kind, Is.EqualTo("set_camera"));
                    Assert.That(sent.objectId, Is.EqualTo(scenario.FirstRootId));
                    Assert.That(sent.camera.fieldOfView, Is.EqualTo(40f));
                }
                finally
                {
                    field.SetValue(null, saved);
                }
            }
        }

        // A Material dragged onto an object is an edit of which asset each
        // Renderer slot uses: seeded, applied and sent both ways (#1143).
        [Test]
        public void AssignedMaterialsAreSeededAndTravelBothWays()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (var materials = new SharedMaterialAssets())
            {
                var red = materials.Create("Red");
                var blue = materials.Create("Blue");
                var renderer = scenario.FirstRoot.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = new[] { red, null };
                var captured = CaptureFirstRoot(scenario);
                Assert.That(captured.Materials, Is.Not.Null);
                Assert.That(captured.ToRecord().materials, Is.EqualTo(new[] { SharedMaterialAssets.Slot(red), string.Empty }));

                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var state), Is.True);
                var teammate = state.Clone();
                teammate.Materials = SharedMaterialAssets.Slots(SharedMaterialAssets.Slot(blue));
                scenario.ReceiveTeammateChange("set_materials", scenario.FirstRootId, teammate);
                scenario.Update();
                Assert.That(renderer.sharedMaterials, Is.EqualTo(new[] { blue }));
                Assert.That(scenario.SentOperations, Is.Empty);

                var local = new Material(red);
                try
                {
                    renderer.sharedMaterial = local;
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Is.Empty, "a Material that is no asset exists only here");
                }
                finally { UnityEngine.Object.DestroyImmediate(local); }

                // The pointer is still over the Scene view with a Material.
                var drag = Field(typeof(TeamForgeHierarchySyncService), "_materialDragUntil");
                drag.SetValue(null, EditorApplication.timeSinceStartup + 60);
                renderer.sharedMaterials = new[] { red, blue };
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();
                Assert.That(scenario.SentOperations, Is.Empty, "a drag preview is not an edit");
                Invoke(typeof(TeamForgeHierarchySyncService), "EndMaterialDrag");
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "the drop is");
                var sent = scenario.SentOperations[0];
                Assert.That(sent.kind, Is.EqualTo("set_materials"));
                Assert.That(sent.objectId, Is.EqualTo(scenario.FirstRootId));
                Assert.That(sent.materials, Is.EqualTo(new[] { SharedMaterialAssets.Slot(red), SharedMaterialAssets.Slot(blue) }));
            }
        }

        // A teammate can use a Material whose asset has not reached this
        // Project. The object keeps its look, does not send it back over the
        // teammate's choice, and changes once the asset is there.
        [Test]
        public void SharedMaterialWithoutItsAssetWaitsForTheAsset()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (var materials = new SharedMaterialAssets())
            {
                var own = materials.Create("Own");
                var slot = SharedMaterialAssets.Slot(materials.Create("Later"));
                materials.Withdraw("Later");
                var renderer = scenario.FirstRoot.AddComponent<MeshRenderer>();
                renderer.sharedMaterial = own;
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var state), Is.True);
                var teammate = state.Clone();
                teammate.Materials = SharedMaterialAssets.Slots(slot);
                scenario.ReceiveTeammateChange("set_materials", scenario.FirstRootId, teammate);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();
                Assert.That(renderer.sharedMaterial, Is.EqualTo(own));
                Assert.That(scenario.SentOperations, Is.Empty, "keeping the old look is not an edit");

                materials.Restore("Later");
                Field(typeof(TeamForgeHierarchySyncService), "_projectAssetsChanged").SetValue(null, true);
                scenario.Update();
                Assert.That(renderer.sharedMaterial, Is.Not.Null);
                Assert.That(SharedMaterialAssets.Slot(renderer.sharedMaterial), Is.EqualTo(slot));
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();
                Assert.That(scenario.SentOperations, Is.Empty);
            }
        }

        // A colored Cube is shared as Unity's Cube; its Material then follows
        // because it differs from the default every Editor builds.
        [Test]
        public void ColoredPrimitiveIsShareableAndDiffersFromItsTemplate()
        {
            if (UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline != null) Assert.Ignore("Built-in Render Pipeline test Project only.");
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var plane = GameObject.CreatePrimitive(PrimitiveType.Plane);
            try
            {
                using (var materials = new SharedMaterialAssets())
                {
                    var standard = TeamForgeRendererMaterials.PipelineDefault();
                    Assert.That(TeamForgeRendererMaterials.TryCapture(cube, out var untouched), Is.True);
                    Assert.That(untouched.ToSlots(), Is.EqualTo(standard.ToSlots()));
                    var defaultMaterial = cube.GetComponent<MeshRenderer>().sharedMaterial;

                    cube.GetComponent<MeshRenderer>().sharedMaterial = plane.GetComponent<MeshRenderer>().sharedMaterial = materials.Create("Red");
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(cube, out var template), Is.True);
                    Assert.That(template, Is.EqualTo(TeamForgePrimitiveTemplateRuntime.Cube));
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(plane, out _), Is.True);
                    Assert.That(TeamForgeRendererMaterials.TryCapture(cube, out var colored), Is.True);
                    Assert.That(colored.SameAs(standard), Is.False);

                    // Undo of a color goes back to the built-in Material.
                    ITeamForgeComponentValues values = standard;
                    Assert.That(values.FirstMissing(), Is.Null);
                    values.ApplyTo(cube);
                    Assert.That(cube.GetComponent<MeshRenderer>().sharedMaterial, Is.EqualTo(defaultMaterial));

                    materials.SetAvailable(false);
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(plane, out _), Is.False,
                        "without Material sharing teammates would see the default color");
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(cube);
                UnityEngine.Object.DestroyImmediate(plane);
            }
        }

        // Add Component > Rigidbody on a shared object, then a change to it (#1143).
        [Test]
        public void AddedRigidbodyIsSentAndATeammatesIsBuiltChangedAndRemoved()
        {
            var fixedAxes = RigidbodyConstraints.FreezePositionY | RigidbodyConstraints.FreezeRotationX;
            using (var scenario = new SceneLifecycleScenario())
            using (new NegotiatedCapability("RigidbodyAvailable"))
            {
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var state), Is.True);
                TeamForgeHierarchyState From(TeamForgeRigidbodyDto values)
                {
                    var row = state.Clone();
                    Assert.That(TeamForgeRigidbodyValues.TryFromDto(values, out row.Rigidbody), Is.True);
                    return row;
                }
                var dto = new TeamForgeRigidbodyDto
                {
                    present = true, mass = 4f, angularDamping = 0.05f, useGravity = true, interpolation = "interpolate",
                    collisionDetection = "continuous", constraints = (int)fixedAxes,
                };
                scenario.ReceiveTeammateChange("set_rigidbody", scenario.FirstRootId, From(dto));
                scenario.Update();
                var body = scenario.FirstRoot.GetComponent<Rigidbody>();
                Assert.That(body, Is.Not.Null);
                Assert.That(body.mass, Is.EqualTo(4f));
                Assert.That(body.interpolation, Is.EqualTo(RigidbodyInterpolation.Interpolate));
                Assert.That(body.collisionDetectionMode, Is.EqualTo(CollisionDetectionMode.Continuous));
                Assert.That(body.constraints, Is.EqualTo(fixedAxes));
                Assert.That(scenario.SentOperations, Is.Empty);

                scenario.ReceiveTeammateChange("set_rigidbody", scenario.FirstRootId, From(new TeamForgeRigidbodyDto()));
                scenario.Update();
                Assert.That(scenario.FirstRoot.GetComponent<Rigidbody>(), Is.Null, "a teammate's removal reaches this Scene");
                Assert.That(scenario.SentOperations, Is.Empty);

                scenario.FirstRoot.AddComponent<Rigidbody>().mass = 3f;
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                var sent = scenario.SentOperations[0];
                Assert.That(sent.kind, Is.EqualTo("set_rigidbody"));
                Assert.That(sent.objectId, Is.EqualTo(scenario.FirstRootId));
                Assert.That(sent.rigidbody.present, Is.True);
                Assert.That(sent.rigidbody.mass, Is.EqualTo(3f));
            }
        }

        // An older Editor's row does not say an object has a Rigidbody. That
        // is not a removal, and the one here is not an edit until it changes.
        [Test]
        public void RigidbodyTheSharedRowDoesNotMentionStaysUntilSomeoneChangesIt()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new NegotiatedCapability("RigidbodyAvailable"))
            {
                var body = scenario.FirstRoot.AddComponent<Rigidbody>();
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var state), Is.True);
                // A first snapshot: nothing is known about the object yet.
                var rows = (IDictionary)Field(typeof(TeamForgeHierarchyRegistry), "_objects").GetValue(scenario.Registry);
                rows.Clear();
                InvokeHierarchy("ApplySharedComponentValues", state, scenario.FirstRoot, true);
                scenario.Registry.Upsert(state);
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstChildId, out _), Is.False);
                Assert.That(scenario.FirstRoot.GetComponent<Rigidbody>(), Is.EqualTo(body));
                Assert.That(InvokeHierarchy("ComponentValueEditKind", state, scenario.FirstRoot), Is.Null);
                body.mass = 7f;
                Assert.That(InvokeHierarchy("ComponentValueEditKind", state, scenario.FirstRoot), Is.EqualTo("set_rigidbody"));
            }
        }

        // While an older Editor is connected the Server refuses the addition.
        // Undoing it would delete what the user just set up.
        [Test]
        public void RefusedRigidbodyStaysInThisSceneAndIsNotSentAgain()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new NegotiatedCapability("RigidbodyAvailable"))
            {
                var body = scenario.FirstRoot.AddComponent<Rigidbody>();
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var state), Is.True);
                Assert.That(InvokeHierarchy("ComponentValueEditKind", state, scenario.FirstRoot), Is.EqualTo("set_rigidbody"));
                Assert.That(InvokeHierarchy("TryRestoreComponentValues", "set_rigidbody", state, scenario.FirstRoot), Is.True);
                Assert.That(scenario.FirstRoot.GetComponent<Rigidbody>(), Is.EqualTo(body));
                Assert.That(InvokeHierarchy("ComponentValueEditKind", state, scenario.FirstRoot), Is.Null);

                Object.DestroyImmediate(body);
                Assert.That(InvokeHierarchy("ComponentValueEditKind", state, scenario.FirstRoot), Is.EqualTo("set_rigidbody"));
            }
        }

        // GameObject > Audio > Audio Source is shared as an object whose
        // Audio Source follows; a primitive with a Rigidbody works the same.
        [Test]
        public void ObjectsWithAddableComponentsAreShareable()
        {
            var speaker = new GameObject("Speaker", typeof(AudioSource));
            var crate = GameObject.CreatePrimitive(PrimitiveType.Cube);
            crate.AddComponent<Rigidbody>();
            try
            {
                Assert.That(InvokeHierarchy("CanShareAsHierarchyOnly", speaker), Is.False);
                Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(crate, out _), Is.False);
                using (new NegotiatedCapability("RigidbodyAvailable"))
                using (new NegotiatedCapability("AudioSourceAvailable"))
                {
                    Assert.That(InvokeHierarchy("CanShareAsHierarchyOnly", speaker), Is.True);
                    Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(crate, out var template), Is.True);
                    Assert.That(template, Is.EqualTo(TeamForgePrimitiveTemplateRuntime.Cube));

                    var source = speaker.GetComponent<AudioSource>();
                    source.volume = 0.25f;
                    source.loop = true;
                    source.spatialBlend = 1f;
                    source.rolloffMode = AudioRolloffMode.Linear;
                    source.maxDistance = 40f;
                    var values = TeamForgeAudioSourceValues.Read(speaker);
                    Assert.That(values, Is.Not.Null);
                    var received = JsonUtility.FromJson<TeamForgeAudioSourceDto>(JsonUtility.ToJson(values.ToDto()));
                    Assert.That(TeamForgeAudioSourceValues.TryFromDto(received, out var shared), Is.True);
                    var copy = new GameObject("Copy");
                    try
                    {
                        shared.ApplyTo(copy);
                        Assert.That(values.SameAs(TeamForgeAudioSourceValues.Read(copy)), Is.True);
                        shared.ApplyTo(copy);
                        Assert.That(copy.GetComponents<AudioSource>(), Has.Length.EqualTo(1));
                    }
                    finally { Object.DestroyImmediate(copy); }

                    var second = speaker.AddComponent<AudioSource>();
                    Assert.That(TeamForgeAudioSourceValues.Read(speaker), Is.Null, "a row holds one Audio Source, not a choice between two");
                    Object.DestroyImmediate(second);
                    source.rolloffMode = AudioRolloffMode.Custom;
                    Assert.That(TeamForgeAudioSourceValues.Read(speaker), Is.Null, "a custom curve cannot be described");
                    Assert.That(InvokeHierarchy("CanShareAsHierarchyOnly", speaker), Is.False);
                }
            }
            finally
            {
                Object.DestroyImmediate(speaker);
                Object.DestroyImmediate(crate);
            }
        }

        private static object InvokeHierarchy(string name, params object[] arguments)
        {
            var method = typeof(TeamForgeHierarchySyncService).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null, name);
            return method.Invoke(null, arguments);
        }

        // One capability of the connection, as if both sides had negotiated it.
        private sealed class NegotiatedCapability : IDisposable
        {
            private readonly FieldInfo _field;
            private readonly object _before;

            internal NegotiatedCapability(string property, bool available = true)
            {
                _field = Field(typeof(TeamForgeConnectionService), "<" + property + ">k__BackingField");
                _before = _field.GetValue(null);
                _field.SetValue(null, available);
            }

            public void Dispose() => _field.SetValue(null, _before);
        }

        private static TeamForgeHierarchyState CaptureFirstRoot(SceneLifecycleScenario scenario)
        {
            var capture = typeof(TeamForgeHierarchySyncService).GetMethod("TryCaptureScene", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(capture, Is.Not.Null);
            var arguments = new object[] { scenario.FirstRoot.scene, true, null, null, null };
            Assert.That((bool)capture.Invoke(null, arguments), Is.True, arguments[4] as string);
            return ((List<TeamForgeHierarchyState>)arguments[2]).Find(state => state.ObjectId == scenario.FirstRootId);
        }

        // Disposable Material assets, with Material sharing negotiated.
        private sealed class SharedMaterialAssets : IDisposable
        {
            private readonly string _folder = "Assets/__TeamForgeMaterialTests" + Guid.NewGuid().ToString("N");
            private readonly FieldInfo _available = Field(typeof(TeamForgeConnectionService), "<RendererMaterialsAvailable>k__BackingField");
            private readonly object _wasAvailable;
            private readonly Dictionary<string, (byte[] Asset, byte[] Meta)> _withdrawn = new Dictionary<string, (byte[], byte[])>();

            internal SharedMaterialAssets()
            {
                _wasAvailable = _available.GetValue(null);
                AssetDatabase.CreateFolder("Assets", _folder.Substring("Assets/".Length));
                SetAvailable(true);
            }

            internal void SetAvailable(bool available) => _available.SetValue(null, available);

            private string PathOf(string name) => _folder + "/" + name + ".mat";

            internal Material Create(string name)
            {
                var material = new Material(Shader.Find("Standard"));
                AssetDatabase.CreateAsset(material, PathOf(name));
                AssetDatabase.SaveAssetIfDirty(material);
                return material;
            }

            internal static string Slot(Material material)
            {
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(material, out string guid, out long fileId), Is.True);
                return guid + ":" + fileId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            internal static TeamForgeRendererMaterials Slots(params string[] slots)
            {
                Assert.That(TeamForgeRendererMaterials.TryFromSlots(slots, out var materials), Is.True);
                return materials;
            }

            internal void Withdraw(string name)
            {
                _withdrawn[name] = (File.ReadAllBytes(PathOf(name)), File.ReadAllBytes(PathOf(name) + ".meta"));
                Assert.That(AssetDatabase.DeleteAsset(PathOf(name)), Is.True);
            }

            internal void Restore(string name)
            {
                File.WriteAllBytes(PathOf(name) + ".meta", _withdrawn[name].Meta);
                File.WriteAllBytes(PathOf(name), _withdrawn[name].Asset);
                AssetDatabase.ImportAsset(PathOf(name), ImportAssetOptions.ForceSynchronousImport);
            }

            public void Dispose()
            {
                _available.SetValue(null, _wasAvailable);
                AssetDatabase.DeleteAsset(_folder);
            }
        }

        [Test]
        public void TeammatesUiContainerIsBuiltWithARectTransformAtItsLayout()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var connection = typeof(TeamForgeConnectionService);
                var fields = new[]
                {
                    Field(connection, "<RectTransformLayoutAvailable>k__BackingField"),
                    Field(connection, "<RectTransformCreateAvailable>k__BackingField"),
                };
                var saved = Array.ConvertAll(fields, field => field.GetValue(null));
                try
                {
                    foreach (var field in fields) field.SetValue(null, true);
                    var layout = new TeamForgeTransformState
                    {
                        LocalPosition = new Vector3(812f, 433f, 0f),
                        HasRectLayout = true,
                        AnchoredPosition = new Vector3(0f, -40f, 0f),
                        AnchorMin = new Vector2(0f, 1f),
                        AnchorMax = new Vector2(1f, 1f),
                        Pivot = new Vector2(0.5f, 1f),
                        SizeDelta = new Vector2(-20f, 60f),
                    };
                    const string id = "tf:abcdefabcdefabcdefabcdefabcdef01";
                    scenario.ReceiveTeammateChange("create_object", id, new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = id, Name = "Header",
                        ParentObjectId = scenario.FirstRootId, SiblingIndex = scenario.FirstRoot.transform.childCount,
                        Transform = layout,
                    });
                    scenario.Update();

                    var built = scenario.FirstRoot.transform.Find("Header");
                    Assert.That(built, Is.Not.Null);
                    Assert.That(built, Is.InstanceOf<RectTransform>(), "a plain GameObject would lose the layout");
                    Assert.That(TeamForgeTransformState.Capture(built).SameAuthoredLayout(layout), Is.True);
                }
                finally
                {
                    for (var index = 0; index < fields.Length; index++) fields[index].SetValue(null, saved[index]);
                }
            }
        }

        [TestCase("unchanged")]
        [TestCase("child-name")]
        [TestCase("root-scale")]
        [TestCase("root-scale-and-name")]
        [TestCase("root-scale-and-component")]
        [TestCase("root-deactivated")]
        [TestCase("root-activated")]
        [TestCase("root-deactivated-legacy")]
        [TestCase("root-deactivated-and-child-active")]
        [TestCase("mixed-property")]
        [TestCase("added-component")]
        [TestCase("root-settings")]
        [TestCase("root-settings-and-name")]
        [TestCase("root-settings-reset-layer")]
        [TestCase("root-settings-default-reset")]
        [TestCase("root-settings-legacy")]
        [TestCase("root-settings-and-child-layer")]
        [TestCase("root-settings-and-component")]
        [TestCase("child-scale")]
        [TestCase("child-scale-and-name")]
        [TestCase("child-scale-legacy")]
        [TestCase("child-scale-and-position")]
        [TestCase("child-scale-and-component")]
        public void ProjectPrefabPlacementSharesOnlySupportedOverrides(string edit)
        {
            var path = $"Assets/__TeamForgePlacedPrefab_{Guid.NewGuid():N}.prefab";
            var available = Field(typeof(TeamForgeConnectionService), "<PrefabInstanceCreateAvailable>k__BackingField");
            var active = Field(typeof(TeamForgeConnectionService), "<HierarchyActiveStateAvailable>k__BackingField");
            var settings = Field(typeof(TeamForgeConnectionService), "<HierarchyObjectSettingsAvailable>k__BackingField");
            var was = available.GetValue(null);
            var oldActive = active.GetValue(null);
            var oldSettings = settings.GetValue(null);
            var sourceOrder = Field(typeof(TeamForgeConnectionService), "<PrefabSourceOrderAvailable>k__BackingField");
            var childScale = Field(typeof(TeamForgeConnectionService), "<PrefabChildScaleAvailable>k__BackingField");
            var oldOrder = sourceOrder.GetValue(null);
            var oldChildScale = childScale.GetValue(null);
            try
            {
                using (var scenario = new SceneLifecycleScenario())
                {
                    available.SetValue(null, true);
                    var scaledChild = edit.StartsWith("child-scale", StringComparison.Ordinal);
                    sourceOrder.SetValue(null, scaledChild);
                    childScale.SetValue(null, scaledChild && edit != "child-scale-legacy");
                    var toggle = edit.StartsWith("root-deactivated", StringComparison.Ordinal) || edit == "root-activated";
                    if (toggle) active.SetValue(null, edit != "root-deactivated-legacy");
                    var rootSettings = edit.StartsWith("root-settings", StringComparison.Ordinal);
                    if (rootSettings) settings.SetValue(null, edit != "root-settings-legacy");
                    var prefab = PrefabUtility.SaveAsPrefabAsset(scenario.FirstRoot, path);
                    Assert.That(prefab, Is.Not.Null);
                    if (edit == "root-settings-reset-layer" || edit == "root-settings-default-reset")
                    {
                        var contents = PrefabUtility.LoadPrefabContents(path);
                        try
                        {
                            contents.layer = 2;
                            Assert.That(PrefabUtility.SaveAsPrefabAsset(contents, path), Is.Not.Null);
                        }
                        finally { PrefabUtility.UnloadPrefabContents(contents); }
                        prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    }
                    if (edit == "root-activated")
                    {
                        var contents = PrefabUtility.LoadPrefabContents(path);
                        try
                        {
                            contents.SetActive(false);
                            Assert.That(PrefabUtility.SaveAsPrefabAsset(contents, path), Is.Not.Null);
                        }
                        finally { PrefabUtility.UnloadPrefabContents(contents); }
                        prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    }
                    var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scenario.SecondRoot.scene);
                    instance.transform.localPosition = new Vector3(2f, 0f, -3f);
                    Assert.That(instance.transform.childCount, Is.EqualTo(1));
                    var part = instance.transform.GetChild(0).gameObject;
                    var assetBytes = File.ReadAllBytes(path);
                    if (rootSettings)
                    {
                        if (edit == "root-settings-reset-layer" || edit == "root-settings-default-reset")
                        {
                            Assert.That(prefab.layer, Is.EqualTo(2));
                            instance.layer = 0;
                            if (edit == "root-settings-reset-layer") instance.tag = "Player";
                        }
                        else
                        {
                            instance.tag = "Player";
                            instance.layer = 2;
                            GameObjectUtility.SetStaticEditorFlags(instance, StaticEditorFlags.BatchingStatic);
                        }
                        PrefabUtility.RecordPrefabInstancePropertyModifications(instance);
                        if (edit == "root-settings-and-child-layer")
                        {
                            part.layer = 2;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(part);
                        }
                        if (edit == "root-settings-and-component") Undo.AddComponent<BoxCollider>(part);
                        Assert.That(PrefabUtility.HasPrefabInstanceAnyOverrides(instance, false), Is.True);
                    }
                    if (toggle)
                    {
                        instance.SetActive(!prefab.activeSelf);
                        PrefabUtility.RecordPrefabInstancePropertyModifications(instance);
                        if (edit == "root-deactivated-and-child-active")
                        {
                            part.SetActive(false);
                            PrefabUtility.RecordPrefabInstancePropertyModifications(part);
                        }
                        Assert.That(PrefabUtility.HasPrefabInstanceAnyOverrides(instance, false), Is.True);
                    }
                    var scaled = edit.StartsWith("root-scale", StringComparison.Ordinal);
                    var scale = new Vector3(2f, 0.5f, 1.5f);
                    if (scaled)
                    {
                        instance.transform.localScale = scale;
                        PrefabUtility.RecordPrefabInstancePropertyModifications(instance.transform);
                        Assert.That(PrefabUtility.HasPrefabInstanceAnyOverrides(instance, false), Is.True);
                    }
                    if (edit == "child-name" || edit == "mixed-property" || edit == "added-component" || edit == "root-scale-and-name" || edit == "root-settings-and-name" || edit == "child-scale-and-name")
                    {
                        part.name = "Changed inside the instance";
                        PrefabUtility.RecordPrefabInstancePropertyModifications(part);
                        Assert.That(PrefabUtility.HasPrefabInstanceAnyOverrides(instance, false), Is.True);
                    }
                    var partScale = new Vector3(0.5f, 2f, 1.25f);
                    if (edit == "mixed-property" || scaledChild)
                    {
                        part.transform.localScale = partScale;
                        PrefabUtility.RecordPrefabInstancePropertyModifications(part.transform);
                        if (edit == "child-scale-and-position")
                        {
                            part.transform.localPosition = Vector3.right;
                            PrefabUtility.RecordPrefabInstancePropertyModifications(part.transform);
                        }
                        if (edit == "child-scale-and-component") Undo.AddComponent<BoxCollider>(part);
                    }
                    if (edit == "added-component" || edit == "root-scale-and-component") Undo.AddComponent<BoxCollider>(part);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();

                    if (edit == "mixed-property" || edit == "added-component" || edit == "root-scale-and-component" ||
                        edit == "root-activated" || edit == "root-deactivated-legacy" || edit == "root-deactivated-and-child-active" ||
                        edit == "root-settings-default-reset" || edit == "root-settings-legacy" ||
                        edit == "root-settings-and-child-layer" || edit == "root-settings-and-component" ||
                        edit == "child-scale-legacy" || edit == "child-scale-and-position" || edit == "child-scale-and-component")
                    {
                        Assert.That(scenario.SentOperations, Is.Empty, "Do not publish a partial instance.");
                        Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("Prefab"));
                        Assert.That(instance != null && part != null, Is.True);
                        Assert.That(File.ReadAllBytes(path), Is.EqualTo(assetBytes));
                        if (edit == "root-settings-and-child-layer") Assert.That(part.layer, Is.EqualTo(2));
                        if (edit == "root-settings-and-component") Assert.That(part.GetComponent<BoxCollider>(), Is.Not.Null);
                        if (rootSettings) Assert.That(instance.layer, Is.EqualTo(edit == "root-settings-default-reset" ? 0 : 2));
                        if (scaledChild) Assert.That(part.transform.localScale, Is.EqualTo(partScale));
                        return;
                    }
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), TeamForgeHierarchySyncService.Status);
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.kind, Is.EqualTo("create_object"));
                    Assert.That(sent.prefabAssetGuid, Is.EqualTo(AssetDatabase.AssetPathToGUID(path)));
                    Assert.That(sent.localPosition.x, Is.EqualTo(2f));
                    if (toggle)
                    {
                        Assert.That(sent.activeState, Is.EqualTo("inactive"));
                        Assert.That(sent.prefabParts[0].activeState, Is.EqualTo("active"));
                        Assert.That(prefab.activeSelf, Is.Not.EqualTo(instance.activeSelf));
                    }
                    if (scaled)
                    {
                        Assert.That(new Vector3(sent.localScale.x, sent.localScale.y, sent.localScale.z), Is.EqualTo(scale));
                        Assert.That(prefab.transform.localScale, Is.EqualTo(Vector3.one));
                    }
                    if (rootSettings)
                    {
                        Assert.That(sent.tag, Is.EqualTo("Player"));
                        Assert.That(sent.layer, Is.EqualTo(edit == "root-settings-reset-layer" ? 0 : 2));
                        Assert.That(sent.staticFlags, Is.EqualTo(edit == "root-settings-reset-layer" ? 0 : (int)StaticEditorFlags.BatchingStatic));
                        Assert.That(prefab.tag, Is.EqualTo("Untagged"));
                        Assert.That(prefab.layer, Is.EqualTo(edit == "root-settings-reset-layer" ? 2 : 0));
                        Assert.That(GameObjectUtility.GetStaticEditorFlags(prefab), Is.EqualTo((StaticEditorFlags)0));
                        Assert.That(File.ReadAllBytes(path), Is.EqualTo(assetBytes));
                    }
                    Assert.That(sent.prefabParts, Has.Length.EqualTo(1));
                    Assert.That(sent.prefabParts[0].parentObjectId, Is.EqualTo(sent.objectId));
                    Assert.That(sent.prefabParts[0].siblingIndex, Is.Zero);
                    Assert.That(sent.prefabParts[0].name, Is.EqualTo(part.name));
                    if (rootSettings)
                    {
                        Assert.That(sent.prefabParts[0].tag, Is.EqualTo(prefab.transform.GetChild(0).tag));
                        Assert.That(sent.prefabParts[0].layer, Is.EqualTo(prefab.transform.GetChild(0).gameObject.layer));
                        Assert.That(sent.prefabParts[0].staticFlags, Is.EqualTo((int)GameObjectUtility.GetStaticEditorFlags(prefab.transform.GetChild(0).gameObject)));
                    }
                    Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(part, out var partId), Is.True);
                    Assert.That(sent.prefabParts[0].objectId, Is.EqualTo(partId));
                    var json = TeamForgePrimitiveHierarchyWire.SerializeOperation(sent);
                    Assert.That(json, Does.Contain("\"prefabAssetGuid\""));
                    Assert.That(json, Does.Contain("\"prefabParts\""));
                    if (scaledChild)
                    {
                        Assert.That(sent.prefabChildScaleIds, Is.EqualTo(new[] { partId }));
                        Assert.That(sent.prefabSourceOrderHash, Has.Length.EqualTo(64));
                        Assert.That(new Vector3(sent.prefabParts[0].localScale.x, sent.prefabParts[0].localScale.y, sent.prefabParts[0].localScale.z),
                            Is.EqualTo(partScale));
                        Assert.That(prefab.transform.GetChild(0).localScale, Is.EqualTo(Vector3.one));
                        Assert.That(json, Does.Contain("\"prefabChildScaleIds\""));
                        Assert.That(File.ReadAllBytes(path), Is.EqualTo(assetBytes));
                    }
                    else Assert.That(json, Does.Not.Contain("\"prefabChildScaleIds\""));
                }
            }
            finally
            {
                childScale.SetValue(null, oldChildScale);
                sourceOrder.SetValue(null, oldOrder);
                settings.SetValue(null, oldSettings);
                active.SetValue(null, oldActive);
                available.SetValue(null, was);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TeammatesPrefabIsBuiltFromTheProjectAssetWithSharedIds(bool missingAsset)
        {
            var path = $"Assets/__TeamForgeTeammatePrefab_{Guid.NewGuid():N}.prefab";
            var source = new GameObject("Lamp");
            for (var index = 0; index < 2; index++)
            {
                var bulb = new GameObject("Bulb");
                bulb.transform.SetParent(source.transform, false);
                bulb.AddComponent<BoxCollider>().center = new Vector3(index + 1f, 0f, 0f);
            }
            try
            {
                var prefab = PrefabUtility.SaveAsPrefabAsset(source, path);
                Assert.That(prefab, Is.Not.Null);
            }
            finally { Object.DestroyImmediate(source); }
            try
            {
                using (var scenario = new SceneLifecycleScenario())
                {
                    const string rootId = "tf:abcdefabcdefabcdefabcdefabcdef11";
                    const string partId = "tf:abcdefabcdefabcdefabcdefabcdef12";
                    const string otherPartId = "tf:abcdefabcdefabcdefabcdefabcdef13";
                    var assetBytes = File.ReadAllBytes(path);
                    var guid = missingAsset ? "0123456789abcdef0123456789abcdef" : AssetDatabase.AssetPathToGUID(path);
                    var before = scenario.FirstRoot.transform.childCount;
                    scenario.ReceiveTeammateChange("create_object", rootId, new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = rootId, Name = "Lamp", PrefabAssetGuid = guid,
                        ParentObjectId = scenario.FirstRootId, SiblingIndex = before,
                        Transform = new TeamForgeTransformState { LocalPosition = new Vector3(1f, 2f, 3f) },
                    }, new[]
                    {
                        new TeamForgeHierarchyState
                        {
                            SceneId = scenario.FirstSceneId, ObjectId = partId, Name = "Renamed Bulb", PrefabPart = true,
                            ParentObjectId = rootId, SiblingIndex = 0, Transform = new TeamForgeTransformState(),
                        },
                        new TeamForgeHierarchyState
                        {
                            SceneId = scenario.FirstSceneId, ObjectId = otherPartId, Name = "Bulb", PrefabPart = true,
                            ParentObjectId = rootId, SiblingIndex = 1, Transform = new TeamForgeTransformState(),
                        },
                    });
                    scenario.Update();

                    if (missingAsset)
                    {
                        Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                        Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("not in this Project"));
                        Assert.That(scenario.FirstRoot.transform.childCount, Is.EqualTo(before), "Nothing partial is built.");
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out _), Is.False);
                        return;
                    }
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out var root), Is.True,
                        TeamForgeHierarchySyncService.Status);
                    Assert.That(PrefabUtility.IsOutermostPrefabInstanceRoot(root), Is.True);
                    Assert.That(AssetDatabase.GetAssetPath(PrefabUtility.GetCorrespondingObjectFromSource(root)), Is.EqualTo(path));
                    Assert.That(root.transform.parent, Is.EqualTo(scenario.FirstRoot.transform));
                    Assert.That(root.transform.localPosition, Is.EqualTo(new Vector3(1f, 2f, 3f)));
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(partId, out var bulb), Is.True);
                    Assert.That(bulb, Is.EqualTo(root.transform.GetChild(0).gameObject));
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(otherPartId, out var otherBulb), Is.True);
                    Assert.That(otherBulb, Is.EqualTo(root.transform.GetChild(1).gameObject));
                    var originalRoot = AssetDatabase.LoadAssetAtPath<GameObject>(path).transform;
                    var firstSource = PrefabUtility.GetCorrespondingObjectFromSource(bulb);
                    var secondSource = PrefabUtility.GetCorrespondingObjectFromSource(otherBulb);
                    Assert.That(firstSource, Is.EqualTo(originalRoot.GetChild(0).gameObject));
                    Assert.That(secondSource, Is.EqualTo(originalRoot.GetChild(1).gameObject));
                    Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(firstSource, out string firstGuid, out long firstId), Is.True);
                    Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(secondSource, out string secondGuid, out long secondId), Is.True);
                    Assert.That(firstGuid, Is.EqualTo(guid));
                    Assert.That(secondGuid, Is.EqualTo(guid));
                    Assert.That(firstId, Is.Not.EqualTo(secondId));
                    Assert.That(bulb.GetComponent<BoxCollider>().center.x, Is.EqualTo(1f));
                    Assert.That(otherBulb.GetComponent<BoxCollider>().center.x, Is.EqualTo(2f));
                    Assert.That(bulb.name, Is.EqualTo("Renamed Bulb"));
                    Assert.That(otherBulb.name, Is.EqualTo("Bulb"));
                    Assert.That(firstSource.name, Is.EqualTo("Bulb"));
                    Assert.That(secondSource.name, Is.EqualTo("Bulb"));
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(assetBytes));
                }
            }
            finally { AssetDatabase.DeleteAsset(path); }
        }

        // A placed Prefab that keeps its shared ID after a local Unpack or a
        // swap to another Prefab asset is refused on rejoin, never treated as
        // the shared instance or replaced (#1143, #600).
        [TestCase("matching")]
        [TestCase("unpacked")]
        [TestCase("different-source")]
        public void RejoinRefusesAPlacedPrefabThatNoLongerUsesTheSharedAsset(string localState)
        {
            var unpackBeforeRejoin = localState == "unpacked";
            var swapBeforeRejoin = localState == "different-source";
            var path = $"Assets/__TeamForgeTeammatePrefab_{Guid.NewGuid():N}.prefab";
            var replacementPath = $"Assets/__TeamForgeReplacementPrefab_{Guid.NewGuid():N}.prefab";
            var source = new GameObject("Lamp");
            new GameObject("Bulb").transform.SetParent(source.transform, false);
            try
            {
                var prefab = PrefabUtility.SaveAsPrefabAsset(source, path);
                Assert.That(prefab, Is.Not.Null);
            }
            finally { Object.DestroyImmediate(source); }
            try
            {
                using (var scenario = new SceneLifecycleScenario())
                {
                    const string rootId = "tf:abcdefabcdefabcdefabcdefabcdef11";
                    const string partId = "tf:abcdefabcdefabcdefabcdefabcdef12";
                    var guid = AssetDatabase.AssetPathToGUID(path);
                    var before = scenario.FirstRoot.transform.childCount;
                    scenario.ReceiveTeammateChange("create_object", rootId, new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = rootId, Name = "Lamp", PrefabAssetGuid = guid,
                        ParentObjectId = scenario.FirstRootId, SiblingIndex = before,
                        Transform = new TeamForgeTransformState { LocalPosition = new Vector3(1f, 2f, 3f) },
                    }, new[]
                    {
                        new TeamForgeHierarchyState
                        {
                            SceneId = scenario.FirstSceneId, ObjectId = partId, Name = "Bulb", PrefabPart = true,
                            ParentObjectId = rootId, SiblingIndex = 0, Transform = new TeamForgeTransformState(),
                        },
                    });
                    scenario.Update();

                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out var root), Is.True,
                        TeamForgeHierarchySyncService.Status);
                    Assert.That(PrefabUtility.IsOutermostPrefabInstanceRoot(root), Is.True);
                    Assert.That(AssetDatabase.GetAssetPath(PrefabUtility.GetCorrespondingObjectFromSource(root)), Is.EqualTo(path));
                    Assert.That(root.transform.parent, Is.EqualTo(scenario.FirstRoot.transform));
                    Assert.That(root.transform.localPosition, Is.EqualTo(new Vector3(1f, 2f, 3f)));
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(partId, out var bulb), Is.True);
                    Assert.That(bulb, Is.EqualTo(root.transform.GetChild(0).gameObject));

                    if (unpackBeforeRejoin)
                        PrefabUtility.UnpackPrefabInstance(root, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
                    if (swapBeforeRejoin)
                    {
                        Assert.That(AssetDatabase.CopyAsset(path, replacementPath), Is.True);
                        var replacementGuid = AssetDatabase.AssetPathToGUID(replacementPath);
                        Assert.That(replacementGuid, Is.Not.Empty.And.Not.EqualTo(guid));
                        var replacement = AssetDatabase.LoadAssetAtPath<GameObject>(replacementPath);
                        Assert.That(replacement, Is.Not.Null);
                        PrefabUtility.ReplacePrefabAssetOfPrefabInstance(root, replacement,
                            new PrefabReplacingSettings { objectMatchMode = ObjectMatchMode.ByHierarchy },
                            InteractionMode.AutomatedAction);
                        // Keep the shared name: this case changes only the Prefab source.
                        root.name = "Lamp";
                        Assert.That(root.transform.GetChild(0).gameObject, Is.SameAs(bulb));
                    }
                    var expectedSource = swapBeforeRejoin ? replacementPath : path;
                    if (!unpackBeforeRejoin)
                        Assert.That(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root), Is.EqualTo(expectedSource));
                    Assert.That(EditorSceneManager.SaveScene(root.scene), Is.True);
                    Assert.That(root.scene.isDirty, Is.False);
                    TeamForgeHierarchyIdentityRegistry.RefreshAndPersist();
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out var beforeRejoin), Is.True);
                    Assert.That(beforeRejoin, Is.SameAs(root), "Only Prefab identity, not the shared object id, changed.");
                    Assert.That(PrefabUtility.IsOutermostPrefabInstanceRoot(root), Is.EqualTo(!unpackBeforeRejoin));

                    var expectRefusal = unpackBeforeRejoin || swapBeforeRejoin;
                    scenario.ReceiveFirstSnapshot(expectRefusal ? "no longer uses the shared Prefab" : null);
                    Assert.That(scenario.SentOperations, Is.Empty);

                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out var afterRejoin), Is.True);
                    Assert.That(afterRejoin, Is.SameAs(root));
                    Assert.That(root.transform.GetChild(0).gameObject, Is.SameAs(bulb));
                    Assert.That(root.transform.localPosition, Is.EqualTo(new Vector3(1f, 2f, 3f)));
                    Assert.That(PrefabUtility.IsOutermostPrefabInstanceRoot(root), Is.EqualTo(!unpackBeforeRejoin));
                    if (!unpackBeforeRejoin)
                        Assert.That(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root), Is.EqualTo(expectedSource));
                    Assert.That(scenario.FirstRoot.transform.childCount, Is.EqualTo(before + 1));
                }
            }
            finally
            {
                if (swapBeforeRejoin) AssetDatabase.DeleteAsset(replacementPath);
                AssetDatabase.DeleteAsset(path);
            }
        }


        [TestCase("matching")]
        [TestCase("missing-tag")]
        [TestCase("unknown-static")]
        [TestCase("legacy")]
        public void TeammatesPrefabRootSettingsAreAppliedAndSavedOrRefusedBeforePlacement(string mode)
        {
            var path = $"Assets/__TeamForgePrefabRootSettings_{Guid.NewGuid():N}.prefab";
            var source = new GameObject("Fixture");
            source.layer = 2;
            new GameObject("Child").transform.SetParent(source.transform, false);
            try { Assert.That(PrefabUtility.SaveAsPrefabAsset(source, path), Is.Not.Null); }
            finally { Object.DestroyImmediate(source); }
            var capability = Field(typeof(TeamForgeConnectionService), "<HierarchyObjectSettingsAvailable>k__BackingField");
            var previous = capability.GetValue(null);
            try
            {
                using (new FrozenTags())
                using (var scenario = new SceneLifecycleScenario())
                {
                    capability.SetValue(null, mode != "legacy");
                    var bytes = File.ReadAllBytes(path);
                    var scene = scenario.FirstRoot.scene;
                    var sceneBytes = File.ReadAllBytes(scene.path);
                    const string rootId = "tf:abcdefabcdefabcdefabcdefabcdef41";
                    const string childId = "tf:abcdefabcdefabcdefabcdefabcdef42";
                    var index = scenario.FirstRoot.transform.childCount;
                    scenario.ReceiveTeammateChange("create_object", rootId, new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = rootId, Name = "Fixture",
                        ParentObjectId = scenario.FirstRootId, SiblingIndex = index,
                        PrefabAssetGuid = AssetDatabase.AssetPathToGUID(path),
                        Tag = mode == "missing-tag" ? "TeamForgeMissingTag_" + Guid.NewGuid().ToString("N") : "Player",
                        Layer = 0, StaticFlags = mode == "unknown-static" ? 1 << 29 : (int)StaticEditorFlags.BatchingStatic,
                        Transform = new TeamForgeTransformState { LocalPosition = new Vector3(2f, 3f, 4f) },
                    }, new[]
                    {
                        new TeamForgeHierarchyState
                        {
                            SceneId = scenario.FirstSceneId, ObjectId = childId, Name = "Child", PrefabPart = true,
                            ParentObjectId = rootId, SiblingIndex = 0, Transform = new TeamForgeTransformState(),
                            Tag = "Untagged", Layer = 0, StaticFlags = 0,
                        },
                    });
                    scenario.Update();
                    if (mode != "matching")
                    {
                        Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                        Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain(mode == "missing-tag" ? "not defined" :
                            mode == "unknown-static" ? "Static flags unknown" : "cannot apply the shared Prefab root"));
                        Assert.That(scenario.FirstRoot.transform.childCount, Is.EqualTo(index));
                        Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, rootId, out _), Is.False);
                        Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, childId, out _), Is.False);
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out _), Is.False);
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(childId, out _), Is.False);
                        Assert.That(scene.isDirty, Is.False);
                        Assert.That(File.ReadAllBytes(scene.path), Is.EqualTo(sceneBytes));
                        Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
                        Assert.That(scenario.SentOperations, Is.Empty);
                        return;
                    }

                    void CheckInstance()
                    {
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out var root), Is.True);
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(childId, out var child), Is.True);
                        Assert.That(PrefabUtility.IsOutermostPrefabInstanceRoot(root), Is.True);
                        Assert.That(AssetDatabase.GetAssetPath(PrefabUtility.GetCorrespondingObjectFromSource(root)), Is.EqualTo(path));
                        Assert.That(root.tag, Is.EqualTo("Player"));
                        Assert.That(root.layer, Is.Zero, "A reset from the source's non-default layer is explicit.");
                        Assert.That(GameObjectUtility.GetStaticEditorFlags(root), Is.EqualTo(StaticEditorFlags.BatchingStatic));
                        Assert.That(root.transform.localPosition, Is.EqualTo(new Vector3(2f, 3f, 4f)));
                        Assert.That(child, Is.SameAs(root.transform.GetChild(0).gameObject));
                        Assert.That(child.tag, Is.EqualTo("Untagged"));
                        Assert.That(child.layer, Is.Zero);
                        Assert.That(GameObjectUtility.GetStaticEditorFlags(child), Is.EqualTo((StaticEditorFlags)0));
                        var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                        Assert.That(asset.tag, Is.EqualTo("Untagged"));
                        Assert.That(asset.layer, Is.EqualTo(2));
                        Assert.That(GameObjectUtility.GetStaticEditorFlags(asset), Is.EqualTo((StaticEditorFlags)0));
                        Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(child), Is.EqualTo(asset.transform.GetChild(0).gameObject));
                        Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
                    }

                    CheckInstance();
                    Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                    scenario.ReopenFirstRoot();
                    scenario.Update();
                    CheckInstance();
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(scenario.SentOperations, Is.Empty);
                }
            }
            finally
            {
                capability.SetValue(null, previous);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase("matching")]
        [TestCase("active-legacy")]
        [TestCase("settings-legacy")]
        [TestCase("missing-tag")]
        [TestCase("unknown-static")]
        [TestCase("legacy-defaults")]
        public void PrefabChildFlagsUseExactSourceAndRefuseBeforePlacement(string mode)
        {
            var path = $"Assets/__TeamForgePrefabChildFlags_{Guid.NewGuid():N}.prefab";
            var source = new GameObject("Fixture");
            var left = new GameObject("Twin");
            var right = new GameObject("Twin");
            left.transform.SetParent(source.transform, false);
            right.transform.SetParent(source.transform, false);
            left.transform.localPosition = Vector3.left;
            right.transform.localPosition = Vector3.right;
            try { Assert.That(PrefabUtility.SaveAsPrefabAsset(source, path), Is.Not.Null); }
            finally { Object.DestroyImmediate(source); }
            var connection = typeof(TeamForgeConnectionService);
            var active = Field(connection, "<HierarchyActiveStateAvailable>k__BackingField");
            var settings = Field(connection, "<HierarchyObjectSettingsAvailable>k__BackingField");
            var witnessed = Field(connection, "<PrefabSourceOrderAvailable>k__BackingField");
            var saved = new[] { active.GetValue(null), settings.GetValue(null), witnessed.GetValue(null) };
            try
            {
                using (new FrozenTags())
                using (var scenario = new SceneLifecycleScenario())
                {
                    var defaults = mode == "legacy-defaults";
                    active.SetValue(null, mode != "active-legacy" && !defaults);
                    settings.SetValue(null, mode != "settings-legacy" && !defaults);
                    witnessed.SetValue(null, true);
                    var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    var order = (string)typeof(TeamForgeHierarchySyncService)
                        .GetMethod("PrefabSourceOrderHash", BindingFlags.Static | BindingFlags.NonPublic)
                        .Invoke(null, new object[] { asset });
                    Assert.That(order, Has.Length.EqualTo(64));
                    var assetBytes = File.ReadAllBytes(path);
                    var scene = scenario.FirstRoot.scene;
                    var sceneBytes = File.ReadAllBytes(scene.path);
                    var index = scenario.FirstRoot.transform.childCount;
                    const string rootId = "tf:abcdefabcdefabcdefabcdefabcdef61";
                    const string leftId = "tf:abcdefabcdefabcdefabcdefabcdef62";
                    const string rightId = "tf:abcdefabcdefabcdefabcdefabcdef63";
                    scenario.ReceiveTeammateChange("create_object", rootId, new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = rootId, Name = "Fixture",
                        ParentObjectId = scenario.FirstRootId, SiblingIndex = index,
                        PrefabAssetGuid = AssetDatabase.AssetPathToGUID(path), PrefabSourceOrderHash = order,
                        Transform = new TeamForgeTransformState(),
                    }, new[]
                    {
                        new TeamForgeHierarchyState
                        {
                            SceneId = scenario.FirstSceneId, ObjectId = leftId, Name = "Twin", PrefabPart = true,
                            ParentObjectId = rootId, SiblingIndex = 0,
                            Transform = new TeamForgeTransformState { LocalPosition = Vector3.left },
                            ActiveState = defaults ? TeamForgeHierarchyState.Active : TeamForgeHierarchyState.Inactive,
                            Tag = defaults ? "Untagged" : mode == "missing-tag" ? "TeamForgeMissingTag_" + Guid.NewGuid().ToString("N") : "Player",
                            Layer = defaults ? 0 : 3,
                            StaticFlags = defaults ? 0 : mode == "unknown-static" ? 1 << 29 : (int)StaticEditorFlags.BatchingStatic,
                        },
                        new TeamForgeHierarchyState
                        {
                            SceneId = scenario.FirstSceneId, ObjectId = rightId, Name = "Twin", PrefabPart = true,
                            ParentObjectId = rootId, SiblingIndex = 1,
                            Transform = new TeamForgeTransformState { LocalPosition = Vector3.right },
                            ActiveState = TeamForgeHierarchyState.Active, Tag = "Untagged", Layer = 0, StaticFlags = 0,
                        },
                    });
                    scenario.Update();
                    if (mode != "matching" && !defaults)
                    {
                        Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False, TeamForgeHierarchySyncService.Status);
                        Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain(mode == "active-legacy" ? "Prefab active state" :
                            mode == "settings-legacy" ? "Prefab child's Tag" : mode == "missing-tag" ? "not defined" : "Static flags unknown"));
                        Assert.That(scenario.FirstRoot.transform.childCount, Is.EqualTo(index));
                        foreach (var id in new[] { rootId, leftId, rightId })
                        {
                            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(id, out _), Is.False);
                            Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, id, out _), Is.False);
                        }
                        Assert.That(scene.isDirty, Is.False);
                        Assert.That(File.ReadAllBytes(scene.path), Is.EqualTo(sceneBytes));
                        Assert.That(File.ReadAllBytes(path), Is.EqualTo(assetBytes));
                        Assert.That(scenario.SentOperations, Is.Empty);
                        return;
                    }
                    void Check()
                    {
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out var root), Is.True);
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(leftId, out var first), Is.True);
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rightId, out var second), Is.True);
                        Assert.That(root.activeSelf, Is.True);
                        Assert.That(first, Is.SameAs(root.transform.GetChild(0).gameObject));
                        Assert.That(second, Is.SameAs(root.transform.GetChild(1).gameObject));
                        Assert.That(first.activeSelf, Is.EqualTo(defaults));
                        Assert.That(first.tag, Is.EqualTo(defaults ? "Untagged" : "Player"));
                        Assert.That(first.layer, Is.EqualTo(defaults ? 0 : 3));
                        Assert.That(GameObjectUtility.GetStaticEditorFlags(first), Is.EqualTo(defaults ? (StaticEditorFlags)0 : StaticEditorFlags.BatchingStatic));
                        Assert.That(first.transform.localPosition, Is.EqualTo(Vector3.left));
                        Assert.That(second.activeSelf, Is.True);
                        Assert.That(second.tag, Is.EqualTo("Untagged"));
                        Assert.That(second.layer, Is.Zero);
                        Assert.That(GameObjectUtility.GetStaticEditorFlags(second), Is.EqualTo((StaticEditorFlags)0));
                        Assert.That(second.transform.localPosition, Is.EqualTo(Vector3.right));
                        var original = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                        Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(first), Is.EqualTo(original.transform.GetChild(0).gameObject));
                        Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(second), Is.EqualTo(original.transform.GetChild(1).gameObject));
                        Assert.That(original.transform.GetChild(0).gameObject.activeSelf, Is.True);
                        Assert.That(original.transform.GetChild(0).gameObject.tag, Is.EqualTo("Untagged"));
                        Assert.That(original.transform.GetChild(0).gameObject.layer, Is.Zero);
                        Assert.That(File.ReadAllBytes(path), Is.EqualTo(assetBytes));
                    }
                    Check();
                    Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                    scenario.ReopenFirstRoot();
                    scenario.Update();
                    Check();
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(scenario.SentOperations, Is.Empty);
                }
            }
            finally
            {
                active.SetValue(null,saved[0]); settings.SetValue(null,saved[1]); witnessed.SetValue(null,saved[2]);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase("disable")]
        [TestCase("enable")]
        [TestCase("legacy")]
        [TestCase("two-children")]
        [TestCase("mixed")]
        public void NativePrefabChildCheckboxPlacementIsWitnessedOrKeptLocal(string mode)
        {
            var path = $"Assets/__TeamForgeNativeChildActive_{Guid.NewGuid():N}.prefab";
            var source = new GameObject("Fixture");
            var first = new GameObject("Twin");
            var second = new GameObject("Twin");
            first.transform.SetParent(source.transform, false);
            second.transform.SetParent(source.transform, false);
            first.SetActive(mode != "enable");
            source.SetActive(false);
            try { Assert.That(PrefabUtility.SaveAsPrefabAsset(source, path), Is.Not.Null); }
            finally { Object.DestroyImmediate(source); }
            var connection = typeof(TeamForgeConnectionService);
            var fields = new[] { "PrefabInstanceCreateAvailable", "PrefabSourceOrderAvailable",
                "PrefabChildScaleAvailable", "PrefabChildActiveAvailable", "HierarchyActiveStateAvailable" }
                .Select(name => Field(connection, "<" + name + ">k__BackingField")).ToArray();
            var saved = fields.Select(field => field.GetValue(null)).ToArray();
            try
            {
                using (var scenario = new SceneLifecycleScenario())
                {
                    foreach (var field in fields) field.SetValue(null, true);
                    fields[3].SetValue(null, mode != "legacy");
                    var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    var bytes = File.ReadAllBytes(path);
                    var instance = (GameObject)PrefabUtility.InstantiatePrefab(asset, scenario.SecondRoot.scene);
                    var edited = instance.transform.GetChild(0).gameObject;
                    var other = instance.transform.GetChild(1).gameObject;
                    var desired = !edited.activeSelf;
                    edited.SetActive(desired);
                    PrefabUtility.RecordPrefabInstancePropertyModifications(edited);
                    if (mode == "two-children")
                    {
                        other.SetActive(false);
                        PrefabUtility.RecordPrefabInstancePropertyModifications(other);
                    }
                    if (mode == "mixed") Undo.AddComponent<BoxCollider>(edited);
                    Assert.That(edited.activeInHierarchy, Is.False);
                    Assert.That(other.activeInHierarchy, Is.False);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    if (mode == "legacy" || mode == "two-children" || mode == "mixed")
                    {
                        Assert.That(scenario.SentOperations, Is.Empty);
                        Assert.That(edited.activeSelf, Is.EqualTo(desired));
                    }
                    else
                    {
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), TeamForgeHierarchySyncService.Status);
                        var message = scenario.SentOperations[0];
                        Assert.That(message.kind, Is.EqualTo("create_object"));
                        Assert.That(message.activeState, Is.EqualTo("inactive"));
                        Assert.That(message.prefabParts, Has.Length.EqualTo(2));
                        Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(edited, out var id), Is.True);
                        Assert.That(message.prefabChildActiveIds, Is.EqualTo(new[] { id }));
                        Assert.That(message.prefabChildScaleIds, Is.Null);
                        Assert.That(message.prefabParts[0].objectId, Is.EqualTo(id));
                        Assert.That(message.prefabParts[0].activeState, Is.EqualTo(desired ? "active" : "inactive"));
                        Assert.That(message.prefabParts[1].activeState, Is.EqualTo("active"));
                        Assert.That(message.prefabSourceOrderHash, Has.Length.EqualTo(64));
                        Assert.That(TeamForgePrimitiveHierarchyWire.SerializeOperation(message), Does.Contain("\"prefabChildActiveIds\""));
                    }
                    var twin = (GameObject)PrefabUtility.InstantiatePrefab(asset, scenario.SecondRoot.scene);
                    Assert.That(twin.transform.GetChild(0).gameObject.activeSelf, Is.EqualTo(!desired));
                    Assert.That(asset.transform.GetChild(0).gameObject.activeSelf, Is.EqualTo(!desired));
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
                }
            }
            finally
            {
                for (var index = 0; index < fields.Length; index++) fields[index].SetValue(null, saved[index]);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase("disable")]
        [TestCase("enable")]
        [TestCase("legacy")]
        [TestCase("wrong-witness")]
        public void WitnessedPrefabChildCheckboxAppliesToExactChildAndNeverReplaysOldValue(string mode)
        {
            var path = $"Assets/__TeamForgeSharedChildActive_{Guid.NewGuid():N}.prefab";
            var source = new GameObject("Fixture");
            var first = new GameObject("Twin");
            var second = new GameObject("Twin");
            first.transform.SetParent(source.transform, false);
            second.transform.SetParent(source.transform, false);
            first.SetActive(mode != "enable");
            source.SetActive(false);
            try { Assert.That(PrefabUtility.SaveAsPrefabAsset(source, path), Is.Not.Null); }
            finally { Object.DestroyImmediate(source); }
            var connection = typeof(TeamForgeConnectionService);
            var fields = new[] { "PrefabInstanceCreateAvailable", "PrefabSourceOrderAvailable",
                "PrefabChildScaleAvailable", "PrefabChildActiveAvailable", "HierarchyActiveStateAvailable" }
                .Select(name => Field(connection, "<" + name + ">k__BackingField")).ToArray();
            var saved = fields.Select(field => field.GetValue(null)).ToArray();
            var revisionField = Field(typeof(TeamForgeHierarchySyncService), "_appliedHierarchyRevision");
            var oldRevision = revisionField.GetValue(null);
            try
            {
                using (var scenario = new SceneLifecycleScenario())
                {
                    foreach (var field in fields) field.SetValue(null, true);
                    fields[3].SetValue(null, mode != "legacy");
                    revisionField.SetValue(null, 0L);
                    var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    var bytes = File.ReadAllBytes(path);
                    var desired = mode == "enable";
                    var witness = (string)typeof(TeamForgeHierarchySyncService)
                        .GetMethod("PrefabSourceOrderHash", BindingFlags.Static | BindingFlags.NonPublic)
                        .Invoke(null, new object[] { asset });
                    var scene = scenario.FirstRoot.scene;
                    var index = scenario.FirstRoot.transform.childCount;
                    var sceneBytes = File.ReadAllBytes(scene.path);
                    var revision = TeamForgeAuthorityView.Current.SessionRevision + 1;
                    const string rootId = "tf:abcdefabcdefabcdefabcdefabcdef71";
                    const string firstId = "tf:abcdefabcdefabcdefabcdefabcdef72";
                    const string secondId = "tf:abcdefabcdefabcdefabcdefabcdef73";
                    var rootRow = new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = rootId, Name = "Fixture",
                        ParentObjectId = scenario.FirstRootId, SiblingIndex = index, ActiveState = "inactive",
                        PrefabAssetGuid = AssetDatabase.AssetPathToGUID(path),
                        PrefabSourceOrderHash = mode == "wrong-witness" ? new string('0', 64) : witness,
                        CreatedRevision = revision, HierarchyRevision = revision,
                    };
                    var marked = new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = firstId, Name = "Twin",
                        ParentObjectId = rootId, SiblingIndex = 0, PrefabPart = true, PrefabChildActive = true,
                        ActiveState = desired ? "active" : "inactive", CreatedRevision = revision, HierarchyRevision = revision,
                    };
                    var unmarked = new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = secondId, Name = "Twin",
                        ParentObjectId = rootId, SiblingIndex = 1, PrefabPart = true,
                        ActiveState = "active", CreatedRevision = revision, HierarchyRevision = revision,
                    };
                    var receipt = new HierarchyAppliedMessage
                    {
                        type = "hierarchy_applied", operationId = Guid.NewGuid().ToString("N"), userId = "checkbox-peer",
                        kind = "create_object", sceneId = scenario.FirstSceneId, objectId = rootId,
                        baseRevision = revision - 1, serverRevision = revision, deletedObjectIds = Array.Empty<string>(),
                        changedObjects = new[] { rootRow.ToRecord(), marked.ToRecord(), unmarked.ToRecord() },
                    };
                    var receive = typeof(TeamForgeHierarchySyncService).GetMethod("HandleHierarchyApplied", BindingFlags.Static | BindingFlags.NonPublic);
                    receive.Invoke(null, new object[] { receipt });
                    scenario.Update();
                    if (mode == "legacy" || mode == "wrong-witness")
                    {
                        Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False, TeamForgeHierarchySyncService.Status);
                        Assert.That(scenario.FirstRoot.transform.childCount, Is.EqualTo(index));
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(firstId, out _), Is.False);
                        Assert.That(File.ReadAllBytes(scene.path), Is.EqualTo(sceneBytes));
                        Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
                        return;
                    }
                    void Check(bool expected)
                    {
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out var root), Is.True);
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(firstId, out var a), Is.True);
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(secondId, out var b), Is.True);
                        Assert.That(a, Is.SameAs(root.transform.GetChild(0).gameObject));
                        Assert.That(b, Is.SameAs(root.transform.GetChild(1).gameObject));
                        Assert.That(a.activeSelf, Is.EqualTo(expected));
                        Assert.That(a.activeInHierarchy, Is.False);
                        Assert.That(b.activeSelf, Is.True);
                        Assert.That(b.activeInHierarchy, Is.False);
                        Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(a), Is.EqualTo(asset.transform.GetChild(0).gameObject));
                        Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(b), Is.EqualTo(asset.transform.GetChild(1).gameObject));
                        Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
                    }
                    Check(desired);
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, firstId, out var row), Is.True);
                    Assert.That(row.PrefabChildActive, Is.True);
                    Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                    scenario.ReopenFirstRoot();
                    scenario.Update();
                    Check(desired);
                    var later = marked.Clone();
                    later.ActiveState = desired ? "inactive" : "active";
                    later.HierarchyRevision = revision + 1;
                    receive.Invoke(null, new object[] { new HierarchyAppliedMessage
                    {
                        type = "hierarchy_applied", operationId = Guid.NewGuid().ToString("N"), userId = "checkbox-peer",
                        kind = "set_active_state", sceneId = scenario.FirstSceneId, objectId = firstId,
                        baseRevision = revision, serverRevision = revision + 1, deletedObjectIds = Array.Empty<string>(),
                        changedObjects = new[] { later.ToRecord() },
                    }});
                    scenario.Update();
                    Check(!desired);
                    receive.Invoke(null, new object[] { receipt });
                    scenario.Update();
                    Check(!desired);
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(scenario.SentOperations, Is.Empty);
                }
            }
            finally
            {
                revisionField.SetValue(null, oldRevision);
                for (var index = 0; index < fields.Length; index++) fields[index].SetValue(null, saved[index]);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase("matching")]
        [TestCase("legacy")]
        [TestCase("missing-witness")]
        [TestCase("wrong-witness")]
        [TestCase("rect-child")]
        public void WitnessedPrefabChildScaleAppliesOnlyToExactPartOrRefusesAtomically(string mode)
        {
            var path = $"Assets/__TeamForgePrefabChildScale_{Guid.NewGuid():N}.prefab";
            var source = new GameObject("Fixture");
            var left = mode == "rect-child" ? new GameObject("Twin", typeof(RectTransform)) : new GameObject("Twin");
            var right = new GameObject("Twin");
            left.transform.SetParent(source.transform, false);
            right.transform.SetParent(source.transform, false);
            left.transform.localPosition = Vector3.left;
            left.transform.localRotation = Quaternion.Euler(0f, 30f, 0f);
            right.transform.localPosition = Vector3.right;
            left.AddComponent<BoxCollider>().center = Vector3.left;
            right.AddComponent<BoxCollider>().center = Vector3.right;
            try { Assert.That(PrefabUtility.SaveAsPrefabAsset(source, path), Is.Not.Null); }
            finally { Object.DestroyImmediate(source); }
            var connection = typeof(TeamForgeConnectionService);
            var witnessed = Field(connection, "<PrefabSourceOrderAvailable>k__BackingField");
            var capability = Field(connection, "<PrefabChildScaleAvailable>k__BackingField");
            var oldWitness = witnessed.GetValue(null);
            var oldCapability = capability.GetValue(null);
            var revisionField = Field(typeof(TeamForgeHierarchySyncService), "_appliedHierarchyRevision");
            var oldRevision = revisionField.GetValue(null);
            try
            {
                using (var scenario = new SceneLifecycleScenario())
                {
                    witnessed.SetValue(null, true);
                    capability.SetValue(null, mode != "legacy");
                    revisionField.SetValue(null, 0L);
                    var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    var actualWitness = (string)typeof(TeamForgeHierarchySyncService)
                        .GetMethod("PrefabSourceOrderHash", BindingFlags.Static | BindingFlags.NonPublic)
                        .Invoke(null, new object[] { asset });
                    Assert.That(actualWitness, Has.Length.EqualTo(64));
                    var bytes = File.ReadAllBytes(path);
                    var scene = scenario.FirstRoot.scene;
                    var sceneBytes = File.ReadAllBytes(scene.path);
                    const string rootId = "tf:abcdefabcdefabcdefabcdefabcdef51";
                    const string leftId = "tf:abcdefabcdefabcdefabcdefabcdef52";
                    const string rightId = "tf:abcdefabcdefabcdefabcdefabcdef53";
                    var index = scenario.FirstRoot.transform.childCount;
                    var desired = new Vector3(0.5f, 2f, 1.25f);
                    // Use ordinary poses even for the malformed RectTransform case:
                    // the asset, not an untrusted row flag, must prove compatibility.
                    var revision = TeamForgeAuthorityView.Current.SessionRevision + 1;
                    var rootRow = new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = rootId, Name = "Fixture",
                        ParentObjectId = scenario.FirstRootId, SiblingIndex = index,
                        PrefabAssetGuid = AssetDatabase.AssetPathToGUID(path),
                        PrefabSourceOrderHash = mode == "missing-witness" ? string.Empty :
                            mode == "wrong-witness" ? new string('0', 64) : actualWitness,
                        Transform = new TeamForgeTransformState(), CreatedRevision = revision, HierarchyRevision = revision,
                    };
                    var children = new[]
                    {
                        new TeamForgeHierarchyState
                        {
                            SceneId = scenario.FirstSceneId, ObjectId = leftId, Name = "Renamed Twin",
                            PrefabPart = true, PrefabChildScale = true, ParentObjectId = rootId, SiblingIndex = 0,
                            Transform = new TeamForgeTransformState { LocalPosition = Vector3.left,
                                LocalRotation = Quaternion.Euler(0f, 30f, 0f), LocalScale = desired },
                            CreatedRevision = revision, HierarchyRevision = revision,
                        },
                        new TeamForgeHierarchyState
                        {
                            SceneId = scenario.FirstSceneId, ObjectId = rightId, Name = "Twin",
                            PrefabPart = true, ParentObjectId = rootId, SiblingIndex = 1,
                            Transform = new TeamForgeTransformState { LocalPosition = Vector3.right },
                            CreatedRevision = revision, HierarchyRevision = revision,
                        },
                    };
                    var receipt = new HierarchyAppliedMessage
                    {
                        type = "hierarchy_applied", operationId = Guid.NewGuid().ToString("N"),
                        userId = "scale-peer", kind = "create_object", sceneId = scenario.FirstSceneId, objectId = rootId,
                        baseRevision = revision - 1, serverRevision = revision,
                        changedObjects = new[] { rootRow.ToRecord(), children[0].ToRecord(), children[1].ToRecord() },
                        deletedObjectIds = Array.Empty<string>(),
                    };
                    var receive = typeof(TeamForgeHierarchySyncService)
                        .GetMethod("HandleHierarchyApplied", BindingFlags.Static | BindingFlags.NonPublic);
                    receive.Invoke(null, new object[] { receipt });
                    scenario.Update();
                    if (mode != "matching")
                    {
                        Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False, TeamForgeHierarchySyncService.Status);
                        Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("Prefab child scale"));
                        Assert.That(scenario.FirstRoot.transform.childCount, Is.EqualTo(index));
                        foreach (var id in new[] { rootId, leftId, rightId })
                        {
                            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(id, out _), Is.False);
                            Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, id, out _), Is.False);
                        }
                        Assert.That(scene.isDirty, Is.False);
                        Assert.That(File.ReadAllBytes(scene.path), Is.EqualTo(sceneBytes));
                        Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
                        Assert.That(scenario.SentOperations, Is.Empty);
                        return;
                    }

                    void CheckInstance()
                    {
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out var root), Is.True);
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(leftId, out var first), Is.True);
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rightId, out var second), Is.True);
                        Assert.That(first, Is.SameAs(root.transform.GetChild(0).gameObject));
                        Assert.That(second, Is.SameAs(root.transform.GetChild(1).gameObject));
                        Assert.That(first.name, Is.EqualTo("Renamed Twin"));
                        Assert.That(first.transform.localScale, Is.EqualTo(desired));
                        Assert.That(first.transform.localPosition, Is.EqualTo(Vector3.left));
                        Assert.That(Quaternion.Angle(first.transform.localRotation, Quaternion.Euler(0f, 30f, 0f)), Is.LessThan(0.01f));
                        Assert.That(second.name, Is.EqualTo("Twin"));
                        Assert.That(second.transform.localScale, Is.EqualTo(Vector3.one));
                        Assert.That(second.transform.localPosition, Is.EqualTo(Vector3.right));
                        Assert.That(first.GetComponent<BoxCollider>().center, Is.EqualTo(Vector3.left));
                        Assert.That(second.GetComponent<BoxCollider>().center, Is.EqualTo(Vector3.right));
                        var original = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                        Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(first), Is.EqualTo(original.transform.GetChild(0).gameObject));
                        Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(second), Is.EqualTo(original.transform.GetChild(1).gameObject));
                        Assert.That(original.transform.GetChild(0).localScale, Is.EqualTo(Vector3.one));
                        Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
                    }
                    CheckInstance();
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, leftId, out var marked), Is.True);
                    Assert.That(marked.PrefabChildScale, Is.True);
                    Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                    scenario.ReopenFirstRoot();
                    scenario.Update();
                    CheckInstance();
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(scenario.SentOperations, Is.Empty);
                    // An identical stale create must not overwrite a later local
                    // scale edit on the already-bound selected child.
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(leftId, out var local), Is.True);
                    var newerShared = marked.Transform.Clone();
                    newerShared.LocalScale = new Vector3(desired.x, desired.y, 1.5f);
                    TeamForgeHierarchySyncService.ObserveAuthoritativeTransform(scenario.FirstSceneId, leftId, newerShared, revision + 1);
                    var laterScale = new Vector3(desired.x, desired.y, 1.75f);
                    local.transform.localScale = laterScale;
                    PrefabUtility.RecordPrefabInstancePropertyModifications(local.transform);
                    receive.Invoke(null, new object[] { receipt }); // ordinary duplicate has no replay flag
                    Assert.That(local.transform.localScale, Is.EqualTo(laterScale));
                    receipt.replayed = true;
                    receive.Invoke(null, new object[] { receipt });
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True);
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, leftId, out var newer), Is.True);
                    Assert.That(newer.Transform.LocalScale, Is.EqualTo(newerShared.LocalScale));
                    Assert.That(local.transform.localScale, Is.EqualTo(laterScale));
                    Assert.That(local.transform.localPosition, Is.EqualTo(Vector3.left));
                    Assert.That(Quaternion.Angle(local.transform.localRotation, Quaternion.Euler(0f, 30f, 0f)), Is.LessThan(0.01f));
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rightId, out var twin), Is.True);
                    Assert.That(twin.transform.localScale, Is.EqualTo(Vector3.one));
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
                }
            }
            finally
            {
                revisionField.SetValue(null, oldRevision);
                capability.SetValue(null, oldCapability);
                witnessed.SetValue(null, oldWitness);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase("matching", false, false)]
        [TestCase("unpacked", false, false)]
        [TestCase("different-source", false, false)]
        [TestCase("matching", true, false)]
        [TestCase("unpacked", true, false)]
        [TestCase("different-source", true, false)]
        [TestCase("matching", false, true)]
        [TestCase("unpacked", false, true)]
        [TestCase("different-source", true, true)]
        public void AlreadyBoundPrefabRequiresItsSharedAssetGuidOnRejoin(string localState, bool witnessed, bool mixedTombstone) =>
            CheckBoundPrefabSourceAndTombstone(localState, witnessed, mixedTombstone, reopen: false);

        [TestCase("matching", false)]
        [TestCase("matching", true)]
        [TestCase("unpacked", false)]
        [TestCase("different-source", true)]
        public void ReopenedBoundPrefabChecksSourceBeforeUnrelatedLeafDeletion(string localState, bool witnessed) =>
            CheckBoundPrefabSourceAndTombstone(localState, witnessed, mixedTombstone: true, reopen: true);

        private static void CheckBoundPrefabSourceAndTombstone(string localState, bool witnessed, bool mixedTombstone, bool reopen)
        {
            var path = $"Assets/__TeamForgeBoundPrefabGuid_{Guid.NewGuid():N}.prefab";
            var replacementPath = $"Assets/__TeamForgeReplacementPrefab_{Guid.NewGuid():N}.prefab";
            var original = new GameObject("Lamp");
            new GameObject("Bulb").transform.SetParent(original.transform, false);
            try { Assert.That(PrefabUtility.SaveAsPrefabAsset(original, path), Is.Not.Null); }
            finally { Object.DestroyImmediate(original); }
            try
            {
                using (var scenario = new SceneLifecycleScenario())
                {
                    var guid = AssetDatabase.AssetPathToGUID(path);
                    var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string rootGuid, out long rootFile), Is.True);
                    Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset.transform.GetChild(0).gameObject,
                        out string childGuid, out long childFile), Is.True);
                    Assert.That(rootGuid, Is.EqualTo(guid));
                    Assert.That(childGuid, Is.EqualTo(guid));
                    var order = FormattableString.Invariant($"{guid}:{rootFile}:1\n{guid}:{childFile}:0\n");
                    using var sha = System.Security.Cryptography.SHA256.Create();
                    var witness = witnessed ? BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(order)))
                        .Replace("-", string.Empty).ToLowerInvariant() : string.Empty;
                    const string rootId = "tf:abcdefabcdefabcdefabcdefabcdef31";
                    const string partId = "tf:abcdefabcdefabcdefabcdefabcdef32";
                    var firstRoot = scenario.FirstRoot;
                    var before = reopen ? firstRoot.scene.rootCount : firstRoot.transform.childCount;
                    scenario.ReceiveTeammateChange("create_object", rootId, new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = rootId, Name = "Lamp", PrefabAssetGuid = guid,
                        PrefabSourceOrderHash = witness, ParentObjectId = reopen ? string.Empty : scenario.FirstRootId, SiblingIndex = before,
                        Transform = new TeamForgeTransformState { LocalPosition = new Vector3(1f, 2f, 3f) },
                    }, new[]
                    {
                        new TeamForgeHierarchyState
                        {
                            SceneId = scenario.FirstSceneId, ObjectId = partId, Name = "Bulb", PrefabPart = true,
                            ParentObjectId = rootId, SiblingIndex = 0, Transform = new TeamForgeTransformState(),
                        },
                    });
                    scenario.Update();
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out var root), Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(partId, out var bulb), Is.True);
                    Assert.That(bulb, Is.SameAs(root.transform.GetChild(0).gameObject));
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, rootId, out var placed), Is.True);
                    Assert.That(placed.PrefabSourceOrderHash ?? string.Empty, Is.EqualTo(witness));
                    var unpack = localState == "unpacked";
                    var swap = localState == "different-source";
                    if (unpack)
                        PrefabUtility.UnpackPrefabInstance(root, PrefabUnpackMode.Completely, InteractionMode.AutomatedAction);
                    if (swap)
                    {
                        Assert.That(AssetDatabase.CopyAsset(path, replacementPath), Is.True);
                        Assert.That(AssetDatabase.AssetPathToGUID(replacementPath), Is.Not.Empty.And.Not.EqualTo(guid));
                        PrefabUtility.ReplacePrefabAssetOfPrefabInstance(root, AssetDatabase.LoadAssetAtPath<GameObject>(replacementPath),
                            new PrefabReplacingSettings { objectMatchMode = ObjectMatchMode.ByHierarchy }, InteractionMode.AutomatedAction);
                    }
                    var refuse = unpack || swap;
                    if (refuse)
                    {
                        root.name = "Saved local Lamp";
                        if (!unpack) PrefabUtility.RecordPrefabInstancePropertyModifications(root);
                    }
                    var expectedSource = swap ? replacementPath : path;
                    Assert.That(PrefabUtility.IsOutermostPrefabInstanceRoot(root), Is.EqualTo(!unpack));
                    if (!unpack) Assert.That(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root), Is.EqualTo(expectedSource));
                    Assert.That(root.transform.GetChild(0).gameObject, Is.SameAs(bulb));
                    Assert.That(EditorSceneManager.SaveScene(root.scene), Is.True);
                    TeamForgeHierarchyIdentityRegistry.RefreshAndPersist();
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out var beforeRejoin), Is.True);
                    Assert.That(beforeRejoin, Is.SameAs(root), "The already-bound logical root must survive the source change.");
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(partId, out var beforePart), Is.True);
                    Assert.That(beforePart, Is.SameAs(bulb));
                    var sceneBytes = File.ReadAllBytes(root.scene.path);
                    var assetBytes = File.ReadAllBytes(path);
                    var replacementBytes = swap ? File.ReadAllBytes(replacementPath) : null;
                    var unrelatedScene = reopen ? root.scene : scenario.SecondRoot.scene;
                    var unrelatedBytes = File.ReadAllBytes(unrelatedScene.path);
                    var unrelated = reopen ? firstRoot.transform.GetChild(0).gameObject : scenario.SecondRoot;
                    if (reopen)
                    {
                        // Real clean close/open, not a synthetic snapshot call.
                        // The Prefab is a separate root: this leaf deletion does
                        // not shift any of the Prefab rows' sibling indices.
                        scenario.CloseFirstScene();
                        scenario.ReceiveTeammateChange("delete_object", scenario.FirstChildId, null, scenario.FirstChildId);
                        Assert.That(scenario.Registry.IsTombstoned(scenario.FirstSceneId, scenario.FirstChildId), Is.True);
                        firstRoot = scenario.OpenFirstScene();
                        unrelatedScene = firstRoot.scene;
                        unrelated = firstRoot.transform.GetChild(0).gameObject;
                        Assert.That(unrelated != null, Is.True, "The authoritative deletion must still be pending in the reopened Scene.");
                        Assert.That(TeamForgeObjectIdentity.TryGetCanonicalObjectId(unrelated, null, out var victimId), Is.True);
                        Assert.That(victimId, Is.EqualTo(scenario.FirstChildId));
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out root), Is.True);
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(partId, out bulb), Is.True);
                        Assert.That(root.scene, Is.EqualTo(unrelatedScene));
                        Assert.That(bulb.scene, Is.EqualTo(unrelatedScene));
                        Assert.That(root.transform.parent, Is.Null);
                        Assert.That(root.transform.GetSiblingIndex(), Is.EqualTo(before));
                        Assert.That(root.transform.GetChild(0).gameObject, Is.SameAs(bulb));
                        Assert.That(PrefabUtility.IsOutermostPrefabInstanceRoot(root), Is.EqualTo(!unpack));
                        if (!unpack) Assert.That(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root), Is.EqualTo(expectedSource));
                        Assert.That(root.scene.isDirty, Is.False);
                        Assert.That(TeamForgeHierarchySyncService.ReopenedScenesAwaitingReconcile, Is.EqualTo(1));
                        scenario.Update();
                        Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.EqualTo(!refuse),
                            TeamForgeHierarchySyncService.Status);
                        Assert.That(TeamForgeHierarchySyncService.ReopenedScenesAwaitingReconcile, Is.EqualTo(refuse ? 1 : 0));
                        if (refuse) Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("no longer uses the shared Prefab"));
                    }
                    else
                    {
                        var tombstones = mixedTombstone ? new[] { new TeamForgeHierarchyTombstoneRecord
                        {
                            sceneId = scenario.SecondSceneId, objectId = scenario.SecondRootId, deletedRevision = 2,
                        } } : Array.Empty<TeamForgeHierarchyTombstoneRecord>();
                        scenario.ReceiveFirstSnapshot(refuse ? "no longer uses the shared Prefab" : null, tombstones);
                    }
                    if (mixedTombstone)
                    {
                        if (refuse)
                        {
                            Assert.That(unrelated != null, Is.True, "Do not apply an unrelated tombstone before known Prefab refusal.");
                            Assert.That(unrelatedScene.isDirty, Is.False);
                            Assert.That(File.ReadAllBytes(unrelatedScene.path), Is.EqualTo(unrelatedBytes));
                        }
                        else Assert.That(unrelated == null, Is.True, "A matching Prefab must not prevent an authoritative deletion.");
                    }
                    Assert.That(scenario.SentOperations, Is.Empty);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out var afterRejoin), Is.True);
                    Assert.That(afterRejoin, Is.SameAs(root));
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(partId, out var afterPart), Is.True);
                    Assert.That(afterPart, Is.SameAs(bulb));
                    Assert.That(root.transform.GetChild(0).gameObject, Is.SameAs(bulb));
                    Assert.That(root.name, Is.EqualTo(refuse ? "Saved local Lamp" : "Lamp"));
                    Assert.That(root.transform.localPosition, Is.EqualTo(new Vector3(1f, 2f, 3f)));
                    Assert.That(PrefabUtility.IsOutermostPrefabInstanceRoot(root), Is.EqualTo(!unpack));
                    if (!unpack) Assert.That(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root), Is.EqualTo(expectedSource));
                    Assert.That(reopen ? root.scene.rootCount : firstRoot.transform.childCount, Is.EqualTo(before + 1));
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(assetBytes));
                    if (swap) Assert.That(File.ReadAllBytes(replacementPath), Is.EqualTo(replacementBytes));
                    if (refuse)
                    {
                        Assert.That(root.scene.isDirty, Is.False);
                        Assert.That(File.ReadAllBytes(root.scene.path), Is.EqualTo(sceneBytes));
                    }
                }
            }
            finally
            {
                AssetDatabase.DeleteAsset(replacementPath);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AlreadyBoundPrefabChecksPlacementSourceOrderOnRejoin(bool reorderSource)
        {
            var path = $"Assets/__TeamForgeBoundPrefabOrder_{Guid.NewGuid():N}.prefab";
            var original = new GameObject("Fixture");
            new GameObject("Left").transform.SetParent(original.transform, false);
            new GameObject("Right").transform.SetParent(original.transform, false);
            try { Assert.That(PrefabUtility.SaveAsPrefabAsset(original, path), Is.Not.Null); }
            finally { Object.DestroyImmediate(original); }
            try
            {
                using (var scenario = new SceneLifecycleScenario())
                {
                    var guid = AssetDatabase.AssetPathToGUID(path);
                    GameObject Asset() => AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    long FileId(GameObject go)
                    {
                        Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(go, out var g, out long id), Is.True);
                        Assert.That(g, Is.EqualTo(guid));
                        Assert.That(id, Is.Not.Zero);
                        return id;
                    }
                    var asset = Asset();
                    var rootFile = FileId(asset);
                    var left = FileId(asset.transform.GetChild(0).gameObject);
                    var right = FileId(asset.transform.GetChild(1).gameObject);
                    Assert.That(left, Is.Not.EqualTo(right));
                    var order = FormattableString.Invariant($"{guid}:{rootFile}:2\n{guid}:{left}:0\n{guid}:{right}:0\n");
                    using var sha = System.Security.Cryptography.SHA256.Create();
                    var witness = BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(order)))
                        .Replace("-", string.Empty).ToLowerInvariant();
                    const string rootId = "tf:abcdefabcdefabcdefabcdefabcdef21";
                    const string leftId = "tf:abcdefabcdefabcdefabcdefabcdef22";
                    const string rightId = "tf:abcdefabcdefabcdefabcdefabcdef23";
                    var index = scenario.FirstRoot.transform.childCount;
                    TeamForgeHierarchyState Part(string id, string name, int slot) => new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = id, ParentObjectId = rootId, PrefabPart = true,
                        Name = name, SiblingIndex = slot,
                    };
                    scenario.ReceiveTeammateChange("create_object", rootId, new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = rootId, Name = "Fixture",
                        ParentObjectId = scenario.FirstRootId, SiblingIndex = index, PrefabAssetGuid = guid,
                        PrefabSourceOrderHash = witness,
                    }, new[] { Part(leftId, "Left", 0), Part(rightId, "Right", 1) });
                    scenario.Update();
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out var root), Is.True);
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, rootId, out var placed), Is.True);
                    Assert.That(placed.PrefabSourceOrderHash, Is.EqualTo(witness));
                    if (reorderSource)
                    {
                        // Distinct names allow Unity to preserve file IDs on overwrite.
                        var contents = PrefabUtility.LoadPrefabContents(path);
                        try
                        {
                            contents.transform.GetChild(1).SetSiblingIndex(0);
                            Assert.That(PrefabUtility.SaveAsPrefabAsset(contents, path), Is.Not.Null);
                        }
                        finally { PrefabUtility.UnloadPrefabContents(contents); }
                        AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                    }
                    Assert.That(FileId(Asset()), Is.EqualTo(rootFile));
                    Assert.That(FileId(Asset().transform.GetChild(0).gameObject), Is.EqualTo(reorderSource ? right : left));
                    Assert.That(FileId(Asset().transform.GetChild(1).gameObject), Is.EqualTo(reorderSource ? left : right));
                    Assert.That(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root), Is.EqualTo(path));
                    root.name = "Saved local name";
                    PrefabUtility.RecordPrefabInstancePropertyModifications(root);
                    Assert.That(EditorSceneManager.SaveScene(root.scene), Is.True);
                    TeamForgeHierarchyIdentityRegistry.RefreshAndPersist();
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(leftId, out var boundLeft), Is.True);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rightId, out var boundRight), Is.True);
                    Assert.That(FileId(PrefabUtility.GetCorrespondingObjectFromSource(boundLeft)), Is.EqualTo(left));
                    Assert.That(FileId(PrefabUtility.GetCorrespondingObjectFromSource(boundRight)), Is.EqualTo(right));
                    var assetBytes = File.ReadAllBytes(path);
                    var sceneBytes = File.ReadAllBytes(root.scene.path);

                    scenario.ReceiveFirstSnapshot(reorderSource ? "source order of the shared Prefab" : null);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rootId, out var after), Is.True);
                    Assert.That(after, Is.SameAs(root));
                    Assert.That(root.name, Is.EqualTo(reorderSource ? "Saved local name" : "Fixture"));
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(leftId, out var afterLeft), Is.True);
                    Assert.That(afterLeft, Is.SameAs(boundLeft));
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(rightId, out var afterRight), Is.True);
                    Assert.That(afterRight, Is.SameAs(boundRight));
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(assetBytes));
                    Assert.That(scenario.SentOperations, Is.Empty);
                    if (reorderSource)
                    {
                        Assert.That(root.scene.isDirty, Is.False);
                        Assert.That(File.ReadAllBytes(root.scene.path), Is.EqualTo(sceneBytes));
                    }
                }
            }
            finally { AssetDatabase.DeleteAsset(path); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LocalOnlyParentPreservesMoveAndShiftedSiblingsWithoutBlockingOtherSettings(bool durable)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var recovery = Field(typeof(TeamForgeConnectionService), "<HierarchyReparentRecoveryAvailable>k__BackingField");
                var previous = recovery.GetValue(null);
                try
                {
                    recovery.SetValue(null, durable);
                    var cube = scenario.AddSavedSharedCube(first: true, inSecond: true);
                    scenario.TrackSecondRootObjectSettings();
                    var layout = new GameObject("Local UI", typeof(RectTransform));
                    if (layout.scene != cube.scene) SceneManager.MoveGameObjectToScene(layout, cube.scene);
                    cube.transform.SetParent(layout.transform, false);
                    cube.transform.localPosition = new Vector3(3, 4, 5);
                    Assert.That(scenario.SecondRoot.transform.GetSiblingIndex(), Is.Zero);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Is.Empty, "Neither the unresolved move nor its incidental root shift may be sent.");
                    Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("parent is not shared"));
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True);

                    scenario.SecondRoot.tag = "EditorOnly";
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.kind, Is.EqualTo("set_object_settings"));
                    Assert.That(sent.objectId, Is.EqualTo(scenario.SecondRootId));
                    Assert.That(sent.tag, Is.EqualTo("EditorOnly"));
                    Assert.That(cube.transform.parent, Is.SameAs(layout.transform));
                    Assert.That(cube.transform.localPosition, Is.EqualTo(new Vector3(3, 4, 5)));
                }
                finally { recovery.SetValue(null, previous); }
            }
        }

        [Test]
        public void LocalOnlyParentMoveKeepsUndoAndCanRetryToAnAdmittedDestination()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var recovery = Field(typeof(TeamForgeConnectionService), "<HierarchyReparentRecoveryAvailable>k__BackingField");
                var previous = recovery.GetValue(null);
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    recovery.SetValue(null, false);
                    var child = scenario.FirstRoot.transform.GetChild(0);
                    var layout = new GameObject("Local UI", typeof(RectTransform));
                    if (layout.scene != child.gameObject.scene) SceneManager.MoveGameObjectToScene(layout, child.gameObject.scene);
                    Undo.SetTransformParent(child, layout.transform, "Move to local UI");
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Is.Empty);
                    Assert.That(child.parent, Is.SameAs(layout.transform));
                    Undo.PerformUndo();
                    scenario.Update();
                    Assert.That(child.parent, Is.SameAs(scenario.FirstRoot.transform));
                    Assert.That(scenario.SentOperations, Is.Empty, "Undo must not create a compensating network edit.");

                    child.SetParent(layout.transform, false);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Is.Empty);
                    child.SetParent(null, false);
                    child.SetSiblingIndex(1);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.kind, Is.EqualTo("reparent_object"));
                    Assert.That(sent.objectId, Is.EqualTo(scenario.FirstChildId));
                    Assert.That(sent.parentObjectId, Is.Empty);
                }
                finally
                {
                    recovery.SetValue(null, previous);
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                }
            }
        }

        [Test]
        public void InsertionIntoHeldGroupWaitsForTheRealSiblingIndex()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var cube = scenario.AddSavedSharedCube(first: true, inSecond: true);
                var layout = new GameObject("Local UI", typeof(RectTransform));
                var empty = new GameObject("New shared sibling");
                if (layout.scene != cube.scene) SceneManager.MoveGameObjectToScene(layout, cube.scene);
                if (empty.scene != cube.scene) SceneManager.MoveGameObjectToScene(empty, cube.scene);
                cube.transform.SetParent(layout.transform, false);
                empty.transform.SetSiblingIndex(1);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();
                Assert.That(scenario.SentOperations, Is.Empty, "Index one would insert before the second root on peers.");
                Assert.That(TeamForgeHierarchySyncService.IsReconciliationPendingFor(
                    scenario.SecondSceneId, scenario.Registry.SceneSnapshot(scenario.SecondSceneId)[0].ObjectId, cube), Is.True,
                    "The new local pose must not be sent relative to the former parent.");

                cube.transform.SetParent(null, false);
                cube.transform.SetSiblingIndex(0);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                var sent = scenario.SentOperations[0];
                Assert.That(sent.kind, Is.EqualTo("create_object"));
                Assert.That(sent.name, Is.EqualTo(empty.name));
                Assert.That(sent.siblingIndex, Is.EqualTo(2));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExistingParentMoveOnlyPrecedesOriginCreateWhenDestinationHasNoNewSiblings(bool newAtDestination)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var recovery = Field(typeof(TeamForgeConnectionService), "<HierarchyReparentRecoveryAvailable>k__BackingField");
                var previous = recovery.GetValue(null);
                try
                {
                    recovery.SetValue(null, false);
                    var mover = scenario.AddSavedSharedCube(first: true, inSecond: true);
                    var newRoot = new GameObject("New root");
                    if (newRoot.scene != mover.scene) SceneManager.MoveGameObjectToScene(newRoot, mover.scene);
                    if (newAtDestination)
                    {
                        var newChild = new GameObject("New child");
                        if (newChild.scene != mover.scene) SceneManager.MoveGameObjectToScene(newChild, mover.scene);
                        newChild.transform.SetParent(scenario.SecondRoot.transform, false);
                    }
                    mover.transform.SetParent(scenario.SecondRoot.transform, false);
                    newRoot.transform.SetSiblingIndex(1);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    if (newAtDestination)
                    {
                        Assert.That(sent.kind, Is.EqualTo("create_object"), "Keep the existing precedence when the destination's sibling list is unsettled.");
                        return;
                    }
                    Assert.That(sent.kind, Is.EqualTo("reparent_object"), "A raw local root index omits the departing root until accepted.");
                    Assert.That(sent.parentObjectId, Is.EqualTo(scenario.SecondRootId));
                    Assert.That(sent.siblingIndex, Is.Zero);
                }
                finally { recovery.SetValue(null, previous); }
            }
        }

        [TestCase("after")]
        [TestCase("before")]
        [TestCase("reordered")]
        [TestCase("two-inserts")]
        public void OnlyOneLaterDestinationInsertWaitsForTheIncomingSibling(string edit)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var recovery = Field(typeof(TeamForgeConnectionService), "<HierarchyReparentRecoveryAvailable>k__BackingField");
                var previous = recovery.GetValue(null);
                try
                {
                    recovery.SetValue(null, false);
                    var parent = scenario.SecondRoot;
                    GameObject Add(string name, bool child)
                    {
                        var target = new GameObject(name);
                        if (target.scene != parent.scene) SceneManager.MoveGameObjectToScene(target, parent.scene);
                        if (child) target.transform.SetParent(parent.transform, false);
                        return target;
                    }
                    var mover = Add("A", false);
                    var d = Add("D", true);
                    var e = Add("E", true);
                    scenario.SaveSecondGroup(mover, d, e);
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(mover, out var moverId), Is.True);
                    mover.transform.SetParent(parent.transform, false);
                    mover.transform.SetSiblingIndex(0);
                    var x = Add("X", true);
                    x.transform.SetSiblingIndex(edit == "before" ? 0 : 1);
                    if (edit == "reordered") e.transform.SetSiblingIndex(2);
                    if (edit == "two-inserts") Add("Y", true);

                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var first = scenario.SentOperations[0];
                    if (edit != "after")
                    {
                        Assert.That(first.kind, Is.EqualTo("create_object"));
                        Assert.That(first.name, Is.EqualTo(x.name));
                        return;
                    }

                    Assert.That(first.kind, Is.EqualTo("reparent_object"));
                    Assert.That(first.objectId, Is.EqualTo(moverId));
                    Assert.That(first.parentObjectId, Is.EqualTo(scenario.SecondRootId));
                    Assert.That(first.siblingIndex, Is.Zero);
                    Assert.That(TeamForgeHierarchySyncService.IsReconciliationPendingFor(
                        scenario.SecondSceneId, moverId, mover), Is.True, "Do not send a pose against the former parent.");
                }
                finally { recovery.SetValue(null, previous); }
            }
        }

        [TestCase("source")]
        [TestCase("destination")]
        [TestCase("mover")]
        [TestCase("idle")]
        public void HeldDestinationDoesNotPublishShiftsOrHideAnIndependentSetting(string held)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var recovery = Field(typeof(TeamForgeConnectionService), "<HierarchyReparentRecoveryAvailable>k__BackingField");
                var previous = recovery.GetValue(null);
                try
                {
                    // Saved targets take the durable branch, but there is no
                    // signed Project pin in this disconnected-registry fixture.
                    Field(typeof(TeamForgeConnectionService), "<ProjectTransferAvailable>k__BackingField").SetValue(null, false);
                    recovery.SetValue(null, true);
                    GameObject Add(string name, GameObject parent = null)
                    {
                        var item = new GameObject(name);
                        var scene = scenario.SecondRoot.scene;
                        if (item.scene != scene) SceneManager.MoveGameObjectToScene(item, scene);
                        if (parent != null) item.transform.SetParent(parent.transform, false);
                        return item;
                    }

                    var source = Add("Source");
                    var destination = Add("Destination");
                    var a = Add("A", source);
                    var oldSibling = Add("B", source);
                    var newSibling = Add("D", destination);
                    scenario.SaveSecondGroup(source, destination, a, oldSibling, newSibling);
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(a, out var id), Is.True);
                    if (held != "idle")
                    {
                        var locked = held == "source" ? source : held == "destination" ? destination : a;
                        Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(locked, out var lockId), Is.True);
                        Assert.That(TeamForgeTransformSyncService.Locks.Upsert(new TeamForgeLockRecord
                        {
                            sceneId = scenario.SecondSceneId, objectId = lockId, ownerUserId = "other-user",
                            ownerConnectionId = "other-connection", ownerDisplayName = "Other", ownerColor = "#3366FF",
                            expiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
                        }, out var error), Is.True, error);
                        scenario.TrackSecondRootObjectSettings();
                        scenario.SecondRoot.layer = 2;
                    }
                    a.transform.SetParent(destination.transform, false);
                    a.transform.SetSiblingIndex(0);
                    a.transform.localPosition = Vector3.left;
                    var x = Add("X", destination);
                    x.transform.SetSiblingIndex(1);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    scenario.Update();
                    Assert.That(a.transform.parent, Is.SameAs(destination.transform));
                    Assert.That(a.transform.localPosition, Is.EqualTo(Vector3.left));
                    Assert.That(destination.transform.GetChild(1), Is.SameAs(x.transform));
                    Assert.That(TeamForgeHierarchySyncService.IsReconciliationPendingFor(scenario.SecondSceneId, id, a), Is.True);
                    if (held == "idle")
                    {
                        Assert.That(scenario.SentOperations, Is.Empty, "Neither provisional sibling group can send a reorder.");
                        return;
                    }
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    Assert.That(scenario.SentOperations[0].kind, Is.EqualTo("set_object_settings"));
                    Assert.That(scenario.SentOperations[0].objectId, Is.EqualTo(scenario.SecondRootId));
                }
                finally { recovery.SetValue(null, previous); }
            }
        }

        [TestCase("origin")]
        [TestCase("destination")]
        [TestCase("none")]
        public void OriginInsertionWaitsForMoveAckOnlyWhenExistingSiblingsKeepTheirOrder(string reordered)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var recovery = Field(typeof(TeamForgeConnectionService), "<HierarchyReparentRecoveryAvailable>k__BackingField");
                var previous = recovery.GetValue(null);
                try
                {
                    recovery.SetValue(null, false);
                    var a = scenario.SecondRoot;
                    GameObject Add(string name)
                    {
                        var target = new GameObject(name);
                        if (target.scene != a.scene) SceneManager.MoveGameObjectToScene(target, a.scene);
                        return target;
                    }
                    var b = Add("B");
                    var c = Add("C");
                    if (reordered == "destination")
                    {
                        var d = Add("D");
                        c.transform.SetParent(b.transform, false);
                        d.transform.SetParent(b.transform, false);
                        scenario.SaveSecondGroup(b, c, d);
                        d.transform.SetSiblingIndex(0);
                    }
                    else scenario.SaveSecondGroup(b, c);

                    a.transform.SetParent(b.transform, false);
                    if (reordered == "origin") c.transform.SetSiblingIndex(0);
                    if (reordered == "destination") a.transform.SetSiblingIndex(1);
                    var x = Add("X");
                    x.transform.SetSiblingIndex(1);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var first = scenario.SentOperations[0];
                    if (reordered != "none")
                    {
                        // ABC -> CXB: inserting X after removing A would leave BXC,
                        // which cannot converge to CXB with one sibling move.
                        Assert.That(first.kind, Is.EqualTo("create_object"));
                        Assert.That(first.name, Is.EqualTo(x.name));
                        return;
                    }

                    Assert.That(first.kind, Is.EqualTo("reparent_object"));
                    Assert.That(first.objectId, Is.EqualTo(scenario.SecondRootId));
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "Wait for the matching move receipt.");
                    var changes = new List<TeamForgeHierarchyObjectRecord>();
                    foreach (var state in scenario.Registry.SceneSnapshot(scenario.SecondSceneId))
                    {
                        var changed = state.Clone();
                        if (changed.ObjectId == first.objectId) changed.ParentObjectId = first.parentObjectId;
                        else changed.SiblingIndex--;
                        changed.HierarchyRevision = first.baseRevision + 1;
                        changes.Add(changed.ToRecord());
                    }
                    var receipt = new HierarchyAppliedMessage
                    {
                        type = "hierarchy_applied", operationId = first.operationId, requestId = first.requestId,
                        userId = first.userId, kind = first.kind, sceneId = first.sceneId, objectId = first.objectId,
                        baseRevision = first.baseRevision, serverRevision = first.baseRevision + 1,
                        changedObjects = changes.ToArray(), deletedObjectIds = Array.Empty<string>()
                    };
                    typeof(TeamForgeHierarchySyncService).GetMethod("HandleHierarchyApplied", BindingFlags.Static | BindingFlags.NonPublic)
                        .Invoke(null, new object[] { receipt });
                    scenario.Update();
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(2));
                    var insert = scenario.SentOperations[1];
                    Assert.That(insert.kind, Is.EqualTo("create_object"));
                    Assert.That(insert.name, Is.EqualTo(x.name));
                    Assert.That(insert.siblingIndex, Is.EqualTo(1));
                    Assert.That(insert.baseRevision, Is.EqualTo(receipt.serverRevision));
                }
                finally { recovery.SetValue(null, previous); }
            }
        }

        [Test]
        public void LocalOnlyCopyBeforeTwoSiblingsDoesNotReorderThemButAnIntentionalMoveStillSends()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var recovery = Field(typeof(TeamForgeConnectionService), "<HierarchySiblingRecoveryAvailable>k__BackingField");
                var prior = recovery.GetValue(null);
                try
                {
                    recovery.SetValue(null, false);
                    var shared = scenario.AddSavedSharedCube(first: false, inSecond: true);
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(shared, out var id), Is.True);
                    var local = Object.Instantiate(shared);
                    if (local.scene != shared.scene) SceneManager.MoveGameObjectToScene(local, shared.scene);
                    local.GetComponent<BoxCollider>().isTrigger = true;
                    local.transform.SetSiblingIndex(0);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Is.Empty);
                    Assert.That(scenario.SecondRoot.transform.GetSiblingIndex(), Is.EqualTo(1));
                    Assert.That(shared.transform.GetSiblingIndex(), Is.EqualTo(2));

                    shared.transform.SetSiblingIndex(0);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.kind, Is.EqualTo("reorder_sibling"));
                    Assert.That(sent.siblingIndex, Is.Zero);
                    Assert.That(sent.objectId, Is.EqualTo(id));
                    Assert.That(local.GetComponent<BoxCollider>().isTrigger, Is.True);
                }
                finally { recovery.SetValue(null, prior); }
            }
        }

        [Test]
        public void UnrelatedLocalUiDoesNotHideAnIntentionalSharedSiblingMove()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var sibling = Field(typeof(TeamForgeConnectionService), "<HierarchySiblingRecoveryAvailable>k__BackingField");
                var previous = sibling.GetValue(null);
                try
                {
                    sibling.SetValue(null, false);
                    var cube = scenario.AddSavedSharedCube(first: false, inSecond: true);
                    var layout = new GameObject("Local UI", typeof(RectTransform));
                    if (layout.scene != cube.scene) SceneManager.MoveGameObjectToScene(layout, cube.scene);
                    cube.transform.SetSiblingIndex(0);
                    Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.kind, Is.EqualTo("reorder_sibling"));
                    Assert.That(sent.siblingIndex, Is.Zero);
                    Assert.That(sent.objectId, Is.EqualTo(scenario.Registry.SceneSnapshot(scenario.SecondSceneId)[1].ObjectId));
                }
                finally { sibling.SetValue(null, previous); }
            }
        }

        [Test]
        public void ShareableEmptyParentDoesNotJumpAheadOfAnEarlierCreate()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var empty = new GameObject("Earlier sibling");
                var parent = new GameObject("New empty parent");
                if (empty.scene != scenario.FirstRoot.scene) SceneManager.MoveGameObjectToScene(empty, scenario.FirstRoot.scene);
                if (parent.scene != scenario.FirstRoot.scene) SceneManager.MoveGameObjectToScene(parent, scenario.FirstRoot.scene);
                scenario.FirstRoot.transform.SetParent(parent.transform, false);
                empty.transform.SetSiblingIndex(0);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                var sent = scenario.SentOperations[0];
                Assert.That(sent.kind, Is.EqualTo("create_object"));
                Assert.That(sent.name, Is.EqualTo(empty.name));
                Assert.That(sent.siblingIndex, Is.Zero);
            }
        }

        [Test]
        public void PlainTransformOnlyGameObjectStillPublishesNormally()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var empty = new GameObject("Shared Empty");
                if (empty.scene != scenario.SecondRoot.scene)
                    SceneManager.MoveGameObjectToScene(empty, scenario.SecondRoot.scene);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();

                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                Assert.That(scenario.SentOperations[0].kind, Is.EqualTo("create_object"));
                Assert.That(scenario.SentOperations[0].name, Is.EqualTo("Shared Empty"));
            }
        }

        [Test]
        public void NewParentWithNativeCubeChildIsNotPartiallyShared()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var parent = new GameObject("Group");
                if (parent.scene != scenario.SecondRoot.scene)
                    SceneManager.MoveGameObjectToScene(parent, scenario.SecondRoot.scene);
                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                cube.transform.SetParent(parent.transform, false);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();

                Assert.That(scenario.SentOperations, Is.Empty,
                    "Do not publish a parent and silently drop its visual child.");
                Assert.That(parent, Is.Not.Null);
                Assert.That(cube.GetComponent<MeshRenderer>(), Is.Not.Null);
            }
        }

        [Test]
        public void NativeCubeShareFailureNamesTheExactReasonAndPreservesTheObject()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                if (cube.scene != scenario.SecondRoot.scene)
                    SceneManager.MoveGameObjectToScene(cube, scenario.SecondRoot.scene);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();

                Assert.That(scenario.SentOperations, Is.Empty,
                    "A Cube must never be published through the Transform-only wire.");
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("NOT shared"));
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("shared primitives"),
                    "A normal Unity Cube that cannot be shared must name the shared Cube/Sphere capability instead of the generic Component notice.");
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("Share Selected Local Primitive"),
                    "The user needs the exact recovery command for the preserved object.");
                Assert.That(cube.GetComponent<MeshRenderer>(), Is.Not.Null);
                Assert.That(cube.GetComponent<BoxCollider>(), Is.Not.Null);
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
            }
        }

        [Test]
        public void UnchangedNativeShareFailureIsNotRepeatedOnEveryScan()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                if (cube.scene != scenario.SecondRoot.scene)
                    SceneManager.MoveGameObjectToScene(cube, scenario.SecondRoot.scene);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("NOT shared"));

                scenario.SetStatus("scan two");
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();

                Assert.That(TeamForgeHierarchySyncService.Status, Is.EqualTo("scan two"),
                    "One unchanged native share failure must not be re-reported on every scan.");
                Assert.That(scenario.SentOperations, Is.Empty);
                Assert.That(cube, Is.Not.Null, "The local object must never be discarded by a report.");
            }
        }

        [TestCase(PrimitiveType.Cube)]
        [TestCase(PrimitiveType.Sphere)]
        public void RefusedNativeShareStaysBlockedAfterAFailedExplicitRetry(PrimitiveType primitiveType)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var shape = GameObject.CreatePrimitive(primitiveType);
                if (shape.scene != scenario.SecondRoot.scene)
                    SceneManager.MoveGameObjectToScene(shape, scenario.SecondRoot.scene);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();
                Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(shape, out var objectId), Is.True,
                    "The ordinary capture must bind the session identity the retry reuses.");

                scenario.NativeShares.Refuse(scenario.SecondSceneId, objectId, "authority_epoch_stale");
                scenario.SetStatus("after refusal");
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();

                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("authority_epoch_stale"),
                    "The Coordinator's refusal must reach the user with the preserved object.");
                Assert.That(scenario.SentOperations, Is.Empty,
                    "A refused share must not be resubmitted automatically under a new operation ID.");

                scenario.SetStatus("quiet scan");
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();
                Assert.That(TeamForgeHierarchySyncService.Status, Is.EqualTo("quiet scan"),
                    "The same refusal must not be reported again on the next scan.");

                var previousSelection = Selection.objects;
                try
                {
                    Selection.activeGameObject = shape;
                    Assert.That(TeamForgeHierarchySyncService.ShareSelectedLocalPrimitive(out var error), Is.False);
                    Assert.That(error, Does.Contain("shared primitives"),
                        "A retry must report the current capability precondition, not the old refusal.");
                    Assert.That(scenario.NativeShares.TryGetRefusal(scenario.SecondSceneId, objectId, out var refusal), Is.True,
                        "A failed retry did not queue a request and must not lift automatic retry suppression.");
                    Assert.That(refusal, Is.EqualTo("authority_epoch_stale"));
                    Assert.That(scenario.SentOperations, Is.Empty);
                    Assert.That(shape.GetComponent<Collider>(), Is.Not.Null);
                }
                finally
                {
                    Selection.objects = previousSelection;
                }
            }
        }

        [Test]
        public void NativePairRequiresUnchangedSharedSuffix()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var service = typeof(TeamForgeHierarchySyncService);
                var type = Field(service, "_nativePrimitiveOrigin").FieldType;
                var capture = service.GetMethod("CaptureFollowingCopies", BindingFlags.NonPublic | BindingFlags.Static);
                Assert.That(capture, Is.Not.Null);
                var sibling = scenario.SecondRoot;
                var sceneId = scenario.SecondSceneId;
                var siblingId = scenario.SecondRootId;
                Assert.That(scenario.Registry.TryGet(sceneId, siblingId, out var row), Is.True);
                row.ActiveState = TeamForgeHierarchyState.ActiveStateOf(sibling);
                row.CaptureObjectSettings(sibling);
                scenario.Registry.Upsert(row);
                var first = GameObject.CreatePrimitive(PrimitiveType.Cube);
                var second = Object.Instantiate(first);
                var locks = TeamForgeTransformSyncService.Locks;
                var secondId = string.Empty;
                try
                {
                    if (first.scene != sibling.scene) SceneManager.MoveGameObjectToScene(first, sibling.scene);
                    if (second.scene != sibling.scene) SceneManager.MoveGameObjectToScene(second, sibling.scene);
                    first.transform.SetSiblingIndex(0);
                    second.transform.SetSiblingIndex(1);
                    secondId = TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(second);
                    bool Captured()
                    {
                        var origin = Activator.CreateInstance(type, true);
                        Field(type, "Owner").SetValue(origin, first);
                        Field(type, "Before").SetValue(origin, new TeamForgeHierarchyState { SceneId = sceneId, SiblingIndex = 0 });
                        capture.Invoke(null, new[] { origin });
                        return Field(type, "Following").GetValue(origin) is Array following && following.Length == 1;
                    }
                    Assert.That(Captured(), Is.True);
                    sibling.name = "Pending rename";
                    Assert.That(Captured(), Is.False);
                    sibling.name = row.Name;
                    sibling.layer = 2;
                    Assert.That(Captured(), Is.False);
                    sibling.layer = 0;
                    sibling.transform.localPosition = Vector3.right;
                    Assert.That(Captured(), Is.False);
                    sibling.transform.localPosition = Vector3.zero;
                    second.GetComponent<BoxCollider>().isTrigger = true;
                    Assert.That(Captured(), Is.False);
                    second.GetComponent<BoxCollider>().isTrigger = false;
                    Assert.That(Captured(), Is.True);
                    Assert.That(locks.Upsert(new TeamForgeLockRecord
                    {
                        sceneId = sceneId, objectId = siblingId, ownerConnectionId = "other-connection",
                        ownerUserId = "scene-lifecycle-teammate", ownerDisplayName = "Peer", ownerColor = "#3366FF",
                        expiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
                    }, out var error), Is.True, error);
                    Assert.That(Captured(), Is.False);
                    Assert.That(scenario.SentOperations, Is.Empty);
                }
                finally
                {
                    locks.Remove(sceneId, siblingId);
                    TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(secondId);
                    Object.DestroyImmediate(second);
                    Object.DestroyImmediate(first);
                }
            }
        }

        [TestCase(true, null)]
        [TestCase(false, null)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void OwnNativeInsertKeepsShiftedChildInspectorEditForSeparateSend(bool checkbox, bool? fittedCylinder)
        {
            using var scenario = new SceneLifecycleScenario(activeSceneOnly: true);
            using var project = new InspectorRenameReviewScope(false);
            var service = typeof(TeamForgeHierarchySyncService);
            var scene = scenario.FirstRoot.scene;
            var sceneId = scenario.FirstSceneId;
            var child = scenario.FirstRoot.transform.GetChild(0).gameObject;
            Assert.That(scenario.Registry.TryGet(sceneId, scenario.FirstChildId, out var prior), Is.True);
            prior.ActiveState = TeamForgeHierarchyState.ActiveStateOf(child);
            prior.CaptureObjectSettings(child);
            scenario.Registry.Upsert(prior);
            project.PrepareNativeInsert(scene, sceneId, fittedCylinder.HasValue);
            var shape = fittedCylinder.HasValue ? PrimitiveType.Cylinder : PrimitiveType.Cube;
            var primitive = GameObject.CreatePrimitive(shape);
            var collider = primitive.GetComponent<Collider>();
            var cylinder = collider as CapsuleCollider;
            var factoryCenter = new Vector3(5.9604645e-8f, 0f, -8.940697e-8f);
            const float tiny = 0.000004f;
            void SetGeometry(bool changed)
            {
                if (cylinder == null)
                    ((BoxCollider)collider).center = new Vector3(0f, changed ? tiny : 0f, 0f);
                else
                {
                    var fitted = changed != fittedCylinder.Value;
                    cylinder.center = fitted ? factoryCenter : Vector3.zero;
                    cylinder.radius = fitted ? 0.5000001f : 0.5f;
                }
            }
            void AssertEditRemains()
            {
                if (cylinder == null) Assert.That(((BoxCollider)collider).center.y, Is.EqualTo(tiny));
                else
                {
                    Assert.That(cylinder.center.Equals(fittedCylinder.Value ? Vector3.zero : factoryCenter), Is.True);
                    Assert.That(cylinder.radius, Is.EqualTo(fittedCylinder.Value ? 0.5f : 0.5000001f));
                }
            }
            SetGeometry(false);
            primitive.transform.SetParent(scenario.FirstRoot.transform, false);
            primitive.transform.SetSiblingIndex(0);
            var undo = -1;
            var id = TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(primitive);
            var locks = TeamForgeTransformSyncService.Locks;
            try
            {
                Invoke(service, "OnHierarchyChanged");
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), TeamForgeHierarchySyncService.Status);
                var sent = scenario.SentOperations[0];
                Assert.That(sent.kind, Is.EqualTo("create_object"));
                Assert.That(sent.objectId, Is.EqualTo(id));
                Assert.That(sent.parentObjectId, Is.EqualTo(scenario.FirstRootId));
                Assert.That(sent.primitiveTemplate, Is.EqualTo(fittedCylinder.HasValue
                    ? TeamForgePrimitiveTemplateRuntime.Cylinder : TeamForgePrimitiveTemplateRuntime.Cube));
                var created = new TeamForgeHierarchyState
                {
                    SceneId = sceneId, ObjectId = id, PrimitiveTemplate = sent.primitiveTemplate,
                    ParentObjectId = sent.parentObjectId, Name = sent.name, SiblingIndex = sent.siblingIndex,
                    ActiveState = sent.activeState, Tag = sent.tag, Layer = sent.layer, StaticFlags = sent.staticFlags,
                    Transform = TeamForgeTransformState.Capture(primitive.transform),
                    CreatedRevision = sent.baseRevision + 1, HierarchyRevision = sent.baseRevision + 1,
                };
                var shifted = prior.Clone();
                shifted.SiblingIndex++;
                shifted.HierarchyRevision = created.HierarchyRevision;
                var ack = new HierarchyAppliedMessage
                {
                    type = "hierarchy_applied", requestId = sent.requestId, userId = sent.userId.Trim(),
                    operationId = sent.operationId, kind = sent.kind, sceneId = sceneId, objectId = id,
                    componentTopologyChanged = true, baseRevision = sent.baseRevision, serverRevision = created.HierarchyRevision,
                    changedObjects = new[] { created.ToRecord(), shifted.ToRecord() }, deletedObjectIds = Array.Empty<string>(),
                };
                Undo.IncrementCurrentGroup();
                undo = Undo.GetCurrentGroup();
                Undo.RegisterCompleteObjectUndo(child, "Edit shifted sibling");
                if (checkbox) child.SetActive(false);
                else
                {
                    child.tag = "Player";
                    child.layer = 2;
                    GameObjectUtility.SetStaticEditorFlags(child, StaticEditorFlags.BatchingStatic);
                }
                Undo.FlushUndoRecordObjects();

                // An Editor tick before the create reply must not send another operation.
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                var check = service.GetMethod("ValidateNativeCreationSiblingReceipt", BindingFlags.Static | BindingFlags.NonPublic);
                bool Accept() => (bool)check.Invoke(null, new object[]
                    { ack, new List<TeamForgeHierarchyState> { created, shifted }, null, null });
                ack.replayed = true;
                Assert.That(Accept(), Is.False);
                ack.replayed = false;
                shifted.Layer = 4;
                Assert.That(Accept(), Is.False, "A correction is not an index-only shift.");
                shifted.Layer = prior.Layer;
                Assert.That(locks.Upsert(new TeamForgeLockRecord
                {
                    sceneId = sceneId, objectId = prior.ObjectId, ownerUserId = "peer", ownerConnectionId = "other",
                    ownerDisplayName = "Peer", ownerColor = "#3366FF",
                    expiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
                }, out var error), Is.True, error);
                Assert.That(Accept(), Is.False);
                Assert.That(locks.Remove(sceneId, prior.ObjectId), Is.True);

                // A tiny Cube edit or a swap to the other valid Cylinder fit vetoes
                // the pending receipt despite the independent sibling change.
                Assert.That(Accept(), Is.True);
                SetGeometry(true);
                Assert.That(Accept(), Is.False);
                AssertEditRemains();
                SetGeometry(false);

                var receive = service.GetMethod("HandleHierarchyApplied", BindingFlags.Static | BindingFlags.NonPublic);
                receive.Invoke(null, new object[] { ack });
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.Registry.TryGet(sceneId, prior.ObjectId, out var after), Is.True);
                Assert.That(after.SiblingIndex, Is.EqualTo(1));
                Assert.That(after.ActiveState, Is.EqualTo(prior.ActiveState));
                Assert.That(after.Tag, Is.EqualTo(prior.Tag));
                Assert.That(after.Layer, Is.EqualTo(prior.Layer));
                Assert.That(after.StaticFlags, Is.EqualTo(prior.StaticFlags));

                // The sibling may take its own send slot between the Hierarchy and
                // topology frames, or on the next ordinary tick after adoption.
                if (checkbox)
                {
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(2));
                }
                var row = new TeamForgeColliderComponentCatalogRow
                {
                    sceneId = sceneId, objectId = id,
                    typeName = TeamForgePrimitiveTemplateRuntime.ColliderTypeName(sent.primitiveTemplate),
                    componentId = "tf:c:" + Guid.NewGuid().ToString("N"), serverRevision = ack.serverRevision,
                };
                // The Collider can also change between the create reply and the first catalog.
                SetGeometry(true);
                Assert.That(TeamForgeHierarchySyncService.TryResolveNativePrimitiveCollider(row, primitive, out var refused), Is.False);
                Assert.That(refused, Is.Null);
                AssertEditRemains();
                SetGeometry(false);
                Assert.That(TeamForgeHierarchySyncService.TryResolveNativePrimitiveCollider(row, primitive, out var adopted), Is.True);
                Assert.That(adopted, Is.SameAs(collider));
                TeamForgeHierarchySyncService.CompleteNativePrimitiveOrigin(row, adopted);
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), TeamForgeHierarchySyncService.Status);
                var next = scenario.SentOperations[1];
                Assert.That(next.kind, Is.EqualTo(checkbox ? "set_active_state" : "set_object_settings"));
                Assert.That(next.objectId, Is.EqualTo(prior.ObjectId));
                Assert.That(next.baseRevision, Is.EqualTo(ack.serverRevision));
                Assert.That(child.transform.GetSiblingIndex(), Is.EqualTo(1));
                if (checkbox)
                {
                    Assert.That(child.activeSelf, Is.False);
                    Assert.That(next.activeState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                }
                else
                {
                    Assert.That(next.tag, Is.EqualTo("Player"));
                    Assert.That(next.layer, Is.EqualTo(2));
                    Assert.That(next.staticFlags, Is.EqualTo((int)StaticEditorFlags.BatchingStatic));
                }
                var confirmed = shifted.Clone();
                if (checkbox) confirmed.ActiveState = next.activeState;
                else
                {
                    confirmed.Tag = next.tag;
                    confirmed.Layer = next.layer;
                    confirmed.StaticFlags = next.staticFlags;
                }
                confirmed.HierarchyRevision = next.baseRevision + 1;
                receive.Invoke(null, new object[] { new HierarchyAppliedMessage
                {
                    type = "hierarchy_applied", requestId = next.requestId, userId = next.userId,
                    operationId = next.operationId, kind = next.kind, sceneId = sceneId, objectId = next.objectId,
                    baseRevision = next.baseRevision, serverRevision = confirmed.HierarchyRevision,
                    changedObjects = new[] { confirmed.ToRecord() }, deletedObjectIds = Array.Empty<string>(),
                } });
                scenario.Update();
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), "No duplicate Inspector submit.");
                Assert.That(scenario.Registry.TryGet(sceneId, prior.ObjectId, out var committed), Is.True);
                Assert.That(committed.HierarchyRevision, Is.EqualTo(confirmed.HierarchyRevision));
                Assert.That(committed.ActiveState, Is.EqualTo(TeamForgeHierarchyState.ActiveStateOf(child)));
                Assert.That(committed.ObjectSettingsDiffer(child), Is.False);
                using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(undo);
                undo = -1;
                Assert.That(child.activeSelf, Is.True);
                Assert.That(child.tag, Is.EqualTo(prior.Tag));
                Assert.That(child.layer, Is.EqualTo(prior.Layer));
                Assert.That(TeamForgeHierarchyState.StaticFlagsOf(child), Is.EqualTo(prior.StaticFlags));
                Assert.That(primitive.transform.GetSiblingIndex(), Is.Zero);
            }
            finally
            {
                locks.Remove(sceneId, prior.ObjectId);
                if (undo >= 0)
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(undo);
                TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(id);
            }
        }

        [Test]
        public void NativeCreationReceiptCannotOverwriteShiftedSiblingObjectFlags()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var service = typeof(TeamForgeHierarchySyncService);
                var connection = typeof(TeamForgeConnectionService);
                var active = Field(connection, "<HierarchyActiveStateAvailable>k__BackingField");
                var settings = Field(connection, "<HierarchyObjectSettingsAvailable>k__BackingField");
                var recovery = Field(connection, "<HierarchySiblingRecoveryAvailable>k__BackingField");
                var pending = Field(service, "_nativePrimitiveOrigin");
                var priorActive = active.GetValue(null);
                var priorSettings = settings.GetValue(null);
                var priorRecovery = recovery.GetValue(null);
                var priorPending = pending.GetValue(null);
                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                var id = string.Empty;
                try
                {
                    active.SetValue(null, true);
                    settings.SetValue(null, true);
                    recovery.SetValue(null, false);
                    var target = scenario.SecondRoot;
                    Assert.That(scenario.Registry.TryGet(scenario.SecondSceneId, scenario.SecondRootId, out var sibling), Is.True);
                    sibling.ActiveState = TeamForgeHierarchyState.ActiveStateOf(target);
                    sibling.CaptureObjectSettings(target);
                    scenario.Registry.Upsert(sibling);
                    if (cube.scene != target.scene) SceneManager.MoveGameObjectToScene(cube, target.scene);
                    cube.transform.SetSiblingIndex(0);
                    id = TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(cube);
                    var before = new TeamForgeHierarchyState
                    {
                        Name = cube.name, ObjectId = id, SceneId = scenario.SecondSceneId,
                        ActiveState = TeamForgeHierarchyState.ActiveStateOf(cube),
                        Transform = TeamForgeTransformState.Capture(cube.transform)
                    };
                    before.CaptureObjectSettings(cube);
                    var origin = Activator.CreateInstance(pending.FieldType, true);
                    void Set(string name, object value) => Field(pending.FieldType, name).SetValue(origin, value);
                    Set("SceneId", before.SceneId);
                    Set("ObjectId", id);
                    Set("OperationId", "pending-create");
                    Set("Template", TeamForgePrimitiveTemplateRuntime.Cube);
                    Set("Owner", cube);
                    Set("NativeCollider", cube.GetComponent<BoxCollider>());
                    Set("Before", before);
                    pending.SetValue(null, origin);
                    var message = new HierarchyAppliedMessage
                    {
                        sceneId = before.SceneId, objectId = id, kind = "create_object", componentTopologyChanged = true,
                        operationId = "pending-create", serverRevision = 1, deletedObjectIds = Array.Empty<string>()
                    };
                    var created = before.Clone();
                    created.PrimitiveTemplate = TeamForgePrimitiveTemplateRuntime.Cube;
                    created.CreatedRevision = created.HierarchyRevision = 1;
                    var shifted = sibling.Clone();
                    shifted.SiblingIndex = 1;
                    shifted.HierarchyRevision = 1;
                    var method = service.GetMethod("ValidateNativeCreationSiblingReceipt", BindingFlags.NonPublic | BindingFlags.Static);
                    Assert.That(method, Is.Not.Null);
                    bool Accept() => (bool)method.Invoke(null, new object[]
                        { message, new List<TeamForgeHierarchyState> { created, shifted }, null, null });
                    Assert.That(Accept(), Is.True);
                    target.SetActive(false);
                    Assert.That(Accept(), Is.False);
                    target.SetActive(true);
                    target.layer = 2;
                    Assert.That(Accept(), Is.False);
                    target.layer = 0;
                    target.tag = "Player";
                    Assert.That(Accept(), Is.False);
                    target.tag = "Untagged";
                    GameObjectUtility.SetStaticEditorFlags(target, StaticEditorFlags.BatchingStatic);
                    Assert.That(Accept(), Is.False);
                    GameObjectUtility.SetStaticEditorFlags(target, 0);
                    Assert.That(Accept(), Is.True);
                    shifted.Layer = 2;
                    Assert.That(Accept(), Is.False);
                    shifted.Layer = 0;
                    shifted.ActiveState = TeamForgeHierarchyState.Inactive;
                    Assert.That(Accept(), Is.False);
                    shifted.ActiveState = TeamForgeHierarchyState.Active;
                    shifted.Tag = "Player";
                    Assert.That(Accept(), Is.False);
                    shifted.Tag = "Untagged";
                    shifted.StaticFlags = (int)StaticEditorFlags.BatchingStatic;
                    Assert.That(Accept(), Is.False);
                    shifted.StaticFlags = 0;
                    Assert.That(Accept(), Is.True);
                    Assert.That(target.activeSelf, Is.True);
                    Assert.That(target.layer, Is.Zero);
                }
                finally
                {
                    pending.SetValue(null, priorPending);
                    active.SetValue(null, priorActive);
                    settings.SetValue(null, priorSettings);
                    recovery.SetValue(null, priorRecovery);
                    TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(id);
                    Object.DestroyImmediate(cube);
                }
            }
        }

        [Test]
        public void ChangedTagLayerAndStaticFlagsPublishOneSettingsOperation()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                scenario.TrackSecondRootObjectSettings();
                scenario.SecondRoot.tag = "EditorOnly";
                scenario.SecondRoot.layer = 2;
                GameObjectUtility.SetStaticEditorFlags(scenario.SecondRoot, StaticEditorFlags.BatchingStatic);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                scenario.Update();

                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                var operation = scenario.SentOperations[0];
                Assert.That(operation.kind, Is.EqualTo("set_object_settings"));
                Assert.That(operation.sceneId, Is.EqualTo(scenario.SecondSceneId));
                Assert.That(operation.objectId, Is.EqualTo(scenario.SecondRootId));
                Assert.That(operation.tag, Is.EqualTo("EditorOnly"));
                Assert.That(operation.layer, Is.EqualTo(2));
                Assert.That(operation.staticFlags, Is.EqualTo((int)StaticEditorFlags.BatchingStatic));
            }
        }

        [TestCase("set_active_state", "set_active_state", "set_object_settings")]
        [TestCase("set_object_settings", "set_object_settings", "set_active_state")]
        [TestCase("set_object_settings", "rename_object", "set_object_settings")]
        [TestCase("set_active_state", "set_object_settings", "rename_object")]
        [TestCase("set_active_state", "set_object_settings", "set_object_settings")]
        [TestCase("rename_object", "set_active_state", "set_object_settings")]
        [TestCase("rename_object", "set_object_settings", "set_active_state")]
        [TestCase("rename_object", "rename_object", "set_active_state")]
        [TestCase("rename_object", "set_object_settings", "rename_object")]
        [TestCase("rename_object", "set_object_settings", "set_object_settings")]
        public void UnrelatedPendingInspectorEditDoesNotConsumeTheNextLocalEdit(
            string pendingKind, string remoteKind, string localKind) =>
            CheckPendingInspectorEdit(pendingKind, remoteKind, localKind, false);

        [TestCase("set_active_state", "rename_object", "set_object_settings")]
        [TestCase("set_object_settings", "rename_object", "set_active_state")]
        [TestCase("set_object_settings", "set_active_state", "rename_object")]
        [TestCase("rename_object", "set_active_state", "set_object_settings")]
        [TestCase("set_active_state", "set_object_settings", "set_object_settings")]
        public void PendingEditInAnotherLoadedSceneKeepsOnlyIndependentInspectorEdits(
            string pendingKind, string remoteKind, string localKind) =>
            CheckPendingInspectorEdit(pendingKind, remoteKind, localKind, true);

        private static void CheckPendingInspectorEdit(
            string pendingKind, string remoteKind, string localKind, bool additive)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var connection = typeof(TeamForgeConnectionService);
                var hierarchy = typeof(TeamForgeHierarchySyncService);
                var fields = new[]
                {
                    Field(connection, "<HierarchyActiveStateAvailable>k__BackingField"),
                    Field(connection, "<HierarchyObjectSettingsAvailable>k__BackingField"),
                    Field(connection, "<HierarchyRenameRecoveryAvailable>k__BackingField"),
                    Field(connection, "<ComponentPropertySyncAvailable>k__BackingField"),
                    Field(hierarchy, "_appliedHierarchyRevision"),
                };
                var saved = Array.ConvertAll(fields, field => field.GetValue(null));
                try
                {
                    for (var i = 0; i < fields.Length - 1; i++) fields[i].SetValue(null, i < 2);
                    fields[fields.Length - 1].SetValue(null, 0L);
                    var target = scenario.FirstRoot;
                    var other = additive ? scenario.SecondRoot : target.transform.GetChild(0).gameObject;
                    var otherId = additive ? scenario.SecondRootId : scenario.FirstChildId;
                    var otherScene = additive ? scenario.SecondSceneId : scenario.FirstSceneId;
                    TeamForgeHierarchyState Track(string scene, string id, GameObject item)
                    {
                        Assert.That(scenario.Registry.TryGet(scene, id, out var row), Is.True);
                        row.ActiveState = TeamForgeHierarchyState.ActiveStateOf(item);
                        row.CaptureObjectSettings(item);
                        scenario.Registry.Upsert(row);
                        return row;
                    }
                    var remote = Track(scenario.FirstSceneId, scenario.FirstRootId, target);
                    var originalOther = Track(otherScene, otherId, other);
                    if (pendingKind == "set_active_state") other.SetActive(false);
                    else if (pendingKind == "rename_object") other.name = "Pending object";
                    else other.layer = 2;
                    Invoke(hierarchy, "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var pending = scenario.SentOperations[0];
                    Assert.That(pending.objectId, Is.EqualTo(otherId));
                    Assert.That(pending.sceneId, Is.EqualTo(otherScene));
                    Assert.That(pending.kind, Is.EqualTo(pendingKind));

                    if (localKind == "set_active_state") target.SetActive(false);
                    else if (localKind == "rename_object") target.name = "새 이름";
                    else target.layer = 2;
                    if (remoteKind == "set_active_state") remote.ActiveState = TeamForgeHierarchyState.Inactive;
                    else if (remoteKind == "rename_object") remote.Name = "Peer rename";
                    else remote.Layer = 4;
                    scenario.ReceiveTeammateChange(remoteKind, remote.ObjectId, remote);
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "No concurrent submission.");
                    Assert.That(TeamForgeHierarchySyncService.IsOperationPendingFor(pending.sceneId, pending.objectId), Is.True);
                    Assert.That(other.activeSelf, Is.EqualTo(pendingKind != "set_active_state"));
                    Assert.That(other.layer, Is.EqualTo(pendingKind == "set_object_settings" ? 2 : 0));
                    Assert.That(other.name, Is.EqualTo(pendingKind == "rename_object" ? "Pending object" : originalOther.Name));
                    Assert.That(scenario.Registry.TryGet(remote.SceneId, remote.ObjectId, out var shared), Is.True);
                    Assert.That(shared.Name, Is.EqualTo(remote.Name));
                    Assert.That(shared.ActiveState, Is.EqualTo(remote.ActiveState));
                    Assert.That(shared.Layer, Is.EqualTo(remote.Layer));

                    // The peer won this revision. Restore only the refused object.
                    RefuseStaleInspectorEdit(pending, originalOther, remote.HierarchyRevision);
                    scenario.Update();
                    Assert.That(other.activeSelf, Is.True);
                    Assert.That(other.layer, Is.Zero);
                    Assert.That(other.name, Is.EqualTo(originalOther.Name));
                    Assert.That(target.activeSelf, Is.EqualTo(remoteKind != "set_active_state" && localKind != "set_active_state"));
                    Assert.That(target.name, Is.EqualTo(localKind == "rename_object" ? "새 이름" : remote.Name));
                    Assert.That(target.layer, Is.EqualTo(remoteKind == "set_object_settings" ? 4 :
                        localKind == "set_object_settings" ? 2 : 0));
                    if (remoteKind == localKind)
                    {
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "Never echo a competing authoritative correction.");
                        return;
                    }
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(2));
                    var sent = scenario.SentOperations[1];
                    Assert.That(sent.objectId, Is.EqualTo(remote.ObjectId));
                    Assert.That(sent.sceneId, Is.EqualTo(remote.SceneId));
                    Assert.That(sent.kind, Is.EqualTo(localKind));
                    Assert.That(sent.baseRevision, Is.EqualTo(remote.HierarchyRevision));
                    Assert.That(sent.operationId, Is.Not.EqualTo(pending.operationId));
                    if (localKind == "set_active_state") Assert.That(sent.activeState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                    else if (localKind == "rename_object") Assert.That(sent.name, Is.EqualTo("새 이름"));
                    else Assert.That(sent.layer, Is.EqualTo(2));
                }
                finally
                {
                    for (var i = 0; i < fields.Length; i++) fields[i].SetValue(null, saved[i]);
                }
            }
        }

        private static void RefuseStaleInspectorEdit(HierarchyOperationMessage pending, TeamForgeHierarchyState originalOther, long revision)
        {
            var refusal = new HierarchyConflictMessage
            {
                type = "hierarchy_conflict", requestId = pending.requestId, operationId = pending.operationId,
                sceneId = pending.sceneId, objectId = pending.objectId, serverRevision = revision,
                reason = "stale_revision", authoritativeObject = originalOther.ToRecord()
            };
            typeof(TeamForgeHierarchySyncService).GetMethod("HandleHierarchyConflict", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { refusal });
        }

        [TestCase("layer", false, false)]
        [TestCase("static", false, false)]
        [TestCase("tag", false, false)]
        [TestCase("active", false, false)]
        [TestCase("layer", true, false)]
        [TestCase("static", true, false)]
        [TestCase("layer", true, true)]
        public void UnsentNameDoesNotHideIndependentInspectorEdits(string peer, bool durable, bool unavailableArchive)
            => CheckUnsentNameAndInspectorEdits(peer, durable, unavailableArchive, false);

        [TestCase("layer", false, false)]
        [TestCase("active", false, false)]
        [TestCase("tag", false, false)]
        [TestCase("layer", true, false)]
        [TestCase("active", true, false)]
        [TestCase("layer", true, true)]
        public void IndependentInspectorEditsSurviveAnUnsentNameAndMove(string peer, bool durable, bool unavailableArchive)
            => CheckUnsentNameAndInspectorEdits(peer, durable, unavailableArchive, true);

        [TestCase("layer", false, false, "set_active_state", false)]
        [TestCase("static", true, false, "set_object_settings", true)]
        [TestCase("tag", false, true, "set_object_settings", false)]
        [TestCase("layer", false, true, "rename_object", true)]
        [TestCase("layer", true, true, "set_active_state", false)]
        [TestCase("active", true, true, "set_object_settings", true)]
        public void MovingInspectorEditsSurviveWhileAnotherObjectAwaitsItsReply(
            string peer, bool durable, bool named, string pendingKind, bool additive)
            => CheckUnsentNameAndInspectorEdits(peer, durable, false, true, pendingKind, additive, named);

        [TestCase("layer", false, false)]
        [TestCase("active", false, false)]
        [TestCase("tag", false, false)]
        [TestCase("layer", true, false)]
        [TestCase("layer", true, true)]
        public void SavedUiInspectorEditsSurviveAnUnsentNameAndLayout(string peer, bool durable, bool unavailableArchive)
            => CheckUnsentNameAndInspectorEdits(peer, durable, unavailableArchive, true, ui: true);

        private static void CheckUnsentNameAndInspectorEdits(string peer, bool durable, bool unavailableArchive, bool moved,
            string pendingKind = null, bool additive = false, bool named = true, bool ui = false)
        {
            using var scenario = new SceneLifecycleScenario(ui);
            var connection = typeof(TeamForgeConnectionService);
            var hierarchy = typeof(TeamForgeHierarchySyncService);
            var fields = new[]
            {
                Field(connection, "<HierarchyActiveStateAvailable>k__BackingField"),
                Field(connection, "<HierarchyObjectSettingsAvailable>k__BackingField"),
                Field(connection, "<HierarchyRenameRecoveryAvailable>k__BackingField"),
                Field(connection, "<ComponentPropertySyncAvailable>k__BackingField"),
                Field(hierarchy, "_appliedHierarchyRevision"),
                Field(connection, "<RectTransformLayoutAvailable>k__BackingField"),
                Field(connection, "<TransformSyncAvailable>k__BackingField"),
            };
            var saved = Array.ConvertAll(fields, field => field.GetValue(null));
            try
            {
                fields[0].SetValue(null, true);
                fields[1].SetValue(null, true);
                fields[2].SetValue(null, durable);
                fields[3].SetValue(null, false);
                fields[4].SetValue(null, 0L);
                using var recovery = durable ? new InspectorRenameReviewScope(unavailableArchive) : null;
                if (ui)
                {
                    fields[5].SetValue(null, true);
                    fields[6].SetValue(null, true);
                }
                var child = ui || (moved && peer == "active");
                var target = child ? scenario.FirstRoot.transform.GetChild(0).gameObject : scenario.FirstRoot;
                var id = child ? scenario.FirstChildId : scenario.FirstRootId;
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, id, out var row), Is.True);
                row.ActiveState = TeamForgeHierarchyState.ActiveStateOf(target);
                row.CaptureObjectSettings(target);
                scenario.Registry.Upsert(row);
                var before = row.Clone();
                var beforeRevision = TeamForgeAuthorityView.Current.SessionRevision;

                // Hold a normal submission in the transport, not a synthetic pending flag.
                TeamForgeHierarchyState originalOther = null;
                GameObject other = null;
                if (pendingKind != null)
                {
                    other = additive ? scenario.SecondRoot : scenario.FirstRoot.transform.GetChild(0).gameObject;
                    Assert.That(other, Is.Not.EqualTo(target));
                    var scene = additive ? scenario.SecondSceneId : scenario.FirstSceneId;
                    var otherId = additive ? scenario.SecondRootId : scenario.FirstChildId;
                    Assert.That(scenario.Registry.TryGet(scene, otherId, out originalOther), Is.True);
                    originalOther.ActiveState = TeamForgeHierarchyState.ActiveStateOf(other);
                    originalOther.CaptureObjectSettings(other);
                    scenario.Registry.Upsert(originalOther);
                    if (pendingKind == "set_active_state") other.SetActive(false);
                    else if (pendingKind == "rename_object") other.name = "Pending object";
                    else other.layer = 2;
                    Invoke(hierarchy, "OnHierarchyChanged");
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    Assert.That(scenario.SentOperations[0].objectId, Is.EqualTo(otherId));
                    Assert.That(scenario.SentOperations[0].kind, Is.EqualTo(pendingKind));
                }

                if (ui)
                {
                    var rect = (RectTransform)target.transform;
                    rect.anchoredPosition += new Vector2(17.5f, -2.25f);
                    rect.sizeDelta = new Vector2(8f + 0.00007f, 119.625f);
                }
                else if (moved)
                {
                    target.transform.localPosition += new Vector3(17, 2, 3);
                    target.transform.localRotation = Quaternion.Euler(0, 90, 0);
                    target.transform.localScale = new Vector3(2, 3, 4);
                }
                var personalPose = TeamForgeTransformState.Capture(target.transform);
                if (named) target.name = "새 이름";
                target.tag = "EditorOnly";
                if (peer != "active") target.SetActive(false);
                if (peer == "active") row.ActiveState = TeamForgeHierarchyState.Inactive;
                if (peer == "tag") row.Tag = "Player"; // Exact local conflict: retain the peer tuple.
                if (peer == "layer") row.Layer = 2;
                if (peer == "static") row.StaticFlags = (int)StaticEditorFlags.BatchingStatic;
                scenario.ReceiveTeammateChange(peer == "active" ? "set_active_state" : "set_object_settings", row.ObjectId, row);
                var count = pendingKind == null ? 0 : 1;
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(count));
                Assert.That(scenario.Registry.TryGet(row.SceneId, row.ObjectId, out var shared), Is.True);
                Assert.That(personalPose.ApproximatelyEquals(before.Transform), Is.EqualTo(!moved));
                Assert.That(personalPose.ApproximatelyEquals(TeamForgeTransformState.Capture(target.transform)), Is.True);
                Assert.That(shared.Transform.ApproximatelyEquals(before.Transform), Is.True);
                if (unavailableArchive)
                {
                    // The single receipt did not partially advance the native object or
                    // canonical baseline, and a failed checkpoint did not leave a draft.
                    Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("rename recovery checkpoint could not be updated"));
                    Assert.That(target.name, Is.EqualTo("새 이름"));
                    Assert.That(target.activeSelf, Is.False);
                    Assert.That(target.tag, Is.EqualTo("EditorOnly"));
                    Assert.That(target.layer, Is.EqualTo(before.Layer));
                    Assert.That(TeamForgeHierarchyState.StaticFlagsOf(target), Is.EqualTo(before.StaticFlags));
                    Assert.That(shared.Name, Is.EqualTo(before.Name));
                    Assert.That(shared.ActiveState, Is.EqualTo(before.ActiveState));
                    Assert.That(shared.Tag, Is.EqualTo(before.Tag));
                    Assert.That(shared.Layer, Is.EqualTo(before.Layer));
                    Assert.That(shared.StaticFlags, Is.EqualTo(before.StaticFlags));
                    Assert.That(shared.HierarchyRevision, Is.EqualTo(before.HierarchyRevision));
                    Assert.That(TeamForgeAuthorityView.Current.SessionRevision, Is.EqualTo(beforeRevision));
                    Assert.That(TeamForgeHierarchySyncService.RecoveryRenameRows(), Is.Empty);
                    Assert.That(Directory.GetFileSystemEntries(Path.GetDirectoryName(recovery.Path)), Is.EqualTo(new[] { recovery.Path }));
                    Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("Hierarchy is paused"));
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Is.Empty, "Do not send local edits against the unapplied receipt.");
                    Assert.That(TeamForgeAuthorityView.Current.SessionRevision, Is.EqualTo(beforeRevision));
                    Assert.That(target.name, Is.EqualTo("새 이름"));
                    Assert.That(target.tag, Is.EqualTo("EditorOnly"));
                    Assert.That(target.activeSelf, Is.False);
                    return;
                }
                Assert.That(shared.Name, Is.EqualTo(row.Name));
                Assert.That(shared.Tag, Is.EqualTo(row.Tag));
                Assert.That(shared.Layer, Is.EqualTo(row.Layer));
                Assert.That(shared.StaticFlags, Is.EqualTo(row.StaticFlags));
                Assert.That(shared.ActiveState, Is.EqualTo(row.ActiveState));
                Assert.That(target.name, Is.EqualTo(durable || !named ? before.Name : "새 이름"));
                Assert.That(target.activeSelf, Is.False);
                Assert.That(target.tag, Is.EqualTo(peer == "tag" ? "Player" : "EditorOnly"));
                Assert.That(target.layer, Is.EqualTo(row.Layer));
                Assert.That(TeamForgeHierarchyState.StaticFlagsOf(target), Is.EqualTo(row.StaticFlags));

                if (pendingKind != null)
                {
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "No concurrent submission.");
                    var pending = scenario.SentOperations[0];
                    Assert.That(TeamForgeHierarchySyncService.IsOperationPendingFor(pending.sceneId, pending.objectId), Is.True);
                    RefuseStaleInspectorEdit(pending, originalOther, row.HierarchyRevision);
                    Assert.That(other.activeSelf, Is.True);
                    Assert.That(other.layer, Is.Zero);
                    Assert.That(other.name, Is.EqualTo(originalOther.Name));
                }

                void Approve(string kind)
                {
                    scenario.Update();
                    count++;
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(count));
                    var sent = scenario.SentOperations[count - 1];
                    Assert.That(sent.kind, Is.EqualTo(kind));
                    Assert.That(sent.objectId, Is.EqualTo(row.ObjectId));
                    Assert.That(sent.baseRevision, Is.EqualTo(row.HierarchyRevision));
                    if (moved)
                    {
                        Assert.That(sent.localPosition?.x ?? 0f, Is.Zero);
                        Assert.That(sent.localRotation?.y ?? 0f, Is.Zero);
                        Assert.That(sent.localScale?.x ?? 0f, Is.Zero);
                    }
                    if (kind == "rename_object") row.Name = sent.name;
                    else if (kind == "set_active_state") row.ActiveState = sent.activeState;
                    else { row.Tag = sent.tag; row.Layer = sent.layer; row.StaticFlags = sent.staticFlags; }
                    row.HierarchyRevision++;
                    hierarchy.GetMethod("HandleHierarchyApplied", BindingFlags.Static | BindingFlags.NonPublic)
                        .Invoke(null, new object[] { new HierarchyAppliedMessage
                        {
                            type = "hierarchy_applied", kind = sent.kind, operationId = sent.operationId, requestId = sent.requestId,
                            userId = sent.userId, sceneId = row.SceneId, objectId = row.ObjectId, baseRevision = sent.baseRevision,
                            serverRevision = row.HierarchyRevision, changedObjects = new[] { row.ToRecord() },
                            deletedObjectIds = Array.Empty<string>(),
                        } });
                }
                if (named && !durable) Approve("rename_object");
                if (peer != "active") Approve("set_active_state");
                if (peer != "tag") Approve("set_object_settings");
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(count), "No echo after the last ACK.");
                Assert.That(scenario.Registry.TryGet(row.SceneId, row.ObjectId, out var confirmed), Is.True);
                Assert.That(personalPose.ApproximatelyEquals(TeamForgeTransformState.Capture(target.transform)), Is.True);
                if (ui) Assert.That(personalPose.SameAuthoredLayout(TeamForgeTransformState.Capture(target.transform)), Is.True);
                Assert.That(confirmed.Transform.ApproximatelyEquals(before.Transform), Is.True);
                Assert.That(confirmed.Name, Is.EqualTo(durable || !named ? before.Name : "새 이름"));
                Assert.That(confirmed.ActiveState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                Assert.That(confirmed.Tag, Is.EqualTo(peer == "tag" ? "Player" : "EditorOnly"));
                Assert.That(confirmed.Layer, Is.EqualTo(peer == "layer" ? 2 : 0));
                Assert.That(confirmed.StaticFlags, Is.EqualTo(peer == "static" ? (int)StaticEditorFlags.BatchingStatic : 0));
                Assert.That(confirmed.ObjectSettingsDiffer(target), Is.False);
                if (durable && named)
                {
                    var rows = TeamForgeHierarchySyncService.RecoveryRenameRows();
                    Assert.That(rows, Has.Count.EqualTo(1));
                    var draft = rows[0];
                    Assert.That(draft.scope.Key, Is.EqualTo(recovery.ScopeKey));
                    Assert.That(draft.sceneId, Is.EqualTo(before.SceneId));
                    Assert.That(draft.scenePath, Is.EqualTo(target.scene.path));
                    Assert.That(draft.objectId, Is.EqualTo(before.ObjectId));
                    Assert.That(draft.createdRevision, Is.EqualTo(before.CreatedRevision));
                    Assert.That(draft.beforeName, Is.EqualTo(before.Name));
                    Assert.That(draft.desiredName, Is.EqualTo("새 이름"));
                    Assert.That(draft.needsReview, Is.True);
                    Assert.That(draft.operationId, Is.Empty, "The normal scan must not send a protected name.");
                    Assert.That(TeamForgeHierarchySyncService.TryRecoveryRenameShared(draft.Key, out var sharedName, out var revision), Is.True);
                    Assert.That(sharedName, Is.EqualTo(before.Name));
                    Assert.That(revision, Is.EqualTo(confirmed.HierarchyRevision));
                    var reopened = new TeamForgeHierarchyRenameRecoveryStore(recovery.Path);
                    Assert.That(reopened.Load(out var error), Is.True, error);
                    Assert.That(reopened.TryGet(draft.Key, out var onDisk), Is.True);
                    Assert.That(onDisk.desiredName, Is.EqualTo(draft.desiredName));
                    Assert.That(onDisk.needsReview, Is.True);
                }
            }
            finally
            {
                for (var i = 0; i < fields.Length; i++) fields[i].SetValue(null, saved[i]);
            }
        }

        // Real Unity saved Scenes and the production pin validation and recovery
        // store, with only test-owned storage and a recording transport.
        private sealed class InspectorRenameReviewScope : IDisposable
        {
            private readonly Stack<Action> _restore = new Stack<Action>();
            private readonly string _directory = System.IO.Path.Combine(
                Directory.GetCurrentDirectory(), "Library", "TeamForgeRenameFixture-" + Guid.NewGuid().ToString("N"));
            internal string Path => System.IO.Path.Combine(_directory, "rename.json");
            internal string ScopeKey { get; }

            internal InspectorRenameReviewScope(bool unavailableArchive)
            {
                try
                {
                    var service = typeof(TeamForgeProjectService);
                    var baseline = TestProjectData.ValidBaseline();
                    Change(typeof(TeamForgeProjectRegistry), "_baseline", baseline, TeamForgeProjectService.Registry);
                    Change(service, "_descriptor", new TeamForgeProjectDescriptor
                    {
                        projectUuid = baseline.projectUuid, baselineRevision = baseline.baselineRevision,
                        manifestHash = baseline.manifestHash, descriptorHash = baseline.descriptorHash, unityVersion = baseline.unityVersion,
                    });
                    Change(service, "_receivedRegistrySnapshot", true);
                    Change(service, "<State>k__BackingField", TeamForgeProjectBootstrapState.BaselineAvailableNoSeed);

                    var settings = TeamForgeConnectionService.Settings;
                    var oldProject = settings.ProjectId;
                    var oldSession = settings.SessionId;
                    _restore.Push(() => { settings.ProjectId = oldProject; settings.SessionId = oldSession; });
                    settings.ProjectId = "inspector-rename-fixture";
                    settings.SessionId = "inspector-rename-fixture";

                    var connection = typeof(TeamForgeConnectionService);
                    Change(connection, "<ProjectTransferAvailable>k__BackingField", true);
                    Change(connection, "<DurableSessionRecoveryAvailable>k__BackingField", true);
                    Change(connection, "<AuthorityEpoch>k__BackingField", Guid.NewGuid().ToString("D"));
                    Change(connection, "<DurableSessionId>k__BackingField", Guid.NewGuid().ToString("D"));
                    Change(connection, "<HierarchyReparentRecoveryAvailable>k__BackingField", false);
                    Change(connection, "<HierarchySiblingRecoveryAvailable>k__BackingField", false);
                    var hierarchy = typeof(TeamForgeHierarchySyncService);
                    Change(hierarchy, "_renamePending", null);
                    Change(hierarchy, "_renameScope", null);
                    Change(hierarchy, "_renameAuthorityEpoch", null);
                    Change(hierarchy, "_renameScopeEnabled", false);
                    Change(hierarchy, "_reparentScopeEnabled", false);
                    Change(hierarchy, "_siblingScopeEnabled", false);

                    var store = Field(hierarchy, "RenameRecovery").GetValue(null);
                    var storeType = typeof(TeamForgeHierarchyRenameRecoveryStore);
                    // Keep the production archive bytes and any in-memory drafts untouched.
                    Change(storeType, "file", new TeamForgeHierarchyRecoveryFile(Path), store);
                    Change(storeType, "readable", true, store);
                    Change(storeType, "rows", new Dictionary<string, TeamForgeHierarchyRenameRecoveryRow>(StringComparer.Ordinal), store);
                    if (unavailableArchive) Directory.CreateDirectory(Path);

                    Assert.That(TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out var pin, out var error), Is.True, error);
                    ScopeKey = new TeamForgeTransformRecoveryScope
                    {
                        projectId = pin.ProjectId, sessionId = pin.SessionId, projectUuid = pin.ProjectUuid,
                        baselineRevision = pin.BaselineRevision, manifestHash = pin.ManifestHash,
                        descriptorHash = pin.DescriptorHash, durableSessionId = TeamForgeConnectionService.DurableSessionId,
                    }.Key;
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            // Scope the same live project pin and negotiated Editor state to this test only.
            internal void PrepareNativeInsert(Scene scene, string sceneId, bool extendedCollider)
            {
                Assert.That(SceneManager.GetActiveScene(), Is.EqualTo(scene), "Native sharing requires the active saved Scene.");
                Assert.That(scene.isDirty, Is.False, "The fixture Scene was saved before joining Collider sync.");
                var settings = TeamForgeConnectionService.Settings;
                var priorUser = settings.UserId;
                _restore.Push(() => settings.UserId = priorUser);
                settings.UserId = "scene-native-owner";
                var connection = typeof(TeamForgeConnectionService);
                foreach (var flag in new[] { "PrimitiveTemplateSyncAvailable", "HierarchyActiveStateAvailable",
                    "HierarchyObjectSettingsAvailable", "ComponentStructureSyncAvailable", "ComponentPropertySyncAvailable" })
                    Change(connection, "<" + flag + ">k__BackingField", true);
                Change(connection, "<ExtendedColliderAvailable>k__BackingField", extendedCollider);
                Change(connection, "<RequiredComponentSceneId>k__BackingField", sceneId);
                Change(connection, "<RequiredComponentStructureSceneId>k__BackingField", sceneId);
                Assert.That(TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out var pin, out var error), Is.True, error);
                var collider = typeof(TeamForgeColliderSyncService);
                Change(collider, "_pin", pin);
                Change(collider, "_scenePath", scene.path);
                Change(collider, "_sceneId", sceneId);
                Change(collider, "_stateProjectId", pin.ProjectId);
                Change(collider, "_stateSessionId", pin.SessionId);
                Change(collider, "_joinedConnection", pin.ConnectionId);
                Change(collider, "_structureVersion", 1);
                var epoch = Guid.NewGuid().ToString("D");
                Change(collider, "_epoch", epoch);
                Change(collider, "_pending", null);
                Change(collider, "_structurePending", null);
                Change(collider, "_ready", true);
                Assert.That(TeamForgeColliderSyncService.CurrentStructureEpoch, Is.EqualTo(epoch),
                    "This connection must have Collider structure admission for the active saved Scene.");
                var hierarchy = typeof(TeamForgeHierarchySyncService);
                Change(hierarchy, "_nativePrimitiveOrigin", null);
                Change(hierarchy, "_primitiveOperationJson", null);
                Change(hierarchy, "_primitiveSentAt", 0d);
                Change(hierarchy, "_primitiveSendAttempts", 0);
                Change(hierarchy, "_appliedPrimitiveScene", null);
                Change(hierarchy, "_appliedPrimitiveRevision", 0L);
                Change(hierarchy, "_appliedPrimitiveReplay", false);
                Change(hierarchy, "_appliedHierarchyRevision", 0L);
            }

            private void Change(Type type, string name, object value, object target = null)
            {
                var field = Field(type, name);
                var original = field.GetValue(target);
                field.SetValue(target, value);
                _restore.Push(() => field.SetValue(target, original));
            }

            public void Dispose()
            {
                while (_restore.Count > 0) _restore.Pop()();
                if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
            }
        }

        [TestCase("tag", "layer", false)]
        [TestCase("layer", "tag", false)]
        [TestCase("static", "layer", false)]
        [TestCase("layer", "static", false)]
        [TestCase("tag", "static", false)]
        [TestCase("static", "tag", false)]
        [TestCase("tag+layer", "static", false)]
        [TestCase("tag+layer", "layer", false)]
        [TestCase("tag", "layer", true)]
        public void LiveSettingsKeepOnlyDisjointUnsentInspectorEdits(string local, string peer, bool locked)
        {
            CheckLiveSettings(local, peer, locked, !locked && !local.Contains(peer));
        }

        [TestCase("tag+layer", "same-layer", false, true)]
        [TestCase("tag+layer", "same-tag", false, true)]
        [TestCase("layer+static", "static", false, true)]
        [TestCase("tag+layer", "same-layer+static", false, true)]
        [TestCase("tag+layer", "same-layer", true, false)]
        [TestCase("layer", "same-layer", false, false)]
        [TestCase("tag+layer+static", "same-layer+different-tag", false, false)]
        public void MatchingInspectorChoicesDoNotEraseAnotherEdit(string local, string peer, bool locked, bool submit)
        {
            CheckLiveSettings(local, peer, locked, submit);
        }

        [TestCase("position", "tag", "layer", false, true)]
        [TestCase("rotation", "layer", "tag", false, true)]
        [TestCase("scale", "static", "layer", false, true)]
        [TestCase("position", "tag+layer", "same-layer", false, true)]
        [TestCase("position", "tag+layer", "layer", false, false)]
        [TestCase("position", "tag", "layer", true, false)]
        public void IndependentInspectorSettingsSurviveAnUnconfirmedPose(
            string pose, string local, string peer, bool locked, bool submit)
        {
            CheckLiveSettings(local, peer, locked, submit, pose);
        }

        [TestCase("ui-viewport", "tag", "layer", false, true)]
        [TestCase("ui-drag", "layer", "tag", false, true)]
        [TestCase("ui-drag", "static", "layer", false, true)]
        [TestCase("ui-viewport", "tag+layer", "layer", false, false)]
        [TestCase("ui-drag", "tag", "layer", true, false)]
        [TestCase("ui-legacy", "tag", "layer", false, false)]
        public void SavedUiInspectorSettingsRemainIndependentAcrossLayoutChanges(
            string pose, string local, string peer, bool locked, bool submit)
        {
            CheckLiveSettings(local, peer, locked, submit, pose);
        }

        private static void CheckLiveSettings(string local, string peer, bool locked, bool submit, string pose = null)
        {
            var ui = pose?.StartsWith("ui-", StringComparison.Ordinal) == true;
            using (var scenario = new SceneLifecycleScenario(ui))
            {
                var connection = typeof(TeamForgeConnectionService);
                var hierarchy = typeof(TeamForgeHierarchySyncService);
                var fields = new[]
                {
                    Field(connection, "<HierarchyActiveStateAvailable>k__BackingField"),
                    Field(connection, "<HierarchyObjectSettingsAvailable>k__BackingField"),
                    Field(connection, "<ComponentPropertySyncAvailable>k__BackingField"),
                    Field(hierarchy, "_appliedHierarchyRevision"),
                    Field(connection, "<RectTransformLayoutAvailable>k__BackingField"),
                    Field(connection, "<TransformSyncAvailable>k__BackingField"),
                };
                var saved = Array.ConvertAll(fields, field => field.GetValue(null));
                try
                {
                    fields[0].SetValue(null, true);
                    fields[1].SetValue(null, true);
                    fields[2].SetValue(null, false);
                    fields[3].SetValue(null, 0L);
                    if (ui)
                    {
                        fields[4].SetValue(null, pose != "ui-legacy");
                        fields[5].SetValue(null, true);
                    }
                    var target = ui ? scenario.FirstRoot.transform.GetChild(0).gameObject : scenario.FirstRoot;
                    var id = ui ? scenario.FirstChildId : scenario.FirstRootId;
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, id, out var row), Is.True);
                    row.ActiveState = TeamForgeHierarchyState.ActiveStateOf(target);
                    row.CaptureObjectSettings(target);
                    scenario.Registry.Upsert(row);
                    var locks = TeamForgeTransformSyncService.Locks;
                    if (locked)
                        Assert.That(locks.Upsert(new TeamForgeLockRecord
                        {
                            sceneId = row.SceneId, objectId = row.ObjectId,
                            ownerUserId = "scene-lifecycle-teammate", ownerConnectionId = "other-connection",
                            ownerDisplayName = "Peer", ownerColor = "#3366FF",
                            expiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
                        }, out var error), Is.True, error);

                    var sharedPose = row.Transform.Clone();
                    if (ui)
                    {
                        var rect = (RectTransform)target.transform;
                        if (pose == "ui-viewport")
                        {
                            var viewport = (RectTransform)scenario.FirstRoot.transform;
                            viewport.sizeDelta = new Vector2(1000, 600);
                            viewport.ForceUpdateRectTransforms();
                            rect.ForceUpdateRectTransforms();
                        }
                        else
                        {
                            rect.anchoredPosition += new Vector2(17.5f, -2.25f);
                            // Distinct in Unity but below ordinary position coalescing.
                            const float width = 8f + 0.00007f;
                            rect.sizeDelta = new Vector2(width, 119.625f);
                            Assert.That(sharedPose.SizeDelta.x.Equals(8f), Is.True);
                            Assert.That(rect.sizeDelta.x.Equals(width), Is.True);
                        }
                    }
                    if (pose == "position") target.transform.localPosition = new Vector3(17, 2, 3);
                    if (pose == "rotation") target.transform.localRotation = Quaternion.Euler(0, 90, 0);
                    if (pose == "scale") target.transform.localScale = new Vector3(2, 3, 4);
                    var localPose = TeamForgeTransformState.Capture(target.transform);
                    if (ui)
                    {
                        Assert.That(localPose.LocalPosition.Equals(sharedPose.LocalPosition), Is.False);
                        Assert.That(localPose.SameAuthoredLayout(sharedPose), Is.EqualTo(pose == "ui-viewport"));
                    }
                    else if (pose != null) Assert.That(localPose.ApproximatelyEquals(sharedPose), Is.False);

                    if (local.Contains("tag")) target.tag = "EditorOnly";
                    if (local.Contains("layer")) target.layer = 2;
                    if (local.Contains("static")) GameObjectUtility.SetStaticEditorFlags(target, StaticEditorFlags.BatchingStatic);
                    if (peer == "tag" || peer.Contains("different-tag")) row.Tag = "Player";
                    if (peer == "same-tag") row.Tag = "EditorOnly";
                    if (peer.Contains("same-layer")) row.Layer = 2;
                    if (peer == "layer") row.Layer = 4;
                    if (peer.Contains("static")) row.StaticFlags = (int)StaticEditorFlags.BatchingStatic;

                    scenario.ReceiveTeammateChange("set_object_settings", row.ObjectId, row);
                    Assert.That(scenario.SentOperations, Is.Empty, "Applying a receipt must not submit an edit.");
                    Assert.That(scenario.Registry.TryGet(row.SceneId, row.ObjectId, out var shared), Is.True);
                    Assert.That(shared.Tag, Is.EqualTo(row.Tag));
                    Assert.That(shared.Layer, Is.EqualTo(row.Layer));
                    Assert.That(shared.StaticFlags, Is.EqualTo(row.StaticFlags));
                    if (locked) Assert.That(locks.Remove(row.SceneId, row.ObjectId), Is.True);
                    scenario.Update();
                    Assert.That(shared.Transform.ApproximatelyEquals(sharedPose), Is.True);
                    Assert.That(localPose.ApproximatelyEquals(TeamForgeTransformState.Capture(target.transform)), Is.True);
                    if (ui) Assert.That(localPose.SameAuthoredLayout(TeamForgeTransformState.Capture(target.transform)), Is.True);
                    if (!submit)
                    {
                        Assert.That(shared.ObjectSettingsDiffer(target), Is.False, "No independent edit should remain.");
                        Assert.That(scenario.SentOperations, Is.Empty);
                        return;
                    }

                    Assert.That(target.tag, Is.EqualTo(local.Contains("tag") ? "EditorOnly" : row.Tag));
                    Assert.That(target.layer, Is.EqualTo(local.Contains("layer") ? 2 : row.Layer));
                    Assert.That(TeamForgeHierarchyState.StaticFlagsOf(target), Is.EqualTo(
                        local.Contains("static") ? (int)StaticEditorFlags.BatchingStatic : row.StaticFlags));
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.kind, Is.EqualTo("set_object_settings"));
                    Assert.That(sent.objectId, Is.EqualTo(row.ObjectId));
                    Assert.That(sent.baseRevision, Is.EqualTo(row.HierarchyRevision));
                    Assert.That(sent.tag, Is.EqualTo(target.tag));
                    Assert.That(sent.layer, Is.EqualTo(target.layer));
                    Assert.That(sent.staticFlags, Is.EqualTo(TeamForgeHierarchyState.StaticFlagsOf(target)));
                    // JsonUtility may materialize an empty DTO. None of the
                    // non-zero edited axes belongs in a settings command.
                    if (pose != null)
                    {
                        Assert.That(sent.localPosition?.x ?? 0f, Is.Zero);
                        Assert.That(sent.localRotation?.y ?? 0f, Is.Zero);
                        Assert.That(sent.localScale?.x ?? 0f, Is.Zero);
                    }
                    row.Tag = sent.tag;
                    row.Layer = sent.layer;
                    row.StaticFlags = sent.staticFlags;
                    row.HierarchyRevision++;
                    hierarchy.GetMethod("HandleHierarchyApplied", BindingFlags.Static | BindingFlags.NonPublic)
                        .Invoke(null, new object[] { new HierarchyAppliedMessage
                        {
                            type = "hierarchy_applied", kind = sent.kind, operationId = sent.operationId, requestId = sent.requestId,
                            userId = sent.userId, sceneId = row.SceneId, objectId = row.ObjectId, baseRevision = sent.baseRevision,
                            serverRevision = row.HierarchyRevision, changedObjects = new[] { row.ToRecord() },
                            deletedObjectIds = Array.Empty<string>(),
                        } });
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "No echo after approval.");
                    Assert.That(scenario.Registry.TryGet(row.SceneId, row.ObjectId, out var confirmed), Is.True);
                    Assert.That(confirmed.ObjectSettingsDiffer(target), Is.False);
                    Assert.That(confirmed.Transform.ApproximatelyEquals(sharedPose), Is.True);
                    Assert.That(localPose.ApproximatelyEquals(TeamForgeTransformState.Capture(target.transform)), Is.True);
                    if (ui) Assert.That(localPose.SameAuthoredLayout(TeamForgeTransformState.Capture(target.transform)), Is.True);
                }
                finally
                {
                    for (var i = 0; i < fields.Length; i++) fields[i].SetValue(null, saved[i]);
                }
            }
        }

        [TestCase(true, false, false)]
        [TestCase(false, false, false)]
        [TestCase(true, true, false)]
        [TestCase(false, true, false)]
        [TestCase(true, false, true)]
        [TestCase(false, false, true)]
        public void LiveInspectorEditLeavesOnlyIndependentLocalFlagsToSend(
            bool remoteActive, bool bothChanged, bool lockedByPeer)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var active = Field(typeof(TeamForgeConnectionService), "<HierarchyActiveStateAvailable>k__BackingField");
                var settings = Field(typeof(TeamForgeConnectionService), "<HierarchyObjectSettingsAvailable>k__BackingField");
                var revision = Field(typeof(TeamForgeHierarchySyncService), "_appliedHierarchyRevision");
                var oldActive = active.GetValue(null);
                var oldSettings = settings.GetValue(null);
                var oldRevision = revision.GetValue(null);
                try
                {
                    active.SetValue(null, true);
                    settings.SetValue(null, true);
                    revision.SetValue(null, 0L);
                    var target = scenario.FirstRoot;
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var remote), Is.True);
                    remote.ActiveState = TeamForgeHierarchyState.ActiveStateOf(target);
                    remote.CaptureObjectSettings(target);
                    scenario.Registry.Upsert(remote);
                    var locks = TeamForgeTransformSyncService.Locks;
                    if (lockedByPeer)
                    {
                        Assert.That(locks.Upsert(new TeamForgeLockRecord
                        {
                            sceneId = scenario.FirstSceneId, objectId = scenario.FirstRootId,
                            ownerUserId = "scene-lifecycle-teammate", ownerConnectionId = "other-connection",
                            ownerDisplayName = "Peer", ownerColor = "#3366FF",
                            expiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
                        }, out var error), Is.True, error);
                    }

                    // The Inspector changed before the local scan. The teammate's
                    // receipt must not silently reset the other field group.
                    if (remoteActive)
                    {
                        target.tag = "EditorOnly";
                        target.layer = 2;
                        GameObjectUtility.SetStaticEditorFlags(target, StaticEditorFlags.BatchingStatic);
                    }
                    else if (!bothChanged) target.SetActive(false);
                    if (remoteActive || bothChanged) remote.ActiveState = TeamForgeHierarchyState.Inactive;
                    if (!remoteActive || bothChanged) remote.Layer = bothChanged ? 4 : 2;
                    scenario.ReceiveTeammateChange(remoteActive ? "set_active_state" : "set_object_settings",
                        scenario.FirstRootId, remote);
                    if (lockedByPeer)
                    {
                        // Releasing before our next scan must not resurrect a refused local edit.
                        Assert.That(locks.Remove(scenario.FirstSceneId, scenario.FirstRootId), Is.True);
                    }
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var received), Is.True);
                    Assert.That(received.ActiveState, Is.EqualTo(remote.ActiveState));
                    Assert.That(received.Layer, Is.EqualTo(remote.Layer));

                    scenario.Update();
                    if (bothChanged || lockedByPeer)
                    {
                        Assert.That(TeamForgeHierarchyState.ActiveStateOf(target), Is.EqualTo(remote.ActiveState));
                        Assert.That(remote.ObjectSettingsDiffer(target), Is.False);
                        Assert.That(scenario.SentOperations, Is.Empty, "Do not echo a full authoritative correction.");
                        return;
                    }
                    Assert.That(target.activeSelf, Is.False);
                    Assert.That(target.layer, Is.EqualTo(2));
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.objectId, Is.EqualTo(scenario.FirstRootId));
                    Assert.That(sent.baseRevision, Is.EqualTo(remote.HierarchyRevision));
                    Assert.That(sent.kind, Is.EqualTo(remoteActive ? "set_object_settings" : "set_active_state"));
                    if (remoteActive)
                    {
                        Assert.That(sent.tag, Is.EqualTo("EditorOnly"));
                        Assert.That(sent.layer, Is.EqualTo(2));
                        Assert.That(sent.staticFlags, Is.EqualTo((int)StaticEditorFlags.BatchingStatic));
                    }
                    else Assert.That(sent.activeState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                }
                finally
                {
                    active.SetValue(null, oldActive);
                    settings.SetValue(null, oldSettings);
                    revision.SetValue(null, oldRevision);
                }
            }
        }

        [TestCase("name")]
        [TestCase("active")]
        [TestCase("settings")]
        [TestCase("correction")]
        [TestCase("localPose")]
        public void LiveTailReparentKeepsOnlyIndependentEditsOnMover(string edit)
            => CheckLiveTailReparent(edit, null);

        [TestCase("set_active_state", "settings")]
        [TestCase("set_object_settings", "active")]
        [TestCase("rename_object", "settings")]
        [TestCase("set_object_settings", "name")]
        [TestCase("set_active_state", "correction")]
        [TestCase("rename_object", "localPose")]
        public void PendingParentEditDoesNotConsumeIndependentEditsOnTailMover(string pendingKind, string edit)
            => CheckLiveTailReparent(edit, pendingKind);

        [TestCase("set_active_state", "settings")]
        [TestCase("set_object_settings", "active")]
        [TestCase("rename_object", "name")]
        [TestCase("set_active_state", "correction")]
        [TestCase("set_object_settings", "localPose")]
        public void PendingEditInAnotherSceneKeepsIndependentEditsOnTailMover(string pendingKind, string edit)
            => CheckLiveTailReparent(edit, pendingKind, true);

        private static void CheckLiveTailReparent(string edit, string pendingKind, bool additive = false)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var connection = typeof(TeamForgeConnectionService);
                var fields = new[]
                {
                    Field(connection, "<HierarchyActiveStateAvailable>k__BackingField"),
                    Field(connection, "<HierarchyObjectSettingsAvailable>k__BackingField"),
                    Field(connection, "<HierarchyRenameRecoveryAvailable>k__BackingField"),
                    Field(connection, "<HierarchySiblingRecoveryAvailable>k__BackingField"),
                    Field(connection, "<HierarchyReparentRecoveryAvailable>k__BackingField"),
                    Field(connection, "<ComponentPropertySyncAvailable>k__BackingField"),
                    Field(typeof(TeamForgeHierarchySyncService), "_appliedHierarchyRevision"),
                };
                var saved = Array.ConvertAll(fields, field => field.GetValue(null));
                try
                {
                    for (var i = 0; i < fields.Length - 1; i++) fields[i].SetValue(null, i < 2);
                    fields[fields.Length - 1].SetValue(null, 0L);
                    var target = scenario.FirstRoot.transform.GetChild(0).gameObject;
                    var sceneId = scenario.FirstSceneId;
                    var id = scenario.FirstChildId;
                    Assert.That(scenario.Registry.TryGet(sceneId, id, out var row), Is.True);
                    row.ActiveState = TeamForgeHierarchyState.ActiveStateOf(target);
                    row.CaptureObjectSettings(target);
                    scenario.Registry.Upsert(row);
                    var parent = additive ? scenario.SecondRoot : scenario.FirstRoot;
                    var pendingScene = additive ? scenario.SecondSceneId : sceneId;
                    var pendingId = additive ? scenario.SecondRootId : scenario.FirstRootId;
                    var originalName = parent.name;
                    var service = typeof(TeamForgeHierarchySyncService);
                    if (pendingKind != null)
                    {
                        Assert.That(scenario.Registry.TryGet(pendingScene, pendingId, out var baseline), Is.True);
                        baseline.ActiveState = TeamForgeHierarchyState.ActiveStateOf(parent);
                        baseline.CaptureObjectSettings(parent);
                        scenario.Registry.Upsert(baseline);
                        if (pendingKind == "set_active_state") parent.SetActive(false);
                        else if (pendingKind == "set_object_settings") parent.layer = 2;
                        else parent.name = "Pending rename";
                        Invoke(service, "OnHierarchyChanged");
                        scenario.Update();
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                        Assert.That(scenario.SentOperations[0].sceneId, Is.EqualTo(pendingScene));
                        Assert.That(scenario.SentOperations[0].objectId, Is.EqualTo(pendingId));
                        Assert.That(scenario.SentOperations[0].kind, Is.EqualTo(pendingKind));
                    }
                    if (edit == "name") target.name = "Local name";
                    else if (edit == "active") target.SetActive(false);
                    else
                    {
                        target.tag = "EditorOnly";
                        target.layer = 2;
                        GameObjectUtility.SetStaticEditorFlags(target, StaticEditorFlags.BatchingStatic);
                    }
                    if (edit == "localPose") target.transform.localPosition = Vector3.left;
                    row.ParentObjectId = string.Empty;
                    row.SiblingIndex = target.scene.rootCount;
                    row.Transform.LocalPosition = new Vector3(4, 7, 9);
                    if (edit == "correction") row.Layer = 4;
                    scenario.ReceiveTeammateChange("reparent_object", id, row);

                    Assert.That(target.transform.parent, Is.Null);
                    Assert.That(target.transform.GetSiblingIndex(), Is.EqualTo(row.SiblingIndex));
                    Assert.That(target.transform.localPosition, Is.EqualTo(row.Transform.LocalPosition));
                    Assert.That(scenario.Registry.TryGet(sceneId, id, out var shared), Is.True);
                    Assert.That(shared.HierarchyRevision, Is.EqualTo(row.HierarchyRevision));
                    Assert.That(shared.Name, Is.EqualTo(row.Name));
                    Assert.That(shared.ActiveState, Is.EqualTo(row.ActiveState));
                    Assert.That(shared.Layer, Is.EqualTo(row.Layer));
                    Assert.That(target.name, Is.EqualTo(edit == "name" ? "Local name" : row.Name));
                    Assert.That(target.activeSelf, Is.EqualTo(edit != "active"));
                    Assert.That(target.tag, Is.EqualTo(edit == "settings" ? "EditorOnly" : row.Tag));
                    Assert.That(target.layer, Is.EqualTo(edit == "settings" ? 2 : row.Layer));
                    Assert.That((int)GameObjectUtility.GetStaticEditorFlags(target),
                        Is.EqualTo(edit == "settings" ? (int)StaticEditorFlags.BatchingStatic : row.StaticFlags));

                    var priorSends = pendingKind == null ? 0 : 1;
                    if (pendingKind != null)
                    {
                        scenario.Update();
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "Wait for the pending reply.");
                        var pending = scenario.SentOperations[0];
                        Assert.That(TeamForgeHierarchySyncService.IsOperationPendingFor(pendingScene, pending.objectId), Is.True);
                        var stale = new HierarchyConflictMessage
                        {
                            type = "hierarchy_conflict", requestId = pending.requestId, operationId = pending.operationId,
                            sceneId = pendingScene, objectId = pending.objectId, serverRevision = row.HierarchyRevision,
                            reason = "stale_revision",
                        };
                        service.GetMethod("HandleHierarchyConflict", BindingFlags.NonPublic | BindingFlags.Static)
                            .Invoke(null, new object[] { stale });
                        Assert.That(parent.activeSelf, Is.True);
                        Assert.That(parent.layer, Is.Zero);
                        Assert.That(parent.name, Is.EqualTo(originalName));
                    }
                    scenario.Update();
                    if (edit == "correction" || edit == "localPose")
                    {
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(priorSends));
                        return;
                    }
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(priorSends + 1));
                    var sent = scenario.SentOperations[priorSends];
                    Assert.That(sent.objectId, Is.EqualTo(id));
                    Assert.That(sent.sceneId, Is.EqualTo(sceneId));
                    Assert.That(sent.baseRevision, Is.EqualTo(row.HierarchyRevision));
                    Assert.That(sent.kind, Is.EqualTo(edit == "name" ? "rename_object" :
                        edit == "active" ? "set_active_state" : "set_object_settings"));
                    if (edit == "name") Assert.That(sent.name, Is.EqualTo(target.name));
                    else if (edit == "active") Assert.That(sent.activeState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                    else
                    {
                        Assert.That(sent.tag, Is.EqualTo(target.tag));
                        Assert.That(sent.layer, Is.EqualTo(target.layer));
                        Assert.That(sent.staticFlags, Is.EqualTo((int)StaticEditorFlags.BatchingStatic));
                    }
                }
                finally
                {
                    for (var i = 0; i < fields.Length; i++) fields[i].SetValue(null, saved[i]);
                }
            }
        }

        [TestCase(true, "mover", "settings")]
        [TestCase(true, "source", "active")]
        [TestCase(true, "destination", "name")]
        [TestCase(false, "mover", "active")]
        [TestCase(false, "source", "name")]
        [TestCase(false, "destination", "settings")]
        [TestCase(true, "mover", "correction")]
        [TestCase(false, "destination", "localPose")]
        [TestCase(true, "source", "leased")]
        [TestCase(false, "destination", "leased")]
        [TestCase(true, "source", "otherOwner")]
        [TestCase(false, "destination", "bothLocked")]
        public void OccupiedReparentRetainsOnlyIndependentInspectorEdits(bool intoParent, string member, string edit)
            => CheckOccupiedReparent(intoParent, member, edit, false);

        [TestCase(true, "mover", "settings")]
        [TestCase(false, "mover", "active")]
        [TestCase(true, "source", "name")]
        [TestCase(false, "destination", "settings")]
        [TestCase(true, "destination", "leased")]
        [TestCase(false, "source", "bothLocked")]
        [TestCase(true, "mover", "correction")]
        public void PendingEditInAnotherSceneKeepsIndependentEditsDuringReparent(
            bool intoParent, string member, string edit)
            => CheckOccupiedReparent(intoParent, member, edit, true);

        private static void CheckOccupiedReparent(bool intoParent, string member, string edit, bool additive)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var service = typeof(TeamForgeHierarchySyncService);
                var connection = typeof(TeamForgeConnectionService);
                var fields = new[]
                {
                    Field(connection, "<HierarchyActiveStateAvailable>k__BackingField"),
                    Field(connection, "<HierarchyObjectSettingsAvailable>k__BackingField"),
                    Field(connection, "<HierarchyRenameRecoveryAvailable>k__BackingField"),
                    Field(connection, "<HierarchySiblingRecoveryAvailable>k__BackingField"),
                    Field(connection, "<HierarchyReparentRecoveryAvailable>k__BackingField"),
                    Field(connection, "<ComponentPropertySyncAvailable>k__BackingField"),
                    Field(service, "_appliedHierarchyRevision"),
                };
                var saved = Array.ConvertAll(fields, field => field.GetValue(null));
                try
                {
                    for (var i = 0; i < fields.Length - 1; i++) fields[i].SetValue(null, i < 2);
                    fields[fields.Length - 1].SetValue(null, 0L);
                    var sceneId = scenario.SecondSceneId;
                    var parent = scenario.SecondRoot.transform;
                    var mover = new GameObject("Mover");
                    var source = new GameObject("Source");
                    var destination = new GameObject("Destination");
                    var members = new[] { mover, source, destination };
                    foreach (var item in members)
                    {
                        if (item.scene != parent.gameObject.scene) SceneManager.MoveGameObjectToScene(item, parent.gameObject.scene);
                        if ((item == destination) == intoParent) item.transform.SetParent(parent, false);
                    }
                    scenario.SaveSecondGroup(members);
                    var next = TeamForgeAuthorityView.Current.SessionRevision + 1;
                    TeamForgeHierarchyState Read(GameObject item)
                    {
                        Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(item, out var objectId), Is.True);
                        Assert.That(scenario.Registry.TryGet(sceneId, objectId, out var row), Is.True);
                        row.ActiveState = TeamForgeHierarchyState.ActiveStateOf(item);
                        row.CaptureObjectSettings(item);
                        scenario.Registry.Upsert(row);
                        row.HierarchyRevision = next;
                        return row;
                    }

                    var move = Read(mover);
                    var oldSibling = Read(source);
                    var newSibling = Read(destination);
                    move.ParentObjectId = newSibling.ParentObjectId;
                    move.SiblingIndex = newSibling.SiblingIndex;
                    move.Transform.LocalPosition = new Vector3(4, 7, 9);
                    oldSibling.SiblingIndex--;
                    newSibling.SiblingIndex++;
                    var target = member == "mover" ? mover : member == "source" ? source : destination;
                    var authority = member == "mover" ? move : member == "source" ? oldSibling : newSibling;
                    if (additive)
                    {
                        Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var first), Is.True);
                        first.ActiveState = TeamForgeHierarchyState.ActiveStateOf(scenario.FirstRoot);
                        first.CaptureObjectSettings(scenario.FirstRoot);
                        scenario.Registry.Upsert(first);
                        scenario.FirstRoot.layer = 2;
                        Invoke(service, "OnHierarchyChanged");
                        scenario.Update();
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                        var request = scenario.SentOperations[0];
                        Assert.That(request.sceneId, Is.EqualTo(scenario.FirstSceneId));
                        Assert.That(request.objectId, Is.EqualTo(scenario.FirstRootId));
                        Assert.That(request.kind, Is.EqualTo("set_object_settings"));
                    }
                    if (edit == "active") target.SetActive(false);
                    else if (edit == "name") target.name = "Local name";
                    else target.layer = 2;
                    var leased = edit == "leased" || edit == "otherOwner" || edit == "bothLocked";
                    if (leased)
                    {
                        void Lock(string id, string owner)
                        {
                            Assert.That(TeamForgeTransformSyncService.Locks.Upsert(new TeamForgeLockRecord
                            {
                                sceneId = sceneId, objectId = id, ownerUserId = owner,
                                ownerConnectionId = "peer-connection", ownerDisplayName = "Peer", ownerColor = "#3366FF",
                                expiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
                            }, out var error), Is.True, error);
                        }
                        Lock(move.ObjectId, edit == "otherOwner" ? "another" : "peer");
                        if (edit == "bothLocked") Lock(authority.ObjectId, "peer");
                        mover.layer = 3;
                    }
                    if (edit == "correction") oldSibling.Layer = 4;
                    if (edit == "localPose") mover.transform.localPosition = Vector3.left;
                    var rows = intoParent ? new[] { oldSibling, move, newSibling } : new[] { move, newSibling, oldSibling };
                    var receipt = new HierarchyAppliedMessage
                    {
                        type = "hierarchy_applied", kind = "reparent_object", userId = "peer",
                        sceneId = sceneId, objectId = move.ObjectId, operationId = Guid.NewGuid().ToString("N"),
                        baseRevision = next - 1, serverRevision = next, deletedObjectIds = Array.Empty<string>(),
                        changedObjects = Array.ConvertAll(rows, row => row.ToRecord()),
                    };
                    service.GetMethod("HandleHierarchyApplied", BindingFlags.NonPublic | BindingFlags.Static)
                        .Invoke(null, new object[] { receipt });
                    Assert.That(mover.transform.parent, Is.EqualTo(intoParent ? parent : null));
                    Assert.That(source.transform.parent, Is.EqualTo(intoParent ? null : parent));
                    Assert.That(destination.transform.parent, Is.EqualTo(mover.transform.parent));
                    Assert.That(mover.transform.localPosition, Is.EqualTo(move.Transform.LocalPosition));
                    Assert.That(mover.transform.GetSiblingIndex(), Is.EqualTo(move.SiblingIndex));
                    Assert.That(source.transform.GetSiblingIndex(), Is.EqualTo(oldSibling.SiblingIndex));
                    Assert.That(destination.transform.GetSiblingIndex(), Is.EqualTo(newSibling.SiblingIndex));
                    Assert.That(scenario.Registry.TryGet(sceneId, authority.ObjectId, out var shared), Is.True);
                    Assert.That(shared.Name, Is.EqualTo(authority.Name));
                    Assert.That(shared.ActiveState, Is.EqualTo(authority.ActiveState));
                    Assert.That(shared.Layer, Is.EqualTo(authority.Layer));
                    Assert.That(shared.HierarchyRevision, Is.EqualTo(next));
                    Assert.That(target.name, Is.EqualTo(edit == "name" ? "Local name" : authority.Name));
                    Assert.That(target.activeSelf, Is.EqualTo(edit != "active"));
                    Assert.That(target.layer, Is.EqualTo(edit == "settings" || edit == "leased" ? 2 : authority.Layer));
                    if (leased) Assert.That(mover.layer, Is.EqualTo(move.Layer), "Never retain edits on a peer-locked mover.");
                    if (edit == "correction") Assert.That(source.layer, Is.EqualTo(oldSibling.Layer));
                    var priorSends = additive ? 1 : 0;
                    if (additive)
                    {
                        scenario.Update();
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "Do not send before the pending reply.");
                        var pending = scenario.SentOperations[0];
                        Assert.That(TeamForgeHierarchySyncService.IsOperationPendingFor(pending.sceneId, pending.objectId), Is.True);
                        Assert.That(scenario.FirstRoot.layer, Is.EqualTo(2));
                        var refused = new HierarchyConflictMessage
                        {
                            type = "hierarchy_conflict", requestId = pending.requestId, operationId = pending.operationId,
                            sceneId = pending.sceneId, objectId = pending.objectId, serverRevision = next,
                            reason = "stale_revision",
                        };
                        service.GetMethod("HandleHierarchyConflict", BindingFlags.NonPublic | BindingFlags.Static)
                            .Invoke(null, new object[] { refused });
                        Assert.That(scenario.FirstRoot.layer, Is.Zero);
                    }
                    scenario.Update();
                    if (edit == "correction" || edit == "localPose" || edit == "otherOwner" || edit == "bothLocked")
                    {
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(priorSends));
                        return;
                    }
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(priorSends + 1));
                    var sent = scenario.SentOperations[priorSends];
                    Assert.That(sent.sceneId, Is.EqualTo(sceneId));
                    Assert.That(sent.objectId, Is.EqualTo(authority.ObjectId));
                    Assert.That(sent.baseRevision, Is.EqualTo(next));
                    Assert.That(sent.kind, Is.EqualTo(edit == "name" ? "rename_object" :
                        edit == "active" ? "set_active_state" : "set_object_settings"));
                    if (edit == "name") Assert.That(sent.name, Is.EqualTo(target.name));
                    else if (edit == "active") Assert.That(sent.activeState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                    else Assert.That(sent.layer, Is.EqualTo(2));
                }
                finally
                {
                    for (var i = 0; i < fields.Length; i++) fields[i].SetValue(null, saved[i]);
                }
            }
        }

        [TestCase(true, true, true, "settings")]
        [TestCase(false, false, true, "active")]
        [TestCase(false, true, false, "name")]
        [TestCase(true, false, false, "settings")]
        [TestCase(true, true, false, "leased")]
        [TestCase(false, false, true, "leased")]
        [TestCase(false, true, false, "shiftedLease")]
        [TestCase(false, false, false, "correction")]
        [TestCase(true, true, false, "localPose")]
        public void LiveReorderWithoutSiblingRecoveryPreservesIndependentEdits(
            bool children, bool forward, bool editMover, string edit)
            => CheckLiveReorder(children, forward, editMover, edit, false);

        [TestCase(true, true, true, "settings")]
        [TestCase(false, false, false, "active")]
        public void PendingEditInAnotherSceneKeepsIndependentEditsDuringReorder(
            bool children, bool forward, bool editMover, string edit)
            => CheckLiveReorder(children, forward, editMover, edit, true);

        private static void CheckLiveReorder(bool children, bool forward, bool editMover, string edit, bool additive)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var service = typeof(TeamForgeHierarchySyncService);
                var connection = typeof(TeamForgeConnectionService);
                var fields = new[]
                {
                    Field(connection, "<HierarchyActiveStateAvailable>k__BackingField"),
                    Field(connection, "<HierarchyObjectSettingsAvailable>k__BackingField"),
                    Field(connection, "<HierarchyRenameRecoveryAvailable>k__BackingField"),
                    Field(connection, "<HierarchySiblingRecoveryAvailable>k__BackingField"),
                    Field(connection, "<HierarchyReparentRecoveryAvailable>k__BackingField"),
                    Field(connection, "<ComponentPropertySyncAvailable>k__BackingField"),
                    Field(service, "_appliedHierarchyRevision"),
                };
                var saved = Array.ConvertAll(fields, field => field.GetValue(null));
                try
                {
                    for (var i = 0; i < fields.Length - 1; i++) fields[i].SetValue(null, i < 2);
                    fields[fields.Length - 1].SetValue(null, 0L);
                    var sceneId = scenario.SecondSceneId;
                    var parent = children ? scenario.SecondRoot.transform : null;
                    var members = new[] { new GameObject("A"), new GameObject("B"), new GameObject("C") };
                    foreach (var item in members)
                    {
                        if (item.scene != scenario.SecondRoot.scene)
                            SceneManager.MoveGameObjectToScene(item, scenario.SecondRoot.scene);
                        if (children) item.transform.SetParent(parent, false);
                    }
                    scenario.SaveSecondGroup(members);
                    var next = TeamForgeAuthorityView.Current.SessionRevision + 1;
                    var mover = forward ? members[0] : members[2];
                    var target = editMover ? mover : members[1];
                    var order = forward ? new[] { members[1], members[2], mover } : new[] { mover, members[0], members[1] };
                    var rows = new TeamForgeHierarchyObjectRecord[order.Length];
                    for (var i = 0; i < order.Length; i++)
                    {
                        var item = order[i];
                        Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(item, out var id), Is.True);
                        Assert.That(scenario.Registry.TryGet(sceneId, id, out var row), Is.True);
                        row.ActiveState = TeamForgeHierarchyState.ActiveStateOf(item);
                        row.CaptureObjectSettings(item);
                        scenario.Registry.Upsert(row);
                        rows[i] = row.ToRecord();
                        rows[i].siblingIndex = i + (children ? 0 : 1);
                        rows[i].hierarchyRevision = next;
                    }
                    var move = rows[Array.IndexOf(order, mover)];
                    var authority = rows[Array.IndexOf(order, target)];
                    if (additive)
                    {
                        Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var original), Is.True);
                        original.ActiveState = TeamForgeHierarchyState.ActiveStateOf(scenario.FirstRoot);
                        scenario.Registry.Upsert(original);
                        scenario.FirstRoot.SetActive(false);
                        Invoke(service, "OnHierarchyChanged");
                        scenario.Update();
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                        Assert.That(scenario.SentOperations[0].objectId, Is.EqualTo(scenario.FirstRootId));
                        Assert.That(scenario.SentOperations[0].kind, Is.EqualTo("set_active_state"));
                    }
                    if (edit == "active") target.SetActive(false);
                    else if (edit == "name") target.name = "Local name";
                    else target.layer = 2;
                    if (edit == "leased" || edit == "shiftedLease")
                    {
                        Assert.That(TeamForgeTransformSyncService.Locks.Upsert(new TeamForgeLockRecord
                        {
                            sceneId = sceneId, objectId = edit == "shiftedLease" ? authority.objectId : move.objectId,
                            ownerUserId = "peer",
                            ownerConnectionId = "peer-connection", ownerDisplayName = "Peer", ownerColor = "#3366FF",
                            expiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
                        }, out var error), Is.True, error);
                    }
                    if (edit == "correction") move.layer = 4;
                    if (edit == "localPose") mover.transform.localPosition = Vector3.left;
                    var receipt = new HierarchyAppliedMessage
                    {
                        type = "hierarchy_applied", kind = "reorder_sibling", userId = "peer",
                        sceneId = sceneId, objectId = move.objectId, operationId = Guid.NewGuid().ToString("N"),
                        baseRevision = next - 1, serverRevision = next, deletedObjectIds = Array.Empty<string>(),
                        changedObjects = rows,
                    };
                    service.GetMethod("HandleHierarchyApplied", BindingFlags.NonPublic | BindingFlags.Static)
                        .Invoke(null, new object[] { receipt });
                    var priorSends = additive ? 1 : 0;
                    if (additive) scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(priorSends));
                    if (additive)
                    {
                        if (edit == "active") Assert.That(target.activeSelf, Is.False);
                        else Assert.That(target.layer, Is.EqualTo(2));
                        var pending = scenario.SentOperations[0];
                        Assert.That(TeamForgeHierarchySyncService.IsOperationPendingFor(scenario.FirstSceneId, pending.objectId), Is.True);
                        var stale = new HierarchyConflictMessage
                        {
                            type = "hierarchy_conflict", requestId = pending.requestId, operationId = pending.operationId,
                            sceneId = scenario.FirstSceneId, objectId = pending.objectId, serverRevision = next, reason = "stale_revision",
                        };
                        service.GetMethod("HandleHierarchyConflict", BindingFlags.NonPublic | BindingFlags.Static)
                            .Invoke(null, new object[] { stale });
                        Assert.That(scenario.FirstRoot.activeSelf, Is.True);
                    }
                    for (var i = 0; i < order.Length; i++)
                    {
                        Assert.That(order[i].transform.parent, Is.EqualTo(parent));
                        Assert.That(order[i].transform.GetSiblingIndex(), Is.EqualTo(rows[i].siblingIndex));
                    }
                    Assert.That(scenario.Registry.TryGet(sceneId, authority.objectId, out var shared), Is.True);
                    Assert.That(shared.Name, Is.EqualTo(authority.name));
                    Assert.That(shared.ActiveState, Is.EqualTo(authority.activeState));
                    Assert.That(shared.Layer, Is.EqualTo(authority.layer));
                    Assert.That(shared.HierarchyRevision, Is.EqualTo(next));
                    if (edit == "correction") Assert.That(mover.layer, Is.EqualTo(4));
                    if (edit == "leased" || edit == "shiftedLease")
                        Assert.That(TeamForgeTransformSyncService.Locks.Remove(sceneId, edit == "shiftedLease" ? authority.objectId : move.objectId), Is.True);
                    scenario.Update();
                    if (edit == "correction" || edit == "localPose" || edit == "shiftedLease" || edit == "leased")
                    {
                        Assert.That(target.layer, Is.EqualTo(authority.layer));
                        Assert.That(scenario.SentOperations, Is.Empty);
                        return;
                    }
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(priorSends + 1));
                    var sent = scenario.SentOperations[priorSends];
                    Assert.That(sent.sceneId, Is.EqualTo(sceneId));
                    Assert.That(sent.objectId, Is.EqualTo(authority.objectId));
                    Assert.That(sent.baseRevision, Is.EqualTo(next));
                    Assert.That(sent.kind, Is.EqualTo(edit == "name" ? "rename_object" :
                        edit == "active" ? "set_active_state" : "set_object_settings"));
                    if (edit == "name") Assert.That(sent.name, Is.EqualTo("Local name"));
                    else if (edit == "active") Assert.That(sent.activeState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                    else Assert.That(sent.layer, Is.EqualTo(2));
                }
                finally
                {
                    for (var i = 0; i < fields.Length; i++) fields[i].SetValue(null, saved[i]);
                }
            }
        }

        [TestCase(false, "settings")]
        [TestCase(true, "active")]
        [TestCase(true, "name")]
        [TestCase(false, "correction")]
        [TestCase(true, "locked")]
        public void LiveInsertionKeepsOnlyIndependentEditsOnShiftedSiblings(bool children, string edit)
            => CheckLiveSiblingShift(children, edit, false);

        [TestCase(false, "settings")]
        [TestCase(true, "active")]
        [TestCase(true, "name")]
        [TestCase(false, "correction")]
        [TestCase(true, "locked")]
        public void LiveLeafRemovalKeepsOnlyIndependentEditsOnShiftedSiblings(bool children, string edit)
            => CheckLiveSiblingShift(children, edit, true);

        [TestCase(false, false, "set_object_settings", "active")]
        [TestCase(false, true, "set_active_state", "settings")]
        [TestCase(true, false, "rename_object", "settings")]
        [TestCase(true, true, "rename_object", "active")]
        [TestCase(false, true, "set_object_settings", "name")]
        [TestCase(false, false, "set_active_state", "locked")]
        [TestCase(true, true, "set_object_settings", "correction")]
        public void UnrelatedPendingEditDoesNotConsumeShiftedSiblingEdits(
            bool children, bool removal, string pendingKind, string edit)
            => CheckLiveSiblingShift(children, edit, removal, pendingKind);

        [TestCase(false, "settings", null)]
        [TestCase(true, "active", null)]
        [TestCase(false, "name", "set_active_state")]
        [TestCase(true, "settings", "rename_object")]
        [TestCase(false, "correction", null)]
        [TestCase(true, "locked", null)]
        public void SubtreeRemovalKeepsIndependentEditsOnSurvivingSiblings(bool children, string edit, string pendingKind)
            => CheckLiveSiblingShift(children, edit, true, pendingKind, subtree: true);

        [TestCase(false, "settings")]
        [TestCase(true, "active")]
        [TestCase(true, "name")]
        [TestCase(false, "correction")]
        [TestCase(true, "locked")]
        public void LivePrimitiveLeafRemovalKeepsIndependentSiblingEditsAndUndo(bool children, string edit)
            => CheckLiveSiblingShift(children, edit, true, primitive: true);

        [TestCase(false, "set_active_state", "settings", false)]
        [TestCase(true, "set_object_settings", "active", false)]
        [TestCase(true, "set_active_state", "settings", true)]
        [TestCase(false, "set_object_settings", "active", true)]
        [TestCase(true, "set_object_settings", "correction", false)]
        [TestCase(false, "set_active_state", "locked", true)]
        public void PeerPrimitiveRemovalKeepsSiblingEditsWhileAnUnrelatedRequestIsPending(
            bool children, string pendingKind, string edit, bool additive)
            => CheckLiveSiblingShift(children, edit, true, pendingKind, primitive: true, additive: additive);

        [TestCase(false, "set_active_state", "settings")]
        [TestCase(true, "set_object_settings", "active")]
        [TestCase(false, "set_object_settings", "name")]
        [TestCase(true, "set_active_state", "correction")]
        [TestCase(false, "set_object_settings", "locked")]
        public void PeerPrimitiveInsertionKeepsSiblingEditsWhileAnUnrelatedRequestIsPending(
            bool children, string pendingKind, string edit)
            => CheckLiveSiblingShift(children, edit, false, pendingKind, primitive: true);

        [TestCase(false, false, "set_active_state", "settings", true)]
        [TestCase(true, false, "set_object_settings", "active", true)]
        [TestCase(false, false, "rename_object", "settings", false)]
        [TestCase(true, true, "set_active_state", "name", false)]
        [TestCase(false, true, "set_object_settings", "active", false)]
        [TestCase(true, true, "set_object_settings", "correction", false)]
        [TestCase(false, false, "set_active_state", "locked", false)]
        public void PendingEditInAnotherSceneKeepsShiftedSiblingEdits(
            bool children, bool removal, string pendingKind, string edit, bool primitive)
            => CheckLiveSiblingShift(children, edit, removal, pendingKind, primitive: primitive, additive: true);

        [TestCase(false, false, "settings", false, false)]
        [TestCase(true, true, "active", true, false)]
        [TestCase(true, false, "active", true, true)]
        [TestCase(false, true, "settings", false, true)]
        [TestCase(true, true, "settings", false, true)]
        [TestCase(false, false, "active", true, true)]
        [TestCase(false, true, "correction", true, true)]
        [TestCase(true, false, "locked", false, false)]
        public void PeerPrimitiveShiftKeepsIndependentEditsDuringOrdinaryRename(
            bool children, bool removal, string edit, bool additive, bool durable)
            => CheckLiveSiblingShift(children, edit, removal, "rename_object", primitive: true,
                additive: additive, durableRename: durable);

        [TestCase(false, "active", false)]
        [TestCase(false, "settings", true)]
        [TestCase(true, "settings", false)]
        [TestCase(true, "active", true)]
        [TestCase(false, "locked", false)]
        [TestCase(false, "correction", true)]
        public void PeerSiblingShiftPreservesOnlyIndependentSavedPrefabOverrides(bool children, string edit, bool removal)
        {
            var path = $"Assets/__TeamForgeShift_{Guid.NewGuid():N}.prefab";
            try { CheckLiveSiblingShift(children, edit, removal, prefabPath: path); }
            finally { AssetDatabase.DeleteAsset(path); }
        }

        private static void CheckLiveSiblingShift(bool children, string edit, bool removal, string pendingKind = null,
            bool subtree = false, bool primitive = false, bool additive = false, bool durableRename = false,
            string prefabPath = null)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var service = typeof(TeamForgeHierarchySyncService);
                var connection = typeof(TeamForgeConnectionService);
                var active = Field(connection, "<HierarchyActiveStateAvailable>k__BackingField");
                var settings = Field(connection, "<HierarchyObjectSettingsAvailable>k__BackingField");
                var rename = Field(connection, "<HierarchyRenameRecoveryAvailable>k__BackingField");
                var sibling = Field(connection, "<HierarchySiblingRecoveryAvailable>k__BackingField");
                var revision = Field(service, "_appliedHierarchyRevision");
                var notice = Field(service, "_hierarchyOnlyCreationNoticeIssued");
                var saved = new[] { active.GetValue(null), settings.GetValue(null), rename.GetValue(null),
                    sibling.GetValue(null), revision.GetValue(null), notice.GetValue(null) };
                var primitiveFields = new[]
                {
                    Field(connection, "<PrimitiveTemplateSyncAvailable>k__BackingField"),
                    Field(service, "_appliedPrimitiveScene"), Field(service, "_appliedPrimitiveRevision"),
                    Field(service, "_appliedPrimitiveReplay"),
                };
                var oldPrimitive = Array.ConvertAll(primitiveFields, field => field.GetValue(null));
                var undoGroup = -1;
                var changedId = "tf:" + Guid.NewGuid().ToString("N");
                try
                {
                    active.SetValue(null, true);
                    settings.SetValue(null, true);
                    rename.SetValue(null, false);
                    sibling.SetValue(null, false);
                    revision.SetValue(null, 0L);
                    notice.SetValue(null, true);
                    Field(connection, "<ComponentPropertySyncAvailable>k__BackingField").SetValue(null, false);
                    var parent = children ? scenario.SecondRoot.transform : null;
                    var scene = scenario.SecondRoot.scene;
                    var sceneId = scenario.SecondSceneId;
                    var separateParent = primitive && children && (!removal || (pendingKind != null && !additive));
                    if (separateParent)
                    {
                        // A same-Scene pending Inspector edit targets SecondRoot, not the affected parent.
                        parent = new GameObject("Destination").transform;
                        if (parent.gameObject.scene != scene) SceneManager.MoveGameObjectToScene(parent.gameObject, scene);
                    }
                    var removed = removal && !primitive ? new GameObject("Peer removes") : null;
                    GameObject prefab = null;
                    if (prefabPath != null)
                    {
                        if (removed != null && removed.scene != scene) SceneManager.MoveGameObjectToScene(removed, scene);
                        var source = new GameObject("Saved source");
                        try { prefab = PrefabUtility.SaveAsPrefabAsset(source, prefabPath); }
                        finally { Object.DestroyImmediate(source); }
                        Assert.That(prefab, Is.Not.Null);
                    }
                    var pair = prefab == null ? new[] { new GameObject("B"), new GameObject("C") } :
                        new[] { (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene),
                                (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene) };
                    var group = removed != null ? new[] { removed, pair[0], pair[1] } : pair;
                    foreach (var item in group)
                    {
                        if (item.scene != scene) SceneManager.MoveGameObjectToScene(item, scene);
                        if (children) item.transform.SetParent(parent, false);
                    }
                    var deleted = new List<string>();
                    GameObject child = null, grandchild = null;
                    if (subtree)
                    {
                        child = new GameObject("Removed child");
                        grandchild = new GameObject("Removed grandchild");
                        foreach (var item in new[] { child, grandchild })
                            if (item.scene != scene) SceneManager.MoveGameObjectToScene(item, scene);
                        child.transform.SetParent(removed.transform, false);
                        grandchild.transform.SetParent(child.transform, false);
                        child.SetActive(false);
                        group = new[] { removed, child, grandchild, pair[0], pair[1] };
                    }
                    scenario.SaveSecondGroup(separateParent ? new[] { parent.gameObject, pair[0], pair[1] } : group);
                    var parentId = string.Empty;
                    if (children) Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(parent.gameObject, out parentId), Is.True);
                    if (primitive) primitiveFields[0].SetValue(null, true);
                    if (primitive && removal)
                    {
                        // The peer has inserted a logical Cube before both saved siblings.
                        // Reproduce its native Collider here; the real catalog is tested separately.
                        removed = GameObject.CreatePrimitive(PrimitiveType.Cube);
                        if (removed.scene != scene) SceneManager.MoveGameObjectToScene(removed, scene);
                        if (children) removed.transform.SetParent(parent, false);
                        removed.transform.SetSiblingIndex(children ? 0 : 1);
                        Assert.That(TeamForgeHierarchyIdentityRegistry.BindLogical(changedId, removed), Is.True);
                        var created = TeamForgeAuthorityView.Current.SessionRevision + 1;
                        TeamForgeAuthorityView.ObserveRevision(created);
                        scenario.Registry.Upsert(new TeamForgeHierarchyState
                        {
                            SceneId = sceneId, ObjectId = changedId, Name = removed.name,
                            ParentObjectId = parentId,
                            SiblingIndex = removed.transform.GetSiblingIndex(), PrimitiveTemplate = TeamForgePrimitiveTemplateRuntime.Cube,
                            ActiveState = TeamForgeHierarchyState.Active, Tag = removed.tag,
                            CreatedRevision = created, HierarchyRevision = created,
                        });
                        ((Dictionary<string, GameObject>)Field(service, "LocalObjectByKey").GetValue(null))
                            [sceneId + "\n" + changedId] = removed;
                        // A scan can visit this Scene before the pending edit's Scene.
                        // Record the prior insertion now so that scan sees no local reorder.
                        foreach (var siblingObject in pair)
                        {
                            Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(siblingObject, out var siblingId), Is.True);
                            Assert.That(scenario.Registry.TryGet(sceneId, siblingId, out var shifted), Is.True);
                            shifted.SiblingIndex = siblingObject.transform.GetSiblingIndex();
                            shifted.HierarchyRevision = created;
                            scenario.Registry.Upsert(shifted);
                        }
                        deleted.Add(changedId);
                    }
                    else if (removal)
                    {
                        Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(removed, out changedId), Is.True);
                        deleted.Add(changedId);
                        if (subtree)
                            foreach (var member in new[] { child, grandchild })
                            {
                                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(member, out var memberId), Is.True);
                                deleted.Add(memberId);
                            }
                    }
                    using var recovery = durableRename ? new InspectorRenameReviewScope(false) : null;
                    if (durableRename) rename.SetValue(null, true);
                    var root = additive ? scenario.FirstRoot : scenario.SecondRoot;
                    var pendingScene = additive ? scenario.FirstSceneId : sceneId;
                    var pendingId = additive ? scenario.FirstRootId : scenario.SecondRootId;
                    var originalName = root.name;
                    if (pendingKind != null)
                    {
                        Assert.That(scenario.Registry.TryGet(pendingScene, pendingId, out var baseline), Is.True);
                        baseline.ActiveState = TeamForgeHierarchyState.ActiveStateOf(root);
                        baseline.CaptureObjectSettings(root);
                        scenario.Registry.Upsert(baseline);
                        if (pendingKind == "set_active_state") root.SetActive(false);
                        else if (pendingKind == "set_object_settings") root.layer = 2;
                        else root.name = "Pending rename";
                        Invoke(service, "OnHierarchyChanged");
                        scenario.Update();
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                        Assert.That(scenario.SentOperations[0].sceneId, Is.EqualTo(pendingScene));
                        Assert.That(scenario.SentOperations[0].objectId, Is.EqualTo(pendingId));
                        Assert.That(scenario.SentOperations[0].kind, Is.EqualTo(pendingKind));
                    }
                    if (primitive)
                    {
                        Undo.IncrementCurrentGroup();
                        undoGroup = Undo.GetCurrentGroup();
                        Undo.RegisterCompleteObjectUndo(pair[1], "Only the second sibling");
                    }
                    var priorSends = pendingKind == null ? 0 : 1;
                    var next = TeamForgeAuthorityView.Current.SessionRevision + 1;
                    var first = children ? 0 : 1;
                    var offset = removal ? 0 : 1;
                    var rows = new TeamForgeHierarchyObjectRecord[pair.Length + offset];
                    if (!removal)
                    {
                        rows[0] = new TeamForgeHierarchyState
                        {
                            SceneId = sceneId, ObjectId = changedId, Name = "Peer insertion",
                            ParentObjectId = parentId,
                            PrimitiveTemplate = primitive ? TeamForgePrimitiveTemplateRuntime.Cube : string.Empty,
                            SiblingIndex = first, ActiveState = TeamForgeHierarchyState.Active, Tag = "Untagged",
                            CreatedRevision = next, HierarchyRevision = next,
                        }.ToRecord();
                    }
                    for (var i = 0; i < pair.Length; i++)
                    {
                        var item = pair[i];
                        Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(item, out var id), Is.True);
                        Assert.That(scenario.Registry.TryGet(sceneId, id, out var before), Is.True);
                        before.ActiveState = TeamForgeHierarchyState.ActiveStateOf(item);
                        before.CaptureObjectSettings(item);
                        scenario.Registry.Upsert(before);
                        var row = before.ToRecord();
                        row.siblingIndex += removal ? -1 : 1;
                        row.hierarchyRevision = next;
                        rows[i + offset] = row;
                        if (edit == "name") item.name += " local";
                        else if (edit == "active") item.SetActive(false);
                        else
                        {
                            item.tag = "EditorOnly";
                            item.layer = 2;
                            GameObjectUtility.SetStaticEditorFlags(item, StaticEditorFlags.BatchingStatic);
                        }
                        if (prefab != null) PrefabUtility.RecordPrefabInstancePropertyModifications(item);
                    }

                    var locks = TeamForgeTransformSyncService.Locks;
                    if (edit == "locked")
                        Assert.That(locks.Upsert(new TeamForgeLockRecord
                        {
                            sceneId = sceneId, objectId = rows[offset].objectId, ownerUserId = "peer",
                            ownerConnectionId = "peer-connection", ownerDisplayName = "Peer", ownerColor = "#3366FF",
                            expiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
                        }, out var error), Is.True, error);
                    if (edit == "correction") rows[offset].layer = 4;
                    var receive = service.GetMethod("HandleHierarchyApplied", BindingFlags.NonPublic | BindingFlags.Static);
                    void Apply(HierarchyAppliedMessage receipt) => receive.Invoke(null, new object[] { receipt });
                    Apply(new HierarchyAppliedMessage
                    {
                        type = "hierarchy_applied", kind = removal ? "delete_object" : "create_object",
                        operationId = Guid.NewGuid().ToString("N"),
                        userId = "peer", sceneId = sceneId, objectId = changedId, baseRevision = next - 1, serverRevision = next,
                        changedObjects = rows, deletedObjectIds = deleted.ToArray(), componentTopologyChanged = primitive,
                    });
                    if (pendingKind != null)
                    {
                        scenario.Update();
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "Wait for the original reply.");
                        var pending = scenario.SentOperations[0];
                        Assert.That(TeamForgeHierarchySyncService.IsOperationPendingFor(pendingScene, pending.objectId), Is.True);
                        var stale = new HierarchyConflictMessage
                        {
                            type = "hierarchy_conflict", requestId = pending.requestId, operationId = pending.operationId,
                            sceneId = pendingScene, objectId = pending.objectId, serverRevision = next, reason = "stale_revision",
                        };
                        service.GetMethod("HandleHierarchyConflict", BindingFlags.NonPublic | BindingFlags.Static)
                            .Invoke(null, new object[] { stale });
                        Assert.That(root.activeSelf, Is.True);
                        Assert.That(root.layer, Is.Zero);
                        Assert.That(root.name, Is.EqualTo(durableRename ? "Pending rename" : originalName));
                    }
                    if (edit == "locked") Assert.That(locks.Remove(sceneId, rows[offset].objectId), Is.True);
                    if (removal)
                    {
                        Assert.That(removed == null, Is.True);
                        if (subtree) Assert.That(child == null && grandchild == null, Is.True);
                        foreach (var deletedId in deleted)
                            Assert.That(scenario.Registry.IsTombstoned(sceneId, deletedId), Is.True);
                    }
                    else
                    {
                        Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(changedId, out var addedObject), Is.True);
                        Assert.That(addedObject.transform.GetSiblingIndex(), Is.EqualTo(first));
                        Assert.That(addedObject.transform.parent, Is.EqualTo(parent));
                        if (primitive)
                            Assert.That(TeamForgePrimitiveTemplateRuntime.BuiltInMeshTemplate(
                                addedObject.GetComponent<MeshFilter>().sharedMesh), Is.EqualTo(TeamForgePrimitiveTemplateRuntime.Cube));
                    }
                    Assert.That(scenario.SecondRoot.transform.GetSiblingIndex(), Is.Zero);
                    var skip = edit == "locked" || edit == "correction" ? 1 : 0;
                    for (var i = 0; i < pair.Length; i++)
                    {
                        var item = pair[i];
                        var row = rows[i + offset];
                        Assert.That(item.transform.GetSiblingIndex(), Is.EqualTo(first + offset + i));
                        Assert.That(item.transform.parent, Is.EqualTo(parent));
                        Assert.That(item.name, Is.EqualTo(edit == "name" ? row.name + " local" : row.name));
                        Assert.That(item.activeSelf, Is.EqualTo(edit != "active"));
                        var local = i >= skip && edit != "active" && edit != "name";
                        Assert.That(item.tag, Is.EqualTo(local ? "EditorOnly" : row.tag));
                        Assert.That(item.layer, Is.EqualTo(local ? 2 : row.layer));
                        Assert.That((int)GameObjectUtility.GetStaticEditorFlags(item),
                            Is.EqualTo(local ? (int)StaticEditorFlags.BatchingStatic : row.staticFlags));
                        Assert.That(scenario.Registry.TryGet(sceneId, row.objectId, out var actual), Is.True);
                        Assert.That(actual.Name, Is.EqualTo(row.name));
                        Assert.That(actual.Layer, Is.EqualTo(row.layer));
                        Assert.That(actual.ActiveState, Is.EqualTo(row.activeState));
                        if (prefab != null)
                        {
                            Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(item), Is.SameAs(prefab));
                            Assert.That(GlobalObjectId.GetGlobalObjectIdSlow(item).ToString(), Is.EqualTo(row.objectId));
                            if (i >= skip)
                                Assert.That(Array.Exists(PrefabUtility.GetPropertyModifications(item), change =>
                                    change.target == prefab && change.propertyPath == (edit == "active" ? "m_IsActive" : "m_Layer") &&
                                    change.value == (edit == "active" ? "0" : "2")), Is.True);
                        }
                        if (i < skip) continue;

                        scenario.Update();
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(priorSends + i + 1 - skip));
                        var sent = scenario.SentOperations[priorSends + i - skip];
                        Assert.That(sent.sceneId, Is.EqualTo(sceneId));
                        Assert.That(sent.objectId, Is.EqualTo(row.objectId));
                        Assert.That(sent.baseRevision, Is.EqualTo(next));
                        Assert.That(sent.kind, Is.EqualTo(edit == "name" ? "rename_object" :
                            edit == "active" ? "set_active_state" : "set_object_settings"));
                        if (edit == "name") row.name = sent.name;
                        else if (edit == "active") row.activeState = sent.activeState;
                        else { row.tag = sent.tag; row.layer = sent.layer; row.staticFlags = sent.staticFlags; }
                        Assert.That(row.name, Is.EqualTo(item.name));
                        Assert.That(row.activeState, Is.EqualTo(TeamForgeHierarchyState.ActiveStateOf(item)));
                        Assert.That(row.tag, Is.EqualTo(item.tag));
                        Assert.That(row.layer, Is.EqualTo(item.layer));
                        Assert.That(row.staticFlags, Is.EqualTo((int)GameObjectUtility.GetStaticEditorFlags(item)));
                        row.hierarchyRevision = ++next;
                        Apply(new HierarchyAppliedMessage
                        {
                            type = "hierarchy_applied", kind = sent.kind, operationId = sent.operationId, requestId = sent.requestId,
                            userId = sent.userId, sceneId = sceneId, objectId = row.objectId, baseRevision = sent.baseRevision,
                            serverRevision = next, changedObjects = new[] { row }, deletedObjectIds = Array.Empty<string>(),
                        });
                    }
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(priorSends + 2 - skip), "No echo of the teammate's order.");
                    if (durableRename)
                    {
                        var drafts = TeamForgeHierarchySyncService.RecoveryRenameRows();
                        Assert.That(drafts, Has.Count.EqualTo(1));
                        Assert.That(drafts[0].operationId, Is.EqualTo(scenario.SentOperations[0].operationId));
                        Assert.That(drafts[0].objectId, Is.EqualTo(pendingId));
                        Assert.That(drafts[0].needsReview, Is.True);
                        var archive = new TeamForgeHierarchyRenameRecoveryStore(recovery.Path);
                        Assert.That(archive.Load(out var loadError), Is.True, loadError);
                        Assert.That(archive.TryGet(drafts[0].Key, out var savedName), Is.True);
                        Assert.That(savedName.desiredName, Is.EqualTo("Pending rename"));
                        Assert.That(savedName.operationId, Is.EqualTo(drafts[0].operationId));
                        Assert.That(savedName.needsReview, Is.True);
                    }
                    if (primitive)
                    {
                        using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(undoGroup);
                        undoGroup = -1;
                        Assert.That(pair[1].name, Is.EqualTo("C"));
                        Assert.That(pair[1].activeSelf, Is.True);
                        Assert.That(pair[1].layer, Is.Zero);
                        Assert.That(pair[1].tag, Is.EqualTo("Untagged"));
                        Assert.That((int)GameObjectUtility.GetStaticEditorFlags(pair[1]), Is.Zero);
                        Assert.That(pair[1].transform.GetSiblingIndex(), Is.EqualTo(first + offset + 1));
                        Assert.That(pair[0].layer, Is.EqualTo(rows[offset].layer));
                        if (removal)
                            Assert.That(removed == null && scenario.Registry.IsTombstoned(sceneId, changedId), Is.True);
                        else
                            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(changedId, out _), Is.True);
                    }
                }
                finally
                {
                    if (undoGroup >= 0)
                        using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(undoGroup);
                    if (!removal || primitive) TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(changedId);
                    for (var i = 0; i < primitiveFields.Length; i++) primitiveFields[i].SetValue(null, oldPrimitive[i]);
                    active.SetValue(null, saved[0]);
                    settings.SetValue(null, saved[1]);
                    rename.SetValue(null, saved[2]);
                    sibling.SetValue(null, saved[3]);
                    revision.SetValue(null, saved[4]);
                    notice.SetValue(null, saved[5]);
                }
            }
        }

        [TestCase(true, "local")]
        [TestCase(false, "local")]
        [TestCase(true, "locked")]
        [TestCase(false, "competing")]
        public void LiveInspectorPreservesOnlyAnIndependentUnsentRename(bool remoteActive, string edit)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var active = Field(typeof(TeamForgeConnectionService), "<HierarchyActiveStateAvailable>k__BackingField");
                var settings = Field(typeof(TeamForgeConnectionService), "<HierarchyObjectSettingsAvailable>k__BackingField");
                var rename = Field(typeof(TeamForgeConnectionService), "<HierarchyRenameRecoveryAvailable>k__BackingField");
                var revision = Field(typeof(TeamForgeHierarchySyncService), "_appliedHierarchyRevision");
                var oldActive = active.GetValue(null);
                var oldSettings = settings.GetValue(null);
                var oldRename = rename.GetValue(null);
                var oldRevision = revision.GetValue(null);
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    active.SetValue(null, true);
                    settings.SetValue(null, true);
                    rename.SetValue(null, false);
                    revision.SetValue(null, 0L);
                    var target = scenario.FirstRoot;
                    var before = target.transform.localPosition;
                    var moved = before + new Vector3(11, 13, 17);
                    Undo.RecordObject(scenario.SecondRoot.transform, "Earlier unrelated move");
                    scenario.SecondRoot.transform.localPosition = Vector3.right;
                    Undo.FlushUndoRecordObjects();
                    Undo.IncrementCurrentGroup();
                    Undo.RecordObject(target.transform, "Personal move before rename");
                    target.transform.localPosition = moved;
                    Undo.FlushUndoRecordObjects();

                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var row), Is.True);
                    row.Transform = TeamForgeTransformState.Capture(target.transform);
                    row.ActiveState = TeamForgeHierarchyState.ActiveStateOf(target);
                    row.CaptureObjectSettings(target);
                    scenario.Registry.Upsert(row);
                    var locks = TeamForgeTransformSyncService.Locks;
                    if (edit == "locked")
                        Assert.That(locks.Upsert(new TeamForgeLockRecord
                        {
                            sceneId = row.SceneId, objectId = row.ObjectId,
                            ownerUserId = "scene-lifecycle-teammate", ownerConnectionId = "other-connection",
                            ownerDisplayName = "Peer", ownerColor = "#3366FF",
                            expiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
                        }, out var error), Is.True, error);

                    const string local = "첫 번째 오브젝트";
                    target.name = local; // Native rename before the next local scan.
                    if (remoteActive) row.ActiveState = TeamForgeHierarchyState.Inactive;
                    else row.Layer = 2;
                    if (edit == "competing") row.Name = "Authoritative replacement";
                    scenario.ReceiveTeammateChange(remoteActive ? "set_active_state" : "set_object_settings", row.ObjectId, row);
                    if (edit == "locked") Assert.That(locks.Remove(row.SceneId, row.ObjectId), Is.True);
                    Assert.That(scenario.Registry.TryGet(row.SceneId, row.ObjectId, out var shared), Is.True);
                    Assert.That(shared.Name, Is.EqualTo(row.Name), "An unsent name is not yet shared.");
                    scenario.Update();
                    if (edit != "local")
                    {
                        Assert.That(target.name, Is.EqualTo(row.Name));
                        Assert.That(scenario.SentOperations, Is.Empty);
                        return;
                    }
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.kind, Is.EqualTo("rename_object"));
                    Assert.That(sent.name, Is.EqualTo(local));
                    Assert.That(sent.objectId, Is.EqualTo(row.ObjectId));
                    Assert.That(sent.baseRevision, Is.EqualTo(row.HierarchyRevision));
                    void Check(Vector3 expected)
                    {
                        Assert.That(target.name, Is.EqualTo(local));
                        Assert.That(target.activeSelf, Is.EqualTo(!remoteActive));
                        Assert.That(target.layer, Is.EqualTo(remoteActive ? 0 : 2));
                        Assert.That(target.transform.localPosition, Is.EqualTo(expected));
                        Assert.That(scenario.SecondRoot.transform.localPosition, Is.EqualTo(Vector3.right));
                    }
                    Check(moved);
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.PerformUndo();
                    Check(before);
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.PerformRedo();
                    Check(moved);
                }
                finally
                {
                    active.SetValue(null, oldActive);
                    settings.SetValue(null, oldSettings);
                    rename.SetValue(null, oldRename);
                    revision.SetValue(null, oldRevision);
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                }
            }
        }

        [TestCase("active")]
        [TestCase("settings")]
        [TestCase("both")]
        [TestCase("authoritativeCorrection")]
        public void LiveRenameLeavesIndependentInspectorEditsForTheNextScan(string edit)
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var active = Field(typeof(TeamForgeConnectionService), "<HierarchyActiveStateAvailable>k__BackingField");
                var settings = Field(typeof(TeamForgeConnectionService), "<HierarchyObjectSettingsAvailable>k__BackingField");
                var rename = Field(typeof(TeamForgeConnectionService), "<HierarchyRenameRecoveryAvailable>k__BackingField");
                var revision = Field(typeof(TeamForgeHierarchySyncService), "_appliedHierarchyRevision");
                var oldActive = active.GetValue(null);
                var oldSettings = settings.GetValue(null);
                var oldRename = rename.GetValue(null);
                var oldRevision = revision.GetValue(null);
                try
                {
                    active.SetValue(null, true);
                    settings.SetValue(null, true);
                    rename.SetValue(null, false);
                    revision.SetValue(null, 0L);
                    var target = scenario.FirstRoot;
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var row), Is.True);
                    row.ActiveState = TeamForgeHierarchyState.ActiveStateOf(target);
                    row.CaptureObjectSettings(target);
                    scenario.Registry.Upsert(row);

                    if (edit != "settings") target.SetActive(false);
                    if (edit != "active")
                    {
                        target.tag = "EditorOnly";
                        target.layer = 2;
                        GameObjectUtility.SetStaticEditorFlags(target, StaticEditorFlags.BatchingStatic);
                    }
                    row.Name = "Teammate rename";
                    if (edit == "authoritativeCorrection") row.Layer = 4;
                    scenario.ReceiveTeammateChange("rename_object", scenario.FirstRootId, row);
                    scenario.Update();
                    Assert.That(target.name, Is.EqualTo(row.Name));
                    if (edit == "authoritativeCorrection")
                    {
                        Assert.That(target.activeSelf, Is.True);
                        Assert.That(row.ObjectSettingsDiffer(target), Is.False);
                        Assert.That(scenario.SentOperations, Is.Empty);
                        return;
                    }
                    Assert.That(target.activeSelf, Is.EqualTo(edit == "settings"));
                    if (edit != "active")
                    {
                        Assert.That(target.tag, Is.EqualTo("EditorOnly"));
                        Assert.That(target.layer, Is.EqualTo(2));
                        Assert.That(GameObjectUtility.GetStaticEditorFlags(target), Is.EqualTo(StaticEditorFlags.BatchingStatic));
                    }
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    var sent = scenario.SentOperations[0];
                    Assert.That(sent.objectId, Is.EqualTo(scenario.FirstRootId));
                    Assert.That(sent.baseRevision, Is.EqualTo(row.HierarchyRevision));
                    Assert.That(sent.kind, Is.EqualTo(edit == "settings" ? "set_object_settings" : "set_active_state"));
                    if (edit != "settings") Assert.That(sent.activeState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                    if (edit == "both")
                    {
                        // The first reply must not consume the second local group.
                        row.ActiveState = sent.activeState;
                        row.HierarchyRevision = sent.baseRevision + 1;
                        var receipt = new HierarchyAppliedMessage
                        {
                            type = "hierarchy_applied", operationId = sent.operationId, requestId = sent.requestId,
                            userId = sent.userId, kind = sent.kind, sceneId = sent.sceneId, objectId = sent.objectId,
                            baseRevision = sent.baseRevision, serverRevision = row.HierarchyRevision,
                            changedObjects = new[] { row.ToRecord() }, deletedObjectIds = Array.Empty<string>()
                        };
                        typeof(TeamForgeHierarchySyncService).GetMethod("HandleHierarchyApplied", BindingFlags.Static | BindingFlags.NonPublic)
                            .Invoke(null, new object[] { receipt });
                        scenario.Update();
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(2));
                        sent = scenario.SentOperations[1];
                        Assert.That(sent.kind, Is.EqualTo("set_object_settings"));
                        Assert.That(sent.baseRevision, Is.EqualTo(row.HierarchyRevision));
                    }
                    if (edit != "active")
                    {
                        Assert.That(sent.tag, Is.EqualTo("EditorOnly"));
                        Assert.That(sent.layer, Is.EqualTo(2));
                        Assert.That(sent.staticFlags, Is.EqualTo((int)StaticEditorFlags.BatchingStatic));
                    }
                }
                finally
                {
                    active.SetValue(null, oldActive);
                    settings.SetValue(null, oldSettings);
                    rename.SetValue(null, oldRename);
                    revision.SetValue(null, oldRevision);
                }
            }
        }

        [Test]
        public void RefusedSettingsChangeRestoresTheSharedTagLayerAndStaticFlags()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                scenario.TrackSecondRootObjectSettings();
                scenario.SecondRoot.tag = "EditorOnly";
                scenario.SecondRoot.layer = 4;
                GameObjectUtility.SetStaticEditorFlags(scenario.SecondRoot, StaticEditorFlags.OccluderStatic);

                var revert = typeof(TeamForgeHierarchySyncService).GetMethod(
                    "RevertUnsafeLocalChange", BindingFlags.Static | BindingFlags.NonPublic);
                Assert.That(revert, Is.Not.Null);
                revert.Invoke(null, new object[] { "Refused by test.", scenario.SecondSceneId, scenario.SecondRootId });

                Assert.That(scenario.SecondRoot.tag, Is.EqualTo(TeamForgeHierarchyState.DefaultTag));
                Assert.That(scenario.SecondRoot.layer, Is.Zero);
                Assert.That(GameObjectUtility.GetStaticEditorFlags(scenario.SecondRoot), Is.EqualTo((StaticEditorFlags)0));
                Assert.That((bool)Field(typeof(TeamForgeHierarchySyncService), "_recoveryBlocked").GetValue(null), Is.False);
            }
        }

        [TestCase("set_active_state")]
        [TestCase("set_object_settings")]
        [TestCase("rename_object")]
        public void RemoteGameObjectEditsKeepPersonalTransformUndoAndRedo(string kind)
            => CheckPersonalMoveUndo(kind, false, false);

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void PeerRenameBeforeMoveConfirmationKeepsOnlyPersonalTransformUndo(bool child, bool correction)
            => CheckPersonalMoveUndo("rename_object", true, child, correction);

        [TestCase("set_active_state", false, false)]
        [TestCase("set_object_settings", true, false)]
        [TestCase("rename_object", false, false)]
        [TestCase("set_active_state", true, true)]
        public void PeerRenamePreservesMoveUndoWhileAnotherObjectAwaitsItsReply(
            string pendingKind, bool child, bool correction)
            => CheckPersonalMoveUndo("rename_object", true, child, correction, pendingKind);

        [TestCase(false, null)]
        [TestCase(false, "set_object_settings")]
        [TestCase(true, null)]
        public void PeerRenameKeepsOnlyIndependentSavedUiLayoutUndo(bool correction, string pendingKind)
            => CheckPersonalMoveUndo("rename_object", true, true, correction, pendingKind, ui: true);

        private static void CheckPersonalMoveUndo(string kind, bool unconfirmed, bool child, bool correction = false,
            string pendingKind = null, bool ui = false)
        {
            using (var scenario = new SceneLifecycleScenario(ui))
            {
                var active = kind == "set_active_state";
                var rename = kind == "rename_object";
                var field = Field(typeof(TeamForgeConnectionService),
                    rename ? "<HierarchyRenameRecoveryAvailable>k__BackingField" :
                    active ? "<HierarchyActiveStateAvailable>k__BackingField" : "<HierarchyObjectSettingsAvailable>k__BackingField");
                var previous = field.GetValue(null);
                var applied = Field(typeof(TeamForgeHierarchySyncService), "_appliedHierarchyRevision");
                var previousRevision = applied.GetValue(null);
                var connection = typeof(TeamForgeConnectionService);
                var capabilities = new[]
                {
                    Field(connection, "<HierarchyActiveStateAvailable>k__BackingField"),
                    Field(connection, "<HierarchyObjectSettingsAvailable>k__BackingField"),
                    Field(connection, "<ComponentPropertySyncAvailable>k__BackingField"),
                    Field(connection, "<RectTransformLayoutAvailable>k__BackingField"),
                    Field(connection, "<TransformSyncAvailable>k__BackingField"),
                };
                var saved = Array.ConvertAll(capabilities, capability => capability.GetValue(null));
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    field.SetValue(null, !rename); // Ordinary live rename, without the durable recovery path.
                    if (ui)
                    {
                        capabilities[3].SetValue(null, true);
                        capabilities[4].SetValue(null, true);
                    }
                    var target = child ? scenario.FirstRoot.transform.GetChild(0).gameObject : scenario.FirstRoot;
                    var id = child ? scenario.FirstChildId : scenario.FirstRootId;
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, id, out var state), Is.True);
                    if (unconfirmed)
                    {
                        applied.SetValue(null, 0L);
                        capabilities[0].SetValue(null, true);
                        capabilities[1].SetValue(null, true);
                        capabilities[2].SetValue(null, false);
                        state.ActiveState = TeamForgeHierarchyState.ActiveStateOf(target);
                        state.CaptureObjectSettings(target);
                    }
                    HierarchyOperationMessage pending = null;
                    TeamForgeHierarchyState originalOther = null;
                    if (pendingKind != null)
                    {
                        scenario.Registry.Upsert(state);
                        var other = child ? scenario.SecondRoot : scenario.FirstRoot.transform.GetChild(0).gameObject;
                        var otherId = child ? scenario.SecondRootId : scenario.FirstChildId;
                        var otherScene = child ? scenario.SecondSceneId : scenario.FirstSceneId;
                        Assert.That(scenario.Registry.TryGet(otherScene, otherId, out originalOther), Is.True);
                        originalOther.ActiveState = TeamForgeHierarchyState.ActiveStateOf(other);
                        originalOther.CaptureObjectSettings(other);
                        scenario.Registry.Upsert(originalOther);
                        if (pendingKind == "set_active_state") other.SetActive(false);
                        else if (pendingKind == "rename_object") other.name = "Pending rename";
                        else other.layer = 2;
                        Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                        scenario.Update();
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                        pending = scenario.SentOperations[0];
                        Assert.That(pending.objectId, Is.EqualTo(otherId));
                        Assert.That(pending.kind, Is.EqualTo(pendingKind));
                    }
                    var before = target.transform.localPosition;
                    var moved = before + new Vector3(11, 13, 17);
                    Undo.RecordObject(scenario.SecondRoot.transform, "Earlier unrelated move");
                    scenario.SecondRoot.transform.localPosition = Vector3.right;
                    Undo.FlushUndoRecordObjects();
                    // On a correction, keep the other move in this group as
                    // a witness that Undo ran but our stale history did not.
                    if (!correction) Undo.IncrementCurrentGroup();
                    Undo.RecordObject(target.transform, "My move");
                    target.transform.localPosition = moved;
                    if (ui) ((RectTransform)target.transform).sizeDelta = new Vector2(86, 119.625f);
                    Undo.FlushUndoRecordObjects();

                    if (!unconfirmed) state.Transform = TeamForgeTransformState.Capture(target.transform);
                    if (active) state.ActiveState = TeamForgeHierarchyState.Active;
                    else if (!rename) state.CaptureObjectSettings(target);
                    scenario.Registry.Upsert(state);
                    if (active) state.ActiveState = TeamForgeHierarchyState.Inactive;
                    else if (rename) state.Name = "Teammate rename";
                    else state.Layer = 2;
                    if (correction) state.Transform.LocalPosition = before + Vector3.up;
                    scenario.ReceiveTeammateChange(kind, id, state);
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, id, out var received), Is.True);
                    Assert.That(received.Transform.LocalPosition, Is.EqualTo(state.Transform.LocalPosition));
                    if (pending == null) Assert.That(scenario.SentOperations, Is.Empty);
                    else
                    {
                        Assert.That(TeamForgeHierarchySyncService.IsOperationPendingFor(pending.sceneId, pending.objectId), Is.True);
                        RefuseStaleInspectorEdit(pending, originalOther, state.HierarchyRevision);
                        Assert.That(TeamForgeHierarchySyncService.IsOperationPendingFor(pending.sceneId, pending.objectId), Is.False);
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    }

                    void Check(Vector3 expected)
                    {
                        Assert.That(target.activeSelf, Is.EqualTo(!active));
                        Assert.That(target.layer, Is.EqualTo(active || rename ? 0 : 2));
                        Assert.That(target.name, Is.EqualTo(state.Name));
                        Assert.That(target.transform.localPosition, Is.EqualTo(expected));
                        if (ui) Assert.That(((RectTransform)target.transform).sizeDelta,
                            Is.EqualTo(expected == before ? new Vector2(8, 120) : new Vector2(86, 119.625f)));
                        Assert.That(scenario.SecondRoot.transform.localPosition, Is.EqualTo(Vector3.right));
                    }
                    Check(moved);
                    Undo.PerformUndo();
                    if (correction)
                    {
                        Assert.That(target.transform.localPosition, Is.EqualTo(moved));
                        if (ui) Assert.That(((RectTransform)target.transform).sizeDelta, Is.EqualTo(new Vector2(86, 119.625f)));
                        Assert.That(scenario.SecondRoot.transform.localPosition, Is.EqualTo(Vector3.zero));
                        Assert.That(target.name, Is.EqualTo(state.Name));
                        Undo.PerformRedo();
                        Check(moved);
                        return;
                    }
                    Check(before);
                    Undo.PerformRedo();
                    Check(moved);
                }
                finally
                {
                    for (var i = 0; i < capabilities.Length; i++) capabilities[i].SetValue(null, saved[i]);
                    field.SetValue(null, previous);
                    applied.SetValue(null, previousRevision);
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                }
            }
        }

        [Test]
        public void ATagThatCannotBeAddedIsRefusedBeforeAnyLocalChange()
        {
            using (new FrozenTags())
            using (var scenario = new SceneLifecycleScenario())
            {
                Field(typeof(TeamForgeConnectionService), "<HierarchyObjectSettingsAvailable>k__BackingField").SetValue(null, true);
                Assert.That(scenario.Registry.TryGet(scenario.SecondSceneId, scenario.SecondRootId, out var state), Is.True);
                state.Name = "Renamed by the remote Editor";
                state.Tag = "TeamForgeUndefinedTag" + Guid.NewGuid().ToString("N");
                state.Layer = 3;
                var ensure = typeof(TeamForgeHierarchySyncService).GetMethod(
                    "EnsureAndApplyObject", BindingFlags.Static | BindingFlags.NonPublic);
                Assert.That(ensure, Is.Not.Null);
                var arguments = new object[] { state, null, null, true };

                Assert.That((bool)ensure.Invoke(null, arguments), Is.False);
                Assert.That((string)arguments[2], Does.Contain(state.Tag));
                Assert.That(scenario.SecondRoot.name, Is.EqualTo("Second Scene Root"),
                    "an unapplicable tag must not leave a half-applied object");
                Assert.That(scenario.SecondRoot.layer, Is.Zero);
            }
        }

        private static FieldInfo Field(Type type, string name)
        {
            return type.GetField(name, BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic)
                   ?? throw new MissingFieldException(type.FullName, name);
        }

        private static void Invoke(Type type, string name)
        {
            var method = type.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)
                         ?? throw new MissingMethodException(type.FullName, name);
            method.Invoke(null, null);
        }

        private sealed class SceneLifecycleScenario : IDisposable
        {
            private const string Folder = "Assets/__TeamForgeHierarchySceneLifecycleTests";
            private readonly TeamForgeSharedEditorStateScope _shared = new TeamForgeSharedEditorStateScope();
            private readonly List<CollectionSnapshot> _collections = new List<CollectionSnapshot>();
            private readonly RecordingTransport _transport = new RecordingTransport();
            private readonly object _oldStatus;
            private readonly object _oldSeedReplyDelayed;
            private readonly object _oldUnsupportedCreationNotice;
            private readonly object _oldAppliedRevision;
            private readonly string _firstPath = $"{Folder}/{Guid.NewGuid():N}.unity";
            private readonly string _secondPath = $"{Folder}/{Guid.NewGuid():N}.unity";
            private readonly List<string> _seedPaths = new List<string>();
            private Scene _firstScene;
            private bool _disposed;

            internal SceneLifecycleScenario(bool ui = false, bool activeSceneOnly = false)
            {
                var hierarchy = typeof(TeamForgeHierarchySyncService);
                // What a Session of another test knew about the Project.
                TeamForgeNewAssets.Clear();
                ForgetHeldChanges();
                _oldStatus = Field(hierarchy, "_status").GetValue(null);
                _oldSeedReplyDelayed = Field(hierarchy, "_seedReplyDelayed").GetValue(null);
                Field(hierarchy, "_seedReplyDelayed").SetValue(null, false);
                _oldAppliedRevision = Field(hierarchy, "_appliedHierarchyRevision").GetValue(null);
                _oldUnsupportedCreationNotice = Field(hierarchy, "_componentOnlyCreationWarningIssued").GetValue(null);
                try
                {
                    Field(hierarchy, "_wasConnected").SetValue(null, false);
                    Field(hierarchy, "_componentOnlyCreationWarningIssued").SetValue(null, false);
                    NativeShares = (TeamForgeNativePrimitiveShareLedger)Field(hierarchy, "_nativePrimitiveShares").GetValue(null);
                    NativeShares.Clear();
                    Field(typeof(TeamForgeTransformSyncService), "_wasConnected").SetValue(null, false);
                    Field(typeof(TeamForgeConnectionService), "<State>k__BackingField")
                        .SetValue(null, TeamForgeConnectionState.Disconnected);
                    using (TeamForgeTransformSyncService.SuppressSelectionLock())
                        TeamForgeSharedEditorStateScope.SetSingleSelection(null);

                    Registry = (TeamForgeHierarchyRegistry)Field(hierarchy, "Authoritative").GetValue(null);
                    SaveAndClear(Field(typeof(TeamForgeHierarchyRegistry), "_objects").GetValue(Registry));
                    SaveAndClear(Field(typeof(TeamForgeHierarchyRegistry), "_tombstones").GetValue(Registry));
                    foreach (var name in new[] { "PendingByRequestId", "PendingSeeds", "RetriedSeedSceneIds", "RejectedSeedSceneIds", "LocalObjectByKey", "KeptValuesByKey", "ReportedMissingAssets", "UnsafePrefabKeys", "AuthoritativeSceneIds", "ReopenedSceneIds" })
                        SaveAndClear(Field(hierarchy, name).GetValue(null));

                    if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "__TeamForgeHierarchySceneLifecycleTests");
                    _firstScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    FirstRoot = ui ? new GameObject("Viewport", typeof(RectTransform)) : new GameObject("First Scene Root");
                    var child = ui ? new GameObject("Button", typeof(RectTransform)) : new GameObject("First Scene Child");
                    child.transform.SetParent(FirstRoot.transform, false);
                    if (ui)
                    {
                        ((RectTransform)FirstRoot.transform).sizeDelta = new Vector2(800, 600);
                        var rect = (RectTransform)child.transform;
                        rect.anchorMin = rect.anchorMax = Vector2.one;
                        rect.sizeDelta = new Vector2(8, 120);
                        rect.anchoredPosition = new Vector2(-100, -100);
                    }
                    Assert.That(EditorSceneManager.SaveScene(_firstScene, _firstPath), Is.True);
                    FirstSceneId = AssetDatabase.AssetPathToGUID(_firstPath);

                    if (!activeSceneOnly)
                    {
                        var secondScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                        SecondRoot = new GameObject("Second Scene Root");
                        SceneManager.MoveGameObjectToScene(SecondRoot, secondScene);
                        Assert.That(EditorSceneManager.SaveScene(secondScene, _secondPath), Is.True);
                        SecondSceneId = AssetDatabase.AssetPathToGUID(_secondPath);
                    }
                    FirstRootId = Register(FirstRoot, FirstSceneId, string.Empty);
                    FirstChildId = Register(child, FirstSceneId, FirstRootId);
                    if (!activeSceneOnly)
                        SecondRootId = Register(SecondRoot, SecondSceneId, string.Empty);

                    var connection = typeof(TeamForgeConnectionService);
                    Field(connection, "_transport").SetValue(null, _transport);
                    Field(connection, "<State>k__BackingField").SetValue(null, TeamForgeConnectionState.Connected);
                    Field(connection, "<ConnectionId>k__BackingField").SetValue(null, "scene-lifecycle-" + Guid.NewGuid().ToString("N"));
                    Field(connection, "<TransformSyncAvailable>k__BackingField").SetValue(null, false);
                    Field(connection, "<HierarchySyncAvailable>k__BackingField").SetValue(null, true);
                    Invoke(typeof(TeamForgeAuthorityView), "ObserveConnection");
                    Field(hierarchy, "_wasConnected").SetValue(null, true);
                    Field(hierarchy, "_receivedSnapshot").SetValue(null, true);
                    Field(hierarchy, "_pendingOperation").SetValue(null, null);
                    Field(hierarchy, "_recoveryBlocked").SetValue(null, false);
                    Field(hierarchy, "_scanScheduled").SetValue(null, false);
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            internal GameObject FirstRoot { get; }
            internal GameObject SecondRoot { get; }
            internal string FirstSceneId { get; }
            internal string SecondSceneId { get; }
            internal string FirstRootId { get; }
            internal string FirstChildId { get; }
            internal string SecondRootId { get; }
            internal TeamForgeHierarchyRegistry Registry { get; }
            internal TeamForgeNativePrimitiveShareLedger NativeShares { get; }
            internal List<HierarchyOperationMessage> SentOperations => _transport.Operations;

            internal List<HierarchySeedMessage> SentSeeds => _transport.Seeds;

            internal void AddCleanSeedScene()
            {
                var path = $"{Folder}/{Guid.NewGuid():N}.unity";
                _seedPaths.Add(path);
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                var root = new GameObject("Saved additive root");
                // The disposable EditMode runner can refuse SetActiveScene.
                // Use the same explicit move as the existing second-Scene fixture.
                if (root.scene != scene) SceneManager.MoveGameObjectToScene(root, scene);
                Assert.That(root.scene, Is.EqualTo(scene), "The native root belongs to the additive Scene.");
                Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True, "Save the additive Scene fixture.");
                Assert.That(scene.isDirty, Is.False);
            }

            internal void FinishSeed(int index, string result)
            {
                var seed = SentSeeds[index];
                var message = result == "accepted"
                    ? (object)new HierarchySeedAcceptedMessage { requestId = seed.requestId, sceneId = seed.sceneId }
                    : result == "conflict" || result == "stale"
                        ? (object)new HierarchyConflictMessage
                        {
                            requestId = seed.requestId,
                            reason = result == "stale" ? "hierarchy_seed_revision_conflict" : "hierarchy_seed_conflict",
                            serverRevision = result == "stale" ? seed.baseRevision + 1 : seed.baseRevision,
                        }
                        : new ProtocolErrorMessage { requestId = seed.requestId, code = "seed_rejected" };
                var method = result == "accepted" ? "HandleSeedAccepted" :
                    result == "conflict" || result == "stale" ? "HandleHierarchyConflict" : "OnProtocolErrorReceived";
                typeof(TeamForgeHierarchySyncService).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)
                    .Invoke(null, new[] { message });
            }

            private static void ForgetHeldChanges() => typeof(TeamForgeHierarchySyncService).GetNestedType("Held", BindingFlags.NonPublic)
                .GetMethod("Clear", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);

            private void SaveAndClear(object collection)
            {
                _collections.Add(new CollectionSnapshot(collection));
                collection.GetType().GetMethod("Clear").Invoke(collection, null);
            }

            private string Register(GameObject target, string sceneId, string parentId)
            {
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var objectId), Is.True);
                Registry.Upsert(new TeamForgeHierarchyState
                {
                    SceneId = sceneId, ObjectId = objectId, Name = target.name, ParentObjectId = parentId,
                    SiblingIndex = target.transform.GetSiblingIndex(), Transform = TeamForgeTransformState.Capture(target.transform),
                });
                ((HashSet<string>)Field(typeof(TeamForgeHierarchySyncService), "AuthoritativeSceneIds").GetValue(null)).Add(sceneId);
                ((Dictionary<string, GameObject>)Field(typeof(TeamForgeHierarchySyncService), "LocalObjectByKey").GetValue(null))
                    [sceneId + "\n" + objectId] = target;
                return objectId;
            }

            internal void SaveSecondGroup(params GameObject[] members)
            {
                Assert.That(EditorSceneManager.SaveScene(SecondRoot.scene, _secondPath), Is.True);
                foreach (var member in members)
                {
                    var parentId = string.Empty;
                    if (member.transform.parent != null)
                        Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(member.transform.parent.gameObject, out parentId), Is.True);
                    Register(member, SecondSceneId, parentId);
                }
            }

            internal GameObject AddSavedSharedCube(bool first, bool inSecond = false)
            {
                var root = inSecond ? SecondRoot : FirstRoot;
                var sceneId = inSecond ? SecondSceneId : FirstSceneId;
                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                if (cube.scene != root.scene) SceneManager.MoveGameObjectToScene(cube, root.scene);
                if (first) cube.transform.SetSiblingIndex(0);
                Assert.That(EditorSceneManager.SaveScene(root.scene, inSecond ? _secondPath : _firstPath), Is.True);
                Register(root, sceneId, string.Empty);
                var id = Register(cube, sceneId, string.Empty);
                Assert.That(Registry.TryGet(sceneId, id, out var state), Is.True);
                state.PrimitiveTemplate = TeamForgePrimitiveTemplateRuntime.Cube;
                Registry.Upsert(state);
                Assert.That(Registry.SceneSnapshot(sceneId)[first ? 0 : 1].ObjectId, Is.EqualTo(id));
                return cube;
            }

            internal void TrackSecondRootObjectSettings()
            {
                Field(typeof(TeamForgeConnectionService), "<HierarchyObjectSettingsAvailable>k__BackingField").SetValue(null, true);
                Assert.That(Registry.TryGet(SecondSceneId, SecondRootId, out var state), Is.True);
                state.CaptureObjectSettings(SecondRoot);
                Assert.That(state.TracksObjectSettings, Is.True);
                Registry.Upsert(state);
            }

            internal void ReceiveFirstSnapshot(string expectedRefusal = null, TeamForgeHierarchyTombstoneRecord[] tombstones = null)
            {
                var incoming = Registry.SceneSnapshot(FirstSceneId);
                incoming.AddRange(Registry.SceneSnapshot(SecondSceneId));
                tombstones ??= Array.Empty<TeamForgeHierarchyTombstoneRecord>();
                incoming.RemoveAll(row => Array.Exists(tombstones, tombstone =>
                    row.SceneId == tombstone.sceneId && row.ObjectId == tombstone.objectId));
                var message = new HierarchySnapshotMessage
                {
                    type = "hierarchy_snapshot", serverRevision = 3,
                    sceneIds = new[] { FirstSceneId, SecondSceneId },
                    objects = incoming.ConvertAll(state => state.ToRecord()).ToArray(),
                    tombstones = tombstones,
                };
                Registry.ReplaceAll(Array.Empty<TeamForgeHierarchyState>(), message.tombstones);
                var service = typeof(TeamForgeHierarchySyncService);
                var revision = Field(service, "_appliedHierarchyRevision");
                var oldRevision = revision.GetValue(null);
                var notice = Field(service, "_hierarchyOnlyCreationNoticeIssued");
                var oldNotice = notice.GetValue(null);
                try
                {
                    Field(service, "_receivedSnapshot").SetValue(null, false);
                    service.GetMethod("HandleHierarchySnapshot", BindingFlags.Static | BindingFlags.NonPublic)
                        .Invoke(null, new object[] { message });
                    if (expectedRefusal != null)
                    {
                        Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                        Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain(expectedRefusal));
                        return;
                    }
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Update();
                    Assert.That(SentOperations, Is.Empty, "Receiving a snapshot must not originate a reorder.");
                    Assert.That(SentSeeds, Is.Empty);
                }
                finally
                {
                    revision.SetValue(null, oldRevision);
                    notice.SetValue(null, oldNotice);
                }
            }

            internal void CheckShiftedSiblingPositionUndo(bool pendingInOtherScene)
            {
                var moving = FirstRoot.transform.GetChild(0);
                var sibling = new GameObject("Stationary sibling");
                if (sibling.scene != _firstScene) SceneManager.MoveGameObjectToScene(sibling, _firstScene);
                sibling.transform.SetParent(FirstRoot.transform, false);
                var destination = new GameObject("Destination");
                if (destination.scene != _firstScene) SceneManager.MoveGameObjectToScene(destination, _firstScene);
                Assert.That(EditorSceneManager.SaveScene(_firstScene, _firstPath), Is.True);
                var siblingId = Register(sibling, FirstSceneId, FirstRootId);
                var destinationId = Register(destination, FirstSceneId, string.Empty);
                Assert.That(Registry.TryGet(FirstSceneId, FirstChildId, out var movingState), Is.True);
                Assert.That(Registry.TryGet(FirstSceneId, siblingId, out var siblingState), Is.True);
                Assert.That(siblingState.SiblingIndex, Is.EqualTo(1));
                var before = sibling.transform.localPosition;
                var local = before + new Vector3(11, 13, 17);
                var capability = Field(typeof(TeamForgeConnectionService), "<HierarchySiblingRecoveryAvailable>k__BackingField");
                var previous = capability.GetValue(null);
                var reparent = Field(typeof(TeamForgeConnectionService), "<HierarchyReparentRecoveryAvailable>k__BackingField");
                var oldReparent = reparent.GetValue(null);
                var durable = Field(typeof(TeamForgeConnectionService), "<DurableSessionRecoveryAvailable>k__BackingField");
                var oldDurable = durable.GetValue(null);
                var applied = Field(typeof(TeamForgeHierarchySyncService), "_appliedHierarchyRevision");
                var oldRevision = applied.GetValue(null);
                var active = Field(typeof(TeamForgeConnectionService), "<HierarchyActiveStateAvailable>k__BackingField");
                var oldActive = active.GetValue(null);
                var settings = Field(typeof(TeamForgeConnectionService), "<HierarchyObjectSettingsAvailable>k__BackingField");
                var oldSettings = settings.GetValue(null);
                var component = Field(typeof(TeamForgeConnectionService), "<ComponentPropertySyncAvailable>k__BackingField");
                var oldComponent = component.GetValue(null);
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    capability.SetValue(null, false);
                    reparent.SetValue(null, false);
                    durable.SetValue(null, false);
                    if (pendingInOtherScene)
                    {
                        applied.SetValue(null, 0L);
                        active.SetValue(null, true);
                        settings.SetValue(null, true);
                        component.SetValue(null, false);
                        void Track(TeamForgeHierarchyState state, GameObject target)
                        {
                            state.ActiveState = TeamForgeHierarchyState.ActiveStateOf(target);
                            state.CaptureObjectSettings(target);
                            Registry.Upsert(state);
                        }
                        Track(movingState, moving.gameObject);
                        Track(siblingState, sibling);
                        Assert.That(Registry.TryGet(SecondSceneId, SecondRootId, out var second), Is.True);
                        Track(second, SecondRoot);
                        SecondRoot.layer = 2;
                        Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                        Update();
                        Assert.That(SentOperations, Has.Count.EqualTo(1));
                        Assert.That(SentOperations[0].sceneId, Is.EqualTo(SecondSceneId));
                        Assert.That(SentOperations[0].kind, Is.EqualTo("set_object_settings"));
                    }
                    Undo.RecordObject(SecondRoot.transform, "Earlier unrelated position");
                    SecondRoot.transform.localPosition = Vector3.right;
                    Undo.FlushUndoRecordObjects();
                    Undo.IncrementCurrentGroup();
                    Undo.RecordObject(sibling.transform, "Personal position of stationary sibling");
                    sibling.transform.localPosition = local;
                    Undo.FlushUndoRecordObjects();
                    var shifted = siblingState.Clone();
                    shifted.SiblingIndex = 0;
                    var moved = movingState.Clone();
                    moved.ParentObjectId = destinationId;
                    moved.SiblingIndex = 0;
                    // Complete Coordinator frame, with the source group sorted first.
                    var packet = new HierarchyAppliedMessage
                    {
                        kind = "reparent_object", sceneId = FirstSceneId, objectId = FirstChildId,
                        deletedObjectIds = Array.Empty<string>(),
                    };
                    if (pendingInOtherScene)
                    {
                        packet.operationId = Guid.NewGuid().ToString("N");
                        packet.baseRevision = TeamForgeAuthorityView.Current.SessionRevision;
                        packet.serverRevision = shifted.HierarchyRevision = moved.HierarchyRevision = packet.baseRevision + 1;
                    }
                    var wireOrder = new List<TeamForgeHierarchyState> { shifted, moved };
                    var plan = typeof(TeamForgeHierarchySyncService).GetMethod(
                        "GetRemotePlacementApplyOrder", BindingFlags.Static | BindingFlags.NonPublic);
                    Assert.That(plan, Is.Not.Null);
                    List<TeamForgeHierarchyState> Plan() =>
                        (List<TeamForgeHierarchyState>)plan.Invoke(null, new object[] { packet, wireOrder });

                    var localOnly = new GameObject("Unshared child");
                    if (localOnly.scene != _firstScene) SceneManager.MoveGameObjectToScene(localOnly, _firstScene);
                    localOnly.transform.SetParent(FirstRoot.transform, false);
                    try { Assert.That(Plan(), Is.SameAs(wireOrder), "Do not reorder a diverged source group."); }
                    finally { Object.DestroyImmediate(localOnly); }

                    shifted.Name = "Unrelated simultaneous rename";
                    Assert.That(Plan(), Is.SameAs(wireOrder), "Do not reorder a receipt with other changes.");
                    shifted.Name = sibling.name;
                    packet.replayed = true;
                    Assert.That(Plan(), Is.SameAs(wireOrder), "A replay must retain its application order.");
                    packet.replayed = false;
                    durable.SetValue(null, true);
                    Assert.That(Plan(), Is.SameAs(wireOrder), "Durable sessions retain their application order even without optional recovery.");
                    durable.SetValue(null, false);
                    Assert.That(Plan()[0], Is.SameAs(moved), "The ordinary exact reparent can apply the move first.");
                    ReceiveTeammateChange("reparent_object", FirstChildId, shifted, additionalChanged: new[] { moved });
                    void Check(Vector3 position)
                    {
                        Assert.That(sibling.transform.localPosition, Is.EqualTo(position));
                        Assert.That(sibling.transform.parent, Is.EqualTo(FirstRoot.transform));
                        Assert.That(sibling.transform.GetSiblingIndex(), Is.Zero);
                        Assert.That(moving.parent, Is.EqualTo(destination.transform));
                        Assert.That(moving.GetSiblingIndex(), Is.Zero);
                        Assert.That(SecondRoot.transform.localPosition, Is.EqualTo(Vector3.right));
                    }

                    Check(local);
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(SentOperations, Has.Count.EqualTo(pendingInOtherScene ? 1 : 0));
                    if (pendingInOtherScene)
                    {
                        Assert.That(TeamForgeHierarchySyncService.IsOperationPendingFor(SecondSceneId, SecondRootId), Is.True);
                        Assert.That(SecondRoot.layer, Is.EqualTo(2));
                    }
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.PerformUndo();
                    Check(before);
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.PerformRedo();
                    Check(local);
                }
                finally
                {
                    capability.SetValue(null, previous);
                    reparent.SetValue(null, oldReparent);
                    durable.SetValue(null, oldDurable);
                    applied.SetValue(null, oldRevision);
                    active.SetValue(null, oldActive);
                    settings.SetValue(null, oldSettings);
                    component.SetValue(null, oldComponent);
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                }
            }

            internal void CheckLiveReparentAtUnchangedIndex(bool asRoot)
            {
                var other = new GameObject("Destination");
                if (other.scene != _firstScene) SceneManager.MoveGameObjectToScene(other, _firstScene);
                var moving = FirstRoot.transform.GetChild(0);
                var first = asRoot ? FirstRoot : new GameObject("Destination first");
                var second = asRoot ? other : new GameObject("Destination second");
                if (!asRoot)
                {
                    foreach (var child in new[] { first, second })
                    {
                        if (child.scene != _firstScene) SceneManager.MoveGameObjectToScene(child, _firstScene);
                        child.transform.SetParent(other.transform, false);
                    }
                }
                Assert.That(EditorSceneManager.SaveScene(_firstScene, _firstPath), Is.True);
                var otherId = Register(other, FirstSceneId, string.Empty);
                var destinationId = asRoot ? string.Empty : otherId;
                var firstId = Register(first, FirstSceneId, destinationId);
                var secondId = Register(second, FirstSceneId, destinationId);

                var changed = new List<TeamForgeHierarchyState>();
                foreach (var id in new[] { FirstChildId, firstId, secondId })
                {
                    Assert.That(Registry.TryGet(FirstSceneId, id, out var original), Is.True);
                    var row = original.Clone();
                    row.ParentObjectId = destinationId;
                    row.SiblingIndex = changed.Count;
                    changed.Add(row);
                }

                Assert.That(moving.GetSiblingIndex(), Is.Zero, "The index equals the requested index before moving.");
                Assert.That(first.transform.GetSiblingIndex(), Is.Zero);
                Assert.That(second.transform.GetSiblingIndex(), Is.EqualTo(1));
                ReceiveTeammateChange("reparent_object", FirstChildId, changed[0], additionalChanged: changed.GetRange(1, 2).ToArray());

                Assert.That(moving.parent, Is.EqualTo(asRoot ? null : other.transform));
                Assert.That(moving.gameObject.scene, Is.EqualTo(_firstScene));
                Assert.That(moving.GetSiblingIndex(), Is.Zero, TeamForgeHierarchySyncService.Status);
                Assert.That(first.transform.GetSiblingIndex(), Is.EqualTo(1));
                Assert.That(second.transform.GetSiblingIndex(), Is.EqualTo(2));
                Update();
                Assert.That(SentOperations, Is.Empty, "The confirmed order must not be sent back as a local edit.");
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
            }

            internal void CheckExchangedChildren(bool extraLocalSibling, bool initial = false)
            {
                var other = new GameObject("Other parent");
                SceneManager.MoveGameObjectToScene(other, _firstScene);
                var child = new GameObject("Other child");
                SceneManager.MoveGameObjectToScene(child, _firstScene);
                child.transform.SetParent(other.transform, false);
                Assert.That(EditorSceneManager.SaveScene(_firstScene, _firstPath), Is.True);
                var otherId = Register(other, FirstSceneId, string.Empty);
                var childId = Register(child, FirstSceneId, otherId);

                // Reconcile walks sorted parents backwards. Give the first group it visits
                // a stationary second child, independently of the assigned GlobalObjectIds.
                var firstHigher = string.CompareOrdinal(FirstRootId, otherId) > 0;
                var higher = firstHigher ? FirstRoot : other;
                var higherId = firstHigher ? FirstRootId : otherId;
                var tail = new GameObject("Stationary sibling");
                SceneManager.MoveGameObjectToScene(tail, _firstScene);
                tail.transform.SetParent(higher.transform, false);
                Assert.That(EditorSceneManager.SaveScene(_firstScene, _firstPath), Is.True);
                var tailId = Register(tail, FirstSceneId, higherId);

                if (extraLocalSibling)
                {
                    var local = new GameObject("Local only");
                    SceneManager.MoveGameObjectToScene(local, _firstScene);
                    local.transform.SetParent(higher.transform, false);
                    local.SetActive(false);
                    Assert.That(EditorSceneManager.SaveScene(_firstScene, _firstPath), Is.True);
                }

                if (!initial) CloseFirstScene();
                // Both parents exchange index-zero children. The higher parent keeps its tail.
                Assert.That(Registry.TryGet(FirstSceneId, FirstChildId, out var first), Is.True);
                Assert.That(Registry.TryGet(FirstSceneId, childId, out var second), Is.True);
                first.ParentObjectId = otherId;
                second.ParentObjectId = FirstRootId;
                Registry.Upsert(first);
                Registry.Upsert(second);
                if (initial)
                {
                    ReceiveFirstSnapshot();
                    Assert.That(SecondRoot.scene.isDirty, Is.False, "The untouched additive Scene stays clean.");
                }
                else
                {
                    OpenFirstScene();
                    Update();
                }
                if (extraLocalSibling)
                {
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                    Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("local-only"));
                    Assert.That(_firstScene.isDirty, Is.False, "No mutation before refusing the exchange.");
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(FirstRootId, out var p), Is.True);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(otherId, out var q), Is.True);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(FirstChildId, out var a), Is.True);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(childId, out var b), Is.True);
                    Assert.That(p.transform.GetChild(0), Is.EqualTo(a.transform));
                    Assert.That(q.transform.GetChild(0), Is.EqualTo(b.transform));
                    var high = firstHigher ? p : q;
                    Assert.That(high.transform.GetChild(1).name, Is.EqualTo("Stationary sibling"));
                    Assert.That(high.transform.GetChild(2).name, Is.EqualTo("Local only"));
                    Assert.That(high.transform.GetChild(2).gameObject.activeSelf, Is.False);
                    Assert.That(SentOperations, Is.Empty);
                    return;
                }
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True);
                Assert.That(TeamForgeHierarchySyncService.ReopenedScenesAwaitingReconcile, Is.Zero);
                foreach (var id in new[] { FirstChildId, childId, tailId })
                {
                    Assert.That(Registry.TryGet(FirstSceneId, id, out var expected), Is.True);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(id, out var actual), Is.True);
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(expected.ParentObjectId, out var parent), Is.True);
                    Assert.That(actual.transform.parent, Is.EqualTo(parent.transform));
                    Assert.That(actual.transform.GetSiblingIndex(), Is.EqualTo(expected.SiblingIndex));
                }
                Assert.That(SentOperations, Is.Empty, "The disk order must not be republished.");
            }

            internal void CloseFirstScene()
            {
                Assert.That(EditorSceneManager.CloseScene(_firstScene, true), Is.True);
                Assert.That(_firstScene.isLoaded, Is.False);
                Assert.That((bool)Field(typeof(TeamForgeHierarchySyncService), "_scanScheduled").GetValue(null), Is.True,
                    "The actual Scene-close callback must schedule the scan under test.");
            }

            internal GameObject ReopenFirstRoot()
            {
                CloseFirstScene();
                _firstScene = EditorSceneManager.OpenScene(_firstPath, OpenSceneMode.Additive);
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(FirstRootId, out var root), Is.True);
                return root;
            }

            internal GameObject OpenFirstScene()
            {
                Assert.That(_firstScene.isLoaded, Is.False);
                _firstScene = EditorSceneManager.OpenScene(_firstPath, OpenSceneMode.Additive);
                Assert.That(_firstScene.isDirty, Is.False);
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(FirstRootId, out var root), Is.True);
                return root;
            }

            // A teammate's change to the first Scene, as the Coordinator confirms it.
            internal void ReceiveTeammateChange(string kind, string objectId, TeamForgeHierarchyState changed, params string[] deleted) =>
                ReceiveTeammateChange(kind, objectId, changed, Array.Empty<TeamForgeHierarchyState>(), deleted);

            internal void ReceiveTeammateChange(string kind, string objectId, TeamForgeHierarchyState changed,
                TeamForgeHierarchyState[] additionalChanged, params string[] deleted)
            {
                var revision = TeamForgeAuthorityView.Current.SessionRevision + 1;
                var rows = new List<TeamForgeHierarchyObjectRecord>();
                if (changed != null)
                {
                    changed.HierarchyRevision = revision;
                    rows.Add(changed.ToRecord());
                }
                foreach (var row in additionalChanged)
                {
                    row.HierarchyRevision = revision;
                    rows.Add(row.ToRecord());
                }
                var message = new HierarchyAppliedMessage
                {
                    type = "hierarchy_applied",
                    operationId = Guid.NewGuid().ToString("N"),
                    userId = "scene-lifecycle-teammate",
                    kind = kind,
                    sceneId = FirstSceneId,
                    objectId = objectId,
                    baseRevision = revision - 1,
                    serverRevision = revision,
                    changedObjects = rows.ToArray(),
                    deletedObjectIds = deleted,
                };
                var method = typeof(TeamForgeHierarchySyncService).GetMethod(
                    "HandleHierarchyApplied", BindingFlags.Static | BindingFlags.NonPublic)
                    ?? throw new MissingMethodException(nameof(TeamForgeHierarchySyncService), "HandleHierarchyApplied");
                method.Invoke(null, new object[] { message });
            }

            internal TeamForgeHierarchyState SharedFirstRootRenamed(string name)
            {
                Assert.That(Registry.TryGet(FirstSceneId, FirstRootId, out var state), Is.True);
                var renamed = state.Clone();
                renamed.Name = name;
                return renamed;
            }

            internal void Update() => Invoke(typeof(TeamForgeHierarchySyncService), "Update");

            internal void SetStatus(string status) =>
                Field(typeof(TeamForgeHierarchySyncService), "_status").SetValue(null, status);

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                Field(typeof(TeamForgeHierarchySyncService), "_wasConnected").SetValue(null, false);
                try
                {
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    AssetDatabase.DeleteAsset(_firstPath);
                    AssetDatabase.DeleteAsset(_secondPath);
                    foreach (var path in _seedPaths) AssetDatabase.DeleteAsset(path);
                    if (AssetDatabase.IsValidFolder(Folder) && AssetDatabase.FindAssets(string.Empty, new[] { Folder }).Length == 0)
                        AssetDatabase.DeleteAsset(Folder);
                }
                finally
                {
                    foreach (var snapshot in _collections) snapshot.Restore();
                    ForgetHeldChanges();
                    NativeShares.Clear();
                    _shared.Dispose();
                    Field(typeof(TeamForgeHierarchySyncService), "_status").SetValue(null, _oldStatus);
                    Field(typeof(TeamForgeHierarchySyncService), "_appliedHierarchyRevision").SetValue(null, _oldAppliedRevision);
                    Field(typeof(TeamForgeHierarchySyncService), "_seedReplyDelayed").SetValue(null, _oldSeedReplyDelayed);
                    Field(typeof(TeamForgeHierarchySyncService), "_componentOnlyCreationWarningIssued").SetValue(null, _oldUnsupportedCreationNotice);
                }
            }
        }

        private sealed class RecordingTransport : IRealtimeTransport
        {
            internal List<HierarchyOperationMessage> Operations { get; } = new List<HierarchyOperationMessage>();
            internal List<HierarchySeedMessage> Seeds { get; } = new List<HierarchySeedMessage>();
            public event Action Connected { add { } remove { } }
            public event Action<string> TextReceived { add { } remove { } }
            public event Action<string> Closed { add { } remove { } }
            public event Action<Exception> Faulted { add { } remove { } }
            public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public Task DisconnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public void Dispose() { }

            public Task SendTextAsync(string text, CancellationToken cancellationToken)
            {
                if (TeamForgeProtocol.TryReadEnvelope(text, out var envelope, out _))
                {
                    if (envelope.type == "hierarchy_operation") Operations.Add(TeamForgeProtocol.Deserialize<HierarchyOperationMessage>(text));
                    if (envelope.type == "hierarchy_seed") Seeds.Add(TeamForgeProtocol.Deserialize<HierarchySeedMessage>(text));
                }
                return Task.CompletedTask;
            }
        }

        // SharedEditorStateScope restores scalar connection/authority/selection
        // state; these snapshots also restore the Hierarchy collections we isolate.
        private sealed class CollectionSnapshot
        {
            private readonly object _collection;
            private readonly List<DictionaryEntry> _entries;
            private readonly List<object> _items;

            internal CollectionSnapshot(object collection)
            {
                _collection = collection;
                if (collection is IDictionary dictionary)
                {
                    _entries = new List<DictionaryEntry>();
                    foreach (DictionaryEntry entry in dictionary) _entries.Add(entry);
                }
                else
                {
                    _items = new List<object>();
                    foreach (var item in (IEnumerable)collection) _items.Add(item);
                }
            }

            internal void Restore()
            {
                _collection.GetType().GetMethod("Clear").Invoke(_collection, null);
                if (_collection is IDictionary dictionary)
                {
                    foreach (var entry in _entries) dictionary[entry.Key] = entry.Value;
                }
                else
                {
                    var add = _collection.GetType().GetMethod("Add");
                    foreach (var item in _items) add.Invoke(_collection, new[] { item });
                }
            }
        }
    }
}
