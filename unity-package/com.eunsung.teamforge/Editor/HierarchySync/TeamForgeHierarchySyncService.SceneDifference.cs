using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    public static partial class TeamForgeHierarchySyncService
    {
        // What differs here from the shared rows in one open Scene. One change
        // is sent at a time, or what one paste makes or one edit changes on many objects, and what it leaves
        // is found by the next look. Each step returns true when this look is over.
        private sealed class SceneDifference
        {
            private readonly string _sceneId;
            private readonly List<TeamForgeHierarchyState> _previous, _current;
            private readonly Dictionary<string, TeamForgeHierarchyState> _previousById, _currentById;
            private readonly Dictionary<string, GameObject> _objects;
            // By what the last look at the Scenes found.
            private readonly bool _goesOn;
            private HashSet<string> _missingRootIds;
            // Those whose list has something that is not shared yet, so that places in it differ.
            private HashSet<string> _incompleteSiblingGroups;
            private TeamForgeHierarchyState _departing, _movingPlacement;
            private bool _isMoreThanOneMove, _isMoveFirst;
            private Dictionary<string, PrefabPlacement> _prefabPlacements;
            private Dictionary<string, int> _prefabSlots;
            private HashSet<string> _groupsWithUnsharedSlots, _movingSharedGroups;
            private Dictionary<string, int> _lastSharedLocalSlots;

            // A frame in which a teammate gets all of these is still a short one.
            internal const int MaximumAtOnce = 32;
            private int _sent;

            // The shared objects that are not here any more, without what was in them.
            internal List<TeamForgeHierarchyState> MissingRoots { get; private set; }

            internal SceneDifference(string sceneId, List<TeamForgeHierarchyState> previous, Dictionary<string, TeamForgeHierarchyState> previousById,
                List<TeamForgeHierarchyState> current, Dictionary<string, TeamForgeHierarchyState> currentById, Dictionary<string, GameObject> objects, bool goesOn)
            {
                (_sceneId, _previous, _previousById, _current, _currentById, _objects, _goesOn) =
                    (sceneId, previous, previousById, current, currentById, objects, goesOn);
            }

            internal bool SendOne()
            {
                using (TeamForgeConnectionService.BatchRealtime()) return SendNext();
            }

            // Whether another of the same kind can go with it.
            private bool SendWithMore(HierarchyOperationMessage message) =>
                SendOperation(message, isMore: _sent != 0) && ++_sent < MaximumAtOnce && TeamForgeConnectionService.HierarchyBatchesAvailable;

            private bool SendNext() => FindPrefabs() || SendNew() || SendParent() || SendName() || SendActiveState() || SendObjectSettings() ||
                TrySendComponentValueEdit(_current, _objects, TryGetInspectorState, SendWithMore) || SendOrder();

            // Also what moved to another parent.
            internal bool FindMissing()
            {
                Dictionary<string, bool> localTrees = null;
                // A scan can fall between the Hierarchy and Collider frames of a
                // new primitive. Those beside it come after.
                if (_nativePrimitiveOrigin is { Accepted: true } awaiting && awaiting.SceneId == _sceneId)
                    _incompleteSiblingGroups = new HashSet<string> { awaiting.Before.ParentObjectId };
                foreach (var state in _previous)
                {
                    if (_currentById.TryGetValue(state.ObjectId, out var live))
                    {
                        if (live.ParentObjectId != state.ParentObjectId)
                        {
                            if (_departing != null) _isMoreThanOneMove = true;
                            _departing = state;
                            _movingPlacement = live;
                        }
                        // Moving under a local-only tree can shift both its insertion
                        // group and the old group. Do not reorder normal empty creates:
                        // inspect only new trees containing an already shared object.
                        if (live.ParentObjectId != state.ParentObjectId && !string.IsNullOrEmpty(live.ParentObjectId) &&
                            !_previousById.ContainsKey(live.ParentObjectId) && _currentById.TryGetValue(live.ParentObjectId, out var root))
                        {
                            var remaining = _currentById.Count;
                            while (!string.IsNullOrEmpty(root.ParentObjectId) && !_previousById.ContainsKey(root.ParentObjectId) &&
                                _currentById.TryGetValue(root.ParentObjectId, out var ancestor))
                            {
                                if (--remaining == 0)
                                {
                                    PauseHierarchyRecovery("The new parent's local identity chain is ambiguous.");
                                    return true;
                                }
                                root = ancestor;
                            }
                            localTrees ??= new Dictionary<string, bool>();
                            if (!localTrees.TryGetValue(root.ObjectId, out var localOnly))
                            {
                                // The ancestor has children, so cannot be a native primitive.
                                localOnly = _objects.TryGetValue(Key(_sceneId, root.ObjectId), out var owner) &&
                                    !CanShareAsHierarchyOnly(owner);
                                localTrees.Add(root.ObjectId, localOnly);
                            }
                            if (localOnly)
                            {
                                (_incompleteSiblingGroups ??= new HashSet<string>()).Add(state.ParentObjectId);
                                _incompleteSiblingGroups.Add(root.ParentObjectId);
                            }
                        }
                        continue;
                    }
                    if (!string.IsNullOrEmpty(state.ParentObjectId) && !_currentById.ContainsKey(state.ParentObjectId))
                    {
                        continue;
                    }
                    if (PrefabLinks.Retired.Contains(Key(_sceneId, state.ObjectId)) &&
                        (IsTreeLockedByOther(_previous, state) || FirstTaken(_sceneId, state.ObjectId, state.ParentObjectId) != null))
                    {
                        SetStatus($"'{state.Name}' became another kind of object here. It is shared once your teammate no longer has it selected.",
                            $"'{state.Name}'이(가) 여기서 다른 종류의 오브젝트가 됐어요. 팀원이 선택을 풀면 공유돼요.");
                        return true;
                    }
                    if (UnsafePrefabKeys.Contains(Key(_sceneId, state.ObjectId)) && !IsRemovedFromInstance(state))
                    {
                        if (IsGoneFromAsset(state))
                        {
                            (_incompleteSiblingGroups ??= new HashSet<string>()).Add(state.ParentObjectId);
                            NoticeChangedPrefab();
                            continue;
                        }
                        // Unpacked as well: what is left is shared anew, without this one.
                        if (LocalObjectByKey.TryGetValue(Key(_sceneId, state.ParentObjectId), out var rest) && rest != null &&
                            !PrefabUtility.IsPartOfPrefabInstance(rest))
                        {
                            (_incompleteSiblingGroups ??= new HashSet<string>()).Add(state.ParentObjectId);
                            continue;
                        }
                        RevertUnsafeLocalChange(
                            "An object inside a Prefab instance was deleted. Only a whole Prefab instance can be deleted from a shared Scene; undo the deletion or delete the instance from its root.",
                            state.SceneId,
                            state.ObjectId);
                        return true;
                    }
                    (MissingRoots ??= new List<TeamForgeHierarchyState>()).Add(state);
                    (_missingRootIds ??= new HashSet<string>()).Add(state.ObjectId);
                }
                return false;
            }

            internal bool RefusesDeletion()
            {
                // The Collider of a built-in shape is deleted with it, which
                // takes this Scene's Collider collaboration.
                if (MissingRoots == null || !TeamForgeConnectionService.PrimitiveTemplateSyncAvailable || !string.IsNullOrEmpty(ColliderEpochOf(_sceneId))) return false;
                // A shared ancestor cannot need checking twice within this frozen snapshot.
                var visited = new HashSet<string>();
                foreach (var row in _previous)
                {
                    if (string.IsNullOrEmpty(row.PrimitiveTemplate)) continue;
                    var ancestor = row;
                    while (ancestor != null && visited.Add(ancestor.ObjectId))
                    {
                        if (_missingRootIds.Contains(ancestor.ObjectId))
                        {
                            PauseHierarchyRecovery("Restore the native deletion and use Delete Selected Shared Primitive for the shared shape.");
                            return true;
                        }
                        if (string.IsNullOrEmpty(ancestor.ParentObjectId)) break;
                        _previousById.TryGetValue(ancestor.ParentObjectId, out ancestor);
                    }
                }
                return false;
            }

            private bool FindPrefabs()
            {
                // Moving one of them since that look is no reason for another.
                if (_goesOn)
                    foreach (var added in _current)
                    {
                        if (_previousById.ContainsKey(added.ObjectId)) continue;
                        if (!_objects.TryGetValue(Key(_sceneId, added.ObjectId), out var here) || here == null) return true;
                        added.Transform = OwnPose(here, null);
                    }
                // An unmodified instance of a Project Prefab is placed for everyone.
                // As many objects can be gone meanwhile, such as parts that a Prefab lost.
                var isAnyNew = _current.Count > _previous.Count || _current.Exists(row => !_previousById.ContainsKey(row.ObjectId));
                _prefabPlacements = isAnyNew
                    ? FindPrefabPlacements(_sceneId, _current, _previousById, _currentById, _objects) : null;
                if (isAnyNew &&
                    !TryFindNewPrefabSlots(_sceneId, _current, _previousById, _currentById, _objects, _prefabPlacements, out _prefabSlots))
                {
                    PauseHierarchyRecovery("The local Prefab instance could not be distinguished from a shared object.");
                    return true;
                }
                if (_prefabSlots != null)
                {
                    // A new model takes a moment to reach the Coordinator.
                    var isOnItsWay = TeamForgeMediaAssets.IsAnyModelOnItsWay;
                    var message = isOnItsWay ? "The new Prefab instance is shared as soon as its new model is." :
                        "The new Prefab instance and its new local parents were NOT shared. " +
                        (TeamForgeConnectionService.PrefabOverridesAvailable
                            ? "Only an instance of a Prefab in Assets whose changes TeamForge can send "
                            : "Only an instance of a Prefab in Assets with supported changes, placed outside other Prefab instances, ") +
                        "is shared with compatible Editors. Dependent placements stay local. " +
                        "Publish a saved Project baseline to include the Prefab.";
                    var korean = isOnItsWay ? "새로 놓은 Prefab은 새 모델이 팀원에게 가는 대로 공유돼요." : "새로 놓은 Prefab과 그 새 부모가 팀원에게 가지 않았어요. " +
                        "Assets에 있는 Prefab이고 TeamForge가 보낼 수 있는 변경만 있을 때 공유돼요. 내 Scene에는 그대로 있어요.";
                    SetStatus(message, korean);
                    if (!_componentOnlyCreationWarningIssued && !isOnItsWay)
                    {
                        _componentOnlyCreationWarningIssued = true;
                        TeamForgeTeammateNews.Tell(message, korean);
                    }
                    // A withheld move still occupies its old shared slot. Do
                    // not use shifted source indices in the create pass below.
                    if (_departing != null)
                        foreach (var row in _previous)
                            if (_currentById.TryGetValue(row.ObjectId, out var live) && row.ParentObjectId != live.ParentObjectId &&
                                (CountsLocalPrefab(live) || (!string.IsNullOrEmpty(live.ParentObjectId) && !_previousById.ContainsKey(live.ParentObjectId))))
                                (_incompleteSiblingGroups ??= new HashSet<string>()).Add(row.ParentObjectId);
                }
                DecideMoveFirst();
                return false;
            }

            private void DecideMoveFirst()
            {
                // A departing sibling is missing from local creation indices until
                // the move is acknowledged. Prefer the move only if the surviving
                // siblings on both sides are still in their original relative order.
                // Otherwise the insertion can turn one recoverable reorder into two.
                _isMoveFirst = _departing != null && !_isMoreThanOneMove &&
                    (string.IsNullOrEmpty(_movingPlacement.ParentObjectId) ||
                     _previousById.ContainsKey(_movingPlacement.ParentObjectId));
                if (!_isMoveFirst) return;
                var originCreate = false;
                var destinationCreate = false;
                var lastOrigin = -1;
                var lastDestination = -1;
                // Capture already sorts by parent and native sibling index.
                foreach (var row in _current)
                {
                    if (row.ObjectId == _departing.ObjectId) continue;
                    var origin = row.ParentObjectId == _departing.ParentObjectId;
                    if (!origin && row.ParentObjectId != _movingPlacement.ParentObjectId) continue;
                    if (!_previousById.TryGetValue(row.ObjectId, out var prior))
                    {
                        if (origin)
                        {
                            originCreate = true;
                            continue;
                        }
                        // A later insertion already counts the incoming sibling.
                        // A native primitive receipt also requires that sibling
                        // to be present in the shared group before admission.
                        if (!destinationCreate && row.SiblingIndex > _movingPlacement.SiblingIndex)
                        {
                            destinationCreate = true;
                            continue;
                        }
                        _isMoveFirst = false;
                        break;
                    }
                    if (prior.SiblingIndex <= (origin ? lastOrigin : lastDestination))
                    {
                        _isMoveFirst = false;
                        break;
                    }
                    if (origin) lastOrigin = prior.SiblingIndex;
                    else lastDestination = prior.SiblingIndex;
                }
                // Keep mixed insertions and multi-move batches on the existing path.
                _isMoveFirst &= (originCreate != destinationCreate);
            }

            private bool InsertionCountsEarlierLocalComponent(TeamForgeHierarchyState state)
            {
                if (_groupsWithUnsharedSlots?.Contains(state.ParentObjectId) != true) return false;
                if (_lastSharedLocalSlots == null)
                {
                    _lastSharedLocalSlots = new Dictionary<string, int>(StringComparer.Ordinal);
                    // Current rows are sorted by parent and native sibling index.
                    foreach (var row in _current)
                    {
                        if (!_previousById.TryGetValue(row.ObjectId, out var prior)) continue;
                        _lastSharedLocalSlots[row.ParentObjectId] = row.SiblingIndex;
                        if (prior.ParentObjectId == row.ParentObjectId) continue;
                        (_movingSharedGroups ??= new HashSet<string>(StringComparer.Ordinal)).Add(prior.ParentObjectId);
                        _movingSharedGroups.Add(row.ParentObjectId);
                    }
                }
                if (_movingSharedGroups?.Contains(state.ParentObjectId) == true) return true;
                // The server clamps an append to the end of the shared list.
                // Any insertion before a shared sibling would use a different
                // slot if it counted the earlier local-only component tree.
                return _lastSharedLocalSlots.TryGetValue(state.ParentObjectId, out var last) &&
                    state.SiblingIndex < last;
            }

            private bool CountsLocalPrefab(TeamForgeHierarchyState row) =>
                _prefabSlots != null && _prefabSlots.TryGetValue(row.ParentObjectId, out var first) && row.SiblingIndex >= first;

            private bool SendNew()
            {
                // What is in a new object can come before it here.
                for (var sent = -1; sent != _sent;)
                {
                    sent = _sent;
                    if (SendNextNew()) return true;
                }
                return _sent != 0;
            }

            // What comes after it in this look builds on it.
            private bool SendAsNew(HierarchyOperationMessage message, TeamForgeHierarchyState state)
            {
                var isMore = SendWithMore(message);
                _previousById[state.ObjectId] = state;
                foreach (var part in message.prefabParts ?? Array.Empty<TeamForgePrefabPartDto>())
                    if (_currentById.TryGetValue(part.objectId, out var row)) _previousById[part.objectId] = row;
                return isMore;
            }

            private bool SendNextNew()
            {
                // Create parents before children so every destination parent already exists authoritatively.
                foreach (var state in _current)
                {
                    if (_previousById.ContainsKey(state.ObjectId))
                    {
                        continue;
                    }
                    if (!string.IsNullOrEmpty(state.ParentObjectId) && !_previousById.ContainsKey(state.ParentObjectId))
                    {
                        continue;
                    }
                    // Of what is in an object that was sent just now, only plain ones are known well enough.
                    if (_sent != 0 && _objects.TryGetValue(Key(_sceneId, state.ObjectId), out var next) &&
                        _prefabPlacements?.ContainsKey(state.ObjectId) != true && (IsUnsafePrefabContext(next) || IsSharedAsPrimitive(next, state) || !CanShareAsHierarchyOnly(next))) return true;
                    PrefabPlacement placement = null;
                    if (NoRoom.HasAny && HasNoRoom(_objects.GetValueOrDefault(Key(_sceneId, state.ObjectId))))
                    {
                        (_groupsWithUnsharedSlots ??= new HashSet<string>(StringComparer.Ordinal)).Add(state.ParentObjectId);
                        continue;
                    }
                    if (!_objects.TryGetValue(Key(_sceneId, state.ObjectId), out var target) ||
                        (IsUnsafePrefabContext(target) && _prefabPlacements?.TryGetValue(state.ObjectId, out placement) != true))
                    {
                        if (target != null && CountsLocalPrefab(state) && !IsPrefabModeObject(target) &&
                            PrefabUtility.IsOutermostPrefabInstanceRoot(target)) continue;
                        if (IsNewInAsset(target))
                        {
                            NoteReturnedPart(target);
                            (_incompleteSiblingGroups ??= new HashSet<string>()).Add(state.ParentObjectId);
                            NoticeChangedPrefab();
                            continue;
                        }
                        RevertUnsafeLocalChange(
                            "Prefab instance/Prefab Mode Hierarchy creation is outside Phase 4 MVP scope.",
                            state.SceneId,
                            state.ObjectId);
                        return true;
                    }
                    if (CountsLocalPrefab(state)) continue;
                    // These local indices do not yet describe the shared sibling list.
                    if (_incompleteSiblingGroups?.Contains(state.ParentObjectId) == true) continue;
                    if (InsertionCountsEarlierLocalComponent(state))
                    {
                        SetStatus("This insertion stays local because an earlier local-only object changes its shared sibling index.",
                            "새 오브젝트 하나가 아직 공유되지 않았어요. 내 Scene에만 있는 다른 오브젝트가 그 앞에 있어요.");
                        continue;
                    }
                    if (_isMoveFirst && (state.ParentObjectId == _departing.ParentObjectId ||
                        state.ParentObjectId == _movingPlacement.ParentObjectId)) continue;
                    // Generic Hierarchy wire carries only Transform/name/parent. Sending a
                    // new native Cube/Prefab-like component tree through it would create an
                    // invisible/incomplete object on peers while appearing successful here.
                    // Keep the exact local work untouched until a component-aware,
                    // server-authorized operation can represent it.
                    // As it is sent: unpacking can be undone before the answer comes.
                    NotePrefabLink(state, target);
                    if (placement != null)
                    {
                        if (SendAsNew(PrefabPlacementOperation(state, placement), state)) continue;
                        return true;
                    }
                    if (IsSharedAsPrimitive(target, state) || !CanShareAsHierarchyOnly(target))
                    {
                        // A plain earlier insert keeps its true index. A native
                        // M3 receipt still requires complete sibling membership.
                        if (_prefabSlots?.ContainsKey(state.ParentObjectId) == true) continue;
                        // One at a time: each needs its own Collider identity.
                        if (IsHeldGroup(_sceneId, state.ParentObjectId) || _nativePrimitiveOrigin != null)
                        {
                            (_groupsWithUnsharedSlots ??= new HashSet<string>(StringComparer.Ordinal)).Add(state.ParentObjectId);
                            continue;
                        }
                        // A native primitive uses the same signed M3
                        // authority/catalog as the explicit shared menu.
                        // Unsupported graphs remain local; no type name guessing.
                        if (TryShareNativePrimitive(state, target, out var primitiveError)) return true;
                        (_groupsWithUnsharedSlots ??= new HashSet<string>(StringComparer.Ordinal))
                            .Add(state.ParentObjectId);
                        // A recognized primitive that could not be shared owes
                        // the user the exact reason; the generic notice below is
                        // for objects this build cannot represent at all.
                        if (!string.IsNullOrEmpty(primitiveError))
                        {
                            ReportNativePrimitiveShareFailure(state, target, primitiveError);
                            continue;
                        }
                        var message = TeamForgeConnectionService.ComponentEditsAvailable
                            ? "The new GameObject was NOT shared: it or an object under it has something TeamForge cannot share yet, " +
                              "such as a missing script. It stays as it is in your Scene."
                            : "The new local GameObject was NOT shared: ordinary Hierarchy Sync carries " +
                            "plain Transform (and, with compatible Editors, an empty RectTransform, a Directional, Point or " +
                            "Spot Light, a Camera, a Rigidbody or an Audio Source), not UI, Mesh, Renderer, Collider or other Components. " +
                            "Local objects are preserved. Publish a saved Project baseline for " +
                            "component-bearing objects. Default Cube, Sphere, Capsule, Cylinder and stock Plane or Quad " +
                            "can share through Unity’s 3D Object menu with compatible Editors.";
                        if (!_componentOnlyCreationWarningIssued)
                        {
                            _componentOnlyCreationWarningIssued = true;
                            SetStatus(message);
                            TeamForgeTeammateNews.Tell(message, "새 GameObject가 팀원에게 가지 않았어요. 그 오브젝트나 아래에 있는 것 가운데 " +
                                "아직 공유하지 못하는 것이 있어요. 없어진 스크립트가 그 예예요. 내 Scene에는 그대로 있어요.");
                        }
                        // Unsupported local objects stay local, but must not
                        // block independent supported edits in the same Scene.
                        continue;
                    }
                    if (!SendAsNew(CreateOperation("create_object", state, null), state)) return true;
                }
                return false;
            }

            private bool SendParent()
            {
                foreach (var currentState in _current)
                {
                    if (!_previousById.TryGetValue(currentState.ObjectId, out var previousState))
                    {
                        continue;
                    }
                    if (currentState.ParentObjectId != previousState.ParentObjectId)
                    {
                        if (CountsLocalPrefab(currentState))
                        {
                            SetStatus("A local Prefab changes this move's destination index. Preserve the Scene or undo the local placement.",
                                "옮긴 것 하나가 아직 공유되지 않았어요. 내 Scene에만 있는 Prefab이 그 앞에 있어요.");
                            continue;
                        }
                        // New parents that could be shared were submitted above. Do not
                        // send a move to an unknown parent (missing_parent would undo
                        // local work), or let it starve unrelated edits in recovery mode.
                        if (!string.IsNullOrEmpty(currentState.ParentObjectId) &&
                            !_previousById.ContainsKey(currentState.ParentObjectId) &&
                            _objects.TryGetValue(Key(_sceneId, currentState.ObjectId), out var moving) &&
                            !HasPrefabDefinedPlacement(moving))
                        {
                            SetStatus("This move stays local because the new parent is not shared. Undo it or choose a shared parent to resume affected sibling edits.",
                                "옮긴 것 하나가 아직 공유되지 않았어요. 새 부모가 공유되지 않는 오브젝트예요.");
                            continue;
                        }
                        // Nobody can move a part by itself, so this is another instance than teammates have.
                        if (_objects.TryGetValue(Key(_sceneId, currentState.ObjectId), out var part) && !IsPrefabModeObject(part) &&
                            HasPrefabDefinedPlacement(part) && TeamForgeConnectionService.PrefabOverridesAvailable)
                        {
                            if (PrefabLinks.Settled.Add(part)) _scanScheduled = true;
                            continue;
                        }
                        if (_sent != 0 && (!ValidateEditableTarget(_objects, currentState, true, out _) ||
                            ParentLockedByOther(_sceneId, currentState.ParentObjectId))) return true;
                        if (RejectUnsafeParentEdit(_objects, currentState,
                            "Reparent was blocked by another editor's parent lock. Wait for the lock to be released."))
                        {
                            return true;
                        }
                        var moved = currentState;
                        // It can be somewhere else by now.
                        if (_goesOn && _objects.TryGetValue(Key(_sceneId, moved.ObjectId), out var target) && target != null)
                        {
                            moved = moved.Clone();
                            moved.Transform = OwnPose(target, previousState);
                        }
                        if (!SendWithMore(CreateOperation("reparent_object", moved, previousState))) return true;
                    }
                }
                return _sent != 0;
            }

            // Only independent edits may pass a held move. A later scan
            // naturally retries it after the destination becomes shared.
            private bool TryGetSameParentState(TeamForgeHierarchyState row, out TeamForgeHierarchyState shared) =>
                _previousById.TryGetValue(row.ObjectId, out shared) && row.ParentObjectId == shared.ParentObjectId;

            // A scan between native creation and Collider adoption is too
            // early for this object's rename, Active or settings operation.
            private bool TryGetInspectorState(TeamForgeHierarchyState row, out TeamForgeHierarchyState shared) =>
                TryGetSameParentState(row, out shared) &&
                !(_nativePrimitiveOrigin is { Accepted: true } creating &&
                  creating.SceneId == _sceneId && creating.ObjectId == row.ObjectId);

            private bool SendName()
            {
                foreach (var currentState in _current)
                {
                    if (!TryGetInspectorState(currentState, out var previousState))
                    {
                        continue;
                    }
                    if (currentState.Name != previousState.Name)
                    {
                        if (!ValidateEditableTarget(_objects, currentState, false, out var editError))
                        {
                            if (_sent != 0) return true;
                            RevertRefusedEdit("rename_object", editError, currentState.SceneId, currentState.ObjectId);
                            return true;
                        }
                        if (!SendWithMore(CreateOperation("rename_object", currentState, previousState))) return true;
                    }
                }
                return _sent != 0;
            }

            private bool SendActiveState()
            {
                foreach (var currentState in _current)
                {
                    if (!TeamForgeConnectionService.HierarchyActiveStateAvailable ||
                        !TryGetInspectorState(currentState, out var previousState) ||
                        string.IsNullOrEmpty(previousState.ActiveState) ||
                        string.IsNullOrEmpty(currentState.ActiveState) ||
                        currentState.ActiveState == previousState.ActiveState)
                    {
                        continue;
                    }
                    if (!ValidateEditableTarget(_objects, currentState, false, out var activeEditError))
                    {
                        if (_sent != 0) return true;
                        RevertRefusedEdit("set_active_state", activeEditError, currentState.SceneId, currentState.ObjectId);
                        return true;
                    }
                    if (!SendWithMore(CreateOperation("set_active_state", currentState, previousState))) return true;
                }
                return _sent != 0;
            }

            private bool SendObjectSettings()
            {
                foreach (var currentState in _current)
                {
                    if (!TeamForgeConnectionService.HierarchyObjectSettingsAvailable ||
                        !TryGetInspectorState(currentState, out var previousState) ||
                        !previousState.TracksObjectSettings || !currentState.TracksObjectSettings ||
                        (currentState.Tag == previousState.Tag && currentState.Layer == previousState.Layer &&
                         currentState.StaticFlags == previousState.StaticFlags))
                    {
                        continue;
                    }
                    if (!ValidateEditableTarget(_objects, currentState, false, out var settingsEditError))
                    {
                        if (_sent != 0) return true;
                        RevertRefusedEdit("set_object_settings", settingsEditError, currentState.SceneId, currentState.ObjectId);
                        return true;
                    }
                    if (!SendWithMore(CreateOperation("set_object_settings", currentState, previousState))) return true;
                }
                return _sent != 0;
            }

            private bool SendOrder()
            {
                // An object that is only here counts for nobody else, so each one
                // is compared by its place among the shared ones, and sent with it.
                string group = null;
                var place = 0;
                foreach (var row in _current)
                {
                    if (!TryGetSameParentState(row, out var previousState)) continue;
                    if (group != row.ParentObjectId) place = 0;
                    group = row.ParentObjectId;
                    var slot = place++;
                    if (slot == previousState.SiblingIndex || IsHeld(row) || _incompleteSiblingGroups?.Contains(group) == true ||
                        _prefabSlots?.ContainsKey(group) == true) continue;
                    var currentState = row.Clone();
                    currentState.SiblingIndex = slot;
                    FindMovedDown(_previous, _current, _previousById, _objects, ref currentState, ref previousState);
                    MoveBehindPart(_previous, _objects, ref currentState, ref previousState);
                    if (RejectUnsafeParentEdit(_objects, currentState,
                        "Sibling reorder was blocked by another editor's parent lock. Wait for the lock to be released."))
                    {
                        return true;
                    }
                    SendOperation(CreateOperation("reorder_sibling", currentState, previousState));
                    return true;
                }
                return false;
            }
        }
    }
}
