using System;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge.Tests
{
    // Edits that cross a teammate's on their way to the Coordinator (#1143).
    public sealed partial class TeamForgeHierarchySceneLifecycleTests
    {
        [Test]
        public void AnObjectCreatedJustAfterATeammatesIsSentAgain()
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var mine = new GameObject("Mine");
                mine.transform.SetParent(scenario.FirstRoot.transform, false);
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                var first = scenario.SentOperations[0];
                Assert.That(first.siblingIndex, Is.EqualTo(1));

                ReceiveTeammateCreate(scenario, "Theirs", 1);
                var theirs = scenario.FirstRoot.transform.Find("Theirs");
                Assert.That(theirs.GetSiblingIndex(), Is.EqualTo(1));
                RefuseAsStale(first);
                scenario.Update();

                Assert.That(mine != null && mine.transform.parent == scenario.FirstRoot.transform, Is.True);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), TeamForgeHierarchySyncService.Status);
                var again = scenario.SentOperations[1];
                Assert.That(again.kind, Is.EqualTo("create_object"));
                Assert.That(again.objectId, Is.EqualTo(first.objectId));
                Assert.That(again.operationId, Is.Not.EqualTo(first.operationId));
                Assert.That(again.siblingIndex, Is.EqualTo(2), "after the teammate's");
                Assert.That(again.baseRevision, Is.EqualTo(TeamForgeAuthorityView.Current.SessionRevision));
            }
        }

        // The teammate renamed what this Editor was deleting. It is not built
        // again for the name, and the deletion is still shared.
        [Test]
        public void ADeletedObjectStaysDeletedWhenATeammateChangesItFirst()
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                ReceiveTeammateCreate(scenario, "Crate", 1);
                var crate = scenario.FirstRoot.transform.Find("Crate").gameObject;
                Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(crate, out var crateId), Is.True);
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, crateId, out var renamed), Is.True);
                Object.DestroyImmediate(crate);
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                Assert.That(scenario.SentOperations[0].kind, Is.EqualTo("delete_object"));

                renamed = renamed.Clone();
                renamed.Name = "Heavy crate";
                scenario.ReceiveTeammateChange("rename_object", crateId, renamed);
                Assert.That(scenario.FirstRoot.transform.childCount, Is.EqualTo(1), "not built again");
                RefuseAsStale(scenario.SentOperations[0]);
                scenario.Update();

                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.SentOperations[1].kind, Is.EqualTo("delete_object"));
                Assert.That(scenario.SentOperations[1].objectId, Is.EqualTo(crateId));
            }
        }

        // The teammate's new object shifts the row of one this Editor just moved
        // elsewhere. The shift is no reason to move it back.
        [Test]
        public void AMovedObjectStaysWhereItIsWhenATeammatesNewObjectShiftsItsOldPlace()
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                ReceiveTeammateCreate(scenario, "Shelf", 1);
                ReceiveTeammateCreate(scenario, "Book", 2);
                var shelf = scenario.FirstRoot.transform.Find("Shelf");
                var book = scenario.FirstRoot.transform.Find("Book");
                Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(book.gameObject, out var bookId), Is.True);
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, bookId, out var shifted), Is.True);
                book.SetParent(shelf, false);
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                Assert.That(scenario.SentOperations[0].kind, Is.EqualTo("reparent_object"));

                shifted = shifted.Clone();
                shifted.SiblingIndex = 3;
                ReceiveTeammateCreate(scenario, "Lamp", 2, shifted);
                Assert.That(book.parent, Is.EqualTo(shelf));
                Assert.That(scenario.FirstRoot.transform.Find("Lamp").GetSiblingIndex(), Is.EqualTo(2));
                RefuseAsStale(scenario.SentOperations[0]);
                scenario.Update();

                Assert.That(book.parent, Is.EqualTo(shelf));
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.SentOperations[1].kind, Is.EqualTo("reparent_object"));
                Assert.That(scenario.SentOperations[1].objectId, Is.EqualTo(bookId));
            }
        }

        // An Inspector value on its way gives its row a newer revision, so a
        // name changed right after it waits for the answer.
        [Test]
        public void AHierarchyEditWaitsForTheAnswerToAnInspectorEdit()
        {
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                RecordStructure(scenario.FirstRoot, scenario, scenario.FirstRootId);
                EditTracker.Observe(probe);
                probe.speed = 5f;
                EditTracker.NoteChanged(probe);
                Settle(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                scenario.FirstRoot.name = "Renamed";
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "not before the answer");

                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var row), Is.True);
                row = row.Clone();
                row.HierarchyRevision = TeamForgeAuthorityView.Current.SessionRevision + 1;
                row.ComponentEdits = scenario.SentOperations[0].componentEdits;
                InvokeHierarchy("HandleHierarchyApplied", new HierarchyAppliedMessage
                {
                    type = "hierarchy_applied", requestId = scenario.SentOperations[0].requestId, operationId = scenario.SentOperations[0].operationId,
                    userId = "me", kind = TeamForgeComponentEdits.OperationKind, sceneId = scenario.FirstSceneId, objectId = scenario.FirstRootId,
                    baseRevision = row.HierarchyRevision - 1, serverRevision = row.HierarchyRevision,
                    changedObjects = new[] { row.ToRecord() }, deletedObjectIds = Array.Empty<string>(),
                });
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2));
                Assert.That(scenario.SentOperations[1].kind, Is.EqualTo("rename_object"));
                Assert.That(scenario.SentOperations[1].baseRevision, Is.EqualTo(row.HierarchyRevision));
            }
        }

        // A tool changed one value of an object nobody selected, so which one is
        // not known. What a teammate changed in it is not among them.
        [Test]
        public void AChangeToAnUnselectedObjectLeavesOutWhatATeammateChanged()
        {
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                RecordStructure(scenario.FirstRoot, scenario, scenario.FirstRootId);
                probe.speed = 5f;
                EditTracker.NoteChanged(probe);
                ReceiveComponentEdits(scenario, Value("title", TeamForgeComponentEdits.Text, "theirs"));
                Settle(scenario);

                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                var values = scenario.SentOperations[0].componentEdits[0].values;
                Assert.That(Array.Exists(values, value => value.path == "speed" && value.value == "5"), Is.True);
                Assert.That(Array.Exists(values, value => value.path == "title"), Is.False);
            }
        }

        private static void ScanLocalChanges(SceneLifecycleScenario scenario)
        {
            Invoke(typeof(TeamForgeHierarchySyncService), "OnHierarchyChanged");
            scenario.Update();
        }

        private static void ReceiveTeammateCreate(SceneLifecycleScenario scenario, string name, int siblingIndex, params TeamForgeHierarchyState[] shifted)
        {
            var id = "tf:" + Guid.NewGuid().ToString("N");
            scenario.ReceiveTeammateChange("create_object", id, new TeamForgeHierarchyState
            {
                SceneId = scenario.FirstSceneId, ObjectId = id, Name = name, ParentObjectId = scenario.FirstRootId, SiblingIndex = siblingIndex,
                Transform = new TeamForgeTransformState(), ActiveState = TeamForgeHierarchyState.Active, Tag = "Untagged",
                CreatedRevision = TeamForgeAuthorityView.Current.SessionRevision + 1,
            }, shifted);
        }

        private static void RefuseAsStale(HierarchyOperationMessage sent) => InvokeHierarchy("HandleHierarchyConflict", new HierarchyConflictMessage
        {
            type = "hierarchy_conflict", requestId = sent.requestId, operationId = sent.operationId, sceneId = sent.sceneId, objectId = sent.objectId,
            serverRevision = TeamForgeAuthorityView.Current.SessionRevision, reason = "stale_revision",
        });
    }
}
