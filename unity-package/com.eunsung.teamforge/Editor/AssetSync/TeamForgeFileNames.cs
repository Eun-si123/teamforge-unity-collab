using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;

namespace EunSung.TeamForge
{
    // A Mac writes a Korean name as single letters (ㅎㅏㄴ) and Windows as whole syllables (한), so what comes out
    // of a Mac's zip looks the same and is another name (#1143). TeamForge shares only the second kind, and
    // gives a file of the first kind that name. Its GUID stays, so nothing that uses it is lost.
    [InitializeOnLoad]
    internal static class TeamForgeFileNames
    {
        private const string DueKey = "TeamForge.FileNames.Due";
        // Another file already has the name. Not tried again by itself.
        private static readonly HashSet<string> Failed = new HashSet<string>(StringComparer.Ordinal);
        private static bool _isDue;

        static TeamForgeFileNames()
        {
            if (SessionState.GetBool(DueKey, false)) FixSoon();
        }

        internal static bool IsOfAMac(string path)
        {
            try { return path.StartsWith("Assets/", StringComparison.Ordinal) && !path.IsNormalized(NormalizationForm.FormC); }
            // No text at all.
            catch (ArgumentException) { return false; }
        }

        // Also what is in a folder with such a name.
        internal static bool IsDue(string path)
        {
            if (!IsOfAMac(path)) return false;
            foreach (var failed in Failed) if (path == failed || path.StartsWith(failed + "/", StringComparison.Ordinal)) return false;
            return true;
        }

        // Files and folders whose own name it is.
        internal static List<string> Find() => new List<string>(Array.FindAll(AssetDatabase.GetAllAssetPaths(),
            path => IsOfAMac(path) && IsOfAMac("Assets/" + Path.GetFileName(path))));

        // Not while Unity still imports.
        internal static void FixSoon()
        {
            if (_isDue) return;
            _isDue = true;
            SessionState.SetBool(DueKey, true);
            EditorApplication.update += FixWhenPossible;
        }

        private static void FixWhenPossible()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isUpdating || EditorApplication.isCompiling) return;
            EditorApplication.update -= FixWhenPossible;
            _isDue = false;
            SessionState.EraseBool(DueKey);
            Fix();
        }

        // The number of files and folders that have another name now, and by path why others do not.
        internal static (int Fixed, Dictionary<string, string> Failed) Fix()
        {
            var failed = new Dictionary<string, string>(StringComparer.Ordinal);
            // Each once: a disk can give a file its former name again.
            var tried = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                // A folder first, since that changes the paths of all in it.
                var left = Find().FindAll(path => !tried.Contains(path));
                if (left.Count == 0) break;
                left.Sort((one, other) => one.Length.CompareTo(other.Length));
                var folder = left.Find(AssetDatabase.IsValidFolder);
                foreach (var path in folder != null ? new List<string> { folder } : left)
                {
                    tried.Add(path);
                    var error = Rename(path);
                    if (error.Length != 0) failed[path] = error;
                }
            }
            foreach (var path in Find()) if (!failed.ContainsKey(path)) failed[path] = "It has the same name again.";
            var count = tried.Count - failed.Count;
            foreach (var pair in failed)
                if (Failed.Add(pair.Key)) TeamForgeDiagnostics.Warning(TeamForgeEditorLanguage.UseKorean()
                    ? $"'{pair.Key}'은(는) Mac에서 만든 이름이라 팀원에게 가지 않습니다. 이름을 바꿔 주세요. ({pair.Value})"
                    : $"'{pair.Key}' has a name made on a Mac and does not go to teammates. Give it another name. ({pair.Value})");
            if (count != 0) TeamForgeDiagnostics.Info(TeamForgeEditorLanguage.UseKorean()
                ? $"Mac에서 만든 파일 이름 {count}개를 모든 PC에서 같은 이름으로 고쳤습니다. 보이는 이름은 그대로입니다."
                : $"{count} file name(s) made on a Mac are now the same on every PC. They look as before.");
            return (count, failed);
        }

        private static string Rename(string path)
        {
            var target = path.Substring(0, path.LastIndexOf('/') + 1) + Path.GetFileName(path).Normalize(NormalizationForm.FormC);
            var error = AssetDatabase.MoveAsset(path, target);
            if (error.Length == 0) return error;
            // To a Mac both are one name, which the file itself has already.
            if (AssetDatabase.AssetPathToGUID(target, AssetPathToGUIDOptions.OnlyExistingAssets) is { Length: > 0 } other && other != AssetDatabase.AssetPathToGUID(path)) return error;
            var between = AssetDatabase.GenerateUniqueAssetPath(path.Substring(0, path.LastIndexOf('/') + 1) + "TeamForge rename" + Path.GetExtension(path));
            if (AssetDatabase.MoveAsset(path, between).Length != 0) return error;
            var second = AssetDatabase.MoveAsset(between, target);
            if (second.Length != 0) AssetDatabase.MoveAsset(between, path);
            return second;
        }
    }
}
