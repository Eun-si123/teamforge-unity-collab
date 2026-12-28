using System;
using System.Collections;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // What Unity does with two objects that have the same number in two Scene files, when one is dragged to the other's Scene.
    public sealed class TeamForgeIdProbeTests
    {
        private static string Short(GlobalObjectId id) => $"{id.identifierType}:{id.assetGUID.ToString().Substring(0, 4)}:{id.targetObjectId % 100000}:{id.targetPrefabId % 100000}";
        private static string IdOf(GameObject target) => Short(GlobalObjectId.GetGlobalObjectIdSlow(target));

        [UnityTest, Category("Trial")]
        public IEnumerator Probe([Values("own", "moved", "both")] string first, [Values] bool byUndo, [Values] bool asChild)
        {
            var folder = "Assets/__IdProbe" + Guid.NewGuid().ToString("N").Substring(0, 6);
            AssetDatabase.CreateFolder("Assets", folder.Substring(7));
            var home = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var root = new GameObject("Rock");
            new GameObject("Leaf").transform.SetParent(root.transform, false);
            new GameObject("Other");
            EditorSceneManager.SaveScene(home, folder + "/Home.unity");
            AssetDatabase.CopyAsset(folder + "/Home.unity", folder + "/Cave.unity");
            var cave = EditorSceneManager.OpenScene(folder + "/Cave.unity", OpenSceneMode.Additive);
            var moved = cave.GetRootGameObjects().First(item => item.name == "Rock");
            moved.name = "Moved";
            var said = "";
            void Say(string when)
            {
                said += $"\n  {when}:";
                foreach (var item in home.GetRootGameObjects().SelectMany(item => item.GetComponentsInChildren<Transform>(true))) said += $" {item.name}/{item.parent?.name}={IdOf(item.gameObject)}";
            }
            Say("before");
            var known = GlobalObjectId.GetGlobalObjectIdSlow(root);
            said += $" moved={IdOf(moved)}";
            if (byUndo) Undo.MoveGameObjectToScene(moved, home, "Move");
            else SceneManager.MoveGameObjectToScene(moved, home);
            if (asChild) moved.transform.SetParent(home.GetRootGameObjects().First(item => item.name == "Other").transform);
            if (first == "own") said += $"\n  asked own {IdOf(root)}, moved {IdOf(moved)}, own {IdOf(root)}";
            else if (first == "moved") said += $"\n  asked moved {IdOf(moved)}, own {IdOf(root)}, moved {IdOf(moved)}";
            else
            {
                var ids = new GlobalObjectId[2];
                GlobalObjectId.GetGlobalObjectIdsSlow(new UnityEngine.Object[] { moved, root }, ids);
                said += $"\n  asked both moved {Short(ids[0])}, own {Short(ids[1])}";
            }
            string Found() => GlobalObjectId.GlobalObjectIdentifierToObjectSlow(known) is { } found ? found.name : "nothing";
            said += $"\n  the known one is {Found()}";
            Say("after");
            yield return null;
            yield return null;
            Say("later");
            said += $"; the known one is {Found()}";
            EditorSceneManager.SaveScene(home);
            Say("saved");
            said += $"; the known one is {Found()}";
            EditorSceneManager.OpenScene(folder + "/Cave.unity", OpenSceneMode.Single);
            home = EditorSceneManager.OpenScene(folder + "/Home.unity", OpenSceneMode.Single);
            Say("opened again");
            said += $"; the known one is {Found()}";
            Debug.Log($"DIAG probe {first} undo {byUndo} child {asChild}{said}");
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(folder);
        }
    }
}
