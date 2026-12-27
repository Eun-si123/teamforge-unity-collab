using System.Collections;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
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
    }
}
