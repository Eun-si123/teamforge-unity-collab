using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    [Serializable]
    public sealed class TeamForgeSceneBaseline
    {
        public string scenePath = string.Empty;
        public string sceneGuid = string.Empty;
        public string sha256 = string.Empty;
    }

    public static class TeamForgeBaselineFingerprint
    {
        public static bool TryCaptureActiveScene(out TeamForgeSceneBaseline baseline, out string error)
        {
            baseline = null;
            var scene = SceneManager.GetActiveScene();
            if (!scene.IsValid() || string.IsNullOrWhiteSpace(scene.path))
            {
                error = "Save the active Scene once before starting collaboration.";
                return false;
            }
            if (scene.isDirty)
            {
                error = "Save the active Scene before starting collaboration so everyone begins from the same baseline.";
                return false;
            }

            var scenePath = NormalizeAssetPath(scene.path);
            var sceneGuid = AssetDatabase.AssetPathToGUID(scenePath);
            if (string.IsNullOrWhiteSpace(sceneGuid))
            {
                error = "TeamForge could not resolve the active Scene asset GUID.";
                return false;
            }

            var fullPath = ResolveProjectScenePath(scenePath);
            if (!File.Exists(fullPath))
            {
                error = "The active Scene file is missing on disk.";
                return false;
            }

            if (!TryHashFile(fullPath, out var sha256, out error))
            {
                return false;
            }

            baseline = new TeamForgeSceneBaseline
            {
                scenePath = scenePath,
                sceneGuid = sceneGuid,
                sha256 = sha256,
            };
            error = string.Empty;
            return true;
        }

        public static bool TryValidateLocalScene(
            TeamForgeSceneBaseline expected,
            bool allowOpenExpectedScene,
            out string error)
        {
            return TryValidateLocalScene(expected, allowOpenExpectedScene, out error, out _);
        }

        public static bool TryValidateLocalScene(
            TeamForgeSceneBaseline expected,
            bool allowOpenExpectedScene,
            out string error,
            out string failureCode) =>
            TryValidateLocalScene(expected, allowOpenExpectedScene, null, out error, out failureCode);

        internal static bool TryValidateLocalScene(
            TeamForgeSceneBaseline expected,
            bool allowOpenExpectedScene,
            Func<bool> canOpenScene,
            out string error,
            out string failureCode)
        {
            failureCode = string.Empty;
            if (expected == null ||
                string.IsNullOrWhiteSpace(expected.scenePath) ||
                string.IsNullOrWhiteSpace(expected.sceneGuid) ||
                string.IsNullOrWhiteSpace(expected.sha256))
            {
                error = string.Empty;
                return true;
            }

            if (!TryCheckJoinScene(expected, out var ready, out error, out failureCode))
                return false;
            if (ready) return true;
            if (!allowOpenExpectedScene)
            {
                error = $"Open {ScenePathHere(expected)} before joining this session.";
                failureCode = "scene_not_open";
                return false;
            }

            return TryOpenExpectedScene(
                EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo,
                canOpenScene,
                () => EditorSceneManager.OpenScene(ScenePathHere(expected), OpenSceneMode.Single),
                out error, out failureCode, expected);
        }

        // Activate in place: the global save dialog is for paths that might close Scenes.
        // A failed activation must never fall through to a destructive Single open.
        internal static bool TryActivateCleanLoadedScene(string path, Func<bool> canActivate,
            out bool activated, out string error)
        {
            activated = false;
            error = string.Empty;
            Scene match = default;
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.IsValid() || !scene.isLoaded ||
                    !string.Equals(NormalizeAssetPath(scene.path), path, StringComparison.Ordinal)) continue;
                if (match.IsValid())
                {
                    error = "Multiple loaded Scenes match the collaboration Scene. Select the intended Scene first.";
                    return false;
                }
                match = scene;
            }
            if (!match.IsValid() || match.isDirty) return true; // Normal consent/reopen path.
            try
            {
                if ((canActivate != null && !canActivate()) || !match.IsValid() || !match.isLoaded ||
                    match.isDirty || !string.Equals(NormalizeAssetPath(match.path), path, StringComparison.Ordinal) ||
                    !SceneManager.SetActiveScene(match) || SceneManager.GetActiveScene().handle != match.handle)
                {
                    error = "Could not activate the loaded collaboration Scene. Other Scenes were not closed.";
                    return false;
                }
            }
            catch (Exception e)
            {
                error = $"Could not activate the loaded collaboration Scene ({e.GetType().Name}).";
                return false;
            }
            activated = true;
            return true;
        }

        private static bool TryCheckJoinScene(TeamForgeSceneBaseline expected, out bool ready,
            out string error, out string failureCode)
        {
            ready = false;
            failureCode = string.Empty;
            var expectedPath = ScenePathHere(expected);
            if (expectedPath.Length == 0)
            {
                error =
                    $"This Project does not contain the host Scene baseline ({NormalizeAssetPath(expected.scenePath)}). " +
                    "Sync/copy the host Project, then join again.";
                failureCode = "scene_baseline_mismatch";
                return false;
            }

            var fullPath = ResolveProjectScenePath(expectedPath);
            if (!File.Exists(fullPath))
            {
                error =
                    $"The saved Scene baseline file is missing ({expectedPath}). " +
                    "Sync/copy the host Project before joining.";
                failureCode = "scene_baseline_mismatch";
                return false;
            }
            if (!TryHashFile(fullPath, out var localHash, out error))
            {
                failureCode = "scene_baseline_unreadable";
                return false;
            }
            if (!string.Equals(localHash, expected.sha256, StringComparison.OrdinalIgnoreCase))
            {
                error =
                    $"The saved Scene baseline differs from the host ({expectedPath}). " +
                    "Sync/copy the host Project before joining instead of forcing the session.";
                failureCode = "scene_baseline_mismatch";
                return false;
            }

            var active = SceneManager.GetActiveScene();
            ready = active.IsValid() && active.isLoaded &&
                string.Equals(NormalizeAssetPath(active.path), expectedPath, StringComparison.Ordinal);
            if (ready && TeamForgeSceneEdits.CanBeIn(active))
            {
                ready = false;
                error = "The active Scene has unsaved local changes. Save or discard them before joining.";
                failureCode = "scene_unsaved_changes";
                return false;
            }
            error = string.Empty;
            return true;
        }

        internal static bool TryOpenExpectedScene(
            Func<bool> confirmSceneSave,
            Func<bool> canOpenScene,
            Action openScene,
            out string error,
            out string failureCode,
            TeamForgeSceneBaseline expected = null)
        {
            if (expected != null)
            {
                if (!TryActivateCleanLoadedScene(ScenePathHere(expected), canOpenScene,
                    out var activated, out error))
                {
                    failureCode = "scene_open_failed";
                    return false;
                }
                if (activated)
                {
                    if (!TryCheckJoinScene(expected, out var readyAfterActivation, out error, out failureCode))
                        return false;
                    if (readyAfterActivation) return true;
                    error = "The collaboration Scene changed while Unity was activating it.";
                    failureCode = "scene_not_open";
                    return false;
                }
            }
            var promptedScenes = expected == null ? null : CaptureDirtyLoadedScenes();
            if (!confirmSceneSave())
            {
                error = "Join cancelled while handling unsaved Scene changes.";
                failureCode = "scene_open_cancelled";
                return false;
            }

            if (canOpenScene != null && !canOpenScene())
            {
                error = "Join cancelled because TeamForge started another operation while the Scene save dialog was open.";
                failureCode = "scene_open_cancelled";
                return false;
            }

            // Saving modified Scenes can also save the requested Scene when
            // it was loaded additively. Do not replace the open set on drift.
            if (expected != null)
            {
                if (!TryCheckJoinScene(expected, out var alreadyActive, out error, out failureCode))
                    return false;
                if (alreadyActive) return true;
                if (HasDirtyLoadedScenes(promptedScenes))
                {
                    error = "Join cancelled because another Scene has new unsaved changes. Save or discard them before joining.";
                    failureCode = "scene_open_cancelled";
                    return false;
                }
            }

            try
            {
                openScene();
            }
            catch (Exception exception)
            {
                error = $"TeamForge could not open the host Scene ({exception.GetType().Name}).";
                failureCode = "scene_open_failed";
                return false;
            }

            // sceneOpened callbacks can save, edit or switch Scenes before
            // OpenScene returns. Only the matching clean active Scene may join.
            if (expected != null)
            {
                if (!TryCheckJoinScene(expected, out var ready, out error, out failureCode))
                    return false;
                if (!ready)
                {
                    error = "Unity did not activate the expected Scene. Open it before joining.";
                    failureCode = "scene_not_open";
                    return false;
                }
            }
            error = string.Empty;
            failureCode = string.Empty;
            return true;
        }


        internal static bool TryPrepareAutomationScene(
            TeamForgeSceneBaseline expected,
            out bool retryable,
            out string error)
        {
            retryable = false;
            if (expected == null ||
                string.IsNullOrWhiteSpace(expected.scenePath) ||
                string.IsNullOrWhiteSpace(expected.sceneGuid) ||
                string.IsNullOrWhiteSpace(expected.sha256))
            {
                error = "Test Lab is missing the host Scene baseline fingerprint.";
                return false;
            }

            var expectedPath = NormalizeAssetPath(expected.scenePath);
            var guidPath = NormalizeAssetPath(AssetDatabase.GUIDToAssetPath(expected.sceneGuid));
            if (string.IsNullOrWhiteSpace(guidPath))
            {
                retryable = true;
                error = $"Unity has not indexed the host Scene baseline yet ({expectedPath}).";
                return false;
            }
            if (!string.Equals(guidPath, expectedPath, StringComparison.Ordinal))
            {
                error =
                    $"The clone's Scene GUID resolves to {guidPath}, not the host baseline {expectedPath}. " +
                    "The clone will stay offline instead of forcing a mismatched Scene.";
                return false;
            }

            var fullPath = ResolveProjectScenePath(expectedPath);
            if (!File.Exists(fullPath))
            {
                error = $"The cloned Project is missing the host Scene baseline file ({expectedPath}).";
                return false;
            }
            if (!TryHashFile(fullPath, out var localHash, out error))
            {
                retryable = true;
                return false;
            }
            if (!string.Equals(localHash, expected.sha256, StringComparison.OrdinalIgnoreCase))
            {
                error =
                    $"The cloned Scene baseline differs from the host ({expectedPath}). " +
                    "The clone will stay offline instead of accepting a different GlobalObjectId baseline.";
                return false;
            }

            var active = SceneManager.GetActiveScene();
            var activePath = active.IsValid() ? NormalizeAssetPath(active.path) : string.Empty;
            if (string.Equals(activePath, expectedPath, StringComparison.Ordinal) && active.isLoaded)
            {
                if (active.isDirty)
                {
                    error = "The cloned host baseline Scene already has unsaved local changes; Test Lab will not overwrite them.";
                    return false;
                }

                error = string.Empty;
                return true;
            }

            if (HasDirtyLoadedScenes())
            {
                error =
                    $"The clone has unsaved Scene changes before {expectedPath} could be opened. " +
                    "Test Lab will stay offline rather than discard them.";
                return false;
            }

            try
            {
                var opened = EditorSceneManager.OpenScene(expectedPath, OpenSceneMode.Single);
                var openedPath = opened.IsValid() ? NormalizeAssetPath(opened.path) : string.Empty;
                if (!opened.IsValid() || !opened.isLoaded ||
                    !string.Equals(openedPath, expectedPath, StringComparison.Ordinal))
                {
                    retryable = true;
                    error = $"Unity did not finish loading the host Scene baseline yet ({expectedPath}).";
                    return false;
                }

                SceneManager.SetActiveScene(opened);
                error = string.Empty;
                return true;
            }
            catch (ArgumentException exception)
            {
                error = $"TeamForge could not open the host Scene baseline ({exception.GetType().Name}).";
                return false;
            }
            catch (Exception exception)
            {
                retryable = true;
                error = $"Unity is not ready to open the host Scene baseline yet ({exception.GetType().Name}).";
                return false;
            }
        }

        public static string HashBytes(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                return ToHex(sha.ComputeHash(bytes ?? Array.Empty<byte>()));
            }
        }


        internal static HashSet<Scene> CaptureDirtyLoadedScenes()
        {
            HashSet<Scene> dirty = null;
            for (var index = 0; index < SceneManager.sceneCount; index += 1)
            {
                var scene = SceneManager.GetSceneAt(index);
                if (scene.IsValid() && scene.isLoaded && scene.isDirty)
                    (dirty ??= new HashSet<Scene>()).Add(scene);
            }
            return dirty;
        }

        // Don't Save covers the originally dirty Scenes, not a different
        // Scene newly dirtied by a callback. Single would also discard it.
        internal static bool HasDirtyLoadedScenes(HashSet<Scene> except = null) =>
            HasDirtyLoadedScenes(except, projectOnly: false);

        internal static bool HasDirtyLoadedProjectScenes() =>
            HasDirtyLoadedScenes(null, projectOnly: true);

        private static bool HasDirtyLoadedScenes(HashSet<Scene> except, bool projectOnly)
        {
            for (var index = 0; index < SceneManager.sceneCount; index += 1)
            {
                var scene = SceneManager.GetSceneAt(index);
                if (scene.IsValid() && scene.isLoaded && scene.isDirty &&
                    (!projectOnly || !EditorSceneManager.IsPreviewScene(scene)) &&
                    (except == null || !except.Contains(scene)))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryHashFile(string fullPath, out string hash, out string error)
        {
            hash = string.Empty;
            try
            {
                using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sha = SHA256.Create())
                {
                    hash = ToHex(sha.ComputeHash(stream));
                }
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                error = $"TeamForge could not fingerprint the saved Scene ({exception.GetType().Name}).";
                return false;
            }
        }

        private static string ToHex(byte[] bytes)
        {
            return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
        }

        internal static string ResolveProjectScenePath(string scenePath)
        {
            // AssetDatabase resolves scene paths against the open Unity project, not the process directory.
            var projectRoot = Directory.GetParent(Application.dataPath).FullName;
            return Path.GetFullPath(Path.Combine(projectRoot, scenePath));
        }

        // Someone may have renamed or moved it since the invitation was made. Empty when it is not here.
        internal static string ScenePathHere(TeamForgeSceneBaseline expected)
        {
            var path = NormalizeAssetPath(AssetDatabase.GUIDToAssetPath(expected.sceneGuid));
            return path.StartsWith("Assets/", StringComparison.Ordinal) && path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ? path : string.Empty;
        }

        private static string NormalizeAssetPath(string path)
        {
            return (path ?? string.Empty).Replace('\\', '/').Trim();
        }
    }
}
