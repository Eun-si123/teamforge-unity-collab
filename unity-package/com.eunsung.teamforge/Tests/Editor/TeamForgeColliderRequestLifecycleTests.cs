using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Exercises production request handling and retry scheduling against a real
    // saved Collider. Reflection isolates static Editor state without adding
    // test-only authorization or mutation entry points to production code.
    public sealed class TeamForgeColliderRequestLifecycleTests
    {
        private const BindingFlags StaticFields = BindingFlags.Static | BindingFlags.NonPublic;

        // A raced join (another admission in flight, or a moved revision) is
        // retried separately below; a refused first admission returns to the
        // unjoined state. Every other refusal still pauses for an explicit retry.
        [TestCase("11111111-1111-4111-8111-111111111111", "component_snapshot_size_limit", true)]
        [TestCase("11111111-1111-4111-8111-111111111111", "component_owner_missing", true)]
        [TestCase("11111111-1111-4111-8111-111111111111", "component_join_source_mismatch", true)]
        [TestCase("11111111-1111-4111-8111-111111111111", "component_property_stale_revision", false)]
        [TestCase("11111111-1111-4111-8111-111111111111", "component_admission_busy", false)]
        public void JoinOrSnapshotRefusalPausesWithoutAnUnboundedResnapshotLoop(string previousEpoch, string error, bool awaitingJoin)
        {
            using (var scenario = new RequestScenario())
            {
                scenario.Set("_epoch", previousEpoch);
                scenario.Set("_snapshotRequest", "join-or-snapshot-current");
                scenario.Set("_awaitingJoinSnapshot", awaitingJoin);
                scenario.Set("_rejoinRequested", true);
                scenario.Set("_requestDeadline", EditorApplication.timeSinceStartup + 15);
                scenario.Reject(new TeamForgeComponentMessage
                {
                    requestId = "join-or-snapshot-current", sceneId = scenario.Before.SceneId,
                    epoch = string.Empty, error = error, reason = "Correct the source before retrying.",
                });

                scenario.AssertPaused();
                Assert.That(TeamForgeColliderSyncService.Status, Does.Contain(error));
                for (var index = 0; index < 6; index++) scenario.Update();
                scenario.AssertPaused();
                Assert.That(scenario.Transport.Messages, Is.Empty,
                    "A refused join/snapshot must not produce a new recovery request on every Editor frame.");
                Assert.That(scenario.Get<string>("_epoch"), Is.EqualTo(previousEpoch),
                    "A refusal must be handled before a missing or new response epoch can retire useful local state.");
            }
        }

        [TestCase("component_property_stale_revision")]
        [TestCase("component_admission_busy")]
        public void RacedJoinRefusalRetriesWithBackoffAndPausesAfterItsBound(string error)
        {
            using (var scenario = new RequestScenario())
            {
                scenario.Set("_epoch", "11111111-1111-4111-8111-111111111111");
                scenario.Set("_joinRetries", 0); scenario.Set("_nextJoinAttempt", 0d);
                for (var attempt = 1; attempt <= 6; attempt++)
                {
                    var requestId = "join-" + attempt;
                    scenario.Set("_rejoinRequested", false);
                    scenario.Set("_snapshotRequest", requestId);
                    scenario.Set("_awaitingJoinSnapshot", true);
                    scenario.Set("_requestDeadline", EditorApplication.timeSinceStartup + 15);
                    scenario.Reject(new TeamForgeComponentMessage
                    {
                        requestId = requestId, sceneId = scenario.Before.SceneId,
                        epoch = string.Empty, error = error, reason = "Another shared change raced this join.",
                    });
                    if (attempt == 6) break;
                    Assert.That(scenario.Get<bool>("_manualRetryRequired"), Is.False);
                    Assert.That(scenario.Get<bool>("_rejoinRequested"), Is.True);
                    Assert.That(scenario.Get<string>("_snapshotRequest"), Is.Empty);
                    Assert.That(scenario.Get<int>("_joinRetries"), Is.EqualTo(attempt));
                    Assert.That(scenario.Get<double>("_nextJoinAttempt"), Is.GreaterThan(EditorApplication.timeSinceStartup),
                        "A raced join waits before it is sent again.");
                    for (var index = 0; index < 6; index++) scenario.Update();
                    Assert.That(scenario.Transport.Messages, Is.Empty,
                        "A raced join must not be re-sent on every Editor frame.");
                }
                scenario.AssertPaused();
                Assert.That(TeamForgeColliderSyncService.Status, Does.Contain(error));
                for (var index = 0; index < 6; index++) scenario.Update();
                Assert.That(scenario.Transport.Messages, Is.Empty);
            }
        }

        [TestCase("component_join_source_mismatch")]
        [TestCase("component_signed_source_unavailable")]
        public void RefusedFirstAdmissionReturnsToUnjoinedSoOrdinaryEditsContinue(string error)
        {
            using (var scenario = new RequestScenario())
            {
                var sceneId = scenario.Before.SceneId;
                scenario.FirstJoinInFlight();
                scenario.Reject(new TeamForgeComponentMessage
                {
                    requestId = "first-join", sceneId = sceneId, epoch = string.Empty, error = error, reason = "Not admitted.",
                });

                // IsSceneEditReady gates a Scene only for a known Collider source.
                Assert.That(TeamForgeColliderSyncService.SceneId, Is.Empty);
                Assert.That(scenario.Get<TeamForgeComponentSource>("_source"), Is.Null,
                    "The server never admitted this Scene, so a refused join must not hold ordinary edits.");
                Assert.That(scenario.Authoritative, Is.Empty);
                Assert.That(scenario.Get<string>("_snapshotRequest"), Is.Empty);
                Assert.That(scenario.Get<bool>("_awaitingJoinSnapshot"), Is.False);
                Assert.That(scenario.Get<bool>("_manualRetryRequired"), Is.False);
                Assert.That(TeamForgeColliderSyncService.Status, Does.Contain(error));
                for (var index = 0; index < 6; index++) scenario.Update();
                Assert.That(scenario.Transport.Messages, Is.Empty,
                    "A refused admission is retried only after a save, reopen, reconnect or another Editor's admission.");
            }
        }

        [Test]
        public void RefusedFirstAdmissionWithLocalColliderWorkKeepsThePausedRecovery()
        {
            using (var scenario = new RequestScenario())
            {
                var sceneId = scenario.Before.SceneId;
                scenario.FirstJoinInFlight();
                var local = scenario.Before.WithValue(new Vector3(1f, 2f, 3f));
                scenario.Recovery.Add(local.Key, local);
                scenario.Reject(new TeamForgeComponentMessage
                {
                    requestId = "first-join", sceneId = sceneId, epoch = string.Empty,
                    error = "component_signed_source_unavailable", reason = "Not admitted.",
                });

                scenario.AssertPaused();
                Assert.That(TeamForgeColliderSyncService.SceneId, Is.EqualTo(sceneId));
                Assert.That(scenario.Recovery.ContainsKey(local.Key), Is.True);
            }
        }

        [Test]
        public void LateClosedSceneBroadcastCannotOverwritePendingColliderRecoveryWithSavedValue()
        {
            using (var scenario = new RequestScenario())
            {
                scenario.Set("_source", new TeamForgeComponentSource { scenePath = scenario.ScenePath });
                scenario.Set("_ready", true);
                // The saved, confirmed and personal values are all different.
                var saved = new Vector3(7, 8, 9);
                var draft = new Vector3(55, 56, 57);
                scenario.Box.center = saved;
                EditorSceneManager.MarkSceneDirty(scenario.Box.gameObject.scene);
                Assert.That(EditorSceneManager.SaveScene(scenario.Box.gameObject.scene, scenario.ScenePath), Is.True);
                scenario.Box.center = draft;
                scenario.Pending(scenario.Before.WithValue(draft));
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.That(ReadRecoveryCheckpoint(scenario)[scenario.Before.Key].Vector, Is.EqualTo(draft));
                var reopened = EditorSceneManager.OpenScene(scenario.ScenePath, OpenSceneMode.Single);
                var box = reopened.GetRootGameObjects()[0].GetComponent<BoxCollider>();
                Assert.That(box.center, Is.EqualTo(saved));
                scenario.BroadcastWhileClosed();
                scenario.Update();
                Assert.That(box.center, Is.EqualTo(saved));
                Assert.That(TeamForgeColliderSyncService.Ready, Is.False);
                Assert.That(scenario.Transport.Messages, Is.Empty);
                Assert.That(scenario.Recovery[scenario.Before.Key].Vector, Is.EqualTo(draft));
                Assert.That(ReadRecoveryCheckpoint(scenario)[scenario.Before.Key].Vector, Is.EqualTo(draft));
            }
        }

        [TestCase("close", 55f)]
        [TestCase("disconnect", 55f)]
        [TestCase("disconnect-close", 55f)]
        [TestCase("reconnect-close", 55f)]
        [TestCase("reconnect-edit", 88f)]
        [TestCase("other-field", 55f)]
        [TestCase("new-edit", 88f)]
        [TestCase("saved-edit", 88f)]
        [TestCase("pending", 99f)]
        [TestCase("pending-same-as-file", 7f)]
        [TestCase("newer-than-pending", 101f)]
        public void ReopenedDiskValueCannotReplaceRecoveryButNewIntentStillWins(string action, float expected)
        {
            using (var scenario = new RequestScenario())
            {
                scenario.Set("_source", new TeamForgeComponentSource { scenePath = scenario.ScenePath });
                scenario.Set("_ready", true);
                var saved = new Vector3(7, 8, 9);
                var draft = new Vector3(55, 8, 9);
                scenario.Box.center = saved;
                EditorSceneManager.MarkSceneDirty(scenario.Box.gameObject.scene);
                Assert.That(EditorSceneManager.SaveScene(scenario.Box.gameObject.scene, scenario.ScenePath), Is.True);
                scenario.Box.center = draft;
                scenario.Pending(scenario.Before.WithValue(draft));
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.That(ReadRecoveryCheckpoint(scenario)[scenario.Before.Key].Vector, Is.EqualTo(draft));

                var scene = EditorSceneManager.OpenScene(scenario.ScenePath, OpenSceneMode.Single);
                var box = scene.GetRootGameObjects()[0].GetComponent<BoxCollider>();
                Assert.That(box.center, Is.EqualTo(saved));
                Assert.That(scene.isDirty, Is.False);
                if (action == "disconnect-close" || action.StartsWith("reconnect-", StringComparison.Ordinal))
                {
                    scenario.TransportChanged(action != "disconnect-close");
                    Assert.That(ReadRecoveryCheckpoint(scenario)[scenario.Before.Key].Vector, Is.EqualTo(draft));
                }
                if (action == "new-edit" || action == "saved-edit" || action == "reconnect-edit")
                {
                    box.center = new Vector3(88, 8, 9);
                    EditorSceneManager.MarkSceneDirty(scene);
                    if (action == "saved-edit") Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                }
                if (action == "other-field")
                {
                    box.isTrigger = true;
                    EditorSceneManager.MarkSceneDirty(scene);
                }
                if (action == "pending" || action == "pending-same-as-file" || action == "newer-than-pending")
                {
                    scenario.Pending(scenario.Before.WithValue(action == "pending-same-as-file" ? saved : new Vector3(99, 8, 9)));
                    if (action == "newer-than-pending") box.center = new Vector3(101, 8, 9);
                }
                if (action == "close" || action.EndsWith("-close", StringComparison.Ordinal))
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                else scenario.PreserveDisconnect();

                var restored = ReadRecoveryCheckpoint(scenario);
                Assert.That(restored[scenario.Before.Key].Vector, Is.EqualTo(new Vector3(expected, 8, 9)));
                if (action == "other-field")
                    Assert.That(new List<TeamForgeColliderProperty>(restored.Values).Exists(
                        row => row.Path == "m_IsTrigger" && row.Boolean), Is.True);
                Assert.That(scenario.Transport.Messages, Is.Empty);
            }
        }

        [TestCase("redo", 0)]
        [TestCase("typed-back", 0)]
        [TestCase("undo-only", 0)]
        [TestCase("independent", 0)]
        [TestCase("peer-match", 0)]
        [TestCase("redo", 1)]
        [TestCase("typed-back", 1)]
        [TestCase("undo-only", 1)]
        [TestCase("independent", 1)]
        [TestCase("same-as-reply", 1)]
        [TestCase("replay-without-retry", 1)]
        [TestCase("redo", 2)] // Another operation already advanced the server.
        [Category("Trial")] public void PendingCenterRoundTripRetiresOnlyItsOwnTransientUndo(string action, int replayRevision)
        {
            using (var scenario = new RequestScenario())
            {
                var desired = scenario.Before.WithValue(Vector3.right * 55);
                var trigger = new List<TeamForgeColliderProperty>(scenario.Authoritative.Values)
                    .Find(item => item.Path == "m_IsTrigger").WithValue(true);
                scenario.Recovery[trigger.Key] = trigger;
                Undo.IncrementCurrentGroup();
                try
                {
                    Undo.RegisterCompleteObjectUndo(scenario.Box, "Pending Collider center");
                    scenario.Box.center = desired.Vector;
                    Undo.FlushUndoRecordObjects();
                    Undo.IncrementCurrentGroup();
                    var pending = scenario.Pending(desired);
                    var originalJson = (string)RequestScenario.PendingField(pending, "Json");
                    scenario.Set("_ready", true);
                    Undo.PerformUndo();
                    Assert.That(scenario.Box.center, Is.EqualTo(scenario.Before.Vector));
                    Assert.That(scenario.Recovery[desired.Key].Vector, Is.EqualTo(scenario.Before.Vector));
                    Assert.That(ReadRecoveryCheckpoint(scenario)[desired.Key].Vector, Is.EqualTo(scenario.Before.Vector));
                    if (action == "typed-back") scenario.Box.center = desired.Vector;
                    else if (action != "undo-only") Undo.PerformRedo();
                    if (action != "undo-only") Assert.That(scenario.Box.center, Is.EqualTo(desired.Vector));
                    Assert.That(scenario.Get<object>("_pending"), Is.SameAs(pending));
                    // The same numeric value in an unrelated recovery row is not ours to discard.
                    if (action == "independent") scenario.Recovery[desired.Key] = scenario.Before;
                    if (action == "same-as-reply") scenario.Recovery[desired.Key] = desired;
                    var replay = replayRevision != 0;
                    var retry = replay && action != "replay-without-retry";
                    if (retry)
                    {
                        scenario.Tick(14);
                        var edits = scenario.Transport.Messages.FindAll(json => json.Contains("component_property_set"));
                        Assert.That(edits, Is.EqualTo(new[] { originalJson }));
                        var sent = JsonUtility.FromJson<TeamForgeComponentSet>(edits[0]);
                        Assert.That(sent.requestId, Is.EqualTo(RequestScenario.PendingField(pending, "RequestId")));
                        Assert.That(sent.operationId, Is.EqualTo(RequestScenario.PendingField(pending, "OperationId")));
                    }
                    Assert.That(RequestScenario.PendingField(pending, "SendAttempts"), Is.EqualTo(retry ? 2 : 1));
                    var peer = action == "peer-match";
                    scenario.Accept(desired.WithRevision(1), peer ? "peer" : "operation-current",
                        replay: replay, broadcast: peer, currentServerRevision: replayRevision);
                    if (peer)
                    {
                        Assert.That(TeamForgeColliderSyncService.Pending, Is.True);
                        Assert.That(scenario.Recovery.ContainsKey(desired.Key), Is.False);
                        Assert.That(ReadRecoveryCheckpoint(scenario)[desired.Key].Vector, Is.EqualTo(desired.Vector));
                        scenario.Reject(new TeamForgeComponentMessage
                        {
                            requestId = "property-current", operationId = "operation-current",
                            sceneId = desired.SceneId, epoch = scenario.Get<string>("_epoch"),
                            error = "component_property_stale_revision",
                        });
                    }

                    var keep = action == "independent" || action == "undo-only" || action == "same-as-reply" ||
                        action == "replay-without-retry" || replayRevision > 1;
                    Assert.That(TeamForgeColliderSyncService.Pending, Is.False);
                    Assert.That(scenario.Box.center, Is.EqualTo(desired.Vector));
                    Assert.That(scenario.Authoritative[desired.Key].Vector, Is.EqualTo(desired.Vector));
                    Assert.That(scenario.Get<IList>("Undoable").Count, Is.EqualTo(keep || peer || replay ? 0 : 1));
                    Assert.That(scenario.Get<IList>("Redoable").Count, Is.Zero);
                    Assert.That(scenario.Recovery.ContainsKey(desired.Key), Is.EqualTo(keep));
                    if (action == "replay-without-retry")
                        Assert.That(scenario.Recovery[desired.Key], Is.SameAs(RequestScenario.PendingField(pending, "HeldNativeUndo")));
                    Assert.That(scenario.Recovery[trigger.Key], Is.SameAs(trigger));
                    var checkpoint = ReadRecoveryCheckpoint(scenario);
                    Assert.That(checkpoint[trigger.Key].Boolean, Is.True);
                    Assert.That(checkpoint.ContainsKey(desired.Key), Is.EqualTo(keep));
                    if (keep) Assert.That(checkpoint[desired.Key].Vector, Is.EqualTo(
                        action == "same-as-reply" ? desired.Vector : scenario.Before.Vector));
                    Assert.That(scenario.Transport.Messages.FindAll(json => json.Contains("component_property_set")),
                        Has.Count.EqualTo(retry ? 1 : 0), "Only the explicit retry may send a property request.");
                }
                finally { Undo.ClearUndo(scenario.Box); }
            }
        }

        [TestCase("inspector", 55)]
        [TestCase("ui", 55)]
        [TestCase("undo-before", 0)]
        [TestCase("ui-undo-after", 0)]
        [TestCase("unrelated-undo", 55)]
        [TestCase("twice", 19)]
        [TestCase("between", 12)]
        [TestCase("disconnect", 55)]
        public void CompetingBroadcastCannotBecomeOurPendingColliderIntent(string action, int expected)
        {
            using (var scenario = new RequestScenario())
            {
                var desired = scenario.Before.WithValue(Vector3.right * 55);
                if (!action.StartsWith("ui", StringComparison.Ordinal)) scenario.Box.center = desired.Vector;
                var pending = scenario.Pending(desired);
                if (action == "twice") scenario.Box.center = Vector3.right * 19;
                if (action == "undo-before")
                {
                    scenario.Box.center = Vector3.zero;
                    scenario.ObserveUndo();
                }
                // Same configured user, different operation, no request ID.
                var peer = scenario.Before.WithValue(Vector3.right * 81).WithRevision(1);
                scenario.Accept(peer, "peer-first", broadcast: true);
                Assert.That(scenario.Box.center, Is.EqualTo(peer.Vector));
                Assert.That(TeamForgeColliderSyncService.Pending, Is.True);
                Assert.That(ReadRecoveryCheckpoint(scenario)[desired.Key].Vector,
                    Is.EqualTo(Vector3.right * (action == "twice" ? 19 : action == "undo-before" ? 0 : 55)));

                if (action == "ui-undo-after") scenario.Box.center = Vector3.zero;
                if (action == "ui-undo-after" || action == "unrelated-undo") scenario.ObserveUndo();
                if (action == "twice" || action == "between")
                {
                    if (action == "between") scenario.Box.center = Vector3.right * 12;
                    peer = peer.WithValue(Vector3.right * 97).WithRevision(2);
                    scenario.Accept(peer, "peer-second", broadcast: true);
                }
                Assert.That(RequestScenario.PendingField(pending, "Desired"), Is.SameAs(desired));
                Assert.That(RequestScenario.PendingField(pending, "OperationId"), Is.EqualTo("operation-current"));
                Assert.That(ReadRecoveryCheckpoint(scenario)[desired.Key].Vector, Is.EqualTo(Vector3.right * expected));

                if (action == "disconnect") scenario.PreserveDisconnect();
                else scenario.Reject(new TeamForgeComponentMessage
                {
                    requestId = "property-current", operationId = "operation-current",
                    sceneId = scenario.Before.SceneId, epoch = scenario.Get<string>("_epoch"),
                    error = "component_property_stale_revision",
                });
                // The isolated request fixture has no live Project pin to resnapshot.
                Assert.That(TeamForgeColliderSyncService.Pending, Is.False);
                Assert.That(scenario.Authoritative[desired.Key].Vector, Is.EqualTo(peer.Vector));
                Assert.That(scenario.Recovery[desired.Key].Vector, Is.EqualTo(Vector3.right * expected));
                Assert.That(ReadRecoveryCheckpoint(scenario)[desired.Key].Vector, Is.EqualTo(Vector3.right * expected));
                Assert.That(scenario.Box.center, Is.EqualTo(action == "ui-undo-after" ? Vector3.zero : peer.Vector));
                Assert.That(scenario.Transport.Messages.Exists(json => json.Contains("component_property_set")), Is.False);
            }
        }

        [TestCase("ordinary", 0)]
        [TestCase("newer", 42)]
        [TestCase("other-value", 55)]
        [TestCase("advanced", 55)]
        [TestCase("replacement", 55)]
        [TestCase("reviewed", 55)]
        [TestCase("undo", 55)]
        [TestCase("redo", 55)]
        [TestCase("replay", 55)]
        [TestCase("request", 55)]
        [TestCase("reconnect", 55)]
        public void FirstPeerMatchUnblocksOnlyItsUnsentInspectorEdit(string action, int retained)
        {
            using (var scenario = new RequestScenario())
            {
                var desired = scenario.Before.WithValue(Vector3.right * 55);
                var trigger = new List<TeamForgeColliderProperty>(scenario.Authoritative.Values)
                    .Find(item => item.Path == "m_IsTrigger").WithValue(true);
                scenario.Recovery[trigger.Key] = trigger;
                scenario.Set("_epoch", "11111111-1111-4111-8111-111111111111");
                scenario.Set("_joinedConnection", "original-editor");
                scenario.Box.center = desired.Vector;
                scenario.RecoverWithoutLock(desired, action == "undo" ? -1 : action == "redo" ? 1 : 0,
                    action == "reviewed");
                Assert.That(scenario.Box.center, Is.EqualTo(scenario.Before.Vector));
                Assert.That(scenario.Recovery[desired.Key], Is.SameAs(desired));
                if (action == "replacement") scenario.Recovery[desired.Key] = desired.WithValue(desired.Vector);
                if (action == "newer") scenario.Box.center = Vector3.right * 42;
                if (action == "reconnect") scenario.Set("_joinedConnection", "new-editor");
                if (action == "advanced")
                    scenario.Accept(desired.WithValue(Vector3.right * 81).WithRevision(1), "peer-first", broadcast: true);
                var remote = action == "other-value" ? desired.WithValue(Vector3.right * 81) : desired;
                scenario.Accept(remote.WithRevision(action == "advanced" ? 2 : 1), "peer-next",
                    replay: action == "replay", broadcast: action != "request");

                Assert.That(scenario.Box.center, Is.EqualTo(remote.Vector));
                Assert.That(scenario.Authoritative[desired.Key].Vector, Is.EqualTo(remote.Vector));
                Assert.That(scenario.Get<IList>("Undoable"), Is.Empty);
                Assert.That(scenario.Get<IList>("Redoable"), Is.Empty);
                var checkpoint = ReadRecoveryCheckpoint(scenario);
                Assert.That(scenario.Recovery[trigger.Key], Is.SameAs(trigger));
                Assert.That(checkpoint[trigger.Key].Boolean, Is.True);
                Assert.That(scenario.Recovery.ContainsKey(desired.Key), Is.EqualTo(retained != 0));
                Assert.That(checkpoint.ContainsKey(desired.Key), Is.EqualTo(retained != 0));
                if (retained != 0) Assert.That(checkpoint[desired.Key].Vector, Is.EqualTo(Vector3.right * retained));
                scenario.Box.center = Vector3.right * 73;
                Assert.That(scenario.FindColliderEdit(), Is.EqualTo(retained == 0));
                Assert.That(scenario.Transport.Messages.Exists(json => json.Contains("component_property_set")), Is.False);
            }
        }

        [TestCase("match", 0)]
        [TestCase("other-held", 33)]
        [TestCase("changes-again", 55)]
        [TestCase("new-local", 12)]
        public void MatchingPeerValueRetiresOnlyThisPendingDivergence(string action, int remaining)
        {
            using (var scenario = new RequestScenario())
            {
                var desired = scenario.Before.WithValue(Vector3.right * 55);
                var trigger = new List<TeamForgeColliderProperty>(scenario.Authoritative.Values)
                    .Find(item => item.Path == "m_IsTrigger").WithValue(true);
                scenario.Recovery[trigger.Key] = trigger;
                scenario.Box.center = desired.Vector;
                var pending = scenario.Pending(desired);
                scenario.Accept(desired.WithValue(Vector3.right * 81).WithRevision(1), "peer-first", broadcast: true);
                Assert.That(scenario.Recovery[desired.Key].Vector, Is.EqualTo(desired.Vector));
                var other = desired.WithValue(Vector3.right * 33);
                if (action == "other-held") scenario.Recovery[desired.Key] = other;
                scenario.Accept(desired.WithRevision(2), "peer-match", broadcast: true);
                Assert.That(scenario.Box.center, Is.EqualTo(desired.Vector));
                Assert.That(scenario.Recovery.ContainsKey(desired.Key), Is.EqualTo(action == "other-held"));
                if (action == "other-held") Assert.That(scenario.Recovery[desired.Key], Is.SameAs(other));
                Assert.That(scenario.Recovery[trigger.Key], Is.SameAs(trigger));
                Assert.That(scenario.Get<object>("_pending"), Is.SameAs(pending));
                Assert.That(TeamForgeColliderSyncService.Status, Does.Contain("awaiting its own reply"));
                // Pending intent is still checkpointed for reload, not accepted as our own.
                Assert.That(ReadRecoveryCheckpoint(scenario)[desired.Key].Vector, Is.EqualTo(desired.Vector));
                if (action == "changes-again" || action == "new-local")
                {
                    if (action == "new-local") scenario.Box.center = Vector3.right * 12;
                    scenario.Accept(desired.WithValue(Vector3.right * 97).WithRevision(3), "peer-third", broadcast: true);
                    Assert.That(scenario.Box.center, Is.EqualTo(Vector3.right * 97));
                }
                scenario.Reject(new TeamForgeComponentMessage
                {
                    requestId = "property-current", operationId = "operation-current",
                    sceneId = scenario.Before.SceneId, epoch = scenario.Get<string>("_epoch"),
                    error = "component_property_stale_revision",
                });
                Assert.That(TeamForgeColliderSyncService.Pending, Is.False);
                Assert.That(scenario.Get<IList>("Undoable").Count, Is.EqualTo(0));
                Assert.That(scenario.Recovery[trigger.Key], Is.SameAs(trigger));
                var checkpoint = ReadRecoveryCheckpoint(scenario);
                Assert.That(checkpoint[trigger.Key].Boolean, Is.True);
                Assert.That(scenario.Recovery.ContainsKey(desired.Key), Is.EqualTo(remaining != 0));
                Assert.That(checkpoint.ContainsKey(desired.Key), Is.EqualTo(remaining != 0));
                if (remaining != 0)
                {
                    Assert.That(scenario.Recovery[desired.Key].Vector, Is.EqualTo(Vector3.right * remaining));
                    Assert.That(checkpoint[desired.Key].Vector, Is.EqualTo(Vector3.right * remaining));
                }
            }
        }

        [Test]
        public void TerminalPropertyRefusalPreservesNewerLiveValueRatherThanImmutablePendingValue()
        {
            using (var scenario = new RequestScenario())
            {
                var desiredA = scenario.Before.WithValue(new Vector3(1f, 2f, 3f));
                var newerB = new Vector3(4f, 5f, 6f);
                scenario.Pending(desiredA);
                scenario.Set("_epoch", "11111111-1111-4111-8111-111111111111");
                scenario.Box.center = newerB;
                scenario.Set("_ready", true);
                scenario.Reject(new TeamForgeComponentMessage
                {
                    requestId = "property-current", operationId = "operation-current",
                    sceneId = scenario.Before.SceneId, epoch = "11111111-1111-4111-8111-111111111111",
                    error = "component_snapshot_size_limit", reason = "The complete snapshot exceeds its budget.",
                });

                scenario.AssertPaused();
                Assert.That(scenario.Recovery[scenario.Before.Key].Vector, Is.EqualTo(newerB));
                Assert.That(scenario.Box.center, Is.EqualTo(newerB));
                Assert.That(scenario.Authoritative[scenario.Before.Key].Vector, Is.EqualTo(Vector3.zero));
                Assert.That(scenario.Transport.Messages, Is.Empty);
                Assert.That(TeamForgeColliderSyncService.Status, Does.Contain("component_snapshot_size_limit"));
            }
        }

        [TestCase("older-property-request", "operation-current")]
        [TestCase("property-current", "older-operation")]
        [TestCase("older-property-request", "older-operation")]
        public void UncorrelatedPropertyRefusalCannotCancelCurrentOperationOrNewSnapshot(string requestId, string operationId)
        {
            using (var scenario = new RequestScenario())
            {
                var pending = scenario.Pending(scenario.Before.WithValue(Vector3.one));
                scenario.Set("_ready", true);
                scenario.Set("_snapshotRequest", "newer-snapshot-request");
                scenario.Set("_awaitingJoinSnapshot", true);
                scenario.Set("_requestDeadline", EditorApplication.timeSinceStartup + 15);
                scenario.Reject(new TeamForgeComponentMessage
                {
                    requestId = requestId, operationId = operationId, sceneId = scenario.Before.SceneId,
                    error = "component_property_conflict", reason = "An older request was refused.",
                });

                Assert.That(scenario.Get<object>("_pending"), Is.SameAs(pending));
                Assert.That(scenario.Get<string>("_snapshotRequest"), Is.EqualTo("newer-snapshot-request"));
                Assert.That(TeamForgeColliderSyncService.Ready, Is.True);
                Assert.That(scenario.Get<bool>("_manualRetryRequired"), Is.False);
                Assert.That(scenario.Recovery, Is.Empty);
                Assert.That(scenario.Transport.Messages, Is.Empty);
            }
        }

        [Test]
        public void EditorReportRefusalDoesNotCancelAnUnrelatedEditOrSnapshot()
        {
            using (var scenario = new RequestScenario())
            {
                var pending = scenario.Pending(scenario.Before.WithValue(Vector3.one));
                scenario.Set("_ready", true);
                scenario.Set("_snapshotRequest", "snapshot-current");
                scenario.Set("_reportRequest", "report-current");
                scenario.Reject(new TeamForgeComponentMessage
                {
                    requestId = "report-current", sceneId = scenario.Before.SceneId,
                    error = "component_apply_report_stale", reason = "A newer server snapshot exists.",
                });

                Assert.That(scenario.Get<string>("_reportRequest"), Is.Empty);
                Assert.That(scenario.Get<object>("_pending"), Is.SameAs(pending));
                Assert.That(scenario.Get<string>("_snapshotRequest"), Is.EqualTo("snapshot-current"));
                Assert.That(TeamForgeColliderSyncService.Ready, Is.True);
                Assert.That(TeamForgeColliderSyncService.ReportStatus, Does.Contain("component_apply_report_stale"));
                Assert.That(scenario.Transport.Messages, Is.Empty);
            }
        }

        [Test]
        public void AdmissionTimeoutPreservesLocalWorkAndRequiresManualRetry()
        {
            using (var scenario = new RequestScenario())
            {
                scenario.Box.center = new Vector3(7f, 8f, 9f);
                scenario.Set("_snapshotRequest", "timed-out-join");
                scenario.Set("_awaitingJoinSnapshot", true);
                scenario.Set("_rejoinRequested", true);
                scenario.Set("_requestDeadline", EditorApplication.timeSinceStartup - 1);
                scenario.Update();

                scenario.AssertPaused();
                Assert.That(scenario.Recovery[scenario.Before.Key].Vector, Is.EqualTo(new Vector3(7f, 8f, 9f)));
                for (var index = 0; index < 6; index++) scenario.Update();
                Assert.That(scenario.Transport.Messages, Is.Empty);
            }
        }

        [Test]
        public void LostAcknowledgementRetriesSamePayloadTwiceThenPausesAndKeepsLatestInspectorIntent()
        {
            using (var scenario = new RequestScenario())
            {
                var pending = scenario.Pending(scenario.Before.WithValue(new Vector3(1f, 2f, 3f)));
                scenario.Set("_ready", true);
                var latest = new Vector3(4f, 5f, 6f);
                scenario.Box.center = latest;
                scenario.Tick(14);
                scenario.Tick(18);
                Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(2));
                Assert.That(scenario.Transport.Messages[0], Is.EqualTo(scenario.Transport.Messages[1]),
                    "ACK loss retries must retain the exact operation ID, revision, before-image, and value.");
                Assert.That(RequestScenario.PendingField(pending, "SendAttempts"), Is.EqualTo(3),
                    "The original attempt and two retries exhaust the same bounded operation budget.");
                scenario.Tick(22);

                scenario.AssertPaused();
                Assert.That(scenario.Recovery[scenario.Before.Key].Vector, Is.EqualTo(latest));
                for (var index = 0; index < 6; index++) scenario.Update();
                Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(2),
                    "The expired operation cannot resume sending simply because the Editor continues updating.");
            }
        }

        [Test]
        public void EnteringPlayModePausesBeforeRuntimeObjectsCanReceiveSharedWrites()
        {
            using (var scenario = new RequestScenario())
            {
                scenario.Pending(scenario.Before.WithValue(Vector3.one));
                var latest = new Vector3(4f, 5f, 6f);
                scenario.Box.center = latest;
                scenario.Set("_ready", true);
                scenario.EnteringPlayMode();
                scenario.AssertPaused();
                Assert.That(scenario.Recovery[scenario.Before.Key].Vector, Is.EqualTo(latest));
                Assert.That(scenario.Box.center, Is.EqualTo(latest));
                Assert.That(scenario.Transport.Messages, Is.Empty);
                Assert.That(TeamForgeColliderSyncService.Status, Does.Contain("Play Mode"));
            }
        }


        private const string SdkReloadKey = "TeamForge.Tests.PrivatePlay.PendingSdk";
        private static readonly string[] LinuxSdkNames =
        {
            "Unity.SysrootPackage.Editor", "Unity.Sysroot.Linux_x86_64",
            "Unity.Sysroot.Linux_arm64", "Unity.Toolchain.Linux-x86_64-Linux"
        };

        // Absence from AppDomain alone is not a reload signal. Only consider
        // files that first appeared after this test domain was initialized.
        private static string[] _missingAtLoad = Array.Empty<string>();

        [InitializeOnLoadMethod]
        private static void CaptureMissingLinuxSdks()
        {
            if (Application.isBatchMode && Application.platform == RuntimePlatform.LinuxEditor &&
                Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") >= 0)
                _missingAtLoad = Array.FindAll(LinuxSdkNames, name => !CompiledSdk(name));
        }

        private static bool CompiledSdk(string name) =>
            File.Exists(Path.Combine(Application.dataPath, "..", "Library", "ScriptAssemblies", name + ".dll"));

        private static bool LoadedSdk(string name) =>
            Array.Exists(AppDomain.CurrentDomain.GetAssemblies(), assembly => assembly.GetName().Name == name);

        private static string DeferredLinuxSdks() =>
            string.Join(";", Array.FindAll(_missingAtLoad, name => CompiledSdk(name) && !LoadedSdk(name)));

        // Either Collider fixture can be the first fast Play. UPM may
        // finish compiling an SDK after startup while the runner defers
        // loading it. Drain only that case, before creating any fixture.
        internal static bool RequestLateSdkReload()
        {
            if (!Application.isBatchMode || Application.platform != RuntimePlatform.LinuxEditor ||
                Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") < 0) return false;
            if (SessionState.GetString(SdkReloadKey, string.Empty).Length != 0)
            {
                VerifyLateSdkReload();
                return false;
            }
            var late = DeferredLinuxSdks();
            if (late.Length == 0) return false;
            SessionState.SetString(SdkReloadKey, late);
            Debug.Log("TeamForge test: reload late Linux SDKs before fast Play: " + late);
            EditorUtility.RequestScriptReload();
            return true;
        }

        internal static void VerifyLateSdkReload()
        {
            // The runner restores the iterator position, not locals.
            var pending = SessionState.GetString(SdkReloadKey, string.Empty);
            SessionState.EraseString(SdkReloadKey);
            Assert.That(pending, Is.Not.Empty, "Lost the pending SDK across domain reload.");
            foreach (var name in pending.Split(';'))
                Assert.That(Array.IndexOf(LinuxSdkNames, name) >= 0 && CompiledSdk(name) && LoadedSdk(name),
                    Is.True, "The late SDK must be present in the active Editor domain: " + name);
            Assert.That(DeferredLinuxSdks(), Is.Empty, "An SDK still awaits reload before fast Play.");
        }

        private RequestScenario _actualPlayScenario;
        private bool _previousPlayOptionsEnabled;
        private EnterPlayModeOptions _previousPlayOptions;

        [UnityTest]
        public IEnumerator PrivatePlayColliderChangesCannotReplaceEditorRecoveryOnDisconnect()
        {
            if (!Application.isBatchMode ||
                Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") < 0)
                Assert.Ignore("Requires the disposable Unity Realtime E2E Editor project.");
            if (RequestLateSdkReload())
            {
                yield return new WaitForDomainReload();
                VerifyLateSdkReload();
            }
            _previousPlayOptionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _previousPlayOptions = EditorSettings.enterPlayModeOptions;
            var scenario = _actualPlayScenario = new RequestScenario();
            // Use Unity's supported fast Play configuration so the same native
            // object can be resolved from the saved Collider identity.
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableSceneReload | EnterPlayModeOptions.DisableDomainReload;
            var edited = new Vector3(4f, 5f, 6f);
            var playOnly = new Vector3(32f, 41f, 53f);
            scenario.Box.center = edited;
            scenario.Set("_ready", true);
            scenario.EnteringPlayMode();
            Assert.That(scenario.Recovery[scenario.Before.Key].Vector, Is.EqualTo(edited));

            yield return new EnterPlayMode(false);
            var sawRealRuntimeValue = false;
            Exception failure = null;
            Vector3? saved = null;
            try
            {
                var playScene = SceneManager.GetSceneByPath(scenario.ScenePath);
                Assert.That(playScene.IsValid() && playScene.isLoaded, Is.True, "Reloaded Play fixture Scene.");
                var roots = playScene.GetRootGameObjects();
                Assert.That(roots, Has.Length.EqualTo(1));
                var runtimeBox = roots[0].GetComponent<BoxCollider>();
                Assert.That(runtimeBox != null, Is.True, "The disposable Play project must load the built-in Physics module.");
                runtimeBox.center = playOnly;
                sawRealRuntimeValue = EditorApplication.isPlaying &&
                    TeamForgeColliderProperty.TryRead(scenario.Before, out var live, out _) && live.Vector == playOnly;
                scenario.PreserveDisconnect();
                if (ReadRecoveryCheckpoint(scenario).TryGetValue(scenario.Before.Key, out var recovered)) saved = recovered.Vector;
            }
            catch (Exception error) { failure = error; }
            yield return new ExitPlayMode();

            Assert.That(failure, Is.Null);
            Assert.That(sawRealRuntimeValue, Is.True, "The fixture must resolve the changed native Collider during Play.");
            Assert.That(TeamForgeColliderSyncService.Ready, Is.False);
            Assert.That(scenario.Get<bool>("_manualRetryRequired"), Is.True);
            Assert.That(saved, Is.EqualTo(edited), "Persist the unsaved Edit value, not the Play-only value.");
            Assert.That(scenario.Recovery[scenario.Before.Key].Vector, Is.EqualTo(edited));
            Assert.That(scenario.Transport.Messages, Is.Empty);
        }

        [UnityTearDown]
        public IEnumerator CleanPrivatePlayColliderFixture()
        {
            if (Application.isBatchMode && Application.platform == RuntimePlatform.LinuxEditor)
                SessionState.EraseString(SdkReloadKey);
            if (_actualPlayScenario == null) yield break;
            if (EditorApplication.isPlaying) yield return new ExitPlayMode();
            EditorSettings.enterPlayModeOptions = _previousPlayOptions;
            EditorSettings.enterPlayModeOptionsEnabled = _previousPlayOptionsEnabled;
            _actualPlayScenario.Dispose();
            _actualPlayScenario = null;
        }

        [TestCase("peer-match", 0)]
        [TestCase("independent", 35)]
        [TestCase("newer", 42)]
        [TestCase("other-value", 55)]
        [TestCase("ui-undo", 35)]
        public void PeerBeatingReviewedColliderResubmissionRetiresOnlyTheRevertedGesture(string action, int retained)
        {
            using (var scenario = new RequestScenario())
            {
                var desired = scenario.Before.WithValue(Vector3.right * 55);
                var pending = scenario.Pending(desired);
                if (action == "ui-undo") RequestScenario.SetPendingField(pending, "HistoryDirection", -1);
                else RequestScenario.SetPendingField(pending, "ReviewedResubmission", true);
                scenario.Set("_ready", true);
                scenario.Box.center = Vector3.right * 35;
                scenario.ObserveUndo();
                var transient = scenario.Recovery[desired.Key];
                scenario.Box.center = scenario.Before.Vector;
                scenario.ObserveUndo();
                if (action == "independent") scenario.Recovery[desired.Key] = desired.WithValue(transient.Vector);
                if (action == "newer") scenario.Box.center = Vector3.right * 42;
                var remote = action == "other-value" ? desired.WithValue(Vector3.right * 81) : desired;
                scenario.Accept(remote.WithRevision(1), "peer-first", broadcast: true);
                Assert.That(scenario.Box.center, Is.EqualTo(remote.Vector));
                Assert.That(scenario.Get<object>("_pending"), Is.SameAs(pending));
                Assert.That(ReadRecoveryCheckpoint(scenario)[desired.Key].Vector,
                    Is.EqualTo(action == "newer" ? Vector3.right * 42 : desired.Vector));
                scenario.Reject(new TeamForgeComponentMessage
                {
                    requestId = "property-current", operationId = "operation-current",
                    sceneId = desired.SceneId, epoch = scenario.Get<string>("_epoch"),
                    error = "component_property_stale_revision",
                });
                Assert.That(TeamForgeColliderSyncService.Pending, Is.False);
                Assert.That(scenario.Get<IList>("Undoable"), Is.Empty);
                var checkpoint = ReadRecoveryCheckpoint(scenario);
                Assert.That(scenario.Recovery.ContainsKey(desired.Key), Is.EqualTo(retained != 0));
                Assert.That(checkpoint.ContainsKey(desired.Key), Is.EqualTo(retained != 0));
                if (retained != 0) Assert.That(checkpoint[desired.Key].Vector, Is.EqualTo(Vector3.right * retained));
                scenario.Box.center = Vector3.right * 73;
                Assert.That(scenario.FindColliderEdit(), Is.EqualTo(retained == 0));
            }
        }

        [TestCase("round-trip", 0)]
        [TestCase("independent", 35)]
        [TestCase("newer", 42)]
        [TestCase("replay", 35)]
        [TestCase("ui-undo", 35)]
        public void ReviewedColliderResubmissionRetiresOnlyItsOwnTransientGesture(string action, int retained)
        {
            using (var scenario = new RequestScenario())
            {
                var desired = scenario.Before.WithValue(Vector3.right * 55);
                var pending = scenario.Pending(desired);
                if (action == "ui-undo") RequestScenario.SetPendingField(pending, "HistoryDirection", -1);
                else RequestScenario.SetPendingField(pending, "ReviewedResubmission", true);
                scenario.Set("_ready", true);
                scenario.Box.center = Vector3.right * 35;
                scenario.ObserveUndo();
                Assert.That(scenario.Recovery[desired.Key].Vector, Is.EqualTo(Vector3.right * 35));
                scenario.Box.center = scenario.Before.Vector;
                scenario.ObserveUndo();
                Assert.That(ReadRecoveryCheckpoint(scenario)[desired.Key].Vector, Is.EqualTo(desired.Vector));
                if (action == "independent") scenario.Recovery[desired.Key] = desired.WithValue(Vector3.right * 35);
                if (action == "newer") scenario.Box.center = Vector3.right * 42;
                if (action == "replay") scenario.Tick(14);
                scenario.Accept(desired.WithRevision(1), replay: action == "replay", currentServerRevision: 1);

                Assert.That(TeamForgeColliderSyncService.Pending, Is.False);
                Assert.That(scenario.Box.center, Is.EqualTo(desired.Vector));
                Assert.That(TeamForgeColliderSyncService.CanUndo, Is.EqualTo(retained == 0));
                var checkpoint = ReadRecoveryCheckpoint(scenario);
                Assert.That(checkpoint.Count, Is.EqualTo(retained == 0 ? 0 : 1));
                Assert.That(scenario.Recovery.Count, Is.EqualTo(checkpoint.Count));
                if (retained != 0) Assert.That(checkpoint[desired.Key].Vector, Is.EqualTo(Vector3.right * retained));
            }
        }

        [TestCase("timeout")]
        [TestCase("reject")]
        [TestCase("disconnect")]
        public void UnappliedUiResubmissionPreservesDesiredValueWhenLiveValueHasNotChanged(string outcome)
        {
            using (var scenario = new RequestScenario())
            {
                var liveA = scenario.Before.Vector;
                var desiredB = new Vector3(4f, 5f, 6f);
                scenario.Box.center = liveA;
                var pending = scenario.Pending(scenario.Before.WithValue(desiredB));
                scenario.Set("_ready", true);
                scenario.Set("_epoch", "11111111-1111-4111-8111-111111111111");
                if (outcome == "timeout")
                {
                    RequestScenario.SetPendingField(pending, "SendAttempts", 3);
                    scenario.Tick(22);
                }
                else if (outcome == "reject")
                    scenario.Reject(new TeamForgeComponentMessage
                    {
                        requestId = "property-current", operationId = "operation-current",
                        sceneId = scenario.Before.SceneId, epoch = "11111111-1111-4111-8111-111111111111",
                        error = "component_snapshot_size_limit", reason = "The server did not admit the resubmission.",
                    });
                else scenario.PreserveDisconnect();

                Assert.That(TeamForgeColliderSyncService.Pending, Is.False);
                Assert.That(TeamForgeColliderSyncService.Ready, Is.False);
                Assert.That(scenario.Box.center, Is.EqualTo(liveA), "An unconfirmed UI action must not change the live Scene.");
                Assert.That(scenario.Recovery[scenario.Before.Key].Vector, Is.EqualTo(desiredB),
                    "The unchanged live value is not a new user edit and must not replace the UI's pending desired value.");
                Assert.That(scenario.Transport.Messages, Is.Empty);
                Assert.That(ReadRecoveryCheckpoint(scenario)[scenario.Before.Key].Vector, Is.EqualTo(desiredB));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PendingCheckpointForDomainReloadContainsUnappliedUiDesiredValue(bool staleInboxEntry)
        {
            using (var scenario = new RequestScenario())
            {
                var liveA = scenario.Before.Vector;
                var desiredB = new Vector3(4f, 5f, 6f);
                scenario.Box.center = liveA;
                scenario.Pending(scenario.Before.WithValue(desiredB));
                if (staleInboxEntry) scenario.Recovery[scenario.Before.Key] = scenario.Before.WithValue(liveA);
                else Assert.That(scenario.Recovery, Is.Empty, "The pending intent has not yet been copied to the recovery inbox.");
                scenario.SaveCheckpoint();

                Assert.That(ReadRecoveryCheckpoint(scenario)[scenario.Before.Key].Vector, Is.EqualTo(desiredB),
                    "Immediate Save must serialize the UI intent for domain reload even before failure/disconnect handling runs.");
                Assert.That(scenario.Box.center, Is.EqualTo(liveA));
                Assert.That(TeamForgeColliderSyncService.Pending, Is.True);
            }
        }

        [Test]
        public void NewInspectorEditAfterUiResubmissionWinsOverItsUnappliedDesiredValue()
        {
            using (var scenario = new RequestScenario())
            {
                scenario.Box.center = scenario.Before.Vector;
                var pending = scenario.Pending(scenario.Before.WithValue(new Vector3(4f, 5f, 6f)));
                var newLocalC = new Vector3(7f, 8f, 9f);
                scenario.Box.center = newLocalC;
                scenario.SaveCheckpoint();
                Assert.That(ReadRecoveryCheckpoint(scenario)[scenario.Before.Key].Vector, Is.EqualTo(newLocalC));
                RequestScenario.SetPendingField(pending, "SendAttempts", 3);
                scenario.Tick(22);

                scenario.AssertPaused();
                Assert.That(scenario.Recovery[scenario.Before.Key].Vector, Is.EqualTo(newLocalC));
                Assert.That(scenario.Box.center, Is.EqualTo(newLocalC));
            }
        }

        [Test]
        public void UserRevertToBeforeImageAfterObservedSendRemainsTheLatestLocalIntent()
        {
            using (var scenario = new RequestScenario())
            {
                var observedA = new Vector3(1f, 2f, 3f);
                scenario.Box.center = observedA;
                var pending = scenario.Pending(scenario.Before.WithValue(observedA));
                scenario.Box.center = scenario.Before.Vector;
                scenario.SaveCheckpoint();
                Assert.That(ReadRecoveryCheckpoint(scenario)[scenario.Before.Key].Vector, Is.EqualTo(scenario.Before.Vector));
                RequestScenario.SetPendingField(pending, "SendAttempts", 3);
                scenario.Tick(22);

                scenario.AssertPaused();
                Assert.That(scenario.Recovery[scenario.Before.Key].Vector, Is.EqualTo(scenario.Before.Vector),
                    "Reverting to the old server before-image is still a newer edit than the in-flight observed value.");
                Assert.That(scenario.Box.center, Is.EqualTo(scenario.Before.Vector));
            }
        }

        [TestCase("newer-edit")]
        [TestCase("fresh")]
        [TestCase("replay")]
        [TestCase("peer")]
        public void OnlyFreshOwnPropertyAcceptanceEndsAnExistingRedoBranch(string receipt)
        {
            using (var scenario = new RequestScenario())
            {
                var first = scenario.Before.WithValue(Vector3.one).WithRevision(1);
                scenario.Box.center = first.Vector;
                scenario.Pending(first);
                scenario.Accept(first);
                var inverse = scenario.Before.WithRevision(2);
                var pending = scenario.Pending(inverse);
                RequestScenario.SetPendingField(pending, "OperationId", "undo-center");
                RequestScenario.SetPendingField(pending, "Before", first);
                RequestScenario.SetPendingField(pending, "HistoryDirection", -1);
                RequestScenario.SetPendingField(pending, "Compensates", "operation-current");
                scenario.Accept(inverse, "undo-center", "operation-current");
                Assert.That(TeamForgeColliderSyncService.CanRedo, Is.True);

                var trigger = new List<TeamForgeColliderProperty>(scenario.Authoritative.Values)
                    .Find(row => row.Path == "m_IsTrigger");
                var updated = trigger.WithValue(true).WithRevision(3);
                if (receipt != "peer")
                {
                    scenario.Box.isTrigger = true;
                    pending = scenario.Pending(updated);
                    RequestScenario.SetPendingField(pending, "Before", trigger);
                    RequestScenario.SetPendingField(pending, "OperationId", "trigger");
                    if (receipt == "newer-edit") scenario.Box.isTrigger = false;
                }
                // A broadcast can have exactly the same configured user ID.
                scenario.Accept(updated, "trigger", "", receipt == "replay", receipt == "peer");
                Assert.That(TeamForgeColliderSyncService.Ready, Is.True);
                Assert.That(TeamForgeColliderSyncService.Pending, Is.False);
                Assert.That(TeamForgeColliderSyncService.CanRedo, Is.EqualTo(receipt == "peer" || receipt == "replay"));
                Assert.That(TeamForgeColliderSyncService.CanUndo, Is.EqualTo(receipt == "fresh"));
                Assert.That(scenario.Recovery.Count, Is.EqualTo(receipt == "newer-edit" ? 1 : 0));
                if (receipt == "newer-edit")
                    Assert.That(scenario.Recovery[trigger.Key].Boolean, Is.False);
            }
        }

        [TestCase(1, 0, true)]  // Typed the original value again before acceptance.
        [TestCase(1, 2, true)]  // Typed a third value.
        [TestCase(1, 1, false)] // Unchanged Inspector edit.
        [TestCase(0, 0, false)] // UI resubmission does not write the Inspector first.
        public void AcceptedColliderEditPreservesOnlyDivergentInspectorIntent(int sent, int latest, bool recover)
        {
            using (var scenario = new RequestScenario())
            {
                var desired = scenario.Before.WithValue(Vector3.one);
                scenario.Box.center = Vector3.one * sent;
                scenario.Pending(desired);
                var local = Vector3.one * latest;
                scenario.Box.center = local;
                scenario.Accept(desired.WithRevision(1));

                Assert.That(TeamForgeColliderSyncService.Pending, Is.False);
                Assert.That(TeamForgeColliderSyncService.Ready, Is.True);
                Assert.That(scenario.Authoritative[desired.Key].Revision, Is.EqualTo(1));
                Assert.That(scenario.Box.center, Is.EqualTo(desired.Vector), "The accepted value remains authoritative.");
                var checkpoint = ReadRecoveryCheckpoint(scenario);
                Assert.That(scenario.Recovery.Count, Is.EqualTo(recover ? 1 : 0));
                Assert.That(checkpoint.Count, Is.EqualTo(scenario.Recovery.Count));
                if (recover)
                {
                    Assert.That(scenario.Recovery[desired.Key].Vector, Is.EqualTo(local));
                    Assert.That(checkpoint[desired.Key].Vector, Is.EqualTo(local));
                }
            }
        }

        [Test]
        public void DirtySceneGuardIgnoresNestedFixtureBeforeMutatingTheOwnedSceneOrService()
        {
            using (var outer = new RequestScenario())
            {
                var pending = outer.Pending(outer.Before.WithValue(Vector3.one));
                outer.Set("_ready", true);
                outer.Set("_snapshotRequest", "outer-request-must-survive");
                var scene = outer.Box.gameObject.scene;
                var activeScene = SceneManager.GetActiveScene();
                var boxEntity = outer.Box.GetEntityId();
                var beforeRows = new Dictionary<string, TeamForgeColliderProperty>(outer.Authoritative);
                EditorSceneManager.MarkSceneDirty(scene);

                IgnoreException refusal = null;
                try { using (var ignored = new RequestScenario()) { } }
                catch (IgnoreException exception) { refusal = exception; }
                Assert.That(refusal, Is.Not.Null, "A dirty open Scene must stop fixture construction before any mutation.");

                Assert.That(scene.IsValid() && scene.isLoaded && scene.isDirty, Is.True);
                Assert.That(SceneManager.GetActiveScene().handle, Is.EqualTo(activeScene.handle));
                Assert.That(outer.Box.GetEntityId(), Is.EqualTo(boxEntity));
                Assert.That(outer.Get<object>("_pending"), Is.SameAs(pending));
                Assert.That(outer.Get<string>("_snapshotRequest"), Is.EqualTo("outer-request-must-survive"));
                Assert.That(TeamForgeColliderSyncService.Ready, Is.True);
                Assert.That(outer.Authoritative, Has.Count.EqualTo(beforeRows.Count));
                foreach (var pair in beforeRows) Assert.That(outer.Authoritative[pair.Key], Is.SameAs(pair.Value));
                Assert.That(outer.Recovery, Is.Empty);
                Assert.That(outer.Transport.Messages, Is.Empty);
            }
        }

        [TestCase("valid")]
        [TestCase("malformed-recovery")]
        [TestCase("foreign-recovery")]
        [TestCase("duplicate-recovery")]
        [TestCase("duplicate-confirmed")]
        [TestCase("session-overflow")]
        public void ReloadRestoresOnlyCompleteColliderPropertyCheckpoints(string kind)
        {
            using (var scenario = new RequestScenario())
            {
                var before = scenario.Before;
                var held = before.WithValue(Vector3.right * 11);
                var properties = new List<string> { before.ToWireJson() };
                var recovery = new List<string> { held.ToWireJson() };
                if (kind == "malformed-recovery") recovery.Add("{}");
                if (kind == "foreign-recovery")
                {
                    var foreign = held.ToWireJson().Replace(before.SceneId, Guid.NewGuid().ToString("N"));
                    Assert.That(TeamForgeColliderProperty.TryParseRow(foreign, out _, out _), Is.True);
                    recovery.Add(foreign);
                }
                if (kind == "duplicate-recovery") recovery.Add(held.WithValue(Vector3.right * 55).ToWireJson());
                if (kind == "duplicate-confirmed") properties.Add(before.ToWireJson());
                var json = JsonUtility.ToJson(new RecoveryCheckpoint
                {
                    sceneId = before.SceneId, scenePath = scenario.ScenePath,
                    projectId = TeamForgeConnectionService.Settings.ProjectId,
                    sessionId = TeamForgeConnectionService.Settings.SessionId,
                    properties = properties.ToArray(), recovery = recovery.ToArray(),
                });
                if (kind == "session-overflow") json = json.PadRight(2 * 1024 * 1024 + 1);
                scenario.RestoreCheckpoint(json);

                Assert.That(scenario.CheckpointJson, Is.EqualTo(json));
                Assert.That(scenario.Box.center, Is.EqualTo(before.Vector));
                Assert.That(scenario.Transport.Messages, Is.Empty);
                Assert.That(TeamForgeColliderSyncService.Ready, Is.False);
                if (kind == "valid")
                {
                    Assert.That(scenario.Authoritative[before.Key].Vector, Is.EqualTo(before.Vector));
                    Assert.That(scenario.Recovery[held.Key].Vector, Is.EqualTo(held.Vector));
                    Assert.That(scenario.Get<bool>("_manualRetryRequired"), Is.False);
                    return;
                }
                Assert.That(scenario.Recovery, Is.Empty);
                Assert.That(scenario.Authoritative, Is.Empty);
                Assert.That(scenario.Get<string>("_sceneId"), Is.Empty);
                Assert.That(scenario.Get<bool>("_manualRetryRequired"), Is.True);
                StringAssert.Contains("could not be restored", TeamForgeColliderSyncService.Status);

                scenario.ObserveUndo();
                Assert.That(scenario.CheckpointJson, Is.EqualTo(json));
                scenario.PreserveDisconnect(); // Also used on reload and quit.
                Assert.That(scenario.CheckpointJson, Is.EqualTo(json));
                StringAssert.Contains("could not be restored", TeamForgeColliderSyncService.Status);
                scenario.FirstJoinInFlight();
                scenario.Set("_sceneId", before.SceneId);
                scenario.SaveCheckpoint();
                Assert.That(scenario.CheckpointJson, Is.EqualTo(json), "A request alone is not an accepted snapshot.");
                var fresh = held.WithValue(Vector3.right * 33);
                scenario.Recovery.Add(fresh.Key, fresh);
                scenario.SaveCheckpoint();
                Assert.That(ReadRecoveryCheckpoint(scenario)[fresh.Key].Vector, Is.EqualTo(fresh.Vector),
                    "The guard must not suppress a fresh local recovery value.");
                Assert.That(scenario.Transport.Messages, Is.Empty);
            }
        }

        [TestCase("properties")]
        [TestCase("recovery")]
        [TestCase("over-limit")]
        [TestCase("empty-file")]
        [TestCase("byte-overflow")]
        [TestCase("absent")]
        public void IncompleteColliderCheckpointFromDiskSurvivesPassiveSave(string missing)
        {
            using (var scenario = new RequestScenario())
            {
                var row = scenario.Before.WithValue(Vector3.right * 11).ToWireJson();
                // Use distinct serializable envelopes to omit the field entirely.
                DiskCheckpointIdentity header = missing == "properties"
                    ? (DiskCheckpointIdentity)new RecoveryOnlyCheckpoint { recovery = new[] { row } }
                    : new ConfirmedOnlyCheckpoint { properties = new[] { row } };
                header.sceneId = scenario.Before.SceneId;
                header.scenePath = scenario.ScenePath;
                header.projectId = TeamForgeConnectionService.Settings.ProjectId;
                header.sessionId = TeamForgeConnectionService.Settings.SessionId;
                var present = missing != "absent";
                var json = present ? JsonUtility.ToJson(header) : null;
                if (missing == "over-limit")
                {
                    var rows = new string[TeamForgeColliderContract.MaximumProperties + 1];
                    for (var i = 0; i < rows.Length; i++) rows[i] = row;
                    json = JsonUtility.ToJson(new RecoveryCheckpoint
                    {
                        sceneId = header.sceneId, scenePath = header.scenePath, projectId = header.projectId, sessionId = header.sessionId,
                        properties = new[] { row }, recovery = rows,
                    });
                }
                else if (missing == "empty-file") json = string.Empty;
                else if (missing == "byte-overflow")
                {
                    json = JsonUtility.ToJson(new RecoveryCheckpoint
                    {
                        sceneId = header.sceneId, scenePath = header.scenePath, projectId = header.projectId, sessionId = header.sessionId,
                        properties = new[] { row }, recovery = new[] { row },
                    });
                    json += new string(' ', 2 * 1024 * 1024 + 1 - System.Text.Encoding.UTF8.GetByteCount(json));
                }
                else if (present) StringAssert.DoesNotContain("\"" + missing + "\":", json);
                scenario.RestoreCheckpoint(json, fromDisk: true);
                var before = scenario.CheckpointBytes;
                Assert.That(before == null, Is.EqualTo(!present));
                Assert.That(scenario.CheckpointJson, Is.Empty);
                Assert.That(scenario.Authoritative, Is.Empty);
                Assert.That(scenario.Recovery, Is.Empty);
                Assert.That(scenario.Get<bool>("_manualRetryRequired"), Is.EqualTo(present));
                Assert.That(scenario.Box.center, Is.EqualTo(scenario.Before.Vector));

                scenario.ObserveUndo();
                scenario.PreserveDisconnect();
                if (present)
                {
                    Assert.That(System.Linq.Enumerable.SequenceEqual(scenario.CheckpointBytes, before), Is.True);
                    Assert.That(scenario.CheckpointJson, Is.Empty);
                    StringAssert.Contains("could not be restored", TeamForgeColliderSyncService.Status);
                }
                else Assert.That(scenario.CheckpointJson, Is.Not.Empty);

                var fresh = scenario.Before.WithValue(Vector3.right * 33);
                scenario.Set("_sceneId", scenario.Before.SceneId);
                scenario.Recovery.Add(fresh.Key, fresh);
                scenario.SaveCheckpoint();
                Assert.That(ReadRecoveryCheckpoint(scenario)[fresh.Key].Vector, Is.EqualTo(fresh.Vector));
                Assert.That(scenario.Transport.Messages, Is.Empty);
            }
        }

        [Test]
        public void ColliderCheckpointKeepsTheLastReadableFileWhenUtf8CrossesTheByteLimit()
        {
            using (var scenario = new RequestScenario())
            {
                const int limit = 2 * 1024 * 1024;
                var utf8 = new System.Text.UTF8Encoding(false);
                // Synthetic padding in serialized metadata only, never a filesystem path.
                var label = "Assets/작업.unity";
                scenario.Set("_scenePath", label);
                scenario.SaveCheckpoint();
                var remaining = limit - utf8.GetByteCount(scenario.CheckpointJson);
                var exact = label + new string('a', remaining);
                scenario.Set("_scenePath", exact);
                Assert.That(scenario.SaveColliderCheckpointPersisted(), Is.True);
                var before = scenario.CheckpointBytes;
                Assert.That(before.Length, Is.EqualTo(limit));
                Assert.That(utf8.GetString(before) == scenario.CheckpointJson, Is.True);

                scenario.Set("_scenePath", exact + "x");
                Assert.That(scenario.SaveColliderCheckpointPersisted(), Is.False,
                    "An Editor-session checkpoint is not proof of successful disk persistence.");
                Assert.That(utf8.GetByteCount(scenario.CheckpointJson), Is.EqualTo(limit + 1));
                Assert.That(System.Linq.Enumerable.SequenceEqual(scenario.CheckpointBytes, before), Is.True);
                StringAssert.Contains("retained for this Editor session", TeamForgeColliderSyncService.EditorApplyStatus);

                scenario.Set("_scenePath", scenario.ScenePath);
                var fresh = scenario.Before.WithValue(Vector3.right * 33);
                scenario.Recovery.Add(fresh.Key, fresh);
                Assert.That(scenario.SaveColliderCheckpointPersisted(), Is.True);
                Assert.That(utf8.GetString(scenario.CheckpointBytes), Is.EqualTo(scenario.CheckpointJson));
                Assert.That(ReadRecoveryCheckpoint(scenario)[fresh.Key].Vector, Is.EqualTo(fresh.Vector));
                Assert.That(scenario.Transport.Messages, Is.Empty);
            }
        }

        [Test]
        public void ColliderCheckpointRemovesOnlyItsOwnTemporaryFileWhenFinalMoveFails()
        {
            using (var scenario = new RequestScenario())
            {
                Assert.That(scenario.SaveColliderCheckpointPersisted(), Is.True);
                var prior = scenario.CheckpointBytes;
                var path = scenario.CheckpointPath;
                var directory = Path.GetDirectoryName(path);
                var pattern = Path.GetFileName(path) + ".*.tmp";
                var sibling = path + ".unrelated.tmp";
                var backup = path + ".prior";
                var pending = scenario.Before.WithValue(Vector3.right * 41);
                scenario.Recovery.Add(pending.Key, pending);
                Assert.That(Directory.GetFiles(directory, pattern), Is.Empty);
                File.Move(path, backup);
                try
                {
                    Directory.CreateDirectory(path);
                    using (var sentinel = new FileStream(sibling, FileMode.CreateNew))
                        sentinel.WriteByte(0x5a);
                    Assert.That(scenario.SaveColliderCheckpointPersisted(), Is.False);
                    Assert.That(Directory.Exists(path), Is.True);
                    Assert.That(File.ReadAllBytes(backup), Is.EqualTo(prior));
                    Assert.That(Directory.GetFiles(directory, pattern), Is.EqualTo(new[] { sibling }));
                    Assert.That(File.ReadAllBytes(sibling), Is.EqualTo(new byte[] { 0x5a }));
                    Assert.That(ReadRecoveryCheckpoint(scenario)[pending.Key].Vector, Is.EqualTo(pending.Vector));
                }
                finally
                {
                    if (Directory.Exists(path)) Directory.Delete(path);
                    File.Move(backup, path);
                    // This fixture owns this unique slot; also clean up when testing a regression.
                    foreach (var temp in Directory.GetFiles(directory, pattern)) File.Delete(temp);
                }
                Assert.That(scenario.CheckpointBytes, Is.EqualTo(prior));
                Assert.That(scenario.SaveColliderCheckpointPersisted(), Is.True);
                Assert.That(ReadRecoveryCheckpoint(scenario)[pending.Key].Vector, Is.EqualTo(pending.Vector));
                Assert.That(scenario.Transport.Messages, Is.Empty);
            }
        }

        [Serializable] private class DiskCheckpointIdentity
        {
            public string sceneId, scenePath, projectId, sessionId;
        }
        [Serializable] private sealed class RecoveryOnlyCheckpoint : DiskCheckpointIdentity
        {
            public string[] recovery;
        }
        [Serializable] private sealed class ConfirmedOnlyCheckpoint : DiskCheckpointIdentity
        {
            public string[] properties;
        }

        private static Dictionary<string, TeamForgeColliderProperty> ReadRecoveryCheckpoint(RequestScenario scenario)
        {
            var json = scenario.CheckpointJson;
            Assert.That(json, Is.Not.Empty);
            var checkpoint = JsonUtility.FromJson<RecoveryCheckpoint>(json);
            Assert.That(checkpoint, Is.Not.Null);
            Assert.That(checkpoint.recovery, Is.Not.Null);
            var result = new Dictionary<string, TeamForgeColliderProperty>(StringComparer.Ordinal);
            foreach (var rowJson in checkpoint.recovery)
            {
                Assert.That(TeamForgeColliderProperty.TryParseRow(rowJson, out var row, out var error), Is.True, error);
                Assert.That(result.ContainsKey(row.Key), Is.False, "A pending value must not duplicate an existing recovery key.");
                result.Add(row.Key, row);
            }
            return result;
        }
        [Serializable] private sealed class RecoveryCheckpoint
        {
            public string sceneId, scenePath, projectId, sessionId;
            public string[] properties, recovery;
        }

        private sealed class RequestScenario : IDisposable
        {
            private const string Folder = "Assets/__TeamForgeColliderRequestLifecycleTests";
            private readonly TeamForgeSharedEditorStateScope shared;
            private readonly Dictionary<FieldInfo, object> scalarValues = new Dictionary<FieldInfo, object>();
            private readonly List<CollectionSnapshot> collections = new List<CollectionSnapshot>();
            private readonly FieldInfo availability;
            private readonly object previousAvailability;
            private readonly string scenePath = Folder + "/" + Guid.NewGuid().ToString("N") + ".unity";
            private string recoveryPath;
            private string sessionStateKey;
            private readonly List<(string Path, string SessionKey)> earlierCheckpointSlots =
                new List<(string Path, string SessionKey)>();
            private bool disposed;

            internal RequestScenario()
            {
                // This guard precedes all shared-state snapshots, service access,
                // connection changes, asset writes, or Scene replacement.
                for (var index = 0; index < SceneManager.sceneCount; index++)
                    if (SceneManager.GetSceneAt(index).isDirty)
                        Assert.Ignore("Collider lifecycle tests require clean open Scenes; unsaved user work was preserved.");
                shared = new TeamForgeSharedEditorStateScope();
                availability = ConnectionField("<ComponentPropertySyncAvailable>k__BackingField");
                previousAvailability = availability.GetValue(null);
                try
                {
                    // Accessing the fields also initializes the production service.
                    foreach (var field in typeof(TeamForgeColliderSyncService).GetFields(StaticFields))
                    {
                        if (field.IsLiteral) continue;
                        var value = field.GetValue(null);
                        if (field.IsInitOnly && value is IEnumerable)
                        {
                            var snapshot = new CollectionSnapshot(value);
                            collections.Add(snapshot); snapshot.Clear();
                        }
                        else if (!field.IsInitOnly) scalarValues.Add(field, value);
                    }
                    Set("_pending", null); Set("_ready", false); Set("_pin", null);
                    Set("_snapshotRequest", string.Empty); Set("_reportRequest", string.Empty);
                    Set("_awaitingJoinSnapshot", false); Set("_rejoinRequested", false);
                    Set("_manualRetryRequired", false); Set("_wasConnected", false);
                    Set("_epoch", string.Empty); Set("_requestDeadline", 0d);
                    Set("_stateProjectId", "collider-request-tests-" + Guid.NewGuid().ToString("N"));
                    Set("_stateSessionId", "isolated-lifecycle-tests");
                    ConnectionField("<State>k__BackingField").SetValue(null, TeamForgeConnectionState.Disconnected);
                    ConnectionField("_transport").SetValue(null, Transport);
                    availability.SetValue(null, true);
                    using (TeamForgeTransformSyncService.SuppressSelectionLock())
                        TeamForgeSharedEditorStateScope.SetSingleSelection(null);
                    if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "__TeamForgeColliderRequestLifecycleTests");
                    var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    Box = new GameObject("Lifecycle Collider target").AddComponent<BoxCollider>();
                    Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                    Assert.That(TeamForgeWp6InspectorProbe.TryCapture(Box, out var observed, out var error), Is.True, error);
                    foreach (var value in observed.Properties)
                    {
                        var row = TeamForgeColliderProperty.FromObservation(observed, value);
                        Authoritative.Add(row.Key, row);
                        if (row.Path == "m_Center") Before = row;
                    }
                    Set("_sceneId", observed.SceneId); Set("_scenePath", scenePath);
                    recoveryPath = (string)Invoke("LocalStatePath");
                    sessionStateKey = (string)RequiredField("StateKey").GetRawConstantValue() + Path.GetFileName(recoveryPath);
                    ConnectionField("<State>k__BackingField").SetValue(null, TeamForgeConnectionState.Connected);
                }
                catch { Dispose(); throw; }
            }

            internal BoxCollider Box { get; }
            internal string ScenePath => scenePath;
            internal TeamForgeColliderProperty Before { get; }
            internal RecordingTransport Transport { get; } = new RecordingTransport();
            internal Dictionary<string, TeamForgeColliderProperty> Authoritative => Get<Dictionary<string, TeamForgeColliderProperty>>("Authoritative");
            internal Dictionary<string, TeamForgeColliderProperty> Recovery => Get<Dictionary<string, TeamForgeColliderProperty>>("Recovery");
            internal T Get<T>(string name) => (T)RequiredField(name).GetValue(null);
            internal void Set(string name, object value) => RequiredField(name).SetValue(null, value);
            internal void Reject(TeamForgeComponentMessage message) => Invoke("HandleRejection", message);
            internal void BroadcastWhileClosed() => Invoke("OnMessage", "component_property_applied",
                JsonUtility.ToJson(new TeamForgeComponentMessage
                { type = "component_property_applied", sceneId = Before.SceneId, operationId = "peer-edit" }));
            internal void FirstJoinInFlight()
            {
                // Keep the isolated project/session ids: the checkpoint path is
                // derived from them and must never name the developer's Project.
                Set("_source", new TeamForgeComponentSource { projectUuid = "315b1ce0-5da1-4336-83ba-8ad070f38231" });
                Set("_epoch", string.Empty); Set("_structureVersion", 0);
                Set("_snapshotRequest", "first-join"); Set("_awaitingJoinSnapshot", true);
                Set("_requestDeadline", EditorApplication.timeSinceStartup + 15);
            }
            internal void Update() => Invoke("Update");
            internal void Tick(double now) => Invoke("TickPendingRequest", now);
            internal void EnteringPlayMode() => Invoke("OnPlayModeStateChanged", PlayModeStateChange.ExitingEditMode);
            internal void PreserveDisconnect() => Invoke("PreserveBeforeDisconnect");
            internal void TransportChanged(bool reconnect)
            {
                Set("_wasConnected", true);
                ConnectionField("<ConnectionId>k__BackingField").SetValue(null, string.Empty);
                ConnectionField("<State>k__BackingField").SetValue(null, TeamForgeConnectionState.Disconnected);
                Invoke("OnConnectionChanged");
                if (!reconnect) return;
                ConnectionField("<ConnectionId>k__BackingField").SetValue(null, "new-transport");
                ConnectionField("<State>k__BackingField").SetValue(null, TeamForgeConnectionState.Connected);
                Invoke("OnConnectionChanged");
            }
            internal void ObserveUndo() => Invoke("OnUndoRedo", default(UndoRedoInfo));
            internal void RecoverWithoutLock(TeamForgeColliderProperty desired, int direction, bool reviewed) =>
                Invoke("RecoverWithoutLock", Before, desired, direction, reviewed);
            internal bool FindColliderEdit() => (bool)Invoke("TryFindColliderEdit", null, null);
            internal void SaveCheckpoint() => Invoke("Save");
            internal bool SaveColliderCheckpointPersisted()
            {
                var result = new object[] { false };
                Assert.That((bool)Invoke("SaveColliderCheckpoint", result), Is.True,
                    "An existing recovery slot still accepts an in-memory checkpoint if the disk write fails.");
                return (bool)result[0];
            }
            internal string CheckpointPath => recoveryPath;
            internal byte[] CheckpointBytes => File.Exists(recoveryPath) ? File.ReadAllBytes(recoveryPath) : null;
            internal void RestoreCheckpoint(string json, bool fromDisk = false)
            {
                // Scene preparation can already checkpoint the first fixture slot.
                // Use a second, unique slot for an actual cold disk read, and never
                // overwrite the setup checkpoint or select the real Project path.
                if (fromDisk)
                {
                    earlierCheckpointSlots.Add((recoveryPath, sessionStateKey));
                    Set("_stateProjectId", "collider-request-disk-" + Guid.NewGuid().ToString("N"));
                    recoveryPath = (string)Invoke("LocalStatePath");
                    sessionStateKey = (string)RequiredField("StateKey").GetRawConstantValue() + Path.GetFileName(recoveryPath);
                    Assert.That(File.Exists(recoveryPath) || Directory.Exists(recoveryPath), Is.False,
                        "The disk fixture must own a fresh checkpoint slot.");
                    Assert.That(CheckpointJson, Is.Empty);
                    if (json != null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(recoveryPath));
                        using (var stream = new FileStream(recoveryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        using (var writer = new StreamWriter(stream)) writer.Write(json);
                    }
                }
                else SessionState.SetString(sessionStateKey, json);
                // Restore adopts the payload's Project/Session on success; keep
                // later cleanup and writes isolated in the owned fixture slot.
                var project = Get<string>("_stateProjectId");
                var session = Get<string>("_stateSessionId");
                Authoritative.Clear(); Recovery.Clear();
                Set("_sceneId", string.Empty); Set("_source", null);
                try { Invoke("Restore"); }
                finally { Set("_stateProjectId", project); Set("_stateSessionId", session); }
            }
            internal string CheckpointJson => SessionState.GetString(sessionStateKey, string.Empty);
            internal object Pending(TeamForgeColliderProperty desired)
            {
                var type = typeof(TeamForgeColliderSyncService).GetNestedType("PendingOperation", BindingFlags.NonPublic);
                Assert.That(type, Is.Not.Null);
                var pending = Activator.CreateInstance(type, true);
                Assert.That(TeamForgeColliderProperty.TryRead(desired, out var liveAtSend, out var error), Is.True, error);
                var fields = new Dictionary<string, object>
                {
                    { "Before", Before }, { "Desired", desired }, { "LiveAtSend", liveAtSend }, { "RequestId", "property-current" },
                    { "OperationId", "operation-current" }, { "SendAttempts", 1 }, { "SentAt", 10d },
                    { "Json", "{\"type\":\"component_property_set\",\"protocolVersion\":1,\"requestId\":\"property-current\",\"operationId\":\"operation-current\"}" },
                };
                foreach (var field in fields)
                    type.GetField(field.Key, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(pending, field.Value);
                Set("_pending", pending); return pending;
            }
            internal void Accept(TeamForgeColliderProperty row, string operation = "operation-current",
                string compensates = "", bool replay = false, bool broadcast = false, long currentServerRevision = 0)
            {
                var source = new TeamForgeComponentSource { scenePath = scenePath };
                var message = new TeamForgeComponentMessage
                {
                    sceneId = row.SceneId, epoch = "11111111-1111-4111-8111-111111111111",
                    requestId = broadcast ? "" : "property-current", operationId = operation,
                    baseRevision = row.Revision - 1, compensatesOperationId = compensates, replayed = replay,
                    currentServerRevision = currentServerRevision,
                    userId = TeamForgeConnectionService.Settings.UserId.Trim(), serverRevision = row.Revision,
                };
                Set("_source", source); Set("_epoch", message.epoch); Set("_structureVersion", 0);
                Set("_revision", message.baseRevision); Set("_ready", true);
                var rows = new List<TeamForgeColliderProperty>();
                var order = Get<List<string>>("RowOrder");
                order.Clear();
                foreach (var pair in Authoritative)
                {
                    order.Add(pair.Key);
                    rows.Add(pair.Key == row.Key ? row : pair.Value);
                }
                message.snapshotHash = TeamForgeColliderSnapshotDigest.Compute(source, message.epoch,
                    row.SceneId, row.Revision, rows);
                var json = row.ToWireJson();
                Invoke("ApplyOperation", message, json.Substring(0, json.Length - 1) +
                    ",\"serverRevision\":" + row.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}");
            }
            internal static object PendingField(object pending, string name) =>
                pending.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pending);
            internal static void SetPendingField(object pending, string name, object value) =>
                pending.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(pending, value);
            internal void AssertPaused()
            {
                Assert.That(TeamForgeColliderSyncService.Ready, Is.False);
                Assert.That(TeamForgeColliderSyncService.Pending, Is.False);
                Assert.That(Get<string>("_snapshotRequest"), Is.Empty);
                Assert.That(Get<bool>("_awaitingJoinSnapshot"), Is.False);
                Assert.That(Get<bool>("_rejoinRequested"), Is.False);
                Assert.That(Get<bool>("_manualRetryRequired"), Is.True);
                Assert.That(Get<double>("_requestDeadline"), Is.Zero);
            }
            private static FieldInfo RequiredField(string name) => typeof(TeamForgeColliderSyncService).GetField(name, StaticFields)
                ?? throw new MissingFieldException(typeof(TeamForgeColliderSyncService).FullName, name);
            private static FieldInfo ConnectionField(string name) => typeof(TeamForgeConnectionService).GetField(name, StaticFields)
                ?? throw new MissingFieldException(typeof(TeamForgeConnectionService).FullName, name);
            private static object Invoke(string name, params object[] arguments)
            {
                var method = typeof(TeamForgeColliderSyncService).GetMethod(name, StaticFields)
                    ?? throw new MissingMethodException(typeof(TeamForgeColliderSyncService).FullName, name);
                return method.Invoke(null, arguments);
            }
            private static void ClearOwnedCheckpoint(string path, string key)
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
                if (!string.IsNullOrEmpty(key)) SessionState.EraseString(key);
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                try
                {
                    Set("_ready", false); Set("_pending", null); Set("_scenePath", string.Empty);
                    ConnectionField("<State>k__BackingField").SetValue(null, TeamForgeConnectionState.Disconnected);
                    if (SceneManager.GetSceneByPath(scenePath).isLoaded)
                        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    AssetDatabase.DeleteAsset(scenePath);
                    if (AssetDatabase.IsValidFolder(Folder) && AssetDatabase.FindAssets(string.Empty, new[] { Folder }).Length == 0)
                        AssetDatabase.DeleteAsset(Folder);
                    foreach (var slot in earlierCheckpointSlots)
                        ClearOwnedCheckpoint(slot.Path, slot.SessionKey);
                    ClearOwnedCheckpoint(recoveryPath, sessionStateKey);
                }
                finally
                {
                    foreach (var collection in collections) collection.Restore();
                    foreach (var scalar in scalarValues) scalar.Key.SetValue(null, scalar.Value);
                    availability.SetValue(null, previousAvailability);
                    shared.Dispose();
                }
            }
        }

        private sealed class RecordingTransport : IRealtimeTransport
        {
            internal readonly List<string> Messages = new List<string>();
            public event Action Connected { add { } remove { } }
            public event Action<string> TextReceived { add { } remove { } }
            public event Action<string> Closed { add { } remove { } }
            public event Action<Exception> Faulted { add { } remove { } }
            public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public Task DisconnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public Task SendTextAsync(string text, CancellationToken cancellationToken) { Messages.Add(text); return Task.CompletedTask; }
            public void Dispose() { }
        }
        private sealed class CollectionSnapshot
        {
            private readonly object collection;
            private readonly List<DictionaryEntry> entries;
            private readonly List<object> items;
            internal CollectionSnapshot(object value)
            {
                collection = value;
                if (value is IDictionary dictionary)
                {
                    entries = new List<DictionaryEntry>();
                    foreach (DictionaryEntry entry in dictionary) entries.Add(entry);
                }
                else
                {
                    items = new List<object>();
                    foreach (var item in (IEnumerable)value) items.Add(item);
                }
            }
            internal void Clear() => collection.GetType().GetMethod("Clear").Invoke(collection, null);
            internal void Restore()
            {
                Clear();
                if (collection is IDictionary dictionary)
                    foreach (var entry in entries) dictionary.Add(entry.Key, entry.Value);
                else
                    foreach (var item in items) collection.GetType().GetMethod("Add").Invoke(collection, new[] { item });
            }
        }
    }
}
