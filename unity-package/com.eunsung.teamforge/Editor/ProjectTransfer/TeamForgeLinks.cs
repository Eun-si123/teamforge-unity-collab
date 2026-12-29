using System;
using System.IO;
#if UNITY_EDITOR_WIN
using System.Runtime.InteropServices;
#endif

namespace EunSung.TeamForge
{
    /// <summary>
    /// Tells a link from a folder or file that OneDrive (or another sync app) keeps. Windows flags both as
    /// reparse points, but one that is only kept in sync is where it says it is. A Project on the Desktop
    /// or in Documents often stands in such a folder. The Launcher's CloudFolder does the same.
    /// </summary>
    internal static class TeamForgeLinks
    {
        /// <summary>Whether something with these attributes leads elsewhere. What can't be told is taken for a link.</summary>
        internal static bool IsLink(string path, FileAttributes attributes) =>
            (attributes & FileAttributes.ReparsePoint) != 0 && !(TryReadTag(path, out var tag) && IsCloudTag(tag));

        internal static bool IsLink(FileSystemInfo item) => IsLink(item.FullName, item.Attributes);

        // IO_REPARSE_TAG_CLOUD to IO_REPARSE_TAG_CLOUD_F differ only in the four bits left out here.
        internal static bool IsCloudTag(uint tag) => (tag & 0xFFFF0FFF) == 0x9000001A;

#if UNITY_EDITOR_WIN
        private static bool TryReadTag(string path, out uint tag)
        {
            tag = 0;
            var full = Path.GetFullPath(path).TrimEnd('\\', '/');
            var data = new byte[592]; // WIN32_FIND_DATAW
            var handle = FindFirstFile(full.StartsWith(@"\\", StringComparison.Ordinal) ? full : @"\\?\" + full, data);
            if (handle == new IntPtr(-1)) return false;
            FindClose(handle);
            if (((FileAttributes)BitConverter.ToUInt32(data, 0) & FileAttributes.ReparsePoint) == 0) return false;
            tag = BitConverter.ToUInt32(data, 36); // dwReserved0
            return true;
        }

        [DllImport("kernel32.dll", EntryPoint = "FindFirstFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern IntPtr FindFirstFile(string fileName, [Out] byte[] findData);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindClose(IntPtr handle);
#else
        private static bool TryReadTag(string path, out uint tag)
        {
            tag = 0;
            return false;
        }
#endif
    }
}
