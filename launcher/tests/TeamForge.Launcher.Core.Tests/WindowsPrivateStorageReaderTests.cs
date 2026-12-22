using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using TeamForge.Launcher.Core;

internal static class WindowsPrivateStorageReaderTests
{
    internal static Task RunAsync()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        RunOnWindows();
        return Task.CompletedTask;
    }

    [SupportedOSPlatform("windows")]
    private static void RunOnWindows()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = identity.User ?? throw new InvalidOperationException("No current user SID.");
        string root = Path.Combine(Path.GetTempPath(), "teamforge-private-reader-" + Guid.NewGuid().ToString("N"));
        var info = new DirectoryInfo(root);
        var acl = new DirectorySecurity();
        acl.SetOwner(owner);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        info.Create(acl);
        string? junction = null;
        try
        {
            string subdirectory = Path.Combine(root, "private");
            Directory.CreateDirectory(subdirectory);
            string record = Path.Combine(subdirectory, "candidate.json");
            byte[] bytes = "signed-candidate-B"u8.ToArray();
            File.WriteAllBytes(record, bytes);
            // An elevated Windows process can have BUILTIN\\Administrators
            // as its token default owner. A private fixture must bind the
            // exact current user SID, not silently broaden the production
            // owner requirement to accept all Administrators-owned files.
            // Capture the actual default-owner outcome without printing SIDs.
            var childInfo = new DirectoryInfo(subdirectory);
            var recordInfo = new FileInfo(record);
            var rootSecurity = info.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            var childSecurity = childInfo.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            var recordSecurity = recordInfo.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            Console.WriteLine($"PRIVATE_FIXTURE rootOwner={OwnerMatches(rootSecurity)} rootProtected={rootSecurity.AreAccessRulesProtected} childOwner={OwnerMatches(childSecurity)} fileOwner={OwnerMatches(recordSecurity)}");
            if (!OwnerMatches(rootSecurity))
            {
                rootSecurity.SetOwner(owner);
                info.SetAccessControl(rootSecurity);
            }
            if (!rootSecurity.AreAccessRulesProtected)
                throw new InvalidOperationException("The fixture's explicit root ACL was not protected.");
            if (!OwnerMatches(childSecurity))
            {
                childSecurity.SetOwner(owner);
                childInfo.SetAccessControl(childSecurity);
            }
            if (!OwnerMatches(recordSecurity))
            {
                recordSecurity.SetOwner(owner);
                recordInfo.SetAccessControl(recordSecurity);
            }
            Require(OwnerMatches(info.GetAccessControl(AccessControlSections.Owner)) &&
                OwnerMatches(childInfo.GetAccessControl(AccessControlSections.Owner)) &&
                OwnerMatches(recordInfo.GetAccessControl(AccessControlSections.Owner)),
                "The fixture must bind every private entry to the current user SID.");
            Require(WindowsPrivateStorage.ReadAllBytes(root, record, 1024).SequenceEqual(bytes),
                "Exact private bytes were not read through the validated handle.");
            Refused(() => WindowsPrivateStorage.ReadAllBytes(root, record, bytes.Length - 1));

            // Product staging primitives explicitly bind ownership at the
            // instant of creation. No post-create ACL repair is used here.
            string fresh = Path.Combine(root, "fresh");
            WindowsPrivateStorage.CreateNewPrivateDirectory(root, fresh);
            var freshAcl = new DirectoryInfo(fresh).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            Require(OwnerMatches(freshAcl) && freshAcl.AreAccessRulesProtected,
                "The newly created directory did not have the exact protected owner.");
            string staged = Path.Combine(fresh, ".candidate-" + Guid.NewGuid().ToString("D") + ".tmp");
            WindowsPrivateStorage.WriteNewStagedRecord(root, staged, bytes);
            var stagedAcl = new FileInfo(staged).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            Require(OwnerMatches(stagedAcl) && stagedAcl.AreAccessRulesProtected,
                "The new staging file did not have the exact protected owner.");
            Require(WindowsPrivateStorage.ReadAllBytes(root, staged, 1024).SequenceEqual(bytes),
                "Reopened staged bytes differ.");
            Refused(() => { WindowsPrivateStorage.CreateNewPrivateDirectory(root, fresh); return Array.Empty<byte>(); });
            Refused(() => { WindowsPrivateStorage.WriteNewStagedRecord(root, staged, "different"u8.ToArray()); return Array.Empty<byte>(); });
            Require(WindowsPrivateStorage.ReadAllBytes(root, staged, 1024).SequenceEqual(bytes),
                "The duplicate-name refusal changed the existing staging file.");
            string forbiddenFinal = Path.Combine(fresh, "candidate.json");
            Refused(() => { WindowsPrivateStorage.WriteNewStagedRecord(root, forbiddenFinal, bytes); return Array.Empty<byte>(); });
            Require(!File.Exists(forbiddenFinal), "Staging unexpectedly created the final record.");

            // Real additional alias for the exact record, not a mock link count.
            string alias = Path.Combine(root, "alias.json");
            if (!CreateHardLinkW(alias, record, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                Refused(() => WindowsPrivateStorage.ReadAllBytes(root, record, 1024));
                Require(File.ReadAllBytes(alias).SequenceEqual(bytes), "Refused read changed the alias.");
                Require(File.ReadAllBytes(record).SequenceEqual(bytes), "Refused read changed the original.");
            }
            finally { File.Delete(alias); }
            Require(WindowsPrivateStorage.ReadAllBytes(root, record, 1024).SequenceEqual(bytes),
                "Removing the link did not restore ordinary verification.");

            // Explicit actual ACL granting the ordinary Everyone group access.
            var file = new FileInfo(record);
            var changed = file.GetAccessControl(AccessControlSections.Access);
            var original = changed.GetSecurityDescriptorBinaryForm();
            changed.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.ReadData, AccessControlType.Allow));
            try
            {
                file.SetAccessControl(changed);
                Refused(() => WindowsPrivateStorage.ReadAllBytes(root, record, 1024));
                Require(File.ReadAllBytes(record).SequenceEqual(bytes), "Refused ACL changed the original.");
            }
            finally
            {
                var restored = new FileSecurity();
                restored.SetSecurityDescriptorBinaryForm(original, AccessControlSections.Access);
                file.SetAccessControl(restored);
            }
            Require(WindowsPrivateStorage.ReadAllBytes(root, record, 1024).SequenceEqual(bytes),
                "Restored ACL was not accepted.");

            // An active writer cannot be shared with the validated reader.
            using (var writer = new FileStream(record, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                Refused(() => WindowsPrivateStorage.ReadAllBytes(root, record, 1024));
            Require(WindowsPrivateStorage.ReadAllBytes(root, record, 1024).SequenceEqual(bytes),
                "Write-handle refusal affected the original file.");

            // The private root itself must be protected from inherited ACL
            // changes, not only the individual record.
            var rootAcl = info.GetAccessControl(AccessControlSections.Access);
            var rootOriginal = rootAcl.GetSecurityDescriptorBinaryForm();
            rootAcl.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
            try
            {
                info.SetAccessControl(rootAcl);
                Refused(() => WindowsPrivateStorage.ReadAllBytes(root, record, 1024));
                string forbiddenDirectory = Path.Combine(root, "refused-directory");
                string forbiddenStage = Path.Combine(root, ".candidate-" + Guid.NewGuid().ToString("D") + ".tmp");
                Refused(() => { WindowsPrivateStorage.CreateNewPrivateDirectory(root, forbiddenDirectory); return Array.Empty<byte>(); });
                Refused(() => { WindowsPrivateStorage.WriteNewStagedRecord(root, forbiddenStage, bytes); return Array.Empty<byte>(); });
                Require(!Directory.Exists(forbiddenDirectory) && !File.Exists(forbiddenStage),
                    "An unprotected root allowed a new entry.");
            }
            finally
            {
                var restored = new DirectorySecurity();
                restored.SetSecurityDescriptorBinaryForm(rootOriginal, AccessControlSections.Access);
                info.SetAccessControl(restored);
            }
            Require(WindowsPrivateStorage.ReadAllBytes(root, record, 1024).SequenceEqual(bytes),
                "Restored protected root was not accepted.");

            Refused(() => WindowsPrivateStorage.ReadAllBytes(root, record + ":alternate", 1024));

            // Junction uses the production existing native directory helper;
            // the target is still inside this disposable root.
            junction = Path.Combine(root, "linked-dir");
            WindowsJunction.Create(junction, subdirectory);
            Refused(() => WindowsPrivateStorage.ReadAllBytes(root, Path.Combine(junction, "candidate.json"), 1024));
            Directory.Delete(junction);
            junction = null;
            Require(WindowsPrivateStorage.ReadAllBytes(root, record, 1024).SequenceEqual(bytes),
                "Junction refusal affected the original file.");
        }
        finally
        {
            if (junction is not null && Directory.Exists(junction)) Directory.Delete(junction);
            Directory.Delete(root, recursive: true);
        }

        bool OwnerMatches(FileSystemSecurity security) => Equals(security.GetOwner(typeof(SecurityIdentifier)), owner);
    }

    private static void Refused(Func<byte[]> operation)
    {
        try { _ = operation(); }
        catch (UnauthorizedAccessException) { return; }
        catch (IOException) { return; }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Unsafe private storage read succeeded.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newFileName, string existingFileName, IntPtr securityAttributes);
}
