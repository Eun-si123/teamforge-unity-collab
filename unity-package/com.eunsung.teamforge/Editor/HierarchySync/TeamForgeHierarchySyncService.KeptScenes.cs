using System;
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // What this Editor and the Session last agreed on, kept while scripts
    // compile and while Play Mode runs (#1143). Compiling forgets everything
    // here but leaves the Scene; Play Mode replaces the Scene's objects and
    // puts new ones back, exactly as they were before it. Afterwards the first
    // snapshot is merged as after a short drop.
    public static partial class TeamForgeHierarchySyncService
    {
        private const string KeptScenesKey = "TeamForge.LastShared.Kept";

        // Its state, cleared as one.
        private static class KeptScenes
        {
            // Not back in LastShared yet.
            internal static KeptLastShared Kept;
            // The rest of what was known here is gone too.
            internal static bool Compiled;
            // The connection can outlive Play Mode, but not everything that
            // happened meanwhile can be put into the Scene that comes back.
            // Joining again merges it, as it does after compiling.
            internal static bool RejoinsAfterPlay;
            // Made without a connection, on objects that Play Mode replaces.
            internal static KeptEdits EditsBeforePlay;
        }

        // The open Scene is, or is about to be, the one that Play Mode throws away.
        private static bool IsPlayScene => EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode;

        [Serializable]
        private sealed class KeptLastShared
        {
            public string session = string.Empty;
            public List<string> deleting = new List<string>();
            // Made here, and nobody answered yet.
            public List<string> creating = new List<string>();
            public List<HierarchyOperationMessage> changing = new List<HierarchyOperationMessage>();
            public List<string> undecidedPoses = new List<string>();
            public List<TeamForgeTransformSyncService.UnansweredPose> unansweredPoses = new List<TeamForgeTransformSyncService.UnansweredPose>();
            public List<KeptScene> scenes = new List<KeptScene>();
            public List<KeptElsewhere> elsewhere = new List<KeptElsewhere>();
        }

        [Serializable]
        private sealed class KeptScene
        {
            public string sceneId;
            public bool isUnrecorded;
            public bool isAsInFile;
            // Of the Scene's objects: where they start in the list that Unity
            // keeps, and how many of them a Scene file would have.
            public int first;
            public int saved;
            public string structure;
            // By object. An identity from the Session is nowhere in the Scene.
            public List<string> ids = new List<string>();
            public List<int> broughtBack = new List<int>();
            // Only for a Scene that was saved: what its file calls each object, and which ones a
            // Prefab puts there. A Prefab that changes since gives the same file other objects.
            public List<string> fileIds = new List<string>();
            public List<int> parts = new List<int>();
            public List<KeptSharedRow> rows = new List<KeptSharedRow>();
        }

        [Serializable]
        private sealed class KeptSharedRow
        {
            public TeamForgeHierarchyObjectRecord shared;
            // What PrefabLinks knew, to notice a Prefab made just before.
            public bool hasLink;
            public string link;
            // A teammate changed it, or made it, while it or its parent was gone here.
            public bool isMissed;
            public bool wasNeverHere;
        }

        // Dragged to another Scene that is not shared. Teammates keep it, so it
        // must not count as deleted.
        [Serializable]
        private sealed class KeptElsewhere
        {
            public string key;
            public int reference;
            // Its place, for after Play Mode.
            public int scene;
            public int index;
            public string name;
        }

        private static void InitializeKeptScenes()
        {
            AssemblyReloadEvents.beforeAssemblyReload += KeepScenesForReload;
            AssemblyReloadEvents.afterAssemblyReload += RestoreKeptScenes;
            EditorApplication.playModeStateChanged += KeepScenesForPlayMode;
            LoadKeptScenes();
        }

        private static void LoadKeptScenes()
        {
            var kept = SessionState.GetString(KeptScenesKey, string.Empty);
            SessionState.EraseString(KeptScenesKey);
            if (kept.Length == 0) return;
            KeptScenes.Kept = JsonUtility.FromJson<KeptLastShared>(kept);
            KeptScenes.Compiled = true;
        }

        private static void KeepScenesForReload()
        {
            // Entering Play Mode, or in it: what was kept before it still holds.
            if (!EditorApplication.isPlayingOrWillChangePlaymode)
            {
                RestoreKeptScenes();
                KeptScenes.Kept = CaptureKeptScenes();
            }
            if (KeptScenes.Kept != null) SessionState.SetString(KeptScenesKey, JsonUtility.ToJson(KeptScenes.Kept));
            else SessionState.EraseString(KeptScenesKey);
        }

        private static void KeepScenesForPlayMode(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode)
            {
                TeamForgeSavedIdentityOwners.LeaveEditMode(() =>
                {
                    NoteReferencesToRenewed();
                    KeptScenes.EditsBeforePlay = !_wasConnected && ComponentEdits.Session.Length != 0 ? CaptureEdits() : null;
                    KeptScenes.Kept = CaptureKeptScenes();
                });
                // An object that no file has is another one afterwards, and
                // only its place tells whose identity it had.
                KeptScenes.RejoinsAfterPlay = KeptScenes.Kept != null && KeptScenes.Kept.scenes.Exists(scene =>
                    TryFindLoadedScene(scene.sceneId, out var open) && open.isDirty && scene.ids.Exists(TeamForgeHierarchyIdentityRegistry.IsLogicalId));
            }
            else if (state == PlayModeStateChange.EnteredEditMode) RestoreKeptScenes();
        }

        private static void RejoinAfterPlay()
        {
            if (!KeptScenes.RejoinsAfterPlay) return;
            TeamForgeConnectionService.Reconnect("Play Mode ended. The shared Scene is brought up to date.");
            KeptScenes.RejoinsAfterPlay = false;
        }

        private static KeptLastShared CaptureKeptScenes()
        {
            if (_receivedSnapshot)
            {
                LastShared.Clear();
                NoteLastShared();
            }
            else FollowObjectsDraggedOffline();
            var kept = new KeptLastShared { session = LastShared.Session, undecidedPoses = TeamForgeTransformSyncService.UndecidedPoses,
                unansweredPoses = TeamForgeTransformSyncService.UnansweredPoses };
            kept.deleting.AddRange(LastShared.OwnDeletions);
            kept.creating.AddRange(LastShared.OwnCreation);
            kept.changing.AddRange(LastShared.OwnEdits.Values);
            var references = new List<GameObject>();
            foreach (var sceneId in LastShared.SceneIds)
            {
                if (!TryFindLoadedScene(sceneId, out var scene) || !(CaptureKeptScene(sceneId, scene, references.Count, out var objects) is { } entry)) continue;
                kept.scenes.Add(entry);
                references.AddRange(objects);
            }
            foreach (var pair in Held.InOtherScene)
            {
                if (pair.Value == null) continue;
                var at = 0;
                while (at < SceneManager.sceneCount && SceneManager.GetSceneAt(at) != pair.Value.scene) at++;
                kept.elsewhere.Add(new KeptElsewhere { key = pair.Key, reference = references.Count, scene = at, name = pair.Value.name,
                    index = ObjectsOf(pair.Value.scene, out _).IndexOf(pair.Value) });
                references.Add(pair.Value);
            }
            // It is about these objects, and not about those of Play Mode.
            LastShared.Clear();
            TeamForgeKeptObjects.instance.Objects = references;
            return kept.scenes.Count == 0 ? null : kept;
        }

        private static KeptScene CaptureKeptScene(string sceneId, Scene scene, int first, out List<GameObject> objects)
        {
            objects = ObjectsOf(scene, out var saved);
            var entry = new KeptScene { sceneId = sceneId, isUnrecorded = LastShared.Unrecorded.Contains(sceneId),
                isAsInFile = LastShared.AsInFile.Contains(sceneId), first = first, saved = saved, structure = StructureOf(objects, saved) };
            for (var index = 0; index < objects.Count; index++)
            {
                entry.ids.Add(LastSharedIdOf(sceneId, objects[index]));
                if (LastShared.BroughtBack.Contains(objects[index])) entry.broughtBack.Add(index);
            }
            return TryKeepRows(entry, scene, objects) ? entry : null;
        }

        private static bool TryKeepRows(KeptScene kept, Scene scene, List<GameObject> objects)
        {
            var known = new HashSet<string>(kept.ids, StringComparer.Ordinal);
            foreach (var row in LastShared.Rows.Values)
            {
                if (row.SceneId != kept.sceneId) continue;
                var key = Key(row.SceneId, row.ObjectId);
                // A row without an object counts as deleted here, so this one
                // must not lose its object. One that was unpacked has another ID in
                // the file and is a new object.
                if (!known.Contains(row.ObjectId) && LocalObjectByKey.TryGetValue(key, out var target) && target != null && target.scene == scene &&
                    (TeamForgeHierarchyIdentityRegistry.IsLogicalId(row.ObjectId) ||
                     !TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var savedId) || savedId == row.ObjectId))
                {
                    var index = objects.IndexOf(target);
                    if (index < 0 || kept.ids[index].Length != 0)
                    {
                        TeamForgeDiagnostics.Warning($"What was shared of '{scene.name}' could not be kept: '{target.name}' is two shared objects.");
                        return false;
                    }
                    kept.ids[index] = row.ObjectId;
                }
                var hasLink = PrefabLinks.ByKey.TryGetValue(key, out var link);
                kept.rows.Add(new KeptSharedRow { shared = row.ToRecord(), hasLink = hasLink, link = link ?? string.Empty,
                    isMissed = Held.Missed.TryGetValue(key, out var wasNeverHere), wasNeverHere = wasNeverHere });
            }
            return true;
        }

        // As the first snapshot will look for it.
        private static string LastSharedIdOf(string sceneId, GameObject target)
        {
            var isLogical = TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(target, out var logicalId);
            if (isLogical && LastShared.Rows.ContainsKey(Key(sceneId, logicalId))) return logicalId;
            if (TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var savedId) && LastShared.Rows.ContainsKey(Key(sceneId, savedId))) return savedId;
            // Perhaps shared already, if only the answer is missing.
            return isLogical ? logicalId : string.Empty;
        }

        // Every parent before its children, and last what no Scene file has.
        private static List<GameObject> ObjectsOf(Scene scene, out int saved)
        {
            var objects = new List<GameObject>();
            var unsaved = new List<GameObject>();
            void Visit(Transform node, bool isSaved)
            {
                isSaved &= (node.gameObject.hideFlags & HideFlags.DontSaveInEditor) == 0;
                (isSaved ? objects : unsaved).Add(node.gameObject);
                foreach (Transform child in node) Visit(child, isSaved);
            }
            foreach (var root in scene.GetRootGameObjects()) Visit(root.transform, true);
            saved = objects.Count;
            objects.AddRange(unsaved);
            return objects;
        }

        private static string StructureOf(List<GameObject> objects, int saved)
        {
            var text = new StringBuilder();
            for (var index = 0; index < saved; index++)
            {
                var depth = 0;
                for (var above = objects[index].transform.parent; above != null; above = above.parent) depth++;
                text.Append(depth).Append(':').Append(objects[index].name.Length).Append(':').Append(objects[index].name);
            }
            return TeamForgeNewAssets.HashOf(text.ToString());
        }

        private static void RestoreKeptScenes()
        {
            if (!(KeptScenes.Kept is { } kept) || EditorApplication.isPlayingOrWillChangePlaymode) return;
            var references = TeamForgeKeptObjects.instance.Objects;
            TeamForgeKeptObjects.instance.Objects = new List<GameObject>();
            KeptScenes.Kept = null;
            var compiled = KeptScenes.Compiled;
            KeptScenes.Compiled = false;
            // A connection that is still there, or was made while playing, goes
            // on by itself.
            if (_receivedSnapshot || (LastShared.Session.Length != 0 && !TeamForgeConnectionService.IsSameSession(LastShared.Session, kept.session))) return;
            foreach (var entry in kept.elsewhere)
                if (FindElsewhere(entry, references) is { } target) Held.InOtherScene[entry.key] = target;
            LastShared.Clear();
            LastShared.Session = kept.session;
            foreach (var scene in kept.scenes)
            {
                RestoreKeptScene(scene, references, compiled);
                if (!LastShared.SceneIds.Contains(scene.sceneId) && TryFindLoadedScene(scene.sceneId, out var open))
                    TeamForgeDiagnostics.Warning($"What was shared of '{open.name}' could not be brought back after {(compiled ? "compiling" : "Play Mode")}.");
            }
            LastShared.OwnDeletions.UnionWith(kept.deleting.FindAll(key => LastShared.SceneIds.Contains(SplitKey(key).Item1)));
            LastShared.OwnCreation.UnionWith(kept.creating);
            foreach (var edit in kept.changing) LastShared.OwnEdits[Key(edit.sceneId, edit.objectId)] = edit;
            if (compiled)
            {
                TeamForgeTransformSyncService.UndecidedPoses = kept.undecidedPoses;
                TeamForgeTransformSyncService.RestoreUnanswered(kept.unansweredPoses);
            }
            else
            {
                if (KeptScenes.EditsBeforePlay == null) return;
                var session = ComponentEdits.Session;
                ComponentEdits.Clear();
                ComponentEdits.Session = session;
                ComponentEdits.Kept = KeptScenes.EditsBeforePlay;
            }
            KeptScenes.EditsBeforePlay = null;
            // What the user does before there is a connection again is an edit too.
            if (_wasConnected) return;
            foreach (var sceneId in new List<string>(LastShared.SceneIds))
            {
                if (!TryFindLoadedScene(sceneId, out var scene)) continue;
                GoOnWithoutConnection(sceneId, scene);
                ComponentEdits.Kept?.Forget(sceneId);
            }
            ObserveSelectedComponents();
        }

        private static GameObject FindElsewhere(KeptElsewhere kept, List<GameObject> references)
        {
            if (kept.reference < references.Count && references[kept.reference] != null) return references[kept.reference];
            if (kept.scene >= SceneManager.sceneCount || !SceneManager.GetSceneAt(kept.scene).isLoaded) return null;
            var objects = ObjectsOf(SceneManager.GetSceneAt(kept.scene), out _);
            return kept.index >= 0 && kept.index < objects.Count && objects[kept.index].name == kept.name ? objects[kept.index] : null;
        }

        // All or nothing: an object that is not found again would look deleted.
        // `isOlder` is what was written down for a file, and more can have been shared since.
        private static void RestoreKeptScene(KeptScene kept, List<GameObject> references, bool compiled, bool isOlder = false)
        {
            if (!TryFindLoadedScene(kept.sceneId, out var scene)) return;
            var rows = new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
            foreach (var row in kept.rows)
            {
                if (!TeamForgeHierarchyState.TryFromRecord(row.shared, out var state, out _)) return;
                rows.Add(state.ObjectId, state);
            }
            bool HasAll(List<GameObject> found)
            {
                for (var index = 0; index < kept.ids.Count; index++)
                    if (rows.ContainsKey(kept.ids[index]) &&
                        (index >= found.Count || found[index] == null || found[index].scene != scene)) return false;
                return true;
            }
            var targets = kept.first + kept.ids.Count <= references.Count
                ? references.GetRange(kept.first, kept.ids.Count) : new List<GameObject>();
            if (!HasAll(targets))
            {
                // After Play Mode these are other objects, in the same places.
                targets = ObjectsOf(scene, out var saved);
                targets.RemoveRange(saved, targets.Count - saved);
                if ((saved != kept.saved || StructureOf(targets, saved) != kept.structure || !HasAll(targets)) &&
                    !TryFindByFileId(kept, rows, ref targets)) return;
            }

            // Unity can have given one of two with the same number another one meanwhile.
            if (!isOlder)
                for (var index = 0; index < targets.Count; index++)
                    if (targets[index] != null && kept.ids[index].Length != 0 && !TeamForgeHierarchyIdentityRegistry.IsLogicalId(kept.ids[index]))
                        TeamForgeSavedIdentityOwners.Rebind(targets[index], kept.ids[index]);

            var isComplete = true;
            for (var index = 0; index < targets.Count; index++)
            {
                var id = kept.ids[index];
                if (id.Length == 0 || targets[index] == null ||
                    (isOlder && !rows.ContainsKey(id) && TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(targets[index], out _))) continue;
                var isBack = TeamForgeHierarchyIdentityRegistry.IsLogicalId(id)
                    ? TeamForgeHierarchyIdentityRegistry.BindAgain(id, targets[index])
                    : TeamForgeObjectIdentity.TryGetGlobalObjectId(targets[index], out var savedId) && savedId == id;
                isComplete &= isBack || !rows.ContainsKey(id);
            }
            if (!isComplete) return;

            LastShared.SceneIds.Add(kept.sceneId);
            if (kept.isUnrecorded) LastShared.Unrecorded.Add(kept.sceneId);
            if (kept.isAsInFile) LastShared.AsInFile.Add(kept.sceneId);
            foreach (var state in rows.Values) LastShared.Rows[Key(state.SceneId, state.ObjectId)] = state;
            foreach (var row in kept.rows)
            {
                var key = Key(row.shared.sceneId, row.shared.objectId);
                if (row.hasLink) PrefabLinks.ByKey[key] = row.link;
                if (row.isMissed) Held.Missed[key] = row.wasNeverHere;
            }
            foreach (var index in kept.broughtBack)
                if (index < targets.Count && targets[index] != null) LastShared.BroughtBack.Add(targets[index]);
            if (!compiled) return;
            for (var index = 0; index < targets.Count; index++)
                if (targets[index] != null && rows.TryGetValue(kept.ids[index], out var shared)) RememberKeptValues(shared, targets[index]);
        }

        // Leaves out of `rows` what a Prefab does not put there any more: nobody deleted that.
        private static bool TryFindByFileId(KeptScene kept, Dictionary<string, TeamForgeHierarchyState> rows, ref List<GameObject> targets)
        {
            if (kept.fileIds.Count == 0) return false;
            var byId = new Dictionary<string, GameObject>(StringComparer.Ordinal);
            foreach (var target in targets)
                if (TeamForgeObjectIdentity.TryGetFileObjectId(target, out var id)) byId[id] = target;
            var found = new List<GameObject>();
            for (var index = 0; index < kept.ids.Count; index++)
            {
                byId.TryGetValue(index < kept.fileIds.Count ? kept.fileIds[index] : string.Empty, out var target);
                found.Add(target);
                if (target != null || !rows.ContainsKey(kept.ids[index])) continue;
                if (!kept.parts.Contains(index)) return false;
                rows.Remove(kept.ids[index]);
            }
            targets = found;
            return true;
        }

        // Values other than the shared ones that were not written down as an
        // edit before compiling: they were kept here for another reason, such
        // as an asset that is missing.
        private static void RememberKeptValues(TeamForgeHierarchyState shared, GameObject target)
        {
            var key = Key(shared.SceneId, shared.ObjectId);
            foreach (var kind in UnsentValueKinds(shared, target))
            {
                var type = ComponentValueTypeOf(kind);
                if (RowBeforeReload(key, type) == null)
                    KeepValues(type, shared, type.Read(target), awaitsAsset: type.OnRow(shared)?.FirstMissing() != null);
            }
        }
    }
}
