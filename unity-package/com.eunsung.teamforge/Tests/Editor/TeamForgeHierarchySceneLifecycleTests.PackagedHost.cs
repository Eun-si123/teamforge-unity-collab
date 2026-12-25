using System;
using NUnit.Framework;
using UnityEngine;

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
                AssertNothingToReview();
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
                AssertNothingToReview();
            }
        }

        [Test]
        public void ATeammatesOrderIsAppliedAroundAnObjectThatIsOnlyHere()
        {
            using (new PackagedHostSession())
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                AddCrates(scenario);
                var local = new GameObject("Only here", typeof(BoxCollider));
                local.transform.SetParent(scenario.FirstRoot.transform, false);
                local.transform.SetAsFirstSibling();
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
                AssertNothingToReview();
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
                AssertNothingToReview();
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
                AssertNothingToReview();
            }
        }

        private static void AddCrates(SceneLifecycleScenario scenario)
        {
            for (var index = 1; index < 5; index++) TeammateCreates(scenario, ((char)('A' + index - 1)).ToString(), scenario.FirstRootId, index);
        }

        private static void AssertNothingToReview()
        {
            Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
            Assert.That(TeamForgeHierarchySyncService.RecoveryRenameRows(), Is.Empty);
            Assert.That(TeamForgeHierarchySyncService.RecoveryReparentRows(), Is.Empty);
            Assert.That(TeamForgeHierarchySyncService.RecoverySiblingRows(), Is.Empty);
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
