using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    // #1143: a Hierarchy larger than one message travels as message_part frames.
    public sealed class TeamForgeMessagePartsTests
    {
        private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;
        private const int Frame = 64 * 1024;
        private const string Transfer = "0123456789abcdef0123456789abcdef";

        [Test]
        public void SplitPartsJoinToTheExactTextAndEveryFrameFitsTheBudget()
        {
            var payload = Payload(300 * 1024);
            var frames = TeamForgeMessageParts.Split(payload, Frame, Transfer);
            Assert.That(frames, Is.Not.Null);
            Assert.That(frames.Count, Is.GreaterThan(4));
            var assembler = new TeamForgeMessagePartAssembler(4 * 1024 * 1024);
            string joined = null;
            for (var index = 0; index < frames.Count; index++)
            {
                Assert.That(Encoding.UTF8.GetByteCount(frames[index]), Is.LessThanOrEqualTo(Frame));
                var part = JsonUtility.FromJson<MessagePartMessage>(frames[index]);
                Assert.That(part.type, Is.EqualTo("message_part"));
                Assert.That(part.protocolVersion, Is.EqualTo(TeamForgeProtocol.Version));
                Assert.That(part.partIndex, Is.EqualTo(index));
                Assert.That(part.partCount, Is.EqualTo(frames.Count));
                Assert.That(assembler.TryAccept(part, out var complete, out var error), Is.True, error);
                Assert.That(complete == null, Is.EqualTo(index < frames.Count - 1));
                joined = complete ?? joined;
            }
            Assert.That(joined, Is.EqualTo(payload));
            Assert.That(assembler.Pending, Is.False);
        }

        [Test]
        public void LoneSurrogateTravelsAsTheReplacementCharacterLikeOneWholeMessage()
        {
            var payload = "{\"name\":\"" + new string('a', 70 * 1024) + "\uD800x\uDC00\"}";
            var frames = TeamForgeMessageParts.Split(payload, Frame, Transfer);
            Assert.That(frames, Is.Not.Null);
            var assembler = new TeamForgeMessagePartAssembler(1024 * 1024);
            string joined = null;
            foreach (var frame in frames)
            {
                Assert.That(assembler.TryAccept(JsonUtility.FromJson<MessagePartMessage>(frame), out var complete, out var error),
                    Is.True, error);
                joined = complete ?? joined;
            }
            var whole = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(payload));
            Assert.That(joined, Is.EqualTo(whole));
        }

        [Test]
        public void SplitRefusesWhatFitsOneFrameAndBudgetsBelowTheMinimum()
        {
            Assert.That(TeamForgeMessageParts.Split("{\"type\":\"hierarchy_seed\"}", Frame, Transfer), Is.Null);
            Assert.That(TeamForgeMessageParts.Split(Payload(200 * 1024), Frame - 1, Transfer), Is.Null);
            Assert.That(TeamForgeMessageParts.Split(Payload(200 * 1024), Frame, "not-a-transfer"), Is.Null);
            Assert.That(TeamForgeMessageParts.Split(string.Empty, Frame, Transfer), Is.Null);
        }

        [Test]
        public void AssemblerRefusesPartsOutOfOrderFromAnotherTransferOrOverBudget()
        {
            var frames = TeamForgeMessageParts.Split(Payload(200 * 1024), Frame, Transfer);
            Assert.That(frames, Is.Not.Null);
            var parts = frames.ConvertAll(frame => JsonUtility.FromJson<MessagePartMessage>(frame));

            var assembler = new TeamForgeMessagePartAssembler(1024 * 1024);
            Assert.That(assembler.TryAccept(parts[1], out _, out var error), Is.False, "A transfer starts at part 0.");
            Assert.That(error, Does.Contain("out of order"));

            Assert.That(assembler.TryAccept(parts[0], out _, out error), Is.True, error);
            Assert.That(assembler.TryAccept(parts[2], out _, out error), Is.False, "Skipping a part is refused.");

            Assert.That(assembler.TryAccept(parts[0], out _, out error), Is.True, error);
            var other = JsonUtility.FromJson<MessagePartMessage>(frames[1]);
            other.transferId = "fedcba9876543210fedcba9876543210";
            Assert.That(assembler.TryAccept(other, out _, out error), Is.False, "Another transfer cannot continue this one.");

            Assert.That(assembler.TryAccept(parts[0], out _, out error), Is.True, error);
            var recount = JsonUtility.FromJson<MessagePartMessage>(frames[1]);
            recount.partCount += 1;
            Assert.That(assembler.TryAccept(recount, out _, out error), Is.False, "The part count cannot change.");

            var small = new TeamForgeMessagePartAssembler(Frame);
            Assert.That(small.TryAccept(parts[0], out _, out error), Is.True, error);
            Assert.That(small.TryAccept(parts[1], out _, out error), Is.False, "The joined text is bounded.");
            Assert.That(error, Does.Contain("limit"));
            Assert.That(small.Pending, Is.False);

            var malformed = JsonUtility.FromJson<MessagePartMessage>(frames[0]);
            malformed.text = string.Empty;
            Assert.That(assembler.TryAccept(malformed, out _, out _), Is.False);
            Assert.That(assembler.TryAccept(null, out _, out _), Is.False);
        }

        [Test]
        public void PartZeroAbandonsAnUnfinishedMessage()
        {
            var first = TeamForgeMessageParts.Split(Payload(200 * 1024), Frame, Transfer);
            var payload = Payload(150 * 1024);
            var second = TeamForgeMessageParts.Split(payload, Frame, "fedcba9876543210fedcba9876543210");
            var assembler = new TeamForgeMessagePartAssembler(1024 * 1024);
            Assert.That(assembler.TryAccept(JsonUtility.FromJson<MessagePartMessage>(first[0]), out _, out var error), Is.True, error);
            string joined = null;
            foreach (var frame in second)
            {
                Assert.That(assembler.TryAccept(JsonUtility.FromJson<MessagePartMessage>(frame), out var complete, out error),
                    Is.True, error);
                joined = complete ?? joined;
            }
            Assert.That(joined, Is.EqualTo(payload));
        }

        [Test]
        public void LargeSeedGoesInPartsOnlyToAServerThatTakesThem()
        {
            using (var connection = new ConnectionScope())
            {
                var seed = SeedJson(300 * 1024);
                connection.Negotiate(parts: true);
                Assert.That(TeamForgeConnectionService.SendHierarchyJson(seed, "Hierarchy baseline seed"), Is.True);
                Assert.That(connection.Transport.Messages.Count, Is.GreaterThan(1));
                var assembler = new TeamForgeMessagePartAssembler(4 * 1024 * 1024);
                string joined = null;
                foreach (var frame in connection.Transport.Messages)
                {
                    Assert.That(Encoding.UTF8.GetByteCount(frame), Is.LessThanOrEqualTo(Frame));
                    Assert.That(assembler.TryAccept(JsonUtility.FromJson<MessagePartMessage>(frame), out var complete, out var error),
                        Is.True, error);
                    joined = complete ?? joined;
                }
                Assert.That(joined, Is.EqualTo(seed));

                connection.Transport.Messages.Clear();
                connection.Negotiate(parts: false);
                Assert.That(TeamForgeConnectionService.SendHierarchyJson(SeedJson(1100 * 1024), "Hierarchy baseline seed"),
                    Is.False, "Without parts a seed keeps the one-message limit.");
                Assert.That(connection.Transport.Messages, Is.Empty);

                connection.Negotiate(parts: true);
                var operation = "{\"type\":\"hierarchy_operation\",\"protocolVersion\":1,\"requestId\":\"op\",\"name\":\"" +
                    new string('o', 1100 * 1024) + "\"}";
                Assert.That(TeamForgeConnectionService.SendHierarchyJson(operation, "Hierarchy operation"), Is.False,
                    "Only a seed may be sent in parts.");
                Assert.That(connection.Transport.Messages, Is.Empty);

                Assert.That(TeamForgeConnectionService.SendHierarchyJson(SeedJson(1024), "Hierarchy baseline seed"), Is.True);
                Assert.That(connection.Transport.Messages.Count, Is.EqualTo(1), "A seed that fits goes whole.");
                Assert.That(connection.Transport.Messages[0], Does.StartWith("{\"type\":\"hierarchy_seed\""));
            }
        }

        [Test]
        public void SnapshotInPartsIsHandledOnceWhole()
        {
            using (var connection = new ConnectionScope())
            {
                connection.Negotiate(parts: true);
                var snapshot = "{\"type\":\"hierarchy_snapshot\",\"protocolVersion\":1,\"requestId\":\"\",\"name\":\"" +
                    new string('s', 200 * 1024) + "\"}";
                var frames = TeamForgeMessageParts.Split(snapshot, Frame, Transfer);
                var received = new List<string>();
                connection.OnHierarchy((type, text) => received.Add(type + "\n" + text));
                for (var index = 0; index < frames.Count; index++)
                {
                    connection.Receive(frames[index]);
                    Assert.That(received.Count, Is.EqualTo(index == frames.Count - 1 ? 1 : 0));
                }
                Assert.That(received[0], Is.EqualTo("hierarchy_snapshot\n" + snapshot));
                Assert.That(TeamForgeConnectionService.State, Is.EqualTo(TeamForgeConnectionState.Connected));
            }
        }

        [Test]
        public void TransformSnapshotInPartsIsHandledOnceWholeAndOtherMessagesAreRefused()
        {
            using (var connection = new ConnectionScope())
            {
                connection.Negotiate(parts: true);
                var snapshot = "{\"type\":\"transform_snapshot\",\"protocolVersion\":1,\"requestId\":\"\",\"name\":\"" +
                    new string('t', 200 * 1024) + "\"}";
                var received = new List<string>();
                connection.OnTransform((type, text) => received.Add(type + "\n" + text));
                foreach (var frame in TeamForgeMessageParts.Split(snapshot, Frame, Transfer))
                    connection.Receive(frame);
                Assert.That(received, Is.EqualTo(new[] { "transform_snapshot\n" + snapshot }));
                Assert.That(TeamForgeConnectionService.State, Is.EqualTo(TeamForgeConnectionState.Connected));

                // Any other message keeps the one-frame limit it always had.
                var other = "{\"type\":\"transform_applied\",\"protocolVersion\":1,\"requestId\":\"\",\"name\":\"" +
                    new string('a', 200 * 1024) + "\"}";
                foreach (var frame in TeamForgeMessageParts.Split(other, Frame, TeamForgeMessageParts.NewTransferId()))
                    connection.Receive(frame);
                Assert.That(received.Count, Is.EqualTo(1));
                Assert.That(TeamForgeConnectionService.State, Is.Not.EqualTo(TeamForgeConnectionState.Connected));
            }
        }

        [Test]
        public void LargeSeedStillBindsTheAuthorityEpochButOtherCommandsKeepOneMessage()
        {
            const string epoch = "178fa4a2-a58b-4de2-8f0a-e9aed691b3e7";
            var seed = SeedJson(2 * 1024 * 1024);
            Assert.That(TeamForgeDurableSessionWire.TryPrepare(seed, true, epoch, out var bound, out var error), Is.True, error);
            Assert.That(bound, Does.EndWith(",\"authorityEpoch\":\"" + epoch + "\"}"));
            var operation = "{\"type\":\"hierarchy_operation\",\"protocolVersion\":1,\"requestId\":\"op\",\"name\":\"" +
                new string('o', 2 * 1024 * 1024) + "\"}";
            Assert.That(TeamForgeDurableSessionWire.TryPrepare(operation, true, epoch, out _, out _), Is.False);
        }

        // A teammate places a new model that is still on its way here.
        [Test]
        public void WhatGoesPastAHeldMessageDoesNotCountUntilThatIsHandled()
        {
            const string model = "0123456789abcdef0123456789abcdee";
            using (var connection = new ConnectionScope())
            {
                var handled = new List<string>();
                void Handle(string type, string json)
                {
                    var message = JsonUtility.FromJson<HierarchyConflictMessage>(json);
                    handled.Add($"{message.objectId} {message.serverRevision} after {TeamForgeAuthorityView.Current.SessionRevision}");
                    TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
                }
                void Receive(string type, string objectId, string more) =>
                    connection.Receive($"{{\"type\":\"{type}\",\"protocolVersion\":1,\"sceneId\":\"s\",\"objectId\":\"{objectId}\"{more}}}");
                connection.OnHierarchy(Handle);
                connection.OnTransform(Handle);
                connection.ConnectAs("me");
                try
                {
                    TeamForgeMediaAssets.OnMessage("asset_media_applied", JsonUtility.ToJson(new AssetMediaAppliedMessage
                    {
                        type = "asset_media_applied", asset = model, path = "Assets/Rock.fbx", sha256 = new string('a', 64), size = 1, connectionId = "teammate",
                        meta = TeamForgeNewAssets.Pack($"fileFormatVersion: 2\nguid: {model}\nModelImporter:\n  a: 1\n"),
                    }), "me");
                    TeamForgeAuthorityView.ResetSession();
                    TeamForgeAuthorityView.ObserveRevision(9);
                    Assert.That(TeamForgeAuthorityView.UpsertLock(new TeamForgeLockRecord { sceneId = "s", objectId = "mine", ownerUserId = "me", ownerConnectionId = "me",
                        ownerDisplayName = "Me", ownerColor = "#64B5F6", expiresAtUnixMs = 123456 }, out var error), Is.True, error);

                    Receive("hierarchy_applied", "rock", $",\"serverRevision\":10,\"prefabAssetGuid\":\"{model}\",\"siblings\":[\"wall\",\"mine\"]");
                    Receive("transform_applied", "cube", ",\"serverRevision\":11");
                    Receive("transform_applied", "rock", ",\"serverRevision\":12");
                    Receive("hierarchy_applied", "cube", ",\"serverRevision\":13");
                    Receive("lock_released", "wall", string.Empty);
                    Receive("lock_released", "mine", string.Empty);
                    Receive("transform_applied", "tree", ",\"serverRevision\":14");
                    Assert.That(handled, Is.EqualTo(new[] { "cube 11 after 9", "mine 0 after 9", "tree 14 after 9" }));
                    Assert.That(TeamForgeAuthorityView.Current.SessionRevision, Is.EqualTo(9), "An edit from here does not know the new rock.");
                    TeamForgeConnectionService.ReleaseHeldForAssets();
                    Assert.That(handled, Has.Count.EqualTo(3), "The model is not here yet.");

                    handled.Clear();
                    TeamForgeMediaAssets.Lost();
                    TeamForgeConnectionService.ReleaseHeldForAssets();
                    Assert.That(handled, Is.EqualTo(new[] { "rock 10 after 9", "rock 12 after 11", "cube 13 after 12", "wall 0 after 14" }));
                    Assert.That(TeamForgeAuthorityView.Current.SessionRevision, Is.EqualTo(14));
                }
                finally
                {
                    TeamForgeMediaAssets.Clear();
                    TeamForgeConnectionService.ReleaseHeldForAssets();
                    TeamForgeAuthorityView.ResetSession();
                }
            }
        }

        // JSON text with every kind of character the escaper treats differently.
        private static string Payload(int approximateLength)
        {
            var builder = new StringBuilder("{\"type\":\"hierarchy_snapshot\",\"protocolVersion\":1,\"names\":[");
            var samples = new[] { "plain", "quote\\\"d", "back\\\\slash", "tab\\tline\\nfeed\\r\\b\\f", "ctrl\\u0001\\u001f",
                "한국어 이름", "emoji 😀🎮", "del\u007f", "sep\u2028\u2029", "latin é ß",
                "raw\u0001\b\t\n\r\f\u001f\\\"end" };
            for (var index = 0; builder.Length < approximateLength; index++)
            {
                if (index > 0) builder.Append(',');
                builder.Append('"').Append(samples[index % samples.Length]).Append(index).Append('"');
            }
            return builder.Append("]}").ToString();
        }

        private static string SeedJson(int approximateLength) =>
            "{\"type\":\"hierarchy_seed\",\"protocolVersion\":1,\"requestId\":\"seed\",\"objects\":[{\"name\":\"" +
            new string('n', approximateLength) + "\"}]}";

        private sealed class ConnectionScope : IDisposable
        {
            private readonly Dictionary<FieldInfo, object> saved = new Dictionary<FieldInfo, object>();
            internal RecordingTransport Transport { get; } = new RecordingTransport();

            internal ConnectionScope()
            {
                foreach (var field in typeof(TeamForgeConnectionService).GetFields(PrivateStatic))
                    if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
                // Nothing else in the Editor reacts to these fixture messages.
                Set("Changed", null);
                Set("HierarchyMessageReceived", null);
                Set("TransformMessageReceived", null);
                Set("_transport", Transport);
                Set("<State>k__BackingField", TeamForgeConnectionState.Connected);
                Set("<HierarchySyncAvailable>k__BackingField", true);
                Set("<TransformSyncAvailable>k__BackingField", true);
                Set("<DurableSessionRecoveryAvailable>k__BackingField", false);
            }

            internal void Negotiate(bool parts)
            {
                Set("<MessagePartsAvailable>k__BackingField", parts);
                Set("_maxInboundMessageBytes", (long)Frame);
                Set("_maxAssembledMessageBytes", parts ? 4L * 1024 * 1024 : 0L);
                Set("_messageParts", parts ? new TeamForgeMessagePartAssembler(4L * 1024 * 1024) : null);
            }

            internal void ConnectAs(string id) => Set("<ConnectionId>k__BackingField", id);

            internal void OnHierarchy(Action<string, string> handler) => Set("HierarchyMessageReceived", handler);

            internal void OnTransform(Action<string, string> handler) => Set("TransformMessageReceived", handler);

            internal void Receive(string text)
            {
                var epoch = (int)Field("_connectionEpoch").GetValue(null);
                (typeof(TeamForgeConnectionService).GetMethod("OnTextReceived", PrivateStatic)
                    ?? throw new MissingMethodException(nameof(TeamForgeConnectionService), "OnTextReceived"))
                    .Invoke(null, new object[] { epoch, Transport, text });
            }

            private static FieldInfo Field(string name) => typeof(TeamForgeConnectionService).GetField(name, PrivateStatic)
                ?? throw new MissingFieldException(nameof(TeamForgeConnectionService), name);

            private static void Set(string name, object value) => Field(name).SetValue(null, value);

            public void Dispose()
            {
                foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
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
    }
}
