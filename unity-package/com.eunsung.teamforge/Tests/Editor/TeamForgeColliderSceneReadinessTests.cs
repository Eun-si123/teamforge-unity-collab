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

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeColliderSceneReadinessTests
    {
        private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;

        [Test]
        public void KnownColliderSceneRequiresCurrentConnectionApplyBeforeEditsResume()
        {
            using (var scenario = new ReadinessScenario())
            {
                scenario.KnownSource();
                Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(scenario.SceneId), Is.False);
                scenario.ColliderField("_ready", true);
                scenario.ColliderField("_joinedConnection", "previous-connection");
                Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(scenario.SceneId), Is.False,
                    "A restored ready flag must not authorize the replacement socket before its snapshot applies.");
                scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
                Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(scenario.SceneId), Is.True);
            }
        }

        [Test]
        public void FreshServerRequiredSceneWaitsWithoutBlockingOtherScenesOrLegacyClients()
        {
            using (var scenario = new ReadinessScenario())
            {
                scenario.ColliderField("_source", null);
                scenario.ColliderField("_sceneId", string.Empty);
                scenario.RequiredScene(scenario.SceneId);
                Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(scenario.SceneId), Is.False);
                Assert.That(TeamForgeColliderSyncService.IsSceneEditReady("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"), Is.True);
                scenario.ConnectionField("<ComponentPropertySyncAvailable>k__BackingField", false);
                Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(scenario.SceneId), Is.True,
                    "Clients that did not negotiate Collider property synchronization retain their prior behavior.");
            }
        }

        [Test]
        public void SourceFromADifferentProjectOrSessionDoesNotGateCurrentUnrelatedScene()
        {
            using (var scenario = new ReadinessScenario())
            {
                scenario.KnownSource();
                scenario.ColliderField("_stateProjectId", TeamForgeConnectionService.Settings.ProjectId + "-other");
                Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(scenario.SceneId), Is.True);
                scenario.ColliderField("_stateProjectId", TeamForgeConnectionService.Settings.ProjectId);
                scenario.ColliderField("_stateSessionId", TeamForgeConnectionService.Settings.SessionId + "-other");
                Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(scenario.SceneId), Is.True);
            }
        }

        [Test]
        [Category("Trial")] public void NavigationSelectionRequestsALockOnlyAfterAnActualTransformEdit()
        {
            using (var scenario = new ReadinessScenario())
            {
                scenario.KnownSource();
                using (TeamForgeTransformSyncService.SuppressSelectionLock())
                {
                    Selection.activeGameObject = null;
                    Selection.activeGameObject = scenario.Box.gameObject;
                }
                Assert.That(TeamForgeTransformSyncService.TrackedObject, Is.SameAs(scenario.Box.gameObject));
                scenario.UpdateTransform();
                Assert.That(scenario.Transport.Messages, Is.Empty);

                scenario.ColliderField("_ready", true);
                scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
                scenario.UpdateTransform();
                scenario.UpdateTransform();
                Assert.That(scenario.Transport.Messages, Is.Empty,
                    "Viewing a selection across admission must leave its lock available to other editors.");

                scenario.Box.transform.localPosition += Vector3.right;
                scenario.UpdateTransform();
                scenario.UpdateTransform();
                Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(1));
                var request = TeamForgeProtocol.Deserialize<LockRequestMessage>(scenario.Transport.Messages[0]);
                Assert.That(request.type, Is.EqualTo("lock_request"));
                Assert.That(request.sceneId, Is.EqualTo(scenario.SceneId));
                Assert.That(request.objectId, Is.EqualTo(TeamForgeTransformSyncService.SelectedObjectId));
            }
        }

        [TestCase("move")]
        [TestCase("durable")]
        [TestCase("peer")]
        [TestCase("undo")]
        [TestCase("passive")]
        [TestCase("newer")]
        [TestCase("after-newer")]
        [TestCase("from-multi")]
        [Category("Trial")] public void FramedSelectionKeepsTheMoveBeforeItsFirstLock(string action)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("The disposable navigation fixture requires an idle Editor.");
            using var scenario = new ReadinessScenario(includeOther: true);
            scenario.ConnectionField("<RealtimeBatchAvailable>k__BackingField", false);
            scenario.ConnectionField("<DurableSessionRecoveryAvailable>k__BackingField", false);
            if (action == "durable") scenario.PrepareScopedRecovery();
            scenario.KnownSource();
            scenario.ColliderField("_ready", true);
            scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
            var box = scenario.Box.gameObject;
            var id = TeamForgeTransformSyncService.SelectedObjectId;
            Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(scenario.Other, out var otherId), Is.True);
            var peer = new PresenceRecord
            {
                userId = "frame-" + Guid.NewGuid().ToString("N"), connectionId = "other-editor",
                displayName = "Peer", color = "#64B5F6", sceneId = scenario.SceneId, selectedObjectId = id,
                cameraPosition = new TeamForgeVector3Dto(), cameraRotation = new TeamForgeQuaternionDto { w = 1 },
                cameraPivot = new TeamForgeVector3Dto(), cameraSize = 10,
            };
            var messages = scenario.Transport.Messages;
            TeamForgeSharedEditorStateScope.SetSingleSelection(null);
            if (action == "from-multi")
            {
                using (TeamForgeTransformSyncService.SuppressSelectionLock())
                    Selection.objects = new UnityEngine.Object[] { box, scenario.Other };
                Assert.That(Selection.gameObjects, Has.Length.EqualTo(2));
            }
            Assert.That(TeamForgePresenceService.Registry.Upsert(peer, out var error), Is.True, error);
            try { Assert.That(TeamForgePresenceService.TryFrameRemoteSelection(peer.userId), Is.True); }
            finally { TeamForgePresenceService.Registry.Remove(peer.userId); }
            Assert.That(Selection.gameObjects, Is.EqualTo(new[] { box }),
                "Framing must produce the exact live one-object selection.");
            Assert.That(TeamForgeTransformSyncService.TrackedObject, Is.SameAs(box));
            Assert.That(scenario.HasNavigationBaseline(), Is.True,
                "Framing must arm the lease-free target after Unity finishes setting selection.");
            scenario.UpdateTransform();
            Assert.That(messages, Is.Empty, "Framing must not ask for a lease.");

            var handler = typeof(TeamForgeTransformSyncService).GetMethod("OnSelectionChanged", PrivateStatic);
            var dispatch = (Action)Delegate.CreateDelegate(typeof(Action), handler);
            Selection.selectionChanged -= dispatch;
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();
            try
            {
                if (action == "undo") Undo.RecordObject(box.transform, "Move framed object");
                var updated = action == "newer" || action == "after-newer";
                if (updated)
                {
                    scenario.ReceiveLock(AcceptedTransform(new TransformUpdateMessage
                    {
                        userId = peer.userId, sceneId = scenario.SceneId, objectId = id,
                        requestId = Guid.NewGuid().ToString("N"), operationId = Guid.NewGuid().ToString("N"),
                        baseRevision = TeamForgeTransformSyncService.CurrentRevision,
                        localPosition = new TeamForgeVector3Dto { x = 43 }, localRotation = new TeamForgeQuaternionDto { w = 1 },
                        localScale = new TeamForgeVector3Dto { x = 1, y = 1, z = 1 },
                    }));
                    Assert.That(box.transform.localPosition.x, Is.EqualTo(43f));
                }
                if (action != "passive" && action != "newer") box.transform.localPosition = new Vector3(11, 12, 13);
                Undo.FlushUndoRecordObjects();
                // The multi-selection callback beats the first Update that would request a lock.
                Selection.objects = new UnityEngine.Object[] { scenario.Other, box };
                dispatch();
                Assert.That(scenario.TrackedConfirmedPosition(box).x, Is.EqualTo(updated ? 43f : 0f),
                    "Expanding the selection must neither adopt the unsent move nor use an older peer pose.");
                Assert.That(messages, Has.Count.EqualTo(2));
                var requests = new Dictionary<string, string>();
                foreach (var json in messages)
                {
                    var request = TeamForgeProtocol.Deserialize<LockRequestMessage>(json);
                    Assert.That(request.type, Is.EqualTo("lock_request"));
                    requests.Add(request.objectId, request.requestId);
                }
                messages.Clear();
                if (action == "undo")
                {
                    Undo.PerformUndo();
                    Assert.That(box.transform.localPosition, Is.EqualTo(Vector3.zero));
                }
                scenario.GrantSelectedLock(requests[otherId], otherId);
                scenario.GrantSelectedLock("stale", id);
                scenario.UpdateTransform();
                Assert.That(messages, Is.Empty, "Only the framed object's own current grant can authorize its move.");
                if (action == "peer")
                {
                    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    scenario.ReceiveLock(new LockDeniedMessage
                    {
                        type = "lock_denied", protocolVersion = TeamForgeProtocol.Version,
                        requestId = requests[id], reason = "locked_by_other_user", serverTimestampUnixMs = now,
                        lockState = new TeamForgeLockRecord
                        {
                            sceneId = scenario.SceneId, objectId = id, ownerUserId = peer.userId,
                            ownerConnectionId = peer.connectionId, ownerDisplayName = peer.displayName,
                            ownerColor = peer.color, expiresAtUnixMs = now + 60000,
                        },
                    });
                }
                else scenario.GrantSelectedLock(requests[id], id);
                scenario.Other.transform.localPosition = new Vector3(21, 22, 23);
                scenario.UpdateTransform();
                scenario.UpdateTransform();
                var sent = new Dictionary<string, float>();
                foreach (var json in messages)
                {
                    var move = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(json);
                    Assert.That(move.type, Is.EqualTo("transform_update"));
                    sent.Add(move.objectId, move.localPosition.x);
                }
                Assert.That(sent[otherId], Is.EqualTo(21f));
                var moved = action == "move" || action == "durable" || action == "after-newer" || action == "from-multi";
                Assert.That(box.transform.localPosition.x, Is.EqualTo(moved ? 11f : updated ? 43f : 0f));
                if (moved)
                {
                    Assert.That(sent.TryGetValue(id, out var published), Is.True,
                        "The real grant must publish this still-local move.");
                    Assert.That(published, Is.EqualTo(11f));
                }
                else Assert.That(sent.ContainsKey(id), Is.False);
            }
            finally
            {
                try { using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group); }
                finally { Selection.selectionChanged += dispatch; }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category("Trial")] public void ReconnectDropsOnlyTheOldSelectionTickAndStillWaitsForAdmissionAndLock(bool duringSend)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("The reconnect fixture requires an idle Editor.");
            using var scenario = new ReadinessScenario();
            scenario.ConnectionField("<DurableSessionRecoveryAvailable>k__BackingField", false);
            scenario.ConnectionField("<RealtimeBatchAvailable>k__BackingField", true);
            scenario.ConnectionField("<MaxLocksPerConnection>k__BackingField", 64);
            scenario.ConnectionField("_maxRealtimeBatchItems", 128);
            // 64 selected objects at one rate unit per second cost eight
            // seconds. Use a future deadline, not a timing-sensitive sleep.
            var deadline = EditorApplication.timeSinceStartup + 8;
            scenario.TransformField("_nextSharedTransformTickAt", deadline);
            scenario.RefreshTransformConnection();
            Assert.That(scenario.ReadTransform<double>("_nextSharedTransformTickAt"), Is.EqualTo(deadline),
                "Repeated notifications on the same connection must not reset throttling.");

            scenario.TransformField("_sharedTransformTickOpen", duringSend);
            scenario.TransformField("_sentOnSharedTransformTick", duringSend);
            scenario.ConnectionField("<State>k__BackingField", TeamForgeConnectionState.Reconnecting);
            scenario.ConnectionField("<RealtimeBatchAvailable>k__BackingField", false);
            scenario.RefreshTransformConnection();
            Assert.That(scenario.ReadTransform<bool>("_sharedTransformTickOpen"), Is.False);
            Assert.That(scenario.ReadTransform<bool>("_sentOnSharedTransformTick"), Is.False);
            scenario.UpdateTransform();
            Assert.That(scenario.Transport.Messages, Is.Empty);

            scenario.KnownSource();
            scenario.ConnectionField("<ConnectionId>k__BackingField", "new-connection");
            scenario.ConnectionField("<State>k__BackingField", TeamForgeConnectionState.Connected);
            scenario.ConnectionField("<RealtimeBatchAvailable>k__BackingField", true);
            scenario.RefreshTransformConnection();
            scenario.UpdateTransform();
            Assert.That(scenario.Transport.Messages, Is.Empty, "Scene admission still gates the new connection.");
            Assert.That(scenario.ReadTransform<double>("_nextSharedTransformTickAt"), Is.Zero);
            scenario.ColliderField("_ready", true);
            scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
            scenario.UpdateTransform();
            Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(1));
            var request = TeamForgeProtocol.Deserialize<LockRequestMessage>(scenario.Transport.Messages[0]);
            Assert.That(request.type, Is.EqualTo("lock_request"));

            scenario.Box.transform.localPosition = new Vector3(7, 0, 0);
            scenario.UpdateTransform();
            Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(1), "No move before the grant.");
            scenario.GrantSelectedLock(request.requestId);
            var beforeSend = EditorApplication.timeSinceStartup;
            scenario.UpdateTransform();
            Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(2));
            var update = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(scenario.Transport.Messages[1]);
            Assert.That(update.type, Is.EqualTo("transform_update"));
            Assert.That(update.objectId, Is.EqualTo(request.objectId));
            Assert.That(update.localPosition.x, Is.EqualTo(7f));
            Assert.That(scenario.ReadTransform<double>("_nextSharedTransformTickAt"), Is.GreaterThan(beforeSend));
        }

        [Test]
        public void ColliderReadinessBlocksLockAndTransformUntilOneAutomaticRearmForUnchangedSelection()
        {
            using (var scenario = new ReadinessScenario())
            {
                scenario.KnownSource();
                var localB = new Vector3(3f, 4f, 5f);
                scenario.Box.center = localB;
                scenario.TransformField("_dirty", true);
                var selectedId = TeamForgeTransformSyncService.SelectedObjectId;
                Assert.That(scenario.SendLock(), Is.False);
                scenario.TransformField("_selectedLockGranted", true);
                Assert.That(scenario.SendTransform(), Is.False);
                scenario.TransformField("_selectedLockGranted", false);
                scenario.UpdateTransform();
                Assert.That(scenario.Transport.Messages, Is.Empty);
                Assert.That(Selection.activeGameObject, Is.SameAs(scenario.Box.gameObject));
                Assert.That(TeamForgeTransformSyncService.TrackedObject, Is.SameAs(scenario.Box.gameObject));
                Assert.That(TeamForgeTransformSyncService.SelectedObjectId, Is.EqualTo(selectedId));
                Assert.That(scenario.ReadTransform<bool>("_dirty"), Is.True);
                Assert.That(scenario.Box.center, Is.EqualTo(localB), "Readiness gating must preserve unsent Inspector work.");

                scenario.ColliderField("_ready", true);
                scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
                scenario.UpdateTransform();
                scenario.UpdateTransform();
                Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(1));
                Assert.That(TeamForgeProtocol.TryReadEnvelope(scenario.Transport.Messages[0], out var envelope, out var error), Is.True, error);
                Assert.That(envelope.type, Is.EqualTo("lock_request"));
                var request = TeamForgeProtocol.Deserialize<LockRequestMessage>(scenario.Transport.Messages[0]);
                Assert.That(request.sceneId, Is.EqualTo(scenario.SceneId));
                Assert.That(request.objectId, Is.EqualTo(selectedId));
                Assert.That(Selection.activeGameObject, Is.SameAs(scenario.Box.gameObject),
                    "The same selected object must automatically re-arm after Collider reconciliation.");
                Assert.That(scenario.ReadTransform<bool>("_dirty"), Is.True);
                Assert.That(scenario.Box.center, Is.EqualTo(localB));
            }
        }

        [TestCase("connection_lock_limit", false)]
        [TestCase("session_lock_limit", false)]
        [TestCase("connection_lock_limit", true)]
        [TestCase("session_lock_limit", true)]
        [Category("Trial")] public void LeavingSelectionBeforeUpdateCannotConfirmALimitRefusedDrag(string code, bool durable)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("The disposable lock fixture requires an idle Editor.");
            using (var scenario = new ReadinessScenario(includeOther: true, includeThird: true))
            {
                scenario.ConnectionField("<RealtimeBatchAvailable>k__BackingField", false);
                scenario.ConnectionField("<DurableSessionRecoveryAvailable>k__BackingField", false);
                if (durable) scenario.PrepareScopedRecovery();
                var box = scenario.Box.gameObject;
                var boxId = TeamForgeTransformSyncService.SelectedObjectId;
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(scenario.Other, out var otherId), Is.True);
                var handler = typeof(TeamForgeTransformSyncService).GetMethod("OnSelectionChanged", PrivateStatic);
                var dispatch = (Action)Delegate.CreateDelegate(typeof(Action), handler);
                var messages = scenario.Transport.Messages;
                Selection.selectionChanged -= dispatch;
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    Selection.objects = new UnityEngine.Object[] { scenario.Other, box };
                    dispatch();
                    Assert.That(messages, Has.Count.EqualTo(2));
                    var requests = new Dictionary<string, string>();
                    foreach (var json in messages)
                    {
                        var request = TeamForgeProtocol.Deserialize<LockRequestMessage>(json);
                        Assert.That(request.type, Is.EqualTo("lock_request"));
                        requests.Add(request.objectId, request.requestId);
                    }
                    messages.Clear();
                    scenario.GrantSelectedLock(requests[otherId], otherId);
                    scenario.RejectTransformRequest(new ProtocolErrorMessage
                    {
                        type = "error", protocolVersion = TeamForgeProtocol.Version,
                        requestId = requests[boxId], code = code, message = "Lock budget reached.",
                    });
                    Undo.RecordObject(scenario.Third.transform, "Independent drag");
                    scenario.Third.transform.localPosition = new Vector3(41, 0, 0);
                    Undo.FlushUndoRecordObjects();
                    box.transform.localPosition = new Vector3(11, 12, 13);
                    scenario.Other.transform.localPosition = new Vector3(21, 22, 23);
                    // No Update: the next callback drops both targets at once.
                    TeamForgeSharedEditorStateScope.SetSingleSelection(null);
                    dispatch();
                    Assert.That(box.transform.localPosition, Is.EqualTo(Vector3.zero));
                    Assert.That(messages, Has.Count.EqualTo(2));
                    var move = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(messages[0]);
                    Assert.That(move.type, Is.EqualTo("transform_update"));
                    Assert.That(move.objectId, Is.EqualTo(otherId));
                    Assert.That(move.localPosition.x, Is.EqualTo(21f));
                    var release = TeamForgeProtocol.Deserialize<LockReleaseMessage>(messages[1]);
                    Assert.That(release.type, Is.EqualTo("lock_release"));
                    Assert.That(release.objectId, Is.EqualTo(otherId));
                    messages.Clear();
                    if (durable)
                    {
                        var rows = TeamForgeTransformSyncService.RecoveryRows();
                        Assert.That(rows, Has.Count.EqualTo(1));
                        Assert.That(rows[0].objectId, Is.EqualTo(otherId));
                    }
                    Undo.PerformUndo();
                    Assert.That(scenario.Third.transform.localPosition, Is.EqualTo(Vector3.zero));
                    TeamForgeSharedEditorStateScope.SetSingleSelection(box);
                    dispatch();
                    Assert.That(messages, Has.Count.EqualTo(1));
                    var retry = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]);
                    Assert.That(retry.objectId, Is.EqualTo(boxId));
                    Assert.That(retry.requestId, Is.Not.EqualTo(requests[boxId]));
                    messages.Clear();
                    scenario.GrantSelectedLock(retry.requestId, boxId);
                    scenario.UpdateTransform();
                    Assert.That(messages, Is.Empty);
                    box.transform.localPosition = new Vector3(31, 32, 33);
                    scenario.UpdateTransform();
                    Assert.That(messages, Has.Count.EqualTo(1));
                    var fresh = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(messages[0]);
                    Assert.That(fresh.type, Is.EqualTo("transform_update"));
                    Assert.That(fresh.objectId, Is.EqualTo(boxId));
                    Assert.That(fresh.localPosition.x, Is.EqualTo(31f));
                }
                finally
                {
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                    Selection.selectionChanged += dispatch;
                }
            }
        }

        private static TransformAppliedMessage AcceptedTransform(TransformUpdateMessage request) =>
            new TransformAppliedMessage
            {
                type = "transform_applied", protocolVersion = TeamForgeProtocol.Version,
                userId = request.userId, sceneId = request.sceneId, objectId = request.objectId,
                requestId = request.requestId, operationId = request.operationId,
                baseRevision = request.baseRevision, serverRevision = request.baseRevision + 1,
                localPosition = request.localPosition, localRotation = request.localRotation, localScale = request.localScale,
            };

        [TestCase("accept")]
        [TestCase("newer")]
        [TestCase("tiny-width")]
        [TestCase("tiny-intent")]
        [TestCase("before-restore")]
        [TestCase("before-submit")]
        [TestCase("missing")]
        [TestCase("unsupported")]
        [TestCase("first-layout")]
        [TestCase("different-live")]
        public void ReviewedResizeRequiresLayoutAndDoesNotOverwriteANewerWidth(string action)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("The disposable recovery fixture requires an idle Editor.");
            // Choose a representable Unity-authored delta below TeamForge's ordinary
            // 0.0001 position tolerance. Large values with only one or two float
            // steps of separation are not a reliable RectTransform fixture.
            const float tinyEdit = 0.00007f;
            var tiny = action == "tiny-intent" || action == "tiny-width" ||
                action == "before-restore" || action == "before-submit";
            var sharedWidth = tiny ? 8f : 240f;
            using (var scenario = new ReadinessScenario(ui: true, uiWidth: sharedWidth))
            {
                var first = action == "first-layout" || action == "different-live";
                scenario.PrepareScopedRecovery(positionOnly: first);
                scenario.ConnectionField("<RectTransformLayoutAvailable>k__BackingField", action != "unsupported");
                var rect = (RectTransform)scenario.Box.transform;
                var desiredWidth = action == "tiny-intent" ? sharedWidth + tinyEdit : tiny ? 9f : 260f;
                if (tiny)
                {
                    var baseline = TeamForgeTransformState.Capture(rect);
                    var withinTolerance = baseline.Clone();
                    withinTolerance.SizeDelta.x += tinyEdit;
                    Assert.That(baseline.ApproximatelyEquals(withinTolerance), Is.True,
                        "Keep the test below ordinary Transform coalescing.");
                    Assert.That(baseline.SameAuthoredLayout(withinTolerance), Is.False,
                        "The test must exercise distinct authored values.");
                }
                rect.sizeDelta = new Vector2(desiredWidth, 80);
                Assert.That(rect.sizeDelta.x.Equals(desiredWidth), Is.True,
                    "The real RectTransform must have applied the reviewed width.");
                scenario.PreserveReviewedPose(action == "tiny-intent");
                var rows = TeamForgeTransformSyncService.RecoveryRows();
                Assert.That(rows, Has.Count.EqualTo(1));
                var key = rows[0].Key;
                Assert.That(rows[0].desired.SizeDelta.x.Equals(desiredWidth), Is.True,
                    "The recovery checkpoint must preserve the authored width.");
                if (action == "before-restore")
                {
                    var newerWidth = desiredWidth + tinyEdit;
                    rect.sizeDelta = new Vector2(newerWidth, 80);
                    Assert.That(rect.sizeDelta.x.Equals(newerWidth), Is.True, "The newer local edit must be present before restore.");
                    Assert.That(TeamForgeTransformSyncService.RestoreSharedRecoveryTarget(key, out _), Is.False);
                    Assert.That(rect.sizeDelta.x.Equals(newerWidth), Is.True);
                    Assert.That(scenario.ReadPoseCheckpoint()[0].desired.SizeDelta.x.Equals(newerWidth), Is.True);
                    return;
                }
                Assert.That(TeamForgeTransformSyncService.RestoreSharedRecoveryTarget(key, out var error), Is.True, error);
                Assert.That(rect.sizeDelta.x.Equals(first ? desiredWidth : sharedWidth), Is.True);
                Assert.That(scenario.SendLock(), Is.True);
                scenario.GrantSelectedLock(TeamForgeProtocol.Deserialize<LockRequestMessage>(scenario.Transport.Messages[0]).requestId);
                scenario.Transport.Messages.Clear();
                if (action == "different-live") rect.sizeDelta = new Vector2(280, 80);
                if (action == "before-submit")
                {
                    rect.sizeDelta = new Vector2(sharedWidth + tinyEdit, 80);
                    Assert.That(rect.sizeDelta.x.Equals(sharedWidth + tinyEdit), Is.True, "The newer local edit must be present before resubmit.");
                }
                if (action == "unsupported" || action == "different-live" || action == "before-submit")
                {
                    Assert.That(TeamForgeTransformSyncService.ResubmitRecovery(key, 0, out error), Is.False);
                    if (action == "before-submit") Assert.That(rect.sizeDelta.x.Equals(sharedWidth + tinyEdit), Is.True);
                    Assert.That(scenario.Transport.Messages, Is.Empty);
                    Assert.That(scenario.ReadPoseCheckpoint()[0].desired.SizeDelta.x.Equals(desiredWidth), Is.True);
                    return;
                }
                Assert.That(TeamForgeTransformSyncService.ResubmitRecovery(key, 0, out error), Is.True, error);
                Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(1),
                    "A distinct reviewed layout must be sent, not retired as already shared.");
                var request = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(scenario.Transport.Messages[0]);
                Assert.That(request.hasRectLayout, Is.True);
                Assert.That(request.rectLayout.sizeDelta.x.Equals(desiredWidth), Is.True);
                var receipt = AcceptedTransform(request);
                receipt.hasRectLayout = action != "missing";
                receipt.rectLayout = receipt.hasRectLayout ? request.rectLayout : null;
                var expected = action == "tiny-width" ? desiredWidth + tinyEdit : action == "newer" ? 280f : desiredWidth;
                if (action == "newer" || action == "tiny-width")
                {
                    rect.sizeDelta = new Vector2(expected, 80);
                    Assert.That(rect.sizeDelta.x.Equals(expected), Is.True, "The newer native width must exist before receipt.");
                }
                scenario.ReceiveLock(receipt);
                Assert.That(rect.sizeDelta.x.Equals(action == "missing" ? sharedWidth : expected), Is.True);
                var saved = scenario.ReadPoseCheckpoint();
                if (action == "accept" || action == "first-layout" || action == "tiny-intent") Assert.That(saved, Is.Empty);
                else
                {
                    Assert.That(saved, Has.Count.EqualTo(1));
                    Assert.That(saved[0].desired.SizeDelta.x.Equals(expected), Is.True);
                }
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [Category("Trial")] public void SwitchingAwayFromPeerLockedPreviewKeepsEarlierRecovery(bool priorDraft, bool updateFirst)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("The disposable recovery fixture requires an idle Editor.");
            using var scenario = new ReadinessScenario();
            scenario.PrepareScopedRecovery();
            var live = scenario.Box.transform;
            var id = TeamForgeTransformSyncService.SelectedObjectId;
            var desired = new Vector3(11, 12, 13);
            if (priorDraft)
            {
                live.localPosition = desired;
                scenario.PreserveReviewedPose(false);
                var original = scenario.ReadPoseCheckpoint();
                Assert.That(original, Has.Count.EqualTo(1));
                Assert.That(TeamForgeTransformSyncService.RestoreSharedRecoveryTarget(original[0].Key, out var error),
                    Is.True, error);
            }
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            scenario.ReceiveLock(new LockStateMessage
            {
                type = "lock_state_changed", protocolVersion = TeamForgeProtocol.Version, serverTimestampUnixMs = now,
                lockState = new TeamForgeLockRecord
                {
                    sceneId = scenario.SceneId, objectId = id, ownerUserId = "peer", ownerConnectionId = "other-editor",
                    ownerDisplayName = "Peer", ownerColor = "#E57373", expiresAtUnixMs = now + 60000,
                },
            });
            Assert.That(TeamForgeTransformSyncService.TryGetSelectedLock(out var lease), Is.True);
            Assert.That(lease.ownerConnectionId, Is.EqualTo("other-editor"));
            Assert.That(live.localPosition, Is.EqualTo(Vector3.zero));
            live.localPosition = new Vector3(31, 32, 33);
            if (updateFirst) scenario.UpdateTransform();
            // Unity can queue selectionChanged until a later Editor tick.
            // Dispatch the actual listener once, with no Update in between.
            var handler = typeof(TeamForgeTransformSyncService).GetMethod("OnSelectionChanged", PrivateStatic);
            var dispatch = (Action)Delegate.CreateDelegate(typeof(Action), handler);
            Selection.selectionChanged -= dispatch;
            try
            {
                TeamForgeSharedEditorStateScope.SetSingleSelection(null);
                Assert.That(Selection.Contains(scenario.Box.gameObject), Is.False);
                dispatch();
                Assert.That(live.localPosition, Is.EqualTo(Vector3.zero));
                TeamForgeSharedEditorStateScope.SetSingleSelection(scenario.Box.gameObject);
                dispatch();
            }
            finally { Selection.selectionChanged += dispatch; }
            Assert.That(scenario.Transport.Messages, Is.Empty);
            var rows = scenario.ReadPoseCheckpoint();
            Assert.That(rows, Has.Count.EqualTo(priorDraft ? 1 : 0));
            if (!priorDraft) return;
            Assert.That(rows[0].desired.LocalPosition, Is.EqualTo(desired));
            Assert.That(TeamForgeTransformSyncService.ResubmitRecovery(rows[0].Key, 0, out _), Is.False);
            Assert.That(scenario.Transport.Messages, Is.Empty, "A preserved draft grants no authority.");
            var reloaded = scenario.DropAndReadPoseCheckpoint();
            Assert.That(reloaded, Has.Count.EqualTo(1));
            Assert.That(reloaded[0].desired.LocalPosition, Is.EqualTo(desired));
        }

        // The Session of the packaged Host keeps every pose until it is answered.
        [Test]
        public void ADragGoesOnWhenAnAnswerFindsANewerPose()
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("The disposable recovery fixture requires an idle Editor.");
            using (var scenario = new ReadinessScenario())
            {
                scenario.PrepareScopedRecovery();
                var messages = scenario.Transport.Messages;
                Assert.That(scenario.SendLock(), Is.True);
                scenario.GrantSelectedLock(TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]).requestId);
                messages.Clear();
                TransformUpdateMessage sent = null;
                for (var step = 1; step <= 4; step++)
                {
                    scenario.Box.transform.localPosition = new Vector3(step, 0, 0);
                    // The answer to the pose before.
                    if (sent != null) scenario.ReceiveLock(AcceptedTransform(sent));
                    Assert.That(scenario.SendTransform(), Is.True, TeamForgeTransformSyncService.SelectedLockStatus);
                    sent = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(messages[0]);
                    Assert.That(sent.localPosition.x, Is.EqualTo((float)step));
                    Assert.That(scenario.ReadPoseCheckpoint(), Has.Count.EqualTo(1));
                    messages.Clear();
                }
                scenario.ReceiveLock(AcceptedTransform(sent));
                Assert.That(TeamForgeTransformSyncService.RecoveryRows(), Is.Empty);
                Assert.That(scenario.ReadPoseCheckpoint(), Is.Empty);
            }
        }

        [TestCase("unchanged")]
        [TestCase("matching")]
        [TestCase("move")]
        [TestCase("tiny")]
        [TestCase("rotate")]
        [TestCase("scale")]
        [TestCase("discard-then-edit")]
        public void SelectedReviewedTransformReceiptKeepsNewerNativeEditAndUndo(string action)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("The disposable recovery fixture requires an idle Editor.");
            using (var scenario = new ReadinessScenario(includeOther: true))
            {
                var desired = new Vector3(11, 12, 13);
                var request = scenario.SubmitReviewedTransform(desired);
                var receipt = AcceptedTransform(request);
                var live = scenario.Box.transform;
                var edited = action != "unchanged";
                var review = edited && action != "matching";
                scenario.Transport.Messages.Clear();
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    if (edited)
                    {
                        // A separate target keeps this Undo group identifiable even on a regression.
                        Undo.RecordObjects(new UnityEngine.Object[] { live, scenario.Other.transform }, "Edit while waiting");
                        scenario.Other.transform.localPosition = Vector3.up;
                        if (action == "rotate") live.localRotation = Quaternion.Euler(0, 90, 0);
                        else if (action == "scale") live.localScale = new Vector3(1, 2, 3);
                        else live.localPosition = action == "matching" ? desired :
                            action == "tiny" ? new Vector3(0.00001f, 0, 0) : new Vector3(31, 32, 33);
                        Undo.FlushUndoRecordObjects();
                    }
                    var expected = TeamForgeTransformState.Capture(live);
                    scenario.ReceiveLock(receipt);
                    scenario.ReceiveLock(receipt);
                    Assert.That(scenario.HasPendingTransform(request.requestId), Is.False);
                    Assert.That(scenario.ReadTransform<TeamForgeTransformState>("_lastConfirmedState").LocalPosition,
                        Is.EqualTo(desired), "The shared pose advanced even if the local edit survived.");
                    Assert.That(live.localPosition, Is.EqualTo(edited ? expected.LocalPosition : desired));
                    Assert.That(live.localRotation, Is.EqualTo(expected.LocalRotation));
                    Assert.That(live.localScale, Is.EqualTo(expected.LocalScale));
                    var rows = TeamForgeTransformSyncService.RecoveryRows();
                    Assert.That(rows, Has.Count.EqualTo(review ? 1 : 0));
                    scenario.UpdateTransform();
                    if (review)
                    {
                        Assert.That(rows[0].needsReview, Is.True);
                        Assert.That(rows[0].desired.LocalPosition, Is.EqualTo(expected.LocalPosition));
                        Assert.That(rows[0].desired.LocalRotation, Is.EqualTo(expected.LocalRotation));
                        Assert.That(rows[0].desired.LocalScale, Is.EqualTo(expected.LocalScale));
                        Assert.That(TeamForgeTransformSyncService.TryRecoveryShared(rows[0].Key, out var shared, out var revision), Is.True);
                        Assert.That(revision, Is.EqualTo(receipt.serverRevision));
                        Assert.That(shared.LocalPosition, Is.EqualTo(desired));
                        Assert.That(TeamForgeTransformSyncService.DiscardRecovery(rows[0].Key, out var error), Is.True, error);
                        scenario.NotifySceneSaved();
                        Assert.That(TeamForgeTransformSyncService.RecoveryRows(), Is.Empty,
                            "A passive save must not recreate the explicitly discarded edit.");
                        scenario.UpdateTransform();
                    }
                    Assert.That(scenario.Transport.Messages, Is.Empty, "Neither a receipt nor discarding review publishes a pose.");
                    if (action == "unchanged" || action == "discard-then-edit")
                    {
                        // Verify the next native gesture independently: performing Undo
                        // on two objects can also change Unity's active selection and emit
                        // lock traffic. That is not the follow-up gesture tested here.
                        live.localPosition = new Vector3(41, 42, 43);
                        scenario.TransformField("_nextTransformSendAt", 0d);
                        scenario.UpdateTransform();
                        Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(1),
                            "Follow-up messages: " + string.Join(", ", scenario.Transport.Messages.ConvertAll(
                                json => TeamForgeProtocol.Deserialize<ProtocolEnvelope>(json)?.type)));
                        var next = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(scenario.Transport.Messages[0]);
                        Assert.That(next.type, Is.EqualTo("transform_update"));
                        Assert.That(next.objectId, Is.EqualTo(request.objectId));
                        Assert.That(next.sceneId, Is.EqualTo(request.sceneId));
                        Assert.That(next.localPosition.x, Is.EqualTo(41f));
                    }
                    else if (edited)
                    {
                        Undo.PerformUndo();
                        Assert.That(scenario.Other.transform.localPosition, Is.EqualTo(Vector3.zero));
                        Assert.That(live.localPosition, Is.EqualTo(Vector3.zero));
                        Assert.That(live.localRotation, Is.EqualTo(Quaternion.identity));
                        Assert.That(live.localScale, Is.EqualTo(Vector3.one));
                    }
                }
                finally
                {
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                }
            }
        }

        [TestCase("accepted")]
        [TestCase("rejected")]
        [TestCase("drop")]
        [TestCase("drop-after-switch")]
        [TestCase("drop-logical-family")]
        public void RevertedTransformCheckpointFollowsReviewOutcome(string outcome)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("The disposable recovery fixture requires an idle Editor.");
            var logical = outcome == "drop-logical-family";
            using var scenario = new ReadinessScenario(includeOther: true, logicalFamily: logical);
            var desired = new Vector3(11, 12, 13);
            var request = scenario.SubmitReviewedTransform(desired);
            var live = scenario.Box.transform;
            live.localPosition = new Vector3(0.00005f, 0, 0);
            scenario.NotifySceneSaved();
            var saved = scenario.ReadPoseCheckpoint();
            Assert.That(saved, Has.Count.EqualTo(1));
            Assert.That(saved[0].desired.LocalPosition, Is.EqualTo(live.localPosition));

            if (logical)
            {
                Assert.That(TeamForgeHierarchyIdentityRegistry.IsSessionCanonicalLogicalId(saved[0].objectId), Is.True);
                Assert.That(TeamForgeHierarchyIdentityRegistry.IsSessionCanonicalLogicalId(saved[0].parentObjectId), Is.True);
            }
            if (outcome == "drop-after-switch" || logical)
            {
                // EditMode can deliver Selection.selectionChanged on a later
                // tick. Dispatch the real listener exactly once before the drop.
                var handler = typeof(TeamForgeTransformSyncService).GetMethod("OnSelectionChanged", PrivateStatic);
                var dispatch = (Action)Delegate.CreateDelegate(typeof(Action), handler);
                Selection.selectionChanged -= dispatch;
                try
                {
                    using (TeamForgeTransformSyncService.SuppressSelectionLock())
                    {
                        TeamForgeSharedEditorStateScope.SetSingleSelection(scenario.Other);
                        Assert.That(Selection.activeGameObject, Is.SameAs(scenario.Other));
                        dispatch();
                    }
                }
                finally { Selection.selectionChanged += dispatch; }
                Assert.That(TeamForgeTransformSyncService.TrackedObject, Is.SameAs(scenario.Other));
                Assert.That(scenario.HasPendingTransform(request.requestId), Is.True);
            }
            live.localPosition = Vector3.zero;
            if (outcome == "drop" || outcome == "drop-after-switch" || logical)
            {
                scenario.Transport.Messages.Clear();
                var dropped = scenario.DropAndReadPoseCheckpoint();
                Assert.That(scenario.Transport.Messages, Is.Empty);
                Assert.That(live.localPosition, Is.EqualTo(Vector3.zero));
                Assert.That(dropped, Has.Count.EqualTo(1));
                Assert.That(dropped[0].desired.LocalPosition, Is.EqualTo(desired));
                Assert.That(dropped[0].needsReview, Is.True);
                if (logical)
                {
                    Assert.That(dropped[0].objectId, Is.EqualTo(saved[0].objectId));
                    Assert.That(dropped[0].parentObjectId, Is.EqualTo(saved[0].parentObjectId));
                    Assert.That(TeamForgeHierarchyIdentityRegistry.IsSessionCanonicalLogicalId(dropped[0].objectId), Is.False);
                    Assert.That(TeamForgeHierarchyIdentityRegistry.IsSessionCanonicalLogicalId(dropped[0].parentObjectId), Is.False);
                }
            }
            else if (outcome == "rejected")
            {
                scenario.RejectTransformRequest(new ProtocolErrorMessage
                {
                    type = "error", protocolVersion = TeamForgeProtocol.Version,
                    requestId = request.requestId, code = "transform_recovery_conflict", message = "The shared Transform changed after review.",
                });
                var remaining = scenario.ReadPoseCheckpoint();
                Assert.That(remaining, Has.Count.EqualTo(1));
                Assert.That(remaining[0].desired.LocalPosition, Is.EqualTo(desired));
                Assert.That(live.localPosition, Is.EqualTo(Vector3.zero));
            }
            else
            {
                scenario.ReceiveLock(AcceptedTransform(request));
                Assert.That(scenario.ReadPoseCheckpoint(), Is.Empty);
                Assert.That(live.localPosition, Is.EqualTo(desired));
            }
            Assert.That(scenario.HasPendingTransform(request.requestId), Is.False);
        }

        [TestCase("switch")]
        [TestCase("clear")]
        [TestCase("newer")]
        [TestCase("tiny")]
        [TestCase("tiny-save")]
        [TestCase("tiny-save-revert")]
        [TestCase("tiny-return-after-switch")]
        [TestCase("save-revert")]
        [TestCase("matching")]
        [TestCase("after-deselect")]
        [TestCase("reparent")]
        [Category("Trial")] public void ReviewedTransformReceiptFollowsItsObjectNotTheActiveSelection(string action)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("The disposable recovery fixture requires an idle Editor.");
            using (var scenario = new ReadinessScenario(includeOther: true))
            {
                var target = scenario.Box.gameObject;
                var desired = new Vector3(11, 12, 13);
                var afterSwitch = action == "tiny-return-after-switch";
                var reverted = action == "tiny-save-revert" || action == "save-revert" || afterSwitch;
                var tiny = action == "tiny" || action == "tiny-save" || action == "tiny-save-revert" || afterSwitch;
                var newer = tiny ? new Vector3(0.00005f, 0, 0) : new Vector3(31, 32, 33);
                var otherPose = new Vector3(21, 22, 23);
                var request = scenario.SubmitReviewedTransform(desired);
                Assert.That(target.transform.localPosition, Is.EqualTo(Vector3.zero),
                    "The explicit request waits for acceptance; there is no optimistic move.");
                Assert.That(scenario.HasPendingTransform(request.requestId), Is.True);
                var receipt = AcceptedTransform(request);

                var handler = typeof(TeamForgeTransformSyncService).GetMethod("OnSelectionChanged", PrivateStatic);
                var dispatch = (Action)Delegate.CreateDelegate(typeof(Action), handler);
                Selection.selectionChanged -= dispatch;
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    var checkpointed = action == "newer" || (tiny && !reverted);
                    var changed = checkpointed || action == "matching" || action == "after-deselect";
                    void MoveAgain()
                    {
                        Undo.RecordObject(target.transform, "Edit before receipt");
                        target.transform.localPosition = action == "matching" ? desired : newer;
                        Undo.FlushUndoRecordObjects();
                    }
                    if (changed && action != "after-deselect") MoveAgain();
                    if (reverted) target.transform.localPosition = newer;
                    if (action == "tiny-save" || reverted)
                    {
                        scenario.NotifySceneSaved();
                        var intermediate = scenario.ReadPoseCheckpoint();
                        Assert.That(intermediate, Has.Count.EqualTo(1));
                        Assert.That(intermediate[0].desired.LocalPosition, Is.EqualTo(newer));
                        if (reverted && !afterSwitch) target.transform.localPosition = Vector3.zero;
                    }
                    var active = action == "clear" ? null : scenario.Other;
                    TeamForgeSharedEditorStateScope.SetSingleSelection(active);
                    dispatch();
                    // A script or locked Inspector can still change the unselected Transform.
                    // It has no tracked draft, but its local value and Undo must survive.
                    if (action == "after-deselect") MoveAgain();
                    if (afterSwitch) target.transform.localPosition = Vector3.zero;
                    if (active != null)
                    {
                        Undo.IncrementCurrentGroup();
                        Undo.RecordObject(active.transform, "Edit unrelated selection");
                        active.transform.localPosition = otherPose;
                        Undo.FlushUndoRecordObjects();
                    }
                    if (action == "reparent") target.transform.SetParent(scenario.Other.transform, false);
                    Assert.That(scenario.HasPendingTransform(request.requestId), Is.True);
                    scenario.Transport.Messages.Clear();
                    scenario.ReceiveLock(receipt);
                    scenario.ReceiveLock(receipt);
                    Assert.That(scenario.Transport.Messages, Is.Empty, "Neither receipt may resend or change the new lock.");
                    Assert.That(scenario.HasPendingTransform(request.requestId), Is.False);
                    Assert.That(TeamForgeTransformSyncService.TrackedObject, Is.SameAs(active));
                    var expected = checkpointed || action == "after-deselect" ? newer :
                        action == "reparent" ? Vector3.zero : desired;
                    Assert.That(target.transform.localPosition, Is.EqualTo(expected));
                    var rows = TeamForgeTransformSyncService.RecoveryRows();
                    Assert.That(rows, Has.Count.EqualTo(checkpointed ? 1 : 0));
                    if (reverted) Assert.That(scenario.ReadPoseCheckpoint(), Is.Empty);
                    if (checkpointed)
                    {
                        Assert.That(rows[0].needsReview, Is.True);
                        Assert.That(rows[0].desired.LocalPosition, Is.EqualTo(newer));
                        var saved = scenario.ReadPoseCheckpoint();
                        Assert.That(saved, Has.Count.EqualTo(1));
                        Assert.That(saved[0].desired.LocalPosition, Is.EqualTo(newer));
                    }
                    if (active != null)
                    {
                        Assert.That(active.transform.localPosition, Is.EqualTo(otherPose));
                        Undo.PerformUndo();
                        Assert.That(active.transform.localPosition, Is.EqualTo(Vector3.zero));
                        Assert.That(target.transform.localPosition, Is.EqualTo(expected));
                    }
                    if (changed)
                    {
                        Undo.PerformUndo();
                        Assert.That(target.transform.localPosition, Is.EqualTo(Vector3.zero), "The newer local Undo survives.");
                    }
                }
                finally
                {
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                    Selection.selectionChanged += dispatch;
                }
            }
        }

        [TestCase("extend")]
        [TestCase("shrink")]
        [TestCase("remove")]
        [TestCase("undo")]
        [TestCase("redo")]
        [TestCase("ready-before-change")]
        [Category("Trial")] public void SelectionChangeBeforeSceneAdmissionKeepsOnlyContinuousFirstDrags(string action)
        {
            using (var scenario = new ReadinessScenario(includeOther: true))
            {
                scenario.KnownSource();
                scenario.ConnectionField("<RealtimeBatchAvailable>k__BackingField", false);
                scenario.ConnectionField("<DurableSessionRecoveryAvailable>k__BackingField", false);
                var messages = scenario.Transport.Messages;
                var box = scenario.Box.gameObject;
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(box, out var boxId), Is.True);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(scenario.Other, out var otherId), Is.True);

                Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(scenario.SceneId), Is.False);
                var handler = typeof(TeamForgeTransformSyncService).GetMethod("OnSelectionChanged", PrivateStatic);
                var dispatch = (Action)Delegate.CreateDelegate(typeof(Action), handler);
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                // Batch Editors can defer or coalesce Selection changes. Drive
                // each transition once through the real production handler.
                Selection.selectionChanged -= dispatch;
                try
                {
                    TeamForgeSharedEditorStateScope.SetSingleSelection(null);
                    dispatch();
                    Assert.That(TeamForgeTransformSyncService.TrackedSelectionCount, Is.EqualTo(0));
                    if (action == "shrink") Selection.objects = new UnityEngine.Object[] { scenario.Other, box };
                    else TeamForgeSharedEditorStateScope.SetSingleSelection(box);
                    dispatch();
                    Assert.That(TeamForgeTransformSyncService.TrackedSelectionCount, Is.EqualTo(action == "shrink" ? 2 : 1));
                    Assert.That(TeamForgeTransformSyncService.TrackedObject, Is.SameAs(Selection.activeGameObject));
                    Assert.That(TeamForgeTransformSyncService.SelectedObjectId,
                        Is.EqualTo(Selection.activeGameObject == scenario.Other ? otherId : boxId));
                    Assert.That(scenario.ReadTransform<bool>("_awaitingColliderScene"), Is.True);
                    if (action == "undo" || action == "redo") Undo.RecordObject(box.transform, "Pre-admission drag");
                    box.transform.localPosition = new Vector3(11, 12, 13);
                    Undo.FlushUndoRecordObjects();
                    scenario.UpdateTransform();
                    Assert.That(messages, Is.Empty);
                    void Admit()
                    {
                        scenario.ColliderField("_ready", true);
                        scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
                    }
                    if (action == "ready-before-change") Admit();
                    if (action == "remove") TeamForgeSharedEditorStateScope.SetSingleSelection(scenario.Other);
                    else if (action == "shrink") TeamForgeSharedEditorStateScope.SetSingleSelection(box);
                    else Selection.objects = new UnityEngine.Object[] { scenario.Other, box };
                    dispatch();
                    Assert.That(TeamForgeTransformSyncService.TrackedObject, Is.SameAs(Selection.activeGameObject));
                    if (action == "undo" || action == "redo")
                    {
                        Undo.PerformUndo();
                        Assert.That(box.transform.localPosition, Is.EqualTo(Vector3.zero));
                        if (action == "redo") Undo.PerformRedo();
                    }
                    if (action != "shrink") scenario.Other.transform.localPosition = new Vector3(21, 22, 23);
                    if (action != "ready-before-change")
                    {
                        scenario.UpdateTransform();
                        Assert.That(messages, Is.Empty);
                        Admit();
                    }
                    scenario.UpdateTransform();
                    scenario.UpdateTransform();
                    var requests = new Dictionary<string, string>();
                    foreach (var json in messages)
                    {
                        var request = TeamForgeProtocol.Deserialize<LockRequestMessage>(json);
                        Assert.That(request.type, Is.EqualTo("lock_request"));
                        requests.Add(request.objectId, request.requestId);
                    }
                    Assert.That(requests.Count, Is.EqualTo(action == "remove" || action == "shrink" ? 1 : 2));
                    Assert.That(requests.ContainsKey(boxId), Is.EqualTo(action != "remove"));
                    Assert.That(requests.ContainsKey(otherId), Is.EqualTo(action != "shrink"));
                    messages.Clear();
                    foreach (var request in requests) scenario.GrantSelectedLock(request.Value, request.Key);
                    scenario.UpdateTransform();
                    var sent = new Dictionary<string, float>();
                    foreach (var json in messages)
                    {
                        var move = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(json);
                        Assert.That(move.type, Is.EqualTo("transform_update"));
                        sent.Add(move.objectId, move.localPosition.x);
                    }
                    Assert.That(sent.ContainsKey(boxId), Is.EqualTo(action != "undo" && action != "remove"),
                        "A continuously selected drag must not become the baseline while waiting for admission.");
                    Assert.That(sent.ContainsKey(otherId), Is.EqualTo(action != "shrink"));
                    if (sent.ContainsKey(boxId)) Assert.That(sent[boxId], Is.EqualTo(11f));
                    if (sent.ContainsKey(otherId)) Assert.That(sent[otherId], Is.EqualTo(21f));
                }
                finally
                {
                    try { using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group); }
                    finally { Selection.selectionChanged += dispatch; }
                }
            }
        }

        [Serializable]
        private sealed class LockRequestBatch
        {
            public LockRequestMessage[] messages;
        }

        [TestCase(64)]
        [TestCase(128)] // The server's default per-connection lock budget.
        [TestCase(256)]
        [Category("Trial")] public void ChangingOneMemberOfALargeNativeSelectionTouchesOnlyThatMembersLease(int capacity)
        {
            using var scenario = new ReadinessScenario(includeOther: true, extraCount: capacity - 2);
            scenario.KnownSource();
            scenario.ColliderField("_ready", true);
            scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
            scenario.ConnectionField("<RealtimeBatchAvailable>k__BackingField", true);
            scenario.ConnectionField("<MaxLocksPerConnection>k__BackingField", capacity);
            scenario.ConnectionField("_maxRealtimeBatchItems", capacity * 2);
            scenario.ConnectionField("<DurableSessionRecoveryAvailable>k__BackingField", false);
            var group = new List<GameObject>(scenario.Extra) { scenario.Box.gameObject };
            var messages = scenario.Transport.Messages;
            var dispatch = (Action)Delegate.CreateDelegate(typeof(Action),
                typeof(TeamForgeTransformSyncService).GetMethod("OnSelectionChanged", PrivateStatic));
            Selection.selectionChanged -= dispatch;
            try
            {
                Selection.objects = group.ToArray();
                dispatch();
                var requests = new HashSet<string>(StringComparer.Ordinal);
                foreach (var frame in messages.ToArray())
                {
                    var items = JsonUtility.FromJson<ProtocolEnvelope>(frame).type == TeamForgeRealtimeBatch.BatchType
                        ? JsonUtility.FromJson<LockRequestBatch>(frame).messages
                        : new[] { JsonUtility.FromJson<LockRequestMessage>(frame) };
                    foreach (var item in items)
                    {
                        Assert.That(item.type, Is.EqualTo("lock_request"));
                        Assert.That(requests.Add(item.objectId), Is.True);
                        scenario.GrantSelectedLock(item.requestId, item.objectId);
                    }
                }
                Assert.That(requests.Count, Is.EqualTo(capacity - 1));
                messages.Clear();
                group.Insert(0, scenario.Other);
                Selection.objects = group.ToArray();
                dispatch();
                Assert.That(TeamForgeTransformSyncService.TrackedSelectionCount, Is.EqualTo(capacity));
                Assert.That(messages, Has.Count.EqualTo(1), "The previously selected objects must not be released or requested again.");
                var added = JsonUtility.FromJson<LockRequestMessage>(messages[0]);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(scenario.Other, out var addedId), Is.True);
                Assert.That(added.type, Is.EqualTo("lock_request"));
                Assert.That(added.objectId, Is.EqualTo(addedId));
                scenario.GrantSelectedLock(added.requestId, added.objectId);
                group.Remove(scenario.Other);
                messages.Clear();
                Selection.objects = group.ToArray();
                dispatch();
                Assert.That(messages, Has.Count.EqualTo(1));
                var removed = JsonUtility.FromJson<LockReleaseMessage>(messages[0]);
                Assert.That(removed.type, Is.EqualTo("lock_release"));
                Assert.That(removed.objectId, Is.EqualTo(addedId));
                Assert.That(TeamForgeTransformSyncService.TrackedSelectionCount, Is.EqualTo(capacity - 1));
            }
            finally { Selection.selectionChanged += dispatch; }
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category("Trial")] public void NativeGroupSelectionKeepsOnlyUnchangedOwnedLocks(bool editBeforeRegroup)
        {
            using var scenario = new ReadinessScenario(includeOther: true);
            scenario.KnownSource();
            scenario.ColliderField("_ready", true);
            scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
            scenario.ConnectionField("<RealtimeBatchAvailable>k__BackingField", false);
            scenario.ConnectionField("<DurableSessionRecoveryAvailable>k__BackingField", false);

            var messages = scenario.Transport.Messages;
            var box = scenario.Box.gameObject;
            var boxId = TeamForgeTransformSyncService.SelectedObjectId;
            Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(scenario.Other, out var otherId), Is.True);
            var dispatch = (Action)Delegate.CreateDelegate(typeof(Action),
                typeof(TeamForgeTransformSyncService).GetMethod("OnSelectionChanged", PrivateStatic));
            Selection.selectionChanged -= dispatch;
            try
            {
                Assert.That(scenario.SendLock(), Is.True);
                scenario.GrantSelectedLock(TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]).requestId, boxId);
                messages.Clear();
                if (editBeforeRegroup) box.transform.localPosition = new Vector3(11f, 12f, 13f);
                Selection.objects = new UnityEngine.Object[] { scenario.Other, box };
                dispatch();
                Assert.That(TeamForgeTransformSyncService.TrackedSelectionCount, Is.EqualTo(2));
                Assert.That(Selection.gameObjects, Is.EquivalentTo(new[] { box, scenario.Other }));
                if (editBeforeRegroup)
                {
                    var final = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(messages[0]);
                    Assert.That(final.type, Is.EqualTo("transform_update"));
                    Assert.That(final.objectId, Is.EqualTo(boxId));
                    Assert.That(final.localPosition.x, Is.EqualTo(11f));
                    var released = TeamForgeProtocol.Deserialize<LockReleaseMessage>(messages[1]);
                    Assert.That(released.type, Is.EqualTo("lock_release"));
                    Assert.That(released.objectId, Is.EqualTo(boxId));
                    return; // The ordinary dirty target followed its original final-send path.
                }

                Assert.That(messages, Has.Count.EqualTo(1), "An unchanged owned target needs no release or reacquisition.");
                var added = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]);
                Assert.That(added.type, Is.EqualTo("lock_request"));
                Assert.That(added.objectId, Is.EqualTo(otherId));
                scenario.GrantSelectedLock(added.requestId, otherId);
                messages.Clear();
                TeamForgeSharedEditorStateScope.SetSingleSelection(box);
                dispatch();
                Assert.That(messages, Has.Count.EqualTo(1));
                var removed = TeamForgeProtocol.Deserialize<LockReleaseMessage>(messages[0]);
                Assert.That(removed.type, Is.EqualTo("lock_release"));
                Assert.That(removed.objectId, Is.EqualTo(otherId));
                messages.Clear();
                box.transform.localPosition = new Vector3(21f, 22f, 23f);
                scenario.UpdateTransform();
                Assert.That(messages, Has.Count.EqualTo(1), "The original live grant still authorizes the next local edit.");
                var move = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(messages[0]);
                Assert.That(move.type, Is.EqualTo("transform_update"));
                Assert.That(move.objectId, Is.EqualTo(boxId));
                Assert.That(move.localPosition.x, Is.EqualTo(21f));
            }
            finally { Selection.selectionChanged += dispatch; }
        }

        [TestCase("before-admission")]
        [TestCase("waiting-for-lock")]
        [TestCase("granted")]
        [TestCase("granted-with-move")]
        [TestCase("notify-same")]
        [TestCase("notify-replace")]
        [TestCase("wire-navigate")]
        [TestCase("notify-remote")]
        [Category("Trial")] public void ShrinkingSelectionDuringRenameEndsOnlyTheRemovedTargets(string timing)
        {
            var navigate = timing == "wire-navigate";
            var remote = timing == "notify-remote";
            var replace = timing == "notify-replace" || navigate || remote;
            var reenter = timing == "notify-same" || replace;
            var finalMove = timing == "granted-with-move" || reenter;
            using var scenario = new ReadinessScenario(includeOther: true, includeThird: replace);
            scenario.KnownSource();
            scenario.ConnectionField("<RealtimeBatchAvailable>k__BackingField", false);
            scenario.ConnectionField("<DurableSessionRecoveryAvailable>k__BackingField", false);
            scenario.ConnectionField("<HierarchySyncAvailable>k__BackingField", true);
            typeof(TeamForgeAuthorityView).GetMethod("ObserveConnection", PrivateStatic).Invoke(null, null);
            scenario.HierarchyField("_wasConnected", true);
            scenario.HierarchyField("_receivedSnapshot", true);
            scenario.HierarchyField("_recoveryBlocked", false);
            void Admit()
            {
                scenario.ColliderField("_ready", true);
                scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
            }
            var deferred = timing == "before-admission";
            var pending = timing == "waiting-for-lock";
            if (!deferred) Admit();
            var handler = typeof(TeamForgeTransformSyncService).GetMethod("OnSelectionChanged", PrivateStatic);
            var dispatch = (Action)Delegate.CreateDelegate(typeof(Action), handler);
            var registry = scenario.ReadHierarchy<TeamForgeHierarchyRegistry>("Authoritative");
            var messages = scenario.Transport.Messages;
            var shared = new TeamForgeHierarchyState();
            Selection.selectionChanged -= dispatch;
            try
            {
                var box = scenario.Box.gameObject;
                Selection.objects = new UnityEngine.Object[] { box, scenario.Other };
                dispatch();
                Assert.That(TeamForgeTransformSyncService.TrackedSelectionCount, Is.EqualTo(2));
                var kept = Selection.activeGameObject;
                var removed = kept == box ? scenario.Other : box;
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(kept, out var keptId), Is.True);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(removed, out var removedId), Is.True);
                var requests = new Dictionary<string, string>();
                foreach (var json in messages)
                {
                    var request = TeamForgeProtocol.Deserialize<LockRequestMessage>(json);
                    Assert.That(request.type, Is.EqualTo("lock_request"));
                    requests.Add(request.objectId, request.requestId);
                }
                Assert.That(requests.Count, Is.EqualTo(deferred ? 0 : 2));
                messages.Clear();
                if (!pending)
                    foreach (var request in requests) scenario.GrantSelectedLock(request.Value, request.Key);

                shared.SceneId = scenario.SceneId;
                shared.ObjectId = keptId;
                shared.Name = kept.name;
                shared.SiblingIndex = kept.transform.GetSiblingIndex();
                shared.Transform = TeamForgeTransformState.Capture(kept.transform);
                registry.Upsert(shared);
                kept.name += " renamed";
                kept.transform.localPosition = new Vector3(11, 12, 13);
                if (finalMove) removed.transform.localPosition = new Vector3(21, 22, 23);
                Assert.That(TeamForgeHierarchySyncService.IsReconciliationPendingFor(scenario.SceneId, keptId, kept), Is.True);
                TeamForgeSharedEditorStateScope.SetSingleSelection(kept);
                using (TeamForgeRemoteApplyScope.Enter()) dispatch();
                Assert.That(messages, Is.Empty, "A selection callback during remote apply must stay passive.");
                // Re-enter through the public notification, not a mock
                // focus switch. A navigation must not auto-lock a new target.
                var callbacks = 0;
                void OnChanged()
                {
                    TeamForgeTransformSyncService.Changed -= OnChanged;
                    TeamForgeConnectionService.Changed -= OnChanged;
                    callbacks++;
                    using var apply = remote ? TeamForgeRemoteApplyScope.Enter() : null;
                    using var suppress = navigate ? TeamForgeTransformSyncService.SuppressSelectionLock() : null;
                    if (replace) TeamForgeSharedEditorStateScope.SetSingleSelection(scenario.Third);
                    dispatch();
                }
                if (navigate) TeamForgeConnectionService.Changed += OnChanged;
                else if (reenter) TeamForgeTransformSyncService.Changed += OnChanged;
                try { dispatch(); }
                finally
                {
                    TeamForgeTransformSyncService.Changed -= OnChanged;
                    TeamForgeConnectionService.Changed -= OnChanged;
                }
                Assert.That(callbacks, Is.EqualTo(reenter ? 1 : 0));
                Assert.That(TeamForgeTransformSyncService.TrackedSelectionCount, Is.EqualTo(1));
                Assert.That(TeamForgeTransformSyncService.TrackedObject, Is.SameAs(replace ? scenario.Third : kept));
                if (pending)
                {
                    Assert.That(messages, Is.Empty);
                    scenario.GrantSelectedLock(requests[removedId], removedId);
                    scenario.GrantSelectedLock(requests[keptId], keptId);
                }
                if (finalMove)
                {
                    var last = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(messages[0]);
                    Assert.That(last.type, Is.EqualTo("transform_update"));
                    Assert.That(last.objectId, Is.EqualTo(removedId));
                    Assert.That(last.localPosition.x, Is.EqualTo(21f));
                    messages.RemoveAt(0);
                }
                void CheckRelease(string objectId)
                {
                    Assert.That(messages, Is.Not.Empty);
                    var release = TeamForgeProtocol.Deserialize<LockReleaseMessage>(messages[0]);
                    Assert.That(release.type, Is.EqualTo("lock_release"));
                    Assert.That(release.objectId, Is.EqualTo(objectId));
                    messages.RemoveAt(0);
                }
                if (!deferred) CheckRelease(removedId);
                if (replace)
                {
                    CheckRelease(keptId);
                    Assert.That(messages, Has.Count.EqualTo(navigate || remote ? 0 : 1));
                    if (navigate || remote) return;
                    var request = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]);
                    Assert.That(request.type, Is.EqualTo("lock_request"));
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(scenario.Third, out var thirdId), Is.True);
                    Assert.That(request.objectId, Is.EqualTo(thirdId));
                    return;
                }
                Assert.That(messages, Is.Empty);

                removed.transform.localPosition = new Vector3(31, 32, 33);
                if (deferred) Admit();
                scenario.UpdateTransform();
                Assert.That(messages, Is.Empty, "No reacquisition of the removed target, no movement during rename.");
                kept.name = shared.Name; // The rename was cancelled locally.
                if (deferred)
                {
                    scenario.UpdateTransform();
                    Assert.That(messages, Has.Count.EqualTo(1));
                    var first = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]);
                    Assert.That(first.type, Is.EqualTo("lock_request"));
                    Assert.That(first.objectId, Is.EqualTo(keptId));
                    messages.Clear();
                    scenario.GrantSelectedLock(first.requestId, keptId);
                }
                scenario.UpdateTransform();
                Assert.That(messages, Has.Count.EqualTo(1));
                var move = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(messages[0]);
                Assert.That(move.type, Is.EqualTo("transform_update"));
                Assert.That(move.objectId, Is.EqualTo(keptId));
                Assert.That(move.localPosition.x, Is.EqualTo(11f));
            }
            finally
            {
                Selection.selectionChanged += dispatch;
                if (!string.IsNullOrEmpty(shared.ObjectId)) registry.Remove(shared.SceneId, shared.ObjectId, false);
            }
        }

        [TestCase("before-send")]
        [TestCase("awaiting-rename")]
        [TestCase("drop-before-grant")]
        [TestCase("undo-before-selection")]
        [TestCase("undo")]
        [TestCase("admission")]
        [TestCase("admission-ready")]
        [TestCase("admission-undo")]
        [TestCase("admission-drop")]
        [TestCase("admission-remove")]
        [TestCase("granted")]
        [TestCase("granted-before-ack")]
        [TestCase("granted-renewal")]
        [TestCase("granted-renewal-before-ack")]
        [TestCase("granted-renewal-undo")]
        [TestCase("granted-renewal-drop")]
        [TestCase("granted-undo")]
        [TestCase("granted-drop")]
        [TestCase("granted-cancel")]
        [TestCase("granted-foreign")]
        [TestCase("granted-navigation")]
        [TestCase("granted-refresh")]
        [TestCase("granted-takeover")]
        [TestCase("granted-refresh-blocked")]
        [TestCase("granted-takeover-blocked")]
        [TestCase("granted-stable-review")]
        [TestCase("granted-stable-parent")]
        [TestCase("granted-stable-epoch")]
        [Category("Trial")] public void AddingToSelectionDuringRenameDoesNotConfirmTheFirstDrag(string action)
        {
            var granted = action.StartsWith("granted", StringComparison.Ordinal);
            var navigate = action == "granted-navigation";
            var stable = action.StartsWith("granted-stable-", StringComparison.Ordinal);
            var detached = action.EndsWith("-blocked", StringComparison.Ordinal);
            var takeover = action.StartsWith("granted-takeover", StringComparison.Ordinal);
            var replaceLease = takeover || action.StartsWith("granted-refresh", StringComparison.Ordinal);
            var interrupt = replaceLease || stable;
            using (var scenario = new ReadinessScenario(includeOther: true, includeThird: navigate))
            {
                scenario.KnownSource();
                void Admit()
                {
                    scenario.ColliderField("_ready", true);
                    scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
                }
                var deferred = action.StartsWith("admission", StringComparison.Ordinal);
                var renewing = action.StartsWith("granted-renewal", StringComparison.Ordinal);
                var drop = action == "granted-renewal-drop" || action == "drop-before-grant" || action == "admission-drop" || action == "granted-drop";
                if (!deferred) Admit();
                scenario.ConnectionField("<RealtimeBatchAvailable>k__BackingField", false);
                scenario.ConnectionField("<DurableSessionRecoveryAvailable>k__BackingField", false);
                if (drop || interrupt) scenario.PrepareScopedRecovery();
                scenario.ConnectionField("<HierarchyRenameRecoveryAvailable>k__BackingField", false);
                scenario.ConnectionField("<HierarchyReparentRecoveryAvailable>k__BackingField", false);
                scenario.ConnectionField("<HierarchySiblingRecoveryAvailable>k__BackingField", false);
                scenario.ConnectionField("<HierarchySyncAvailable>k__BackingField", true);
                typeof(TeamForgeAuthorityView).GetMethod("ObserveConnection", PrivateStatic).Invoke(null, null);
                scenario.HierarchyField("_wasConnected", true);
                scenario.HierarchyField("_receivedSnapshot", true);
                scenario.HierarchyField("_recoveryBlocked", false);
                var messages = scenario.Transport.Messages;
                var box = scenario.Box.gameObject;
                var shared = new TeamForgeHierarchyState
                {
                    SceneId = scenario.SceneId, ObjectId = TeamForgeTransformSyncService.SelectedObjectId,
                    Name = box.name, SiblingIndex = box.transform.GetSiblingIndex(),
                    Transform = TeamForgeTransformState.Capture(box.transform),
                    CreatedRevision = 1, HierarchyRevision = 1,
                };
                var registry = scenario.ReadHierarchy<TeamForgeHierarchyRegistry>("Authoritative");
                Assert.That(registry.Contains(shared.SceneId, shared.ObjectId), Is.False);
                Assert.That(registry.IsTombstoned(shared.SceneId, shared.ObjectId), Is.False);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(scenario.Other, out var otherId), Is.True);
                var handler = typeof(TeamForgeTransformSyncService).GetMethod("OnSelectionChanged", PrivateStatic);
                var dispatch = (Action)Delegate.CreateDelegate(typeof(Action), handler);
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                Selection.selectionChanged -= dispatch;
                try
                {
                    registry.Upsert(shared);
                    LockRequestMessage ReadRequest(string objectId)
                    {
                        Assert.That(messages, Has.Count.EqualTo(1));
                        var request = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]);
                        Assert.That(request.type, Is.EqualTo("lock_request"));
                        Assert.That(request.objectId, Is.EqualTo(objectId));
                        messages.Clear();
                        return request;
                    }
                    LockRequestMessage first = null;
                    if (deferred)
                    {
                        // Only a real selection starts an initial admission wait;
                        // a manual request or rejected renewal must not qualify.
                        dispatch();
                        Assert.That(scenario.ReadTransform<bool>("_awaitingColliderScene"), Is.True);
                        Assert.That(messages, Is.Empty);
                    }
                    else
                    {
                        Assert.That(scenario.SendLock(), Is.True);
                        first = ReadRequest(shared.ObjectId);
                        if (granted) scenario.GrantSelectedLock(first.requestId, first.objectId);
                    }
                    LockRequestMessage renewal = null;
                    if (renewing)
                    {
                        scenario.TransformField("_nextLockRenewalAt", 0d);
                        scenario.UpdateTransform();
                        renewal = ReadRequest(shared.ObjectId);
                        Assert.That(renewal.requestId, Is.Not.EqualTo(first.requestId));
                    }
                    var undo = action == "granted-renewal-undo" || action == "undo" || action == "granted-undo" || action == "undo-before-selection" || action == "admission-undo";
                    if (undo) Undo.RecordObject(box.transform, "Pending first drag");
                    box.transform.localPosition = new Vector3(11, 12, 13);
                    Undo.FlushUndoRecordObjects();
                    box.name = "Renamed during a drag";
                    var rename = new HierarchyOperationMessage
                    {
                        type = "hierarchy_operation", protocolVersion = TeamForgeProtocol.Version,
                        requestId = "first-drag-rename-request", operationId = "first-drag-rename-operation",
                        kind = "rename_object", sceneId = shared.SceneId, objectId = shared.ObjectId,
                        userId = TeamForgeConnectionService.Settings.UserId, name = box.name, baseRevision = 1,
                    };
                    void SendRename()
                    {
                        scenario.SendHierarchy(rename);
                        Assert.That(messages, Has.Count.EqualTo(1));
                        Assert.That(TeamForgeProtocol.Deserialize<HierarchyOperationMessage>(messages[0]).operationId,
                            Is.EqualTo(rename.operationId));
                        messages.Clear();
                    }
                    var awaitingRename = action == "awaiting-rename" ||
                        action == "granted-before-ack" || action == "granted-renewal-before-ack";
                    if (awaitingRename) SendRename();
                    if (action == "undo-before-selection") Undo.PerformUndo();
                    if (action == "admission-ready") Admit();
                    Selection.objects = new UnityEngine.Object[] { scenario.Other, box };
                    // Rebind the original box as a secondary. While the
                    // active peer request is being sent, its lease can change.
                    if (interrupt && Selection.activeGameObject != scenario.Other)
                        Selection.objects = new UnityEngine.Object[] { box, scenario.Other };
                    if (interrupt) Assert.That(Selection.activeGameObject, Is.SameAs(scenario.Other));
                    void ReplaceLock(bool foreign)
                    {
                        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        scenario.ReceiveLock(new LockStateMessage
                        {
                            type = "lock_state_changed", protocolVersion = TeamForgeProtocol.Version,
                            serverTimestampUnixMs = now,
                            lockState = new TeamForgeLockRecord
                            {
                                sceneId = shared.SceneId, objectId = shared.ObjectId,
                                ownerUserId = foreign ? "other" : TeamForgeConnectionService.Settings.UserId,
                                ownerConnectionId = foreign ? "peer" : TeamForgeConnectionService.ConnectionId,
                                ownerDisplayName = "Peer", ownerColor = "#E57373", expiresAtUnixMs = now + 60000,
                            },
                        });
                    }
                    void DuringRequest()
                    {
                        TeamForgeConnectionService.Changed -= DuringRequest;
                        if (interrupt)
                        {
                            if (replaceLease) ReplaceLock(takeover);
                            if (action == "granted-stable-parent")
                                box.transform.SetParent(scenario.Other.transform, false);
                            if (action == "granted-stable-epoch")
                                scenario.ConnectionField("<AuthorityEpoch>k__BackingField", Guid.NewGuid().ToString());
                            if (action == "granted-stable-review")
                            {
                                var store = scenario.ReadTransform<TeamForgeTransformRecoveryStore>("_transformRecovery");
                                var desired = TeamForgeTransformState.Capture(box.transform);
                                desired.LocalPosition = new Vector3(95, 0, 0);
                                Assert.That(store.Put(new TeamForgeTransformRecoveryRow
                                {
                                    scope = scenario.ReadTransform<TeamForgeTransformRecoveryScope>("_lastRecoveryScope"),
                                    sceneId = shared.SceneId, objectId = shared.ObjectId, scenePath = box.scene.path,
                                    parentObjectId = "", authorityEpoch = TeamForgeConnectionService.AuthorityEpoch,
                                    desired = desired, needsReview = true,
                                }, out _), Is.True);
                            }
                            if (detached || stable)
                                scenario.ReadTransform<HashSet<string>>("HierarchyBlockedKeys")
                                    .Add(shared.SceneId + "\n" + shared.ObjectId);
                            return;
                        }
                        using var suppress = TeamForgeTransformSyncService.SuppressSelectionLock();
                        TeamForgeSharedEditorStateScope.SetSingleSelection(scenario.Third);
                        dispatch();
                    }
                    if (navigate || interrupt) TeamForgeConnectionService.Changed += DuringRequest;
                    try { dispatch(); }
                    finally { TeamForgeConnectionService.Changed -= DuringRequest; }
                    if (stable)
                    {
                        var review = action == "granted-stable-review";
                        var rows = TeamForgeTransformSyncService.RecoveryRows();
                        Assert.That(rows, Has.Count.EqualTo(review ? 1 : 0));
                        if (review) Assert.That(rows[0].desired.LocalPosition.x, Is.EqualTo(95f));
                        Assert.That(box.transform.localPosition.x, Is.EqualTo(11f));
                        var key = shared.SceneId + "\n" + shared.ObjectId;
                        Assert.That(scenario.ReadTransform<HashSet<string>>("ProtectedConflictKeys").Contains(key), Is.True);
                        Assert.That(messages, Has.Count.EqualTo(action == "granted-stable-epoch" ? 1 : 2));
                        var request = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]);
                        Assert.That(request.type, Is.EqualTo("lock_request"));
                        Assert.That(request.objectId, Is.EqualTo(otherId));
                        if (messages.Count == 2)
                        {
                            var release = TeamForgeProtocol.Deserialize<LockReleaseMessage>(messages[1]);
                            Assert.That(release.type, Is.EqualTo("lock_release"));
                            Assert.That(release.objectId, Is.EqualTo(shared.ObjectId));
                        }
                        return;
                    }
                    if (navigate)
                    {
                        Assert.That(TeamForgeTransformSyncService.TrackedSelectionCount, Is.EqualTo(1));
                        Assert.That(TeamForgeTransformSyncService.TrackedObject, Is.SameAs(scenario.Third));
                        Assert.That(messages, Has.Count.EqualTo(2));
                        var request = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]);
                        Assert.That(request.type, Is.EqualTo("lock_request"));
                        Assert.That(request.objectId, Is.EqualTo(otherId));
                        var release = TeamForgeProtocol.Deserialize<LockReleaseMessage>(messages[1]);
                        Assert.That(release.type, Is.EqualTo("lock_release"));
                        Assert.That(release.objectId, Is.EqualTo(shared.ObjectId));
                        return;
                    }
                    if (deferred && action != "admission-ready")
                    {
                        if (action == "admission-remove")
                        {
                            TeamForgeSharedEditorStateScope.SetSingleSelection(scenario.Other);
                            dispatch();
                        }
                        scenario.UpdateTransform();
                        Assert.That(messages, Is.Empty, "No request before Scene admission.");
                        if (!drop)
                        {
                            Admit();
                            scenario.UpdateTransform();
                        }
                    }
                    var second = deferred && drop ? null : ReadRequest(otherId);
                    if (drop)
                    {
                        var epoch = TeamForgeConnectionService.AuthorityEpoch;
                        Assert.That(TeamForgeTransformSyncService.RecoveryRows(), Is.Empty);
                        var rows = scenario.DropAndReadPoseCheckpoint();
                        Assert.That(rows, Has.Count.EqualTo(1));
                        Assert.That(rows[0].objectId, Is.EqualTo(shared.ObjectId));
                        Assert.That(rows[0].authorityEpoch, Is.EqualTo(epoch));
                        Assert.That(rows[0].desired.LocalPosition.x, Is.EqualTo(11f));
                        Assert.That(rows[0].needsReview, Is.True);
                        Assert.That(messages, Is.Empty);
                        return;
                    }
                    if (undo && action != "undo-before-selection") Undo.PerformUndo();
                    if (!deferred && !granted) scenario.GrantSelectedLock(first.requestId, first.objectId);
                    if (renewing) scenario.GrantSelectedLock(renewal.requestId, renewal.objectId);
                    scenario.GrantSelectedLock(second.requestId, second.objectId);
                    scenario.UpdateTransform();
                    Assert.That(messages, Is.Empty, "The rename still blocks Transform sends.");
                    if (replaceLease)
                    {
                        var rows = TeamForgeTransformSyncService.RecoveryRows();
                        Assert.That(rows, Has.Count.EqualTo(1));
                        Assert.That(rows[0].objectId, Is.EqualTo(shared.ObjectId));
                        Assert.That(rows[0].needsReview, Is.True);
                        Assert.That(rows[0].before.LocalPosition.x, Is.EqualTo(0f));
                        Assert.That(rows[0].desired.LocalPosition.x, Is.EqualTo(11f));
                        box.name = shared.Name;
                        scenario.Other.transform.localPosition = new Vector3(21, 22, 23);
                        scenario.UpdateTransform();
                        Assert.That(box.transform.localPosition.x, Is.EqualTo(takeover && !detached ? 0f : 11f));
                        Assert.That(messages, Has.Count.EqualTo(1));
                        var other = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(messages[0]);
                        Assert.That(other.type, Is.EqualTo("transform_update"));
                        Assert.That(other.objectId, Is.EqualTo(otherId));
                        Assert.That(other.localPosition.x, Is.EqualTo(21f));
                        if (detached)
                        {
                            var key = shared.SceneId + "\n" + shared.ObjectId;
                            Assert.That(scenario.ReadTransform<HashSet<string>>("HierarchyBlockedKeys").Remove(key), Is.True);
                            Assert.That(scenario.ReadTransform<HashSet<string>>("ProtectedConflictKeys").Contains(key), Is.True);
                            Assert.That(TeamForgeTransformSyncService.ResolveTransformSelectionIdentity(box).CanTrack, Is.False);
                        }
                        return;
                    }
                    if (action == "granted-cancel" || action == "granted-foreign")
                    {
                        var lost = action == "granted-foreign";
                        if (lost) ReplaceLock(true);
                        box.name = shared.Name;
                        scenario.UpdateTransform();
                        Assert.That(messages, Has.Count.EqualTo(lost ? 0 : 1));
                        Assert.That(box.transform.localPosition.x, Is.EqualTo(lost ? 0f : 11f));
                        if (lost) return;
                        var resumed = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(messages[0]);
                        Assert.That(resumed.type, Is.EqualTo("transform_update"));
                        Assert.That(resumed.objectId, Is.EqualTo(shared.ObjectId));
                        Assert.That(resumed.localPosition.x, Is.EqualTo(11f));
                        return;
                    }
                    if (!awaitingRename) SendRename();

                    var changed = shared.Clone();
                    changed.Name = rename.name;
                    changed.HierarchyRevision = 2;
                    var reply = new HierarchyAppliedMessage
                    {
                        type = "hierarchy_applied", protocolVersion = TeamForgeProtocol.Version,
                        requestId = rename.requestId, operationId = rename.operationId,
                        kind = rename.kind, sceneId = shared.SceneId, objectId = shared.ObjectId,
                        userId = rename.userId, baseRevision = 1, serverRevision = 2,
                        changedObjects = new[] { changed.ToRecord() }, deletedObjectIds = Array.Empty<string>(),
                    };
                    typeof(TeamForgeHierarchySyncService).GetMethod("HandleHierarchyApplied", PrivateStatic)
                        .Invoke(null, new object[] { reply });
                    Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
                    Assert.That(registry.TryGet(shared.SceneId, shared.ObjectId, out var accepted), Is.True);
                    Assert.That(accepted.Name, Is.EqualTo(rename.name));
                    if (deferred && action != "admission-remove")
                    {
                        scenario.UpdateTransform();
                        var late = ReadRequest(shared.ObjectId);
                        scenario.UpdateTransform();
                        Assert.That(messages, Is.Empty, "Wait for the original object's own lock.");
                        scenario.GrantSelectedLock(late.requestId, late.objectId);
                    }
                    scenario.Other.transform.localPosition = new Vector3(21, 22, 23);
                    scenario.UpdateTransform();
                    var sent = new Dictionary<string, float>();
                    foreach (var json in messages)
                    {
                        var move = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(json);
                        Assert.That(move.type, Is.EqualTo("transform_update"));
                        sent.Add(move.objectId, move.localPosition.x);
                    }
                    Assert.That(sent[otherId], Is.EqualTo(21f));
                    Assert.That(box.transform.localPosition.x, Is.EqualTo(undo ? 0f : 11f));
                    if (undo || action == "admission-remove") Assert.That(sent.ContainsKey(shared.ObjectId), Is.False);
                    else Assert.That(sent[shared.ObjectId], Is.EqualTo(11f));
                }
                finally
                {
                    registry.Remove(shared.SceneId, shared.ObjectId, false);
                    try { using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group); }
                    finally { Selection.selectionChanged += dispatch; }
                }
            }
        }

        [TestCase("extend")]
        [TestCase("swap")]
        [TestCase("shrink")]
        [TestCase("stale-grant")]
        [TestCase("denied")]
        [TestCase("remove")]
        [TestCase("undo")]
        [TestCase("redo")]
        [Category("Trial")] public void ChangingSelectionDuringFirstLockDoesNotConfirmTheUnsentDrag(string action)
        {
            using (var scenario = new ReadinessScenario(includeOther: true))
            {
                scenario.KnownSource();
                scenario.ColliderField("_ready", true);
                scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
                scenario.ConnectionField("<RealtimeBatchAvailable>k__BackingField", false);
                scenario.ConnectionField("<DurableSessionRecoveryAvailable>k__BackingField", false);
                var messages = scenario.Transport.Messages;
                Assert.That(scenario.SendLock(), Is.True);
                Assert.That(messages, Has.Count.EqualTo(1));
                var first = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]);
                Assert.That(first.type, Is.EqualTo("lock_request"));
                Assert.That(first.objectId, Is.EqualTo(TeamForgeTransformSyncService.SelectedObjectId));
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(scenario.Other, out var otherId), Is.True);
                messages.Clear();

                var handler = typeof(TeamForgeTransformSyncService).GetMethod("OnSelectionChanged", PrivateStatic);
                var dispatch = (Action)Delegate.CreateDelegate(typeof(Action), handler);
                // Dispatch each selection once, deferring the actual lock replies until both moves.
                Selection.selectionChanged -= dispatch;
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    var box = scenario.Box.gameObject;
                    if (action == "undo" || action == "redo") Undo.RecordObject(box.transform, "Pending drag");
                    box.transform.localPosition = new Vector3(11, 12, 13);
                    Undo.FlushUndoRecordObjects();

                    if (action == "remove") TeamForgeSharedEditorStateScope.SetSingleSelection(scenario.Other);
                    else Selection.objects = new UnityEngine.Object[] { scenario.Other, box };
                    dispatch();
                    if (action == "swap" || action == "shrink")
                    {
                        if (action == "shrink") TeamForgeSharedEditorStateScope.SetSingleSelection(box);
                        else Selection.objects = new UnityEngine.Object[] { box, scenario.Other };
                        dispatch();
                    }
                    var tracked = action == "remove" || action == "shrink" ? 1 : 2;
                    Assert.That(TeamForgeTransformSyncService.TrackedSelectionCount, Is.EqualTo(tracked));
                    Assert.That(TeamForgeTransformSyncService.TrackedObject, Is.SameAs(Selection.activeGameObject));
                    Assert.That(messages, Has.Count.EqualTo(1), "Only the newly selected object needs another lock.");
                    var second = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]);
                    Assert.That(second.type, Is.EqualTo("lock_request"));
                    Assert.That(second.objectId, Is.EqualTo(otherId));
                    messages.Clear();

                    if (action == "undo" || action == "redo")
                    {
                        Undo.PerformUndo();
                        Assert.That(box.transform.localPosition, Is.EqualTo(Vector3.zero));
                        if (action == "redo") Undo.PerformRedo();
                    }
                    if (action != "shrink") scenario.Other.transform.localPosition = new Vector3(21, 22, 23);
                    if (action == "stale-grant") scenario.GrantSelectedLock("older-request", first.objectId);
                    scenario.UpdateTransform();
                    Assert.That(messages, Is.Empty, "No send or replacement request before the real grant.");

                    if (action == "denied")
                    {
                        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        scenario.ReceiveLock(new LockDeniedMessage
                        {
                            type = "lock_denied", protocolVersion = TeamForgeProtocol.Version,
                            requestId = first.requestId, reason = "locked_by_other_user", serverTimestampUnixMs = now,
                            lockState = new TeamForgeLockRecord
                            {
                                sceneId = first.sceneId, objectId = first.objectId, ownerUserId = "peer",
                                ownerConnectionId = "peer-connection", ownerDisplayName = "Peer",
                                ownerColor = "#E57373", expiresAtUnixMs = now + 60000,
                            },
                        });
                    }
                    else scenario.GrantSelectedLock(first.requestId, first.objectId);
                    scenario.GrantSelectedLock(second.requestId, otherId);
                    if (action == "remove" || action == "shrink")
                    {
                        Assert.That(messages, Has.Count.EqualTo(1));
                        var release = TeamForgeProtocol.Deserialize<LockReleaseMessage>(messages[0]);
                        Assert.That(release.type, Is.EqualTo("lock_release"));
                        Assert.That(release.objectId, Is.EqualTo(action == "remove" ? first.objectId : otherId));
                        messages.Clear();
                    }
                    scenario.UpdateTransform();
                    var sent = new Dictionary<string, float>();
                    foreach (var json in messages)
                    {
                        var move = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(json);
                        Assert.That(move.type, Is.EqualTo("transform_update"));
                        sent.Add(move.objectId, move.localPosition.x);
                    }
                    var reverted = action == "denied" || action == "undo";
                    Assert.That(box.transform.localPosition.x, Is.EqualTo(reverted ? 0f : 11f));
                    if (reverted || action == "remove") Assert.That(sent.ContainsKey(first.objectId), Is.False);
                    else Assert.That(sent[first.objectId], Is.EqualTo(11f));
                    if (action == "shrink") Assert.That(sent.ContainsKey(otherId), Is.False);
                    else Assert.That(sent[otherId], Is.EqualTo(21f));
                }
                finally
                {
                    using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                    Selection.selectionChanged += dispatch;
                }
            }
        }

        [TestCase("before-release")]
        [TestCase("after-release")]
        [TestCase("undo")]
        [TestCase("redo")]
        [TestCase("refused")]
        [TestCase("abandoned")]
        public void ReselectingThenExpandingWhileReacquiringPreservesTheNewDrag(string timing)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("The disposable lock fixture requires an idle Editor.");
            using (var scenario = new ReadinessScenario(includeOther: true))
            {
                scenario.ConnectionField("<RealtimeBatchAvailable>k__BackingField", false);
                scenario.ConnectionField("<DurableSessionRecoveryAvailable>k__BackingField", false);
                var box = scenario.Box.gameObject;
                var boxId = TeamForgeTransformSyncService.SelectedObjectId;
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(scenario.Other, out var otherId), Is.True);
                var messages = scenario.Transport.Messages;
                Assert.That(scenario.SendLock(), Is.True);
                var first = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]);
                scenario.GrantSelectedLock(first.requestId, boxId);
                messages.Clear();

                var handler = typeof(TeamForgeTransformSyncService).GetMethod("OnSelectionChanged", PrivateStatic);
                var dispatch = (Action)Delegate.CreateDelegate(typeof(Action), handler);
                Selection.selectionChanged -= dispatch;
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                try
                {
                    TeamForgeSharedEditorStateScope.SetSingleSelection(null);
                    dispatch();
                    TeamForgeSharedEditorStateScope.SetSingleSelection(box);
                    dispatch();
                    Assert.That(messages, Has.Count.EqualTo(2));
                    var release = TeamForgeProtocol.Deserialize<LockReleaseMessage>(messages[0]);
                    var next = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[1]);
                    Assert.That(release.type, Is.EqualTo("lock_release"));
                    Assert.That(next.type, Is.EqualTo("lock_request"));
                    Assert.That(next.objectId, Is.EqualTo(boxId));
                    messages.Clear();
                    void RetireOldLease() => scenario.ReceiveLock(new LockReleasedMessage
                    {
                        type = "lock_released", protocolVersion = TeamForgeProtocol.Version,
                        sceneId = release.sceneId, objectId = boxId, requestId = release.requestId,
                        previousOwnerConnectionId = TeamForgeConnectionService.ConnectionId,
                        previousOwnerUserId = release.userId, reason = "client_release",
                    });

                    if (timing == "after-release") RetireOldLease();
                    Undo.RecordObject(box.transform, "Drag while reacquiring");
                    box.transform.localPosition = new Vector3(11, 12, 13);
                    Undo.FlushUndoRecordObjects();
                    Selection.objects = new UnityEngine.Object[] { scenario.Other, box };
                    dispatch();
                    Assert.That(messages, Has.Count.EqualTo(1), "Only the companion needs a new request.");
                    var other = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]);
                    Assert.That(other.type, Is.EqualTo("lock_request"));
                    Assert.That(other.objectId, Is.EqualTo(otherId));
                    messages.Clear();
                    if (timing != "after-release") RetireOldLease();
                    if (timing == "undo" || timing == "redo" || timing == "abandoned") Undo.PerformUndo();
                    if (timing == "redo") Undo.PerformRedo();
                    if (timing == "abandoned")
                    {
                        TeamForgeSharedEditorStateScope.SetSingleSelection(scenario.Other);
                        dispatch();
                    }
                    if (timing != "abandoned") scenario.GrantSelectedLock(first.requestId, boxId);
                    scenario.UpdateTransform();
                    Assert.That(messages, Is.Empty, "The original grant cannot authorize the new drag.");

                    if (timing == "refused")
                    {
                        scenario.RejectTransformRequest(new ProtocolErrorMessage
                        {
                            type = "error", protocolVersion = TeamForgeProtocol.Version,
                            requestId = next.requestId, code = "session_lock_limit", message = "Lock budget reached.",
                        });
                        TeamForgeSharedEditorStateScope.SetSingleSelection(scenario.Other);
                        dispatch();
                    }
                    else scenario.GrantSelectedLock(next.requestId, boxId);
                    if (timing == "abandoned")
                    {
                        Assert.That(messages, Has.Count.EqualTo(1));
                        var retired = TeamForgeProtocol.Deserialize<LockReleaseMessage>(messages[0]);
                        Assert.That(retired.type, Is.EqualTo("lock_release"));
                        Assert.That(retired.objectId, Is.EqualTo(boxId));
                        messages.Clear();
                    }
                    scenario.Other.transform.localPosition = new Vector3(21, 22, 23);
                    scenario.GrantSelectedLock(other.requestId, otherId);
                    scenario.UpdateTransform();
                    var sent = new Dictionary<string, float>();
                    foreach (var json in messages)
                    {
                        var move = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(json);
                        Assert.That(move.type, Is.EqualTo("transform_update"));
                        sent.Add(move.objectId, move.localPosition.x);
                    }
                    var reverted = timing == "undo" || timing == "refused" || timing == "abandoned";
                    Assert.That(box.transform.localPosition.x, Is.EqualTo(reverted ? 0f : 11f));
                    Assert.That(sent[otherId], Is.EqualTo(21f));
                    if (reverted) Assert.That(sent.ContainsKey(boxId), Is.False);
                    else Assert.That(sent[boxId], Is.EqualTo(11f));
                }
                finally
                {
                    try { using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group); }
                    finally { Selection.selectionChanged += dispatch; }
                }
            }
        }

        [TestCase("reselect")]
        [TestCase("extend")]
        [TestCase("wrong-request")]
        [TestCase("lease-expired")]
        [Category("Trial")] public void PreviousSelectionReceiptCannotStrandANewDrag(string timing)
        {
            var extend = timing == "extend";
            using (var scenario = new ReadinessScenario(includeOther: extend))
            {
                scenario.KnownSource();
                scenario.ColliderField("_ready", true);
                scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
                scenario.ConnectionField("<RealtimeBatchAvailable>k__BackingField", false);
                var messages = scenario.Transport.Messages;
                Assert.That(scenario.SendLock(), Is.True, "The previous selection must actually request a lock.");
                Assert.That(messages, Has.Count.EqualTo(1));
                var firstRequest = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]);
                Assert.That(firstRequest.type, Is.EqualTo("lock_request"));
                scenario.GrantSelectedLock(firstRequest.requestId);
                Assert.That(scenario.ReadTransform<bool>("_selectedLockGranted"), Is.True);
                var firstId = TeamForgeTransformSyncService.SelectedObjectId;
                Assert.That(firstRequest.objectId, Is.EqualTo(firstId));
                messages.Clear();

                // Deliver each real selection transition to the same handler
                // that Unity fires. Batch-mode notification timing is not part
                // of this regression: the release ACK must be held until later.
                var handler = typeof(TeamForgeTransformSyncService).GetMethod("OnSelectionChanged", PrivateStatic);
                Assert.That(handler, Is.Not.Null);
                var dispatch = (Action)Delegate.CreateDelegate(typeof(Action), handler);
                Selection.selectionChanged -= dispatch;
                try
                {
                    // This test exercises an actual release receipt. A continuous
                    // clean selection no longer releases an unchanged member.
                    TeamForgeSharedEditorStateScope.SetSingleSelection(null);
                    dispatch();
                    if (extend)
                    {
                        Selection.objects = new UnityEngine.Object[] { scenario.Other, scenario.Box.gameObject };
                        Assert.That(Selection.gameObjects, Has.Length.EqualTo(2));
                        Assert.That(Selection.activeGameObject, Is.Not.Null);
                        dispatch();
                    }
                    else
                    {
                        TeamForgeSharedEditorStateScope.SetSingleSelection(scenario.Box.gameObject);
                        dispatch();
                    }
                }
                finally
                {
                    Selection.selectionChanged += dispatch;
                }

                Assert.That(messages, Has.Count.EqualTo(extend ? 3 : 2));
                var release = TeamForgeProtocol.Deserialize<LockReleaseMessage>(messages[0]);
                Assert.That(release.type, Is.EqualTo("lock_release"));
                Assert.That(release.objectId, Is.EqualTo(firstId));
                var grants = new List<LockRequestMessage>();
                for (var i = 1; i < messages.Count; i++)
                {
                    var request = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[i]);
                    Assert.That(request.type, Is.EqualTo("lock_request"));
                    grants.Add(request);
                }
                Assert.That(grants.Exists(request => request.objectId == firstId), Is.True);
                messages.Clear();

                scenario.Box.transform.localPosition = new Vector3(11, 12, 13);
                if (extend) scenario.Other.transform.localPosition = new Vector3(21, 22, 23);
                scenario.ReceiveLock(new LockReleasedMessage
                {
                    type = "lock_released", protocolVersion = TeamForgeProtocol.Version,
                    sceneId = release.sceneId, objectId = firstId,
                    requestId = timing == "wrong-request" ? "other-release" : release.requestId,
                    previousOwnerConnectionId = TeamForgeConnectionService.ConnectionId,
                    previousOwnerUserId = release.userId,
                    reason = timing == "lease-expired" ? "lease_expired" : "client_release",
                });
                Assert.That(TeamForgeTransformSyncService.Locks.TryGet(release.sceneId, firstId, out _), Is.False);
                Assert.That(scenario.Box.transform.localPosition.x, Is.EqualTo(11));
                scenario.UpdateTransform();
                Assert.That(messages, Is.Empty, "Never send or reacquire while the new grant is pending.");
                if (timing == "wrong-request")
                {
                    Assert.That(scenario.HasProtectedSelectedConflict(), Is.True);
                    return;
                }

                foreach (var request in grants) scenario.GrantSelectedLock(request.requestId, request.objectId);
                scenario.UpdateTransform();
                Assert.That(messages, Has.Count.EqualTo(grants.Count));
                var sent = new Dictionary<string, float>();
                foreach (var json in messages)
                {
                    var move = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(json);
                    Assert.That(move.type, Is.EqualTo("transform_update"));
                    sent.Add(move.objectId, move.localPosition.x);
                }
                Assert.That(sent[firstId], Is.EqualTo(11));
                if (extend)
                {
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(scenario.Other, out var otherId), Is.True);
                    Assert.That(sent[otherId], Is.EqualTo(21));
                }
            }
        }

        // The renewal did not come through in time, and nobody else took the object.
        [TestCase(true)]
        [TestCase(false)]
        public void ALeaseThatRanOutDoesNotStrandAMove(bool refusedPose)
        {
            using (var scenario = new ReadinessScenario())
            {
                scenario.KnownSource();
                scenario.ColliderField("_ready", true);
                scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
                scenario.ConnectionField("<RealtimeBatchAvailable>k__BackingField", false);
                var messages = scenario.Transport.Messages;
                Assert.That(scenario.SendLock(), Is.True);
                scenario.GrantSelectedLock(TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]).requestId);
                messages.Clear();
                scenario.Box.transform.localPosition = new Vector3(1f, 0f, 0f);
                if (refusedPose)
                {
                    Assert.That(scenario.SendTransform(), Is.True);
                    scenario.RejectTransformRequest(new ProtocolErrorMessage
                    {
                        type = "error", protocolVersion = TeamForgeProtocol.Version, code = "lock_required", message = "The lock is required.",
                        requestId = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(messages[0]).requestId,
                    });
                    messages.Clear();
                }
                else scenario.TransformField("_selectedLockExpiresAt", 0.001d);

                scenario.Box.transform.localPosition = new Vector3(2f, 0f, 0f);
                scenario.UpdateTransform();
                scenario.UpdateTransform();
                Assert.That(scenario.HasProtectedSelectedConflict(), Is.False);
                Assert.That(messages, Has.Count.EqualTo(1), "asks for the lock once");
                var request = TeamForgeProtocol.Deserialize<LockRequestMessage>(messages[0]);
                Assert.That(request.type, Is.EqualTo("lock_request"));
                Assert.That(scenario.Box.transform.localPosition.x, Is.EqualTo(2f));
                messages.Clear();

                scenario.GrantSelectedLock(request.requestId);
                scenario.TransformField("_nextTransformSendAt", 0d);
                scenario.UpdateTransform();
                Assert.That(messages, Has.Count.EqualTo(1));
                Assert.That(TeamForgeProtocol.Deserialize<TransformUpdateMessage>(messages[0]).localPosition.x, Is.EqualTo(2f));
            }
        }

        [TestCase("client_release", true, false)]
        [TestCase("client_release", true, true)]
        [TestCase("client_release", false, false)]
        [TestCase("lease_expired", false, false)]
        public void InflightTransformAdmissionRefusalReconcilesOnlyItsOwnReleaseReceipt(
            string releaseReason, bool matchingRequest, bool requestNewLockBeforeReleaseReceipt)
        {
            using (var scenario = new ReadinessScenario())
            {
                scenario.KnownSource();
                scenario.ColliderField("_ready", true);
                scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
                scenario.GrantSelectedLock("initial-grant");
                var movedX = new Vector3(11f, 12f, 13f);
                var colliderB = new Vector3(3f, 4f, 5f);
                scenario.Box.transform.localPosition = movedX;
                scenario.Box.center = colliderB;
                Assert.That(scenario.SendTransform(), Is.True, "The initial operation must enter the actual production pending registry.");
                Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(1));
                var sent = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(scenario.Transport.Messages[0]);
                Assert.That(scenario.HasPendingTransform(sent.requestId), Is.True);

                scenario.RequiredScene(scenario.SceneId);
                scenario.ColliderField("_ready", false);
                scenario.RejectTransformRequest(new ProtocolErrorMessage
                {
                    type = "error", protocolVersion = TeamForgeProtocol.Version,
                    requestId = sent.requestId, code = "component_sync_required",
                    message = "Collider Scene admission is required before this edit.",
                });
                Assert.That(scenario.HasPendingTransform(sent.requestId), Is.False);
                Assert.That(scenario.HasProtectedSelectedConflict(), Is.False,
                    "A correlated Collider admission race must not become a permanent Transform conflict.");
                Assert.That(scenario.ReadTransform<bool>("_syncBlocked"), Is.False);
                Assert.That(scenario.ReadTransform<bool>("_awaitingColliderScene"), Is.True);
                Assert.That(scenario.ReadTransform<bool>("_dirty"), Is.True);
                Assert.That(scenario.Box.transform.localPosition, Is.EqualTo(movedX));
                Assert.That(scenario.Box.center, Is.EqualTo(colliderB));
                Assert.That(scenario.ReadTransform<string>("_pendingLockRequestId"), Is.Empty);

                Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(2));
                var release = TeamForgeProtocol.Deserialize<LockReleaseMessage>(scenario.Transport.Messages[1]);
                Assert.That(release.type, Is.EqualTo("lock_release"));
                scenario.Transport.Messages.Clear();
                if (requestNewLockBeforeReleaseReceipt)
                {
                    scenario.ColliderField("_ready", true);
                    scenario.UpdateTransform();
                    Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(1));
                    Assert.That(scenario.ReadTransform<bool>("_awaitingColliderScene"), Is.False);
                }
                var requestPendingBeforeReceipt = scenario.ReadTransform<string>("_pendingLockRequestId");
                scenario.ReleaseReceipt(new LockReleasedMessage
                {
                    type = "lock_released", protocolVersion = TeamForgeProtocol.Version,
                    sceneId = release.sceneId, objectId = release.objectId,
                    requestId = matchingRequest ? release.requestId : string.Empty,
                    previousOwnerUserId = release.userId,
                    previousOwnerConnectionId = TeamForgeConnectionService.ConnectionId,
                    reason = releaseReason,
                });
                // A lease that ran out took nothing from anybody.
                var goesOn = matchingRequest || releaseReason == "lease_expired";
                Assert.That(scenario.HasProtectedSelectedConflict(), Is.EqualTo(!goesOn));
                Assert.That(scenario.Box.transform.localPosition, Is.EqualTo(movedX));
                if (!goesOn)
                {
                    Assert.That(scenario.ReadTransform<bool>("_syncBlocked"), Is.True);
                    return;
                }

                Assert.That(scenario.ReadTransform<string>("_pendingLockRequestId"), Is.EqualTo(requestPendingBeforeReceipt));
                scenario.ColliderField("_ready", true);
                scenario.UpdateTransform();
                Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(1));
                var lockRequest = TeamForgeProtocol.Deserialize<LockRequestMessage>(scenario.Transport.Messages[0]);
                Assert.That(lockRequest.type, Is.EqualTo("lock_request"));
                scenario.GrantSelectedLock(lockRequest.requestId);
                scenario.TransformField("_nextTransformSendAt", 0d);
                scenario.UpdateTransform();

                Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(2));
                var retried = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(scenario.Transport.Messages[1]);
                Assert.That(retried.type, Is.EqualTo("transform_update"));
                Assert.That(retried.localPosition.x, Is.EqualTo(movedX.x));
                Assert.That(retried.localPosition.y, Is.EqualTo(movedX.y));
                Assert.That(retried.localPosition.z, Is.EqualTo(movedX.z));
                Assert.That(retried.operationId, Is.Not.EqualTo(sent.operationId),
                    "A server-refused edit is resubmitted against the recovered authority as a new operation.");
                Assert.That(scenario.HasPendingTransform(retried.requestId), Is.True);
                Assert.That(scenario.HasProtectedSelectedConflict(), Is.False);
                Assert.That(Selection.activeGameObject, Is.SameAs(scenario.Box.gameObject));
                Assert.That(scenario.Box.transform.localPosition, Is.EqualTo(movedX));
                Assert.That(scenario.Box.center, Is.EqualTo(colliderB));
            }
        }

        [Test]
        public void InflightLockAdmissionRefusalAutomaticallyRearmsTheSameSelectionAfterColliderApply()
        {
            using (var scenario = new ReadinessScenario())
            {
                scenario.KnownSource();
                scenario.ColliderField("_ready", true);
                scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
                var colliderB = new Vector3(3f, 4f, 5f);
                scenario.Box.center = colliderB;
                Assert.That(scenario.SendLock(), Is.True);
                var sent = TeamForgeProtocol.Deserialize<LockRequestMessage>(scenario.Transport.Messages[0]);
                Assert.That(scenario.ReadTransform<string>("_pendingLockRequestId"), Is.EqualTo(sent.requestId));
                scenario.RequiredScene(scenario.SceneId);
                scenario.ColliderField("_ready", false);
                scenario.RejectTransformRequest(new ProtocolErrorMessage
                {
                    type = "error", protocolVersion = TeamForgeProtocol.Version,
                    requestId = sent.requestId, code = "component_sync_required",
                    message = "Collider Scene admission is required before this lock request.",
                });
                Assert.That(scenario.ReadTransform<string>("_pendingLockRequestId"), Is.Empty);
                Assert.That(scenario.ReadTransform<bool>("_awaitingColliderScene"), Is.True);
                Assert.That(scenario.ReadTransform<bool>("_syncBlocked"), Is.False);
                Assert.That(scenario.HasProtectedSelectedConflict(), Is.False);
                Assert.That(scenario.Box.center, Is.EqualTo(colliderB));

                scenario.Transport.Messages.Clear();
                scenario.ColliderField("_ready", true);
                scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
                scenario.UpdateTransform();
                scenario.UpdateTransform();
                Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(1));
                var rearmed = TeamForgeProtocol.Deserialize<LockRequestMessage>(scenario.Transport.Messages[0]);
                Assert.That(rearmed.type, Is.EqualTo("lock_request"));
                Assert.That(rearmed.requestId, Is.Not.EqualTo(sent.requestId));
                Assert.That(rearmed.objectId, Is.EqualTo(sent.objectId));
                Assert.That(Selection.activeGameObject, Is.SameAs(scenario.Box.gameObject));
                Assert.That(scenario.Box.center, Is.EqualTo(colliderB));
            }
        }

        [Test]
        public void HierarchySendWaitsForColliderReadinessWithoutDiscardingTheLocalRename()
        {
            using (var scenario = new ReadinessScenario())
            {
                scenario.KnownSource();
                scenario.Box.gameObject.name = "Local rename awaiting Collider reconciliation";
                scenario.Box.center = new Vector3(3f, 4f, 5f);
                scenario.SendHierarchy(new HierarchyOperationMessage
                {
                    type = "hierarchy_operation", protocolVersion = TeamForgeProtocol.Version,
                    requestId = "readiness-hierarchy-request", operationId = "readiness-hierarchy-operation",
                    kind = "rename_object", sceneId = scenario.SceneId,
                    objectId = TeamForgeTransformSyncService.SelectedObjectId,
                    name = scenario.Box.gameObject.name,
                });
                Assert.That(scenario.Transport.Messages, Is.Empty);
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("Collider Scene admission"));
                Assert.That(scenario.Box.gameObject.name, Is.EqualTo("Local rename awaiting Collider reconciliation"));
                Assert.That(scenario.Box.center, Is.EqualTo(new Vector3(3f, 4f, 5f)));
                scenario.ColliderField("_ready", true);
                scenario.ColliderField("_joinedConnection", TeamForgeConnectionService.ConnectionId);
                scenario.HierarchyField("_wasConnected", true);
                scenario.HierarchyField("_receivedSnapshot", true);
                scenario.HierarchyField("_recoveryBlocked", false);
                scenario.HierarchyField("_scanScheduled", false);
                scenario.ColliderReadinessChanged();
                Assert.That(scenario.ReadHierarchy<bool>("_scanScheduled"), Is.True,
                    "Reconciliation must re-arm local Hierarchy observation without changing selection or dirty data.");
                scenario.HierarchyField("_scanScheduled", false);
                scenario.ColliderReadinessChanged();
                Assert.That(scenario.ReadHierarchy<bool>("_scanScheduled"), Is.False,
                    "Ordinary property status notifications must not repeatedly scan the full Hierarchy.");
                Assert.That(scenario.Box.gameObject.name, Is.EqualTo("Local rename awaiting Collider reconciliation"));
            }
        }

        [Test]
        public void OptionalHelloMetadataDeserializesWithoutChangingLegacyWireInterpretation()
        {
            var legacy = TeamForgeProtocol.Deserialize<HelloAckMessage>("{\"type\":\"hello_ack\",\"protocolVersion\":1}");
            Assert.That(string.IsNullOrEmpty(legacy.componentPropertySceneId), Is.True);
            var required = TeamForgeProtocol.Deserialize<HelloAckMessage>(
                "{\"type\":\"hello_ack\",\"protocolVersion\":1,\"componentPropertySceneId\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}");
            Assert.That(required.componentPropertySceneId, Is.EqualTo("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"));
        }

        [TestCase("property-only", true)]
        [TestCase("extended-collider", true)]
        [TestCase("primitive", true)]
        [TestCase("required-structure", true)]
        [TestCase("primitive-without-structure", false)]
        [TestCase("primitive-not-offered", false)]
        [TestCase("mismatched-required-scenes", false)]
        public void CoordinatorCapabilityAcknowledgementsReachTheActualEditorNegotiation(string scenarioName, bool accepted)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("Capability fixtures require an idle Editor.");
            using (var scenario = new ReadinessScenario())
            {
                // These positive combinations are the production Coordinator hello_ack
                // from component-config.test.mjs (operator opt-in and primitive path).
                // The server Collider capacity suite also checks the negotiated extended flag.
                // Normalize request identity and optional Scene metadata for this fixture.
                var extended = scenarioName == "extended-collider";
                var propertyOnly = scenarioName == "property-only" || extended;
                var ack = new HelloAckMessage
                {
                    type = "hello_ack", protocolVersion = TeamForgeProtocol.Version,
                    connectionId = "fixture-capability-connection", serverVersion = "0.5.1",
                    presenceEnabled = true, transformSyncEnabled = true, hierarchySyncEnabled = true,
                    projectTransferEnabled = true, componentPropertySyncEnabled = true,
                    componentStructureSyncEnabled = !propertyOnly, primitiveTemplateSyncEnabled = !propertyOnly,
                    extendedColliderEnabled = extended, maxInboundMessageBytes = 1048576,
                };
                if (scenarioName == "primitive-without-structure") ack.componentStructureSyncEnabled = false;
                if (scenarioName == "required-structure" || scenarioName == "mismatched-required-scenes")
                {
                    ack.componentPropertySceneId = scenario.SceneId;
                    ack.componentStructureSceneId = scenarioName == "required-structure" ? scenario.SceneId :
                        (scenario.SceneId[0] == 'a' ? "b" : "a") + scenario.SceneId.Substring(1);
                }

                var priorFrameCount = scenario.Transport.Messages.Count;
                scenario.AcknowledgeFixture(ack, scenarioName != "primitive-not-offered");
                Assert.That(TeamForgeConnectionService.State, Is.EqualTo(accepted
                    ? TeamForgeConnectionState.Connected : TeamForgeConnectionState.Faulted));
                Assert.That(TeamForgeConnectionService.ComponentPropertySyncAvailable, Is.EqualTo(accepted));
                Assert.That(TeamForgeConnectionService.ExtendedColliderAvailable, Is.EqualTo(accepted && extended));
                Assert.That(TeamForgeConnectionService.ComponentStructureSyncAvailable, Is.EqualTo(accepted && !propertyOnly));
                Assert.That(TeamForgeConnectionService.PrimitiveTemplateSyncAvailable, Is.EqualTo(accepted && !propertyOnly));
                Assert.That(TeamForgeConnectionService.RequiredComponentSceneId ?? string.Empty,
                    Is.EqualTo(scenarioName == "required-structure" ? scenario.SceneId : string.Empty));
                Assert.That(TeamForgeConnectionService.RequiredComponentStructureSceneId ?? string.Empty,
                    Is.EqualTo(scenarioName == "required-structure" ? scenario.SceneId : string.Empty));
                if (!accepted)
                {
                    Assert.That(TeamForgeConnectionService.LastError, Does.Contain("Invalid or uncorrelated Hello acknowledgement"));
                    Assert.That(scenario.Transport.Messages, Has.Count.EqualTo(priorFrameCount));
                    return;
                }

                var pingCount = 0;
                for (var frame = priorFrameCount; frame < scenario.Transport.Messages.Count; frame += 1)
                {
                    var envelope = JsonUtility.FromJson<ProtocolEnvelope>(scenario.Transport.Messages[frame]);
                    if (envelope?.type != "ping") continue;
                    pingCount += 1;
                    Assert.That(envelope.requestId, Is.Not.Null.And.Not.Empty);
                    Assert.That(envelope.protocolVersion, Is.EqualTo(TeamForgeProtocol.Version));
                }
                Assert.That(pingCount, Is.EqualTo(1), "A valid acknowledgement allows the Editor to issue its first Ping.");
            }
        }

        [Test]
        public void HelloRequirementIsPinnedBeforeConnectedObserversCanRequestEditAuthority()
        {
            using (var scenario = new ReadinessScenario())
            {
                var observed = false;
                var observedScene = string.Empty;
                var observedReady = true;
                Action observeFirstConnected = () =>
                {
                    if (observed || TeamForgeConnectionService.State != TeamForgeConnectionState.Connected) return;
                    observed = true;
                    observedScene = TeamForgeConnectionService.RequiredComponentSceneId;
                    observedReady = TeamForgeColliderSyncService.IsSceneEditReady(scenario.SceneId);
                };
                TeamForgeConnectionService.Changed += observeFirstConnected;
                try { scenario.AcknowledgeHello(scenario.SceneId); }
                finally { TeamForgeConnectionService.Changed -= observeFirstConnected; }
                Assert.That(observed, Is.True);
                Assert.That(observedScene, Is.EqualTo(scenario.SceneId));
                Assert.That(observedReady, Is.False,
                    "The first Connected notification must already gate the required Scene, before Hierarchy/selection observers run.");
                foreach (var json in scenario.Transport.Messages)
                {
                    Assert.That(TeamForgeProtocol.TryReadEnvelope(json, out var envelope, out var error), Is.True, error);
                    Assert.That(envelope.type, Is.Not.EqualTo("lock_request"));
                    Assert.That(envelope.type, Is.Not.EqualTo("transform_update"));
                    Assert.That(envelope.type, Is.Not.EqualTo("hierarchy_operation"));
                }
            }
        }

        [Test]
        public void ServerSceneRequiredNoticeOnlyUpdatesCurrentConnectionMetadataBeforeEditorApply()
        {
            using (var scenario = new ReadinessScenario())
            {
                var localB = new Vector3(3f, 4f, 5f);
                scenario.Box.center = localB;
                scenario.Notice(scenario.SceneId);
                Assert.That(TeamForgeConnectionService.RequiredComponentSceneId, Is.EqualTo(scenario.SceneId));
                Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(scenario.SceneId), Is.False);
                Assert.That(TeamForgeColliderSyncService.Ready, Is.False);
                Assert.That(scenario.Box.center, Is.EqualTo(localB));
                Assert.That(scenario.Transport.Messages, Is.Empty);
                scenario.ResetConnectionComponentState();
                Assert.That(string.IsNullOrEmpty(TeamForgeConnectionService.RequiredComponentSceneId), Is.True,
                    "Required Scene metadata belongs to one connection and must not leak into its replacement.");
            }
        }

        [TestCase("not-a-scene-guid")]
        [TestCase("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
        [TestCase("00000000000000000000000000000000")]
        public void InvalidRequiredSceneNoticeCannotAuthorizeSceneEdits(string invalidSceneId)
        {
            using (var scenario = new ReadinessScenario())
            {
                scenario.Notice(invalidSceneId);
                Assert.That(TeamForgeConnectionService.State, Is.EqualTo(TeamForgeConnectionState.Faulted));
                Assert.That(string.IsNullOrEmpty(TeamForgeConnectionService.RequiredComponentSceneId), Is.True);
                Assert.That(scenario.Transport.Messages, Is.Empty);
            }
        }

        private sealed class ReadinessScenario : IDisposable
        {
            private const string Folder = "Assets/__TeamForgeColliderSceneReadinessTests";
            private readonly TeamForgeSharedEditorStateScope shared;
            private readonly Dictionary<FieldInfo, object> scalarValues = new Dictionary<FieldInfo, object>();
            private readonly List<CollectionSnapshot> collections = new List<CollectionSnapshot>();
            private readonly string scenePath = Folder + "/" + Guid.NewGuid().ToString("N") + ".unity";
            private bool disposed;

            internal ReadinessScenario(bool includeOther = false, bool includeThird = false, bool logicalFamily = false, bool ui = false, float uiWidth = 240f, int extraCount = 0)
            {
                for (var index = 0; index < SceneManager.sceneCount; index++)
                    if (SceneManager.GetSceneAt(index).isDirty)
                        Assert.Ignore("Collider readiness tests require clean open Scenes; unsaved work was preserved.");
                shared = new TeamForgeSharedEditorStateScope();
                try
                {
                    Snapshot(typeof(TeamForgeColliderSyncService), true);
                    Snapshot(typeof(TeamForgeConnectionService), false);
                    Snapshot(typeof(TeamForgeTransformSyncService), false);
                    Snapshot(typeof(TeamForgeHierarchySyncService), true);
                    var pingSnapshot = new CollectionSnapshot(Field(typeof(TeamForgeConnectionService), "PendingPings").GetValue(null));
                    collections.Add(pingSnapshot); pingSnapshot.Clear();
                    Field(typeof(TeamForgeHierarchySyncService), "_wasConnected").SetValue(null, false);
                    Field(typeof(TeamForgeHierarchySyncService), "_pendingOperation").SetValue(null, null);
                    ColliderField("_pending", null); ColliderField("_ready", false); ColliderField("_source", null);
                    ColliderField("_sceneId", string.Empty); ColliderField("_scenePath", string.Empty);
                    ColliderField("_wasConnected", false); ColliderField("_rejoinRequested", false);
                    ColliderField("_snapshotRequest", string.Empty); ColliderField("_manualRetryRequired", false);
                    ConnectionField("<State>k__BackingField", TeamForgeConnectionState.Disconnected);
                    ConnectionField("<ComponentPropertySyncAvailable>k__BackingField", true);
                    ConnectionField("<RequiredComponentSceneId>k__BackingField", string.Empty);
                    ConnectionField("_connectionDesired", false);
                    using (TeamForgeTransformSyncService.SuppressSelectionLock())
                        TeamForgeSharedEditorStateScope.SetSingleSelection(null);
                    if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "__TeamForgeColliderSceneReadinessTests");
                    var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    Box = (ui ? new GameObject("UI target", typeof(RectTransform)) :
                        new GameObject("Collider readiness target")).AddComponent<BoxCollider>();
                    if (ui) ((RectTransform)Box.transform).sizeDelta = new Vector2(uiWidth, 80);
                    if (includeOther) Other = new GameObject("Selection companion");
                    for (var index = 0; index < extraCount; index++) Extra.Add(new GameObject($"Group member {index}"));
                    if (includeThird || logicalFamily) Third = new GameObject("Changed selection");
                    if (logicalFamily) Box.transform.SetParent(Third.transform, false);
                    Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                    SceneId = AssetDatabase.AssetPathToGUID(scenePath);
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(Box.gameObject, out var objectId), Is.True);
                    var parentId = string.Empty;
                    if (logicalFamily) Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(Third, out parentId), Is.True);
                    TeamForgeTransformSyncService.SelectionBaseline.Upsert(SceneId, objectId, parentId);
                    foreach (var member in Extra)
                    {
                        Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(member, out var memberId), Is.True);
                        TeamForgeTransformSyncService.SelectionBaseline.Upsert(SceneId, memberId, string.Empty);
                    }
                    if (includeOther)
                    {
                        Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(Other, out var otherId), Is.True);
                        TeamForgeTransformSyncService.SelectionBaseline.Upsert(SceneId, otherId, string.Empty);
                    }
                    if (includeThird)
                    {
                        Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(Third, out var thirdId), Is.True);
                        TeamForgeTransformSyncService.SelectionBaseline.Upsert(SceneId, thirdId, string.Empty);
                    }
                    using (TeamForgeTransformSyncService.SuppressSelectionLock())
                        TeamForgeSharedEditorStateScope.SetSingleSelection(Box.gameObject);
                    ConnectionField("_transport", Transport);
                    ConnectionField("<ConnectionId>k__BackingField", "readiness-" + Guid.NewGuid().ToString("N"));
                    ConnectionField("<State>k__BackingField", TeamForgeConnectionState.Connected);
                    ConnectionField("<PresenceAvailable>k__BackingField", true);
                    ConnectionField("<TransformSyncAvailable>k__BackingField", true);
                    ConnectionField("<HierarchySyncAvailable>k__BackingField", false);
                    ConnectionField("<ProjectTransferAvailable>k__BackingField", false);
                    Invoke(typeof(TeamForgeAuthorityView), "ObserveConnection");
                    if (logicalFamily)
                    {
                        foreach (var map in new[] { "LogicalByEntityId", "EntityIdByLogical", "GlobalByLogical", "LogicalByGlobal" })
                            collections.Add(new CollectionSnapshot(Field(typeof(TeamForgeHierarchyIdentityRegistry), map).GetValue(null)));
                        TeamForgeHierarchyIdentityRegistry.BeginConnectionIdentityEpoch(TeamForgeConnectionService.ConnectionId);
                        TeamForgeHierarchyIdentityRegistry.AllowIdentityBinding();
                        var logicalParent = "tf:" + Guid.NewGuid().ToString("N");
                        var logicalChild = "tf:" + Guid.NewGuid().ToString("N");
                        Assert.That(TeamForgeHierarchyIdentityRegistry.BindLogical(logicalParent, Third), Is.True);
                        Assert.That(TeamForgeHierarchyIdentityRegistry.BindLogical(logicalChild, Box.gameObject), Is.True);
                        TeamForgeTransformSyncService.SelectionBaseline.Upsert(SceneId, logicalParent, string.Empty);
                        TeamForgeTransformSyncService.SelectionBaseline.Upsert(SceneId, logicalChild, logicalParent);
                    }
                    Invoke(typeof(TeamForgeTransformSyncService), "BeginTrackingSelection", false);
                    TransformField("_wasConnected", true);
                    TransformField("_awaitingColliderScene", false);
                    TransformField("_nextIdentityValidationAt", double.MaxValue);
                }
                catch { Dispose(); throw; }
            }

            internal BoxCollider Box { get; }
            internal List<GameObject> Extra { get; } = new List<GameObject>();
            internal GameObject Other { get; }
            internal GameObject Third { get; }
            internal string SceneId { get; }
            internal RecordingTransport Transport { get; } = new RecordingTransport();
            private FieldInfo baselineField;
            private object originalBaseline;
            private string recoveryDirectory;

            // Disposable saved Scene, scoped recovery file and a recording
            // transport. No user's Project descriptor or settings file is written.
            internal void PreserveReviewedPose(bool fromPendingReview)
            {
                if (fromPendingReview)
                {
                    // As when a previous receipt checkpointed a newer tiny edit.
                    Invoke(typeof(TeamForgeTransformSyncService), "ArchiveTransformIntent",
                        TeamForgeTransformState.Capture(Box.transform), null, true, null, null);
                }
                else Invoke(typeof(TeamForgeTransformSyncService), "PreserveCurrentRecoveryIntent", true);
            }

            internal void PrepareScopedRecovery(bool positionOnly = false)
            {
                var service = typeof(TeamForgeProjectService);
                Snapshot(service, false);
                var baseline = TestProjectData.ValidBaseline();
                baselineField = typeof(TeamForgeProjectRegistry).GetField("_baseline", BindingFlags.Instance | BindingFlags.NonPublic);
                originalBaseline = baselineField.GetValue(TeamForgeProjectService.Registry);
                baselineField.SetValue(TeamForgeProjectService.Registry, baseline);
                Field(service, "_descriptor").SetValue(null, new TeamForgeProjectDescriptor
                {
                    projectUuid = baseline.projectUuid, baselineRevision = baseline.baselineRevision,
                    manifestHash = baseline.manifestHash, descriptorHash = baseline.descriptorHash, unityVersion = baseline.unityVersion,
                });
                Field(service, "_wasProjectConnected").SetValue(null, true);
                Field(service, "_receivedRegistrySnapshot").SetValue(null, true);
                Field(service, "<State>k__BackingField").SetValue(null, TeamForgeProjectBootstrapState.BaselineAvailableNoSeed);
                ConnectionField("<ProjectTransferAvailable>k__BackingField", true);
                ConnectionField("<RealtimeBatchAvailable>k__BackingField", false);
                ConnectionField("<DurableSessionRecoveryAvailable>k__BackingField", true);
                ConnectionField("<DurableSessionId>k__BackingField", Guid.NewGuid().ToString());
                ConnectionField("<AuthorityEpoch>k__BackingField", Guid.NewGuid().ToString());
                HierarchyField("_receivedSnapshot", true);
                HierarchyField("_recoveryBlocked", false);
                recoveryDirectory = Path.Combine(Directory.GetCurrentDirectory(), "Library", "TeamForgeReviewed-" + Guid.NewGuid().ToString("N"));
                TransformField("_transformRecovery", new TeamForgeTransformRecoveryStore(Path.Combine(recoveryDirectory, "pose.json")));
                TransformField("_recoverySnapshotReady", true);
                var shared = new CollectionSnapshot(ReadTransform<IDictionary>("RecoveryShared"));
                collections.Add(shared); shared.Clear();
                var objectId = TeamForgeTransformSyncService.SelectedObjectId;
                Invoke(typeof(TeamForgeTransformSyncService), "ObserveRecoveryHierarchy",
                    new TeamForgeHierarchyState { SceneId = SceneId, ObjectId = objectId,
                        Transform = !positionOnly && Box.transform is RectTransform
                            ? TeamForgeTransformState.Capture(Box.transform) : new TeamForgeTransformState() });
                TransformField("_lastRecoveryScope", null);
                TransformField("_lastRecoveryEpoch", null);
            }

            internal IReadOnlyList<TeamForgeTransformRecoveryRow> DropAndReadPoseCheckpoint()
            {
                // Transport loss clears the durable metadata before observers
                // are notified; it does not send the manual Disconnecting event.
                ConnectionField("<ConnectionId>k__BackingField", string.Empty);
                ConnectionField("<State>k__BackingField", TeamForgeConnectionState.Disconnected);
                ConnectionField("<TransformSyncAvailable>k__BackingField", false);
                ConnectionField("<HierarchySyncAvailable>k__BackingField", false);
                ConnectionField("<ProjectTransferAvailable>k__BackingField", false);
                ConnectionField("<DurableSessionRecoveryAvailable>k__BackingField", false);
                ConnectionField("<AuthorityEpoch>k__BackingField", string.Empty);
                ConnectionField("<DurableSessionId>k__BackingField", string.Empty);
                Invoke(typeof(TeamForgeAuthorityView), "ObserveConnection");
                Invoke(typeof(TeamForgeTransformSyncService), "OnConnectionChanged");
                return ReadPoseCheckpoint();
            }

            internal IReadOnlyList<TeamForgeTransformRecoveryRow> ReadPoseCheckpoint()
            {
                var checkpoint = new TeamForgeTransformRecoveryStore(Path.Combine(recoveryDirectory, "pose.json"));
                Assert.That(checkpoint.Load(out var error), Is.True, error);
                return checkpoint.Rows();
            }

            internal TransformUpdateMessage SubmitReviewedTransform(Vector3 desired)
            {
                PrepareScopedRecovery();
                var objectId = TeamForgeTransformSyncService.SelectedObjectId;
                Box.transform.localPosition = desired;
                Invoke(typeof(TeamForgeTransformSyncService), "PreserveCurrentRecoveryIntent", true);
                var rows = TeamForgeTransformSyncService.RecoveryRows();
                Assert.That(rows, Has.Count.EqualTo(1));
                Assert.That(rows[0].desired.LocalPosition, Is.EqualTo(desired));
                Assert.That(TeamForgeTransformSyncService.RestoreSharedRecoveryTarget(rows[0].Key, out var error), Is.True, error);
                Assert.That(SendLock(), Is.True);
                Assert.That(Transport.Messages, Has.Count.EqualTo(1));
                GrantSelectedLock(TeamForgeProtocol.Deserialize<LockRequestMessage>(Transport.Messages[0]).requestId);
                Transport.Messages.Clear();
                Assert.That(TeamForgeTransformSyncService.ResubmitRecovery(rows[0].Key, 0, out error), Is.True, error);
                Assert.That(Transport.Messages, Has.Count.EqualTo(1));
                var request = TeamForgeProtocol.Deserialize<TransformUpdateMessage>(Transport.Messages[0]);
                Assert.That(request.type, Is.EqualTo("transform_update"));
                Assert.That(request.objectId, Is.EqualTo(objectId));
                return request;
            }

            internal void KnownSource()
            {
                ColliderField("_sceneId", SceneId);
                ColliderField("_scenePath", scenePath);
                ColliderField("_stateProjectId", TeamForgeConnectionService.Settings.ProjectId);
                ColliderField("_stateSessionId", TeamForgeConnectionService.Settings.SessionId);
                ColliderField("_source", new TeamForgeComponentSource { projectUuid = "315b1ce0-5da1-4336-83ba-8ad070f38231" });
                ColliderField("_ready", false); ColliderField("_joinedConnection", string.Empty);
            }
            internal void RequiredScene(string sceneId) => ConnectionField("<RequiredComponentSceneId>k__BackingField", sceneId);
            internal void ColliderField(string name, object value) => Field(typeof(TeamForgeColliderSyncService), name).SetValue(null, value);
            internal void ConnectionField(string name, object value) => Field(typeof(TeamForgeConnectionService), name).SetValue(null, value);
            internal void TransformField(string name, object value) => Field(typeof(TeamForgeTransformSyncService), name).SetValue(null, value);
            internal T ReadTransform<T>(string name) => (T)Field(typeof(TeamForgeTransformSyncService), name).GetValue(null);
            internal bool SendLock() => (bool)Invoke(typeof(TeamForgeTransformSyncService), "SendLockRequest", false);
            internal bool SendTransform() => (bool)Invoke(typeof(TeamForgeTransformSyncService), "TrySendCurrentTransform", true);
            internal void RefreshTransformConnection()
            {
                Invoke(typeof(TeamForgeAuthorityView), "ObserveConnection");
                Invoke(typeof(TeamForgeTransformSyncService), "OnConnectionChanged");
            }
            internal void UpdateTransform() => Invoke(typeof(TeamForgeTransformSyncService), "Update");
            internal void NotifySceneSaved() => Invoke(typeof(TeamForgeTransformSyncService), "OnTransformSceneSaved", Box.gameObject.scene);
            internal void RejectTransformRequest(ProtocolErrorMessage message) =>
                Invoke(typeof(TeamForgeTransformSyncService), "OnProtocolErrorReceived", message);
            internal void ReleaseReceipt(LockReleasedMessage message) =>
                Invoke(typeof(TeamForgeTransformSyncService), "HandleLockReleased", message);
            internal bool HasNavigationBaseline()
            {
                var target = ReadTransform<object>("_focus");
                var start = ((TeamForgeTransformState, string, string, string))
                    target.GetType().GetField("Navigation").GetValue(target);
                return start.Item1 != null && ReferenceEquals(start.Item1, ReadTransform<TeamForgeTransformState>("_stateAtLockRequest"));
            }
            internal Vector3 TrackedConfirmedPosition(GameObject gameObject)
            {
                var target = typeof(TeamForgeTransformSyncService)
                    .GetMethod("TargetFor", PrivateStatic, null, new[] { typeof(GameObject) }, null)
                    .Invoke(null, new object[] { gameObject });
                Assert.That(target, Is.Not.Null);
                return ((TeamForgeTransformState)target.GetType().GetField("LastConfirmed").GetValue(target)).LocalPosition;
            }
            internal bool HasPendingTransform(string requestId) =>
                ((IDictionary)Field(typeof(TeamForgeTransformSyncService), "PendingOperationByRequestId").GetValue(null)).Contains(requestId);
            internal bool HasProtectedSelectedConflict() =>
                ((HashSet<string>)Field(typeof(TeamForgeTransformSyncService), "ProtectedConflictKeys").GetValue(null)).Contains(
                    SceneId + "\n" + TeamForgeTransformSyncService.SelectedObjectId);
            internal void ReceiveLock(ProtocolEnvelope message) => Invoke(typeof(TeamForgeTransformSyncService),
                "OnTransformMessageReceived", message.type, TeamForgeProtocol.Serialize(message));
            internal void GrantSelectedLock(string requestId, string objectId = null)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var grant = new LockStateMessage
                {
                    type = "lock_granted", protocolVersion = TeamForgeProtocol.Version,
                    requestId = requestId, serverTimestampUnixMs = now,
                    lockState = new TeamForgeLockRecord
                    {
                        sceneId = SceneId, objectId = objectId ?? TeamForgeTransformSyncService.SelectedObjectId,
                        ownerUserId = TeamForgeConnectionService.Settings.UserId,
                        ownerConnectionId = TeamForgeConnectionService.ConnectionId,
                        ownerDisplayName = "Readiness fixture owner", ownerColor = "#E57373", expiresAtUnixMs = now + 60000,
                    },
                };
                if (objectId == null) Invoke(typeof(TeamForgeTransformSyncService), "HandleLockGranted", grant);
                else ReceiveLock(grant);
            }
            internal void SendHierarchy(HierarchyOperationMessage message) => Invoke(typeof(TeamForgeHierarchySyncService), "SendOperation", message, false);
            internal void Notice(string sceneId)
            {
                var json = "{\"type\":\"component_scene_required\",\"protocolVersion\":1,\"sceneId\":\"" + sceneId + "\",\"serverRevision\":7}";
                var epoch = (int)Field(typeof(TeamForgeConnectionService), "_connectionEpoch").GetValue(null);
                Invoke(typeof(TeamForgeConnectionService), "HandleComponentSceneRequired", epoch, Transport, json);
            }
            internal void AcknowledgeHello(string sceneId)
            {
                const string requestId = "readiness-hello-current";
                ConnectionField("_helloRequestId", requestId);
                ConnectionField("_componentPropertyOffered", true);
                ConnectionField("_componentPreviewOffered", false);
                ConnectionField("<State>k__BackingField", TeamForgeConnectionState.Handshaking);
                var acknowledgement = new HelloAckMessage
                {
                    type = "hello_ack", protocolVersion = TeamForgeProtocol.Version, requestId = requestId,
                    connectionId = "readiness-hello-connection", serverVersion = "test",
                    userId = TeamForgeConnectionService.Settings.UserId.Trim(), presenceEnabled = true,
                    transformSyncEnabled = true, hierarchySyncEnabled = true, projectTransferEnabled = true,
                    componentPropertySyncEnabled = true, componentPropertySceneId = sceneId,
                };
                var epoch = (int)Field(typeof(TeamForgeConnectionService), "_connectionEpoch").GetValue(null);
                Invoke(typeof(TeamForgeConnectionService), "HandleHelloAck", epoch, Transport, JsonUtility.ToJson(acknowledgement));
            }
            internal void AcknowledgeFixture(HelloAckMessage acknowledgement, bool primitiveOffered)
            {
                const string requestId = "readiness-capability-current";
                acknowledgement.requestId = requestId;
                acknowledgement.userId = TeamForgeConnectionService.Settings.UserId.Trim();
                ConnectionField("_helloRequestId", requestId);
                ConnectionField("_componentPropertyOffered", true);
                ConnectionField("_componentStructureOffered", true);
                ConnectionField("_primitiveTemplateOffered", primitiveOffered);
                ConnectionField("_componentPreviewOffered", false);
                ConnectionField("<State>k__BackingField", TeamForgeConnectionState.Handshaking);
                var epoch = (int)Field(typeof(TeamForgeConnectionService), "_connectionEpoch").GetValue(null);
                Invoke(typeof(TeamForgeConnectionService), "HandleHelloAck", epoch, Transport, JsonUtility.ToJson(acknowledgement));
            }

            internal void HierarchyField(string name, object value) => Field(typeof(TeamForgeHierarchySyncService), name).SetValue(null, value);
            internal T ReadHierarchy<T>(string name) => (T)Field(typeof(TeamForgeHierarchySyncService), name).GetValue(null);
            internal void ColliderReadinessChanged() => Invoke(typeof(TeamForgeHierarchySyncService), "OnColliderSceneChanged");
            internal void ResetConnectionComponentState() => Invoke(typeof(TeamForgeConnectionService), "ForgetCoordinator");
            private void Snapshot(Type type, bool clearCollections)
            {
                foreach (var field in type.GetFields(PrivateStatic))
                {
                    if (field.IsLiteral) continue;
                    var value = field.GetValue(null);
                    if (!field.IsInitOnly) scalarValues[field] = value;
                    else if (clearCollections && value is IEnumerable)
                    {
                        var snapshot = new CollectionSnapshot(value);
                        collections.Add(snapshot); snapshot.Clear();
                    }
                }
            }
            private static FieldInfo Field(Type type, string name) => type.GetField(name, PrivateStatic)
                ?? throw new MissingFieldException(type.FullName, name);
            private static object Invoke(Type type, string name, params object[] args) =>
                (type.GetMethod(name, PrivateStatic) ?? throw new MissingMethodException(type.FullName, name)).Invoke(null, args);
            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                try
                {
                    ColliderField("_ready", false); ColliderField("_pending", null); ColliderField("_scenePath", string.Empty);
                    ConnectionField("<State>k__BackingField", TeamForgeConnectionState.Disconnected);
                    if (Box != null) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    AssetDatabase.DeleteAsset(scenePath);
                    if (AssetDatabase.IsValidFolder(Folder) && AssetDatabase.FindAssets(string.Empty, new[] { Folder }).Length == 0)
                        AssetDatabase.DeleteAsset(Folder);
                }
                finally
                {
                    baselineField?.SetValue(TeamForgeProjectService.Registry, originalBaseline);
                    foreach (var collection in collections) collection.Restore();
                    foreach (var scalar in scalarValues) scalar.Key.SetValue(null, scalar.Value);
                    shared.Dispose();
                    if (recoveryDirectory != null && Directory.Exists(recoveryDirectory)) Directory.Delete(recoveryDirectory, true);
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
                else foreach (var item in items) collection.GetType().GetMethod("Add").Invoke(collection, new[] { item });
            }
        }
    }
}
