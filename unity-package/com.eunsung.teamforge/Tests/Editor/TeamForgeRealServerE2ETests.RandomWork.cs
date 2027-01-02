using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // What nobody thought of (#1143): this Editor and a teammate do one thing
    // after another at random, faster than either hears of the other, with the
    // connection gone now and then. In the end both, someone who joins then and
    // this Editor with the Scene opened again have to show the same.
    // The log has each step, and a seed does the same steps again, though not
    // at the same moments. Above 100 it also saves now and then, and above 200
    // there are Prefab instances too, and above 1000 the Prefab itself changes.
    // These are few to keep the tests short: after a change to this code, try more.
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_RandomWorkOfTwoPeopleEndsWithTheSameScene([Values(5, 19, 103, 107, 202, 210, 301)] int seed)
        {
            GameObject tower = null;
            using (var live = new SavedSceneSession(() =>
            {
                for (var index = 0; index < 3; index++)
                {
                    var group = new GameObject("Group " + index).transform;
                    new GameObject("Child " + index).transform.SetParent(group, false);
                    new GameObject("Lamp " + index, typeof(TeamForgeComponentEditProbe));
                }
                if (seed <= 200) return;
                tower = SaveTower();
                PrefabUtility.InstantiatePrefab(tower).name = "Tower 0";
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                teammate.LogsChanges = true;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-random");
                var scene = GameObject.Find("Lamp 0").scene;
                yield return Until(() => SharedRow(GameObject.Find("Lamp 0")) != null && teammate.Rows.Count == (tower == null ? 9 : 15), "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Lamp 0")).SceneId;
                var lamps = Enumerable.Range(0, 3).Select(index => SharedRow(GameObject.Find("Lamp " + index)).ObjectId).ToArray();

                Undo.ClearAll();
                var random = new System.Random(seed);
                var steps = new List<string>();
                var (done, away, shown) = (0, 0, 0);
                for (var step = 0; step < 60; step++)
                {
                    if (away == 0 && random.Next(25) == 0)
                    {
                        steps.Add("connection lost");
                        yield return live.Drop();
                        away = 1 + random.Next(6);
                    }
                    else if (away > 0 && --away == 0)
                    {
                        steps.Add("connected again");
                        yield return live.Connect("ci-random");
                    }
                    Undo.IncrementCurrentGroup();
                    steps.Add("I " + WorkHere(scene, random, step, seed, tower, ref done));
                    Undo.FlushUndoRecordObjects();
                    steps.Add("they " + WorkThere(teammate, lamps, random, step, tower));
                    Debug.Log($"{seed}.{step}: {string.Join(", ", steps.Skip(shown))}");
                    shown = steps.Count;
                    for (var end = EditorApplication.timeSinceStartup + random.Next(4) * 0.06; EditorApplication.timeSinceStartup < end;) yield return null;
                }
                Selection.activeObject = null;
                if (away > 0) yield return live.Connect("ci-random");
                foreach (var id in teammate.Selected) teammate.Deselect(id);
                Debug.Log($"{seed} is done. Refused to the teammate: {string.Join("; ", teammate.Refusals)}");

                foreach (var row in teammate.Rows.Values)
                    Debug.Log($"= {(row.prefabPart ? "part" : "row")} '{row.name}' {row.objectId} in {row.parentObjectId} at {row.siblingIndex}");
                foreach (var item in scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Transform>(true)))
                    Debug.Log($"= here '{item.name}' {SharedRow(item.gameObject)?.ObjectId ?? "not shared"} in '{item.parent?.name}' {(IsPart(item.gameObject) ? "part" : "")}");
                yield return UseTheirPlaces(scene);
                yield return live.UntilSameAsServer(scene);
                yield return UntilSameProbes(teammate, lamps, scene);
                // The file has none of it, as for someone who only joins now.
                yield return live.LeaveAndReopen();
                Debug.Log("~ in the file: " + string.Join(", ", Resources.FindObjectsOfTypeAll<Transform>().Where(item => item.gameObject.scene.IsValid())
                    .Select(item => $"{item.name} {(TeamForgeObjectIdentity.TryGetGlobalObjectId(item.gameObject, out var saved) ? saved : "")} {(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(item.gameObject, out var made) ? made : "")}")));
                yield return live.Connect("ci-random");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "the Hierarchy to be back");
                yield return live.UntilSameAsServer(UnityEngine.SceneManagement.SceneManager.GetActiveScene());
                if (tower != null) AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(tower));
            }
        }

        // A row says which Components were added or removed since the file of the Scene.
        private static IEnumerator UntilSameProbes(ProtocolTeammate teammate, string[] lamps, UnityEngine.SceneManagement.Scene scene)
        {
            string Difference()
            {
                foreach (var item in scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Transform>(true)))
                {
                    if (!(SharedRow(item.gameObject) is { } shared) || !teammate.Rows.TryGetValue(shared.ObjectId, out var row)) continue;
                    var edit = row.hasComponentEdits
                        ? Array.Find(row.componentEdits, one => one.whole && one.type.StartsWith(typeof(TeamForgeComponentEditProbe).FullName + ",", StringComparison.Ordinal)) : null;
                    var theirs = edit?.count ?? (PrefabUtility.GetCorrespondingObjectFromOriginalSource(item) is { } original
                        ? original.GetComponents<TeamForgeComponentEditProbe>().Length : lamps.Contains(row.objectId) ? 1 : 0);
                    var here = item.GetComponents<TeamForgeComponentEditProbe>().Length;
                    if (here != theirs) return $"'{item.name}' has {here} Components here and {theirs} for the teammate";
                }
                return null;
            }
            for (var end = EditorApplication.timeSinceStartup + 15; Difference() != null && EditorApplication.timeSinceStartup < end;) yield return null;
            Assert.That(Difference(), Is.Null);
        }

        // Found that way: nothing made since the Scene was opened could be deleted by a
        // teammate while this Editor was away, or it did not come back to the Session.
        [UnityTest]
        public IEnumerator RealServer_WhatWasMadeInTheSessionIsGoneWhenATeammateDeletedItMeanwhile()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Rock"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-made-and-deleted");
                var rock = GameObject.Find("Rock");
                yield return Until(() => SharedRow(rock) != null && teammate.Rows.Count == 1, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(rock).SceneId;
                var box = new GameObject("Box");
                var inside = new GameObject("Inside");
                inside.transform.SetParent(box.transform, false);
                yield return Until(() => teammate.Rows.Count == 3 && SharedRow(inside) != null, "what I made to be shared");
                var boxId = SharedRow(box).ObjectId;

                yield return live.Drop();
                new GameObject("Mine").transform.SetParent(inside.transform, false);
                teammate.Delete(boxId);
                yield return Until(() => teammate.Rows.Count == 1, "the teammate to delete it");
                yield return live.Connect("ci-made-and-deleted");
                yield return Until(() => teammate.Rows.Count == 2, "what I made meanwhile to be shared");
                yield return live.UntilSameAsServer(rock.scene);
                Assert.That(box == null && inside == null, Is.True);
                Assert.That(GameObject.Find("Mine"), Is.Not.Null);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // Its new place waits for the teammate. Its new name was refused, and took that place with it.
        [UnityTest]
        public IEnumerator RealServer_RenamingWhatWasMovedOutOfADeletedGroupLeavesItThereWhileATeammateHasIt()
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Rock");
                new GameObject("Lamp").transform.SetParent(new GameObject("Group").transform, false);
            }))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-moved-and-renamed");
                var (rock, lamp) = (GameObject.Find("Rock"), GameObject.Find("Lamp"));
                yield return Until(() => SharedRow(rock) != null && SharedRow(lamp) != null && teammate.Rows.Count == 3, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(rock).SceneId;
                var lampId = SharedRow(lamp).ObjectId;
                teammate.Select(lampId);
                yield return Until(() => teammate.IsAnswered, "the teammate's selection");

                Undo.SetTransformParent(lamp.transform, null, "Move out");
                Undo.DestroyObjectImmediate(GameObject.Find("Group"));
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Undo.RecordObject(lamp, "Rename");
                lamp.name = "Lantern";
                Undo.FlushUndoRecordObjects();
                yield return Until(() => lamp.name == "Lamp", "the name to go back");
                Assert.That(lamp.transform.parent == null, Is.True);
                Undo.RecordObject(rock, "Rename");
                rock.name = "Stone";
                Undo.FlushUndoRecordObjects();
                yield return Until(() => teammate.Rows.Values.Any(row => row.name == "Stone"), "the next change to be shared");
                teammate.Deselect(lampId);
                yield return Until(() => teammate.Rows.Count == 2, "the deletion to be shared");
                yield return live.UntilSameAsServer(rock.scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // It cannot go back into what is in it by now.
        [UnityTest]
        public IEnumerator RealServer_AnObjectAndItsParentCanChangePlacesWhileATeammateHasOneSelected()
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Rock");
                new GameObject("Lamp").transform.SetParent(new GameObject("Group").transform, false);
            }))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-change-places");
                var (rock, lamp, group) = (GameObject.Find("Rock"), GameObject.Find("Lamp"), GameObject.Find("Group"));
                yield return Until(() => SharedRow(rock) != null && SharedRow(lamp) != null && teammate.Rows.Count == 3, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(rock).SceneId;
                var (lampId, groupId) = (SharedRow(lamp).ObjectId, SharedRow(group).ObjectId);
                teammate.Select(lampId);
                yield return Until(() => teammate.IsAnswered, "the teammate's selection");

                Undo.SetTransformParent(lamp.transform, null, "Move out");
                Undo.SetTransformParent(group.transform, lamp.transform, "Move in");
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Undo.RecordObject(rock, "Rename");
                rock.name = "Stone";
                Undo.FlushUndoRecordObjects();
                yield return Until(() => teammate.Rows.Values.Any(row => row.name == "Stone"), "the next change to be shared");
                Assert.That(group.transform.parent, Is.EqualTo(lamp.transform), TeamForgeHierarchySyncService.Status);
                teammate.Deselect(lampId);
                yield return Until(() => teammate.Rows[groupId].parentObjectId == lampId, "the new places to be shared");
                yield return live.UntilSameAsServer(rock.scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // And a change that is refused after its object was deleted here stopped the whole Hierarchy.
        [UnityTest]
        public IEnumerator RealServer_DeletingWhatWasJustRenamedGoesOnWhenTheNameIsRefused()
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Rock");
                new GameObject("Lamp");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-renamed-and-deleted");
                var (rock, lamp) = (GameObject.Find("Rock"), GameObject.Find("Lamp"));
                yield return Until(() => SharedRow(rock) != null && SharedRow(lamp) != null && teammate.Rows.Count == 2, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(rock).SceneId;
                var lampId = SharedRow(lamp).ObjectId;

                live.Paused = true;
                teammate.Select(lampId);
                yield return Until(() => teammate.IsAnswered, "the teammate's selection");
                Undo.RecordObject(lamp, "Rename");
                lamp.name = "Lantern";
                Undo.FlushUndoRecordObjects();
                yield return Until(() => TeamForgeHierarchySyncService.HasPendingOperation, "the new name to be sent");
                Undo.DestroyObjectImmediate(lamp);
                live.Paused = false;
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Undo.RecordObject(rock, "Rename");
                rock.name = "Stone";
                Undo.FlushUndoRecordObjects();
                yield return Until(() => teammate.Rows.Values.Any(row => row.name == "Stone"), "the next change to be shared");
                Assert.That(teammate.Rows.ContainsKey(lampId), Is.True, "The teammate still has it selected.");
                teammate.Deselect(lampId);
                yield return Until(() => teammate.Rows.Count == 1, "the deletion to be shared");
                yield return live.UntilSameAsServer(rock.scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // A Component that is taken off right after joining, while something else is still
        // being shared, was never known, and stayed there for everyone else.
        [UnityTest]
        public IEnumerator RealServer_AComponentRemovedRightAfterJoiningIsRemovedForEveryone()
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Rock");
                new GameObject("Lamp", typeof(TeamForgeComponentEditProbe));
                new GameObject("Stand", typeof(TeamForgeComponentEditProbe));
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-removed-at-once");
                var (rock, lamp) = (GameObject.Find("Rock"), GameObject.Find("Lamp"));
                yield return Until(() => SharedRow(lamp) != null, "the saved Scene to be shared");
                Undo.RecordObject(rock, "Rename");
                rock.name = "Stone";
                Undo.FlushUndoRecordObjects();
                Undo.DestroyObjectImmediate(lamp.GetComponent<TeamForgeComponentEditProbe>());
                yield return Until(() => SharedRow(lamp).ComponentEdits is { } edits && Array.Exists(edits, TeamForgeComponentEdits.IsRemoval), "the removal to be shared");
                yield return live.UntilSameAsServer(rock.scene);

                // A new object above it changes only its place, and is no reason to share all it has again.
                var first = new GameObject("First");
                first.transform.SetAsFirstSibling();
                Undo.RegisterCreatedObjectUndo(first, "Create");
                yield return Until(() => SharedRow(first) != null, "the new object to be shared");
                yield return live.UntilSameAsServer(rock.scene);
                Assert.That(SharedRow(GameObject.Find("Stand")).ComponentEdits ?? Array.Empty<TeamForgeComponentEditDto>(), Is.Empty);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // Deleted, brought back by Undo and deleted again before that was shared: the file of
        // the Scene still has the first one, and opening it again ended the collaboration.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_ASceneCanBeOpenedAgainAfterADeletionThatWasUndoneAndRepeated()
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Rock");
                new GameObject("Lamp");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-deleted-twice");
                var rock = GameObject.Find("Rock");
                yield return Until(() => SharedRow(rock) != null && SharedRow(GameObject.Find("Lamp")) != null && teammate.Rows.Count == 2, "the saved Scene to be shared");
                Undo.IncrementCurrentGroup();
                Undo.DestroyObjectImmediate(GameObject.Find("Lamp"));
                yield return Until(() => TeamForgeHierarchySyncService.HasPendingOperation, "the deletion to be sent");
                Undo.PerformUndo();
                yield return Until(() => TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(GameObject.Find("Lamp"), out _), "it to be a new object");
                yield return live.Drop();
                Undo.DestroyObjectImmediate(GameObject.Find("Lamp"));
                yield return live.Connect("ci-deleted-twice");
                yield return live.UntilSameAsServer(rock.scene);
                Assert.That(teammate.Rows.Count, Is.EqualTo(1));

                yield return live.LeaveAndReopen();
                yield return live.Connect("ci-deleted-twice");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "the Hierarchy to be back");
                yield return live.UntilSameAsServer(GameObject.Find("Rock").scene);
                Assert.That(GameObject.Find("Lamp") == null && teammate.Rows.Count == 1, Is.True);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // The Session deleted it and this Editor has not heard of that yet, so it comes back as another object.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatRefersToAnObjectStillDoesWhenItsDeletionIsUndoneAndTheConnectionIsLost()
        {
            using (var live = new SavedSceneSession(() =>
            {
                var rock = new GameObject("Rock");
                new GameObject("Manager", typeof(TeamForgeComponentEditProbe)).GetComponent<TeamForgeComponentEditProbe>().target = rock;
            }, delayMilliseconds: 150))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-undone-deletion");
                yield return Until(() => SharedRow(GameObject.Find("Manager")) != null && teammate.Rows.Count == 2, "the saved Scene to be shared");
                var manager = SharedRow(GameObject.Find("Manager"));
                Undo.ClearAll();
                Undo.IncrementCurrentGroup();
                Undo.DestroyObjectImmediate(GameObject.Find("Rock"));
                yield return Until(() => teammate.Rows.Count == 1, "the teammate to hear of the deletion");
                Undo.PerformUndo();
                yield return live.Drop();
                // An unsent edit outlives a deletion that was called off, and so does one of the same Component after it.
                Edit(GameObject.Find("Manager").GetComponent<TeamForgeComponentEditProbe>(), "title", property => property.stringValue = "Kept");
                yield return null;
                Undo.IncrementCurrentGroup();
                Undo.DestroyObjectImmediate(GameObject.Find("Manager"));
                yield return null;
                Undo.PerformUndo();
                yield return null;
                Edit(GameObject.Find("Manager").GetComponent<TeamForgeComponentEditProbe>(), "speed", property => property.floatValue = 7f);
                yield return live.Connect("ci-undone-deletion");
                yield return Until(() => teammate.Rows.Count == 2, "the Rock to be back");
                yield return Until(() => HasShared(manager.SceneId, manager.ObjectId, "title", "Kept") && HasShared(manager.SceneId, manager.ObjectId, "speed", "7"), "both edits");
                yield return Until(() => HasShared(manager.SceneId, manager.ObjectId, "target", "object:" + SharedRow(GameObject.Find("Rock"))?.ObjectId), "the reference to it");
                yield return live.UntilSameAsServer(GameObject.Find("Rock").scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // Where both moved an object while this Editor was away, its user is asked.
        private static bool IsPart(GameObject item) => PrefabUtility.IsPartOfPrefabInstance(item) && !PrefabUtility.IsOutermostPrefabInstanceRoot(item);

        private static IEnumerator UseTheirPlaces(UnityEngine.SceneManagement.Scene scene)
        {
            yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && !TeamForgeHierarchySyncService.HasPendingOperation, "everything to be sent");
            foreach (var transform in scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Transform>(true)).ToArray())
            {
                if (transform == null) continue;
                Selection.activeGameObject = transform.gameObject;
                if (!TeamForgeTransformSyncService.ActiveSelectionCanUseSharedTransform) continue;
                Debug.Log($"Both moved '{transform.name}'.");
                var isSettled = false;
                yield return Until(() => isSettled |= TeamForgeTransformSyncService.UseSharedTransformForActiveSelection(out _), "the teammate's place");
            }
            Selection.activeObject = null;
        }

        private static string WorkHere(UnityEngine.SceneManagement.Scene scene, System.Random random, int step, int seed, GameObject tower, ref int done)
        {
            var all = scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Transform>(true))
                .Where(transform => transform.gameObject.hideFlags != HideFlags.DontSave).Select(transform => transform.gameObject).ToArray();
            var kind = all.Length == 0 ? 0 : random.Next(seed > 100 ? 25 : 24);
            var target = all.Length == 0 ? null : all[random.Next(all.Length)];
            var other = all.Length == 0 ? null : all[random.Next(all.Length)];
            // What is selected is also dragged, and often deselected before that is shared.
            var hasDrags = seed > 300 && seed < 1000;
            if (hasDrags && step % 2 == 0) Selection.activeObject = null;
            done++;
            if (seed > 1000 && random.Next(12) == 0 && tower != null)
            {
                // Its file is no part of Undo.
                done--;
                return WorkOnThePrefab(all, random, step, tower);
            }
            if (tower != null && random.Next(4) == 0) return WorkOnPrefabsHere(all, target, random, step, tower);
            // Unity keeps the parts of an instance where they are.
            if (target != null && IsPart(target) && (kind == 6 || kind == 7 || kind == 8 || kind == 21)) kind = 10;
            if (kind == 21 && IsPart(other)) other = target;
            switch (kind)
            {
                case 0:
                case 1:
                case 2:
                    var made = new GameObject("Mine " + step);
                    if (target != null && random.Next(2) == 0) made.transform.SetParent(target.transform, false);
                    if (random.Next(3) == 0) made.AddComponent<TeamForgeComponentEditProbe>().speed = step;
                    Undo.RegisterCreatedObjectUndo(made, "Create");
                    return $"create '{made.name}' in '{made.transform.parent?.name}'";
                case 3:
                    var copy = UnityEngine.Object.Instantiate(target, target.transform.parent);
                    copy.name = target.name + " copy";
                    Undo.RegisterCreatedObjectUndo(copy, "Duplicate");
                    return $"copy '{target.name}'";
                case 4:
                case 5:
                    var gone = target.name;
                    Undo.DestroyObjectImmediate(target);
                    return $"delete '{gone}'";
                case 6:
                case 7:
                    if (other.transform.IsChildOf(target.transform)) other = null;
                    Undo.SetTransformParent(target.transform, other == null ? null : other.transform, "Move");
                    return $"put '{target.name}' in '{other?.name}'";
                case 8:
                    Undo.SetSiblingIndex(target.transform, random.Next(4), "Order");
                    return $"put '{target.name}' at {target.transform.GetSiblingIndex()}";
                case 9:
                case 10:
                    var before = target.name;
                    Undo.RecordObject(target, "Rename");
                    target.name = "Named " + step;
                    KeepOnInstance(target);
                    return $"rename '{before}' to '{target.name}'";
                case 11:
                    Undo.RecordObject(target, "Switch");
                    target.SetActive(!target.activeSelf);
                    KeepOnInstance(target);
                    return $"switch '{target.name}' to {target.activeSelf}";
                case 12:
                case 13:
                    Undo.RecordObject(target.transform, "Move");
                    target.transform.localPosition = new Vector3(step, random.Next(9), 0f);
                    KeepOnInstance(target.transform);
                    return $"move '{target.name}' to {target.transform.localPosition}";
                case 14:
                    if (target.TryGetComponent<TeamForgeComponentEditProbe>(out var old)) Undo.DestroyObjectImmediate(old);
                    else Undo.AddComponent<TeamForgeComponentEditProbe>(target);
                    return $"{(old is null ? "add to" : "take from")} '{target.name}' a Component";
                case 15:
                    var lamp = all.FirstOrDefault(item => item.GetComponent<TeamForgeComponentEditProbe>() != null);
                    if (lamp == null) return "nothing";
                    Edit(lamp.GetComponent<TeamForgeComponentEditProbe>(), "speed", property => property.floatValue = 1000f + step);
                    return $"set '{lamp.name}' to {1000 + step}";
                case 16:
                case 17:
                    done--;
                    Selection.activeGameObject = random.Next(3) == 0 ? null : target;
                    if (!hasDrags || Selection.activeGameObject == null) return $"select '{Selection.activeGameObject?.name}'";
                    done++;
                    Undo.RecordObject(target.transform, "Drag");
                    target.transform.localPosition = new Vector3(step, 5f, 0f);
                    KeepOnInstance(target.transform);
                    return $"select '{target.name}' and drag it to {step}";
                case 20:
                    var cube = ObjectFactory.CreatePrimitive(PrimitiveType.Cube);
                    cube.name = "Cube " + step;
                    if (random.Next(2) == 0) Undo.SetTransformParent(cube.transform, target.transform, "Create");
                    return $"create '{cube.name}' in '{cube.transform.parent?.name}'";
                case 21:
                    // As Create Empty Parent does.
                    if (other.transform.IsChildOf(target.transform) || target.transform.IsChildOf(other.transform)) other = null;
                    var group = new GameObject("Group " + step);
                    group.transform.SetParent(target.transform.parent, false);
                    group.transform.SetSiblingIndex(target.transform.GetSiblingIndex());
                    Undo.RegisterCreatedObjectUndo(group, "Group");
                    Undo.SetTransformParent(target.transform, group.transform, "Group");
                    if (other != null) Undo.SetTransformParent(other.transform, group.transform, "Group");
                    return $"put '{target.name}' and '{other?.name}' in a new '{group.name}'";
                case 22:
                    var some = Enumerable.Range(0, 3).Select(_ => all[random.Next(all.Length)]).Distinct().ToArray();
                    var names = string.Join("', '", some.Select(item => item.name));
                    foreach (var item in some) if (item != null) Undo.DestroyObjectImmediate(item);
                    return $"delete '{names}' together";
                case 23:
                    foreach (var item in all.OrderBy(_ => random.Next()).Take(4).ToArray())
                    {
                        Undo.RecordObject(item.transform, "Move together");
                        item.transform.localPosition += new Vector3(0f, 0f, step);
                        KeepOnInstance(item.transform);
                    }
                    return "move four together";
                case 24:
                    // What is new gets the identity it has in the file.
                    done--;
                    Assert.That(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(scene), Is.True);
                    return "save";
                default:
                    done--;
                    if (done == 0) return "nothing";
                    // What Undo puts back can name an object as a child that a teammate moved
                    // since. Unity leaves that one where it is, and says so as an error.
                    var ignores = _isSecondEditor || LogAssert.ignoreFailingMessages;
                    if (!ignores) LogAssert.ignoreFailingMessages = true;
                    if (kind == 19) Undo.PerformRedo();
                    else
                    {
                        done--;
                        Undo.PerformUndo();
                    }
                    if (!ignores) LogAssert.ignoreFailingMessages = false;
                    return kind == 19 ? "redo" : "undo";
            }
        }

        private static string WorkOnThePrefab(GameObject[] all, System.Random random, int step, GameObject tower)
        {
            var path = AssetDatabase.GetAssetPath(tower);
            // Unity puts no Prefab into itself.
            bool HoldsAnother(GameObject root) => root.GetComponentsInChildren<Transform>(true).Any(item => item.gameObject != root &&
                PrefabUtility.IsAnyPrefabInstanceRoot(item.gameObject) && AssetDatabase.GetDependencies(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(item.gameObject), true).Contains(path));
            var instance = all.Where(item => PrefabUtility.IsOutermostPrefabInstanceRoot(item) && !HoldsAnother(item)).OrderBy(_ => random.Next()).FirstOrDefault();
            if (instance != null && random.Next(3) == 0)
            {
                PrefabUtility.ApplyPrefabInstance(instance, InteractionMode.UserAction);
                return $"apply '{instance.name}' to its Prefab";
            }
            // As saving it in Prefab Mode does.
            var root = PrefabUtility.LoadPrefabContents(path);
            try
            {
                var part = root.GetComponentsInChildren<Transform>(true).OrderBy(_ => random.Next()).First().gameObject;
                var (name, what) = (part.name, part == root ? 0 : random.Next(4));
                if (what == 0) new GameObject("Extra " + step).transform.SetParent(part.transform, false);
                else if (what == 1) UnityEngine.Object.DestroyImmediate(part);
                else if (what == 2) part.name = "Part " + step;
                else part.transform.localPosition = new Vector3(0f, step, 0f);
                PrefabUtility.SaveAsPrefabAsset(root, path);
                return $"{new[] { "add a part to", "delete", "rename", "move" }[what]} '{name}' in the Prefab";
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
        }

        private static string WorkOnPrefabsHere(GameObject[] all, GameObject target, System.Random random, int step, GameObject tower)
        {
            var instances = all.Where(PrefabUtility.IsOutermostPrefabInstanceRoot).ToArray();
            var instance = instances.Length == 0 ? null : instances[random.Next(instances.Length)];
            switch (instance == null ? 0 : random.Next(6))
            {
                case 0:
                case 1:
                    var placed = (GameObject)PrefabUtility.InstantiatePrefab(tower);
                    placed.name = "Tower " + step;
                    if (target != null && random.Next(2) == 0) placed.transform.SetParent(target.transform, false);
                    // Changed before it is shared.
                    var hasParts = placed.transform.childCount != 0;
                    if (hasParts && step % 3 == 0) placed.transform.GetChild(0).localScale = new Vector3(2f, 1f, 1f);
                    if (hasParts && step % 4 == 0) placed.transform.GetChild(placed.transform.childCount - 1).gameObject.SetActive(false);
                    Undo.RegisterCreatedObjectUndo(placed, "Place");
                    return $"place '{placed.name}' in '{placed.transform.parent?.name}'";
                case 2:
                    PrefabUtility.UnpackPrefabInstance(instance, PrefabUnpackMode.OutermostRoot, InteractionMode.UserAction);
                    return $"unpack '{instance.name}'";
                case 3:
                    PrefabUtility.RevertPrefabInstance(instance, InteractionMode.UserAction);
                    return $"revert '{instance.name}'";
                default:
                    var parts = instance.GetComponentsInChildren<Transform>(true).Where(item => item.gameObject != instance).ToArray();
                    if (parts.Length == 0) return "nothing";
                    var part = parts[random.Next(parts.Length)].gameObject;
                    var name = part.name;
                    Undo.DestroyObjectImmediate(part);
                    return $"delete '{name}' of '{instance.name}'";
            }
        }

        private static string WorkThere(ProtocolTeammate teammate, string[] lamps, System.Random random, int step, GameObject tower)
        {
            var kind = random.Next(16);
            if (teammate.Rows.Count == 0) kind = 0;
            var ids = teammate.Rows.Keys.OrderBy(key => teammate.Rows[key].name, StringComparer.Ordinal).ThenBy(key => key, StringComparer.Ordinal).ToArray();
            var target = ids.Length == 0 ? string.Empty : ids[random.Next(ids.Length)];
            var other = ids.Length == 0 || random.Next(3) == 0 ? string.Empty : ids[random.Next(ids.Length)];
            string NameOf(string id) => teammate.Rows.TryGetValue(id, out var row) ? row.name : string.Empty;
            if (tower != null && random.Next(12) == 0)
            {
                teammate.Place("Their tower " + step, tower);
                return $"place 'Their tower {step}'";
            }
            // The rows of a saved instance do not say what is part of it, but the saved IDs do.
            string InstanceOf(string id) => id.StartsWith("GlobalObjectId", StringComparison.Ordinal) ? id.Substring(id.LastIndexOf('-') + 1) : "0";
            bool IsPart(string id) => teammate.Rows[id].prefabPart || (InstanceOf(id) != "0" && InstanceOf(id) == InstanceOf(teammate.Rows[id].parentObjectId));
            if ((kind == 5 || kind == 6) && target.Length != 0 && IsPart(target)) kind = 7;
            switch (kind)
            {
                case 0:
                case 1:
                case 2:
                    teammate.Create("Theirs " + step, other);
                    return $"create 'Theirs {step}' in '{NameOf(other)}'";
                case 3:
                case 4:
                    teammate.Delete(target);
                    return $"delete '{NameOf(target)}'";
                case 5:
                case 6:
                    for (var above = other; above.Length != 0 && teammate.Rows.TryGetValue(above, out var row); above = row.parentObjectId)
                        if (above == target) other = string.Empty;
                    teammate.Reparent(target, other);
                    return $"put '{NameOf(target)}' in '{NameOf(other)}'";
                case 7:
                case 8:
                    teammate.Rename(target, "Renamed " + step);
                    return $"rename '{NameOf(target)}' to 'Renamed {step}'";
                case 9:
                    var state = teammate.Rows[target].activeState == TeamForgeHierarchyState.Active ? TeamForgeHierarchyState.Inactive : TeamForgeHierarchyState.Active;
                    teammate.SetActive(target, state);
                    return $"switch '{NameOf(target)}' to {state}";
                case 10:
                case 11:
                    if (teammate.Selected.Contains(target)) return "nothing";
                    teammate.Move(target, new Vector3(-step, random.Next(9), 0f));
                    return $"move '{NameOf(target)}' to {-step}";
                case 12:
                case 13:
                    target = lamps[random.Next(lamps.Length)];
                    if (!teammate.Rows.ContainsKey(target)) return "nothing";
                    teammate.SetText(target, typeof(TeamForgeComponentEditProbe), "title", "step " + step);
                    return $"write 'step {step}' in '{NameOf(target)}'";
                default:
                    if (teammate.Selected.Count != 0)
                    {
                        target = teammate.Selected[0];
                        teammate.Selected.RemoveAt(0);
                        teammate.Deselect(target);
                        return $"deselect '{NameOf(target)}'";
                    }
                    teammate.Selected.Add(target);
                    teammate.Select(target);
                    return $"select '{NameOf(target)}'";
            }
        }
    }
}
