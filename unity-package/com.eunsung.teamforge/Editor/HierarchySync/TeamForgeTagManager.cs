using System.IO;
using UnityEditor;
using UnityEditorInternal;

namespace EunSung.TeamForge
{
    // The Tags of this Project, where a teammate's new one is added (#1143).
    internal static class TeamForgeTagManager
    {
        internal const string AssetPath = "ProjectSettings/TagManager.asset";
        private const int MaximumNameLength = 128;
        // Far more than a Project uses; a broken Session cannot fill the list.
        private const int MaximumTags = 1000;

        // Tests stand in for Play Mode, where the list cannot change.
        internal static bool FrozenForTests;

        // Unity keeps settings changed in Play Mode, but nobody expects that.
        internal static bool CanChange =>
            !FrozenForTests && !EditorApplication.isPlayingOrWillChangePlaymode && !EditorApplication.isCompiling;

        // Mirrors validateText in server/src/protocol.mjs.
        internal static bool IsName(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaximumNameLength || value != value.Trim()) return false;
            for (var index = 0; index < value.Length; index++)
            {
                var character = value[index];
                if (char.IsControl(character) || character == '\u2028' || character == '\u2029') return false;
                if (!char.IsSurrogate(character)) continue;
                if (!char.IsSurrogatePair(value, index)) return false;
                index++;
            }
            return true;
        }

        internal static bool HasTag(string tag) => System.Array.IndexOf(InternalEditorUtility.tags, tag) >= 0;

        // Adds a Tag that a shared object has. Everyone who gets one this way is told once: from then on it is there.
        internal static bool TryAddTag(string tag, out string error)
        {
            error = string.Empty;
            if (HasTag(tag)) return true;
            if (!CanChange)
                error = $"Tag '{tag}' is not defined in this Project, and none can be added in Play Mode or while scripts compile. Reconnect afterwards.";
            else if (!IsName(tag) || InternalEditorUtility.tags.Length >= MaximumTags)
                error = $"Tag '{tag}' is not defined in this Project's Tag Manager. Receive the updated Project, then reconnect.";
            if (error.Length != 0) return false;

            InternalEditorUtility.AddTag(tag);
            if (!HasTag(tag))
            {
                error = $"Tag '{tag}' is not defined in this Project, and Unity did not add it. Add it in Project Settings > Tags and Layers, then reconnect.";
                return false;
            }
            TellChanged($"Tag '{tag}' was added to this Project, because a teammate uses it.");
            return true;
        }

        // Unity has the change at once and writes it when the Project is saved,
        // which version control can prevent.
        internal static void TellChanged(string message, string path = AssetPath)
        {
            if (AssetDatabase.IsOpenForEdit(path) && !(File.Exists(path) && new FileInfo(path).IsReadOnly))
                TeamForgeDiagnostics.Info(message);
            else
                TeamForgeDiagnostics.Warning($"{message} {path} is read-only here: check it out or make it writable, then save the Project to keep this.");
        }
    }
}
