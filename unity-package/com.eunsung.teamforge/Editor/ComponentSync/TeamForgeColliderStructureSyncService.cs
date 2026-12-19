using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // The live service verifies the complete server catalog before a narrow
    // local topology transaction. Logical IDs are server identities; local
    // EntityIds and saved GlobalObjectIds are never sent as their replacement.
    internal static partial class TeamForgeColliderSyncService
    {
        private static readonly Dictionary<string, TeamForgeColliderComponentCatalogRow> Catalog =
            new Dictionary<string, TeamForgeColliderComponentCatalogRow>(StringComparer.Ordinal);
        private static readonly Dictionary<string, TeamForgeColliderComponentCatalogRow> Tombstones =
            new Dictionary<string, TeamForgeColliderComponentCatalogRow>(StringComparer.Ordinal);
        private static readonly List<SavedStructureIntent> StructureRecovery = new List<SavedStructureIntent>();
        private static int _structureVersion;
        private static long _structureRevision;
        private static PendingStructure _structurePending;
        private static RetainedStructureSource _retainedStructureSource;

        private sealed class RetainedStructureSource
        {
            internal string ConnectionId, ProjectId, SessionId, ProjectUuid, ManifestHash, DescriptorHash, ScenePath;
            internal long BaselineRevision;
            internal Scene LoadedScene;
            internal TeamForgeWp6PreviewSourceGate.Verified Witness;
        }

        // Hello names a previously admitted structure Scene. Capture its clean
        // local source before the following Hierarchy snapshot can apply edits.
        internal static void CaptureRetainedStructureSource()
        {
            _retainedStructureSource = null;
            if (!TeamForgeConnectionService.ComponentStructureSyncAvailable ||
                EditorApplication.isPlayingOrWillChangePlaymode)
                return;
            var sceneId = TeamForgeConnectionService.RequiredComponentStructureSceneId;
            var scene = SceneManager.GetActiveScene();
            if (string.IsNullOrEmpty(sceneId) || !scene.IsValid() || !scene.isLoaded || scene.isDirty ||
                string.IsNullOrEmpty(scene.path) || AssetDatabase.AssetPathToGUID(scene.path) != sceneId)
                return;
            var settings = TeamForgeConnectionService.Settings;
            if (_structureVersion == 1 && _source != null && _sceneId == sceneId &&
                _stateProjectId == settings.ProjectId.Trim() && _stateSessionId == settings.SessionId.Trim())
                return; // A returning Editor already holds the original pin.
            var descriptor = TeamForgeProjectService.Descriptor;
            if (!TeamForgeProjectValidation.TryValidateDescriptor(descriptor, out _) ||
                !TeamForgeWp6PreviewSourceGate.TryCaptureForReadOnlyPreview(sceneId, out var witness, out _))
                return;
            _retainedStructureSource = new RetainedStructureSource
            {
                ConnectionId = TeamForgeConnectionService.ConnectionId,
                ProjectId = settings.ProjectId.Trim(), SessionId = settings.SessionId.Trim(),
                ProjectUuid = descriptor.projectUuid, BaselineRevision = descriptor.baselineRevision,
                ManifestHash = descriptor.manifestHash, DescriptorHash = descriptor.descriptorHash,
                ScenePath = scene.path, LoadedScene = scene, Witness = witness,
            };
        }

        private static bool TryUseRetainedStructureSource(Scene scene, TeamForgeWp6PreviewSourceGate.ProjectPin pin,
            out TeamForgeWp6PreviewSourceGate.Verified witness)
        {
            witness = null;
            var source = _retainedStructureSource;
            if (source == null || !TeamForgeConnectionService.ComponentStructureSyncAvailable ||
                !scene.IsValid() || !scene.isLoaded || scene != source.LoadedScene || scene.path != source.ScenePath ||
                source.Witness.SceneGuid != TeamForgeConnectionService.RequiredComponentStructureSceneId ||
                AssetDatabase.AssetPathToGUID(scene.path) != source.Witness.SceneGuid ||
                source.ConnectionId != pin.ConnectionId || source.ProjectId != pin.ProjectId || source.SessionId != pin.SessionId ||
                source.ProjectUuid != pin.ProjectUuid || source.BaselineRevision != pin.BaselineRevision ||
                source.ManifestHash != pin.ManifestHash || source.DescriptorHash != pin.DescriptorHash ||
                !TeamForgeWp6PreviewSourceGate.MatchesSavedBytes(scene.path, source.Witness))
                return false;
            witness = source.Witness;
            return true;
        }

        [Serializable]
        private sealed class SavedStructureIntent
        {
            public string operationId;
            public string kind;
            public string sceneId;
            public string objectId;
            public string componentId;
            public string typeName;
            public string epoch;
            public string compensatesOperationId;
            public long expectedComponentRevision;
            public int historyDirection;
            public bool inspectorAddition;
        }
        private sealed class PendingStructure
        {
            internal RemovalTarget NativeRemoval;
            internal TeamForgeComponentStructureSet Intent;
            internal string Json;
            internal double SentAt;
            internal int Attempts;
            internal int HistoryDirection;
            internal InspectorAddition Addition;
        }

        internal static bool StructureReady => _ready && _structureVersion == 1 &&
            TeamForgeConnectionService.ComponentStructureSyncAvailable;
        internal static string CurrentStructureEpoch => StructureReady && CurrentContext() ? _epoch : string.Empty;
        internal static int StructureRecoveryCount => StructureRecovery.Count;
        internal static IReadOnlyList<TeamForgeColliderComponentCatalogRow> CatalogRows() => CopyCatalog(Catalog).AsReadOnly();

        private static List<TeamForgeColliderComponentCatalogRow> CopyCatalog(
            Dictionary<string, TeamForgeColliderComponentCatalogRow> source)
        {
            var result = new List<TeamForgeColliderComponentCatalogRow>(source.Count);
            foreach (var row in source.Values) result.Add(row.Copy());
            result.Sort((a, b) => string.CompareOrdinal(a.componentId, b.componentId));
            return result;
        }

        internal static bool AddColliderToSelection(string typeName, out string error)
        {
            error = string.Empty;
            var owner = Selection.activeGameObject;
            if (!StructureReady || Pending || !CurrentContext() || owner == null ||
                !TeamForgeColliderComponentCatalogRow.IsTypeName(typeName))
            { error = "Join a compatible Collider Scene and select its GameObject before adding a shared Box, Sphere or Capsule Collider."; return false; }
            if (owner.scene.path != _scenePath || PrefabUtility.IsPartOfAnyPrefab(owner) ||
                !TeamForgeObjectIdentity.TryGetCollaborativeObjectId(owner, out var objectId))
            { error = "Shared Collider creation requires an exact, non-Prefab GameObject in the admitted Scene."; return false; }
            var row = new TeamForgeColliderComponentCatalogRow
            { sceneId = _sceneId, objectId = objectId, componentId = "tf:c:" + Guid.NewGuid().ToString("N"), typeName = typeName };
            return SendStructure("add_component", row, 0, string.Empty, 0, out error);
        }

        internal static bool RemoveCollider(TeamForgeColliderComponentCatalogRow requested, out string error)
        {
            error = string.Empty;
            if (requested == null || !Catalog.TryGetValue(requested.componentId ?? string.Empty, out var row) ||
                !SameComponent(row, requested))
            { error = "The exact Component is no longer in the shared catalog. Refresh before removing it."; return false; }
            return SendStructure("remove_component", row, ComponentRevision(row), string.Empty, 0, out error);
        }

        private static bool SendStructure(string kind, TeamForgeColliderComponentCatalogRow row,
            long expectedRevision, string compensates, int direction, out string error, InspectorAddition addition = null)
        {
            error = string.Empty;
            if (!StructureReady || Pending || !CurrentContext() || row == null || !row.IsValid || row.sceneId != _sceneId)
            { error = "Shared Component structure is not ready, or another operation is still pending."; return false; }
            if (!TeamForgeAuthorityView.Current.Locks.TryGet(row.sceneId, row.objectId, out var lease) ||
                lease.ownerConnectionId != TeamForgeConnectionService.ConnectionId)
            { error = "Select the Component's GameObject and acquire its shared lock before adding or removing it."; SetStatus(error); return false; }
            if (row.typeName == TeamForgeColliderContract.Capsule && !TeamForgeConnectionService.ExtendedColliderAvailable)
            { error = "Update the Coordinator to share Capsule Collider changes."; return false; }
            var intent = new TeamForgeComponentStructureSet
            {
                type = "component_structure_set", protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"), operationId = Guid.NewGuid().ToString("N"),
                epoch = _epoch, sceneId = _sceneId, baseRevision = TeamForgeAuthorityView.Current.SessionRevision,
                kind = kind, objectId = row.objectId, componentId = row.componentId, typeName = row.typeName,
                expectedComponentRevision = expectedRevision, compensatesOperationId = compensates ?? string.Empty,
            };
            var pending = new PendingStructure
            { Intent = intent, Json = JsonUtility.ToJson(intent), SentAt = EditorApplication.timeSinceStartup, Attempts = 1, HistoryDirection = direction };
            if (addition != null)
            {
                if (!addition.Reviewed &&
                    !TeamForgeColliderComponentBindings.ReserveInspectorAddition(row, addition.Target, out error)) return false;
                pending.Addition = addition;
            }
            _structurePending = pending;
            if (!TeamForgeConnectionService.SendComponentJson(pending.Json, "Shared Collider " + kind))
            { PreservePendingStructure(); _structurePending = null; Save(); error = "The Component operation could not be sent; its intent was preserved."; SetStatus(error); return false; }
            Save(); SetStatus(addition != null ? "Sharing the Collider added in the Inspector. Local changes are retained while waiting." :
                "Sending shared Component " + kind + " — no local Component is changed before server acceptance.");
            return true;
        }

        private static bool CompensateStructure(OwnOperation operation, int direction)
        {
            var row = operation.Component;
            if (row == null) return false;
            var inverse = operation.StructureKind == "add_component" ? "remove_component" : "add_component";
            long version;
            if (inverse == "remove_component")
            {
                if (!Catalog.TryGetValue(row.componentId, out var current) || !SameComponent(row, current) ||
                    (version = ComponentRevision(current)) != operation.StructureOperationRevision)
                { SetStatus("Shared Component Undo/Redo refused: a newer operation changed this Component."); return false; }
            }
            else
            {
                if (!Tombstones.TryGetValue(row.componentId, out var deleted) || !SameComponent(row, deleted) ||
                    (version = deleted.serverRevision) != operation.StructureOperationRevision)
                { SetStatus("Shared Component Undo/Redo refused: its exact deletion is no longer current."); return false; }
            }
            return SendStructure(inverse, row, version, operation.OperationId, direction, out _);
        }

        private static long ComponentRevision(TeamForgeColliderComponentCatalogRow row)
        {
            var revision = row.serverRevision;
            foreach (var property in Authoritative.Values)
                if (property.ComponentId == row.componentId && property.ObjectId == row.objectId)
                    revision = Math.Max(revision, property.Revision);
            return revision;
        }
        private static bool SameComponent(TeamForgeColliderComponentCatalogRow a, TeamForgeColliderComponentCatalogRow b) =>
            a != null && b != null && a.sceneId == b.sceneId && a.objectId == b.objectId &&
            a.componentId == b.componentId && a.typeName == b.typeName;

        // The following topology frame can remove an owner and all its shared
        // rows. Read native values while the exact owner still exists.
        internal static void BeforeSharedObjectDeleted(GameObject owner)
        {
            if (owner == null || _structureVersion != 1 ||
                !TeamForgeConnectionService.PrimitiveTemplateSyncAvailable ||
                owner.scene.path != _scenePath || !CurrentContext()) return;
            var captured = false;
            foreach (var row in Authoritative.Values)
            {
                if (!TeamForgeColliderComponentBindings.TryResolveOwner(row.SceneId, row.ObjectId, out var target, out _) ||
                    (target != owner && !target.transform.IsChildOf(owner.transform)))
                    continue;
                if (_pending?.Desired?.Key == row.Key)
                {
                    PreservePendingLocal();
                    captured = true;
                }
                else if (TeamForgeColliderProperty.TryRead(row, out var local, out _) && !local.SameValue(row))
                {
                    Keep(local);
                    captured = true;
                }
            }
            if (captured) Save();
        }

        private static void ApplyHierarchyTopology(TeamForgeComponentMessage message, string json)
        {
            if (!TeamForgeConnectionService.PrimitiveTemplateSyncAvailable || _structureVersion != 1 ||
                !string.IsNullOrEmpty(message.requestId) || message.structureVersion != 1 ||
                message.structureRevision < 1 || message.structureRevision > message.serverRevision)
            {
                PauseRequests("Shared primitive topology response lacks the current structure capability or revision.");
                return;
            }
            if (message.serverRevision < _revision ||
                (message.serverRevision == _revision && message.snapshotHash == _snapshotHash)) return;
            if (message.serverRevision == _revision ||
                !TeamForgeHierarchySyncService.IsAuthoritativelyApplied(message.sceneId, message.serverRevision, message.structureRevision))
            {
                PauseRequests("Shared primitive topology arrived without the matching applied Hierarchy revision. Reconnect to recover the shared Scene.");
                return;
            }
            if (ApplyStructureSnapshot(message, json, false))
                TeamForgeHierarchySyncService.CompleteNativeSurface(message.sceneId, message.serverRevision, message.epoch);
        }

        private static void ObserveMissingStructureTarget(TeamForgeColliderProperty target, string detail)
        {
            if (Catalog.TryGetValue(target.ComponentId, out var row) &&
                !StructureRecovery.Exists(item => item.kind == "remove_component" && item.componentId == row.componentId) &&
                StructureRecovery.Count < 256)
                StructureRecovery.Add(new SavedStructureIntent
                { operationId = "local-" + Guid.NewGuid().ToString("N"), kind = "remove_component", sceneId = row.sceneId,
                    objectId = row.objectId, componentId = row.componentId, typeName = row.typeName, epoch = _epoch,
                    expectedComponentRevision = ComponentRevision(row), compensatesOperationId = string.Empty });
            _ready = false;
            Save(); SetStatus("A local Component disappeared. Its removal intent is preserved for review; recovering current shared topology. " + detail);
            RequestSnapshot();
        }

        private static void TickPendingStructure(double now)
        {
            if (_structurePending == null || now - _structurePending.SentAt <= 3) return;
            if (_structurePending.Attempts >= MaximumSendAttempts)
            { PauseRequests("Component acceptance was not confirmed after three send attempts."); return; }
            if (!TeamForgeConnectionService.SendComponentJson(_structurePending.Json, "Retry exact Component operation"))
            { PauseRequests("The Component operation retry could not be sent."); return; }
            _structurePending.Attempts++; _structurePending.SentAt = now;
        }
        private static SavedStructureIntent RecoveryIntent(PendingStructure pending)
        {
            var intent = pending.Intent;
            return new SavedStructureIntent
            {
                operationId = intent.operationId, kind = intent.kind, sceneId = intent.sceneId, objectId = intent.objectId,
                componentId = intent.componentId, typeName = intent.typeName, epoch = intent.epoch,
                compensatesOperationId = intent.compensatesOperationId, expectedComponentRevision = intent.expectedComponentRevision,
                historyDirection = pending.HistoryDirection, inspectorAddition = pending.Addition != null,
            };
        }
        private static void PreservePendingStructure()
        {
            if (_structurePending == null) return;
            var intent = RecoveryIntent(_structurePending);
            if (StructureRecovery.Exists(row => row.operationId == intent.operationId)) return;
            if (StructureRecovery.Count < 256) StructureRecovery.Add(intent);
        }
        private static SavedStructureIntent[] StructureRecoveryForSave()
        {
            var result = new List<SavedStructureIntent>(StructureRecovery);
            if (_structurePending != null && !result.Exists(row => row.operationId == _structurePending.Intent.operationId))
                result.Add(RecoveryIntent(_structurePending));
            return result.ToArray();
        }

        internal static string StructureRecoverySummary()
        {
            var text = new System.Text.StringBuilder();
            foreach (var intent in StructureRecovery)
            {
                text.Append(intent.kind).Append(" · ").Append(intent.typeName).Append(" · ").Append(intent.componentId);
                if (!string.IsNullOrEmpty(intent.compensatesOperationId))
                    text.Append(" · conditional inverse at revision ").Append(intent.expectedComponentRevision);
                text.Append('\n');
            }
            return text.ToString();
        }
        internal static bool ResubmitStructureRecovery(out string error)
        {
            error = string.Empty;
            if (!StructureReady || Pending || StructureRecovery.Count == 0)
            { error = "Join and review the current shared Scene before resubmitting a Component intent."; return false; }
            var intent = StructureRecovery[0];
            var row = new TeamForgeColliderComponentCatalogRow
            { sceneId = intent.sceneId, objectId = intent.objectId, componentId = intent.componentId, typeName = intent.typeName };
            if (intent.inspectorAddition || TeamForgeColliderComponentBindings.IsProposed(intent.componentId))
            {
                if (!RetryInspectorAddition(intent, row, out error)) return false;
            }
            else if (!string.IsNullOrEmpty(intent.compensatesOperationId))
            {
                // Recovering an Undo/Redo may never become an ordinary Add or
                // a current-version Delete. Preserve its exact server proof.
                if (intent.epoch != _epoch)
                { error = "This conditional inverse belongs to an earlier server epoch. Export or discard it; it cannot be safely retried here."; SetStatus(error); return false; }
                var conditionHolds = intent.kind == "add_component"
                    ? Tombstones.TryGetValue(intent.componentId, out var deleted) && SameComponent(row, deleted) && deleted.serverRevision == intent.expectedComponentRevision
                    : Catalog.TryGetValue(intent.componentId, out var active) && SameComponent(row, active) && ComponentRevision(active) == intent.expectedComponentRevision;
                if (!conditionHolds)
                { error = "The original conditional inverse no longer matches the shared Component revision. Its intent remains available for export or explicit discard."; SetStatus(error); return false; }
                // A domain reload may have retired the local history stack. The
                // server condition still applies; never pop an unrelated entry.
                var history = intent.historyDirection == 1 ? Redoable : Undoable;
                var direction = history.Count > 0 && history[history.Count - 1].OperationId == intent.compensatesOperationId
                    ? intent.historyDirection : 0;
                if (!SendStructure(intent.kind, row, intent.expectedComponentRevision, intent.compensatesOperationId, direction, out error)) return false;
            }
            else if (intent.kind == "remove_component")
            {
                if (!Catalog.TryGetValue(intent.componentId, out var current))
                { StructureRecovery.RemoveAt(0); Save(); SetStatus("The intended Component is already absent from shared state."); return true; }
                if (!SendStructure(intent.kind, current, ComponentRevision(current), string.Empty, 0, out error)) return false;
            }
            else
            {
                // A review action is a new operation, never a replay with a new
                // before-image or reuse of a deleted logical identity.
                row.componentId = "tf:c:" + Guid.NewGuid().ToString("N");
                if (!SendStructure("add_component", row, 0, string.Empty, 0, out error)) return false;
            }
            StructureRecovery.RemoveAt(0); Save(); return true;
        }

        private static void HandleStructureRejection(TeamForgeComponentMessage message)
        {
            if (_structurePending?.Addition is { Reviewed: false } && message.epoch == _epoch)
            {
                TeamForgeColliderComponentBindings.ReleaseProposal(_structurePending.Intent.componentId);
                StructureRecovery.RemoveAll(intent => intent.operationId == _structurePending.Intent.operationId);
                _structurePending = null; _ready = false;
                Save(); SetStatus("The server rejected the Inspector addition. Your Collider stays local. " + message.error);
                RequestSnapshot(); return;
            }
            PreservePendingStructure(); _structurePending = null; _ready = false;
            if (message.epoch != _epoch || message.error == "component_sync_not_negotiated")
            { PauseRequests("Shared Component operation rejected: " + message.error + "."); return; }
            Save(); SetStatus("Shared Component operation rejected: " + message.error + ". Intent preserved; requesting current state once.");
            RequestSnapshot();
        }

        private static void ApplyStructureOperation(TeamForgeComponentMessage message, string json)
        {
            var pending = _structurePending != null && _structurePending.Intent.operationId == message.operationId
                ? _structurePending : null;
            if (string.IsNullOrEmpty(message.operationId) ||
                (message.kind != "add_component" && message.kind != "remove_component") ||
                message.operationRevision < 1 || message.operationRevision > message.serverRevision ||
                (pending != null && (message.requestId != pending.Intent.requestId ||
                    message.userId != TeamForgeConnectionService.Settings.UserId.Trim() ||
                    message.kind != pending.Intent.kind || message.componentId != pending.Intent.componentId ||
                    message.objectId != pending.Intent.objectId || message.typeName != pending.Intent.typeName)))
            { PauseRequests("Component acknowledgement did not match the exact operation."); return; }
            // An already accepted receipt is not a new write. In particular,
            // an exact duplicate must not move a newer unsent Inspector value
            // into recovery or overwrite it before the observer can send it.
            if (ReceivedOperations.Contains(message.operationId) && message.epoch == _epoch &&
                (message.serverRevision < _revision ||
                 (message.serverRevision == _revision && message.snapshotHash == _snapshotHash))) return;
            if (_structureVersion == 1 && message.epoch == _epoch && message.serverRevision == _revision &&
                !string.IsNullOrEmpty(_snapshotHash) && message.snapshotHash != _snapshotHash)
            { PauseRequests("A Component receipt conflicts with an already accepted snapshot revision."); return; }
            if (message.serverRevision < _revision)
            {
                PreservePendingStructure(); _structurePending = null; _ready = false; RequestSnapshot(); return;
            }
            // Only this exact broadcast route can carry unrelated live edits.
            // Hierarchy topology and requested refreshes also reconcile whole catalogs.
            var broadcast = pending == null && message.type == "component_structure_applied" &&
                string.IsNullOrEmpty(message.requestId) && !message.replayed &&
                message.operationRevision == message.serverRevision && message.structureRevision == message.serverRevision &&
                message.currentServerRevision == message.serverRevision && message.baseRevision == message.serverRevision - 1;
            if (pending?.NativeRemoval is { } removed && (removed.Native != null ||
                TeamForgeColliderComponentBindings.TryResolveForRemoval(removed.Row, out _, out _)))
            { PauseRequests("This Collider was restored locally while removal was awaiting confirmation. Review the local copy."); return; }
            if (!ReconcileStructureSnapshot(message, json, false, broadcast)) return;
            if (pending == null || ReceivedOperations.Contains(message.operationId)) return;
            _structurePending = null;
            var history = new OwnOperation
            {
                OperationId = message.operationId, StructureKind = message.kind,
                StructureOperationRevision = message.operationRevision,
                Component = new TeamForgeColliderComponentCatalogRow
                { sceneId = message.sceneId, objectId = message.objectId, componentId = message.componentId,
                    typeName = message.typeName, serverRevision = message.operationRevision },
            };
            if (pending.HistoryDirection == -1)
            { if (Undoable.Count > 0) Undoable.RemoveAt(Undoable.Count - 1); Redoable.Add(history); }
            else if (pending.HistoryDirection == 1)
            { if (Redoable.Count > 0) Redoable.RemoveAt(Redoable.Count - 1); Undoable.Add(history); }
            else { Undoable.Add(history); Redoable.Clear(); }
            if (Undoable.Count > 256) Undoable.RemoveAt(0);
            if (ReceivedOperations.Count >= 4096) ReceivedOperations.Clear();
            ReceivedOperations.Add(message.operationId);
            StructureRecovery.RemoveAll(item => item.operationId == message.operationId);
            ObserveRemovalTargets();
            Save(); RaiseChanged();
        }

        private static bool ApplyStructureSnapshot(TeamForgeComponentMessage message, string json, bool requested) =>
            ReconcileStructureSnapshot(message, json, requested, false);

        private static bool ReconcileStructureSnapshot(TeamForgeComponentMessage message, string json, bool requested, bool broadcast)
        {
            if (!TeamForgeConnectionService.ComponentStructureSyncAvailable || message.structureVersion != 1 ||
                (requested && message.requestId != _snapshotRequest) || !Guid.TryParse(message.epoch, out var epoch) ||
                epoch.ToString("D") != message.epoch ||
                (TeamForgeConnectionService.DurableSessionRecoveryAvailable && message.epoch != TeamForgeConnectionService.AuthorityEpoch) ||
                message.sceneId != _sceneId || message.serverRevision < 0 ||
                message.structureRevision < 0 || message.structureRevision > message.serverRevision ||
                (!_awaitingJoinSnapshot && (message.epoch != _epoch || message.serverRevision < _revision)) ||
                (_structureVersion == 1 && message.epoch == _epoch &&
                    (message.serverRevision < _revision || message.structureRevision < _structureRevision)) ||
                !Hash(message.snapshotHash) || !SourceMatches(message.source) ||
                message.source.sceneFileSha256 != _source.sceneFileSha256 || message.source.sceneMetaSha256 != _source.sceneMetaSha256 ||
                !TeamForgeColliderProperty.TryParseRows(json, out var rows, out var error) ||
                !TeamForgeColliderPropertyWire.TryParseCatalog(json, "components", 512, out var components, out error) ||
                !TeamForgeColliderPropertyWire.TryParseCatalog(json, "tombstones", 4096, out var tombstones, out error) ||
                !ValidCatalog(message, components, tombstones, rows))
            { PauseRequests("Component snapshot refused: complete source, epoch, identity and catalog are required."); return false; }
            if (TeamForgeColliderSnapshotDigest.ComputeV2(message.source, message.epoch, message.sceneId,
                message.serverRevision, message.structureRevision, components, tombstones, rows) != message.snapshotHash)
            { PauseRequests("Component snapshot digest mismatch. No local topology or values changed."); return false; }

            if (CompensateUndoneAddition(message, components, rows)) return false;

            // Capture local intent under the PREVIOUS verified context. Switching
            // epoch/bindings cannot be allowed to erase a pending before-image.
            var livePeer = broadcast && StructureReady && !Pending && !_awaitingJoinSnapshot &&
                string.IsNullOrEmpty(_snapshotRequest) && message.epoch == _epoch && CurrentContext();
            // Peer broadcasts have no own-ACK history. A fully validated,
            // already-current copy must not consume a subsequent local edit.
            if (livePeer && message.serverRevision == _revision && message.snapshotHash == _snapshotHash) return true;
            var ordinary = livePeer && message.baseRevision == _revision && message.structureRevision > _structureRevision &&
                Recovery.Count == 0 && StructureRecovery.Count == 0 && !string.IsNullOrEmpty(message.objectId);
            if (_sibling != null && (!requested || !_sibling.MatchingSnapshot(message))) _sibling = null;
            CaptureUnconfirmedChanges(); PreservePendingLocal();
            var sibling = _sibling;
            var held = sibling?.Captured();
            // Unsent values stay in recovery until the entire transaction
            // commits. Only the same live, independently leased Component
            // can continue through the ordinary observer after that.
            Dictionary<string, (TeamForgeColliderProperty Row, EntityId Target, TeamForgeLockRecord Lease)> unsent = null;
            if (ordinary && Recovery.Count != 0)
            {
                unsent = new Dictionary<string, (TeamForgeColliderProperty Row, EntityId Target, TeamForgeLockRecord Lease)>();
                var unchanged = new HashSet<string>(StringComparer.Ordinal);
                foreach (var current in components)
                    if (Catalog.TryGetValue(current.componentId, out var prior) && SameComponent(current, prior) &&
                        current.serverRevision == prior.serverRevision) unchanged.Add(current.componentId);
                foreach (var item in Recovery.Values)
                    if (item.ObjectId != message.objectId && unchanged.Contains(item.ComponentId) &&
                        TeamForgeAuthorityView.Current.Locks.TryGet(item.SceneId, item.ObjectId, out var lease) &&
                        lease.ownerConnectionId == _joinedConnection &&
                        TeamForgeColliderComponentBindings.TryResolve(item.SceneId, item.ObjectId, item.ComponentId,
                            item.TypeName, out var target, out _))
                        unsent.Add(item.Key, (item, target.GetEntityId(), lease));
            }
            bool SameLiveEdit(TeamForgeColliderProperty local) =>
                unsent != null && unsent.TryGetValue(local.Key, out var edit) && local.SameValue(edit.Row) &&
                Recovery.TryGetValue(local.Key, out var saved) && saved == edit.Row &&
                TeamForgeAuthorityView.Current.Locks.TryGet(local.SceneId, local.ObjectId, out var lease) &&
                lease == edit.Lease && lease.ownerConnectionId == _joinedConnection &&
                TeamForgeColliderComponentBindings.TryResolve(local.SceneId, local.ObjectId, local.ComponentId,
                    local.TypeName, out var target, out _) && target.GetEntityId() == edit.Target;
            List<TeamForgeColliderProperty> retained = null;
            if (!requested && (_structurePending == null || _structurePending.Intent.operationId != message.operationId))
                PreservePendingStructure();
            var contextReady = TeamForgeConnectionService.DurableSessionRecoveryAvailable
                ? TeamForgeColliderComponentBindings.SetDurableContext(_stateProjectId, _stateSessionId, message.source.projectUuid,
                    _sceneId, message.epoch, TeamForgeConnectionService.DurableSessionId, out error)
                : TeamForgeColliderComponentBindings.SetContext(_stateProjectId, _stateSessionId, message.source.projectUuid,
                    _sceneId, message.epoch, out error);
            if (contextReady)
                foreach (var intent in StructureRecovery)
                    if (intent.inspectorAddition && components.Exists(row => row.componentId == intent.componentId) &&
                        !TeamForgeColliderComponentBindings.TryResolve(intent.sceneId, intent.objectId, intent.componentId,
                            intent.typeName, out _, out _) && !TeamForgeColliderComponentBindings.IsProposed(intent.componentId))
                    { PauseRequests("The original Inspector addition lost its local identity. No duplicate was created."); return false; }
            if (!contextReady ||
                !TeamForgeColliderTopologyTransaction.TryPrepare(components, tombstones, rows,
                    new List<TeamForgeColliderProperty>(Authoritative.Values), out var plan, out error))
            { PauseRequests("Component reconciliation preflight refused: " + error); ReportStructureConflict(message); return false; }

            var changed = new List<TeamForgeColliderProperty>();
            var beforeValues = new List<TeamForgeColliderProperty>();
            var applied = plan.Apply(out error);
            if (applied)
                foreach (var incoming in rows)
                {
                    if (!TeamForgeColliderProperty.TryRead(incoming, out var local, out error)) { applied = false; break; }
                    // The server initializes new rows with contract defaults.
                    // Retain Unity's fitted values and any edits made in flight.
                    // A newer peer value is a conflict, never a fresh local edit.
                    if (TeamForgeColliderComponentBindings.IsProposed(incoming.ComponentId) &&
                        !Authoritative.ContainsKey(incoming.Key))
                    {
                        if (!local.SameValue(incoming) &&
                            (incoming.Revision != components.Find(row => row.componentId == incoming.ComponentId).serverRevision ||
                             !TeamForgeAuthorityView.Current.Locks.TryGet(incoming.SceneId, incoming.ObjectId, out var lease) ||
                             lease.ownerConnectionId != _joinedConnection))
                            Keep(local);
                        continue;
                    }
                    if (Authoritative.TryGetValue(incoming.Key, out var previous) &&
                        !local.SameValue(previous) && !local.SameValue(incoming))
                    {
                        // A replaced or revived catalog entry must have a
                        // newer property revision (ValidCatalog). Do not
                        // merge changes to the same authoritative field.
                        if (held != null && previous == sibling.Sent.Before && incoming.Revision == previous.Revision &&
                            incoming.SameValue(previous) && sibling.Unchanged(held, local)) continue;
                        if (incoming.Revision == previous.Revision && incoming.SameValue(previous) && SameLiveEdit(local))
                        {
                            retained ??= new List<TeamForgeColliderProperty>();
                            retained.Add(local);
                            continue;
                        }
                        KeepObservedChange(local);
                    }
                    if (local.SameValue(incoming)) continue;
                    if (!TeamForgeColliderProperty.TryApply(local, incoming, out error)) { applied = false; break; }
                    changed.Add(incoming); beforeValues.Add(local);
                }
            if (!applied || !plan.Commit(out error))
            {
                var rollbackFailures = 0;
                for (var index = changed.Count - 1; index >= 0; index--)
                    if (!TeamForgeColliderProperty.TryApply(changed[index], beforeValues[index], out _)) rollbackFailures++;
                if (!plan.Rollback(out var rollbackError)) rollbackFailures++;
                PauseRequests("Component apply conflict: " + error + ". Rollback failures: " + rollbackFailures +
                    (rollbackFailures > 0 ? ". " + rollbackError : string.Empty));
                EditorApplyStatus = "Server state was not fully applied in this Editor; local recovery was preserved.";
                ReportStructureConflict(message); return false;
            }

            var changedEpoch = _epoch != message.epoch;
            if (changedEpoch) { Undoable.Clear(); Redoable.Clear(); ReceivedOperations.Clear(); }
            Catalog.Clear(); Tombstones.Clear();
            foreach (var component in components) Catalog.Add(component.componentId, component.Copy());
            foreach (var deleted in tombstones) Tombstones.Add(deleted.componentId, deleted.Copy());
            Authoritative.Clear(); RowOrder.Clear();
            foreach (var row in rows)
            {
                Authoritative.Add(row.Key, row); RowOrder.Add(row.Key);
                if (Recovery.TryGetValue(row.Key, out var recovered) && recovered.SameValue(row)) Recovery.Remove(row.Key);
            }
            _reopenedInbox = null;
            _source = message.source; _epoch = message.epoch; _structureVersion = 1;
            _durableSessionId = TeamForgeConnectionService.DurableSessionRecoveryAvailable ? TeamForgeConnectionService.DurableSessionId : string.Empty;
            _structureRevision = message.structureRevision; _revision = message.serverRevision; _snapshotHash = message.snapshotHash;
            _awaitingJoinSnapshot = false; _snapshotRequest = string.Empty; _requestDeadline = 0;
            _manualRetryRequired = false; _rejoinRequested = false; _joinRetries = 0; _ready = true; _pending = null;
            if (requested) _structurePending = null;
            StructureRecovery.RemoveAll(intent => intent.sceneId == _sceneId &&
                (intent.kind == "add_component" ? Catalog.ContainsKey(intent.componentId)
                    : !Catalog.ContainsKey(intent.componentId) && Tombstones.ContainsKey(intent.componentId)));
            TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
            EditorApplyStatus = "Component catalog and properties applied in this Editor at revision " + _revision + ".";
            Report("applied");
            var savedCheckpoint = SaveColliderCheckpoint(out var persisted);
            // Keep the checkpoint until the next normal send, and never
            // transfer ownership if the transaction or live identity changed.
            if (savedCheckpoint && persisted && retained != null && !Pending && CurrentContext())
                foreach (var item in retained)
                    if (TeamForgeColliderProperty.TryRead(item, out var actual, out _) && SameLiveEdit(actual))
                        Recovery.Remove(item.Key);
            if (held != null && savedCheckpoint && persisted && !Pending && CurrentContext() &&
                Authoritative.TryGetValue(held.Key, out var fresh) && fresh.Revision == sibling.Sent.Before.Revision &&
                fresh.SameValue(sibling.Sent.Before) && TeamForgeColliderProperty.TryRead(fresh, out var actualNow, out _) &&
                sibling.Unchanged(held, actualNow))
            {
                // Do not remove Recovery. Its presence also prevents a second
                // continuation. Only the actual new ACK can create history.
                _sibling = null;
                if (Send(fresh, actualNow, string.Empty, 0)) return true;
            }
            _sibling = null;
            SetStatus("Shared Collider structure ready · " + Catalog.Count + " Components. Local recovery remains explicit.");
            return true;
        }

        [Serializable] private sealed class ExportedStructureIntents { public SavedStructureIntent[] intents; }
        private static void ReportStructureConflict(TeamForgeComponentMessage message)
        {
            var report = new TeamForgeComponentApplyReport
            {
                type = "component_apply_report", protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"), sceneId = _sceneId, epoch = message.epoch,
                serverRevision = message.serverRevision, snapshotHash = message.snapshotHash, status = "conflict",
            };
            _reportRequest = report.requestId; _reportedRevision = report.serverRevision; _reportedEpoch = report.epoch;
            TeamForgeConnectionService.SendComponentJson(JsonUtility.ToJson(report), "Collider topology apply conflict report");
            ReportStatus = "Editor reported a topology apply conflict at revision " + report.serverRevision + "; shared commit and disk save remain separate.";
        }
        private static void HandleApplyReportAck(TeamForgeComponentMessage message)
        {
            if (message.requestId != _reportRequest || message.serverRevision != _reportedRevision ||
                message.epoch != _reportedEpoch || message.status != "editor_report_recorded") return;
            _reportRequest = string.Empty;
            ReportStatus = "Server received Editor apply report at revision " + message.serverRevision + ". Disk save is separate.";
            RaiseChanged();
        }

        private static bool ValidCatalog(TeamForgeComponentMessage message,
            List<TeamForgeColliderComponentCatalogRow> components, List<TeamForgeColliderComponentCatalogRow> tombstones,
            List<TeamForgeColliderProperty> rows)
        {
            if (components.Count > TeamForgeColliderContract.MaximumColliders || tombstones.Count > 4096) return false;
            var expectedProperties = 0;
            foreach (var row in components) expectedProperties += TeamForgeColliderContract.PropertyCount(row?.typeName);
            if (rows.Count != expectedProperties) return false;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var active = new Dictionary<string, TeamForgeColliderComponentCatalogRow>(StringComparer.Ordinal);
            foreach (var list in new[] { components, tombstones })
            {
                string prior = null;
                foreach (var row in list)
                {
                    if (row == null || !row.IsValid || row.sceneId != message.sceneId || row.serverRevision > message.structureRevision ||
                        (row.typeName == TeamForgeColliderContract.Capsule && !TeamForgeConnectionService.ExtendedColliderAvailable) ||
                        !ids.Add(row.componentId) || (prior != null && string.CompareOrdinal(prior, row.componentId) >= 0)) return false;
                    prior = row.componentId;
                }
            }
            foreach (var row in components) active.Add(row.componentId, row);
            if (_structureVersion == 1 && message.epoch == _epoch)
            {
                var deleted = new Dictionary<string, TeamForgeColliderComponentCatalogRow>(StringComparer.Ordinal);
                foreach (var row in tombstones) deleted.Add(row.componentId, row);
                foreach (var old in Catalog.Values)
                {
                    if (active.TryGetValue(old.componentId, out var stillActive))
                    {
                        if (!SameComponent(old, stillActive) || stillActive.serverRevision < old.serverRevision) return false;
                    }
                    else if (!deleted.TryGetValue(old.componentId, out var removed) || !SameComponent(old, removed) ||
                        removed.serverRevision <= ComponentRevision(old)) return false;
                }
                foreach (var old in Tombstones.Values)
                {
                    if (deleted.TryGetValue(old.componentId, out var stillDeleted))
                    {
                        if (!SameComponent(old, stillDeleted) || stillDeleted.serverRevision < old.serverRevision) return false;
                    }
                    else if (!active.TryGetValue(old.componentId, out var restored) || !SameComponent(old, restored) ||
                        restored.serverRevision <= old.serverRevision) return false;
                }
            }
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (!row.IsValid || row.SceneId != message.sceneId || row.Revision > message.serverRevision || !keys.Add(row.Key) ||
                    !active.TryGetValue(row.ComponentId, out var target) || row.ObjectId != target.objectId || row.TypeName != target.typeName ||
                    row.Revision < target.serverRevision) return false;
                counts[row.ComponentId] = counts.TryGetValue(row.ComponentId, out var count) ? count + 1 : 1;
            }
            foreach (var component in components)
                if (!counts.TryGetValue(component.componentId, out var count) ||
                    count != TeamForgeColliderContract.PropertyCount(component.typeName)) return false;
            return true;
        }

        private static string ComputeCurrentSnapshotDigest(TeamForgeComponentMessage message, IReadOnlyList<TeamForgeColliderProperty> rows) =>
            _structureVersion == 1
                ? TeamForgeColliderSnapshotDigest.ComputeV2(_source, message.epoch, message.sceneId,
                    message.serverRevision, _structureRevision, CopyCatalog(Catalog), CopyCatalog(Tombstones), rows)
                : TeamForgeColliderSnapshotDigest.Compute(_source, message.epoch, message.sceneId, message.serverRevision, rows);

        private static void OnSceneSaved(UnityEngine.SceneManagement.Scene scene)
        {
            _admissionEpoch++;
            if (scene.path != _scenePath || _source == null) { RaiseChanged(); return; }
            if (_structureVersion == 1 &&
                !TeamForgeColliderComponentBindings.RefreshSavedBindings(out var error))
            { EditorApplyStatus = "Local Component identity checkpoint failed: " + error + ". Keep this Editor open and repair the checkpoint before reload."; }
            Save(); RaiseChanged();
        }
        private static void ClearStructureState()
        {
            Catalog.Clear(); Tombstones.Clear(); StructureRecovery.Clear();
            _structurePending = null; _structureVersion = 0; _structureRevision = 0;
        }
        private static void RestoreStructureState(SavedState saved)
        {
            if (saved.structureVersion == 0) return;
            if (saved.structureVersion != 1 || saved.structureRevision < 0 || saved.components == null ||
                saved.tombstones == null || saved.components.Length > 512 || saved.tombstones.Length > 4096 ||
                (saved.structureRecovery != null && saved.structureRecovery.Length > 256))
                throw new InvalidOperationException("Invalid local Component structure checkpoint.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var list in new[] { saved.components, saved.tombstones })
                foreach (var row in list)
                    if (row == null || !row.IsValid || row.sceneId != saved.sceneId || !ids.Add(row.componentId))
                        throw new InvalidOperationException("Invalid local Component catalog.");
            foreach (var row in saved.components) Catalog.Add(row.componentId, row.Copy());
            foreach (var row in saved.tombstones) Tombstones.Add(row.componentId, row.Copy());
            if (saved.structureRecovery != null)
                foreach (var intent in saved.structureRecovery)
                    if (intent != null && intent.sceneId == saved.sceneId &&
                        (intent.kind == "add_component" || intent.kind == "remove_component") &&
                        intent.expectedComponentRevision >= 0 && intent.expectedComponentRevision <= 9007199254740991L &&
                        intent.historyDirection >= -1 && intent.historyDirection <= 1 &&
                        (string.IsNullOrEmpty(intent.compensatesOperationId) ||
                            (intent.compensatesOperationId.Length <= 128 && intent.compensatesOperationId.Trim() == intent.compensatesOperationId &&
                             Guid.TryParse(intent.epoch, out var intentEpoch) && intentEpoch.ToString("D") == intent.epoch)) &&
                        new TeamForgeColliderComponentCatalogRow { sceneId = intent.sceneId, objectId = intent.objectId,
                            componentId = intent.componentId, typeName = intent.typeName }.IsValid)
                        StructureRecovery.Add(intent);
            _structureVersion = 1; _structureRevision = saved.structureRevision;
            // The checkpoint describes identity, never live authority. Bindings
            // are activated only after a fresh source-bound server snapshot.
        }
    }
}
