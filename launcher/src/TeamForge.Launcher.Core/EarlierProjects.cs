using System.Text.RegularExpressions;
using static TeamForge.Launcher.Core.LauncherLanguage;

namespace TeamForge.Launcher.Core;

/// <summary>
/// Each version of a Project that a Guest received is a folder of its own. None is
/// ever removed, since work that was saved in it can be nowhere else. So they fill
/// the disk, and this tells the user, who alone knows which one can go.
/// </summary>
public sealed partial record EarlierProjects(int Count, long Bytes, string Folder, string CurrentName)
{
    // Less than this is not worth a word.
    public const long WorthSayingBytes = 1L << 30;

    public string Text => T(
        $"{Count:N0} earlier version(s) of this Project use {Size}. TeamForge never deletes them, because work that you saved can be in them. You can delete those you no longer need, but keep '{CurrentName}', which is the current one.",
        $"이 Project의 이전 버전 {Count:N0}개가 {Size}를 차지합니다. 저장한 작업이 들어 있을 수 있어서 TeamForge는 지우지 않습니다. 필요 없는 것은 직접 지워도 되지만, 지금 쓰는 '{CurrentName}'은 남겨 두세요.");

    private string Size => (Bytes / (double)(1L << 30)).ToString("0.0") + " GB";

    /// <summary>Those next to the current one, or null when there is nothing to say. Reads many folders, so not in the window's thread.</summary>
    public static EarlierProjects? Look(string currentPath, CancellationToken cancellationToken, long worthSaying = WorthSayingBytes)
    {
        var current = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentPath)));
        if (current.Parent is not { } folder || RevisionOf(current.Name) is not { } revision) return null;
        var (count, bytes) = (0, 0L);
        // Never through a link, so that nothing outside is counted.
        var all = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            foreach (var project in folder.EnumerateDirectories())
            {
                if (!(RevisionOf(project.Name) < revision) || (project.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                count++;
                foreach (var file in project.EnumerateFiles("*", all))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bytes += file.Length;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return count != 0 && bytes >= worthSaying ? new EarlierProjects(count, bytes, folder.FullName, current.Name) : null;
    }

    private static long? RevisionOf(string name) =>
        VersionFolder().Match(name) is { Success: true } match && long.TryParse(match.Groups[1].Value, out var revision) ? revision : null;

    [GeneratedRegex(@"\A([1-9][0-9]*)-[0-9a-f]{12}\z")]
    private static partial Regex VersionFolder();
}
