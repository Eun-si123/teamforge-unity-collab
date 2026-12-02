using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    public class TeamForgeHostBridgeOutputTests
    {
        private const BindingFlags HostMembers = BindingFlags.Static | BindingFlags.NonPublic;
        private static readonly Type Host = typeof(TeamForgeHostFlow);

        [Test]
        public async Task HostBridgeAcceptsExactUtf8BudgetAndSplitCrLf()
        {
            const string response = "{\"text\":\"가😀\"}";
            var frames = new List<string>();
            using (var pipe = new FragmentedStream(Encoding.UTF8.GetBytes("\n" + response + "\r\n{}\n"), 1))
            {
                await TeamForgeHostBridgeOutput.ReadFramesAsync(pipe, Encoding.UTF8.GetByteCount(response), frames.Add);
            }
            Assert.That(frames, Is.EqualTo(new[] { response, "{}" }));
        }

        [Test]
        public void HostBridgeRefusesOversizedUnterminatedFrameBeforeReadingMore()
        {
            var data = Encoding.UTF8.GetBytes(new string('가', 30));
            using (var pipe = new FragmentedStream(data, 1))
            {
                var error = Assert.ThrowsAsync<InvalidDataException>(async () =>
                    await TeamForgeHostBridgeOutput.ReadFramesAsync(pipe, 9, _ => Assert.Fail("Unexpected frame.")));
                StringAssert.Contains("UTF-8 frame limit", error.Message);
                Assert.That(pipe.Position, Is.EqualTo(10));
            }
        }

        [Test]
        public void HostBridgeRefusesMalformedUtf8AndIncompleteEof()
        {
            using (var malformed = new FragmentedStream(new byte[] { 0xff, 10 }, 1))
                Assert.ThrowsAsync<DecoderFallbackException>(async () =>
                    await TeamForgeHostBridgeOutput.ReadFramesAsync(malformed, 16, _ => Assert.Fail("Unexpected frame.")));
            using (var unterminated = new FragmentedStream(Encoding.UTF8.GetBytes("{}"), 1))
                Assert.ThrowsAsync<InvalidDataException>(async () =>
                    await TeamForgeHostBridgeOutput.ReadFramesAsync(unterminated, 16, _ => Assert.Fail("Unexpected frame.")));
        }

        [Test]
        public void BrokenHostResponsesFailPendingRequestsWithoutConfirmingChildCleanup()
        {
            var bridgeField = Host.GetField("_bridge", HostMembers);
            var failureField = Host.GetField("_bridgeResponseFailure", HostMembers);
            var retiringField = Host.GetField("_bridgeRetiring", HostMembers);
            var ownershipField = Host.GetField("_bridgeMayOwnChildren", HostMembers);
            var pending = (ConcurrentDictionary<string, TaskCompletionSource<string>>)Host.GetField("Pending", HostMembers).GetValue(null);
            var fields = new[] { bridgeField, failureField, retiringField, ownershipField };
            var saved = Array.ConvertAll(fields, field => field.GetValue(null));
            var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var early = Guid.NewGuid().ToString("N");
            var later = Guid.NewGuid().ToString("N");
            using (var bridge = new Process())
            {
                try
                {
                    bridgeField.SetValue(null, bridge);
                    failureField.SetValue(null, null);
                    retiringField.SetValue(null, false);
                    ownershipField.SetValue(null, true);
                    Assert.That(pending.TryAdd(early, first), Is.True);
                    Assert.That(pending.TryAdd(later, second), Is.True);
                    Host.GetMethod("HandleBridgeResponseFailure", HostMembers).Invoke(null,
                        new object[] { bridge, "Public malformed-output fixture." });
                    var failure = first.Task.Exception?.InnerException as TeamForgeRuntimeException;
                    Assert.That(failure?.Code, Is.EqualTo("host_runtime_protocol_error"));
                    Assert.That(second.Task.Exception?.InnerException, Is.SameAs(failure));
                    Assert.That(pending.ContainsKey(early) || pending.ContainsKey(later), Is.False);
                    Assert.That(retiringField.GetValue(null), Is.True);
                    Assert.That(ownershipField.GetValue(null), Is.True);
                    Assert.That(TeamForgeRecoveryUx.FromStableCode(failure.Code).Message,
                        Does.Contain("previous Seed and Coordinator have stopped"));
                }
                finally
                {
                    pending.TryRemove(early, out _);
                    pending.TryRemove(later, out _);
                    for (var index = 0; index < fields.Length; index++) fields[index].SetValue(null, saved[index]);
                }
            }
        }

        [Test]
        public void StopWithoutOriginalHostBridgeCannotReturnIdle()
        {
            var bridgeField = Host.GetField("_bridge", HostMembers);
            var failureField = Host.GetField("_bridgeResponseFailure", HostMembers);
            var previousBridge = bridgeField.GetValue(null);
            var previousFailure = failureField.GetValue(null);
            var arguments = Activator.CreateInstance(Host.GetNestedType("Arguments", BindingFlags.NonPublic), nonPublic: true);
            try
            {
                bridgeField.SetValue(null, null);
                failureField.SetValue(null, null);
                var error = Assert.ThrowsAsync<TeamForgeRuntimeException>(async () =>
                {
                    var task = (Task)Host.GetMethod("SendAsync", HostMembers)
                        .Invoke(null, new[] { "stop", arguments, (object)1000 });
                    await task;
                });
                Assert.That(error.Code, Is.EqualTo("host_stop_unconfirmed"));
                Assert.That(bridgeField.GetValue(null), Is.Null);
            }
            finally
            {
                bridgeField.SetValue(null, previousBridge);
                failureField.SetValue(null, previousFailure);
            }
        }

        private sealed class FragmentedStream : MemoryStream
        {
            private readonly int _chunkBytes;

            internal FragmentedStream(byte[] bytes, int chunkBytes) : base(bytes, writable: false)
            {
                _chunkBytes = chunkBytes;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
                base.ReadAsync(buffer, offset, Math.Min(count, _chunkBytes), token);
        }
    }
}
