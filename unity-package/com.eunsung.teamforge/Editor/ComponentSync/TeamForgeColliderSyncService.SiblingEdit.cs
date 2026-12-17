using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    internal static partial class TeamForgeColliderSyncService
    {
        // One observed Inspector gesture, not a retry of a rejected payload.
        // The receipt is local to one grant and never persisted or restored.
        private static SiblingEdit _inspectorGesture;
        private static SiblingEdit _sibling;

        private sealed class SiblingEdit
        {
            internal PendingOperation Sent { get; private set; }
            internal string PeerHash, Request;
            private readonly Component target;
            private readonly int dirty, admission = _admissionEpoch;
            private readonly Scene scene = SceneManager.GetActiveScene();
            private readonly TeamForgeWp6PreviewSourceGate.ProjectPin pin = _pin;
            private readonly string connection = _joinedConnection, epoch = _epoch, lineage = _durableSessionId;
            private readonly string user = TeamForgeConnectionService.Settings.UserId.Trim();
            private readonly long revision = TeamForgeAuthorityView.Current.SessionRevision + 1, topology = _structureRevision;
            private readonly TeamForgeLockRecord grant;
            private readonly EntityId native;
            private readonly PropertyModification from, to;

            // Bind at the callback, not at the next poll. A non-Undo serialized
            // change can move away and back before Update observes the value.
            internal SiblingEdit(Collider component, UndoPropertyModification gesture)
            {
                target = component; native = component.GetEntityId();
                dirty = EditorUtility.GetDirtyCount(component);
                grant = TeamForgeTransformSyncService.LiveColliderLease(
                    _sceneId, TeamForgeTransformSyncService.SelectedObjectId, component.gameObject);
                from = gesture.previousValue; to = gesture.currentValue;
            }

            internal bool Attach(PendingOperation pending, long sentBase)
            {
                if (grant == null || grant != pending.InspectorLease || native != pending.InspectorTarget ||
                    sentBase != revision - 1 || !SameContext() || from?.target != target || to?.target != target ||
                    from.propertyPath != to.propertyPath || !MatchesRetype(pending.Before, pending.Desired, from, to))
                    return false;
                Sent = pending;
                return true;
            }

            private bool SameContext() => _structureVersion == 1 && !_manualRetryRequired &&
                !_awaitingJoinSnapshot && _structurePending == null && StructureRecovery.Count == 0 &&
                topology == _structureRevision && pin == _pin && pin != null && admission == _admissionEpoch &&
                connection == _joinedConnection && epoch == _epoch && lineage == _durableSessionId &&
                user == TeamForgeConnectionService.Settings.UserId.Trim() && scene == SceneManager.GetActiveScene() &&
                target != null && target.gameObject.scene == scene && dirty > 0 && EditorUtility.GetDirtyCount(target) == dirty &&
                !Undo.isProcessing && CurrentContext();

            private bool Current() => _sibling == this && _revision == revision &&
                TeamForgeAuthorityView.Current.SessionRevision == revision && SameContext() &&
                Sent.SendAttempts == 1 && Sent.SameInspector();

            private bool Live() => Current() && Authoritative.TryGetValue(Sent.Before.Key, out var before) &&
                before == Sent.Before && TeamForgeColliderProperty.TryRead(before, out var value, out _) && value.SameValue(Sent.Desired);

            internal bool Independent(TeamForgeComponentMessage message, TeamForgeColliderProperty row) =>
                _pending == Sent && !message.replayed && message.requestId == string.Empty &&
                !string.IsNullOrWhiteSpace(message.userId) && message.userId.Trim() != user &&
                string.IsNullOrEmpty(message.compensatesOperationId) && row.ObjectId != Sent.Before.ObjectId &&
                message.baseRevision == revision - 1 && message.serverRevision == revision && Recovery.Count == 0 && Live();

            internal bool Refused(TeamForgeComponentMessage message) => _pending == Sent && _ready &&
                !message.replayed && message.error == "component_property_stale_revision" && message.repair == "resnapshot_required" &&
                message.epoch == epoch && message.sceneId == _sceneId && message.serverRevision == revision &&
                PeerHash != null && PeerHash == _snapshotHash && Recovery.Count == 0 && Live();

            internal bool MatchingSnapshot(TeamForgeComponentMessage message) =>
                !Pending && !string.IsNullOrEmpty(Request) && Request == message.requestId &&
                !message.replayed && PeerHash == message.snapshotHash && PeerHash == _snapshotHash &&
                message.serverRevision == revision && message.structureRevision == topology &&
                Recovery.Count == 1 && Recovery.TryGetValue(Sent.Before.Key, out var draft) && draft == Sent.Desired && Live();

            // CaptureUnconfirmedChanges just re-read the sole draft. Keep its
            // exact reference through apply, commit and checkpoint replacement.
            internal TeamForgeColliderProperty Captured() =>
                Recovery.TryGetValue(Sent.Before.Key, out var held) && Unchanged(held, held) ? held : null;

            internal bool Unchanged(TeamForgeColliderProperty held, TeamForgeColliderProperty live) =>
                Current() && PeerHash == _snapshotHash && Recovery.Count == 1 &&
                Recovery.TryGetValue(Sent.Before.Key, out var current) && held == current &&
                held.SameValue(Sent.Desired) && held.SameTarget(live) && held.SameValue(live);
        }
    }
}
