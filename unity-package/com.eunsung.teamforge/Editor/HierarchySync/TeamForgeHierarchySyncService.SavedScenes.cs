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
        private const string RunKey = "TeamForge.SavedScenes.Run";

        // Not nested deeper than what Unity writes, so each part is a text of its own.
        [Serializable]
        private sealed class SavedScene
        {
            // Of the Scene file these are about.
            public string hash;
            public string projectId;
            public string sessionId;
            public string session;
            public string shared;
            public string edits;
            // Not everything in the file was shared when it was saved.
            public bool unsent;
            // Rows whose object was in another Scene by then, and in which run of Unity.
            public List<string> inOtherScene = new List<string>();
            public string run;
        }

        // Until Unity has opened the Scene it starts with.
        private static bool _looksForSavedScenes = true;

        private static string SavedScenePath(string sceneId) => SavedScenesFolder + "/" + sceneId + ".json";

        private static string HashOfScene(Scene scene)
        {
            using (var file = File.OpenRead(scene.path))
            using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(file));
        }

        // Unity gives a new object the identity of one that was deleted. In the file it is that
        // object from now on, and for teammates still the other one.
        private static void NoteReusedIdentities(Scene scene)
        {
            if (TryGetSceneId(scene, out var sceneId))
                TeamForgeSavedIdentityOwners.NoteReused(scene, id => Authoritative.Contains(sceneId, id) || LastShared.Rows.ContainsKey(Key(sceneId, id)));
        }

        private static void NoteReusedIdentities(KeptScene kept)
        {
            var shared = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in kept.rows) shared.Add(row.shared.objectId);
            for (var index = 0; index < kept.fileIds.Count; index++)
                if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(kept.ids[index]) && shared.Contains(kept.fileIds[index]))
                    TeamForgeSavedIdentityOwners.NoteReused(kept.fileIds[index]);
        }

        private static void KeepSavedScene(Scene scene)
        {
            // With changes it is a copy that was saved, or something changed right after.
            if (IsPlayScene || scene.isDirty || !TryGetSceneId(scene, out var sceneId)) return;
            WriteSavedScene(sceneId, scene, () => CaptureSavedScene(sceneId, scene));
        }

        private static void WriteSavedScene(string sceneId, Scene scene, Func<SavedScene> capture)
        {
            var path = SavedScenePath(sceneId);
            try
            {
                if (capture() is { } saved)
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

        private static readonly HashSet<string> SavedToNote = new HashSet<string>(StringComparer.Ordinal);
        private static double _noteSavedAt;

        // What was still on its way when a Scene was saved, or when it joined, is shared once there
        // is nothing more to send. Then its file is as everyone has it.
        private static void TickSavedScenes()
        {
            if (SavedToNote.Count == 0 || EditorApplication.timeSinceStartup < _noteSavedAt) return;
            _noteSavedAt = EditorApplication.timeSinceStartup + 0.5;
            if (!_receivedSnapshot || _recoveryBlocked || IsPlayScene || _scanScheduled || _pendingOperation != null || PendingSeeds.Count != 0 ||
                ReopenedSceneIds.Count != 0 || HasUnsentComponents) return;
            foreach (var sceneId in new List<string>(SavedToNote))
            {
                if (Held.HasUnsent(sceneId)) continue;
                SavedToNote.Remove(sceneId);
                if (!TryFindLoadedScene(sceneId, out var scene)) continue;
                if (scene.isDirty) NoteSentWork(scene);
                else KeepSavedScene(scene);
            }
        }

        private static bool HasUnsentComponents =>
            ComponentEdits.InFlight.Count != 0 || ComponentEdits.Tracker.Changed.Count != 0 || ComponentEdits.StructureChanged.Count != 0;

        // With what teammates did since, the Scene shows more than its file. What the file has was
        // sent all the same, and would otherwise be sent again each time it is opened.
        private static void NoteSentWork(Scene scene)
        {
            // One that was just opened, or that waits for something else, does not show yet what was shared.
            if (!_receivedSnapshot || _recoveryBlocked || PlayEdits.Count != 0 || IsPlayScene || HasUnsentComponents ||
                !TryGetSceneId(scene, out var sceneId) || ReopenedSceneIds.Contains(sceneId) ||
                !(TryReadSavedScene(sceneId, scene) is { unsent: true } saved) || !(CaptureSavedScene(sceneId, scene) is { unsent: false } now)) return;
            if (scene.isDirty) (saved.unsent, saved.edits, saved.inOtherScene) = (false, now.edits, now.inOtherScene);
            else saved = now;
            WriteSavedScene(sceneId, scene, () => saved);
        }

        // Whether the Scene shows other objects than the rows, or shows them in another way.
        private static bool DiffersFromRows(KeptScene kept, List<GameObject> objects)
        {
            var idOf = new Dictionary<GameObject, string>();
            for (var index = 0; index < objects.Count; index++)
                if (kept.ids[index].Length != 0) idOf[objects[index]] = kept.ids[index];
            var orders = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var rows = new List<TeamForgeHierarchyState>();
            for (var index = 0; index < objects.Count; index++)
            {
                var target = objects[index];
                if (!LastShared.Rows.TryGetValue(Key(kept.sceneId, kept.ids[index]), out var row))
                {
                    // What no file has is of no matter here.
                    if (index < kept.saved) return true;
                    continue;
                }
                rows.Add(row);
                if (row.Name != NameOf(target) ||
                    (!string.IsNullOrEmpty(row.ActiveState) && row.ActiveState != TeamForgeHierarchyState.ActiveStateOf(target)) ||
                    (row.TracksObjectSettings &&
                        (row.Tag != target.tag || row.Layer != target.layer || row.StaticFlags != TeamForgeHierarchyState.StaticFlagsOf(target))) ||
                    (OwnPose(target, row) is { } pose && SharedPoseFor(row, target) is { } shared && !pose.ApproximatelyEquals(shared))) return true;
                var parent = target.transform.parent;
                var parentId = parent == null || !idOf.TryGetValue(parent.gameObject, out var known) ? string.Empty : known;
                if (!orders.TryGetValue(parentId, out var ids)) orders.Add(parentId, ids = new List<string>());
                ids.Add(row.ObjectId);
            }
            if (rows.Count != kept.rows.Count) return true;
            foreach (var order in SiblingOrders(rows))
                if (!orders.TryGetValue(order.Key, out var ids) || string.Join("\n", ids) != string.Join("\n", order.Value)) return true;
            return false;
        }

        // Null when nothing is known of what the Session has.
        private static SavedScene CaptureSavedScene(string sceneId, Scene scene)
        {
            if (_receivedSnapshot)
            {
                LastShared.Clear();
                NoteLastShared();
            }
            try
            {
                if (!LastShared.SceneIds.Contains(sceneId) || !(CaptureKeptScene(sceneId, scene, 0, out var objects) is { } kept)) return null;
                for (var index = 0; index < kept.saved; index++)
                {
                    kept.fileIds.Add(TeamForgeObjectIdentity.TryGetFileObjectId(objects[index], out var fileId) ? fileId : string.Empty);
                    if (HasPrefabDefinedPlacement(objects[index])) kept.parts.Add(index);
                }
                var shared = new KeptLastShared();
                shared.scenes.Add(kept);
                shared.undecidedPoses = TeamForgeTransformSyncService.UndecidedPoses.FindAll(key => key.Contains(sceneId));
                if (LastShared.OwnDeletion is { } own && own.SceneId == sceneId) (shared.deletingSceneId, shared.deletingObjectId) = own;
                foreach (var key in LastShared.OwnCreation)
                    if (key.StartsWith(sceneId + "\n", StringComparison.Ordinal)) shared.creating.Add(key);
                foreach (var edit in LastShared.OwnEdits.Values)
                    if (edit.sceneId == sceneId) shared.changing.Add(edit);
                var edits = new KeptEdits { session = ComponentEdits.Session };
                if (ComponentEdits.Session.Length != 0)
                {
                    KeepComponents(edits, scene);
                    foreach (var pair in LocalObjectByKey)
                        if (pair.Value != null && pair.Value.scene == scene) KeepObject(edits, pair.Key, pair.Value);
                }
                var inOtherScene = Held.InOtherSceneFrom(sceneId);
                return new SavedScene
                {
                    unsent = inOtherScene.Count != 0 || DiffersFromRows(kept, objects) || Held.HasUnsent(sceneId) || edits.rows.Count != 0 || edits.components.Exists(entry => entry.isChanged) ||
                        edits.structures.Exists(entry => !ComponentEdits.Refused.ContainsKey(entry.key)),
                    inOtherScene = inOtherScene,
                    run = RunOfUnity(),
                    hash = HashOfScene(scene),
                    projectId = TeamForgeConnectionService.Settings.ProjectId,
                    sessionId = TeamForgeConnectionService.Settings.SessionId,
                    session = LastShared.Session,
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

        private static string RunOfUnity()
        {
            var run = SessionState.GetString(RunKey, string.Empty);
            if (run.Length == 0) SessionState.SetString(RunKey, run = Guid.NewGuid().ToString("N"));
            return run;
        }

        private static SavedScene ReadSavedScene(string sceneId, Scene scene)
        {
            var path = SavedScenePath(sceneId);
            var settings = TeamForgeConnectionService.Settings;
            return File.Exists(path) && JsonUtility.FromJson<SavedScene>(File.ReadAllText(path)) is { } saved &&
                saved.projectId == settings.ProjectId && saved.sessionId == settings.SessionId &&
                saved.hash == HashOfScene(scene) ? saved : null;
        }

        private static SavedScene TryReadSavedScene(string sceneId, Scene scene)
        {
            try
            {
                return ReadSavedScene(sceneId, scene);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is ArgumentException)
            {
                return null;
            }
        }

        // A Scene that was opened again while connected.
        private static bool HasUnsentWorkInFile(Scene scene, string sceneId) =>
            Held.InOtherSceneFrom(sceneId).Count != 0 || TryReadSavedScene(sceneId, scene)?.unsent == true;

        // Its file has work that is not shared yet, or differs in a way that the
        // shared state cannot just be put over. Joining again merges both, as it
        // does for a Scene that was opened without a connection. Of a file that
        // nothing is known of, everything that the Session has is older.
        private static bool RejoinsWithFile(Scene scene, string sceneId)
        {
            if (scene.isDirty && TryReadSavedScene(sceneId, scene) == null) return false;
            TeamForgeConnectionService.Reconnect($"'{scene.name}' has other objects than the shared Scene. They are brought together.");
            return true;
        }

        // The connection ended before these were brought up to the shared state, so what is in them
        // is what their files say. Before the user goes on in them.
        private static void TakeReopenedScenes(List<string> sceneIds)
        {
            if (sceneIds.Count == 0) return;
            foreach (var sceneId in sceneIds) ForgetJoined(sceneId);
            TakeSavedScenes();
            foreach (var sceneId in sceneIds)
            {
                if (LastShared.SceneIds.Contains(sceneId) || !TryFindLoadedScene(sceneId, out var scene) || scene.isDirty) continue;
                LastShared.SceneIds.Add(sceneId);
                LastShared.Unrecorded.Add(sceneId);
                foreach (var key in Held.InOtherSceneFrom(sceneId))
                    if (Authoritative.TryPeekByKey(key, out var row)) LastShared.Rows[key] = row.Clone();
            }
        }

        // The file is as everyone has the Scene, which it says by itself only now.
        private static void KeepSavedSceneAsJoined(Scene scene)
        {
            if (!TryGetSceneId(scene, out var sceneId)) return;
            if (!scene.isDirty && TryReadSavedScene(sceneId, scene) == null) KeepSavedScene(scene);
            SavedToNote.Add(sceneId);
        }

        private static void TakeSavedScene(string sceneId, Scene scene)
        {
            if (!(ReadSavedScene(sceneId, scene) is { } saved)) return;
            var session = _wasConnected || string.IsNullOrEmpty(saved.session) ? SessionOfSettings() : saved.session;
            if (!TeamForgeConnectionService.IsSameSession(LastShared.Session, session))
            {
                // Another Scene here still waits for the Session it was in.
                if (LastShared.SceneIds.Count != 0) return;
                LastShared.Session = session;
            }
            var shared = JsonUtility.FromJson<KeptLastShared>(saved.shared);
            if (shared == null || shared.scenes.Count != 1) return;
            NoteReusedIdentities(shared.scenes[0]);
            var before = ComponentEdits.Kept;
            ComponentEdits.Kept = JsonUtility.FromJson<KeptEdits>(saved.edits);
            try
            {
                foreach (var old in new List<string>(KeptValuesByKey.Keys))
                    if (SplitKey(KeptValuesByKey[old].RowKey)?.Item1 == sceneId) KeptValuesByKey.Remove(old);
                RestoreKeptScene(shared.scenes[0], new List<GameObject>(), true, true);
                if (!LastShared.SceneIds.Contains(sceneId)) return;
                LastShared.FromFile.Add(sceneId);
                // Perhaps Unity was closed without saving where they were dragged to. What can be
                // made again is kept as teammates have it.
                if (saved.run != RunOfUnity())
                    foreach (var key in saved.inOtherScene)
                        if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(SplitKey(key).Item2)) LastShared.Rows.Remove(key);
                if (shared.deletingSceneId.Length != 0) LastShared.OwnDeletion = (shared.deletingSceneId, shared.deletingObjectId);
                LastShared.OwnCreation.UnionWith(shared.creating);
                foreach (var edit in shared.changing) LastShared.OwnEdits[Key(edit.sceneId, edit.objectId)] = edit;
                var poses = TeamForgeTransformSyncService.UndecidedPoses;
                poses.AddRange(shared.undecidedPoses);
                TeamForgeTransformSyncService.UndecidedPoses = poses;

                GoOnWithoutConnection(sceneId, scene);
            }
            finally
            {
                ComponentEdits.Kept = before;
            }
            ObserveSelectedComponents();
        }

        // From here on as if the connection had just ended.
        private static void GoOnWithoutConnection(string sceneId, Scene scene)
        {
            if (!TeamForgeConnectionService.IsSameSession(ComponentEdits.Session, LastShared.Session)) ComponentEdits.Clear();
            ComponentEdits.Session = LastShared.Session;
            foreach (var old in Authoritative.SceneSnapshot(sceneId)) Authoritative.Remove(sceneId, old.ObjectId, false);
            foreach (var row in LastShared.Rows.Values)
            {
                if (row.SceneId != sceneId) continue;
                var key = Key(sceneId, row.ObjectId);
                Authoritative.Upsert(row.Clone());
                if (!TeamForgeObjectIdentity.TryResolveGameObject(row.ObjectId, out var target) || target == null || target.scene != scene) continue;
                LocalObjectByKey[key] = target;
                RestoreKeptEdits(key, target);
                // What is added or removed from here on is an edit, also before there is a connection.
                if (ComponentEdits.Structure.IsRecorded(key, target) || ComponentEdits.StructureChanged.Contains(target)) continue;
                if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(row.ObjectId)) RecordAsInRow(key, row, target);
                else ComponentEdits.Structure.Record(key, target);
            }
        }

        // The same names can be of another Session by now, whose rows say
        // nothing about what this user did.
        private static void ForgetSavedScenesOfAnotherSession(List<TeamForgeHierarchyState> states,
            TeamForgeHierarchyTombstoneRecord[] tombstones, long revision)
        {
            // Of an earlier Session with this name, which had come further.
            foreach (var row in LastShared.Rows.Values)
                if (row.HierarchyRevision > revision)
                {
                    TeamForgeSavedIdentityOwners.ForgetReused();
                    break;
                }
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
            TeamForgeSavedIdentityOwners.ForgetReused();
            foreach (var sceneId in others) ForgetLastShared(sceneId);
            var session = ComponentEdits.Session;
            ComponentEdits.Clear();
            ComponentEdits.Session = session;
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

        private static void ForgetJoined(string sceneId)
        {
            if (HasJoined(sceneId))
                SessionState.SetString(JoinedScenesKey, SessionState.GetString(JoinedScenesKey, string.Empty).Replace(sceneId + "\n", string.Empty));
        }

        private static void NoteOpenedFromFile(string sceneId)
        {
            ForgetJoined(sceneId);
            TakeSavedScenes();
        }
    }
}
