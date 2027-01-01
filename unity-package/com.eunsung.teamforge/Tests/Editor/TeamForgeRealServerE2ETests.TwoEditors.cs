using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Two people at work at the same time (#1143): this Editor, over a
    // connection about as slow as one between two homes, and a teammate that
    // keeps its own copy of the Hierarchy from what the Server sends and edits
    // from that. The teammate speaks the protocol without a Unity of its own, so
    // this is not a check on two PCs.
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        public IEnumerator RealServer_TwoPeopleBuildingAtOnceEndWithTheSameScene()
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Lamp", typeof(TeamForgeComponentEditProbe));
                new GameObject("Shelf");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-together-a");
                var lamp = GameObject.Find("Lamp");
                var shelf = GameObject.Find("Shelf");
                yield return Until(() => SharedRow(lamp) != null && SharedRow(shelf) != null && teammate.Rows.Count == 2, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(lamp).SceneId;
                var lampId = SharedRow(lamp).ObjectId;
                var shelfId = SharedRow(shelf).ObjectId;

                // Both add, move, rename and remove things, faster than either
                // hears of the other's edits.
                var mine = new List<GameObject>();
                var theirs = new List<string>();
                for (var round = 0; round < 12; round++)
                {
                    var made = new GameObject("Mine " + round);
                    if (round % 4 == 1) made.AddComponent<TeamForgeComponentEditProbe>().speed = round;
                    Undo.RegisterCreatedObjectUndo(made, "Create");
                    mine.Add(made);
                    theirs.Add(teammate.Create("Theirs " + round, round % 3 == 2 ? shelfId : string.Empty));
                    if (round % 4 == 2) Undo.DestroyObjectImmediate(mine[round - 1]);
                    if (round % 4 == 3) Undo.SetTransformParent(mine[round - 1].transform, shelf.transform, "Move");
                    if (round % 4 == 0 && round != 0)
                    {
                        // Creating it can take a second try, and nobody deletes what is not there yet.
                        var gone = theirs[round - 2];
                        yield return Until(() => teammate.Rows.ContainsKey(gone), "the teammate's object to be shared");
                        teammate.Delete(gone);
                    }
                    if (round % 5 == 0) teammate.Rename(shelfId, "Shelf " + round);
                    teammate.SetText(lampId, typeof(TeamForgeComponentEditProbe), "title", "round " + round);
                    Edit(lamp.GetComponent<TeamForgeComponentEditProbe>(), "speed", property => property.floatValue = 100f + round);
                    for (var end = EditorApplication.timeSinceStartup + 0.15; EditorApplication.timeSinceStartup < end;) yield return null;
                }

                yield return live.UntilSameAsServer(lamp.scene);
                Assert.That(teammate.Refusals, Is.Empty);
                Assert.That(mine.FindAll(item => item != null).Count, Is.EqualTo(9));
                Assert.That(teammate.Rows.Count, Is.EqualTo(2 + 9 + 10));
                Assert.That(lamp.GetComponent<TeamForgeComponentEditProbe>().title, Is.EqualTo("round 11"));
                Assert.That(HasShared(teammate.SceneId, lampId, "speed", "111"), Is.True);
                Assert.That(mine[2].transform.parent, Is.EqualTo(shelf.transform));
            }
        }

        // A change to many objects goes out one by one. What a teammate deletes
        // above them meanwhile gives each that still waits another place, and
        // is no reason to undo it.
        [UnityTest]
        public IEnumerator RealServer_AChangeToManyObjectsSurvivesATeammateWorkingAboveThem()
        {
            using (var live = new SavedSceneSession(() =>
            {
                for (var index = 0; index < 8; index++) new GameObject("Top " + index);
                for (var index = 0; index < 20; index++) new GameObject("Item " + index).transform.localPosition = new Vector3(index, 1f, 0f);
                new GameObject("Folder").transform.localPosition = new Vector3(5f, 0f, 0f);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-many-a");
                var folder = GameObject.Find("Folder");
                yield return Until(() => SharedRow(folder) != null && teammate.Rows.Count == 29, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(folder).SceneId;
                var tops = new string[8];
                for (var index = 0; index < 8; index++) tops[index] = SharedRow(GameObject.Find("Top " + index)).ObjectId;
                var items = new GameObject[20];
                for (var index = 0; index < 20; index++) items[index] = GameObject.Find("Item " + index);

                Undo.SetCurrentGroupName("Many at once");
                for (var index = 0; index < 20; index++)
                {
                    if (index < 10) Undo.SetTransformParent(items[index].transform, folder.transform, "Move");
                    else
                    {
                        Undo.RecordObject(items[index], "Change");
                        items[index].layer = 4;
                        if (index % 2 == 0) items[index].name = "Renamed " + index;
                        else items[index].SetActive(false);
                    }
                }
                foreach (var top in tops)
                {
                    teammate.Delete(top);
                    for (var end = EditorApplication.timeSinceStartup + 0.2; EditorApplication.timeSinceStartup < end;) yield return null;
                }

                yield return Until(() => !TeamForgeHierarchySyncService.HasPendingOperation && teammate.Rows.Count == 21 &&
                    Array.TrueForAll(items, item => SharedRow(item) is { } row && row.Layer == item.layer), "every change to be shared");
                yield return live.UntilSameAsServer(folder.scene);
                for (var index = 0; index < 20; index++)
                {
                    var row = teammate.Rows[SharedRow(items[index]).ObjectId];
                    if (index < 10)
                    {
                        Assert.That(items[index].transform.parent, Is.EqualTo(folder.transform), "Item " + index);
                        Assert.That(Vector3.Distance(items[index].transform.position, new Vector3(index, 1f, 0f)), Is.LessThan(0.001f), "Item " + index);
                        continue;
                    }
                    Assert.That(items[index].layer, Is.EqualTo(4), "Item " + index);
                    Assert.That(row.layer, Is.EqualTo(4), "Item " + index);
                    Assert.That(items[index].name, Is.EqualTo(index % 2 == 0 ? "Renamed " + index : "Item " + index));
                    Assert.That(items[index].activeSelf, Is.EqualTo(index % 2 == 0), "Item " + index);
                    Assert.That(row.activeState, Is.EqualTo(TeamForgeHierarchyState.ActiveStateOf(items[index])), "Item " + index);
                }
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // Longer than the lease of a lock, and shorter than a disconnect.
        [UnityTest]
        public IEnumerator RealServer_ADragGoesOnAfterThePauseOfAWeakConnection()
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Lamp");
                new GameObject("Shelf");
                new GameObject("Crate");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-pause-a");
                var crate = GameObject.Find("Crate");
                var lamp = GameObject.Find("Lamp");
                var shelf = GameObject.Find("Shelf");
                yield return Until(() => SharedRow(lamp) != null && SharedRow(shelf) != null && teammate.Rows.Count == 3, "the saved Scene to be shared");
                var (lampId, shelfId, crateId) = (SharedRow(lamp).ObjectId, SharedRow(shelf).ObjectId, SharedRow(crate).ObjectId);
                Selection.objects = new UnityEngine.Object[] { lamp, shelf, crate };
                yield return Until(() => IsLocked(lamp) && IsLocked(shelf) && IsLocked(crate), "the locks on what is selected");

                live.Paused = true;
                for (var start = EditorApplication.timeSinceStartup; EditorApplication.timeSinceStartup < start + 17.0;)
                {
                    var passed = (float)(EditorApplication.timeSinceStartup - start);
                    lamp.transform.localPosition = new Vector3(passed, 0f, 0f);
                    // One of them is moved and let go meanwhile.
                    if (passed < 1f) crate.transform.localPosition = new Vector3(0f, 0f, passed);
                    else if (passed > 2f && Selection.objects.Length == 3) Selection.objects = new UnityEngine.Object[] { lamp, shelf };
                    yield return null;
                }
                live.Paused = false;
                yield return Until(() => teammate.Rows[lampId].localPosition.x == lamp.transform.localPosition.x, "where the drag ended");
                shelf.transform.localPosition = new Vector3(0f, 2f, 0f);
                yield return Until(() => teammate.Rows[shelfId].localPosition.y == 2f, "what was only selected to be moved");
                yield return Until(() => teammate.Rows[crateId].localPosition.z == crate.transform.localPosition.z, "what was let go during the pause");
                Assert.That(crate.transform.localPosition.z, Is.GreaterThan(0.5f));
                Assert.That(lamp.transform.localPosition.x, Is.GreaterThan(16f));
                Assert.That(TeamForgeConnectionService.State, Is.EqualTo(TeamForgeConnectionState.Connected));
            }
        }

        // The same thing changed by both: the last one at the Server counts, and
        // what someone deleted or removed stays gone.
        [UnityTest]
        public IEnumerator RealServer_TwoPeopleChangingTheSameThingEndWithTheSameScene()
        {
            using (var live = new SavedSceneSession(() =>
            {
                for (var index = 0; index < 6; index++) new GameObject("Crate " + index, typeof(TeamForgeComponentEditProbe));
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-same-a");
                var crates = new GameObject[6];
                for (var index = 0; index < 6; index++) crates[index] = GameObject.Find("Crate " + index);
                yield return Until(() => Array.TrueForAll(crates, crate => SharedRow(crate) != null) && teammate.Rows.Count == 6, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(crates[0]).SceneId;
                var ids = Array.ConvertAll(crates, crate => SharedRow(crate).ObjectId);
                var probes = Array.ConvertAll(crates, crate => crate.GetComponent<TeamForgeComponentEditProbe>());
                var type = typeof(TeamForgeComponentEditProbe);

                for (var round = 0; round < 8; round++)
                {
                    // One value, over and over.
                    teammate.SetText(ids[0], type, "title", "theirs " + round);
                    Edit(probes[0], "title", property => property.stringValue = "mine " + round);
                    yield return null;
                }
                // An edit of what is just being deleted or removed, both ways.
                teammate.Delete(ids[1]);
                Edit(probes[1], "title", property => property.stringValue = "too late");
                teammate.SetText(ids[2], type, "title", "too late");
                teammate.Rename(ids[2], "Too late");
                Undo.DestroyObjectImmediate(crates[2]);
                teammate.RemoveComponent(ids[3], type);
                Edit(probes[3], "title", property => property.stringValue = "too late");
                teammate.SetText(ids[4], type, "title", "too late");
                Undo.DestroyObjectImmediate(probes[4]);
                // Both add the same kind of Component.
                teammate.AddComponent(ids[5], typeof(TeamForgeComponentEditOther));
                Undo.AddComponent<TeamForgeComponentEditOther>(crates[5]);

                yield return live.UntilSameAsServer(crates[0].scene);
                Assert.That(crates[1] == null && crates[2] == null, Is.True);
                Assert.That(probes[3] == null && probes[4] == null, Is.True);
                Assert.That(crates[5].GetComponents<TeamForgeComponentEditOther>().Length, Is.EqualTo(1));
                Assert.That(teammate.Rows.Count, Is.EqualTo(4));
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);

                // And neither is stuck afterwards.
                teammate.SetText(ids[0], type, "title", "afterwards");
                crates[3].name = "Renamed";
                yield return Until(() => probes[0].title == "afterwards" && teammate.Rows[ids[3]].name == "Renamed", "both to go on");
            }
        }

        // Neither can be in the other at once: the first one at the Server counts.
        [UnityTest]
        public IEnumerator RealServer_TwoObjectsPutIntoEachOtherEndWithTheSameScene()
        {
            using (var live = new SavedSceneSession(() =>
            {
                for (var index = 0; index < 6; index++) new GameObject("Box " + index).transform.localPosition = new Vector3(index, 0f, 0f);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-each-other-a");
                var boxes = new GameObject[6];
                for (var index = 0; index < 6; index++) boxes[index] = GameObject.Find("Box " + index);
                yield return Until(() => Array.TrueForAll(boxes, box => SharedRow(box) != null) && teammate.Rows.Count == 6, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(boxes[0]).SceneId;
                var ids = Array.ConvertAll(boxes, box => SharedRow(box).ObjectId);

                for (var pair = 0; pair < 6; pair += 2)
                {
                    // The teammate is first, at about the same time, and last.
                    if (pair != 4) teammate.Reparent(ids[pair + 1], ids[pair]);
                    if (pair == 0)
                        for (var end = EditorApplication.timeSinceStartup + 0.05; EditorApplication.timeSinceStartup < end;) yield return null;
                    Undo.SetTransformParent(boxes[pair].transform, boxes[pair + 1].transform, "Move");
                    yield return null;
                    if (pair == 4) teammate.Reparent(ids[pair + 1], ids[pair]);
                    yield return live.UntilSameAsServer(boxes[0].scene);
                    Assert.That(boxes[pair].transform.parent == boxes[pair + 1].transform, Is.Not.EqualTo(boxes[pair + 1].transform.parent == boxes[pair].transform));
                }

                // And neither is stuck afterwards.
                teammate.Rename(ids[0], "Theirs");
                boxes[3].name = "Mine";
                yield return Until(() => boxes[0].name == "Theirs" && teammate.Rows[ids[3]].name == "Mine", "both to go on");
            }
        }

        // A new group that nobody else knows is in what the teammate puts into the object in it.
        [UnityTest]
        public IEnumerator RealServer_AnObjectInANewGroupIsNotPutInsideItself([Values] bool isAway)
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Room");
                new GameObject("Rock").transform.localPosition = Vector3.right;
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-new-group");
                var (room, rock) = (GameObject.Find("Room"), GameObject.Find("Rock"));
                yield return Until(() => SharedRow(room) != null && SharedRow(rock) != null && teammate.Rows.Count == 2, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(room).SceneId;
                var (roomId, rockId) = (SharedRow(room).ObjectId, SharedRow(rock).ObjectId);

                if (isAway) yield return live.Drop();
                teammate.Reparent(roomId, rockId);
                if (isAway) yield return Until(() => teammate.IsAnswered, "the teammate's move");
                var group = new GameObject("Group");
                group.transform.SetParent(room.transform, false);
                Undo.RegisterCreatedObjectUndo(group, "Group");
                Undo.SetTransformParent(rock.transform, group.transform, "Group");
                if (isAway) yield return live.Connect("ci-new-group");
                yield return live.UntilSameAsServer(room.scene);
                Assert.That(room.transform.parent, Is.EqualTo(rock.transform));
                Assert.That(group.transform.parent, Is.EqualTo(room.transform));

                // And nobody is stuck afterwards.
                teammate.Rename(roomId, "Hall");
                rock.name = "Stone";
                yield return Until(() => room.name == "Hall" && teammate.Rows[rockId].name == "Stone", "both to go on");
            }
        }

        // The teammate moves an object and deletes the group it is being put in,
        // and selects the Prefab instance another one is being taken out of.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatIsMovedWhileATeammateChangesItsParentEndsWithTheSameScene()
        {
            GameObject tower = null;
            using (var live = new SavedSceneSession(() =>
            {
                tower = SaveTower();
                PrefabUtility.InstantiatePrefab(tower).name = "Tower 0";
                new GameObject("Group").transform.localPosition = new Vector3(10f, 0f, 0f);
                new GameObject("Rock");
                new GameObject("Flag on it").transform.SetParent(GameObject.Find("Tower 0").transform, false);
                new GameObject("Lamp on it", typeof(TeamForgeComponentEditProbe)).transform.SetParent(GameObject.Find("Tower 0").transform, false);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-parent-a");
                var group = GameObject.Find("Group");
                var rock = GameObject.Find("Rock");
                var flag = GameObject.Find("Flag on it");
                var instance = flag.transform.parent.gameObject;
                yield return Until(() => SharedRow(rock) != null && teammate.Rows.ContainsKey(SharedRow(rock).ObjectId), "the saved Scene to be shared");
                var (rockId, groupId, instanceId, flagId) = (SharedRow(rock).ObjectId, SharedRow(group).ObjectId, SharedRow(instance).ObjectId, SharedRow(flag).ObjectId);
                teammate.SceneId = SharedRow(rock).SceneId;

                teammate.Move(rockId, new Vector3(-5f, 0f, 0f));
                teammate.Delete(groupId);
                Undo.SetTransformParent(rock.transform, group.transform, "Move");
                yield return live.UntilSameAsServer(rock.scene);
                Assert.That(rock.transform.parent == null && group == null, Is.True);
                Assert.That(rock.transform.localPosition, Is.EqualTo(new Vector3(-5f, 0f, 0f)));
                Selection.activeGameObject = rock;
                yield return Until(() => TeamForgeTransformSyncService.TryGetSelectedLock(out var held) &&
                    held.ownerConnectionId == TeamForgeConnectionService.ConnectionId, "Rock to be selected for me");
                rock.transform.localPosition = new Vector3(4f, 0f, 0f);
                yield return Until(() => Mathf.Approximately(PositionOf(teammate.Rows[rockId]).x, 4f), "my own move to be shared again");
                Selection.activeObject = null;

                teammate.Select(instanceId);
                Undo.SetTransformParent(flag.transform, null, "Move");
                yield return Until(() => teammate.IsAnswered && IsLocked(instance) &&
                    !TeamForgeHierarchySyncService.HasPendingOperation, "the teammate's selection");
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                teammate.Deselect(instanceId);
                // Back in there when it was refused, or still waiting outside.
                if (flag.transform.parent != null) Undo.SetTransformParent(flag.transform, null, "Move");
                yield return Until(() => teammate.Rows[flagId].parentObjectId == string.Empty, "the move to be shared");
                yield return live.UntilSameAsServer(rock.scene);

                // The Prefab changes when a Component was just removed from what is only in the instance.
                var lamp = GameObject.Find("Lamp on it");
                var lampId = SharedRow(lamp).ObjectId;
                Undo.DestroyObjectImmediate(lamp.GetComponent<TeamForgeComponentEditProbe>());
                tower.transform.GetChild(0).localScale = new Vector3(3f, 1f, 1f);
                PrefabUtility.SavePrefabAsset(tower);
                // The instance can also be shared anew, with a Lamp that never had it.
                yield return Until(() => SharedRow(lamp) is { } row && (row.ObjectId != lampId ||
                    (row.ComponentEdits is { } edits && Array.Exists(edits, TeamForgeComponentEdits.IsRemoval))), "the removal to be shared");
                yield return live.UntilSameAsServer(rock.scene);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(tower));
            }
        }

        // The connection ends before the answer to a creation, and what was made is deleted, or a part of it.
        // Unity can give it the identity of the one that is still there for teammates.
        [UnityTest]
        public IEnumerator RealServer_AnObjectSavedWhileADeletionWaitsIsAnotherOne([Values] bool isAlone)
        {
            using (var live = new SavedSceneSession(() =>
            {
                if (!isAlone) new GameObject("Lamp");
                new GameObject("Rock").transform.localRotation = Quaternion.Euler(30f, 0f, 0f);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-saved-meanwhile");
                yield return Until(() => teammate.Rows.Count == (isAlone ? 1 : 2) && SharedRow(GameObject.Find("Rock")) != null, "the saved Scene to be shared");
                var rock = GameObject.Find("Rock");
                teammate.SceneId = SharedRow(rock).SceneId;
                var rockId = SharedRow(rock).ObjectId;
                teammate.Select(rockId);
                yield return Until(() => teammate.IsAnswered, "the teammate's selection");

                Undo.DestroyObjectImmediate(rock);
                var leaf = new GameObject("Leaf", typeof(TeamForgeComponentEditProbe));
                Undo.RegisterCreatedObjectUndo(leaf, "Create");
                yield return Until(() => teammate.Rows.Values.Any(row => row.name == "Leaf"), "the new one");
                Assert.That(EditorSceneManager.SaveScene(leaf.scene), Is.True);
                leaf.name = "Fern";
                yield return Until(() => teammate.Rows.Values.Any(row => row.name == "Fern"), "its new name");
                Assert.That(teammate.Rows[rockId].name, Is.EqualTo("Rock"));
                Assert.That(teammate.Rows.Values.Single(row => row.name == "Fern").localRotation.w, Is.EqualTo(1f));
                Assert.That(SharedRow(leaf).ObjectId, Is.Not.EqualTo(rockId));
                yield return Until(() => teammate.Rows.Values.Single(row => row.name == "Fern").hasComponentEdits, "its Component");
                teammate.Deselect(rockId);
                yield return Until(() => !teammate.Rows.ContainsKey(rockId), "the deletion");
                yield return live.UntilSameAsServer(leaf.scene);
                Assert.That(teammate.Rows.Values.Select(row => row.name), Is.EquivalentTo(isAlone ? new[] { "Fern" } : new[] { "Lamp", "Fern" }));
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // It had the name and place of the one before it, and that one's rotation for teammates.
        [UnityTest]
        public IEnumerator RealServer_AnObjectMadeRightAfterADeletionIsAnotherOne([Values] bool isSaved)
        {
            using (var live = new SavedSceneSession(() => new GameObject("Lamp"), delayMilliseconds: 60))
            {
                yield return live.JoinTeammate();
                yield return live.Connect("ci-made-after");
                yield return Until(() => live.Teammate.Rows.Count == 1 && SharedRow(GameObject.Find("Lamp")) != null, "the saved Scene to be shared");
                for (var round = 0; round < 10; round++)
                {
                    var before = new GameObject("Before " + round);
                    Undo.RegisterCreatedObjectUndo(before, "Create");
                    before.transform.localRotation = Quaternion.Euler(30f + round, 0f, 0f);
                    yield return Until(() => live.Teammate.Rows.Count == 2 && SharedRow(before) != null, "the first one");
                    if (isSaved) EditorSceneManager.SaveScene(before.scene);
                    var id = SharedRow(before).ObjectId;
                    var entity = before.GetEntityId();
                    Undo.DestroyObjectImmediate(before);
                    Undo.IncrementCurrentGroup();
                    var after = new GameObject("After " + round);
                    Undo.RegisterCreatedObjectUndo(after, "Create");
                    TeamForgeObjectIdentity.TryGetGlobalObjectId(after, out var saved);
                    Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(after, out var given), Is.False,
                        $"{round}: {id} is {given} again, {entity} and now {after.GetEntityId()}, {saved}");
                    yield return Until(() => live.Teammate.IsAnswered && live.Teammate.Rows.Count == 2 && SharedRow(after) != null &&
                        live.Teammate.Rows.Values.Any(row => row.name == after.name), "the second one");
                    yield return live.UntilSameAsServer(after.scene);
                    Assert.That(live.Teammate.Rows.Values.Single(row => row.name == after.name).localRotation.w, Is.EqualTo(1f));
                    Undo.DestroyObjectImmediate(after);
                    yield return Until(() => live.Teammate.Rows.Count == 1, "only the Lamp");
                }
            }
        }

        // Unity gives a new Prefab instance the number of one that is gone, when it is asked for it only after that.
        // The deletion is made here as the connection comes back.
        [UnityTest]
        public IEnumerator RealServer_APrefabPlacedWhileAwayIsNotTheOneThatATeammateDeleted([Values] bool isDeletedHereToo)
        {
            GameObject tower = null;
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Rock");
                tower = SaveTower();
                PrefabUtility.InstantiatePrefab(tower).name = "Tower 0";
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-placed-while-away");
                var first = GameObject.Find("Tower 0");
                yield return Until(() => SharedRow(first) != null && teammate.Rows.Count == 7, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(first).SceneId;
                var firstId = SharedRow(first).ObjectId;

                yield return live.Drop();
                teammate.Delete(firstId);
                yield return Until(() => teammate.Rows.Count == 1, "the teammate's deletion");
                if (isDeletedHereToo) Undo.DestroyObjectImmediate(first);
                var second = (GameObject)PrefabUtility.InstantiatePrefab(tower);
                second.name = "Tower 1";
                Undo.RegisterCreatedObjectUndo(second, "Place");
                yield return live.Connect("ci-placed-while-away");
                yield return Until(() => teammate.Rows.Values.Any(row => row.name == "Tower 1"), "the new one");
                yield return live.UntilSameAsServer(second.scene);
                Assert.That(first == null, Is.True);
                Assert.That(teammate.Rows.Count, Is.EqualTo(7));
                Assert.That(teammate.Rows.ContainsKey(firstId), Is.False);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(tower));
            }
        }

        [UnityTest]
        public IEnumerator RealServer_WhatIsDeletedBeforeItsCreationIsAnsweredStaysDeleted()
        {
            GameObject tower = null;
            using (var live = new SavedSceneSession(() =>
            {
                tower = SaveTower();
                new GameObject("Rock");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-own-creation");
                var rock = GameObject.Find("Rock");
                yield return Until(() => SharedRow(rock) != null && teammate.Rows.Count == 1, "the saved Scene to be shared");
                IEnumerator LoseTheAnswer(GameObject made)
                {
                    yield return Until(() => TeamForgeHierarchySyncService.HasPendingOperation, made.name + " to be sent");
                    // On its way there, but not back yet.
                    for (var end = EditorApplication.timeSinceStartup + 0.08; EditorApplication.timeSinceStartup < end;) yield return null;
                    yield return live.Drop();
                }

                var pebble = new GameObject("Pebble");
                yield return LoseTheAnswer(pebble);
                UnityEngine.Object.DestroyImmediate(pebble);
                yield return live.Connect("ci-own-creation");
                yield return live.UntilSameAsServer(rock.scene);
                Assert.That(teammate.Rows.Values, Has.None.Matches<TeamForgeHierarchyObjectRecord>(row => row.name == "Pebble"));

                var instance = (GameObject)PrefabUtility.InstantiatePrefab(tower);
                yield return LoseTheAnswer(instance);
                Undo.DestroyObjectImmediate(instance.transform.Find("Middle").gameObject);
                yield return live.Connect("ci-own-creation");
                yield return live.UntilSameAsServer(rock.scene);
                // Rock, the instance, Base and Top.
                Assert.That(teammate.Rows.Count, Is.EqualTo(4));
                Assert.That(PrefabUtility.IsOutermostPrefabInstanceRoot(instance), Is.True);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(tower));
            }
        }

        // Selecting an object locks it. What the other one does to it, or in it,
        // waits until it is free, and nothing else does.
        [UnityTest]
        public IEnumerator RealServer_WhatATeammateHasSelectedWaitsUntilItIsFree()
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Shelf");
                new GameObject("Handle").transform.SetParent(new GameObject("Crate").transform);
                new GameObject("Stone");
                new GameObject("Leaf").transform.SetParent(new GameObject("Tree").transform);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-selected-a");
                var shelf = GameObject.Find("Shelf");
                var crate = GameObject.Find("Crate");
                var stone = GameObject.Find("Stone");
                var tree = GameObject.Find("Tree");
                yield return Until(() => SharedRow(tree) != null && teammate.Rows.Count == 6, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(shelf).SceneId;
                var shelfId = SharedRow(shelf).ObjectId;
                var crateId = SharedRow(crate).ObjectId;
                var handleId = SharedRow(crate.transform.GetChild(0).gameObject).ObjectId;
                var stoneId = SharedRow(stone).ObjectId;
                var treeId = SharedRow(tree).ObjectId;
                teammate.Select(shelfId);
                teammate.Select(handleId);
                yield return Until(() => teammate.IsAnswered && TeamForgeTransformSyncService.Locks.Count == 2, "the teammate's selection");
                yield return Until(() => TeamForgeHierarchyMarks.TryGet(shelf, out var mark) && mark.IsEdited &&
                    TeamForgeHierarchyMarks.TryGet(crate, out var above) && !above.IsEdited, "both in the Hierarchy window");
                Assert.That(TeamForgeHierarchyMarks.TryGet(stone, out _), Is.False);

                var book = new GameObject("Book");
                Undo.RegisterCreatedObjectUndo(book, "Create");
                Undo.SetTransformParent(book.transform, shelf.transform, "Move");
                Undo.DestroyObjectImmediate(crate);
                var later = new GameObject("Later");
                Undo.RegisterCreatedObjectUndo(later, "Create");
                stone.name = "Big stone";
                // The child comes out and its parent goes, as Undo of Create Empty Parent does.
                var leaf = tree.transform.GetChild(0);
                Undo.SetTransformParent(leaf, null, "Move");
                Undo.DestroyObjectImmediate(tree);
                yield return Until(() => teammate.Rows[stoneId].name == "Big stone" && SharedRow(later) != null && !teammate.Rows.ContainsKey(treeId),
                    "everything else to be shared");
                Assert.That(teammate.Rows.ContainsKey(crateId) && teammate.Rows.ContainsKey(handleId), Is.True);
                Assert.That(SharedRow(book), Is.Null);
                Assert.That(leaf != null && SharedRow(leaf.gameObject) != null, Is.True);

                teammate.Rename(crateId, "Heavy crate");
                teammate.Create("Theirs", string.Empty);
                yield return Until(() => teammate.IsAnswered && GameObject.Find("Theirs") != null, "the teammate's edits");
                Assert.That(crate == null && GameObject.Find("Heavy crate") == null, Is.True);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);

                teammate.Deselect(shelfId);
                teammate.Deselect(handleId);
                yield return Until(() => !teammate.Rows.ContainsKey(crateId) && SharedRow(book) != null, "what waited to be shared");
                yield return live.UntilSameAsServer(stone.scene);
                Assert.That(teammate.Refusals, Is.Empty);
                Assert.That(book.transform.parent, Is.EqualTo(shelf.transform));
                // Shelf, Book, Stone, Leaf, Later and Theirs.
                Assert.That(teammate.Rows.Count, Is.EqualTo(6));
            }
        }

        // What this Editor's Scene shows otherwise than these rows, or null.
        private static string DifferenceFrom(Dictionary<string, TeamForgeHierarchyObjectRecord> rows, UnityEngine.SceneManagement.Scene scene)
        {
            var objects = new List<GameObject>();
            foreach (var root in scene.GetRootGameObjects())
                foreach (var transform in root.GetComponentsInChildren<Transform>(true))
                    if (transform.gameObject.hideFlags != HideFlags.DontSave) objects.Add(transform.gameObject);
            int PlaceOf(Transform target)
            {
                var place = 0;
                foreach (Transform other in target.parent)
                    if (other == target) break;
                    else if (other.gameObject.hideFlags != HideFlags.DontSave) place++;
                return place;
            }
            string IdOf(GameObject target) => TeamForgeObjectIdentity.TryGetCollaborativeObjectId(target, out var id) ? id : string.Empty;
            // What a value refers to was deleted for everyone.
            bool IsDeleted(string value) => (value.StartsWith("object:", StringComparison.Ordinal) || value.StartsWith("component:", StringComparison.Ordinal)) &&
                !rows.ContainsKey(value.Substring(value.IndexOf(':') + 1).Split('|')[0]);
            foreach (var target in objects)
            {
                if (!rows.TryGetValue(IdOf(target), out var row)) return $"'{target.name}' is only here";
                var parent = target.transform.parent == null ? string.Empty : IdOf(target.transform.parent.gameObject);
                var place = target.transform.parent == null ? target.transform.GetSiblingIndex() : PlaceOf(target.transform);
                if (target.name != row.name || parent != row.parentObjectId || place != row.siblingIndex)
                    return $"'{target.name}' at {place} is '{row.name}' at {row.siblingIndex}, or has another parent";
                // What a Canvas or a Layout Group places is not shared, and where the rest of a UI is depends on their sizes.
                var isUi = target.transform is RectTransform && row.hasRectLayout;
                var isPlaced = target.transform is RectTransform rect && (rect.drivenByObject != null ||
                    (target.TryGetComponent<Canvas>(out var canvas) && canvas.renderMode != RenderMode.WorldSpace));
                var (here, there) = isUi ? (((RectTransform)target.transform).anchoredPosition3D, PlaceInUiOf(row)) : (target.transform.localPosition, PositionOf(row));
                if (!isPlaced && Vector3.Distance(here, there) > 0.001f) return $"'{target.name}' is at {here}, not {there}";
                if (!row.hasComponentEdits) continue;
                foreach (var edit in row.componentEdits)
                {
                    if (TeamForgeComponentEdits.IsRemoval(edit))
                    {
                        if (target.GetComponent(Type.GetType(edit.type)) != null) return $"'{target.name}' still has a {edit.type}";
                        continue;
                    }
                    var component = TeamForgeComponentProperties.Find(target, edit.type, edit.index, edit.count);
                    if (component == null) return $"'{target.name}' has no {edit.count} of {edit.type}";
                    var shown = TeamForgeComponentProperties.Read(component, IdOf);
                    foreach (var value in edit.values)
                        if ((!shown.TryGetValue(value.path, out var now) || now.Text != value.value) &&
                            // Where the deletion came first it is empty.
                            !(now.Text is TeamForgeComponentProperties.Missing or "" && (value.value.Length == 0 || IsDeleted(value.value))) &&
                            !(IsDeleted(value.value) && IsInAnotherScene(component, value.path)))
                            return $"{value.path} of '{target.name}' is {now.Text}, not {value.value}";
                }
            }
            return objects.Count == rows.Count ? null : $"{rows.Count} rows and {objects.Count} objects";
        }

        // Moved there by whoever has it. Unity does not save that, and TeamForge says that it is not shared.
        private static bool IsInAnotherScene(Component component, string path)
        {
            using var serialized = new SerializedObject(component);
            var other = serialized.FindProperty(path)?.objectReferenceValue;
            var target = other is Component one ? one.gameObject : other as GameObject;
            return target != null && target.scene.IsValid() && target.scene != component.gameObject.scene;
        }

        private static Vector3 PositionOf(TeamForgeHierarchyObjectRecord row) =>
            new Vector3(row.localPosition.x, row.localPosition.y, row.localPosition.z);

        private static Vector3 PlaceInUiOf(TeamForgeHierarchyObjectRecord row) =>
            new Vector3(row.rectLayout.anchoredPosition.x, row.rectLayout.anchoredPosition.y, row.rectLayout.anchoredPosition.z);

        // Someone in the same Session with a copy of the Hierarchy of their own.
        private sealed class ProtocolTeammate : IDisposable
        {
            private readonly ClientWebSocket _socket = new ClientWebSocket();
            private readonly CancellationTokenSource _stop = new CancellationTokenSource();
            private readonly Dictionary<string, Action> _unanswered = new Dictionary<string, Action>();
            private readonly Dictionary<string, Vector3> _moves = new Dictionary<string, Vector3>();
            private readonly Dictionary<string, string> _lockRequests = new Dictionary<string, string>();
            private readonly string _userId;
            private readonly bool _readAssetSnapshots;
            private readonly ConcurrentQueue<string> _arrived = new ConcurrentQueue<string>();
            private Task _sending = Task.CompletedTask;

            internal readonly Dictionary<string, TeamForgeHierarchyObjectRecord> Rows = new Dictionary<string, TeamForgeHierarchyObjectRecord>();
            // By asset and then property, as the Coordinator put them in order.
            internal readonly Dictionary<string, Dictionary<string, string>> Assets = new Dictionary<string, Dictionary<string, string>>();
            // Where each is, by GUID.
            internal readonly Dictionary<string, string> Folders = new Dictionary<string, string>();
            internal readonly List<TeamForgeAssetFileDto> Files = new List<TeamForgeAssetFileDto>();
            // By GUID, and the contents by SHA-256 once all of them came.
            internal readonly Dictionary<string, TeamForgeAssetMediaDto> Media = new Dictionary<string, TeamForgeAssetMediaDto>();
            internal readonly Dictionary<string, byte[]> Contents = new Dictionary<string, byte[]>();
            private readonly Dictionary<string, (string Sha256, byte[] Bytes)> _transfers = new Dictionary<string, (string, byte[])>();
            // By GUID: where the Coordinator has what was moved, and how many of those moves this Editor made.
            internal readonly Dictionary<string, string> Moves = new Dictionary<string, string>();
            internal int MovesHeard;
            // By GUID: the path of each file that somebody deleted.
            internal readonly Dictionary<string, string> Deletes = new Dictionary<string, string>(StringComparer.Ordinal);
            internal readonly Dictionary<string, string> Packages = new Dictionary<string, string>(StringComparer.Ordinal);
            // Prefab assets by GUID, as "file" and "instance" of them came.
            internal readonly List<string> Prefabs = new List<string>();
            // Other than for coming too late or meeting what is gone.
            internal readonly List<string> Refusals = new List<string>();
            // What can be refused when two work at the same time, and is not sent again.
            internal readonly List<string> GivenUp = new List<string>();
            internal bool LogsChanges;
            // Files and Media also have what this one made or changed.
            internal bool KeepsOwn;
            internal string SceneId;
            internal long Revision;
            internal bool HasSnapshot;

            // For a test that selects more than it moves.
            internal readonly List<string> Selected = new List<string>();

            internal bool IsAnswered => _unanswered.Count == 0;

            internal ProtocolTeammate(string userId, bool readAssetSnapshots = false)
            {
                _userId = userId;
                _readAssetSnapshots = readAssetSnapshots;
            }

            internal IEnumerator Join(string projectId, string sessionId)
            {
                var joined = Connect();
                yield return Until(() => joined.IsCompleted && (HasSnapshot || joined.IsFaulted), _userId + " to join");
                Assert.That(joined.Exception, Is.Null);

                async Task Connect()
                {
                    await _socket.ConnectAsync(new Uri($"ws://127.0.0.1:{TeammatePort}/ws"), _stop.Token);
                    EditorApplication.update += TakeArrived;
                    _ = Task.Run(Listen);
                    await SendText(JsonUtility.ToJson(new HelloMessage
                    {
                        type = "hello", protocolVersion = TeamForgeProtocol.Version, requestId = _userId, userName = _userId, userId = _userId,
                        userColor = "#64B5F6", projectId = projectId, sessionId = sessionId,
                        supportsPresence = true, supportsTransformSync = true, supportsHierarchySync = true,
                        supportsMessageParts = true, supportsRealtimeBatch = false,
                    }));
                }
            }

            // What the user of this Editor has open, as others are told.
            internal string OpenAsset;

            internal void Open(string guid) => _ = SendText(JsonUtility.ToJson(new PresenceUpdateMessage
            {
                type = "presence_update", protocolVersion = TeamForgeProtocol.Version, requestId = Guid.NewGuid().ToString("N"), userId = _userId,
                sceneId = string.Empty, sceneName = string.Empty, selectedObjectId = string.Empty, selectedObjectName = string.Empty, selectedAsset = guid,
                cameraPosition = new TeamForgeVector3Dto(), cameraRotation = new TeamForgeQuaternionDto(), cameraPivot = new TeamForgeVector3Dto(), cameraSize = 10f,
                activity = "Selecting",
            }));

            // As opening it does.
            internal void ShareScene(string sceneId, params string[] names)
            {
                var message = new HierarchySeedMessage
                {
                    type = "hierarchy_seed", protocolVersion = TeamForgeProtocol.Version, requestId = Guid.NewGuid().ToString("N"), userId = _userId,
                    sceneId = sceneId, baseRevision = Revision, objects = names.Select((name, index) => new TeamForgeHierarchyState
                    {
                        SceneId = sceneId, ObjectId = $"GlobalObjectId_V1-2-{sceneId}-{1234 + index}-0", Name = name, SiblingIndex = index,
                        ActiveState = TeamForgeHierarchyState.Active, Tag = "Untagged",
                    }.ToRecord()).ToArray(),
                };
                _unanswered[message.requestId] = () => { foreach (var row in message.objects) Rows[row.objectId] = row; };
                Assert.That(TeamForgePrimitiveHierarchyWire.TrySerializeSeed(message, out var json), Is.True);
                _ = SendText(json);
            }

            internal string Create(string name, string parentId, Action<HierarchyOperationMessage, string> more = null, string id = null)
            {
                id ??= "tf:" + Guid.NewGuid().ToString("N");
                Operate("create_object", id, message =>
                {
                    message.name = name;
                    message.parentObjectId = parentId;
                    message.activeState = TeamForgeHierarchyState.Active;
                    message.tag = "Untagged";
                    message.localPosition = new TeamForgeVector3Dto();
                    message.localRotation = new TeamForgeQuaternionDto { w = 1f };
                    message.localScale = new TeamForgeVector3Dto { x = 1f, y = 1f, z = 1f };
                    foreach (var row in Rows.Values)
                        if (row.parentObjectId == parentId) message.siblingIndex++;
                    more?.Invoke(message, id);
                });
                return id;
            }

            // As dragging a Prefab into the Scene does.
            internal void Place(string name, GameObject asset) => PlacementOf(name, asset)();

            // To be done when this Editor does not have the asset anymore.
            internal Action PlacementOf(string name, GameObject asset, Func<string, string> idOf = null)
            {
                var rootId = idOf?.Invoke(name) ?? "tf:" + Guid.NewGuid().ToString("N");
                var parts = new List<TeamForgePrefabPartDto>();
                void Visit(Transform node, string nodeId)
                {
                    foreach (Transform child in node)
                    {
                        var part = new TeamForgePrefabPartDto
                        {
                            objectId = idOf?.Invoke(child.name) ?? "tf:" + Guid.NewGuid().ToString("N"), name = child.name, parentObjectId = nodeId, siblingIndex = child.GetSiblingIndex(),
                            localPosition = new TeamForgeVector3Dto { x = child.localPosition.x, y = child.localPosition.y, z = child.localPosition.z },
                            localRotation = new TeamForgeQuaternionDto { w = 1f }, localScale = new TeamForgeVector3Dto { x = 1f, y = 1f, z = 1f },
                            activeState = TeamForgeHierarchyState.Active, tag = "Untagged",
                        };
                        parts.Add(part);
                        Visit(child, part.objectId);
                    }
                }
                Visit(asset.transform, rootId);
                var guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(asset));
                // One without parts has no order to tell.
                var order = parts.Count == 0 ? null : (string)typeof(TeamForgeHierarchySyncService).GetMethod("PrefabSourceOrderHash",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).Invoke(null, new object[] { asset });
                return () => Create(name, string.Empty, (message, id) =>
                {
                    message.prefabAssetGuid = guid;
                    message.prefabParts = parts.ToArray();
                    if (order != null) message.prefabSourceOrderHash = order;
                }, rootId);
            }

            internal void Rename(string id, string name) => Operate("rename_object", id, message => message.name = name);

            internal void SetActive(string id, string state) => Operate("set_active_state", id, message => message.activeState = state);

            internal void Reparent(string id, string parentId) => Operate("reparent_object", id, message =>
            {
                var row = Rows[id];
                message.parentObjectId = parentId;
                message.localPosition = row.localPosition;
                message.localRotation = row.localRotation;
                message.localScale = row.localScale;
                foreach (var other in Rows.Values)
                    if (other.parentObjectId == parentId && other.objectId != id) message.siblingIndex++;
            });

            // As a drag does: with a lock, and released afterwards.
            internal void Move(string id, Vector3 position)
            {
                _moves[id] = position;
                Select(id);
            }

            internal void Select(string id)
            {
                var request = new LockRequestMessage { type = "lock_request", protocolVersion = TeamForgeProtocol.Version,
                    requestId = Guid.NewGuid().ToString("N"), userId = _userId, sceneId = SceneId, objectId = id };
                _unanswered[id] = () => { };
                _lockRequests[request.requestId] = id;
                _ = SendText(JsonUtility.ToJson(request));
            }

            private void MoveLocked(string id)
            {
                var row = Rows[id];
                _ = SendText(JsonUtility.ToJson(new TransformUpdateMessage
                {
                    type = "transform_update", protocolVersion = TeamForgeProtocol.Version, requestId = Guid.NewGuid().ToString("N"),
                    operationId = Guid.NewGuid().ToString("N"), userId = _userId, sceneId = SceneId, objectId = id, baseRevision = Revision,
                    localPosition = new TeamForgeVector3Dto { x = _moves[id].x, y = _moves[id].y, z = _moves[id].z },
                    localRotation = row.localRotation, localScale = row.localScale,
                }));
                _moves.Remove(id);
                Deselect(id);
            }

            internal void Deselect(string id) =>
                _ = SendText(JsonUtility.ToJson(new LockReleaseMessage { type = "lock_release", protocolVersion = TeamForgeProtocol.Version,
                    requestId = Guid.NewGuid().ToString("N"), userId = _userId, sceneId = SceneId, objectId = id }));

            internal void Delete(string id) => Operate("delete_object", id, _ => { });

            internal void SetText(string id, Type type, string path, string text, string kind = TeamForgeComponentEdits.Text) => EditComponents(id, new TeamForgeComponentEditDto
            {
                type = TeamForgeComponentProperties.TypeNameOf(type), index = 0, count = 1,
                values = new[] { new TeamForgeComponentValueDto { path = path, kind = kind, value = text } },
            });

            internal void RemoveComponent(string id, Type type) =>
                EditComponents(id, TeamForgeComponentEdits.RemovalOf(TeamForgeComponentProperties.TypeNameOf(type)));

            internal void AddComponent(string id, Type type) => EditComponents(id, new TeamForgeComponentEditDto
                { type = TeamForgeComponentProperties.TypeNameOf(type), index = 0, count = 1, whole = true, values = Array.Empty<TeamForgeComponentValueDto>() });

            internal void EditAsset(string asset, Type type, params (string Path, string Kind, string Value)[] values)
            {
                var message = new AssetEditMessage
                {
                    type = "asset_edit", protocolVersion = TeamForgeProtocol.Version, requestId = Guid.NewGuid().ToString("N"), userId = _userId,
                    asset = asset, assetType = TeamForgeComponentProperties.TypeNameOf(type),
                    values = Array.ConvertAll(values, value => new TeamForgeComponentValueDto { path = value.Path, kind = value.Kind, value = value.Value }),
                };
                _unanswered[message.requestId] = () => { };
                _ = SendText(JsonUtility.ToJson(message));
            }

            // Made, or somewhere else now. One without a path was deleted.
            internal void PlaceFolders(params (string Guid, string Path)[] folders)
            {
                var message = new AssetEditMessage
                {
                    type = "asset_edit", protocolVersion = TeamForgeProtocol.Version, requestId = Guid.NewGuid().ToString("N"), userId = _userId,
                    asset = TeamForgeSharedFolders.Reference, assetType = TeamForgeSharedFolders.Type,
                    values = Array.ConvertAll(folders, folder => new TeamForgeComponentValueDto { path = TeamForgeSharedFolders.Prefix + folder.Guid,
                        kind = folder.Path == null ? TeamForgeAssetEdits.Gone : TeamForgeComponentEdits.Text, value = folder.Path ?? string.Empty }),
                };
                _unanswered[message.requestId] = () => { };
                _ = SendText(JsonUtility.ToJson(message));
            }

            internal void MakeAsset(string asset, string path, string text, string changedFrom = null)
            {
                var message = new AssetFileMessage { type = "asset_file", protocolVersion = TeamForgeProtocol.Version,
                    requestId = Guid.NewGuid().ToString("N"), userId = _userId, asset = asset, path = path, data = TeamForgeNewAssets.Pack(text),
                    changedFrom = changedFrom ?? string.Empty };
                _unanswered[message.requestId] = () => { };
                _ = SendText(JsonUtility.ToJson(message));
            }

            internal void MoveAssets(params (string Guid, string Path)[] moves)
            {
                var message = new AssetMovesMessage { type = "asset_moves", protocolVersion = TeamForgeProtocol.Version, requestId = Guid.NewGuid().ToString("N"),
                    userId = _userId, moves = Array.ConvertAll(moves, move => new TeamForgeAssetMoveDto { asset = move.Guid, path = move.Path }) };
                _unanswered[message.requestId] = () => { };
                _ = SendText(JsonUtility.ToJson(message));
            }

            internal void DeleteAssets(params (string Guid, string Path)[] deletes)
            {
                var message = new AssetDeletesMessage { type = "asset_deletes", protocolVersion = TeamForgeProtocol.Version, requestId = Guid.NewGuid().ToString("N"),
                    userId = _userId, deletes = Array.ConvertAll(deletes, file => new TeamForgeAssetDeleteDto { asset = file.Guid, path = file.Path }) };
                _unanswered[message.requestId] = () => { };
                _ = SendText(JsonUtility.ToJson(message));
            }

            internal void ChangePackages(params (string Name, string Version)[] packages)
            {
                var message = new AssetPackagesMessage { type = "asset_packages", protocolVersion = TeamForgeProtocol.Version, requestId = Guid.NewGuid().ToString("N"),
                    userId = _userId, packages = Array.ConvertAll(packages, package => new TeamForgeAssetPackageDto { name = package.Name, version = package.Version }) };
                _unanswered[message.requestId] = () => { };
                _ = SendText(JsonUtility.ToJson(message));
            }

            internal void MakeMedia(string guid, string path, byte[] bytes, string meta, string changedFrom = null)
            {
                var message = new AssetMediaMessage { type = "asset_media", protocolVersion = TeamForgeProtocol.Version, requestId = Guid.NewGuid().ToString("N"),
                    userId = _userId, asset = guid, path = path, sha256 = TeamForgeMediaFiles.Sha256Of(new MemoryStream(bytes)), size = bytes.Length,
                    meta = TeamForgeNewAssets.Pack(meta), changedFrom = changedFrom ?? string.Empty };
                _transfers[message.requestId] = (message.sha256, bytes);
                _unanswered[message.requestId] = () => { };
                _ = SendText(JsonUtility.ToJson(message));
            }

            internal byte[] ContentsOf(string guid) => Media.TryGetValue(guid, out var file) && Contents.TryGetValue(file.sha256, out var bytes) ? bytes : null;

            private void Fetch(TeamForgeAssetMediaDto file)
            {
                Media[file.asset] = file;
                if (Contents.ContainsKey(file.sha256)) return;
                var requestId = Guid.NewGuid().ToString("N");
                _transfers[requestId] = (file.sha256, new byte[file.size]);
                FetchPart(requestId, 0);
            }

            private void FetchPart(string requestId, long offset) => _ = SendText(JsonUtility.ToJson(new AssetMediaPartMessage { type = "asset_media_get",
                protocolVersion = TeamForgeProtocol.Version, requestId = requestId, sha256 = _transfers[requestId].Sha256, offset = offset, length = 100000 }));

            internal string AssetValue(string asset, string path) =>
                Assets.TryGetValue(asset, out var values) && values.TryGetValue(path, out var value) ? value : null;

            internal void EditComponents(string id, TeamForgeComponentEditDto edit) => Operate(TeamForgeComponentEdits.OperationKind, id, message =>
            {
                message.hasComponentEdits = true;
                message.componentEdits = new[] { edit };
            });

            private void Operate(string kind, string objectId, Action<HierarchyOperationMessage> fill)
            {
                var message = new HierarchyOperationMessage
                {
                    type = "hierarchy_operation", protocolVersion = TeamForgeProtocol.Version, requestId = Guid.NewGuid().ToString("N"),
                    operationId = Guid.NewGuid().ToString("N"), userId = _userId, kind = kind, sceneId = SceneId, objectId = objectId,
                    baseRevision = Revision, name = string.Empty, parentObjectId = string.Empty,
                };
                fill(message);
                _unanswered[message.requestId] = () =>
                {
                    if (kind == "create_object" || Rows.ContainsKey(objectId)) Operate(kind, objectId, fill);
                };
                Send(message);
            }

            internal void Send(HierarchyOperationMessage message) => _ = SendText(TeamForgePrimitiveHierarchyWire.SerializeOperation(message));

            // A socket takes one message at a time.
            private Task SendText(string text) => _sending = SendAfter(_sending, text);

            private async Task SendAfter(Task before, string text)
            {
                await before.ConfigureAwait(false);
                await _socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, _stop.Token).ConfigureAwait(false);
            }

            private void TakeArrived()
            {
                while (_arrived.TryDequeue(out var text)) Receive(text);
            }

            // Not in Unity's own thread, where what waits for a message goes on only now and then.
            private async Task Listen()
            {
                var buffer = new ArraySegment<byte>(new byte[65536]);
                try
                {
                    while (_socket.State == WebSocketState.Open)
                    {
                        using (var text = new MemoryStream())
                        {
                            WebSocketReceiveResult part;
                            do
                            {
                                part = await _socket.ReceiveAsync(buffer, _stop.Token);
                                text.Write(buffer.Array, 0, part.Count);
                            }
                            while (!part.EndOfMessage);
                            _arrived.Enqueue(Encoding.UTF8.GetString(text.ToArray()));
                        }
                    }
                }
                catch (Exception) when (_stop.IsCancellationRequested || _socket.State != WebSocketState.Open) { }
            }

            // As a real Editor, whose Scene can be larger than one message.
            private readonly TeamForgeMessagePartAssembler _parts = new TeamForgeMessagePartAssembler(TeamForgeMessageParts.MaximumAssembledBytes);

            private void Receive(string json)
            {
                if (!TeamForgeProtocol.TryReadEnvelope(json, out var envelope, out _)) return;
                switch (envelope.type)
                {
                    case TeamForgeMessageParts.PartType:
                        if (_parts.TryAccept(TeamForgeProtocol.Deserialize<MessagePartMessage>(json), out var whole, out _) && whole != null) Receive(whole);
                        break;
                    case "presence_updated":
                        var seen = TeamForgeProtocol.Deserialize<PresenceChangedMessage>(json).presence;
                        if (seen.userId != _userId) OpenAsset = seen.selectedAsset;
                        break;
                    case "hierarchy_snapshot":
                        var snapshot = TeamForgeProtocol.Deserialize<HierarchySnapshotMessage>(json);
                        Rows.Clear();
                        foreach (var row in snapshot.objects) Rows[row.objectId] = row;
                        Revision = snapshot.serverRevision;
                        HasSnapshot = true;
                        break;
                    case "hierarchy_seed_accepted":
                        if (_unanswered.Remove(envelope.requestId, out var accepted)) accepted();
                        break;
                    case "transform_applied":
                        var moved = TeamForgeProtocol.Deserialize<TransformAppliedMessage>(json);
                        Revision = Math.Max(Revision, moved.serverRevision);
                        if (moved.userId == _userId) _unanswered.Remove(moved.objectId);
                        if (!Rows.TryGetValue(moved.objectId, out var place)) break;
                        place.localPosition = moved.localPosition;
                        place.localRotation = moved.localRotation;
                        place.localScale = moved.localScale;
                        if (moved.hasRectLayout) (place.hasRectLayout, place.rectLayout) = (true, moved.rectLayout);
                        break;
                    case "lock_granted":
                        var granted = TeamForgeProtocol.Deserialize<LockStateMessage>(json).lockState;
                        if (granted.ownerUserId != _userId) break;
                        if (_moves.ContainsKey(granted.objectId)) MoveLocked(granted.objectId);
                        else _unanswered.Remove(granted.objectId);
                        break;
                    case "lock_denied":
                        ForgetLockRequest(envelope.requestId);
                        Refusals.Add("lock_denied");
                        break;
                    case "hierarchy_applied":
                        var applied = TeamForgeProtocol.Deserialize<HierarchyAppliedMessage>(json);
                        foreach (var shift in applied.siblingShifts ?? Array.Empty<TeamForgeSiblingShiftDto>())
                        {
                            // Those of an earlier shift are where they belong already.
                            var siblings = Rows.Values.Where(row => row.sceneId == applied.sceneId && (row.parentObjectId ?? "") == shift.parentObjectId &&
                                row.siblingIndex >= shift.first && row.siblingIndex < shift.first + shift.count && row.hierarchyRevision < applied.serverRevision).ToArray();
                            if (siblings.Length != shift.count) Refusals.Add($"{siblings.Length} of {shift.count} siblings to move");
                            foreach (var row in siblings) (row.siblingIndex, row.hierarchyRevision) = (row.siblingIndex + shift.by, applied.serverRevision);
                        }
                        foreach (var id in applied.deletedObjectIds)
                        {
                            Rows.Remove(id);
                            _moves.Remove(id);
                            _unanswered.Remove(id);
                        }
                        foreach (var row in applied.changedObjects)
                        {
                            if (!Rows.ContainsKey(row.objectId) && !string.IsNullOrEmpty(row.prefabAssetGuid)) Prefabs.Add("instance " + row.prefabAssetGuid);
                            Rows[row.objectId] = row;
                        }
                        Revision = applied.serverRevision;
                        _unanswered.Remove(applied.requestId ?? string.Empty);
                        if (LogsChanges)
                            Debug.Log($"~ {applied.kind}: {string.Join(", ", Array.ConvertAll(applied.changedObjects, row => $"'{row.name}' {row.objectId}"))}; " +
                                $"deleted {string.Join(", ", applied.deletedObjectIds)}");
                        break;
                    case "asset_files_snapshot":
                        if (_readAssetSnapshots)
                            Files.AddRange(TeamForgeProtocol.Deserialize<AssetFilesSnapshotMessage>(json)?.files ?? Array.Empty<TeamForgeAssetFileDto>());
                        break;
                    case "asset_file_applied":
                        var made = TeamForgeProtocol.Deserialize<AssetFileAppliedMessage>(json);
                        // Shared again, so it is not deleted any more.
                        if (made.outcome != "kept" && !string.IsNullOrEmpty(made.path)) Deletes.Remove(made.asset.Substring(0, 32));
                        if (_unanswered.Remove(made.requestId) && !KeepsOwn) break;
                        Files.Add(new TeamForgeAssetFileDto { asset = made.asset, path = made.path, data = made.data });
                        if (made.path.EndsWith(".prefab")) Prefabs.Add("file " + made.asset.Substring(0, 32));
                        break;
                    case "asset_packages_applied":
                        var changed = JsonUtility.FromJson<AssetPackagesAppliedMessage>(json);
                        _unanswered.Remove(changed.requestId);
                        foreach (var package in changed.packages) Packages[package.name] = package.version;
                        break;
                    case "asset_deletes_applied":
                        var gone = JsonUtility.FromJson<AssetDeletesAppliedMessage>(json);
                        _unanswered.Remove(gone.requestId);
                        foreach (var file in gone.deletes)
                            if (file.path.Length != 0) Deletes[file.asset] = file.path;
                            else Deletes.Remove(file.asset);
                        break;
                    case "asset_moves_applied":
                        var places = TeamForgeProtocol.Deserialize<AssetMovesAppliedMessage>(json);
                        if (!_unanswered.Remove(places.requestId)) MovesHeard += places.moves.Length;
                        foreach (var move in places.moves) Moves[move.asset] = move.path;
                        break;
                    case "asset_media_snapshot":
                        if (_readAssetSnapshots)
                            foreach (var file in TeamForgeProtocol.Deserialize<AssetMediaSnapshotMessage>(json)?.files ?? Array.Empty<TeamForgeAssetMediaDto>()) Fetch(file);
                        break;
                    case "asset_media_applied":
                        var added = TeamForgeProtocol.Deserialize<AssetMediaAppliedMessage>(json);
                        if (added.outcome != "kept" && !string.IsNullOrEmpty(added.path)) Deletes.Remove(added.asset);
                        if (_unanswered.Remove(added.requestId))
                        {
                            if (!KeepsOwn) break;
                            Contents[added.sha256] = _transfers[added.requestId].Bytes;
                        }
                        if (TeamForgeMediaFiles.IsModel(added.path)) Prefabs.Add("model " + added.asset);
                        Fetch(new TeamForgeAssetMediaDto { asset = added.asset, path = added.path, sha256 = added.sha256, size = added.size, meta = added.meta, replaces = added.replaces });
                        break;
                    case "asset_media_wanted":
                        var wanted = TeamForgeProtocol.Deserialize<AssetMediaPartMessage>(json);
                        var source = _transfers[wanted.requestId];
                        _ = SendText(JsonUtility.ToJson(new AssetMediaChunkMessage { type = "asset_media_chunk", protocolVersion = TeamForgeProtocol.Version,
                            requestId = wanted.requestId, sha256 = source.Sha256, offset = wanted.offset,
                            data = Convert.ToBase64String(source.Bytes, (int)wanted.offset, Math.Min(100000, source.Bytes.Length - (int)wanted.offset)) }));
                        break;
                    case "asset_media_chunk":
                        var chunk = TeamForgeProtocol.Deserialize<AssetMediaChunkMessage>(json);
                        var target = _transfers[chunk.requestId];
                        var data = Convert.FromBase64String(chunk.data);
                        data.CopyTo(target.Bytes, chunk.offset);
                        if (chunk.offset + data.Length < target.Bytes.Length) FetchPart(chunk.requestId, chunk.offset + data.Length);
                        else Contents[target.Sha256] = target.Bytes;
                        break;
                    case "asset_edit_applied":
                        var edited = TeamForgeProtocol.Deserialize<AssetEditAppliedMessage>(json);
                        if (edited.asset == TeamForgeSharedFolders.Reference)
                        {
                            foreach (var folder in edited.values)
                                if (folder.kind == TeamForgeAssetEdits.Gone) Folders.Remove(folder.path.Substring(TeamForgeSharedFolders.Prefix.Length));
                                else Folders[folder.path.Substring(TeamForgeSharedFolders.Prefix.Length)] = folder.value;
                            _unanswered.Remove(edited.requestId);
                            break;
                        }
                        if (!Assets.TryGetValue(edited.asset, out var held)) Assets[edited.asset] = held = new Dictionary<string, string>();
                        foreach (var type in edited.values)
                            foreach (var old in new List<string>(held.Keys))
                                if (TeamForgeManagedReferences.IsType(type.path) && TeamForgeManagedReferences.IsPartOf(type.path, old)) held.Remove(old);
                        foreach (var value in edited.values)
                            if (value.kind == TeamForgeAssetEdits.Gone) held.Remove(value.path);
                            else held[value.path] = value.value;
                        _unanswered.Remove(edited.requestId);
                        break;
                    case "hierarchy_conflict":
                        var conflict = TeamForgeProtocol.Deserialize<HierarchyConflictMessage>(json);
                        if (!_unanswered.TryGetValue(conflict.requestId, out var again)) break;
                        _unanswered.Remove(conflict.requestId);
                        if (conflict.reason == "stale_revision") again();
                        else (conflict.reason == "object_deleted" || conflict.reason == "locked_by_other_user" ||
                            conflict.reason == "hierarchy_component_structure_changed" ? GivenUp : Refusals).Add(conflict.reason + ": " + conflict.detail);
                        break;
                    case "error":
                        var error = TeamForgeProtocol.Deserialize<ProtocolErrorMessage>(json);
                        _unanswered.Remove(error.requestId ?? string.Empty);
                        ForgetLockRequest(error.requestId);
                        Refusals.Add(error.code + ": " + error.message);
                        break;
                }
            }

            private void ForgetLockRequest(string requestId)
            {
                if (requestId == null || !_lockRequests.TryGetValue(requestId, out var id)) return;
                _moves.Remove(id);
                _unanswered.Remove(id);
            }

            public void Dispose()
            {
                EditorApplication.update -= TakeArrived;
                _stop.Cancel();
                _socket.Abort();
            }
        }

        // Passes everything on after a while, and can break off.
        private sealed class SlowLink : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly List<TcpClient> _ends = new List<TcpClient>();
            private readonly int _delay;
            private volatile TaskCompletionSource<bool> _paused;

            // As a weak Wi-Fi does: nothing comes through, and nothing is lost.
            internal bool Paused
            {
                set
                {
                    var before = _paused;
                    _paused = value ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                    before?.SetResult(true);
                }
            }

            // What was sent arrives, and nobody hears of it. Only until the link breaks.
            internal volatile bool LosesAnswers;

            // Breaks off right before an answer that has this in it.
            internal volatile string BreaksBefore;

            internal string Address => "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;

            internal SlowLink(int delayMilliseconds)
            {
                _delay = delayMilliseconds;
                _listener.Start();
                _ = Task.Run(async () =>
                {
                    while (true)
                    {
                        var near = await _listener.AcceptTcpClientAsync();
                        var far = new TcpClient();
                        await far.ConnectAsync(IPAddress.Loopback, EditorPort);
                        near.NoDelay = far.NoDelay = true;
                        lock (_ends) _ends.AddRange(new[] { near, far });
                        _ = Pass(near, far, false);
                        _ = Pass(far, near, true);
                    }
                });
            }

            private async Task Pass(TcpClient from, TcpClient to, bool isAnswer)
            {
                try
                {
                    var arrived = Task.CompletedTask;
                    var buffer = new byte[65536];
                    for (int count; (count = await from.GetStream().ReadAsync(buffer, 0, buffer.Length)) > 0;)
                        arrived = Arrive(arrived, Task.Delay(_delay), to, new ArraySegment<byte>((byte[])buffer.Clone(), 0, count), isAnswer);
                    await arrived;
                }
                catch (Exception) { /* It broke off, or an end closed it. */ }
                from.Close();
                to.Close();
            }

            private async Task Arrive(Task before, Task delay, TcpClient to, ArraySegment<byte> bytes, bool isAnswer)
            {
                await before;
                await delay;
                while (_paused is { } paused) await paused.Task;
                if (isAnswer && LosesAnswers) return;
                if (isAnswer && BreaksBefore is { } word && Encoding.UTF8.GetString(bytes.Array, bytes.Offset, bytes.Count).IndexOf(word, StringComparison.Ordinal) is var at && at >= 0)
                {
                    await to.GetStream().WriteAsync(bytes.Array, bytes.Offset, at);
                    await Task.Delay(300);
                    Break();
                    return;
                }
                await to.GetStream().WriteAsync(bytes.Array, bytes.Offset, bytes.Count);
            }

            internal void Break()
            {
                lock (_ends)
                {
                    foreach (var end in _ends) end.Close();
                    _ends.Clear();
                }
            }

            public void Dispose()
            {
                _listener.Stop();
                Break();
            }
        }
    }
}
