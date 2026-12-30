using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace EunSung.TeamForge
{
    // What this Editor sends: how much at a time, in which order, and what waits (#1143).
    public static partial class TeamForgeConnectionService
    {
        private static int _maxRealtimeBatchItems;
        private static int _realtimeBatchDepth;
        private static int _realtimeBatchEpoch;
        private static readonly List<string> PendingRealtimeBatch = new List<string>();
        private static string _lastHierarchySizeWarning = string.Empty;

        private static void SendMessage(object message, int epoch, string operation)
        { TrySendPreparedMessage(message, epoch, operation); }

        private static bool TrySendPreparedMessage(object message, int epoch, string operation)
        {
            var transport = _transport;
            if (transport == null || epoch != _connectionEpoch) return false;
            FlushRealtimeBatch();
            if (!TryPrepareAuthorityCommand(TeamForgeProtocol.Serialize(message), out var json)) return false;
            NoteSent();
            _ = ObserveSendAsync(transport, epoch, json, operation);
            RaiseChanged(); return true;
        }

        internal static bool SendAssetEdit(AssetEditMessage message) => State == TeamForgeConnectionState.Connected &&
            AssetEditsAvailable && TrySendPreparedMessage(message, _connectionEpoch, "Asset values");

        internal static bool SendAssetFile(AssetFileMessage message) => State == TeamForgeConnectionState.Connected &&
            AssetFilesAvailable && TrySendPreparedMessage(message, _connectionEpoch, "New asset file");

        internal static bool SendAssetMedia(ProtocolEnvelope message) => State == TeamForgeConnectionState.Connected &&
            AssetMediaAvailable && TrySendPreparedMessage(message, _connectionEpoch, "Media file");

        internal static bool SendAssetMoves(AssetMovesMessage message) => State == TeamForgeConnectionState.Connected &&
            AssetMovesAvailable && TrySendPreparedMessage(message, _connectionEpoch, "Moved assets");

        internal static bool SendAssetDeletes(AssetDeletesMessage message) => State == TeamForgeConnectionState.Connected &&
            AssetDeletesAvailable && TrySendPreparedMessage(message, _connectionEpoch, "Deleted assets");

        internal static bool SendAssetPackages(AssetPackagesMessage message) => State == TeamForgeConnectionState.Connected &&
            AssetPackagesAvailable && TrySendPreparedMessage(message, _connectionEpoch, "Packages");

        // A shared object can be an instance of a model, or of a Prefab with one
        // in it, that is still on its way here. What the Hierarchy does from
        // then on waits for it, in order. Moves of other objects go on.
        private static class HeldForAssets
        {
            internal static readonly List<(string Type, string Json, long Revision)> Messages = new List<(string, string, long)>();
            internal static readonly Regex SceneId = new Regex("\"sceneId\":\"([^\"\\\\]+)\"", RegexOptions.CultureInvariant);
            internal static readonly Regex ObjectId = new Regex("\"objectId\":\"([^\"\\\\]+)\"", RegexOptions.CultureInvariant);
            internal static readonly Regex ServerRevision = new Regex("\"serverRevision\":([0-9]{1,16})", RegexOptions.CultureInvariant);
            internal static bool Releasing;
            // The newest revision of what went on meanwhile.
            internal static long Passed;
        }

        // An edit made while messages are held must not say that it knows them, or
        // the Coordinator would let it undo a teammate's. So the revision of what
        // went past them counts only once they are handled.
        internal static long KnownRevision(long revision)
        {
            foreach (var held in HeldForAssets.Messages)
            {
                if (held.Revision == 0 || held.Revision > revision) continue;
                HeldForAssets.Passed = Math.Max(HeldForAssets.Passed, revision);
                return held.Revision - 1;
            }
            return revision;
        }

        private static bool HoldForAssets(string type, string json)
        {
            if (HeldForAssets.Releasing) return false;
            var isHierarchy = type.StartsWith("hierarchy_", StringComparison.Ordinal);
            var held = HeldForAssets.Messages;
            if (held.Count == 0)
            {
                if (!isHierarchy || !TeamForgeNewAssets.IsWaitingFor(json)) return false;
            }
            else if (!isHierarchy && !type.StartsWith("component_", StringComparison.Ordinal) && !held.Exists(message => message.Type == "hierarchy_snapshot"))
            {
                var objectId = HeldForAssets.ObjectId.Match(json).Groups[1].Value;
                if (objectId.Length == 0 || !held.Exists(message => message.Json.Contains(objectId))) return false;
                // What this Editor has locked nobody else changes, and the lock would run out here.
                if (type.StartsWith("lock_", StringComparison.Ordinal) &&
                    TeamForgeAuthorityView.Current.Locks.TryGet(HeldForAssets.SceneId.Match(json).Groups[1].Value, objectId, out var own) &&
                    own.ownerConnectionId == ConnectionId) return false;
            }
            held.Add((type, json, long.TryParse(HeldForAssets.ServerRevision.Match(json).Groups[1].Value, out var revision) ? revision : 0));
            return true;
        }

        internal static void ReleaseHeldForAssets()
        {
            var held = HeldForAssets.Messages;
            while (held.Count != 0 && !(held[0].Type.StartsWith("hierarchy_", StringComparison.Ordinal) && TeamForgeNewAssets.IsWaitingFor(held[0].Json)))
            {
                var json = held[0].Json;
                held.RemoveAt(0);
                HeldForAssets.Releasing = true;
                try { DispatchReceivedText(_connectionEpoch, _transport, json); }
                finally { HeldForAssets.Releasing = false; }
                TeamForgeAuthorityView.ObserveRevision(HeldForAssets.Passed);
            }
        }

        internal static bool TryPrepareAuthorityCommand(string json, out string prepared)
        {
            if (TeamForgeDurableSessionWire.TryPrepare(json, DurableSessionRecoveryAvailable, AuthorityEpoch,
                out prepared, out var error)) return true;
            LastError = error;
            TeamForgeDiagnostics.Warning(error);
            return false;
        }

        internal static bool SendPresence(PresenceUpdateMessage message)
        {
            if (message == null ||
                State != TeamForgeConnectionState.Connected ||
                !PresenceAvailable ||
                _transport == null)
            {
                return false;
            }

            SendMessage(message, _connectionEpoch, "Presence");
            return true;
        }

        internal static bool SendTransform(object message, string operation)
        {
            if (message == null ||
                State != TeamForgeConnectionState.Connected ||
                !TransformSyncAvailable ||
                _transport == null)
            {
                return false;
            }

            if (_realtimeBatchDepth > 0 && RealtimeBatchAvailable &&
                message is ProtocolEnvelope envelope && TeamForgeRealtimeBatch.IsBatchable(envelope.type))
            {
                if (!TryPrepareAuthorityCommand(TeamForgeProtocol.Serialize(message), out var json)) return false;
                AddToRealtimeBatch(json);
                return true;
            }
            return TrySendPreparedMessage(message, _connectionEpoch, operation);
        }

        private static void AddToRealtimeBatch(string json)
        {
            if (PendingRealtimeBatch.Count == 0) _realtimeBatchEpoch = _connectionEpoch;
            PendingRealtimeBatch.Add(json);
        }

        // What is sent inside this scope waits and leaves together in
        // `realtime_batch` frames when the outermost scope ends (#1143): the
        // lock and Transform messages of one Editor tick, and what one paste
        // makes or one edit changes on many objects. Any other message sends
        // what waits first, so the order on the wire is the order of the calls.
        internal static IDisposable BatchRealtime()
        {
            _realtimeBatchDepth += 1;
            return new RealtimeBatchScope();
        }

        private sealed class RealtimeBatchScope : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _realtimeBatchDepth = Math.Max(0, _realtimeBatchDepth - 1);
                if (_realtimeBatchDepth == 0) FlushRealtimeBatch();
            }
        }

        private static void FlushRealtimeBatch()
        {
            if (PendingRealtimeBatch.Count == 0) return;
            var transport = _transport;
            var epoch = _realtimeBatchEpoch;
            // Messages prepared for a connection that has since ended are
            // dropped; the Transform service re-sends from its own state.
            if (transport == null || epoch != _connectionEpoch || !RealtimeBatchAvailable)
            {
                PendingRealtimeBatch.Clear();
                return;
            }
            var frameLimit = _maxInboundMessageBytes > 0 ? _maxInboundMessageBytes : 1024 * 1024;
            var frames = TeamForgeRealtimeBatch.Frames(PendingRealtimeBatch, _maxRealtimeBatchItems, frameLimit);
            var more = PendingRealtimeBatch.Count / Math.Max(1, RealtimeBatchItemsPerRateUnit);
            PendingRealtimeBatch.Clear();
            foreach (var frame in frames)
            {
                NoteSent(1 + more);
                more = 0;
                _ = ObserveSendAsync(transport, epoch, frame, "Realtime batch");
            }
            RaiseChanged();
        }

        internal static bool SendHierarchy(object message, string operation)
        {
            IsHierarchyTooLarge = false;
            var isBatched = _realtimeBatchDepth > 0 && HierarchyBatchesAvailable && message is HierarchyOperationMessage operationMessage &&
                TeamForgeRealtimeBatch.IsBatchableEdit(operationMessage.kind);
            if (message == null || State != TeamForgeConnectionState.Connected || !HierarchySyncAvailable || _transport == null)
                return false;
            string json;
            if (message is HierarchyOperationMessage hierarchy)
                json = TeamForgePrimitiveHierarchyWire.SerializeOperation(hierarchy);
            else if (message is HierarchySeedMessage seed)
            {
                if (!TeamForgePrimitiveHierarchyWire.TrySerializeSeed(seed, out json)) return false;
                // A Scene that only these values push over the limit is shared
                // without them, as the Coordinator does too (#1143).
                if (json.Length > HierarchyMessageLimit("hierarchy_seed"))
                {
                    foreach (var row in seed.objects) row.hasMaterials = row.hasRigidbody = row.hasAudioSource = false;
                    if (!TeamForgePrimitiveHierarchyWire.TrySerializeSeed(seed, out json)) return false;
                }
            }
            else json = TeamForgeProtocol.Serialize(message);
            return SendHierarchyJson(json, operation, isBatched);
        }

        // Only a seed may be larger than one message, and only to a server
        // that takes it in parts; everything else keeps the one-frame limit.
        private static bool SendsInParts(string type) => type == "hierarchy_seed" && MessagePartsAvailable &&
            _maxInboundMessageBytes >= TeamForgeMessageParts.MinimumPartFrameBytes;

        private static long HierarchyMessageLimit(string type) => SendsInParts(type) ? _maxAssembledMessageBytes : 1024 * 1024;

        // The last one that was to go was not sent, and never can be.
        internal static bool IsHierarchyTooLarge { get; private set; }

        internal static bool SendHierarchyJson(string json, string operation, bool isBatched = false)
        {
            IsHierarchyTooLarge = false;
            if (!isBatched) FlushRealtimeBatch();
            if (State != TeamForgeConnectionState.Connected || !HierarchySyncAvailable || _transport == null ||
                string.IsNullOrEmpty(json) || json.Length > TeamForgeMessageParts.MaximumAssembledBytes ||
                !TeamForgeProtocol.TryReadEnvelope(json, out var envelope, out _) ||
                (envelope.type != "hierarchy_operation" && envelope.type != "hierarchy_seed")) return false;
            var inParts = SendsInParts(envelope.type);
            if (json.Length > HierarchyMessageLimit(envelope.type))
            {
                WarnHierarchyTooLarge(operation, json.Length, HierarchyMessageLimit(envelope.type));
                return false;
            }
            if (!TryPrepareAuthorityCommand(json, out var prepared)) return false;
            if (!inParts && _maxInboundMessageBytes > 0 && prepared.Length > _maxInboundMessageBytes / 3 && Encoding.UTF8.GetByteCount(prepared) is var size && size > _maxInboundMessageBytes)
            {
                WarnHierarchyTooLarge(operation, size, _maxInboundMessageBytes);
                return false;
            }
            TeamForgeSharedDeletes.NoteUse(json);
            _editSentAt = EditorApplication.timeSinceStartup;
            if (isBatched)
            {
                AddToRealtimeBatch(prepared);
                return true;
            }
            if (inParts)
            {
                var bytes = Encoding.UTF8.GetByteCount(prepared);
                if (bytes > _maxAssembledMessageBytes)
                {
                    WarnHierarchyTooLarge(operation, bytes, _maxAssembledMessageBytes);
                    return false;
                }
                if (bytes > _maxInboundMessageBytes)
                {
                    var parts = TeamForgeMessageParts.Split(prepared,
                        (int)Math.Min(_maxInboundMessageBytes, int.MaxValue), TeamForgeMessageParts.NewTransferId());
                    if (parts == null)
                    {
                        WarnHierarchyTooLarge(operation, bytes, _maxInboundMessageBytes);
                        return false;
                    }
                    NoteSent(parts.Count);
                    _ = ObservePartSendsAsync(_transport, _connectionEpoch, parts, operation);
                    return true;
                }
            }
            NoteSent();
            _ = ObserveSendAsync(_transport, _connectionEpoch, prepared, operation);
            return true;
        }

        private static void WarnHierarchyTooLarge(string operation, long size, long limit)
        {
            IsHierarchyTooLarge = true;
            var warning = $"{operation} was not sent: it is {size} bytes, above this connection's {limit}-byte limit." +
                (MessagePartsAvailable ? string.Empty
                    : " Update the TeamForge server to share a Hierarchy larger than one message.");
            if (warning == _lastHierarchySizeWarning) return;
            _lastHierarchySizeWarning = warning;
            TeamForgeDiagnostics.Warning(warning);
        }

        // Raw JSON is assembled exclusively by the narrow Collider codec so native
        // boolean/float/vector values retain their wire types with JsonUtility.
        internal static bool SendComponentJson(string json, string operation)
        {
            if (State != TeamForgeConnectionState.Connected || !ComponentPropertySyncAvailable ||
                _transport == null || string.IsNullOrEmpty(json) || json.Length > 1024 * 1024 ||
                !TeamForgeProtocol.TryReadEnvelope(json, out var envelope, out _) ||
                !envelope.type.StartsWith("component_", StringComparison.Ordinal) ||
                (envelope.type == "component_structure_set" && !ComponentStructureSyncAvailable)) return false;
            FlushRealtimeBatch();
            if (!TryPrepareAuthorityCommand(json, out var prepared)) return false;
            NoteSent();
            _ = ObserveSendAsync(_transport, _connectionEpoch, prepared, operation);
            return true;
        }

        // When each of the last second was sent, a batch as what it counts for.
        private static readonly Queue<double> SentLately = new Queue<double>();
        private static double _editSentAt;

        private static void NoteSent(int units = 1)
        {
            MessagesSent += 1;
            for (var now = EditorApplication.timeSinceStartup; units > 0; units--) SentLately.Enqueue(now);
        }

        // The Coordinator ends the connection of an Editor that sends more than its limit in
        // a second. Edits that can wait leave half of it for moves, values and answers. While
        // those take more than half, a few edits a second still go.
        internal static bool HasRoomForEdits
        {
            get
            {
                var now = EditorApplication.timeSinceStartup;
                var sent = CountSentLately(now);
                return ServerRateLimitPerSecond <= 0 || sent < Math.Max(1, ServerRateLimitPerSecond / 2) ||
                    (sent < ServerRateLimitPerSecond * 3 / 4 && now - _editSentAt > 0.25);
            }
        }

        // Whether files can go twice as fast, because little else goes out. What they
        // take then still leaves edits the room above.
        internal static bool HasRoomForFiles =>
            ServerRateLimitPerSecond > 0 && CountSentLately(EditorApplication.timeSinceStartup) < ServerRateLimitPerSecond / 3;

        private static int CountSentLately(double now)
        {
            while (SentLately.Count != 0 && now - SentLately.Peek() > 1.0) SentLately.Dequeue();
            return SentLately.Count;
        }

        private static async Task ObserveSendAsync(
            IRealtimeTransport transport,
            int epoch,
            string json,
            string operation)
        {
            try
            {
                await transport.SendTextAsync(json, CancellationToken.None);
            }
            catch (Exception exception)
            {
                Enqueue(() =>
                {
                    if (IsCurrent(epoch, transport))
                    {
                        HandleConnectionLoss(epoch, transport, $"{operation} send failed: {exception.Message}", true);
                    }
                });
            }
        }

        // Parts go out one after another, so no other part of the same message
        // can come between them. Other messages may; the server allows that.
        private static async Task ObservePartSendsAsync(
            IRealtimeTransport transport,
            int epoch,
            List<string> parts,
            string operation)
        {
            foreach (var part in parts)
            {
                try
                {
                    await transport.SendTextAsync(part, CancellationToken.None);
                }
                catch (Exception exception)
                {
                    Enqueue(() =>
                    {
                        if (IsCurrent(epoch, transport))
                        {
                            HandleConnectionLoss(epoch, transport, $"{operation} send failed: {exception.Message}", true);
                        }
                    });
                    return;
                }
            }
        }
    }
}
