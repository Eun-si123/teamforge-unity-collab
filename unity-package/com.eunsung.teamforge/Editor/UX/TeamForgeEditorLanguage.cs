using System;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge
{
    // A single Editor preference shared by the Collaboration home and
    // localized Scene view cues and dialogs. Other surfaces keep their current language.
    internal static class TeamForgeEditorLanguage
    {
        internal const string PreferenceKey = "EunSung.TeamForge.UiLanguage";

        internal static bool UseKorean()
        {
            return ResolveKorean(EditorPrefs.GetString(PreferenceKey, "Auto"), Application.systemLanguage);
        }

        internal static string T(string english, string korean) => UseKorean() ? korean : english;

        internal static bool ResolveKorean(string preference, SystemLanguage systemLanguage)
        {
            if (string.Equals(preference, "Korean", StringComparison.Ordinal)) return true;
            if (string.Equals(preference, "English", StringComparison.Ordinal)) return false;
            return systemLanguage == SystemLanguage.Korean;
        }
    }
}
