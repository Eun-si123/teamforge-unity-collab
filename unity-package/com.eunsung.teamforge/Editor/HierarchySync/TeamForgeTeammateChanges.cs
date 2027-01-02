using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // What teammates did in the open Scenes and to shared assets while this Editor was there, so that
    // the user sees who changed what and can take one of it back (#1143, #650).
    // It is known only here, and until Unity is closed. Taking something back is an
    // edit of this user like any other, so Undo and the locks go for it too.
    internal sealed class TeamForgeTeammateChanges : ScriptableSingleton<TeamForgeTeammateChanges>
    {
        internal enum Kind { Deleted, Made, Renamed, Switched, Settings, Placed, Posed, Values, Materials, ComponentAdded, ComponentRemoved, Asset, File }

        [Serializable]
        internal sealed class Change
        {
            public Kind Kind;
            // The name of the teammate, or empty when it happened while this Editor was away.
            public string By = string.Empty;
            public string UserId = string.Empty;
            public long At;
            // The same for what was done to several objects at once.
            public int Together;
            public string SceneId = string.Empty;
            // Of an asset the reference to it, and of a file its GUID.
            public string ObjectId = string.Empty;
            public string Name = string.Empty;
            // Which Component, as in TeamForgeComponentEditDto.
            public string Type = string.Empty;
            public int Index;
            public int Count;
            // One without a `kind` was not there.
            public TeamForgeComponentValueDto[] Before = Array.Empty<TeamForgeComponentValueDto>();
            public TeamForgeComponentValueDto[] After = Array.Empty<TeamForgeComponentValueDto>();
            // Of one that was deleted or made: where, and from which Prefab.
            public string ParentId = string.Empty;
            public string PrefabGuid = string.Empty;
            // What a teammate deleted, as it was here.
            public GameObject Copy;
            public int Objects;
            public bool IsActive;
            public int SiblingIndex;
            public TeamForgeTransformState Pose;
            // What Unity called each object and Component of it, in the order of PartsOf.
            public string[] Ids = Array.Empty<string>();
            public bool IsTakenBack;
            // The step for Undo that took it back, and for one that was deleted, what is there again.
            public int UndoGroup;
            public GameObject Back;
            public int Size;
        }

        internal const int MaximumChanges = 2000;
        private const int MaximumCharacters = 4000000;
        private const int MaximumKeptObjects = 4000;
        // A drag, or a slider, is one change. So is a Prefab instance that an Editor makes anew.
        private const long SameChangeSeconds = 60;
        private const long TogetherSeconds = 3;

        [SerializeField] private List<Change> _changes = new List<Change>();
        [SerializeField] private string _session = string.Empty;
        [SerializeField] private int _lastTogether;

        private static Scene _shelf;

        internal static IReadOnlyList<Change> Changes => instance._changes;
        // Goes up with each change, for windows that show them.
        internal static int Version { get; private set; }

        internal static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        internal static void Join(string session)
        {
            if (TeamForgeConnectionService.IsSameSession(session, instance._session)) return;
            Clear();
            instance._session = session;
        }

        internal static void Clear()
        {
            foreach (var change in instance._changes) Forget(change);
            instance._changes.Clear();
            Version++;
        }

        internal static void Dismiss(Change change)
        {
            if (!instance._changes.Remove(change)) return;
            Forget(change);
            Version++;
        }

        internal static void Changed() => Version++;

        internal static void Add(Change change)
        {
            var changes = instance._changes;
            Version++;
            change.Size = SizeOf(change);
            // The last one of this object, when it is the same teammate's and not long ago.
            var index = changes.FindLastIndex(other => other.ObjectId == change.ObjectId && other.SceneId == change.SceneId);
            var last = index < 0 || changes[index].UserId != change.UserId || changes[index].IsTakenBack ||
                change.At - changes[index].At > SameChangeSeconds ? null : changes[index];
            // Whatever is done to it then is still the making of it.
            if (last?.Kind == Kind.Made && change.Kind != Kind.Deleted)
            {
                last.Name = change.Name;
                last.At = change.At;
                return;
            }
            if (last?.Kind == Kind.ComponentAdded && change.Kind == Kind.Values && last.Type == change.Type) return;
            if (last?.Kind == Kind.Made && change.Kind == Kind.Deleted)
            {
                changes.RemoveAt(index);
                Forget(change);
                return;
            }
            if (change.Kind == Kind.Made && BringsBack(change) is { } gone)
            {
                changes.Remove(gone);
                Forget(gone);
                return;
            }
            // Of several kinds at once, as a name and a place, each has its own.
            index = changes.FindLastIndex(other => other.ObjectId == change.ObjectId && other.SceneId == change.SceneId &&
                other.Kind == change.Kind && other.Type == change.Type && other.Index == change.Index);
            if (index >= 0 && IsOneWith(changes, index, change))
            {
                var merged = changes[index];
                changes.RemoveAt(index);
                Merge(merged, change);
                // Back to what it was.
                if (merged.Before.Length != 0 && Same(merged.Before, merged.After)) return;
                change = merged;
            }
            else change.Together = changes.Count != 0 && IsTogether(changes[changes.Count - 1], change) ? changes[changes.Count - 1].Together : ++instance._lastTogether;
            changes.Add(change);
            Trim();
        }

        // Several that are selected are deleted, moved or changed one after the other.
        private static bool IsTogether(Change last, Change change)
        {
            if (last.Kind != change.Kind || last.UserId != change.UserId || last.SceneId != change.SceneId || last.Type != change.Type || last.IsTakenBack ||
                change.At - last.At > TogetherSeconds) return false;
            return change.Kind == Kind.Deleted || change.Kind == Kind.Made || change.Kind == Kind.Posed || change.Kind == Kind.Placed ||
                (change.Kind != Kind.Renamed && Same(last.After, change.After));
        }

        private static bool IsOneWith(List<Change> changes, int index, Change change)
        {
            var before = changes[index];
            if (before.UserId != change.UserId || before.IsTakenBack || before.Count != change.Count || change.At - before.At > SameChangeSeconds) return false;
            // Not when someone else was at it in between.
            for (var next = index + 1; next < changes.Count; next++)
                if (changes[next].ObjectId == change.ObjectId && changes[next].SceneId == change.SceneId && changes[next].UserId != change.UserId) return false;
            return change.Kind != Kind.Deleted && change.Kind != Kind.ComponentAdded && change.Kind != Kind.ComponentRemoved;
        }

        // An Undo of the deletion, and an instance of which the Prefab changed, make a new object in its place.
        private static Change BringsBack(Change made) => instance._changes.FindLast(other => other.Kind == Kind.Deleted && !other.IsTakenBack &&
            other.UserId == made.UserId && other.SceneId == made.SceneId && other.Name == made.Name && made.At - other.At <= SameChangeSeconds &&
            other.ParentId == made.ParentId && other.PrefabGuid == made.PrefabGuid);

        private static void Merge(Change into, Change change)
        {
            var before = into.Before.ToList();
            foreach (var value in change.Before)
                if (!before.Exists(known => known.path == value.path)) before.Add(value);
            var after = change.After.ToList();
            foreach (var value in into.After)
                if (!after.Exists(known => known.path == value.path)) after.Add(value);
            into.Before = before.ToArray();
            into.After = after.ToArray();
            into.Name = change.Name;
            into.At = change.At;
            into.Size = SizeOf(into);
        }

        // What `write` is about to replace, with what a shorter list leaves out.
        internal static TeamForgeComponentValueDto[] Replaced(List<TeamForgeComponentValueDto> write, Dictionary<string, TeamForgePropertyValue> current)
        {
            var before = new List<TeamForgeComponentValueDto>();
            foreach (var value in write)
            {
                if (!current.TryGetValue(value.path, out var now)) continue;
                before.Add(new TeamForgeComponentValueDto { path = value.path, kind = now.Kind, value = now.Text });
                if (!value.path.EndsWith(".Array.size", StringComparison.Ordinal) || now.Text == value.value) continue;
                var item = value.path.Substring(0, value.path.Length - 4) + "data[";
                foreach (var pair in current)
                    if (pair.Key.StartsWith(item, StringComparison.Ordinal) && !write.Exists(other => other.path == pair.Key))
                        before.Add(new TeamForgeComponentValueDto { path = pair.Key, kind = pair.Value.Kind, value = pair.Value.Text });
            }
            return before.ToArray();
        }

        private static bool Same(TeamForgeComponentValueDto[] left, TeamForgeComponentValueDto[] right) => left.Length == right.Length &&
            Array.TrueForAll(left, value => Array.Exists(right, other => other.path == value.path && other.kind == value.kind && other.value == value.value));

        private static void Trim()
        {
            var changes = instance._changes;
            while (changes.Count > MaximumChanges || (changes.Count > 1 && changes.Sum(change => (long)change.Size) > MaximumCharacters))
            {
                Forget(changes[0]);
                changes.RemoveAt(0);
            }
            // The oldest copies go first. That it was deleted is still said.
            var kept = changes.Sum(change => change.Copy != null ? change.Objects : 0);
            foreach (var change in changes)
            {
                if (kept <= MaximumKeptObjects) return;
                if (change.Copy == null) continue;
                kept -= change.Objects;
                Forget(change);
            }
        }

        private static int SizeOf(Change change)
        {
            var size = 0;
            foreach (var value in change.Before) size += value.path.Length + (value.value?.Length ?? 0);
            foreach (var value in change.After) size += value.path.Length + (value.value?.Length ?? 0);
            return size;
        }

        private static void Forget(Change change)
        {
            if (change.Copy != null) UnityEngine.Object.DestroyImmediate(change.Copy);
            change.Copy = null;
        }

        // What the user undoes is as the teammate left it, and can be taken back once more.
        internal static void OnUndoRedo(in UndoRedoInfo info)
        {
            foreach (var change in instance._changes)
                if (change.UndoGroup != 0 && change.UndoGroup == info.undoGroup) change.IsTakenBack = info.isRedo;
            Version++;
        }

        // Where no Scene, no search and no script comes upon it.
        internal static GameObject PutAway(GameObject copy)
        {
            copy.transform.SetParent(null, true);
            if (!_shelf.IsValid()) _shelf = EditorSceneManager.NewPreviewScene();
            SceneManager.MoveGameObjectToScene(copy, _shelf);
            foreach (var transform in copy.GetComponentsInChildren<Transform>(true)) transform.gameObject.hideFlags = HideFlags.HideAndDontSave;
            return copy;
        }

        internal static void TakeOut(GameObject copy, Scene scene)
        {
            foreach (var transform in copy.GetComponentsInChildren<Transform>(true)) transform.gameObject.hideFlags = HideFlags.None;
            SceneManager.MoveGameObjectToScene(copy, scene);
        }

        internal static bool CanTakeBack(Change change) => !change.IsTakenBack && (change.Kind == Kind.Deleted ? change.Copy != null
            : change.Kind != Kind.Made && change.Kind != Kind.ComponentAdded &&
              Array.Exists(change.Before, value => !string.IsNullOrEmpty(value.kind) && value.kind != TeamForgePropertyValue.Local));

        // A snapshot says what is gone, and not who did it.
        internal static string Who(Change change, bool isKorean) => change.By.Length != 0 ? change.By
            : change.UserId.Length == 0 ? (isKorean ? "내가 없는 동안" : "While you were away") : TeamForgeTeammateNews.Who(Array.Empty<string>(), isKorean);

        // Of what was done to several at once, the first stands for all.
        internal static string Describe(IReadOnlyList<Change> changes, bool isKorean) => Describe(changes[0], isKorean, changes.Count - 1,
            changes.Sum(change => change.Objects));

        internal static string Describe(Change change, bool isKorean) => Describe(change, isKorean, 0, change.Objects);

        private static string Describe(Change change, bool isKorean, int others, int objects)
        {
            string Value(TeamForgeComponentValueDto[] values, string path) => Array.Find(values, value => value.path == path)?.value ?? string.Empty;
            // The settings of a Project and of a Scene have no name of their own.
            if (change.Name.Length == 0) return (isKorean ? $"{ShortType(change.Type)} 값을 바꿨어요" : $"Changed {ShortType(change.Type)}") + ValuesText(change, isKorean);
            var name = others == 0 ? $"'{change.Name}'" : isKorean ? $"'{change.Name}' 외 {others}개" : $"'{change.Name}' and {others} more";
            var them = others == 0 ? "을(를)" : "를";
            var component = change.Type.Length == 0 ? string.Empty : ShortType(change.Type);
            switch (change.Kind)
            {
                case Kind.Deleted:
                    var inside = objects - 1 - others;
                    return isKorean ? $"{name}{them} 지웠어요" + (inside > 0 ? $" (안에 있던 {inside}개도 함께)" : string.Empty)
                        : $"Deleted {name}" + (inside > 0 ? $", with {inside} inside" : string.Empty);
                case Kind.Made:
                    return isKorean ? $"{name}{them} 만들었어요" : $"Made {name}";
                case Kind.Renamed:
                    return isKorean ? $"이름을 '{Value(change.Before, NamePath)}'에서 '{Value(change.After, NamePath)}'(으)로 바꿨어요"
                        : $"Renamed '{Value(change.Before, NamePath)}' to '{Value(change.After, NamePath)}'";
                case Kind.Switched:
                    var isOn = Value(change.After, ActivePath) == "active";
                    return isKorean ? $"{name}{them} {(isOn ? "켰어요" : "껐어요")}" : $"Turned {name} {(isOn ? "on" : "off")}";
                case Kind.Settings:
                    return isKorean ? $"{name}의 Tag, Layer나 Static을 바꿨어요" : $"Changed Tag, Layer or Static of {name}";
                case Kind.Placed:
                    return isKorean ? $"{name}{them} Hierarchy에서 다른 곳으로 옮겼어요" : $"Moved {name} to another place in the Hierarchy";
                case Kind.Posed:
                    return isKorean ? $"{name}의 {PosedParts(change, true)}을(를) 바꿨어요" : $"Changed the {PosedParts(change, false)} of {name}";
                case Kind.File:
                    return isKorean ? $"{name} 파일을 바꿨어요" : $"Changed the file {name}";
                case Kind.Materials:
                    return isKorean ? $"{name}의 Material을 바꿨어요" : $"Changed the Materials of {name}";
                case Kind.ComponentAdded:
                    return isKorean ? $"{name}에 {component}을(를) 넣었어요" : $"Added {component} to {name}";
                case Kind.ComponentRemoved:
                    return isKorean ? $"{name}에서 {component}을(를) 뺐어요" : $"Removed {component} from {name}";
                default:
                    return (isKorean ? $"{name}의 {component} 값을 바꿨어요" : $"Changed {component} of {name}") + ValuesText(change, isKorean);
            }
        }

        internal const string NamePath = "name";
        internal const string ActivePath = "active";
        internal const string PosePath = "pose";

        private static string ShortType(string type)
        {
            var name = type.Substring(0, type.IndexOf(',') is var end && end > 0 ? end : type.Length);
            return ObjectNames.NicifyVariableName(name.Substring(name.LastIndexOf('.') + 1));
        }

        private static string PosedParts(Change change, bool isKorean)
        {
            var (before, after) = (PoseOf(change.Before), PoseOf(change.After));
            var parts = new List<string>();
            if (before != null && after != null)
            {
                if (before.LocalPosition != after.LocalPosition || before.AnchoredPosition != after.AnchoredPosition) parts.Add(isKorean ? "위치" : "position");
                if (before.LocalRotation != after.LocalRotation) parts.Add(isKorean ? "회전" : "rotation");
                if (before.LocalScale != after.LocalScale || before.SizeDelta != after.SizeDelta) parts.Add(isKorean ? "크기" : "size");
            }
            return parts.Count == 0 ? (isKorean ? "위치" : "place") : string.Join(", ", parts);
        }

        internal static TeamForgeTransformState PoseOf(TeamForgeComponentValueDto[] values) =>
            Array.Find(values, value => value.path == PosePath)?.value is { Length: > 0 } json ? JsonUtility.FromJson<TeamForgeTransformState>(json) : null;

        // The first few, where both fit in a line.
        private static string ValuesText(Change change, bool isKorean)
        {
            const int shown = 2;
            var lines = new List<string>();
            var count = 0;
            foreach (var after in change.After)
            {
                var before = Array.Find(change.Before, value => value.path == after.path);
                if (before != null && before.kind == after.kind && before.value == after.value) continue;
                if (count++ >= shown) continue;
                // A Material says "color:_BaseColor.r".
                var path = after.path.Substring(after.path.IndexOf(':') + 1);
                var label = ObjectNames.NicifyVariableName(path.StartsWith("m_", StringComparison.Ordinal) ? path : path.Replace(".Array.data", string.Empty).Replace(".Array.size", " size"));
                lines.Add(TryShow(before, isKorean, out var was) && TryShow(after, isKorean, out var now) ? $"{label} {was} → {now}" : label);
            }
            if (count > shown) lines.Add(isKorean ? $"외 {count - shown}개" : $"and {count - shown} more");
            return lines.Count == 0 ? string.Empty : ": " + string.Join(", ", lines);
        }

        // A whole number can stand for the name of a choice, and says nothing then.
        private static bool TryShow(TeamForgeComponentValueDto value, bool isKorean, out string text)
        {
            text = string.Empty;
            if (value?.kind == TeamForgeComponentEdits.Boolean) text = value.value == "1" ? (isKorean ? "켬" : "on") : (isKorean ? "끔" : "off");
            else if (value?.kind == TeamForgeComponentEdits.Number && value.value.Length < 20) text = value.value;
            return text.Length != 0;
        }

        // "3분 전"
        internal static string Ago(long at, long now, bool isKorean)
        {
            var minutes = Math.Max(0, now - at) / 60;
            if (minutes == 0) return isKorean ? "방금" : "just now";
            if (minutes < 60) return isKorean ? $"{minutes}분 전" : $"{minutes} min ago";
            return isKorean ? $"{minutes / 60}시간 전" : $"{minutes / 60} h ago";
        }
    }
}
