using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    internal static partial class TeamForgeColliderSyncService
    {
        // Inspector additions already exist when the server receives the
        // request. Capture the actual creation event, never a difference
        // between a catalog and an inventory of possibly private siblings.
        private sealed class InspectorAddition
        {
            internal Collider Target;
            internal TeamForgeColliderComponentCatalogRow Row;
            internal string Connection, Context;
            internal TeamForgeLockRecord Lease;
            internal bool Undone, Reviewed;
        }

        private static readonly Queue<InspectorAddition> InspectorAdditions = new();

        private static void ObserveInspectorAddition(Component added)
        {
            if (!StructureReady || SharesWithOtherComponents || TeamForgeRemoteApplyScope.IsActive || Undo.isProcessing ||
                !(added is Collider collider) || collider == null || !CurrentContext()) return;
            var type = TeamForgeColliderContract.TypeNameOf(collider);
            var owner = collider.gameObject;
            if (type == null || owner.scene.path != _scenePath || PrefabUtility.IsPartOfAnyPrefab(owner) ||
                !TeamForgeObjectIdentity.TryGetCollaborativeObjectId(owner, out var id) ||
                !TeamForgeColliderComponentBindings.TryResolveOwner(_sceneId, id, out var resolved, out _) ||
                resolved != owner) return;
            if (!TeamForgeAuthorityView.Current.Locks.TryGet(_sceneId, id, out var lease) ||
                lease.ownerConnectionId != _joinedConnection)
            {
                SetStatus("The new Collider stays local because this Editor does not hold its GameObject lock.");
                return;
            }
            foreach (var item in InspectorAdditions) if (item.Target == collider) return;
            if (_structurePending?.Addition?.Target == collider) return;
            if (InspectorAdditions.Count >= TeamForgeColliderContract.MaximumColliders)
            { SetStatus("Pending Collider additions reached the Scene budget. This addition stays local."); return; }
            InspectorAdditions.Enqueue(new InspectorAddition
            {
                Target = collider, Connection = _joinedConnection, Lease = lease,
                Context = TeamForgeColliderComponentBindings.ContextIdentity,
                Row = new TeamForgeColliderComponentCatalogRow
                {
                    sceneId = _sceneId, objectId = id, typeName = type,
                    componentId = "tf:c:" + Guid.NewGuid().ToString("N"),
                },
            });
        }

        private static bool HasAdditionLease(InspectorAddition item) =>
            item.Connection == _joinedConnection && item.Context == TeamForgeColliderComponentBindings.ContextIdentity &&
            TeamForgeAuthorityView.Current.Locks.TryGet(item.Row.sceneId, item.Row.objectId, out var lease) &&
            lease == item.Lease && lease.ownerConnectionId == _joinedConnection;

        // The callback can run inside a native undo group. Wait for it to
        // settle and serialize writes with existing property/structure work.
        private static bool SubmitInspectorAddition()
        {
            while (InspectorAdditions.Count != 0)
            {
                var item = InspectorAdditions.Dequeue();
                if (item.Target == null) continue;
                if (!HasAdditionLease(item))
                { SetStatus("The Scene or lock changed. The new Collider remains local."); continue; }
                if (SendStructure("add_component", item.Row, 0, string.Empty, 0, out var error, item)) return true;
                SetStatus("The Inspector Collider remains local. " + error);
            }
            return false;
        }

        // Only the Recovery inbox can request a new operation after the
        // Coordinator did not receive the first one. Reuse the reserved ID,
        // never allocate a second identity for a still-live native instance.
        private static bool RetryInspectorAddition(SavedStructureIntent intent,
            TeamForgeColliderComponentCatalogRow row, out string error)
        {
            error = "Restore the original Inspector Collider and rejoin its shared Scene before retrying.";
            if (intent.kind != "add_component" || !string.IsNullOrEmpty(intent.compensatesOperationId) ||
                intent.expectedComponentRevision != 0 || Catalog.ContainsKey(row.componentId) ||
                Tombstones.ContainsKey(row.componentId) || !TeamForgeColliderComponentBindings.IsProposed(row.componentId) ||
                !TeamForgeColliderComponentBindings.TryResolveForRemoval(row, out var target, out _) ||
                !(target is Collider collider)) return false;
            TeamForgeAuthorityView.Current.Locks.TryGet(row.sceneId, row.objectId, out var lease);
            var addition = new InspectorAddition
            {
                Row = row, Target = collider, Connection = _joinedConnection, Reviewed = true, Lease = lease,
                Context = TeamForgeColliderComponentBindings.ContextIdentity,
            };
            return SendStructure("add_component", row, 0, string.Empty, 0, out error, addition);
        }

        // Undo may have destroyed the original while its add was in flight.
        // Only compensate the exact, fully validated own receipt under the
        // same lease. Never recreate the Collider to remove it again.
        private static bool CompensateUndoneAddition(TeamForgeComponentMessage message,
            List<TeamForgeColliderComponentCatalogRow> components, List<TeamForgeColliderProperty> rows)
        {
            var pending = _structurePending;
            var item = pending?.Addition;
            if (item == null || !item.Undone || item.Target != null ||
                message.type != "component_structure_applied" || message.operationId != pending.Intent.operationId)
                return false;
            var row = components.Find(candidate => SameComponent(candidate, item.Row));
            if (row == null || row.serverRevision != message.operationRevision || !CurrentContext() ||
                !HasAdditionLease(item) || !TeamForgeColliderComponentBindings.IsProposed(row.componentId) ||
                TeamForgeColliderComponentBindings.TryResolveForRemoval(row, out _, out _) ||
                rows.Exists(field => field.ComponentId == row.componentId && field.Revision != message.operationRevision))
            {
                PauseRequests("The Inspector addition changed before Undo was approved. Review the shared state.");
                return true;
            }
            TeamForgeAuthorityView.ObserveRevision(message.serverRevision);
            _structurePending = null;
            if (!SendStructure("remove_component", row, message.operationRevision, message.operationId, 0, out var error))
                PauseRequests("The shared addition was accepted but Undo needs review. " + error);
            return true;
        }
    }
}
