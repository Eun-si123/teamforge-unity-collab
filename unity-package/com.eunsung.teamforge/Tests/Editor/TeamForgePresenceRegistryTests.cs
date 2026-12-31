using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgePresenceRegistryTests
    {
        [Test]
        public void TheHierarchyWindowShowsWhoHasWhatAndWhereItIs()
        {
            var house = new GameObject("House");
            var room = new GameObject("Room");
            var chair = new GameObject("Chair");
            var table = new GameObject("Table");
            try
            {
                room.transform.SetParent(house.transform);
                chair.transform.SetParent(room.transform);
                table.transform.SetParent(room.transform);
                TeamForgeLockRecord Held(string connection, string name, string color, GameObject target) => new TeamForgeLockRecord
                { ownerConnectionId = connection, ownerDisplayName = name, ownerColor = color, sceneId = "scene", objectId = target == null ? "closed" : target.name };
                GameObject Here(string sceneId, string objectId) =>
                    System.Array.Find(new[] { house, room, chair, table }, target => target.name == objectId);

                var marks = TeamForgeHierarchyMarks.Find(new List<TeamForgeLockRecord>
                {
                    Held("b", "Mina", "#00FF00", table), Held("a", "Jun", "#FF0000", chair), Held("b", "Mina", "#00FF00", room),
                    Held("me", "Me", "#0000FF", house), Held("a", "Jun", "#FF0000", null),
                }, "me", Here);

                Assert.That(marks.Count, Is.EqualTo(4));
                Assert.That((marks[chair].Names, marks[chair].Color, marks[chair].IsEdited), Is.EqualTo(("Jun", Color.red, true)));
                Assert.That((marks[room].Names, marks[room].Color, marks[room].IsEdited), Is.EqualTo(("Mina", Color.green, true)));
                Assert.That((marks[house].Names, marks[house].Color, marks[house].IsEdited), Is.EqualTo(("Jun, Mina", Color.red, false)));
                Assert.That(marks[table].IsEdited, Is.True);
            }
            finally { Object.DestroyImmediate(house); }
        }

        [Test]
        [Category("Trial")] public void AdvancedKeepsNavigationControlsDuringCameraUpdatesButNotAcrossReconnections()
        {
            var registry = TeamForgePresenceService.Registry;
            var peer = ValidPresence(System.Guid.NewGuid().ToString("N"), "Streaming editor");
            var window = ScriptableObject.CreateInstance<TeamForgeWindow>();
            try
            {
                Assert.That(registry.Upsert(peer, out var error), Is.True, error);
                window.CreateGUI();
                Button Find(string caption) =>
                    window.rootVisualElement.Query<Button>().Where(b => b.text == caption).First();
                var camera = Find("Go to Camera");
                var frame = Find("Frame Selection");
                Assert.That(camera.enabledSelf, Is.True);
                Assert.That(frame.enabledSelf, Is.False);

                var next = ValidPresence(peer.userId, peer.displayName);
                next.cameraPivot.x = 42;
                next.selectedObjectId = "another-selection";
                next.selectedObjectName = "Cube";
                next.lastHeartbeatUnixMs = 0; // Host time is not a local receipt clock.
                Assert.That(registry.Upsert(next, out error), Is.True, error);
                Assert.That(registry.TryGetObservedAt(next, out var receivedAt), Is.True);
                window.RefreshPresenceList(receivedAt);
                Assert.That(Find("Go to Camera"), Is.SameAs(camera));
                Assert.That(Find("Frame Selection"), Is.SameAs(frame));
                Assert.That(frame.enabledSelf, Is.True);
                var details = window.rootVisualElement.Query<Label>()
                    .Where(label => label.text != null && label.text.Contains("Selection: Cube")).First();
                Assert.That(details.text, Does.Contain("Last received: 0s ago"));
                // Probe each side of the display boundary, not its exact edge:
                // adding an integer to a real Editor tick can round down slightly.
                window.RefreshPresenceList(receivedAt + 11.75);
                Assert.That(details.text, Does.Contain("Last received: 11s ago"));
                window.RefreshPresenceList(receivedAt + 12.25);
                Assert.That(details.text, Does.Contain("Last received: 12s ago"));

                var replacement = ValidPresence(peer.userId, peer.displayName);
                replacement.connectionId = "new-connection";
                replacement.hasSceneView = false;
                Assert.That(registry.Upsert(replacement, out error), Is.True, error);
                window.RefreshPresenceList(receivedAt + 13);
                Assert.That(Find("Go to Camera"), Is.Not.SameAs(camera));
                Assert.That(Find("Go to Camera").enabledSelf, Is.False);
                Assert.That(Find("Frame Selection").enabledSelf, Is.False);

                window.CreateGUI();
                Assert.That(Find("Go to Camera"), Is.Not.Null, "Recreating the window must restore the roster.");
            }
            finally
            {
                registry.Remove(peer.userId);
                Object.DestroyImmediate(window);
            }
        }

        [Test]
        [Category("Trial")] public void AdvancedPreservesFollowOnMissingSelectionAndIgnoresAnObsoleteStop()
        {
            var registry = TeamForgePresenceService.Registry;
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                TeamForgeCameraFollowService.IsFollowing || registry.Count != 0)
                Assert.Ignore("Preserve the active Editor session.");

            // Exercise the actual callbacks without opening a Scene View or moving a camera.
            const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic;
            var service = typeof(TeamForgeCameraFollowService);
            var user = service.GetField("_userId", hidden | System.Reflection.BindingFlags.Static);
            var message = service.GetField("_message", hidden | System.Reflection.BindingFlags.Static);
            var previousMessage = message.GetValue(null);
            var invoke = typeof(Clickable).GetMethod("Invoke", hidden | System.Reflection.BindingFlags.Instance);
            void Click(Button button) => invoke.Invoke(button.clickable, new object[] { null });
            var peer = ValidPresence(System.Guid.NewGuid().ToString("N"), "Teammate");
            peer.sceneId = System.Guid.NewGuid().ToString("N");
            peer.selectedObjectId = $"GlobalObjectId_V1-2-{peer.sceneId}-123-0";
            var window = ScriptableObject.CreateInstance<TeamForgeWindow>();
            try
            {
                Assert.That(registry.Upsert(peer, out var error), Is.True, error);
                user.SetValue(null, peer.userId);
                window.CreateGUI();
                Button Find(string text) => window.rootVisualElement.Query<Button>().Where(b => b.text == text).First();
                var stop = Find("Stop Following");
                Click(Find("Frame Selection"));
                Assert.That(TeamForgeCameraFollowService.IsFollowingUser(peer.userId), Is.True,
                    "A selection from an unloaded Scene is not a successful navigation.");

                TeamForgeCameraFollowService.Stop();
                user.SetValue(null, peer.userId); // New follow, same teammate and same connection.
                Click(stop);
                Assert.That(TeamForgeCameraFollowService.IsFollowingUser(peer.userId), Is.True);
                window.RefreshPresenceList(UnityEditor.EditorApplication.timeSinceStartup);
                Click(Find("Stop Following"));
                Assert.That(TeamForgeCameraFollowService.IsFollowing, Is.False);
            }
            finally
            {
                user.SetValue(null, string.Empty);
                message.SetValue(null, previousMessage);
                registry.Remove(peer.userId);
                Object.DestroyImmediate(window);
            }
        }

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

        [TestCase(0)]
        [TestCase(-500000)]
        [TestCase(1)]
        public void LiveCameraFollowUsesTargetArrivalsNotServerClockOrder(int clockStep)
        {
            var registry = new TeamForgePresenceRegistry();
            var initial = ValidPresence("editor-a", "Editor A");
            Assert.That(registry.ReplaceAll(new[] { initial }, out var error), Is.True, error);
            var cursor = new TeamForgeCameraFollowService.FollowCursor(initial, 10);
            var now = 100d;
            registry.Changed += () =>
            {
                Assert.That(registry.TryGet(initial.userId, out var current), Is.True);
                cursor.TryObserve(current, now);
            };

            var moved = ValidPresence(initial.userId, initial.displayName);
            moved.lastHeartbeatUnixMs += clockStep;
            moved.cameraPivot.x = 5;
            Assert.That(registry.Upsert(moved, out error), Is.True, error);
            Assert.That(cursor.TryAdvance(now), Is.True);
            Assert.That(cursor.LastObservedAt, Is.EqualTo(now));

            // Changing the view once more inside the throttle window must
            // remain pending even if both poses have the same timestamp.
            now = 100.1;
            var final = ValidPresence(initial.userId, initial.displayName);
            final.lastHeartbeatUnixMs = moved.lastHeartbeatUnixMs;
            final.cameraPivot.x = 7;
            Assert.That(registry.Upsert(final, out error), Is.True, error);
            Assert.That(cursor.TryAdvance(now), Is.False);
            Assert.That(cursor.TryAdvance(100.3), Is.True);
            Assert.That(registry.TryGet(initial.userId, out var currentTarget), Is.True);
            Assert.That(currentTarget.cameraPivot.x, Is.EqualTo(7));

            now = 251;
            Assert.That(registry.Upsert(ValidPresence("editor-b", "Editor B"), out error), Is.True, error);
            Assert.That(cursor.TryAdvance(now), Is.False);
            Assert.That(TeamForgeCameraFollowPolicy.IsFresh(now, cursor.LastObservedAt), Is.False,
                "Other teammates must not keep a silent camera alive.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LiveCameraFollowCannotReviveASilentTargetByStartingAgain(bool fromSnapshot)
        {
            var now = 10d;
            var registry = new TeamForgePresenceRegistry(() => now);
            var peer = ValidPresence("editor-a", "Editor A");
            string error;
            var accepted = fromSnapshot
                ? registry.ReplaceAll(new[] { peer }, out error)
                : registry.Upsert(peer, out error);
            Assert.That(accepted, Is.True, error);

            now = 160;
            Assert.That(TeamForgeCameraFollowService.FollowCursor.TryStart(
                registry, peer, now, out var cursor), Is.True);
            Assert.That(cursor.LastObservedAt, Is.EqualTo(10d));
            now += 0.001;
            Assert.That(TeamForgeCameraFollowPolicy.IsFresh(now, cursor.LastObservedAt), Is.False);

            var other = ValidPresence("editor-b", "Editor B");
            Assert.That(registry.Upsert(other, out error), Is.True, error);
            Assert.That(registry.ReplaceAll(new[] { peer, other }, out error), Is.True, error);
            var invalid = ValidPresence(peer.userId, peer.displayName);
            invalid.cameraSize = float.NaN;
            Assert.That(registry.Upsert(invalid, out _), Is.False);
            var fresh = ValidPresence(peer.userId, peer.displayName);
            Assert.That(registry.ReplaceAll(new[] { fresh, invalid }, out _), Is.False);
            Assert.That(registry.TryGetObservedAt(peer, out var unchanged), Is.True);
            Assert.That(unchanged, Is.EqualTo(10d));
            Assert.That(TeamForgeCameraFollowService.FollowCursor.TryStart(
                registry, peer, now, out _), Is.False);

            // A newly received identical pose is fresh even if the server clock stayed still.
            Assert.That(registry.Upsert(fresh, out error), Is.True, error);
            Assert.That(TeamForgeCameraFollowService.FollowCursor.TryStart(
                registry, fresh, now, out cursor), Is.True);
            Assert.That(cursor.LastObservedAt, Is.EqualTo(now));
            Assert.That(TeamForgeCameraFollowService.FollowCursor.TryStart(
                registry, peer, now, out _), Is.False);
            Assert.That(registry.Remove(fresh.userId), Is.True);
            Assert.That(registry.TryGetObservedAt(fresh, out _), Is.False);
            registry.Clear();
            Assert.That(registry.TryGetObservedAt(other, out _), Is.False);
        }

        [TestCase(150d, true)]
        [TestCase(150.001d, false)]
        public void LateCameraArrivalCannotRestartExpiredFollowBeforeEditorUpdate(double pause, bool continued)
        {
            var now = 10d;
            var registry = new TeamForgePresenceRegistry(() => now);
            var first = ValidPresence("editor-a", "Editor A");
            Assert.That(registry.Upsert(first, out var error), Is.True, error);
            Assert.That(TeamForgeCameraFollowService.FollowCursor.TryStart(
                registry, first, now, out var cursor), Is.True);

            // The connection drains the next pose before the follower's next Editor update.
            var next = ValidPresence(first.userId, first.displayName);
            next.cameraPivot.x = 7;
            now += pause;
            Assert.That(registry.Upsert(next, out error), Is.True, error);
            Assert.That(registry.TryGetObservedAt(next, out var received), Is.True);
            Assert.That(cursor.TryObserve(next, received), Is.EqualTo(continued));
            Assert.That(cursor.TryAdvance(now), Is.EqualTo(continued));
            Assert.That(cursor.LastObservedAt, Is.EqualTo(continued ? now : 10d));
            Assert.That(TeamForgeCameraFollowService.FollowCursor.TryStart(
                registry, next, now, out _), Is.True, "An explicit Follow may use the fresh pose.");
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
