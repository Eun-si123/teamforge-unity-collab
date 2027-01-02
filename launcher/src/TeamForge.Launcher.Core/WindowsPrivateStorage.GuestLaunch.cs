using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TeamForge.Launcher.Core;

internal sealed record GuestLaunchCommit(Process Process, bool RecoveryRecorded, Action? RetireAfterExit = null);

internal sealed class GuestStartupOutcomeUnknownException(Exception? inner = null)
    : IOException("Unity startup could not be confirmed. The startup reservation was retained.", inner);

// An earlier reservation could not prove its child ended. This is distinct
// from an attempted new Process.Start with an uncertain result.
internal sealed class GuestStartupBlockedException(Exception? inner = null)
    : IOException("A previous Unity startup is still active or has an unresolved outcome.", inner);

internal interface IGuestLaunchLease : IDisposable
{
    GuestLaunchCommit ReserveAndStart(VerifiedExistingProject project, string descriptor, ProcessStartInfo info,
        Func<ProcessStartInfo, Process?> start);
}

internal static partial class WindowsPrivateStorage
{

    // Separate responsibility from M5 owner-only ACLs: the ordinary verified
    // Guest destination can have its existing user-selected ACL. Pin the real
    // local ancestors against rename/reparse, without changing permissions.
    internal sealed class GuestLaunchLease : IGuestLaunchLease
    {
        private readonly string _metadata, _active, _state;
        private readonly VerifiedExistingProject _project;
        private readonly List<(string Path, SafeFileHandle Handle, FileIdentity Identity)> _parents;
        private readonly SafeFileHandle _activation;
        private bool _disposed;
        private readonly RootIdentity _metadataIdentity, _activeIdentity, _stateIdentity;

        private GuestLaunchLease(VerifiedExistingProject project, string metadata, string active, string state,
            List<(string Path, SafeFileHandle Handle, FileIdentity Identity)> parents, SafeFileHandle activation)
        {
            _project = project; _metadata = metadata; _active = active; _state = state;
            _parents = parents; _activation = activation;
            _metadataIdentity = IdentityOf(metadata);
            _activeIdentity = IdentityOf(active);
            _stateIdentity = IdentityOf(state);
        }

        internal static GuestLaunchLease Acquire(VerifiedExistingProject project, string stateRoot)
        {
            var projects = OrdinaryPath(project.ProjectsRoot);
            var active = OrdinaryPath(project.ActivePath);
            // This type originates from existing revision verification; still
            // derive the fixed metadata filename from the canonical shape.
            if (!Guid.TryParseExact(project.ProjectUuid, "D", out var uuid) ||
                uuid.ToString("D") != project.ProjectUuid || project.BaselineRevision <= 0)
                throw new InvalidDataException("Invalid Guest startup identity.");
            var projectDir = Path.Combine(projects, project.ProjectUuid);
            var expected = Path.Combine(projectDir, "active", UnityLaunchPolicy.StartupRevisionName(project));
            if (!string.Equals(expected, active, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid Guest startup path.");
            var metadata = OrdinaryPath(Path.Combine(projectDir, "metadata"));
            // State is separately verified by the existing Guest inspection.
            // A record on removable storage must not resolve a foreign PC's
            // PID using this Windows process namespace.
            var state = OrdinaryPath(stateRoot);
            if (PathSafety.IsContainedBy(state, projects) || PathSafety.IsContainedBy(projects, state) ||
                string.Equals(state, projects, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Guest startup state overlaps its project storage.");
            var parents = new List<(string Path, SafeFileHandle Handle, FileIdentity Identity)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            SafeFileHandle? lease = null;
            try
            {
                foreach (var target in new[] { metadata, active, state })
                {
                    var volume = Path.GetPathRoot(target)!;
                    var drive = new DriveInfo(volume);
                    if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                        throw new IOException("Guest startup requires an ordinary local drive.");
                    Pin(volume);
                    var directory = volume;
                    foreach (var segment in Path.GetRelativePath(volume, target).Split(Path.DirectorySeparatorChar))
                    {
                        directory = Path.Combine(directory, segment);
                        Pin(directory);
                    }
                }
                string lockPath = Path.Combine(metadata, "activation.lock");
                lease = CreateFileW(@"\\?\" + lockPath, GenericRead | GenericWrite | DeleteAccess, 0, IntPtr.Zero,
                    CreateNew, OpenReparsePoint | DeleteOnClose, IntPtr.Zero);
                if (lease.IsInvalid)
                    throw new IOException("Another activation may be in progress; no lock was changed.", new Win32Exception(Marshal.GetLastWin32Error()));
                Inspect(lease, lockPath, isDirectory: false);
                var result = new GuestLaunchLease(project, metadata, active, state, parents, lease);
                result.Revalidate();
                return result;
            }
            catch
            {
                lease?.Dispose();
                for (int i = parents.Count - 1; i >= 0; i--) parents[i].Handle.Dispose();
                throw;
            }

            void Pin(string directory)
            {
                if (!seen.Add(directory)) return;
                SafeFileHandle handle;
                try { handle = Open(directory, ReadAttributes, ShareRead | ShareWrite, isDirectory: true, useExtendedPath: true); }
                catch (IOException error) { throw new IOException("The selected Guest directory could not be opened safely.", error); }
                try { parents.Add((directory, handle, Inspect(handle, directory, isDirectory: true, allowOrdinaryGuestCloudDirectory: true))); }
                catch { handle.Dispose(); throw; }
            }
        }

        private RootIdentity IdentityOf(string path)
        {
            var identity = _parents.Single(parent => string.Equals(parent.Path, path, StringComparison.OrdinalIgnoreCase)).Identity;
            return new(identity.Volume, identity.Index);
        }

        private void Revalidate()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (var pin in _parents)
            {
                var actual = Inspect(pin.Handle, pin.Path, isDirectory: true, allowOrdinaryGuestCloudDirectory: true);
                // Directory timestamps/contents legitimately change. Only
                // stable native object identity and normal path are pinned.
                if (actual.Volume != pin.Identity.Volume || actual.Index != pin.Identity.Index)
                    throw new IOException("Guest startup directory changed.");
            }
        }

        private (string Marker, GuestStartupReservation Receipt) ReservationFor(VerifiedExistingProject project, string descriptor)
        {
            Revalidate();
            if (project.ProjectUuid != _project.ProjectUuid || project.BaselineRevision != _project.BaselineRevision ||
                project.ManifestSha256 != _project.ManifestSha256 ||
                !string.Equals(project.ActivePath, _active, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Guest startup lease does not match the final project.");
            var receipt = new GuestStartupReservation(project.ProjectUuid, UnityLaunchPolicy.StartupRevisionName(project),
                project.ManifestSha256, PathSafety.RequireSha256(descriptor, "Startup descriptor"),
                _metadataIdentity.Volume, _metadataIdentity.Index, _activeIdentity.Volume, _activeIdentity.Index, _stateIdentity.Volume, _stateIdentity.Index);
            string marker = UnityLaunchPolicy.StartupReservationPath(project);
            if (!string.Equals(Path.GetDirectoryName(marker), _metadata, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Guest startup reservation path changed.");
            return (marker, receipt);
        }

        // A caller observing the exact child exit can try this under a new,
        // short activation lease. Busy/uncertain state remains untouched.
        internal void RetireCompletedStartup(VerifiedExistingProject project, string descriptor, GuestStartupChild? expected = null)
        {
            var (marker, receipt) = ReservationFor(project, descriptor);
            Reconcile(marker, receipt, expected);
        }

        public GuestLaunchCommit ReserveAndStart(VerifiedExistingProject project, string descriptor, ProcessStartInfo info,
            Func<ProcessStartInfo, Process?> start)
        {
            try { return ReserveAndStartCore(project, descriptor, info, start); }
            catch (UnauthorizedAccessException error)
            { throw new IOException("The selected Guest startup reservation could not be verified safely.", error); }
        }

        private GuestLaunchCommit ReserveAndStartCore(VerifiedExistingProject project, string descriptor, ProcessStartInfo info,
            Func<ProcessStartInfo, Process?> start)
        {
            var (marker, receipt) = ReservationFor(project, descriptor);
            Reconcile(marker, receipt);
            if (UnityLaunchPolicy.IsOpenInUnity(_active))
                throw new IOException("This project is already open in Unity.");

            using var handle = CreateFileW(@"\\?\" + marker, GenericRead | GenericWrite | DeleteAccess, 0, IntPtr.Zero,
                CreateNew, OpenReparsePoint | WriteThrough, IntPtr.Zero);
            if (handle.IsInvalid)
                throw new IOException("Could not safely reserve this Unity startup.", new Win32Exception(Marshal.GetLastWin32Error()));
            Inspect(handle, marker, isDirectory: false);
            using var stream = new FileStream(handle, FileAccess.ReadWrite);
            var operation = Guid.NewGuid();
            try
            {
                stream.Write(receipt.Pending(operation));
                stream.Flush(flushToDisk: true);
                Revalidate();
                if (UnityLaunchPolicy.IsOpenInUnity(_active))
                    throw new IOException("This project is already open in Unity.");
            }
            catch
            {
                // We own this exact file and have not invoked start at all.
                // If retirement itself fails, retain the uncertain record.
                MarkDelete(handle);
                throw;
            }
            // After calling start, outcome is ambiguous if it throws. Do not
            // remove pending or partial records in finally.
            Process child;
            try { child = start(info) ?? throw new GuestStartupOutcomeUnknownException(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or TimeoutException)
            {
                throw new GuestStartupOutcomeUnknownException(error);
            }
            try
            {
                if (!GetProcessTimes(child.SafeHandle, out long creation, out _, out _, out _) || creation <= 0)
                    return new(child, false);
                var identity = new GuestStartupChild(child.Id, creation);
                stream.Write(Encoding.ASCII.GetBytes(identity.Suffix));
                stream.Flush(flushToDisk: true);
                return new(child, true, () =>
                {
                    // This callback is independent of the original launch
                    // lease and retires only the exact observed child.
                    using var exitLease = AcquireGuestLaunchLease(project, _state);
                    exitLease.RetireCompletedStartup(project, descriptor, identity);
                });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
            {
                // The child DID start. Retain the uncertain record and report
                // that recovery metadata could not be completed separately.
                return new(child, false);
            }
        }

        private void Reconcile(string marker, GuestStartupReservation receipt, GuestStartupChild? expected = null)
        {
            using var handle = CreateFileW(@"\\?\" + marker, GenericRead | DeleteAccess, 0, IntPtr.Zero,
                OpenExisting, OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                if (Marshal.GetLastWin32Error() == FileNotFound) return;
                throw new GuestStartupBlockedException(new Win32Exception(Marshal.GetLastWin32Error()));
            }
            using var stream = new FileStream(handle, FileAccess.Read);
            GuestStartupChild child;
            try
            {
                var before = Inspect(handle, marker, isDirectory: false);
                if (before.Length <= 0 || before.Length > GuestStartupReservation.MaximumBytes)
                    throw new GuestStartupBlockedException();
                byte[] bytes = new byte[checked((int)before.Length)];
                stream.ReadExactly(bytes);
                if (stream.ReadByte() != -1 || Inspect(handle, marker, isDirectory: false) != before ||
                    receipt.ReadCompleted(bytes) is not { } known)
                    throw new GuestStartupBlockedException();
                child = known;
            }
            catch (Exception error) when (error is not GuestStartupBlockedException &&
                error is (IOException or UnauthorizedAccessException or InvalidDataException))
            { throw new GuestStartupBlockedException(error); }
            // An asynchronous exit callback cannot retire a newer receipt.
            if (expected is { } exact && child != exact) return;
            if (!KnownChildEnded(child) || UnityLaunchPolicy.IsOpenInUnity(_active))
                throw new GuestStartupBlockedException();
            Revalidate();
            // Delete this inspected object via its existing exclusive handle,
            // never reopen a path or unlink an unknown marker.
            MarkDelete(handle);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _activation.Dispose();
            for (int i = _parents.Count - 1; i >= 0; i--) _parents[i].Handle.Dispose();
        }
    }

    internal static GuestLaunchLease AcquireGuestLaunchLease(VerifiedExistingProject project, string stateRoot)
    {
        try { return GuestLaunchLease.Acquire(project, stateRoot); }
        catch (UnauthorizedAccessException error)
        { throw new IOException("The selected Guest directory or activation reservation could not be verified.", error); }
    }

    private static void MarkDelete(SafeFileHandle handle)
    {
        IntPtr disposition = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(disposition, 1);
            // FILE_DISPOSITION_INFO contains one BOOLEAN, class 4.
            if (!SetFileInformationByHandle(handle, 4, disposition, 1))
                throw new IOException("Could not retire the verified startup record.", new Win32Exception(Marshal.GetLastWin32Error()));
        }
        finally { Marshal.FreeHGlobal(disposition); }
    }

    // A missing PID is only relevant because a completed record proves the
    // exact child was previously observed. Access denied is always unknown.
    internal static bool KnownChildEnded(GuestStartupChild child)
    {
        const uint QueryLimitedInformation = 0x1000, Synchronize = 0x00100000;
        using var handle = OpenProcess(QueryLimitedInformation | Synchronize, false, (uint)child.Pid);
        if (handle.IsInvalid)
        {
            const int InvalidParameter = 87;
            if (Marshal.GetLastWin32Error() != InvalidParameter) return false;
            try { using var process = Process.GetProcessById(child.Pid); return false; }
            catch (ArgumentException) { return true; }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or UnauthorizedAccessException) { return false; }
        }
        if (!GetProcessTimes(handle, out long actualCreation, out _, out _, out _) || actualCreation <= 0) return false;
        if (actualCreation != child.CreationFileTime) return true; // PID reused, not the recorded child
        const uint WaitObject0 = 0;
        return WaitForSingleObject(handle, 0) == WaitObject0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
}
