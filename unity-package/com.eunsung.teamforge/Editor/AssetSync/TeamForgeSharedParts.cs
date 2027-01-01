using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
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

        // The files whose parts are known. By GUID.
        private static readonly HashSet<string> Known = new HashSet<string>(StringComparer.Ordinal);
        // By GUID: what everyone has in a file, by local file id, with the script of each. A known
        // file that is not here has nothing but its main asset.
        private static readonly Dictionary<string, Dictionary<string, string>> Shared = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        private static readonly Queue<string> ToRead = new Queue<string>();
        private static readonly HashSet<string> Unread = new HashSet<string>(StringComparer.Ordinal);
        // By GUID: true for a file that Unity saved here. What another program took out of one is nobody's edit.
        private static readonly Dictionary<string, bool> ToCompare = new Dictionary<string, bool>(StringComparer.Ordinal);
        // Its values go to teammates, who then need the parts that it was given too.
        private static readonly HashSet<string> WrittenOutside = new HashSet<string>(StringComparer.Ordinal);

        internal static void Clear()
        {
            Known.Clear();
            Shared.Clear();
            ToRead.Clear();
            Unread.Clear();
            ToCompare.Clear();
            WrittenOutside.Clear();
        }

        // For after scripts have compiled.
        [Serializable]
        internal sealed class Kept
        {
            public List<string> known = new List<string>();
            // "<asset GUID> <local file id> <script>"
            public List<string> shared = new List<string>();
            public List<string> toRead = new List<string>();
            public List<string> toCompare = new List<string>();
            public List<string> saved = new List<string>();
            public List<string> writtenOutside = new List<string>();
        }

        internal static Kept Keep()
        {
            var kept = new Kept();
            kept.known.AddRange(Known);
            foreach (var file in Shared) foreach (var part in file.Value) kept.shared.Add($"{file.Key} {part.Key} {part.Value}");
            kept.toRead.AddRange(Unread);
            kept.writtenOutside.AddRange(WrittenOutside);
            foreach (var pair in ToCompare) (pair.Value ? kept.saved : kept.toCompare).Add(pair.Key);
            return kept;
        }

        internal static void Restore(Kept kept)
        {
            Clear();
            if (kept == null) return;
            Known.UnionWith(kept.known);
            foreach (var line in kept.shared)
            {
                var words = line.Split(' ');
                if (!Shared.TryGetValue(words[0], out var parts)) Shared[words[0]] = parts = new Dictionary<string, string>(StringComparer.Ordinal);
                parts[words[1]] = words[2];
            }
            foreach (var guid in kept.toRead) Read(guid);
            foreach (var guid in kept.toCompare) ToCompare[guid] = false;
            foreach (var guid in kept.saved) ToCompare[guid] = true;
            if (kept.writtenOutside != null) WrittenOutside.UnionWith(kept.writtenOutside);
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

        // Before the user edits one, whatever its turn is.
        internal static void ReadNow(Object asset)
        {
            if (Unread.Count != 0 && AssetDatabase.GetAssetPath(asset) is { Length: > 0 } path) Learn(AssetDatabase.AssetPathToGUID(path));
        }

        private static void Learn(string guid)
        {
            if (Unread.Remove(guid) && TextOf(AssetDatabase.GUIDToAssetPath(guid)) is { } text) SetShared(guid, PartsOf(text));
        }

        // As a new file goes to teammates. One that is sent again can have arrived the first time.
        internal static void NoteSent(string guid, string path, string text)
        {
            if (!Known.Contains(guid)) NoteFile(guid, path, text);
        }

        // As one comes from a teammate.
        internal static void NoteFile(string guid, string path, string text)
        {
            if (!IsFile(path)) return;
            Unread.Remove(guid);
            SetShared(guid, PartsOf(text));
        }

        // Not in its file as everyone has that.
        internal static bool IsNew(string reference) => Known.Contains(reference.Substring(0, 32)) &&
            !(Shared.TryGetValue(reference.Substring(0, 32), out var parts) && parts.ContainsKey(reference.Substring(33)));

        internal static void NoteImported(string guid, string path, bool isWrittenOutside)
        {
            if (!IsFile(path) || Unread.Contains(guid)) return;
            if (!ToCompare.ContainsKey(guid)) ToCompare[guid] = false;
            if (isWrittenOutside) WrittenOutside.Add(guid);
        }

        private sealed class Saves : AssetModificationProcessor
        {
            private static string[] OnWillSaveAssets(string[] paths)
            {
                if (TeamForgeNewAssets.IsFollowing) foreach (var path in paths)
                    if (IsFile(path) && AssetDatabase.AssetPathToGUID(path) is { Length: 32 } guid)
                    {
                        Learn(guid);
                        ToCompare[guid] = true;
                    }
                return paths;
            }
        }

        // Outside Play Mode, while nothing is being imported.
        internal static void Update()
        {
            var end = EditorApplication.timeSinceStartup + TickBudgetSeconds;
            while (ToRead.Count != 0 && EditorApplication.timeSinceStartup < end) Learn(ToRead.Dequeue());
            if (ToCompare.Count == 0) return;
            foreach (var guid in new List<string>(ToCompare.Keys))
            {
                // A file that teammates do not have yet goes to them as it is.
                if (TeamForgeNewAssets.IsOnlyHere(guid)) continue;
                var isSaved = ToCompare[guid];
                ToCompare.Remove(guid);
                Compare(guid, isSaved);
                if (EditorApplication.timeSinceStartup >= end) return;
            }
        }

        private static void Compare(string guid, bool isSaved)
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (!(TextOf(path) is { } text)) return;
            var now = PartsOf(text);
            if ((!isSaved & !WrittenOutside.Remove(guid)) || !Known.Contains(guid))
            {
                SetShared(guid, now);
                return;
            }
            Shared.TryGetValue(guid, out var before);
            Dictionary<string, Object> objects = null;
            foreach (var id in now.Keys)
            {
                if (before?.ContainsKey(id) == true) continue;
                objects ??= ObjectsIn(path);
                if (objects.TryGetValue(id, out var part) && TeamForgeAssetEdits.IsShareable(part)) TeamForgeAssetEditService.ShareMade(guid + ":" + id, part);
            }
            if (before != null && isSaved) foreach (var part in before)
                if (!now.ContainsKey(part.Key)) TeamForgeAssetEditService.ShareGone(guid + ":" + part.Key, TypeOf(part.Value));
            SetShared(guid, now);
        }

        private static void SetShared(string guid, Dictionary<string, string> parts)
        {
            Known.Add(guid);
            if (parts.Count > 1) Shared[guid] = parts;
            else Shared.Remove(guid);
        }

        // Null for a file that is not text, a very large one, or one of something else, such as a Terrain.
        private static string TextOf(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !typeof(ScriptableObject).IsAssignableFrom(AssetDatabase.GetMainAssetTypeAtPath(path)) ||
                    !File.Exists(path) || new FileInfo(path).Length > MaximumFileBytes) return null;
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

        // What teammates added to files, before its values are written: all of one
        // file at once. Gives those that were made. A part that was here is not, as
        // it was taken out while the connection was away, nor is one whose script or
        // file is not here.
        internal static List<string> Make(IEnumerable<TeamForgeAssetEditDto> edits)
        {
            var made = new List<string>();
            var byFile = new Dictionary<string, List<TeamForgeAssetEditDto>>(StringComparer.Ordinal);
            foreach (var edit in edits)
            {
                if (ValueOf(edit, Made) == null || TeamForgeAssetReference.TryLoad(edit.asset, out Object _)) continue;
                var guid = edit.asset.Substring(0, 32);
                if (Shared.TryGetValue(guid, out var parts) && parts.ContainsKey(edit.asset.Substring(33))) continue;
                if (!byFile.TryGetValue(guid, out var ofFile)) byFile[guid] = ofFile = new List<TeamForgeAssetEditDto>();
                ofFile.Add(edit);
            }
            foreach (var pair in byFile) Make(pair.Key, pair.Value, made);
            return made;
        }

        private static string ValueOf(TeamForgeAssetEditDto edit, string beside) =>
            Array.Find(edit.values, value => value.path == beside && value.kind != TeamForgeAssetEdits.Gone)?.value;

        private static void Make(string guid, List<TeamForgeAssetEditDto> edits, List<string> made)
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (!IsFile(path) || !TeamForgeAssetEdits.IsShareable(AssetDatabase.LoadMainAssetAtPath(path))) return;
            try
            {
                // Importing the file again would take back what is not saved.
                AssetDatabase.SaveAssetIfDirty(new GUID(guid));
                if (!(TextOf(path) is { } text)) return;
                var added = new StringBuilder();
                var references = new List<string>();
                foreach (var edit in edits)
                {
                    if (!(ScriptOf(edit.assetType) is { } type)) continue;
                    int.TryParse(ValueOf(edit, Flags), NumberStyles.Integer, CultureInfo.InvariantCulture, out var flags);
                    if (!(TextOfNew(type, ValueOf(edit, Name) ?? string.Empty, (HideFlags)flags & (HideFlags.HideInHierarchy | HideFlags.HideInInspector),
                        edit.asset.Substring(33)) is { } part)) continue;
                    added.Append(part);
                    references.Add(edit.asset);
                }
                if (references.Count == 0) return;
                var parts = PartsOf(added.ToString());
                if (!text.EndsWith("\n", StringComparison.Ordinal)) added.Insert(0, '\n');
                if (text.Contains("\r\n")) added.Replace("\n", "\r\n");
                TeamForgeDiskEdits.NoteWritten(guid);
                File.AppendAllText(path, added.ToString());
                // Before Unity says that the file changed: this is not an edit of this user.
                if (Known.Contains(guid))
                {
                    if (!Shared.TryGetValue(guid, out var shared)) Shared[guid] = shared = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var part in parts) shared[part.Key] = part.Value;
                }
                using (TeamForgeRemoteApplyScope.Enter()) AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                made.AddRange(references);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                TeamForgeDiagnostics.Warning($"What a teammate added to '{path}' could not be written: {exception.Message}");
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
            // It was brought back while the connection was away.
            if (!(Shared.TryGetValue(guid, out var parts) && parts.Remove(id)) && Known.Contains(guid)) return;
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
