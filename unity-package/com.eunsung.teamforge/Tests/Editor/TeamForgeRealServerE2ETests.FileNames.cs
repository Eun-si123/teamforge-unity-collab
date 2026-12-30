using System.Collections;
using System.IO;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeRealServerE2ETests
    {
        // As a zip from a Mac has it: the same to look at, and another name (#1143).
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatHasANameOfAMacIsSharedUnderTheUsualOne()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Rock"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-mac-names");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");

                var folder = $"{TemporaryFolder}/캐릭터".Normalize(NormalizationForm.FormD);
                Assert.That(TeamForgeFileNames.IsOfAMac(folder), Is.True);
                Directory.CreateDirectory(folder);
                File.WriteAllBytes(folder + "/얼굴.tga".Normalize(NormalizationForm.FormD), Image(8, 40));
                File.WriteAllBytes(folder + "/Body.tga", Image(8, 41));
                AssetDatabase.Refresh();
                string[] usual = { $"{TemporaryFolder}/캐릭터/얼굴.tga", $"{TemporaryFolder}/캐릭터/Body.tga" };
                foreach (var path in usual)
                {
                    yield return Until(() => AssetDatabase.LoadAssetAtPath<Texture2D>(path) != null, "the usual name of " + path);
                    var guid = AssetDatabase.AssetPathToGUID(path);
                    yield return Until(() => teammate.Media.TryGetValue(guid, out var file) && file.path == path, "the teammate's " + path);
                }
                Assert.That(TeamForgeFileNames.Find(), Is.Empty);

                // One that cannot have its name, because that is another file's.
                var twin = $"{TemporaryFolder}/캐릭터/얼굴.tga".Substring(0, TemporaryFolder.Length + 5) + "얼굴.tga".Normalize(NormalizationForm.FormD);
                File.WriteAllBytes(twin, Image(8, 42));
                LogAssert.ignoreFailingMessages = true;
                AssetDatabase.Refresh();
                yield return Until(() => !TeamForgeFileNames.IsDue(twin), "the try");
                LogAssert.ignoreFailingMessages = false;
                Assert.That(File.Exists(twin) && File.Exists(usual[0]), Is.True, "Both are still there.");
                Assert.That(File.ReadAllBytes(usual[0]), Is.EqualTo(Image(8, 40)));
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset($"{TemporaryFolder}/캐릭터");
            }
        }
    }
}
