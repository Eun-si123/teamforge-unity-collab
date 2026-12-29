using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeProtocolTests
    {
        [Test]
        public void PingRoundTripsThroughJsonUtility()
        {
            var source = new PingMessage
            {
                type = "ping",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = "ping-42",
                clientTimestampUnixMs = 1786000000000,
            };

            var json = TeamForgeProtocol.Serialize(source);
            var envelopeRead = TeamForgeProtocol.TryReadEnvelope(json, out var envelope, out var error);
            var restored = TeamForgeProtocol.Deserialize<PingMessage>(json);

            Assert.That(envelopeRead, Is.True, error);
            Assert.That(envelope.type, Is.EqualTo("ping"));
            Assert.That(restored.requestId, Is.EqualTo(source.requestId));
            Assert.That(restored.clientTimestampUnixMs, Is.EqualTo(source.clientTimestampUnixMs));
        }

        [Test]
        public void RejectsDifferentProtocolVersion()
        {
            const string json = "{\"type\":\"pong\",\"protocolVersion\":999,\"requestId\":\"x\"}";

            var success = TeamForgeProtocol.TryReadEnvelope(json, out _, out var error);

            Assert.That(success, Is.False);
            Assert.That(error, Does.Contain("mismatch"));
        }

        [Test]
        public void PresenceSnapshotRoundTripsNestedCameraAndSelectionData()
        {
            var source = new PresenceSnapshotMessage
            {
                type = "presence_snapshot",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = "hello-1",
                members = new[]
                {
                    new PresenceRecord
                    {
                        userId = "editor-a",
                        connectionId = "connection-a",
                        displayName = "Editor A",
                        color = "#64B5F6",
                        sceneId = "scene-guid",
                        sceneName = "SampleScene",
                        selectedObjectId = "GlobalObjectId_V1-2-scene-guid-1-0",
                        selectedObjectName = "Cube",
                        hasSceneView = true,
                        cameraPosition = new TeamForgeVector3Dto { x = 1, y = 2, z = 3 },
                        cameraRotation = new TeamForgeQuaternionDto { w = 1 },
                        cameraPivot = new TeamForgeVector3Dto { x = 4, y = 5, z = 6 },
                        cameraSize = 8,
                        activity = "Selecting",
                        lastHeartbeatUnixMs = 1786000000000,
                    },
                },
            };

            var restored = TeamForgeProtocol.Deserialize<PresenceSnapshotMessage>(TeamForgeProtocol.Serialize(source));

            Assert.That(restored.members, Has.Length.EqualTo(1));
            Assert.That(restored.members[0].selectedObjectName, Is.EqualTo("Cube"));
            Assert.That(restored.members[0].cameraPivot.y, Is.EqualTo(5));
            Assert.That(restored.members[0].cameraRotation.w, Is.EqualTo(1));
        }

        [Test]
        public void TransformSnapshotRoundTripsRevisionStateAndLock()
        {
            var source = new TransformSnapshotMessage
            {
                type = "transform_snapshot",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = "hello-phase-2",
                serverRevision = 7,
                transforms = new[]
                {
                    new TransformAppliedMessage
                    {
                        type = "transform_applied",
                        protocolVersion = TeamForgeProtocol.Version,
                        requestId = "update-1",
                        operationId = "operation-1",
                        userId = "editor-a",
                        sceneId = "scene-guid",
                        objectId = "GlobalObjectId_V1-2-scene-guid-1-0",
                        baseRevision = 6,
                        serverRevision = 7,
                        localPosition = new TeamForgeVector3Dto { x = 1, y = 2, z = 3 },
                        localRotation = new TeamForgeQuaternionDto { w = 1 },
                        localScale = new TeamForgeVector3Dto { x = 2, y = 2, z = 2 },
                    },
                },
                locks = new[]
                {
                    new TeamForgeLockRecord
                    {
                        sceneId = "scene-guid",
                        objectId = "GlobalObjectId_V1-2-scene-guid-1-0",
                        ownerUserId = "editor-a",
                        ownerConnectionId = "connection-a",
                        ownerDisplayName = "Editor A",
                        ownerColor = "#64B5F6",
                        expiresAtUnixMs = 1786000015000,
                    },
                },
            };

            var restored =
                TeamForgeProtocol.Deserialize<TransformSnapshotMessage>(TeamForgeProtocol.Serialize(source));

            Assert.That(restored.serverRevision, Is.EqualTo(7));
            Assert.That(restored.transforms, Has.Length.EqualTo(1));
            Assert.That(restored.transforms[0].localScale.x, Is.EqualTo(2));
            Assert.That(restored.locks, Has.Length.EqualTo(1));
            Assert.That(restored.locks[0].ownerDisplayName, Is.EqualTo("Editor A"));
        }
        [Test]
        public void ComponentRecoveryPreviewHelloRequiresExplicitDerivedMessageAndLeavesLegacyHelloShapeAlone()
        {
            var legacy = new HelloMessage
            {
                type = "hello",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = "legacy",
                userId = "editor-a",
                supportsPresence = true,
                supportsTransformSync = true,
                supportsHierarchySync = true,
            };
            var legacyJson = TeamForgeProtocol.Serialize(legacy);
            Assert.That(legacyJson, Does.Not.Contain("supportsComponentRecoveryPreview"));

            var offered = new ComponentRecoveryPreviewHelloMessage
            {
                type = "hello",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = "offered",
                userId = "editor-a",
                supportsPresence = true,
                supportsTransformSync = true,
                supportsHierarchySync = true,
            };
            var offeredJson = TeamForgeProtocol.Serialize(offered);
            Assert.That(offeredJson, Does.Contain("\"supportsComponentRecoveryPreview\":true"));
            var restored = TeamForgeProtocol.Deserialize<ComponentRecoveryPreviewHelloMessage>(offeredJson);
            Assert.That(restored.supportsComponentRecoveryPreview, Is.True);
            Assert.That(restored.supportsHierarchySync, Is.True);

            var oldAck = TeamForgeProtocol.Deserialize<HelloAckMessage>(
                "{\"type\":\"hello_ack\",\"protocolVersion\":1,\"requestId\":\"legacy\",\"hierarchySyncEnabled\":true}");
            Assert.That(oldAck.componentRecoveryPreviewEnabled, Is.False,
                "Old servers cannot silently negotiate the new opt-in.");
            var newAck = TeamForgeProtocol.Deserialize<HelloAckMessage>(
                "{\"type\":\"hello_ack\",\"protocolVersion\":1,\"requestId\":\"offered\",\"componentRecoveryPreviewEnabled\":true}");
            Assert.That(newAck.componentRecoveryPreviewEnabled, Is.True);
        }

        [Test]
        [Category("Trial")] public void ExtendedColliderCapabilityIsOptInAndRequiresExplicitHelloAck()
        {
            Assert.That(TeamForgeProtocol.Serialize(new HelloMessage()), Does.Not.Contain("supportsExtendedCollider"));
            Assert.That(TeamForgeProtocol.Serialize(new ComponentRecoveryPreviewHelloMessage()), Does.Not.Contain("supportsExtendedCollider"));
            Assert.That(TeamForgeProtocol.Serialize(new ComponentPropertyHelloMessage()), Does.Contain("\"supportsExtendedCollider\":true"));
            Assert.That(TeamForgeProtocol.Serialize(new PrimitiveTemplateHelloMessage()), Does.Contain("\"supportsExtendedCollider\":true"));
            var older = TeamForgeProtocol.Deserialize<HelloAckMessage>(
                "{\"type\":\"hello_ack\",\"componentPropertySyncEnabled\":true,\"primitiveTemplateSyncEnabled\":true}");
            var negotiated = TeamForgeProtocol.Deserialize<HelloAckMessage>(
                "{\"type\":\"hello_ack\",\"componentPropertySyncEnabled\":true,\"extendedColliderEnabled\":true}");
            Assert.That(older.extendedColliderEnabled, Is.False);
            Assert.That(negotiated.extendedColliderEnabled, Is.True);
        }

        [Test]
        public void ComponentRecoveryPreviewRequestAndMetadataDoNotMaterializeInspectorValues()
        {
            var request = new ComponentRecoveryPreviewRequestMessage
            {
                type = "component_recovery_preview_request",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = "wp6-read",
                sceneId = "0123456789abcdef0123456789abcdef",
                knownRevision = 4,
                knownFingerprint = new string('a', 64),
            };
            var json = TeamForgeProtocol.Serialize(request);
            Assert.That(json, Does.Contain("\"knownFingerprint\""));
            var result = TeamForgeProtocol.Deserialize<ComponentRecoveryPreviewRequestMessage>(json);
            Assert.That(result.sceneId, Is.EqualTo(request.sceneId));
            Assert.That(result.knownRevision, Is.EqualTo(4));

            var rawReply =
                "{\"type\":\"component_recovery_preview\",\"protocolVersion\":1," +
                "\"requestId\":\"wp6-read\",\"sceneId\":\"0123456789abcdef0123456789abcdef\"," +
                "\"status\":\"local_preview_resnapshot\",\"serverRevision\":5," +
                "\"fingerprint\":\"" + new string('b', 64) + "\"," +
                "\"observedProperties\":[{\"value\":true,\"componentId\":\"untrusted\"}]}";
            var metadata = TeamForgeProtocol.Deserialize<ComponentRecoveryPreviewMetadataMessage>(rawReply);
            Assert.That(metadata.serverRevision, Is.EqualTo(5));
            Assert.That(metadata.fingerprint, Has.Length.EqualTo(64));
            Assert.That(metadata.status, Is.EqualTo("local_preview_resnapshot"));
            Assert.That(typeof(ComponentRecoveryPreviewMetadataMessage).GetField("observedProperties"),
                Is.Null, "The read-only client must not hydrate remote Component values.");
        }

        [Test]
        [Category("Trial")] public void ComponentPreviewResetClearsPendingAndExpiredStateWithoutLyingAboutOptIn()
        {
            using (var fixture = new ComponentPreviewStateFixture())
            {
                fixture.Set("_componentPreviewOptInForTestLab", true);
                fixture.Set("_componentPreviewPendingRequestId", "inflight");
                fixture.Set("_componentPreviewExpiredRequestId", "expired");
                fixture.Set("_componentPreviewCachedSceneFileSha256", new string('a', 64));
                fixture.Set("_componentPreviewCachedMetaSha256", new string('b', 64));
                fixture.Set("_componentPreviewPendingSceneFileSha256", new string('c', 64));
                fixture.Set("_componentPreviewPendingMetaSha256", new string('d', 64));
                fixture.Set("<ComponentRecoveryPreviewAvailable>k__BackingField", true);
                fixture.Set("<ComponentRecoveryPreviewStatus>k__BackingField", "OBSERVED — old connection");
                fixture.Invoke("ForgetCoordinator");
                Assert.That(TeamForgeConnectionService.ComponentRecoveryPreviewAvailable, Is.False);
                Assert.That(TeamForgeConnectionService.ComponentRecoveryPreviewStatus, Does.StartWith("ARMED"));
                Assert.That(fixture.Get<string>("_componentPreviewPendingRequestId"), Is.Empty);
                Assert.That(fixture.Get<string>("_componentPreviewExpiredRequestId"), Is.Empty);
                Assert.That(fixture.Get<string>("_componentPreviewCachedSceneFileSha256"), Is.Empty);
                Assert.That(fixture.Get<string>("_componentPreviewCachedMetaSha256"), Is.Empty);
                Assert.That(fixture.Get<string>("_componentPreviewPendingSceneFileSha256"), Is.Empty);
                Assert.That(fixture.Get<string>("_componentPreviewPendingMetaSha256"), Is.Empty);
                Assert.That(fixture.Get<TeamForgeWp6PreviewSourceGate.ProjectPin>(
                    "_componentPreviewPendingProjectPin"), Is.Null);
                Assert.That(fixture.Get<TeamForgeWp6PreviewSourceGate.ProjectPin>(
                    "_componentPreviewCachedProjectPin"), Is.Null);
                fixture.Set("_componentPreviewOptInForTestLab", false);
                fixture.Invoke("ForgetCoordinator");
                Assert.That(TeamForgeConnectionService.ComponentRecoveryPreviewStatus, Does.StartWith("OFF"));
            }
        }

        [Test]
        public void CorrelatedPreviewWithoutCurrentProjectOrSceneProofIsStaleNotConnectionLoss()
        {
            using (var fixture = new ComponentPreviewStateFixture())
            {
                const string sceneId = "0123456789abcdef0123456789abcdef";
                fixture.Set("<State>k__BackingField", TeamForgeConnectionState.Connected);
                fixture.Set("<ComponentRecoveryPreviewAvailable>k__BackingField", true);
                fixture.Set("<LastError>k__BackingField", string.Empty);
                fixture.Set("_componentPreviewPendingRequestId", "source-request");
                fixture.Set("_componentPreviewPendingSceneId", sceneId);
                fixture.Set("_componentPreviewPendingKnownRevision", 0L);
                fixture.Set("_componentPreviewPendingKnownFingerprint", string.Empty);
                fixture.Set("_componentPreviewPendingDeadlineUtc", default(DateTime));
                fixture.Set("_componentPreviewPendingProjectPin", null);
                fixture.Set("_componentPreviewCachedProjectPin", null);
                fixture.Set("_componentPreviewPendingSceneFileSha256", new string('a', 64));
                fixture.Set("_componentPreviewPendingMetaSha256", new string('b', 64));
                fixture.Set("_componentPreviewCachedSceneId", sceneId);
                fixture.Set("_componentPreviewCachedRevision", 8L);
                fixture.Set("_componentPreviewCachedFingerprint", new string('c', 64));
                fixture.Set("_componentPreviewCachedSceneFileSha256", new string('a', 64));
                fixture.Set("_componentPreviewCachedMetaSha256", new string('b', 64));
                fixture.Set("<ComponentRecoveryPreviewStatus>k__BackingField", "REQUESTED");
                // The synthetic state is not a real registered Server Project
                // Session and has no captured source/project pin.
                var reply = new ComponentRecoveryPreviewMetadataMessage
                {
                    type = "component_recovery_preview",
                    protocolVersion = TeamForgeProtocol.Version,
                    requestId = "source-request",
                    sceneId = sceneId,
                    status = "local_preview_resnapshot",
                    serverRevision = 9,
                    fingerprint = new string('d', 64),
                };

                fixture.Invoke("HandleComponentRecoveryPreview", 0, null,
                    TeamForgeProtocol.Serialize(reply));
                Assert.That(TeamForgeConnectionService.State,
                    Is.EqualTo(TeamForgeConnectionState.Connected));
                Assert.That(TeamForgeConnectionService.LastError, Is.Empty);
                Assert.That(TeamForgeConnectionService.ComponentRecoveryPreviewStatus,
                    Does.StartWith("STALE"));
                Assert.That(fixture.Get<string>("_componentPreviewPendingRequestId"), Is.Empty);
                Assert.That(fixture.Get<string>("_componentPreviewCachedFingerprint"), Is.Empty);
                Assert.That(fixture.Get<long>("_componentPreviewCachedRevision"), Is.EqualTo(0));
                Assert.That(fixture.Get<string>("_componentPreviewPendingSceneFileSha256"), Is.Empty);
                Assert.That(fixture.Get<string>("_componentPreviewPendingMetaSha256"), Is.Empty);
                Assert.That(fixture.Get<string>("_componentPreviewCachedSceneFileSha256"), Is.Empty);
                Assert.That(fixture.Get<string>("_componentPreviewCachedMetaSha256"), Is.Empty);
                Assert.That(fixture.Get<TeamForgeWp6PreviewSourceGate.ProjectPin>(
                    "_componentPreviewPendingProjectPin"), Is.Null);
                Assert.That(fixture.Get<TeamForgeWp6PreviewSourceGate.ProjectPin>(
                    "_componentPreviewCachedProjectPin"), Is.Null);
            }
        }

        [Test]
        public void ComponentPreviewExpectedSourceOrSeedRefusalDoesNotSetGeneralConnectionError()
        {
            using (var fixture = new ComponentPreviewStateFixture())
            {
                fixture.Set("<State>k__BackingField", TeamForgeConnectionState.Connected);
                var previousLogLevel = typeof(TeamForgeDiagnostics)
                    .GetField("_minimumLevel", BindingFlags.NonPublic | BindingFlags.Static);
                Assert.That(previousLogLevel, Is.Not.Null);
                var original = previousLogLevel.GetValue(null);
                try
                {
                    // A current Project/Publisher trust failure or unseeded
                    // Scene is a local WP6 preview refusal, not a general
                    // Presence/Transform realtime connection failure.
                    TeamForgeDiagnostics.Configure(TeamForgeLogLevel.Off);
                    foreach (var refusalCode in new[]
                    {
                        "component_recovery_scene_unseeded",
                        "component_transaction_unseeded",
                        "component_recovery_project_membership_required",
                        "component_recovery_signed_baseline_required",
                    })
                    {
                        fixture.Set("<LastError>k__BackingField", "previous unrelated message");
                        fixture.Set("_componentPreviewExpiredRequestId", string.Empty);
                        fixture.Set("_componentPreviewPendingRequestId", "preview-req");
                        fixture.Set("<ComponentRecoveryPreviewStatus>k__BackingField", "REQUESTED");
                        fixture.Invoke("HandleProtocolError", 0, null, TeamForgeProtocol.Serialize(
                            new ProtocolErrorMessage
                            {
                                type = "error", protocolVersion = TeamForgeProtocol.Version,
                                requestId = "preview-req", code = refusalCode,
                                message = "No trusted seed",
                            }));
                        Assert.That(TeamForgeConnectionService.LastError, Is.EqualTo("previous unrelated message"),
                            "Expected preview refusal must not poison the general connection error.");
                        Assert.That(TeamForgeConnectionService.ComponentRecoveryPreviewStatus,
                            Does.StartWith("REFUSED").And.Contain(refusalCode));
                        Assert.That(fixture.Get<string>("_componentPreviewPendingRequestId"), Is.Empty);

                        // After timeout, the reply may arrive while another
                        // request owns the status and pending correlation ID.
                        fixture.Set("_componentPreviewExpiredRequestId", "preview-req");
                        fixture.Set("_componentPreviewPendingRequestId", "preview-req-2");
                        fixture.Set("<ComponentRecoveryPreviewStatus>k__BackingField", "REQUESTED — newer preview");
                        fixture.Invoke("HandleProtocolError", 0, null, TeamForgeProtocol.Serialize(
                            new ProtocolErrorMessage
                            {
                                type = "error", protocolVersion = TeamForgeProtocol.Version,
                                requestId = "preview-req", code = refusalCode,
                                message = "Late expected refusal",
                            }));
                        Assert.That(TeamForgeConnectionService.LastError, Is.EqualTo("previous unrelated message"),
                            "Late expected preview refusal must not create a general connection error.");
                        Assert.That(fixture.Get<string>("_componentPreviewPendingRequestId"),
                            Is.EqualTo("preview-req-2"), "Late refusal must not consume the new request.");
                        Assert.That(TeamForgeConnectionService.ComponentRecoveryPreviewStatus,
                            Does.StartWith("REQUESTED"), "Late refusal must not rewrite new request status.");
                    }

                    // Unknown correlated failures must still be surfaced.
                    fixture.Invoke("HandleProtocolError", 0, null, TeamForgeProtocol.Serialize(
                        new ProtocolErrorMessage
                        {
                            type = "error", protocolVersion = TeamForgeProtocol.Version,
                            requestId = "preview-req-2", code = "component_recovery_request_invalid",
                            message = "Invalid recovery request",
                        }));
                    Assert.That(TeamForgeConnectionService.LastError,
                        Does.Contain("component_recovery_request_invalid"),
                        "Unexpected correlated errors must still surface as general failures.");
                }
                finally
                {
                    previousLogLevel.SetValue(null, original);
                }
            }
        }

        [Test]
        public void LateValidExpiredPreviewDoesNotDisconnectOrConsumeNewPendingRequest()
        {
            using (var fixture = new ComponentPreviewStateFixture())
            {
                const string sceneId = "0123456789abcdef0123456789abcdef";
                var digest = new string('a', 64);
                fixture.Set("<State>k__BackingField", TeamForgeConnectionState.Connected);
                fixture.Set("<ComponentRecoveryPreviewAvailable>k__BackingField", true);
                fixture.Set("<LastError>k__BackingField", string.Empty);
                fixture.Set("_componentPreviewPendingRequestId", "new-request");
                fixture.Set("_componentPreviewPendingSceneId", sceneId);
                fixture.Set("_componentPreviewExpiredRequestId", "old-request");
                fixture.Set("_componentPreviewExpiredSceneId", sceneId);
                fixture.Set("_componentPreviewExpiredKnownRevision", 7L);
                fixture.Set("_componentPreviewExpiredKnownFingerprint", digest);
                fixture.Set("<ComponentRecoveryPreviewStatus>k__BackingField", "REQUESTED — new request");
                var validOld = new ComponentRecoveryPreviewMetadataMessage
                {
                    type = "component_recovery_preview", protocolVersion = TeamForgeProtocol.Version,
                    requestId = "old-request", sceneId = sceneId, status = "local_preview_unchanged",
                    serverRevision = 7, fingerprint = digest,
                };
                fixture.Invoke("HandleComponentRecoveryPreview", 0, null, TeamForgeProtocol.Serialize(validOld));
                Assert.That(TeamForgeConnectionService.State, Is.EqualTo(TeamForgeConnectionState.Connected));
                Assert.That(fixture.Get<string>("_componentPreviewPendingRequestId"), Is.EqualTo("new-request"));
                Assert.That(TeamForgeConnectionService.LastError, Is.Empty);
                Assert.That(TeamForgeConnectionService.ComponentRecoveryPreviewStatus, Does.StartWith("REQUESTED"));

                var wrongScene = new ComponentRecoveryPreviewMetadataMessage
                {
                    type = validOld.type, protocolVersion = validOld.protocolVersion,
                    requestId = validOld.requestId, sceneId = "different-scene",
                    status = validOld.status, serverRevision = validOld.serverRevision,
                    fingerprint = validOld.fingerprint,
                };
                Assert.That((bool)fixture.Invoke("IsMostRecentlyExpiredPreviewReply", wrongScene), Is.False,
                    "Matching the old request ID does not permit a mismatched Scene.");
                validOld.fingerprint = new string('b', 64);
                Assert.That((bool)fixture.Invoke("IsMostRecentlyExpiredPreviewReply", validOld), Is.False,
                    "Unchanged replies must match the expired request's digest.");
            }
        }

        private sealed class ComponentPreviewStateFixture : IDisposable
        {
            private const BindingFlags Members = BindingFlags.Static | BindingFlags.NonPublic;
            private readonly Dictionary<FieldInfo, object> _saved = new Dictionary<FieldInfo, object>();

            private FieldInfo RequireField(string name)
            {
                var field = typeof(TeamForgeConnectionService).GetField(name, Members);
                Assert.That(field, Is.Not.Null, "Missing TeamForge connection field: " + name);
                return field;
            }

            internal T Get<T>(string name) => (T)RequireField(name).GetValue(null);

            internal void Set(string name, object value)
            {
                var field = RequireField(name);
                if (!_saved.ContainsKey(field)) _saved[field] = field.GetValue(null);
                field.SetValue(null, value);
            }

            internal object Invoke(string name, params object[] args)
            {
                var method = typeof(TeamForgeConnectionService).GetMethod(name, Members);
                Assert.That(method, Is.Not.Null, "Missing TeamForge connection method: " + name);
                return method.Invoke(null, args);
            }

            public void Dispose()
            {
                foreach (var entry in _saved) entry.Key.SetValue(null, entry.Value);
            }
        }

    }
}
