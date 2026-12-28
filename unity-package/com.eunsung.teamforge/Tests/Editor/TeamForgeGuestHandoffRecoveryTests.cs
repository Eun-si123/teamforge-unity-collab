using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeGuestHandoffRecoveryTests
    {
        private const BindingFlags StaticNonPublic = BindingFlags.Static | BindingFlags.NonPublic;
        private string _markerPath;
        private byte[] _previousMarker;

        [SetUp]
        public void SetUp()
        {
            _markerPath = Path.GetFullPath(Path.Combine("Library", "TeamForge", "verified-guest-reconnect.json"));
            _previousMarker = File.Exists(_markerPath) ? File.ReadAllBytes(_markerPath) : null;
            if (File.Exists(_markerPath))
            {
                File.Delete(_markerPath);
            }
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (File.Exists(_markerPath))
                {
                    File.Delete(_markerPath);
                }
                if (_previousMarker != null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_markerPath));
                    File.WriteAllBytes(_markerPath, _previousMarker);
                }
            }
            catch
            {
                // The test assertion is more useful than a cleanup-only failure.
            }
        }

        [Test]
        public void VerifiedReconnectMarkerRequiresExactProjectSessionBaselineAndPath()
        {
            var root = Path.GetFullPath(Directory.GetCurrentDirectory());
            var handoff = CreateHandoff(root, "session-a");
            Assert.That(
                TeamForgeJoinCode.TryParse(handoff.sessionJoinCode, out _, out var parseError),
                Is.True,
                parseError);

            TeamForgeVerifiedGuestReconnect.Store(handoff);

            Assert.That(File.Exists(_markerPath), Is.True, "Verified reconnect marker was not persisted.");
            Assert.That(TeamForgeVerifiedGuestReconnect.Matches(handoff), Is.True);

            var wrongSession = CreateHandoff(root, "session-b");
            Assert.That(TeamForgeVerifiedGuestReconnect.Matches(wrongSession), Is.False);
            Assert.That(TeamForgeVerifiedGuestReconnect.MatchesBaseline(wrongSession, out var sameSession) && !sameSession, Is.True);

            var wrongDescriptor = CreateHandoff(root, "session-a");
            wrongDescriptor.descriptorHash = new string('d', 64);
            Assert.That(TeamForgeVerifiedGuestReconnect.Matches(wrongDescriptor), Is.False);

            var wrongPath = CreateHandoff(Path.Combine(root, "different-project"), "session-a");
            Assert.That(TeamForgeVerifiedGuestReconnect.Matches(wrongPath), Is.False);
        }

        [Test]
        public void SavedReconnectScenePathUsesTheSuppliedProjectInsteadOfProcessDirectory()
        {
            var resolve = typeof(TeamForgeVerifiedGuestReconnect).GetMethod(
                "ResolveSavedReconnectScenePath",
                StaticNonPublic);
            Assert.That(resolve, Is.Not.Null);

            var projectRoot = Path.Combine(Path.GetTempPath(), "TeamForge Reconnect " + Guid.NewGuid().ToString("N"));
            var relativeScene = "Assets/Scenes/Shared Scene.unity";
            var resolved = (string)resolve.Invoke(null, new object[] { Path.Combine(projectRoot, "Assets"), relativeScene });

            Assert.That(resolved, Is.EqualTo(Path.GetFullPath(Path.Combine(projectRoot, relativeScene))));
        }

        [Test]
        public void VerifiedReconnectAllowsSavedSceneHashChangeButNormalJoinRemainsStrict()
        {
            var previous = SceneManager.GetActiveScene();
            var replacedUntitledScene = previous.IsValid() &&
                                        previous.isLoaded &&
                                        string.IsNullOrWhiteSpace(previous.path);
            if (replacedUntitledScene && previous.rootCount > 0)
            {
                Assert.Ignore(
                    "Verified reconnect Scene test will not replace an untitled Scene that contains user objects.");
            }

            var scenePath = AssetDatabase.GenerateUniqueAssetPath("Assets/TeamForgeVerifiedReconnectTest.unity");
            var temporary = EditorSceneManager.NewScene(
                NewSceneSetup.EmptyScene,
                replacedUntitledScene ? NewSceneMode.Single : NewSceneMode.Additive);
            try
            {
                Assert.That(EditorSceneManager.SaveScene(temporary, scenePath), Is.True);
                if (SceneManager.GetActiveScene().handle != temporary.handle)
                {
                    Assert.That(SceneManager.SetActiveScene(temporary), Is.True);
                }
                Assert.That(SceneManager.GetActiveScene().handle, Is.EqualTo(temporary.handle));

                var expected = new TeamForgeSceneBaseline
                {
                    scenePath = scenePath,
                    sceneGuid = AssetDatabase.AssetPathToGUID(scenePath),
                    sha256 = new string('f', 64),
                };
                Assert.That(expected.sceneGuid, Is.Not.Empty);

                var reconnectValidator = typeof(TeamForgeVerifiedGuestReconnect).GetMethod(
                    "TryValidateSavedReconnectScene",
                    StaticNonPublic);
                Assert.That(reconnectValidator, Is.Not.Null);
                var reconnectArgs = new object[] { expected, false, null };
                var reconnectAccepted = (bool)reconnectValidator.Invoke(null, reconnectArgs);
                Assert.That(reconnectAccepted, Is.True, reconnectArgs[2] as string);

                var strictAccepted = TeamForgeBaselineFingerprint.TryValidateLocalScene(
                    expected,
                    false,
                    out _,
                    out var failureCode);
                Assert.That(strictAccepted, Is.False);
                Assert.That(failureCode, Is.EqualTo("scene_baseline_mismatch"));
            }
            finally
            {
                if (replacedUntitledScene)
                {
                    if (temporary.IsValid() && temporary.isLoaded)
                    {
                        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    }
                }
                else
                {
                    if (previous.IsValid() && previous.isLoaded)
                    {
                        SceneManager.SetActiveScene(previous);
                    }
                    if (temporary.IsValid() && temporary.isLoaded)
                    {
                        EditorSceneManager.CloseScene(temporary, true);
                    }
                }
                AssetDatabase.DeleteAsset(scenePath);
            }
        }

        private static void RequireDisposableReconnectProject()
        {
            var arguments = Environment.GetCommandLineArgs();
            if (!Application.isBatchMode ||
                (Array.IndexOf(arguments, "-teamforgeCiE2E") < 0 &&
                 Array.IndexOf(arguments, "-teamforgeCiLockContentionE2E") < 0))
                Assert.Ignore("Only replace Scenes in a disposable TeamForge Editor test project.");
            if (TeamForgeConnectionService.ConnectionDesired ||
                TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("Preserve active collaboration.");
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void LoadedTargetActivationPreservesUnrelatedUnsavedScene(bool reconnect, bool dirtyInCallback)
        {
            RequireDisposableReconnectProject();
            var prefix = "Assets/__TeamForgeLoaded_" + Guid.NewGuid().ToString("N");
            var siblingPath = prefix + "_sibling.unity";
            var targetPath = prefix + "_target.unity";
            var prompts = 0;
            bool Confirm() { prompts++; return false; }
            void OnActivated(Scene previous, Scene next)
            {
                if (dirtyInCallback && next.path == targetPath) EditorSceneManager.MarkSceneDirty(next);
            }

            try
            {
                var sibling = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.That(EditorSceneManager.SaveScene(sibling, siblingPath), Is.True);
                var target = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                Assert.That(EditorSceneManager.SaveScene(target, targetPath), Is.True);
                Assert.That(SceneManager.SetActiveScene(sibling), Is.True);
                var siblingBytes = File.ReadAllBytes(siblingPath);
                var targetBytes = File.ReadAllBytes(targetPath);
                var unsaved = new GameObject("Only in dirty sibling");
                EditorSceneManager.MarkSceneDirty(sibling);
                Assert.That(unsaved.scene.handle, Is.EqualTo(sibling.handle));
                Assert.That(target.isDirty, Is.False);

                var expected = new TeamForgeSceneBaseline
                {
                    scenePath = targetPath, sceneGuid = AssetDatabase.AssetPathToGUID(targetPath),
                    sha256 = reconnect ? new string('f', 64) : TeamForgeBaselineFingerprint.HashBytes(targetBytes),
                };
                EditorSceneManager.activeSceneChangedInEditMode += OnActivated;
                string error;
                var accepted = reconnect
                    ? TeamForgeVerifiedGuestReconnect.TryPrepareSavedReconnectScene(expected, true, Confirm, out error)
                    : TeamForgeBaselineFingerprint.TryOpenExpectedScene(Confirm, () => true,
                        () => Assert.Fail("Should not reopen an already-loaded target."), out error, out _, expected);
                Assert.That(accepted, Is.EqualTo(!dirtyInCallback), error);
                Assert.That(prompts, Is.Zero);
                Assert.That(SceneManager.GetActiveScene().handle, Is.EqualTo(target.handle));
                Assert.That(SceneManager.sceneCount, Is.EqualTo(2));
                Assert.That(sibling.isLoaded && sibling.isDirty && unsaved != null, Is.True);
                Assert.That(File.ReadAllBytes(siblingPath), Is.EqualTo(siblingBytes));
                Assert.That(File.ReadAllBytes(targetPath), Is.EqualTo(targetBytes));
            }
            finally
            {
                EditorSceneManager.activeSceneChangedInEditMode -= OnActivated;
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(siblingPath);
                AssetDatabase.DeleteAsset(targetPath);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void VerifiedReconnectOnlyDiscardsTheScenesCoveredByTheSaveDecision(bool newDirtyScene) =>
            CheckScenesCoveredBySaveDecision(true, newDirtyScene);

        [TestCase(false)]
        [TestCase(true)]
        public void InitialJoinOnlyDiscardsTheScenesCoveredByTheSaveDecision(bool newDirtyScene) =>
            CheckScenesCoveredBySaveDecision(false, newDirtyScene);

        [Test]
        [Category("Trial")] public void VerifiedReconnectFindsTheSceneUnderItsNewName()
        {
            RequireDisposableReconnectProject();
            var prefix = "Assets/__TeamForgeGuestRenamed_" + Guid.NewGuid().ToString("N");
            var (path, renamed) = (prefix + ".unity", prefix + " renamed.unity");
            try
            {
                Assert.That(EditorSceneManager.SaveScene(EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single), path), Is.True);
                var expected = new TeamForgeSceneBaseline { scenePath = path, sceneGuid = AssetDatabase.AssetPathToGUID(path), sha256 = new string('f', 64) };
                Assert.That(AssetDatabase.MoveAsset(path, renamed), Is.Empty);
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.That(TeamForgeVerifiedGuestReconnect.TryPrepareSavedReconnectScene(expected, true, () => true, out var error), Is.True, error);
                Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(renamed));
                // And who joins with the code from before, while the file itself is the same.
                expected.sha256 = TeamForgeBaselineFingerprint.HashBytes(File.ReadAllBytes(TeamForgeBaselineFingerprint.ResolveProjectScenePath(renamed)));
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.That(TeamForgeBaselineFingerprint.TryValidateLocalScene(expected, true, out error), Is.True, error);
                Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(renamed));
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(renamed);
                Assert.That(TeamForgeVerifiedGuestReconnect.TryPrepareSavedReconnectScene(expected, true, () => true, out error), Is.False);
                Assert.That(error, Does.Contain(prefix));
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(path);
                AssetDatabase.DeleteAsset(renamed);
            }
        }

        private static void CheckScenesCoveredBySaveDecision(bool verifiedReconnect, bool newDirtyScene)
        {
            RequireDisposableReconnectProject();
            var prefix = "Assets/__TeamForgeGuestPrompt_" + Guid.NewGuid().ToString("N");
            var path = prefix + ".unity";
            var firstPath = prefix + "_first.unity";
            var secondPath = prefix + "_second.unity";
            var opens = 0;
            void OnOpen(Scene opened, OpenSceneMode mode)
            {
                if (opened.path == path) opens++;
            }

            try
            {
                var target = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.That(EditorSceneManager.SaveScene(target, path), Is.True);
                var expected = new TeamForgeSceneBaseline
                {
                    scenePath = path,
                    sceneGuid = AssetDatabase.AssetPathToGUID(path),
                    sha256 = verifiedReconnect ? new string('f', 64) :
                        TeamForgeBaselineFingerprint.HashBytes(
                            File.ReadAllBytes(TeamForgeBaselineFingerprint.ResolveProjectScenePath(path))),
                };
                Assert.That(expected.sceneGuid, Is.Not.Empty);
                var first = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.That(EditorSceneManager.SaveScene(first, firstPath), Is.True);
                var second = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                Assert.That(EditorSceneManager.SaveScene(second, secondPath), Is.True);
                EditorSceneManager.MarkSceneDirty(first);
                Assert.That(first.isDirty, Is.True);
                Assert.That(second.isDirty, Is.False);

                var prompts = 0;
                bool ConfirmDiscard()
                {
                    prompts++;
                    if (newDirtyScene) EditorSceneManager.MarkSceneDirty(second);
                    return true; // Simulate Don't Save for the first Scene; no modal in batch mode.
                }
                EditorSceneManager.sceneOpened += OnOpen;
                bool accepted;
                string error;
                if (verifiedReconnect)
                {
                    accepted = TeamForgeVerifiedGuestReconnect.TryPrepareSavedReconnectScene(
                        expected, true, ConfirmDiscard, out error);
                }
                else
                {
                    accepted = TeamForgeBaselineFingerprint.TryOpenExpectedScene(
                        ConfirmDiscard, () => true,
                        () => EditorSceneManager.OpenScene(path, OpenSceneMode.Single), out error, out var code, expected);
                    Assert.That(code, Is.EqualTo(newDirtyScene ? "scene_open_cancelled" : string.Empty), error);
                }
                Assert.That(prompts, Is.EqualTo(1));
                Assert.That(opens, Is.EqualTo(newDirtyScene ? 0 : 1));
                Assert.That(accepted, Is.EqualTo(!newDirtyScene), error);
                if (!newDirtyScene)
                {
                    Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(path));
                    return;
                }
                Assert.That(error, Does.Contain("unsaved"));
                Assert.That(first.isLoaded && first.isDirty, Is.True);
                Assert.That(second.isLoaded && second.isDirty, Is.True);
            }
            finally
            {
                EditorSceneManager.sceneOpened -= OnOpen;
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(secondPath);
                AssetDatabase.DeleteAsset(firstPath);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void VerifiedReconnectRechecksSceneAfterOpenCallbacks(bool editOnOpen)
        {
            RequireDisposableReconnectProject();
            var prefix = "Assets/__TeamForgeGuestReopen_" + Guid.NewGuid().ToString("N");
            var path = prefix + ".unity";
            var otherPath = prefix + "_other.unity";
            var opens = 0;
            void OnOpen(Scene opened, OpenSceneMode mode)
            {
                if (opened.path != path) return;
                opens++;
                if (!editOnOpen) return;
                opened.GetRootGameObjects()[0].name = "Edited on open";
                EditorSceneManager.MarkSceneDirty(opened);
            }

            try
            {
                var target = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                new GameObject("Saved");
                Assert.That(EditorSceneManager.SaveScene(target, path), Is.True);
                var expected = new TeamForgeSceneBaseline
                {
                    scenePath = path,
                    sceneGuid = AssetDatabase.AssetPathToGUID(path),
                    sha256 = new string('f', 64), // a verified Guest can have saved newer Scene content
                };
                Assert.That(expected.sceneGuid, Is.Not.Empty);
                var other = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.That(EditorSceneManager.SaveScene(other, otherPath), Is.True);
                var validate = typeof(TeamForgeVerifiedGuestReconnect).GetMethod(
                    "TryValidateSavedReconnectScene", StaticNonPublic);
                Assert.That(validate, Is.Not.Null);
                var args = new object[] { expected, true, null };
                EditorSceneManager.sceneOpened += OnOpen;
                var accepted = (bool)validate.Invoke(null, args);
                Assert.That(opens, Is.EqualTo(1));
                var active = SceneManager.GetActiveScene();
                Assert.That(active.path, Is.EqualTo(path));
                Assert.That(active.isDirty, Is.EqualTo(editOnOpen));
                Assert.That(active.GetRootGameObjects()[0].name, Is.EqualTo(editOnOpen ? "Edited on open" : "Saved"));
                Assert.That(accepted, Is.EqualTo(!editOnOpen), args[2] as string);
                if (!editOnOpen) return;

                Assert.That(args[2] as string, Does.Contain("unsaved"));
                Assert.That(EditorSceneManager.SaveScene(active), Is.True);
                Assert.That((bool)validate.Invoke(null, args), Is.True, args[2] as string);
                Assert.That(opens, Is.EqualTo(1), "Retry after saving must not reload the active Scene.");
            }
            finally
            {
                EditorSceneManager.sceneOpened -= OnOpen;
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(otherPath);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void WindowsExecutionAliasMustResolveToExactCanonicalActivePath()
        {
#if !UNITY_EDITOR_WIN
            Assert.Ignore("ExecutionAlias is Windows-only.");
#else
            var root = Path.Combine(Path.GetTempPath(), "TeamForgeAliasIdentity-" + Guid.NewGuid().ToString("N"));
            var canonical = Path.Combine(root, "canonical");
            var other = Path.Combine(root, "other");
            var alias = Path.Combine(root, "alias");
            Directory.CreateDirectory(canonical);
            Directory.CreateDirectory(other);
            try
            {
                CreateJunction(alias, canonical);
                AssertAliasResult(alias, canonical, true);

                Directory.Delete(alias);
                CreateJunction(alias, other);
                AssertAliasResult(alias, canonical, false);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(alias)) Directory.Delete(alias);
                    if (Directory.Exists(root)) Directory.Delete(root, true);
                }
                catch
                {
                }
            }
#endif
        }

        public sealed class ConsumedHandoffParsingTests
        {
            [TestCase(9007199254740991L, true)]
            [TestCase(9007199254740992L, false)]
            public void ConsumedLauncherHandoffUsesPublishedRevisionRange(long revision, bool expected)
            {
                var handoff = CreateHandoff(Path.GetFullPath(Path.GetTempPath()), "session-a");
                handoff.baselineRevision = revision;
                var bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(handoff, false));

                var parsed = TeamForgeGuestHandoff.TryParseConsumedHandoff(bytes, out var data, out var error);
                Assert.That(parsed, Is.EqualTo(expected), error);
                if (expected)
                {
                    Assert.That(data.baselineRevision, Is.EqualTo(revision));
                    Assert.That(error, Is.Empty);
                }
                else
                {
                    Assert.That(data, Is.Null);
                    Assert.That(error, Is.EqualTo("Launcher handoff identity or timestamp is invalid."));
                }
            }
        }

        private static TeamForgeGuestHandoffData CreateHandoff(string activePath, string sessionId)
        {
            return new TeamForgeGuestHandoffData
            {
                schemaVersion = 1,
                projectUuid = "123e4567-e89b-42d3-a456-426614174000",
                baselineRevision = 7,
                manifestHash = new string('a', 64),
                descriptorHash = new string('b', 64),
                ownerKeyId = new string('c', 64),
                publisherKeyId = new string('e', 64),
                activeProjectPath = activePath,
                sessionJoinCode = CreateJoinCode(sessionId),
                createdAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
        }

        private static string CreateJoinCode(string sessionId)
        {
            var payload = new TeamForgeJoinCodePayload
            {
                format = TeamForgeJoinCode.Format,
                serverAddress = "http://127.0.0.1:5080",
                realtimePath = "ws",
                projectId = "reconnect-test",
                sessionId = sessionId,
                projectUuid = "123e4567-e89b-42d3-a456-426614174000",
                productVersion = TeamForgeProjectContract.ProductVersion,
                hostDisplayName = "Host",
                createdUtc = DateTime.UtcNow.ToString("O"),
                sceneBaseline = new TeamForgeSceneBaseline
                {
                    scenePath = "Assets/Scenes/SampleScene.unity",
                    sceneGuid = "0123456789abcdef0123456789abcdef",
                    sha256 = new string('f', 64),
                },
            };
            var bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(payload, false));
            return TeamForgeJoinCode.Prefix + Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

#if UNITY_EDITOR_WIN
        private static void CreateJunction(string alias, string target)
        {
            var info = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add("/d");
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add("mklink");
            info.ArgumentList.Add("/J");
            info.ArgumentList.Add(alias);
            info.ArgumentList.Add(target);
            using var process = Process.Start(info);
            Assert.That(process, Is.Not.Null);
            process.WaitForExit();
            var stderr = process.StandardError.ReadToEnd();
            Assert.That(process.ExitCode, Is.EqualTo(0), stderr);
        }

        private static void AssertAliasResult(string alias, string canonical, bool expected)
        {
            var method = typeof(TeamForgeGuestHandoff).GetMethod("TryValidateExecutionAlias", StaticNonPublic);
            Assert.That(method, Is.Not.Null);
            var arguments = new object[] { alias, canonical, null };
            var actual = (bool)method.Invoke(null, arguments);
            Assert.That(actual, Is.EqualTo(expected), arguments[2] as string);
        }
#endif
    }
}
