using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using Connection = EunSung.TeamForge.TeamForgeConnectionService;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeConnectionPlayModeTests
    {
        private const BindingFlags Private = BindingFlags.Static | BindingFlags.NonPublic;
        private static readonly Type Service = typeof(Connection);
        private static int Epoch => (int)Service.GetField("_connectionEpoch", Private).GetValue(null);
        private static object Transport => Service.GetField("_transport", Private).GetValue(null);
        private static bool Offered => (bool)Service.GetField("_primitiveTemplateOffered", Private).GetValue(null);
        private static bool Ready => Connection.State == TeamForgeConnectionState.Connected &&
            !string.IsNullOrEmpty(Connection.ConnectionId) && TeamForgeHierarchySyncService.SnapshotReady;

        private Action _restore;

        private void PrepareLoopback()
        {
            if (!Application.isBatchMode ||
                Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") < 0)
                Assert.Ignore("Requires the disposable Realtime E2E project and loopback Coordinator.");

            var settings = Connection.Settings;
            Assert.That(Connection.State, Is.EqualTo(TeamForgeConnectionState.Disconnected));
            Assert.That(string.IsNullOrEmpty(settings.EffectiveAuthenticationToken) &&
                !TeamForgeConnectionSettings.HasGuestTransientAuthenticationToken &&
                !TeamForgeConnectionSettings.HasTestLabGuestAuthenticationOverride, Is.True);
            var saved = EditorJsonUtility.ToJson(settings);
            var enabled = EditorSettings.enterPlayModeOptionsEnabled;
            var options = EditorSettings.enterPlayModeOptions;
            var property = Connection.ComponentPropertySyncOptIn;
            var structure = Connection.ComponentStructureSyncOptIn;
            var primitive = Connection.PrimitiveTemplateSyncOptIn;
            _restore = () =>
            {
                EditorSettings.enterPlayModeOptions = options;
                EditorSettings.enterPlayModeOptionsEnabled = enabled;
                EditorJsonUtility.FromJsonOverwrite(saved, settings);
                settings.SaveSettings();
                SetOffers(property, structure, primitive);
            };

            SetOffers(true, true, true);
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            settings.ServerAddress = "http://127.0.0.1:5080";
            settings.RealtimePath = "ws";
            settings.ProjectId = "ci-play-retry";
            settings.SessionId = Guid.NewGuid().ToString("N");
            settings.AutoReconnect = true;
        }

        [UnityTest]
        public IEnumerator RetainedHostRejoinDuringPlayKeepsIntentUntilEditMode()
        {
            PrepareLoopback();
            Connection.Settings.CoordinatorListenHost = "127.0.0.1";
            var epoch = Epoch;
            var sent = Connection.MessagesSent;
            yield return new EnterPlayMode(false);

            // Start at the retained Host's verified route hand-off. The
            // independent bridge retention fixture covers control adoption.
            var routed = Connection.TryUseOwnedHostControlAddress(Connection.Settings.ServerAddress,
                Connection.Settings.CoordinatorListenHost, out var routeError);
            if (routed) Connection.ResumeAfterRetainedHostReattach();
            var held = routed && Waiting(epoch, 1, sent) && Connection.OwnedHostConnectionDesired;
            for (var i = 0; i < 3; i++)
            {
                yield return null;
                held &= Waiting(epoch, 1, sent) && Connection.OwnedHostConnectionDesired;
            }

            yield return new ExitPlayMode();
            Assert.That(routed, Is.True, routeError);
            Assert.That(held, Is.True, "Play must not spend the automatic rejoin or forget the owned Host.");
            var deadline = EditorApplication.timeSinceStartup + 20;
            while (!Ready && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(Ready && Offered && Connection.OwnedHostConnectionDesired, Is.True, Connection.LastError);
            Assert.That(Epoch, Is.EqualTo(epoch + 1), "Only one socket should be opened, after Play.");
            Assert.That(Connection.ReconnectAttempt, Is.Zero);
        }

        [UnityTest]
        public IEnumerator AutomaticRetryWaitsThroughPlayWithoutDomainReloadAndOffersPrimitivesAgain()
        {
            PrepareLoopback();
            Connection.Connect();
            var deadline = EditorApplication.timeSinceStartup + 20;
            while (!Ready && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(Ready && Offered, Is.True, Connection.LastError);
            var firstId = Connection.ConnectionId;
            var firstEpoch = Epoch;

            yield return new EnterPlayMode(false);
            var stayedConnected = Application.isPlaying && EditorApplication.isPlaying &&
                Epoch == firstEpoch && Connection.ConnectionId == firstId && Transport != null;

            // Inject the close notification on the real socket and make its
            // timer due. Do not sleep hoping to hit the retry window.
            Service.GetMethod("OnTransportClosed", Private).Invoke(null,
                new object[] { firstEpoch, Transport, "Play reconnect test" });
            var sent = Connection.MessagesSent;
            Service.GetField("_nextReconnectUtc", Private).SetValue(null, DateTime.MinValue);
            Service.GetMethod("Update", Private).Invoke(null, null);
            for (var frame = 0; frame < 3; frame++) yield return null;
            var held = Waiting(firstEpoch + 1, 1, sent);

            // Cover the second entry point too: a socket already dispatched
            // just before Play reports Connected during Play. Start it below
            // the timer gate to control ordering; the real transport calls back.
            var raced = false;
            if (held)
            {
                Service.GetMethod("BeginConnect", Private).Invoke(null, new object[] { true });
                deadline = EditorApplication.timeSinceStartup + 20;
                while (Connection.State == TeamForgeConnectionState.Connecting &&
                       EditorApplication.timeSinceStartup < deadline) yield return null;
                raced = !TeamForgePrimitiveTemplateRuntime.IsSupportedEditor(out var reason) &&
                    Connection.LastError == reason && Waiting(firstEpoch + 3, 2, sent);
            }

            yield return new ExitPlayMode();
            Assert.That(stayedConnected, Is.True, "The original connection must survive entry to Play.");
            Assert.That(held, Is.True, "A due retry must not open a socket during Play.");
            Assert.That(raced, Is.True, "A late socket must be retired without Hello or losing retry intent.");
            deadline = EditorApplication.timeSinceStartup + 20;
            while (!Ready && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(Ready && Offered, Is.True, Connection.LastError);
            Assert.That(Epoch, Is.EqualTo(firstEpoch + 4), "Only one socket should be opened after Play.");
            Assert.That(Connection.ConnectionId, Is.Not.EqualTo(firstId));
            Assert.That(Connection.ReconnectAttempt, Is.Zero);
        }

        [UnityTest]
        public IEnumerator PrivatePlayKeepsRuntimeNameAndRestoresLatestPeerRenameBeforeNextLocalEdit() =>
            PrivatePlayHandoff(inspector: false);

        [UnityTest]
        public IEnumerator PrivatePlayRestoresPeerActiveAndLatestLayerBeforeNextLocalEdit() =>
            PrivatePlayHandoff(inspector: true);

        [UnityTest]
        public IEnumerator PrivatePlayRestoresActiveAndSettingsOnTheSameObjectInEitherOrder() =>
            PrivatePlayHandoff(inspector: true, combined: true);

        [UnityTest]
        public IEnumerator PrivatePlayRestoresRenamesAndInspectorChangesInEitherOrder() =>
            PrivatePlayHandoff(inspector: true, combined: true, renamed: true);

        [UnityTest]
        public IEnumerator PrivatePlayRestoresPeerEditsOnAnObjectCreatedAndSavedAfterJoining() =>
            PrivatePlayHandoff(inspector: true, combined: true, renamed: true, createdInSession: true);

        private IEnumerator PrivatePlayHandoff(bool inspector, bool combined = false, bool renamed = false,
            bool createdInSession = false)
        {
            PrepareLoopback();
            Selection.activeObject = null;
            var path = "Assets/__TeamForgePrivateNames_" + Guid.NewGuid().ToString("N") + ".unity";
            _restore += () =>
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(path);
            };
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var target = new GameObject(createdInSession ? "Seed" : "Saved A");
            var other = new GameObject("Saved B");
            Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
            yield return null;
            Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var id), Is.True);
            Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(other, out var otherId), Is.True);
            var sceneId = AssetDatabase.AssetPathToGUID(path);
            Connection.Connect();
            var deadline = EditorApplication.timeSinceStartup + 20;
            while ((!Ready || TeamForgeHierarchySyncService.TrackedObjectCount != 2) &&
                   EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(Ready && TeamForgeHierarchySyncService.TrackedObjectCount == 2, Is.True, Connection.LastError);
            var connectionId = Connection.ConnectionId;

            var savedId = id;
            if (createdInSession)
            {
                // Let the ordinary Editor scan publish the create before Save
                // gives the object a persistent Unity ID. Never inject a binding.
                target = new GameObject("Saved A");
                Undo.RegisterCreatedObjectUndo(target, "Create during collaboration");
                EditorSceneManager.MarkSceneDirty(scene);
                deadline = EditorApplication.timeSinceStartup + 10;
                while ((TeamForgeHierarchySyncService.TrackedObjectCount != 3 ||
                        TeamForgeHierarchySyncService.HasPendingOperation) &&
                       EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(TeamForgeHierarchySyncService.TrackedObjectCount, Is.EqualTo(3));
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
                Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(target, out id), Is.True);
                Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                yield return null;
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out savedId), Is.True);
                Assert.That(TeamForgeHierarchyIdentityRegistry.HasCurrentSavedAlias(id, target), Is.True);
                Assert.That(GlobalObjectId.TryParse(id, out _), Is.False, "The logical key cannot pass the saved-ID-only Play guard.");
                Assert.That(TeamForgeHierarchyIdentityRegistry.SavedAliasFor(id), Is.EqualTo(savedId));
            }

            using var peer = new ClientWebSocketTransport(new Uri("ws://127.0.0.1:5080/ws"), new ClientWebSocket());
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var inbox = new ConcurrentQueue<string>();
            peer.TextReceived += inbox.Enqueue;
            string response = null;
            IEnumerator Await(Task write, string type, ConcurrentQueue<string> source = null, string requestId = null)
            {
                var end = EditorApplication.timeSinceStartup + 10;
                while (EditorApplication.timeSinceStartup < end)
                {
                    if (write.IsCompleted)
                    {
                        write.GetAwaiter().GetResult();
                        if (type == null) yield break;
                        while ((source ?? inbox).TryDequeue(out var json))
                        {
                            Assert.That(TeamForgeProtocol.TryReadEnvelope(json, out var header, out var error), Is.True, error);
                            Assert.That(header.type, Is.Not.EqualTo("error"));
                            Assert.That(header.type, Is.Not.EqualTo("hierarchy_conflict"));
                            if (header.type != type || (requestId != null && header.requestId != requestId)) continue;
                            response = json;
                            yield break;
                        }
                    }
                    yield return null;
                }
                Assert.Fail("Timed out waiting for the test peer: " + type);
            }
            IEnumerator CheckSelection(GameObject selected, bool playing)
            {
                PresenceUpdateMessage sample;
                using (TeamForgeTransformSyncService.SuppressSelectionLock())
                {
                    try
                    {
                        Selection.activeGameObject = selected;
                        Assert.That(Selection.activeGameObject, Is.SameAs(selected));
                        sample = TeamForgePresenceSafetyTests.CaptureCurrentPresence(Connection.Settings.UserId);
                    }
                    finally { Selection.activeObject = null; }
                }

                // An earlier automatic heartbeat with no selection must not pass this check.
                Assert.That(Connection.SendPresence(sample), Is.True);
                yield return Await(Task.CompletedTask, "presence_updated", requestId: sample.requestId);
                var seen = TeamForgeProtocol.Deserialize<PresenceChangedMessage>(response).presence;
                Assert.That(seen.connectionId, Is.EqualTo(connectionId));
                Assert.That(seen.activity, Is.EqualTo(playing ? "Play Mode" : "Selecting"));
                Assert.That(seen.selectedObjectId, Is.EqualTo(playing ? string.Empty : id));
                Assert.That(seen.selectedObjectName, Is.EqualTo(playing ? string.Empty : selected.name));
            }
            const string user = "play-name-peer";
            yield return Await(peer.ConnectAsync(limit.Token), null);
            var hello = new HelloMessage {
                type = "hello", protocolVersion = TeamForgeProtocol.Version, requestId = "play-peer",
                userId = user, userName = user, userColor = "#AABBCC", supportsPresence = true,
                projectId = Connection.Settings.ProjectId, sessionId = Connection.Settings.SessionId,
                supportsHierarchySync = true, supportsTransformSync = true,
            };
            yield return Await(peer.SendTextAsync(TeamForgeProtocol.Serialize(hello), limit.Token), "hierarchy_snapshot");
            var snapshot = TeamForgeProtocol.Deserialize<HierarchySnapshotMessage>(response);
            Assert.That(Array.Exists(snapshot.objects, x => x.sceneId == sceneId && x.objectId == id && x.name == "Saved A"), Is.True);
            if (inspector)
            {
                Assert.That(Connection.HierarchyActiveStateAvailable && Connection.HierarchyObjectSettingsAvailable, Is.True);
                Assert.That(Array.Exists(snapshot.objects, x => x.objectId == id && x.activeState == "active"), Is.True);
                Assert.That(Array.Exists(snapshot.objects, x => x.objectId == otherId && x.tag == "Untagged" && x.layer == 0), Is.True);
            }
            var revision = snapshot.serverRevision;
            yield return new EnterPlayMode(false);
            Assert.That(EditorApplication.isPlaying && Connection.ConnectionId == connectionId, Is.True);
            var runtime = Array.Find(SceneManager.GetSceneByPath(path).GetRootGameObjects(), x => x.name == "Saved A");
            Assert.That(runtime, Is.Not.Null);
            runtime.name = "Private runtime A";
            if (!inspector) yield return CheckSelection(runtime, playing: true);
            var runtimeB = Array.Find(SceneManager.GetSceneByPath(path).GetRootGameObjects(), x => x.name == "Saved B");
            if (inspector)
            {
                Assert.That(runtimeB, Is.Not.Null);
                runtimeB.layer = 5;
            }
            // In the combined case A gets Active first and B gets Layer first.
            var commands = combined ? new[] {
                new HierarchyOperationMessage { kind = "set_active_state", objectId = id, activeState = "inactive" },
                new HierarchyOperationMessage { kind = "set_object_settings", objectId = id, tag = "Untagged", layer = 2 },
                new HierarchyOperationMessage { kind = "set_object_settings", objectId = otherId, tag = "Untagged", layer = 2 },
                new HierarchyOperationMessage { kind = "set_active_state", objectId = otherId, activeState = "inactive" },
                new HierarchyOperationMessage { kind = "set_object_settings", objectId = otherId, tag = "Untagged", layer = 4 },
            } : inspector ? new[] {
                new HierarchyOperationMessage { kind = "set_active_state", objectId = id, activeState = "inactive" },
                new HierarchyOperationMessage { kind = "set_object_settings", objectId = otherId, tag = "Untagged", layer = 2 },
                new HierarchyOperationMessage { kind = "set_object_settings", objectId = otherId, tag = "Untagged", layer = 4 },
            } : new[] {
                new HierarchyOperationMessage { kind = "rename_object", objectId = id, name = "Peer one" },
                new HierarchyOperationMessage { kind = "rename_object", objectId = id, name = "Peer two" },
            };
            if (renamed)
            {
                // A gets a name before its Inspector changes, B gets one after.
                var edits = new System.Collections.Generic.List<HierarchyOperationMessage>(commands);
                edits.Insert(0, new HierarchyOperationMessage { kind = "rename_object", objectId = id, name = "Peer A" });
                edits.Add(new HierarchyOperationMessage { kind = "rename_object", objectId = otherId, name = "Peer B" });
                commands = edits.ToArray();
            }
            foreach (var op in commands)
            {
                op.type = "hierarchy_operation";
                op.protocolVersion = TeamForgeProtocol.Version;
                op.requestId = Guid.NewGuid().ToString("N");
                op.operationId = Guid.NewGuid().ToString("N");
                op.userId = user;
                op.sceneId = sceneId;
                op.baseRevision = revision;
                yield return Await(peer.SendTextAsync(TeamForgePrimitiveHierarchyWire.SerializeOperation(op), limit.Token), "hierarchy_applied");
                var ack = TeamForgeProtocol.Deserialize<HierarchyAppliedMessage>(response);
                Assert.That(ack.operationId, Is.EqualTo(op.operationId));
                Assert.That(ack.kind, Is.EqualTo(op.kind));
                Assert.That(ack.changedObjects.Length, Is.EqualTo(1));
                Assert.That(ack.changedObjects[0].objectId, Is.EqualTo(op.objectId));
                if (op.kind == "rename_object") Assert.That(ack.changedObjects[0].name, Is.EqualTo(op.name));
                if (op.kind == "set_active_state") Assert.That(ack.changedObjects[0].activeState, Is.EqualTo("inactive"));
                if (op.kind == "set_object_settings") Assert.That(ack.changedObjects[0].layer, Is.EqualTo(op.layer));
                revision++;
                Assert.That(ack.serverRevision, Is.EqualTo(revision));
                deadline = EditorApplication.timeSinceStartup + 10;
                while (TeamForgeAuthorityView.Current.SessionRevision < revision &&
                       EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(TeamForgeAuthorityView.Current.SessionRevision, Is.EqualTo(revision));
                Assert.That(runtime.name, Is.EqualTo("Private runtime A"));
                if (inspector)
                {
                    Assert.That(runtime.activeSelf, Is.True);
                    Assert.That(runtimeB.layer, Is.EqualTo(5));
                    Assert.That(runtimeB.name, Is.EqualTo("Saved B"));
                    if (combined)
                    {
                        Assert.That(runtime.layer, Is.Zero);
                        Assert.That(runtimeB.activeSelf, Is.True);
                    }
                }
            }

            yield return new ExitPlayMode();
            yield return null;
            Assert.That(Ready && Connection.ConnectionId == connectionId, Is.True, Connection.LastError);
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(id, out var restored), Is.True);
            if (createdInSession)
            {
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(savedId, out var saved), Is.True);
                Assert.That(restored, Is.SameAs(saved));
                Assert.That(TeamForgeHierarchyIdentityRegistry.HasCurrentSavedAlias(id, restored), Is.True);
            }
            var expectedName = renamed ? "Peer A" : inspector ? "Saved A" : "Peer two";
            Assert.That(restored.name, Is.EqualTo(expectedName));
            if (!inspector) yield return CheckSelection(restored, playing: false);
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(otherId, out var companion), Is.True);
            if (renamed) Assert.That(companion.name, Is.EqualTo("Peer B"));
            if (inspector)
            {
                Assert.That(restored.activeSelf, Is.False);
                Assert.That(companion.layer, Is.EqualTo(4));
            }
            if (combined)
            {
                Assert.That(restored.layer, Is.EqualTo(2));
                Assert.That(companion.activeSelf, Is.False);
            }
            Undo.RecordObject(companion, "Independent edit after Play");
            companion.name = "Edit B";
            Undo.FlushUndoRecordObjects();
            EditorSceneManager.MarkSceneDirty(companion.scene);
            yield return Await(Task.CompletedTask, "hierarchy_applied");
            var edit = TeamForgeProtocol.Deserialize<HierarchyAppliedMessage>(response);
            Assert.That(edit.serverRevision, Is.EqualTo(revision + 1), "No stale A may precede the independent B edit.");
            Assert.That(edit.objectId, Is.EqualTo(otherId));
            Assert.That(edit.kind, Is.EqualTo("rename_object"));
            Assert.That(edit.changedObjects[0].name, Is.EqualTo("Edit B"));
            Assert.That(restored.name, Is.EqualTo(expectedName));
            if (inspector)
            {
                Assert.That(restored.activeSelf, Is.False);
                Assert.That(companion.layer, Is.EqualTo(4));
                Assert.That(edit.changedObjects[0].layer, Is.EqualTo(4));
                if (combined) Assert.That(edit.changedObjects[0].activeState, Is.EqualTo("inactive"));
            }
            if (renamed)
            {
                // A late peer must see the exact revision, not a stale echo from Play.
                using var observer = new ClientWebSocketTransport(new Uri("ws://127.0.0.1:5080/ws"), new ClientWebSocket());
                var observed = new ConcurrentQueue<string>();
                observer.TextReceived += observed.Enqueue;
                yield return Await(observer.ConnectAsync(limit.Token), null);
                hello.userId = hello.userName = "play-late-peer";
                hello.requestId = "play-late";
                yield return Await(observer.SendTextAsync(TeamForgeProtocol.Serialize(hello), limit.Token), "hierarchy_snapshot", observed);
                var late = TeamForgeProtocol.Deserialize<HierarchySnapshotMessage>(response);
                Assert.That(late.serverRevision, Is.EqualTo(revision + 1));
                if (createdInSession)
                {
                    Assert.That(late.objects.Length, Is.EqualTo(3));
                    Assert.That(Array.Exists(late.objects, x => x.objectId == savedId), Is.False);
                    Assert.That(Array.FindAll(late.objects, x => x.objectId == id).Length, Is.EqualTo(1));
                }
                Assert.That(Array.Exists(late.objects, x => x.objectId == id && x.name == "Peer A" &&
                    x.activeState == "inactive" && x.layer == 2), Is.True);
                Assert.That(Array.Exists(late.objects, x => x.objectId == otherId && x.name == "Edit B" &&
                    x.activeState == "inactive" && x.layer == 4), Is.True);
            }
        }

        private static bool Waiting(int epoch, int attempt, long sent) =>
            EditorApplication.isPlaying && Connection.State == TeamForgeConnectionState.Reconnecting &&
            Connection.ConnectionDesired && Transport == null && Epoch == epoch &&
            Connection.ReconnectAttempt == attempt && Connection.MessagesSent == sent;

        private static void SetOffers(bool property, bool structure, bool primitive)
        {
            Assert.That(Connection.TrySetComponentPropertySyncOptIn(property, out var error), Is.True, error);
            Assert.That(Connection.TrySetComponentStructureSyncOptIn(structure, out error), Is.True, error);
            Assert.That(Connection.TrySetPrimitiveTemplateSyncOptIn(primitive, out error), Is.True, error);
        }

        [UnityTearDown]
        public IEnumerator RestoreSettings()
        {
            if (_restore == null) yield break;
            if (EditorApplication.isPlaying || Application.isPlaying) yield return new ExitPlayMode();
            Connection.Disconnect();
            var deadline = EditorApplication.timeSinceStartup + 10;
            while (Connection.State == TeamForgeConnectionState.Disconnecting &&
                   EditorApplication.timeSinceStartup < deadline) yield return null;
            var restore = _restore;
            _restore = null;
            restore();
        }
    }
}
