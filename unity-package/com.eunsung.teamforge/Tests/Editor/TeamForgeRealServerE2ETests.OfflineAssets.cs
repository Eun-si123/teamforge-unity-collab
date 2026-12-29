using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Assets changed without a connection, with Unity closed before or after (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest, Category("Trial")]
        public IEnumerator RealServer_AssetsChangedWithoutAConnectionAreSharedAlsoAfterUnityWasClosed([Values] bool isClosed)
        {
            Material paint = null, floor = null;
            TeamForgeAssetEditProbe tuning = null;
            using (var live = new SavedSceneSession(() =>
            {
                paint = NewAsset(new Material(Shader.Find("Standard")), "Paint.mat");
                floor = NewAsset(new Material(Shader.Find("Standard")), "Floor.mat");
                tuning = NewAsset(ScriptableObject.CreateInstance<TeamForgeAssetEditProbe>(), "Tuning.asset");
                new GameObject("Wall", typeof(MeshRenderer)).GetComponent<MeshRenderer>().sharedMaterial = paint;
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-offline-assets");
                yield return Until(() => TeamForgeAssetEditService.IsReady, "the assets of the Session");
                var (paintId, tuningId) = (TeamForgeAssetReference.Of(paint), TeamForgeAssetReference.Of(tuning));
                teammate.EditAsset(paintId, typeof(Material), ("float:_Metallic", Number, "0.75"));
                yield return Until(() => paint.GetFloat("_Metallic") == 0.75f && teammate.IsAnswered, "the teammate's value");

                yield return live.Leave();
                if (isClosed)
                {
                    // Closes it as Unity does, and starts with nothing but what was written down.
                    var service = typeof(TeamForgeAssetEditService);
                    void Call(string name) => service.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
                    Call("KeepForRestart");
                    Assert.That(EditorUtility.IsDirty(paint), Is.False, "The file has the teammate's value.");
                    ((IDictionary)service.GetField("Entries", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null)).Clear();
                    service.GetField("_session", BindingFlags.Static | BindingFlags.NonPublic).SetValue(null, string.Empty);
                    TeamForgeNewAssets.Clear();
                    Call("RestoreAfterReload");
                }
                // Neither was selected while there was a connection.
                yield return Select(tuning);
                Edit(tuning, "speed", property => property.floatValue = 4f);
                yield return Select(GameObject.Find("Wall"));
                Undo.RecordObject(paint, "Color");
                paint.color = new Color(0.25f, 1f, 1f, 1f);
                // As a tool does, without selecting it.
                Undo.RecordObject(floor, "Smoothness");
                floor.SetFloat("_Glossiness", 0.125f);
                for (var frame = 0; frame < 3; frame++) yield return null;
                var mine = NewAsset(new Material(Shader.Find("Standard")), "Mine.mat");
                AssetDatabase.SaveAssets();
                teammate.EditAsset(tuningId, typeof(TeamForgeAssetEditProbe), ("title", Text, "theirs"));
                yield return Until(() => teammate.IsAnswered, "the teammate's edit");

                yield return live.Connect("ci-offline-assets");
                yield return Until(() => teammate.AssetValue(tuningId, "speed") == "4" && teammate.AssetValue(paintId, "color:_Color.r") == "0.25",
                    "what I changed to be shared");
                var floorId = TeamForgeAssetReference.Of(floor);
                yield return Until(() => teammate.AssetValue(floorId, "float:_Glossiness") == "0.125", "what the tool changed to be shared");
                Assert.That(teammate.AssetValue(floorId, "float:_Metallic"), Is.Null, "Only that goes out.");
                yield return Until(() => teammate.Files.Exists(file => file.asset == TeamForgeAssetReference.Of(mine)), "the new Material to be shared");
                yield return Until(() => tuning.title == "theirs", "the teammate's title");
                Assert.That(paint.GetFloat("_Metallic"), Is.EqualTo(0.75f));
                Assert.That(teammate.AssetValue(paintId, "float:_Metallic"), Is.EqualTo("0.75"));
                Assert.That(teammate.Refusals, Is.Empty);
                foreach (var asset in new Object[] { paint, floor, tuning, mine }) AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(asset));
            }
        }

        // My own version comes back with the next snapshot. It is not a teammate's, and what I did after it is newer.
        [UnityTest, Category("Trial")]
        public IEnumerator RealServer_WhatArrivedAsTheConnectionWasLostIsNotTakenForATeammates()
        {
            AnimationClip walk = null;
            using (var live = new SavedSceneSession(() =>
            {
                walk = NewAsset(new AnimationClip { frameRate = 60f }, "Walk.anim");
                new GameObject("Ground");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-own-version");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                var path = AssetDatabase.GetAssetPath(walk);
                var guid = AssetDatabase.AssetPathToGUID(path);
                void SetRate(float rate)
                {
                    walk.frameRate = rate;
                    EditorUtility.SetDirty(walk);
                    AssetDatabase.SaveAssets();
                    AssetDatabase.ImportAsset(path);
                }
                bool HasRate(int rate) => teammate.Files.LastOrDefault(file => file.asset.StartsWith(guid)) is { } last && TeamForgeNewAssets.Unpack(last.data).Contains($"m_SampleRate: {rate}\n");

                SetRate(24f);
                yield return Until(() => HasRate(24) && !TeamForgeNewAssets.HasUnsent, "the first version");
                live.LosesAnswers = true;
                SetRate(30f);
                yield return Until(() => HasRate(30), "the version of which nobody hears here");
                yield return live.Drop();
                live.LosesAnswers = false;
                SetRate(12f);
                yield return live.Connect("ci-own-version");
                yield return Until(() => HasRate(12) && !TeamForgeNewAssets.HasUnsent, "the last version");
                Assert.That(walk != null && walk.frameRate == 12f, Is.True);
                Assert.That(File.Exists(path.Replace(".anim", " (mine).anim")), Is.False);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        // It was on its way when the connection was lost, and what the Session still has does not undo it.
        [UnityTest, Category("Trial")]
        [Category("Trial")] public IEnumerator RealServer_AMoveAndADeletionThatNeverArrivedAreSentAgain()
        {
            Material paint = null;
            var data = string.Empty;
            using (var live = new SavedSceneSession(() =>
            {
                paint = NewAsset(new Material(Shader.Find("Standard")), "Paint.mat");
                data = NewFile("Data.json", Encoding.ASCII.GetBytes("{ \"speed\": 1 }"));
                new GameObject("Ground");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-never-arrived");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                var (paintGuid, dataGuid) = (AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(paint)), AssetDatabase.AssetPathToGUID(data));
                var (first, second) = ($"{live.Folder}/First.mat", $"{live.Folder}/Second.mat");
                Assert.That(AssetDatabase.MoveAsset(AssetDatabase.GetAssetPath(paint), first), Is.Empty);
                File.WriteAllText(data, "{ \"speed\": 2 }");
                AssetDatabase.ImportAsset(data);
                yield return Until(() => teammate.Moves.TryGetValue(paintGuid, out var place) && place == first && teammate.ContentsOf(dataGuid) != null, "both to be in the Session");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;

                live.Paused = true;
                Assert.That(AssetDatabase.MoveAsset(first, second), Is.Empty);
                Assert.That(AssetDatabase.DeleteAsset(data), Is.True);
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Moves[paintGuid], Is.EqualTo(first));
                yield return live.Drop();
                live.Paused = false;
                yield return live.Connect("ci-never-arrived");
                yield return Until(() => teammate.Moves[paintGuid] == second && teammate.Deletes.ContainsKey(dataGuid), "both to be sent again");
                for (var end = EditorApplication.timeSinceStartup + 2.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(AssetDatabase.GetAssetPath(paint), Is.EqualTo(second));
                Assert.That(File.Exists(data), Is.False);
                Assert.That(teammate.Deletes.ContainsKey(dataGuid), Is.True);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(second);
            }
        }

        [UnityTest, Category("Trial")]
        public IEnumerator RealServer_AnEnvironmentThatWasSavedWithoutAConnectionIsShared()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Rock"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-saved-environment");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");
                var path = SceneManager.GetActiveScene().path;
                var id = AssetDatabase.AssetPathToGUID(path) + ":2";
                for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                yield return live.Leave();
                foreach (var isSaved in new[] { false, true })
                {
                    RenderSettings.fog = true;
                    RenderSettings.fogDensity = isSaved ? 0.5f : 0.25f;
                    EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
                    for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                    if (isSaved) Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene()), Is.True);
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                    EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                    for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(RenderSettings.fog, Is.EqualTo(isSaved));
                    yield return live.Connect("ci-saved-environment");
                    if (isSaved) yield return Until(() => teammate.AssetValue(id, "m_FogDensity") == "0.5" && teammate.AssetValue(id, "m_Fog") == "1", "the saved fog");
                    else for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(teammate.AssetValue(id, "m_FogDensity"), Is.EqualTo(isSaved ? "0.5" : null));
                    if (!isSaved) yield return live.Leave();
                }
                Assert.That(RenderSettings.fogDensity, Is.EqualTo(0.5f));

                // Another Scene is open when the connection is back, and a teammate changed one of the two meanwhile.
                yield return live.Leave();
                RenderSettings.fogDensity = 0.125f;
                RenderSettings.fogStartDistance = 7f;
                EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
                for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene()), Is.True);
                Assert.That(EditorSceneManager.SaveScene(EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single), $"{live.Folder}/Cave.unity"), Is.True);
                teammate.EditAsset(id, typeof(RenderSettings), ("m_FogDensity", Number, "0.75"));
                yield return Until(() => teammate.IsAnswered, "the teammate's fog");
                yield return live.Connect("ci-saved-environment");
                yield return Until(() => TeamForgeAssetEditService.IsReady, "the Session again");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                yield return Until(() => RenderSettings.fogDensity == 0.75f && teammate.AssetValue(id, "m_LinearFogStart") == "7", "the work of both");
                Assert.That(teammate.AssetValue(id, "m_FogDensity"), Is.EqualTo("0.75"));
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // As when the Host's router gives it another one.
        [UnityTest, Category("Trial")]
        public IEnumerator RealServer_WorkWithoutAConnectionIsSharedAlsoWhenTheHostHasAnotherAddressAfterwards()
        {
            Material paint = null;
            using (var live = new SavedSceneSession(() =>
            {
                paint = NewAsset(new Material(Shader.Find("Standard")), "Paint.mat");
                foreach (var name in new[] { "Rock", "Old" }) new GameObject(name);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-other-address");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Old")) != null, "the Session");
                // Only a Host that keeps its Session can be told from another one with the same names.
                if (TeamForgeConnectionService.DurableSessionId.Length == 0) Assert.Ignore("This Coordinator does not say which Session it keeps.");
                var paintId = TeamForgeAssetReference.Of(paint);
                var (rockId, oldId) = (SharedRow(GameObject.Find("Rock")).ObjectId, SharedRow(GameObject.Find("Old")).ObjectId);
                teammate.EditAsset(paintId, typeof(Material), ("float:_Metallic", Number, "0.75"));
                yield return Until(() => paint.GetFloat("_Metallic") == 0.75f && teammate.IsAnswered, "the teammate's value");
                yield return live.Leave();
                GameObject.Find("Rock").name = "Boulder";
                Undo.DestroyObjectImmediate(GameObject.Find("Old"));
                yield return Select(paint);
                Undo.RecordObject(paint, "Metallic");
                paint.SetFloat("_Metallic", 0.25f);
                for (var frame = 0; frame < 3; frame++) yield return null;
                yield return live.Connect("ci-other-address", "http://127.0.0.1:" + EditorPort);
                yield return Until(() => teammate.AssetValue(paintId, "float:_Metallic") == "0.25" && !teammate.Rows.ContainsKey(oldId) && teammate.Rows[rockId].name == "Boulder",
                    "what I did without a connection");
                yield return live.UntilSameAsServer(GameObject.Find("Boulder").scene);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(paint));
            }
        }
    }
}
