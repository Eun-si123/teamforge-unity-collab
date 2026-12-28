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

        // Either all of them are on their way, or the others wait for the answer to one.
        [Test]
        public void AChangeToSeveralObjectsSurvivesATeammatesNewObjectAboveThem(
            [Values("move", "name", "active", "layer")] string change, [Values(1, 3)] int atOnce)
        {
            using (new NegotiatedCapability("RealtimeBatchAvailable", atOnce > 1))
            using (new NegotiatedCapability("HierarchyBatchesAvailable", atOnce > 1))
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                // Several in one message tell other parts of TeamForge of this connection.
                TeamForgeHierarchyIdentityRegistry.BeginConnectionIdentityEpoch(TeamForgeConnectionService.ConnectionId);
                var (objects, ids) = ReceiveTeammateCreates(scenario, "Shelf", "A", "B", "C");
                var shelf = objects[0].transform;
                shelf.localPosition = new Vector3(3f, 0f, 0f);
                void Check(string when)
                {
                    for (var i = 1; i < 4; i++)
                    {
                        Assert.That(objects[i].transform.parent, Is.EqualTo(change == "move" ? shelf : shelf.parent), when);
                        Assert.That(objects[i].name, Is.EqualTo((change == "name" ? "New " : string.Empty) + "ABC"[i - 1]), when);
                        Assert.That(objects[i].activeSelf, Is.EqualTo(change != "active"), when);
                        Assert.That(objects[i].layer, Is.EqualTo(change == "layer" ? 4 : 0), when);
                    }
                }
                for (var i = 1; i < 4; i++)
                    if (change == "move") objects[i].transform.SetParent(shelf, true);
                    else if (change == "name") objects[i].name = "New " + objects[i].name;
                    else if (change == "active") objects[i].SetActive(false);
                    else objects[i].layer = 4;
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(atOnce));

                ReceiveTeammateCreate(scenario, "Lamp", 2, ShiftedRows(scenario, ids, 1));
                Check("after the teammate's new object");
                Assert.That(shelf.parent.Find("Lamp").GetSiblingIndex(), Is.EqualTo(2));
                foreach (var sent in scenario.SentOperations.ToArray())
                {
                    RefuseAsStale(sent);
                    Check("after a refusal");
                }
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2 * atOnce), TeamForgeHierarchySyncService.Status + "\n" + string.Join("\n",
                    scenario.SentOperations.ConvertAll(sent => $"{sent.kind} {Array.IndexOf(ids, sent.objectId)} '{sent.name}' at {sent.baseRevision}")));
                for (var i = 0; i < atOnce; i++)
                {
                    Assert.That(scenario.SentOperations[atOnce + i].kind, Is.EqualTo(scenario.SentOperations[i].kind));
                    Assert.That(scenario.SentOperations[atOnce + i].objectId, Is.EqualTo(scenario.SentOperations[i].objectId));
                }
            }
        }

        // The teammate's own choice still counts where both changed the same thing.
        [Test]
        public void ATeammatesNameReplacesOneThatWasNotSharedYet()
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var (objects, ids) = ReceiveTeammateCreates(scenario, "A");
                objects[0].name = "Mine";
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, ids[0], out var renamed), Is.True);
                renamed = renamed.Clone();
                renamed.Name = "Theirs";
                scenario.ReceiveTeammateChange("rename_object", ids[0], renamed);
                RefuseAsStale(scenario.SentOperations[0]);
                scenario.Update();
                Assert.That(objects[0].name, Is.EqualTo("Theirs"));
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
            }
        }

        [Test]
        public void AnUnsentOrderSurvivesATeammatesNewObjectBetween()
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var (objects, ids) = ReceiveTeammateCreates(scenario, "A", "B", "C", "D");
                string Order() => OrderOf(scenario);
                objects[0].transform.SetAsLastSibling();
                Assert.That(Order(), Is.EqualTo("B C D A"));
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                Assert.That(scenario.SentOperations[0].kind, Is.EqualTo("reorder_sibling"));

                ReceiveTeammateCreate(scenario, "Lamp", 3, ShiftedRows(scenario, ids, 2));
                Assert.That(Order(), Is.EqualTo("B Lamp C D A"));
                RefuseAsStale(scenario.SentOperations[0]);
                scenario.Update();
                Assert.That(Order(), Is.EqualTo("B Lamp C D A"));
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.SentOperations[1].objectId, Is.EqualTo(ids[0]));
                Assert.That(scenario.SentOperations[1].siblingIndex, Is.EqualTo(5));
            }
        }

        // What was moved to the end here does not take the teammate's along.
        [Test]
        public void ATeammatesOrderIsKeptNextToAnUnsentOne()
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var (objects, ids) = ReceiveTeammateCreates(scenario, "A", "B", "C", "D");
                objects[0].transform.SetAsLastSibling();
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                // From A B C D to A D B C.
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, ids[3], out var moved), Is.True);
                moved = moved.Clone();
                moved.SiblingIndex = 2;
                scenario.ReceiveTeammateChange("reorder_sibling", ids[3], moved, ShiftedRows(scenario, new[] { ids[1], ids[2] }, 0));
                Assert.That(OrderOf(scenario), Is.EqualTo("D B C A"));
                RefuseAsStale(scenario.SentOperations[0]);
                scenario.Update();
                Assert.That(OrderOf(scenario), Is.EqualTo("D B C A"));
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.SentOperations[1].objectId, Is.EqualTo(ids[0]));
                Assert.That(scenario.SentOperations[1].siblingIndex, Is.EqualTo(4));
            }
        }

        // Without the child the Scene comes with.
        private static string OrderOf(SceneLifecycleScenario scenario)
        {
            var names = new System.Collections.Generic.List<string>();
            foreach (Transform child in scenario.FirstRoot.transform) names.Add(child.name);
            return string.Join(" ", names.GetRange(1, names.Count - 1));
        }

        [Test]
        public void AnEditOfWhatATeammateJustDeletedDoesNotPauseSharing()
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                var (objects, ids) = ReceiveTeammateCreates(scenario, "A", "B");
                objects[1].layer = 4;
                ScanLocalChanges(scenario);
                var sent = scenario.SentOperations[0];
                Assert.That(sent.objectId, Is.EqualTo(ids[1]));
                scenario.ReceiveTeammateChange("delete_object", ids[1], null, ids[1]);
                Assert.That(objects[1] == null, Is.True);
                Refuse(sent, "object_deleted");
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);

                objects[0].name = "Next";
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.SentOperations[1].kind, Is.EqualTo("rename_object"));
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

        // Behind the child the Scene comes with, in this order.
        private static (GameObject[] Objects, string[] Ids) ReceiveTeammateCreates(SceneLifecycleScenario scenario, params string[] names)
        {
            var objects = new GameObject[names.Length];
            var ids = new string[names.Length];
            for (var i = 0; i < names.Length; i++)
            {
                ReceiveTeammateCreate(scenario, names[i], i + 1);
                objects[i] = scenario.FirstRoot.transform.Find(names[i]).gameObject;
                Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(objects[i], out ids[i]), Is.True);
            }
            return (objects, ids);
        }

        // As the Coordinator has them, one place further down.
        private static TeamForgeHierarchyState[] ShiftedRows(SceneLifecycleScenario scenario, string[] ids, int from)
        {
            var rows = new TeamForgeHierarchyState[ids.Length - from];
            for (var i = 0; i < rows.Length; i++)
            {
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, ids[from + i], out var row), Is.True);
                rows[i] = row.Clone();
                rows[i].SiblingIndex++;
            }
            return rows;
        }

        private static void RefuseAsStale(HierarchyOperationMessage sent) => Refuse(sent, "stale_revision");
    }
}
