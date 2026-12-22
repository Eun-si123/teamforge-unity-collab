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

            // Native first-root creation/reopen uses the same production
            // primitive on a disposable owned parent; no ACL repair allowed.
            Refused(() => { _ = WindowsPrivateStorage.EnsurePrivateRootUnderOwnedParent(root, create: false); return Array.Empty<byte>(); });
            Require(!Directory.Exists(Path.Combine(root,"TeamForgePrivateCheckpoints")), "Read-only root inspection created a missing directory.");
            var firstRoot = WindowsPrivateStorage.EnsurePrivateRootUnderOwnedParent(root);
            Require(firstRoot.Created && Path.GetFileName(firstRoot.Path) == "TeamForgePrivateCheckpoints" &&
                WindowsPrivateStorage.InspectPrivateRoot(firstRoot.Path) == firstRoot.Identity,
                "Private root creation did not return its exact protected identity.");
            var again = WindowsPrivateStorage.EnsurePrivateRootUnderOwnedParent(root);
            Require(!again.Created && again.Identity == firstRoot.Identity, "Private root reopen replaced the root.");
            var inspected = WindowsPrivateStorage.EnsurePrivateRootUnderOwnedParent(root, create: false);
            Require(!inspected.Created && inspected.Identity == firstRoot.Identity, "Read-only root inspection replaced the root.");
            string privateSlot=Path.Combine(firstRoot.Path,"slot");
            Refused(() => { _=WindowsPrivateStorage.OpenPrivateDirectory(firstRoot.Path,privateSlot,false,firstRoot.Identity);return Array.Empty<byte>(); });
            Require(!Directory.Exists(privateSlot),"Inspect created a missing slot.");
            var slotCreated=WindowsPrivateStorage.OpenPrivateDirectory(firstRoot.Path,privateSlot,true,firstRoot.Identity);
            var slotInspected=WindowsPrivateStorage.OpenPrivateDirectory(firstRoot.Path,privateSlot,false,firstRoot.Identity);
            var slotReopened=WindowsPrivateStorage.OpenPrivateDirectory(firstRoot.Path,privateSlot,true,firstRoot.Identity);
            Require(slotCreated.Created && !slotInspected.Created && !slotReopened.Created &&
                slotCreated.Identity==slotInspected.Identity && slotCreated.Identity==slotReopened.Identity &&
                WindowsPrivateStorage.InspectPrivateRoot(privateSlot)==slotCreated.Identity,
                "Private slot ensure/inspect did not preserve the protected identity.");
            // Native immutable content storage: wrong hash cannot create
            // the chunk tree; same bytes may be reused without replacement.
            byte[] chunkBytes = System.Text.Encoding.UTF8.GetBytes("protected chunk bytes");
            string chunkHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(chunkBytes)).ToLowerInvariant();
            Refused(() => { _=WindowsPrivateStorage.PutChunk(privateSlot,new string('0',64),chunkBytes,slotCreated.Identity);return Array.Empty<byte>(); });
            Require(!Directory.Exists(Path.Combine(privateSlot,"chunks")),"Wrong hash created chunk directories.");
            Require(WindowsPrivateStorage.PutChunk(privateSlot,chunkHash,chunkBytes,slotCreated.Identity),
                "Native chunk was not exclusively stored.");
            Require(!WindowsPrivateStorage.PutChunk(privateSlot,chunkHash,chunkBytes,slotCreated.Identity),
                "Exact chunk reuse must not replace the original.");
            Require(WindowsPrivateStorage.ReadChunk(privateSlot,chunkHash,chunkBytes.Length,slotCreated.Identity).SequenceEqual(chunkBytes),
                "Native chunk read changed bytes.");
            Refused(() => WindowsPrivateStorage.ReadChunk(privateSlot,chunkHash,chunkBytes.Length-1,slotCreated.Identity));
            string corruptPath=Path.Combine(privateSlot,"chunks",chunkHash[..2],chunkHash);
            byte[] corruptBytes=chunkBytes.ToArray();corruptBytes[0]^=1;
            File.WriteAllBytes(corruptPath,corruptBytes);
            Refused(() => WindowsPrivateStorage.ReadChunk(privateSlot,chunkHash,chunkBytes.Length,slotCreated.Identity));
            Refused(() => { _=WindowsPrivateStorage.PutChunk(privateSlot,chunkHash,chunkBytes,slotCreated.Identity);return Array.Empty<byte>(); });
            Require(File.ReadAllBytes(corruptPath).SequenceEqual(corruptBytes),"A bad existing chunk was overwritten.");
            // Force two independent calls to reach the rename boundary with
            // different exclusive stages for the same absent hash.
            byte[] raceBytes = System.Text.Encoding.UTF8.GetBytes("same chunk, two independent writers");
            string raceHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(raceBytes)).ToLowerInvariant();
            using var raceBarrier = new Barrier(2);
            (bool Stored, Exception? Failure) RaceWrite()
            {
                try
                {
                    bool stored=WindowsPrivateStorage.PutChunk(privateSlot,raceHash,raceBytes,slotCreated.Identity,boundary =>
                    {
                        if(boundary==WindowsPrivateStorage.SealBoundary.BeforeRename &&
                           !raceBarrier.SignalAndWait(TimeSpan.FromSeconds(10)))
                            throw new TimeoutException("Independent chunk writers did not both reach the rename boundary.");
                    });
                    return (stored,null);
                }
                catch(Exception error) {return (false,error);}
            }
            var writerA=Task.Run(RaceWrite);
            var writerB=Task.Run(RaceWrite);
            Require(Task.WaitAll([writerA,writerB],TimeSpan.FromSeconds(20)),"Concurrent native chunk write did not finish.");
            var outcomes=new[]{writerA.Result,writerB.Result};
            Require(outcomes.Count(x=>x.Stored && x.Failure is null)==1 &&
                outcomes.Count(x=>!x.Stored && x.Failure is IOException or UnauthorizedAccessException)==1,
                "Concurrent native chunks require one exact exclusive commit and one refusal.");
            var freshRoot=WindowsPrivateStorage.InspectPrivateRoot(privateSlot);
            Require(freshRoot==slotCreated.Identity &&
                WindowsPrivateStorage.ReadChunk(privateSlot,raceHash,raceBytes.Length,freshRoot).SequenceEqual(raceBytes) &&
                !WindowsPrivateStorage.PutChunk(privateSlot,raceHash,raceBytes,freshRoot),
                "Chunk race did not recover the existing identical commitment.");
            Console.WriteLine("PASS native private immutable chunk, exact retry, corruption refusal and concurrent exclusive commit");
            string suspectParent = Path.Combine(root, "suspect-root-parent");
            WindowsPrivateStorage.CreateNewPrivateDirectory(root, suspectParent);
            string suspect = Path.Combine(suspectParent, "TeamForgePrivateCheckpoints");
            WindowsPrivateStorage.CreateNewPrivateDirectory(root, suspect);
            var suspectDirectory = new DirectoryInfo(suspect);
            var suspectAcl = suspectDirectory.GetAccessControl(AccessControlSections.Access);
            suspectAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid,null),
                FileSystemRights.ReadData,AccessControlType.Allow));
            suspectDirectory.SetAccessControl(suspectAcl);
            var beforeSuspect = suspectDirectory.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm();
            Refused(() => { _ = WindowsPrivateStorage.EnsurePrivateRootUnderOwnedParent(suspectParent); return Array.Empty<byte>(); });
            Require(suspectDirectory.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm().SequenceEqual(beforeSuspect),
                "An existing unsafe root ACL was changed.");

            string readParent = Path.Combine(root,"read-parent");
            WindowsPrivateStorage.CreateNewPrivateDirectory(root,readParent);
            var read = new DirectoryInfo(readParent);
            var readAcl = read.GetAccessControl(AccessControlSections.Access);
            readAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid,null),
                FileSystemRights.ReadAndExecute,AccessControlType.Allow));
            read.SetAccessControl(readAcl);
            var readChild = WindowsPrivateStorage.EnsurePrivateRootUnderOwnedParent(readParent);
            Require(readChild.Created && WindowsPrivateStorage.InspectPrivateRoot(readChild.Path)==readChild.Identity,
                "Read/traverse access to the parent leaked into or blocked the protected child.");

            string broadParent = Path.Combine(root, "broader-parent");
            WindowsPrivateStorage.CreateNewPrivateDirectory(root,broadParent);
            var broad = new DirectoryInfo(broadParent);
            var broadAcl = broad.GetAccessControl(AccessControlSections.Access);
            broadAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid,null),
                FileSystemRights.WriteData,AccessControlType.Allow));
            broad.SetAccessControl(broadAcl);
            Refused(() => { _ = WindowsPrivateStorage.EnsurePrivateRootUnderOwnedParent(broadParent); return Array.Empty<byte>(); });
            Require(!Directory.Exists(Path.Combine(broadParent,"TeamForgePrivateCheckpoints")),
                "An untrusted parent was used for a private root.");
            string linkedParent = Path.Combine(root,"linked-root-parent");
            WindowsJunction.Create(linkedParent,suspectParent);
            try { Refused(() => { _ = WindowsPrivateStorage.EnsurePrivateRootUnderOwnedParent(linkedParent); return Array.Empty<byte>(); }); }
            finally { Directory.Delete(linkedParent); }
            Console.WriteLine("PASS native private root create/reopen and unsafe ACL/parent/junction refusal");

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
