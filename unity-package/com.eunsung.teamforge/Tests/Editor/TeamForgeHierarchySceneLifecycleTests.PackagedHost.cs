using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge.Tests
{
    // The packaged Host offers to keep drafts of names, moves and orders. What
    // is edited during a Session is shared the same way as without that (#1143).
    public sealed partial class TeamForgeHierarchySceneLifecycleTests
    {
        [Test]
        public void SiblingsMovedTogetherAreAllShared()
        {
            using (new PackagedHostSession())
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                AddCrates(scenario);
                Named(scenario, "C").transform.SetSiblingIndex(1);
                Named(scenario, "D").transform.SetSiblingIndex(2);
                ScanLocalChanges(scenario);
                AcceptAll(scenario);

                Assert.That(ChildNames(scenario.FirstRoot.transform), Is.EqualTo("First Scene Child, C, D, A, B"));
                Assert.That(Kinds(scenario), Is.EqualTo("reorder_sibling reorder_sibling"));
                AssertSharedOrder(scenario, scenario.FirstRootId, scenario.FirstRoot.transform);
                AssertNothingToReview(scenario);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AnObjectMovedDownTheListIsSentOnce(bool selected)
        {
            using (new PackagedHostSession())
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                AddCrates(scenario);
                var crate = Named(scenario, "A");
                Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(crate, out var crateId), Is.True);
                if (selected) TeammateSelects(scenario.FirstSceneId, crateId);
                crate.transform.SetAsLastSibling();
                ScanLocalChanges(scenario);
                AcceptAll(scenario);
                Assert.That(ChildNames(scenario.FirstRoot.transform), Is.EqualTo(selected ? "First Scene Child, A, B, C, D" : "First Scene Child, B, C, D, A"));
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(selected ? 0 : 1), Kinds(scenario));
                if (!selected) Assert.That(scenario.SentOperations[0].objectId, Is.EqualTo(crateId));
                AssertSharedOrder(scenario, scenario.FirstRootId, scenario.FirstRoot.transform);
                AssertNothingToReview(scenario);
            }
        }

        [Test]
        public void AnOrderChangedAgainBeforeTheAnswerIsSharedToo()
        {
            using (new PackagedHostSession())
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                AddCrates(scenario);
                Named(scenario, "D").transform.SetSiblingIndex(1);
                ScanLocalChanges(scenario);
                Assert.That(Kinds(scenario), Is.EqualTo("reorder_sibling"));
                Named(scenario, "A").transform.SetAsLastSibling();
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "not before the answer");
                AcceptAll(scenario);

                Assert.That(ChildNames(scenario.FirstRoot.transform), Is.EqualTo("First Scene Child, D, B, C, A"));
                AssertSharedOrder(scenario, scenario.FirstRootId, scenario.FirstRoot.transform);
                AssertNothingToReview(scenario);
            }
        }

        [Test]
        public void ATeammatesOrderIsAppliedAroundAnObjectThatIsOnlyHere()
        {
            using (new PackagedHostSession())
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                AddCrates(scenario);
                AddFirstOnlyHere(scenario.FirstRoot.transform);
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Is.Empty);

                var rows = scenario.Registry.SceneSnapshot(scenario.FirstSceneId).FindAll(row => row.ParentObjectId == scenario.FirstRootId);
                TeamForgeHierarchyState MovedTo(string name, int index)
                {
                    var row = rows.Find(item => item.Name == name);
                    row.SiblingIndex = index;
                    return row;
                }
                var moved = MovedTo("D", 1);
                scenario.ReceiveTeammateChange("reorder_sibling", moved.ObjectId, moved, new[] { MovedTo("A", 2), MovedTo("B", 3), MovedTo("C", 4) });
                Assert.That(ChildNames(scenario.FirstRoot.transform), Is.EqualTo("Only here, First Scene Child, D, A, B, C"));
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Is.Empty, "The teammate's order stays.");
                AssertNothingToReview(scenario);
            }
        }

        [Test]
        public void TeammatesEditsLeaveTheOrderAroundAnObjectThatIsOnlyHere()
        {
            using (new PackagedHostSession())
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                AddCrates(scenario);
                var parent = scenario.FirstRoot.transform;
                AddFirstOnlyHere(parent);
                ScanLocalChanges(scenario);
                List<TeamForgeHierarchyState> Shared() =>
                    scenario.Registry.SceneSnapshot(scenario.FirstSceneId).FindAll(item => item.ParentObjectId == scenario.FirstRootId);
                foreach (var item in Shared())
                    Assert.That(TeamForgeHierarchySyncService.IsReconciliationPendingFor(scenario.FirstSceneId, item.ObjectId, Named(scenario, item.Name)), Is.False,
                        item.Name + " can be moved as always.");

                var renamed = Shared().Find(item => item.Name == "B");
                renamed.Name = "Renamed";
                scenario.ReceiveTeammateChange("rename_object", renamed.ObjectId, renamed);
                Assert.That(ChildNames(parent), Is.EqualTo("Only here, First Scene Child, A, Renamed, C, D"));
                var firstId = TeammateCreates(scenario, "E", scenario.FirstRootId, 1);
                TeammateCreates(scenario, "F", scenario.FirstRootId, 6);
                Assert.That(ChildNames(parent), Is.EqualTo("Only here, First Scene Child, E, A, Renamed, C, D, F"));
                var behind = Shared().FindAll(item => item.SiblingIndex > 1);
                foreach (var item in behind) item.SiblingIndex--;
                scenario.ReceiveTeammateChange("delete_object", firstId, null, behind.ToArray(), firstId);
                Assert.That(ChildNames(parent), Is.EqualTo("Only here, First Scene Child, A, Renamed, C, D, F"));
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Is.Empty, "Nobody moved anything here.");
                AssertNothingToReview(scenario);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AMoveBehindAnObjectThatIsOnlyHereIsOneEdit(bool selected)
        {
            using (new PackagedHostSession())
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                AddCrates(scenario);
                var parent = scenario.FirstRoot.transform;
                AddFirstOnlyHere(parent);
                var crate = Named(scenario, "D");
                Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(crate, out var crateId), Is.True);
                if (selected) TeammateSelects(scenario.FirstSceneId, crateId);
                crate.transform.SetSiblingIndex(4);
                ScanLocalChanges(scenario);
                AcceptAll(scenario);
                scenario.Update();
                var refused = TeamForgeHierarchySyncService.ConflictCount;
                scenario.Update();
                Assert.That(TeamForgeHierarchySyncService.ConflictCount, Is.EqualTo(refused), "It is put back once, not over and over.");
                Assert.That(ChildNames(parent), Is.EqualTo("Only here, First Scene Child, A, B, " + (selected ? "C, D" : "D, C")));
                Assert.That(Kinds(scenario), Is.EqualTo(selected ? "" : "reorder_sibling"));
                if (!selected) Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, crateId, out var shared) ? shared.SiblingIndex : -1, Is.EqualTo(3));
                AssertNothingToReview(scenario);
            }
        }

        // The Coordinator alone looks at the parent the object was in.
        [TestCase("itself")]
        [TestCase("new parent")]
        [TestCase("old parent")]
        public void AMoveBlockedByASelectionGoesBackAndNothingElseWaits(string selected)
        {
            using (new PackagedHostSession())
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var crateId = TeammateCreates(scenario, "Crate", scenario.FirstRootId, 1);
                var shelfId = TeammateCreates(scenario, "Shelf", scenario.FirstRootId, 2);
                var bookId = TeammateCreates(scenario, "Book", crateId, 0);
                var crate = Named(scenario, "Crate").transform;
                var shelf = Named(scenario, "Shelf").transform;
                var book = crate.GetChild(0);
                var selectedId = selected == "itself" ? bookId : selected == "new parent" ? shelfId : crateId;
                TeammateSelects(scenario.FirstSceneId, selectedId);
                book.SetParent(shelf, false);
                ScanLocalChanges(scenario);
                if (selected == "old parent")
                {
                    Assert.That(Kinds(scenario), Is.EqualTo("reparent_object"));
                    Refuse(scenario.SentOperations[0], "parent_locked_by_other_user");
                }
                else Assert.That(scenario.SentOperations, Is.Empty);
                Assert.That(book.parent, Is.EqualTo(crate));
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);

                scenario.FirstRoot.transform.GetChild(0).name = "Renamed";
                ScanLocalChanges(scenario);
                AcceptAll(scenario);
                Assert.That(Kinds(scenario), Does.EndWith("rename_object"));
                TeammateLetsGo(scenario.FirstSceneId, selectedId);
                book.SetParent(shelf, false);
                ScanLocalChanges(scenario);
                AcceptAll(scenario);
                Assert.That(Kinds(scenario), Does.EndWith("rename_object reparent_object"));
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, bookId, out var shared), Is.True);
                Assert.That(shared.ParentObjectId, Is.EqualTo(shelfId));
                AssertNothingToReview(scenario);
            }
        }

        [Test]
        public void SavedObjectsAreSharedInAGroupThatIsNotSavedYet()
        {
            using (new PackagedHostSession())
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var child = scenario.FirstRoot.transform.GetChild(0);
                var group = new GameObject("Group").transform;
                group.SetParent(scenario.FirstRoot.transform, false);
                child.SetParent(group, false);
                ScanLocalChanges(scenario);
                AcceptAll(scenario);
                Assert.That(Kinds(scenario), Is.EqualTo("create_object reparent_object"));
                Assert.That(child.parent, Is.EqualTo(group));
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstChildId, out var shared), Is.True);
                Assert.That(shared.ParentObjectId, Is.EqualTo(scenario.SentOperations[0].objectId));

                child.name = "Renamed";
                child.SetParent(scenario.FirstRoot.transform, false);
                ScanLocalChanges(scenario);
                AcceptAll(scenario);
                Assert.That(Kinds(scenario), Is.EqualTo("create_object reparent_object reparent_object rename_object"));
                AssertSharedOrder(scenario, scenario.FirstRootId, scenario.FirstRoot.transform);
                AssertNothingToReview(scenario);
            }
        }

        // Copies, quick Ctrl+D and a pasted mix of a Cube and other objects.
        [TestCase(false)]
        [TestCase(true)]
        public void WhatIsMadeBesideANewPrimitiveIsSharedToo(bool beforeTheAnswer)
        {
            using var scenario = new SceneLifecycleScenario(activeSceneOnly: true);
            using var project = new InspectorRenameReviewScope(false);
            project.PrepareNativeInsert(scenario.FirstRoot.scene, scenario.FirstSceneId, false);
            using var packaged = new PackagedHostSession();
            var parent = scenario.FirstRoot.transform;
            var made = new List<GameObject>();
            GameObject Add(GameObject item, string name, int index)
            {
                item.name = name;
                item.transform.SetParent(parent, false);
                item.transform.SetSiblingIndex(index);
                made.Add(item);
                return item;
            }
            try
            {
                var cube = Add(GameObject.CreatePrimitive(PrimitiveType.Cube), "Cube", 0);
                if (beforeTheAnswer)
                {
                    ScanLocalChanges(scenario);
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), TeamForgeHierarchySyncService.Status);
                }
                Add(Object.Instantiate(cube), "Copy", 1);
                Add(new GameObject(), "Empty", 0);
                Add(GameObject.CreatePrimitive(PrimitiveType.Sphere), "Sphere", 4);
                if (beforeTheAnswer)
                {
                    cube.name = "Renamed";
                    cube.transform.localPosition = Vector3.up;
                }
                ScanLocalChanges(scenario);
                for (var steps = 0; steps < 10 && TeamForgeHierarchySyncService.HasPendingOperation; steps++)
                {
                    var sent = scenario.SentOperations[scenario.SentOperations.Count - 1];
                    Accept(scenario, sent);
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    if (!string.IsNullOrEmpty(sent.primitiveTemplate)) AdoptCollider(scenario, sent, made);
                    scenario.Update();
                }
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False, Kinds(scenario));
                Assert.That(ChildNames(parent), Is.EqualTo("Empty, " + cube.name + ", Copy, First Scene Child, Sphere"));
                // Another edit goes on while the next primitive is created.
                Assert.That(Kinds(scenario), Is.EqualTo("create_object create_object create_object " + (beforeTheAnswer ? "rename_object " : "") + "create_object"));
                AssertSharedOrder(scenario, scenario.FirstRootId, parent);
                if (beforeTheAnswer) Assert.That(cube.transform.localPosition, Is.EqualTo(Vector3.up));
                AssertNothingToReview(scenario);
            }
            finally
            {
                foreach (var item in made)
                    if (item != null && TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(item, out var id)) TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(id);
            }
        }

        // Duplicate many and change them all, while one is still being created.
        [Test]
        public void ANewPrimitiveChangedBeforeTheAnswerIsStillShared()
        {
            using var scenario = new SceneLifecycleScenario(activeSceneOnly: true);
            using var project = new InspectorRenameReviewScope(false);
            project.PrepareNativeInsert(scenario.FirstRoot.scene, scenario.FirstSceneId, false);
            using var packaged = new PackagedHostSession();
            var mesh = new Mesh { name = "Crate" };
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.transform.SetParent(scenario.FirstRoot.transform, false);
            ScanLocalChanges(scenario);
            Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), TeamForgeHierarchySyncService.Status);
            var sent = scenario.SentOperations[0];
            try
            {
                cube.GetComponent<MeshFilter>().sharedMesh = mesh;
                cube.GetComponent<MeshRenderer>().enabled = false;
                cube.GetComponent<MeshRenderer>().sharedMaterial = null;
                cube.AddComponent<Rigidbody>();
                Accept(scenario, sent);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                AdoptCollider(scenario, sent, new List<GameObject> { cube });
                scenario.Update();
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False, Kinds(scenario));
                Assert.That(cube.GetComponent<MeshFilter>().sharedMesh, Is.SameAs(mesh));
                Assert.That(cube.GetComponent<MeshRenderer>().enabled, Is.False);
                Assert.That(cube.GetComponent<Rigidbody>(), Is.Not.Null);
                AssertNothingToReview(scenario);
            }
            finally
            {
                TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(sent.objectId);
                Object.DestroyImmediate(mesh);
            }
        }

        [Test]
        public void APrimitiveUndoneBeforeTheAnswerIsBackForEveryone()
        {
            using var scenario = new SceneLifecycleScenario(activeSceneOnly: true);
            using var project = new InspectorRenameReviewScope(false);
            project.PrepareNativeInsert(scenario.FirstRoot.scene, scenario.FirstSceneId, false);
            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.transform.SetParent(scenario.FirstRoot.transform, false);
            ScanLocalChanges(scenario);
            Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), TeamForgeHierarchySyncService.Status);
            var sent = scenario.SentOperations[0];
            try
            {
                Object.DestroyImmediate(cube);
                Accept(scenario, sent);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(ChildNames(scenario.FirstRoot.transform), Is.EqualTo("First Scene Child, Cube"));
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(sent.objectId, out _), Is.True);
            }
            finally
            {
                TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(sent.objectId);
            }
        }

        [Test]
        public void AShapeWithAnotherMeshIsRenamedAndToggledLikeAnyOther()
        {
            using (new PackagedHostSession())
            using (new NegotiatedCapability("PrimitiveTemplateSyncAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var mesh = new Mesh { name = "Crate" };
                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                cube.transform.SetParent(scenario.FirstRoot.transform, false);
                var id = "tf:" + Guid.NewGuid().ToString("N");
                try
                {
                    Assert.That(TeamForgeHierarchyIdentityRegistry.BindLogical(id, cube), Is.True);
                    var row = new TeamForgeHierarchyState
                    {
                        SceneId = scenario.FirstSceneId, ObjectId = id, Name = cube.name, ParentObjectId = scenario.FirstRootId, SiblingIndex = 1,
                        PrimitiveTemplate = TeamForgePrimitiveTemplateRuntime.Cube, Transform = new TeamForgeTransformState(),
                        ActiveState = TeamForgeHierarchyState.Active, Tag = "Untagged",
                    };
                    scenario.Registry.Upsert(row);
                    ((Dictionary<string, GameObject>)Field(typeof(TeamForgeHierarchySyncService), "LocalObjectByKey").GetValue(null))
                        [scenario.FirstSceneId + "\n" + id] = cube;
                    cube.GetComponent<MeshFilter>().sharedMesh = mesh;

                    row = row.Clone();
                    row.Name = "Crate";
                    scenario.ReceiveTeammateChange("rename_object", id, row);
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(cube.name, Is.EqualTo("Crate"));
                    cube.SetActive(false);
                    ScanLocalChanges(scenario);
                    Assert.That(Kinds(scenario), Is.EqualTo("set_active_state"));
                    row = row.Clone();
                    row.ActiveState = TeamForgeHierarchyState.Inactive;
                    row.HierarchyRevision = TeamForgeAuthorityView.Current.SessionRevision + 1;
                    var sent = scenario.SentOperations[0];
                    InvokeHierarchy("HandleHierarchyApplied", new HierarchyAppliedMessage
                    {
                        type = "hierarchy_applied", requestId = sent.requestId, operationId = sent.operationId, userId = sent.userId, kind = sent.kind,
                        sceneId = sent.sceneId, objectId = sent.objectId, baseRevision = row.HierarchyRevision - 1, serverRevision = row.HierarchyRevision,
                        changedObjects = new[] { row.ToRecord() }, deletedObjectIds = Array.Empty<string>(),
                    });
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(cube.GetComponent<MeshFilter>().sharedMesh, Is.SameAs(mesh));
                }
                finally
                {
                    TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(id);
                    Object.DestroyImmediate(mesh);
                }
            }
        }

        // The Coordinator's second frame, with a scan before it.
        private static void AdoptCollider(SceneLifecycleScenario scenario, HierarchyOperationMessage sent, List<GameObject> made)
        {
            int Created() => scenario.SentOperations.FindAll(operation => operation.kind == "create_object").Count;
            var count = Created();
            scenario.Update();
            Assert.That(Created(), Is.EqualTo(count), "One new primitive after another.");
            Assert.That(TeamForgeHierarchySyncService.Status, Does.Not.Contain("NOT shared"));
            var owner = made.Find(item => TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(item, out var id) && id == sent.objectId);
            var row = new TeamForgeColliderComponentCatalogRow
            {
                sceneId = sent.sceneId, objectId = sent.objectId, typeName = TeamForgePrimitiveTemplateRuntime.ColliderTypeName(sent.primitiveTemplate),
                componentId = "tf:c:" + Guid.NewGuid().ToString("N"), serverRevision = TeamForgeAuthorityView.Current.SessionRevision,
            };
            Assert.That(TeamForgeHierarchySyncService.TryResolveNativePrimitiveCollider(row, owner, out var adopted), Is.True);
            Assert.That(adopted, Is.SameAs(owner.GetComponent<Collider>()));
            TeamForgeHierarchySyncService.CompleteNativePrimitiveOrigin(row, adopted);
        }

        private static void AddCrates(SceneLifecycleScenario scenario)
        {
            for (var index = 1; index < 5; index++) TeammateCreates(scenario, ((char)('A' + index - 1)).ToString(), scenario.FirstRootId, index);
        }

        private static void AddFirstOnlyHere(Transform parent)
        {
            var local = new GameObject("Only here", typeof(BoxCollider));
            local.transform.SetParent(parent, false);
            local.transform.SetAsFirstSibling();
        }

        private static void AssertNothingToReview(SceneLifecycleScenario scenario)
        {
            Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
            // Earlier tests can leave theirs in this Project.
            bool IsMine(string sceneId) => sceneId == scenario.FirstSceneId || sceneId == scenario.SecondSceneId;
            Assert.That(TeamForgeHierarchySyncService.RecoveryRenameRows().Any(row => IsMine(row.sceneId)), Is.False);
            Assert.That(TeamForgeHierarchySyncService.RecoveryReparentRows().Any(row => IsMine(row.sceneId)), Is.False);
            Assert.That(TeamForgeHierarchySyncService.RecoverySiblingRows().Any(row => IsMine(row.sceneId)), Is.False);
        }

        private sealed class PackagedHostSession : IDisposable
        {
            private readonly NegotiatedCapability[] _capabilities = Array.ConvertAll(new[]
            {
                "HierarchyActiveStateAvailable", "HierarchyObjectSettingsAvailable", "HierarchyRenameRecoveryAvailable",
                "HierarchyReparentRecoveryAvailable", "HierarchySiblingRecoveryAvailable",
            }, name => new NegotiatedCapability(name));

            public void Dispose() => Array.ForEach(_capabilities, capability => capability.Dispose());
        }
    }
}
