using System;
using System.Collections;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Folders made in the Project window during a Session (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_AFolderIsTheSameOneForEveryone()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-folders");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var home = AssetDatabase.GenerateUniqueAssetPath(live.Folder + "/Folders");
                // Unity still says where a deleted one was.
                string PlaceOf(string guid) => AssetDatabase.GUIDToAssetPath(guid) is var place && (File.Exists(place) || Directory.Exists(place)) ? place : null;
                string SharedPlaceOf(string guid) => teammate.Folders.TryGetValue(guid, out var place) ? place : null;

                // Mine, with nothing in them.
                AssetDatabase.CreateFolder(live.Folder, Path.GetFileName(home));
                var images = AssetDatabase.CreateFolder(home, "Images");
                var walls = AssetDatabase.CreateFolder(home + "/Images", "\uBCBD");
                yield return Until(() => SharedPlaceOf(images) == home + "/Images" && SharedPlaceOf(walls) == home + "/Images/\uBCBD", "my folders");

                // A teammate's, one in the other.
                var (sounds, steps) = (Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
                teammate.PlaceFolders((steps, home + "/Sounds/Steps"), (sounds, home + "/Sounds"));
                yield return Until(() => PlaceOf(steps) == home + "/Sounds/Steps" && PlaceOf(sounds) == home + "/Sounds", "the teammate's folders");
                Assert.That(AssetDatabase.IsValidFolder(home + "/Sounds/Steps"), Is.True);
                teammate.PlaceFolders((sounds, home + "/Noise"), (steps, home + "/Noise/Steps"));
                yield return Until(() => PlaceOf(steps) == home + "/Noise/Steps" && PlaceOf(sounds) == home + "/Noise", "its new name");
                Assert.That(Directory.Exists(home + "/Sounds"), Is.False);

                // One that comes with the first file in it.
                var (paints, paint) = (Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
                teammate.PlaceFolders((paints, home + "/Paints"));
                teammate.MakeAsset(paint + ":2100000", home + "/Paints/Red.mat",
                    "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!21 &2100000\nMaterial:\n  serializedVersion: 8\n  m_Name: Red\n" +
                    "  m_Shader: {fileID: 46, guid: 0000000000000000f000000000000000, type: 0}\n");
                yield return Until(() => PlaceOf(paint) == home + "/Paints/Red.mat", "the file in a new folder");
                Assert.That(PlaceOf(paints), Is.EqualTo(home + "/Paints"));

                // Renamed by the teammate with what is in it, which comes after that: a file, and a folder without one.
                var brushes = Guid.NewGuid().ToString("N");
                teammate.PlaceFolders((brushes, home + "/Paints/Brushes"));
                yield return Until(() => PlaceOf(brushes) == home + "/Paints/Brushes", "a folder in it");
                teammate.PlaceFolders((brushes, home + "/Colors/Brushes"), (paints, home + "/Colors"));
                yield return Until(() => teammate.IsAnswered, "the teammate's answer");
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                teammate.MoveAssets((paint, home + "/Colors/Red.mat"));
                yield return Until(() => PlaceOf(paint) == home + "/Colors/Red.mat", "the file in the renamed folder");
                Assert.That(PlaceOf(paints), Is.EqualTo(home + "/Colors"));
                Assert.That(PlaceOf(brushes), Is.EqualTo(home + "/Colors/Brushes"));
                Assert.That(Directory.Exists(home + "/Paints"), Is.False);

                // Renamed here, and one of them deleted.
                Assert.That(AssetDatabase.MoveAsset(home + "/Images", home + "/Pictures"), Is.Empty);
                yield return Until(() => SharedPlaceOf(images) == home + "/Pictures" && SharedPlaceOf(walls) == home + "/Pictures/\uBCBD", "my new name");
                AssetDatabase.DeleteAsset(PlaceOf(walls));
                yield return Until(() => SharedPlaceOf(walls) == null, "that one is gone");
                teammate.PlaceFolders((steps, null), (paints, null));
                yield return Until(() => !Directory.Exists(home + "/Noise/Steps"), "the teammate's deletion of an empty one");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(PlaceOf(paint), Is.EqualTo(home + "/Colors/Red.mat"), "Nothing with a file in it is deleted here.");
                teammate.PlaceFolders((paints, home + "/Colors"));
                yield return Until(() => teammate.IsAnswered, "the teammate's answer");
                Assert.That(SharedPlaceOf(sounds), Is.EqualTo(home + "/Noise"), "Nothing of the teammate's went back.");

                // Renamed when the connection goes, and again before it is back.
                Assert.That(AssetDatabase.MoveAsset(home + "/Pictures", home + "/Drawings"), Is.Empty);
                yield return live.Leave();
                Assert.That(AssetDatabase.MoveAsset(home + "/Drawings", home + "/Pictures 2"), Is.Empty);
                yield return live.Connect("ci-folders");
                yield return Until(() => SharedPlaceOf(images) == home + "/Pictures 2" && PlaceOf(images) == home + "/Pictures 2", "the last name");

                // Made, renamed and deleted without a connection, with a script that compiles in between.
                yield return live.Leave();
                var plans = AssetDatabase.CreateFolder(home, "Plans");
                Assert.That(AssetDatabase.MoveAsset(home + "/Pictures 2", home + "/Photos"), Is.Empty);
                TeamForgeNewAssets.Restore(JsonUtility.FromJson<TeamForgeNewAssets.Kept>(JsonUtility.ToJson(TeamForgeNewAssets.Keep())));
                AssetDatabase.DeleteAsset(home + "/Noise");
                teammate.PlaceFolders((brushes, home + "/Colors/Pens"));
                yield return live.Connect("ci-folders");
                yield return Until(() => SharedPlaceOf(plans) == home + "/Plans" && SharedPlaceOf(images) == home + "/Photos" && SharedPlaceOf(sounds) == null &&
                    PlaceOf(brushes) == home + "/Colors/Pens", "what both did meanwhile");
                Assert.That(Directory.Exists(home + "/Noise"), Is.False);
                Assert.That(Directory.Exists(home + "/Pictures 2"), Is.False);

                // Who joins later gets what there is.
                yield return live.LeaveAndReopen();
                TeamForgeNewAssets.Clear();
                Assert.That(AssetDatabase.DeleteAsset(home), Is.True);
                yield return live.Connect("ci-folders-late");
                yield return Until(() => PlaceOf(images) == home + "/Photos" && PlaceOf(plans) == home + "/Plans" && PlaceOf(paint) == home + "/Colors/Red.mat", "all folders");
                Assert.That(PlaceOf(paints), Is.EqualTo(home + "/Colors"));
                Assert.That(PlaceOf(brushes), Is.EqualTo(home + "/Colors/Pens"));
                Assert.That(Directory.GetDirectories(home), Has.Length.EqualTo(3));
                Assert.That(Directory.GetDirectories(home + "/Photos"), Is.Empty);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(home);
            }
        }
    }
}
