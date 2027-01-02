using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeIdProbeTests
    {
        // When does a new object get the file number of a deleted one, and is it the same entity?
        [Test, Category("Trial")]
        public void Numbers([Values(1, 2, 3)] int seed, [Values(0, 1, 2, 3)] int mode)
        {
            // 0 as it was, 1 opened again, 2 and looked for, 3 opened again and copied first
            var asksAtOnce = true;
            var folder = "Assets/__TeamForgeProbe" + seed + "m" + mode;
            if (!AssetDatabase.IsValidFolder(folder)) AssetDatabase.CreateFolder("Assets", folder.Substring(7));
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            try
            {
                for (var index = 0; index < 12; index++) new GameObject("Saved " + index);
                Assert.That(EditorSceneManager.SaveScene(scene, folder + "/Probe.unity"), Is.True);
                if (mode != 0) scene = EditorSceneManager.OpenScene(folder + "/Probe.unity", OpenSceneMode.Single);
                Undo.ClearAll();
                var random = new System.Random(seed);
                var entityOf = new Dictionary<string, (string Name, string Entity, int Step)>();
                var numberOf = new Dictionary<string, string>();
                var steps = new List<string>();
                var (reused, sameEntity, asked, entities) = (0, 0, 0, 0);
                var seenEntities = new Dictionary<string, string>();
                var fresh = 0;
                string Number(GameObject target) => GlobalObjectId.GetGlobalObjectIdSlow(target).ToString().Split('-')[3];
                GameObject[] All() => scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Transform>(true)).Select(item => item.gameObject).ToArray();
                void Ask(int step)
                {
                    foreach (var target in All())
                    {
                        var (number, entity) = (Number(target), target.GetEntityId().ToString());
                        asked++;
                        if (number == "0") continue;
                        if (seenEntities.TryGetValue(entity, out var former) && former != target.name.Split('!')[0]) entities++;
                        seenEntities[entity] = target.name.Split('!')[0];
                        if (entityOf.TryGetValue(number, out var before) && before.Name != target.name)
                        {
                            var isAlive = All().Any(item => item.name == before.Name);
                            reused++;
                            if (before.Entity == entity) sameEntity++;
                            if (reused <= 12) Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "PROBE {0}{1} number {2} of '{3}' ({4}, seen at {5}, {6}) is now of '{7}' ({8}) at {9}: {10}",
                                seed, " mode " + mode, number, before.Name, before.Entity, before.Step, isAlive ? "ALIVE" : "gone", target.name, entity, step, string.Join("; ", steps.Skip(Math.Max(0, steps.Count - 9))));
                        }
                        if (!entityOf.ContainsKey(number)) fresh++;
                        entityOf[number] = (target.name, entity, step);
                    }
                }
                Ask(0);
                for (var step = 1; step <= 150; step++)
                {
                    Undo.IncrementCurrentGroup();
                    var all = All();
                    var target = all.Length == 0 ? null : all[random.Next(all.Length)];
                    var kind = target == null ? 0 : random.Next(12);
                    switch (kind)
                    {
                        case 0: case 1: case 2:
                            var made = new GameObject("Made " + step);
                            var hasUndo = random.Next(2) == 0;
                            if (hasUndo) Undo.RegisterCreatedObjectUndo(made, "Create");
                            steps.Add(step + " create" + (hasUndo ? "" : " without Undo"));
                            break;
                        case 3:
                            var copy = Object.Instantiate(target);
                            copy.name = "Copy " + step;
                            Undo.RegisterCreatedObjectUndo(copy, "Copy");
                            steps.Add(step + " copy " + target.name);
                            break;
                        case 4: case 5: case 6:
                            steps.Add(step + " delete " + target.name);
                            var id = GlobalObjectId.GetGlobalObjectIdSlow(target);
                            Undo.DestroyObjectImmediate(target);
                            if (mode == 2) GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id);
                            break;
                        case 7:
                            steps.Add(step + " destroy " + target.name);
                            Object.DestroyImmediate(target);
                            break;
                        case 8: case 9:
                            steps.Add(step + " undo");
                            Undo.PerformUndo();
                            break;
                        case 10:
                            steps.Add(step + " save");
                            EditorSceneManager.SaveScene(scene);
                            break;
                        default:
                            steps.Add(step + " ask");
                            Ask(step);
                            break;
                    }
                    if (asksAtOnce) Ask(step);
                }
                Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "PROBE {0}{1} done: {2} asked, {3} numbers of another, {4} of them with the same entity, {5} entities of another, {6} fresh numbers", seed, " mode " + mode, asked, reused, sameEntity, entities, fresh);
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(folder);
            }
        }
    }
}
