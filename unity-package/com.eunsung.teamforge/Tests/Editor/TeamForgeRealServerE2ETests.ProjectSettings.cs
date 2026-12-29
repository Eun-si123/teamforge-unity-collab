using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private const string Boss = "0123456789abcdef0123456789abcdef";
        private const string Menu = "fedcba9876543210fedcba9876543210";

        [TestCase("", "", "", ExpectedResult = "")]
        // One ticks it off and another moves the Scene up.
        [TestCase(Menu + " 1\n" + Boss + " 1", Menu + " 0\n" + Boss + " 1", Boss + " 1\n" + Menu + " 1", ExpectedResult = Boss + " 1\n" + Menu + " 0")]
        // Both add the first one.
        [TestCase("", Menu + " 1", Boss + " 1", ExpectedResult = Menu + " 1\n" + Boss + " 1")]
        [TestCase(Menu + " 1", Menu + " 1", "", ExpectedResult = "")]
        public string ScenesOfABuildOfTwoPeopleAreMerged(string before, string mine, string theirs) =>
            TeamForgeSharedList.Merge(before, mine, theirs, TeamForgeBuildScenes.Split);

        // The sender had both. Only what was here at some time can have been deleted here.
        [TestCase(Menu + " 1", null, ExpectedResult = Menu + " 1")]
        [TestCase(Menu + " 1", Menu + " 1\n" + Boss + " 1", ExpectedResult = Menu + " 1\n" + Boss + " 1")]
        [TestCase("", "", ExpectedResult = "")]
        public string WhatThisProjectNeverHadWasNotDeletedHere(string mine, string known) =>
            TeamForgeSharedList.HadToo(Menu + " 1\n" + Boss + " 1", mine, known, TeamForgeBuildScenes.Split);

        [TestCase("x 1")]
        [TestCase(Menu + " 2")]
        [TestCase(Menu + "1")]
        [TestCase(Menu)]
        [TestCase(Menu + " 1\n" + Menu + " 1")]
        public void SomethingElseIsNoListOfScenes(string text) => Assert.That(TeamForgeBuildScenes.Split(text), Is.Null);

        [UnityTest]
        public IEnumerator RealServer_TheScenesOfABuildAreTheSameForEveryone()
        {
            var original = EditorBuildSettings.globalScenes;
            try
            {
                using (var live = new SavedSceneSession(() => new GameObject("Rock"), delayMilliseconds: 60))
                {
                    var teammate = live.Teammate;
                    var type = TeamForgeProjectSettings.Of(TeamForgeBuildScenes.Reference).GetType();
                    var open = EditorSceneManager.GetActiveScene().path;
                    var level = AssetDatabase.AssetPathToGUID(open) + " 1";
                    EditorBuildSettings.globalScenes = new[] { new EditorBuildSettingsScene(open, true) };
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-build-scenes");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");
                    for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(teammate.Assets, Is.Empty, "Nobody changed the list yet.");
                    string Now() => TeamForgeBuildScenes.Read()[TeamForgeBuildScenes.Path].Text;
                    string Shared() => teammate.AssetValue(TeamForgeBuildScenes.Reference, TeamForgeBuildScenes.Path);
                    void Edit(params (string, string, string)[] values) => teammate.EditAsset(TeamForgeBuildScenes.Reference, type, values);

                    // The first change of a Session says what was there, so one taken out of it goes here too.
                    Edit((TeamForgeBuildScenes.Path, Text, Menu + " 1"), (TeamForgeBuildScenes.Path + ".before", Text, level), (TeamForgeBuildScenes.Path + ".places", Text, Menu + " Assets/Menu.unity"));
                    yield return Until(() => Now() == Menu + " 1", "the teammate's list");
                    Assert.That(EditorBuildSettings.globalScenes[0].path, Is.EqualTo("Assets/Menu.unity"));

                    // Both add one before either has the other's. The files are not here, as when they are still on their way.
                    Edit((TeamForgeBuildScenes.Path, Text, Menu + " 1\n" + Boss + " 0"), (TeamForgeBuildScenes.Path + ".places", Text, Boss + " Assets/../Boss.unity"));
                    EditorBuildSettings.globalScenes = EditorBuildSettings.globalScenes.Append(new EditorBuildSettingsScene(open, true)).ToArray();
                    yield return Until(() => Now().Contains(Boss + " 0"), "the Scene that nobody can say the place of");
                    yield return Until(() => Now() == Shared() && Now().Contains(level) && Now().Contains(Boss + " 0"), "both Scenes for both");
                    Assert.That(teammate.AssetValue(TeamForgeBuildScenes.Reference, TeamForgeBuildScenes.Path + ".places"), Does.Contain(" " + open).And.Contain(Menu + " Assets/Menu.unity"));
                    Assert.That(EditorBuildSettings.globalScenes.Select(scene => scene.path), Has.Member("Assets/Menu.unity").And.None.Contain(".."));
                    Assert.That(EditorBuildSettings.globalScenes.Select(scene => scene.enabled), Is.EquivalentTo(new[] { true, true, false }));
                    Assert.That(teammate.Refusals, Is.Empty);
                }
            }
            finally { EditorBuildSettings.globalScenes = original; }
        }

        [UnityTest]
        public IEnumerator RealServer_AFirstChangeSaysWhatTheScenesOfABuildWere()
        {
            var original = EditorBuildSettings.globalScenes;
            try
            {
                using (var live = new SavedSceneSession(() => new GameObject("Rock"), delayMilliseconds: 60))
                {
                    var open = EditorSceneManager.GetActiveScene().path;
                    EditorBuildSettings.globalScenes = new[] { new EditorBuildSettingsScene(open, true) };
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-build-scenes-before");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");
                    for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                    EditorBuildSettings.globalScenes = Array.Empty<EditorBuildSettingsScene>();
                    yield return Until(() => live.Teammate.AssetValue(TeamForgeBuildScenes.Reference, TeamForgeBuildScenes.Path) == string.Empty, "the empty list");
                    Assert.That(live.Teammate.AssetValue(TeamForgeBuildScenes.Reference, TeamForgeBuildScenes.Path + ".before"),
                        Is.EqualTo(AssetDatabase.AssetPathToGUID(open) + " 1"));
                }
            }
            finally { EditorBuildSettings.globalScenes = original; }
        }

        private static string SettingsNamed(string property) => TeamForgeProjectSettings.References.First(reference =>
            TeamForgeProjectSettings.Of(reference) is { } settings && TeamForgeAssetEdits.Read(settings).ContainsKey(property));

        private static void SetNumber(Object settings, string path, float value)
        {
            using (var serialized = new SerializedObject(settings))
            {
                serialized.FindProperty(path).floatValue = value;
                serialized.ApplyModifiedProperties();
            }
        }

        [UnityTest]
        public IEnumerator RealServer_TimeInputAndQualityAreTheSameForEveryone()
        {
            const string longest = "Maximum Allowed Timestep", axis = "m_Axes.Array.data[0].gravity", shadows = "m_QualitySettings.Array.data[0].shadowDistance";
            var (time, input, quality) = (SettingsNamed(longest), SettingsNamed(axis), SettingsNamed(shadows));
            var before = Array.ConvertAll(new[] { (time, longest), (input, axis), (quality, shadows) },
                one => float.Parse(TeamForgeAssetEdits.Read(TeamForgeProjectSettings.Of(one.Item1))[one.Item2].Text, System.Globalization.CultureInfo.InvariantCulture));
            try
            {
                Assert.That(TeamForgeAssetEdits.Read(TeamForgeProjectSettings.Of(quality)).Keys, Has.None.EqualTo("m_CurrentQuality"), "Each looks at the level they like.");
                using (var live = new SavedSceneSession(() => new GameObject("Rock"), delayMilliseconds: 60))
                {
                    var teammate = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-settings");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");
                    for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(teammate.Assets, Is.Empty, "Nobody changed anything yet.");

                    SetNumber(TeamForgeProjectSettings.Of(input), axis, 7.5f);
                    SetNumber(TeamForgeProjectSettings.Of(quality), shadows, 33f);
                    yield return Until(() => teammate.AssetValue(input, axis) == "7.5" && teammate.AssetValue(quality, shadows) == "33", "both to be shared");
                    Assert.That(teammate.Assets[input].Keys, Is.EqualTo(new[] { axis }), "Only what changed goes out.");
                    Assert.That(teammate.Assets[quality].Keys, Is.EqualTo(new[] { shadows }));

                    teammate.EditAsset(time, TeamForgeProjectSettings.Of(time).GetType(), (longest, Number, "0.25"));
                    teammate.EditAsset(quality, TeamForgeProjectSettings.Of(quality).GetType(), (shadows, Number, "44"));
                    yield return Until(() => Time.maximumDeltaTime == 0.25f && TeamForgeAssetEdits.Read(TeamForgeProjectSettings.Of(quality))[shadows].Text == "44", "the teammate's");
                    for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(teammate.AssetValue(quality, shadows), Is.EqualTo("44"), "It is not sent back.");
                    Assert.That(teammate.Refusals, Is.Empty);
                }
            }
            finally
            {
                SetNumber(TeamForgeProjectSettings.Of(time), longest, before[0]);
                SetNumber(TeamForgeProjectSettings.Of(input), axis, before[1]);
                SetNumber(TeamForgeProjectSettings.Of(quality), shadows, before[2]);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_WhichRenderPipelineAndSortingAProjectHasIsTheSameForEveryone()
        {
            const string height = "m_TransparencySortAxis.y", pipeline = "m_CustomRenderPipeline";
            var graphics = SettingsNamed(height);
            var before = GraphicsSettings.transparencySortAxis;
            try
            {
                Assert.That(TeamForgeAssetEdits.Read(TeamForgeProjectSettings.Of(graphics)).Keys, Is.EquivalentTo(new[]
                    { pipeline, "m_TransparencySortMode", "m_TransparencySortAxis.x", height, "m_TransparencySortAxis.z" }), "Unity writes the others itself.");
                using (var live = new SavedSceneSession(() => new GameObject("Rock"), delayMilliseconds: 60))
                {
                    var teammate = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-graphics");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");
                    for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(teammate.Assets, Is.Empty, "Nobody changed anything yet.");
                    SetNumber(TeamForgeProjectSettings.Of(graphics), height, 0.5f);
                    yield return Until(() => teammate.AssetValue(graphics, height) == "0.5", "the axis to be shared");

                    // The asset of a pipeline that is not here waits; the rest does not.
                    LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("could not be applied: " + pipeline));
                    teammate.EditAsset(graphics, TeamForgeProjectSettings.Of(graphics).GetType(), ("m_TransparencySortAxis.x", Number, "0.25"),
                        (pipeline, TeamForgeComponentEdits.Reference, $"asset:{Boss}:11400000"));
                    yield return Until(() => GraphicsSettings.transparencySortAxis.x == 0.25f && teammate.IsAnswered, "the teammate's axis");
                    Assert.That(GraphicsSettings.defaultRenderPipeline == null, Is.True);
                    Assert.That(GraphicsSettings.transparencySortAxis.y, Is.EqualTo(0.5f));
                    for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(teammate.AssetValue(graphics, pipeline), Is.EqualTo($"asset:{Boss}:11400000"), "Nothing is sent back.");
                    Assert.That(teammate.Refusals, Is.Empty);
                }
            }
            finally { GraphicsSettings.transparencySortAxis = before; }
        }

        // In another Color Space, the same Scene looks different.
        [UnityTest, Category("Trial")]
        public IEnumerator RealServer_ColorSpaceNameAndSoundOfTheGameAreTheSameForEveryone()
        {
            const string space = "m_ActiveColorSpace", doppler = "Doppler Factor";
            var (player, sound) = (SettingsNamed(space), SettingsNamed(doppler));
            var (name, colors) = (PlayerSettings.productName, PlayerSettings.colorSpace);
            var factor = float.Parse(TeamForgeAssetEdits.Read(TeamForgeProjectSettings.Of(sound))[doppler].Text, System.Globalization.CultureInfo.InvariantCulture);
            var other = colors == ColorSpace.Linear ? ColorSpace.Gamma : ColorSpace.Linear;
            try
            {
                var shown = TeamForgeAssetEdits.Read(TeamForgeProjectSettings.Of(player)).Keys;
                Assert.That(shown, Is.SupersetOf(new[] { "companyName", "productName", "bundleVersion", "runInBackground", "defaultScreenWidth", "fullscreenMode" }));
                Assert.That(shown.Where(path => path.IndexOf("Key", StringComparison.OrdinalIgnoreCase) >= 0 || path.IndexOf("cloud", StringComparison.OrdinalIgnoreCase) >= 0), Is.Empty);
                Assert.That(TeamForgeAssetEdits.Read(TeamForgeProjectSettings.Of(sound)).Keys, Has.None.EqualTo("m_DSPBufferSize"));
                using (var live = new SavedSceneSession(() => new GameObject("Rock"), delayMilliseconds: 60))
                {
                    var teammate = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-player");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Rock")) != null, "the Session");
                    for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(teammate.Assets, Is.Empty, "Nobody changed anything yet.");

                    PlayerSettings.productName = "Our game";
                    SetNumber(TeamForgeProjectSettings.Of(sound), doppler, 0.5f);
                    yield return Until(() => teammate.AssetValue(player, "productName") == "Our game" && teammate.AssetValue(sound, doppler) == "0.5", "both to be shared");
                    Assert.That(teammate.Assets[player].Keys, Is.EqualTo(new[] { "productName" }), "Only what changed goes out.");
                    Assert.That(teammate.Assets[sound].Keys, Is.EqualTo(new[] { doppler }));

                    teammate.EditAsset(player, TeamForgeProjectSettings.Of(player).GetType(), (space, TeamForgeComponentEdits.Integer, ((int)other).ToString()));
                    yield return Until(() => PlayerSettings.colorSpace == other, "the teammate's Color Space");
                    for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(teammate.AssetValue(player, space), Is.EqualTo(((int)other).ToString()), "It is not sent back.");
                    Assert.That(teammate.Refusals, Is.Empty);
                }
            }
            finally
            {
                PlayerSettings.productName = name;
                PlayerSettings.colorSpace = colors;
                SetNumber(TeamForgeProjectSettings.Of(sound), doppler, factor);
            }
        }
    }
}
