using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // The connection drops for a moment while both go on (#1143). The Scene is
    // not saved, as it hardly ever is at such a moment.
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        public IEnumerator RealServer_AfterAShortDropBothHaveWhatEachDidMeanwhile()
        {
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Lamp", typeof(TeamForgeComponentEditProbe));
                foreach (var name in new[] { "Shelf", "Crate", "Box", "Old", "Bench", "Door", "Stool", "Chair" }) new GameObject(name);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-drop-a");
                var lamp = GameObject.Find("Lamp");
                var shelf = GameObject.Find("Shelf");
                var crate = GameObject.Find("Crate");
                var box = GameObject.Find("Box");
                var old = GameObject.Find("Old");
                var bench = GameObject.Find("Bench");
                var door = GameObject.Find("Door");
                var stool = GameObject.Find("Stool");
                var chair = GameObject.Find("Chair");
                yield return Until(() => SharedRow(door) != null && teammate.Rows.Count == 9, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(lamp).SceneId;
                string IdOf(GameObject target) => SharedRow(target).ObjectId;
                var ids = new { Lamp = IdOf(lamp), Shelf = IdOf(shelf), Crate = IdOf(crate), Box = IdOf(box), Old = IdOf(old), Bench = IdOf(bench) };
                var stoolId = IdOf(stool);
                var chairId = IdOf(chair);
                var earlier = new GameObject("Mine earlier");
                Undo.RegisterCreatedObjectUndo(earlier, "Create");
                yield return Until(() => SharedRow(earlier) != null, "a new object to be shared");
                Assert.That(lamp.scene.isDirty, Is.True);

                // On its way when the connection goes.
                var inFlight = new GameObject("Mine in flight");
                Undo.RegisterCreatedObjectUndo(inFlight, "Create");
                yield return null;
                yield return null;
                yield return live.Drop();

                teammate.Rename(ids.Shelf, "Tall shelf");
                teammate.Move(ids.Bench, new Vector3(4f, 0f, 1f));
                var theirs = teammate.Create("Theirs", ids.Shelf);
                teammate.Delete(ids.Old);
                teammate.Select(stoolId);
                teammate.Select(chairId);
                teammate.SetText(ids.Lamp, typeof(TeamForgeComponentEditProbe), "title", "theirs");
                crate.name = "Crate of mine";
                door.SetActive(false);
                Undo.DestroyObjectImmediate(box);
                lamp.transform.localPosition = new Vector3(0f, 3f, 0f);
                stool.transform.localPosition = new Vector3(5f, 0f, 0f);
                chair.transform.localPosition = new Vector3(6f, 0f, 0f);
                Selection.activeGameObject = chair;
                var offline = new GameObject("Mine offline");
                Undo.RegisterCreatedObjectUndo(offline, "Create");
                offline.transform.SetParent(earlier.transform, false);
                yield return Until(() => teammate.IsAnswered, "the teammate's edits");

                yield return live.Connect("ci-drop-a");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "the Hierarchy to be back");
                // The teammate has the Stool and the Chair selected, and only they wait.
                yield return Until(() => PositionOf(teammate.Rows[ids.Lamp]) == new Vector3(0f, 3f, 0f), "the Lamp to be moved for the teammate");
                Assert.That(stool.transform.localPosition, Is.EqualTo(new Vector3(5f, 0f, 0f)));
                Assert.That(chair.transform.localPosition, Is.EqualTo(new Vector3(6f, 0f, 0f)));
                teammate.Deselect(stoolId);
                teammate.Deselect(chairId);
                yield return live.UntilSameAsServer(lamp.scene);
                Assert.That(PositionOf(teammate.Rows[stoolId]), Is.EqualTo(new Vector3(5f, 0f, 0f)));
                Assert.That(PositionOf(teammate.Rows[chairId]), Is.EqualTo(new Vector3(6f, 0f, 0f)));
                Selection.activeObject = null;
                Assert.That(teammate.Refusals, Is.Empty);
                Assert.That(shelf.name, Is.EqualTo("Tall shelf"));
                Assert.That(shelf.transform.childCount, Is.EqualTo(1));
                Assert.That(bench.transform.localPosition, Is.EqualTo(new Vector3(4f, 0f, 1f)));
                Assert.That(old == null, Is.True);
                Assert.That(teammate.Rows[theirs].parentObjectId, Is.EqualTo(ids.Shelf));
                Assert.That(teammate.Rows[ids.Crate].name, Is.EqualTo("Crate of mine"));
                Assert.That(teammate.Rows.ContainsKey(ids.Box), Is.False);
                Assert.That(SharedRow(door).ActiveState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                Assert.That(PositionOf(teammate.Rows[ids.Lamp]), Is.EqualTo(new Vector3(0f, 3f, 0f)));
                Assert.That(lamp.GetComponent<TeamForgeComponentEditProbe>().title, Is.EqualTo("theirs"));
                // Lamp, Shelf, Crate, Bench, Door, Stool, Chair, Theirs and three of mine.
                Assert.That(teammate.Rows.Count, Is.EqualTo(11));
                Assert.That(offline.transform.parent, Is.EqualTo(earlier.transform));
            }
        }

        // As after a long import, with more messages waiting than it can take.
        // Whatever it was that did not fit together: nothing of either is lost, and nobody has to do anything.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_AStopOfTheHierarchyEndsByItself()
        {
            using (var live = new SavedSceneSession(() =>
            {
                foreach (var name in new[] { "Shelf", "Crate", "Old" }) new GameObject(name);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-stop");
                var (shelf, crate, old) = (GameObject.Find("Shelf"), GameObject.Find("Crate"), GameObject.Find("Old"));
                yield return Until(() => SharedRow(old) != null && teammate.Rows.Count == 3, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(shelf).SceneId;
                var (shelfId, crateId, oldId) = (SharedRow(shelf).ObjectId, SharedRow(crate).ObjectId, SharedRow(old).ObjectId);
                var connection = TeamForgeConnectionService.ConnectionId;

                Pause.Invoke(null, new object[] { "This is a test.", true });
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady || TeamForgeHierarchySyncService.IsStopped, Is.False);
                crate.name = "Crate of mine";
                var made = new GameObject("Mine");
                Undo.RegisterCreatedObjectUndo(made, "Create");
                teammate.Rename(shelfId, "Tall shelf");
                teammate.Delete(oldId);
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && TeamForgeConnectionService.ConnectionId != connection, "the Editor to join again");
                yield return Until(() => shelf.name == "Tall shelf" && old == null && SharedRow(made) != null &&
                    teammate.Rows.TryGetValue(crateId, out var row) && row.name == "Crate of mine", "what both did");
                Assert.That(teammate.Rows.Count, Is.EqualTo(3));
                Assert.That(teammate.Refusals, Is.Empty);

                // The user asks for it when it no longer goes on by itself.
                for (var count = 0; count < 3; count++) Rejoins.Enqueue(EditorApplication.timeSinceStartup);
                Pause.Invoke(null, new object[] { "This is a test.", true });
                Assert.That(TeamForgeHierarchySyncService.IsStopped, Is.True);
                crate.name = "Crate again";
                TeamForgeHierarchySyncService.RejoinNow();
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && teammate.Rows[crateId].name == "Crate again", "the Editor to go on when asked");
                Assert.That(TeamForgeHierarchySyncService.IsStopped, Is.False);
            }
        }

        // Whatever it is that no one thought of. One change that cannot be made here does not end the work together.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_AnErrorWhileATeammatesChangeIsMadeDoesNotEndTheSession()
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var received = typeof(TeamForgeConnectionService).GetField("HierarchyMessageReceived", flags);
            var recoveries = (Queue<double>)typeof(TeamForgeConnectionService).GetField("Recoveries", flags).GetValue(null);
            var before = (Action<string, string>)received.GetValue(null);
            var fails = false;
            Action<string, string> failing = (type, _) =>
            {
                if (!fails || type != "hierarchy_applied") return;
                fails = false;
                throw new InvalidOperationException("This is a test.");
            };
            using (var live = new SavedSceneSession(() =>
            {
                foreach (var name in new[] { "Shelf", "Crate" }) new GameObject(name);
            }))
            {
                try
                {
                    recoveries.Clear();
                    received.SetValue(null, failing + before);
                    var teammate = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-error");
                    var (shelf, crate) = (GameObject.Find("Shelf"), GameObject.Find("Crate"));
                    yield return Until(() => SharedRow(crate) != null && teammate.Rows.Count == 2, "the saved Scene to be shared");
                    teammate.SceneId = SharedRow(shelf).SceneId;
                    var (shelfId, crateId) = (SharedRow(shelf).ObjectId, SharedRow(crate).ObjectId);
                    for (var time = 1; time <= 3; time++)
                    {
                        var connection = TeamForgeConnectionService.ConnectionId;
                        LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("InvalidOperationException"));
                        fails = true;
                        teammate.Rename(shelfId, $"Shelf {time}");
                        yield return Until(() => !fails, "the error");
                        crate.name = $"Crate {time}";
                        yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && TeamForgeConnectionService.ConnectionId != connection &&
                            shelf.name == $"Shelf {time}" && teammate.Rows[crateId].name == crate.name, $"what both did, time {time}");
                    }
                    Assert.That(teammate.Rows.Count, Is.EqualTo(2));
                    Assert.That(teammate.Refusals, Is.Empty);

                    // Nor does one in what is done for this user all the time.
                    var last = TeamForgeConnectionService.ConnectionId;
                    var service = typeof(TeamForgeHierarchySyncService);
                    var kept = (System.Collections.IDictionary)service.GetField("KeptValuesByKey", flags).GetValue(null);
                    LogAssert.Expect(LogType.Exception, new System.Text.RegularExpressions.Regex("NullReferenceException"));
                    kept.Add("a test", null);
                    service.GetField("_projectAssetsChanged", flags).SetValue(null, true);
                    yield return Until(() => !TeamForgeHierarchySyncService.SnapshotReady, "the other error");
                    kept.Remove("a test");
                    crate.name = "Crate of mine";
                    yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && TeamForgeConnectionService.ConnectionId != last &&
                        teammate.Rows[crateId].name == crate.name, "the Editor to go on");

                    // When it only comes up again, the user is told.
                    LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("InvalidOperationException"));
                    fails = true;
                    teammate.Rename(shelfId, "Shelf again");
                    yield return Until(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Faulted, "the Editor to stop");
                    Assert.That(TeamForgeQuickStartUtility.FriendlyConnectionError(TeamForgeConnectionService.LastError, true), Does.Contain("다시 연결"));
                }
                finally
                {
                    received.SetValue(null, before);
                    recoveries.Clear();
                }
            }
        }

        // Its file is older than what was shared, which is no deletion made here.
        [UnityTest]
        public IEnumerator RealServer_AStoppedSceneOpenedAgainTakesNothingFromTeammates()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Crate"), delayMilliseconds: 1))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-stop-open");
                yield return Until(() => SharedRow(GameObject.Find("Crate")) != null && teammate.Rows.Count == 1, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Crate")).SceneId;
                var crateId = teammate.Rows.Keys.Single();
                var lampId = teammate.Create("Lamp", string.Empty);
                teammate.Rename(crateId, "Box");
                yield return Until(() => GameObject.Find("Lamp") != null && GameObject.Find("Box") != null, "what the teammate did");
                var connection = TeamForgeConnectionService.ConnectionId;

                Pause.Invoke(null, new object[] { "This is a test.", true });
                EditorSceneManager.OpenScene(SceneManager.GetActiveScene().path, OpenSceneMode.Single);
                Assert.That(GameObject.Find("Lamp"), Is.Null);
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && TeamForgeConnectionService.ConnectionId != connection, "the Editor to join again");
                yield return Until(() => GameObject.Find("Lamp") != null && GameObject.Find("Box") != null, "the Session's Scene");
                for (var end = EditorApplication.timeSinceStartup + 3; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Rows.Keys, Is.EquivalentTo(new[] { crateId, lampId }));
                Assert.That(teammate.Rows[crateId].name, Is.EqualTo("Box"));
            }
        }

        // One look serves many changes of this user, and does not have what arrived after it.
        [UnityTest]
        public IEnumerator RealServer_ATeammatesObjectsStayWhileThisUserMakesMany()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 40))
            {
                TeamForgeHierarchySyncService.LargeSceneObjects = 0;
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-many");
                yield return Until(() => SharedRow(GameObject.Find("Ground")) != null && teammate.Rows.Count == 1, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(GameObject.Find("Ground")).SceneId;
                var theirs = new List<string>();
                for (var round = 0; round < 12; round++)
                {
                    for (var index = 0; index < 40; index++) Undo.RegisterCreatedObjectUndo(new GameObject($"Mine {round} {index}"), "Create");
                    for (var count = 0; count < 3; count++)
                    {
                        theirs.Add(teammate.Create($"Theirs {theirs.Count}", string.Empty));
                        for (var end = EditorApplication.timeSinceStartup + 0.07; EditorApplication.timeSinceStartup < end;) yield return null;
                    }
                }
                yield return Until(() => teammate.Rows.Count == 1 + 12 * 40 + theirs.Count, "everything of both");
                Assert.That(theirs.Where(id => !teammate.Rows.ContainsKey(id)), Is.Empty);
                for (var index = 0; index < theirs.Count; index++)
                    Assert.That(SharedRow(GameObject.Find("Theirs " + index))?.ObjectId, Is.EqualTo(theirs[index]));
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        private static readonly System.Reflection.MethodInfo Pause = typeof(TeamForgeHierarchySyncService).GetMethod("PauseHierarchyRecovery",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);

        private static Queue<double> Rejoins => (Queue<double>)typeof(TeamForgeHierarchySyncService).GetField("RejoinsAfterPause",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);

        // Not over and over, and not when the Scene is another one now.
        [Test]
        [Category("Trial")] public void AStopThatComesBackIsToldToTheUser([Values(true, false)] bool canRejoin)
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var type = typeof(TeamForgeHierarchySyncService);
            var rejoins = Rejoins;
            var (blocked, at, final) = (type.GetField("_recoveryBlocked", flags), type.GetField("_rejoinAfterPauseAt", flags), type.GetField("_isPauseFinal", flags));
            void Reset()
            {
                rejoins.Clear();
                blocked.SetValue(null, false);
                at.SetValue(null, 0d);
                final.SetValue(null, false);
                type.GetMethod("SetStopped", flags).Invoke(null, new object[] { false });
            }
            Reset();
            try
            {
                if (canRejoin)
                {
                    Pause.Invoke(null, new object[] { "This is a test.", true });
                    Assert.That((double)at.GetValue(null), Is.GreaterThan(0d));
                    Assert.That(TeamForgeHierarchySyncService.IsStopped, Is.False);
                    blocked.SetValue(null, false);
                    for (var count = 0; count < 3; count++) rejoins.Enqueue(EditorApplication.timeSinceStartup);
                }
                Pause.Invoke(null, new object[] { "This is a test.", canRejoin });
                Assert.That((double)at.GetValue(null), Is.EqualTo(0d));
                Assert.That(TeamForgeHierarchySyncService.IsStopped, Is.True);
                Assert.That(TeamForgeHierarchySyncService.WhyStopped(true), Does.Contain("다시 연결"));
            }
            finally { Reset(); }
        }

        [UnityTest]
        public IEnumerator RealServer_AnEditorThatWasBusyForLongComesBackByItself()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Crate")))
            {
                yield return live.JoinTeammate();
                yield return live.Connect("ci-busy");
                var crate = GameObject.Find("Crate");
                yield return Until(() => SharedRow(crate) != null, "the saved Scene to be shared");
                var connection = TeamForgeConnectionService.ConnectionId;
                live.Teammate.SceneId = SharedRow(crate).SceneId;
                crate.name = "Box";
                typeof(TeamForgeConnectionService).GetField("_mainThreadQueueOverflowed",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).SetValue(null, 1);
                yield return Until(() => TeamForgeConnectionService.State != TeamForgeConnectionState.Connected, "the connection to end");
                yield return Until(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Connected &&
                    TeamForgeConnectionService.ConnectionId != connection, "it to connect again");
                yield return Until(() => SharedRow(crate) is { } row && live.Teammate.Rows[row.ObjectId].name == "Box", "what was not sent yet");
                Assert.That(live.Teammate.Refusals, Is.Empty);
            }
        }

        // Both changed the same thing meanwhile: the Session's stays, and the
        // Hierarchy goes on.
        [UnityTest]
        public IEnumerator RealServer_AfterAShortDropTheSessionKeepsWhatBothChanged()
        {
            using (var live = new SavedSceneSession(() =>
            {
                foreach (var name in new[] { "Left", "Right", "Sign", "Stone", "Vase" }) new GameObject(name);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-drop-b");
                var left = GameObject.Find("Left");
                var right = GameObject.Find("Right");
                var sign = GameObject.Find("Sign");
                var stone = GameObject.Find("Stone");
                var vase = GameObject.Find("Vase");
                yield return Until(() => SharedRow(stone) != null && teammate.Rows.Count == 5, "the saved Scene to be shared");
                teammate.SceneId = SharedRow(left).SceneId;
                var vaseId = SharedRow(vase).ObjectId;
                var leftId = SharedRow(left).ObjectId;
                var rightId = SharedRow(right).ObjectId;
                var signId = SharedRow(sign).ObjectId;
                var stoneId = SharedRow(stone).ObjectId;
                var basket = new GameObject("Basket");
                Undo.RegisterCreatedObjectUndo(basket, "Create");
                yield return Until(() => SharedRow(basket) != null, "a new object to be shared");
                var basketId = SharedRow(basket).ObjectId;

                yield return live.Drop();
                teammate.Rename(signId, "Their sign");
                teammate.Reparent(rightId, leftId);
                teammate.Create("Apple", basketId);
                teammate.Move(stoneId, new Vector3(1f, 0f, 0f));
                teammate.Move(vaseId, new Vector3(2f, 0f, 0f));
                sign.name = "My sign";
                Undo.SetTransformParent(left.transform, right.transform, "Move");
                Undo.DestroyObjectImmediate(basket);
                stone.transform.localPosition = new Vector3(0f, 0f, 9f);
                vase.transform.localPosition = new Vector3(0f, 0f, 8f);
                yield return Until(() => teammate.IsAnswered, "the teammate's edits");

                yield return live.Connect("ci-drop-b");
                yield return Until(() => TeamForgeTransformSyncService.SnapshotConflictCount == 2, "the questions about the Stone and the Vase");
                // Whoever puts it somewhere else decides that.
                Undo.SetTransformParent(vase.transform, sign.transform, "Move");
                yield return Until(() => teammate.Rows[vaseId].parentObjectId == signId && TeamForgeTransformSyncService.SnapshotConflictCount == 1, "the Vase to be shared");
                Assert.That(teammate.Rows[vaseId].localPosition.z, Is.EqualTo(8f));
                Assert.That(stone.transform.localPosition, Is.EqualTo(new Vector3(0f, 0f, 9f)));
                Selection.activeGameObject = stone;
                Assert.That(TeamForgeTransformSyncService.UseSharedTransformForActiveSelection(out var message), Is.True, message);
                Selection.activeObject = null;
                yield return live.UntilSameAsServer(left.scene);
                Assert.That(teammate.Refusals, Is.Empty);
                Assert.That(sign.name, Is.EqualTo("Their sign"));
                Assert.That(right.transform.parent, Is.EqualTo(left.transform));
                Assert.That(basket == null && GameObject.Find("Basket") == null, Is.True);
                Assert.That(GameObject.Find("Apple").transform.parent, Is.Null);
                Assert.That(stone.transform.localPosition, Is.EqualTo(new Vector3(1f, 0f, 0f)));
                Assert.That(vase.transform.localPosition, Is.EqualTo(new Vector3(0f, 0f, 8f)));
                Assert.That(teammate.Rows.Count, Is.EqualTo(6));
            }
        }

        // Only this Editor changed it, twice. The Session has the first one, and nobody said so here.
        [UnityTest]
        public IEnumerator RealServer_WhatIsChangedAgainAfterItsAnswerWasLostIsShared()
        {
            using (var live = new SavedSceneSession(() =>
            {
                foreach (var name in new[] { "Rock", "Shelf", "Crate" }) new GameObject(name);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-changed-twice");
                yield return Until(() => SharedRow(GameObject.Find("Crate")) != null && TeamForgeAssetEditService.IsReady, "the saved Scene to be shared");
                var rock = GameObject.Find("Rock");
                var id = SharedRow(rock).ObjectId;
                var (shelf, crate) = (GameObject.Find("Shelf").transform, GameObject.Find("Crate").transform);
                var (shelfId, crateId) = (SharedRow(shelf.gameObject).ObjectId, SharedRow(crate.gameObject).ObjectId);
                IEnumerator Twice(string what, Action first, Func<bool> hasFirst, Action second, Func<bool> hasSecond)
                {
                    live.LosesAnswers = true;
                    first();
                    Undo.FlushUndoRecordObjects();
                    yield return Until(hasFirst, "the first " + what);
                    yield return live.Drop();
                    live.LosesAnswers = false;
                    second();
                    Undo.FlushUndoRecordObjects();
                    yield return live.Connect("ci-changed-twice");
                    yield return Until(hasSecond, "the second " + what);
                    yield return live.UntilSameAsServer(rock.scene);
                    for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                }

                yield return Twice("name", () => rock.name = "Stone", () => teammate.Rows[id].name == "Stone", () => rock.name = "Boulder", () => teammate.Rows[id].name == "Boulder");
                Assert.That(rock.name, Is.EqualTo("Boulder"));
                yield return Twice("parent", () => Undo.SetTransformParent(rock.transform, shelf, "Put"), () => teammate.Rows[id].parentObjectId == shelfId,
                    () => Undo.SetTransformParent(rock.transform, crate, "Put"), () => teammate.Rows[id].parentObjectId == crateId);
                yield return Twice("tag", () => rock.tag = "Player", () => teammate.Rows[id].tag == "Player", () => rock.tag = "Finish", () => teammate.Rows[id].tag == "Finish");
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }


        // Someone looks into another Scene for a while. With the packaged Host,
        // the first one has the Colliders that a Session can share apart.
        [UnityTest]
        public IEnumerator RealServer_ASceneThatIsOpenedAgainGoesOnBeingShared()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Crate", typeof(BoxCollider)), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-reopen");
                if (IsPackagedHost) yield return PackagedProject.JoinColliders();
                GameObject Crate() => SceneManager.GetActiveScene().GetRootGameObjects()[0];
                var path = Crate().scene.path;
                yield return Until(() => SharedRow(Crate()) != null, "the saved Scene to be shared");
                var id = SharedRow(Crate()).ObjectId;
                teammate.SceneId = SharedRow(Crate()).SceneId;
                IEnumerator Rename(string name)
                {
                    Crate().name = name;
                    yield return Until(() => teammate.Rows[id].name == name, name);
                    if (IsPackagedHost) yield return Until(() => TeamForgeColliderSyncService.Ready, "its Colliders after " + name);
                    Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.Zero);
                }
                IEnumerator Open()
                {
                    EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                    // It can join once more for that, when the file was written down in the middle of a change.
                    yield return Until(() => TeamForgeHierarchySyncService.ReopenedScenesAwaitingReconcile == 0 && TeamForgeHierarchySyncService.SnapshotReady, "the Scene to be read again");
                }

                // Left without saving.
                yield return Rename("Box");
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                yield return Open();
                Assert.That(Crate().name, Is.EqualTo("Box"));
                yield return Rename("Chest");

                // Saved, and a teammate goes on in it meanwhile.
                Assert.That(EditorSceneManager.SaveScene(Crate().scene), Is.True);
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                teammate.Rename(id, "Barrel");
                teammate.Move(id, new Vector3(3f, 0f, 1f));
                yield return Until(() => teammate.Rows[id].name == "Barrel" && teammate.Rows[id].localPosition.x == 3f && teammate.IsAnswered, "what the teammate did");
                yield return Open();
                // The teammate hears of it on another connection, so it can be a moment earlier than here.
                yield return Until(() => Crate().name == "Barrel" && Crate().transform.localPosition.x == 3f, "what the teammate did, in the Scene");
                yield return Until(() => !TeamForgeAuthorityView.Current.Locks.TryGet(teammate.SceneId, id, out _), "the teammate to let go of it");
                yield return Rename("Trunk");

                // Saved, and changed again as soon as it is open.
                Assert.That(EditorSceneManager.SaveScene(Crate().scene), Is.True);
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                yield return Open();
                yield return Rename("Case");

                // The file gets another name while it is open, and its own again while it is not.
                var file = Path.GetFileNameWithoutExtension(path);
                void NameFile(string name)
                {
                    Assert.That(AssetDatabase.RenameAsset(path, name), Is.Empty);
                    path = AssetDatabase.GUIDToAssetPath(teammate.SceneId);
                }
                NameFile("Yard " + Guid.NewGuid().ToString("N"));
                Assert.That(Crate().scene.path, Is.EqualTo(path));
                yield return Rename("Bin");
                Assert.That(EditorSceneManager.SaveScene(Crate().scene), Is.True);
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                yield return Open();
                yield return Rename("Basket");
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                NameFile(file);
                yield return Open();
                // Its file still has the name before, and both are brought together first.
                yield return Until(() => Crate().name == "Basket" && TeamForgeHierarchySyncService.SnapshotReady, "the name that everyone has");
                yield return Rename("Tub");
                Assert.That(teammate.Rows, Has.Count.EqualTo(1));
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // As for one that this Editor never had open: nothing says that its file is older.
        [UnityTest]
        public IEnumerator RealServer_WhatTeammatesMovedStaysWhenTheConnectionEndsAsTheSceneIsOpened()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Crate")))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-opened-and-lost");
                var crate = GameObject.Find("Crate");
                var path = crate.scene.path;
                yield return Until(() => SharedRow(crate) != null && teammate.Rows.Count == 1, "the saved Scene to be shared");
                var id = SharedRow(crate).ObjectId;
                teammate.SceneId = SharedRow(crate).SceneId;
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                File.Delete($"Library/TeamForge/saved-scenes/{teammate.SceneId}.json");
                teammate.Move(id, new Vector3(3f, 0f, 1f));
                yield return Until(() => teammate.Rows[id].localPosition.x == 3f && teammate.IsAnswered, "the teammate's move");

                EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                yield return live.Leave();
                yield return live.Connect("ci-opened-and-lost");
                yield return Until(() => GameObject.Find("Crate").transform.localPosition.x == 3f, "what the teammate did, in the Scene");
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Rows[id].localPosition.x, Is.EqualTo(3f));
                yield return live.UntilSameAsServer(GameObject.Find("Crate").scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // Without a domain reload the connection stays, but the Scene that is
        // open meanwhile is thrown away.
        [UnityTest]
        public IEnumerator RealServer_WhatATeammateDoesDuringPlayModeIsThereAfterwards()
        {
            using (var live = new SavedSceneSession(() =>
            {
                foreach (var name in new[] { "Shelf", "Crate", "Old", "Table" }) new GameObject(name);
            }))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-play");
                yield return Until(() => SharedRow(GameObject.Find("Table")) != null && teammate.Rows.Count == 4, "the saved Scene to be shared");
                string IdOf(string name) => SharedRow(GameObject.Find(name)).ObjectId;
                teammate.SceneId = SharedRow(GameObject.Find("Shelf")).SceneId;
                var shelf = IdOf("Shelf");
                var crate = IdOf("Crate");
                var old = IdOf("Old");
                var table = IdOf("Table");
                EditorSettings.enterPlayModeOptionsEnabled = true;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;

                yield return new EnterPlayMode(false);
                teammate.Rename(crate, "Big crate");
                var theirs = teammate.Create("Theirs", shelf);
                teammate.Delete(old);
                yield return Until(() => teammate.IsAnswered, "the teammate's edits");
                teammate.Reparent(table, shelf);
                teammate.Rename(crate, "Bigger crate");
                teammate.Move(crate, new Vector3(0f, 2f, 0f));
                yield return Until(() => teammate.IsAnswered, "the teammate's later edits");
                var played = Application.isPlaying && GameObject.Find("Old") != null && GameObject.Find("Crate") != null && GameObject.Find("Theirs") == null;
                yield return new ExitPlayMode();
                Assert.That(played, Is.True, "A running game is left alone.");
                yield return Until(() => GameObject.Find("Shelf/Theirs") != null && GameObject.Find("Shelf/Table") != null &&
                    GameObject.Find("Bigger crate") != null && GameObject.Find("Old") == null, "what the teammate did during Play Mode");
                yield return live.UntilSameAsServer(GameObject.Find("Shelf").scene);
                Assert.That(teammate.Rows.Keys, Is.EquivalentTo(new[] { shelf, crate, table, theirs }));

                // Nobody does anything, and no file has these.
                var mine = new GameObject("Mine");
                Undo.RegisterCreatedObjectUndo(mine, "Create");
                yield return Until(() => SharedRow(mine) != null, "a new object to be shared");
                var ids = new[] { shelf, crate, table, theirs, IdOf("Mine") };
                yield return new EnterPlayMode(false);
                GameObject.Find("Mine").name = "Only in Play Mode";
                yield return null;
                yield return new ExitPlayMode();
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && GameObject.Find("Mine") != null, "the Scene to be back");
                GameObject.Find("Mine").name = "Mine after";
                yield return Until(() => teammate.Rows.TryGetValue(ids[4], out var row) && row.name == "Mine after", "an edit after Play Mode");
                yield return live.UntilSameAsServer(GameObject.Find("Shelf").scene);
                Assert.That(teammate.Rows.Keys, Is.EquivalentTo(ids), "They are still the same objects.");
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // Play Mode replaces the objects on which these edits were noted.
        [UnityTest]
        public IEnumerator RealServer_WhatWasChangedWithoutAConnectionBeforePlayModeIsShared()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Lamp", typeof(TeamForgeComponentEditProbe))))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-before-play");
                yield return Until(() => SharedRow(GameObject.Find("Lamp")) != null, "the saved Scene to be shared");
                var made = new GameObject("Made");
                Undo.RegisterCreatedObjectUndo(made, "Create");
                yield return Until(() => teammate.Rows.Count == 2 && SharedRow(made) != null, "a new object to be shared");
                yield return live.Leave();
                Edit(GameObject.Find("Lamp").GetComponent<TeamForgeComponentEditProbe>(), "title", property => property.stringValue = "Before");
                foreach (var name in new[] { "Lamp", "Made" }) Undo.AddComponent<Rigidbody>(GameObject.Find(name));
                yield return null;
                EditorSettings.enterPlayModeOptionsEnabled = true;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
                yield return new EnterPlayMode(false);
                yield return null;
                yield return new ExitPlayMode();
                Edit(GameObject.Find("Lamp").GetComponent<TeamForgeComponentEditProbe>(), "speed", property => property.floatValue = 7f);
                yield return null;
                yield return live.Connect("ci-before-play");
                bool HasBody(string name) => SharedRow(GameObject.Find(name))?.ComponentEdits is { } edits && Array.Exists(edits, edit => edit.type.StartsWith("UnityEngine.Rigidbody,"));
                yield return Until(() => HasBody("Lamp") && HasBody("Made"), "the Components from before Play Mode");
                var lamp = SharedRow(GameObject.Find("Lamp"));
                yield return Until(() => HasShared(lamp.SceneId, lamp.ObjectId, "title", "Before") && HasShared(lamp.SceneId, lamp.ObjectId, "speed", "7"), "the values");
                yield return live.UntilSameAsServer(GameObject.Find("Lamp").scene);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // Delete and then Undo, as everyone does. The objects are saved in the
        // Scene, which still knows them by the identity that was deleted.
        [UnityTest]
        public IEnumerator RealServer_WhatUndoBringsBackIsSharedAndStaysAfterADrop()
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                // The Prefab has a "Lamp" of its own.
                new GameObject("Bulb", typeof(TeamForgeComponentEditProbe)).GetComponent<TeamForgeComponentEditProbe>().title = "bright";
                new GameObject("Leaf").transform.SetParent(new GameObject("Tree").transform);
                new GameObject("Stone");
                asset = SaveTower();
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-undo-delete");
                yield return Until(() => SharedRow(Inside("Saved", "Middle/Lamp")) != null && teammate.Rows.Count == 10, "the saved Scene to be shared");
                var names = new[] { "Bulb", "Tree", "Saved" };
                var before = Array.ConvertAll(names, name => SharedRow(GameObject.Find(name)).ObjectId);
                foreach (var name in names)
                {
                    Undo.IncrementCurrentGroup();
                    Undo.DestroyObjectImmediate(GameObject.Find(name));
                }
                yield return Until(() => teammate.Rows.Count == 1, "the deletions to be shared");
                foreach (var _ in names) Undo.PerformUndo();
                yield return Until(() => teammate.Rows.Count == 10, "everything to be shared again");

                // Undone while the deletion is still on its way.
                Undo.IncrementCurrentGroup();
                Undo.DestroyObjectImmediate(GameObject.Find("Stone"));
                yield return Until(() => TeamForgeHierarchySyncService.HasPendingOperation, "the deletion to be sent");
                Undo.PerformUndo();
                var scene = GameObject.Find("Stone").scene;
                yield return live.UntilSameAsServer(scene);
                Assert.That(teammate.Rows.Count, Is.EqualTo(10));
                for (var index = 0; index < names.Length; index++)
                    Assert.That(SharedRow(GameObject.Find(names[index])).ObjectId, Is.Not.EqualTo(before[index]));
                Assert.That(SharedRow(GameObject.Find("Saved")).PrefabAssetGuid, Is.Not.Empty);

                Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                var kept = Array.ConvertAll(new[] { "Bulb", "Tree", "Stone", "Saved" }, name => GameObject.Find(name).GetEntityId());
                yield return live.Drop();
                yield return live.Connect("ci-undo-delete");
                yield return live.UntilSameAsServer(scene);
                Assert.That(Array.ConvertAll(new[] { "Bulb", "Tree", "Stone", "Saved" }, name => GameObject.Find(name).GetEntityId()), Is.EqualTo(kept),
                    "A deletion that was undone does not delete the object again.");
                Assert.That(GameObject.Find("Bulb").GetComponent<TeamForgeComponentEditProbe>().title, Is.EqualTo("bright"));
                Assert.That(teammate.Refusals, Is.Empty);
                Assert.That(teammate.Rows.Count, Is.EqualTo(10));
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }
    }
}
