using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // With the real ProBuilder package, which one of the test Editors has (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_AShapeMadeWithProBuilderIsTheSameForEveryone()
        {
            var type = Type.GetType("UnityEngine.ProBuilder.ProBuilderMesh, Unity.ProBuilder");
            if (type == null) Assert.Ignore("This Project does not have ProBuilder.");
            using (var live = new SavedSceneSession(() => new GameObject("Rock"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-probuilder");
                var rock = GameObject.Find("Rock");
                yield return Until(() => SharedRow(rock) != null, "the Session");
                teammate.SceneId = SharedRow(rock).SceneId;

                // As its menu does.
                var generate = Type.GetType("UnityEngine.ProBuilder.ShapeGenerator, Unity.ProBuilder").GetMethod("GenerateCube");
                var made = (Component)generate.Invoke(null, new[] { Enum.ToObject(generate.GetParameters()[0].ParameterType, 0), new Vector3(1f, 2f, 3f) });
                made.name = "Wall";
                Mesh Seen(Component of) => of.TryGetComponent<MeshFilter>(out var filter) ? filter.sharedMesh : null;
                Assert.That(Seen(made) != null && Seen(made).vertexCount == 24, Is.True, "A new shape has its Mesh.");
                Undo.RegisterCreatedObjectUndo(made.gameObject, "Create Wall");
                Selection.activeGameObject = made.gameObject;
                TeamForgeComponentEditDto Shared() => SharedRow(made.gameObject) is { } mine && teammate.Rows.TryGetValue(mine.ObjectId, out var row)
                    ? row.componentEdits?.FirstOrDefault(edit => edit.type.Contains("ProBuilderMesh,")) : null;
                yield return Until(() => Shared() != null, "the shape to be shared");
                Assert.That(Seen(made) != null, Is.True, "Sharing it leaves it as it is.");
                Assert.That(Shared().values.Select(value => value.path.Split('.')[0]).Distinct().Where(root => root.Contains("elected")), Is.Empty,
                    "All of it: " + string.Join(", ", Shared().values.Select(value => value.path.Split('.')[0]).Distinct()));

                // The same on an object that has nothing yet.
                var rockId = SharedRow(rock).ObjectId;
                teammate.EditComponents(rockId, Shared());
                yield return Until(() => Seen(rock.transform) is { } mesh && mesh != null && mesh.vertexCount != 0, "the teammate's shape");
                Assert.That(Seen(rock.transform).vertices, Is.EqualTo(Seen(made).vertices));
                Assert.That(Seen(rock.transform).triangles, Is.EqualTo(Seen(made).triangles));
                Assert.That(Seen(rock.transform).uv, Is.EqualTo(Seen(made).uv));

                // One corner is pulled, first by the teammate and then by me.
                var corner = Array.FindIndex(Seen(made).vertices, point => point.x > 0f);
                teammate.SetText(rockId, type, $"m_Positions.Array.data[{corner}].x", "9", Number);
                yield return Until(() => Seen(rock.transform).bounds.max.x == 9f, "the teammate's edit");
                Undo.IncrementCurrentGroup();
                Undo.RecordObject(made, "Pull");
                var points = ((System.Collections.Generic.IEnumerable<Vector3>)type.GetProperty("positions").GetValue(made)).ToArray();
                points[corner].x = 7f;
                type.GetProperty("positions").SetValue(made, points);
                TeamForgeProBuilder.MakeMesh(made);
                Undo.FlushUndoRecordObjects();
                yield return Until(() => Shared().values.Any(value => value.path == $"m_Positions.Array.data[{corner}].x" && value.value == "7"), "my edit");
                Assert.That(Seen(made).bounds.max.x, Is.EqualTo(7f));
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }
    }
}
