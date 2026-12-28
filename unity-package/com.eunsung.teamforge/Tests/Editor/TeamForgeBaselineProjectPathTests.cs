using System;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeBaselineProjectPathTests
    {
        [Test]
        public void ScenePathResolvesUnderTheOpenEditorProject()
        {
            var root = Directory.GetParent(Application.dataPath).FullName;
            Assert.That(TeamForgeBaselineFingerprint.ResolveProjectScenePath("Assets/Scenes/TeamForge 한글.unity"),
                Is.EqualTo(Path.Combine(root, "Assets", "Scenes", "TeamForge 한글.unity")));
        }

        [TestCase("save-before-open", "scene_baseline_mismatch")]
        [TestCase("save-after-open", "scene_baseline_mismatch")]
        [TestCase("dirty-after-open", "scene_unsaved_changes")]
        [TestCase("wrong-active", "scene_not_open")]
        [TestCase("activated-during-save", "")]
        [TestCase("clean", "")]
        [Category("Trial")] public void JoinRechecksTheSavedSceneAcrossSaveAndOpen(string change, string expectedCode)
        {
            var arguments = Environment.GetCommandLineArgs();
            if (!Application.isBatchMode ||
                (Array.IndexOf(arguments, "-teamforgeCiE2E") < 0 &&
                 Array.IndexOf(arguments, "-teamforgeCiLockContentionE2E") < 0))
                Assert.Ignore("Only replace Scenes in a disposable TeamForge Editor test project.");
            if (TeamForgeConnectionService.ConnectionDesired ||
                TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("Preserve active collaboration.");

            var prefix = "Assets/__TeamForgeJoin_" + Guid.NewGuid().ToString("N");
            var firstPath = prefix + "_a.unity";
            var secondPath = prefix + "_b.unity";
            try
            {
                var first = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.That(EditorSceneManager.SaveScene(first, firstPath), Is.True);
                var second = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                Assert.That(EditorSceneManager.SaveScene(second, secondPath), Is.True);
                // Batch Editors may refuse SetActiveScene. Use the inactive Scene as the invite target.
                var other = SceneManager.GetActiveScene();
                var target = other == first ? second : first;
                var path = target.path;
                var marker = new GameObject("Before");
                if (marker.scene != target) SceneManager.MoveGameObjectToScene(marker, target);
                if (other.isDirty) Assert.That(EditorSceneManager.SaveScene(other), Is.True);
                Assert.That(EditorSceneManager.SaveScene(target), Is.True);
                var expected = new TeamForgeSceneBaseline
                {
                    scenePath = path,
                    sceneGuid = AssetDatabase.AssetPathToGUID(path),
                    sha256 = TeamForgeBaselineFingerprint.HashBytes(
                        File.ReadAllBytes(TeamForgeBaselineFingerprint.ResolveProjectScenePath(path))),
                };
                Assert.That(TeamForgeBaselineFingerprint.TryValidateLocalScene(expected, false,
                    out var error, out var initialCode), Is.False);
                Assert.That(initialCode, Is.EqualTo("scene_not_open"), error);

                var saveBeforeOpen = change == "save-before-open";
                if (saveBeforeOpen)
                {
                    marker.name = "Edited";
                    EditorSceneManager.MarkSceneDirty(target);
                }
                else Assert.That(EditorSceneManager.CloseScene(target, true), Is.True);

                var opens = 0;
                var savedAfterOpen = false;
                var activatedDuringSave = false;
                bool ConfirmSave()
                {
                    if (saveBeforeOpen) return EditorSceneManager.SaveScene(target);
                    if (change == "activated-during-save")
                        activatedDuringSave = EditorSceneManager.OpenScene(path, OpenSceneMode.Single).IsValid();
                    return true;
                }
                void Open()
                {
                    opens++;
                    if (change == "wrong-active") return;
                    var opened = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                    if (change != "save-after-open" && change != "dirty-after-open") return;
                    opened.GetRootGameObjects()[0].name = "Edited";
                    EditorSceneManager.MarkSceneDirty(opened);
                    if (change == "save-after-open") savedAfterOpen = EditorSceneManager.SaveScene(opened);
                }

                var accepted = TeamForgeBaselineFingerprint.TryOpenExpectedScene(
                    ConfirmSave, () => true,
                    Open, out error, out var code, expected);
                Assert.That(code, Is.EqualTo(expectedCode), error);
                Assert.That(accepted, Is.EqualTo(change == "clean" || change == "activated-during-save"));
                Assert.That(opens, Is.EqualTo(saveBeforeOpen || change == "activated-during-save" ? 0 : 1));
                if (saveBeforeOpen)
                {
                    Assert.That(SceneManager.GetActiveScene(), Is.EqualTo(other));
                    Assert.That(marker.name, Is.EqualTo("Edited"));
                    Assert.That(target.isDirty, Is.False);
                }
                if (change == "save-after-open") Assert.That(savedAfterOpen, Is.True);
                if (change == "dirty-after-open") Assert.That(SceneManager.GetActiveScene().isDirty, Is.True);
                if (change == "activated-during-save") Assert.That(activatedDuringSave, Is.True);
                if (change == "clean" || change == "activated-during-save")
                    Assert.That(TeamForgeBaselineFingerprint.TryValidateLocalScene(expected, false, out error), Is.True, error);
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(firstPath);
                AssetDatabase.DeleteAsset(secondPath);
            }
        }
    }
}
