using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // What Unity does with the numbers of Prefab instances.
    public sealed class TeamForgeIdProbeTests
    {
        private static string Short(GlobalObjectId id) => $"{id.identifierType}:{id.targetObjectId % 100000}:{id.targetPrefabId}";
        private static string Handle(GameObject target) => PrefabUtility.GetPrefabInstanceHandle(target) is { } handle && handle != null ? handle.GetEntityId().ToString() : "none";
        private static string Of(GameObject target) => target == null ? "gone"
            : string.Join(" ", target.GetComponentsInChildren<Transform>(true).Select(item => $"{item.name}[{item.gameObject.GetEntityId()} {Short(GlobalObjectId.GetGlobalObjectIdSlow(item.gameObject))} handle {Handle(item.gameObject)}]"));

        [UnityTest, Category("Trial")]
        public IEnumerator Probe([Values("tombstone", "undo", "unpack")] string how, [Values] bool isSaved, [Values] bool isAskedBefore)
        {
            var folder = "Assets/__IdProbe" + Guid.NewGuid().ToString("N").Substring(0, 6);
            AssetDatabase.CreateFolder("Assets", folder.Substring(7));
            var home = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var made = new GameObject("Tower");
            new GameObject("Base").transform.SetParent(made.transform, false);
            var asset = PrefabUtility.SaveAsPrefabAsset(made, folder + "/Tower.prefab");
            UnityEngine.Object.DestroyImmediate(made);
            EditorSceneManager.SaveScene(home, folder + "/Home.unity");
            var first = (GameObject)PrefabUtility.InstantiatePrefab(asset);
            first.name = "First";
            Undo.RegisterCreatedObjectUndo(first, "Place");
            if (isSaved) EditorSceneManager.SaveScene(home);
            var said = $"\n  placed {Of(first)}";
            void Edit(float height)
            {
                using (var edited = new PrefabUtility.EditPrefabContentsScope(folder + "/Tower.prefab"))
                {
                    edited.prefabContentsRoot.transform.Find("Base").localPosition = new Vector3(0f, height, 0f);
                    if (height > 2f) new GameObject("More " + height).transform.SetParent(edited.prefabContentsRoot.transform, false);
                }
            }
            Edit(2f);
            yield return null;
            said += $"\n  a part moved in the asset {Of(first)}";
            Edit(3f);
            yield return null;
            said += $"\n  a part more in the asset {Of(first)}";
            var known = GlobalObjectId.GetGlobalObjectIdSlow(first);
            var part = GlobalObjectId.GetGlobalObjectIdSlow(first.transform.Find("Base").gameObject);
            string Found(GlobalObjectId id) => GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id) is { } found && found != null ? found.name + " " + found.GetEntityId() : "nothing";
            GameObject second = null;
            void Place()
            {
                second = (GameObject)PrefabUtility.InstantiatePrefab(asset);
                second.name = "Second";
                Undo.RegisterCreatedObjectUndo(second, "Place");
                if (isAskedBefore) said += $"\n  second before {Of(second)}";
            }
            Undo.IncrementCurrentGroup();
            if (how == "tombstone") { Place(); UnityEngine.Object.DestroyImmediate(first); }
            else if (how == "undo") { Undo.DestroyObjectImmediate(first); Undo.IncrementCurrentGroup(); Place(); }
            else { PrefabUtility.UnpackPrefabInstance(first, PrefabUnpackMode.OutermostRoot, InteractionMode.UserAction); Undo.IncrementCurrentGroup(); Place(); }
            said += $"\n  the known {Short(known)} is {Found(known)}, its part {Found(part)}";
            said += $"\n  after {how}: first {Of(first)}; second {Of(second)}";
            Edit(4f);
            yield return null;
            said += $"\n  after another part: first {Of(first)}; second {Of(second)}; the known is {Found(known)}, its part {Found(part)}";
            if (how != "tombstone")
            {
                Undo.PerformUndo();
                Undo.PerformUndo();
                yield return null;
                said += $"\n  undone: {string.Join("; ", home.GetRootGameObjects().Select(Of))}; the known is {Found(known)}";
            }
            Debug.Log($"DIAG {how} saved {isSaved} asked {isAskedBefore}{said}");
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(folder);
        }
    }
}
