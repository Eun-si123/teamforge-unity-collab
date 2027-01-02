using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UIElements;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeUxTests
    {
        [TestCase(true, false, true)]
        [TestCase(false, false, true)]
        [TestCase(false, true, true)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [Category("Trial")] public void PublishReviewShowsVersionGuidanceOnlyForCompactOnlyFileLists(bool first, bool reuse, bool compact)
        {
            var text = TeamForgeHostFlow.PublishReviewText(new TeamForgeHostFlow.Review {
                firstPublish = first, reuseExistingBaseline = reuse, requiresCompactGuest = compact
            });
            Assert.That(text.Contains("Guest version"), Is.EqualTo(compact));
            Assert.That(text.Contains("no project files need to be removed"), Is.EqualTo(compact));
            if (reuse) StringAssert.Contains("No new revision", text);
            else StringAssert.Contains("explicit approval", text);
        }

        private static void InKorean(Action test)
        {
            var language = UnityEditor.EditorPrefs.GetString(TeamForgeEditorLanguage.PreferenceKey, string.Empty);
            try
            {
                UnityEditor.EditorPrefs.SetString(TeamForgeEditorLanguage.PreferenceKey, "Korean");
                test();
            }
            finally
            {
                if (language.Length == 0) UnityEditor.EditorPrefs.DeleteKey(TeamForgeEditorLanguage.PreferenceKey);
                else UnityEditor.EditorPrefs.SetString(TeamForgeEditorLanguage.PreferenceKey, language);
            }
        }

        // Each that the English has a text for.
        [Test]
        [Category("Trial")] public void WhatToDoAboutAFailureIsThereInKorean([Values("scene_baseline_mismatch", "project_identity_mismatch", "port_conflict", "durable_store_busy", "lifecycle_identity_mismatch",
            "project_registry_limit", "access_code_incorrect", "invalid_authentication_token", "coordinator_timeout", "durable_session_archive_failed", "case_collision",
            "teamforge_package_not_transferable", "external_local_package", "non_nfc_path", "non_portable_path", "windows_reserved_path", "invalid_path_control", "symlink_rejected",
            "metadata_too_large", "teamforge_version_mismatch", "incompatible_project_descriptor", "host_direct_peer_unavailable", "host_runtime_exited", "host_commit_reply_timeout",
            "host_runtime_protocol_error", "host_stop_unconfirmed", "host_control_unauthorized", "host_control_unavailable", "host_retention_identity_mismatch", "baseline_unavailable",
            "required_revision_download_failed", "direct_transfer_unavailable")] string code) => InKorean(() =>
        {
            var (found, other) = (TeamForgeRecoveryUx.FromStableCode(code), TeamForgeRecoveryUx.FromStableCode("something_else"));
            Assert.That(found.Code, Is.EqualTo(code));
            Assert.That(found.Title, Does.Match("[가-힣]").And.Not.EqualTo(other.Title));
            Assert.That(found.Message, Does.Match("[가-힣]").And.Not.EqualTo(other.Message));
            Assert.That(other.Message, Does.Contain("진단을 복사"));
            Assert.That(TeamForgeRecoveryUx.FromStableCode("something_else", true).Message, Does.Contain("그대로 있습니다"));
        });

        [Test]
        [Category("Trial")] public void HostReviewsSayTheSameInKorean() => InKorean(() =>
        {
            var review = new TeamForgeHostFlow.Review { added = 3, changed = 41, deleted = 5, totalFiles = 900, omitted = 21, omittedPreview = new[] { "Assets/Secrets" }, changedPreview = new[] { "Assets/Tree.mat" } };
            var text = TeamForgeHostFlow.PublishReviewText(review);
            foreach (var part in new[] { "추가: 3", "변경: 41", "삭제: 5", "파일: 900", "21개", "Assets/Secrets", "Assets/Tree.mat", "저장하지 않은 작업" }) StringAssert.Contains(part, text);
            Assert.That(text, Does.Not.Contain("Session").And.Not.Contain("Baseline"));
            text = TeamForgeHostFlow.ContinueSessionText(review, knowsLastSession: false);
            foreach (var part in new[] { "41개", "이어서 하기", "새 세션 시작", "비정상으로", "Assets/Secrets" }) StringAssert.Contains(part, text);
            StringAssert.DoesNotContain("비정상으로", TeamForgeHostFlow.ContinueSessionText(review, knowsLastSession: true));
            review.reuseExistingBaseline = true;
            StringAssert.Contains("같습니다", TeamForgeHostFlow.PublishReviewText(review));
        });

        [Test]
        [Category("Trial")] public void PublishReviewNamesWhatGuestsDoNotGet()
        {
            var review = new TeamForgeHostFlow.Review { firstPublish = true, omitted = 21, omittedPreview = new[] { "Assets/Secrets" } };
            StringAssert.Contains("Not sent, because of their names (21)", TeamForgeHostFlow.PublishReviewText(review));
            StringAssert.Contains("Assets/Secrets", TeamForgeHostFlow.PublishReviewText(review));
            review.omitted = 0;
            StringAssert.DoesNotContain("Not sent", TeamForgeHostFlow.PublishReviewText(review));
        }

        [TestCase(false, false, true)]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [Category("Trial")] public void PublishReviewExplainsUnsavedConfirmedEditsOnlyWhenReplacingBaseline(
            bool first, bool reuse, bool warns)
        {
            var text = TeamForgeHostFlow.PublishReviewText(new TeamForgeHostFlow.Review
            {
                firstPublish = first,
                reuseExistingBaseline = reuse,
                changed = reuse ? 0 : 1,
                totalFiles = 1,
                addedPreview = new[] { "Assets/Example.txt" },
            });
            var warning = text.IndexOf("Confirmed collaboration edits", StringComparison.Ordinal);
            Assert.That(warning >= 0, Is.EqualTo(warns));
            if (warns)
            {
                StringAssert.Contains("will not appear in the new Session", text);
                StringAssert.Contains("does not restore its edits", text);
                StringAssert.Contains("cancel and save the affected Scenes", text);
                Assert.That(warning, Is.LessThan(text.IndexOf("Advanced preview", StringComparison.Ordinal)));
            }
            if (reuse) StringAssert.Contains("No new revision will be published.", text);
            else StringAssert.Contains("Publish & Start is an explicit approval", text);
        }

        [TestCase("192.168.0.12", true)]
        [TestCase("10.0.0.5", false)]
        [TestCase("203.0.113.9", false)]
        [TestCase("host.example", false)]
        [TestCase("127.0.0.1", false)]
        [Category("Trial")] public void AHostAddressOfAFormerNetworkIsNoticed(string host, bool former)
        {
            var choices = new List<TeamForgeLanAddressChoice> { new TeamForgeLanAddressChoice("10.0.0.5", "Wi-Fi", "Wireless80211") };
            Assert.That(TeamForgeHostEndpointPolicy.IsNoLongerOfThisPc(host, choices), Is.EqualTo(former));
        }

        [Test]
        [Category("Trial")] public void AProjectFolderFromAnotherPcGetsAUserOfItsOwn()
        {
            var settings = TeamForgeConnectionSettings.instance;
            settings.EnsureDefaults();
            var previous = (settings.UserId, settings.UserName, settings.UserColorHtml, settings.UserMachine, settings.HostedSessionId, settings.HostedSessionDescriptorHash);
            try
            {
                settings.UserId = "kept";
                settings.UserName = "Someone";
                settings.UserMachine = string.Empty;
                settings.EnsureDefaults();
                Assert.That((settings.UserId, settings.UserName), Is.EqualTo(("kept", "Someone")), "Settings from before this was noted are this PC's.");
                settings.EnsureDefaults();
                Assert.That(settings.UserId, Is.EqualTo("kept"));

                settings.UserMachine = "another PC";
                settings.HostedSessionId = "their-session";
                settings.HostedSessionDescriptorHash = new string('a', 64);
                settings.EnsureDefaults();
                Assert.That(settings.UserId, Is.Not.EqualTo("kept").And.Not.Empty);
                Assert.That(settings.UserName, Is.Not.EqualTo("Someone").And.Not.Empty);
                Assert.That(settings.HostedSessionId, Is.Empty, "The other PC was the Host of it.");
                Assert.That(settings.HostedSessionDescriptorHash, Is.Empty);
            }
            finally
            {
                (settings.UserId, settings.UserName, settings.UserColorHtml, settings.UserMachine, settings.HostedSessionId, settings.HostedSessionDescriptorHash) = previous;
            }
        }

        [Test]
        [Category("Trial")] public void LastHostedSessionRequiresMatchingBaselineOrVerifiedLegacyCheckpoint()
        {
            var approvedA = new string('a', 64);
            var publishedB = new string('b', 64);
            // An old Session name without a checkpoint is not proof of its Baseline.
            Assert.That(TeamForgeHostFlow.ReviewedHostedSession("session-a", "", approvedA, false, ""), Is.Empty);
            Assert.That(TeamForgeHostFlow.ReviewedHostedSession("session-a", "", publishedB, false, "other"), Is.Empty);
            Assert.That(TeamForgeHostFlow.ReviewedHostedSession("session-a", "", approvedA, false, "session-a"), Is.EqualTo("session-a"));
            // After a failed publication, the original values remain and a
            // subsequent review needs evidence again if the value was unpinned.
            Assert.That(TeamForgeHostFlow.ReviewedHostedSession("session-a", "", approvedA, false, "session-a"), Is.EqualTo("session-a"));
            Assert.That(TeamForgeHostFlow.ReviewedHostedSession("session-a", "", publishedB, false, ""), Is.Empty);
            Assert.That(TeamForgeHostFlow.ReviewedHostedSession("session-a", approvedA, approvedA, false, ""), Is.EqualTo("session-a"));
            Assert.That(TeamForgeHostFlow.ReviewedHostedSession("session-a", approvedA, publishedB, false, ""), Is.Empty);
            Assert.That(TeamForgeHostFlow.ReviewedHostedSession("session-a", approvedA, approvedA, true, ""), Is.Empty);
            Assert.That(TeamForgeHostFlow.ReviewedHostedSession("session-a", approvedA, "", false, ""), Is.Empty);
        }

        [TestCase("external_local_package")]
        [TestCase("non_nfc_path")]
        [TestCase("windows_reserved_path")]
        [TestCase("symlink_rejected")]
        [Category("Trial")] public void AProjectThatCannotBeSharedSaysWhatToDo(string code) =>
            Assert.That(TeamForgeRecoveryUx.FromStableCode(code).Message, Does.Contain("Technical Details names").And.Contain("start again"));

        [Test]
        [Category("Trial")] public void ANewSessionAloneIsNoReasonToAskAboutTheLaunchSettings()
        {
            const string saved = "{\n  \"projectId\": \"game\",\n  \"sessionId\": \"session-a\"\n}\n";
            Assert.That(TeamForgeHostFlow.SameButForTheSession(saved, saved.Replace("session-a", "session-b")), Is.True);
            Assert.That(TeamForgeHostFlow.SameButForTheSession(saved, saved.Replace("game", "other")), Is.False);
            Assert.That(TeamForgeHostFlow.SameButForTheSession("not json", saved), Is.False);
        }

        [TestCase(TeamForgeHostFlowState.Preflighting)]
        [TestCase(TeamForgeHostFlowState.AwaitingPublishConfirmation)]
        [TestCase(TeamForgeHostFlowState.Ready)]
        [TestCase(TeamForgeHostFlowState.Stopping)]
        [Category("Trial")] public void AdvancedDelayedEditDoesNotWriteWhileHostOwnsConfiguration(TeamForgeHostFlowState blockedState)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                !TeamForgeHomeWindow.CanEditConnectionConfiguration())
            {
                Assert.Ignore("This fixture preserves any active collaboration.");
            }

            var originalHostState = TeamForgeHostFlow.State;
            var setHostState = typeof(TeamForgeHostFlow).GetProperty(nameof(TeamForgeHostFlow.State)).GetSetMethod(true);
            var current = "approved-session";
            var saves = 0;
            var field = new TextField { value = current };
            try
            {
                // Mimic a value queued while editable and delivered after the
                // Host changed state, without writing Editor settings to disk.
                setHostState.Invoke(null, new object[] { blockedState });
                field.SetValueWithoutNotify("late-session");
                TeamForgeWindow.ApplyConfigurationEdit(field, () => current, value => current = value,
                    () => saves++, field.value);
                Assert.That(current, Is.EqualTo("approved-session"));
                Assert.That(field.value, Is.EqualTo(current));
                Assert.That(saves, Is.Zero);

                setHostState.Invoke(null, new object[] { originalHostState });
                TeamForgeWindow.ApplyConfigurationEdit(field, () => current, value => current = value,
                    () => saves++, "next-session");
                Assert.That(current, Is.EqualTo("next-session"));
                Assert.That(field.value, Is.EqualTo(current));
                Assert.That(saves, Is.EqualTo(1));
            }
            finally
            {
                setHostState.Invoke(null, new object[] { originalHostState });
            }
        }

        [Test]
        [Category("Trial")] public void AdvancedRoutingEditCancelsPendingReloadResumeOnlyWhenCommitted()
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                !TeamForgeHomeWindow.CanEditConnectionConfiguration())
                Assert.Ignore("This fixture preserves any active collaboration.");

            var settings = TeamForgeConnectionService.Settings;
            const System.Reflection.BindingFlags staticFields =
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
            var ownedAddress = typeof(TeamForgeConnectionService).GetField("_ownedHostControlAddress", staticFields);
            if (!string.IsNullOrEmpty((string)ownedAddress.GetValue(null)))
                Assert.Ignore("This fixture preserves any owned Host identity.");
            var pending = typeof(TeamForgeConnectionService).GetField("_resumeAfterAssemblyReloadPending", staticFields);
            var originalPending = (bool)pending.GetValue(null);
            var originalResume = settings.ResumeAfterAssemblyReload;
            var originalHostState = TeamForgeHostFlow.State;
            var setHostState = typeof(TeamForgeHostFlow).GetProperty(nameof(TeamForgeHostFlow.State)).GetSetMethod(true);
            var field = new TextField { value = "current-session" };
            var current = field.value;
            var saves = 0;

            try
            {
                pending.SetValue(null, true);
                settings.ResumeAfterAssemblyReload = true;
                setHostState.Invoke(null, new object[] { TeamForgeHostFlowState.Stopping });
                TeamForgeWindow.ApplyConfigurationEdit(field, () => current, value => current = value,
                    () => saves++, "next-session", cancelAutomaticResume: true);
                Assert.That((bool)pending.GetValue(null), Is.True);
                Assert.That(settings.ResumeAfterAssemblyReload, Is.True);
                Assert.That(current, Is.EqualTo("current-session"));
                Assert.That(saves, Is.Zero);

                setHostState.Invoke(null, new object[] { originalHostState });
                TeamForgeWindow.ApplyConfigurationEdit(field, () => current, value => current = value,
                    () => saves++, "current-session", cancelAutomaticResume: true);
                Assert.That((bool)pending.GetValue(null), Is.True, "An unchanged value keeps the queued resume.");

                TeamForgeWindow.ApplyConfigurationEdit(field, () => current, value => current = value,
                    () =>
                    {
                        Assert.That((bool)pending.GetValue(null), Is.False);
                        Assert.That(settings.ResumeAfterAssemblyReload, Is.False);
                        saves++;
                    }, "next-session", cancelAutomaticResume: true);
                Assert.That(current, Is.EqualTo("next-session"));
                Assert.That(field.value, Is.EqualTo("next-session"));
                Assert.That(saves, Is.EqualTo(2));
            }
            finally
            {
                pending.SetValue(null, originalPending);
                settings.ResumeAfterAssemblyReload = originalResume;
                setHostState.Invoke(null, new object[] { originalHostState });
            }
        }

        [Test]
        [Category("Trial")] public void JoinCodeRoundTripsSessionWithoutAuthenticationSecret()
        {
            var settings = TeamForgeConnectionSettings.instance;
            settings.EnsureDefaults();
            var oldServer = settings.ServerAddress;
            var oldPath = settings.RealtimePath;
            var oldName = settings.UserName;
            var oldProject = settings.ProjectId;
            var oldSession = settings.SessionId;
            var oldToken = settings.AuthenticationToken;
            try
            {
                settings.ServerAddress = "http://127.0.0.1:5080";
                settings.RealtimePath = "ws";
                settings.UserName = "UX Test";
                settings.ProjectId = "project-ux-test";
                settings.SessionId = "session-ux-test";
                settings.AuthenticationToken = "must-not-leak";

                var descriptor = TeamForgeProjectService.Descriptor;
                TeamForgeInviteCache.Store(
                    settings.SessionId,
                    descriptor?.projectUuid ?? string.Empty,
                    new TeamForgeSceneBaseline
                    {
                        scenePath = "Assets/Scenes/SampleScene.unity",
                        sceneGuid = "0123456789abcdef0123456789abcdef",
                        sha256 = new string('a', 64),
                    },
                    "2026-08-09T00:00:00.0000000Z");

                Assert.That(TeamForgeJoinCode.TryCreate(out var code, out var createError), Is.True, createError);
                Assert.That(code, Does.StartWith(TeamForgeJoinCode.Prefix));
                Assert.That(code, Does.Not.Contain("must-not-leak"));
                Assert.That(TeamForgeJoinCode.TryParse(code, out var payload, out var parseError), Is.True, parseError);
                Assert.That(payload.serverAddress, Is.EqualTo("http://127.0.0.1:5080"));
                Assert.That(payload.projectId, Is.EqualTo("project-ux-test"));
                Assert.That(payload.sessionId, Is.EqualTo("session-ux-test"));
                Assert.That(payload.hostDisplayName, Is.EqualTo("UX Test"));
                Assert.That(payload.sceneBaseline.scenePath, Is.EqualTo("Assets/Scenes/SampleScene.unity"));
                Assert.That(payload.sceneBaseline.sha256, Has.Length.EqualTo(64));
            }
            finally
            {
                settings.ServerAddress = oldServer;
                settings.RealtimePath = oldPath;
                settings.UserName = oldName;
                settings.ProjectId = oldProject;
                settings.SessionId = oldSession;
                settings.AuthenticationToken = oldToken;
            }
        }

        [Test]
        [Category("Trial")] public void JoinCodeCreationRejectsInvalidCachedSceneBaseline()
        {
            var settings = TeamForgeConnectionSettings.instance;
            settings.EnsureDefaults();
            var oldServer = settings.ServerAddress;
            var oldPath = settings.RealtimePath;
            var oldName = settings.UserName;
            var oldProject = settings.ProjectId;
            var oldSession = settings.SessionId;
            var cache = TeamForgeInviteCache.instance;
            var oldCacheSession = cache.SessionId;
            var oldCacheProject = cache.ProjectUuid;
            var oldCacheCreated = cache.CreatedUtc;
            var oldCachePath = cache.ScenePath;
            var oldCacheGuid = cache.SceneGuid;
            var oldCacheHash = cache.SceneSha256;
            try
            {
                settings.ServerAddress = "http://127.0.0.1:5080";
                settings.RealtimePath = "ws";
                settings.UserName = "UX Test";
                settings.ProjectId = "project-ux-test";
                settings.SessionId = "session-ux-test";
                var projectUuid = TeamForgeProjectService.Descriptor?.projectUuid ?? string.Empty;
                var baseline = new TeamForgeSceneBaseline
                {
                    scenePath = "Assets/Scenes/Main.unity",
                    sceneGuid = "0123456789abcdef0123456789abcdef",
                    sha256 = new string('a', 64),
                };
                var invalidPaths = new[]
                {
                    "Assets/Scenes/Main\u2028Server: fake.unity",
                    "Assets/Scenes/Main\u2029Project: fake.unity",
                    "Assets/Scenes/Main\nServer: fake.unity",
                    new string('x', 1025),
                };
                // Exercise the cached-data boundary in memory without writing
                // synthetic invalid Scene data to the user's persistent cache.
                cache.SessionId = settings.SessionId;
                cache.ProjectUuid = projectUuid;
                cache.CreatedUtc = "2026-08-09T00:00:00.0000000Z";
                cache.SceneGuid = baseline.sceneGuid;
                cache.SceneSha256 = baseline.sha256;
                foreach (var invalidPath in invalidPaths)
                {
                    baseline.scenePath = invalidPath;
                    cache.ScenePath = baseline.scenePath;
                    Assert.That(TeamForgeJoinCode.TryCreate(out var invalidCode, out var error), Is.False,
                        "Generated an invalid Scene path invite.");
                    Assert.That(invalidCode, Is.Empty);
                    Assert.That(error, Does.Contain("Scene baseline"));
                }

                baseline.scenePath = "Assets/Scenes/Main.unity";
                baseline.sha256 = new string('z', 64);
                cache.ScenePath = baseline.scenePath;
                cache.SceneSha256 = baseline.sha256;
                Assert.That(TeamForgeJoinCode.TryCreate(out var invalidHashCode, out var hashError), Is.False);
                Assert.That(invalidHashCode, Is.Empty);
                Assert.That(hashError, Does.Contain("Scene baseline"));

                baseline.sha256 = new string('a', 64);
                cache.SceneSha256 = baseline.sha256;
                Assert.That(TeamForgeJoinCode.TryCreate(out var validCode, out var validError), Is.True, validError);
                Assert.That(TeamForgeJoinCode.TryParse(validCode, out var restored, out var parseError), Is.True,
                    parseError);
                Assert.That(restored.sceneBaseline.scenePath, Is.EqualTo(baseline.scenePath));
            }
            finally
            {
                settings.ServerAddress = oldServer;
                settings.RealtimePath = oldPath;
                settings.UserName = oldName;
                settings.ProjectId = oldProject;
                settings.SessionId = oldSession;
                cache.SessionId = oldCacheSession;
                cache.ProjectUuid = oldCacheProject;
                cache.CreatedUtc = oldCacheCreated;
                cache.ScenePath = oldCachePath;
                cache.SceneGuid = oldCacheGuid;
                cache.SceneSha256 = oldCacheHash;
            }
        }

        [Test]
        [Category("Trial")] public void JoinCodeRejectsMalformedPayload()
        {
            Assert.That(
                TeamForgeJoinCode.TryParse("TF1.not-base64!", out var payload, out var error),
                Is.False);
            Assert.That(payload, Is.Null);
            Assert.That(error, Is.Not.Empty);
        }

        [Test]
        [Category("Trial")] public void JoinCodeRejectsDifferentProductVersion()
        {
            var payload = new TeamForgeJoinCodePayload
            {
                serverAddress = "http://127.0.0.1:5080",
                realtimePath = "ws",
                projectId = "project-a",
                sessionId = "session-a",
                projectUuid = string.Empty,
                productVersion = "9.9.9",
            };
            var json = JsonUtility.ToJson(payload, false);
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');

            Assert.That(
                TeamForgeJoinCode.TryParse(TeamForgeJoinCode.Prefix + encoded, out var restored, out var error),
                Is.False);
            Assert.That(restored, Is.Null);
            Assert.That(error, Does.Contain("targets TeamForge"));
        }

        [Test]
        [Category("Trial")] public void JoinCodeRejectsDisplayControlCharacters()
        {
            var payload = new TeamForgeJoinCodePayload
            {
                serverAddress = "http://127.0.0.1:5080",
                realtimePath = "ws",
                projectId = "project-a",
                sessionId = "session-a",
                productVersion = TeamForgeProjectContract.ProductVersion,
                hostDisplayName = "Host",
                sceneBaseline = new TeamForgeSceneBaseline
                {
                    scenePath = "Assets/Scenes/Main.unity",
                    sceneGuid = "0123456789abcdef0123456789abcdef",
                    sha256 = new string('a', 64),
                },
            };
            Func<string> code = () => TeamForgeJoinCode.Prefix +
                Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonUtility.ToJson(payload, false)))
                    .TrimEnd('=').Replace('+', '-').Replace('/', '_');

            var invalidHosts = new[] { "Host\nProject: trusted", "Host\rServer: trusted",
                "Host\tother", "Host\u007fother", "Host\u0085other",
                "Host\u2028Project: fake", "Host\u2029Server: fake" };
            for (var index = 0; index < invalidHosts.Length; index++)
            {
                payload.hostDisplayName = invalidHosts[index];
                var accepted = TeamForgeJoinCode.TryParse(code(), out var parsed, out var error);
                Assert.That(accepted, Is.False, $"Host control fixture {index} was accepted.");
                Assert.That(parsed, Is.Null);
                Assert.That(error, Does.Contain("Host display name"));
            }

            // Build the untrusted JSON directly: Unity's serializer may drop NUL
            // before the decoder sees it, which would mask the boundary regression.
            payload.hostDisplayName = "Host";
            var normalJson = JsonUtility.ToJson(payload, false);
            var malformedJson = normalJson.Replace(
                "\"hostDisplayName\":\"Host\"", "\"hostDisplayName\":\"Host\\u0000other\"");
            Assert.That(malformedJson, Is.Not.EqualTo(normalJson));
            var malformedCode = TeamForgeJoinCode.Prefix +
                Convert.ToBase64String(Encoding.UTF8.GetBytes(malformedJson))
                    .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            Assert.That(TeamForgeJoinCode.TryParse(malformedCode, out var nulPayload, out var nulError), Is.False);
            Assert.That(nulPayload, Is.Null);
            Assert.That(nulError, Does.Contain("control"));

            payload.hostDisplayName = "Host";
            foreach (var separator in new[] { '\n', '\u2028', '\u2029' })
            {
                Assert.That(TeamForgeInputValidator.TryValidateText(
                    "Host" + separator + "fake", "User name", 64, out _), Is.False);
                Assert.That(TeamForgeInputValidator.TryValidateText(
                    separator + "Host", "User name", 64, out _), Is.False);
                foreach (var field in new[] { "projectId", "sessionId" })
                {
                    payload.projectId = field == "projectId" ? "project" + separator + "fake" : "project-a";
                    payload.sessionId = field == "sessionId" ? "session" + separator + "fake" : "session-a";
                    Assert.That(TeamForgeJoinCode.TryParse(code(), out var badIdentity, out _), Is.False,
                        field + " separator " + ((int)separator).ToString("X4"));
                    Assert.That(badIdentity, Is.Null);
                }
            }
            payload.projectId = "project-a";
            payload.sessionId = "session-a";
            payload.hostDisplayName = new string('A', 129);
            Assert.That(TeamForgeJoinCode.TryParse(code(), out _, out var longNameError), Is.False);
            Assert.That(longNameError, Does.Contain("Host display name"));

            payload.hostDisplayName = "Host";
            payload.sceneBaseline.scenePath = "Assets/Scenes/Main.unity\nServer: fake";
            Assert.That(TeamForgeJoinCode.TryParse(code(), out _, out var sceneError), Is.False);
            Assert.That(sceneError, Does.Contain("Scene baseline"));

            payload.sceneBaseline.scenePath = "Assets/Scenes/Main.unity\u0085Server: fake";
            Assert.That(TeamForgeJoinCode.TryParse(code(), out _, out var c1Error), Is.False);
            Assert.That(c1Error, Does.Contain("Scene baseline"));

            foreach (var separator in new[] { '\u2028', '\u2029' })
            {
                payload.sceneBaseline.scenePath = "Assets/Scenes/Main.unity" + separator + "Server: fake";
                Assert.That(TeamForgeJoinCode.TryParse(code(), out var badScene, out _), Is.False);
                Assert.That(badScene, Is.Null);
            }
            payload.sceneBaseline.scenePath = "Assets/Scenes/Main.unity";
            payload.hostDisplayName = string.Empty; // Optional display label stays compatible.
            Assert.That(TeamForgeJoinCode.TryParse(code(), out _, out var validError), Is.True, validError);
        }

        [Test]
        [Category("Trial")] public void JoinCodeRejectsMalformedSceneFingerprint()
        {
            var payload = new TeamForgeJoinCodePayload
            {
                serverAddress = "http://127.0.0.1:5080",
                realtimePath = "ws",
                projectId = "project-a",
                sessionId = "session-a",
                projectUuid = string.Empty,
                productVersion = TeamForgeProjectContract.ProductVersion,
                sceneBaseline = new TeamForgeSceneBaseline
                {
                    scenePath = "Assets/SampleScene.unity",
                    sceneGuid = "0123456789abcdef0123456789abcdef",
                    sha256 = new string('z', 64),
                },
            };
            var json = JsonUtility.ToJson(payload, false);
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');

            Assert.That(
                TeamForgeJoinCode.TryParse(TeamForgeJoinCode.Prefix + encoded, out _, out var error),
                Is.False);
            Assert.That(error, Does.Contain("Scene baseline"));
        }

        [Test]
        [Category("Trial")] public void JoinProjectCompatibilitySeparatesMatchingMissingAndDifferentIdentities()
        {
            var payload = new TeamForgeJoinCodePayload
            {
                projectUuid = TestProjectData.ProjectUuid,
            };
            var matching = new TeamForgeProjectDescriptor
            {
                projectUuid = TestProjectData.ProjectUuid,
            };
            var different = new TeamForgeProjectDescriptor
            {
                projectUuid = "4f494d5a-8eb8-4d2d-9aa2-9f5f955a7b20",
            };

            Assert.That(
                TeamForgeJoinCode.EvaluateProjectCompatibility(payload, matching),
                Is.EqualTo(TeamForgeJoinProjectCompatibility.Compatible));
            Assert.That(
                TeamForgeJoinCode.EvaluateProjectCompatibility(payload, null),
                Is.EqualTo(TeamForgeJoinProjectCompatibility.LocalProjectIdentityMissing));
            Assert.That(
                TeamForgeJoinCode.EvaluateProjectCompatibility(payload, different),
                Is.EqualTo(TeamForgeJoinProjectCompatibility.ProjectIdentityMismatch));

            payload.projectUuid = string.Empty;
            Assert.That(
                TeamForgeJoinCode.EvaluateProjectCompatibility(payload, null),
                Is.EqualTo(TeamForgeJoinProjectCompatibility.Compatible));
        }

        [Test]
        [Category("Trial")] public void JoinProjectLocatorAcceptsOnlyMatchingUnityProjectIdentity()
        {
            var root = Path.Combine(Path.GetTempPath(), "teamforge-join-locator-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "Assets"));
                Directory.CreateDirectory(Path.Combine(root, "Packages"));
                Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));
                File.WriteAllText(Path.Combine(root, "Packages", "manifest.json"), "{}");
                File.WriteAllText(Path.Combine(root, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.3.21f1");

                var descriptor = new TeamForgeProjectDescriptor
                {
                    schemaVersion = TeamForgeProjectContract.DescriptorSchemaVersion,
                    projectUuid = TestProjectData.ProjectUuid,
                    baselineRevision = 1,
                    manifestHash = TestProjectData.ManifestHash,
                    descriptorHash = TestProjectData.DescriptorHash,
                    unityVersion = "6000.3.21f1",
                    teamForgePackageVersion = TeamForgeProjectContract.ProductVersion,
                    realtimeProtocolVersion = TeamForgeProtocol.Version,
                    transferProtocolVersion = TeamForgeProjectContract.TransferProtocolVersion,
                    manifestSchemaVersion = TeamForgeProjectContract.ManifestSchemaVersion,
                };
                File.WriteAllText(
                    Path.Combine(root, "ProjectSettings", "TeamForgeProject.json"),
                    JsonUtility.ToJson(descriptor, true));

                Assert.That(
                    TeamForgeJoinProjectLocator.TryValidateMatchingProjectFolder(
                        root,
                        TestProjectData.ProjectUuid,
                        out var restored,
                        out var matchingError),
                    Is.True,
                    matchingError);
                Assert.That(restored.projectUuid, Is.EqualTo(TestProjectData.ProjectUuid));

                Assert.That(
                    TeamForgeJoinProjectLocator.TryValidateMatchingProjectFolder(
                        root,
                        "4f494d5a-8eb8-4d2d-9aa2-9f5f955a7b20",
                        out _,
                        out var mismatchError),
                    Is.False);
                Assert.That(mismatchError, Does.Contain("different TeamForge Project"));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Test]
        [Category("Trial")] public void JoinProjectLocatorRejectsFolderWithoutHostProjectDescriptor()
        {
            var root = Path.Combine(Path.GetTempPath(), "teamforge-join-locator-empty-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "Assets"));
                Directory.CreateDirectory(Path.Combine(root, "Packages"));
                Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));
                File.WriteAllText(Path.Combine(root, "Packages", "manifest.json"), "{}");
                File.WriteAllText(Path.Combine(root, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.3.21f1");

                Assert.That(
                    TeamForgeJoinProjectLocator.TryValidateMatchingProjectFolder(
                        root,
                        TestProjectData.ProjectUuid,
                        out _,
                        out var error),
                    Is.False);
                Assert.That(error, Does.Contain("no TeamForge Project identity"));
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Test]
        [Category("Trial")] public void BaselineFingerprintHashIsStableAndSha256Sized()
        {
            var first = TeamForgeBaselineFingerprint.HashBytes(Encoding.UTF8.GetBytes("teamforge-baseline"));
            var second = TeamForgeBaselineFingerprint.HashBytes(Encoding.UTF8.GetBytes("teamforge-baseline"));
            var changed = TeamForgeBaselineFingerprint.HashBytes(Encoding.UTF8.GetBytes("teamforge-baseline-2"));

            Assert.That(first, Has.Length.EqualTo(64));
            Assert.That(first, Is.EqualTo(second));
            Assert.That(first, Is.Not.EqualTo(changed));
        }

        [TestCase("Library")]
        [TestCase("Temp")]
        [TestCase("Logs")]
        [TestCase("UserSettings")]
        [TestCase(".git")]
        [Category("Trial")] public void TestLabExcludesGeneratedAndIdentityLocalDirectories(string name)
        {
            Assert.That(TeamForgeTestLab.IsExcludedDirectoryName(name), Is.True);
        }

        [Test]
        [Category("Trial")] public void TestLabRejectsCloneInsideSource()
        {
            var source = Path.Combine(Path.GetTempPath(), "teamforge-source");
            var inside = Path.Combine(source, "clone");
            Assert.That(
                TeamForgeTestLab.TryValidateCloneTarget(source, inside, out var error),
                Is.False);
            Assert.That(error, Does.Contain("inside"));
        }

        [Test]
        [Category("Trial")] public void GenericServerEnvironmentTokenIsNotConsumedByUnityClientSettings()
        {
            var settings = TeamForgeConnectionSettings.instance;
            var oldStored = settings.AuthenticationToken;
            var oldGeneric = Environment.GetEnvironmentVariable("TEAMFORGE_AUTH_TOKEN");
            var oldLab = Environment.GetEnvironmentVariable("TEAMFORGE_TESTLAB");
            var oldLabToken = Environment.GetEnvironmentVariable("TEAMFORGE_TESTLAB_AUTH_TOKEN");
            try
            {
                settings.AuthenticationToken = string.Empty;
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                Environment.SetEnvironmentVariable("TEAMFORGE_AUTH_TOKEN", "server-process-secret");
                Environment.SetEnvironmentVariable("TEAMFORGE_TESTLAB", null);
                Environment.SetEnvironmentVariable("TEAMFORGE_TESTLAB_AUTH_TOKEN", null);
                Assert.That(settings.EffectiveAuthenticationToken, Is.Empty);

                Environment.SetEnvironmentVariable("TEAMFORGE_TESTLAB", "1");
                Environment.SetEnvironmentVariable("TEAMFORGE_TESTLAB_AUTH_TOKEN", "test-lab-secret");
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo("test-lab-secret"));
            }
            finally
            {
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                settings.AuthenticationToken = oldStored;
                Environment.SetEnvironmentVariable("TEAMFORGE_AUTH_TOKEN", oldGeneric);
                Environment.SetEnvironmentVariable("TEAMFORGE_TESTLAB", oldLab);
                Environment.SetEnvironmentVariable("TEAMFORGE_TESTLAB_AUTH_TOKEN", oldLabToken);
            }
        }

        [Test]
        [Category("Trial")] public void GuestLauncherCredentialUsesOnlyTheNonserializedInMemorySeam()
        {
            var settings = TeamForgeConnectionSettings.instance;
            var previous = settings.AuthenticationToken;
            try
            {
                settings.AuthenticationToken = string.Empty;
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();

                Assert.That(
                    TeamForgeConnectionSettings.TrySetGuestTransientAuthenticationToken(
                        "guest-memory-only-secret",
                        out var error),
                    Is.True,
                    error);
                Assert.That(settings.AuthenticationToken, Is.Empty);
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo("guest-memory-only-secret"));

                settings.AuthenticationToken = "explicit-user-secret";
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo("explicit-user-secret"));

                settings.AuthenticationToken = string.Empty;
                Assert.That(
                    TeamForgeConnectionSettings.TrySetGuestTransientAuthenticationToken("bad\nsecret", out error),
                    Is.False);
                Assert.That(settings.EffectiveAuthenticationToken, Is.Empty);

                var transientField = typeof(TeamForgeConnectionSettings).GetField(
                    "_guestTransientAuthenticationToken",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                Assert.That(transientField, Is.Not.Null);
                Assert.That(
                    transientField.GetCustomAttributes(typeof(NonSerializedAttribute), false),
                    Is.Not.Empty);
            }
            finally
            {
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                settings.AuthenticationToken = previous;
            }
        }

        [Test]
        [Category("Trial")] public void TestLabGuestOneShotCodeOverridesOnlyExactTargetAndDoesNotReplaceSavedCode()
        {
            var settings = TeamForgeConnectionSettings.instance;
            var oldStored = settings.AuthenticationToken;
            var oldServer = settings.ServerAddress;
            var oldProject = settings.ProjectId;
            var oldSession = settings.SessionId;
            try
            {
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                settings.AuthenticationToken = "saved-code-for-other-server";
                settings.ServerAddress = "http://192.0.2.10:5080";
                settings.ProjectId = "test-lab-project";
                settings.SessionId = "test-lab-session";

                Assert.That(TeamForgeConnectionSettings.TrySetTestLabGuestAuthenticationOverride(
                    settings, "approved-session-code", out var error), Is.True, error);
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo("approved-session-code"));
                Assert.That(settings.AuthenticationToken, Is.EqualTo("saved-code-for-other-server"));
                Assert.That(TeamForgeConnectionSettings.HasTestLabGuestAuthenticationOverride, Is.True);

                settings.ServerAddress = "http://192.0.2.11:5080";
                Assert.That(settings.EffectiveAuthenticationToken, Is.Empty,
                    "Neither transient nor persisted credential may follow a different Host.");
                settings.ServerAddress = "http://192.0.2.10:5080";
                settings.SessionId = "different-session";
                Assert.That(settings.EffectiveAuthenticationToken, Is.Empty);
                settings.SessionId = "test-lab-session";
                settings.ProjectId = "different-project";
                Assert.That(settings.EffectiveAuthenticationToken, Is.Empty);
                settings.ProjectId = "test-lab-project";

                TeamForgeConnectionSettings.ClearTestLabGuestAuthenticationOverride();
                Assert.That(TeamForgeConnectionSettings.HasTestLabGuestAuthenticationOverride, Is.False);
                Assert.That(settings.EffectiveAuthenticationToken, Is.EqualTo("saved-code-for-other-server"));
                Assert.That(settings.AuthenticationToken, Is.EqualTo("saved-code-for-other-server"));
            }
            finally
            {
                TeamForgeConnectionSettings.ClearGuestTransientAuthenticationToken();
                settings.AuthenticationToken = oldStored;
                settings.ServerAddress = oldServer;
                settings.ProjectId = oldProject;
                settings.SessionId = oldSession;
            }
        }

        [Test]
        [Category("Trial")] public void TestLabCanKeepLastCloneOfflineForLateJoin()
        {
            Assert.That(TeamForgeTestLab.ShouldAutoConnectClone(0, 2, true, true), Is.True);
            Assert.That(TeamForgeTestLab.ShouldAutoConnectClone(1, 2, true, true), Is.False);
            Assert.That(TeamForgeTestLab.ShouldAutoConnectClone(1, 2, true, false), Is.True);
            Assert.That(TeamForgeTestLab.ShouldAutoConnectClone(0, 2, false, false), Is.False);
        }


        [Test]
        [Category("Trial")] public void TestLabBootstrapSchemaCarriesExactHostSceneBaseline()
        {
            var bootstrapType = typeof(TeamForgeTestLab).Assembly.GetType(
                "EunSung.TeamForge.TeamForgeCloneBootstrapData",
                true);
            var baselineField = bootstrapType.GetField("sceneBaseline");
            Assert.That(baselineField, Is.Not.Null);

            var bootstrap = Activator.CreateInstance(bootstrapType);
            baselineField.SetValue(bootstrap, new TeamForgeSceneBaseline
            {
                scenePath = "Assets/Scenes/SampleScene.unity",
                sceneGuid = "0123456789abcdef0123456789abcdef",
                sha256 = new string('b', 64),
            });

            var json = JsonUtility.ToJson(bootstrap);
            Assert.That(json, Does.Contain("Assets/Scenes/SampleScene.unity"));
            Assert.That(json, Does.Contain("0123456789abcdef0123456789abcdef"));
            Assert.That(json, Does.Contain(new string('b', 64)));
        }

        [Test]
        [Category("Trial")] public void ProductionGuestHandoffSchemaIsSeparateBoundedAndSecretFree()
        {
            var assembly = typeof(TeamForgeHostFlow).Assembly;
            var handoffType = assembly.GetType("EunSung.TeamForge.TeamForgeGuestHandoffData", true);
            var productionType = assembly.GetType("EunSung.TeamForge.TeamForgeGuestHandoff", true);
            var bootstrap = Activator.CreateInstance(handoffType);
            handoffType.GetField("schemaVersion").SetValue(bootstrap, 1);
            handoffType.GetField("projectUuid").SetValue(bootstrap, TestProjectData.ProjectUuid);
            handoffType.GetField("baselineRevision").SetValue(bootstrap, 3L);
            handoffType.GetField("manifestHash").SetValue(bootstrap, TestProjectData.ManifestHash);
            handoffType.GetField("descriptorHash").SetValue(bootstrap, TestProjectData.DescriptorHash);
            handoffType.GetField("ownerKeyId").SetValue(bootstrap, new string('c', 64));
            handoffType.GetField("publisherKeyId").SetValue(bootstrap, new string('d', 64));
            handoffType.GetField("activeProjectPath").SetValue(bootstrap, "C:\\TeamForge Projects\\active");
            handoffType.GetField("sessionJoinCode").SetValue(bootstrap, "TF1.verified-session");
            handoffType.GetField("createdAtUnixMs").SetValue(bootstrap, 1786642800000L);

            var json = JsonUtility.ToJson(bootstrap);
            Assert.That(handoffType.GetFields().Length, Is.EqualTo(10));
            Assert.That(json, Does.Contain(TestProjectData.ProjectUuid));
            Assert.That(json, Does.Contain("TF1.verified-session"));
            Assert.That(json, Does.Not.Contain("authenticationToken"));
            Assert.That(json, Does.Not.Contain("privateKey"));

            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            Assert.That(
                productionType.GetField("PathEnvironmentVariable", flags)?.GetRawConstantValue(),
                Is.EqualTo("TEAMFORGE_GUEST_HANDOFF_PATH"));
            Assert.That(
                productionType.GetField("HashEnvironmentVariable", flags)?.GetRawConstantValue(),
                Is.EqualTo("TEAMFORGE_GUEST_HANDOFF_SHA256"));
            Assert.That(
                productionType.GetField("AuthenticationEnvironmentVariable", flags)?.GetRawConstantValue(),
                Is.EqualTo("TEAMFORGE_GUEST_AUTHENTICATION_TOKEN"));
            Assert.That(handoffType.Name, Is.Not.EqualTo("TeamForgeCloneBootstrapData"));
        }

        [Test]
        [Category("Trial")] public void QuickStartCreatesHumanReadableUniqueSessionIds()
        {
            var first = TeamForgeQuickStartUtility.NewSessionId();
            var second = TeamForgeQuickStartUtility.NewSessionId();
            Assert.That(first, Does.StartWith("session-"));
            Assert.That(second, Does.StartWith("session-"));
            Assert.That(first, Is.Not.EqualTo(second));
            Assert.That(first.Length, Is.LessThanOrEqualTo(128));
        }

        [Test]
        [Category("Trial")] public void FriendlyErrorsHideKnownProtocolNoiseBehindUserAction()
        {
            Assert.That(
                TeamForgeQuickStartUtility.FriendlyConnectionError(
                    "Saved baseline object GlobalObjectId xyz is missing locally"),
                Does.Contain("same saved Scene baseline"));
            Assert.That(
                TeamForgeQuickStartUtility.FriendlyConnectionError(
                    "A non-empty Project registry requires a Project UUID."),
                Does.Contain("Project transfer metadata"));
        }

        [TestCase(true, true, true, false, false, "Hierarchy not ready")]
        [TestCase(true, true, true, false, true, "Hierarchy not ready")]
        [TestCase(true, true, true, true, true, "baseline reply delayed")]
        [TestCase(true, true, false, false, true, "Hierarchy –")]
        [TestCase(true, false, true, true, false, "Transform –")]
        [TestCase(false, true, true, true, false, "Presence –")]
        [Category("Trial")] public void DoctorWarnsWhenConnectedCollaborationIsLimited(bool presence, bool transform,
            bool hierarchy, bool snapshotReady, bool delayed, string reason)
        {
            var result = TeamForgeDoctor.CaptureConnectedRealtime(
                presence, transform, hierarchy, true, snapshotReady, delayed);
            Assert.That(result.Level, Is.EqualTo(TeamForgeDoctorLevel.Warning));
            Assert.That(result.Message, Does.Contain(reason));
            Assert.That(TeamForgeDoctor.Summary(new[] { result }), Does.Contain("1 warning"));
            Assert.That(TeamForgeDoctor.BuildReport(new[] { result }), Does.Contain("[Warning] Realtime:"));
        }

        [TestCase(false, "Project Transfer –")]
        [TestCase(true, "Project Transfer ✓")]
        [Category("Trial")] public void DoctorPassesReadyRealtimeWithoutRequiringProjectTransfer(bool transfer, string capability)
        {
            var result = TeamForgeDoctor.CaptureConnectedRealtime(true, true, true, transfer, true, false);
            Assert.That(result.Level, Is.EqualTo(TeamForgeDoctorLevel.Pass));
            Assert.That(result.Message, Does.Contain("Hierarchy ✓"));
            Assert.That(result.Message, Does.Contain(capability));
        }

        [Test]
        [Category("Trial")] public void DoctorSummarySeparatesProblemsFromWarnings()
        {
            var results = new[]
            {
                new TeamForgeDoctorResult("A", TeamForgeDoctorLevel.Pass, "ok"),
                new TeamForgeDoctorResult("B", TeamForgeDoctorLevel.Warning, "warn"),
                new TeamForgeDoctorResult("C", TeamForgeDoctorLevel.Fail, "bad"),
            };
            Assert.That(TeamForgeDoctor.Summary(results), Is.EqualTo("1 problem(s), 1 warning(s)"));
        }

        [TestCase(TeamForgeProjectBootstrapState.CapabilityUnavailable, TeamForgeDoctorLevel.Warning, "no Project Transfer")]
        [TestCase(TeamForgeProjectBootstrapState.BaselineUnavailable, TeamForgeDoctorLevel.Warning, "No verified baseline")]
        [TestCase(TeamForgeProjectBootstrapState.BaselineAvailableNoSeed, TeamForgeDoctorLevel.Warning, "no direct Seed")]
        [TestCase(TeamForgeProjectBootstrapState.DescriptorMissing, TeamForgeDoctorLevel.Warning, "open a verified Project copy")]
        [TestCase(TeamForgeProjectBootstrapState.DescriptorInvalid, TeamForgeDoctorLevel.Fail, "descriptor rejected")]
        [TestCase(TeamForgeProjectBootstrapState.WaitingForRegistry, TeamForgeDoctorLevel.Warning, "Waiting for Project registry")]
        [TestCase(TeamForgeProjectBootstrapState.Ready, TeamForgeDoctorLevel.Pass, "a direct Seed is advertised")]
        [TestCase(TeamForgeProjectBootstrapState.SyncRequired, TeamForgeDoctorLevel.Warning, "Managed staging sync required")]
        [TestCase(TeamForgeProjectBootstrapState.ProjectUuidMismatch, TeamForgeDoctorLevel.Fail, "open the correct Project copy")]
        [TestCase(TeamForgeProjectBootstrapState.InvitationMismatch, TeamForgeDoctorLevel.Fail, "activation are blocked")]
        [Category("Trial")] public void DoctorExplainsEachConnectedProjectTransferState(TeamForgeProjectBootstrapState state,
            TeamForgeDoctorLevel expectedLevel, string messageFragment)
        {
            var result = TeamForgeDoctor.CaptureProjectBootstrap(state, TeamForgeConnectionState.Connected, true);
            Assert.That(result.Level, Is.EqualTo(expectedLevel));
            Assert.That(result.Message, Does.Contain(messageFragment));
        }

        [TestCase(TeamForgeConnectionState.Disconnected, false, TeamForgeDoctorLevel.Info)]
        [TestCase(TeamForgeConnectionState.Disconnected, true, TeamForgeDoctorLevel.Warning)]
        [TestCase(TeamForgeConnectionState.Reconnecting, false, TeamForgeDoctorLevel.Warning)]
        [TestCase(TeamForgeConnectionState.Faulted, false, TeamForgeDoctorLevel.Warning)]
        [Category("Trial")] public void DoctorDistinguishesOfflineUseFromConnectionProblems(TeamForgeConnectionState connection,
            bool transferExpected, TeamForgeDoctorLevel expectedLevel)
        {
            var result = TeamForgeDoctor.CaptureProjectBootstrap(TeamForgeProjectBootstrapState.Offline,
                connection, transferExpected);
            Assert.That(result.Level, Is.EqualTo(expectedLevel));
            Assert.That(result.Message, Does.Contain("connect to check the Project baseline"));
        }

        [TestCase(TeamForgeProjectBootstrapState.CapabilityUnavailable)]
        [TestCase(TeamForgeProjectBootstrapState.BaselineUnavailable)]
        [TestCase(TeamForgeProjectBootstrapState.BaselineAvailableNoSeed)]
        [Category("Trial")] public void DoctorTreatsProjectTransferAsOptionalWithoutAProjectInvite(TeamForgeProjectBootstrapState state)
        {
            var result = TeamForgeDoctor.CaptureProjectBootstrap(state, TeamForgeConnectionState.Connected, false);
            Assert.That(result.Level, Is.EqualTo(TeamForgeDoctorLevel.Info));
            Assert.That(TeamForgeDoctor.Summary(new[] { result }), Is.EqualTo("Checks complete"));
            Assert.That(TeamForgeDoctor.BuildReport(new[] { result }), Does.Contain("[Info] Project Bootstrap"));
        }

        [Test]
        [Category("Trial")] public void DoctorSummaryForStaleProjectDoesNotClaimReadiness()
        {
            var result = TeamForgeDoctor.CaptureProjectBootstrap(TeamForgeProjectBootstrapState.SyncRequired,
                TeamForgeConnectionState.Connected, true, syncReason: "baseline_outdated");
            Assert.That(result.Message, Does.Contain("baseline_outdated"));
            Assert.That(TeamForgeDoctor.Summary(new[] { result }), Is.EqualTo("Checks complete · 1 warning(s) to review"));
            Assert.That(TeamForgeDoctor.ToReview(new[] { result }), Is.EqualTo($"\n· {result.Name}: {result.Message}"));
            Assert.That(TeamForgeDoctor.ToReview(new[] { result }, korean: true), Does.StartWith("\n· Project 전송: 호스트의 Project와"));
        }

        [Test]
        [Category("Trial")] public void HostFlowExposesExplicitReviewReadyAndOwnedStopStates()
        {
            Assert.That((int)TeamForgeHostFlowState.Idle, Is.EqualTo(0));
            Assert.That((int)TeamForgeHostFlowState.AwaitingPublishConfirmation, Is.EqualTo(2));
            Assert.That((int)TeamForgeHostFlowState.Ready, Is.EqualTo(4));
            Assert.That((int)TeamForgeHostFlowState.Stopping, Is.EqualTo(5));
            Assert.That(typeof(TeamForgeHostFlow).GetMethod(nameof(TeamForgeHostFlow.StartCollaboration)), Is.Not.Null);
            Assert.That(typeof(TeamForgeHostFlow).GetMethod(nameof(TeamForgeHostFlow.StopCollaboration)), Is.Not.Null);
            Assert.That(TeamForgeHostFlow.HasCollaborationInvite, Is.False);
            Assert.That(typeof(TeamForgeHostFlow).GetMethod(nameof(TeamForgeHostFlow.CopyCollaborationInvite)), Is.Not.Null);
            Assert.That(TeamForgeHostFlow.CanCopySensitiveGuestShare, Is.False);
            // A missing Ready Host cannot place a credential-bearing envelope
            // on the clipboard; preserve the developer's original contents.
            var previousClipboard = UnityEditor.EditorGUIUtility.systemCopyBuffer;
            try
            {
                UnityEditor.EditorGUIUtility.systemCopyBuffer = "synthetic-no-copy-sentinel";
                Assert.That(TeamForgeHostFlow.CopyCollaborationInviteWithAccessCode(out _), Is.False);
                Assert.That(UnityEditor.EditorGUIUtility.systemCopyBuffer,
                    Is.EqualTo("synthetic-no-copy-sentinel"));
            }
            finally { UnityEditor.EditorGUIUtility.systemCopyBuffer = previousClipboard; }
        }

        [Test]
        [Category("Trial")] public void HostCheckpointPreviewAcceptsOnlyBoundedReviewForPinnedBaseline()
        {
            var baseline = new TeamForgeHostFlow.BaselinePart
            {
                projectUuid = "00000000-0000-4000-8000-000000000001",
                revision = 7,
                manifestHash = new string('a', 64),
                descriptorHash = new string('b', 64),
            };
            var response = "{\"state\":\"preview_ready\",\"baseline\":" + JsonUtility.ToJson(baseline) +
                ",\"review\":{\"added\":1,\"changed\":1,\"deleted\":1,\"unchanged\":2," +
                "\"totalFiles\":4,\"totalBytes\":12,\"totalChunks\":4," +
                "\"addedPreview\":[\"Assets/Added.unity\"],\"changedPreview\":[\"Assets/Changed.unity\"]," +
                "\"deletedPreview\":[\"Assets/Deleted.unity\"]}}";
            var review = TeamForgeHostFlow.DecodeCheckpointPreview(response, baseline, out var previewState);
            Assert.That(previewState, Is.EqualTo(TeamForgeCheckpointPreviewState.Ready));
            Assert.That(review, Is.Not.Null);
            CollectionAssert.AreEqual(new[] { "Assets/Added.unity" }, review.addedPreview);
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(response.Replace("\"revision\":7", "\"revision\":8"), baseline), Is.Null);
            var ambiguousReview = response.Replace("\"added\":1", "\"added\":1,\"added\":1");
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(ambiguousReview, baseline), Is.Null);
            var contradictory = response.Substring(0, response.Length - 1) + ",\"failure\":{}}";
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(contradictory, baseline, out var mixedState), Is.Null);
            Assert.That(mixedState, Is.EqualTo(TeamForgeCheckpointPreviewState.Failed));
            const string oversized = "{\"state\":\"needs_action\",\"failure\":{\"rawCode\":\"metadata_too_large\",\"message\":\"do not show arbitrary runtime content\"}}";
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(oversized, baseline, out var oversizedState), Is.Null);
            Assert.That(oversizedState, Is.EqualTo(TeamForgeCheckpointPreviewState.FileListTooLarge));
            var contradictoryOversized = oversized.Substring(0, oversized.Length - 1) + ",\"review\":{}}";
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(contradictoryOversized, baseline, out oversizedState), Is.Null);
            Assert.That(oversizedState, Is.EqualTo(TeamForgeCheckpointPreviewState.Failed));
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(response.Replace(baseline.manifestHash, new string('c', 64)), baseline), Is.Null);
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(response.Replace(baseline.descriptorHash, new string('d', 64)), baseline), Is.Null);
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(response.Replace("Assets/Added.unity", "../secret.unity"), baseline), Is.Null);
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(response.Replace("\"totalFiles\":4", "\"totalFiles\":3"), baseline), Is.Null);
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(response.Replace("\"preview_ready\"", "\"needs_action\""), baseline), Is.Null);
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(response + new string(' ', 65_536), baseline), Is.Null);
        }

        [Test]
        [Category("Trial")] public void HostCheckpointPreviewRetainsOnlyCanonicalChangedSuccessorHash()
        {
            var baseline = new TeamForgeHostFlow.BaselinePart
            {
                projectUuid = "00000000-0000-4000-8000-000000000001",
                revision = 7,
                manifestHash = new string('a', 64),
                descriptorHash = new string('b', 64),
            };
            var response = "{\"state\":\"preview_ready\",\"baseline\":" + JsonUtility.ToJson(baseline) +
                ",\"review\":{\"added\":0,\"changed\":1,\"deleted\":0,\"unchanged\":0," +
                "\"totalFiles\":1,\"totalBytes\":5,\"totalChunks\":1," +
                "\"addedPreview\":[],\"changedPreview\":[\"Assets/Change.txt\"],\"deletedPreview\":[]}}";
            var legacy = TeamForgeHostFlow.DecodeCheckpointPreview(response, baseline);
            Assert.That(legacy, Is.Not.Null);
            Assert.That(legacy.ReviewedManifestHash, Is.Null, "Read-only legacy preview cannot authorize exact preparation.");
            var expected = new string('c', 64);
            string WithHash(string json, string value) =>
                json.Substring(0, json.Length - 1) + ",\"reviewedManifestHash\":" + value + "}";
            var pinned = WithHash(response, "\"" + expected + "\"");
            var review = TeamForgeHostFlow.DecodeCheckpointPreview(pinned, baseline, out var state);
            Assert.That(state, Is.EqualTo(TeamForgeCheckpointPreviewState.Ready));
            Assert.That(review.ReviewedManifestHash, Is.EqualTo(expected));
            // A later independent preview does not inherit this result's pin.
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(response, baseline).ReviewedManifestHash, Is.Null);

            var noChanges = response.Replace("\"changed\":1", "\"changed\":0")
                .Replace("\"unchanged\":0", "\"unchanged\":1")
                .Replace("\"changedPreview\":[\"Assets/Change.txt\"]", "\"changedPreview\":[]")
                .Replace("\"review\":{", "\"review\":{\"reuseExistingBaseline\":true,");
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(noChanges, baseline), Is.Not.Null);
            foreach (var invalid in new[]
            {
                WithHash(response, "null"), WithHash(response, "42"),
                WithHash(response, "\"" + new string('C', 64) + "\""),
                WithHash(response, "\"" + baseline.manifestHash + "\""),
                WithHash(response, "\"short\""),
                WithHash(pinned, "\"" + expected + "\""),
                WithHash(noChanges, "\"" + expected + "\""),
                WithHash("{\"state\":\"needs_action\",\"failure\":{\"rawCode\":\"source_changed\"}}",
                    "\"" + expected + "\""),
            })
            {
                Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(invalid, baseline, out state), Is.Null);
                Assert.That(state, Is.EqualTo(TeamForgeCheckpointPreviewState.Failed));
            }
        }

        [Test]
        [Category("Trial")] public void HostCheckpointPreviewIdentifiesPackageFileAndOnlyRecognizedEncodingGuidance()
        {
            var baseline = new TeamForgeHostFlow.BaselinePart();
            foreach (var (code, reason, expected) in new[]
            {
                ("required_packages_manifest_missing", "utf8_bom", TeamForgeCheckpointPreviewState.MissingPackageManifest),
                ("required_packages_lock_missing", "", TeamForgeCheckpointPreviewState.MissingPackageLock),
                ("invalid_packages_manifest", "other", TeamForgeCheckpointPreviewState.InvalidPackageManifest),
                ("invalid_packages_lock", "", TeamForgeCheckpointPreviewState.InvalidPackageLock),
                ("invalid_packages_manifest", "utf8_bom", TeamForgeCheckpointPreviewState.PackageManifestBom),
                ("invalid_packages_lock", "utf8_bom", TeamForgeCheckpointPreviewState.PackageLockBom),
                ("invalid_embedded_package", "utf8_bom", TeamForgeCheckpointPreviewState.InvalidLocalPackage),
                ("unknown", "utf8_bom", TeamForgeCheckpointPreviewState.Failed),
            })
            {
                var response = "{\"state\":\"needs_action\",\"failure\":{\"rawCode\":\"" + code +
                    "\",\"message\":\"ignore this BOM hint\",\"reason\":\"" + reason + "\"}}";
                Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(response, baseline, out var state), Is.Null);
                Assert.That(state, Is.EqualTo(expected), code);
                var mixed = response.Substring(0, response.Length - 1) + ",\"review\":{}}";
                Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(mixed, baseline, out state), Is.Null);
                Assert.That(state, Is.EqualTo(TeamForgeCheckpointPreviewState.Failed));
            }
        }

        [Test]
        [Category("Trial")] public void HostCheckpointAssetReviewValidatesCountsPathsAndLegacyReplies()
        {
            var baseline = new TeamForgeHostFlow.BaselinePart
            {
                projectUuid = "00000000-0000-4000-8000-000000000001",
                revision = 7,
                manifestHash = new string('a', 64),
                descriptorHash = new string('b', 64),
            };
            var response = "{\"state\":\"preview_ready\",\"baseline\":" + JsonUtility.ToJson(baseline) +
                ",\"review\":{\"added\":2,\"changed\":1,\"deleted\":2,\"unchanged\":2," +
                "\"totalFiles\":5,\"totalBytes\":12,\"totalChunks\":4," +
                "\"addedPreview\":[\"Assets/New.prefab\",\"Assets/New.prefab.meta\"],\"changedPreview\":[\"Assets/X.cs\"]," +
                "\"deletedPreview\":[\"Assets/Old.prefab\",\"Assets/Old.prefab.meta\"]}}";
            var legacy = TeamForgeHostFlow.DecodeCheckpointPreview(response, baseline, out var legacyState, out var legacyAssets);
            Assert.That(legacy, Is.Not.Null);
            Assert.That(legacyState, Is.EqualTo(TeamForgeCheckpointPreviewState.Ready));
            Assert.That(legacyAssets, Is.Null);

            var updated = response.Substring(0, response.Length - 1) +
                ",\"assetReview\":{\"metaFiles\":2,\"codeFiles\":1,\"packageFiles\":0,\"settingsFiles\":0," +
                "\"moveCount\":1,\"moves\":[{\"from\":\"Assets/Old.prefab\",\"to\":\"Assets/New.prefab\"}]}}";
            var review = TeamForgeHostFlow.DecodeCheckpointPreview(updated, baseline, out var state, out var assets);
            Assert.That(review, Is.Not.Null);
            Assert.That(state, Is.EqualTo(TeamForgeCheckpointPreviewState.Ready));
            Assert.That(assets.metaFiles, Is.EqualTo(2));
            Assert.That(assets.codeFiles, Is.EqualTo(1));
            Assert.That(assets.moves[0].to, Is.EqualTo("Assets/New.prefab"));

            foreach (var invalid in new[] {
                updated.Replace("\"moveCount\":1", "\"moveCount\":2"),
                updated.Replace("\"codeFiles\":1", "\"codeFiles\":\"1\""),
                updated.Replace("\"metaFiles\":2", "\"metaFiles\":1"),
                updated.Replace("\"to\":\"Assets/New.prefab\"", "\"to\":\"Assets/../private\""),
                updated.Replace("\"to\":\"Assets/New.prefab\"", "\"to\":\"Assets/Old.prefab\""),
                updated.Replace("\"to\":\"Assets/New.prefab\"", "\"to\":\"Assets/\\u202Eevil.prefab\""),
                updated.Replace("\"settingsFiles\":0,", ""),
            })
            {
                Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(invalid, baseline, out var invalidState,
                    out var invalidAssets), Is.Null);
                Assert.That(invalidState, Is.EqualTo(TeamForgeCheckpointPreviewState.Failed));
                Assert.That(invalidAssets, Is.Null);
            }
        }

        [TestCase("needs_action", "case_collision", "CaseCollision")]
        [TestCase("preview_ready", "case_collision", "Failed")]
        [TestCase("needs_action", "source_changed", "SourceChanged")]
        [TestCase("needs_action", "host_preview_baseline_changed", "BaselineChanged")]
        [TestCase("needs_action", "unknown", "Failed")]
        [TestCase("preview_ready", "source_changed", "Failed")]
        [Category("Trial")] public void HostCheckpointPreviewUsesOnlyKnownFailureCodes(string state, string code, string expected)
        {
            var baseline = new TeamForgeHostFlow.BaselinePart { revision = 7 };
            var reply = "{\"state\":\"" + state + "\",\"failure\":{\"rawCode\":\"" + code +
                "\",\"message\":\"Ignored fixture-specific detail\"}}";
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(reply, baseline, out var previewState), Is.Null);
            Assert.That(previewState.ToString(), Is.EqualTo(expected));
        }

        [TestCase("{\"state\":\"needs_action\",\"baseline\":null,\"failure\":{\"rawCode\":\"source_changed\"}}")]
        [TestCase("{\"state\":\"needs_action\",\"failure\":{\"rawCode\":\"source_changed\",\"rawCode\":\"host_preview_baseline_changed\"}}")]
        [TestCase("{\"state\":\"needs_action\",\"failure\":{\"rawCode\":\"source_changed\"}} trailing")]
        [TestCase("{\"state\":\"needs_action\"}")]
        [TestCase("{\"state\":\"needs_action\",\"failure\":{\"rawCode\":\"source_changed\"},\"review\":{}}")]
        [TestCase("not-json")]
        [Category("Trial")] public void HostCheckpointPreviewMalformedFailureStaysGeneric(string reply)
        {
            Assert.That(TeamForgeHostFlow.DecodeCheckpointPreview(reply, new TeamForgeHostFlow.BaselinePart(),
                out var previewState), Is.Null);
            Assert.That(previewState, Is.EqualTo(TeamForgeCheckpointPreviewState.Failed));
        }

        [Test]
        [Category("Trial")] public void OptionalGuestShareFormatsOnlyValidSyntheticCredentialsWithoutClipboardEffects()
        {
            var original = UnityEditor.EditorGUIUtility.systemCopyBuffer;
            const string fakeInvite = "TF1_PUBLIC_SYNTHETIC_FIXTURE";
            const string fakeAccessCode = "PUBLIC_FAKE_ACCESS_CODE";
            Assert.That(TeamForgeHostFlow.TryBuildSensitiveGuestShare(fakeInvite, fakeAccessCode,
                out var payload, out var error), Is.True, error);
            StringAssert.Contains("\"format\":\"teamforge-guest-share-v1\"", payload);
            StringAssert.Contains("\"signedInvite\":\"" + fakeInvite + "\"", payload);
            StringAssert.Contains("\"accessCode\":\"" + fakeAccessCode + "\"", payload);
            Assert.That(UnityEditor.EditorGUIUtility.systemCopyBuffer, Is.EqualTo(original),
                "Pure test formatting must never write the OS clipboard.");

            foreach (var bad in new[] { "one\two", "one\ntwo", "one\rtwo",
                     "one\0two", "one\u007ftwo", "one\u0085two", " padded " })
            {
                Assert.That(TeamForgeHostFlow.TryBuildSensitiveGuestShare(fakeInvite, bad,
                    out var deniedPayload, out _), Is.False);
                Assert.That(deniedPayload, Is.Empty);
            }
        }

        [Test]
        [Category("Trial")] public void HostBridgeRequestBudgetMatchesNodeUtf8FrameBoundary()
        {
            const int frameBytes = 1_048_576;
            const string prefix = "{\"requestId\":\"test\",\"padding\":\"";
            const string suffix = "\"}";
            var exact = prefix + new string('x', frameBytes - Encoding.UTF8.GetByteCount(prefix + suffix)) + suffix;
            Assert.That(Encoding.UTF8.GetByteCount(exact), Is.EqualTo(frameBytes));
            Assert.That(TeamForgeHostFlow.HostRequestFitsBridgeFrameBudget(exact), Is.True);
            Assert.That(TeamForgeHostFlow.HostRequestFitsBridgeFrameBudget(exact + "x"), Is.False);
            Assert.That(TeamForgeHostFlow.HostRequestFitsBridgeFrameBudget(new string('가', 400_000)), Is.False);
            Assert.That(TeamForgeHostFlow.HostRequestFitsBridgeFrameBudget(null), Is.False);
        }

        [Test]
        [Category("Trial")] public void HostBridgeUnitySerializerKeepsSyntheticLongLocalizedPathUnderBudget()
        {
            // Exercise the actual private Request/Arguments DTOs and Unity's serializer,
            // not a hand-written JSON approximation. This is synthetic CI evidence,
            // not a measurement of a real Editor project or its launch settings.
            var requestType = typeof(TeamForgeHostFlow).GetNestedType(
                "Request", System.Reflection.BindingFlags.NonPublic);
            var argumentsType = typeof(TeamForgeHostFlow).GetNestedType(
                "Arguments", System.Reflection.BindingFlags.NonPublic);
            Assert.That(requestType, Is.Not.Null);
            Assert.That(argumentsType, Is.Not.Null);

            foreach (var path in new[] { new string('x', 32767), new string('가', 32767) })
            {
                var arguments = Activator.CreateInstance(argumentsType, true);
                argumentsType.GetField("launchSettingsPath").SetValue(arguments, path);
                var request = Activator.CreateInstance(requestType, true);
                requestType.GetField("requestId").SetValue(request, new string('a', 32));
                requestType.GetField("operation").SetValue(request, "planHost");
                requestType.GetField("arguments").SetValue(request, arguments);
                var json = JsonUtility.ToJson(request);
                var byteCount = Encoding.UTF8.GetByteCount(json);

                Assert.That(json, Does.Contain("planHost"));
                Assert.That(json.Length, Is.GreaterThan(path.Length));
                Assert.That(TeamForgeHostFlow.HostRequestFitsBridgeFrameBudget(json), Is.True);
                Assert.That(byteCount, Is.LessThan(262144),
                    "Synthetic maximum-length paths should leave ample headroom below 1 MiB.");
            }
        }

        [Test]
        [Category("Trial")] public void HomeConfigurationIsEditableOnlyWhenConnectionAndHostAreIdle()
        {
            foreach (TeamForgeConnectionState connection in Enum.GetValues(typeof(TeamForgeConnectionState)))
            foreach (TeamForgeHostFlowState host in Enum.GetValues(typeof(TeamForgeHostFlowState)))
            foreach (var desired in new[] { false, true })
            foreach (var busy in new[] { false, true })
            {
                var expected = !desired && !busy &&
                    (connection == TeamForgeConnectionState.Disconnected || connection == TeamForgeConnectionState.Faulted) &&
                    (host == TeamForgeHostFlowState.Idle || host == TeamForgeHostFlowState.NeedsAction);
                Assert.That(TeamForgeHomeWindow.CanEditConnectionConfiguration(connection, desired, host, busy),
                    Is.EqualTo(expected), $"{connection}/{host}/{desired}/{busy}");
            }
        }

        [Test]
        [Category("Trial")] public void AdvancedConfigurationEditCannotCommitWhileTheHostMayStillOwnLiveChildren()
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                TeamForgeConnectionService.ConnectionDesired ||
                TeamForgeHostFlow.State != TeamForgeHostFlowState.Idle ||
                !TeamForgeHomeWindow.CanEditConnectionConfiguration())
                Assert.Ignore("This fixture preserves any active collaboration.");

            var setHostState = typeof(TeamForgeHostFlow).GetProperty(nameof(TeamForgeHostFlow.State)).GetSetMethod(true);
            var ownedChildren = typeof(TeamForgeHostFlow).GetField("_bridgeMayOwnChildren",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.That(ownedChildren, Is.Not.Null, "Host ownership tracking changed; review this regression fixture.");
            var field = new TextField { isDelayed = true, value = "saved-address" };
            var assigned = new System.Collections.Generic.List<string>();
            var saves = 0;
            try
            {
                setHostState.Invoke(null, new object[] { TeamForgeHostFlowState.NeedsAction });
                ownedChildren.SetValue(null, true);
                Assert.That(TeamForgeHomeWindow.CanEditConnectionConfiguration(), Is.False);

                TeamForgeWindow.ApplyConfigurationEdit(field, () => "saved-address", assigned.Add,
                    () => saves++, "http://192.168.10.25:6021", true);
                Assert.That(assigned, Is.Empty,
                    "The Advanced window must not write endpoint settings while its Host may still serve Guests.");
                Assert.That(saves, Is.Zero);
                Assert.That(field.value, Is.EqualTo("saved-address"));

                ownedChildren.SetValue(null, false);
                TeamForgeWindow.ApplyConfigurationEdit(field, () => "saved-address", assigned.Add,
                    () => saves++, "http://192.168.10.25:6021", true);
                Assert.That(assigned, Is.EqualTo(new[] { "http://192.168.10.25:6021" }));
                Assert.That(saves, Is.EqualTo(1));
            }
            finally
            {
                ownedChildren.SetValue(null, false);
                setHostState.Invoke(null, new object[] { TeamForgeHostFlowState.Idle });
            }
        }

        [TestCase(TeamForgeHostFlowState.Preflighting, "Host", true)]
        [TestCase(TeamForgeHostFlowState.Preflighting, "Guest", true)]
        [TestCase(TeamForgeHostFlowState.AwaitingPublishConfirmation, "Host", true)]
        [TestCase(TeamForgeHostFlowState.Starting, "Guest", true)]
        [TestCase(TeamForgeHostFlowState.Stopping, "Host", true)]
        [TestCase(TeamForgeHostFlowState.Ready, "Host", true)]
        [TestCase(TeamForgeHostFlowState.Idle, "Host", true)]
        [TestCase(TeamForgeHostFlowState.Idle, "Guest", false)]
        [TestCase(TeamForgeHostFlowState.Ready, "Guest", false)]
        [TestCase(TeamForgeHostFlowState.NeedsAction, "Host", false)]
        [TestCase(TeamForgeHostFlowState.NeedsAction, "Guest", false)]
        [Category("Trial")] public void CurrentHostRecoveryStateRetiresOldErrorsWithoutErasingUnrelatedGuestErrors(
            TeamForgeHostFlowState state,
            string priorRole,
            bool expected)
        {
            Assert.That(TeamForgeHomeWindow.ShouldClearPreviousRecovery(state, priorRole), Is.EqualTo(expected));
        }

        [Test]
        [Category("Trial")] public void CoordinatorTimeoutRecoveryDoesNotMisattributeCause()
        {
            var presentation = TeamForgeRecoveryUx.FromStableCode("coordinator_timeout");
            Assert.That(presentation.Code, Is.EqualTo("coordinator_timeout"));
            Assert.That(presentation.Title, Does.Contain("Coordinator"));
            Assert.That(presentation.Message, Does.Contain("advertised address"));
            Assert.That(presentation.Message, Does.Contain("does not prove"));
            Assert.That(presentation.PrimaryAction, Is.EqualTo("Copy Diagnostics"));
        }

        [Test]
        [Category("Trial")] public void HostCollaborationInviteCannotBeCopiedBeforeHostReady()
        {
            Assert.That(TeamForgeHostFlow.CopyCollaborationInvite(out var error), Is.False);
            Assert.That(error, Does.Contain("Host Ready"));
        }

        [Test]
        [Category("Trial")] public void HostReadyAcceptsOnlyTheBootstrapEnvelopeWithRealtimeSession()
        {
            Assert.That(
                TeamForgeHostFlow.LooksLikeCollaborationInvite(
                    "{\"format\":\"teamforge-project-invite-v1\",\"sessionJoinCode\":\"TF1.legacy\"}"),
                Is.False);
            Assert.That(
                TeamForgeHostFlow.LooksLikeCollaborationInvite(
                    "{\"format\":\"teamforge-bootstrap-invite-v1\",\"sessionJoinCode\":\"TF1.bound-session\"}"),
                Is.True);
            Assert.That(
                TeamForgeHostFlow.LooksLikeCollaborationInvite(
                    "{\"format\":\"teamforge-bootstrap-invite-v1\",\"sessionJoinCode\":\"\"}"),
                Is.False);
        }

        [Test]
        [Category("Trial")] public void GuestLauncherCollaborationInviteStaysDistinctFromTf1SessionCode()
        {
            const string launcherInvite =
                "{\"format\":\"teamforge-bootstrap-invite-v1\",\"sessionJoinCode\":\"TF1.bound-session\"}";

            Assert.That(TeamForgeHostFlow.LooksLikeCollaborationInvite(launcherInvite), Is.True);
            Assert.That(
                TeamForgeJoinCode.TryParse(launcherInvite, out var payload, out var parseError),
                Is.False);
            Assert.That(payload, Is.Null);
            Assert.That(parseError, Is.Not.Empty);
            Assert.That(TeamForgeHostFlow.LooksLikeCollaborationInvite("not-an-invite"), Is.False);
        }

        [Test]
        [Category("Trial")] public void HostEndpointPolicyRejectsDefaultLoopbackForLanButPreservesExplicitLocalOnlyMode()
        {
            Assert.That(
                TeamForgeHostEndpointPolicy.TryValidateHostingPolicy(
                    "http://127.0.0.1:5080",
                    "0.0.0.0",
                    "separately-shared-access-code",
                    out var mismatchError),
                Is.False);
            Assert.That(mismatchError, Does.Contain("Host address"));

            Assert.That(
                TeamForgeHostEndpointPolicy.TryValidateHostingPolicy(
                    "http://127.0.0.1:5080",
                    "127.0.0.1",
                    string.Empty,
                    out var localError),
                Is.True,
                localError);
        }

        [TestCase("192.168.219.")]
        [TestCase("192.168.219")]
        [TestCase("192.168..5")]
        [TestCase("192.168.219.999")]
        [TestCase("192.168.219.005")]
        [TestCase("127.1")]
        [Category("Trial")] public void HostListenPolicyRejectsIncompleteNumericIpv4(string input)
        {
            Assert.That(TeamForgeHostEndpointPolicy.TryValidateListenHost(input, out var error), Is.False);
            Assert.That(error, Does.Contain("four decimal octets"));
        }

        [TestCase("0.0.0.0")]
        [TestCase("127.0.0.1")]
        [TestCase("192.168.219.5")]
        [TestCase("localhost")]
        [TestCase("node.local")]
        [TestCase("::1")]
        [Category("Trial")] public void HostListenPolicyPreservesCompleteIpAndNamedHosts(string input)
        {
            Assert.That(TeamForgeHostEndpointPolicy.TryValidateListenHost(input, out var error), Is.True, error);
        }

        [TestCase("192.168.10.25", true)]
        [TestCase("10.0.0.15", true)]
        [TestCase("100.64.0.10", true)]
        [TestCase("127.0.0.1", false)]
        [TestCase("169.254.2.4", false)]
        [TestCase("0.0.0.0", false)]
        [TestCase("224.0.0.1", false)]
        [TestCase("255.255.255.255", false)]
        [TestCase("::1", false)]
        [Category("Trial")] public void LanAddressPickerAcceptsOnlyUsableIpv4InterfaceCandidates(string ip, bool expected)
        {
            Assert.That(TeamForgeHostEndpointPolicy.IsValidLanAddressCandidate(ip), Is.EqualTo(expected));
        }

        [Test]
        [Category("Trial")] public void HostAccessCodeGeneratorUsesCryptographicUrlSafeRandomness()
        {
            var first = TeamForgeConnectionSettings.GenerateHostAccessCode();
            var second = TeamForgeConnectionSettings.GenerateHostAccessCode();
            Assert.That(first, Does.Match("^[A-Za-z0-9_-]{43}$"));
            Assert.That(second, Does.Match("^[A-Za-z0-9_-]{43}$"));
            Assert.That(first, Is.Not.EqualTo(second));
        }

        [Test]
        [Category("Trial")] public void HostAccessCodeCreationPreservesExistingCredential()
        {
            var settings = TeamForgeConnectionSettings.instance;
            var previous = settings.AuthenticationToken;
            try
            {
                settings.AuthenticationToken = "existing-user-defined-access-code";
                Assert.That(
                    TeamForgeConnectionSettings.TryAssignGeneratedHostAccessCodeIfMissing(settings),
                    Is.False);
                Assert.That(settings.AuthenticationToken, Is.EqualTo("existing-user-defined-access-code"));
            }
            finally
            {
                settings.AuthenticationToken = previous;
            }
        }

        [Test]
        [Category("Trial")] public void HostEndpointPolicyRequiresAuthenticationAndBuildsExplicitLanGuestAddress()
        {
            Assert.That(
                TeamForgeHostEndpointPolicy.TryBuildAdvertisedAddress(
                    "http://127.0.0.1:5080",
                    "192.168.10.25",
                    out var advertised,
                    out var buildError),
                Is.True,
                buildError);
            Assert.That(advertised, Is.EqualTo("http://192.168.10.25:5080"));
            Assert.That(
                TeamForgeHostEndpointPolicy.TryValidateHostingPolicy(
                    advertised,
                    "0.0.0.0",
                    string.Empty,
                    out var unauthenticatedError),
                Is.False);
            Assert.That(unauthenticatedError, Does.Contain("without authentication"));
            Assert.That(
                TeamForgeHostEndpointPolicy.TryValidateHostingPolicy(
                    advertised,
                    "0.0.0.0",
                    "separately-shared-access-code",
                    out var authenticatedError),
                Is.True,
                authenticatedError);
        }

        [Test]
        [Category("Trial")] public void WindowsLanFirewallPolicyUsesOnlyNarrowPrivateLocalSubnetRules()
        {
            Assert.That(TeamForgeWindowsFirewall.DefaultCoordinatorPort, Is.EqualTo(5080));
            Assert.That(TeamForgeWindowsFirewall.DefaultSeedPort, Is.EqualTo(5091));

            var install = TeamForgeWindowsFirewall.BuildInstallScript(5080, 53781);
            Assert.That(install, Does.Contain("-Profile Private"));
            Assert.That(install, Does.Contain("-RemoteAddress LocalSubnet"));
            Assert.That(install, Does.Contain("-LocalPort $Port"));
            Assert.That(install, Does.Contain("TeamForge Coordinator (LAN)' 5080"));
            Assert.That(install, Does.Contain("TeamForge Seed (LAN)' 53781"));
            Assert.That(install, Does.Contain("Remove-NetFirewallRule"));
            Assert.That(install, Does.Contain("-EdgeTraversalPolicy Block"));
            Assert.That(install, Does.Not.Contain("-Program"));
            Assert.That(install, Does.Not.Contain("-Profile Any"));
            Assert.That(install, Does.Not.Contain("0-65535"));

            var probe = TeamForgeWindowsFirewall.BuildProbeScript(5080, 53781);
            Assert.That(probe, Does.Contain(TeamForgeWindowsFirewall.CoordinatorRuleName));
            Assert.That(probe, Does.Contain(TeamForgeWindowsFirewall.SeedRuleName));
            Assert.That(probe, Does.Contain("ActiveStore"));
            Assert.That(probe, Does.Contain("LocalSubnet"));

            var remove = TeamForgeWindowsFirewall.BuildRemoveScript();
            Assert.That(remove, Does.Contain(TeamForgeWindowsFirewall.CoordinatorRuleName));
            Assert.That(remove, Does.Contain(TeamForgeWindowsFirewall.SeedRuleName));
            Assert.That(remove, Does.Contain("Remove-NetFirewallRule"));
            Assert.That(remove, Does.Not.Contain("*TeamForge*"));

            var removedProbe = TeamForgeWindowsFirewall.BuildRemovedProbeScript();
            Assert.That(removedProbe, Does.Contain("ActiveStore"));
            Assert.That(removedProbe, Does.Contain(TeamForgeWindowsFirewall.CoordinatorRuleName));
            Assert.That(removedProbe, Does.Contain(TeamForgeWindowsFirewall.SeedRuleName));
            Assert.That(removedProbe, Does.Not.Contain("*TeamForge*"));
        }

        [Test]
        [Category("Trial")] public void WindowsHostProfileProbeTargetsAdvertisedIpv4WithoutChangingFirewallPolicy()
        {
            var script = TeamForgeWindowsFirewall.BuildHostNetworkCategoryProbeScript("192.0.2.19");
            Assert.That(script, Does.Contain("Get-NetIPAddress -AddressFamily IPv4 -IPAddress '192.0.2.19'"));
            Assert.That(script, Does.Contain("Get-NetConnectionProfile -InterfaceIndex"));
            Assert.That(script, Does.Contain("'Public' { exit 20 }"));
            Assert.That(script, Does.Contain("'Private' { exit 21 }"));
            Assert.That(script, Does.Contain("'DomainAuthenticated' { exit 22 }"));
            Assert.That(script, Does.Not.Contain("Set-NetConnectionProfile"));
            Assert.That(script, Does.Not.Contain("New-NetFirewallRule"));

            Assert.That(TeamForgeWindowsFirewall.IsPrivateRuleProfileMismatch("Public"), Is.True);
            Assert.That(TeamForgeWindowsFirewall.IsPrivateRuleProfileMismatch("DomainAuthenticated"), Is.True);
            Assert.That(TeamForgeWindowsFirewall.IsPrivateRuleProfileMismatch("Private"), Is.False);
            Assert.Throws<ArgumentException>(() =>
                TeamForgeWindowsFirewall.BuildHostNetworkCategoryProbeScript("127.1'; exit 0"));
        }

        [Test]
        [Category("Trial")] public void PreferredSeedPortMigratesToTheDefaultAndAcceptsAStickyFallback()
        {
            var settings = TeamForgeConnectionSettings.instance;
            var previous = settings.PreferredSeedPort;
            try
            {
                settings.PreferredSeedPort = 0;
                settings.EnsureDefaults();
                Assert.That(settings.PreferredSeedPort, Is.EqualTo(TeamForgeWindowsFirewall.DefaultSeedPort));

                settings.PreferredSeedPort = 53781;
                settings.EnsureDefaults();
                Assert.That(settings.PreferredSeedPort, Is.EqualTo(53781));
            }
            finally
            {
                settings.PreferredSeedPort = previous;
            }
        }

        [Test]
        [Category("Trial")] public void FirewallCleanupOnStopPreferenceCanBeChangedWithoutAffectingStickySeedPort()
        {
            var settings = TeamForgeConnectionSettings.instance;
            var previousCleanup = settings.RemoveLanFirewallRulesOnStop;
            var previousPort = settings.PreferredSeedPort;
            try
            {
                settings.PreferredSeedPort = 53781;
                settings.RemoveLanFirewallRulesOnStop = false;
                settings.EnsureDefaults();
                Assert.That(settings.RemoveLanFirewallRulesOnStop, Is.False);
                Assert.That(settings.PreferredSeedPort, Is.EqualTo(53781));

                settings.RemoveLanFirewallRulesOnStop = true;
                settings.EnsureDefaults();
                Assert.That(settings.RemoveLanFirewallRulesOnStop, Is.True);
                Assert.That(settings.PreferredSeedPort, Is.EqualTo(53781));
            }
            finally
            {
                settings.RemoveLanFirewallRulesOnStop = previousCleanup;
                settings.PreferredSeedPort = previousPort;
            }
        }

        [TestCase(0)]
        [TestCase(65536)]
        [Category("Trial")] public void WindowsLanFirewallPolicyRejectsInvalidPorts(int port)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                TeamForgeWindowsFirewall.BuildInstallScript(port, 5091));
        }

        [Test]
        [Category("Trial")] public void Wp5RecoveryUsesStableSceneAndPortStatesWithoutBypassOrTermination()
        {
            var scene = TeamForgeRecoveryUx.FromStableCode("scene_baseline_mismatch", true);
            Assert.That(scene.Title, Does.Contain("Saved Scene"));
            Assert.That(scene.Message, Does.Contain("will not bypass"));
            Assert.That(scene.PrimaryAction, Is.EqualTo("Switch to Guest Launcher"));
            Assert.That(scene.Message, Does.Contain("Save or back up your local work"));
            Assert.That(scene.Message, Does.Contain("signed Collaboration Invite"));

            var port = TeamForgeRecoveryUx.FromStableCode("port_conflict");
            Assert.That(port.Title, Does.Contain("already using this port"));
            Assert.That(port.Message, Does.Contain("not terminated"));
            Assert.That(port.Message, Does.Not.Contain("kill").IgnoreCase);
        }

        [Test]
        [Category("Trial")] public void GuestLauncherActivationDoesNotRunForAnotherEditorPlatform()
        {
            Assert.That(TeamForgeGuestLauncherActivation.TryActivateExistingGuestLauncher(false), Is.False);
        }

#if UNITY_EDITOR_WIN
        [Test]
        [Category("Trial")] public void GuestLauncherActivationOpensOnlyAnExistingWindowsSignal()
        {
            var name = @"Local\TeamForge.Launcher.Guest-Test-" + Guid.NewGuid().ToString("N") + ".Activate";
            Assert.That(TeamForgeGuestLauncherActivation.TrySetExistingLauncherEvent(name), Is.False);
            using (var activation = new System.Threading.EventWaitHandle(
                false, System.Threading.EventResetMode.AutoReset, name, out var created))
            {
                Assert.That(created, Is.True);
                Assert.That(activation.WaitOne(0), Is.False);
                Assert.That(TeamForgeGuestLauncherActivation.TrySetExistingLauncherEvent(name), Is.True);
                Assert.That(activation.WaitOne(0), Is.True);
                Assert.That(activation.WaitOne(0), Is.False);
            }
        }
#endif

        [Test]
        [Category("Trial")] public void HostRecoveryExplainsCoordinatorRegistryCapacityWithoutChangingTheAction()
        {
            var capacity = TeamForgeRecoveryUx.FromStableCode("project_registry_limit");
            Assert.That(capacity.Code, Is.EqualTo("project_registry_limit"));
            Assert.That(capacity.Title, Does.Contain("registry is full"));
            Assert.That(capacity.Message, Does.Contain("did not register"));
            Assert.That(capacity.Message, Does.Contain("administrator to review capacity before retrying"));
            Assert.That(capacity.PrimaryAction, Is.EqualTo("Copy Diagnostics"));

            var temporaryFailure = TeamForgeRecoveryUx.FromStableCode("seed_start_timeout");
            Assert.That(temporaryFailure.Title, Is.EqualTo("TeamForge needs attention"));
            Assert.That(temporaryFailure.Message, Does.Not.Contain("registry"));
        }

        [Test]
        [Category("Trial")] public void Wp5CurrentRunDiagnosticsAreBoundedAndSecretSafe()
        {
            const string secret = "wp5-secret-that-must-not-appear";
            for (var index = 0; index < 40; index += 1)
            {
                TeamForgeRecoveryUx.Record(
                    "guest_receive",
                    "wp5_item_" + index,
                    "Authorization: Bearer " + secret + " accessCode=" + secret);
            }

            var report = TeamForgeRecoveryUx.BuildCopyDiagnostics(
                "Guest",
                "guest_receive",
                "access_code_incorrect",
                "token=" + secret,
                true);
            Assert.That(report, Does.Not.Contain(secret));
            Assert.That(report, Does.Contain("[redacted]"));
            Assert.That(report, Does.Not.Contain("wp5_item_0"));
            Assert.That(report, Does.Contain("wp5_item_39"));
            Assert.That(report, Does.Contain("Previous verified Active available: yes"));
        }

        [Test]
        [Category("Trial")] public void SharedEditorDiagnosticsMaskPersonalDataAndLocalDiagnosticsKeepEndpoint()
        {
            var settings = TeamForgeConnectionSettings.instance;
            var previousAddress = settings.ServerAddress;
            const string endpoint = "fixture-private-host.example:5080";
            const string email = "fixture@example.invalid";
            const string basic = "fixture-basic-auth";
            const string cookie = "fixture-cookie-auth";
            const string folded = "fixture-folded-auth";
            const string password = "fixture-password";
            const string apiKey = "fixture-api-key";
            var addressForms = new[] { "192.0.2.77", "2001:db8::1234", "::1", "::ffff:192.0.2.77", "2001:db8:0:1:2:3:4:5" };
            var privatePath = @"C:\" + "Users" + @"\fixture\private-project";
            try
            {
                settings.ServerAddress = endpoint;
                TeamForgeRecoveryUx.Record("receive", "fixture_error", "Authorization: Basic " + basic + "\r\nnext=safe");
                TeamForgeRecoveryUx.Record("receive", "fixture_error", "Cookie: session=" + cookie + "\n\tcontinuation=" + folded + "\nnext=safe");
                TeamForgeRecoveryUx.Record("receive", "fixture_error", "password=" + password + " apiKey=" + apiKey);
                TeamForgeRecoveryUx.Record("receive", "fixture_error", "email=" + email + " host=" + endpoint + " " + string.Join(" ", addressForms));
                var report = TeamForgeRecoveryUx.BuildCopyDiagnostics("Guest", "receive", "fixture_error",
                    "file=" + privatePath, true);
                foreach (var forbidden in addressForms)
                    Assert.That(report, Does.Not.Contain(forbidden));
                foreach (var forbidden in new[] { email, endpoint, basic, cookie, folded, password, apiKey, privatePath })
                    Assert.That(report, Does.Not.Contain(forbidden));
                Assert.That(report, Does.Contain("Stable error code: fixture_error"));
                Assert.That(report, Does.Contain("next=safe"));
                Assert.That(report, Does.Contain("Previous verified Active available: yes"));
                Assert.That(TeamForgeRecoveryUx.SanitizeDiagnosticText(endpoint), Does.Contain(endpoint));
                Assert.That(TeamForgeRecoveryUx.SanitizeDiagnosticText("password=" + password + " apiKey=" + apiKey), Does.Not.Contain(password));
                Assert.That(TeamForgeRecoveryUx.SanitizeDiagnosticText("apiKey=" + apiKey), Does.Not.Contain(apiKey));
            }
            finally { settings.ServerAddress = previousAddress; }
        }

        [Test]
        [Category("Trial")] public void HostFailureDiagnosticDetailPreservesBackendMessageAndRedactsBridgeSecrets()
        {
            var settings = TeamForgeConnectionSettings.instance;
            var previousToken = settings.AuthenticationToken;
            const string secret = "host-diagnostics-secret";
            try
            {
                settings.AuthenticationToken = secret;
                var detail = TeamForgeHostFlow.BuildHostDiagnosticDetail(
                    "project-peer dependency ws is not installed.",
                    "Authorization: Bearer " + secret + " token=" + secret);

                Assert.That(detail, Does.Contain("project-peer dependency ws is not installed."));
                Assert.That(detail, Does.Contain("Bridge stderr:"));
                Assert.That(detail, Does.Contain("[redacted]"));
                Assert.That(detail, Does.Not.Contain(secret));
                Assert.That(detail.Length, Is.LessThanOrEqualTo(65536));
            }
            finally
            {
                settings.AuthenticationToken = previousToken;
            }
        }

        [Test]
        public async System.Threading.Tasks.Task HostBridgeDrainsUnterminatedStandardErrorWithoutRetainingIt()
        {
            var hostFlow = typeof(TeamForgeHostFlow);
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var drain = hostFlow.GetMethod("DrainBridgeDiagnosticsAsync", flags);
            var snapshot = hostFlow.GetMethod("StandardErrorSnapshot", flags);
            var bridgeField = hostFlow.GetField("_bridge", flags);
            var reportedField = hostFlow.GetField("_bridgeReportedStandardError", flags);
            var previousBridge = bridgeField.GetValue(null);
            var previousReported = reportedField.GetValue(null);
            using (var bridge = new System.Diagnostics.Process())
            using (var stderr = new System.IO.MemoryStream(Encoding.UTF8.GetBytes("PUBLIC-FIXTURE:" + new string('x', 512 * 1024))))
            {
                try
                {
                    bridgeField.SetValue(null, bridge);
                    reportedField.SetValue(null, false);
                    await (System.Threading.Tasks.Task)drain.Invoke(null, new object[] { bridge, stderr });
                    Assert.That(stderr.Position, Is.EqualTo(stderr.Length));
                    Assert.That(snapshot.Invoke(null, null),
                        Is.EqualTo("The Host runtime reported a diagnostic. Raw output is private."));
                }
                finally
                {
                    bridgeField.SetValue(null, previousBridge);
                    reportedField.SetValue(null, previousReported);
                }
            }
        }

        [Test]
        [Category("Trial")] public void HostBridgeAuthenticationUsesExactSettingsWithoutParentFallback()
        {
            var type = typeof(TeamForgeHostFlow);
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var configure = type.GetMethod("SetBridgeAuthentication", flags);
            var matches = type.GetMethod("BridgeTokenMatches", flags);
            using (var bridge = new System.Diagnostics.Process())
            {
                const string key = "TEAMFORGE_AUTH_TOKEN";
                bridge.StartInfo.EnvironmentVariables[key] = "public-parent-fixture";
                configure.Invoke(null, new object[] { bridge.StartInfo, string.Empty });
                Assert.That(bridge.StartInfo.EnvironmentVariables.ContainsKey(key), Is.False);
                Assert.That(matches.Invoke(null, new object[] { bridge, "" }), Is.EqualTo(true));
                Assert.That(matches.Invoke(null, new object[] { bridge, "public-parent-fixture" }), Is.EqualTo(false));
                configure.Invoke(null, new object[] { bridge.StartInfo, "public-first-fixture" });
                Assert.That(matches.Invoke(null, new object[] { bridge, "public-first-fixture" }), Is.EqualTo(true));
                Assert.That(matches.Invoke(null, new object[] { bridge, "public-second-fixture" }), Is.EqualTo(false));
                Assert.That(matches.Invoke(null, new object[] { bridge, "PUBLIC-FIRST-FIXTURE" }), Is.EqualTo(false));
                configure.Invoke(null, new object[] { bridge.StartInfo, "public-second-fixture" });
                Assert.That(matches.Invoke(null, new object[] { bridge, "public-second-fixture" }), Is.EqualTo(true));
                configure.Invoke(null, new object[] { bridge.StartInfo, null });
                Assert.That(bridge.StartInfo.EnvironmentVariables.ContainsKey(key), Is.False);
            }
        }

        [Test]
        [Category("Trial")] public void RetiredHostBridgeCallbacksCannotAffectSuccessor()
        {
            var type = typeof(TeamForgeHostFlow);
            const System.Reflection.BindingFlags flags =
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var field = type.GetField("_bridge", flags);
            var runtime = type.GetField("_bridgeRuntime", flags);
            var output = type.GetField("_bridgeOutput", flags);
            var error = type.GetField("_bridgeError", flags);
            var reported = type.GetField("_bridgeReportedStandardError", flags);
            var pending = (System.Collections.Concurrent.ConcurrentDictionary<string, System.Threading.Tasks.TaskCompletionSource<string>>)
                type.GetField("Pending", flags).GetValue(null);
            var previous = field.GetValue(null);
            var previousRuntime = runtime.GetValue(null);
            var previousOutput = output.GetValue(null);
            var previousError = error.GetValue(null);
            var previousReported = reported.GetValue(null);
            var old = new System.Diagnostics.Process();
            var next = new System.Diagnostics.Process();
            var oldStdout = new System.IO.MemoryStream();
            var oldStderr = new System.IO.MemoryStream();
            var key = Guid.NewGuid().ToString("N");
            var completion = new System.Threading.Tasks.TaskCompletionSource<string>();
            try
            {
                field.SetValue(null, old);
                output.SetValue(null, new System.IO.StreamReader(oldStdout));
                error.SetValue(null, new System.IO.StreamReader(oldStderr));
                type.GetMethod("RetireBridge", flags).Invoke(null, new object[] { old });
                Assert.That(field.GetValue(null), Is.Null);
                Assert.That(oldStdout.CanRead, Is.False);
                Assert.That(oldStderr.CanRead, Is.False);
                field.SetValue(null, next);
                type.GetMethod("ClearStandardError", flags).Invoke(null, null);
                Assert.That(pending.TryAdd(key, completion), Is.True);
                var before = (string)type.GetMethod("StandardErrorSnapshot", flags).Invoke(null, null);
                type.GetMethod("HandleBridgeOutput", flags).Invoke(null,
                    new object[] { old, "{\"requestId\":\"" + key + "\"}" });
                type.GetMethod("HandleBridgeError", flags).Invoke(null, new object[] { old });
                type.GetMethod("HandleBridgeExit", flags).Invoke(null, new object[] { old });
                TeamForgeHostFlow.MarkUnexpectedBridgeExit(old);
                Assert.That(field.GetValue(null), Is.SameAs(next));
                Assert.That(completion.Task.IsCompleted, Is.False);
                Assert.That(type.GetMethod("StandardErrorSnapshot", flags).Invoke(null, null), Is.EqualTo(before));
                type.GetMethod("HandleBridgeOutput", flags).Invoke(null,
                    new object[] { next, "{\"requestId\":\"" + key + "\"}" });
                Assert.That(completion.Task.IsCompleted, Is.True);
                type.GetMethod("HandleBridgeError", flags).Invoke(null, new object[] { next });
                Assert.That(type.GetMethod("StandardErrorSnapshot", flags).Invoke(null, null),
                    Is.EqualTo("The Host runtime reported a diagnostic. Raw output is private."));
            }
            finally
            {
                pending.TryRemove(key, out _);
                field.SetValue(null, previous);
                runtime.SetValue(null, previousRuntime);
                output.SetValue(null, previousOutput);
                error.SetValue(null, previousError);
                reported.SetValue(null, previousReported);
                oldStdout.Dispose();
                oldStderr.Dispose();
                old.Dispose();
                next.Dispose();
            }
        }

        [Test]
        [Category("Trial")] public void HostUnexpectedBridgeExitRevokesStaleReadyState()
        {
            var hostFlow = typeof(TeamForgeHostFlow);
            var bridgeField = hostFlow.GetField(
                "_bridge",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var shutdownField = hostFlow.GetField(
                "_editorShuttingDown",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var inviteField = hostFlow.GetField(
                "_collaborationInvite",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var baselineField = hostFlow.GetField(
                "_baselineRevision",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var ownershipField = hostFlow.GetField(
                "_processOwnershipState",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var healthField = hostFlow.GetField(
                "_healthIdentity",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var setState = hostFlow.GetMethod(
                "SetState",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.That(bridgeField, Is.Not.Null);
            Assert.That(shutdownField, Is.Not.Null);
            Assert.That(inviteField, Is.Not.Null);
            Assert.That(baselineField, Is.Not.Null);
            Assert.That(ownershipField, Is.Not.Null);
            Assert.That(healthField, Is.Not.Null);
            Assert.That(setState, Is.Not.Null);

            var previousBridge = bridgeField.GetValue(null);
            var previousShutdown = shutdownField.GetValue(null);
            var previousInvite = inviteField.GetValue(null);
            var previousBaseline = baselineField.GetValue(null);
            var previousOwnership = ownershipField.GetValue(null);
            var previousHealth = healthField.GetValue(null);
            var fakeBridge = new System.Diagnostics.Process();
            try
            {
                shutdownField.SetValue(null, false);
                bridgeField.SetValue(null, fakeBridge);
                inviteField.SetValue(null, "signed-test-invite");
                baselineField.SetValue(null, 2L);
                setState.Invoke(null, new object[] { TeamForgeHostFlowState.Ready, "Host Ready", null, null });

                TeamForgeHostFlow.MarkUnexpectedBridgeExit(fakeBridge);

                Assert.That(TeamForgeHostFlow.State, Is.EqualTo(TeamForgeHostFlowState.NeedsAction));
                Assert.That(TeamForgeHostFlow.ErrorCode, Is.EqualTo("host_runtime_exited"));
                Assert.That(TeamForgeHostFlow.HealthIdentity, Is.EqualTo("host_orchestrator_exited_seed_unavailable"));
                Assert.That(TeamForgeHostFlow.BaselineRevision, Is.EqualTo(0));
                Assert.That(TeamForgeHostFlow.HasCollaborationInvite, Is.False);
            }
            finally
            {
                bridgeField.SetValue(null, previousBridge);
                shutdownField.SetValue(null, previousShutdown);
                inviteField.SetValue(null, previousInvite);
                baselineField.SetValue(null, previousBaseline);
                ownershipField.SetValue(null, previousOwnership);
                healthField.SetValue(null, previousHealth);
                setState.Invoke(null, new object[] { TeamForgeHostFlowState.Idle, "Ready to preflight.", null, null });
                fakeBridge.Dispose();
            }
        }

        [Test]
        [Category("Trial")] public void HostStageDiagnosticsUseCurrentKnownStageAndRejectUntrustedLabels()
        {
            var hostType = typeof(TeamForgeHostFlow);
            var responseType = hostType.GetNestedType(
                "Failure",
                System.Reflection.BindingFlags.NonPublic);
            var format = hostType.GetMethod(
                "FormatHostFailureDetail",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.That(responseType, Is.Not.Null);
            Assert.That(format, Is.Not.Null);

            var failure = JsonUtility.FromJson(
                "{\"rawCode\":\"coordinator_timeout\",\"stage\":\"read_coordinator_baseline\"," +
                "\"message\":\"Coordinator handshake timed out.\"}",
                responseType);
            Assert.That(responseType.GetField("stage").GetValue(failure),
                Is.EqualTo("read_coordinator_baseline"));
            var current = (string)format.Invoke(null, new[] { failure });
            Assert.That(current, Does.Contain("Host stage: read_coordinator_baseline"));
            Assert.That(current, Does.Contain("Coordinator handshake timed out."));
            Assert.That(current, Does.Not.Contain("host_needs_action"));

            responseType.GetField("stage").SetValue(failure, "fake_untrusted_stage");
            var unknown = (string)format.Invoke(null, new[] { failure });
            Assert.That(unknown, Is.EqualTo("Coordinator handshake timed out."));
            responseType.GetField("stage").SetValue(failure, "start_coordinator");
            Assert.That((string)format.Invoke(null, new[] { failure }),
                Does.StartWith("Host stage: start_coordinator"));

            var legacy = JsonUtility.FromJson(
                "{\"rawCode\":\"host_needs_action\",\"message\":\"Configure access policy.\"}",
                responseType);
            Assert.That((string)format.Invoke(null, new[] { legacy }),
                Is.EqualTo("Configure access policy."));
        }

        [Test]
        [Category("Trial")] public void HostPreflightFailuresArraySurvivesUnityJsonDeserialization()
        {
            var responseType = typeof(TeamForgeHostFlow).GetNestedType(
                "Response",
                System.Reflection.BindingFlags.NonPublic);
            Assert.That(responseType, Is.Not.Null);
            var response = JsonUtility.FromJson(
                "{\"state\":\"needs_action\",\"failures\":[{\"kind\":\"dependencies_not_ready\",\"rawCode\":\"dependency_missing\",\"message\":\"project-peer dependency ws is not installed.\",\"recoverable\":true,\"action\":\"repair_dependencies\"}]}",
                responseType);
            Assert.That(response, Is.Not.Null);

            var failuresField = responseType.GetField("failures");
            Assert.That(failuresField, Is.Not.Null);
            var failures = failuresField.GetValue(response) as Array;
            Assert.That(failures, Is.Not.Null);
            Assert.That(failures.Length, Is.EqualTo(1));
            var arrayFailure = failures.GetValue(0);
            Assert.That(arrayFailure, Is.Not.Null);
            var arrayFailureType = arrayFailure.GetType();
            Assert.That(arrayFailureType.GetField("rawCode").GetValue(arrayFailure), Is.EqualTo("dependency_missing"));
            Assert.That(arrayFailureType.GetField("action").GetValue(arrayFailure), Is.EqualTo("repair_dependencies"));
            Assert.That(
                arrayFailureType.GetField("message").GetValue(arrayFailure),
                Is.EqualTo("project-peer dependency ws is not installed."));

            var firstFailure = typeof(TeamForgeHostFlow).GetMethod(
                "FirstFailure",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.That(firstFailure, Is.Not.Null);
            var failure = firstFailure.Invoke(null, new[] { response });
            Assert.That(failure, Is.Not.Null);
            var failureType = failure.GetType();
            Assert.That(failureType.GetField("rawCode").GetValue(failure), Is.EqualTo("dependency_missing"));
            Assert.That(failureType.GetField("action").GetValue(failure), Is.EqualTo("repair_dependencies"));
            Assert.That(
                failureType.GetField("message").GetValue(failure),
                Is.EqualTo("project-peer dependency ws is not installed."));
        }

        [Test]
        [Category("Trial")] public void LiveCameraFollowRequiresSavedMatchingSceneAndSamePeerConnection()
        {
            const string scene = "0123456789abcdef0123456789abcdef";
            var member = new PresenceRecord
            {
                userId = "teammate-user",
                connectionId = "live-connection-1",
                displayName = "Teammate",
                color = "#123456",
                sceneId = scene,
                sceneName = "Scene",
                selectedObjectId = string.Empty,
                selectedObjectName = string.Empty,
                hasSceneView = true,
                cameraPosition = new TeamForgeVector3Dto { x = 0, y = 0, z = -10 },
                cameraRotation = new TeamForgeQuaternionDto { x = 0, y = 0, z = 0, w = 1 },
                cameraPivot = new TeamForgeVector3Dto { x = 0, y = 0, z = 0 },
                cameraSize = 10,
                activity = "Viewing",
                lastHeartbeatUnixMs = 12345,
            };
            Assert.That(
                TeamForgeCameraFollowPolicy.TryValidateTarget(
                    member, member.userId, member.connectionId, scene, out var error),
                Is.True, error);

            Assert.That(TeamForgeCameraFollowPolicy.TryValidateTarget(
                member, member.userId, member.connectionId, "", out _), Is.False,
                "Unsaved Scene must never accept a remote camera.");
            Assert.That(TeamForgeCameraFollowPolicy.TryValidateTarget(
                member, member.userId, member.connectionId, "different-scene", out _), Is.False);
            Assert.That(TeamForgeCameraFollowPolicy.TryValidateTarget(
                member, member.userId, "reconnected-peer", scene, out _), Is.False,
                "Following must not transfer silently to another connection.");
            Assert.That(TeamForgeCameraFollowPolicy.TryValidateTarget(
                member, "another-user", member.connectionId, scene, out _), Is.False);

            member.hasSceneView = false;
            Assert.That(TeamForgeCameraFollowPolicy.TryValidateTarget(
                member, member.userId, member.connectionId, scene, out _), Is.False);
            member.hasSceneView = true;
            member.cameraSize = float.NaN;
            Assert.That(TeamForgeCameraFollowPolicy.TryValidateTarget(
                member, member.userId, member.connectionId, scene, out _), Is.False,
                "Invalid remote camera data must not move the local view.");
            member.cameraSize = 10;
            member.cameraRotation = new TeamForgeQuaternionDto { w = 0 };
            Assert.That(TeamForgeCameraFollowPolicy.TryValidateTarget(
                member, member.userId, member.connectionId, scene, out _), Is.False,
                "Degenerate quaternion must never be applied to the Scene View.");
            member.cameraRotation = new TeamForgeQuaternionDto { w = 1 };
            member.cameraPivot.x = 1e30f;
            Assert.That(TeamForgeCameraFollowPolicy.TryValidateTarget(
                member, member.userId, member.connectionId, scene, out _), Is.False,
                "The shared Presence validation must reject extreme pivots before following.");
            member.cameraPivot.x = float.PositiveInfinity;
            Assert.That(TeamForgeCameraFollowPolicy.TryValidateTarget(
                member, member.userId, member.connectionId, scene, out _), Is.False);
        }

        [TestCase(EventType.MouseDown, true)]
        [TestCase(EventType.MouseDrag, true)]
        [TestCase(EventType.ScrollWheel, true)]
        [TestCase(EventType.MouseMove, false)]
        [TestCase(EventType.MouseUp, false)]
        [TestCase(EventType.KeyDown, false)]
        [Category("Trial")] public void LiveCameraFollowClassifiesPointerInputBeforeAndAfterAHandleConsumesIt(
            EventType original, bool stopsFollow)
        {
            var canvas = new Vector2(450, 190);
            var overlay = new Vector2(335, 76);
            foreach (var reported in new[] { original, EventType.Used })
            {
                Assert.That(TeamForgeCameraFollowService.IsManualPointerInput(reported, original, canvas),
                    Is.EqualTo(stopsFollow));
                Assert.That(TeamForgeCameraFollowService.IsManualPointerInput(reported, original, overlay),
                    Is.False, "The Follow overlay handles its own input.");
            }
        }

        [Test]
        [Category("Trial")] public void LiveCameraFollowDoesNotTreatALayoutPassAsTheUnderlyingDrag()
        {
            Assert.That(TeamForgeCameraFollowService.IsManualPointerInput(
                EventType.Layout, EventType.MouseDrag, new Vector2(450, 190)), Is.False);
        }

        [Test]
        [Category("Trial")] public void LiveCameraFollowExpiresLocalObservationsWithoutRemoteClockAssumptions()
        {
            Assert.That(TeamForgeCameraFollowPolicy.IsFresh(105, 100), Is.True);
            Assert.That(TeamForgeCameraFollowPolicy.IsFresh(114.5, 100), Is.True,
                "A sender using the legal 60-second heartbeat must not be judged by a local 5-second setting.");
            Assert.That(TeamForgeCameraFollowPolicy.IsFresh(1150, 1000), Is.True);
            Assert.That(TeamForgeCameraFollowPolicy.IsFresh(1150.001, 1000), Is.False);
            Assert.That(TeamForgeCameraFollowPolicy.IsFresh(100, 101), Is.False);
            Assert.That(TeamForgeCameraFollowPolicy.IsFresh(double.NaN, 100), Is.False);
            Assert.That(TeamForgeCameraFollowPolicy.IsFresh(100, double.PositiveInfinity), Is.False);
        }

        [Test]
        [Category("Trial")] public void RemoteCameraRotationIsNormalizedBeforeSceneViewApplication()
        {
            var rotation = TeamForgePresenceService.NormalizeCameraRotation(
                new TeamForgeQuaternionDto { w = 2f });
            Assert.That(rotation.w, Is.EqualTo(1f).Within(0.00001f));
            Assert.That(rotation.x, Is.EqualTo(0f));
            Assert.That(rotation.y, Is.EqualTo(0f));
            Assert.That(rotation.z, Is.EqualTo(0f));
        }

        [Test]
        [Category("Trial")] public void RecoveryDiagnosticsKeepExplicitHostRoleAndOperation()
        {
            var report = TeamForgeRecoveryUx.BuildCopyDiagnostics(
                "Host",
                "host_collaboration",
                "coordinator_error",
                "Coordinator inspection failed.",
                false);

            Assert.That(report, Does.Contain("Role: Host"));
            Assert.That(report, Does.Contain("Operation: host_collaboration"));
            Assert.That(report, Does.Contain("Stable error code: coordinator_error"));
            Assert.That(report, Does.Contain("Detailed error: Coordinator inspection failed."));
        }
    }
}
