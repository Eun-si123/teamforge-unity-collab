using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    internal static partial class TeamForgeColliderSyncService
    {
        // Unity's structure event identifies the owner, not the removed
        // Component. A missing binding alone cannot authorize a deletion.
        private sealed class RemovalWitness
        {
            internal GameObject Owner;
            internal Component[] Parts;
            internal string ObjectId, Connection, Context;
            internal TeamForgeLockRecord Lease;
            internal long Structure, Revision;
            internal bool AwaitingEvent;
            internal readonly List<RemovalTarget> Targets = new();
        }

        private sealed class RemovalTarget
        {
            internal TeamForgeColliderComponentCatalogRow Row;
            internal Collider Native;
            internal long Revision;
            internal string Image;
            internal float Offset;
            internal bool Enabled;
        }

        private static RemovalWitness _removalWitness;

        // A property poll can precede Unity's queued structure event. Allow
        // one observation interval for that event, then use normal recovery.
        private static bool AwaitRemovalEvent(TeamForgeColliderProperty field)
        {
            var watch = _removalWitness;
            if (watch == null || watch.AwaitingEvent ||
                !watch.Targets.Exists(item => item.Row.componentId == field.ComponentId && item.Native == null))
                return false;
            watch.AwaitingEvent = true;
            return true;
        }

        // Called after a clean observation or a completed transaction. Never
        // snapshot unsent edits as an approved removal before-image.
        private static void ObserveRemovalTargets()
        {
            var prior = _removalWitness;
            _removalWitness = null;
            var owner = Selection.activeGameObject;
            if (!StructureReady || SharesWithOtherComponents || Pending || owner == null || owner.scene.path != _scenePath ||
                !TeamForgeObjectIdentity.TryGetCollaborativeObjectId(owner, out var id) ||
                !TeamForgeAuthorityView.Current.Locks.TryGet(_sceneId, id, out var lease) ||
                lease.ownerConnectionId != _joinedConnection) return;
            if (prior != null && prior.Owner == owner && prior.Lease == lease &&
                prior.Connection == _joinedConnection && prior.ObjectId == id && prior.Revision == _revision &&
                prior.Context == TeamForgeColliderComponentBindings.ContextIdentity)
            { _removalWitness = prior; return; }
            var watch = new RemovalWitness
            {
                Owner = owner, Parts = owner.GetComponents<Component>(), ObjectId = id, Lease = lease,
                Connection = _joinedConnection, Context = TeamForgeColliderComponentBindings.ContextIdentity,
                Structure = _structureRevision, Revision = _revision,
            };
            var revisions = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var field in Authoritative.Values)
            {
                if (field.ObjectId != id) continue;
                revisions.TryGetValue(field.ComponentId, out var version);
                if (version < 0) continue;
                revisions[field.ComponentId] = Recovery.ContainsKey(field.Key) ||
                    !TeamForgeColliderProperty.TryRead(field, out var actual, out _) || !actual.SameValue(field)
                    ? -1 : Math.Max(version, field.Revision);
            }
            var characters = 0;
            foreach (var row in Catalog.Values)
            {
                if (row.objectId != id || !TeamForgeColliderComponentBindings.TryResolve(row.sceneId, id,
                    row.componentId, row.typeName, out var native, out _) || !(native is Collider target)) continue;
                if (!revisions.TryGetValue(row.componentId, out var revision) || revision < 0) continue;
                var image = EditorJsonUtility.ToJson(target);
                if (image.Length > TeamForgeColliderTopologyTransaction.MaximumLocalBeforeImage) continue;
                characters += image.Length;
                if (characters > TeamForgeColliderTopologyTransaction.MaximumArchiveCharacters) return;
                watch.Targets.Add(new RemovalTarget { Row = row, Native = target, Revision = revision,
                    Image = image, Offset = target.contactOffset, Enabled = target.enabled });
            }
            _removalWitness = watch;
        }

        private static void OnInspectorStructureChange(ref ObjectChangeEventStream stream)
        {
            var watch = _removalWitness;
            if (watch == null || watch.Owner == null) return;
            var changes = 0;
            for (var i = 0; i < stream.length; i++)
            {
                if (stream.GetEventType(i) == ObjectChangeKind.ChangeGameObjectOrComponentProperties)
                {
                    stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var edit);
#if UNITY_6000_6_OR_NEWER
                    var changed = Resources.EntityIdToObject(edit.entityId);
#else
                    var changed = EditorUtility.InstanceIDToObject(edit.instanceId);
#endif
                    if (changed is Collider collider && collider != null && collider.gameObject == watch.Owner)
                        _removalWitness = null;
                    continue;
                }
                if (stream.GetEventType(i) != ObjectChangeKind.ChangeGameObjectStructure) continue;
                stream.GetChangeGameObjectStructureEvent(i, out var change);
#if UNITY_6000_6_OR_NEWER
                if (change.entityId == watch.Owner.GetEntityId()) changes++;
#else
                if (EditorUtility.InstanceIDToObject(change.instanceId) == watch.Owner) changes++;
#endif
            }
            if (changes == 0 || _removalWitness == null) return;
            _removalWitness = null;
            if (changes != 1 || !StructureReady || SharesWithOtherComponents || Pending || TeamForgeRemoteApplyScope.IsActive ||
                !CurrentContext() || watch.Connection != _joinedConnection || watch.Structure != _structureRevision ||
                watch.Context != TeamForgeColliderComponentBindings.ContextIdentity ||
                !TeamForgeAuthorityView.Current.Locks.TryGet(_sceneId, watch.ObjectId, out var lease) ||
                lease != watch.Lease || lease.ownerConnectionId != _joinedConnection ||
                !TeamForgeColliderComponentBindings.TryResolveOwner(_sceneId, watch.ObjectId, out var owner, out _) ||
                owner != watch.Owner) return;

            var remaining = owner.GetComponents<Component>();
            if (remaining.Length != watch.Parts.Length - 1) return;
            Component missing = null;
            var index = 0;
            foreach (var part in watch.Parts)
            {
                if (part == null)
                {
                    if (!ReferenceEquals(missing, null) || ReferenceEquals(part, null)) return;
                    missing = part;
                }
                else if (index >= remaining.Length || remaining[index++] != part) return;
            }
            var removed = watch.Targets.Find(item => ReferenceEquals(item.Native, missing));
            if (removed == null || !Catalog.TryGetValue(removed.Row.componentId, out var row) || row != removed.Row ||
                ComponentRevision(row) != removed.Revision ||
                TeamForgeColliderComponentBindings.TryResolveForRemoval(row, out _, out _)) return;
            foreach (var draft in Recovery.Values) if (draft.ComponentId == row.componentId) return;
            TeamForgeColliderTopologyTransaction.RememberDeletedLocal(watch.Context, row, removed.Image,
                removed.Offset, removed.Enabled);
            if (!SendStructure("remove_component", row, removed.Revision, string.Empty, 0, out var error))
            { SetStatus("The Inspector removal needs review. " + error); return; }
            _structurePending.NativeRemoval = removed;
        }
    }
}
