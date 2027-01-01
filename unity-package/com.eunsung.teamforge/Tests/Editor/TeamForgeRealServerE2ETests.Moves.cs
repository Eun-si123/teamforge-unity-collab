using System;
using System.Collections;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Moves that the selection does not tell about, or that are too many to lock together (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        // Now and then the second move was lost: it was noted just when the answer to the first one came.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatIsMovedAgainBeforeTheAnswerToItsLastMoveIsSharedToo([Values(false, true)] bool asBefore)
        {
            TeamForgeTransformSyncService.DiagAsBefore = asBefore;
            const int count = 12;
            using (var live = new SavedSceneSession(() => { for (var index = 0; index < count; index++) new GameObject("Stone " + index); }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-moved-again");
                yield return Until(() => teammate.Rows.Count == count && SharedRow(GameObject.Find("Stone 0")) != null, "the saved Scene to be shared");
                var stones = new GameObject[count];
                for (var index = 0; index < count; index++) stones[index] = GameObject.Find("Stone " + index);
                var ids = Array.ConvertAll(stones, stone => SharedRow(stone).ObjectId);
                for (var round = 1; round <= 10; round++)
                {
                    foreach (var height in new[] { 0.5f, 0f })
                        foreach (var stone in stones)
                        {
                            Undo.RecordObject(stone.transform, "Snap");
                            stone.transform.localPosition = new Vector3(round, height, 0f);
                            for (var end = EditorApplication.timeSinceStartup + 0.02; EditorApplication.timeSinceStartup < end;) yield return null;
                        }
                    yield return Until(() => Array.TrueForAll(ids, id => teammate.Rows[id].localPosition.x == round && teammate.Rows[id].localPosition.y == 0f), "the last move, round " + round);
                }
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatATooLargeSelectionOrAToolMovesIsSharedToo()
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
