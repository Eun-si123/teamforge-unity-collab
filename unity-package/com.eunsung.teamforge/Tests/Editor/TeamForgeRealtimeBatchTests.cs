using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    // #1143: many objects' lock and Transform messages share realtime_batch frames.
    public sealed class TeamForgeRealtimeBatchTests
    {
        private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;
        private const string MessagesStart = "\"messages\":[";

        // The Coordinator ends a connection that sends more than its limit in a second.
        [Test]
        [Category("Trial")] public void EditsWaitWhileMuchIsSentAndAreNeverHeldBackEntirely()
        {
            const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
            var service = typeof(TeamForgeConnectionService);
            var limit = service.GetField("<ServerRateLimitPerSecond>k__BackingField", Hidden);
            var total = service.GetField("<MessagesSent>k__BackingField", Hidden);
            var edited = service.GetField("_editSentAt", Hidden);
            var lately = (Queue<double>)service.GetField("SentLately", Hidden).GetValue(null);
            void Send(int units) => service.GetMethod("NoteSent", Hidden).Invoke(null, new object[] { units });
            var (limitBefore, totalBefore, editedBefore, latelyBefore) = (limit.GetValue(null), total.GetValue(null), edited.GetValue(null), lately.ToArray());
            try
            {
                lately.Clear();
                limit.SetValue(null, 60);
                edited.SetValue(null, EditorApplication.timeSinceStartup + 100);
                Send(19);
                Assert.That(TeamForgeConnectionService.HasRoomForFiles, Is.True);
                Send(1);
                Assert.That(TeamForgeConnectionService.HasRoomForFiles, Is.False, "Files slow down long before edits have to wait.");
                Send(9);
                Assert.That(TeamForgeConnectionService.HasRoomForEdits, Is.True);
                Send(1);
                Assert.That(TeamForgeConnectionService.HasRoomForEdits, Is.False);
                edited.SetValue(null, EditorApplication.timeSinceStartup - 1);
                Assert.That(TeamForgeConnectionService.HasRoomForEdits, Is.True, "A drag that goes on for long does not stop them.");
                Send(15);
                Assert.That(TeamForgeConnectionService.HasRoomForEdits, Is.False);
                limit.SetValue(null, 0);
                Assert.That(TeamForgeConnectionService.HasRoomForEdits, Is.True, "An older server does not tell its limit.");
                Assert.That(TeamForgeConnectionService.HasRoomForFiles, Is.False);
                limit.SetValue(null, 60);
                lately.Clear();
                for (var count = 0; count < 60; count++) lately.Enqueue(EditorApplication.timeSinceStartup - 1.5);
                edited.SetValue(null, EditorApplication.timeSinceStartup + 100);
                Assert.That(TeamForgeConnectionService.HasRoomForEdits, Is.True, "That was more than a second ago.");
            }
            finally
            {
                limit.SetValue(null, limitBefore);
                total.SetValue(null, totalBefore);
                edited.SetValue(null, editedBefore);
                lately.Clear();
                foreach (var at in latelyBefore) lately.Enqueue(at);
            }
        }

        [Test]
        public void ADragIsPacedToTheBudgetItsServerReports()
        {
            // A server that reports 16 items per unit and 60 units a second
            // lets a drag spend 20 units a second: 128 objects cost 8 units.
            Assert.That(TeamForgeRealtimeBatch.SharedSendInterval(128, 10, true, 16, 60), Is.EqualTo(0.4).Within(1e-9));
            Assert.That(TeamForgeRealtimeBatch.SharedSendInterval(64, 10, true, 16, 60), Is.EqualTo(0.2).Within(1e-9));
            // One object, or a few, still updates at the configured rate.
            Assert.That(TeamForgeRealtimeBatch.SharedSendInterval(1, 10, true, 16, 60), Is.EqualTo(0.1).Within(1e-9));
            Assert.That(TeamForgeRealtimeBatch.SharedSendInterval(16, 10, true, 16, 60), Is.EqualTo(0.1).Within(1e-9));
            // A configured rate above a third of the budget is kept, as before.
            Assert.That(TeamForgeRealtimeBatch.SharedSendInterval(128, 30, true, 16, 60), Is.EqualTo(8 / 30.0).Within(1e-9));
        }

        [Test]
        public void ADragWithAServerThatDoesNotReportItsBudgetKeepsTheConservativePace()
        {
            // An older server: one unit per 8 items within the configured rate.
            Assert.That(TeamForgeRealtimeBatch.SharedSendInterval(64, 10, true, 0, 0), Is.EqualTo(0.8).Within(1e-9));
            Assert.That(TeamForgeRealtimeBatch.SharedSendInterval(8, 10, true, 0, 0), Is.EqualTo(0.1).Within(1e-9));
            // Without batches each object is its own message.
            Assert.That(TeamForgeRealtimeBatch.SharedSendInterval(4, 10, false, 16, 60), Is.EqualTo(0.4).Within(1e-9));
            Assert.That(TeamForgeRealtimeBatch.SharedSendInterval(0, 0, true, 0, 0), Is.EqualTo(1.0).Within(1e-9));
        }

        [Test]
        public void PacingFiguresArriveTogetherWithBatches()
        {
            Assert.That(TeamForgeRealtimeBatch.IsValidPacing(true, 16, 60, 256), Is.True);
            Assert.That(TeamForgeRealtimeBatch.IsValidPacing(true, 0, 0, 256), Is.True, "an older server");
            Assert.That(TeamForgeRealtimeBatch.IsValidPacing(false, 0, 0, 0), Is.True);
            Assert.That(TeamForgeRealtimeBatch.IsValidPacing(false, 16, 60, 0), Is.False);
            Assert.That(TeamForgeRealtimeBatch.IsValidPacing(true, 16, 0, 256), Is.False);
            Assert.That(TeamForgeRealtimeBatch.IsValidPacing(true, 0, 60, 256), Is.False);
            Assert.That(TeamForgeRealtimeBatch.IsValidPacing(true, 257, 60, 256), Is.False);
            Assert.That(TeamForgeRealtimeBatch.IsValidPacing(true, -1, 60, 256), Is.False);
            Assert.That(TeamForgeRealtimeBatch.IsValidPacing(true, 16, -60, 256), Is.False);
        }

        [Test]
        public void NothingOrOneMessageIsNeverWrapped()
        {
            Assert.That(TeamForgeRealtimeBatch.Frames(new List<string>(), 16, 64 * 1024), Is.Empty);
            var single = Message(0);
            Assert.That(TeamForgeRealtimeBatch.Frames(new[] { single }, 16, 64 * 1024), Is.EqualTo(new[] { single }));
        }

        [Test]
        public void FramesKeepTheOrderAndTheItemLimit()
        {
            var messages = Enumerable.Range(0, 20).Select(index => Message(index)).ToList();
            var frames = TeamForgeRealtimeBatch.Frames(messages, 8, 1024 * 1024);
            Assert.That(frames.Count, Is.EqualTo(3));
            var requestIds = new HashSet<string>();
            var carried = 0;
            foreach (var frame in frames)
            {
                var envelope = JsonUtility.FromJson<ProtocolEnvelope>(frame);
                Assert.That(envelope.type, Is.EqualTo(TeamForgeRealtimeBatch.BatchType));
                Assert.That(envelope.protocolVersion, Is.EqualTo(TeamForgeProtocol.Version));
                Assert.That(Guid.TryParseExact(envelope.requestId, "N", out _), Is.True);
                Assert.That(requestIds.Add(envelope.requestId), Is.True);
                var count = Math.Min(8, messages.Count - carried);
                Assert.That(Items(frame), Is.EqualTo(string.Join(",", messages.Skip(carried).Take(count))));
                carried += count;
            }
            Assert.That(carried, Is.EqualTo(messages.Count));
        }

        [Test]
        public void EveryFrameFitsTheByteLimitCountedInUtf8()
        {
            // Multi-byte names would overrun a limit counted in characters.
            var messages = Enumerable.Range(0, 30).Select(index => Message(index, "큐브")).ToList();
            var limit = Encoding.UTF8.GetByteCount(messages[0]) * 4;
            var frames = TeamForgeRealtimeBatch.Frames(messages, 64, limit);
            Assert.That(frames.Count, Is.GreaterThan(1));
            var joined = new List<string>();
            foreach (var frame in frames)
            {
                Assert.That(Encoding.UTF8.GetByteCount(frame), Is.LessThanOrEqualTo(limit));
                joined.Add(frame.StartsWith("{\"type\":\"realtime_batch\"", StringComparison.Ordinal) ? Items(frame) : frame);
            }
            Assert.That(string.Join(",", joined), Is.EqualTo(string.Join(",", messages)));
        }

        [Test]
        public void AMessageLargerThanTheLimitStillGoesAloneAndUnchanged()
        {
            var large = Message(2, new string('x', 2048));
            var messages = new[] { Message(0), Message(1), large, Message(3), Message(4) };
            var frames = TeamForgeRealtimeBatch.Frames(messages, 16, 1024);
            // The messages around it still share frames; it is never cut or wrapped.
            Assert.That(frames.Count, Is.EqualTo(3));
            Assert.That(frames[1], Is.EqualTo(large));
            Assert.That(Items(frames[0]), Is.EqualTo(string.Join(",", Message(0), Message(1))));
            Assert.That(Items(frames[2]), Is.EqualTo(string.Join(",", Message(3), Message(4))));
        }

        [Test]
        public void OnlyLockAndTransformMessagesAreBatched()
        {
            Assert.That(TeamForgeRealtimeBatch.IsBatchable("lock_request"), Is.True);
            Assert.That(TeamForgeRealtimeBatch.IsBatchable("lock_release"), Is.True);
            Assert.That(TeamForgeRealtimeBatch.IsBatchable("transform_update"), Is.True);
            Assert.That(TeamForgeRealtimeBatch.IsBatchable("hierarchy_operation"), Is.False);
            Assert.That(TeamForgeRealtimeBatch.IsBatchable("transform_recovery"), Is.False);
            Assert.That(TeamForgeRealtimeBatch.IsBatchable(null), Is.False);
        }

        [Test]
        public void AdvertisedLimitsAreAcceptedOnlyTogetherAndWithinBounds()
        {
            Assert.That(TeamForgeRealtimeBatch.IsValidAdvertisement(false, 0, 0), Is.True);
            Assert.That(TeamForgeRealtimeBatch.IsValidAdvertisement(false, 128, 0), Is.False);
            Assert.That(TeamForgeRealtimeBatch.IsValidAdvertisement(false, 0, 64), Is.False);
            Assert.That(TeamForgeRealtimeBatch.IsValidAdvertisement(true, 128, 64), Is.True);
            Assert.That(TeamForgeRealtimeBatch.IsValidAdvertisement(true, 16, 1), Is.True);
            Assert.That(TeamForgeRealtimeBatch.IsValidAdvertisement(true, 15, 64), Is.False);
            Assert.That(TeamForgeRealtimeBatch.IsValidAdvertisement(true, 128, 0), Is.False);
            Assert.That(TeamForgeRealtimeBatch.IsValidAdvertisement(true, 20_001, 64), Is.False);
            Assert.That(TeamForgeRealtimeBatch.IsValidAdvertisement(true, 128, 10_001), Is.False);
        }

        [Test]
        public void ABatchingServerRaisesTheSelectionLimitToItsLockLimitUpToTheCap()
        {
            try
            {
                SetConnection(true, 64);
                Assert.That(TeamForgeTransformSyncService.MaximumTrackedSelection, Is.EqualTo(64));
                SetConnection(true, 10_000);
                Assert.That(TeamForgeTransformSyncService.MaximumTrackedSelection,
                    Is.EqualTo(TeamForgeTransformSyncService.MaximumBatchedTrackedSelection));
                SetConnection(true, 4);
                Assert.That(TeamForgeTransformSyncService.MaximumTrackedSelection, Is.EqualTo(4));
            }
            finally
            {
                SetConnection(false, 0);
            }
            Assert.That(TeamForgeTransformSyncService.MaximumTrackedSelection,
                Is.EqualTo(TeamForgeTransformSyncService.LegacyMaximumTrackedSelection));
        }

        [Test]
        public void NestedScopesEndOnlyOnceAndLeaveNothingWaitingOffline()
        {
            var depth = typeof(TeamForgeConnectionService).GetField("_realtimeBatchDepth", PrivateStatic);
            Assert.That(depth, Is.Not.Null);
            var outer = TeamForgeConnectionService.BatchRealtime();
            using (TeamForgeConnectionService.BatchRealtime())
            {
                Assert.That(depth.GetValue(null), Is.EqualTo(2));
            }
            outer.Dispose();
            outer.Dispose();
            Assert.That(depth.GetValue(null), Is.EqualTo(0));
            // Offline, a Transform message is refused, never kept for later.
            using (TeamForgeConnectionService.BatchRealtime())
            {
                Assert.That(TeamForgeConnectionService.SendTransform(new LockReleaseMessage(), "test"), Is.False);
            }
            var pending = (List<string>)typeof(TeamForgeConnectionService)
                .GetField("PendingRealtimeBatch", PrivateStatic).GetValue(null);
            Assert.That(pending, Is.Empty);
        }

        private static void SetConnection(bool batching, int locks)
        {
            Set("RealtimeBatchAvailable", batching);
            Set("MaxLocksPerConnection", locks);
        }

        private static void Set(string property, object value)
        {
            var info = typeof(TeamForgeConnectionService).GetProperty(property,
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.That(info, Is.Not.Null, property);
            info.SetValue(null, value);
        }

        private static string Items(string frame)
        {
            var start = frame.IndexOf(MessagesStart, StringComparison.Ordinal) + MessagesStart.Length;
            Assert.That(frame.EndsWith("]}", StringComparison.Ordinal), Is.True);
            return frame.Substring(start, frame.Length - start - 2);
        }

        private static string Message(int index) => Message(index, "Cube");

        private static string Message(int index, string name) =>
            "{\"type\":\"transform_update\",\"protocolVersion\":1,\"requestId\":\"r" + index +
            "\",\"objectId\":\"" + name + index + "\"}";
    }
}
