using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TeamForge.Launcher.Core;

// Development-only native reader for the eventual M5 Windows storage backend.
// It never changes an ACL, publishes a record or enables the Node M5 gate.
// Validate and read through the same handle, and hold all directory handles
// without FILE_SHARE_DELETE until the operation finishes.
[SupportedOSPlatform("windows")]
internal static class WindowsPrivateStorageReader
{
    private const uint ReadControl = 0x00020000;
    private const uint ReadAttributes = 0x80;
    private const uint GenericRead = 0x80000000;
    private const uint OpenExisting = 3;
    private const uint ShareRead = 1;
    private const uint ShareWrite = 2;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private const uint OwnerAndDacl = 0x00000005;
    private const uint FileObject = 1;
    private const uint Disk = 1;
    private const int MaxRecordBytes = 16 * 1024 * 1024;
    private const int MaxSecurityDescriptorBytes = 1024 * 1024;

    internal static byte[] ReadAllBytes(string privateRoot, string filename, int maximumBytes)
    {
        if (maximumBytes < 1 || maximumBytes > MaxRecordBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        string root = OrdinaryPath(privateRoot);
        string file = OrdinaryPath(filename);
        PathSafety.RequireContainedBy(file, root, "Private record");
        string volume = Path.GetPathRoot(root)!;
        var drive = new DriveInfo(volume);
        if (drive.DriveType != DriveType.Fixed || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            Refuse();
        using var identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier owner = identity.User ?? throw new UnauthorizedAccessException("No current Windows owner.");
        var pinned = new List<(string Path, SafeFileHandle Handle, bool Private, bool Root)>();
        try
        {
            string parent = Path.GetDirectoryName(file)!;
            string directory = volume;
            // Hold ancestors from the actual local volume, not merely the
            // final directory. The protected private root is required.
            AddDirectory(directory);
            foreach (string segment in Path.GetRelativePath(volume, parent).Split(Path.DirectorySeparatorChar))
            {
                directory = Path.Combine(directory, segment);
                AddDirectory(directory);
            }

            using SafeFileHandle handle = Open(file, GenericRead | ReadControl, ShareRead, isDirectory: false);
            var before = Inspect(handle, file, isDirectory: false);
            RequireOwnerAcl(handle, owner, requireProtected: false);
            long length = before.Length;
            if (length < 1 || length > maximumBytes) Refuse();
            using var stream = new FileStream(handle, FileAccess.Read);
            byte[] content = new byte[checked((int)length)];
            stream.ReadExactly(content);
            if (stream.ReadByte() != -1) Refuse();
            var after = Inspect(handle, file, isDirectory: false);
            RequireOwnerAcl(handle, owner, requireProtected: false);
            if (after != before) Refuse();
            // Recheck private ancestor ACLs while the same handles are held.
            // The exact private root must still be present in this chain.
            foreach (var pin in pinned)
            {
                Inspect(pin.Handle, pin.Path, isDirectory: true);
                if (pin.Private) RequireOwnerAcl(pin.Handle, owner, requireProtected: pin.Root);
            }
            if (!pinned.Any(pin => pin.Root)) Refuse();
            return content;

            void AddDirectory(string candidate)
            {
                bool isRoot = string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase);
                bool isPrivate = isRoot || PathSafety.IsContainedBy(candidate, root);
                var opened = Open(candidate, ReadAttributes | (isPrivate ? ReadControl : 0), ShareRead | ShareWrite, isDirectory: true);
                try
                {
                    Inspect(opened, candidate, isDirectory: true);
                    if (isPrivate) RequireOwnerAcl(opened, owner, requireProtected: isRoot);
                    pinned.Add((candidate, opened, isPrivate, isRoot));
                }
                catch { opened.Dispose(); throw; }
            }
        }
        finally
        {
            for (int i = pinned.Count - 1; i >= 0; i--) pinned[i].Handle.Dispose();
        }
    }

    private static string OrdinaryPath(string input)
    {
        string full = PathSafety.NormalizeAbsolute(input, "Private storage path");
        if (full.Length < 4 || full[1] != ':' || full[2] != '\\' ||
            !char.IsAsciiLetter(full[0]) ||
            !string.Equals(Path.TrimEndingDirectorySeparator(input), Path.TrimEndingDirectorySeparator(full), StringComparison.OrdinalIgnoreCase))
            Refuse();
        full = Path.TrimEndingDirectorySeparator(full);
        foreach (string segment in full[3..].Split('\\'))
        {
            if (segment.Length == 0 || segment[^1] is '.' or ' ' ||
                segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                Refuse();
            string stem = segment.Split('.')[0].ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                 "123456789¹²³".Contains(stem[3])))
                Refuse();
        }
        return full;
    }

    private static SafeFileHandle Open(string path, uint desired, uint share, bool isDirectory)
    {
        SafeFileHandle handle = CreateFileW(path, desired, share, IntPtr.Zero, OpenExisting,
            OpenReparsePoint | (isDirectory ? BackupSemantics : 0), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException("Private storage could not be opened.", new Win32Exception(error));
        }
        return handle;
    }

    private record struct FileIdentity(uint Volume, ulong Index, uint Links, long Length, ulong LastWrite);

    private static FileIdentity Inspect(SafeFileHandle handle, string expected, bool isDirectory)
    {
        if (GetFileType(handle) != Disk) Refuse();
        if (!GetFileInformationByHandle(handle, out var info)) Refuse();
        var attributes = (FileAttributes)info.Attributes;
        if ((attributes & FileAttributes.ReparsePoint) != 0 ||
            ((attributes & FileAttributes.Directory) != 0) != isDirectory ||
            (!isDirectory && info.NumberOfLinks != 1) || Combine(info.IndexHigh, info.IndexLow) == 0) Refuse();
        var name = new StringBuilder(32768);
        uint size = GetFinalPathNameByHandleW(handle, name, (uint)name.Capacity, 0);
        if (size == 0 || size >= name.Capacity ||
            !string.Equals(Path.TrimEndingDirectorySeparator(name.ToString()), Path.TrimEndingDirectorySeparator(@"\\?\" + expected),
                StringComparison.OrdinalIgnoreCase)) Refuse();
        return new FileIdentity(info.VolumeSerial, Combine(info.IndexHigh, info.IndexLow), info.NumberOfLinks,
            checked((long)Combine(info.SizeHigh, info.SizeLow)), Combine(info.WriteHigh, info.WriteLow));
    }

    private static ulong Combine(uint high, uint low) => ((ulong)high << 32) | low;

    private static void RequireOwnerAcl(SafeFileHandle handle, SecurityIdentifier owner, bool requireProtected)
    {
        uint result = GetSecurityInfo(handle, FileObject, OwnerAndDacl, out _, out _, out _, out _, out IntPtr descriptor);
        try
        {
            if (result != 0 || descriptor == IntPtr.Zero) Refuse("security_descriptor_unavailable");
            uint size = GetSecurityDescriptorLength(descriptor);
            if (size == 0 || size > MaxSecurityDescriptorBytes) Refuse("security_descriptor_size");
            byte[] data = new byte[checked((int)size)];
            Marshal.Copy(descriptor, data, 0, data.Length);
            var security = new RawSecurityDescriptor(data, 0);
            var dacl = security.DiscretionaryAcl;
            if (!Equals(security.Owner, owner)) Refuse("owner_sid_mismatch");
            if (dacl is null || (security.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0)
                Refuse("missing_dacl");
            if (requireProtected && (security.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0)
                Refuse("unprotected_private_root");
            // SYSTEM/Administrators are the Windows equivalent of a trusted
            // privileged host boundary; ordinary users/groups are not.
            bool ownerAllowed = false;
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            foreach (GenericAce entry in dacl!)
            {
                if (entry is not CommonAce ace || ace.IsCallback || ace.AceQualifier != AceQualifier.AccessAllowed)
                    Refuse("unsupported_ace");
                var allowed = (CommonAce)entry;
                var sid = allowed.SecurityIdentifier;
                if (!sid.Equals(owner) && !sid.Equals(system) && !sid.Equals(admins)) Refuse("unexpected_allow_trustee");
                if (sid.Equals(owner) && allowed.AccessMask != 0 && (allowed.AceFlags & AceFlags.InheritOnly) == 0)
                    ownerAllowed = true;
            }
            if (!ownerAllowed) Refuse("no_effective_owner_allow");
        }
        finally { if (descriptor != IntPtr.Zero) _ = LocalFree(descriptor); }
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Refuse(string reason = "path_or_identity") => throw new UnauthorizedAccessException($"Private Windows storage is not verified ({reason}).");

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoByHandle
    {
        internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        internal uint VolumeSerial, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string filename, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flags, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoByHandle information);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint pathSize, uint flags);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint securityInfo,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
