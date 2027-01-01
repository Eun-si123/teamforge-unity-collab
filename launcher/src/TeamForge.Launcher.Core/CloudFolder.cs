using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TeamForge.Launcher.Core;

/// <summary>
/// Tells a folder or file that OneDrive (or another sync app) keeps from a link. Windows flags both as
/// reparse points, but one that is only kept in sync is where it says it is: nothing leads elsewhere.
/// The Desktop and Documents of many PCs are such folders. Windows hides the flag from some programs
/// (seen with .NET) and shows it to others (seen with Node), so nothing here relies on seeing it.
/// </summary>
internal static class CloudFolder
{
    // IO_REPARSE_TAG_CLOUD to IO_REPARSE_TAG_CLOUD_F differ only in these four bits.
    private const uint CloudTag = 0x9000001A;
    private const uint CloudTagMask = 0xFFFF0FFF;
    private const int FindDataSize = 592; // WIN32_FIND_DATAW
    private const int FindDataTag = 36; // dwReserved0

    /// <summary>Whether something flagged as a reparse point leads elsewhere. What can't be told is taken for a link.</summary>
    internal static bool IsLink(string path, FileAttributes attributes) =>
        (attributes & FileAttributes.ReparsePoint) != 0 && !(TryReadTag(path, out var tag) && IsCloudTag(tag));

    internal static bool IsCloudTag(uint tag) => (tag & CloudTagMask) == CloudTag;

    // Guest directory handles need the same non-redirecting cloud-tag
    // allowance as ordinary PathSafety, but must identify the *opened*
    // object rather than re-querying its name. A hidden reparse bit does
    // not make an unexpected nonzero tag acceptable.
    internal static bool IsOrdinaryGuestDirectory(FileAttributes identityAttributes, FileAttributes tagAttributes, uint tag)
    {
        if ((identityAttributes & FileAttributes.Directory) == 0 || (tagAttributes & FileAttributes.Directory) == 0)
            return false;
        if (tag != 0) return IsCloudTag(tag);
        return ((identityAttributes | tagAttributes) & FileAttributes.ReparsePoint) == 0;
    }

    internal static bool TryReadHandleTag(SafeFileHandle handle, out FileAttributes attributes, out uint tag)
    {
        attributes = default;
        tag = 0;
        if (!OperatingSystem.IsWindows()) return false;
        // Reuse the existing visibility policy for Cloud Files. Query even
        // if GetFileInformationByHandle said ordinary: Windows can hide the
        // placeholder attribute from particular callers.
        var before = ShowPlaceholders(PlaceholdersShown);
        try
        {
            const uint FileAttributeTagInfoClass = 9; // FILE_INFO_BY_HANDLE_CLASS
            if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, out var info,
                (uint)Marshal.SizeOf<FileAttributeTagInfo>())) return false;
            attributes = (FileAttributes)info.Attributes;
            tag = info.ReparseTag;
            return true;
        }
        finally
        {
            if (before >= 0) ShowPlaceholders(before);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        internal uint Attributes;
        internal uint ReparseTag;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, uint informationClass,
        out FileAttributeTagInfo information, uint size);

    /// <summary>Whether a sync app keeps the folder, or one above it.</summary>
    internal static bool IsKept(string path)
    {
        for (var current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (TryReadTag(current, out var tag) && IsCloudTag(tag)) return true;
        }
        return false;
    }

    private static bool TryReadTag(string path, out uint tag)
    {
        tag = 0;
        if (!OperatingSystem.IsWindows()) return false;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var data = new byte[FindDataSize];
        var before = ShowPlaceholders(PlaceholdersShown);
        try
        {
            var handle = FindFirstFile(full.StartsWith(@"\\", StringComparison.Ordinal) ? full : @"\\?\" + full, data);
            if (handle == new IntPtr(-1)) return false;
            FindClose(handle);
        }
        finally
        {
            if (before >= 0) ShowPlaceholders(before);
        }
        if (((FileAttributes)BitConverter.ToUInt32(data, 0) & FileAttributes.ReparsePoint) == 0) return false;
        tag = BitConverter.ToUInt32(data, FindDataTag);
        return true;
    }

    private const sbyte PlaceholdersShown = 2;

    /// <summary>Has this thread see the flag or not. Answers what it was, or a negative number where that can't be set.</summary>
    private static sbyte ShowPlaceholders(sbyte mode)
    {
        try { return RtlSetThreadPlaceholderCompatibilityMode(mode); }
        catch (EntryPointNotFoundException) { return -1; }
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern sbyte RtlSetThreadPlaceholderCompatibilityMode(sbyte mode);

    [DllImport("kernel32.dll", EntryPoint = "FindFirstFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr FindFirstFile(string fileName, [Out] byte[] findData);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr handle);
}
