using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Mark = EunSung.TeamForge.TeamForgeHierarchyMarks.Mark;

namespace EunSung.TeamForge
{
    // Who has which file open, in Unity's own Project window (#1143): a dot and the name on each asset that a
    // teammate has selected or edits in Prefab Mode, and a ring on the folders it is in. A file has no lock, so
    // this is how two people see that they are about to change the same one.
    [InitializeOnLoad]
    internal static class TeamForgeProjectMarks
    {
        private const float ListHeight = 20f;
        private const float DotSize = 8f;

        private static Dictionary<string, Mark> _marks = new Dictionary<string, Mark>(StringComparer.Ordinal);

        static TeamForgeProjectMarks()
        {
            TeamForgePresenceService.Registry.Changed += Refresh;
            // It can be in another folder now.
            EditorApplication.projectChanged += Refresh;
            EditorApplication.projectWindowItemOnGUI += Draw;
            Editor.finishedDefaultHeaderGUI += SayWhoElse;
        }

        // The GUID of what this user has open, or nothing.
        internal static string OpenAsset()
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var path = stage != null ? stage.assetPath : AssetDatabase.GetAssetPath(Selection.activeObject);
            return !string.IsNullOrEmpty(path) && path.StartsWith("Assets/", StringComparison.Ordinal) && !AssetDatabase.IsValidFolder(path)
                ? AssetDatabase.AssetPathToGUID(path) : string.Empty;
        }

        private static void Refresh()
        {
            var next = Find(TeamForgePresenceService.RemoteMembers());
            // Everyone's camera moves all the time.
            var isSame = next.Count == _marks.Count;
            foreach (var pair in next) isSame = isSame && _marks.TryGetValue(pair.Key, out var before) && before.IsSameAs(pair.Value);
            _marks = next;
            if (!isSame) EditorApplication.RepaintProjectWindow();
        }

        // By GUID, also of folders.
        internal static Dictionary<string, Mark> Find(List<PresenceRecord> members)
        {
            var marks = new Dictionary<string, Mark>(StringComparer.Ordinal);
            members.Sort((left, right) => string.CompareOrdinal(left.displayName, right.displayName));
            void Add(string guid, PresenceRecord member, Color color, bool isEdited)
            {
                if (!marks.TryGetValue(guid, out var mark)) marks[guid] = new Mark { Names = member.displayName, Color = color, IsEdited = isEdited };
                else if (Array.IndexOf(mark.Names.Split(new[] { ", " }, StringSplitOptions.None), member.displayName) < 0) mark.Names += ", " + member.displayName;
            }
            foreach (var member in members)
            {
                // One that is not in this Project has no path.
                if (string.IsNullOrEmpty(member.selectedAsset) || !ColorUtility.TryParseHtmlString(member.color, out var color) ||
                    !(AssetDatabase.GUIDToAssetPath(member.selectedAsset) is { Length: > 0 } path)) continue;
                Add(member.selectedAsset, member, color, true);
                for (var end = path.LastIndexOf('/'); end > 0; end = path.LastIndexOf('/', end - 1))
                    Add(AssetDatabase.AssetPathToGUID(path.Substring(0, end)), member, color, false);
            }
            return marks;
        }

        private static void Draw(string guid, Rect row)
        {
            if (_marks.Count == 0 || Event.current?.type != EventType.Repaint || !_marks.TryGetValue(guid, out var mark)) return;
            if (row.height <= ListHeight) TeamForgeHierarchyMarks.DrawInRow(row, 0f, mark, System.IO.Path.GetFileNameWithoutExtension(AssetDatabase.GUIDToAssetPath(guid)));
            // An icon with its name below.
            else TeamForgeHierarchyMarks.DrawDot(new Rect(row.xMax - DotSize - 2f, row.y + 2f, DotSize, DotSize), mark);
        }

        private static void SayWhoElse(Editor inspector)
        {
            // Unity draws a header for a Prefab and for its importer.
            if (_marks.Count == 0 || inspector.targets.Length != 1 || inspector.target == null || inspector.target.GetType().Name == "PrefabImporter" ||
                !(AssetDatabase.GetAssetPath(inspector.target) is { Length: > 0 } path) ||
                !_marks.TryGetValue(AssetDatabase.AssetPathToGUID(path), out var mark) || !mark.IsEdited) return;
            EditorGUILayout.HelpBox(TeamForgeEditorLanguage.T($"{mark.Names} has this file open too.", $"{mark.Names}님도 지금 이 파일을 열고 있습니다."), MessageType.Info);
        }
    }
}
