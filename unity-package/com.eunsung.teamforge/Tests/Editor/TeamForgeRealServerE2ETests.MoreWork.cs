using System;
using System.Collections;
using System.Collections.Generic;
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
        public IEnumerator RealServer_WhatUndoBringsBackOfAnInstanceThatIsGoneIsWhole(
            [Values("part", "unpacked", "made")] string what, [Values(false, true)] bool isMadeAnew)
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
                    case "unpacked": PrefabUtility.UnpackPrefabInstance(tower, PrefabUnpackMode.OutermostRoot, InteractionMode.UserAction); break;
                    case "made": PrefabUtility.SaveAsPrefabAssetAndConnect(tower, AssetDatabase.GetAssetPath(asset).Replace(".prefab", " made.prefab"), InteractionMode.UserAction); break;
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
                for (var end = EditorApplication.timeSinceStartup + 3; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(BrokenIn(scene), Is.Null);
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
            var kind = random.Next(16);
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
                    KeepOnInstance(target);
                    return $"give '{target.name}' the Tag {target.tag} and Layer {target.layer}";
                case 5:
                    // With all that is in it, as the Inspector asks.
                    var flags = (StaticEditorFlags)(random.Next(2) == 0 ? 0 : 1 << random.Next(1, 5));
                    foreach (var item in target.GetComponentsInChildren<Transform>(true))
                    {
                        Undo.RecordObject(item.gameObject, "Static");
                        GameObjectUtility.SetStaticEditorFlags(item.gameObject, flags);
                        KeepOnInstance(item.gameObject);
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
                case 10:
                case 11:
                case 12:
                    // Often at an object that is new too, which teammates do not have yet.
                    var probe = all.Select(item => item.GetComponent<TeamForgeComponentEditProbe>()).Where(one => one != null).OrderBy(_ => random.Next()).FirstOrDefault();
                    if (probe == null) probe = Undo.AddComponent<TeamForgeComponentEditProbe>(target);
                    if (random.Next(3) != 0)
                    {
                        other = new GameObject("Aim " + number);
                        SceneManager.MoveGameObjectToScene(other, place);
                        if (random.Next(2) == 0) other.transform.SetParent(target.transform, false);
                        Undo.RegisterCreatedObjectUndo(other, "Create");
                    }
                    Undo.RecordObject(probe, "Aim");
                    if (random.Next(2) == 0) probe.target = other;
                    else probe.anchor = other.transform;
                    if (random.Next(3) == 0) probe.title = "aims at " + number;
                    KeepOnInstance(probe);
                    return $"aim '{probe.name}' at '{other.name}'";
                case 13:
                case 14:
                case 15:
                    // Something from the Project window, often made a moment ago, which teammates do not have yet either.
                    var user = all.Select(item => item.GetComponent<TeamForgeComponentEditProbe>()).Where(one => one != null).OrderBy(_ => random.Next()).FirstOrDefault();
                    if (user == null) user = Undo.AddComponent<TeamForgeComponentEditProbe>(target);
                    if (random.Next(3) == 0 && AnyMadePrefab(round, random) is { } building)
                    {
                        Undo.RecordObject(user, "Give");
                        user.target = building;
                        KeepOnInstance(user);
                        return $"give '{user.name}' the Prefab '{building.name}'";
                    }
                    var paints = WorkFiles(round.folder).Where(file => file.EndsWith(".mat")).ToArray();
                    var paint = paints.Length == 0 || random.Next(2) == 0 ? $"{round.folder}/Mine {number}.mat" : paints[random.Next(paints.Length)];
                    if (!File.Exists(paint))
                    {
                        NewWorkFile(paint, number);
                        // What Undo takes back is not a new file.
                        done = 1;
                    }
                    var material = AssetDatabase.LoadAssetAtPath<Material>(paint);
                    if (random.Next(2) == 0 && all.Select(item => item.GetComponent<MeshRenderer>()).FirstOrDefault(one => one != null) is { } drawn)
                    {
                        Undo.RecordObject(drawn, "Paint");
                        drawn.sharedMaterial = material;
                        KeepOnInstance(drawn);
                        return $"paint '{drawn.name}' with '{Path.GetFileName(paint)}'";
                    }
                    Undo.RecordObject(user, "Give");
                    user.material = material;
                    KeepOnInstance(user);
                    return $"give '{user.name}' the Material '{Path.GetFileName(paint)}'";
            }
            done--;
            return "nothing more";
        }

        // Nobody can move what a Layout Group places, but a test can.
        private static void LayOutAgain(IEnumerable<GameObject> all)
        {
            var mark = Ui("LayoutRebuilder").GetMethod("MarkLayoutForRebuild", new[] { typeof(RectTransform) });
            foreach (var item in all)
                if (item.transform is RectTransform { drivenByObject: { } by } rect && !(by is Canvas)) mark.Invoke(null, new object[] { rect });
            Canvas.ForceUpdateCanvases();
        }

        // A Canvas as the menu makes it, and what people do in one with the Rect tool, the anchors and Layout Groups.
        private static string WorkOnUiHere(Scene place, System.Random random, int number, ref int done)
        {
            var ui = AllIn(place).Where(item => item.transform is RectTransform && item.GetComponentInParent<Canvas>(true) != null).ToArray();
            var parts = ui.Where(item => item.GetComponent<Canvas>() == null).ToArray();
            var parent = ui.Length == 0 ? null : ui[random.Next(ui.Length)];
            var target = parts.Length == 0 ? null : (RectTransform)parts[random.Next(parts.Length)].transform;
            var kind = random.Next(12);
            if (ui.Length == 0) kind = 0;
            else if (target == null) kind = 1;
            float Any(int most) => random.Next(-most, most + 1);
            done++;
            switch (kind)
            {
                case 0:
                    var canvas = new GameObject("Canvas " + number, typeof(Canvas), Ui("CanvasScaler"), Ui("GraphicRaycaster")) { layer = 5 };
                    SceneManager.MoveGameObjectToScene(canvas, place);
                    canvas.GetComponent<Canvas>().renderMode = random.Next(3) == 0 ? RenderMode.WorldSpace : RenderMode.ScreenSpaceOverlay;
                    Undo.RegisterCreatedObjectUndo(canvas, "Create Canvas");
                    return $"make '{canvas.name}'";
                case 1:
                case 2:
                case 3:
                    var looks = new[] { "Image", "Text", "RawImage", "Image" }[random.Next(4)];
                    var made = new GameObject($"{looks} {number}", typeof(RectTransform), Ui(looks)) { layer = 5 };
                    made.transform.SetParent(parent.transform, false);
                    ((RectTransform)made.transform).sizeDelta = new Vector2(random.Next(10, 200), random.Next(10, 100));
                    if (random.Next(3) == 0) made.AddComponent(Ui("VerticalLayoutGroup"));
                    Undo.RegisterCreatedObjectUndo(made, "Create UI");
                    return $"make '{made.name}' in '{parent.name}'";
                case 4:
                    Undo.RecordObject(target, "Anchors");
                    var (min, max) = (new Vector2(random.Next(3) / 2f, random.Next(3) / 2f), new Vector2(random.Next(3) / 2f, random.Next(3) / 2f));
                    (target.anchorMin, target.anchorMax) = (Vector2.Min(min, max), Vector2.Max(min, max));
                    (target.anchoredPosition, target.sizeDelta) = (new Vector2(Any(50), Any(50)), new Vector2(Any(100), Any(100)));
                    KeepOnInstance(target);
                    return $"anchor '{target.name}' at {target.anchorMin} {target.anchorMax}";
                case 5:
                    Undo.RecordObject(target, "Rect");
                    if (random.Next(2) == 0) target.pivot = new Vector2(random.Next(3) / 2f, random.Next(3) / 2f);
                    target.sizeDelta = new Vector2(random.Next(200), random.Next(200));
                    KeepOnInstance(target);
                    return $"size '{target.name}' {target.sizeDelta}, pivot {target.pivot}";
                case 6:
                    Undo.RecordObject(target, "Move");
                    target.anchoredPosition3D = new Vector3(Any(300), Any(300), 0f);
                    KeepOnInstance(target);
                    return $"move '{target.name}' to {target.anchoredPosition}";
                case 7:
                case 8:
                    if (parent.transform.IsChildOf(target) || IsPart(target.gameObject)) goto case 6;
                    Undo.SetTransformParent(target, parent.transform, random.Next(2) == 0, "Reparent");
                    return $"put '{target.name}' into '{parent.name}'";
                case 9:
                    if (target.GetComponent(Ui("LayoutGroup")) is { } group && group != null)
                    {
                        Undo.DestroyObjectImmediate(group);
                        return $"take the Layout Group off '{target.name}'";
                    }
                    // Always this kind: Unity allows one on an object, so when two people add two kinds at once, each
                    // can only keep their own, and is told so.
                    Undo.AddComponent(target.gameObject, Ui("VerticalLayoutGroup"));
                    return $"add a Layout Group to '{target.name}'";
                case 10:
                    if (target.GetComponent(Ui("ContentSizeFitter")) != null) goto case 5;
                    var fitter = Undo.AddComponent(target.gameObject, Ui("ContentSizeFitter"));
                    using (var serialized = new SerializedObject(fitter))
                    {
                        serialized.FindProperty("m_HorizontalFit").intValue = random.Next(3);
                        serialized.FindProperty("m_VerticalFit").intValue = random.Next(3);
                        serialized.ApplyModifiedProperties();
                    }
                    return $"fit the size of '{target.name}'";
                case 11 when parent.GetComponentInParent<Canvas>(true).rootCanvas is { } root:
                    Undo.RecordObject(root, "Canvas");
                    root.renderMode = root.renderMode == RenderMode.WorldSpace ? RenderMode.ScreenSpaceOverlay : RenderMode.WorldSpace;
                    KeepOnInstance(root);
                    return $"set '{root.name}' to {root.renderMode}";
            }
            done--;
            return "nothing in the UI";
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
