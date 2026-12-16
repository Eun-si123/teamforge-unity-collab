using System;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgePresenceSafetyTests
    {
        private const string TemporaryFolder = "Assets/__TeamForgePresenceSafetyTests";

        [Test]
        public void IdentityPresenceRegistryAndSelectionDoNotDirtySavedSceneOrCreateTransformUndo()
        {
            EnsureTemporaryFolder();
            var scenePath = $"{TemporaryFolder}/{Guid.NewGuid():N}.unity";
            Scene workingScene = default;
            GameObject previousSelection = Selection.activeGameObject;

            try
            {
                workingScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var gameObject = new GameObject("Presence Read Only");
                SceneManager.MoveGameObjectToScene(gameObject, workingScene);
                Assert.That(EditorSceneManager.SaveScene(workingScene, scenePath), Is.True);
                Assert.That(workingScene.isDirty, Is.False);
                Undo.IncrementCurrentGroup();
                var undoGroupBeforePresence = Undo.GetCurrentGroup();

                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(gameObject, out var objectId), Is.True);
                var registry = new TeamForgePresenceRegistry();
                Assert.That(
                    registry.ReplaceAll(new[] { ValidPresence(objectId) }, out var error),
                    Is.True,
                    error);
                Selection.activeGameObject = gameObject;

                Assert.That(workingScene.isDirty, Is.False);
                Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(undoGroupBeforePresence));
                Assert.That(workingScene.isDirty, Is.False);
            }
            finally
            {
                Selection.activeGameObject = previousSelection;
                if (workingScene.IsValid() && workingScene.isLoaded)
                {
                    workingScene = EditorSceneManager.NewScene(
                        NewSceneSetup.EmptyScene,
                        NewSceneMode.Single);
                }
                AssetDatabase.DeleteAsset(scenePath);
                if (AssetDatabase.IsValidFolder(TemporaryFolder) &&
                    AssetDatabase.FindAssets(string.Empty, new[] { TemporaryFolder }).Length == 0)
                {
                    AssetDatabase.DeleteAsset(TemporaryFolder);
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RemoteSelectionDoesNotFollowAnObjectIntoAnotherLoadedScene(bool warmCache)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("Preserve an existing session.");

            var previousScene = SceneManager.GetActiveScene();
            var hasUntitled = false;
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var open = SceneManager.GetSceneAt(i);
                if (open.isDirty) Assert.Ignore("Preserve open Scenes with unsaved edits.");
                if (open.isLoaded && string.IsNullOrEmpty(open.path)) hasUntitled = true;
            }
            var replaceEmptyUntitled = hasUntitled && SceneManager.sceneCount == 1 &&
                previousScene.IsValid() && previousScene.isLoaded && previousScene.rootCount == 0;
            if (hasUntitled && !replaceEmptyUntitled)
                Assert.Ignore("Save or close untitled Scenes with user content before running this fixture.");

            EnsureTemporaryFolder();
            var sourcePath = $"{TemporaryFolder}/{Guid.NewGuid():N}.unity";
            var destinationPath = $"{TemporaryFolder}/{Guid.NewGuid():N}.unity";
            var userId = "presence-" + Guid.NewGuid().ToString("N");
            var previousSelection = Selection.objects;
            Scene source = default;
            Scene destination = default;
            try
            {
                // Unity refuses additive creation with an untitled Scene loaded.
                // Replace only a single clean, empty untitled Scene; save the
                // source before adding the destination.
                source = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,
                    replaceEmptyUntitled ? NewSceneMode.Single : NewSceneMode.Additive);
                Assert.That(source.IsValid() && source.isLoaded, Is.True, "Fixture source must be loaded.");
                if (SceneManager.GetActiveScene() != source)
                    SceneManager.SetActiveScene(source);
                Assert.That(SceneManager.GetActiveScene(), Is.EqualTo(source), "Fixture source must be active.");
                var target = new GameObject("Shared selection");
                Assert.That(EditorSceneManager.SaveScene(source, sourcePath), Is.True);
                destination = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                Assert.That(destination.IsValid() && destination.isLoaded, Is.True, "Fixture destination must be loaded.");
                if (SceneManager.GetActiveScene() != destination)
                    SceneManager.SetActiveScene(destination);
                Assert.That(SceneManager.GetActiveScene(), Is.EqualTo(destination), "Fixture destination must be active.");
                var sentinel = new GameObject("Do not change my selection");
                Assert.That(EditorSceneManager.SaveScene(destination, destinationPath), Is.True);
                var sourceId = AssetDatabase.AssetPathToGUID(sourcePath);
                var destinationId = AssetDatabase.AssetPathToGUID(destinationPath);
                Selection.activeGameObject = target;
                var before = CaptureCurrentPresence();
                Assert.That(before.sceneId, Is.EqualTo(sourceId));
                Assert.That(before.selectedObjectId, Is.Not.Empty);

                var member = ValidPresence(before.selectedObjectId);
                member.userId = userId;
                member.sceneId = sourceId;
                if (warmCache)
                {
                    Assert.That(TeamForgePresenceService.TryResolveRemoteSelection(member, out var resolved), Is.True);
                    Assert.That(resolved, Is.SameAs(target), "The selected Scene need not be active.");
                }
                member.sceneId = destinationId;
                Assert.That(TeamForgePresenceService.TryResolveRemoteSelection(member, out _), Is.False);
                member.sceneId = sourceId;
                Assert.That(TeamForgePresenceService.Registry.Upsert(member, out var error), Is.True, error);

                SceneManager.MoveGameObjectToScene(target, destination);
                Assert.That(Selection.activeGameObject, Is.SameAs(target));
                Assert.That(CaptureCurrentPresence().selectedObjectId, Is.Not.EqualTo(before.selectedObjectId));
                Selection.activeGameObject = sentinel;
                var undoGroup = Undo.GetCurrentGroup();
                Assert.That(TeamForgePresenceService.TryFrameRemoteSelection(userId), Is.False);
                Assert.That(Selection.activeGameObject, Is.SameAs(sentinel));
                Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(undoGroup));
                Assert.That(TeamForgePresenceService.TryResolveRemoteSelection(member, out var stale), Is.False);
                Assert.That(stale, Is.Null);

                Assert.That(EditorSceneManager.SaveScene(source), Is.True);
                Assert.That(EditorSceneManager.SaveScene(destination), Is.True);
                Selection.activeGameObject = target;
                var fresh = CaptureCurrentPresence();
                Assert.That(fresh.selectedObjectId, Is.Not.Empty);
                Assert.That(fresh.selectedObjectId, Is.Not.EqualTo(before.selectedObjectId));
                Assert.That(fresh.sceneId, Is.EqualTo(destinationId));
            }
            finally
            {
                TeamForgePresenceService.Registry.Remove(userId);
                Selection.objects = previousSelection;
                if (replaceEmptyUntitled && source.IsValid() && source.isLoaded)
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                else
                {
                    if (previousScene.IsValid() && previousScene.isLoaded) SceneManager.SetActiveScene(previousScene);
                    if (destination.IsValid() && destination.isLoaded) EditorSceneManager.CloseScene(destination, true);
                    if (source.IsValid() && source.isLoaded) EditorSceneManager.CloseScene(source, true);
                }
                AssetDatabase.DeleteAsset(sourcePath);
                AssetDatabase.DeleteAsset(destinationPath);
                if (AssetDatabase.IsValidFolder(TemporaryFolder) &&
                    AssetDatabase.FindAssets(string.Empty, new[] { TemporaryFolder }).Length == 0)
                    AssetDatabase.DeleteAsset(TemporaryFolder);
            }
        }

        internal static PresenceUpdateMessage CaptureCurrentPresence(string userId = "observer")
        {
            var sample = typeof(TeamForgePresenceService).GetMethod("CaptureSample",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).Invoke(null, null);
            return (PresenceUpdateMessage)sample.GetType().GetMethod("ToMessage")
                .Invoke(sample, new object[] { userId });
        }

        [Test]
        public void SelectionBoundsRefreshInactiveDisabledAndRemovedRenderersBetweenDraws()
        {
            var scene = EditorSceneManager.NewPreviewScene();
            GameObject root = null;
            GameObject child = null;
            try
            {
                root = GameObject.CreatePrimitive(PrimitiveType.Cube);
                SceneManager.MoveGameObjectToScene(root, scene);
                child = GameObject.CreatePrimitive(PrimitiveType.Cube);
                SceneManager.MoveGameObjectToScene(child, scene);
                child.transform.SetParent(root.transform, false);
                child.transform.localPosition = Vector3.right * 10;
                var parentBounds = root.GetComponent<Renderer>().bounds;
                var renderer = child.GetComponent<Renderer>();
                Bounds CheckCombined()
                {
                    var expected = parentBounds;
                    expected.Encapsulate(renderer.bounds);
                    Assert.That(expected.size.x, Is.GreaterThan(parentBounds.size.x));
                    Assert.That(TeamForgePresenceService.CalculateBounds(root), Is.EqualTo(expected));
                    return expected;
                }

                child.SetActive(false);
                CheckCombined();
                child.SetActive(true);
                renderer.enabled = false;
                var disabled = CheckCombined();

                renderer.enabled = true;
                child.transform.localPosition = Vector3.left * 5;
                Assert.That(TeamForgePresenceService.CalculateBounds(child), Is.EqualTo(renderer.bounds));
                Assert.That(CheckCombined(), Is.Not.EqualTo(disabled));

                UnityEngine.Object.DestroyImmediate(child);
                Assert.That(TeamForgePresenceService.CalculateBounds(root), Is.EqualTo(parentBounds));
                UnityEngine.Object.DestroyImmediate(root.GetComponent<Renderer>());
                root.transform.position = Vector3.up * 3;
                var size = HandleUtility.GetHandleSize(root.transform.position) * 0.25f;
                Assert.That(TeamForgePresenceService.CalculateBounds(root),
                    Is.EqualTo(new Bounds(root.transform.position, Vector3.one * size)));
            }
            finally
            {
                if (child != null) UnityEngine.Object.DestroyImmediate(child);
                if (root != null) UnityEngine.Object.DestroyImmediate(root);
                EditorSceneManager.ClosePreviewScene(scene);
            }
        }

        private static PresenceRecord ValidPresence(string objectId)
        {
            return new PresenceRecord
            {
                userId = "editor-a",
                connectionId = "connection-a",
                displayName = "Editor A",
                color = "#64B5F6",
                sceneId = "scene-guid",
                sceneName = "SampleScene",
                selectedObjectId = objectId,
                selectedObjectName = "Presence Read Only",
                hasSceneView = true,
                cameraPosition = new TeamForgeVector3Dto(),
                cameraRotation = new TeamForgeQuaternionDto { w = 1 },
                cameraPivot = new TeamForgeVector3Dto(),
                cameraSize = 10,
                cameraOrthographic = false,
                activity = "Selecting",
                lastHeartbeatUnixMs = 1786000000000,
            };
        }

        private static void EnsureTemporaryFolder()
        {
            if (!AssetDatabase.IsValidFolder(TemporaryFolder))
            {
                AssetDatabase.CreateFolder("Assets", "__TeamForgePresenceSafetyTests");
            }
        }
    }
}
