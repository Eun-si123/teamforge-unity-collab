using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Moves that the selection does not tell about, or that are too many to lock together (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        // Put in a new group while this Editor was away, and moved again while that is being shared.
        [UnityTest]
        public IEnumerator RealServer_WhatIsMovedWhileItsNewPlaceIsBeingSharedEndsWhereItWasPut([Values(false, true)] bool selects)
        {
            const int count = 12;
            using (var live = new SavedSceneSession(() =>
            {
                for (var index = 0; index < count; index++) new GameObject("Pebble " + index);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-moved-in-new-group");
                var pebbles = new GameObject[count];
                for (var index = 0; index < count; index++) pebbles[index] = GameObject.Find("Pebble " + index);
                yield return Until(() => Array.TrueForAll(pebbles, pebble => SharedRow(pebble) != null) && teammate.Rows.Count == count, "the saved Scene to be shared");
                var ids = Array.ConvertAll(pebbles, pebble => SharedRow(pebble).ObjectId);
                void Move(int index, float z)
                {
                    Undo.RecordObject(pebbles[index].transform, "Move");
                    pebbles[index].transform.localPosition = new Vector3(index, 0f, z);
                    Undo.FlushUndoRecordObjects();
                }
                for (var round = 1; round <= 8; round++)
                {
                    for (var index = 0; index < count; index++) Move(index, round * 10f);
                    // Some of these are answered before the connection ends, some are not.
                    for (var end = EditorApplication.timeSinceStartup + round % 4 * 0.1; EditorApplication.timeSinceStartup < end;) yield return null;
                    yield return live.Drop();
                    var group = new GameObject("Group " + round);
                    Undo.RegisterCreatedObjectUndo(group, "Group");
                    foreach (var pebble in pebbles) Undo.SetTransformParent(pebble.transform, group.transform, "Group");
                    Undo.FlushUndoRecordObjects();
                    yield return null;
                    yield return live.Connect("ci-moved-in-new-group");
                    for (var step = 0; step < 2 * count; step++)
                    {
                        if (selects) Selection.activeGameObject = pebbles[step % count];
                        Move(step % count, round * 10f + 1f + step / count);
                        // Faster than anyone selects, and within what the server takes from one Editor.
                        for (var end = EditorApplication.timeSinceStartup + (selects ? 0.12 : 0.05); EditorApplication.timeSinceStartup < end;) yield return null;
                    }
                    Selection.activeObject = null;
                    string Left() => string.Join(", ", ids.Where((id, index) => Mathf.Abs(teammate.Rows[id].localPosition.z - round * 10f - 2f) > 0.01f)
                        .Select(id => $"{teammate.Rows[id].name} at {teammate.Rows[id].localPosition.z}"));
                    for (var end = EditorApplication.timeSinceStartup + 20; Left().Length != 0 && EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(Left(), Is.Empty, "round " + round);
                }
                yield return live.UntilSameAsServer(pebbles[0].scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // Undone while this Editor was away, or taken to another object before its lock came.
        [UnityTest]
        public IEnumerator RealServer_WhatIsUndoneWhileAwayOrDeselectedAtOnceCanBeMovedAfterwards()
        {
            using (var live = new SavedSceneSession(() => { new GameObject("Marble"); new GameObject("Shell"); }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-undone-while-away");
                var (marble, shell) = (GameObject.Find("Marble"), GameObject.Find("Shell"));
                yield return Until(() => SharedRow(marble) != null && SharedRow(shell) != null && teammate.Rows.Count == 2, "the saved Scene to be shared");
                var id = SharedRow(marble).ObjectId;
                var at = 0f;
                bool IsThere() => Mathf.Abs(teammate.Rows[id].localPosition.z - at) < 0.01f;
                void Move(float z)
                {
                    Undo.IncrementCurrentGroup();
                    Undo.RecordObject(marble.transform, "Move");
                    marble.transform.localPosition = new Vector3(0f, 0f, z);
                    Undo.FlushUndoRecordObjects();
                }
                // The connection ends before the move is sent, before its answer, and after that.
                foreach (var seconds in new[] { 0.0, 0.15, 0.25, 0.35, 0.5, 1.0 })
                {
                    Selection.activeGameObject = seconds > 0.3 ? marble : null;
                    Move(at + 5f);
                    for (var end = EditorApplication.timeSinceStartup + seconds; EditorApplication.timeSinceStartup < end;) yield return null;
                    yield return live.Drop();
                    Undo.PerformUndo();
                    Assert.That(marble.transform.localPosition.z, Is.EqualTo(at), $"undone after {seconds}");
                    yield return live.Connect("ci-undone-while-away");
                    yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && !TeamForgeTransformSyncService.HasMovesToSend && IsThere(), $"the undo after {seconds}");
                    Assert.That(marble.transform.localPosition.z, Is.EqualTo(at), $"back after {seconds}");
                    Move(++at);
                    yield return Until(IsThere, $"the next move after {seconds}");
                }
                for (var frames = 0; frames < 12; frames++)
                {
                    Selection.activeGameObject = marble;
                    yield return null;
                    Move(++at);
                    for (var frame = 0; frame < frames; frame++) yield return null;
                    Selection.activeGameObject = frames % 2 == 0 ? shell : null;
                    yield return Until(IsThere, $"the move of what was deselected after {frames} frames");
                }
                yield return Until(() => !TeamForgeTransformSyncService.HasMovesToSend && teammate.IsAnswered, "everything to be sent");
                yield return live.UntilSameAsServer(marble.scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // The Scene was opened again without saving, so only the draft still knows of the move.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_AMoveThatOnlyADraftKnowsOfIsSharedWithOneStep([Values(false, true)] bool takesIt)
        {
            using (var live = new SavedSceneSession(() => new GameObject("Marble"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-draft");
                yield return Until(() => SharedRow(GameObject.Find("Marble")) != null && teammate.Rows.Count == 1, "the saved Scene to be shared");
                var id = SharedRow(GameObject.Find("Marble")).ObjectId;
                bool IsThereAt(float z) => Mathf.Abs(teammate.Rows[id].localPosition.z - z) < 0.01f;
                void Move(float z)
                {
                    var marble = GameObject.Find("Marble").transform;
                    Undo.RecordObject(marble, "Move");
                    marble.localPosition = new Vector3(0f, 0f, z);
                    Undo.FlushUndoRecordObjects();
                }
                // It is said again when it happens again.
                foreach (var from in new[] { 0f, 10f })
                {
                    Selection.activeGameObject = GameObject.Find("Marble");
                    Move(from + 3f);
                    yield return Until(() => IsThereAt(from + 3f) && !TeamForgeTransformSyncService.HasMovesToSend && teammate.IsAnswered, "the first move");
                    // Nothing gets there any more, and this Editor does not know that yet.
                    live.Drop().MoveNext();
                    Move(from + 5f);
                    yield return Until(() => TeamForgeConnectionService.State != TeamForgeConnectionState.Connected, "the connection to be gone");
                    yield return live.LeaveAndReopen();
                    yield return live.Connect("ci-draft");
                    yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && !TeamForgeTransformSyncService.HasMovesToSend, "the Session");
                    Assert.That(IsThereAt(from + 3f) && GameObject.Find("Marble").transform.localPosition.z == from + 3f, Is.True);
                    if (!IsPackagedHost)
                    {
                        // No draft is kept of a Project that nobody published, and so nothing waits for a decision.
                        Assert.That(TeamForgeTransformSyncService.RecoveryRows().Any(row => row.objectId == id), Is.False);
                        Move(from + 2f);
                        yield return Until(() => IsThereAt(from + 2f), "the next move without a draft");
                        continue;
                    }
                    var draft = TeamForgeTransformSyncService.RecoveryRows().Single(row => row.objectId == id && row.needsReview);
                    Assert.That(draft.desired.LocalPosition.z, Is.EqualTo(from + 5f));

                    // Another move waits for the decision, and the window says so.
                    Move(from + 1f);
                    bool IsTold() => TeamForgeDifferences.Items.Any(item => item.key.StartsWith("draft of ", StringComparison.Ordinal));
                    yield return Until(IsTold, "the notice");
                    Assert.That(IsThereAt(from + 3f), Is.True);
                    // In another group that position would be another place.
                    if (!takesIt && from > 0f)
                    {
                        var box = new GameObject("Box");
                        box.transform.localPosition = new Vector3(5f, 0f, 0f);
                        Undo.RegisterCreatedObjectUndo(box, "Make");
                        yield return Until(() => SharedRow(box) != null, "the group");
                        Undo.SetTransformParent(GameObject.Find("Marble").transform, box.transform, "Group");
                        yield return Until(() => teammate.Rows[id].parentObjectId == SharedRow(box).ObjectId, "the object in it");
                        Assert.That(TeamForgeTransformSyncService.MoveToRecovery(draft.Key, out var reason), Is.False);
                        Assert.That(reason, Does.Not.StartWith("Wait for"));
                    }
                    var isDone = takesIt ? TeamForgeTransformSyncService.MoveToRecovery(draft.Key, out var error) : TeamForgeTransformSyncService.DiscardRecovery(draft.Key, out error);
                    Assert.That(isDone, Is.True, error);
                    Assert.That(IsTold(), Is.False);
                    if (!takesIt) Move(from + 2f);
                    yield return Until(() => IsThereAt(from + (takesIt ? 5f : 2f)), "the move");
                    yield return Until(() => !TeamForgeTransformSyncService.RecoveryRows().Any(row => row.objectId == id), "the answer, after which there is no draft of it");
                }
                yield return live.UntilSameAsServer(GameObject.Find("Marble").scene);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_WhatATooLargeSelectionOrAToolMovesIsSharedToo()
        {
            const int count = 150;
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Lamp");
                for (var index = 0; index < count; index++) new GameObject("Stone " + index);
            }))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-moves");
                var lamp = GameObject.Find("Lamp");
                yield return Until(() => teammate.Rows.Count == count + 1 && SharedRow(lamp) != null, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(lamp).SceneId;
                var stones = new GameObject[count];
                for (var index = 0; index < count; index++) stones[index] = GameObject.Find("Stone " + index);
                var ids = Array.ConvertAll(stones, stone => SharedRow(stone).ObjectId);

                // A drag that goes on while its poses are answered.
                Selection.activeGameObject = lamp;
                yield return Until(() => IsLocked(lamp), "the lock on what is dragged");
                for (var frame = 1; frame <= 60; frame++)
                {
                    lamp.transform.localPosition = new Vector3(frame * 0.25f, 0f, 0f);
                    yield return null;
                }
                yield return Until(() => teammate.Rows[SharedRow(lamp).ObjectId].localPosition.x == lamp.transform.localPosition.x, "where the drag ended");

                // An Editor tool moves what is not selected, or selects it in the same step.
                Selection.activeGameObject = lamp;
                yield return Until(() => IsLocked(lamp), "the lock on what is selected");
                Undo.RecordObject(stones[3].transform, "Snap");
                stones[3].transform.localPosition = new Vector3(3f, 0f, 0f);
                yield return Until(() => teammate.Rows[ids[3]].localPosition.x == 3f, "what the tool moved");
                Assert.That(IsLocked(lamp), Is.True);
                Undo.RecordObject(stones[4].transform, "Snap");
                stones[4].transform.localPosition = new Vector3(4f, 0f, 0f);
                Selection.activeGameObject = stones[4];
                yield return Until(() => teammate.Rows[ids[4]].localPosition.x == 4f, "what the tool moved and selected");

                Assert.That(count, Is.GreaterThan(TeamForgeTransformSyncService.MaximumTrackedSelection));
                Selection.objects = stones;
                yield return null;
                Undo.RecordObjects(Array.ConvertAll(stones, stone => (UnityEngine.Object)stone.transform), "Move");
                foreach (var stone in stones) stone.transform.localPosition += Vector3.up * 2f;
                int Shared() => Array.FindAll(stones, stone => SharedRow(stone).Transform.LocalPosition.y == 2f).Length;
                int Arrived() => Array.FindAll(ids, id => teammate.Rows[id].localPosition.y == 2f).Length;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (Shared() < count && watch.Elapsed.TotalSeconds < 60.0) yield return null;
                Debug.Log($"[Measured] {Shared()} of {count} objects of a large selection were shared after {watch.Elapsed.TotalSeconds:F1} s.");
                Assert.That(Shared(), Is.EqualTo(count));
                // Not timed: this teammate reads one message at a time.
                while (Arrived() < count && watch.Elapsed.TotalSeconds < 180.0) yield return null;
                Assert.That(Arrived(), Is.EqualTo(count));
                Assert.That(teammate.Rows[ids[3]].localPosition.x, Is.EqualTo(3f));

                // Nothing stays locked, and what the teammate moves then is not put back.
                yield return Until(() => !Array.Exists(stones, IsLocked), "their locks to end");
                teammate.Move(ids[5], new Vector3(5f, 6f, 7f));
                yield return Until(() => stones[5].transform.localPosition == new Vector3(5f, 6f, 7f), "the teammate's move");
                for (var frame = 0; frame < 60; frame++) yield return null;
                Assert.That(teammate.Rows[ids[5]].localPosition.x, Is.EqualTo(5f));
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_ADragOfManyObjectsGoesOnWhileItIsAnswered()
        {
            const int count = 100;
            using (var live = new SavedSceneSession(() =>
            {
                for (var index = 0; index < count; index++) new GameObject("Stone " + index);
            }))
            {
                // Nobody else: the teammate of these tests reads one message at a time.
                yield return live.Connect("ci-drag");
                var stones = new GameObject[count];
                for (var index = 0; index < count; index++) stones[index] = GameObject.Find("Stone " + index);
                yield return Until(() => Array.TrueForAll(stones, stone => SharedRow(stone) != null), "the saved Scene to be shared");
                Selection.objects = stones;
                yield return Until(() => Array.TrueForAll(stones, IsLocked), "the locks on what is dragged");
                var slowest = 0.0;
                var watch = new System.Diagnostics.Stopwatch();
                for (var frame = 1; frame <= 60; frame++)
                {
                    foreach (var stone in stones) stone.transform.localPosition = new Vector3(0f, 0f, frame * 0.25f);
                    watch.Restart();
                    yield return null;
                    slowest = Math.Max(slowest, watch.Elapsed.TotalMilliseconds);
                }
                Debug.Log($"[Measured] The slowest frame of a drag of {count} objects took {slowest:F0} ms.");
                yield return Until(() => Array.TrueForAll(stones, stone => SharedRow(stone).Transform.LocalPosition.z == 15f), "where the drag ended");
                Selection.activeObject = null;
                yield return Until(() => !Array.Exists(stones, IsLocked), "the locks to end");
            }
        }
    }
}
