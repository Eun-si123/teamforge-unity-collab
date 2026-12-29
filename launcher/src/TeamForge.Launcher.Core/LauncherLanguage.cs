using System.Globalization;

namespace TeamForge.Launcher.Core;

// The Launcher is in the language Windows is in: Korean, or English for all others.
// Codes, diagnostics and what goes to the runtime stay as they are.
public static partial class LauncherLanguage
{
    // Tests ask for one language. Null is the language of Windows.
    public static bool? KoreanForTests { get; set; }

    public static bool IsKorean => KoreanForTests ?? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ko";

    public static string T(string english, string korean) => IsKorean ? korean : english;

    // For texts that are written once, in a window's layout or as a constant.
    // One that has no Korean stays as it is.
    public static string Of(string english) =>
        IsKorean && Korean.TryGetValue(english, out var korean) ? korean : english;

    // For a message of the runtime, which may be newer than this list.
    public static string OfRuntime(string english, string otherwise) =>
        !IsKorean || Korean.ContainsKey(english) ? Of(english) : otherwise;
}
