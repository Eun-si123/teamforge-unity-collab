using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    // Shared objects that are suddenly in another Scene (#1143). Someone dragged
    // them there: the Session knows an object by its Scene, so it is shared as a
    // new one there, and the old one is deleted after that. Or someone saved the
    // Scene as another file, which teammates do not have.
    public static partial class TeamForgeHierarchySyncService
    {
        // Without a connection no scan does it. Later, what was dragged away would look deleted.
        private static void FollowObjectsDraggedOffline()
        {
            if (LastShared.SceneIds.Count != 0 && !EditorApplication.isPlaying) FollowObjectsToOtherScenes();
        }

        private static void FollowObjectsToOtherScenes()
        {
            foreach (var key in new List<string>(Held.InOtherScene.Keys))
            {
                var target = Held.InOtherScene[key];
                var parts = SplitKey(key);
                // Without a connection, the rows are only of what the Scene's file has when it was opened again.
                if (target == null || (_receivedSnapshot && !Authoritative.TryPeekByKey(key, out _)))
                {
                    Held.InOtherScene.Remove(key);
                    continue;
                }
                if (!TryGetSceneId(target.scene, out var sceneId) || sceneId != parts.Item1) continue;
                // Back again, by Undo or by hand.
                Held.InOtherScene.Remove(key);
                if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(parts.Item2)) TeamForgeHierarchyIdentityRegistry.BindLogical(parts.Item2, target);
                else if (!TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var saved) || saved != parts.Item2) continue;
                else if (TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(target, out var elsewhere)) TeamForgeHierarchyIdentityRegistry.Forget(elsewhere);
                LocalObjectByKey[key] = target;
            }

            List<KeyValuePair<string, GameObject>> moved = null;
            foreach (var pair in LocalObjectByKey)
            {
                if (pair.Value == null || !pair.Value.scene.IsValid() || !pair.Value.scene.isLoaded ||
                    (TryGetSceneId(pair.Value.scene, out var sceneId) && pair.Key.StartsWith(sceneId + "\n", StringComparison.Ordinal))) continue;
                (moved ??= new List<KeyValuePair<string, GameObject>>()).Add(pair);
            }
            if (moved == null) return;
            var renewed = new HashSet<GameObject>();
            string unshared = null;
            foreach (var pair in moved)
            {
                var parts = SplitKey(pair.Key);
                LocalObjectByKey[pair.Key] = null;
                if (!TryFindLoadedScene(parts.Item1, out _))
                {
                    TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(parts.Item2);
                    continue;
                }
                Held.InOtherScene[pair.Key] = pair.Value;
                var above = pair.Value.transform.parent;
                if (unshared == null && (above == null || !moved.Exists(other => other.Value.transform == above)) &&
                    (!TryGetSceneId(pair.Value.scene, out var sceneId) || !(AuthoritativeSceneIds.Contains(sceneId) || LastShared.SceneIds.Contains(sceneId)))) unshared = pair.Value.name;
                if (IsSharedWhereItIs(pair.Value)) continue;
                if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(parts.Item2)) TeamForgeHierarchyIdentityRegistry.Forget(parts.Item2);
                TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(pair.Value);
                renewed.Add(pair.Value);
            }
            if (renewed.Count != 0) NoteReferencesTo(renewed);
            if (unshared == null) return;
            var message = $"'{unshared}' is now in a Scene that is not shared. Your teammates keep it where it was, and everything else is still shared.";
            var korean = $"'{unshared}'을(를) 공유하지 않는 Scene으로 옮겼습니다. 팀원에게는 원래 자리에 그대로 있습니다.";
            SetStatus(message, korean);
            TeamForgeDifferences.Warn("moved out " + unshared, message, korean);
        }

        private static bool IsSharedWhereItIs(GameObject target) => TryFindSharedRow(target, out _) ||
            (TryGetSceneId(target.scene, out var sceneId) && TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var saved) &&
             Authoritative.Contains(sceneId, saved));

        // File > Save As. What is open now is the new file. For the Session this
        // Editor closed the other one, which keeps what was shared. Runs before
        // the saved identities are read again: they belong to the shared file.
        private static void LeaveSceneSavedAsAnother(Scene scene)
        {
            var sceneIds = new HashSet<string>(StringComparer.Ordinal);
            var keys = new List<string>();
            foreach (var pair in LocalObjectByKey)
            {
                if (pair.Value == null || pair.Value.scene != scene || !(SplitKey(pair.Key)?.Item1 is { } sceneId)) continue;
                sceneIds.Add(sceneId);
                keys.Add(pair.Key);
            }
            string left = null;
            foreach (var sceneId in sceneIds)
            {
                if (AssetDatabase.GUIDToAssetPath(sceneId) == scene.path) return; // An ordinary save.
                // Not one that something was just dragged here from.
                if (!TryFindLoadedScene(sceneId, out _)) left = sceneId;
            }
            if (left == null) return;
            keys.RemoveAll(key => SplitKey(key).Item1 != left);
            foreach (var key in keys)
            {
                LocalObjectByKey[key] = null;
                TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(SplitKey(key).Item2);
            }
            Held.ForgetScene(left);
            ReopenedSceneIds.Remove(left);
            if (!_wasConnected) return;
            var name = System.IO.Path.GetFileNameWithoutExtension(AssetDatabase.GUIDToAssetPath(left));
            // Its objects are not the ones teammates have there.
            if (TryGetSceneId(scene, out var savedId) && AuthoritativeSceneIds.Contains(savedId))
            {
                PauseHierarchyRecovery($"'{name}' was saved over '{scene.name}', which is also shared.", canRejoin: false);
                return;
            }
            if (_recoveryBlocked) return;
            if (savedId != null && TeamForgeNewAssets.IsNewScene(savedId, scene.path) && TeamForgeNewAssets.SceneText(savedId, scene.path) != null)
            {
                var shared = $"'{scene.name}' is a new Scene, and your teammates get it too. They still have '{name}' as it was last shared.";
                var sharedKorean = $"'{scene.name}'은(는) 새 Scene이고 팀원에게도 가요. '{name}'은(는) 팀원에게 마지막으로 공유된 그대로 있어요.";
                SetStatus(shared, sharedKorean);
                TeamForgeTeammateNews.Tell(shared, sharedKorean, false);
                return;
            }
            var message = $"'{scene.name}' is a new Scene that your teammates do not have. What you change in it stays here. " +
                $"They still have '{name}' as it was last shared; open that one to go on together.";
            var korean = $"'{scene.name}'은(는) 팀원에게 없는 새 Scene이에요. 여기서 바꾸는 것은 팀원에게 가지 않아요. " +
                $"팀원에게는 '{name}'이(가) 마지막으로 공유된 그대로 있어요. 함께 이어서 하려면 그 Scene을 열어 주세요.";
            SetStatus(message, korean);
            TeamForgeTeammateNews.Tell(message, korean);
        }

        private static void NoteNewScene(Scene scene)
        {
            if (!_wasConnected || _recoveryBlocked || !scene.IsValid() || !TryGetSceneId(scene, out var sceneId) ||
                AuthoritativeSceneIds.Contains(sceneId) || !TeamForgeNewAssets.IsNewScene(sceneId, scene.path)) return;
            _newSceneSaved = true;
            _scanScheduled = true;
        }

        // Its objects are shared only as teammates can open them.
        private static bool TryReadNewScene(Scene scene, string sceneId, out string text)
        {
            text = TeamForgeNewAssets.SceneText(sceneId, scene.path);
            if (text == null)
            {
                TeamForgeAssetEditService.Notice(sceneId, $"'{scene.name}' is not shared: only a Scene of moderate size can be during a Session. " +
                    "Teammates get it with the next Project Baseline.",
                    $"Scene '{scene.name}'은(는) 공유되지 않습니다. Session 중에는 너무 크지 않은 Scene만 공유할 수 있습니다. Host가 Project를 다시 올리면 전달됩니다.");
                return false;
            }
            if (!(TeamForgeNewAssets.MissingIn(text) is { } missing))
            {
                TeamForgeDifferences.Remove(sceneId);
                return true;
            }
            _newSceneWaits = true;
            TeamForgeAssetEditService.Notice("scene " + sceneId + missing, $"'{scene.name}' is not shared yet: it uses '{missing}', which teammates do not have.",
                $"Scene '{scene.name}'은(는) 아직 공유되지 않았습니다. 팀원에게 없는 '{missing}'을(를) 씁니다.", sceneId);
            return false;
        }
    }
}
