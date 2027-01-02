using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    public static partial class TeamForgeHierarchySyncService
    {
        private sealed class NativePrimitiveOrigin
        {
            internal string SceneId, ObjectId, Template, Epoch, OperationId;
            internal GameObject Owner;
            internal Collider NativeCollider;
            internal bool FittedCylinder;
            internal TeamForgeHierarchyState Before;
            internal bool Accepted;
        }

        // Volatile, single-operation provenance. This is never loaded from a
        // peer, disk or an object name and cannot establish server authority.
        private static NativePrimitiveOrigin _nativePrimitiveOrigin;
        // Ordinary Unity primitive creations that could not be shared. The
        // user's object stays exactly where it is; only the retry and the repeat
        // notice are bounded by what the authority already answered.
        private static readonly TeamForgeNativePrimitiveShareLedger _nativePrimitiveShares =
            new TeamForgeNativePrimitiveShareLedger();
        private static string _primitiveOperationJson;
        private static int _primitiveSendAttempts;
        private static double _primitiveSentAt;
        private static string _appliedPrimitiveScene;
        private static long _appliedPrimitiveRevision;
        private static bool _appliedPrimitiveReplay;
        private static long _appliedHierarchyRevision;

        [MenuItem("GameObject/TeamForge/Create Shared Cube", false, 10)]
        private static void CreateSharedCubeMenu(MenuCommand command) =>
            CreateSharedPrimitiveFromMenu(TeamForgePrimitiveTemplateRuntime.Cube, command, "Shared Cube");

        [MenuItem("GameObject/TeamForge/Create Shared Sphere", false, 10)]
        private static void CreateSharedSphereMenu(MenuCommand command) =>
            CreateSharedPrimitiveFromMenu(TeamForgePrimitiveTemplateRuntime.Sphere, command, "Shared Sphere");

        [MenuItem("GameObject/TeamForge/Create Shared Capsule", false, 10)]
        private static void CreateSharedCapsuleMenu(MenuCommand command) =>
            CreateSharedPrimitiveFromMenu(TeamForgePrimitiveTemplateRuntime.Capsule, command, "Shared Capsule");

        [MenuItem("GameObject/TeamForge/Create Shared Cylinder", false, 10)]
        private static void CreateSharedCylinderMenu(MenuCommand command) =>
            CreateSharedPrimitiveFromMenu(TeamForgePrimitiveTemplateRuntime.Cylinder, command, "Shared Cylinder");

        // Priority 10 groups these with Unity's own creation items, so they also
        // appear in the Hierarchy Create dropdown and right-click menu. Like
        // Unity's GameObject > 3D Object menu, a right-click creates under the
        // clicked object. Unity calls a context item once per
        // selected object; one shared primitive request is in flight at a time,
        // so only the active object's call creates and the others are ignored.
        private static void CreateSharedPrimitiveFromMenu(string template, MenuCommand command, string title)
        {
            var parent = command?.context as GameObject;
            if (parent != null && Selection.gameObjects.Length > 1 && parent != Selection.activeGameObject) return;
            if (!CreateSharedPrimitive(template, out var error, parent))
                EditorUtility.DisplayDialog(title, error, "OK");
        }

        // Explicit recovery for a primitive the user created through the normal
        // Unity menu that TeamForge preserved locally instead of sharing. It sends
        // the same signed M3 request as a fresh native creation and never rebuilds,
        // replaces or duplicates the local object or its Collider.
        [MenuItem("GameObject/TeamForge/Share Selected Local Primitive")]
        private static void ShareSelectedLocalPrimitiveMenu()
        {
            if (!ShareSelectedLocalPrimitive(out var error))
                EditorUtility.DisplayDialog("Share local primitive", error, "OK");
        }

        [MenuItem("GameObject/TeamForge/Delete Selected Shared Primitive")]
        private static void DeleteSharedPrimitiveMenu()
        {
            var target = Selection.activeGameObject;
            var offline = TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected;
            if (!offline && target != null && target.transform.childCount > 0 &&
                !EditorUtility.DisplayDialog("Delete shared subtree?", "Delete the selected shared primitive and its children in the shared Scene?", "Delete", "Cancel"))
                return;
            if (!DeleteSelectedSharedPrimitive(out var error))
                EditorUtility.DisplayDialog("Shared primitive", error, "OK");
            else if (offline)
                EditorUtility.DisplayDialog("Shared primitive", "The deletion is preserved. Review it in Window → TeamForge → Session Recovery after reconnecting.", "OK");
        }

        internal static bool CreateSharedPrimitive(string template, out string error, GameObject parent = null)
        {
            if (!TeamForgePrimitiveTemplateRuntime.IsTemplate(template))
            { error = "Choose a supported Cube, Sphere, Capsule, Cylinder, Plane or Quad template."; return false; }
            if (TeamForgeColliderSyncService.SharesWithOtherComponents)
            {
                error = string.Empty;
                TeamForgePrimitiveTemplateRuntime.CreateLikeUnity(template, parent);
                return true;
            }
            if (!TryPrimitiveContext(out var sceneId, out var epoch, out error)) return false;
            if (!TryGetSceneId(SceneManager.GetActiveScene(), out var activeId) || activeId != sceneId)
            { error = "Make the Scene with the shared Colliders the active Scene first."; return false; }
            if (!TryResolveSharedPrimitiveParent(sceneId, parent, out var parentObjectId, out error)) return false;
            var siblingCount = 0;
            foreach (var state in Authoritative.SceneSnapshot(sceneId))
                if (SameParent(state.ParentObjectId, parentObjectId)) siblingCount++;
            var created = new TeamForgeHierarchyState
            {
                SceneId = sceneId, ObjectId = "tf:" + Guid.NewGuid().ToString("N"),
                Name = TeamForgePrimitiveTemplateRuntime.DisplayName(template),
                ParentObjectId = parentObjectId, SiblingIndex = siblingCount, Transform = new TeamForgeTransformState(),
            };
            var operation = CreateOperation("create_object", created, null);
            operation.primitiveTemplate = template;
            operation.componentEpoch = epoch;
            return SendPrimitiveOperation(operation, out error);
        }

        // Recovery for a normal Unity primitive that TeamForge preserved locally.
        // The object keeps its native identity, Mesh, material and Collider; only
        // a signed M3 create request is sent, exactly as for a fresh creation.
        internal static bool ShareSelectedLocalPrimitive(out string error)
        {
            error = string.Empty;
            var target = Selection.activeGameObject;
            if (target == null || Selection.gameObjects.Length != 1)
            { error = "Select one local Cube, Sphere, Capsule, Cylinder, Plane or Quad that TeamForge has not shared yet."; return false; }
            if (IsUnsafePrefabContext(target))
            { error = "Prefab instances and Prefab Mode are outside the shared primitive scope."; return false; }
            var activeState = TeamForgeConnectionService.HierarchyActiveStateAvailable
                ? TeamForgeHierarchyState.ActiveStateOf(target) : string.Empty;
            var state = new TeamForgeHierarchyState { ActiveState = activeState };
            if (TeamForgeConnectionService.HierarchyObjectSettingsAvailable) state.CaptureObjectSettings(target);
            if (!TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(target, out _, activeState, state))
            { error = "Only an unmodified Unity Cube, Sphere, Capsule, Cylinder, Plane or Quad with its default Mesh, this render pipeline's default material and its Collider can be shared."; return false; }
            if (!TryGetSceneId(target.scene, out var sceneId))
            { error = "The selected object must be in a saved Scene."; return false; }
            if (!TryResolveSharedPrimitiveParent(sceneId, ParentObject(target), out var parentObjectId, out error))
                return false;
            string objectId;
            if ((TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var globalObjectId) &&
                 Authoritative.Contains(sceneId, globalObjectId)) ||
                !TryResolveLocalPrimitiveIdentity(target, out objectId) ||
                Authoritative.Contains(sceneId, objectId))
            { error = "The selected object is already part of the shared Scene."; return false; }
            state.SceneId = sceneId;
            state.ObjectId = objectId;
            state.Name = NameOf(target);
            state.ParentObjectId = parentObjectId;
            state.SiblingIndex = SiblingIndexOf(target.transform);
            state.Transform = TeamForgeTransformState.Capture(target.transform);
            state.HierarchyRevision = Authority.SessionRevision;
            if (!TryShareNativePrimitive(state, target, out error, retryRefusedShare: true))
            {
                if (string.IsNullOrEmpty(error)) error = "The selected object could not be shared right now.";
                return false;
            }
            // A failed retry still preserves the refusal. Only a queued create supersedes it.
            _nativePrimitiveShares.Forget(sceneId, objectId);
            return true;
        }

        // Same session identity the ordinary Hierarchy capture would give this
        // object, so the retry cannot create a second remote object for it.
        private static bool TryResolveLocalPrimitiveIdentity(GameObject target, out string objectId)
        {
            if (!TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(target, out objectId))
                objectId = TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(target);
            return TeamForgeHierarchyIdentityRegistry.IsLogicalId(objectId);
        }

        // Unity Objects must not use ?. (it skips Unity's destroyed-object check).
        private static GameObject ParentObject(GameObject target) =>
            target.transform.parent != null ? target.transform.parent.gameObject : null;

        private static bool SameParent(string a, string b) =>
            string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.Ordinal);

        // A shared primitive may sit at the Scene root or under any GameObject
        // that is already part of the same shared Scene. A Prefab instance
        // parent would turn the new object into a Prefab override, which the
        // shared Hierarchy cannot represent yet, so that stays local.
        private static bool TryResolveSharedPrimitiveParent(string sceneId, GameObject parent,
            out string parentObjectId, out string error)
        {
            parentObjectId = string.Empty;
            error = string.Empty;
            if (parent == null) return true;
            if (IsUnsafePrefabContext(parent))
            {
                error = "A primitive under a Prefab instance is a Prefab override, which TeamForge does not share yet. Create it at the Scene root or under a non-Prefab object.";
                return false;
            }
            if (!TryGetSceneId(parent.scene, out var parentSceneId) || parentSceneId != sceneId ||
                !TryGetSharedObjectId(sceneId, parent, out parentObjectId))
            {
                parentObjectId = string.Empty;
                error = "The parent GameObject is not part of the shared Scene yet. Share or save the parent first.";
                return false;
            }
            if (ParentLockedByOther(sceneId, parentObjectId))
            {
                parentObjectId = string.Empty;
                error = "The parent GameObject is locked by another Editor. Try again after it is released.";
                return false;
            }
            return true;
        }

        // The same identity the Hierarchy capture gives an already-shared object:
        // its saved Global ID when the authority knows it, otherwise its
        // session logical ID. Never mints a new identity.
        private static bool TryGetSharedObjectId(string sceneId, GameObject target, out string objectId)
        {
            if (TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out objectId) && Authoritative.Contains(sceneId, objectId))
                return true;
            return TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(target, out objectId) &&
                Authoritative.Contains(sceneId, objectId);
        }

        // Called by the ordinary Unity Hierarchy create observer. Retain the
        // user's native GameObject and Undo history before server acceptance.
        // The M2 topology transaction adopts its exact native Collider only
        // after the authenticated M3 acknowledgement and catalog agree.
        private static bool TryShareNativePrimitive(TeamForgeHierarchyState state, GameObject target, out string error,
            bool retryRefusedShare = false)
        {
            error = string.Empty;
            if (target == null || state == null ||
                !TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(target, out var template,
                    TeamForgeConnectionService.HierarchyActiveStateAvailable ? state.ActiveState : string.Empty,
                    TeamForgeConnectionService.HierarchyObjectSettingsAvailable ? state : null))
                return false;
            // A refused share answers one exact operation. Re-sending the same
            // object under a new operation ID on every scan would repeat that
            // answer without the user learning anything, so the preserved object
            // waits for an explicit retry or a new connection.
            if (!retryRefusedShare && _nativePrimitiveShares.TryGetRefusal(state.SceneId, state.ObjectId, out var refused))
            { error = refused; return false; }
            if (!TryPrimitiveContext(out var sceneId, out var epoch, out error) ||
                sceneId != state.SceneId || !TeamForgeHierarchyIdentityRegistry.IsLogicalId(state.ObjectId))
                return false;
            if (!TryResolveSharedPrimitiveParent(sceneId, ParentObject(target), out var parentObjectId, out error))
                return false;
            if (!SameParent(parentObjectId, state.ParentObjectId))
            { error = "The new primitive moved while TeamForge was reading it. It is preserved locally; share it again."; return false; }
            if (_nativePrimitiveOrigin != null)
            { error = "A native primitive is already awaiting its authoritative Component identity."; return false; }
            var collider = target.GetComponent<Collider>();
            if (collider == null) return false;
            var operation = CreateOperation("create_object", state, null);
            operation.primitiveTemplate = template;
            operation.componentEpoch = epoch;
            if (!SendPrimitiveOperation(operation, out error)) return false;
            _nativePrimitiveOrigin = new NativePrimitiveOrigin
            {
                SceneId = state.SceneId, ObjectId = state.ObjectId, Template = template,
                Epoch = epoch, Owner = target, NativeCollider = collider,
                FittedCylinder = template == TeamForgePrimitiveTemplateRuntime.Cylinder &&
                    TeamForgePrimitiveTemplateRuntime.HasFittedCylinderProfile(collider),
                Before = state.Clone(), OperationId = operation.operationId,
            };
            return true;
        }

        // One bounded report per object and reason: the user sees why a normal
        // Unity primitive is not shared, and that the local object survived.
        private static void ReportNativePrimitiveShareFailure(TeamForgeHierarchyState state, GameObject target, string reason)
        {
            if (state == null || target == null || !_nativePrimitiveShares.MarkNoticeIssued(state.SceneId, state.ObjectId, reason))
                return;
            var message = "The new local " + target.name + " was NOT shared to other Editors: " + reason +
                " The object is preserved locally with its Mesh, Renderer and Collider. " +
                "Use GameObject > TeamForge > Share Selected Local Primitive to retry, or reconnect.";
            var korean = $"새로 만든 '{target.name}'이(가) 팀원에게 가지 않았어요: {reason} 내 Scene에는 그대로 있어요. " +
                "GameObject > TeamForge > Share Selected Local Primitive로 다시 보내거나, 다시 연결해 주세요.";
            SetStatus(message, korean);
            TeamForgeTeammateNews.Tell(message, korean);
        }

        // Its Transform waits until the Component transaction has the exact
        // native Collider, so one edit of a new object follows another.
        private static bool IsPendingNativePose(string sceneId, string objectId, GameObject target) =>
            _nativePrimitiveOrigin is { Accepted: true } origin && origin.Owner == target &&
            origin.SceneId == sceneId && origin.ObjectId == objectId;

        // The same object with the same Collider. Everything else about it is
        // an ordinary edit: what was changed since it was sent stays, and is
        // shared next.
        private static bool NativeOriginMatches(NativePrimitiveOrigin origin, bool catalogApplied = false)
        {
            if (origin?.Owner == null || origin.Before == null ||
                !TeamForgeObjectIdentity.TryGetCollaborativeObjectId(origin.Owner, out var objectId) || objectId != origin.ObjectId ||
                !TryGetSceneId(origin.Owner.scene, out var sceneId) || sceneId != origin.SceneId) return false;
            if (!TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                origin.Owner, origin.Template, origin.NativeCollider)) return false;
            // A switch between two valid Cylinder fits is still a local edit.
            // Only the committed catalog can normalize the original fit.
            return origin.Template != TeamForgePrimitiveTemplateRuntime.Cylinder ||
                TeamForgePrimitiveTemplateRuntime.HasFittedCylinderProfile(origin.NativeCollider) ==
                (origin.FittedCylinder && !catalogApplied);
        }

        private static bool ValidateNativePrimitiveBeforeApply(HierarchyAppliedMessage message,
            List<TeamForgeHierarchyState> changed, out string error)
        {
            error = string.Empty;
            var origin = _nativePrimitiveOrigin;
            if (origin == null || message == null || message.operationId != origin.OperationId)
                return true;
            if (!origin.Accepted && origin.Owner == null)
            {
                // Undone before the answer, but teammates have it now. It is
                // built here as it is for them, and can be deleted for everyone.
                TeamForgeTeammateNews.Tell($"'{origin.Before.Name}' was shared before your Undo reached the Session, so it is back. Delete it again to remove it for everyone.",
                    $"되돌리기 전에 '{origin.Before.Name}'이(가) 이미 공유돼서 다시 나타났어요. 모두에게서 없애려면 한 번 더 지워 주세요.");
                _nativePrimitiveOrigin = null;
                return true;
            }
            if (origin.Accepted || message.kind != "create_object" ||
                !message.componentTopologyChanged || message.sceneId != origin.SceneId ||
                message.objectId != origin.ObjectId || !NativeOriginMatches(origin))
            { error = "The native primitive changed while its server approval was pending. Preserve local work and reconcile before retrying."; return false; }
            foreach (var row in changed)
                if (row.SceneId == origin.SceneId && row.ObjectId == origin.ObjectId &&
                    row.PrimitiveTemplate == origin.Template && row.Name == origin.Before.Name &&
                    (string.IsNullOrEmpty(origin.Before.ActiveState) || row.ActiveState == origin.Before.ActiveState) &&
                    (!origin.Before.TracksObjectSettings || (row.Tag == origin.Before.Tag &&
                        row.Layer == origin.Before.Layer && row.StaticFlags == origin.Before.StaticFlags)) &&
                    SameParent(row.ParentObjectId, origin.Before.ParentObjectId) &&
                    row.Transform.ApproximatelyEquals(origin.Before.Transform))
                    return true;
            error = "The shared primitive receipt no longer matches the original native Unity creation.";
            return false;
        }

        private static bool IsPendingNativeCreationReceipt(HierarchyAppliedMessage message) =>
            _nativePrimitiveOrigin != null && !_nativePrimitiveOrigin.Accepted &&
            message != null && message.operationId == _nativePrimitiveOrigin.OperationId &&
            message.kind == "create_object" && message.componentTopologyChanged;

        private static void ConfirmNativePrimitiveOrigin(HierarchyAppliedMessage message,
            List<TeamForgeHierarchyState> changed)
        {
            var origin = _nativePrimitiveOrigin;
            if (origin == null || origin.Accepted || message == null ||
                message.operationId != origin.OperationId ||
                message.kind != "create_object" || !message.componentTopologyChanged ||
                message.sceneId != origin.SceneId || message.objectId != origin.ObjectId)
                return;
            foreach (var state in changed)
            {
                if (state.SceneId == origin.SceneId && state.ObjectId == origin.ObjectId &&
                    state.PrimitiveTemplate == origin.Template && origin.Owner != null &&
                    TeamForgeObjectIdentity.TryResolveGameObject(origin.ObjectId, out var target) &&
                    target == origin.Owner)
                { origin.Accepted = true; return; }
            }
        }

        internal static bool TryResolveNativePrimitiveCollider(
            TeamForgeColliderComponentCatalogRow row, GameObject owner, out Component component)
        {
            component = null;
            var origin = _nativePrimitiveOrigin;
            if (origin == null || !origin.Accepted || row == null ||
                owner == null || owner != origin.Owner || row.sceneId != origin.SceneId ||
                row.objectId != origin.ObjectId || origin.Epoch != TeamForgeColliderSyncService.CurrentStructureEpoch ||
                row.typeName != TeamForgePrimitiveTemplateRuntime.ColliderTypeName(origin.Template) ||
                !Authoritative.TryGet(row.sceneId, row.objectId, out var state) ||
                state.PrimitiveTemplate != origin.Template || !NativeOriginMatches(origin))
                return false;
            component = origin.NativeCollider;
            return true;
        }

        internal static bool HasUnboundNativePrimitiveCollider(TeamForgeColliderComponentCatalogRow row, GameObject owner,
            HashSet<EntityId> resolvedActive)
        {
            if (row == null || owner == null ||
                !Authoritative.TryGet(row.sceneId, row.objectId, out var state) ||
                !TeamForgePrimitiveTemplateRuntime.IsTemplate(state.PrimitiveTemplate)) return false;
            if (TeamForgeStockSurface.IsTemplate(state.PrimitiveTemplate)) return false;
            var expected = TeamForgeColliderContract.ComponentType(
                TeamForgePrimitiveTemplateRuntime.ColliderTypeName(state.PrimitiveTemplate));
            foreach (var native in owner.GetComponents<Collider>())
                if (native != null && native.GetType() == expected && !resolvedActive.Contains(native.GetEntityId()))
                    return true;
            return false;
        }

        // A stock MeshCollider is already on the exact native owner. There is
        // no editable catalog row to adopt, but the matching topology frame
        // must still commit before the next local copy or pose can be sent.
        internal static void CompleteNativeSurface(string sceneId, long revision, string epoch)
        {
            var origin = _nativePrimitiveOrigin;
            if (origin == null || !origin.Accepted || !TeamForgeStockSurface.IsTemplate(origin.Template)) return;
            if (!IsAuthoritativelyApplied(sceneId, revision) || origin.SceneId != sceneId ||
                origin.Epoch != epoch || !Authoritative.TryGet(sceneId, origin.ObjectId, out var state) ||
                state.PrimitiveTemplate != origin.Template || !NativeOriginMatches(origin, catalogApplied: true))
            {
                PauseHierarchyRecovery("The stock surface changed during approval. Preserve local work before reconciling.");
                return;
            }
            FinishNativeOrigin(origin);
        }

        internal static void CompleteNativePrimitiveOrigin(TeamForgeColliderComponentCatalogRow row,
            Component adopted)
        {
            var origin = _nativePrimitiveOrigin;
            if (origin != null && origin.Accepted && row != null &&
                row.sceneId == origin.SceneId && row.objectId == origin.ObjectId &&
                adopted != null && adopted == origin.NativeCollider)
            {
                FinishNativeOrigin(origin);
            }
        }

        private static void FinishNativeOrigin(NativePrimitiveOrigin origin)
        {
            _nativePrimitiveOrigin = null;
            // Shares what was changed or made since it was sent.
            _scanScheduled = true;
            if (Authoritative.TryGet(origin.SceneId, origin.ObjectId, out var shared))
                TeamForgeTransformSyncService.ShareMovedSince(shared, origin.Owner);
        }

        internal static bool DeleteSelectedSharedPrimitive(out string error)
        {
            if (TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected)
                return PreserveOfflinePrimitiveDelete(out error);
            if (!TryPrimitiveContext(out var sceneId, out var epoch, out error)) return false;
            var target = Selection.activeGameObject;
            if (target == null || Selection.gameObjects.Length != 1 || IsUnsafePrefabContext(target) ||
                !TryGetSceneId(target.scene, out var targetSceneId) || targetSceneId != sceneId ||
                !TeamForgeObjectIdentity.TryGetCollaborativeObjectId(target, out var objectId) ||
                !Authoritative.TryGet(sceneId, objectId, out var primitive) ||
                !TeamForgePrimitiveTemplateRuntime.IsTemplate(primitive.PrimitiveTemplate))
            { error = "Select one shared primitive in the joined Scene."; return false; }
            if (!Authority.Locks.TryGet(sceneId, objectId, out var lease) || lease.ownerConnectionId != Authority.ConnectionId)
            { error = "Acquire the selected GameObject's TeamForge lock before deleting it."; return false; }
            var subtree = Authoritative.SceneSnapshot(sceneId);
            var byId = ToDictionary(subtree);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var state in subtree)
                if (IsWithinSubtree(state, objectId, byId)) ids.Add(state.ObjectId);
            if (!ValidateNativeDeletion(target, ids, out error)) return false;
            if (TeamForgeConnectionService.DurableSessionRecoveryAvailable)
            {
                if (!TryRenameScope(out var scope)) return FailRenameContext(out error);
                var recoveryKey = TeamForgeTransformRecoveryStore.TargetKey(scope.Key, sceneId, objectId);
                if (PrimitiveDeletes.TryGet(recoveryKey, out _))
                {
                    error = "This deletion is already preserved. Open Session Recovery to review the exact target.";
                    return false;
                }
                if (ids.Count == 1 && (!ValidateRecoverablePrimitiveLeaf(primitive, target, out error) ||
                    !HasOnlyAdmittedPrimitiveColliders(primitive, target, out error) ||
                    !PreservePrimitiveDelete(scope, primitive, target, true, out error))) return false;
            }
            var operation = CreateOperation("delete_object", primitive, null);
            operation.componentEpoch = epoch;
            return SendPrimitiveOperation(operation, out error);
        }

        private static bool TryPrimitiveContext(out string sceneId, out string epoch, out string error)
        {
            sceneId = string.Empty;
            epoch = string.Empty;
            if (!TeamForgeConnectionService.PrimitiveTemplateSyncAvailable || !SnapshotReady)
            { error = "Connect with shared primitives enabled and wait for the Hierarchy snapshot."; return false; }
            if (!TeamForgePrimitiveTemplateRuntime.IsSupportedEditor(out error)) return false;
            if (_pendingOperation != null || PendingSeeds.Count > 0 || TeamForgeColliderSyncService.Pending)
            { error = "Wait for the pending shared Scene edit before changing its primitives."; return false; }
            if (TeamForgeColliderSyncService.SharesWithOtherComponents)
            { error = "Objects are shared by themselves in this Session. Create and delete them as usual in Unity."; return false; }
            sceneId = TeamForgeColliderSyncService.SceneId ?? string.Empty;
            if (PrefabStageUtility.GetCurrentPrefabStage() != null || !AuthoritativeSceneIds.Contains(sceneId) ||
                string.IsNullOrEmpty(epoch = TeamForgeColliderSyncService.CurrentStructureEpoch))
            { error = "Join Collider collaboration in the active saved Scene outside Prefab Mode."; return false; }
            return true;
        }

        private static bool SendPrimitiveOperation(HierarchyOperationMessage operation, out string error)
        {
            if (!CanExchangeTemplate(operation.primitiveTemplate, out error)) return false;
            var unboundJson = TeamForgePrimitiveHierarchyWire.SerializeOperation(operation);
            if (!TeamForgeConnectionService.TryPrepareAuthorityCommand(unboundJson, out var json))
            { error = "The shared primitive command could not be bound to the current authority epoch."; return false; }
            if (!TeamForgeConnectionService.SendHierarchyJson(json, "Shared primitive operation"))
            { error = "The shared primitive request could not be sent."; return false; }
            var pending = new TeamForgePendingHierarchyOperation(operation.operationId, operation.requestId,
                operation.sceneId, operation.objectId, operation.kind, true);
            PendingByRequestId.Add(pending.RequestId, pending);
            _pendingOperation = pending;
            _primitiveOperationJson = json;
            _primitiveSentAt = EditorApplication.timeSinceStartup;
            _primitiveSendAttempts = 1;
            SetStatus("Waiting for the Coordinator to accept the shared primitive change.");
            error = string.Empty;
            return true;
        }

        private static void TickPrimitiveOperation()
        {
            if (!_wasConnected || _recoveryBlocked || _pendingOperation?.AuthorityBeforeLocalMutation != true ||
                EditorApplication.timeSinceStartup - _primitiveSentAt < 3) return;
            if (_primitiveSendAttempts < 3 &&
                TeamForgeConnectionService.SendHierarchyJson(_primitiveOperationJson, "Retry exact shared primitive operation"))
            {
                _primitiveSendAttempts++;
                _primitiveSentAt = EditorApplication.timeSinceStartup;
                return;
            }
            FinishPending();
            _primitiveOperationJson = null;
            PauseHierarchyRecovery("The shared primitive request outcome is unconfirmed. Reconnect to load the authoritative Scene.");
        }

        private static void RejectPrimitiveOperation(string reason)
        {
            var origin = _nativePrimitiveOrigin;
            if (origin != null)
                _nativePrimitiveShares.Refuse(origin.SceneId, origin.ObjectId, reason);
            _nativePrimitiveOrigin = null;
            _primitiveOperationJson = null;
            SetStatus("Shared primitive change refused (" + reason + ").");
            _scanScheduled = true;
        }

        private static void ResetPrimitiveOperations()
        {
            _nativePrimitiveShares.Clear();
            _nativePrimitiveOrigin = null;
            _primitiveOperationJson = null;
            _appliedPrimitiveScene = null;
            _appliedPrimitiveRevision = 0;
            _appliedPrimitiveReplay = false;
            _appliedHierarchyRevision = 0;
        }

        private static bool IsAuthoritativelyApplied(string sceneId, long serverRevision) =>
            SnapshotReady && _appliedPrimitiveScene == sceneId && _appliedPrimitiveRevision == serverRevision;

        internal static bool IsAuthoritativelyApplied(string sceneId, long serverRevision, long structureRevision) =>
            IsAuthoritativelyApplied(sceneId, serverRevision) &&
            (structureRevision == serverRevision || _appliedPrimitiveReplay);

        private static bool CanExchangeTemplate(string template, out string error)
        {
            error = string.Empty;
            if (TeamForgeStockSurface.IsTemplate(template) &&
                (!TeamForgeConnectionService.StockSurfacesAvailable || !TeamForgeStockSurface.SupportsPipeline))
            { error = "Plane and Quad require Built-in, URP with package Lit or HDRP with DefaultHDMaterial, plus a compatible Coordinator. Local work is preserved."; return false; }
            if ((template == TeamForgePrimitiveTemplateRuntime.Capsule || template == TeamForgePrimitiveTemplateRuntime.Cylinder) &&
                !TeamForgeConnectionService.ExtendedColliderAvailable)
            { error = "Update the Coordinator to share Capsule and Cylinder. Any existing Unity object stays local."; return false; }
            return true;
        }

        private static bool ValidatePrimitiveRecord(TeamForgeHierarchyState state, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrEmpty(state.PrimitiveTemplate)) return true;
            if (!TeamForgeConnectionService.PrimitiveTemplateSyncAvailable)
            { error = "A shared primitive was received before capability negotiation."; return false; }
            if (!CanExchangeTemplate(state.PrimitiveTemplate, out error)) return false;
            // Only a new one is built from the template. What is here already is
            // the object with this ID, and its Mesh can have been changed since
            // like any other value, by anyone.
            return TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out _) || TeamForgePrimitiveTemplateRuntime.IsSupportedEditor(out error);
        }

        private static bool ValidatePrimitiveReceipt(HierarchyAppliedMessage message, bool ownPending, out string error)
        {
            error = string.Empty;
            if (ownPending && _pendingOperation.AuthorityBeforeLocalMutation &&
                (!message.componentTopologyChanged || message.requestId != _pendingOperation.RequestId ||
                    message.objectId != _pendingOperation.ObjectId || message.sceneId != _pendingOperation.SceneId ||
                    message.kind != _pendingOperation.Kind || message.userId != TeamForgeConnectionService.Settings.UserId.Trim()))
            { error = "The shared primitive acknowledgement does not match the pending operation."; return false; }
            if (!message.componentTopologyChanged) return true;
            if (!TeamForgeConnectionService.PrimitiveTemplateSyncAvailable || !_receivedSnapshot ||
                !AuthoritativeSceneIds.Contains(message.sceneId) ||
                (message.kind != "create_object" && message.kind != "delete_object") ||
                (message.replayed && (message.operationRevision < 1 || message.operationRevision > message.serverRevision)))
            { error = "The shared primitive acknowledgement has an invalid Scene, capability, or revision."; return false; }
            return true;
        }

        private static bool IsWithinSubtree(TeamForgeHierarchyState state, string rootId,
            Dictionary<string, TeamForgeHierarchyState> byId)
        {
            var current = state;
            for (var remaining = byId.Count; current != null && remaining > 0; remaining--)
            {
                if (current.ObjectId == rootId) return true;
                byId.TryGetValue(current.ParentObjectId, out current);
            }
            return false;
        }

        private static bool ValidateNativeDeletion(GameObject owner, HashSet<string> ids, out string error)
        {
            error = string.Empty;
            // An object inside a saved Prefab instance is deleted only with an
            // ancestor that is itself in the deletion and can be removed on its
            // own, normally the instance root. That ancestor's subtree is
            // checked when its own ID is validated.
            if (!CanDeleteAlone(owner) && !HasDeletedRemovableAncestor(owner, ids))
            {
                error = InnerPrefabDeletionRefusal;
                return false;
            }
            foreach (var transform in owner.GetComponentsInChildren<Transform>(true))
            {
                var target = transform.gameObject;
                if (Generated.Includes(transform)) continue;
                if (!IsPrefabModeObject(target) &&
                    (TeamForgeObjectIdentity.TryGetCollaborativeObjectId(target, out var id) && ids.Contains(id) ||
                     // The first snapshot of a connection comes before anything that was
                     // made in the Session counts for that connection.
                     TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(target, out id) && ids.Contains(id) ||
                     IsPreservedNativeDeletion(target, ids) ||
                     // Nobody made it here: it came with a changed Prefab asset, or back into the instance.
                     (IsNewInAsset(target) && !TryFindSharedRow(target, out _)))) continue;
                error = $"A shared deletion of '{owner.name}' would also remove '{target.name}', a local or Prefab object outside the committed subtree. " +
                    "Preserve that object before reconnecting.";
                return false;
            }
            return true;
        }

        private static bool HasDeletedRemovableAncestor(GameObject target, HashSet<string> ids)
        {
            for (var ancestor = target.transform.parent; ancestor != null; ancestor = ancestor.parent)
            {
                if (CanDeleteAlone(ancestor.gameObject) &&
                    TeamForgeObjectIdentity.TryGetCollaborativeObjectId(ancestor.gameObject, out var id) && ids.Contains(id))
                    return true;
            }
            return false;
        }

        private static bool ValidatePrimitiveDeletionFrame(HierarchyAppliedMessage message, out string error)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in message.deletedObjectIds)
                if (!ValidText(id, 512) || !ids.Add(id))
                { error = "Shared primitive deletion contains an invalid or duplicate object ID."; return false; }
            foreach (var id in ids)
                if (!ValidateResolvedDeletion(message.sceneId, id, ids, out error)) return false;
            error = string.Empty;
            return true;
        }

        private static bool ValidatePrimitiveTombstones(TeamForgeHierarchyTombstoneRecord[] tombstones, out string error)
        {
            error = string.Empty;
            var validateNativeSubtree = TeamForgeConnectionService.PrimitiveTemplateSyncAvailable;
            if (!validateNativeSubtree && PrimitiveDeletes.Count == 0 && string.IsNullOrEmpty(PrimitiveDeleteArchiveError))
                return true;

            var deletedByScene = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var row in tombstones ?? Array.Empty<TeamForgeHierarchyTombstoneRecord>())
            {
                if (!deletedByScene.TryGetValue(row.sceneId, out var ids))
                    deletedByScene.Add(row.sceneId, ids = new HashSet<string>(StringComparer.Ordinal));
                ids.Add(row.objectId);
            }
            using var gone = TeamForgeObjectIdentity.LookForAll(deletedByScene.Values.SelectMany(ids => ids));
            foreach (var pair in deletedByScene)
                foreach (var id in pair.Value)
                    if (!ValidateResolvedDeletion(pair.Key, id, pair.Value, out error, validateNativeSubtree)) return false;
            return true;
        }

        private static bool ValidateResolvedDeletion(string sceneId, string objectId, HashSet<string> ids, out string error,
            bool validateNativeSubtree = true)
        {
            error = string.Empty;
            if (IsRetired(sceneId, objectId) || !TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target)) return true;
            if (!TryGetSceneId(target.scene, out var actualSceneId) || actualSceneId != sceneId)
            {
                // Dragged to another Scene here, where it stays. See TryDestroyDeletedObjects.
                if (actualSceneId.Length != 0 && TeamForgeHierarchyIdentityRegistry.IsLogicalId(objectId)) return true;
                error = "Shared primitive deletion resolved to a different local Scene.";
                return false;
            }
            // Never delete a modified local surface on a live receipt or
            // a reconnect tombstone (which carries no visual payload). What was
            // changed and shared is not only here.
            var known = Authoritative.TryGet(sceneId, objectId, out var prior);
            if (known && TeamForgeStockSurface.IsTemplate(prior.PrimitiveTemplate))
            {
                if (!(prior.ComponentEdits?.Length > 0) &&
                    (!TeamForgePrimitiveTemplateRuntime.ValidateExisting(prior.PrimitiveTemplate, target, out error) ||
                     !ValidatePrimitiveDeletionComponents(target, out error))) return false;
            }
            // An object known not to be such a surface has a MeshCollider that someone added and shared.
            else if ((!known || !string.IsNullOrEmpty(prior.PrimitiveTemplate)) &&
                TeamForgeHierarchyIdentityRegistry.IsLogicalId(objectId) && target.GetComponent<MeshCollider>() != null &&
                (!TeamForgeStockSurface.TryIdentify(target, out _) || !ValidatePrimitiveDeletionComponents(target, out error)))
            { error = "A local MeshCollider or renderer differs. Preserve the local object before applying deletion."; return false; }
            // Check the reviewed state even when the live collaborative ID already resolves.
            return ValidatePreservedDeletion(sceneId, objectId, target, out error) &&
                (!validateNativeSubtree || ValidateNativeDeletion(target, ids, out error));
        }

        private static void DestroyAuthoritativeTarget(GameObject target)
        {
            var scene = target.scene;
            TeamForgeColliderSyncService.BeforeSharedObjectDeleted(target);
            ClearLocalUndo(target);
            UnityEngine.Object.DestroyImmediate(target);
            // Native deletion does not reliably dirty a previously saved Scene.
            // The authoritative deletion must be saveable in every capability mode.
            if (scene.IsValid() && scene.isLoaded)
                EditorSceneManager.MarkSceneDirty(scene);
        }
    }
}
