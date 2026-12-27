using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // Objects that are added to, or taken out of, an asset that everyone has
    // (#1143): an override in a Volume Profile, a Renderer Feature, a node of
    // a graph. Each is a ScriptableObject inside the file of another. Its
    // values are shared like those of any asset, and beside the first ones
    // goes that it is new. A teammate's file gets an object with the same
    // local file id, so that every reference to it is right there too.
    internal static class TeamForgeSharedParts
    {
        // Beside the values of a new part: its type, or "gone" for one that was taken out.
        internal const string Made = "m_Script";
        private const string Name = "m_Name";
        private const string Flags = "m_ObjectHideFlags";
        private const string Extension = ".asset";
        private const int MaximumFileBytes = 8_388_608;
        private const double TickBudgetSeconds = 0.004;

        // A ScriptableObject in the text of a file, with the script that it is of.
        private static readonly Regex Part = new Regex(@"^--- !u!114 &(-?[0-9]{1,19})[^\n]*\n(?:(?!--- )[^\n]*\n)*?  m_Script: \{fileID: (-?[0-9]{1,19}), guid: ([0-9a-f]{32})",
            RegexOptions.Multiline | RegexOptions.CultureInvariant);
        private static readonly Regex Header = new Regex(@"^--- !u!114 &[^\n]*\n", RegexOptions.Multiline | RegexOptions.CultureInvariant);

        // By GUID: what everyone has in a file, by local file id, with the script of each. A file
        // that was read and is not here has nothing but its main asset.
        private static readonly Dictionary<string, Dictionary<string, string>> Shared = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        private static readonly Queue<string> ToRead = new Queue<string>();
        private static readonly HashSet<string> Unread = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> ToCompare = new HashSet<string>(StringComparer.Ordinal);

        internal static void Clear()
        {
            Shared.Clear();
            ToRead.Clear();
            Unread.Clear();
            ToCompare.Clear();
        }

        // For after scripts have compiled.
        [Serializable]
        internal sealed class Kept
        {
            // "<asset GUID> <local file id> <script>"
            public List<string> shared = new List<string>();
            public List<string> toRead = new List<string>();
            public List<string> toCompare = new List<string>();
        }

        internal static Kept Keep()
        {
            var kept = new Kept();
            foreach (var file in Shared) foreach (var part in file.Value) kept.shared.Add($"{file.Key} {part.Key} {part.Value}");
            kept.toRead.AddRange(Unread);
            kept.toCompare.AddRange(ToCompare);
            return kept;
        }

        internal static void Restore(Kept kept)
        {
            Clear();
            if (kept == null) return;
            foreach (var line in kept.shared)
            {
                var words = line.Split(' ');
                if (!Shared.TryGetValue(words[0], out var parts)) Shared[words[0]] = parts = new Dictionary<string, string>(StringComparer.Ordinal);
                parts[words[1]] = words[2];
            }
            foreach (var guid in kept.toRead) Read(guid);
            ToCompare.UnionWith(kept.toCompare);
        }

        private static bool IsFile(string path) => path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) && path.StartsWith("Assets/", StringComparison.Ordinal);

        // One of the Project Baseline, little by little after joining.
        internal static void Track(string guid, string path)
        {
            if (IsFile(path)) Read(guid);
        }

        private static void Read(string guid)
        {
            if (Unread.Add(guid)) ToRead.Enqueue(guid);
        }

        // As a new file goes to teammates, or comes from one.
        internal static void NoteFile(string guid, string path, string text)
        {
            if (!IsFile(path)) return;
            Unread.Remove(guid);
            SetShared(guid, PartsOf(text));
        }

        internal static void NoteImported(string guid, string path)
        {
            if (IsFile(path) && !Unread.Contains(guid)) ToCompare.Add(guid);
        }

        // Outside Play Mode, while nothing is being imported.
        internal static void Update()
        {
            for (var end = EditorApplication.timeSinceStartup + TickBudgetSeconds; ToRead.Count != 0 && EditorApplication.timeSinceStartup < end;)
            {
                var guid = ToRead.Dequeue();
                if (Unread.Remove(guid) && TextOf(AssetDatabase.GUIDToAssetPath(guid)) is { } text) SetShared(guid, PartsOf(text));
            }
            if (ToCompare.Count == 0) return;
            foreach (var guid in new List<string>(ToCompare))
            {
                // A file that teammates do not have yet goes to them as it is.
                if (TeamForgeNewAssets.IsOnlyHere(guid)) continue;
                ToCompare.Remove(guid);
                Compare(guid);
            }
        }

        private static void Compare(string guid)
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (!(TextOf(path) is { } text)) return;
            var now = PartsOf(text);
            Shared.TryGetValue(guid, out var before);
            Dictionary<string, Object> objects = null;
            foreach (var id in now.Keys)
            {
                if (before?.ContainsKey(id) == true) continue;
                objects ??= ObjectsIn(path);
                if (objects.TryGetValue(id, out var part) && TeamForgeAssetEdits.IsShareable(part)) TeamForgeAssetEditService.ShareMade(guid + ":" + id, part);
            }
            if (before != null) foreach (var part in before)
                if (!now.ContainsKey(part.Key)) TeamForgeAssetEditService.ShareGone(guid + ":" + part.Key, TypeOf(part.Value));
            SetShared(guid, now);
        }

        private static void SetShared(string guid, Dictionary<string, string> parts)
        {
            if (parts.Count > 1) Shared[guid] = parts;
            else Shared.Remove(guid);
        }

        // Null for a file that is not text, a very large one, or one of something else, such as a Terrain.
        private static string TextOf(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !typeof(ScriptableObject).IsAssignableFrom(AssetDatabase.GetMainAssetTypeAtPath(path)) || !File.Exists(path) || new FileInfo(path).Length > MaximumFileBytes) return null;
                using (var reader = new StreamReader(path))
                {
                    var start = new char[5];
                    if (reader.ReadBlock(start, 0, start.Length) != start.Length || new string(start) != "%YAML") return null;
                }
                return File.ReadAllText(path);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { return null; }
        }

        private static Dictionary<string, string> PartsOf(string text)
        {
            var parts = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match part in Part.Matches(text)) parts[part.Groups[1].Value] = part.Groups[3].Value + ":" + part.Groups[2].Value;
            return parts;
        }

        // Those inside a file, by local file id, without the main asset.
        private static Dictionary<string, Object> ObjectsIn(string path)
        {
            var objects = new Dictionary<string, Object>(StringComparer.Ordinal);
            foreach (var found in AssetDatabase.LoadAllAssetsAtPath(path))
                if (found is ScriptableObject && !AssetDatabase.IsMainAsset(found) && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(found, out string _, out long id))
                    objects[id.ToString(CultureInfo.InvariantCulture)] = found;
            return objects;
        }

        private static string TypeOf(string script) =>
            TeamForgeAssetReference.TryLoad<MonoScript>(script, out var found) && found != null && found.GetClass() is { } type ? TeamForgeComponentProperties.TypeNameOf(type) : null;

        // It says something about a part, and is no value of its own.
        internal static bool IsBeside(string path) => path is Made or Name or Flags;

        internal static void AddBeside(Object part, List<TeamForgeComponentValueDto> values)
        {
            values.Add(new TeamForgeComponentValueDto { path = Made, kind = TeamForgeComponentEdits.Text, value = TeamForgeComponentProperties.TypeNameOf(part.GetType()) });
            values.Add(new TeamForgeComponentValueDto { path = Name, kind = TeamForgeComponentEdits.Text, value = part.name });
            values.Add(new TeamForgeComponentValueDto { path = Flags, kind = TeamForgeComponentEdits.Integer, value = ((int)part.hideFlags).ToString(CultureInfo.InvariantCulture) });
        }

        internal static TeamForgeComponentValueDto GoneValue() => new TeamForgeComponentValueDto { path = Made, kind = TeamForgeAssetEdits.Gone, value = string.Empty };

        // What a teammate added, before its values are written. False when it was here,
        // and while its script or its file is not.
        internal static bool Make(TeamForgeAssetEditDto edit)
        {
            var guid = edit.asset.Substring(0, 32);
            var id = edit.asset.Substring(33);
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (!IsFile(path) || !(AssetDatabase.LoadMainAssetAtPath(path) is { } main) || !TeamForgeAssetEdits.IsShareable(main) ||
                TeamForgeAssetReference.TryLoad(edit.asset, out Object _) || !(ScriptOf(edit.assetType) is { } type)) return false;
            string ValueOf(string beside) => Array.Find(edit.values, value => value.path == beside)?.value ?? string.Empty;
            int.TryParse(ValueOf(Flags), NumberStyles.Integer, CultureInfo.InvariantCulture, out var flags);
            try
            {
                // Importing the file again would take back what is not saved.
                AssetDatabase.SaveAssetIfDirty(new GUID(guid));
                if (!(TextOf(path) is { } text)) return false;
                var part = TextOfNew(type, ValueOf(Name), (HideFlags)flags & (HideFlags.HideInHierarchy | HideFlags.HideInInspector), id);
                if (part == null) return false;
                if (text.Contains("\r\n")) part = part.Replace("\n", "\r\n");
                else if (!text.EndsWith("\n", StringComparison.Ordinal)) part = "\n" + part;
                // Before Unity says that the file changed: this is not an edit of this user.
                if (!Unread.Contains(guid))
                {
                    if (!Shared.TryGetValue(guid, out var parts)) Shared[guid] = parts = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var added in PartsOf(part)) parts[added.Key] = added.Value;
                }
                File.AppendAllText(path, part);
                using (TeamForgeRemoteApplyScope.Enter()) AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                return true;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                TeamForgeDiagnostics.Warning($"What a teammate added to '{path}' could not be written: {exception.Message}");
                return false;
            }
        }

        private static Type ScriptOf(string typeName)
        {
            foreach (var type in TypeCache.GetTypesDerivedFrom<ScriptableObject>())
                if (!type.IsAbstract && !type.ContainsGenericParameters && TeamForgeComponentProperties.TypeNameOf(type) == typeName)
                    return typeof(EditorWindow).IsAssignableFrom(type) || typeof(Editor).IsAssignableFrom(type) ? null : type;
            return null;
        }

        // As Unity writes a new object of this type into a file.
        private static string TextOfNew(Type type, string name, HideFlags flags, string id)
        {
            var made = ScriptableObject.CreateInstance(type);
            if (made == null) return null;
            var file = FileUtil.GetUniqueTempPathInProject();
            try
            {
                made.name = name;
                made.hideFlags = flags;
                InternalEditorUtility.SaveToSerializedFileAndForget(new Object[] { made }, file, true);
                var text = File.ReadAllText(file).Replace("\r\n", "\n");
                var header = Header.Match(text);
                return header.Success ? $"--- !u!114 &{id}\n" + text.Substring(header.Index + header.Length) : null;
            }
            finally
            {
                if (made != null) Object.DestroyImmediate(made, true);
                FileUtil.DeleteFileOrDirectory(file);
            }
        }

        // What a teammate took out. Never the main asset: that is a deleted file.
        internal static void Remove(string reference)
        {
            var guid = reference.Substring(0, 32);
            var id = reference.Substring(33);
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (!IsFile(path) || !ObjectsIn(path).TryGetValue(id, out var part) || !TeamForgeAssetEdits.IsShareable(part)) return;
            if (Shared.TryGetValue(guid, out var parts)) parts.Remove(id);
            using (TeamForgeRemoteApplyScope.Enter())
            {
                Undo.ClearUndo(part);
                Object.DestroyImmediate(part, true);
                EditorUtility.SetDirty(AssetDatabase.LoadMainAssetAtPath(path));
                AssetDatabase.SaveAssetIfDirty(new GUID(guid));
            }
        }
    }
}
