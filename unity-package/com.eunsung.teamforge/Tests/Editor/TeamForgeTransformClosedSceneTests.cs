using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge.Tests
{
    // A Transform confirmed while its Scene is closed reaches the Scene when
    // it is opened again instead of being lost.
    public sealed class TeamForgeTransformClosedSceneTests
    {
        private const BindingFlags StaticNonPublic = BindingFlags.Static | BindingFlags.NonPublic;
        private const string Folder = "Assets/__TeamForgeTransformClosedSceneTests";
        private const string TargetName = "Closed Scene Target";

        [Test]
        public void TransformConfirmedWhileTheSceneIsClosedIsWrittenWhenItReopens()
        {
            using (var shared = new TeamForgeSharedEditorStateScope())
            {
                if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "__TeamForgeTransformClosedSceneTests");
                var path = $"{Folder}/{Guid.NewGuid():N}.unity";
                GameObject reopenedTarget = null;
                try
                {
                    var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    var target = new GameObject(TargetName);
                    SceneManager.MoveGameObjectToScene(target, scene);
                    target.transform.localPosition = new Vector3(2, 3, 5);
                    var laterRemoved = new GameObject("Removed before reopen");
                    SceneManager.MoveGameObjectToScene(laterRemoved, scene);
                    Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(laterRemoved, out var missing), Is.True);
                    UnityEngine.Object.DestroyImmediate(laterRemoved);
                    Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
                    var sceneId = AssetDatabase.AssetPathToGUID(path);
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var objectId), Is.True);
                    TeamForgeTransformSyncService.SelectionBaseline.Upsert(sceneId, objectId, string.Empty);

                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    var older = Pose(new Vector3(7, 11, 13));
                    var newest = Pose(new Vector3(17, 19, 23));
                    Receive(Applied(sceneId, objectId, newest, 3));
                    Receive(Applied(sceneId, missing, newest, 4));
                    Receive(Applied(sceneId, objectId, older, 2));
                    Assert.That(TeamForgeTransformSyncService.ClosedSceneTransformCount, Is.EqualTo(2),
                        "One held update each for the present and missing objects.");

                    var reopened = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                    reopenedTarget = reopened.GetRootGameObjects().Single(root => root.name == TargetName);

                    Assert.That(TeamForgeTransformState.Capture(reopenedTarget.transform).ApproximatelyEquals(newest),
                        Is.True, "The reopened Scene shows the latest shared pose, not the saved one.");
                    Assert.That(TeamForgeTransformSyncService.ClosedSceneTransformCount, Is.Zero);
                    Assert.That(TeamForgeDiagnostics.Snapshot(),
                        Does.Contain($"Applied 1 Transform change(s) confirmed while {reopened.name} was closed."));
                    Assert.That(TeamForgeDiagnostics.Snapshot(),
                        Does.Not.Contain($"Applied 2 Transform change(s) confirmed while {reopened.name} was closed."));
                }
                finally
                {
                    ((System.Collections.IDictionary)typeof(TeamForgeTransformSyncService)
                        .GetField("ClosedSceneTransforms", StaticNonPublic)
                        .GetValue(null)).Clear();
                    if (reopenedTarget != null)
                    {
                        Undo.ClearUndo(reopenedTarget);
                        Undo.ClearUndo(reopenedTarget.transform);
                    }
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    AssetDatabase.DeleteAsset(path);
                    if (AssetDatabase.IsValidFolder(Folder) && AssetDatabase.FindAssets(string.Empty, new[] { Folder }).Length == 0)
                        AssetDatabase.DeleteAsset(Folder);
                }
            }
        }

        private static TransformAppliedMessage Applied(
            string sceneId,
            string objectId,
            TeamForgeTransformState state,
            long revision) => new TransformAppliedMessage
        {
            type = "transform_applied",
            operationId = Guid.NewGuid().ToString("N"),
            userId = "closed-scene-peer",
            sceneId = sceneId,
            objectId = objectId,
            baseRevision = revision - 1,
            serverRevision = revision,
            localPosition = state.PositionDto(),
            localRotation = state.RotationDto(),
            localScale = state.ScaleDto(),
        };

        private static void Receive(TransformAppliedMessage message)
        {
            var method = typeof(TeamForgeTransformSyncService).GetMethod("HandleTransformApplied", StaticNonPublic);
            Assert.That(method, Is.Not.Null);
            method.Invoke(null, new object[] { message });
        }

        private static TeamForgeTransformState Pose(Vector3 position) => new TeamForgeTransformState
        {
            LocalPosition = position,
            LocalRotation = Quaternion.Euler(position.z, position.x, position.y),
            LocalScale = Vector3.one,
        };
    }
}
