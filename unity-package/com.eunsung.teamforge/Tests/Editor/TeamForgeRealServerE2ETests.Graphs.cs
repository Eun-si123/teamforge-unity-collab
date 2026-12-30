using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // With the real Visual Scripting package, which one of the test Editors has (#1143). It keeps a graph as one text.
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_AGraphOfVisualScriptingIsTheSameForEveryone()
        {
            var type = Type.GetType("Unity.VisualScripting.ScriptGraphAsset, Unity.VisualScripting.Flow");
            if (type == null) Assert.Ignore("This Project does not have Visual Scripting.");
            var literal = Type.GetType("Unity.VisualScripting.Literal, Unity.VisualScripting.Flow", true);
            object GraphOf(object owner) => owner.GetType().GetProperty("graph").GetValue(owner);
            ICollection NodesOf(object graph) => (ICollection)graph.GetType().GetProperty("units").GetValue(graph);
            void Add(object graph, string text)
            {
                var nodes = NodesOf(graph);
                nodes.GetType().GetMethods().First(method => method.Name == "Add" && method.GetParameters().Length == 1)
                    .Invoke(nodes, new[] { Activator.CreateInstance(literal, typeof(string), text) });
            }
            ScriptableObject asset = null;
            using (var live = new SavedSceneSession(() =>
            {
                asset = ScriptableObject.CreateInstance(type);
                Assert.That(GraphOf(asset), Is.Not.Null);
                AssetDatabase.CreateAsset(asset, AssetDatabase.GenerateUniqueAssetPath($"{TemporaryFolder}/Door.asset"));
                var door = new GameObject("Door");
                // Its graph is in the Scene.
                var machine = door.AddComponent(Type.GetType("Unity.VisualScripting.ScriptMachine, Unity.VisualScripting.Flow", true));
                var nest = machine.GetType().GetProperty("nest").GetValue(machine);
                var source = nest.GetType().GetProperty("source");
                source.SetValue(nest, Enum.Parse(source.PropertyType, "Embed"));
                var embed = nest.GetType().GetProperty("embed");
                embed.SetValue(nest, Activator.CreateInstance(embed.PropertyType));
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-graph");
                var door = GameObject.Find("Door");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(door) != null, "the Session");
                teammate.SceneId = SharedRow(door).SceneId;
                const string Json = "_data._json";

                // More nodes than fit into 16,384 characters, as its window adds them.
                Selection.activeObject = asset;
                yield return null;
                yield return null;
                var id = TeamForgeAssetReference.Of(asset);
                Undo.RegisterCompleteObjectUndo(asset, "Add nodes");
                for (var index = 0; index < 200; index++) Add(GraphOf(asset), "Say hello, number " + index);
                EditorUtility.SetDirty(asset);
                for (var end = EditorApplication.timeSinceStartup + 2.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Debug.Log($"~ graph shared: {teammate.AssetValue(id, Json)?.Length} characters, {string.Join(" ", teammate.Assets.Keys)}");
                yield return Until(() => teammate.AssetValue(id, Json) is { Length: > 16384 } text && text.Contains("number 199"), "the graph of 200 nodes");

                // A teammate changes one of them.
                teammate.EditAsset(id, type, (Json, TeamForgeComponentEdits.Text, teammate.AssetValue(id, Json).Replace("number 199", "the last one")));
                yield return Until(() => NodesOf(GraphOf(asset)).Cast<object>().Any(node => Equals(literal.GetProperty("value").GetValue(node), "Say hello, the last one")),
                    "the teammate's node in the graph itself");
                Assert.That(NodesOf(GraphOf(asset)).Count, Is.EqualTo(200));

                // The same for a graph in the Scene.
                var embedded = door.GetComponents<Component>().Last();
                Selection.activeGameObject = door;
                yield return null;
                yield return null;
                Undo.RegisterCompleteObjectUndo(embedded, "Add nodes");
                var graph = GraphOf(embedded.GetType().GetProperty("nest").GetValue(embedded));
                for (var index = 0; index < 200; index++) Add(graph, "In the Scene, number " + index);
                EditorUtility.SetDirty(embedded);
                string Row() => teammate.Rows.TryGetValue(SharedRow(door).ObjectId, out var row) ? row.componentEdits?.FirstOrDefault(edit => edit.type.Contains("ScriptMachine,"))
                    ?.values.FirstOrDefault(value => value.path == Json)?.value : null;
                yield return Until(() => Row() is { } text && text.Contains("number 199"), "the graph in the Scene");
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }
    }
}
