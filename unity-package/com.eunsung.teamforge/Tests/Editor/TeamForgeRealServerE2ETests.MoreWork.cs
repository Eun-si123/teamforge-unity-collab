using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private static readonly string[] BuiltInTags = { "Untagged", "Respawn", "Finish", "EditorOnly", "MainCamera", "Player", "GameController" };

        private static string[] MadePrefabs(string folder) => AssetDatabase.FindAssets("t:Prefab", new[] { folder }).Distinct()
            .Select(AssetDatabase.GUIDToAssetPath).OrderBy(path => path, StringComparer.Ordinal).ToArray();

        private static GameObject AnyMadePrefab(Round round, System.Random random) =>
            MadePrefabs(round.folder) is { Length: > 0 } made ? AssetDatabase.LoadAssetAtPath<GameObject>(made[random.Next(made.Length)]) : null;

        // An object that still names the instance it was part of, which is gone. Unity itself
        // closes when such a one is made into a Prefab.
        private static string BrokenIn(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded) return null;
            foreach (var target in AllIn(scene))
                foreach (var item in new UnityEngine.Object[] { target, target.transform })
                    using (var serialized = new SerializedObject(item))
                        if (serialized.FindProperty("m_PrefabInstance") is { } instance && instance.objectReferenceValue == null && serialized.FindProperty("m_CorrespondingSourceObject") is { } source &&
                            (TeamForgeAssetReference.IsMissing(instance) || TeamForgeAssetReference.IsMissing(source) || source.objectReferenceValue != null))
                            return $"{(TeamForgeAssetReference.IsMissing(instance) ? "gone" : "no")} instance, source {source.objectReferenceValue}: '{target.name}' ({item.GetType().Name}) in '{target.transform.parent?.name}' {PrefabUtility.GetPrefabInstanceStatus(target)} {TeamForgeHierarchyIdentityRegistry.TryGetKnownId(target, out var id)} {id}";
            return null;
        }

        // Undo brings back an object as it was, with the instance it was part of, and that can be gone since.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatUndoBringsBackOfAnInstanceThatIsGoneIsWhole(
            [Values("part", "component", "unpacked", "made", "moved", "whole")] string what, [Values(false, true)] bool isMadeAnew)
        {
            GameObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = SaveTower();
                new GameObject("Ground");
                new GameObject("Plain", typeof(BoxCollider));
                PrefabUtility.InstantiatePrefab(asset).name = "Saved";
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-undo-gone");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null && teammate.Rows.Count == 8, "the saved Scene");
                teammate.SceneId = SharedRow(GameObject.Find("Ground")).SceneId;
                Undo.ClearAll();
                var tower = GameObject.Find(what == "made" ? "Plain" : "Saved");
                var scene = tower.scene;
                Undo.IncrementCurrentGroup();
                switch (what)
                {
                    case "part": Undo.DestroyObjectImmediate(tower.transform.Find("Top").gameObject); break;
                    case "component": Undo.DestroyObjectImmediate(tower.transform.Find("Base").GetComponent<BoxCollider>()); break;
                    case "unpacked": PrefabUtility.UnpackPrefabInstance(tower, PrefabUnpackMode.OutermostRoot, InteractionMode.UserAction); break;
                    case "made": PrefabUtility.SaveAsPrefabAssetAndConnect(tower, AssetDatabase.GetAssetPath(asset).Replace(".prefab", " made.prefab"), InteractionMode.UserAction); break;
                    case "moved": Undo.SetTransformParent(tower.transform, GameObject.Find("Ground").transform, "Move"); break;
                    case "whole": Undo.DestroyObjectImmediate(tower); break;
                }
                yield return Until(() => !TeamForgeHierarchySyncService.HasPendingOperation && !TeamForgeNewAssets.HasUnsent, "it to be shared");
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                if (isMadeAnew)
                {
                    // Other parts in the Prefab: every instance of it is made anew.
                    using (var edit = new PrefabUtility.EditPrefabContentsScope(AssetDatabase.GetAssetPath(asset))) new GameObject("Extra").transform.SetParent(edit.prefabContentsRoot.transform);
                    for (var end = EditorApplication.timeSinceStartup + 3; EditorApplication.timeSinceStartup < end;) yield return null;
                }
                else if (tower != null && SharedRow(tower) is { } row)
                {
                    teammate.Delete(row.ObjectId);
                    yield return Until(() => tower == null, "the teammate's deletion");
                }
                Undo.PerformUndo();
                Debug.Log($"~ undo {what} {isMadeAnew}: {string.Join(", ", AllIn(scene).Select(item => $"{item.name} {PrefabUtility.GetPrefabInstanceStatus(item)}"))}; {BrokenIn(scene) ?? "whole"}");
                for (var end = EditorApplication.timeSinceStartup + 3; EditorApplication.timeSinceStartup < end;) yield return null;
                var broken = BrokenIn(scene);
                Debug.Log($"~ later {what} {isMadeAnew}: {string.Join(", ", AllIn(scene).Select(item => $"{item.name} {PrefabUtility.GetPrefabInstanceStatus(item)}"))}; {broken ?? "whole"}");
                Assert.That(broken, Is.Null);
                foreach (var item in AllIn(scene))
                    if (!IsPart(item)) PrefabUtility.SaveAsPrefabAsset(item, AssetDatabase.GetAssetPath(asset).Replace(".prefab", " try.prefab"));
                yield return live.UntilSameAsServer(scene);
            }
        }

        private static string _brokenBefore;

        private static void LookForBroken(Round round, string when)
        {
            var broken = BrokenIn(SceneManager.GetSceneByPath(round.scene)) ?? (round.HasTwoScenes ? BrokenIn(CaveOf(round)) : null);
            if (broken != _brokenBefore) Debug.Log($"~ {round.seed} BROKEN {when}: {broken ?? "nothing now"}");
            _brokenBefore = broken;
        }

        // What people do besides: Prefabs of their own, Tags, fog, folders, and copies in another Scene.
        private static string WorkOnMoreHere(Scene place, System.Random random, int number, Round round, GameObject tower, ref int done)
        {
            var all = AllIn(place);
            var target = all.Length == 0 ? null : all[random.Next(all.Length)];
            var other = all.Length == 0 ? null : all[random.Next(all.Length)];
            var kind = random.Next(10);
            if (target == null) kind = 8;
            done++;
            switch (kind)
            {
                case 0:
                case 1:
                    // Dragged into the Project window. One that is an instance already becomes a Variant.
                    if (IsPart(target) || BrokenIn(place) != null) goto case 4;
                    var path = $"{round.folder}/Made {number}.prefab";
                    var isVariant = PrefabUtility.IsOutermostPrefabInstanceRoot(target);
                    // Unity can close at this, and then this is the last that it said.
                    Debug.Log($"~ about to make a Prefab of '{target.name}': {PrefabUtility.GetPrefabInstanceStatus(target)}, {PrefabUtility.GetPrefabAssetType(target)}, handle {PrefabUtility.GetPrefabInstanceHandle(target)}, " +
                        $"source {PrefabUtility.GetCorrespondingObjectFromSource(target)}, part {PrefabUtility.IsPartOfPrefabInstance(target)}, variant {isVariant}, " +
                        $"within {string.Join(", ", target.GetComponentsInChildren<Transform>(true).Select(item => $"{item.name} {PrefabUtility.GetPrefabInstanceStatus(item.gameObject)} {PrefabUtility.GetPrefabInstanceHandle(item.gameObject)}"))}");
                    PrefabUtility.SaveAsPrefabAssetAndConnect(target, path, InteractionMode.UserAction, out var isMade);
                    return $"make {(isVariant ? "a Variant" : "a Prefab")} 'Made {number}' of '{target.name}'{(isMade ? "" : ", which Unity refuses")}";
                case 2:
                case 3:
                    var prefab = AnyMadePrefab(round, random);
                    if (prefab == null) goto case 0;
                    var placed = (GameObject)PrefabUtility.InstantiatePrefab(prefab, place);
                    placed.name = "Placed " + number;
                    if (random.Next(2) == 0) placed.transform.SetParent(other.transform, false);
                    Undo.RegisterCreatedObjectUndo(placed, "Place");
                    return $"place '{prefab.name}' as '{placed.name}' in '{placed.transform.parent?.name}'";
                case 4:
                    Undo.RecordObject(target, "Tag");
                    target.tag = BuiltInTags[random.Next(BuiltInTags.Length)];
                    target.layer = new[] { 0, 1, 2, 4, 5 }[random.Next(5)];
                    return $"give '{target.name}' the Tag {target.tag} and Layer {target.layer}";
                case 5:
                    // With all that is in it, as the Inspector asks.
                    var flags = (StaticEditorFlags)(random.Next(2) == 0 ? 0 : 1 << random.Next(1, 5));
                    foreach (var item in target.GetComponentsInChildren<Transform>(true))
                    {
                        Undo.RecordObject(item.gameObject, "Static");
                        GameObjectUtility.SetStaticEditorFlags(item.gameObject, flags);
                    }
                    return $"make '{target.name}' and what is in it static {(int)flags}";
                case 6 when SceneManager.GetActiveScene().path == round.scene && TeamForgeSceneEnvironment.Current(":2", out _) is { } environment:
                    Undo.RecordObject(environment, "Fog");
                    RenderSettings.fog = !RenderSettings.fog;
                    RenderSettings.fogDensity = number / 10000f;
                    RenderSettings.ambientIntensity = random.Next(1, 8) / 8f;
                    return $"set the fog to {RenderSettings.fog}, {number}";
                case 7:
                    var to = round.HasTwoScenes && CaveOf(round).isLoaded && random.Next(2) == 0 ? CaveOf(round) : SceneManager.GetSceneByPath(round.scene);
                    // As Copy and Paste does, of two at once.
                    var copies = new[] { target, other }.Distinct().Where(item => !IsPart(item) && !(item == other && other.transform.IsChildOf(target.transform))).ToArray();
                    if (copies.Length == 0) goto case 4;
                    foreach (var item in copies)
                    {
                        var copy = UnityEngine.Object.Instantiate(item);
                        copy.name = item.name + " pasted";
                        SceneManager.MoveGameObjectToScene(copy, to);
                        Undo.RegisterCreatedObjectUndo(copy, "Paste");
                    }
                    return $"paste '{string.Join("', '", copies.Select(item => item.name))}' in '{to.name}'";
                case 8:
                    done = 0;
                    return WorkOnFoldersHere(round.folder, random, number);
                case 9 when tower != null && AllIn(place).FirstOrDefault(item => PrefabUtility.IsOutermostPrefabInstanceRoot(item)) is { } instance:
                    // One value of an instance, back to what the Prefab has, or into it.
                    var changes = PrefabUtility.GetObjectOverrides(instance).Where(one => one.instanceObject is Component && !(one.instanceObject is Transform)).ToArray();
                    if (changes.Length == 0) goto case 5;
                    var change = changes[random.Next(changes.Length)];
                    var name = change.instanceObject.GetType().Name;
                    if (random.Next(2) == 0) change.Revert(InteractionMode.UserAction);
                    else change.Apply(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance), InteractionMode.UserAction);
                    return $"revert or apply the {name} of '{instance.name}'";
            }
            done--;
            return "nothing more";
        }

        private static void AddMore(StringBuilder text, Round round, Action<Transform, string> add)
        {
            if ((BrokenIn(SceneManager.GetSceneByPath(round.scene)) ?? (round.HasTwoScenes ? BrokenIn(CaveOf(round)) : null)) is { } broken)
                text.Append($"Broken with process {System.Diagnostics.Process.GetCurrentProcess().Id}: {broken}\n");
            foreach (var path in MadePrefabs(round.folder))
            {
                text.Append($"{path} {AssetDatabase.AssetPathToGUID(path)}\n");
                if (AssetDatabase.LoadAssetAtPath<GameObject>(path) is { } prefab) add(prefab.transform, "    ");
            }
            // Two people who make a folder of the same name at once each keep the GUID of their own.
            foreach (var path in AssetDatabase.FindAssets("t:Folder", new[] { round.folder }).Select(AssetDatabase.GUIDToAssetPath).Distinct().OrderBy(path => path, StringComparer.Ordinal))
                text.Append($"{path} {Directory.Exists(path)}\n");
            text.Append($"fog {RenderSettings.fog} {Math.Round(RenderSettings.fogDensity, 5)} {Math.Round(RenderSettings.ambientIntensity, 3)}\n");
        }
    }
}
