using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Change = EunSung.TeamForge.TeamForgeTeammateChanges.Change;
using Kind = EunSung.TeamForge.TeamForgeTeammateChanges.Kind;

namespace EunSung.TeamForge
{
    // Notes what teammates do in the open Scenes, as it is brought into them, and
    // takes one of it back when the user asks for that (#1143, #650).
    public static partial class TeamForgeHierarchySyncService
    {
        private static class Noting
        {
            // Larger ones are listed, and nothing is kept of them.
            internal const int MaximumObjects = 2000;
            // Who wrote the Component values of a row last.
            internal static readonly Dictionary<string, string> Writers = new Dictionary<string, string>(StringComparer.Ordinal);
            // Who deletes at this moment, and nobody when it was while this Editor was away. Null
            // when what is deleted is not to be noted.
            internal static string Deleting;
        }

        private static Change NewChange(Kind kind, string userId, string sceneId, string objectId, string name) => new Change
        {
            Kind = kind, UserId = userId ?? string.Empty, By = TeammateName(userId), At = TeamForgeTeammateChanges.Now,
            SceneId = sceneId, ObjectId = objectId, Name = name,
        };

        private static string TeammateName(string userId)
        {
            if (string.IsNullOrEmpty(userId)) return string.Empty;
            foreach (var member in TeamForgePresenceService.RemoteMembers())
                if (member.userId == userId) return member.displayName;
            return string.Empty;
        }

        private static TeamForgeComponentValueDto[] One(string path, string value) => new[] { new TeamForgeComponentValueDto { path = path, kind = TeamForgeComponentEdits.Text, value = value } };

        // Before it is brought in. Null when it is nothing that the user would look for.
        private static Change NoteOf(HierarchyAppliedMessage message, List<TeamForgeHierarchyState> changed)
        {
            if (message.replayed || !_receivedSnapshot || message.serverRevision <= _appliedHierarchyRevision) return null;
            var row = changed.Find(state => state.SceneId == message.sceneId && state.ObjectId == message.objectId);
            if (row == null) return null;
            Change Note(Kind kind, TeamForgeComponentValueDto[] before = null, TeamForgeComponentValueDto[] after = null)
            {
                var change = NewChange(kind, message.userId, row.SceneId, row.ObjectId, row.Name);
                change.Before = before ?? change.Before;
                change.After = after ?? change.After;
                return change;
            }
            if (message.kind == "create_object")
            {
                var made = Note(Kind.Made);
                made.ParentId = row.ParentObjectId;
                made.PrefabGuid = row.PrefabAssetGuid;
                return made;
            }
            if (!Authoritative.TryPeekByKey(Key(row.SceneId, row.ObjectId), out var prior)) return null;
            switch (message.kind)
            {
                case "rename_object": return Note(Kind.Renamed, One(TeamForgeTeammateChanges.NamePath, prior.Name), One(TeamForgeTeammateChanges.NamePath, row.Name));
                case "set_active_state": return Note(Kind.Switched, One(TeamForgeTeammateChanges.ActivePath, prior.ActiveState), One(TeamForgeTeammateChanges.ActivePath, row.ActiveState));
                case "set_object_settings": return Note(Kind.Settings, SettingsOf(prior), SettingsOf(row));
                case "reparent_object": return Note(Kind.Placed, PlaceOf(prior), PlaceOf(row));
                case "set_materials":
                    return TeamForgeObjectIdentity.TryResolveGameObject(row.ObjectId, out var target) && MaterialsType.Read(target) is TeamForgeRendererMaterials before && row.Materials != null
                        ? Note(Kind.Materials, SlotsOf(before), SlotsOf(row.Materials)) : null;
                default: return null;
            }
        }

        private static TeamForgeComponentValueDto[] SettingsOf(TeamForgeHierarchyState row) => new[]
        {
            One("tag", row.Tag)[0], One("layer", row.Layer.ToString(CultureInfo.InvariantCulture))[0], One("static", row.StaticFlags.ToString(CultureInfo.InvariantCulture))[0],
        };

        private static TeamForgeComponentValueDto[] PlaceOf(TeamForgeHierarchyState row) => new[]
        {
            One("parent", row.ParentObjectId)[0], One("index", row.SiblingIndex.ToString(CultureInfo.InvariantCulture))[0],
            One(TeamForgeTeammateChanges.PosePath, JsonUtility.ToJson(row.Transform))[0],
        };

        private static TeamForgeComponentValueDto[] SlotsOf(TeamForgeRendererMaterials materials) =>
            materials.ToSlots().Select((slot, index) => One("slot " + index.ToString(CultureInfo.InvariantCulture), slot)[0]).ToArray();

        internal static void NoteTeammatesPose(string userId, string sceneId, string objectId, GameObject target, TeamForgeTransformState pose)
        {
            var before = TeamForgeTransformState.Capture(target.transform);
            if (before == null || before.ApproximatelyEquals(pose)) return;
            var change = NewChange(Kind.Posed, userId, sceneId, objectId, NameOf(target));
            change.Before = One(TeamForgeTeammateChanges.PosePath, JsonUtility.ToJson(before));
            change.After = One(TeamForgeTeammateChanges.PosePath, JsonUtility.ToJson(pose));
            TeamForgeTeammateChanges.Add(change);
        }

        // With what the Component has here now.
        private static void NoteTeammatesValues(Component component, TeamForgeComponentEditDto shared, List<TeamForgeComponentValueDto> write,
            Dictionary<string, TeamForgePropertyValue> current)
        {
            if (current == null || !TryFindSharedRow(component.gameObject, out var row) ||
                !Noting.Writers.TryGetValue(Key(row.SceneId, row.ObjectId), out var userId)) return;
            var change = NewChange(Kind.Values, userId, row.SceneId, row.ObjectId, row.Name);
            (change.Type, change.Index, change.Count) = (shared.type, shared.index, shared.count);
            var before = new List<TeamForgeComponentValueDto>();
            foreach (var value in write)
            {
                if (current.TryGetValue(value.path, out var now)) before.Add(new TeamForgeComponentValueDto { path = value.path, kind = now.Kind, value = now.Text });
                // What a shorter list leaves out.
                if (value.path.EndsWith(".Array.size", StringComparison.Ordinal) && now.Text != value.value)
                    foreach (var pair in current)
                        if (pair.Key.StartsWith(value.path.Substring(0, value.path.Length - 4) + "data[", StringComparison.Ordinal) && !write.Exists(other => other.path == pair.Key))
                            before.Add(new TeamForgeComponentValueDto { path = pair.Key, kind = pair.Value.Kind, value = pair.Value.Text });
            }
            change.Before = before.ToArray();
            change.After = write.ToArray();
            TeamForgeTeammateChanges.Add(change);
        }

        // Before and after a teammate's Components were put on an object and taken from it.
        private static List<(Component Component, string Type, Dictionary<string, TeamForgePropertyValue> Values)> ComponentsBefore(GameObject target, Dictionary<string, int> counts)
        {
            var found = new List<(Component, string, Dictionary<string, TeamForgePropertyValue>)>();
            foreach (var component in target.GetComponents<Component>())
                if (component != null && TeamForgeComponentProperties.TypeNameOf(component) is var type && counts.TryGetValue(type, out var count))
                {
                    TeamForgeComponentProperties.Place(component, out _, out var here);
                    found.Add((component, type, here > count ? TeamForgeComponentProperties.Read(component, SharedIdOf) : null));
                }
            return found;
        }

        private static void NoteTeammatesComponents(TeamForgeHierarchyState row, GameObject target, Dictionary<string, int> counts,
            List<(Component Component, string Type, Dictionary<string, TeamForgePropertyValue> Values)> before)
        {
            if (!Noting.Writers.TryGetValue(Key(row.SceneId, row.ObjectId), out var userId)) return;
            Change Note(Kind kind, string type)
            {
                var change = NewChange(kind, userId, row.SceneId, row.ObjectId, row.Name);
                change.Type = type;
                return change;
            }
            foreach (var (component, type, values) in before)
            {
                if (component != null || values == null) continue;
                var change = Note(Kind.ComponentRemoved, type);
                var all = new List<TeamForgeComponentValueDto>();
                foreach (var pair in values) all.Add(new TeamForgeComponentValueDto { path = pair.Key, kind = pair.Value.Kind, value = pair.Value.Text });
                change.Before = all.ToArray();
                TeamForgeTeammateChanges.Add(change);
            }
            foreach (var component in target.GetComponents<Component>())
                if (component != null && TeamForgeComponentProperties.TypeNameOf(component) is var type && counts.ContainsKey(type) && !before.Exists(known => known.Component == component))
                    TeamForgeTeammateChanges.Add(Note(Kind.ComponentAdded, type));
        }

        // Copies of what a teammate deletes, just before it goes. The user sees none of them.
        private static void NoteDeletions(IReadOnlyList<GameObject> targets)
        {
            if (Noting.Deleting == null) return;
            var named = new HashSet<GameObject>(targets);
            foreach (var target in targets)
            {
                var isInside = false;
                for (var above = target.transform.parent; above != null && !isInside; above = above.parent) isInside = named.Contains(above.gameObject);
                if (isInside || !TryGetSceneId(target.scene, out var sceneId) || (Noting.Deleting.Length == 0 && !LastShared.SceneIds.Contains(sceneId)) || !TeamForgeObjectIdentity.TryGetCanonicalObjectId(target, null, out var objectId)) continue;
                var change = NewChange(Kind.Deleted, Noting.Deleting, sceneId, objectId, NameOf(target));
                change.Objects = target.GetComponentsInChildren<Transform>(true).Length;
                change.IsActive = target.activeSelf;
                change.Pose = TeamForgeTransformState.Capture(target.transform);
                change.SiblingIndex = SiblingIndexOf(target.transform);
                if (target.transform.parent is { } parent && TeamForgeObjectIdentity.TryGetCanonicalObjectId(parent.gameObject, null, out var parentId)) change.ParentId = parentId;
                if (Authoritative.TryPeekByKey(Key(sceneId, objectId), out var row)) change.PrefabGuid = row.PrefabAssetGuid;
                if (change.Objects <= Noting.MaximumObjects) KeepCopy(change, target);
                TeamForgeTeammateChanges.Add(change);
            }
        }

        private static void KeepCopy(Change change, GameObject target)
        {
            if (!(CopyOf(target) is { } copy)) return;
            var (parts, copies) = (PartsOf(target), PartsOf(copy));
            if (parts.Count == copies.Count) change.Ids = parts.ConvertAll(TeamForgeAssetReference.IdOf).ToArray();
            change.Copy = TeamForgeTeammateChanges.PutAway(copy);
        }

        // Turned off, beside it.
        private static GameObject CopyOf(GameObject target)
        {
            var hasPrefab = false;
            foreach (var transform in target.GetComponentsInChildren<Transform>(true)) hasPrefab |= PrefabUtility.IsPartOfPrefabInstance(transform);
            // Instantiate makes plain objects of an instance.
            var copy = hasPrefab ? GameObjectUtility.DuplicateGameObject(target) : UnityEngine.Object.Instantiate(target, target.transform.parent);
            if (copy == null) return null;
            // A script that runs in Edit Mode is not to go on in a copy.
            copy.SetActive(false);
            copy.name = target.name;
            Undo.ClearUndo(copy);
            return copy;
        }

        private static List<UnityEngine.Object> PartsOf(GameObject root)
        {
            var parts = new List<UnityEngine.Object>();
            foreach (var transform in root.GetComponentsInChildren<Transform>(true))
            {
                parts.Add(transform.gameObject);
                // One whose script is missing has its place too.
                parts.AddRange(transform.GetComponents<Component>());
            }
            return parts;
        }

        // The object of it as it is now, or null.
        internal static GameObject FindChanged(Change change) => change.Kind == Kind.Deleted ? (change.Back != null ? change.Back : null)
            : TeamForgeObjectIdentity.TryResolveGameObject(change.ObjectId, out var target) && target != null ? target : null;

        internal static bool IsAnyHere(List<Change> changes) => changes.Exists(change => FindChanged(change) != null);

        internal static void ShowChanged(List<Change> changes)
        {
            var targets = new List<UnityEngine.Object>();
            foreach (var change in changes)
                if (FindChanged(change) is { } target) targets.Add(target);
            if (targets.Count == 0) return;
            Selection.objects = targets.ToArray();
            EditorGUIUtility.PingObject(targets[0]);
        }

        // The one that says most when it did not go for all.
        internal enum TakeBackResult { Done, ChangedSince, Failed, NoObject, InUse, NoScene, NotNow }

        internal static TakeBackResult TakeBack(Change change, bool isSure) => TakeBack(new[] { change }, isSure);

        // As one step for Undo. With `isSure`, also over what was done to them since. One
        // that is back already is left alone, so that the rest can be tried again.
        internal static TakeBackResult TakeBack(IReadOnlyList<Change> changes, bool isSure)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || TeamForgeAnimationPreview.IsOn) return TakeBackResult.NotNow;
            var result = TakeBackResult.Done;
            var back = new Dictionary<string, UnityEngine.Object>(StringComparer.Ordinal);
            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName(TeamForgeEditorLanguage.T("Take back a teammate's change", "팀원이 바꾼 것 되돌리기"));
            // The last one first, so that each finds its place among the others.
            for (var index = changes.Count - 1; index >= 0; index--)
            {
                var change = changes[index];
                if (change.IsTakenBack) continue;
                var one = !TeamForgeTeammateChanges.CanTakeBack(change) ? TakeBackResult.Failed
                    : !TryFindLoadedScene(change.SceneId, out var scene) || !scene.isLoaded ? TakeBackResult.NoScene
                    : change.Kind == Kind.Deleted ? TakeBackDeletion(change, scene, back) : TakeBackEdit(change, isSure);
                change.IsTakenBack = one == TakeBackResult.Done;
                if (change.IsTakenBack) change.UndoGroup = Undo.GetCurrentGroup();
                if (one > result) result = one;
            }
            if (back.Count != 0) AimAgain(back);
            Undo.IncrementCurrentGroup();
            TeamForgeTeammateChanges.Changed();
            _scanScheduled = true;
            return result;
        }

        private static TakeBackResult TakeBackDeletion(Change change, Scene scene, Dictionary<string, UnityEngine.Object> back)
        {
            Transform parent = null;
            if (change.ParentId.Length != 0)
            {
                // What it was in can have been deleted too, and be back by now.
                var above = TeamForgeObjectIdentity.TryResolveGameObject(change.ParentId, out var known) && known != null ? known : null;
                foreach (var other in TeamForgeTeammateChanges.Changes)
                    if (above == null && other.ObjectId == change.ParentId && other.Back != null) above = other.Back;
                if (above != null && above.scene == scene) parent = above.transform;
                if (parent != null && ParentLockedByOther(change.SceneId, change.ParentId)) return TakeBackResult.InUse;
            }
            // The copy stays, for when the user undoes this.
            if (!(CopyOf(change.Copy) is { } target)) return TakeBackResult.Failed;
            change.Back = target;
            TeamForgeTeammateChanges.TakeOut(target, scene);
            if (parent != null) target.transform.SetParent(parent, false);
            // Without its parent it stays where it was in the world.
            if (change.ParentId.Length == 0 || parent != null)
            {
                change.Pose.WritePose(target.transform);
                SetSiblingIndexOf(target.transform, Math.Min(change.SiblingIndex, ChildCountOf(parent, scene) - 1));
            }
            target.SetActive(change.IsActive);
            RecordPrefabOverride(target, target);
            RecordPrefabOverride(target.transform, target);
            Undo.RegisterCreatedObjectUndo(target, Undo.GetCurrentGroupName());
            var parts = PartsOf(target);
            for (var index = 0; index < parts.Count && parts.Count == change.Ids.Length; index++)
                if (change.Ids[index].Length != 0 && parts[index] != null) back[change.Ids[index]] = parts[index];
            EditorSceneManager.MarkSceneDirty(scene);
            return TakeBackResult.Done;
        }

        // What referred to the deleted one says so still, and nobody is there. Now someone is.
        private static void AimAgain(Dictionary<string, UnityEngine.Object> byId)
        {
            for (var index = 0; index < SceneManager.sceneCount; index++)
            {
                var scene = SceneManager.GetSceneAt(index);
                if (!scene.isLoaded) continue;
                foreach (var root in scene.GetRootGameObjects())
                    foreach (var component in root.GetComponentsInChildren<Component>(true))
                    {
                        if (component == null || component is Transform) continue;
                        using var serialized = new SerializedObject(component);
                        var property = serialized.GetIterator();
                        for (var enter = true; property.Next(enter);)
                        {
                            enter = property.propertyType == SerializedPropertyType.Generic;
                            if (TeamForgeAssetReference.IsMissing(property) && byId.TryGetValue(TeamForgeAssetReference.IdOf(property), out var back)) property.objectReferenceValue = back;
                        }
                        serialized.ApplyModifiedProperties();
                    }
            }
        }

        private static TakeBackResult TakeBackEdit(Change change, bool isSure)
        {
            if (!TeamForgeObjectIdentity.TryResolveGameObject(change.ObjectId, out var target) || target == null ||
                !TryGetSceneId(target.scene, out var sceneId) || sceneId != change.SceneId) return TakeBackResult.NoObject;
            if (ParentLockedByOther(change.SceneId, change.ObjectId)) return TakeBackResult.InUse;
            string Value(TeamForgeComponentValueDto[] values, string path) => Array.Find(values, value => value.path == path)?.value ?? string.Empty;
            switch (change.Kind)
            {
                case Kind.Renamed:
                    if (!isSure && NameOf(target) != Value(change.After, TeamForgeTeammateChanges.NamePath)) return TakeBackResult.ChangedSince;
                    Undo.RecordObject(target, Undo.GetCurrentGroupName());
                    target.name = Value(change.Before, TeamForgeTeammateChanges.NamePath);
                    break;
                case Kind.Switched:
                    if (!TeamForgeHierarchyState.TryGetActiveSelf(Value(change.Before, TeamForgeTeammateChanges.ActivePath), out var isActive)) return TakeBackResult.Failed;
                    Undo.RecordObject(target, Undo.GetCurrentGroupName());
                    target.SetActive(isActive);
                    break;
                case Kind.Settings:
                    if (!isSure && (target.tag != Value(change.After, "tag") || NumberOf(change.After, "layer") != target.layer ||
                        NumberOf(change.After, "static") != TeamForgeHierarchyState.StaticFlagsOf(target))) return TakeBackResult.ChangedSince;
                    var before = new TeamForgeHierarchyState { Tag = Value(change.Before, "tag"), Layer = NumberOf(change.Before, "layer"), StaticFlags = NumberOf(change.Before, "static") };
                    if (!before.CanApplyObjectSettings(out _)) return TakeBackResult.Failed;
                    Undo.RecordObject(target, Undo.GetCurrentGroupName());
                    before.ApplyObjectSettings(target);
                    break;
                case Kind.Placed: return TakeBackPlace(change, target, isSure);
                case Kind.Posed:
                    if (!(TeamForgeTeammateChanges.PoseOf(change.Before) is { } pose)) return TakeBackResult.Failed;
                    if (!isSure && TeamForgeTeammateChanges.PoseOf(change.After) is { } left && TeamForgeTransformState.Capture(target.transform)?.ApproximatelyEquals(left) != true)
                        return TakeBackResult.ChangedSince;
                    Undo.RecordObject(target.transform, Undo.GetCurrentGroupName());
                    pose.WritePose(target.transform);
                    RecordPrefabOverride(target.transform, target);
                    break;
                case Kind.Materials:
                    if (!TeamForgeRendererMaterials.TryFromSlots(Array.ConvertAll(change.Before, slot => slot.value), out var materials) ||
                        !((materials as ITeamForgeComponentValues).FindOn(target) is { } renderer) || ((ITeamForgeComponentValues)materials).FirstMissing() != null) return TakeBackResult.Failed;
                    if (!isSure && TeamForgeRendererMaterials.TryFromSlots(Array.ConvertAll(change.After, slot => slot.value), out var theirs) &&
                        (!TeamForgeRendererMaterials.TryCapture(target, out var shown) || !shown.SameAs(theirs))) return TakeBackResult.ChangedSince;
                    Undo.RecordObject(renderer, Undo.GetCurrentGroupName());
                    ((ITeamForgeComponentValues)materials).ApplyTo(target);
                    RecordPrefabOverride(renderer, target);
                    break;
                default: return TakeBackValues(change, target, isSure);
            }
            RecordPrefabOverride(target, target);
            EditorSceneManager.MarkSceneDirty(target.scene);
            return TakeBackResult.Done;
        }

        private static int NumberOf(TeamForgeComponentValueDto[] values, string path) =>
            int.TryParse(Array.Find(values, value => value.path == path)?.value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;

        private static TakeBackResult TakeBackPlace(Change change, GameObject target, bool isSure)
        {
            string Parent(TeamForgeComponentValueDto[] values) => Array.Find(values, value => value.path == "parent")?.value ?? string.Empty;
            if (HasPrefabDefinedPlacement(target)) return TakeBackResult.Failed;
            Transform Find(string id) => id.Length != 0 && TeamForgeObjectIdentity.TryResolveGameObject(id, out var found) && found != null && found.scene == target.scene ? found.transform : null;
            if (!isSure && target.transform.parent != Find(Parent(change.After))) return TakeBackResult.ChangedSince;
            var parent = Find(Parent(change.Before));
            if ((parent == null && Parent(change.Before).Length != 0) || (parent != null && parent.IsChildOf(target.transform))) return TakeBackResult.NoObject;
            if (parent != null && ParentLockedByOther(change.SceneId, Parent(change.Before))) return TakeBackResult.InUse;
            Undo.SetTransformParent(target.transform, parent, Undo.GetCurrentGroupName());
            Undo.RecordObject(target.transform, Undo.GetCurrentGroupName());
            TeamForgeTeammateChanges.PoseOf(change.Before)?.WritePose(target.transform);
            SetSiblingIndexOf(target.transform, Math.Min(NumberOf(change.Before, "index"), ChildCountOf(parent, target.scene) - 1));
            RecordPrefabOverride(target.transform, target);
            EditorSceneManager.MarkSceneDirty(target.scene);
            return TakeBackResult.Done;
        }

        private static TakeBackResult TakeBackValues(Change change, GameObject target, bool isSure)
        {
            var component = change.Kind == Kind.ComponentRemoved ? null : TeamForgeComponentProperties.Find(target, change.Type, change.Index, change.Count);
            if (change.Kind == Kind.ComponentRemoved)
            {
                if (!(Type.GetType(change.Type, throwOnError: false) is { } type) || !TeamForgeComponentProperties.IsShareableOn(target, type)) return TakeBackResult.Failed;
                if (!isSure && Array.Exists(target.GetComponents(type), here => here.GetType() == type)) return TakeBackResult.ChangedSince;
                component = Undo.AddComponent(target, type);
            }
            if (component == null) return TakeBackResult.NoObject;
            if (!isSure && change.Kind == Kind.Values && TeamForgeComponentProperties.Read(component, SharedIdOf) is { } now &&
                Array.Exists(change.After, value => now.TryGetValue(value.path, out var shown) && !shown.Equals(new TeamForgePropertyValue(value.kind, value.value)))) return TakeBackResult.ChangedSince;
            var values = Array.FindAll(change.Before, value => !string.IsNullOrEmpty(value.kind) && value.kind != TeamForgePropertyValue.Local);
            Undo.RegisterCompleteObjectUndo(component, Undo.GetCurrentGroupName());
            TeamForgeComponentProperties.Write(component, values, SharedObject);
            if (component == null) return TakeBackResult.Failed;
            if (TeamForgeProBuilder.Is(component)) TeamForgeProBuilder.MakeMesh(component);
            RecordPrefabOverride(component, target);
            if (TracksComponentEdits && ComponentEdits.Tracker.IsKnown(component)) ComponentEdits.Tracker.NoteChanged(component);
            EditorSceneManager.MarkSceneDirty(target.scene);
            return TakeBackResult.Done;
        }
    }
}
