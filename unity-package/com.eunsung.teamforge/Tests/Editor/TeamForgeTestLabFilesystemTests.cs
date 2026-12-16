using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeTestLabFilesystemTests
    {
        private string _root;
        private string _source;
        private string _destination;
        private readonly List<string> _links = new List<string>();

        [SetUp]
        public void SetUp()
        {
            var temporaryRoot = Path.GetTempPath();
            if (Path.DirectorySeparatorChar != '\\')
            {
                // macOS commonly exposes its temp root through /var -> /private/var.
                // Success fixtures need a direct destination, like real callers do.
                var start = new ProcessStartInfo
                {
                    FileName = "/bin/pwd",
                    Arguments = "-P",
                    WorkingDirectory = temporaryRoot,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using (var process = Process.Start(start))
                {
                    Assert.That(process, Is.Not.Null);
                    if (!process.WaitForExit(10000))
                    {
                        process.Kill();
                        Assert.Fail("Physical temporary-directory lookup did not finish.");
                    }
                    Assert.That(process.ExitCode, Is.EqualTo(0), process.StandardError.ReadToEnd());
                    temporaryRoot = process.StandardOutput.ReadToEnd().TrimEnd('\r', '\n');
                }
            }
            _root = Path.Combine(temporaryRoot, "teamforge-lab-fs-" + Guid.NewGuid().ToString("N"));
            _source = Path.Combine(_root, "source");
            _destination = Path.Combine(_root, "labs");
            Directory.CreateDirectory(_source);
            File.WriteAllText(Path.Combine(_source, "baseline.txt"), "saved baseline");
        }

        [TearDown]
        public void TearDown()
        {
            // Remove only links created by this fixture before recursive cleanup.
            foreach (var link in _links)
            {
                Directory.Delete(link);
            }
            _links.Clear();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }

        [TestCase("Library")]
        [TestCase("Temp")]
        [TestCase("Logs")]
        [TestCase("obj")]
        public void ManagedCloneKeepsImportedSceneAndMetadataButNotGeneratedDirectories(string name)
        {
            var relative = Path.Combine("Assets", "공유 폴더", name);
            var imported = Directory.CreateDirectory(Path.Combine(_source, relative)).FullName;
            var copied = Path.Combine(_destination, relative);
            const string marker = "fileFormatVersion: 2\nguid: 9f3c2091e83c4ef1984a4d84e34ec095\nfolderAsset: yes\n";
            File.WriteAllText(imported + ".meta", marker);
            File.WriteAllText(Path.Combine(imported, "Main.unity"), "saved Scene bytes");
            File.WriteAllText(Path.Combine(imported, "Main.unity.meta"), "guid: 3afde11202d4494592d78adf2a11602d\n");
            Directory.CreateDirectory(Path.Combine(imported, "Empty"));
            File.WriteAllText(Path.Combine(imported, ".hidden.txt"), "not part of the Scene");
            foreach (var parent in new[] { "", "AssetsOther", Path.Combine("Samples", "Assets") })
            {
                var generated = Directory.CreateDirectory(Path.Combine(_source, parent, name));
                File.WriteAllText(generated.FullName + ".meta", marker);
                File.WriteAllText(Path.Combine(generated.FullName, "cache.txt"), "not part of the Scene");
            }
            foreach (var restricted in new[] { "UserSettings", ".git", ".vs", ".idea", ".hidden", "secrets", "node_modules" })
            {
                var local = Directory.CreateDirectory(Path.Combine(imported, restricted));
                File.WriteAllText(local.FullName + ".meta", marker);
                File.WriteAllText(Path.Combine(local.FullName, "local.txt"), "not part of the Scene");
            }

            TeamForgeTestLab.CopyProjectManaged(_source, _destination, (_, __) => false);

            Assert.That(File.ReadAllText(copied + ".meta"), Is.EqualTo(marker));
            foreach (var file in new[] { "Main.unity", "Main.unity.meta" })
                Assert.That(File.ReadAllBytes(Path.Combine(copied, file)), Is.EqualTo(File.ReadAllBytes(Path.Combine(imported, file))));
            Assert.That(Directory.Exists(Path.Combine(copied, "Empty")), Is.True);
            Assert.That(File.Exists(Path.Combine(copied, ".hidden.txt")), Is.False);
            Assert.That(Directory.GetFiles(_destination, "cache.txt", SearchOption.AllDirectories), Is.Empty);
            Assert.That(Directory.GetFiles(_destination, "local.txt", SearchOption.AllDirectories), Is.Empty);
            Assert.That(File.Exists(Path.Combine(copied, "UserSettings.meta")), Is.False, "No orphaned folder marker.");
        }

        private const string ImportedFolderMeta =
            "fileFormatVersion: 2\nguid: 9f3c2091e83c4ef1984a4d84e34ec095\nfolderAsset: yes\n";

        [TestCase("canonical", true)]
        [TestCase("bom-crlf", true)]
        [TestCase("legacy", true)]
        [TestCase("blank-bom-tail", true)]
        [TestCase("non-js-space-tail", false)]
        [TestCase("not-a-folder", false)]
        [TestCase("zero-guid", false)]
        [TestCase("duplicate", false)]
        [TestCase("invalid-utf8", false)]
        [TestCase("too-large", false)]
        public void ManagedCloneRecognizesBoundedUnityFolderMetadata(string layout, bool expected)
        {
            var relative = Path.Combine("Assets", "Library");
            var folder = Directory.CreateDirectory(Path.Combine(_source, relative)).FullName;
            var meta = folder + ".meta";
            File.WriteAllText(Path.Combine(folder, "Shared.unity"), "sample scene");
            switch (layout)
            {
                case "canonical":
                    File.WriteAllText(meta, ImportedFolderMeta + "DefaultImporter:\n  externalObjects: {}\n");
                    break;
                case "bom-crlf":
                    File.WriteAllText(meta, ImportedFolderMeta.Replace("\n", "\r\n"), new System.Text.UTF8Encoding(true));
                    break;
                case "legacy":
                    File.WriteAllText(meta, ImportedFolderMeta +
                        "timeCreated: 1548964851\nlicenseType: Pro\nDefaultImporter:\n  userData: \n");
                    break;
                case "blank-bom-tail":
                    File.WriteAllText(meta, ImportedFolderMeta + "\n\ufeff\n");
                    break;
                case "non-js-space-tail":
                    File.WriteAllText(meta, ImportedFolderMeta + "\n\u0085\n");
                    break;
                case "not-a-folder":
                    File.WriteAllText(meta, ImportedFolderMeta.Replace("folderAsset: yes\n", "PrefabImporter:\n"));
                    break;
                case "zero-guid":
                    File.WriteAllText(meta, ImportedFolderMeta.Replace("9f3c2091e83c4ef1984a4d84e34ec095", new string('0', 32)));
                    break;
                case "duplicate":
                    File.WriteAllText(meta, ImportedFolderMeta + "DefaultImporter:\nfolderAsset: no\n");
                    break;
                case "invalid-utf8":
                    File.WriteAllBytes(meta, System.Text.Encoding.UTF8.GetBytes(ImportedFolderMeta +
                        "DefaultImporter:\n  userData: ").Concat(new byte[] { 0xff, 0xfe }).ToArray());
                    break;
                default:
                    File.WriteAllText(meta, ImportedFolderMeta + "DefaultImporter:\n  " + new string('x', 64 * 1024));
                    break;
            }

            TeamForgeTestLab.CopyProjectManaged(_source, _destination, (_, __) => false);

            var copied = Path.Combine(_destination, relative);
            Assert.That(File.Exists(Path.Combine(copied, "Shared.unity")), Is.EqualTo(expected));
            Assert.That(File.Exists(copied + ".meta"), Is.EqualTo(expected));
        }

        [Test]
        public void ManagedCloneRequiresEachAmbiguousAssetFolderToHaveItsOwnValidFileMarker()
        {
            var imported = Directory.CreateDirectory(Path.Combine(_source, "Assets", "Library")).FullName;
            File.WriteAllText(imported + ".meta", ImportedFolderMeta);
            foreach (var name in new[] { "Library", "Temp", "Logs", "obj" })
                Directory.CreateDirectory(Path.Combine(imported, name));
            File.WriteAllText(Path.Combine(imported, "Temp.meta"), "");
            Directory.CreateDirectory(Path.Combine(imported, "Logs.meta"));
            File.WriteAllText(Path.Combine(imported, "obj.meta"), ImportedFolderMeta);

            TeamForgeTestLab.CopyProjectManaged(_source, _destination, (_, __) => false);

            var copied = Path.Combine(_destination, "Assets", "Library");
            foreach (var name in new[] { "Library", "Temp", "Logs" })
                Assert.That(Directory.Exists(Path.Combine(copied, name)), Is.False, name);
            Assert.That(Directory.Exists(Path.Combine(copied, "obj")), Is.True);
            Assert.That(File.Exists(Path.Combine(copied, "Temp.meta")), Is.False);
        }

        [Test]
        public void ManagedCloneDoesNotFollowMarkedDirectoryLinksOrLeaveTheirFolderMetadata()
        {
            var assets = Directory.CreateDirectory(Path.Combine(_source, "Assets")).FullName;
            var linked = Path.Combine(assets, "Library");
            var settings = Directory.CreateDirectory(Path.Combine(_source, "UserSettings")).FullName;
            File.WriteAllText(Path.Combine(settings, "local.txt"), "local settings");
            CreateDirectoryLink(linked, settings);
            File.WriteAllText(linked + ".meta", ImportedFolderMeta);

            TeamForgeTestLab.CopyProjectManaged(_source, _destination, (_, __) => false);

            var copied = Path.Combine(_destination, "Assets", "Library");
            Assert.That(Directory.Exists(copied), Is.False);
            Assert.That(File.Exists(copied + ".meta"), Is.False);
        }

        [Test]
        public void CancellingManagedCloneCopyStopsBeforeTheNextFileAndKeepsPartialData()
        {
            File.WriteAllText(Path.Combine(_source, "second.txt"), "second");
            File.WriteAllText(Path.Combine(_source, "third.txt"), "third");
            var calls = 0;
            Assert.Throws<OperationCanceledException>(() =>
                TeamForgeTestLab.CopyProjectManaged(_source, _destination, (_, __) => ++calls == 2));
            Assert.That(calls, Is.EqualTo(2));
            var copied = Directory.GetFiles(_destination).Single();
            Assert.That(File.ReadAllText(copied), Is.EqualTo(File.ReadAllText(Path.Combine(_source, Path.GetFileName(copied)))));
            Assert.That(Directory.GetFiles(_source), Has.Length.EqualTo(3));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CancelOrBrokenProgressStopsTheOwnedCopyChild(bool progressFails)
        {
            var windows = Path.DirectorySeparatorChar == '\\';
            var start = new ProcessStartInfo
            {
                FileName = windows
                    ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
                    : "/bin/sleep",
                Arguments = windows ? "-NoProfile -NonInteractive -Command Start-Sleep -Seconds 30" : "30",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = _root,
            };
            using (var process = Process.Start(start))
            {
                Assert.That(process, Is.Not.Null);
                try
                {
                    var failure = new ArgumentException("progress UI failed");
                    if (progressFails)
                        Assert.That(Assert.Throws<ArgumentException>(() =>
                            TeamForgeTestLab.WaitForCloneCopy(process, () => throw failure)), Is.SameAs(failure));
                    else
                        Assert.Throws<OperationCanceledException>(() => TeamForgeTestLab.WaitForCloneCopy(process, () => true));
                    Assert.That(process.HasExited, Is.True);
                }
                finally
                {
                    if (!process.HasExited) process.Kill();
                    Assert.That(process.WaitForExit(5000), Is.True);
                }
            }
        }

        [Test]
        public void RepeatedCloneLaunchDisposesOnlyTheProcessWrapper()
        {
            for (var attempt = 0; attempt < 3; attempt += 1)
            {
                var windows = Path.DirectorySeparatorChar == '\\';
                var start = new ProcessStartInfo
                {
                    FileName = windows
                        ? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")
                        : "/bin/sleep",
                    Arguments = windows ? "-NoProfile -NonInteractive -Command Start-Sleep -Seconds 30" : "30",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = _root,
                };
                using (var wrapper = new CloneProcessWrapper { StartInfo = start })
                {
                    var started = false;
                    Process child = null;
                    try
                    {
                        Assert.That(TeamForgeTestLab.TryLaunchClone(_source, "B", string.Empty, ignoredStart =>
                        {
                            started = wrapper.Start();
                            if (!started) return null;
                            child = Process.GetProcessById(wrapper.Id);
                            // Open the observer handle before releasing the wrapper.
                            // Cleanup never searches for a replacement PID.
                            _ = child.Handle;
                            return wrapper;
                        }, out var error), Is.True, error);
                        Assert.That(wrapper.DisposeCount, Is.EqualTo(1));
                        Assert.Throws<InvalidOperationException>(() => { _ = wrapper.Id; });
                        Assert.That(child.HasExited, Is.False, "Disposing the wrapper must leave the child running.");
                    }
                    finally
                    {
                        var owned = child ?? wrapper;
                        try
                        {
                            if (started)
                            {
                                if (!owned.HasExited) owned.Kill();
                                Assert.That(owned.WaitForExit(10000), Is.True, "Fixture child did not exit.");
                            }
                        }
                        finally
                        {
                            child?.Dispose();
                        }
                    }
                }
            }
        }

        [Test]
        public void CloneLaunchReportsNullAndThrownStartFailures()
        {
            Assert.That(TeamForgeTestLab.TryLaunchClone(
                _source, "B", string.Empty, _ => null, out var missing), Is.False);
            Assert.That(missing, Is.EqualTo("Unity clone process did not start."));
            Assert.That(TeamForgeTestLab.TryLaunchClone(
                _source, "B", string.Empty,
                _ => throw new InvalidOperationException("synthetic start failure"), out var failed), Is.False);
            Assert.That(failed, Does.Contain("InvalidOperationException").And.Contain("synthetic start failure"));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(3)]
        public void CloneBatchReportsProcessStartsSeparatelyFromEditorLoading(int successfulStarts)
        {
            var projects = new[] { Path.Combine(_root, "B"), Path.Combine(_root, "C"), Path.Combine(_root, "D") };
            foreach (var project in projects) Directory.CreateDirectory(project);
            var attempted = new List<string>();
            var processes = new List<CloneProcessWrapper>();
            var result = TeamForgeTestLab.TryLaunchClones(projects, string.Empty, start =>
            {
                attempted.Add(start.EnvironmentVariables["TEAMFORGE_TESTLAB_ROLE"]);
                if (processes.Count == successfulStarts) return null;
                var wrapper = new CloneProcessWrapper();
                processes.Add(wrapper);
                return wrapper;
            }, out var diagnostic);

            Assert.That(processes.Select(item => item.DisposeCount), Is.All.EqualTo(1));
            Assert.That(projects.All(Directory.Exists), Is.True);
            if (successfulStarts == projects.Length)
            {
                Assert.That(result, Is.True);
                Assert.That(attempted, Is.EqualTo(new[] { "B", "C", "D" }));
                Assert.That(diagnostic, Is.Empty);
                return;
            }

            var roles = new[] { "B", "C", "D" };
            Assert.That(result, Is.False);
            Assert.That(attempted, Is.EqualTo(roles.Take(successfulStarts + 1)));
            Assert.That(diagnostic, Does.Contain($"Could not start Unity clone {roles[successfulStarts]}")
                .And.Contain($"{successfulStarts} of 3 clone processes started")
                .And.Contain("Editor loading is not verified")
                .And.Contain("Show Last Lab Folder"));
            Assert.That(diagnostic, Does.Not.Contain(_root));
        }

        private sealed class CloneProcessWrapper : Process
        {
            internal int DisposeCount { get; private set; }

            protected override void Dispose(bool disposing)
            {
                if (disposing) DisposeCount += 1;
                base.Dispose(disposing);
            }
        }

        [Test]
        public void AllocationKeepsExistingFixedRoleFoldersAndTheirEdits()
        {
            foreach (var role in new[] { "B", "C", "D" })
            {
                var old = Path.Combine(_destination, "TF-" + role);
                Directory.CreateDirectory(old);
                File.WriteAllText(Path.Combine(old, "edits.txt"), "keep " + role);
            }

            Assert.That(TeamForgeTestLab.TryAllocateCloneDirectories(
                _source, _destination, 3, out var paths, out var error), Is.True, error);
            Assert.That(paths.Count, Is.EqualTo(3));
            Assert.That(paths.All(Directory.Exists), Is.True);
            Assert.That(paths.All(p => Path.GetDirectoryName(p) == _destination), Is.True,
                "Clones must keep the existing directory depth for relative package paths.");
            Assert.That(paths.Select(p => Path.GetFileName(p).Substring(5)).Distinct().Count(), Is.EqualTo(1),
                "B/C/D from one invocation must share their batch identity.");
            for (var index = 0; index < paths.Count; index += 1)
            {
                var role = ((char)('B' + index)).ToString();
                Assert.That(Path.GetFileName(paths[index]), Does.StartWith("TF-" + role + "-"));
                Assert.That(File.ReadAllText(Path.Combine(_destination, "TF-" + role, "edits.txt")),
                    Is.EqualTo("keep " + role));
            }
        }

        [Test]
        public void AnotherRunKeepsPreviousCloneFilesAndAllocatesDisjointFolders()
        {
            Assert.That(TeamForgeTestLab.TryAllocateCloneDirectories(
                _source, _destination, 2, out var first, out var firstError), Is.True, firstError);
            foreach (var clone in first) File.WriteAllText(Path.Combine(clone, "work.txt"), "previous edits");

            Assert.That(TeamForgeTestLab.TryAllocateCloneDirectories(
                _source, _destination, 2, out var next, out var nextError), Is.True, nextError);
            Assert.That(next.Intersect(first), Is.Empty);
            foreach (var clone in first)
            {
                Assert.That(File.ReadAllText(Path.Combine(clone, "work.txt")), Is.EqualTo("previous edits"));
            }
            Assert.That(Directory.GetDirectories(_destination).Length, Is.EqualTo(4));
            Assert.That(File.ReadAllText(Path.Combine(_source, "baseline.txt")), Is.EqualTo("saved baseline"));
        }

        [Test]
        public void ConcurrentRunsAllocateSeparateClones()
        {
            var runs = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                if (!TeamForgeTestLab.TryAllocateCloneDirectories(
                    _source, _destination, 2, out var paths, out var error))
                {
                    throw new InvalidOperationException(error);
                }
                return paths;
            })).ToArray();
            Assert.That(Task.WaitAll(runs, TimeSpan.FromSeconds(10)), Is.True);
            var paths = runs.SelectMany(task => task.Result).ToArray();
            Assert.That(paths.Length, Is.EqualTo(8));
            Assert.That(paths.Distinct().Count(), Is.EqualTo(8));
            Assert.That(paths.All(Directory.Exists), Is.True);
        }

        [TestCase(0)]
        [TestCase(4)]
        public void InvalidCountDoesNotCreateDestination(int count)
        {
            Assert.That(TeamForgeTestLab.TryAllocateCloneDirectories(
                _source, _destination, count, out var paths, out _), Is.False);
            Assert.That(paths, Is.Empty);
            Assert.That(Directory.Exists(_destination), Is.False);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(" ")]
        [TestCase("relative-lab")]
        [TestCase("bad\0path")]
        public void InvalidDestinationDoesNotCreateFolders(string destination)
        {
            Assert.That(TeamForgeTestLab.TryAllocateCloneDirectories(
                _source, destination, 1, out var paths, out _), Is.False);
            Assert.That(paths, Is.Empty);
            Assert.That(Directory.GetFileSystemEntries(_root).Length, Is.EqualTo(1));
        }

#if UNITY_EDITOR_WIN
        [TestCase(@"C:relative-lab")]
        [TestCase(@"\root-relative-lab")]
        public void WindowsPartiallyRootedDestinationsAreRejected(string destination)
        {
            Assert.That(TeamForgeTestLab.TryAllocateCloneDirectories(
                _source, destination, 1, out var paths, out _), Is.False);
            Assert.That(paths, Is.Empty);
            Assert.That(Directory.GetFileSystemEntries(_root).Length, Is.EqualTo(1));
        }
#endif

        [Test]
        public void SourceEqualDescendantAncestorAndVolumeRootAreRejected()
        {
            foreach (var destination in new[] { _source, Path.Combine(_source, "nested"), _root, Path.GetPathRoot(_source) })
            {
                Assert.That(TeamForgeTestLab.TryAllocateCloneDirectories(
                    _source, destination, 1, out var paths, out _), Is.False, destination);
                Assert.That(paths, Is.Empty);
            }
            Assert.That(Directory.GetFileSystemEntries(_root).Length, Is.EqualTo(1));
        }

        [Test]
        public void UnavailableSourceDoesNotCreateDestination()
        {
            Assert.That(TeamForgeTestLab.TryAllocateCloneDirectories(
                Path.Combine(_root, "missing"), _destination, 1, out var paths, out _), Is.False);
            Assert.That(paths, Is.Empty);
            Assert.That(Directory.Exists(_destination), Is.False);
        }

        [Test]
        public void FileAtDestinationOrItsAncestorIsPreserved()
        {
            File.WriteAllText(_destination, "unrelated file");
            foreach (var destination in new[] { _destination, Path.Combine(_destination, "child") })
            {
                Assert.That(TeamForgeTestLab.TryAllocateCloneDirectories(
                    _source, destination, 1, out var paths, out _), Is.False);
                Assert.That(paths, Is.Empty);
                Assert.That(File.ReadAllText(_destination), Is.EqualTo("unrelated file"));
            }
        }

        [Test]
        public void RedirectedDestinationOrAncestorIsRejectedWithoutWritingToTarget()
        {
            var target = Path.Combine(_root, "linked-target");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "keep.txt"), "unrelated project");
            CreateDirectoryLink(_destination, target);

            foreach (var destination in new[] { _destination, Path.Combine(_destination, "new-lab") })
            {
                Assert.That(TeamForgeTestLab.TryAllocateCloneDirectories(
                    _source, destination, 2, out var paths, out var error), Is.False);
                Assert.That(error, Does.Contain("reparse point"));
                Assert.That(paths, Is.Empty);
                Assert.That(Directory.GetFileSystemEntries(target).Length, Is.EqualTo(1));
                Assert.That(File.ReadAllText(Path.Combine(target, "keep.txt")), Is.EqualTo("unrelated project"));
            }
        }

        [Test]
        public void SourceAliasCanCreateClonesInAnExternalDirectDestination()
        {
            var alias = Path.Combine(_root, "source-alias");
            CreateDirectoryLink(alias, _source);
            Assert.That(TeamForgeTestLab.TryAllocateCloneDirectories(
                alias, _destination, 2, out var paths, out var error), Is.True, error);
            Assert.That(paths.Count, Is.EqualTo(2));
            Assert.That(paths.All(Directory.Exists), Is.True);
        }

        [Test]
        public void CanonicalDestinationInsideAnAliasedSourceIsRejectedBeforeCreation()
        {
            var alias = Path.Combine(_root, "source-alias");
            CreateDirectoryLink(alias, _source);
            var nested = Path.Combine(_source, "labs");
            Assert.That(TeamForgeTestLab.TryAllocateCloneDirectories(
                alias, nested, 2, out var paths, out _), Is.False);
            Assert.That(paths, Is.Empty);
            Assert.That(Directory.Exists(nested), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(_source, "baseline.txt")), Is.EqualTo("saved baseline"));
        }

        private void CreateDirectoryLink(string alias, string target)
        {
            var windows = Path.DirectorySeparatorChar == '\\';
            var start = new ProcessStartInfo
            {
                FileName = windows ? "cmd.exe" : "/bin/ln",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (windows)
            {
                start.ArgumentList.Add("/d");
                start.ArgumentList.Add("/c");
                start.ArgumentList.Add("mklink");
                start.ArgumentList.Add("/J");
            }
            else
            {
                start.ArgumentList.Add("-s");
            }
            start.ArgumentList.Add(windows ? alias : target);
            start.ArgumentList.Add(windows ? target : alias);
            using (var process = Process.Start(start))
            {
                Assert.That(process, Is.Not.Null);
                if (!process.WaitForExit(10000))
                {
                    process.Kill();
                    Assert.Fail("Directory-link fixture did not finish.");
                }
                Assert.That(process.ExitCode, Is.EqualTo(0), process.StandardError.ReadToEnd());
            }
            _links.Add(alias);
        }
    }
}
