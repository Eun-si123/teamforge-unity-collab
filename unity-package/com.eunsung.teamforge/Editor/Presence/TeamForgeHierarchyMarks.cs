using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // Who is editing what, in Unity's own Hierarchy window: a dot and the name
    // on each object that a teammate has selected, and a ring on what it is in,
    // which can be folded.
    [InitializeOnLoad]
    internal static class TeamForgeHierarchyMarks
    {
        private const float DotSize = 8f;
        // Unity has an arrow at the end of the row of a Prefab instance.
        private const float ArrowWidth = 18f;

        internal sealed class Mark
        {
            internal string Names;
            internal Color Color;
            // The object itself, and not only something in it.
            internal bool IsEdited;

            internal bool IsSameAs(Mark other) => Names == other.Names && Color == other.Color && IsEdited == other.IsEdited;
        }

        private static Dictionary<GameObject, Mark> _marks = new Dictionary<GameObject, Mark>();
        private static long _version = -1;
        private static bool _isQueued;
        private static GUIStyle _nameStyle;

        static TeamForgeHierarchyMarks()
        {
            TeamForgeAuthorityView.Changed += OnAuthorityChanged;
            EditorApplication.hierarchyChanged += Queue;
#if UNITY_6000_6_OR_NEWER
            EditorApplication.hierarchyWindowItemByEntityIdOnGUI += (id, row) => Draw(Resources.EntityIdToObject(id) as GameObject, row);
#else
            EditorApplication.hierarchyWindowItemOnGUI += (id, row) => Draw(EditorUtility.InstanceIDToObject(id) as GameObject, row);
#endif
        }

        internal static bool TryGet(GameObject target, out Mark mark) => _marks.TryGetValue(target, out mark);

        private static void OnAuthorityChanged()
        {
            if (TeamForgeAuthorityView.Current.Locks.Version != _version) Queue();
        }

        // Once for all that changed together.
        private static void Queue()
        {
            if (_isQueued || (_marks.Count == 0 && TeamForgeAuthorityView.Current.Locks.Count == 0)) return;
            _isQueued = true;
            EditorApplication.delayCall += Refresh;
        }

        private static void Refresh()
        {
            _isQueued = false;
            var authority = TeamForgeAuthorityView.Current;
            _version = authority.Locks.Version;
            var next = Find(authority.Locks.Snapshot(), authority.ConnectionId, TeamForgeHierarchySyncService.FindShared);
            // Leases are renewed all the time.
            var isSame = next.Count == _marks.Count;
            foreach (var pair in next)
                isSame = isSame && _marks.TryGetValue(pair.Key, out var before) && before.IsSameAs(pair.Value);
            _marks = next;
            if (!isSame) EditorApplication.RepaintHierarchyWindow();
        }

        internal static Dictionary<GameObject, Mark> Find(List<TeamForgeLockRecord> locks, string connectionId, Func<string, string, GameObject> find)
        {
            var marks = new Dictionary<GameObject, Mark>();
            var above = new Dictionary<GameObject, List<TeamForgeLockRecord>>();
            locks.Sort((left, right) => string.CompareOrdinal(left.ownerDisplayName, right.ownerDisplayName));
            foreach (var held in locks)
            {
                if (held.ownerConnectionId == connectionId) continue;
                var target = find(held.sceneId, held.objectId);
                if (target == null || !ColorUtility.TryParseHtmlString(held.ownerColor, out var color)) continue;
                marks[target] = new Mark { Names = held.ownerDisplayName, Color = color, IsEdited = true };
                for (var parent = target.transform.parent; parent != null; parent = parent.parent)
                {
                    if (!above.TryGetValue(parent.gameObject, out var owners)) above.Add(parent.gameObject, owners = new List<TeamForgeLockRecord>());
                    if (!owners.Exists(owner => owner.ownerConnectionId == held.ownerConnectionId)) owners.Add(held);
                }
            }
            foreach (var pair in above)
                if (!marks.ContainsKey(pair.Key) && ColorUtility.TryParseHtmlString(pair.Value[0].ownerColor, out var color))
                    marks.Add(pair.Key, new Mark { Names = string.Join(", ", pair.Value.ConvertAll(owner => owner.ownerDisplayName)), Color = color });
            return marks;
        }

        private static void Draw(GameObject target, Rect row)
        {
            if (_marks.Count == 0 || target == null || Event.current?.type != EventType.Repaint || !_marks.TryGetValue(target, out var mark)) return;
            DrawInRow(row, ArrowWidth, mark, target.name);
        }

        internal static void DrawDot(Rect dot, Mark mark)
        {
            GUI.DrawTexture(dot, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0f, mark.Color, mark.IsEdited ? 0f : 1.5f, DotSize / 2f);
            GUI.Label(dot, new GUIContent(string.Empty, mark.Names));
        }

        // `kept` is the room at the end of the row that Unity uses itself.
        internal static void DrawInRow(Rect row, float kept, Mark mark, string ownName)
        {
            var dot = new Rect(row.xMax - kept - DotSize, row.y + (row.height - DotSize) / 2f, DotSize, DotSize);
            DrawDot(dot, mark);
            if (!mark.IsEdited) return;

            // Only beside the row's own name.
            _nameStyle ??= new GUIStyle(EditorStyles.miniLabel) { alignment = TextAnchor.MiddleRight };
            var name = new GUIContent(mark.Names);
            var width = _nameStyle.CalcSize(name).x;
            var used = row.height + EditorStyles.label.CalcSize(new GUIContent(ownName)).x;
            if (dot.x - row.x - used < width + DotSize) return;
            _nameStyle.normal.textColor = mark.Color;
            GUI.Label(new Rect(dot.x - width - 2f, row.y, width, row.height), name, _nameStyle);
        }
    }
}
