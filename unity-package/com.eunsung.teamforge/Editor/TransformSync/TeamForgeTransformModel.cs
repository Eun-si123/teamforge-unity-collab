using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    [Serializable]
    public sealed class TeamForgeTransformState
    {
        private const float PositionThresholdSquared = 0.00000001f;
        private const float ScaleThresholdSquared = 0.00000001f;
        private const float RotationThresholdDegrees = 0.01f;
        private static readonly double MinimumRotationDot = Math.Cos(RotationThresholdDegrees * Math.PI / 360d);

        public Vector3 LocalPosition;
        public Quaternion LocalRotation = Quaternion.identity;
        public Vector3 LocalScale = Vector3.one;

        // A UI object's place inside its Canvas. A Screen Space Canvas is as
        // big as each Editor's Game view, so the same localPosition lands in
        // different places; these values are what the Scene file keeps and
        // mean the same on every screen (#1143).
        public bool HasRectLayout;
        public Vector3 AnchoredPosition;
        public Vector2 AnchorMin;
        public Vector2 AnchorMax;
        public Vector2 Pivot;
        public Vector2 SizeDelta;

        public static TeamForgeTransformState Capture(Transform transform)
        {
            if (transform == null)
            {
                return null;
            }

            var state = new TeamForgeTransformState
            {
                LocalPosition = transform.localPosition,
                LocalRotation = transform.localRotation,
                LocalScale = transform.localScale,
            };
            if (transform is RectTransform rect)
            {
                state.HasRectLayout = true;
                if (IsPlacedByItsCanvas(rect)) return PlacedByItsCanvas();
                state.AnchoredPosition = rect.anchoredPosition3D;
                state.AnchorMin = rect.anchorMin;
                state.AnchorMax = rect.anchorMax;
                state.Pivot = rect.pivot;
                state.SizeDelta = rect.sizeDelta;
            }
            return state;
        }

        // A Screen Space Canvas gives its own RectTransform the size of this
        // Editor's Game view. Unity neither saves that nor lets anyone edit it,
        // so it is no pose to share: every Editor reports the same one.
        private static bool IsPlacedByItsCanvas(RectTransform rect) => rect.drivenByObject is Canvas canvas && canvas.renderMode != RenderMode.WorldSpace;

        private static TeamForgeTransformState PlacedByItsCanvas() =>
            new TeamForgeTransformState { HasRectLayout = true, Pivot = new Vector2(0.5f, 0.5f) };

        public static bool TryFromMessage(
            TransformAppliedMessage message,
            out TeamForgeTransformState state,
            out string error)
        {
            state = null;
            if (message == null ||
                !IsFinite(message.localPosition) ||
                !IsFinite(message.localRotation) ||
                !IsFinite(message.localScale))
            {
                error = "Transform message contains invalid numeric data.";
                return false;
            }

            var rotation = new Quaternion(
                message.localRotation.x,
                message.localRotation.y,
                message.localRotation.z,
                message.localRotation.w);
            if (!UsableRotation(rotation))
            {
                error = "Transform rotation is not a usable quaternion.";
                return false;
            }

            var layout = message.hasRectLayout ? message.rectLayout : null;
            if (message.hasRectLayout &&
                (layout == null ||
                 !IsFinite(layout.anchoredPosition) ||
                 !IsFinite(layout.anchorMin) ||
                 !IsFinite(layout.anchorMax) ||
                 !IsFinite(layout.pivot) ||
                 !IsFinite(layout.sizeDelta)))
            {
                error = "Transform message contains an invalid UI layout.";
                return false;
            }

            state = new TeamForgeTransformState
            {
                LocalPosition = ToVector3(message.localPosition),
                LocalRotation = rotation.normalized,
                LocalScale = ToVector3(message.localScale),
            };
            if (layout != null)
            {
                state.HasRectLayout = true;
                state.AnchoredPosition = ToVector3(layout.anchoredPosition);
                state.AnchorMin = ToVector2(layout.anchorMin);
                state.AnchorMax = ToVector2(layout.anchorMax);
                state.Pivot = ToVector2(layout.pivot);
                state.SizeDelta = ToVector2(layout.sizeDelta);
            }
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// When both poses carry a UI layout, the layout decides where the
        /// object sits and localPosition is left out: it changes with the
        /// Game view's size alone, which must not read as a move. Otherwise
        /// localPosition is compared as before.
        /// </summary>
        public bool ApproximatelyEquals(TeamForgeTransformState other)
        {
            if (other == null ||
                !SameRotation(LocalRotation, other.LocalRotation) ||
                (LocalScale - other.LocalScale).sqrMagnitude > ScaleThresholdSquared)
            {
                return false;
            }
            if (!HasRectLayout || !other.HasRectLayout)
            {
                return (LocalPosition - other.LocalPosition).sqrMagnitude <= PositionThresholdSquared;
            }
            return (AnchoredPosition - other.AnchoredPosition).sqrMagnitude <= PositionThresholdSquared &&
                   (AnchorMin - other.AnchorMin).sqrMagnitude <= PositionThresholdSquared &&
                   (AnchorMax - other.AnchorMax).sqrMagnitude <= PositionThresholdSquared &&
                   (Pivot - other.Pivot).sqrMagnitude <= PositionThresholdSquared &&
                   (SizeDelta - other.SizeDelta).sqrMagnitude <= PositionThresholdSquared;
        }

        private static bool UsableRotation(Quaternion rotation)
        {
            var squared = Quaternion.Dot(rotation, rotation);
            return squared >= 0.000001f && squared <= 4f;
        }

        private static double RotationDot(Quaternion a, Quaternion b) =>
            (double)a.x * b.x + (double)a.y * b.y + (double)a.z * b.z + (double)a.w * b.w;

        private static bool SameRotation(Quaternion a, Quaternion b)
        {
            // Quaternion.Angle rounds fine Inspector edits (e.g. 0.05°) to zero.
            // Compare the normalized half-angle cosine in double precision.
            // Squaring also treats q and -q as the same rotation.
            if (!UsableRotation(a) || !UsableRotation(b)) return false;
            var dot = RotationDot(a, b);
            return dot * dot >= RotationDot(a, a) * RotationDot(b, b) * (MinimumRotationDot * MinimumRotationDot);
        }

        internal bool IsValidPose() =>
            TryFromMessage(new TransformAppliedMessage { localPosition = PositionDto(),
                localRotation = RotationDto(), localScale = ScaleDto(),
                hasRectLayout = HasRectLayout, rectLayout = HasRectLayout ? RectLayoutDto() : null }, out _, out _);

        // A pending review also preserves newer edits below the ordinary send
        // threshold. The Game view's derived localPosition is not an authored field.
        internal bool SameAuthoredLayout(TeamForgeTransformState other) =>
            AnchoredPosition.Equals(other.AnchoredPosition) && AnchorMin.Equals(other.AnchorMin) &&
            AnchorMax.Equals(other.AnchorMax) && Pivot.Equals(other.Pivot) && SizeDelta.Equals(other.SizeDelta);

        internal TeamForgeTransformState WithNewLayout()
        {
            var pose = Clone();
            var middle = new Vector2(0.5f, 0.5f);
            (pose.HasRectLayout, pose.AnchoredPosition, pose.AnchorMin, pose.AnchorMax, pose.Pivot, pose.SizeDelta) =
                (true, LocalPosition, middle, middle, middle, new Vector2(100f, 100f));
            return pose;
        }

        public TeamForgeTransformState Clone()
        {
            return (TeamForgeTransformState)MemberwiseClone();
        }

        public TeamForgeRectLayoutDto RectLayoutDto()
        {
            return new TeamForgeRectLayoutDto
            {
                anchoredPosition = FromVector3(AnchoredPosition),
                anchorMin = FromVector2(AnchorMin),
                anchorMax = FromVector2(AnchorMax),
                pivot = FromVector2(Pivot),
                sizeDelta = FromVector2(SizeDelta),
            };
        }

        /// <summary>
        /// Applies an authoritative Transform without adding a local Undo step.
        /// A changed value always clears the target's local Undo history, so an
        /// older local value cannot later overwrite the shared one. An unchanged
        /// value clears it too, unless <paramref name="keepLocalUndoWhenUnchanged"/>
        /// says that the shared value is still the local user's own last edit:
        /// then Ctrl+Z keeps undoing that user's own work, which is sent again
        /// through the usual Lock path (#650).
        /// </summary>
        public static bool ApplyRemote(
            GameObject target,
            TeamForgeTransformState state,
            bool keepLocalUndoWhenUnchanged = false) =>
            ApplyRemoteCore(target, state, keepLocalUndoWhenUnchanged, exactReviewedLayout: false);

        // A reviewed resize may be smaller than the send threshold. Skipping
        // its restore would strand the submitted layout behind the live guard.
        internal static bool ApplyReviewedRemote(GameObject target, TeamForgeTransformState state,
            bool keepLocalUndoWhenUnchanged = false) =>
            ApplyRemoteCore(target, state, keepLocalUndoWhenUnchanged, exactReviewedLayout: true);

        private static bool ApplyRemoteCore(GameObject target, TeamForgeTransformState state,
            bool keepLocalUndoWhenUnchanged, bool exactReviewedLayout)
        {
            if (target == null || state == null || !target.scene.IsValid() || !target.scene.isLoaded)
            {
                return false;
            }

            if (state.HasRectLayout && !exactReviewedLayout && !(target.transform is RectTransform))
                using (TeamForgeRemoteApplyScope.Enter())
                {
                    ClearLocalUndo(target);
                    AsUi(target.transform);
                }
            var current = Capture(target.transform);
            var reviewedLayout = exactReviewedLayout && state.HasRectLayout;
            if (reviewedLayout && (current == null || !current.HasRectLayout ||
                !current.IsValidPose() || !state.IsValidPose())) return false;
            if (current != null && current.ApproximatelyEquals(state) &&
                (!reviewedLayout || current.SameAuthoredLayout(state)))
            {
                if (!keepLocalUndoWhenUnchanged)
                {
                    using (TeamForgeRemoteApplyScope.Enter())
                    {
                        ClearLocalUndo(target);
                    }
                }
                return true;
            }

            using (TeamForgeRemoteApplyScope.Enter())
            {
                // A local Undo record created before this authoritative remote value could
                // otherwise resurrect stale state later. Clear only this target's history.
                if (!reviewedLayout) ClearLocalUndo(target);
                if (state.HasRectLayout && target.transform is RectTransform rect)
                {
                    WriteRectLayout(rect, state);
                    if (reviewedLayout && Capture(rect)?.SameAuthoredLayout(state) != true)
                    {
                        // Unity can coalesce tiny assignments. Do not report an
                        // exact write or erase Undo if the authored values did not land.
                        if (rect == null || target == null || !target.scene.IsValid() || !target.scene.isLoaded) return false;
                        WriteRectLayout(rect, current);
                        if (rect != null && target != null && target.scene.IsValid() && target.scene.isLoaded &&
                            Capture(rect)?.SameAuthoredLayout(current) != true)
                        {
                            if (PrefabUtility.IsPartOfPrefabInstance(target))
                                PrefabUtility.RecordPrefabInstancePropertyModifications(rect);
                            EditorSceneManager.MarkSceneDirty(target.scene);
                            TeamForgeDiagnostics.Warning("A reviewed UI layout did not apply exactly; inspect this target before saving.");
                        }
                        return false;
                    }
                }
                else
                {
                    target.transform.localPosition = state.LocalPosition;
                }
                if (reviewedLayout) ClearLocalUndo(target);
                target.transform.localRotation = state.LocalRotation;
                target.transform.localScale = state.LocalScale;
                if (PrefabUtility.IsPartOfPrefabInstance(target))
                {
                    PrefabUtility.RecordPrefabInstancePropertyModifications(target.transform);
                }
                EditorSceneManager.MarkSceneDirty(target.scene);
            }
            return true;
        }

        /// <summary>
        /// Writes this pose to a Transform with no Undo or dirty bookkeeping.
        /// A UI object takes the anchored layout, which means the same on
        /// every Game view size; anything else takes localPosition (#1143).
        /// </summary>
        internal void WritePose(Transform transform)
        {
            if (HasRectLayout) transform = AsUi(transform);
            if (HasRectLayout && transform is RectTransform rect) WriteRectLayout(rect, this);
            else transform.localPosition = LocalPosition;
            transform.localRotation = LocalRotation;
            transform.localScale = LocalScale;
        }

        // It stays UI where it was made, also after the UI Component is gone that made it so.
        // Nothing but its layout tells others then. A Prefab instance is as its Prefab is.
        private static Transform AsUi(Transform transform) =>
            transform is RectTransform || PrefabUtility.IsPartOfPrefabInstance(transform) ? transform
                : transform.gameObject.AddComponent<RectTransform>() is { } ui && ui != null ? ui : transform;

        private static void WriteRectLayout(RectTransform rect, TeamForgeTransformState state)
        {
            // Anchors and pivot first: anchoredPosition and sizeDelta are measured from them.
            rect.anchorMin = state.AnchorMin;
            rect.anchorMax = state.AnchorMax;
            rect.pivot = state.Pivot;
            rect.sizeDelta = state.SizeDelta;
            rect.anchoredPosition3D = state.AnchoredPosition;
            // A Layout Group places it by the size of this Editor's Game view, and does not notice that it was moved.
            if (rect.drivenByObject != null && !(rect.drivenByObject is Canvas)) LayoutAgain.Value?.Invoke(rect);
        }

        // Unity's UI package is not in every Project.
        private static readonly Lazy<Action<RectTransform>> LayoutAgain = new Lazy<Action<RectTransform>>(() =>
            Type.GetType("UnityEngine.UI.LayoutRebuilder, UnityEngine.UI")?.GetMethod("MarkLayoutForRebuild", new[] { typeof(RectTransform) }) is { } mark
                ? (Action<RectTransform>)Delegate.CreateDelegate(typeof(Action<RectTransform>), mark) : null);

        private static void ClearLocalUndo(GameObject target)
        {
            Undo.ClearUndo(target.transform);
            Undo.ClearUndo(target);
        }

        public TeamForgeVector3Dto PositionDto()
        {
            return FromVector3(LocalPosition);
        }

        public TeamForgeQuaternionDto RotationDto()
        {
            return new TeamForgeQuaternionDto
            {
                x = LocalRotation.x,
                y = LocalRotation.y,
                z = LocalRotation.z,
                w = LocalRotation.w,
            };
        }

        public TeamForgeVector3Dto ScaleDto()
        {
            return FromVector3(LocalScale);
        }

        private static TeamForgeVector3Dto FromVector3(Vector3 value)
        {
            return new TeamForgeVector3Dto { x = value.x, y = value.y, z = value.z };
        }

        private static Vector3 ToVector3(TeamForgeVector3Dto value)
        {
            return new Vector3(value.x, value.y, value.z);
        }

        private static TeamForgeVector2Dto FromVector2(Vector2 value)
        {
            return new TeamForgeVector2Dto { x = value.x, y = value.y };
        }

        private static Vector2 ToVector2(TeamForgeVector2Dto value)
        {
            return new Vector2(value.x, value.y);
        }

        private static bool IsFinite(TeamForgeVector2Dto value)
        {
            return value != null && IsCoordinate(value.x) && IsCoordinate(value.y);
        }

        private static bool IsFinite(TeamForgeVector3Dto value)
        {
            return value != null &&
                   IsCoordinate(value.x) &&
                   IsCoordinate(value.y) &&
                   IsCoordinate(value.z);
        }

        private static bool IsFinite(TeamForgeQuaternionDto value)
        {
            return value != null &&
                   IsCoordinate(value.x) &&
                   IsCoordinate(value.y) &&
                   IsCoordinate(value.z) &&
                   IsCoordinate(value.w);
        }

        private static bool IsCoordinate(float value)
        {
            return !float.IsNaN(value) &&
                   !float.IsInfinity(value) &&
                   Mathf.Abs(value) <= 1000000000f;
        }
    }

    public static class TeamForgeRemoteApplyScope
    {
        private static int _depth;

        public static bool IsActive => _depth > 0;

        public static IDisposable Enter()
        {
            // What a tool or script changed in this frame is an edit of this user. Unity looks for
            // it only later, and ClearUndo makes it forget that: nobody would hear of the change.
            if (_depth == 0) Undo.FlushUndoRecordObjects();
            _depth += 1;
            return new Scope();
        }

        private sealed class Scope : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _depth = Math.Max(0, _depth - 1);
            }
        }
    }

    internal enum TeamForgeTransformSelectionRejection
    {
        None,
        PlayMode,
        NoSelection,
        MultipleSelection,
        PrefabStage,
        AwaitingHierarchySnapshot,
        SceneIdentityUnavailable,
        ObjectIdentityUnavailable,
        ParentIdentityUnavailable,
        HierarchyBlocked,
        BaselineMissing,
        ParentMismatch,
        ProtectedConflict,
    }

    internal sealed class TeamForgeTransformSelectionResolution
    {
        internal TeamForgeTransformSelectionResolution(
            GameObject target,
            string sceneId,
            string objectId,
            string parentObjectId,
            TeamForgeTransformSelectionRejection rejection)
        {
            Target = target;
            SceneId = sceneId ?? string.Empty;
            ObjectId = objectId ?? string.Empty;
            ParentObjectId = parentObjectId ?? string.Empty;
            Rejection = rejection;
        }

        public GameObject Target { get; }
        public string SceneId { get; }
        public string ObjectId { get; }
        public string ParentObjectId { get; }
        public TeamForgeTransformSelectionRejection Rejection { get; }
        public bool HasCanonicalObjectIdentity =>
            Target != null &&
            !string.IsNullOrWhiteSpace(SceneId) &&
            !string.IsNullOrWhiteSpace(ObjectId);
        public bool CanTrack => Rejection == TeamForgeTransformSelectionRejection.None;
    }

    public sealed class TeamForgeObjectBaselineRegistry
    {
        private readonly Dictionary<string, Dictionary<string, string>> _objectsByScene =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

        public bool RegisterCleanSceneIfMissing(Scene scene, out string error)
        {
            if (scene.IsValid() && !string.IsNullOrWhiteSpace(scene.path))
            {
                var sceneId = AssetDatabase.AssetPathToGUID(scene.path);
                if (!string.IsNullOrWhiteSpace(sceneId) && _objectsByScene.ContainsKey(sceneId))
                {
                    error = string.Empty;
                    return true;
                }
            }
            return RegisterCleanScene(scene, out error);
        }

        public bool RegisterCleanScene(Scene scene, out string error)
        {
            if (!scene.IsValid() || !scene.isLoaded || string.IsNullOrWhiteSpace(scene.path))
            {
                error = "Scene must be loaded and saved before its collaboration baseline is captured.";
                return false;
            }
            if (TeamForgeSceneEdits.CanBeIn(scene))
            {
                error = "Scene has unsaved changes; reload or save and reopen it before joining Transform Sync.";
                return false;
            }

            var sceneId = AssetDatabase.AssetPathToGUID(scene.path);
            if (string.IsNullOrWhiteSpace(sceneId))
            {
                error = "Scene Asset GUID could not be resolved.";
                return false;
            }

            var objectIds = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var transform in root.GetComponentsInChildren<Transform>(true))
                {
                    var gameObject = transform.gameObject;
                    if (PrefabStageUtility.GetPrefabStage(gameObject) == null &&
                        TeamForgeObjectIdentity.TryGetGlobalObjectId(gameObject, out var objectId) &&
                        TryGetParentObjectId(gameObject, out var parentObjectId))
                    {
                        objectIds[objectId] = parentObjectId;
                    }
                }
            }

            _objectsByScene[sceneId] = objectIds;
            error = string.Empty;
            return true;
        }

        public bool Contains(string sceneId, string objectId)
        {
            return !string.IsNullOrWhiteSpace(sceneId) &&
                   !string.IsNullOrWhiteSpace(objectId) &&
                   _objectsByScene.TryGetValue(sceneId, out var objectIds) &&
                   objectIds.ContainsKey(objectId);
        }

        public bool TryGetCanonicalObjectId(string sceneId, GameObject target, out string objectId)
        {
            objectId = string.Empty;
            if (target == null || string.IsNullOrWhiteSpace(sceneId))
            {
                return false;
            }

            // A logical ID is canonical only when it belongs to the current connection
            // identity epoch and Hierarchy authority has inserted the exact key into this
            // Transform baseline. A persisted Library alias alone never authorizes wire use.
            return TeamForgeObjectIdentity.TryGetCanonicalObjectId(
                target,
                logicalId => Contains(sceneId, logicalId),
                out objectId);
        }

        public bool TryGetCanonicalParentObjectId(
            string sceneId,
            GameObject target,
            out string parentObjectId)
        {
            parentObjectId = string.Empty;
            if (target == null)
            {
                return false;
            }

            var parent = target.transform.parent;
            return parent == null ||
                   TryGetCanonicalObjectId(sceneId, parent.gameObject, out parentObjectId);
        }

        public bool MatchesParent(string sceneId, string objectId, string parentObjectId)
        {
            return _objectsByScene.TryGetValue(sceneId ?? string.Empty, out var objectIds) &&
                   objectIds.TryGetValue(objectId ?? string.Empty, out var baselineParentObjectId) &&
                   baselineParentObjectId == (parentObjectId ?? string.Empty);
        }

        public void Upsert(string sceneId, string objectId, string parentObjectId)
        {
            if (string.IsNullOrWhiteSpace(sceneId) || string.IsNullOrWhiteSpace(objectId))
            {
                return;
            }
            if (!_objectsByScene.TryGetValue(sceneId, out var objectIds))
            {
                objectIds = new Dictionary<string, string>(StringComparer.Ordinal);
                _objectsByScene[sceneId] = objectIds;
            }
            objectIds[objectId] = parentObjectId ?? string.Empty;
        }

        public void Remove(string sceneId, string objectId)
        {
            if (!_objectsByScene.TryGetValue(sceneId ?? string.Empty, out var objectIds))
            {
                return;
            }
            objectIds.Remove(objectId ?? string.Empty);
            if (objectIds.Count == 0)
            {
                _objectsByScene.Remove(sceneId ?? string.Empty);
            }
        }

        public List<TeamForgeBaselineEntry> Snapshot()
        {
            var entries = new List<TeamForgeBaselineEntry>();
            foreach (var scene in _objectsByScene)
            {
                foreach (var pair in scene.Value)
                {
                    entries.Add(new TeamForgeBaselineEntry
                    {
                        sceneId = scene.Key,
                        objectId = pair.Key,
                        parentObjectId = pair.Value,
                    });
                }
            }
            return entries;
        }

        public void ReplaceAll(IEnumerable<TeamForgeBaselineEntry> entries)
        {
            _objectsByScene.Clear();
            if (entries == null)
            {
                return;
            }

            foreach (var entry in entries)
            {
                if (entry == null ||
                    string.IsNullOrWhiteSpace(entry.sceneId) ||
                    string.IsNullOrWhiteSpace(entry.objectId))
                {
                    continue;
                }
                if (!_objectsByScene.TryGetValue(entry.sceneId, out var objectIds))
                {
                    objectIds = new Dictionary<string, string>(StringComparer.Ordinal);
                    _objectsByScene.Add(entry.sceneId, objectIds);
                }
                objectIds[entry.objectId] = entry.parentObjectId ?? string.Empty;
            }
        }

        public void Clear()
        {
            _objectsByScene.Clear();
        }

        private static bool TryGetParentObjectId(GameObject gameObject, out string parentObjectId)
        {
            parentObjectId = string.Empty;
            var parent = gameObject == null ? null : gameObject.transform.parent;
            return gameObject != null &&
                   (parent == null ||
                    TeamForgeObjectIdentity.TryGetGlobalObjectId(parent.gameObject, out parentObjectId));
        }
    }

    [Serializable]
    public sealed class TeamForgeBaselineEntry
    {
        public string sceneId;
        public string objectId;
        public string parentObjectId;
    }

    public sealed class TeamForgeLockRegistry
    {
        private const long MaximumUnixMilliseconds = 253402300799999;

        private readonly Dictionary<string, TeamForgeLockRecord> _locks =
            new Dictionary<string, TeamForgeLockRecord>(StringComparer.Ordinal);

        public event Action Changed;

        public int Count => _locks.Count;
        public long Version { get; private set; }

        public bool ReplaceAll(IEnumerable<TeamForgeLockRecord> locks, out string error)
        {
            var replacement = new Dictionary<string, TeamForgeLockRecord>(StringComparer.Ordinal);
            if (locks != null)
            {
                foreach (var lockState in locks)
                {
                    if (!TryValidate(lockState, out error))
                    {
                        return false;
                    }

                    var key = Key(lockState.sceneId, lockState.objectId);
                    if (replacement.ContainsKey(key))
                    {
                        error = "Lock snapshot contains a duplicate Scene/Object pair.";
                        return false;
                    }
                    replacement.Add(key, lockState);
                }
            }

            _locks.Clear();
            foreach (var pair in replacement)
            {
                _locks.Add(pair.Key, pair.Value);
            }
            error = string.Empty;
            Version += 1;
            Changed?.Invoke();
            return true;
        }

        public bool Upsert(TeamForgeLockRecord lockState, out string error)
        {
            if (!TryValidate(lockState, out error))
            {
                return false;
            }

            _locks[Key(lockState.sceneId, lockState.objectId)] = lockState;
            Version += 1;
            Changed?.Invoke();
            return true;
        }

        public bool Remove(string sceneId, string objectId)
        {
            if (!_locks.Remove(Key(sceneId, objectId)))
            {
                return false;
            }

            Version += 1;
            Changed?.Invoke();
            return true;
        }

        public bool TryGet(string sceneId, string objectId, out TeamForgeLockRecord lockState)
        {
            return _locks.TryGetValue(Key(sceneId, objectId), out lockState);
        }

        public List<TeamForgeLockRecord> Snapshot()
        {
            return new List<TeamForgeLockRecord>(_locks.Values);
        }

        public void Clear()
        {
            if (_locks.Count == 0)
            {
                return;
            }

            _locks.Clear();
            Version += 1;
            Changed?.Invoke();
        }

        public static bool TryValidate(TeamForgeLockRecord lockState, out string error)
        {
            if (lockState == null ||
                !ValidText(lockState.sceneId, 128) ||
                !ValidText(lockState.objectId, 512) ||
                !ValidText(lockState.ownerUserId, 128) ||
                !ValidText(lockState.ownerConnectionId, 128) ||
                !ValidText(lockState.ownerDisplayName, 64) ||
                lockState.expiresAtUnixMs < 0 ||
                lockState.expiresAtUnixMs > MaximumUnixMilliseconds ||
                string.IsNullOrWhiteSpace(lockState.ownerColor) ||
                lockState.ownerColor.Length != 7 ||
                !ColorUtility.TryParseHtmlString(lockState.ownerColor, out _))
            {
                error = "Lock state is invalid.";
                return false;
            }

            error = string.Empty;
            return true;
        }

        private static string Key(string sceneId, string objectId)
        {
            return (sceneId ?? string.Empty) + "\n" + (objectId ?? string.Empty);
        }

        private static bool ValidText(string value, int maximumLength)
        {
            var candidate = value?.Trim() ?? string.Empty;
            if (candidate.Length == 0 || candidate.Length > maximumLength)
            {
                return false;
            }
            foreach (var character in candidate)
            {
                if (char.IsControl(character))
                {
                    return false;
                }
            }
            return true;
        }
    }
}
