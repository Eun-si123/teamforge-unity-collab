using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TeamForge.Launcher.Core;

// Native storage primitives. M5 private storage remains development-only:
// it never changes an existing ACL, publishes an approved baseline or enables
// the Node M5 gate. The Guest launch partial separately uses ordinary local
// directory identity, not the M5 private ACL policy. Validate through the same
// handle and pin directory handles without FILE_SHARE_DELETE until finished.
[SupportedOSPlatform("windows")]
internal static partial class WindowsPrivateStorage
{
    private const uint ReadControl = 0x00020000;
    private const uint ReadAttributes = 0x80;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint FileRenameInfo = 3;
    private const int FileNotFound = 2;
    private const int AlreadyExists = 183;
    private const string AppRootName = "TeamForgePrivateCheckpoints";
    private const uint CreateNew = 1;
    private const uint WriteThrough = 0x80000000;
    private const uint DeleteOnClose = 0x04000000;
    private const uint OpenExisting = 3;
    private const uint ShareRead = 1;
    private const uint ShareWrite = 2;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private const uint OwnerAndDacl = 0x00000005;
    private const uint FileObject = 1;
    private const uint Disk = 1;
    internal const int MaxRecordBytes = 16 * 1024 * 1024;
    internal const int MaxChunkBytes = 4 * 1024 * 1024;
    internal readonly record struct RootIdentity(uint Volume, ulong Index);
    private const int MaxSecurityDescriptorBytes = 1024 * 1024;

    internal static byte[] ReadAllBytes(string privateRoot, string filename, int maximumBytes, RootIdentity? expectedRoot = null, bool requireProtected = false)
    {
        if (maximumBytes < 1 || maximumBytes > MaxRecordBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        return WithPrivateParent(privateRoot, filename, (file, owner, _) =>
        {
            using SafeFileHandle handle = Open(file, GenericRead | ReadControl, ShareRead, isDirectory: false);
            return ReadOpenedRecord(handle, file, owner, maximumBytes, requireProtected);
        }, expectedRoot);
    }

    private static byte[] ReadOpenedRecord(SafeFileHandle handle, string file, SecurityIdentifier owner,
        int maximumBytes, bool requireProtected)
    {
        var before = Inspect(handle, file, isDirectory: false);
        RequireOwnerAcl(handle, owner, requireProtected: requireProtected);
        long length = before.Length;
        if (length < 1 || length > maximumBytes) Refuse();
        using var stream = new FileStream(handle, FileAccess.Read);
        byte[] content = new byte[checked((int)length)];
        stream.ReadExactly(content);
        if (stream.ReadByte() != -1) Refuse();
        var after = Inspect(handle, file, isDirectory: false);
        RequireOwnerAcl(handle, owner, requireProtected: requireProtected);
        if (after != before) Refuse();
        return content;
    }

    // Missing is distinguished only at the exact final file open; a missing
    // ancestor, malformed ACL, sharing error or other refusal is not absence.
    internal static byte[]? ReadCheckpointRecord(string privateRoot, bool intent, int maximumBytes, RootIdentity expectedRoot) =>
        ReadExactOptionalRecord(privateRoot, intent ? ".prepare-intent.json" : "candidate.json", maximumBytes, expectedRoot);

    // The only additional fixed name is a closed, not-yet-selected SQLite
    // generation. This native layer validates bytes and ownership, not schema.
    internal static byte[]? ReadGenerationRecord(string privateRoot, int maximumBytes, RootIdentity expectedRoot) =>
        ReadExactOptionalRecord(privateRoot, "durable-sessions.sqlite", maximumBytes, expectedRoot);

    private static byte[]? ReadExactOptionalRecord(string privateRoot, string name, int maximumBytes, RootIdentity expectedRoot)
    {
        if (maximumBytes < 1 || maximumBytes > MaxRecordBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        return WithPrivateParent(privateRoot, Path.Combine(privateRoot, name), (file, owner, _) =>
        {
            SafeFileHandle handle;
            try { handle = Open(file, GenericRead | ReadControl, ShareRead, isDirectory: false); }
            catch (IOException error) when (error.InnerException is Win32Exception native && native.NativeErrorCode == FileNotFound)
            { return (byte[]?)null; }
            using (handle) return ReadOpenedRecord(handle, file, owner, maximumBytes, requireProtected: true);
        }, expectedRoot);
    }

    // A new, empty private child only. Existing names and ACLs are never
    // taken over. The caller supplies an already verified private root.
    internal static void CreateNewPrivateDirectory(string privateRoot, string directory, RootIdentity? expectedRoot = null)
    {
        WithPrivateParent(privateRoot, directory, (target, owner, _) =>
        {
            bool created = WithOwnerSecurity(owner, directory: true, attributes =>
                CreateDirectoryW(target, attributes));
            if (!created) throw new IOException("Could not exclusively create private directory.");
            using SafeFileHandle handle = Open(target, ReadControl | ReadAttributes, ShareRead | ShareWrite, isDirectory: true);
            Inspect(handle, target, isDirectory: true);
            RequireOwnerAcl(handle, owner, requireProtected: true);
            return true;
        }, expectedRoot);
    }

    // Hold the exclusive file handle and the original pinned directory handles
    // for the helper lifetime. An empty protected marker can survive a crash;
    // the kernel's exclusive handle, not the marker's existence, is the lock.
    internal sealed class PrepareLease(SafeFileHandle file, List<SafeFileHandle> parents) : IDisposable
    {
        public void Dispose()
        {
            file.Dispose();
            for (int i = parents.Count - 1; i >= 0; i--) parents[i].Dispose();
        }
    }

    internal static PrepareLease AcquirePrepareLease(string privateRoot, RootIdentity expectedRoot)
    {
        var parents = new List<SafeFileHandle>();
        SafeFileHandle? acquired = null;
        try
        {
            var lease = WithPrivateParent(privateRoot, Path.Combine(privateRoot, ".prepare.windows.lock"), (file, owner, _) =>
            {
                const int FileExists = 80;
                var created = WithOwnerSecurity(owner, directory: false, attributes =>
                {
                    var handle = CreateFileW(file, GenericRead | GenericWrite | ReadControl, 0, attributes,
                        CreateNew, OpenReparsePoint | WriteThrough, IntPtr.Zero);
                    return (Handle: handle, Error: handle.IsInvalid ? Marshal.GetLastWin32Error() : 0);
                });
                acquired = created.Handle;
                if (acquired.IsInvalid)
                {
                    acquired.Dispose();
                    if (created.Error != FileExists && created.Error != AlreadyExists)
                        throw new IOException("Could not acquire private prepare lease.", new Win32Exception(created.Error));
                    acquired = Open(file, GenericRead | GenericWrite | ReadControl, 0, isDirectory: false);
                }
                var actual = Inspect(acquired, file, isDirectory: false);
                RequireOwnerAcl(acquired, owner, requireProtected: true);
                if (actual.Length != 0) Refuse("prepare_lock_not_empty");
                return new PrepareLease(acquired, parents);
            }, expectedRoot, retainParents: parents);
            acquired = null; // lease owns the handle; parents were transferred only after revalidation.
            return lease;
        }
        catch
        {
            acquired?.Dispose();
            for (int i = parents.Count - 1; i >= 0; i--) parents[i].Dispose();
            throw;
        }
    }

    internal readonly record struct PrivateDirectory(RootIdentity Identity, bool Created);

    // A slot directory is either created explicitly with a protected ACL
    // or reopened as exactly that protected owner directory. Inspect never
    // creates missing state, and ensure never repairs an existing ACL.
    internal static PrivateDirectory OpenPrivateDirectory(string privateRoot, string directory,
        bool create, RootIdentity? expectedRoot = null)
    {
        return WithPrivateParent(privateRoot, directory, (target,owner,_) =>
        {
            bool created = false;
            if (create)
            {
                var result = WithOwnerSecurity(owner, directory: true, attributes =>
                {
                    bool success = CreateDirectoryW(target, attributes);
                    return (Created: success, Error: success ? 0 : Marshal.GetLastWin32Error());
                });
                if (!result.Created && result.Error != AlreadyExists)
                    throw new IOException("Could not create or reopen private directory.",new Win32Exception(result.Error));
                created = result.Created;
            }
            using var handle = Open(target,ReadControl | ReadAttributes,ShareRead | ShareWrite,isDirectory:true);
            var info = Inspect(handle,target,isDirectory:true);
            RequireOwnerAcl(handle,owner,requireProtected:true);
            return new PrivateDirectory(new RootIdentity(info.Volume,info.Index),created);
        },expectedRoot);
    }

    // Create only a random-name staging file, not candidate.json or any
    // approved pointer. The explicit owner/DACL is present from CREATE_NEW,
    // even when the token's default owner differs. A failed process may leave
    // partial private staging, which is never a published candidate.
    internal static void WriteNewStagedRecord(string privateRoot, string filename, byte[] bytes, RootIdentity? expectedRoot = null) =>
        WriteNewStagedFile(privateRoot, filename, bytes, ".candidate-", expectedRoot);

    internal static void WritePrepareIntent(string privateRoot, string filename, byte[] bytes, RootIdentity expectedRoot) =>
        WriteNewStagedFile(privateRoot, filename, bytes, ".prepare-intent-", expectedRoot);

    // A descriptor-addressed managed root already supplies the unique
    // namespace. Use a fixed short staging leaf to avoid long Win32 paths.
    internal static void WriteManagedGenerationStage(string privateRoot, string filename, byte[] bytes, RootIdentity expectedRoot) =>
        WriteNewStagedFile(privateRoot, filename, bytes, ".g.tmp", expectedRoot, fixedName: true);

    private static void WriteNewStagedFile(string privateRoot, string filename, byte[] bytes, string prefix, RootIdentity? expectedRoot, bool fixedName = false)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length < 1 || bytes.Length > MaxRecordBytes) throw new ArgumentOutOfRangeException(nameof(bytes));
        byte[] snapshot = bytes.ToArray();
        WithPrivateParent(privateRoot, filename, (file, owner, _) =>
        {
            if (fixedName) { if (Path.GetFileName(file) != prefix) Refuse("invalid_staging_name"); }
            else RequireStagingName(file, prefix);

            using SafeFileHandle handle = WithOwnerSecurity(owner, directory: false, attributes =>
                CreateFileW(file, GenericRead | GenericWrite | ReadControl, 0, attributes, CreateNew,
                    OpenReparsePoint | WriteThrough, IntPtr.Zero));
            if (handle.IsInvalid) throw new IOException("Could not exclusively create private record staging.", new Win32Exception(Marshal.GetLastWin32Error()));
            var before = Inspect(handle, file, isDirectory: false);
            RequireOwnerAcl(handle, owner, requireProtected: true);
            if (before.Length != 0) Refuse("new_staging_not_empty");
            using var stream = new FileStream(handle, FileAccess.ReadWrite);
            stream.Write(snapshot);
            stream.Flush(flushToDisk: true);
            stream.Position = 0;
            byte[] readback = new byte[snapshot.Length];
            stream.ReadExactly(readback);
            if (!readback.AsSpan().SequenceEqual(snapshot) || stream.ReadByte() != -1)
                Refuse("staged_bytes_changed");
            var after = Inspect(handle, file, isDirectory: false);
            RequireOwnerAcl(handle, owner, requireProtected: true);
            if (before.Volume != after.Volume || before.Index != after.Index ||
                after.Length != snapshot.Length) Refuse("staging_identity_changed");
            return true;
        }, expectedRoot);
    }

    // SQLite must initialize a newly reserved file rather than create a
    // file with the token's default owner. Restrict this to one fixed name
    // in a fresh short scratch directory; never repair or truncate a file.
    internal static void ReserveGenerationScratch(string root, string filename, RootIdentity expectedRoot)
    {
        string? parent = Path.GetDirectoryName(filename);
        string name = Path.GetFileName(parent ?? "");
        if (Path.GetFileName(filename) != "g.db" ||
            !string.Equals(Path.GetDirectoryName(parent), root, StringComparison.OrdinalIgnoreCase) ||
            !name.StartsWith(".g-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[3..], "N", out Guid id) || name != ".g-" + id.ToString("N"))
            Refuse("invalid_generation_scratch");
        WithPrivateParent(root, filename, (file, owner, _) =>
        {
            using SafeFileHandle handle = WithOwnerSecurity(owner, directory: false, attributes =>
                CreateFileW(file, GenericRead | GenericWrite | ReadControl, 0, attributes, CreateNew,
                    OpenReparsePoint | WriteThrough, IntPtr.Zero));
            if (handle.IsInvalid) throw new IOException("Could not exclusively reserve private SQLite scratch.");
            var before = Inspect(handle, file, isDirectory: false);
            RequireOwnerAcl(handle, owner, requireProtected: true);
            if (before.Length != 0) Refuse("new_staging_not_empty");
            using var stream = new FileStream(handle, FileAccess.ReadWrite);
            stream.Flush(flushToDisk: true);
            var after = Inspect(handle, file, isDirectory: false);
            RequireOwnerAcl(handle, owner, requireProtected: true);
            if (before != after) Refuse("staging_identity_changed");
            return true;
        }, expectedRoot);
    }

    internal enum SealResult { Sealed, AlreadySealed }
    internal enum SealBoundary { BeforeRename, AfterRename }

    // Finalize only the private checkpoint record inside the existing slot.
    // Caller supplies the exact expected bytes from its verified review;
    // this does not authenticate the review or approve a public Baseline.
    // The only mutation is an exclusive rename of the very handle read.
    // A missing staging name can be reconciled only on explicit retry and
    // only if the protected final record has exactly the requested bytes.
    internal static SealResult SealCandidateRecord(string privateRoot, string stagingFilename, byte[] expectedBytes,
        bool recoverAfterInterruption = false, Action<SealBoundary>? observeBoundary = null, RootIdentity? expectedRoot = null) =>
        SealExactStagedFile(privateRoot, stagingFilename, expectedBytes, "candidate.json", ".candidate-",
            recoverAfterInterruption, observeBoundary, expectedRoot);

    internal static SealResult SealPrepareIntent(string privateRoot, string stagingFilename, byte[] expectedBytes,
        bool recoverAfterInterruption, RootIdentity expectedRoot) =>
        SealExactStagedFile(privateRoot, stagingFilename, expectedBytes, ".prepare-intent.json", ".prepare-intent-",
            recoverAfterInterruption, null, expectedRoot);

    internal static SealResult SealGenerationRecord(string privateRoot, string stagingFilename, byte[] expectedBytes,
        bool recoverAfterInterruption, RootIdentity expectedRoot) =>
        SealExactStagedFile(privateRoot, stagingFilename, expectedBytes, "durable-sessions.sqlite", ".candidate-",
            recoverAfterInterruption, null, expectedRoot);

    internal static SealResult SealManagedGenerationRecord(string privateRoot, string stagingFilename, byte[] expectedBytes,
        bool recoverAfterInterruption, RootIdentity expectedRoot) =>
        SealExactStagedFile(privateRoot, stagingFilename, expectedBytes, "durable-sessions.sqlite", ".g.tmp",
            recoverAfterInterruption, null, expectedRoot, fixedName: true);

    private static SealResult SealExactStagedFile(string privateRoot, string stagingFilename, byte[] expectedBytes,
        string finalName, string prefix, bool recoverAfterInterruption, Action<SealBoundary>? observeBoundary, RootIdentity? expectedRoot, bool fixedName = false)
    {
        ArgumentNullException.ThrowIfNull(expectedBytes);
        if (expectedBytes.Length < 1 || expectedBytes.Length > MaxRecordBytes)
            throw new ArgumentOutOfRangeException(nameof(expectedBytes));
        byte[] snapshot = expectedBytes.ToArray();
        return WithPrivateParent(privateRoot, stagingFilename, (file, owner, revalidateParents) =>
        {
            if (fixedName) { if (Path.GetFileName(file) != prefix) Refuse("invalid_staging_name"); }
            else RequireStagingName(file, prefix);
            string final = Path.Combine(Path.GetDirectoryName(file)!, finalName);
            SafeFileHandle handle;
            try
            {
                handle = Open(file, GenericRead | GenericWrite | DeleteAccess | ReadControl, 0,
                    isDirectory: false, writeThrough: true);
            }
            catch (IOException error) when (recoverAfterInterruption &&
                error.InnerException is Win32Exception native && native.NativeErrorCode == FileNotFound)
            {
                // Path-not-found, sharing/permission errors and every other
                // kind of failure are not equivalent to a missing stage.
                using var recovered = Open(final, GenericRead | ReadControl, ShareRead, isDirectory: false);
                using var recoveredStream = new FileStream(recovered, FileAccess.Read);
                VerifyExactRecord(recovered, recoveredStream, final, owner, snapshot);
                return SealResult.AlreadySealed;
            }
            using (handle)
            using (var stream = new FileStream(handle, FileAccess.ReadWrite))
            {
                var identity = VerifyExactRecord(handle, stream, file, owner, snapshot);
                observeBoundary?.Invoke(SealBoundary.BeforeRename);
                revalidateParents();
                if (VerifyExactRecord(handle, stream, file, owner, snapshot) != identity)
                    Refuse("staging_identity_changed");
                RenameExclusive(handle, final);
                // At this point the private name was committed even if
                // the process dies before any later acknowledgement.
                observeBoundary?.Invoke(SealBoundary.AfterRename);
                if (!FlushFileBuffers(handle))
                    throw new IOException("Could not flush the sealed private record.", new Win32Exception(Marshal.GetLastWin32Error()));
                var sealedIdentity = VerifyExactRecord(handle, stream, final, owner, snapshot);
                if (sealedIdentity.Volume != identity.Volume || sealedIdentity.Index != identity.Index)
                    Refuse("sealed_identity_changed");
                return SealResult.Sealed;
            }
        }, expectedRoot);
    }

    // Content-addressed data is never written directly to its final name.
    // A completed retry can reuse identical bytes only; invalid data or
    // a different existing object is refused, never replaced.
    internal static byte[] ReadChunk(string privateRoot, string hash, int expectedSize, RootIdentity? expectedRoot = null)
    {
        if (expectedSize < 1 || expectedSize > MaxChunkBytes)
            throw new ArgumentOutOfRangeException(nameof(expectedSize));
        string final = ChunkFilename(privateRoot, hash);
        byte[] bytes = ReadAllBytes(privateRoot, final, expectedSize, expectedRoot, requireProtected: true);
        if (bytes.Length != expectedSize || !ChunkHash(bytes).Equals(hash, StringComparison.Ordinal))
            Refuse("chunk_bytes_changed");
        return bytes;
    }

    internal static bool PutChunk(string privateRoot, string hash, byte[] bytes, RootIdentity? expectedRoot = null,
        Action<SealBoundary>? observeBoundary = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length < 1 || bytes.Length > MaxChunkBytes)
            throw new ArgumentOutOfRangeException(nameof(bytes));
        byte[] snapshot = bytes.ToArray();
        string final = ChunkFilename(privateRoot, hash);
        if (!ChunkHash(snapshot).Equals(hash, StringComparison.Ordinal)) Refuse("chunk_hash_mismatch");
        string chunks = Path.Combine(privateRoot, "chunks");
        string bucket = Path.GetDirectoryName(final)!;
        OpenPrivateDirectory(privateRoot, chunks, create: true, expectedRoot);
        OpenPrivateDirectory(privateRoot, bucket, create: true, expectedRoot);
        try
        {
            byte[] existing = ReadChunk(privateRoot, hash, snapshot.Length, expectedRoot);
            if (!existing.AsSpan().SequenceEqual(snapshot)) Refuse("chunk_bytes_changed");
            return false;
        }
        catch (IOException error) when (error.InnerException is Win32Exception native && native.NativeErrorCode == FileNotFound)
        {
            // Only native FileNotFound is a safe reason to attempt a new
            // exclusive write. Sharing, ACL and all other failures propagate.
        }
        string stage=Path.Combine(bucket, ".chunk-"+Guid.NewGuid().ToString("D")+".tmp");
        WriteNewStagedFile(privateRoot, stage, snapshot, ".chunk-", expectedRoot);
        SealExactStagedFile(privateRoot, stage, snapshot, hash, ".chunk-", false, observeBoundary, expectedRoot);
        // The handle was flushed and rechecked by the exact seal. A lost
        // acknowledgement is distinguishable by a later exact PutChunk.
        return true;
    }

    private static string ChunkHash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string ChunkFilename(string privateRoot, string hash)
    {
        if (hash.Length != 64 || hash.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            Refuse("invalid_chunk_hash");
        return Path.Combine(privateRoot, "chunks", hash[..2], hash);
    }

    private static void RequireStagingName(string file, string prefix)
    {
        string name = Path.GetFileName(file);
        const string suffix = ".tmp";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(suffix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[prefix.Length..^suffix.Length], "D", out var attempt) || attempt == Guid.Empty)
            Refuse("invalid_staging_name");
    }

    private static FileIdentity VerifyExactRecord(SafeFileHandle handle, FileStream stream, string filename,
        SecurityIdentifier owner, byte[] expected)
    {
        var before = Inspect(handle, filename, isDirectory: false);
        RequireOwnerAcl(handle, owner, requireProtected: true);
        if (before.Length != expected.Length) Refuse("record_length_changed");
        stream.Position = 0;
        byte[] readback = new byte[expected.Length];
        stream.ReadExactly(readback);
        if (!readback.AsSpan().SequenceEqual(expected) || stream.ReadByte() != -1)
            Refuse("record_bytes_changed");
        var after = Inspect(handle, filename, isDirectory: false);
        RequireOwnerAcl(handle, owner, requireProtected: true);
        if (after != before) Refuse("record_identity_changed");
        return before;
    }

    private static void RenameExclusive(SafeFileHandle handle, string filename) => RenameRecord(handle, filename, replaceExisting: false);

    private static void RenameRecord(SafeFileHandle handle, string filename, bool replaceExisting)
    {
        // FILE_RENAME_INFO holds a variable-length UTF-16 name. Use the
        // native struct's offsets (including x86/x64 alignment) rather than
        // assuming its fixed header is the same on all architectures.
        byte[] name = Encoding.Unicode.GetBytes(filename);
        int nameOffset = checked((int)Marshal.OffsetOf<RenameInformation>(nameof(RenameInformation.FileName)));
        int lengthOffset = checked((int)Marshal.OffsetOf<RenameInformation>(nameof(RenameInformation.FileNameLength)));
        int size = checked(Marshal.SizeOf<RenameInformation>() + name.Length);
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            // The immutable private seal leaves ReplaceIfExists false.
            // Only the fixed ordinary publication CAS requests replacement.
            // RootDirectory = NULL (absolute path).
            Marshal.Copy(new byte[size], 0, buffer, size);
            if (replaceExisting) Marshal.WriteInt32(buffer, 1);
            Marshal.WriteInt32(buffer, lengthOffset, name.Length);
            Marshal.Copy(name, 0, IntPtr.Add(buffer, nameOffset), name.Length);
            if (!SetFileInformationByHandle(handle, FileRenameInfo, buffer, (uint)size))
                throw new IOException("Could not exclusively seal the private checkpoint record.", new Win32Exception(Marshal.GetLastWin32Error()));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // Bind a helper connection to the identity of an existing protected
    // directory, not just its spelling. Every operation revalidates the root
    // using the freshly opened handle before accessing descendants.
    internal static RootIdentity InspectPrivateRoot(string privateRoot)
    {
        string root = OrdinaryPath(privateRoot);
        return WithPrivateParent(root, Path.Combine(root, ".private-storage-inspection"), (_, owner, _) =>
        {
            using SafeFileHandle handle = Open(root, ReadControl | ReadAttributes, ShareRead | ShareWrite, isDirectory: true);
            var identity = Inspect(handle, root, isDirectory: true);
            RequireOwnerAcl(handle, owner, requireProtected: true);
            return new RootIdentity(identity.Volume, identity.Index);
        });
    }

    internal readonly record struct AppRoot(string Path, RootIdentity Identity, bool Created);

    // The first private checkpoint root is product-owned, not selected by
    // a bridge request. Only the fixed child of the actual Windows Local
    // Application Data known folder can be created by the protocol.
    internal static AppRoot EnsureAppPrivateRoot(bool create = true)
    {
        string parent = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.DoNotVerify);
        if (string.IsNullOrWhiteSpace(parent)) Refuse("local_application_data_unavailable");
        return EnsurePrivateRootUnderOwnedParent(parent, create);
    }

    // Shared with the disposable fixture. This is not a protocol path
    // override: the external operation calls EnsureAppPrivateRoot only.
    internal static AppRoot EnsurePrivateRootUnderOwnedParent(string existingParent, bool create = true) =>
        EnsureProtectedChildUnderOwnedParent(existingParent, AppRootName, create);

    // The internal managed database path is derived from the reviewed
    // managed root and exact signed descriptor, never a caller-chosen leaf.
    // Existing ordinary parents are inspected, not modified. The new
    // generation directory receives an explicit protected owner-only ACL.
    internal static AppRoot EnsureManagedGenerationRoot(string managedRoot, string descriptorHash, bool create)
    {
        if (descriptorHash.Length != 64 || descriptorHash.Any(c => !(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')))
            Refuse("invalid_managed_generation_hash");
        string root = OrdinaryPath(managedRoot);
        return EnsureProtectedChildUnderOwnedParent(Path.Combine(root, ".teamforge-coordinator", "generations"), descriptorHash, create);
    }

    internal readonly record struct ZeroWalInspection(string RootToken, string DatabaseToken, long DatabaseLength,
        string? WalToken, string? ShmToken);

    // Read-only eligibility observation for interrupted owner-local recovery.
    // A is an existing ordinary trusted generation; B is the protected staged
    // generation. Never adopt/repair an ACL, open SQLite, delete a sidecar or
    // grant publication authority. A caller must separately prove signed A
    // state, exact B bytes and continued exclusion before any SQLite cleanup.
    internal static ZeroWalInspection InspectZeroWalGeneration(string managedRoot, string descriptorHash, bool successor)
    {
        if (descriptorHash.Length != 64 || descriptorHash.Any(c => !(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')))
            Refuse("invalid_managed_generation_hash");
        string root = Path.Combine(OrdinaryPath(managedRoot), ".teamforge-coordinator", "generations", descriptorHash);
        return WithTrustedOrdinaryParent(root, extendedPath: true, (owner, revalidate) =>
        {
            const string dbName = "durable-sessions.sqlite";
            const string walName = dbName + "-wal";
            const string shmName = dbName + "-shm";
            const string lockName = ".prepare.windows.lock";
            using var directory = Open(root, ReadControl | ReadAttributes, ShareRead | ShareWrite, isDirectory: true, useExtendedPath: true);
            var rootIdentity = Inspect(directory, root, isDirectory: true);
            if (successor) RequireOwnerAcl(directory, owner, requireProtected: true);
            string rootToken = Token(directory, rootIdentity);
            var handles = new List<(string Name, SafeFileHandle Handle, FileIdentity Identity, string Token)>();
            try
            {
                var names = Names();
                if (!names.Contains(dbName) || (successor && !names.Contains(lockName)) ||
                    (names.Contains(shmName) && !names.Contains(walName))) Refuse("unverified_sqlite_sidecars");
                foreach (string name in names.OrderBy(value => value, StringComparer.Ordinal))
                {
                    string file = Path.Combine(root, name);
                    // Disallow concurrent writable opens during observation.
                    // SQLite may legitimately inherit the B directory ACL on
                    // its sidecars; the sealed B database and lock must still
                    // have their protected ACLs.
                    var handle = Open(file, GenericRead | ReadControl, ShareRead, isDirectory: false, useExtendedPath: true);
                    try
                    {
                        var actual = Inspect(handle, file, isDirectory: false);
                        RequireFileTrust(handle, name);
                        if ((name == dbName && actual.Length <= 0) ||
                            ((name == walName || name == lockName) && actual.Length != 0) ||
                            (name == shmName && actual.Length != 32768))
                            Refuse("unverified_sqlite_sidecars");
                        handles.Add((name, handle, actual, Token(handle, actual)));
                    }
                    catch { handle.Dispose(); throw; }
                }
                revalidate();
                if (successor) RequireOwnerAcl(directory, owner, requireProtected: true);
                if (Inspect(directory, root, isDirectory: true) != rootIdentity ||
                    Token(directory, rootIdentity) != rootToken || !Names().SetEquals(names))
                    Refuse("generation_changed");
                foreach (var item in handles)
                {
                    RequireFileTrust(item.Handle, item.Name);
                    if (Inspect(item.Handle, Path.Combine(root, item.Name), isDirectory: false) != item.Identity ||
                        Token(item.Handle, item.Identity) != item.Token) Refuse("generation_changed");
                }
                var database = handles.Single(item => item.Name == dbName);
                return new ZeroWalInspection(rootToken, database.Token, database.Identity.Length,
                    handles.Where(item => item.Name == walName).Select(item => item.Token).SingleOrDefault(),
                    handles.Where(item => item.Name == shmName).Select(item => item.Token).SingleOrDefault());
            }
            finally
            {
                foreach (var item in handles) item.Handle.Dispose();
            }

            HashSet<string> Names()
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in Directory.EnumerateFileSystemEntries(root))
                {
                    string name = Path.GetFileName(entry);
                    if ((name != dbName && name != walName && name != shmName && !(successor && name == lockName)) ||
                        !names.Add(name)) Refuse("unverified_sqlite_sidecars");
                }
                return names;
            }
            void RequireFileTrust(SafeFileHandle handle, string name)
            {
                // Ordinary A is created by SQLite under the trusted ordinary
                // filesystem boundary (including the token's default owner).
                // Sealed B main/lock are explicitly owner-pinned; only SQLite's
                // newly created B sidecars may use a trusted privileged owner.
                if (!successor) RequireAppRootParentAcl(handle, owner);
                else if (name == dbName || name == lockName)
                    RequireOwnerAcl(handle, owner, requireProtected: true);
                else
                    RequireOwnerAcl(handle, owner, requireProtected: false, allowTrustedDefaultOwner: true);
            }
            static string Token(SafeFileHandle handle, FileIdentity identity)
            {
                var security = ReadOwnerAndDacl(handle);
                byte[] acl = new byte[security.BinaryLength];
                security.GetBinaryForm(acl, 0);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                hash.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant(
                    $"{identity.Volume:x8}:{identity.Index:x16}:{identity.Links:x8}:{identity.Length:x16}:{identity.LastWrite:x16}:")));
                hash.AppendData(acl);
                return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }
        });
    }

    // Fixed route marker used only by the owner-local Windows cutover.
    // The existing project route parent must be trusted; the exact leaf is
    // protected and empty. This helper authenticates filesystem identity,
    // not publication authority, which remains with the Node pointer CAS.
    internal static AppRoot EnsureManagedRouteRoot(string managedRoot, string projectUuid, string descriptorHash, bool create, bool requireAbsent)
    {
        if (!Guid.TryParseExact(projectUuid, "D", out var uuid) || uuid.ToString("D") != projectUuid ||
            projectUuid[14] < '1' || projectUuid[14] > '8' || !"89ab".Contains(projectUuid[19]))
            Refuse("invalid_managed_route_uuid");
        if (descriptorHash.Length != 64 || descriptorHash.Any(c => !(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')))
            Refuse("invalid_managed_generation_hash");
        string root = OrdinaryPath(managedRoot);
        return EnsureProtectedChildUnderOwnedParent(Path.Combine(root, ".teamforge-coordinator", "generation-routes", projectUuid),
            descriptorHash, create, requireEmpty: true, requireAbsent: requireAbsent);
    }

    private static AppRoot EnsureProtectedChildUnderOwnedParent(string existingParent, string child, bool create, bool requireEmpty = false, bool requireAbsent = false)
    {
        if (create && requireAbsent) Refuse("managed_route_mode");
        string parent = OrdinaryPath(existingParent);
        string root = Path.Combine(parent, child);
        return WithTrustedOrdinaryParent(parent, requireEmpty, (owner, Revalidate) =>
        {
            // Atomic create with explicit security. Existing protected roots
            // may be reopened, but no ACL is repaired or directory adopted
            // on any other native failure.
            Revalidate();
            if (requireAbsent)
            {
                CheckAbsent();
                Revalidate();
                CheckAbsent();
                // No identity is returned to subsequent file operations.
                return new AppRoot(root, default, false);
            }
            bool created = false;
            if (create)
            {
                var result = WithOwnerSecurity(owner, directory: true, attributes =>
                {
                    bool made = CreateDirectoryW(requireEmpty ? @"\\?\" + root : root, attributes);
                    return (Created: made, Error: made ? 0 : Marshal.GetLastWin32Error());
                });
                if (!result.Created && result.Error != AlreadyExists)
                    throw new IOException("Could not create or reopen private root.", new Win32Exception(result.Error));
                created = result.Created;
            }
            // Inspection never creates or repairs a root, even when absent.
            using var handle = Open(root, ReadControl | ReadAttributes, ShareRead | ShareWrite, isDirectory: true, useExtendedPath: requireEmpty);
            var actual = Inspect(handle, root, isDirectory: true);
            RequireOwnerAcl(handle, owner, requireProtected: true);
            if (requireEmpty && Directory.EnumerateFileSystemEntries(root).Any()) Refuse("managed_route_not_empty");
            Revalidate();
            if (Inspect(handle, root, isDirectory: true) != actual) Refuse("private_root_changed");
            RequireOwnerAcl(handle, owner, requireProtected: true);
            if (requireEmpty && Directory.EnumerateFileSystemEntries(root).Any()) Refuse("managed_route_not_empty");
            return new AppRoot(root, new RootIdentity(actual.Volume, actual.Index), created);

            void CheckAbsent()
            {
                try
                {
                    using var unexpected = Open(root, ReadAttributes, ShareRead | ShareWrite, isDirectory: true, useExtendedPath: true);
                    Refuse("managed_route_already_exists");
                }
                catch (IOException error) when (error.InnerException is Win32Exception native && native.NativeErrorCode == FileNotFound)
                {
                    // Because all parent handles are pinned, only an exact
                    // final FileNotFound establishes absence. Other failures
                    // (including access denied or path missing) are not absence.
                }
            }
        });
    }

    private static T WithTrustedOrdinaryParent<T>(string parent, bool extendedPath, Func<SecurityIdentifier, Action, T> operation)
    {
        string volume = Path.GetPathRoot(parent)!;
        var drive = new DriveInfo(volume);
        if (drive.DriveType != DriveType.Fixed || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            Refuse("private_root_volume");
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new UnauthorizedAccessException("No current Windows owner.");
        var ancestors = new List<(string Path, SafeFileHandle Handle, bool Parent)>();
        try
        {
            Add(volume);
            string directory = volume;
            foreach (string segment in Path.GetRelativePath(volume, parent).Split(Path.DirectorySeparatorChar))
            {
                directory = Path.Combine(directory, segment);
                Add(directory);
            }

            Revalidate();
            return operation(owner, Revalidate);

            void Add(string candidate)
            {
                bool isParent = string.Equals(candidate, parent, StringComparison.OrdinalIgnoreCase);
                var handle = Open(candidate, ReadAttributes | (isParent ? ReadControl : 0),
                    ShareRead | ShareWrite, isDirectory: true, useExtendedPath: extendedPath);
                try
                {
                    Inspect(handle, candidate, isDirectory: true);
                    if (isParent) RequireAppRootParentAcl(handle, owner);
                    ancestors.Add((candidate, handle, isParent));
                }
                catch { handle.Dispose(); throw; }
            }

            void Revalidate()
            {
                if (!ancestors.Any(entry => entry.Parent)) Refuse("private_root_parent_missing");
                foreach (var entry in ancestors)
                {
                    Inspect(entry.Handle, entry.Path, isDirectory: true);
                    if (entry.Parent) RequireAppRootParentAcl(entry.Handle, owner);
                }
            }
        }
        finally
        {
            for (int i = ancestors.Count - 1; i >= 0; i--) ancestors[i].Handle.Dispose();
        }
    }

    // Owner-local M5 fixed targets only. The Node owner holds the existing
    // publication/source CAS lock and validates the signed decision. This
    // native seam validates the exact file/ACL and flushes its replacement;
    // it is a process-interruption primitive, not directory power-loss proof.
    internal static void ReplaceReviewedPublishedPointer(string managedRoot, string projectUuid, string oldSha256, byte[] bytes,
        Action<SealBoundary>? observeBoundary = null, bool validateOnly = false)
    {
        if (!Guid.TryParseExact(projectUuid, "D", out var uuid) || uuid.ToString("D") != projectUuid ||
            projectUuid[14] < '1' || projectUuid[14] > '8' || !"89ab".Contains(projectUuid[19]))
            Refuse("invalid_managed_route_uuid");
        ReplaceReviewedOrdinaryRecord(Path.Combine(OrdinaryPath(managedRoot), projectUuid, "metadata"), "published.json",
            oldSha256, bytes, observeBoundary, validateOnly);
    }

    internal static void ReplaceReviewedSourceDescriptor(string sourceRoot, string oldSha256, byte[] bytes,
        Action<SealBoundary>? observeBoundary = null, bool validateOnly = false) =>
        ReplaceReviewedOrdinaryRecord(Path.Combine(OrdinaryPath(sourceRoot), "ProjectSettings"), "TeamForgeProject.json",
            oldSha256, bytes, observeBoundary, validateOnly);

    private const int MaxReviewedRecordBytes = 65_536;

    private static void ReplaceReviewedOrdinaryRecord(string existingParent, string name, string oldSha256, byte[] bytes,
        Action<SealBoundary>? observeBoundary, bool validateOnly)
    {
        if (oldSha256.Length != 64 || oldSha256.Any(c => !(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) ||
            bytes.Length < 1 || bytes.Length > MaxReviewedRecordBytes) Refuse("invalid_reviewed_record");
        byte[] expected = bytes.ToArray();
        byte[] oldDigest = Convert.FromHexString(oldSha256);
        string parent = OrdinaryPath(existingParent);
        string destination = Path.Combine(parent, name);
        WithTrustedOrdinaryParent(parent, extendedPath: true, (owner, revalidate) =>
        {
            // Ordinary publication files may inherit read permission. Preserve
            // their actual owner/DACL exactly; don't replace with private ACL
            // or broaden it. An unusual existing ACL that a new sibling does
            // not inherit is deliberately refused, not repaired.
            (FileIdentity Identity, byte[] Security) ReadPrevious()
            {
                using var previous = Open(destination, GenericRead | ReadControl | DeleteAccess, ShareRead, isDirectory: false, useExtendedPath: true);
                if (!GetFileInformationByHandle(previous, out var attributes) ||
                    ((FileAttributes)attributes.Attributes & FileAttributes.ReadOnly) != 0) Refuse("reviewed_record_readonly");
                using var stream = new FileStream(previous, FileAccess.Read);
                var old = Inspect(previous, destination, isDirectory: false);
                RequireAppRootParentAcl(previous, owner);
                byte[] security = SecurityBytes(previous);
                if (old.Length < 1 || old.Length > MaxReviewedRecordBytes) Refuse("reviewed_record_size");
                byte[] prior = new byte[checked((int)old.Length)];
                stream.ReadExactly(prior);
                if (stream.ReadByte() != -1 || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(prior), oldDigest) ||
                    Inspect(previous, destination, isDirectory: false) != old ||
                    !SecurityBytes(previous).AsSpan().SequenceEqual(security)) Refuse("reviewed_record_changed");
                return (old, security);
            }

            static byte[] SecurityBytes(SafeFileHandle handle)
            {
                var security = ReadOwnerAndDacl(handle);
                byte[] value = new byte[security.BinaryLength];
                security.GetBinaryForm(value, 0);
                return value;
            }

            revalidate();
            var previous = ReadPrevious();
            string stage = Path.Combine(parent, ".m5-" + Guid.NewGuid().ToString("N") + ".tmp");
            using var replacement = CreateFileW(@"\\?\" + stage,
                GenericRead | GenericWrite | DeleteAccess | ReadControl, 0, IntPtr.Zero,
                CreateNew, OpenReparsePoint | WriteThrough | (validateOnly ? DeleteOnClose : 0), IntPtr.Zero);
            if (replacement.IsInvalid)
                throw new IOException("Could not create reviewed sibling staging file.", new Win32Exception(Marshal.GetLastWin32Error()));
            using var writer = new FileStream(replacement, FileAccess.ReadWrite);
            RequireAppRootParentAcl(replacement, owner);
            if (!SecurityBytes(replacement).AsSpan().SequenceEqual(previous.Security)) Refuse("reviewed_record_acl_differs");
            writer.Write(expected);
            writer.Flush(flushToDisk: true);
            var staged = VerifyReplacement(stage);
            observeBoundary?.Invoke(SealBoundary.BeforeRename);
            revalidate();
            var current = ReadPrevious();
            if (current.Identity != previous.Identity || !current.Security.AsSpan().SequenceEqual(previous.Security) ||
                VerifyReplacement(stage) != staged) Refuse("reviewed_record_changed");
            // The validation stage is owned by this handle and removed by the OS
            // upon close. It proves bounded bytes, inherited ACL, sharing and
            // stage eligibility, not a future rename or power-loss durability.
            if (validateOnly) return true;
            // ReadPrevious's handle is closed for the same-volume rename.
            // The cooperating Node CAS lock remains held. No claim is made
            // about a malicious same-account process ignoring that lock.
            RenameRecord(replacement, destination, replaceExisting: true);
            observeBoundary?.Invoke(SealBoundary.AfterRename);
            if (!FlushFileBuffers(replacement))
                throw new IOException("Could not flush reviewed replacement.", new Win32Exception(Marshal.GetLastWin32Error()));
            var final = VerifyReplacement(destination);
            if (staged.Volume != final.Volume || staged.Index != final.Index) Refuse("reviewed_record_identity_changed");
            revalidate();
            return true;

            FileIdentity VerifyReplacement(string path)
            {
                var before = Inspect(replacement, path, isDirectory: false);
                RequireAppRootParentAcl(replacement, owner);
                if (before.Length != expected.Length || !SecurityBytes(replacement).AsSpan().SequenceEqual(previous.Security))
                    Refuse("reviewed_replacement_changed");
                writer.Position = 0;
                byte[] actual = new byte[expected.Length];
                writer.ReadExactly(actual);
                if (writer.ReadByte() != -1 || !actual.AsSpan().SequenceEqual(expected) ||
                    Inspect(replacement, path, isDirectory: false) != before ||
                    !SecurityBytes(replacement).AsSpan().SequenceEqual(previous.Security))
                    Refuse("reviewed_replacement_changed");
                return before;
            }
        });
    }

    private static T WithPrivateParent<T>(string privateRoot, string filename, Func<string, SecurityIdentifier, Action, T> operation,
        RootIdentity? expectedRoot = null, List<SafeFileHandle>? retainParents = null)
    {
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
            if (!pinned.Any(pin => pin.Root)) Refuse();
            void Revalidate()
            {
                foreach (var pin in pinned)
                {
                    var identity = Inspect(pin.Handle, pin.Path, isDirectory: true);
                    if (pin.Root && expectedRoot is { } required &&
                        required != new RootIdentity(identity.Volume, identity.Index)) Refuse("bound_root_changed");
                    if (pin.Private) RequireOwnerAcl(pin.Handle, owner, requireProtected: pin.Root);
                }
            }
            T result = operation(file, owner, Revalidate);
            Revalidate();
            if (retainParents is not null)
            {
                retainParents.AddRange(pinned.Select(pin => pin.Handle));
                pinned.Clear();
            }
            return result;

            void AddDirectory(string candidate)
            {
                bool isRoot = string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase);
                bool isPrivate = isRoot || PathSafety.IsContainedBy(candidate, root);
                var opened = Open(candidate, ReadAttributes | (isPrivate ? ReadControl : 0), ShareRead | ShareWrite, isDirectory: true);
                try
                {
                    var identity = Inspect(opened, candidate, isDirectory: true);
                    if (isRoot && expectedRoot is { } required &&
                        required != new RootIdentity(identity.Volume, identity.Index)) Refuse("bound_root_changed");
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

    private static T WithOwnerSecurity<T>(SecurityIdentifier owner, bool directory, Func<IntPtr, T> create)
    {
        FileSystemSecurity security = directory ? new DirectorySecurity() : new FileSecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var rule = new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None,
            PropagationFlags.None, AccessControlType.Allow);
        if (security is DirectorySecurity directorySecurity) directorySecurity.AddAccessRule(rule);
        else ((FileSecurity)security).AddAccessRule(rule);
        byte[] blob = security.GetSecurityDescriptorBinaryForm();
        GCHandle pinned = GCHandle.Alloc(blob, GCHandleType.Pinned);
        IntPtr attributes = IntPtr.Zero;
        try
        {
            attributes = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityAttributes>());
            Marshal.StructureToPtr(new SecurityAttributes
            {
                Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
                Descriptor = pinned.AddrOfPinnedObject(),
                InheritHandle = 0,
            }, attributes, false);
            return create(attributes);
        }
        finally
        {
            if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
            pinned.Free();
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

    private static SafeFileHandle Open(string path, uint desired, uint share, bool isDirectory, bool writeThrough = false, bool useExtendedPath = false)
    {
        SafeFileHandle handle = CreateFileW(useExtendedPath ? @"\\?\" + path : path, desired, share, IntPtr.Zero, OpenExisting,
            OpenReparsePoint | (isDirectory ? BackupSemantics : 0) | (writeThrough ? WriteThrough : 0), IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException("Private storage could not be opened.", new Win32Exception(error));
        }
        return handle;
    }

    private record struct FileIdentity(uint Volume, ulong Index, uint Links, long Length, ulong LastWrite);

    private static FileIdentity Inspect(SafeFileHandle handle, string expected, bool isDirectory,
        bool allowOrdinaryGuestCloudDirectory = false)
    {
        if (GetFileType(handle) != Disk) Refuse();
        if (!GetFileInformationByHandle(handle, out var info)) Refuse();
        var attributes = (FileAttributes)info.Attributes;
        bool validAttributes;
        if (allowOrdinaryGuestCloudDirectory)
        {
            // Only ordinary Guest DIRECTORY pins use this opt-in. Private
            // checkpoint directories and all lock/receipt files retain the
            // original strict reparse, type, link and identity requirements.
            if (!isDirectory || !CloudFolder.TryReadHandleTag(handle, out var tagAttributes, out var tag))
                throw new IOException("The ordinary Guest directory type could not be verified from its handle.");
            if (!CloudFolder.IsOrdinaryGuestDirectory(attributes, tagAttributes, tag))
                throw new InvalidDataException("The Guest directory is redirected or has an unsupported reparse type.");
            validAttributes = true;
        }
        else validAttributes = (attributes & FileAttributes.ReparsePoint) == 0;
        if (!validAttributes ||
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

    private static RawSecurityDescriptor ReadOwnerAndDacl(SafeFileHandle handle)
    {
        uint result = GetSecurityInfo(handle, FileObject, OwnerAndDacl, out _, out _, out _, out _, out IntPtr descriptor);
        try
        {
            if (result != 0 || descriptor == IntPtr.Zero) Refuse("security_descriptor_unavailable");
            uint size = GetSecurityDescriptorLength(descriptor);
            if (size == 0 || size > MaxSecurityDescriptorBytes) Refuse("security_descriptor_size");
            byte[] data = new byte[checked((int)size)];
            Marshal.Copy(descriptor, data, 0, data.Length);
            return new RawSecurityDescriptor(data, 0);
        }
        finally { if (descriptor != IntPtr.Zero) _ = LocalFree(descriptor); }
    }

    // A product root uses the actual user SID and protected owner-only DACL.
    // Its *existing known-folder parent* is not the private root: Windows
    // may assign ownership to the trusted Administrators/SYSTEM boundary.
    // Permit effective read/traverse-only grants there, since the new root
    // is explicitly protected and cannot inherit those grants. Never allow
    // an ordinary trustee to write, delete children, change ACL/owner, or
    // take over the parent; reject unknown ACE types rather than guess.
    private static void RequireAppRootParentAcl(SafeFileHandle handle, SecurityIdentifier owner)
    {
        var security = ReadOwnerAndDacl(handle);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        bool Trusted(SecurityIdentifier? sid) => sid is not null &&
            (sid.Equals(owner) || sid.Equals(system) || sid.Equals(admins));
        if (!Trusted(security.Owner)) Refuse("untrusted_app_root_parent_owner");
        var dacl = security.DiscretionaryAcl;
        if (dacl is null || (security.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0)
            Refuse("missing_app_root_parent_dacl");
        // FILE_LIST_DIRECTORY | FILE_READ_EA | FILE_TRAVERSE |
        // FILE_READ_ATTRIBUTES | READ_CONTROL | SYNCHRONIZE, plus the
        // corresponding generic read/execute rights. No generic write/all.
        const uint parentReadOnly = 0x001200a9u | GenericRead | 0x20000000u;
        foreach (GenericAce entry in dacl!)
        {
            if (entry is not CommonAce ace || ace.IsCallback ||
                (ace.AceQualifier != AceQualifier.AccessAllowed && ace.AceQualifier != AceQualifier.AccessDenied))
                Refuse("unsupported_app_root_parent_ace");
            var common = (CommonAce)entry;
            if (common.AceQualifier == AceQualifier.AccessDenied || (common.AceFlags & AceFlags.InheritOnly) != 0)
                continue;
            if (!Trusted(common.SecurityIdentifier) && (unchecked((uint)common.AccessMask) & ~parentReadOnly) != 0)
                Refuse("unexpected_app_root_parent_write_trustee");
        }
    }

    private static void RequireOwnerAcl(SafeFileHandle handle, SecurityIdentifier owner, bool requireProtected,
        bool allowTrustedDefaultOwner = false)
    {
        var security = ReadOwnerAndDacl(handle);
        var dacl = security.DiscretionaryAcl;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        if (!Equals(security.Owner, owner) &&
            !(allowTrustedDefaultOwner && (Equals(security.Owner, system) || Equals(security.Owner, admins))))
            Refuse("owner_sid_mismatch");
        if (dacl is null || (security.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0)
            Refuse("missing_dacl");
        if (requireProtected && (security.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0)
            Refuse("unprotected_private_root");
        // SYSTEM/Administrators are the Windows equivalent of a trusted
        // privileged host boundary; ordinary users/groups are not.
        bool ownerAllowed = false;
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

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Refuse(string reason = "path_or_identity") => throw new UnauthorizedAccessException($"Private Windows storage is not verified ({reason}).");

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal uint Length;
        internal IntPtr Descriptor;
        internal int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RenameInformation
    {
        internal uint Flags;
        internal IntPtr RootDirectory;
        internal uint FileNameLength;
        internal char FileName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoByHandle
    {
        internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        internal uint VolumeSerial, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string filename, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flags, IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, uint informationClass, IntPtr information, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle handle);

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
