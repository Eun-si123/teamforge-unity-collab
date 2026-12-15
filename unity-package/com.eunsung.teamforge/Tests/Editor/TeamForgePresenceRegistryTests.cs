using System.Collections.Generic;
using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgePresenceRegistryTests
    {
        [Test]
        public void SnapshotUpdateAndLeaveMaintainExpectedMemberSet()
        {
            var registry = new TeamForgePresenceRegistry();
            var changes = 0;
            registry.Changed += () => changes += 1;

            Assert.That(
                registry.ReplaceAll(new[] { ValidPresence("editor-a", "Editor A") }, out var snapshotError),
                Is.True,
                snapshotError);
            Assert.That(
                registry.Upsert(ValidPresence("editor-b", "Editor B"), out var updateError),
                Is.True,
                updateError);
            Assert.That(registry.Count, Is.EqualTo(2));
            Assert.That(registry.Snapshot()[0].displayName, Is.EqualTo("Editor A"));

            Assert.That(registry.Remove("editor-a"), Is.True);
            Assert.That(registry.TryGet("editor-b", out var remaining), Is.True);
            Assert.That(remaining.displayName, Is.EqualTo("Editor B"));
            Assert.That(changes, Is.EqualTo(3));
            Assert.That(registry.Version, Is.EqualTo(3));
        }

        [TestCase(0)]
        [TestCase(1)]
        public void LiveCameraFollowRejectsPlayWithTheSameConnectionAndSceneButKeepsPresence(
            int heartbeatIncrement)
        {
            var registry = new TeamForgePresenceRegistry();
            var peer = ValidPresence("editor-a", "Editor A");
            var observations = new List<(PresenceRecord Member, bool CanFollow, string Reason)>();
            // Observe the same notification used by live follow, without opening a
            // SceneView or mutating the shared Editor connection state.
            registry.Changed += () =>
            {
                Assert.That(registry.TryGet(peer.userId, out var current), Is.True);
                var canFollow = TeamForgeCameraFollowPolicy.TryValidateTarget(
                    current, peer.userId, peer.connectionId, peer.sceneId, out var reason);
                observations.Add((current, canFollow, reason));
            };

            Assert.That(registry.Upsert(peer, out var error), Is.True, error);
            var playing = ValidPresence(peer.userId, peer.displayName);
            playing.activity = "Play Mode";
            playing.lastHeartbeatUnixMs = peer.lastHeartbeatUnixMs + heartbeatIncrement;
            Assert.That(registry.Upsert(playing, out error), Is.True, error);
            var returned = ValidPresence(peer.userId, peer.displayName);
            returned.activity = "Selecting";
            returned.lastHeartbeatUnixMs = playing.lastHeartbeatUnixMs + 1;
            Assert.That(registry.Upsert(returned, out error), Is.True, error);

            Assert.That(registry.Count, Is.EqualTo(1));
            Assert.That(observations.Count, Is.EqualTo(3));
            Assert.That(observations[0].Member, Is.SameAs(peer));
            Assert.That(observations[0].CanFollow, Is.True);
            Assert.That(observations[1].Member, Is.SameAs(playing));
            Assert.That(observations[1].Member.hasSceneView, Is.True);
            Assert.That(observations[1].CanFollow, Is.False);
            Assert.That(observations[1].Reason, Does.Contain("Play Mode"));
            Assert.That(observations[2].Member, Is.SameAs(returned));
            Assert.That(observations[2].CanFollow, Is.True);
        }

        [TestCase("")]
        [TestCase("Play Mode notes")]
        [TestCase("Playing")]
        public void LiveCameraFollowKeepsOptionalAndCustomActivityLabels(string activity)
        {
            var peer = ValidPresence("editor-a", "Editor A");
            peer.activity = activity;
            Assert.That(TeamForgeCameraFollowPolicy.TryValidateTarget(
                peer, peer.userId, peer.connectionId, peer.sceneId, out var error), Is.True, error);
        }

        [Test]
        public void InvalidSnapshotDoesNotReplaceLastKnownGoodState()
        {
            var registry = new TeamForgePresenceRegistry();
            Assert.That(
                registry.ReplaceAll(new[] { ValidPresence("editor-a", "Editor A") }, out var initialError),
                Is.True,
                initialError);

            var invalid = ValidPresence("editor-b", "Editor B");
            invalid.cameraPosition.x = float.NaN;
            var accepted = registry.ReplaceAll(new[] { invalid }, out var error);

            Assert.That(accepted, Is.False);
            Assert.That(error, Does.Contain("camera"));
            Assert.That(registry.TryGet("editor-a", out _), Is.True);
            Assert.That(registry.Count, Is.EqualTo(1));
        }

        private static PresenceRecord ValidPresence(string userId, string name)
        {
            return new PresenceRecord
            {
                userId = userId,
                connectionId = $"connection-{userId}",
                displayName = name,
                color = "#64B5F6",
                sceneId = "scene-guid",
                sceneName = "SampleScene",
                selectedObjectId = string.Empty,
                selectedObjectName = string.Empty,
                hasSceneView = true,
                cameraPosition = new TeamForgeVector3Dto(),
                cameraRotation = new TeamForgeQuaternionDto { w = 1 },
                cameraPivot = new TeamForgeVector3Dto(),
                cameraSize = 10,
                cameraOrthographic = false,
                activity = "Viewing",
                lastHeartbeatUnixMs = 1786000000000,
            };
        }
    }
}
