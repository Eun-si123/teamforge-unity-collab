#if TEAMFORGE_ANIMATION && TEAMFORGE_DIRECTOR
using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // With the real Timeline package, which one of the test Editors has (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        // A track plays with an object of the Scene, and a clip can name another. The Playable Director in the Scene knows both.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatATimelinePlaysWithInTheSceneIsTheSameForEveryone()
        {
            Type Of(string name) => Type.GetType($"UnityEngine.Timeline.{name}, Unity.Timeline");
            if (Of("TimelineAsset") == null) Assert.Ignore("This Project does not have Timeline.");
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Door", typeof(Animator));
                new GameObject("Lamp");
                new GameObject("Stage");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-timeline-a");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Stage")) != null, "the Session");

                // As the Timeline window does.
                var path = AssetDatabase.GenerateUniqueAssetPath($"{TemporaryFolder}/Cut.playable");
                var timeline = ScriptableObject.CreateInstance(Of("TimelineAsset"));
                AssetDatabase.CreateAsset(timeline, path);
                UnityEngine.Object Track(string kind) => (UnityEngine.Object)timeline.GetType().GetMethod("CreateTrack", new[] { typeof(Type), Of("TrackAsset"), typeof(string) })
                    .Invoke(timeline, new object[] { Of(kind), null, kind });
                var (moves, shows, uses) = (Track("AnimationTrack"), Track("ActivationTrack"), Track("ControlTrack"));
                var clip = uses.GetType().GetMethod("CreateDefaultClip").Invoke(uses, null);
                var control = (UnityEngine.Object)clip.GetType().GetProperty("asset").GetValue(clip);
                control.GetType().GetField("sourceGameObject").SetValue(control, new ExposedReference<GameObject> { exposedName = "lamp in the cut" });
                foreach (var part in AssetDatabase.LoadAllAssetsAtPath(path)) EditorUtility.SetDirty(part);
                AssetDatabase.SaveAssets();

                var stage = GameObject.Find("Stage");
                var director = Undo.AddComponent<PlayableDirector>(stage);
                Undo.RecordObject(director, "Bind");
                director.playableAsset = (PlayableAsset)(UnityEngine.Object)timeline;
                director.SetGenericBinding(moves, GameObject.Find("Door").GetComponent<Animator>());
                director.SetGenericBinding(shows, GameObject.Find("Lamp"));
                director.SetReferenceValue("lamp in the cut", GameObject.Find("Lamp"));
                Undo.FlushUndoRecordObjects();
                string Shared() => SharedRow(stage) is { } mine && teammate.Rows.TryGetValue(mine.ObjectId, out var row)
                    ? string.Join("\n", (row.componentEdits ?? Array.Empty<TeamForgeComponentEditDto>()).SelectMany(edit => edit.values.Select(value => $"{value.path} {value.kind} {value.value}"))) : string.Empty;
                yield return Until(() => teammate.Files.Exists(file => file.path == path) && Shared().Contains("m_SceneBindings") && !TeamForgeNewAssets.HasUnsent, "the Timeline and who plays in it");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Debug.Log("~ timeline shared:\n" + Shared());

                yield return live.LeaveAndReopen();
                yield return live.Connect("ci-timeline-b");
                yield return Until(() => GameObject.Find("Stage") is { } found && found.TryGetComponent(out director) && director.playableAsset != null, "the Playable Director");
                yield return Until(() => TeamForgeAssetEditService.IsReady && !TeamForgeNewAssets.HasUnsent, "all of it");
                stage = GameObject.Find("Stage");
                UnityEngine.Object Named(string kind) => AssetDatabase.LoadAllAssetsAtPath(path).First(part => part.name == kind);
                Assert.That(director.GetGenericBinding(Named("AnimationTrack")), Is.EqualTo(GameObject.Find("Door").GetComponent<Animator>()));
                Assert.That(director.GetGenericBinding(Named("ActivationTrack")), Is.EqualTo(GameObject.Find("Lamp")));
                Assert.That(director.GetReferenceValue("lamp in the cut", out var isKnown), Is.EqualTo(GameObject.Find("Lamp")));
                Assert.That(isKnown, Is.True);

                // Another object for one track, and none for the clip.
                Undo.RecordObject(director, "Bind");
                director.SetGenericBinding(Named("ActivationTrack"), GameObject.Find("Door"));
                director.ClearReferenceValue("lamp in the cut");
                Undo.FlushUndoRecordObjects();
                var (door, lamp) = (SharedRow(GameObject.Find("Door")).ObjectId, SharedRow(GameObject.Find("Lamp")).ObjectId);
                yield return Until(() => Shared().Contains("object:" + door) && !Shared().Contains(lamp), "the other object");
                Assert.That(teammate.Refusals, Is.Empty);
                yield return live.UntilSameAsServer(stage.scene);
                AssetDatabase.DeleteAsset(path);
            }
        }
    }
}
#endif
