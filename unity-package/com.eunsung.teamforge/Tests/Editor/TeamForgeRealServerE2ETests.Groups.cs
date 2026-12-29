using System.Collections;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Someone deletes a group with something of another person in it (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        // As ungrouping does: take out what is in it, and then delete it.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatATeammateTookOutOfADeletedGroupStays()
        {
            using (var live = new SavedSceneSession(() =>
            {
                foreach (var name in new[] { "Tray", "Sack" })
                {
                    var group = new GameObject(name).transform;
                    group.localPosition = new Vector3(1f, 0f, 0f);
                    new GameObject(name + " kept").transform.SetParent(group, false);
                    new GameObject(name + " gone").transform.SetParent(group, false);
                }
                new GameObject("Shelf");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-ungroup");
                var shelf = GameObject.Find("Shelf");
                yield return Until(() => SharedRow(shelf) != null && teammate.Rows.Count == 7, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(shelf).SceneId;
                var shelfId = SharedRow(shelf).ObjectId;
                string IdOf(string name) => SharedRow(GameObject.Find(name)).ObjectId;
                var trayId = IdOf("Tray");
                var sackId = IdOf("Sack");
                var trayKeptId = IdOf("Tray kept");
                var sackKeptId = IdOf("Sack kept");

                yield return live.Drop();
                new GameObject("Mine").transform.SetParent(GameObject.Find("Tray").transform, false);
                teammate.Reparent(trayKeptId, shelfId);
                teammate.Reparent(sackKeptId, string.Empty);
                yield return Until(() => teammate.IsAnswered, "the teammate to take them out");
                teammate.Delete(trayId);
                teammate.Delete(sackId);
                yield return Until(() => teammate.Rows.Count == 3, "the teammate to delete the groups");
                yield return live.Connect("ci-ungroup");
                yield return Until(() => teammate.Rows.Count == 4, "the object made here to be shared");
                yield return live.UntilSameAsServer(shelf.scene);
                Assert.That(GameObject.Find("Tray kept").transform.parent, Is.EqualTo(shelf.transform));
                Assert.That(GameObject.Find("Mine").transform.position, Is.EqualTo(new Vector3(1f, 0f, 0f)));

                // The file still has the groups, as for someone who only joins now.
                yield return live.LeaveAndReopen();
                yield return live.Connect("ci-ungroup");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "the Hierarchy to be back");
                shelf = GameObject.Find("Shelf");
                yield return live.UntilSameAsServer(shelf.scene);
                Assert.That(teammate.Rows.Count, Is.EqualTo(4));
                Assert.That(shelf.transform.childCount, Is.EqualTo(1));
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatATeammatePutInAGroupThatWasDeletedHereStays()
        {
            using (var live = new SavedSceneSession(() =>
            {
                var tray = new GameObject("Tray").transform;
                tray.localPosition = new Vector3(1f, 2f, 0f);
                tray.localScale = new Vector3(2f, 2f, 2f);
                new GameObject("Cup").transform.SetParent(tray, false);
                new GameObject("Shelf");
                new GameObject("Stone").transform.localPosition = new Vector3(0f, 0f, 4f);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-group");
                var shelf = GameObject.Find("Shelf");
                var stone = GameObject.Find("Stone");
                var tray = GameObject.Find("Tray");
                yield return Until(() => SharedRow(shelf) != null && teammate.Rows.Count == 4, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(shelf).SceneId;
                var trayId = SharedRow(tray).ObjectId;
                var stoneId = SharedRow(stone).ObjectId;
                var house = new GameObject("House");
                Undo.RegisterCreatedObjectUndo(house, "Create");
                yield return Until(() => SharedRow(house) != null, "the group made here to be shared");
                var houseId = SharedRow(house).ObjectId;
                if (TeamForgeConnectionService.PrimitiveTemplateSyncAvailable)
                {
                    Assert.That(TeamForgeHierarchySyncService.CreateSharedPrimitive("cube-v1", out var error, house), Is.True, error);
                    yield return Until(() => house.transform.childCount == 1 && SharedRow(house.transform.GetChild(0).gameObject) != null &&
                        !TeamForgeHierarchySyncService.HasPendingOperation, "the Cube in it");
                }

                yield return live.Drop();
                Undo.DestroyObjectImmediate(tray);
                Undo.DestroyObjectImmediate(house);
                var plate = teammate.Create("Plate", trayId);
                teammate.Create("Crumb", plate);
                yield return Until(() => teammate.IsAnswered, "the teammate's objects");
                teammate.Move(plate, new Vector3(1f, 0f, 0f));
                teammate.Reparent(stoneId, trayId);
                yield return Until(() => teammate.IsAnswered && PositionOf(teammate.Rows[plate]).x == 1f, "the teammate's edits");
                yield return live.Connect("ci-group");
                yield return Until(() => !teammate.Rows.ContainsKey(trayId) && !teammate.Rows.ContainsKey(houseId), "the deletions to be shared");
                yield return live.UntilSameAsServer(shelf.scene);
                // Shelf, Stone, Plate and Crumb.
                Assert.That(teammate.Rows.Count, Is.EqualTo(4));
                Assert.That(stone.transform.parent, Is.Null);
                Assert.That(stone.transform.localPosition, Is.EqualTo(new Vector3(0f, 0f, 4f)));
                var plateHere = GameObject.Find("Plate").transform;
                Assert.That(plateHere.parent, Is.Null);
                Assert.That(plateHere.localPosition, Is.EqualTo(new Vector3(3f, 2f, 0f)));
                Assert.That(plateHere.localScale, Is.EqualTo(new Vector3(2f, 2f, 2f)));
                Assert.That(plateHere.childCount, Is.EqualTo(1));
                teammate.Move(plate, new Vector3(5f, 5f, 5f));
                yield return Until(() => plateHere.localPosition == new Vector3(5f, 5f, 5f), "the teammate to move it on");
                Assert.That(teammate.Refusals, Is.Empty);

                // Undo past making a group would take along what a teammate put in it.
                Undo.ClearAll();
                var box = new GameObject("Box");
                Undo.RegisterCreatedObjectUndo(box, "Create");
                yield return Until(() => SharedRow(box) != null, "the new group to be shared");
                var ball = teammate.Create("Ball", SharedRow(box).ObjectId);
                yield return Until(() => box.transform.childCount == 1, "the teammate's object in it");
                Undo.PerformUndo();
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(box != null && box.transform.childCount == 1, Is.True);
                yield return live.UntilSameAsServer(shelf.scene);
                Assert.That(teammate.Rows.ContainsKey(ball), Is.True);
            }
        }
    }
}
