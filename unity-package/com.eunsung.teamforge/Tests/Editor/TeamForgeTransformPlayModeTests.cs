using System;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge.Tests
{
    // EditMode tests cannot enter Play Mode, so the service's Play Mode flag is
    // stood in for while server-confirmed Transforms arrive.
    public sealed class TeamForgeTransformPlayModeTests
    {
        private const string Folder = "Assets/__TeamForgeTransformPlayModeTests";

        [Test]
        public void TransformsConfirmedDuringPlayModeReachTheEditorSceneAfterwardNewestFirst()
        {
            using (var scene = new PlayModeScene())
            {
                var middle = Pose(new Vector3(7, 11, 13));
                var newest = Pose(new Vector3(17, 19, 23));
                var before = TeamForgeTransformState.Capture(scene.Target.transform);

                scene.Playing = true;
                scene.ReceiveApplied(middle, 2);
                scene.ReceiveApplied(newest, 3);

                Assert.That(TeamForgeTransformState.Capture(scene.Target.transform).ApproximatelyEquals(before),
                    Is.True, "Nothing is written to the Scene while Play Mode owns it.");
                Assert.That(TeamForgeTransformSyncService.PlayModeDeferredTransformCount, Is.EqualTo(1),
                    "Only the newest confirmed Transform per object is held.");

                TeamForgeTransformSyncService.ApplyPlayModeDeferredTransforms();
                Assert.That(TeamForgeTransformSyncService.PlayModeDeferredTransformCount, Is.EqualTo(1),
                    "Nothing is written while Play Mode is still active.");

                scene.Playing = false;
                TeamForgeTransformSyncService.ApplyPlayModeDeferredTransforms();

                Assert.That(TeamForgeTransformState.Capture(scene.Target.transform).ApproximatelyEquals(newest),
                    Is.True, "Back in Edit Mode the Editor Scene shows the latest authority.");
                Assert.That(TeamForgeTransformSyncService.PlayModeDeferredTransformCount, Is.Zero);
            }
        }

        [Test]
        public void ANewSnapshotReplacesWhatPlayModeWasHolding()
        {
            using (var scene = new PlayModeScene())
            {
                var before = TeamForgeTransformState.Capture(scene.Target.transform);
                var snapshotPose = Pose(new Vector3(29, 31, 37));

                scene.Playing = true;
                scene.ReceiveApplied(Pose(new Vector3(7, 11, 13)), 2);
                scene.ReceiveSnapshot(4, Array.Empty<TransformAppliedMessage>());
                Assert.That(TeamForgeTransformSyncService.PlayModeDeferredTransformCount, Is.Zero,
                    "A snapshot is the whole authority, so an older held edit is dropped.");

                scene.ReceiveSnapshot(5, new[] { scene.Applied(snapshotPose, 5) });
                Assert.That(TeamForgeTransformState.Capture(scene.Target.transform).ApproximatelyEquals(before),
                    Is.True);
                Assert.That(TeamForgeTransformSyncService.PlayModeDeferredTransformCount, Is.EqualTo(1));

                scene.Playing = false;
                TeamForgeTransformSyncService.ApplyPlayModeDeferredTransforms();

                Assert.That(TeamForgeTransformState.Capture(scene.Target.transform).ApproximatelyEquals(snapshotPose),
                    Is.True);
                Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.Zero);
            }
        }

        private static TeamForgeTransformState Pose(Vector3 position) => new TeamForgeTransformState
        {
            LocalPosition = position,
            LocalRotation = Quaternion.Euler(position.z, position.x, position.y),
            LocalScale = Vector3.one,
        };

        private sealed class PlayModeScene : IDisposable
        {
            private readonly TeamForgeSharedEditorStateScope _shared = new TeamForgeSharedEditorStateScope();
            private readonly string _path;
            private readonly string _sceneId;
            private readonly string _objectId;
            private bool _playing;

            internal GameObject Target { get; }

            internal bool Playing
            {
                set
                {
                    _playing = value;
                    TeamForgeTransformSyncService.PlayModeOverrideForTests = () => _playing;
                }
            }

            internal PlayModeScene()
            {
                if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "__TeamForgeTransformPlayModeTests");
                _path = $"{Folder}/{Guid.NewGuid():N}.unity";
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Target = new GameObject("Play Mode Target");
                SceneManager.MoveGameObjectToScene(Target, scene);
                Target.transform.localPosition = new Vector3(2, 3, 5);
                Assert.That(EditorSceneManager.SaveScene(scene, _path), Is.True);
                _sceneId = AssetDatabase.AssetPathToGUID(_path);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(Target, out _objectId), Is.True);
                TeamForgeTransformSyncService.SelectionBaseline.Upsert(_sceneId, _objectId, string.Empty);
                Playing = false;
            }

            internal TransformAppliedMessage Applied(TeamForgeTransformState state, long revision) =>
                new TransformAppliedMessage
                {
                    type = "transform_applied",
                    operationId = Guid.NewGuid().ToString("N"),
                    userId = "play-mode-peer",
                    sceneId = _sceneId,
                    objectId = _objectId,
                    baseRevision = revision - 1,
                    serverRevision = revision,
                    localPosition = state.PositionDto(),
                    localRotation = state.RotationDto(),
                    localScale = state.ScaleDto(),
                };

            internal void ReceiveApplied(TeamForgeTransformState state, long revision) =>
                Invoke("HandleTransformApplied", Applied(state, revision));

            internal void ReceiveSnapshot(long revision, TransformAppliedMessage[] transforms) =>
                Invoke("HandleTransformSnapshot", JsonUtility.ToJson(new TransformSnapshotMessage
                {
                    type = "transform_snapshot",
                    serverRevision = revision,
                    transforms = transforms,
                    locks = Array.Empty<TeamForgeLockRecord>(),
                }));

            private static void Invoke(string name, object argument)
            {
                var method = typeof(TeamForgeTransformSyncService).GetMethod(
                    name, BindingFlags.NonPublic | BindingFlags.Static);
                Assert.That(method, Is.Not.Null, name);
                method.Invoke(null, new[] { argument });
            }

            public void Dispose()
            {
                TeamForgeTransformSyncService.PlayModeOverrideForTests = null;
                ((System.Collections.IDictionary)typeof(TeamForgeTransformSyncService)
                    .GetField("PlayModeDeferredTransforms", BindingFlags.NonPublic | BindingFlags.Static)
                    .GetValue(null)).Clear();
                if (Target != null)
                {
                    Undo.ClearUndo(Target);
                    Undo.ClearUndo(Target.transform);
                }
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(_path);
                if (AssetDatabase.IsValidFolder(Folder) && AssetDatabase.FindAssets(string.Empty, new[] { Folder }).Length == 0)
                    AssetDatabase.DeleteAsset(Folder);
                _shared.Dispose();
            }
        }
    }
}
