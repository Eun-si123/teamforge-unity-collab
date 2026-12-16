using System;
using System.Collections;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge.Tests
{
    // Fast cases model the Play flag. The disposable Realtime E2E case below
    // deliberately drives the real Editor transition without domain reload.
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

        [Test]
        public void NewerMoveDuringPlayPreservesTheUnsavedChoiceAndOffersTheLatestPose()
        {
            using (var scene = new PlayModeScene())
            {
                scene.Target.transform.localPosition = new Vector3(31, 37, 41);
                EditorSceneManager.MarkSceneDirty(scene.Target.scene);
                var local = TeamForgeTransformState.Capture(scene.Target.transform);
                var newest = Pose(new Vector3(17, 19, 23));
                scene.Playing = true;
                scene.ReceiveSnapshot(4, new[] { scene.Applied(Pose(new Vector3(7, 11, 13)), 4) });
                scene.ReceiveApplied(newest, 5);
                scene.Playing = false;
                TeamForgeTransformSyncService.ApplyPlayModeDeferredTransforms();

                Assert.That(TeamForgeTransformState.Capture(scene.Target.transform).ApproximatelyEquals(local), Is.True);
                Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.EqualTo(1));
                TeamForgeSharedEditorStateScope.SetSingleSelection(scene.Target);
                Assert.That(TeamForgeTransformSyncService.ActiveSelectionCanKeepLocalTransform, Is.True);
                Assert.That(TeamForgeTransformSyncService.UseSharedTransformForActiveSelection(out var result), Is.True, result);
                Assert.That(TeamForgeTransformState.Capture(scene.Target.transform).ApproximatelyEquals(newest), Is.True);
                Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.Zero);
            }
        }

        [Test]
        public void PlaySnapshotKeepsReturnTimeConflictWhenReopenedSceneIsSavedBeforeUpdate()
        {
            using (var scene = new PlayModeScene())
            {
                const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
                var hierarchy = typeof(TeamForgeHierarchySyncService);
                var pending = (System.Collections.Generic.HashSet<string>)hierarchy
                    .GetField("ReopenedSceneIds", flags).GetValue(null);
                var first = scene.Applied(Pose(new Vector3(7, 11, 13)), 4);
                var newest = Pose(new Vector3(17, 19, 23));
                var local = new Vector3(31, 37, 41);
                scene.Playing = true;
                scene.ReceiveSnapshot(4, new[] { first });
                scene.ReceiveApplied(newest, 5);
                scene.Playing = false;
                scene.Target.transform.localPosition = local;
                EditorSceneManager.MarkSceneDirty(scene.Target.scene);
                // Model a reopen awaiting Hierarchy Update on return from Play.
                hierarchy.GetField("_wasConnected", flags).SetValue(null, true);
                hierarchy.GetField("_receivedSnapshot", flags).SetValue(null, true);
                pending.Add(first.sceneId);
                try
                {
                    TeamForgeTransformSyncService.ApplyPlayModeDeferredTransforms();
                    Assert.That(EditorSceneManager.SaveScene(scene.Target.scene), Is.True);
                    Assert.That(scene.Target.scene.isDirty, Is.False);
                    TeamForgeTransformSyncService.ApplyClosedSceneTransforms(scene.Target.scene);
                    Assert.That(scene.Target.transform.localPosition, Is.EqualTo(local));
                    Assert.That(TeamForgeTransformSyncService.HasProtectedUnsavedReopenPose(
                        first.sceneId, first.objectId), Is.True);
                }
                finally
                {
                    pending.Remove(first.sceneId);
                    hierarchy.GetField("_wasConnected", flags).SetValue(null, false);
                }
                TeamForgeSharedEditorStateScope.SetSingleSelection(scene.Target);
                Assert.That(TeamForgeTransformSyncService.UseSharedTransformForActiveSelection(out var result), Is.True, result);
                Assert.That(TeamForgeTransformState.Capture(scene.Target.transform).ApproximatelyEquals(newest), Is.True);
            }
        }

        [Test]
        public void EarlierRemoteWriteDoesNotMakeACleanSceneLookLocallyEdited()
        {
            using (var scene = new PlayModeScene())
            {
                var companion = new GameObject("Second Play Mode Target");
                SceneManager.MoveGameObjectToScene(companion, scene.Target.scene);
                Assert.That(EditorSceneManager.SaveScene(scene.Target.scene), Is.True);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(companion, out var id), Is.True);
                var move = Pose(new Vector3(7, 11, 13));
                var newest = Pose(new Vector3(17, 19, 23));
                var earlier = scene.Applied(move, 5);
                earlier.objectId = id;
                TeamForgeTransformSyncService.SelectionBaseline.Upsert(earlier.sceneId, id, string.Empty);
                scene.Playing = true;
                scene.ReceiveSnapshot(4, new[] { scene.Applied(move, 4) });
                scene.ReceiveApplied(earlier);
                scene.ReceiveApplied(newest, 6);
                scene.Playing = false;
                Assert.That(scene.Target.scene.isDirty, Is.False);
                TeamForgeTransformSyncService.ApplyPlayModeDeferredTransforms();

                Assert.That(TeamForgeTransformState.Capture(companion.transform).ApproximatelyEquals(move), Is.True);
                Assert.That(TeamForgeTransformState.Capture(scene.Target.transform).ApproximatelyEquals(newest), Is.True);
                Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.Zero);
            }
        }

        private PlayModeScene _actualPlayFixture;
        private bool _previousPlaySettingsEnabled;
        private EnterPlayModeOptions _previousPlaySettings;
        private Func<bool> _previousPlayOverride;

        [UnityTest]
        public IEnumerator RealPlayTransitionKeepsUnsavedEditorPoseAgainstSnapshotAndNewerMove()
        {
            if (!Application.isBatchMode ||
                Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") < 0)
                Assert.Ignore("Requires the disposable Unity Realtime E2E Editor project.");
            _previousPlaySettingsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            _previousPlaySettings = EditorSettings.enterPlayModeOptions;
            _previousPlayOverride = TeamForgeTransformSyncService.PlayModeOverrideForTests;
            var scene = _actualPlayFixture = new PlayModeScene();
            // Exercise the actual Editor transition, but keep this one
            // deterministic test separate from domain reload and reconnect.
            EditorSettings.enterPlayModeOptionsEnabled = true;
            EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
            TeamForgeTransformSyncService.PlayModeOverrideForTests = null;
            var local = Pose(new Vector3(31, 37, 41));
            scene.Target.transform.localPosition = local.LocalPosition;
            scene.Target.transform.localRotation = local.LocalRotation;
            EditorSceneManager.MarkSceneDirty(scene.Target.scene);
            var newest = Pose(new Vector3(17, 19, 23));
            Exception receiveFailure = null;
            var didEnter = false;
            var untouchedInPlay = false;
            var deferred = 0;
            yield return new EnterPlayMode(false);

            // Capture outcomes here, but evaluate assertions only after
            // leaving Play, so a failed check cannot strand the editor.
            try
            {
                didEnter = Application.isPlaying && EditorApplication.isPlaying;
                var playTarget = scene.FindCurrentRoot();
                var before = TeamForgeTransformState.Capture(playTarget.transform);
                scene.ReceiveSnapshot(4, new[] { scene.Applied(Pose(new Vector3(7, 11, 13)), 4) });
                scene.ReceiveApplied(newest, 5);
                deferred = TeamForgeTransformSyncService.PlayModeDeferredTransformCount;
                untouchedInPlay = TeamForgeTransformState.Capture(playTarget.transform).ApproximatelyEquals(before);
            }
            catch (Exception exception) { receiveFailure = exception; }

            yield return new ExitPlayMode();
            yield return null;
            Assert.That(receiveFailure, Is.Null, receiveFailure?.ToString());
            Assert.That(didEnter && !Application.isPlaying, Is.True);
            Assert.That(untouchedInPlay, Is.True);
            Assert.That(deferred, Is.EqualTo(1), "Both messages must have reached the real deferral path.");
            Assert.That(TeamForgeTransformSyncService.PlayModeDeferredTransformCount, Is.Zero,
                "The real EnteredEditMode callback should drain the queue.");
            var restored = scene.FindCurrentRoot();
            Assert.That(restored.scene.isDirty, Is.True);
            Assert.That(TeamForgeTransformState.Capture(restored.transform).ApproximatelyEquals(local), Is.True);
            Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.EqualTo(1));
            TeamForgeSharedEditorStateScope.SetSingleSelection(restored);
            Assert.That(TeamForgeTransformSyncService.UseSharedTransformForActiveSelection(out var result), Is.True, result);
            Assert.That(TeamForgeTransformState.Capture(restored.transform).ApproximatelyEquals(newest), Is.True);
            Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.Zero);
            Debug.Log("TeamForge verified actual Play-to-Edit transition and protected latest teammate pose.");
        }

        [UnityTearDown]
        public IEnumerator DisposeActualPlayFixture()
        {
            var scene = _actualPlayFixture;
            if (scene == null) yield break;
            // A failed entry or assertion must not open/delete an Editor
            // Scene from Play Mode or leave settings changed for other cases.
            if (EditorApplication.isPlaying || Application.isPlaying)
                yield return new ExitPlayMode();
            try
            {
                EditorSettings.enterPlayModeOptions = _previousPlaySettings;
                EditorSettings.enterPlayModeOptionsEnabled = _previousPlaySettingsEnabled;
                scene.Dispose();
            }
            finally
            {
                _actualPlayFixture = null;
                TeamForgeTransformSyncService.PlayModeOverrideForTests = _previousPlayOverride;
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

            internal GameObject FindCurrentRoot()
            {
                var current = SceneManager.GetSceneByPath(_path);
                if (!current.IsValid() || !current.isLoaded)
                    throw new InvalidOperationException("The disposable Play Mode Scene is not loaded.");
                var root = Array.Find(current.GetRootGameObjects(), target => target.name == "Play Mode Target");
                return root ?? throw new InvalidOperationException("The disposable Play Mode target disappeared.");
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
                ReceiveApplied(Applied(state, revision));

            internal void ReceiveApplied(TransformAppliedMessage message) =>
                Invoke("HandleTransformApplied", message);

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
