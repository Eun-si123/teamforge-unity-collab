using System;
using System.Collections;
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
    // Changes that wait because a teammate has something selected, and objects
    // that are suddenly in another Scene (#1143).
    public sealed partial class TeamForgeHierarchySceneLifecycleTests
    {
        [TestCase("itself")]
        [TestCase("parent")]
        [TestCase("child")]
        [Category("Trial")] public void DeletingWhatATeammateHasSelectedWaitsUntilItIsFree(string selected)
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var crateId = TeammateCreates(scenario, "Crate", scenario.FirstRootId, 1);
                var handleId = TeammateCreates(scenario, "Handle", crateId, 0);
                var selectedId = selected == "itself" ? crateId : selected == "parent" ? scenario.FirstRootId : handleId;
                TeammateSelects(scenario.FirstSceneId, selectedId);
                Object.DestroyImmediate(Named(scenario, "Crate"));
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Is.Empty);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(TeamForgeHierarchySyncService.Status, Does.StartWith("Minji has '").And.Contain("'Crate' stays deleted in your Scene"));
                // The TeamForge window says it in the user's language.
                Assert.That(TeamForgeHierarchySyncService.StatusForUser(false), Is.EqualTo(TeamForgeHierarchySyncService.Status));
                Assert.That(TeamForgeHierarchySyncService.StatusForUser(true), Does.Contain("Minji 님이 '").And.Contain("'Crate'은(는) 내 Scene에서는 지워진"));

                // Everything else goes on.
                scenario.FirstRoot.transform.GetChild(0).name = "Renamed";
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.SentOperations[0].kind, Is.EqualTo("rename_object"));
                Accept(scenario, scenario.SentOperations[0]);

                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, crateId, out var renamed), Is.True);
                renamed.Name = "Heavy crate";
                scenario.ReceiveTeammateChange("rename_object", crateId, renamed);
                scenario.Update();
                Assert.That(scenario.FirstRoot.transform.childCount, Is.EqualTo(1), "not built again");
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));

                TeammateLetsGo(scenario.FirstSceneId, selectedId);
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.SentOperations[1].kind, Is.EqualTo("delete_object"));
                Assert.That(scenario.SentOperations[1].objectId, Is.EqualTo(crateId));
                Accept(scenario, scenario.SentOperations[1]);
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2));
                Assert.That(scenario.Registry.Count, Is.EqualTo(2));
            }
        }

        [Test]
        public void ATeammateWhoDeletesTheSameObjectEndsTheWait()
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var crateId = TeammateCreates(scenario, "Crate", scenario.FirstRootId, 1);
                TeammateSelects(scenario.FirstSceneId, crateId);
                Object.DestroyImmediate(Named(scenario, "Crate"));
                ScanLocalChanges(scenario);
                scenario.ReceiveTeammateChange("delete_object", crateId, null, crateId);
                TeammateLetsGo(scenario.FirstSceneId, crateId);
                scenario.Update();
                scenario.Update();
                Assert.That(scenario.SentOperations, Is.Empty);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
            }
        }

        [TestCase("delete_object", "locked_by_other_user")]
        [TestCase("delete_object", "parent_locked_by_other_user")]
        [TestCase("delete_object", "subtree_locked_by_other_user")]
        [TestCase("create_object", "parent_locked_by_other_user")]
        public void AChangeTheCoordinatorRefusesForASelectionIsSentAgainLater(string kind, string reason)
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                TeammateCreates(scenario, "Crate", scenario.FirstRootId, 1);
                GameObject mine = null;
                if (kind == "delete_object") Object.DestroyImmediate(Named(scenario, "Crate"));
                else
                {
                    mine = new GameObject("Mine");
                    mine.transform.SetParent(scenario.FirstRoot.transform, false);
                }
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                var refused = scenario.SentOperations[0];
                Assert.That(refused.kind, Is.EqualTo(kind));
                Refuse(refused, reason);
                scenario.Update();
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "not at once");
                Assert.That(mine != null, Is.EqualTo(kind == "create_object"));
                scenario.FirstRoot.transform.GetChild(0).name = "Renamed";
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), "Everything else goes on.");
                Accept(scenario, scenario.SentOperations[1]);

                // As a second later.
                ((IDictionary)HeldField("Refused")).Clear();
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(3), TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.SentOperations[2].kind, Is.EqualTo(kind));
                Assert.That(scenario.SentOperations[2].objectId, Is.EqualTo(refused.objectId));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ANewObjectUnderASelectedParentWaitsUntilItIsFree(bool undone)
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                TeammateSelects(scenario.FirstSceneId, scenario.FirstRootId);
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    var mine = new GameObject("Mine");
                    mine.transform.SetParent(scenario.FirstRoot.transform, false);
                    new GameObject("In it").transform.SetParent(mine.transform, false);
                    Undo.RegisterCreatedObjectUndo(mine, "Create");
                    ScanLocalChanges(scenario);
                    Assert.That(scenario.SentOperations, Is.Empty);
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(TeamForgeHierarchySyncService.Status, Does.StartWith("Minji has 'First Scene Root' selected.").And.Contain("'Mine' stays where you put it"));
                    // Its siblings are still moved by hand: only the order differs.
                    var child = scenario.FirstRoot.transform.GetChild(0).gameObject;
                    mine.transform.SetSiblingIndex(0);
                    Assert.That(TeamForgeHierarchySyncService.IsReconciliationPendingFor(scenario.FirstSceneId, scenario.FirstChildId, child), Is.False);
                    mine.transform.SetSiblingIndex(1);

                    var other = new GameObject("Other");
                    ScanLocalChanges(scenario);
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), TeamForgeHierarchySyncService.Status);
                    Assert.That(scenario.SentOperations[0].name, Is.EqualTo(other.name));
                    Accept(scenario, scenario.SentOperations[0]);
                    scenario.Update();
                    if (undone)
                    {
                        using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                        ScanLocalChanges(scenario);
                    }
                    Assert.That(mine == null, Is.EqualTo(undone));
                    TeammateLetsGo(scenario.FirstSceneId, scenario.FirstRootId);
                    scenario.Update();
                    if (undone)
                    {
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                        return;
                    }
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), TeamForgeHierarchySyncService.Status);
                    Assert.That(scenario.SentOperations[1].name, Is.EqualTo("Mine"));
                    Assert.That(scenario.SentOperations[1].parentObjectId, Is.EqualTo(scenario.FirstRootId));
                    Assert.That(scenario.SentOperations[1].siblingIndex, Is.EqualTo(1));
                    Accept(scenario, scenario.SentOperations[1]);
                    scenario.Update();
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(3));
                    Assert.That(scenario.SentOperations[2].name, Is.EqualTo("In it"));
                }
                finally
                {
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                }
            }
        }

        // Create Empty Parent on an object whose parent a teammate has selected.
        [Test]
        public void AnObjectWrappedUnderASelectedParentKeepsItsSharedPlaceUntilThen()
        {
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                TeammateSelects(scenario.FirstSceneId, scenario.FirstRootId);
                var child = scenario.FirstRoot.transform.GetChild(0);
                var wrapper = new GameObject("Wrapper");
                wrapper.transform.SetParent(scenario.FirstRoot.transform, false);
                child.SetParent(wrapper.transform, false);
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Is.Empty);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(child.parent, Is.EqualTo(wrapper.transform));

                TeammateLetsGo(scenario.FirstSceneId, scenario.FirstRootId);
                AcceptAll(scenario);
                Assert.That(Kinds(scenario), Is.EqualTo("create_object reparent_object"));
                Assert.That(child.parent, Is.EqualTo(wrapper.transform));
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstChildId, out var shared), Is.True);
                Assert.That(shared.ParentObjectId, Is.EqualTo(scenario.SentOperations[0].objectId));
            }
        }

        // What the teammate did meanwhile, to the object and in it, is there then.
        [Test]
        public void UndoingAWaitingDeletionCancelsItAndBringsWhatTeammatesDid()
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var crateId = TeammateCreates(scenario, "Crate", scenario.FirstRootId, 1);
                TeammateSelects(scenario.FirstSceneId, crateId);
                Undo.IncrementCurrentGroup();
                Undo.DestroyObjectImmediate(Named(scenario, "Crate"));
                ScanLocalChanges(scenario);
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, crateId, out var renamed), Is.True);
                renamed.Name = "Heavy crate";
                scenario.ReceiveTeammateChange("rename_object", crateId, renamed);
                var nailId = TeammateCreates(scenario, "Nail", crateId, 0);
                scenario.Update();
                Assert.That(scenario.FirstRoot.transform.childCount, Is.EqualTo(1));
                Assert.That(scenario.Registry.Contains(scenario.FirstSceneId, nailId), Is.True);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);

                Undo.PerformUndo();
                ScanLocalChanges(scenario);
                var crate = Named(scenario, "Heavy crate");
                Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(crate, out var id), Is.True);
                Assert.That(id, Is.EqualTo(crateId));
                Assert.That(crate.transform.childCount, Is.EqualTo(1));
                Assert.That(crate.transform.GetChild(0).name, Is.EqualTo("Nail"));
                TeammateLetsGo(scenario.FirstSceneId, crateId);
                scenario.Update();
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Is.Empty, "Nothing is deleted, and no name is put back.");
            }
        }

        // The Coordinator still counts the waiting object among its siblings.
        [Test]
        public void SiblingsKeepTheSharedOrderWhileADeletionBetweenThemWaits()
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var root = scenario.FirstRoot.transform;
                var crateId = TeammateCreates(scenario, "Crate", scenario.FirstRootId, 1);
                TeammateCreates(scenario, "Box", scenario.FirstRootId, 2);
                TeammateSelects(scenario.FirstSceneId, crateId);
                Object.DestroyImmediate(Named(scenario, "Crate"));
                ScanLocalChanges(scenario);
                TeammateCreates(scenario, "Nail", scenario.FirstRootId, 2);
                Assert.That(ChildNames(root), Is.EqualTo("First Scene Child, Nail, Box"));

                new GameObject("Mine").transform.SetParent(root, false);
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.SentOperations[0].siblingIndex, Is.EqualTo(4));
                Accept(scenario, scenario.SentOperations[0]);
                Named(scenario, "Box").transform.SetSiblingIndex(0);
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.SentOperations[1].kind, Is.EqualTo("reorder_sibling"));
                Assert.That(scenario.SentOperations[1].siblingIndex, Is.Zero);

                AcceptAll(scenario);
                TeammateLetsGo(scenario.FirstSceneId, crateId);
                AcceptAll(scenario);
                Assert.That(Kinds(scenario), Is.EqualTo("create_object reorder_sibling delete_object"));
                Assert.That(ChildNames(root), Is.EqualTo("Box, First Scene Child, Nail, Mine"));
                AssertSharedOrder(scenario, scenario.FirstRootId, root);
            }
        }

        // Undo of Create Empty Parent, or dragging the children out by hand.
        [TestCase(false)]
        [TestCase(true)]
        public void ChildrenMoveOutBeforeTheirOldParentIsDeleted(bool childSelected)
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                TeammateCreates(scenario, "Second", scenario.FirstRootId, 1);
                TeammateCreates(scenario, "After", string.Empty, 1);
                var scene = scenario.FirstRoot.scene;
                var first = scenario.FirstRoot.transform.GetChild(0);
                var second = scenario.FirstRoot.transform.GetChild(1);
                if (childSelected) TeammateSelects(scenario.FirstSceneId, scenario.FirstChildId);
                first.SetParent(null, false);
                first.SetSiblingIndex(0);
                second.SetParent(null, false);
                second.SetSiblingIndex(1);
                Object.DestroyImmediate(scenario.FirstRoot);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                AcceptAll(scenario);
                if (childSelected)
                {
                    Assert.That(Kinds(scenario), Is.EqualTo("reparent_object"), "Only the one that is free.");
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstChildId, out var renamed), Is.True);
                    renamed.Name = "Theirs";
                    scenario.ReceiveTeammateChange("rename_object", scenario.FirstChildId, renamed);
                    Assert.That(first.name, Is.EqualTo("Theirs"));
                    Assert.That(first.parent == null && first.GetSiblingIndex() == 0, Is.True);
                    TeammateLetsGo(scenario.FirstSceneId, scenario.FirstChildId);
                    AcceptAll(scenario);
                }
                Assert.That(Kinds(scenario), Is.EqualTo("reparent_object reparent_object delete_object"));
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(string.Join(", ", Array.ConvertAll(scene.GetRootGameObjects(), item => item.name)),
                    Is.EqualTo((childSelected ? "Theirs" : "First Scene Child") + ", Second, After"));
                Assert.That(scenario.Registry.Count, Is.EqualTo(3));
            }
        }

        // The teammate deletes the very object they had selected.
        [Test]
        public void ANewObjectSurvivesTheDeletionOfTheParentItWaitedFor()
        {
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                TeammateSelects(scenario.FirstSceneId, scenario.FirstRootId);
                var mine = new GameObject("Mine");
                mine.transform.SetParent(scenario.FirstRoot.transform, false);
                Undo.ClearAll();
                Undo.RegisterCreatedObjectUndo(mine, "Create");
                ScanLocalChanges(scenario);
                scenario.ReceiveTeammateChange("delete_object", scenario.FirstRootId, null, scenario.FirstRootId, scenario.FirstChildId);
                TeammateLetsGo(scenario.FirstSceneId, scenario.FirstRootId);
                // Undoing its creation now would take it from a parent that is gone, and break the Scene in Unity.
                Undo.PerformUndo();
                Assert.That(scenario.FirstRoot == null && mine != null, Is.True, TeamForgeHierarchySyncService.Status);
                AcceptAll(scenario);
                Assert.That(Kinds(scenario), Is.EqualTo("create_object"));
                Assert.That(scenario.SentOperations[0].parentObjectId, Is.Empty);
            }
        }

        // The Session sends all of it when a teammate shares another Scene.
        [Test]
        public void ALaterSnapshotDoesNotBringBackWhatWaitsToBeDeleted()
        {
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                TeammateSelects(scenario.FirstSceneId, scenario.FirstChildId);
                Object.DestroyImmediate(scenario.FirstRoot.transform.GetChild(0).gameObject);
                ScanLocalChanges(scenario);
                ReceiveSnapshot(scenario, 5, scenario.Registry.SceneSnapshot(scenario.FirstSceneId));
                scenario.Update();
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.FirstRoot.transform.childCount, Is.Zero);
                Assert.That(scenario.SentOperations, Is.Empty);
                TeammateLetsGo(scenario.FirstSceneId, scenario.FirstChildId);
                AcceptAll(scenario);
                Assert.That(Kinds(scenario), Is.EqualTo("delete_object"));
            }
        }

        // As TextMesh Pro does for a second font.
        [Test]
        public void ObjectsThatUnityNeverSavesAreNobodysBusiness()
        {
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var root = scenario.FirstRoot.transform;
                var part = new GameObject("Part") { hideFlags = HideFlags.DontSave };
                part.transform.SetParent(root, false);
                part.transform.SetAsFirstSibling();
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Is.Empty);
                var mine = new GameObject("Mine");
                mine.transform.SetParent(root, false);
                ScanLocalChanges(scenario);
                AcceptAll(scenario);
                Assert.That(Kinds(scenario), Is.EqualTo("create_object"));
                Assert.That(scenario.SentOperations[0].siblingIndex, Is.EqualTo(1));
                TeammateCreates(scenario, "Theirs", scenario.FirstRootId, 0);
                Assert.That(ChildNames(root), Is.EqualTo("Part, Theirs, First Scene Child, Mine"));
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "Nothing moved.");
                mine.transform.SetSiblingIndex(1);
                ScanLocalChanges(scenario);
                AcceptAll(scenario);
                Assert.That(scenario.SentOperations[1].kind, Is.EqualTo("reorder_sibling"));
                Assert.That(scenario.SentOperations[1].siblingIndex, Is.Zero);
                scenario.ReceiveTeammateChange("delete_object", scenario.FirstChildId, null, scenario.FirstChildId);
                Assert.That(ChildNames(root), Is.EqualTo("Part, Mine, Theirs"));
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
            }
        }

        [Test]
        public void ALaterSnapshotDoesNotUndoWhatWasJustDone()
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var rows = scenario.Registry.SceneSnapshot(scenario.FirstSceneId);
                scenario.FirstRoot.name = "Mine";
                scenario.FirstRoot.transform.localPosition = new Vector3(1f, 2f, 3f);
                var child = rows.Find(row => row.ObjectId == scenario.FirstChildId);
                child.Name = "Theirs";
                child.HierarchyRevision = 5;
                ReceiveSnapshot(scenario, 5, rows);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.FirstRoot.name, Is.EqualTo("Mine"));
                Assert.That(scenario.FirstRoot.transform.localPosition, Is.EqualTo(new Vector3(1f, 2f, 3f)));
                Assert.That(ChildNames(scenario.FirstRoot.transform), Is.EqualTo("Theirs"));
                AcceptAll(scenario);
                Assert.That(Kinds(scenario), Is.EqualTo("rename_object"));
                Assert.That(scenario.SentOperations[0].name, Is.EqualTo("Mine"));
            }
        }

        [Test]
        public void ALaterSnapshotStillBringsASceneThatWasOpenedAgainUpToDate()
        {
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var rows = scenario.Registry.SceneSnapshot(scenario.FirstSceneId);
                var shared = scenario.FirstRoot.name;
                scenario.FirstRoot.name = "As its file has it";
                var reopened = (HashSet<string>)Field(typeof(TeamForgeHierarchySyncService), "ReopenedSceneIds").GetValue(null);
                reopened.Add(scenario.FirstSceneId);
                ReceiveSnapshot(scenario, 5, rows);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.FirstRoot.name, Is.EqualTo(shared));
                Assert.That(reopened, Is.Empty);
                AcceptAll(scenario);
                Assert.That(scenario.SentOperations, Is.Empty);
            }
        }

        [Test]
        public void WhatWaitsIsStillSharedAfterAShortDrop()
        {
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var hierarchy = typeof(TeamForgeHierarchySyncService);
                var state = Field(typeof(TeamForgeConnectionService), "<State>k__BackingField");
                var session = hierarchy.GetNestedType("LastShared", BindingFlags.NonPublic).GetField("Session", BindingFlags.Static | BindingFlags.NonPublic);
                var before = session.GetValue(null);
                try
                {
                    session.SetValue(null, InvokeHierarchy("SessionOfSettings"));
                    void SelectBoth()
                    {
                        TeammateSelects(scenario.FirstSceneId, scenario.FirstRootId);
                        TeammateSelects(scenario.FirstSceneId, scenario.FirstChildId);
                    }
                    SelectBoth();
                    Object.DestroyImmediate(scenario.FirstRoot.transform.GetChild(0).gameObject);
                    var mine = new GameObject("Mine");
                    mine.transform.SetParent(scenario.FirstRoot.transform, false);
                    ScanLocalChanges(scenario);
                    Assert.That(scenario.SentOperations, Is.Empty);
                    var rows = scenario.Registry.SceneSnapshot(scenario.FirstSceneId);

                    state.SetValue(null, TeamForgeConnectionState.Disconnected);
                    Invoke(typeof(TeamForgeAuthorityView), "ObserveConnection");
                    Invoke(hierarchy, "OnConnectionChanged");
                    state.SetValue(null, TeamForgeConnectionState.Connected);
                    Field(typeof(TeamForgeConnectionService), "<ConnectionId>k__BackingField").SetValue(null, "scene-lifecycle-" + Guid.NewGuid().ToString("N"));
                    Invoke(typeof(TeamForgeAuthorityView), "ObserveConnection");
                    Invoke(hierarchy, "OnConnectionChanged");
                    ReceiveSnapshot(scenario, 5, rows);
                    SelectBoth();
                    scenario.Update();
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(scenario.SentOperations, Is.Empty);
                    Assert.That(ChildNames(scenario.FirstRoot.transform), Is.EqualTo("Mine"));

                    TeammateLetsGo(scenario.FirstSceneId, scenario.FirstRootId);
                    TeammateLetsGo(scenario.FirstSceneId, scenario.FirstChildId);
                    AcceptAll(scenario);
                    Assert.That(Kinds(scenario), Is.EqualTo("delete_object create_object"));
                    AssertSharedOrder(scenario, scenario.FirstRootId, scenario.FirstRoot.transform);
                }
                finally { session.SetValue(null, before); }
            }
        }

        [Test]
        public void AnObjectDraggedToAnotherSharedSceneIsSharedThereAndThenDeletedInItsOldOne()
        {
            using (var scenario = new SceneLifecycleScenario())
            {
                var root = scenario.FirstRoot;
                SceneManager.MoveGameObjectToScene(root, scenario.SecondRoot.scene);
                Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
                AcceptAll(scenario);
                Assert.That(Kinds(scenario), Is.EqualTo("create_object create_object delete_object"));
                Assert.That(scenario.SentOperations[0].name, Is.EqualTo(root.name));
                Assert.That(scenario.SentOperations[0].sceneId, Is.EqualTo(scenario.SecondSceneId));
                Assert.That(scenario.SentOperations[1].parentObjectId, Is.EqualTo(scenario.SentOperations[0].objectId));
                Assert.That(scenario.SentOperations[2].sceneId, Is.EqualTo(scenario.FirstSceneId));
                Assert.That(scenario.SentOperations[2].objectId, Is.EqualTo(scenario.FirstRootId));
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(root != null && root.transform.childCount == 1, Is.True);
                Assert.That(scenario.Registry.SceneSnapshot(scenario.FirstSceneId), Is.Empty);
                Assert.That(scenario.Registry.SceneSnapshot(scenario.SecondSceneId), Has.Count.EqualTo(3));
            }
        }

        [Test]
        public void AnObjectThatComesBackFromAnUnsharedSceneIsStillTheSameOne()
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario())
            {
                var crateId = TeammateCreates(scenario, "Crate", string.Empty, 1);
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(crateId, out var crate), Is.True);
                var home = crate.scene;
                SceneManager.MoveGameObjectToScene(crate, EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive));
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Is.Empty);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("'Crate' is now in a Scene that is not shared."));
                SceneManager.MoveGameObjectToScene(crate, home);
                ScanLocalChanges(scenario);
                scenario.Update();
                Assert.That(scenario.SentOperations, Is.Empty);
                Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(crate, out var id), Is.True);
                Assert.That(id, Is.EqualTo(crateId));
            }
        }

        [Test]
        public void ASceneSavedAsAnotherFileIsNotSharedAndTheOldOneStaysAsItWas()
        {
            string copy = null;
            try
            {
                using (var scenario = new SceneLifecycleScenario())
                {
                    var scene = scenario.FirstRoot.scene;
                    var path = scene.path;
                    copy = path.Replace(".unity", "-copy.unity");
                    Assert.That(EditorSceneManager.SaveScene(scene, copy), Is.True);
                    Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("is a new Scene that your teammates do not have"));
                    scenario.FirstRoot.name = "Only in the copy";
                    new GameObject("Also only there").transform.SetParent(scenario.FirstRoot.transform, false);
                    EditorSceneManager.MarkSceneDirty(scene);
                    scenario.SecondRoot.name = "Shared";
                    ScanLocalChanges(scenario);
                    AcceptAll(scenario);
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(Kinds(scenario), Is.EqualTo("rename_object"));
                    Assert.That(scenario.SentOperations[0].objectId, Is.EqualTo(scenario.SecondRootId));
                    Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var shared), Is.True);
                    Assert.That(shared.Name, Is.EqualTo("First Scene Root"));

                    EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                    AcceptAll(scenario);
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(TeamForgeHierarchySyncService.ReopenedScenesAwaitingReconcile, Is.Zero);
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                    Assert.That(scenario.FirstRoot.name, Is.EqualTo("Only in the copy"));
                }
            }
            finally
            {
                if (copy != null) AssetDatabase.DeleteAsset(copy);
            }
        }

        private static object HeldField(string name) => typeof(TeamForgeHierarchySyncService).GetNestedType("Held", BindingFlags.NonPublic)
            .GetField(name, BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);

        private static GameObject Named(SceneLifecycleScenario scenario, string name) => scenario.FirstRoot.transform.Find(name).gameObject;

        private static string ChildNames(Transform parent)
        {
            var names = new List<string>();
            foreach (Transform child in parent) names.Add(child.name);
            return string.Join(", ", names);
        }

        private static string Kinds(SceneLifecycleScenario scenario) => string.Join(" ", scenario.SentOperations.ConvertAll(sent => sent.kind));

        private static void AssertSharedOrder(SceneLifecycleScenario scenario, string parentId, Transform parent)
        {
            var shared = scenario.Registry.SceneSnapshot(scenario.FirstSceneId).FindAll(row => row.ParentObjectId == parentId);
            Assert.That(string.Join(", ", shared.ConvertAll(row => row.SiblingIndex + " " + row.Name)),
                Is.EqualTo(string.Join(", ", shared.ConvertAll(row => row.SiblingIndex + " " + parent.GetChild(row.SiblingIndex).name))));
            Assert.That(parent.childCount, Is.EqualTo(shared.Count));
        }

        private static void TeammateSelects(string sceneId, string objectId) =>
            Assert.That(TeamForgeTransformSyncService.Locks.Upsert(new TeamForgeLockRecord
            {
                sceneId = sceneId, objectId = objectId, ownerUserId = "scene-lifecycle-teammate", ownerConnectionId = "other-connection",
                ownerDisplayName = "Minji", ownerColor = "#3366FF", expiresAtUnixMs = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(),
            }, out var error), Is.True, error);

        private static void TeammateLetsGo(string sceneId, string objectId) =>
            Assert.That(TeamForgeTransformSyncService.Locks.Remove(sceneId, objectId), Is.True);

        private static string TeammateCreates(SceneLifecycleScenario scenario, string name, string parentId, int siblingIndex)
        {
            var id = "tf:" + Guid.NewGuid().ToString("N");
            var shifted = scenario.Registry.SceneSnapshot(scenario.FirstSceneId).FindAll(row => row.ParentObjectId == parentId && row.SiblingIndex >= siblingIndex);
            foreach (var row in shifted) row.SiblingIndex++;
            scenario.ReceiveTeammateChange("create_object", id, new TeamForgeHierarchyState
            {
                SceneId = scenario.FirstSceneId, ObjectId = id, Name = name, ParentObjectId = parentId, SiblingIndex = siblingIndex,
                Transform = new TeamForgeTransformState(), ActiveState = TeamForgeHierarchyState.Active, Tag = "Untagged",
                CreatedRevision = TeamForgeAuthorityView.Current.SessionRevision + 1,
            }, shifted.ToArray());
            return id;
        }

        private static void Refuse(HierarchyOperationMessage sent, string reason) => InvokeHierarchy("HandleHierarchyConflict", new HierarchyConflictMessage
        {
            type = "hierarchy_conflict", requestId = sent.requestId, operationId = sent.operationId, sceneId = sent.sceneId, objectId = sent.objectId,
            serverRevision = TeamForgeAuthorityView.Current.SessionRevision, reason = reason,
        });

        // Connecting again clears the rows known here, so they are taken before.
        private static void ReceiveSnapshot(SceneLifecycleScenario scenario, long revision, List<TeamForgeHierarchyState> rows) => InvokeHierarchy("HandleHierarchySnapshot", new HierarchySnapshotMessage
        {
            type = "hierarchy_snapshot", serverRevision = revision, sceneIds = new[] { scenario.FirstSceneId },
            objects = rows.ConvertAll(row => row.ToRecord()).ToArray(),
            tombstones = Array.Empty<TeamForgeHierarchyTombstoneRecord>(),
        });

        // Until this Editor has nothing more to send.
        private static void AcceptAll(SceneLifecycleScenario scenario)
        {
            for (var steps = 0; steps < 20; steps++)
            {
                if (TeamForgeHierarchySyncService.HasPendingOperation) Accept(scenario, scenario.SentOperations[scenario.SentOperations.Count - 1]);
                scenario.Update();
                if (!TeamForgeHierarchySyncService.HasPendingOperation) return;
            }
            Assert.Fail("It never stops sending: " + Kinds(scenario));
        }

        // Answers an operation as the Coordinator does.
        private static void Accept(SceneLifecycleScenario scenario, HierarchyOperationMessage sent)
        {
            var revision = TeamForgeAuthorityView.Current.SessionRevision + 1;
            var rows = scenario.Registry.SceneSnapshot(sent.sceneId);
            var target = rows.Find(row => row.ObjectId == sent.objectId);
            var deleted = new List<string>();
            void Place(string parentId, bool insert)
            {
                var siblings = rows.FindAll(row => row.ParentObjectId == parentId && row != target);
                if (insert)
                {
                    target.ParentObjectId = parentId;
                    siblings.Insert(Math.Min(sent.siblingIndex, siblings.Count), target);
                }
                for (var index = 0; index < siblings.Count; index++) siblings[index].SiblingIndex = index;
            }
            switch (sent.kind)
            {
                case "create_object":
                    target = new TeamForgeHierarchyState
                    {
                        SceneId = sent.sceneId, ObjectId = sent.objectId, Name = sent.name, ActiveState = sent.activeState ?? string.Empty,
                        Tag = sent.tag ?? string.Empty, Layer = sent.layer, StaticFlags = sent.staticFlags, CreatedRevision = revision,
                        PrimitiveTemplate = sent.primitiveTemplate ?? string.Empty,
                    };
                    rows.Add(target);
                    Place(sent.parentObjectId, true);
                    break;
                case "reparent_object":
                    Place(target.ParentObjectId, false);
                    Place(sent.parentObjectId, true);
                    break;
                case "reorder_sibling":
                    Place(target.ParentObjectId, true);
                    break;
                case "rename_object":
                    target.Name = sent.name;
                    break;
                case "delete_object":
                    deleted.Add(sent.objectId);
                    for (var index = 0; index < deleted.Count; index++)
                        foreach (var row in rows)
                            if (row.ParentObjectId == deleted[index]) deleted.Add(row.ObjectId);
                    Place(target.ParentObjectId, false);
                    rows.RemoveAll(row => deleted.Contains(row.ObjectId));
                    break;
                default:
                    Assert.Fail(sent.kind);
                    break;
            }
            // Primitives in these tests are sent where Unity makes them.
            var primitive = !string.IsNullOrEmpty(sent.primitiveTemplate);
            if (primitive) target.Transform = new TeamForgeTransformState();
            else if ((sent.kind == "create_object" || sent.kind == "reparent_object") && TeamForgeObjectIdentity.TryResolveGameObject(sent.objectId, out var live))
                target.Transform = TeamForgeTransformState.Capture(live.transform);
            var changed = rows.FindAll(row => !scenario.Registry.TryGet(row.SceneId, row.ObjectId, out var known) || known.Name != row.Name ||
                known.ParentObjectId != row.ParentObjectId || known.SiblingIndex != row.SiblingIndex);
            foreach (var row in changed) row.HierarchyRevision = revision;
            InvokeHierarchy("HandleHierarchyApplied", new HierarchyAppliedMessage
            {
                type = "hierarchy_applied", requestId = sent.requestId, operationId = sent.operationId, userId = sent.userId, kind = sent.kind,
                sceneId = sent.sceneId, objectId = sent.objectId, baseRevision = revision - 1, serverRevision = revision,
                changedObjects = changed.ConvertAll(row => row.ToRecord()).ToArray(), deletedObjectIds = deleted.ToArray(), componentTopologyChanged = primitive,
            });
        }
    }
}
