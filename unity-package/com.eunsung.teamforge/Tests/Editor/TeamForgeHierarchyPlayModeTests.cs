using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeHierarchyPlayModeTests
    {
        private const string Key = "TeamForge.Tests.HierarchyPlayReload.";
        private static readonly string Domain = Guid.NewGuid().ToString("N");

        private static bool Ready =>
            TeamForgeConnectionService.State == TeamForgeConnectionState.Connected &&
            !string.IsNullOrEmpty(TeamForgeConnectionService.ConnectionId) &&
            TeamForgeHierarchySyncService.SnapshotReady;

        private static bool EligiblePlaySeed()
        {
            var path = SessionState.GetString(Key + "scene", string.Empty);
            var scene = SceneManager.GetSceneByPath(path);
            if (!scene.IsValid() || !scene.isLoaded || scene.path != path || scene.isDirty) return false;
            var sceneId = AssetDatabase.AssetPathToGUID(scene.path);
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var service = typeof(TeamForgeHierarchySyncService);
            var admitted = (HashSet<string>)service.GetField("AuthoritativeSceneIds", flags).GetValue(null);
            var pending = (IDictionary)service.GetField("PendingSeeds", flags).GetValue(null);
            if (string.IsNullOrEmpty(sceneId) || admitted.Contains(sceneId) || pending.Count != 0 ||
                TeamForgeHierarchySyncService.TrackedObjectCount != 0 ||
                TeamForgeHierarchySyncService.ConflictCount != 0 ||
                !(bool)service.GetField("_retrySeedScanInEditMode", flags).GetValue(null)) return false;
            // The same capture used by the original automatic seed must work:
            // a missing origin ID or a dirty scene would make silence vacuous.
            var args = new object[] { scene, true, null, null, null };
            if (!(bool)service.GetMethod("TryCaptureScene", flags).Invoke(null, args)) return false;
            var rows = (List<TeamForgeHierarchyState>)args[2];
            return rows.Count == 1 && rows[0].SceneId == sceneId &&
                rows[0].Name == "Saved Edit root" && !string.IsNullOrEmpty(rows[0].ObjectId);
        }

        [UnityTest]
        public IEnumerator ReloadReconnectSeedsOnlyTheRestoredEditorScene()
        {
            if (!Application.isBatchMode ||
                Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") < 0)
                Assert.Ignore("Requires the disposable Realtime E2E project and loopback Coordinator.");

            if (SessionState.GetString(Key + "scene", string.Empty).Length == 0)
            {
                var settings = TeamForgeConnectionService.Settings;
                Assert.That(TeamForgeConnectionService.State, Is.EqualTo(TeamForgeConnectionState.Disconnected));
                Assert.That(string.IsNullOrEmpty(settings.EffectiveAuthenticationToken) &&
                    !TeamForgeConnectionSettings.HasGuestTransientAuthenticationToken &&
                    !TeamForgeConnectionSettings.HasTestLabGuestAuthenticationOverride, Is.True);
                SessionState.SetBool(Key + "options", EditorSettings.enterPlayModeOptionsEnabled);
                SessionState.SetBool(Key + "resume", settings.ResumeAfterAssemblyReload);
                SessionState.SetBool(Key + "auto", settings.AutoReconnect);
                SessionState.SetString(Key + "address", settings.ServerAddress);
                SessionState.SetString(Key + "path", settings.RealtimePath);
                SessionState.SetString(Key + "project", settings.ProjectId);
                SessionState.SetString(Key + "session", settings.SessionId);
                SessionState.SetString(Key + "domain", Domain);
                var scenePath = "Assets/__TeamForgePlayReload_" + Guid.NewGuid().ToString("N") + ".unity";
                SessionState.SetString(Key + "scene", scenePath);
                EditorSettings.enterPlayModeOptionsEnabled = false;
                Selection.activeObject = null;
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                new GameObject("Saved Edit root");
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                // Leave the new room empty until the first reconnect. An
                // initial dirty Scene cannot be offered as a clean seed.
                EditorSceneManager.MarkSceneDirty(scene);
                settings.ServerAddress = "http://127.0.0.1:5080";
                settings.RealtimePath = "ws";
                settings.ProjectId = "ci-play-reload";
                settings.SessionId = Guid.NewGuid().ToString("N");
                settings.AutoReconnect = true;
                TeamForgeConnectionService.Connect();
                var deadline = EditorApplication.timeSinceStartup + 20;
                while (!Ready && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(Ready, Is.True, TeamForgeConnectionService.LastError);
                Assert.That(TeamForgeHierarchySyncService.TrackedObjectCount, Is.Zero);
                SessionState.SetString(Key + "connection", TeamForgeConnectionService.ConnectionId);
                Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                Assert.That(scene.isDirty, Is.False);
            }

            yield return new EnterPlayMode();

            // No Editor references or iterator locals survive the domain change.
            // Capture observations before Exit; report failures back in Edit Mode.
            if (Application.isPlaying)
            {
                var deadline = EditorApplication.timeSinceStartup + 20;
                while (!Ready && EditorApplication.timeSinceStartup < deadline) yield return null;
                SessionState.SetBool(Key + "reconnected", Ready && EditorApplication.isPlaying &&
                    TeamForgeConnectionService.HierarchySyncAvailable &&
                    Domain != SessionState.GetString(Key + "domain", Domain) &&
                    TeamForgeConnectionService.ConnectionId != SessionState.GetString(Key + "connection", TeamForgeConnectionService.ConnectionId));
                var connection = TeamForgeConnectionService.ConnectionId;
                var quiet = Ready && EligiblePlaySeed();
                for (var frame = 0; frame < 3; frame++)
                {
                    yield return null;
                    quiet &= Ready && TeamForgeConnectionService.ConnectionId == connection && EligiblePlaySeed();
                }
                SessionState.SetBool(Key + "quiet", quiet);
            }

            yield return new ExitPlayMode();
            Assert.That(Application.isPlaying, Is.False);
            Assert.That(SessionState.GetBool(Key + "reconnected", false), Is.True,
                "A new managed domain must actually reconnect and receive the real Hierarchy snapshot in Play Mode.");
            Assert.That(SessionState.GetBool(Key + "quiet", false), Is.True,
                "The clean, saved Play Scene must be capturable but have no queued or acknowledged seed.");
            var restoredDeadline = EditorApplication.timeSinceStartup + 20;
            while ((!Ready || TeamForgeHierarchySyncService.TrackedObjectCount != 1) &&
                   EditorApplication.timeSinceStartup < restoredDeadline) yield return null;
            Assert.That(Ready, Is.True, TeamForgeConnectionService.LastError);
            Assert.That(TeamForgeHierarchySyncService.TrackedObjectCount, Is.EqualTo(1));
            var restored = SceneManager.GetSceneByPath(SessionState.GetString(Key + "scene", string.Empty));
            Assert.That(restored.GetRootGameObjects()[0].name, Is.EqualTo("Saved Edit root"));
            Debug.Log("TeamForge verified domain reload reconnect and Edit-only Hierarchy seed.");
        }

        [UnityTearDown]
        public IEnumerator RestoreSettings()
        {
            if (SessionState.GetString(Key + "scene", string.Empty).Length == 0) yield break;
            if (EditorApplication.isPlaying || Application.isPlaying) yield return new ExitPlayMode();
            TeamForgeConnectionService.Disconnect();
            var deadline = EditorApplication.timeSinceStartup + 10;
            while (TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnecting &&
                   EditorApplication.timeSinceStartup < deadline) yield return null;
            EditorSettings.enterPlayModeOptionsEnabled = SessionState.GetBool(Key + "options", false);
            var settings = TeamForgeConnectionService.Settings;
            settings.AutoReconnect = SessionState.GetBool(Key + "auto", true);
            settings.ResumeAfterAssemblyReload = SessionState.GetBool(Key + "resume", false);
            settings.ServerAddress = SessionState.GetString(Key + "address", string.Empty);
            settings.RealtimePath = SessionState.GetString(Key + "path", string.Empty);
            settings.ProjectId = SessionState.GetString(Key + "project", string.Empty);
            settings.SessionId = SessionState.GetString(Key + "session", string.Empty);
            settings.SaveSettings();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(SessionState.GetString(Key + "scene", string.Empty));
            foreach (var field in new[] { "address", "path", "project", "session", "domain", "connection", "scene" })
                SessionState.EraseString(Key + field);
            foreach (var field in new[] { "reconnected", "quiet", "auto", "options", "resume" })
                SessionState.EraseBool(Key + field);
        }
    }
}
