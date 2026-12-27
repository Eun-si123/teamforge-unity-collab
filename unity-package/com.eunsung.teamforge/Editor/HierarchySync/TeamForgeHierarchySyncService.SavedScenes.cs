using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // What this Editor and the Session agreed on when a Scene was saved (#1143).
    // The Scene, or Unity, can be closed before everything in the file was
    // shared: what was made without a connection, or what waits for a teammate.
    // Opened again, the file alone does not say what in it is this user's and
    // what is only older than the Session. With this it is merged as after a
    // short drop.
    public static partial class TeamForgeHierarchySyncService
    {
        private const string SavedScenesFolder = "Library/TeamForge/saved-scenes";
        private const string JoinedScenesKey = "TeamForge.SavedScenes.Joined";

        // Not nested deeper than what Unity writes, so each part is a text of its own.
        [Serializable]
        private sealed class SavedScene
        {
            // Of the Scene file these are about.
            public string hash;
            public string projectId;
            public string sessionId;
            public string shared;
            public string edits;
        }

        // Until Unity has opened the Scene it starts with.
        private static bool _looksForSavedScenes = true;

        private static string SavedScenePath(string sceneId) => SavedScenesFolder + "/" + sceneId + ".json";

        private static string HashOfScene(Scene scene)
        {
            using (var file = File.OpenRead(scene.path))
            using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(file));
        }

        private static void KeepSavedScene(Scene scene)
        {
            // With changes it is a copy that was saved, or something changed right after.
            if (IsPlayScene || scene.isDirty || !TryGetSceneId(scene, out var sceneId)) return;
            var path = SavedScenePath(sceneId);
            try
            {
                if (CaptureSavedScene(sceneId, scene) is { } saved)
                {
                    Directory.CreateDirectory(SavedScenesFolder);
                    File.WriteAllText(path, JsonUtility.ToJson(saved));
                }
                else if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                TeamForgeDiagnostics.Warning($"What was shared of '{scene.name}' could not be written down: {exception.Message}");
            }
        }

        // Null when nothing is known of what the Session has.
        private static SavedScene CaptureSavedScene(string sceneId, Scene scene)
        {
            // Teammates keep what was dragged from here to a Scene of its own.
            foreach (var pair in Held.InOtherScene)
                if (pair.Value != null && SplitKey(pair.Key)?.Item1 == sceneId) return null;
            if (_receivedSnapshot)
            {
                LastShared.Clear();
                NoteLastShared();
            }
            try
            {
                if (!LastShared.SceneIds.Contains(sceneId) || !(CaptureKeptScene(sceneId, scene, 0, out _) is { } kept)) return null;
                var shared = new KeptLastShared();
                shared.scenes.Add(kept);
                shared.undecidedPoses = TeamForgeTransformSyncService.UndecidedPoses.FindAll(key => key.Contains(sceneId));
                if (LastShared.OwnDeletion is { } own && own.SceneId == sceneId) (shared.deletingSceneId, shared.deletingObjectId) = own;
                var edits = new KeptEdits { session = ComponentEdits.Session };
                if (ComponentEdits.Session.Length != 0)
                {
                    KeepComponents(edits, scene);
                    foreach (var pair in LocalObjectByKey)
                        if (pair.Value != null && pair.Value.scene == scene) KeepObject(edits, pair.Key, pair.Value);
                }
                return new SavedScene
                {
                    hash = HashOfScene(scene),
                    projectId = TeamForgeConnectionService.Settings.ProjectId,
                    sessionId = TeamForgeConnectionService.Settings.SessionId,
                    shared = JsonUtility.ToJson(shared),
                    edits = JsonUtility.ToJson(edits),
                };
            }
            finally
            {
                if (_receivedSnapshot) LastShared.Clear();
            }
        }

        // What the open Scenes and the Session last agreed on, of those that
        // show their file or what was done to it here since.
        private static void TakeSavedScenes()
        {
            if (_receivedSnapshot || IsPlayScene) return;
            for (var index = 0; index < SceneManager.sceneCount; index++)
            {
                var scene = SceneManager.GetSceneAt(index);
                if (!TryGetSceneId(scene, out var sceneId)) continue;
                _looksForSavedScenes = false;
                if (LastShared.SceneIds.Contains(sceneId) || HasJoined(sceneId)) continue;
                try
                {
                    TakeSavedScene(sceneId, scene);
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is ArgumentException)
                {
                    TeamForgeDiagnostics.Warning($"What was shared of '{scene.name}' could not be read: {exception.Message}");
                }
            }
        }

        private static void TakeSavedScene(string sceneId, Scene scene)
        {
            var path = SavedScenePath(sceneId);
            var settings = TeamForgeConnectionService.Settings;
            if (!File.Exists(path) || !(JsonUtility.FromJson<SavedScene>(File.ReadAllText(path)) is { } saved) ||
                saved.projectId != settings.ProjectId || saved.sessionId != settings.SessionId ||
                saved.hash != HashOfScene(scene)) return;
            var session = SessionOfSettings();
            if (LastShared.Session != session)
            {
                // Another Scene here still waits for the Session it was in.
                if (LastShared.SceneIds.Count != 0) return;
                LastShared.Session = session;
            }
            var shared = JsonUtility.FromJson<KeptLastShared>(saved.shared);
            if (shared == null || shared.scenes.Count != 1) return;
            var before = ComponentEdits.Kept;
            ComponentEdits.Kept = JsonUtility.FromJson<KeptEdits>(saved.edits);
            try
            {
                foreach (var old in new List<string>(KeptValuesByKey.Keys))
                    if (SplitKey(KeptValuesByKey[old].RowKey)?.Item1 == sceneId) KeptValuesByKey.Remove(old);
                RestoreKeptScene(shared.scenes[0], new List<GameObject>(), true, true);
                if (!LastShared.SceneIds.Contains(sceneId)) return;
                LastShared.FromFile.Add(sceneId);
                if (shared.deletingSceneId.Length != 0) LastShared.OwnDeletion = (shared.deletingSceneId, shared.deletingObjectId);
                var poses = TeamForgeTransformSyncService.UndecidedPoses;
                poses.AddRange(shared.undecidedPoses);
                TeamForgeTransformSyncService.UndecidedPoses = poses;

                // And from here on as if the connection had just ended.
                if (ComponentEdits.Session != session) ComponentEdits.Clear();
                ComponentEdits.Session = session;
                foreach (var old in Authoritative.SceneSnapshot(sceneId)) Authoritative.Remove(sceneId, old.ObjectId, false);
                foreach (var row in LastShared.Rows.Values)
                {
                    if (row.SceneId != sceneId) continue;
                    var key = Key(sceneId, row.ObjectId);
                    Authoritative.Upsert(row.Clone());
                    if (!TeamForgeObjectIdentity.TryResolveGameObject(row.ObjectId, out var target) || target == null || target.scene != scene) continue;
                    LocalObjectByKey[key] = target;
                    RestoreKeptEdits(key, target);
                }
            }
            finally
            {
                ComponentEdits.Kept = before;
            }
            ObserveSelectedComponents();
        }

        // The same names can be of another Session by now, whose rows say
        // nothing about what this user did.
        private static void ForgetSavedScenesOfAnotherSession(List<TeamForgeHierarchyState> states,
            TeamForgeHierarchyTombstoneRecord[] tombstones, long revision)
        {
            if (LastShared.FromFile.Count == 0) return;
            var now = new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            foreach (var state in states) now[Key(state.SceneId, state.ObjectId)] = state;
            var deleted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in tombstones)
                if (row != null) deleted.Add(Key(row.sceneId, row.objectId));
            var others = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in LastShared.Rows)
                if (LastShared.FromFile.Contains(pair.Value.SceneId) && !deleted.Contains(pair.Key) &&
                    (!now.TryGetValue(pair.Key, out var state) || state.CreatedRevision != pair.Value.CreatedRevision ||
                     state.HierarchyRevision < pair.Value.HierarchyRevision || revision < pair.Value.HierarchyRevision)) others.Add(pair.Value.SceneId);
            if (others.Count == 0) return;
            foreach (var sceneId in others) ForgetLastShared(sceneId);
            var session = ComponentEdits.Session;
            ComponentEdits.Clear();
            ComponentEdits.Session = session;
        }

        // A Host that keeps its Session has these names, places and orders in
        // Session Recovery since the connection ended. Once the Scene was closed
        // the user decides there about each, and it shows what the Session has.
        // What was changed again since then is newer than that and is merged.
        // Returns the parents whose order that is about.
        private static HashSet<string> LeaveToSessionRecovery(string sceneId, Dictionary<string, TeamForgeHierarchyState> shared,
            Dictionary<string, TeamForgeHierarchyState> rows)
        {
            var parents = new HashSet<string>(StringComparer.Ordinal);
            bool IsOfThis(TeamForgeTransformRecoveryScope scope, string scene, string id, out TeamForgeHierarchyState session, out TeamForgeHierarchyState row)
            {
                row = null;
                return shared.TryGetValue(id, out session) && rows.TryGetValue(id, out row) && scene == sceneId &&
                    scope.projectId == TeamForgeConnectionService.Settings.ProjectId?.Trim() && scope.sessionId == TeamForgeConnectionService.Settings.SessionId?.Trim();
            }
            void ShowPlaceOf(TeamForgeHierarchyState session, TeamForgeHierarchyState row)
            {
                row.Transform = session.Transform?.Clone();
                LastShared.Plan.Poses.RemoveAll(pose => pose.Shared.ObjectId == session.ObjectId);
            }
            foreach (var draft in RecoveryRenameRows())
                if (IsOfThis(draft.scope, draft.sceneId, draft.objectId, out var session, out var row) && row.Name == draft.desiredName) row.Name = session.Name;
            foreach (var draft in TeamForgeTransformSyncService.RecoveryRows())
                if (IsOfThis(draft.scope, draft.sceneId, draft.objectId, out var session, out var row) && row.ParentObjectId == session.ParentObjectId &&
                    draft.desired.ApproximatelyEquals(row.Transform)) ShowPlaceOf(session, row);
            foreach (var draft in RecoveryReparentRows())
            {
                if (!IsOfThis(draft.scope, draft.sceneId, draft.objectId, out var session, out var row) || row.ParentObjectId != draft.desired.parentObjectId) continue;
                row.ParentObjectId = session.ParentObjectId;
                ShowPlaceOf(session, row);
                parents.Add(session.ParentObjectId);
            }
            foreach (var draft in RecoverySiblingRows())
                if (IsOfThis(draft.scope, draft.sceneId, draft.objectId, out var session, out _)) parents.Add(session.ParentObjectId);
            return parents;
        }

        // The Session was in it since its file was read, so it is not only
        // what this user made of that file.
        private static bool HasJoined(string sceneId) => SessionState.GetString(JoinedScenesKey, string.Empty).Contains(sceneId);

        private static void NoteOpenScenesJoined()
        {
            for (var index = 0; index < SceneManager.sceneCount; index++)
                if (TryGetSceneId(SceneManager.GetSceneAt(index), out var sceneId) && !HasJoined(sceneId))
                    SessionState.SetString(JoinedScenesKey, SessionState.GetString(JoinedScenesKey, string.Empty) + sceneId + "\n");
        }

        private static void NoteOpenedFromFile(string sceneId)
        {
            if (HasJoined(sceneId))
                SessionState.SetString(JoinedScenesKey, SessionState.GetString(JoinedScenesKey, string.Empty).Replace(sceneId + "\n", string.Empty));
            TakeSavedScenes();
        }
    }
}
