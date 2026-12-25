using System;
using System.Collections.Generic;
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
            internal Transform Parent;
            internal long ParentCreatedRevision, ParentHierarchyRevision;
            internal TeamForgeHierarchyState Before;
            internal bool Accepted;
            internal string PoseConnection;
            internal bool ProjectedPendingPose;
            internal TeamForgeTransformState AcceptedTransformBaseline;
            internal (GameObject Owner, string Id, long Created, long Hierarchy)[] SharedSiblings;
            internal LocalCopy[] Following;
        }

        private sealed class LocalCopy
        {
            internal GameObject Owner;
            internal Collider Collider;
            internal string Template;
            internal TeamForgeHierarchyState Before;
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
            if (!TryPrimitiveContext(out var sceneId, out var epoch, out error)) return false;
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
            state.SiblingIndex = target.transform.GetSiblingIndex();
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

        private static bool HasExactSharedParent(string sceneId, GameObject target, string parentObjectId)
        {
            var parent = target.transform.parent;
            if (string.IsNullOrEmpty(parentObjectId)) return parent == null;
            return parent != null && TryGetSharedObjectId(sceneId, parent.gameObject, out var currentParentId) &&
                currentParentId == parentObjectId;
        }

        private static bool TryCaptureNativeParent(TeamForgeHierarchyState child, GameObject target,
            out Transform parent, out long created, out long hierarchy)
        {
            parent = target.transform.parent;
            created = hierarchy = 0;
            if (string.IsNullOrEmpty(child.ParentObjectId)) return parent == null;
            if (parent == null || parent.gameObject.scene != target.scene || IsUnsafePrefabContext(parent.gameObject) ||
                !TryGetSharedObjectId(child.SceneId, parent.gameObject, out var parentId) ||
                parentId != child.ParentObjectId || !Authoritative.TryGet(child.SceneId, parentId, out var known) ||
                !TeamForgeObjectIdentity.TryResolveGameObject(parentId, out var exact) || exact != parent.gameObject ||
                parent.GetSiblingIndex() != known.SiblingIndex ||
                !HasExactSharedParent(child.SceneId, parent.gameObject, known.ParentObjectId)) return false;
            created = known.CreatedRevision;
            hierarchy = known.HierarchyRevision;
            return true;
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
            if (!TryCaptureNativeParent(state, target, out var exactParent, out var parentCreated, out var parentHierarchy))
            { error = "The shared parent changed. Keep the native object local and reconcile before sharing it."; return false; }
            if (_nativePrimitiveOrigin != null)
            { error = "A native primitive is already awaiting its authoritative Component identity."; return false; }
            var collider = target.GetComponent<Collider>();
            if (collider == null) return false;
            var operation = CreateOperation("create_object", state, null);
            operation.primitiveTemplate = template;
            operation.componentEpoch = epoch;
            var origin = new NativePrimitiveOrigin
            {
                SceneId = state.SceneId, ObjectId = state.ObjectId, Template = template,
                Epoch = epoch, Owner = target, NativeCollider = collider,
                FittedCylinder = template == TeamForgePrimitiveTemplateRuntime.Cylinder &&
                    TeamForgePrimitiveTemplateRuntime.HasFittedCylinderProfile(collider),
                Before = state.Clone(), OperationId = operation.operationId,
                Parent = exactParent, ParentCreatedRevision = parentCreated, ParentHierarchyRevision = parentHierarchy,
            };
            CaptureFollowingCopies(origin);
            if (origin.Following == null && TeamForgeTransformSyncService.CanTrackFreshNativePose(target, sceneId, state.ObjectId))
                origin.PoseConnection = Authority.ConnectionId;
            if (!SendPrimitiveOperation(operation, out error)) return false;
            _nativePrimitiveOrigin = origin;
            return true;
        }

        // Unity can insert several adjacent native copies before our first scan. These
        // references prove which local objects were already there, NOT permission
        // to send them. Each still needs its own scan, signed create and catalog.
        private static void CaptureFollowingCopies(NativePrimitiveOrigin origin)
        {
            var first = origin.Before;
            var owner = origin.Owner;
            var parent = origin.Parent;
            var start = first.SiblingIndex + 1;
            var total = parent == null ? owner.scene.rootCount : parent.childCount;
            if (total <= start) return;
            var roots = parent == null ? owner.scene.GetRootGameObjects() : null;
            GameObject NativeAt(int index) => parent == null ? roots[index] : parent.GetChild(index).gameObject;
            // Stop at the first shared sibling. The rest must be the complete,
            // unchanged suffix, not more local inserts interleaved with it.
            var count = 0;
            while (start + count < total &&
                TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(NativeAt(start + count), out var candidate) &&
                !Authoritative.Contains(first.SceneId, candidate))
                if (++count >= TeamForgeColliderContract.MaximumColliders) return;
            if (count == 0) return;
            LocalCopy[] following = null;
            for (var i = 0; i < count; i++)
            {
                var item = NativeAt(start + i);
                if (!TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(item, out var id)) return;
                var before = new TeamForgeHierarchyState
                {
                    SceneId = first.SceneId, ObjectId = id, Name = NameOf(item),
                    Transform = TeamForgeTransformState.Capture(item.transform),
                    ActiveState = TeamForgeConnectionService.HierarchyActiveStateAvailable
                        ? TeamForgeHierarchyState.ActiveStateOf(item) : string.Empty,
                };
                if (TeamForgeConnectionService.HierarchyObjectSettingsAvailable) before.CaptureObjectSettings(item);
                var next = new LocalCopy { Owner = item, Before = before, Collider = item.GetComponent<Collider>() };
                if (!MatchesLocalCopy(item, next, out var template)) return;
                next.Template = template;
                (following ??= new LocalCopy[count])[i] = next;
            }
            var shared = new (GameObject, string, long, long)[total - 1 - count];
            for (var i = 0; i < shared.Length; i++)
            {
                var shifted = i >= first.SiblingIndex;
                var item = NativeAt(shifted ? i + 1 + count : i);
                if (!TryGetSharedObjectId(first.SceneId, item, out var id) ||
                    !Authoritative.TryPeekByKey(Key(first.SceneId, id), out var row) ||
                    !SameParent(first.ParentObjectId, row.ParentObjectId) || row.SiblingIndex != i) return;
                if (shifted && !MatchesStationarySibling(row, item)) return;
                shared[i] = (item, id, row.CreatedRevision, row.HierarchyRevision);
            }
            origin.SharedSiblings = shared;
            origin.Following = following;
        }

        private static bool MatchesStationarySibling(TeamForgeHierarchyState row, GameObject target) =>
            !IsUnsafePrefabContext(target) && !ParentLockedByOther(row.SceneId, row.ObjectId) &&
            row.Name == NameOf(target) && row.ActiveState == TeamForgeHierarchyState.ActiveStateOf(target) &&
            row.TracksObjectSettings && !row.ObjectSettingsDiffer(target) &&
            row.Transform != null && row.Transform.ApproximatelyEquals(TeamForgeTransformState.Capture(target.transform));

        private static bool MatchesLocalCopy(GameObject item, LocalCopy next, out string template,
            NativePrimitiveOrigin origin = null, HierarchyAppliedMessage receipt = null)
        {
            template = null;
            var before = next.Before;
            if (item == null || item != next.Owner || before.Transform == null ||
                !TeamForgeHierarchyRenameRecoveryRow.ValidName(before.Name)) return false;
            // This later copy has no submitted create yet. Only a fresh ACK
            // for the first copy can reserve its unchanged slot while the user
            // edits it. The next scan submits its actual values.
            var pose = TeamForgeTransformState.Capture(item.transform);
            var checkbox = TeamForgeHierarchyState.TryGetActiveSelf(before.ActiveState, out var active) &&
                item.activeSelf != active;
            var settings = before.ObjectSettingsDiffer(item);
            if ((checkbox || settings || NameOf(item) != before.Name || !before.Transform.ApproximatelyEquals(pose)) &&
                (origin == null || receipt == null || !CanKeepPendingNativeEdit(origin, receipt) ||
                 ParentLockedByOther(before.SceneId, before.ObjectId) ||
                 ParentLockedByOther(before.SceneId, origin.Before.ParentObjectId) ||
                 !TeamForgeHierarchyRenameRecoveryRow.ValidName(NameOf(item)) ||
                 !TeamForgeTransformRecoveryRow.ValidPose(pose))) return false;
            // Validate live, negotiated Inspector values without rewriting
            // the captured slot or adding anything to the first receipt.
            var expected = before;
            if (checkbox || settings)
            {
                if (item.scene != origin.Owner.scene || ParentLockedByOther(origin.SceneId, origin.ObjectId) ||
                    (checkbox && !TeamForgeConnectionService.HierarchyActiveStateAvailable)) return false;
                if (settings)
                {
                    if (!TeamForgeConnectionService.HierarchyObjectSettingsAvailable ||
                        !TeamForgePrimitiveTemplateRuntime.IsBuiltInObjectSetting(before.Tag, before.Layer) ||
                        !TeamForgePrimitiveTemplateRuntime.IsBuiltInObjectSetting(item.tag, item.layer)) return false;
                    expected = before.Clone();
                    expected.CaptureObjectSettings(item);
                }
            }
            var activeState = checkbox ? TeamForgeHierarchyState.ActiveStateOf(item) : before.ActiveState;
            return next.Collider != null && item.GetComponent<Collider>() == next.Collider &&
                TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(item, out var id) && id == before.ObjectId &&
                !Authoritative.Contains(before.SceneId, id) && !Authoritative.IsTombstoned(before.SceneId, id) &&
                !(TeamForgeObjectIdentity.TryGetGlobalObjectId(item, out var savedId) &&
                    Authoritative.Contains(before.SceneId, savedId)) &&
                !_nativePrimitiveShares.TryGetRefusal(before.SceneId, id, out _) &&
                TeamForgeObjectIdentity.TryResolveGameObject(id, out var exact) && exact == item &&
                TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(item, out template, activeState, expected) &&
                CanExchangeTemplate(template, out _);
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
            SetStatus(message);
            TeamForgeDiagnostics.Warning(message);
        }

        // Name, Active and settings can all change before Collider adoption.
        // Keep their native values only for this fresh create. After adoption
        // each group still needs its own ordinary scan and acknowledgement.
        private static bool CanKeepPendingNativeEdit(NativePrimitiveOrigin origin, HierarchyAppliedMessage receipt)
        {
            if (!_wasConnected || !SnapshotReady || EditorApplication.isPlayingOrWillChangePlaymode ||
                string.IsNullOrEmpty(origin.Epoch) || origin.Epoch != TeamForgeColliderSyncService.CurrentStructureEpoch ||
                !TeamForgeHierarchyRenameRecoveryRow.ValidName(NameOf(origin.Owner))) return false;
            var checkbox = NativeCheckboxChanged(origin);
            var settings = origin.Before.ObjectSettingsDiffer(origin.Owner);
            var inspector = checkbox || settings;
            if (checkbox && !TeamForgeConnectionService.HierarchyActiveStateAvailable) return false;
            if (settings && (!TeamForgeConnectionService.HierarchyObjectSettingsAvailable ||
                !TeamForgePrimitiveTemplateRuntime.IsBuiltInObjectSetting(origin.Before.Tag, origin.Before.Layer) ||
                !TeamForgePrimitiveTemplateRuntime.IsBuiltInObjectSetting(origin.Owner.tag, origin.Owner.layer))) return false;
            if (inspector && (ParentLockedByOther(origin.SceneId, origin.ObjectId) ||
                ParentLockedByOther(origin.SceneId, origin.Before.ParentObjectId))) return false;
            if (receipt != null)
                return !receipt.replayed && IsOperationPendingFor(origin.SceneId, origin.ObjectId) &&
                    _pendingOperation.AuthorityBeforeLocalMutation && _pendingOperation.OperationId == origin.OperationId &&
                    origin.Before.HierarchyRevision == receipt.baseRevision &&
                    receipt.baseRevision == Authority.SessionRevision && receipt.serverRevision == receipt.baseRevision + 1;
            return origin.Accepted && !_appliedPrimitiveReplay && _appliedPrimitiveScene == origin.SceneId &&
                origin.Before.HierarchyRevision + 1 == _appliedPrimitiveRevision &&
                Authoritative.TryGet(origin.SceneId, origin.ObjectId, out var created) &&
                created.Name == origin.Before.Name && created.CreatedRevision == _appliedPrimitiveRevision &&
                (!inspector || created.ActiveState == origin.Before.ActiveState) &&
                (!settings || (created.Tag == origin.Before.Tag && created.Layer == origin.Before.Layer &&
                    created.StaticFlags == origin.Before.StaticFlags)) &&
                created.HierarchyRevision == _appliedPrimitiveRevision;
        }

        private static bool NativeCheckboxChanged(NativePrimitiveOrigin origin) =>
            TeamForgeHierarchyState.TryGetActiveSelf(origin.Before.ActiveState, out var submitted) &&
            origin.Owner.activeSelf != submitted;

        private static bool HasPendingNativeFlags(NativePrimitiveOrigin origin) =>
            NativeCheckboxChanged(origin) || origin.Before.ObjectSettingsDiffer(origin.Owner);

        private static bool HasPendingNativeEdit(NativePrimitiveOrigin origin) =>
            NameOf(origin.Owner) != origin.Before.Name || HasPendingNativeFlags(origin);

        // A move, rotation or resize made while creation is pending remains
        // a local pose. Only the subsequent leased Transform can publish it.
        private static bool CanKeepPendingNativePose(NativePrimitiveOrigin origin, HierarchyAppliedMessage receipt,
            TeamForgeTransformState current)
        {
            if (origin.Following != null || string.IsNullOrEmpty(origin.PoseConnection) ||
                Authority.ConnectionId != origin.PoseConnection ||
                // A valid name can travel separately: reconciliation holds the
                // Transform until the rename is acknowledged. Keep flags exact.
                !CanKeepPendingNativeEdit(origin, receipt) || HasPendingNativeFlags(origin) ||
                IsAwaitingReopenTransform(origin.SceneId) ||
                !TeamForgeObjectIdentity.TryResolveGameObject(origin.ObjectId, out var exact) || exact != origin.Owner ||
                Authority.Locks.TryGet(origin.SceneId, origin.ObjectId, out _) ||
                ParentLockedByOther(origin.SceneId, origin.Before.ParentObjectId) ||
                !TeamForgePrimitiveTemplateRuntime.TryIdentifyPendingNativeForPose(origin.Owner, out var template,
                    origin.Before.ActiveState, origin.Before) || template != origin.Template ||
                !TeamForgeTransformRecoveryRow.ValidPose(current) || origin.Before.Transform == null)
                return false;
            if (receipt != null)
            {
                // A new object in a saved Scene can have a usable provisional
                // GlobalObjectId. Only a second *authority* key is a conflict.
                var alias = TeamForgeHierarchyIdentityRegistry.SavedAliasFor(origin.ObjectId);
                return (string.IsNullOrEmpty(alias) || !Authoritative.Contains(origin.SceneId, alias)) &&
                    !Authoritative.Contains(origin.SceneId, origin.ObjectId) &&
                    !Authoritative.IsTombstoned(origin.SceneId, origin.ObjectId) &&
                    TeamForgeTransformSyncService.CanTrackFreshNativePose(origin.Owner, origin.SceneId, origin.ObjectId);
            }
            return origin.ProjectedPendingPose && Authority.SessionRevision == _appliedPrimitiveRevision &&
                Authoritative.TryGet(origin.SceneId, origin.ObjectId, out var accepted) &&
                origin.Before.Transform.ApproximatelyEquals(accepted.Transform) &&
                TeamForgeTransformSyncService.HasNativePoseBaseline(origin.Owner, origin.SceneId, origin.ObjectId,
                    origin.AcceptedTransformBaseline);
        }

        // Keep the ordinary Transform lock/send path paused for this owner
        // until the Component transaction commits the exact native Collider.
        private static bool IsPendingNativePose(string sceneId, string objectId, GameObject target) =>
            _nativePrimitiveOrigin is { ProjectedPendingPose: true } origin && origin.Owner == target &&
            origin.SceneId == sceneId && origin.ObjectId == objectId;

        private static bool NativeOriginMatches(NativePrimitiveOrigin origin, HierarchyAppliedMessage receipt = null,
            bool catalogApplied = false)
        {
            if (origin?.Owner == null || origin.Before == null ||
                (HasPendingNativeEdit(origin) && !CanKeepPendingNativeEdit(origin, receipt)) ||
                !TryCaptureNativeParent(origin.Before, origin.Owner, out var parent, out var created, out var hierarchy) ||
                parent != origin.Parent || created != origin.ParentCreatedRevision || hierarchy != origin.ParentHierarchyRevision ||
                origin.Owner.transform.GetSiblingIndex() != origin.Before.SiblingIndex ||
                !TeamForgeObjectIdentity.TryGetCollaborativeObjectId(origin.Owner, out var objectId) ||
                objectId != origin.ObjectId ||
                !TryGetSceneId(origin.Owner.scene, out var sceneId) ||
                sceneId != origin.SceneId) return false;
            var current = TeamForgeTransformState.Capture(origin.Owner.transform);
            if (current == null ||
                ((origin.ProjectedPendingPose || !current.ApproximatelyEquals(origin.Before.Transform)) &&
                    !CanKeepPendingNativePose(origin, receipt, current)))
                return false;
            // The template still validates the exact native Collider, mesh,
            // material and current settings. Never mutate the signed before-image.
            var expected = origin.Before;
            if (expected.ObjectSettingsDiffer(origin.Owner))
            {
                expected = origin.Before.Clone();
                expected.CaptureObjectSettings(origin.Owner);
            }
            var active = NativeCheckboxChanged(origin)
                ? TeamForgeHierarchyState.ActiveStateOf(origin.Owner) : origin.Before.ActiveState;
            if (!TeamForgePrimitiveTemplateRuntime.IsDefaultNativeColliderForTemplate(
                origin.Owner, origin.Template, origin.NativeCollider, active, expected)) return false;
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
            if (origin.Accepted || message.kind != "create_object" ||
                !message.componentTopologyChanged || message.sceneId != origin.SceneId ||
                message.objectId != origin.ObjectId || !NativeOriginMatches(origin, message))
            { error = "The native primitive changed while its server approval was pending. Preserve local work and reconcile before retrying."; return false; }
            foreach (var row in changed)
                if (row.SceneId == origin.SceneId && row.ObjectId == origin.ObjectId &&
                    row.PrimitiveTemplate == origin.Template && row.Name == origin.Before.Name &&
                    (string.IsNullOrEmpty(origin.Before.ActiveState) || row.ActiveState == origin.Before.ActiveState) &&
                    (!origin.Before.TracksObjectSettings || (row.Tag == origin.Before.Tag &&
                        row.Layer == origin.Before.Layer && row.StaticFlags == origin.Before.StaticFlags)) &&
                    SameParent(row.ParentObjectId, origin.Before.ParentObjectId) &&
                    row.SiblingIndex == origin.Before.SiblingIndex &&
                    row.Transform.ApproximatelyEquals(origin.Before.Transform))
                    return true;
            error = "The shared primitive receipt no longer matches the original native Unity creation.";
            return false;
        }

        // The signed suffix still has to match the complete authoritative before-image.
        // A local checkbox or built-in setting is a separate ordinary Inspector edit.
        private static bool CanKeepNativeSiblingFlags(NativePrimitiveOrigin origin, HierarchyAppliedMessage receipt,
            TeamForgeHierarchyState row, GameObject target) =>
            origin.Following == null && CanKeepPendingNativeEdit(origin, receipt) &&
            receipt.serverRevision > _appliedHierarchyRevision && !IsAwaitingReopenTransform(row.SceneId) &&
            TeamForgeColliderSyncService.IsSceneEditReady(row.SceneId) &&
            TeamForgeConnectionService.HierarchyActiveStateAvailable &&
            TeamForgeConnectionService.HierarchyObjectSettingsAvailable &&
            row.CreatedRevision <= row.HierarchyRevision && row.HierarchyRevision <= receipt.baseRevision &&
            !string.IsNullOrEmpty(row.ActiveState) && row.TracksObjectSettings &&
            TeamForgeHierarchyState.IsObjectSettings(target.tag, target.layer, TeamForgeHierarchyState.StaticFlagsOf(target)) &&
            TeamForgePrimitiveTemplateRuntime.IsBuiltInObjectSetting(row.Tag, row.Layer) &&
            TeamForgePrimitiveTemplateRuntime.IsBuiltInObjectSetting(target.tag, target.layer) &&
            !IsUnsafePrefabContext(target) && !ParentLockedByOther(row.SceneId, row.ObjectId) &&
            !ParentLockedByOther(row.SceneId, row.ParentObjectId) && !ParentLockedByOther(row.SceneId, origin.ObjectId) &&
            LocalObjectByKey.TryGetValue(Key(row.SceneId, row.ObjectId), out var known) && known == target &&
            row.Transform != null && row.Transform.ApproximatelyEquals(TeamForgeTransformState.Capture(target.transform));

        // The user's native primitive already occupies one Unity Hierarchy
        // slot (at the Scene root or under its shared parent) before its signed
        // M3 create acknowledgement. The ordinary sibling recovery guard expects
        // pre-create membership. Require exact order and membership, including
        // any supported unsubmitted copies observed at the same insertion.
        private static bool ValidateNativeCreationSiblingReceipt(
            HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed,
            out List<TeamForgeHierarchyState> nativeChanges, out string error)
        {
            nativeChanges = changed;
            error = "Native primitive receipt conflicts with a changed sibling group. Preserve the Scene and reconnect.";
            var origin = _nativePrimitiveOrigin;
            if (origin == null || origin.Accepted ||
                message == null || message.operationId != origin.OperationId ||
                message.kind != "create_object" || !message.componentTopologyChanged ||
                message.sceneId != origin.SceneId || message.objectId != origin.ObjectId ||
                origin.Before == null ||
                !TryFindLoadedScene(origin.SceneId, out var scene) ||
                !NativeOriginMatches(origin, message)) return false;
            var parentId = origin.Before.ParentObjectId ?? string.Empty;
            var siblings = SiblingGroup(Authoritative.SceneSnapshot(origin.SceneId), origin.SceneId, parentId);
            var parent = origin.Parent;
            var roots = parent == null ? scene.GetRootGameObjects() : null;
            var nativeCount = parent == null ? roots.Length : parent.childCount;
            GameObject NativeAt(int index) => parent == null ? roots[index] : parent.GetChild(index).gameObject;
            var inserted = origin.Before.SiblingIndex;
            if (inserted < 0 || inserted >= nativeCount || NativeAt(inserted) != origin.Owner) return false;
            var extra = nativeCount - siblings.Count - 1;
            // Undo removing all later copies retains the existing solo path.
            var projected = extra > 0 && inserted < siblings.Count;
            if (extra != 0)
            {
                if (inserted > siblings.Count || origin.Following == null || origin.Following.Length != extra ||
                    string.IsNullOrEmpty(origin.Epoch) || origin.Epoch != TeamForgeColliderSyncService.CurrentStructureEpoch ||
                    origin.SharedSiblings == null || origin.SharedSiblings.Length != siblings.Count) return false;
                if (projected && (message.replayed || origin.Before.HierarchyRevision != message.baseRevision ||
                    message.serverRevision != message.baseRevision + 1 || Authority.SessionRevision != message.baseRevision ||
                    ParentLockedByOther(origin.SceneId, parentId))) return false;
                for (var i = 0; i < origin.Following.Length; i++)
                {
                    var next = origin.Following[i];
                    if (!MatchesLocalCopy(NativeAt(inserted + 1 + i), next, out var template, origin, message) ||
                        template != next.Template) return false;
                }
            }
            HashSet<string> keepFlags = null;
            var shifted = new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            for (var i = 0; i < siblings.Count; i++)
            {
                var nativeIndex = i < inserted ? i : i + 1;
                var state = siblings[i];
                if (state.SiblingIndex != i ||
                    !TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out var existing) ||
                    existing != NativeAt(i < inserted ? i : nativeIndex + extra)) return false;
                if (extra != 0)
                {
                    var prior = origin.SharedSiblings[i];
                    if (prior.Owner == null || prior.Owner != existing || prior.Id != state.ObjectId ||
                        prior.Created != state.CreatedRevision || prior.Hierarchy != state.HierarchyRevision ||
                        (i >= inserted && !MatchesStationarySibling(state, existing))) return false;
                }
                if (nativeIndex != i)
                {
                    // The receipt only shifts this sibling; it cannot also
                    // overwrite a local name, checkbox or settings edit made
                    // while the native creation was awaiting approval.
                    if (NameOf(existing) != state.Name) return false;
                    if ((TeamForgeConnectionService.HierarchyActiveStateAvailable &&
                         TeamForgeHierarchyState.TryGetActiveSelf(state.ActiveState, out var desired) &&
                         existing.activeSelf != desired) ||
                        (TeamForgeConnectionService.HierarchyObjectSettingsAvailable &&
                         state.ObjectSettingsDiffer(existing)))
                    {
                        if (extra != 0 || !CanKeepNativeSiblingFlags(origin, message, state, existing)) return false;
                        (keepFlags ??= new HashSet<string>(StringComparer.Ordinal)).Add(state.ObjectId);
                    }
                    var expected = state.Clone();
                    expected.SiblingIndex = nativeIndex;
                    shifted.Add(state.ObjectId, expected);
                }
            }
            var seenNative = false;
            foreach (var state in changed)
            {
                if (state.ObjectId == origin.ObjectId)
                {
                    if (seenNative || state.CreatedRevision != message.serverRevision ||
                        state.HierarchyRevision != message.serverRevision) return false;
                    seenNative = true;
                    continue;
                }
                if (state.SceneId != origin.SceneId || !shifted.TryGetValue(state.ObjectId, out var expected) ||
                    state.CreatedRevision != expected.CreatedRevision ||
                    state.HierarchyRevision != message.serverRevision || !expected.StructuralEquals(state) ||
                    expected.ActiveState != state.ActiveState || expected.Tag != state.Tag ||
                    expected.Layer != state.Layer || expected.StaticFlags != state.StaticFlags ||
                    !expected.Transform.ApproximatelyEquals(state.Transform)) return false;
                shifted.Remove(state.ObjectId);
            }
            if (!seenNative || shifted.Count != 0) return false;
            if (message.deletedObjectIds.Length != 0) return false;
            // A previous local sibling-order draft may not be silently
            // superseded by acknowledging an unrelated native addition.
            if (TeamForgeConnectionService.HierarchySiblingRecoveryAvailable &&
                (!TryRenameScope(out var scope) ||
                 SiblingRecovery.TryGetGroup(scope.Key, origin.SceneId, parentId, out _)))
                return false;
            // The shared model still receives every row. Only the native apply
            // omits the verified suffix: moving it to its interim server index
            // here would move the next unsent copy past it.
            if (projected) nativeChanges = changed.FindAll(row => row.ObjectId == origin.ObjectId);
            // Unity already shifted these objects. Reapplying their unchanged
            // signed flags would also erase local edits and their Undo records.
            else if (keepFlags != null) nativeChanges = changed.FindAll(row => !keepFlags.Contains(row.ObjectId));
            var pose = TeamForgeTransformState.Capture(origin.Owner.transform);
            if (pose == null) return false;
            var keepPose = !pose.ApproximatelyEquals(origin.Before.Transform);
            if (keepPose && !CanKeepPendingNativePose(origin, message, pose)) return false;
            if (keepPose || HasPendingNativeEdit(origin))
            {
                // Project only the native apply. Keep the signed create untouched;
                // after adoption the normal scan submits the latest local edit.
                var index = nativeChanges.FindIndex(row => row.ObjectId == origin.ObjectId);
                if (nativeChanges == changed) nativeChanges = new List<TeamForgeHierarchyState>(changed);
                nativeChanges[index] = nativeChanges[index].Clone();
                nativeChanges[index].Name = NameOf(origin.Owner);
                if (NativeCheckboxChanged(origin))
                    nativeChanges[index].ActiveState = TeamForgeHierarchyState.ActiveStateOf(origin.Owner);
                if (origin.Before.ObjectSettingsDiffer(origin.Owner))
                    nativeChanges[index].CaptureObjectSettings(origin.Owner);
                if (keepPose)
                {
                    nativeChanges[index].Transform = pose;
                    origin.ProjectedPendingPose = true;
                }
            }
            error = string.Empty;
            return true;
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
                if (origin.ProjectedPendingPose && !NativeOriginMatches(origin, catalogApplied: true))
                    PauseHierarchyRecovery("The native pose changed context before Collider admission finished.");
                FinishNativeOrigin(origin);
            }
        }

        private static void FinishNativeOrigin(NativePrimitiveOrigin origin)
        {
            _nativePrimitiveOrigin = null;
            // The Hierarchy ACK and the topology frame can span Editor updates.
            if (origin.Following != null || (origin.Owner != null && HasPendingNativeEdit(origin)))
                _scanScheduled = true;
        }

        internal static bool DeleteSelectedSharedPrimitive(out string error)
        {
            if (TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected)
                return PreserveOfflinePrimitiveDelete(out error);
            if (!TryPrimitiveContext(out var sceneId, out var epoch, out error)) return false;
            var target = Selection.activeGameObject;
            if (target == null || Selection.gameObjects.Length != 1 || IsUnsafePrefabContext(target) ||
                target.scene != SceneManager.GetActiveScene() ||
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
            var scene = SceneManager.GetActiveScene();
            if (PrefabStageUtility.GetCurrentPrefabStage() != null || !TryGetSceneId(scene, out sceneId) ||
                !AuthoritativeSceneIds.Contains(sceneId) ||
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
            PendingByRequestId.Remove(_pendingOperation.RequestId);
            _pendingOperation = null;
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
            { error = "Plane and Quad require Built-in rendering and an updated Coordinator. Local work is preserved."; return false; }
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
            if (!TeamForgePrimitiveTemplateRuntime.IsSupportedEditor(out error)) return false;
            return !TeamForgeObjectIdentity.TryResolveGameObject(state.ObjectId, out var target) ||
                TeamForgePrimitiveTemplateRuntime.ValidateExisting(state.PrimitiveTemplate, target, out error);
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
                if (!IsPrefabModeObject(target) &&
                    (TeamForgeObjectIdentity.TryGetCollaborativeObjectId(target, out var id) && ids.Contains(id) ||
                     IsPreservedNativeDeletion(target, ids) ||
                     // Nobody made it here: it came with a changed Prefab asset.
                     (IsNewInAsset(target) && !TryFindSharedRow(target, out _)))) continue;
                error = "A shared deletion would also remove a local or Prefab object outside the committed subtree. Preserve that object before reconnecting.";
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
            foreach (var pair in deletedByScene)
                foreach (var id in pair.Value)
                    if (!ValidateResolvedDeletion(pair.Key, id, pair.Value, out error, validateNativeSubtree)) return false;
            return true;
        }

        private static bool ValidateResolvedDeletion(string sceneId, string objectId, HashSet<string> ids, out string error,
            bool validateNativeSubtree = true)
        {
            error = string.Empty;
            if (!TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target)) return true;
            if (!TryGetSceneId(target.scene, out var actualSceneId) || actualSceneId != sceneId)
            { error = "Shared primitive deletion resolved to a different local Scene."; return false; }
            // Never delete a modified local surface on a live receipt or
            // a reconnect tombstone (which carries no visual payload).
            var known = Authoritative.TryGet(sceneId, objectId, out var prior);
            if (known && TeamForgeStockSurface.IsTemplate(prior.PrimitiveTemplate))
            {
                if (!TeamForgePrimitiveTemplateRuntime.ValidateExisting(prior.PrimitiveTemplate, target, out error) ||
                    !ValidatePrimitiveDeletionComponents(target, out error)) return false;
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
