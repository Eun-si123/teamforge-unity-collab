using System;
using System.Runtime.CompilerServices;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // The selected objects' lock lifecycle: requesting, renewing and
    // releasing a lock, and what grants, denials, changes and lease deadlines
    // do to the tracked target.
    public static partial class TeamForgeTransformSyncService
    {
        // A selection change can arrive after a lock-limit refusal but
        // before Update reverts the unsupported drag. Do not checkpoint it
        // or adopt it as a confirmed pose on immediate re-selection.
        private static void RestoreRefusedFirstDragBeforeReset()
        {
            if (!_lockLimitRefused || _selectedObject == null || _selectedLockGranted ||
                _syncBlocked || _awaitingColliderScene || !_wasConnected || PlayModeActive ||
                TeamForgeRemoteApplyScope.IsActive || !Authority.IsConnected || !Authority.TransformSyncAvailable ||
                string.IsNullOrEmpty(_pendingLockConnectionId) || _pendingLockConnectionId != Authority.ConnectionId ||
                !string.IsNullOrEmpty(_pendingLockRequestId) || _lastConfirmedState == null ||
                !_lastConfirmedState.ApproximatelyEquals(_lastObservedState) ||
                !_lastConfirmedState.ApproximatelyEquals(_stateAtLockRequest) ||
                Authority.Locks.TryGet(_selectedSceneId, _selectedObjectId, out _) ||
                HasPendingTransformForObject(_selectedSceneId, _selectedObjectId) ||
                !TeamForgeColliderSyncService.IsSceneEditReady(_selectedSceneId) ||
                IsHierarchyReconciliationInProgress()) return;

            var target = ResolveTransformSelectionIdentity(_selectedObject);
            if (!target.CanTrack || target.SceneId != _selectedSceneId || target.ObjectId != _selectedObjectId ||
                target.ParentObjectId != _selectedParentObjectId) return;
            var current = TeamForgeTransformState.Capture(_selectedObject.transform);
            if (current != null && !_lastConfirmedState.ApproximatelyEquals(current) &&
                TeamForgeTransformState.ApplyRemote(_selectedObject, _lastConfirmedState))
                TeamForgeDiagnostics.Warning("Local Transform edit was restored before selection changed because the lock limit was reached.");
        }

        private static bool SendLockRequest(bool renewal)
        {
            if (_selectedObject == null ||
                string.IsNullOrWhiteSpace(_selectedObjectId) ||
                _syncBlocked || SelectedHasProtectedConflict() || _lockLimitRefused ||
                !Authority.IsConnected ||
                !Authority.TransformSyncAvailable ||
                IsHierarchyReconciliationInProgress())
            {
                return false;
            }
            if (!IsColliderSceneReady())
            {
                _awaitingColliderScene = true;
                return false;
            }
            if (!ValidateTrackedTargetOrSuspend())
            {
                return false;
            }

            if (Authority.Locks.TryGet(_selectedSceneId, _selectedObjectId, out var knownLock) &&
                knownLock.ownerConnectionId != Authority.ConnectionId)
            {
                SetStatus($"Locked by {knownLock.ownerDisplayName}.");
                return false;
            }

            if (!renewal)
            {
                _stateAtLockRequest = _lastObservedState?.Clone() ??
                                      TeamForgeTransformState.Capture(_selectedObject.transform);
            }

            var requestId = Guid.NewGuid().ToString("N");
            var request = new LockRequestMessage
            {
                type = "lock_request",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = requestId,
                userId = TeamForgeConnectionService.Settings.UserId,
                sceneId = _selectedSceneId,
                objectId = _selectedObjectId,
            };
            // A snapshot can omit a previously held lease without clearing
            // its pending renewal. Never carry that as a new acquisition.
            // A quick re-selection queues a new request behind the release of
            // the exact lease still in the registry. It is not a renewal.
            var acquisitionConnectionId = renewal || _selectedLockGranted ||
                (knownLock != null && !IsLeavingSelectionLease(knownLock))
                ? null : Authority.ConnectionId;
            if (!TeamForgeConnectionService.SendTransform(request, renewal ? "Lock renewal" : "Lock request"))
            {
                return false;
            }

            if (renewal && knownLock != null)
            {
                // Only this exact lease can carry its in-flight renewal through
                // a selection change. A replacement snapshot is not evidence.
                SelectionRenewals.Remove(knownLock);
                SelectionRenewals.Add(knownLock, requestId);
            }
            _focus.InitialAdmissionConnection = null;
            _pendingLockConnectionId = acquisitionConnectionId;
            _pendingLockRequestId = requestId;
            SetStatus(renewal ? "Renewing lock…" : "Requesting lock…");
            return true;
        }

        // Tie each request to the exact observed lease, not a reused Scene/Object
        // key. A replacement grant or snapshot cannot inherit these receipts.
        private static readonly ConditionalWeakTable<TeamForgeLockRecord, string> SelectionRenewals =
            new ConditionalWeakTable<TeamForgeLockRecord, string>();
        private static readonly ConditionalWeakTable<TeamForgeLockRecord, string> SelectionReleases =
            new ConditionalWeakTable<TeamForgeLockRecord, string>();

        // A lock can still be in the registry after a long Editor stall. Only
        // change checkpoint order for this exact receipt, within its observed
        // lifetime. This local deadline never grants or releases authority.
        private sealed class PeerLockObservation
        {
            internal string Connection, Epoch;
            internal double Deadline;
        }
        private static readonly ConditionalWeakTable<TeamForgeLockRecord, PeerLockObservation> PeerLockObservations =
            new ConditionalWeakTable<TeamForgeLockRecord, PeerLockObservation>();

        private static void ObservePeerLock(TeamForgeLockRecord lease, long serverTime)
        {
            PeerLockObservations.Remove(lease);
            if (!TeamForgeConnectionService.DurableSessionRecoveryAvailable ||
                string.IsNullOrEmpty(Authority.ConnectionId) || string.IsNullOrEmpty(TeamForgeConnectionService.AuthorityEpoch) ||
                lease.ownerConnectionId == Authority.ConnectionId ||
                serverTime <= 0 || lease.expiresAtUnixMs <= serverTime) return;
            PeerLockObservations.Add(lease, new PeerLockObservation
            {
                Connection = Authority.ConnectionId,
                Epoch = TeamForgeConnectionService.AuthorityEpoch,
                Deadline = EditorApplication.timeSinceStartup + (lease.expiresAtUnixMs - serverTime) / 1000.0,
            });
        }

        private static bool IsPeerLockedPreview()
        {
            if (!_wasConnected || _selectedObject == null || Selection.Contains(_selectedObject) ||
                _selectedLockGranted || _syncBlocked || !Authority.IsConnected || !Authority.TransformSyncAvailable ||
                _awaitingColliderScene || PlayModeActive || !TeamForgeConnectionService.DurableSessionRecoveryAvailable ||
                !string.IsNullOrEmpty(_pendingLockRequestId) ||
                !Authority.Locks.TryGet(_selectedSceneId, _selectedObjectId, out var lease) ||
                lease.ownerConnectionId == Authority.ConnectionId ||
                !PeerLockObservations.TryGetValue(lease, out var seen) || seen.Connection != Authority.ConnectionId ||
                seen.Epoch != TeamForgeConnectionService.AuthorityEpoch || seen.Deadline <= EditorApplication.timeSinceStartup ||
                !ExactlySameReviewedPose(_lastConfirmedState, _lastObservedState) ||
                HasPendingTransformForObject(_selectedSceneId, _selectedObjectId) ||
                IsHierarchyReconciliationInProgress()) return false;

            var id = ResolveTransformSelectionIdentity(_selectedObject);
            return id.CanTrack && id.SceneId == _selectedSceneId && id.ObjectId == _selectedObjectId &&
                id.ParentObjectId == _selectedParentObjectId;
        }

        private static bool IsLeavingSelectionLease(TeamForgeLockRecord lease) =>
            lease.ownerConnectionId == Authority.ConnectionId &&
            lease.ownerUserId == TeamForgeConnectionService.Settings.UserId &&
            SelectionReleases.TryGetValue(lease, out _);

        // A registry entry alone can outlive a deselection, release or
        // local deadline. Carry an Inspector gesture only on the same grant.
        internal static TeamForgeLockRecord LiveColliderLease(string sceneId, string objectId, GameObject owner)
        {
            var target = TargetFor(sceneId, objectId);
            return target != null && target.Object == owner && target.LockGranted &&
                !target.SyncBlocked && !target.AwaitingColliderScene && target.LockExpiresAt > EditorApplication.timeSinceStartup &&
                Authority.Locks.TryGet(sceneId, objectId, out var lease) &&
                lease.ownerConnectionId == Authority.ConnectionId && !SelectionReleases.TryGetValue(lease, out _)
                ? lease : null;
        }

        private static bool SendLockReleaseFor(string sceneId, string objectId,
            bool colliderAdmissionRelease = false, bool leavingSelection = false)
        {
            if (string.IsNullOrWhiteSpace(sceneId) ||
                string.IsNullOrWhiteSpace(objectId) ||
                !Authority.IsConnected ||
                !Authority.TransformSyncAvailable)
            {
                return false;
            }

            var requestId = Guid.NewGuid().ToString("N");
            if (colliderAdmissionRelease)
            {
                _colliderAdmissionReleaseRequestId = requestId;
                _colliderAdmissionReleaseSceneId = sceneId;
                _colliderAdmissionReleaseObjectId = objectId;
            }
            TeamForgeLockRecord prior = null;
            if (leavingSelection) Authority.Locks.TryGet(sceneId, objectId, out prior);
            var sent = TeamForgeConnectionService.SendTransform(
                new LockReleaseMessage
                {
                    type = "lock_release",
                    protocolVersion = TeamForgeProtocol.Version,
                    requestId = requestId,
                    userId = TeamForgeConnectionService.Settings.UserId,
                    sceneId = sceneId,
                    objectId = objectId,
                },
                "Lock release");
            if (sent && prior != null && prior.ownerConnectionId == Authority.ConnectionId)
            {
                SelectionReleases.Remove(prior);
                SelectionReleases.Add(prior, requestId);
            }
            if (!sent && colliderAdmissionRelease) ClearAdmissionRelease();
            return sent;
        }

        private static void ClearAdmissionRelease()
        {
            _colliderAdmissionReleaseRequestId = string.Empty;
            _colliderAdmissionReleaseSceneId = string.Empty;
            _colliderAdmissionReleaseObjectId = string.Empty;
        }

        private static void HandleLockGranted(LockStateMessage message)
        {
            if (message == null)
            {
                TeamForgeDiagnostics.Warning("Rejected lock grant: message is empty.");
                return;
            }
            // A prior request for this object cannot authorize an outstanding
            // first drag. The Coordinator echoes the granted request ID.
            if (!_selectedLockGranted && !string.IsNullOrEmpty(_pendingLockRequestId) &&
                _pendingLockConnectionId != null &&
                message.lockState != null && message.lockState.ownerConnectionId == Authority.ConnectionId &&
                message.lockState.sceneId == _selectedSceneId && message.lockState.objectId == _selectedObjectId &&
                message.requestId != _pendingLockRequestId) return;
            if (!TeamForgeAuthorityView.UpsertLock(message.lockState, out var error))
            {
                TeamForgeDiagnostics.Warning($"Rejected lock grant: {error}");
                return;
            }
            SceneView.RepaintAll();

            var lockState = message.lockState;
            if (lockState.ownerConnectionId != Authority.ConnectionId)
            {
                return;
            }

            if (_syncBlocked || SelectedHasProtectedConflict())
            {
                _syncBlocked = true;
                SendLockReleaseFor(lockState.sceneId, lockState.objectId);
                _selectedLockGranted = false;
                _selectedLockExpiresAt = 0;
                _pendingLockRequestId = string.Empty;
                SetStatus("Unresolved local Transform conflict; lock was released.");
                return;
            }

            if (lockState.sceneId != _selectedSceneId || lockState.objectId != _selectedObjectId)
            {
                SendLockReleaseFor(lockState.sceneId, lockState.objectId);
                return;
            }

            _focus.InitialAdmissionConnection = null;
            _focus.KeptPose = false;
            _selectedLockGranted = true;
            _pendingLockRequestId = string.Empty;
            _lastConfirmedState = _lastConfirmedState ?? _stateAtLockRequest?.Clone();
            ScheduleLockRenewal(lockState, message.serverTimestampUnixMs);
            MeasureKeptLocalTransformAgainstShared();
            _dirty = true;
            SetStatus("Lock owned.");
        }

        private static void HandleLockChanged(LockStateMessage message)
        {
            if (message == null)
            {
                TeamForgeDiagnostics.Warning("Rejected lock state: message is empty.");
                return;
            }
            if (!TeamForgeAuthorityView.UpsertLock(message.lockState, out var error))
            {
                TeamForgeDiagnostics.Warning($"Rejected lock state: {error}");
                return;
            }
            ObservePeerLock(message.lockState, message.serverTimestampUnixMs);
            SceneView.RepaintAll();

            RefreshSelectedLockFromRegistry(message.serverTimestampUnixMs);
        }

        // A snapshot protected this pose before the lock response arrived.
        // It is not an unauthorized drag: only the user's conflict choice
        // can discard it or the newest shared pose held for comparison.
        private static bool SelectedHasUnsavedTransformChoice() =>
            SelectedHasProtectedConflict() &&
            RecoverableTransformConflicts.IsUnsavedLocal(_selectedSceneId, _selectedObjectId);

        private static void HandleLockDenied(LockDeniedMessage message)
        {
            if (message == null)
            {
                TeamForgeDiagnostics.Warning("Rejected lock denial: message is empty.");
                return;
            }
            if (!TeamForgeAuthorityView.UpsertLock(message.lockState, out var error))
            {
                TeamForgeDiagnostics.Warning($"Rejected lock denial: {error}");
                return;
            }
            ObservePeerLock(message.lockState, message.serverTimestampUnixMs);
            SceneView.RepaintAll();

            if (message.lockState.sceneId != _selectedSceneId ||
                message.lockState.objectId != _selectedObjectId)
            {
                return;
            }

            if (HoldKeptPose($"Locked by {message.lockState.ownerDisplayName}.")) return;
            _focus.InitialAdmissionConnection = null;
            _pendingLockRequestId = string.Empty;
            _selectedLockGranted = false;
            _selectedLockExpiresAt = 0;
            if (_selectedObject != null && !SelectedHasUnsavedTransformChoice() &&
                _lastConfirmedState != null &&
                !_lastConfirmedState.ApproximatelyEquals(
                    TeamForgeTransformState.Capture(_selectedObject.transform)))
            {
                TeamForgeTransformState.ApplyRemote(_selectedObject, _lastConfirmedState);
                _lastObservedState = _lastConfirmedState.Clone();
                TeamForgeDiagnostics.Warning(
                    $"Local Transform edit was restored because {message.lockState.ownerDisplayName} owns the lock.");
            }
            SetStatus($"Locked by {message.lockState.ownerDisplayName}.");
        }

        private static void HandleLockReleased(LockReleasedMessage message)
        {
            if (message == null ||
                !ValidText(message.sceneId, 128) ||
                !ValidText(message.objectId, 512))
            {
                TeamForgeDiagnostics.Warning("Rejected invalid lock release event.");
                return;
            }

            // A release refers to the exact owner the Server retired. A late
            // release (or an already_unlocked reply) cannot clear a newer grant
            // for the same Scene/Object, including a different user on the
            // same connection ID. Keep unknown ownership fail-closed.
            if (!Authority.Locks.TryGet(message.sceneId, message.objectId, out var observedLock) ||
                !string.Equals(observedLock.ownerConnectionId, message.previousOwnerConnectionId,
                    StringComparison.Ordinal) ||
                !string.Equals(observedLock.ownerUserId, message.previousOwnerUserId,
                    StringComparison.Ordinal) ||
                !TeamForgeAuthorityView.RemoveLock(message.sceneId, message.objectId))
            {
                return;
            }
            SceneView.RepaintAll();
            var admissionReceipt = !string.IsNullOrEmpty(_colliderAdmissionReleaseRequestId) &&
                message.requestId == _colliderAdmissionReleaseRequestId &&
                message.sceneId == _colliderAdmissionReleaseSceneId &&
                message.objectId == _colliderAdmissionReleaseObjectId &&
                message.reason == "client_release";
            if (message.sceneId == _colliderAdmissionReleaseSceneId &&
                message.objectId == _colliderAdmissionReleaseObjectId)
                ClearAdmissionRelease();
            if (message.sceneId == _selectedSceneId && message.objectId == _selectedObjectId)
            {
                // Extending a selection can release and request the same object
                // in one frame. Its old receipt must not reject a new drag or
                // erase its observation cursor before the fresh grant arrives.
                var reselected = !_selectedLockGranted && !string.IsNullOrEmpty(_pendingLockRequestId) &&
                    message.reason == "client_release" && observedLock.ownerConnectionId == Authority.ConnectionId &&
                    SelectionReleases.TryGetValue(observedLock, out var releaseId) && releaseId == message.requestId &&
                    !SelectedHasProtectedConflict() && !HasPendingTransformForObject(message.sceneId, message.objectId);
                if ((admissionReceipt || reselected) && !_syncBlocked)
                {
                    // Retire the old lease while keeping the request and local pose.
                    _selectedLockGranted = false;
                    _selectedLockExpiresAt = 0;
                    _nextLockRenewalAt = 0;
                    _dirty = true;
                    if (_awaitingColliderScene)
                        SetStatus("Collider admission is pending. Local Transform work was preserved for an authorized retry.");
                    return;
                }
                HandleSelectedLockLoss(
                    message.reason == "lease_expired"
                        ? "Lock lease expired."
                        : "Object is unlocked.");
            }
        }

        private static void RefreshSelectedLockFromRegistry(long serverTimestampUnixMs = 0)
        {
            if (SelectedHasProtectedConflict())
            {
                _syncBlocked = true;
                if (Authority.Locks.TryGet(_selectedSceneId, _selectedObjectId, out var blockedLock) &&
                    blockedLock.ownerConnectionId == Authority.ConnectionId)
                {
                    SendLockReleaseFor(_selectedSceneId, _selectedObjectId);
                }
                _selectedLockGranted = false;
                _selectedLockExpiresAt = 0;
                _pendingLockRequestId = string.Empty;
                SetStatus("Unresolved local Transform conflict; sending is blocked.");
                return;
            }

            if (_selectedObject == null ||
                !Authority.Locks.TryGet(_selectedSceneId, _selectedObjectId, out var lockState))
            {
                _selectedLockGranted = false;
                _selectedLockExpiresAt = 0;
                if (_selectedObject != null)
                {
                    SetStatus("Object is unlocked.");
                }
                return;
            }

            _focus.InitialAdmissionConnection = null;
            _selectedLockGranted =
                lockState.ownerConnectionId == Authority.ConnectionId;
            if (_selectedLockGranted)
            {
                _pendingLockConnectionId = null;
                ScheduleLockRenewal(lockState, serverTimestampUnixMs);
                SetStatus("Lock owned.");
                return;
            }
            HandleSelectedLockLoss($"Locked by {lockState.ownerDisplayName}.");
        }

        private static void HandleSelectedLockLoss(string unlockedStatus)
        {
            if (HoldKeptPose(unlockedStatus)) return;
            _selectedLockGranted = false;
            _selectedLockExpiresAt = 0;
            _pendingLockRequestId = string.Empty;
            if (SelectedHasUnsavedTransformChoice())
            {
                SetStatus(unlockedStatus + " " + UnsavedLocalConflictChoice);
                return;
            }
            var current = _selectedObject == null
                ? null
                : TeamForgeTransformState.Capture(_selectedObject.transform);
            var foreignOwnerKnown =
                !string.IsNullOrWhiteSpace(_selectedSceneId) &&
                !string.IsNullOrWhiteSpace(_selectedObjectId) &&
                Authority.Locks.TryGet(_selectedSceneId, _selectedObjectId, out var authoritativeLock) &&
                authoritativeLock.ownerConnectionId != Authority.ConnectionId;
            if (_selectedObject != null &&
                _lastConfirmedState != null &&
                current != null &&
                !_lastConfirmedState.ApproximatelyEquals(current))
            {
                if (foreignOwnerKnown)
                {
                    // The server has already identified a different lock owner. This is the
                    // same recoverable authority-loss class as a lock_required rejection,
                    // even if the lock-state event arrived before the rejected Transform.
                    RecoverableTransformConflicts.MarkLockRequired(_selectedSceneId, _selectedObjectId);
                }
                else
                {
                    RecoverableTransformConflicts.MarkNonRecoverable(_selectedSceneId, _selectedObjectId);
                }
                ProtectedConflictKeys.Add(ObjectKey(_selectedSceneId, _selectedObjectId));
                _syncBlocked = true;
                _dirty = false;
                _lastObservedState = current;
                SetStatus(
                    foreignOwnerKnown
                        ? $"{unlockedStatus} A local unconfirmed value was not shared; " +
                          "waiting for the active edit to end before restoring authority."
                        : $"{unlockedStatus} A local unconfirmed value was not shared; " +
                          "review it, then disconnect and reconnect.");
                if (foreignOwnerKnown)
                {
                    TryRecoverSelectedLockRequiredConflict();
                }
                return;
            }

            _lastObservedState = current;
            SetStatus(_syncBlocked
                ? "Unresolved local Transform conflict; sending is blocked."
                : unlockedStatus + " Edit to acquire.");
        }

        private static void ScheduleLockRenewal(
            TeamForgeLockRecord lockState,
            long serverTimestampUnixMs)
        {
            if (lockState == null)
            {
                _nextLockRenewalAt = EditorApplication.timeSinceStartup + 0.5;
                _selectedLockExpiresAt = EditorApplication.timeSinceStartup + 0.5;
                return;
            }

            var referenceTimestamp = serverTimestampUnixMs > 0
                ? serverTimestampUnixMs
                : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var remainingSeconds = Math.Max(
                0.1,
                (lockState.expiresAtUnixMs - referenceTimestamp) / 1000.0);
            var configuredSeconds = Mathf.Clamp(
                TeamForgeConnectionService.ResolvedProfile.Connection.LockRenewalSeconds,
                1,
                30);
            var renewalDelay = Math.Min(configuredSeconds, remainingSeconds * 0.5);
            renewalDelay = Math.Max(0.1, Math.Min(renewalDelay, remainingSeconds - 0.1));
            var now = EditorApplication.timeSinceStartup;
            _nextLockRenewalAt = now + renewalDelay;
            _selectedLockExpiresAt = now + remainingSeconds;
        }

        private static void BlockSelectedObjectAfterLeaseDeadline()
        {
            if (_selectedObject == null)
            {
                return;
            }

            RecoverableTransformConflicts.MarkNonRecoverable(_selectedSceneId, _selectedObjectId);
            ProtectedConflictKeys.Add(ObjectKey(_selectedSceneId, _selectedObjectId));
            SendLockReleaseFor(_selectedSceneId, _selectedObjectId);
            _selectedLockGranted = false;
            _selectedLockExpiresAt = 0;
            _pendingLockRequestId = string.Empty;
            _syncBlocked = true;
            _dirty = false;
            SetStatus(
                "Lock lease confirmation expired; local value was not shared. " +
                "Review it, then disconnect and reconnect.");
            TeamForgeDiagnostics.Warning(
                "Transform sending stopped because the authoritative lock lease deadline passed.");
        }
    }
}
