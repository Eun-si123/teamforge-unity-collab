using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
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
    // One real Unity Editor and a Node peer over the production WebSocket
    // transport. This does not constitute two-Unity or physical PC evidence.
    public sealed partial class TeamForgeColliderLiveE2ETests
    {
        private const string Folder = "Assets/__TeamForgeM1E2E";
        private CleanupState _cleanup;
        private string _diagnostics = string.Empty;

        private sealed class CleanupState
        {
            internal TeamForgeConnectionSettings Settings;
            internal string OriginalSettings;
            internal bool WasOptedIn;
            internal string DescriptorPath;
            internal byte[] OriginalDescriptor;
            internal string ScenePath;
            internal string AdditiveScenePath;
            internal string PrefabPath;
        }

        [UnityTest]
        public IEnumerator RealServer_ContinuousColliderUndoRemoteApplyAndReconnectRecovery()
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeComponentE2E") >= 0 &&
                TeamForgeColliderRequestLifecycleTests.RequestLateSdkReload())
            {
                yield return new WaitForDomainReload();
                TeamForgeColliderRequestLifecycleTests.VerifyLateSdkReload();
            }
            var enabled = false;
            var exerciseAutomaticReconnect = false;
            var exercisePrefabPlacement = false;
            foreach (var argument in Environment.GetCommandLineArgs())
            {
                if (string.Equals(argument, "-teamforgeComponentE2E", StringComparison.OrdinalIgnoreCase)) enabled = true;
                if (string.Equals(argument, "-teamforgeComponentAutoReconnect", StringComparison.OrdinalIgnoreCase))
                    exerciseAutomaticReconnect = true;
                if (string.Equals(argument, "-teamforgePrefabPlacementE2E", StringComparison.OrdinalIgnoreCase))
                    exercisePrefabPlacement = true;
            }
            exercisePrefabPlacement |= exerciseAutomaticReconnect;
            if (!enabled) Assert.Ignore("Production Collider E2E requires the isolated Node fixture and -teamforgeComponentE2E.");

            for (var index = 0; index < SceneManager.sceneCount; index++)
            {
                var openScene = SceneManager.GetSceneAt(index);
                if (openScene.IsValid() && openScene.isLoaded && openScene.isDirty)
                    Assert.Ignore("M1 E2E requires clean open Scenes before creating its disposable test Scene.");
            }

            var settings = TeamForgeConnectionService.Settings;
            var originalSettings = EditorJsonUtility.ToJson(settings);
            var wasOptedIn = TeamForgeConnectionService.ComponentPropertySyncOptIn;
            var projectRoot = Directory.GetParent(Application.dataPath).FullName;
            var descriptorPath = Path.Combine(projectRoot, "ProjectSettings", "TeamForgeProject.json");
            var originalDescriptor = File.Exists(descriptorPath) ? File.ReadAllBytes(descriptorPath) : null;
            var fixtureRoot = Path.GetFullPath(Path.Combine(projectRoot, "..", "test-results", "component-e2e"));
            var scenePath = string.Empty;
            _cleanup = new CleanupState
            {
                Settings = settings, OriginalSettings = originalSettings, WasOptedIn = wasOptedIn,
                DescriptorPath = descriptorPath, OriginalDescriptor = originalDescriptor,
            };
            // Disconnect also clears ResumeAfterAssemblyReload. Snapshot all
            // original settings and arm asynchronous cleanup before that mutation.
            BeginCleanupDisconnect();
            yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                10, "Disconnect before M1 E2E");
            var messages = new List<string>();
            var snapshots = new List<TeamForgeComponentMessage>();
            Action<string, string> capture = (type, json) =>
            {
                if (type == "component_property_applied") messages.Add(json);
                if (type == "component_snapshot") snapshots.Add(JsonUtility.FromJson<TeamForgeComponentMessage>(json));
            };
            TeamForgeConnectionService.ComponentMessageReceived += capture;
            var releases = new List<LockReleasedMessage>();
            Action<string, string> captureRelease = (type, json) =>
            {
                if (type == "lock_released") releases.Add(TeamForgeProtocol.Deserialize<LockReleasedMessage>(json));
            };
            TeamForgeConnectionService.TransformMessageReceived += captureRelease;
            var passed = false;
            try
            {
                Assert.That(TeamForgeColliderSyncService.LeaveScene(true, out var error), Is.True, error);
                TeamForgeColliderSyncService.AutomaticAdmission = true;
                Assert.That(TeamForgeConnectionService.TrySetComponentPropertySyncOptIn(true, out error), Is.True, error);
                Selection.activeObject = null;
                if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "__TeamForgeM1E2E");
                scenePath = Folder + "/" + Guid.NewGuid().ToString("N") + ".unity";
                _cleanup.ScenePath = scenePath;
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var owner = new GameObject("M1 production Collider target");
                var box = owner.AddComponent<BoxCollider>();
                var sphere = owner.AddComponent<SphereCollider>();
                if (exercisePrefabPlacement)
                {
                    _cleanup.PrefabPath = Path.ChangeExtension(scenePath, ".prefab");
                    PreparePrefabFixture(_cleanup.PrefabPath);
                }
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                AssetDatabase.ImportAsset(scenePath, ImportAssetOptions.ForceSynchronousImport);
                Assert.That(TeamForgeWp6SceneInventory.TryCapture(scene, out var inventory, out error), Is.True, error);
                Assert.That(TeamForgeWp6ComponentIdentity.TryCapture(box, out var boxId, out error), Is.True, error);

                Assert.That(TeamForgeWp6ComponentIdentity.TryCapture(sphere, out var sphereId, out error), Is.True, error);

                if (exercisePrefabPlacement)
                    Assert.That(AssetDatabase.CopyAsset(scenePath, _cleanup.PrefabPath + ".unity"), Is.True);
                Directory.CreateDirectory(fixtureRoot);
                var request = new FixtureRequest
                {
                    scenePath = scenePath, sceneId = inventory.SceneId,
                    objectId = boxId.ObjectId, componentId = boxId.ComponentId,
                    typeName = boxId.TypeName, unityVersion = Application.unityVersion,
                    exerciseAutomaticReconnect = exerciseAutomaticReconnect, prefabPath = _cleanup.PrefabPath,
                };
                var identities = new StringBuilder(); var properties = new StringBuilder();
                foreach (var observation in inventory.Observations)
                {
                    if (identities.Length > 0) identities.Append(',');
                    identities.Append(JsonUtility.ToJson(new IdentityRow
                    { objectId = observation.ObjectId, componentId = observation.ComponentId, typeName = observation.TypeName }));
                    foreach (var property in observation.Properties)
                    {
                        if (properties.Length > 0) properties.Append(',');
                        properties.Append(TeamForgeColliderProperty.FromObservation(observation, property).ToWireJson(false));
                    }
                }
                var requestJson = JsonUtility.ToJson(request);
                requestJson = requestJson.Substring(0, requestJson.Length - 1) + ",\"components\":[" + identities +
                    "],\"properties\":[" + properties + "]}";
                WriteAtomic(Path.Combine(fixtureRoot, "request.json"), requestJson);
                var readyPath = Path.Combine(fixtureRoot, "ready.json");
                yield return Wait(() => File.Exists(readyPath), 90, "Node signed Scene fixture publication");
                var ready = JsonUtility.FromJson<FixtureReady>(File.ReadAllText(readyPath));
                Assert.That(ready, Is.Not.Null);
                Assert.That(ready.serverAddress, Does.StartWith("http://127.0.0.1:"));
                Assert.That(TeamForgeProjectValidation.TryValidateDescriptor(ready.descriptor, out error), Is.True, error);
                File.WriteAllText(descriptorPath, JsonUtility.ToJson(ready.descriptor), new UTF8Encoding(false));
                TeamForgeProjectService.ReloadDescriptor();

                settings.ServerAddress = ready.serverAddress; settings.RealtimePath = "ws";
                settings.UserId = "ci-m1-unity"; settings.UserName = "CI M1 Unity";
                settings.UserColorHtml = "#E57373"; settings.ProjectId = ready.projectId; settings.SessionId = ready.sessionId;
                settings.AuthenticationToken = string.Empty; settings.AutoReconnect = false;
                settings.ConnectionTimeoutSeconds = 10; settings.ResumeAfterAssemblyReload = false;
                settings.LogLevel = TeamForgeLogLevel.Info; settings.SaveSettings();
                TeamForgeConnectionService.Connect();
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Connected &&
                    TeamForgeConnectionService.ComponentPropertySyncAvailable && TeamForgeProjectService.RegistrySnapshotReceived &&
                    TeamForgeHierarchySyncService.SnapshotReady, 30, "Production M1 connection and Project/Hierarchy registry");
                Assert.That(TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out _, out error), Is.True, error);
                // Nothing joins by itself in a new Session, whose Colliders are
                // shared with the other Components. This one begins as those of
                // earlier versions did.
                Assert.That(TeamForgeColliderSyncService.SharesWithOtherComponents, Is.True);
                Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out error), Is.True, error);
                yield return Wait(() => TeamForgeColliderSyncService.Ready, 30,
                    "Signed Collider Scene admission and Editor snapshot apply");
                Assert.That(TeamForgeColliderSyncService.SceneId, Is.EqualTo(inventory.SceneId));
                // No other join or new Scene seed. Exercise the production
                // Play callbacks before the first real Inspector commit.
                var connection = TeamForgeConnectionService.ConnectionId;
                Assert.That(connection, Is.Not.Empty);
                Assert.That(snapshots, Has.Count.EqualTo(1));
                Assert.That(scene.isDirty, Is.False);
                var playTrace = new StringBuilder();
                void TraceHierarchy() => playTrace.Append(" hierarchy-ready=")
                    .Append(TeamForgeHierarchySyncService.SnapshotReady).Append(" awaiting-reopen=")
                    .Append(TeamForgeHierarchySyncService.IsAwaitingReopenTransform(inventory.SceneId));
                void TracePlay(PlayModeStateChange state)
                {
                    playTrace.Append(" ").Append(state);
                    if (state == PlayModeStateChange.EnteredEditMode) TraceHierarchy();
                }
                void TraceClose(Scene closing, bool _) =>
                    playTrace.Append(closing == scene ? " close-original" : " close-other");
                void TraceOpen(Scene opened, OpenSceneMode _) =>
                    playTrace.Append(opened.path == scenePath ? " open-expected" : " open-other");
                EditorApplication.playModeStateChanged += TracePlay;
                EditorSceneManager.sceneClosing += TraceClose;
                EditorSceneManager.sceneOpened += TraceOpen;
                var oldEnabled = EditorSettings.enterPlayModeOptionsEnabled;
                var oldOptions = EditorSettings.enterPlayModeOptions;
                try
                {
                    EditorSettings.enterPlayModeOptionsEnabled = true;
                    EditorSettings.enterPlayModeOptions =
                        EnterPlayModeOptions.DisableSceneReload | EnterPlayModeOptions.DisableDomainReload;
                    yield return new EnterPlayMode(false);
                    var paused = EditorApplication.isPlaying && !TeamForgeColliderSyncService.Ready &&
                        !TeamForgeColliderSyncService.IsSceneEditReady(inventory.SceneId) && snapshots.Count == 1;
                    yield return new ExitPlayMode();
                    Assert.That(paused, Is.True, "No Collider traffic or readiness in private Play.");
                }
                finally
                {
                    EditorApplication.playModeStateChanged -= TracePlay;
                    EditorSceneManager.sceneClosing -= TraceClose;
                    EditorSceneManager.sceneOpened -= TraceOpen;
                    EditorSettings.enterPlayModeOptions = oldOptions;
                    EditorSettings.enterPlayModeOptionsEnabled = oldEnabled;
                }
                var restored = SceneManager.GetActiveScene();
                playTrace.Append(restored == scene ? " same-handle" : " restored-handle");
                TraceHierarchy();
                Debug.Log("TeamForge clean Collider Play lifecycle:" + playTrace);
                // A backup restore may replace Unity's in-memory Scene and
                // Components. Require the original saved asset and identities.
                Assert.That(restored.IsValid() && restored.isLoaded && !restored.isDirty, Is.True);
                Assert.That(restored.path, Is.EqualTo(scenePath));
                Assert.That(AssetDatabase.AssetPathToGUID(restored.path), Is.EqualTo(inventory.SceneId));
                scene = restored;
                yield return Wait(() => TeamForgeColliderSyncService.IsSceneEditReady(inventory.SceneId) &&
                    TeamForgeColliderSyncService.Ready && snapshots.Count > 1, 20,
                    "Automatic Collider return from clean Play:" + playTrace);
                Assert.That(SceneManager.GetActiveScene(), Is.EqualTo(restored));
                Assert.That(snapshots, Has.Count.EqualTo(2));
                Assert.That(snapshots[1].requestId, Is.Not.EqualTo(snapshots[0].requestId));
                Assert.That(snapshots[1].sceneId, Is.EqualTo(inventory.SceneId));
                Assert.That(snapshots[1].epoch, Is.EqualTo(snapshots[0].epoch));
                Assert.That(snapshots[1].snapshotHash, Is.EqualTo(snapshots[0].snapshotHash));
                Assert.That(TeamForgeConnectionService.ConnectionId, Is.EqualTo(connection));
                Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.Zero);
                Assert.That(messages, Is.Empty);
                owner = scene.GetRootGameObjects()[0];
                box = owner.GetComponent<BoxCollider>();
                sphere = owner.GetComponent<SphereCollider>();
                Assert.That(TeamForgeWp6ComponentIdentity.TryCapture(box, out var restoredBox, out error), Is.True, error);
                Assert.That(TeamForgeWp6ComponentIdentity.TryCapture(sphere, out var restoredSphere, out error), Is.True, error);
                Assert.That(restoredBox.ObjectId, Is.EqualTo(boxId.ObjectId));
                Assert.That(restoredBox.ComponentId, Is.EqualTo(boxId.ComponentId));
                Assert.That(restoredSphere.ObjectId, Is.EqualTo(sphereId.ObjectId));
                Assert.That(restoredSphere.ComponentId, Is.EqualTo(sphereId.ComponentId));
                // Edit before the lock arrives, then deliberately type the
                // rolled-back value again once selected. Neither a grant alone
                // nor a passive value match may resubmit recovery.
                void TypeRadius(float radius)
                {
                    Undo.IncrementCurrentGroup();
                    using (var inspector = new SerializedObject(sphere))
                    {
                        inspector.Update();
                        inspector.FindProperty("m_Radius").floatValue = radius;
                        Assert.That(inspector.ApplyModifiedProperties(), Is.True);
                    }
                    Undo.FlushUndoRecordObjects();
                    Undo.IncrementCurrentGroup();
                }
                Assert.That(TeamForgeAuthorityView.Current.Locks.TryGet(inventory.SceneId, sphereId.ObjectId, out _), Is.False);
                TypeRadius(1.5f);
                yield return Wait(() => TeamForgeColliderSyncService.RecoveryCount == 1 && sphere.radius == 0.5f,
                    10, "No lock: roll back and preserve the ordinary Inspector edit");
                Selection.activeGameObject = owner;
                yield return Wait(OwnsSelectedLock, 15, "Unity Collider GameObject lock");
                void ObserveNow()
                {
                    const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
                    var service = typeof(TeamForgeColliderSyncService);
                    service.GetField("_nextObservation", flags).SetValue(null, 0d);
                    service.GetMethod("Update", flags).Invoke(null, null);
                }
                ObserveNow();
                Assert.That(sphere.radius, Is.EqualTo(0.5f));
                Assert.That(TeamForgeColliderSyncService.Pending, Is.False);
                sphere.radius = 1.5f;
                ObserveNow();
                Assert.That(messages, Is.Empty);
                Assert.That(TeamForgeColliderSyncService.Pending, Is.False);
                Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.EqualTo(1));
                sphere.radius = 0.5f;
                TypeRadius(1.5f);
                yield return Wait(() => messages.Count > 0 && !TeamForgeColliderSyncService.Pending, 15,
                    "The same Inspector edit repeated with the acquired lock");
                Assert.That(messages, Has.Count.EqualTo(1));
                var retry = JsonUtility.FromJson<TeamForgeComponentMessage>(messages[0]);
                Assert.That(retry.requestId, Is.Not.Null.And.Not.Empty);
                Assert.That(retry.userId, Is.EqualTo(settings.UserId));
                Assert.That(retry.replayed, Is.False);
                Assert.That(retry.compensatesOperationId, Is.Empty);
                Assert.That(TeamForgeColliderProperty.TryParseRow(messages[0], out var retyped, out error), Is.True, error);
                Assert.That(retyped.ComponentId, Is.EqualTo(sphereId.ComponentId));
                Assert.That(retyped.Path, Is.EqualTo("m_Radius"));
                Assert.That(retyped.Number, Is.EqualTo(1.5f));
                Assert.That(sphere.radius, Is.EqualTo(1.5f));
                Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.Zero);
                TypeRadius(0.5f);
                yield return Wait(() => messages.Count == 2 && !TeamForgeColliderSyncService.Pending, 15,
                    "Ordinary Inspector edits continue after retyping");
                Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.Zero);
                Debug.Log("TeamForge fresh leased Sphere radius retype confirmed after rollback; passive match held.");

                // Another value instead of the kept one is shared as well.
                Selection.activeObject = null;
                yield return Wait(() => !TeamForgeAuthorityView.Current.Locks.TryGet(inventory.SceneId, sphereId.ObjectId, out _),
                    15, "Unity Collider GameObject lock release");
                TypeRadius(1.5f);
                yield return Wait(() => TeamForgeColliderSyncService.RecoveryCount == 1 && sphere.radius == 0.5f,
                    10, "No lock: roll back and preserve the second Inspector edit");
                Selection.activeGameObject = owner;
                yield return Wait(OwnsSelectedLock, 15, "Unity Collider GameObject lock again");
                TypeRadius(1.25f);
                yield return Wait(() => messages.Count == 3 && !TeamForgeColliderSyncService.Pending, 15,
                    "Another value with the acquired lock");
                Assert.That(sphere.radius, Is.EqualTo(1.25f));
                Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.Zero);
                TypeRadius(0.5f);
                yield return Wait(() => messages.Count == 4 && !TeamForgeColliderSyncService.Pending, 15,
                    "Ordinary Inspector edits continue after another value");

                // Advance a leased Inspector field again without yielding
                // to Unity's socket pump. Both values must reach authority
                // in order without a manual trip through Recovery.
                var count = messages.Count;
                var centers = new[] { Vector3.right * 55f, Vector3.right * 73f };
                for (var i = 0; i < centers.Length; i++)
                {
                    using (var inspector = new SerializedObject(box))
                    {
                        inspector.Update();
                        inspector.FindProperty("m_Center").vector3Value = centers[i];
                        Assert.That(inspector.ApplyModifiedProperties(), Is.True);
                    }
                    if (i == 0) ObserveNow();
                    Assert.That(TeamForgeColliderSyncService.Pending, Is.True);
                    Assert.That(messages.Count, Is.EqualTo(count));
                }
                yield return Wait(() => messages.Count >= count + 2 && !TeamForgeColliderSyncService.Pending,
                    15, "Second leased Inspector value after the first Collider reply");
                Assert.That(messages.Count, Is.EqualTo(count + 2));
                Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.Zero);
                Assert.That(box.center, Is.EqualTo(centers[1]));
                var firstRevision = snapshots[1].serverRevision;
                for (var i = 0; i < centers.Length; i++)
                {
                    var json = messages[count + i];
                    var ack = JsonUtility.FromJson<TeamForgeComponentMessage>(json);
                    Assert.That(ack.requestId, Is.Not.Null.And.Not.Empty);
                    Assert.That(ack.userId, Is.EqualTo(settings.UserId));
                    Assert.That(ack.replayed, Is.False);
                    Assert.That(ack.compensatesOperationId, Is.Empty);
                    Assert.That(ack.serverRevision, Is.GreaterThan(firstRevision));
                    Assert.That(TeamForgeColliderProperty.TryParseRow(json, out var row, out error), Is.True, error);
                    Assert.That(row.ComponentId, Is.EqualTo(boxId.ComponentId));
                    Assert.That(row.Path, Is.EqualTo("m_Center"));
                    Assert.That(row.Vector, Is.EqualTo(centers[i]));
                    firstRevision = ack.serverRevision;
                }
                Debug.Log("TeamForge leased Collider center 55 -> 73 confirmed without manual recovery.");

                count = messages.Count;
                box.center = new Vector3(0.1f, 0.2f, 0.3f);
                // This test drives the same observed native property through
                // code; emulate the Inspector's normal dirty-Scene marking.
                EditorSceneManager.MarkSceneDirty(scene);
                yield return Wait(() => messages.Count > count && !TeamForgeColliderSyncService.Pending,
                    15, "First production Inspector Collider commit");
                Assert.That(snapshots, Has.Count.EqualTo(2));
                Assert.That(TeamForgeConnectionService.ConnectionId, Is.EqualTo(connection));
                var firstCommit = JsonUtility.FromJson<TeamForgeComponentMessage>(messages[count]);
                Assert.That(firstCommit.epoch, Is.EqualTo(snapshots[1].epoch));
                Assert.That(firstCommit.userId, Is.EqualTo(settings.UserId));
                Assert.That(firstCommit.serverRevision, Is.GreaterThan(snapshots[1].serverRevision));
                Assert.That(box.center, Is.EqualTo(new Vector3(0.1f, 0.2f, 0.3f)),
                    "Decimal binary32 values must converge through the production wire codec.");
                count = messages.Count;
                Undo.IncrementCurrentGroup();
                Undo.RecordObject(box, "M1 local center before a newer shared value");
                box.center = new Vector3(4f, 5f, 6f);
                Undo.FlushUndoRecordObjects();
                Undo.IncrementCurrentGroup();
                yield return Wait(() => messages.Count > count && !TeamForgeColliderSyncService.Pending,
                    15, "Continuous dirty-Scene Collider commit");
                Assert.That(scene.isDirty, Is.True, "No Scene save should be required between shared edits.");
                count = messages.Count;
                box.isTrigger = true;
                yield return Wait(() => messages.Count > count && !TeamForgeColliderSyncService.Pending,
                    15, "Collider trigger commit");
                count = messages.Count;
                sphere.radius = 2.5f;
                yield return Wait(() => messages.Count > count && !TeamForgeColliderSyncService.Pending,
                    15, "Sphere radius commit");
                box.contactOffset = 0.02f; // An unsupported property remains local.
                count = messages.Count;
                Assert.That(TeamForgeColliderSyncService.UndoOwnEdit(), Is.True);
                yield return Wait(() => messages.Count > count && !TeamForgeColliderSyncService.Pending && sphere.radius == 0.5f,
                    15, "Conditional own Collider Undo");
                count = messages.Count;
                Assert.That(TeamForgeColliderSyncService.RedoOwnEdit(), Is.True);
                yield return Wait(() => messages.Count > count && !TeamForgeColliderSyncService.Pending && sphere.radius == 2.5f,
                    15, "Conditional own Collider Redo");
                Assert.That(box.center, Is.EqualTo(new Vector3(4f, 5f, 6f)));
                Assert.That(box.isTrigger, Is.True);
                Assert.That(box.contactOffset, Is.EqualTo(0.02f));

                var radiusStart = messages.Count;
                var previous = JsonUtility.FromJson<TeamForgeComponentMessage>(messages[radiusStart - 1]);
                WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
                { phase = "watch_radius", serverRevision = previous.serverRevision }));
                yield return Wait(() => File.Exists(Path.Combine(fixtureRoot, "radius-ready.json")), 30,
                    "Node peer observing Sphere edits");
                yield return VerifyPersonalColliderHistory(sphere, sphereId, previous, messages);
                Assert.That(box.isTrigger, Is.True);
                Assert.That(box.contactOffset, Is.EqualTo(0.02f));

                Assert.That(TeamForgeTransformSyncService.ReleaseSelectedLock(), Is.True);
                Selection.activeObject = null;
                WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
                { phase = "remote", sceneId = inventory.SceneId, objectId = boxId.ObjectId, componentId = boxId.ComponentId }));
                yield return Wait(() => box.center == new Vector3(7f, 8f, 9f) &&
                    File.Exists(Path.Combine(fixtureRoot, "peer-result.json")), 30, "Node peer Collider commit and real Unity remote apply");
                var peerResult = JsonUtility.FromJson<PeerResult>(File.ReadAllText(Path.Combine(fixtureRoot, "peer-result.json")));
                Assert.That(peerResult.remoteCommitted, Is.True);
                Assert.That(peerResult.radiusHistory, Has.Length.EqualTo(6));
                for (var step = 0; step < peerResult.radiusHistory.Length; step++)
                {
                    var ack = JsonUtility.FromJson<TeamForgeComponentMessage>(messages[radiusStart + step]);
                    Assert.That(peerResult.radiusHistory[step].operationId, Is.EqualTo(ack.operationId));
                    Assert.That(peerResult.radiusHistory[step].serverRevision, Is.EqualTo(ack.serverRevision));
                }
                Assert.That(peerResult.releaseRequestId, Is.Not.Null.And.Not.Empty);
                Assert.That(peerResult.releasedOwnerConnectionId, Is.Not.Null.And.Not.Empty);
                // The sidecar can observe the server acknowledgement before this
                // Editor processes its own release broadcast. The selection
                // acquires once and refuses while a known foreign owner remains.
                yield return Wait(() => releases.Exists(release => release != null &&
                    release.requestId == peerResult.releaseRequestId &&
                    release.previousOwnerConnectionId == peerResult.releasedOwnerConnectionId &&
                    release.sceneId == inventory.SceneId && release.objectId == boxId.ObjectId &&
                    release.reason == "client_release") &&
                    !TeamForgeAuthorityView.Current.Locks.TryGet(inventory.SceneId, boxId.ObjectId, out _),
                    15, "Unity observed Node Collider lock release");
                Assert.That(box.contactOffset, Is.EqualTo(0.02f), "Remote apply must preserve unrelated local Inspector work.");
                Assert.That(sphere.radius, Is.EqualTo(2.5f));
                Assert.That(box.isTrigger, Is.True);

                // Transform/Hierarchy handoff intentionally retires its own
                // object Undo groups. Build this fixture's isolated Component
                // record only after handoff. The real subscribed production
                // callback must preserve both historical values in recovery
                // while retaining the newer shared state in this Editor.
                Selection.activeGameObject = owner;
                yield return Wait(OwnsSelectedLock, 15, "Unity lock before native Undo conflict");
                count = messages.Count;
                var remoteCenter = box.center;
                var remoteTrigger = box.isTrigger;
                var historicalCenter = new Vector3(0.1f, 0.2f, 0.3f);
                const string nativeUndoName = "M1 isolated historical Collider before-image";
                Undo.ClearUndo(box);
                Undo.IncrementCurrentGroup();
                var nativeUndoGroup = Undo.GetCurrentGroup();
                // These synchronous fixture writes never yield an Editor frame,
                // so the collaboration observer cannot publish the setup values.
                box.center = historicalCenter;
                box.isTrigger = false;
                Undo.RegisterCompleteObjectUndo(box, nativeUndoName);
                box.center = remoteCenter;
                box.isTrigger = remoteTrigger;
                Undo.FlushUndoRecordObjects();
                Undo.SetCurrentGroupName(nativeUndoName);
                Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(nativeUndoGroup));
                Assert.That(Undo.GetCurrentGroupName(), Is.EqualTo(nativeUndoName),
                    "The intended complete-object Undo record must exist immediately before native Undo.");
                Undo.IncrementCurrentGroup();
                var nativeEvents = 0;
                Undo.UndoRedoCallback observeNativeUndo = () => nativeEvents += 1;
                // Observe only. Do not replace or manually invoke the production
                // subscription: its recovery side effects are the assertion.
                Undo.undoRedoPerformed += observeNativeUndo;
                try
                {
                    Undo.PerformUndo();
                    yield return Wait(() => nativeEvents > 0, 5, "Actual native Collider Undo callback");
                }
                finally
                {
                    Undo.undoRedoPerformed -= observeNativeUndo;
                }
                yield return Wait(() => TeamForgeColliderSyncService.Ready &&
                    TeamForgeColliderSyncService.RecoveryCount > 0 && box.center == remoteCenter,
                    15, "Native Undo preserves a newer shared Collider value");
                var recoveredCenter = false;
                var recoveredTrigger = false;
                foreach (var recovered in TeamForgeColliderSyncService.RecoveryRows())
                {
                    if (recovered.ObjectId != boxId.ObjectId || recovered.ComponentId != boxId.ComponentId) continue;
                    if (recovered.Path == "m_Center" && recovered.Kind == "vector3" &&
                        recovered.Vector.Equals(historicalCenter)) recoveredCenter = true;
                    if (recovered.Path == "m_IsTrigger" && recovered.Kind == "boolean" &&
                        !recovered.Boolean) recoveredTrigger = true;
                }
                _diagnostics = "Clean Play return: same connection, one refresh, first commit accepted | Native Undo group=" + nativeUndoGroup + " callbacks=" + nativeEvents +
                    " finalCenter=" + box.center + " finalTrigger=" + box.isTrigger +
                    " recoveredHistoricalCenter=" + recoveredCenter + " recoveredHistoricalTrigger=" + recoveredTrigger +
                    " ready=" + TeamForgeColliderSyncService.Ready +
                    " recovery=" + TeamForgeColliderSyncService.RecoveryCount;
                Assert.That(nativeEvents, Is.EqualTo(1), _diagnostics);
                Assert.That(recoveredCenter, Is.True, _diagnostics);
                Assert.That(recoveredTrigger, Is.True, _diagnostics);
                Assert.That(box.center, Is.EqualTo(new Vector3(7f, 8f, 9f)), _diagnostics);
                Assert.That(box.isTrigger, Is.True, "Native Undo must not overwrite an unrelated current shared trigger.");
                Assert.That(sphere.radius, Is.EqualTo(2.5f));
                var quietUntil = EditorApplication.timeSinceStartup + 0.6;
                while (EditorApplication.timeSinceStartup < quietUntil) yield return null;
                Assert.That(messages.Count, Is.EqualTo(count), "A stale native Undo must not become a new server commit.");
                // Unsupported local fields, such as contactOffset, retain Unity's
                // native Undo semantics. This service reconstructs shared fields only.
                TeamForgeColliderSyncService.DiscardRecovery();
                Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.Zero);
                Undo.ClearUndo(box);

                yield return VerifySameSocketReopen(fixtureRoot, scenePath, boxId, messages, releases);
                scene = SceneManager.GetActiveScene();
                owner = scene.GetRootGameObjects()[0];
                box = owner.GetComponent<BoxCollider>();

                // The fixture relay holds only this Editor's next commit ACK.
                // A newer Inspector value must survive disconnect even though
                // the older in-flight value has already committed on the server.
                WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
                { phase = "hold_next_ack", sceneId = inventory.SceneId, objectId = boxId.ObjectId, componentId = boxId.ComponentId }));
                yield return Wait(() => File.Exists(Path.Combine(fixtureRoot, "fault-ready.json")),
                    15, "Fixture armed for origin commit acknowledgement loss");
                box.size = new Vector3(2f, 3f, 4f);
                yield return Wait(() => TeamForgeColliderSyncService.Pending &&
                    File.Exists(Path.Combine(fixtureRoot, "held-ack.json")),
                    15, "Server committed size A while origin acknowledgement is held");
                box.size = new Vector3(3f, 4f, 5f);
                TeamForgeConnectionService.Disconnect();
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                    10, "Disconnect with acknowledged-later size A and newer local size B");
                TeamForgeConnectionService.Connect();
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Connected &&
                    TeamForgeProjectService.RegistrySnapshotReceived && TeamForgeHierarchySyncService.SnapshotReady,
                    30, "M1 reconnect registry");
                Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out error), Is.True, error);
                yield return Wait(() => TeamForgeColliderSyncService.Ready && TeamForgeColliderSyncService.RecoveryCount > 0,
                    30, "Runtime Collider snapshot and preserved newer local intent after ACK loss");
                Assert.That(box.center, Is.EqualTo(new Vector3(7f, 8f, 9f)));
                Assert.That(box.size, Is.EqualTo(new Vector3(2f, 3f, 4f)),
                    "Reconnect must recover server-committed size A while retaining size B for explicit review.");
                Selection.activeGameObject = owner;
                yield return Wait(OwnsSelectedLock, 15, "Unity reconnect lock reacquisition");
                count = messages.Count;
                Assert.That(TeamForgeColliderSyncService.ResubmitRecovery(), Is.True);
                // No yield: the reviewed value is pending and the Inspector
                // still shows size A. Reverse a temporary edit before its ACK.
                var transientSize = new Vector3(4f, 5f, 6f);
                Undo.IncrementCurrentGroup();
                Undo.RecordObject(box, "Temporary size during Collider resubmission");
                box.size = transientSize;
                Undo.FlushUndoRecordObjects();
                Undo.IncrementCurrentGroup();
                Undo.PerformUndo();
                Assert.That(box.size, Is.EqualTo(new Vector3(2f, 3f, 4f)));
                Undo.PerformRedo();
                Assert.That(box.size, Is.EqualTo(transientSize));
                Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.EqualTo(1));
                Undo.PerformUndo();
                Assert.That(box.size, Is.EqualTo(new Vector3(2f, 3f, 4f)));
                Assert.That(TeamForgeColliderSyncService.Pending, Is.True);
                Assert.That(messages.Count, Is.EqualTo(count));
                yield return Wait(() => messages.Count > count && !TeamForgeColliderSyncService.Pending &&
                    TeamForgeColliderSyncService.RecoveryCount == 0 && box.size == new Vector3(3f, 4f, 5f),
                    20, "Explicit resubmission confirms newer local size B after lost size A acknowledgement");
                Assert.That(messages.Count, Is.EqualTo(count + 1));
                Undo.ClearUndo(box);
                yield return Wait(() => TeamForgeColliderSyncService.ReportStatus.StartsWith("Server received Editor apply report", StringComparison.Ordinal),
                    15, "Distinct Editor apply report acknowledgement");
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                Assert.That(scene.isDirty, Is.False);
                if (exerciseAutomaticReconnect)
                {
                    yield return VerifyAutomaticReconnect(fixtureRoot);
                    Assert.That(box.center, Is.EqualTo(new Vector3(7f, 8f, 9f)));
                    Assert.That(box.size, Is.EqualTo(new Vector3(3f, 4f, 5f)));
                    Assert.That(TeamForgeColliderSyncService.Pending, Is.False);
                    Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.Zero);
                }
                yield return VerifyAdditiveSceneReturn(box, boxId, messages, saveOther: true, trigger: true);
                yield return VerifyAdditiveSceneReturn(box, boxId, messages, saveOther: false, trigger: false);
                if (exercisePrefabPlacement)
                    yield return ExercisePrefabPlacement(fixtureRoot, _cleanup.PrefabPath);
                passed = true;
                WriteAtomic(Path.Combine(fixtureRoot, "result.json"), JsonUtility.ToJson(new FixtureResult
                { passed = true, unityVersion = Application.unityVersion, editorCount = 1, nodePeerCount = 1,
                  continuousEdit = true, conditionalUndoRedo = true, remoteApply = true, reconnectRecovery = true,
                  nativeUndoConflict = true, pendingAckLossRecovery = true,
                  automaticReconnect = exerciseAutomaticReconnect, diagnostics = _diagnostics }));
            }
            finally
            {
                TeamForgeConnectionService.ComponentMessageReceived -= capture;
                TeamForgeConnectionService.TransformMessageReceived -= captureRelease;
                BeginCleanupDisconnect();
                if (!passed && Directory.Exists(fixtureRoot))
                    WriteAtomic(Path.Combine(fixtureRoot, "result.json"), JsonUtility.ToJson(new FixtureResult
                    { passed = false, unityVersion = Application.unityVersion, editorCount = 1, nodePeerCount = 1,
                        diagnostics = _diagnostics + " | " + TeamForgeColliderSyncService.Status }));
            }
        }

        // No reconnect or manual Join Scene. The peer changes a Box while
        // closed; a fresh native Sphere edit must then reach the same peer.
        private IEnumerator VerifySameSocketReopen(string fixtureRoot, string scenePath,
            TeamForgeWp6ComponentIdentity.Record boxId, List<string> messages, List<LockReleasedMessage> releases)
        {
            var connection = TeamForgeConnectionService.ConnectionId;
            var scene = SceneManager.GetActiveScene();
            Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
            Assert.That(TeamForgeTransformSyncService.ReleaseSelectedLock(), Is.True);
            Selection.activeObject = null;
            yield return Wait(() => !TeamForgeAuthorityView.Current.Locks.TryGet(boxId.SceneId, boxId.ObjectId, out _),
                15, "Release the confirmed lease before closing the Scene");
            Assert.That(scene.isDirty, Is.False);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Assert.That(TeamForgeColliderSyncService.Ready, Is.False);
            Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(boxId.SceneId), Is.False);

            var count = messages.Count;
            var phase = Path.Combine(fixtureRoot, "phase.json");
            WriteAtomic(phase, JsonUtility.ToJson(new FixturePhase { phase = "scene_closed" }));
            var closedFile = Path.Combine(fixtureRoot, "closed-edit.json");
            yield return Wait(() => File.Exists(closedFile) && messages.Count > count, 30, "Box edit while closed");
            var edit = JsonUtility.FromJson<ClosedEdit>(File.ReadAllText(closedFile));
            var broadcast = JsonUtility.FromJson<TeamForgeComponentMessage>(messages[count]);
            Assert.That(broadcast.operationId, Is.EqualTo(edit.operationId));
            Assert.That(broadcast.serverRevision, Is.EqualTo(edit.serverRevision));
            Assert.That(TeamForgeColliderSyncService.Ready, Is.False);
            yield return Wait(() => releases.Exists(row => row.requestId == edit.releaseRequestId &&
                row.sceneId == boxId.SceneId && row.objectId == boxId.ObjectId) &&
                !TeamForgeAuthorityView.Current.Locks.TryGet(boxId.SceneId, boxId.ObjectId, out _),
                15, "Peer released the closed Scene target");

            var snapshots = new List<TeamForgeComponentMessage>();
            void Capture(string type, string json)
            {
                if (type == "component_snapshot") snapshots.Add(JsonUtility.FromJson<TeamForgeComponentMessage>(json));
            }
            TeamForgeConnectionService.ComponentMessageReceived += Capture;
            try
            {
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                var roots = scene.GetRootGameObjects();
                Assert.That(roots, Has.Length.EqualTo(1));
                var box = roots[0].GetComponent<BoxCollider>();
                Assert.That(box.isTrigger, Is.True, "The real saved file predates the peer's edit.");
                yield return Wait(() => TeamForgeColliderSyncService.IsSceneEditReady(boxId.SceneId) &&
                    TeamForgeColliderSyncService.Ready && snapshots.Count > 0, 30, "Automatic same-connection refresh");
                Assert.That(snapshots, Has.Count.EqualTo(1));
                Assert.That(snapshots[0].serverRevision, Is.EqualTo(edit.serverRevision));
                Assert.That(snapshots[0].snapshotHash, Is.EqualTo(edit.snapshotHash));
                Assert.That(box.isTrigger, Is.False);
                Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.Zero);
                Assert.That(TeamForgeConnectionService.ConnectionId, Is.EqualTo(connection));
                Selection.activeGameObject = roots[0];
                yield return Wait(OwnsSelectedLock, 15, "Lease for the reopened Scene");
                var sphere = roots[0].GetComponent<SphereCollider>();
                Assert.That(sphere.radius, Is.EqualTo(2.5f));
                sphere.radius = 2.75f;
                EditorSceneManager.MarkSceneDirty(scene);
                yield return Wait(() => messages.Count > count + 1 && !TeamForgeColliderSyncService.Pending, 15,
                    "Ordinary Sphere Inspector edit after same-connection refresh");
                var ack = JsonUtility.FromJson<TeamForgeComponentMessage>(messages[count + 1]);
                WriteAtomic(phase, JsonUtility.ToJson(new FixturePhase { phase = "reopened_edit" }));
                var resultPath = Path.Combine(fixtureRoot, "reopened-edit.json");
                yield return Wait(() => File.Exists(resultPath), 20, "Peer verifies refreshed Editor revision and Sphere edit");
                var received = JsonUtility.FromJson<RadiusReceipt>(File.ReadAllText(resultPath));
                Assert.That(received.operationId, Is.EqualTo(ack.operationId));
                Assert.That(received.serverRevision, Is.EqualTo(ack.serverRevision));
                Assert.That(TeamForgeConnectionService.ConnectionId, Is.EqualTo(connection));
                Assert.That(snapshots, Has.Count.EqualTo(1));
            }
            finally { TeamForgeConnectionService.ComponentMessageReceived -= Capture; }
        }

        private IEnumerator VerifyAdditiveSceneReturn(BoxCollider box, TeamForgeWp6ComponentIdentity.Record target,
            List<string> messages, bool saveOther, bool trigger)
        {
            var shared = box.gameObject.scene;
            var connection = TeamForgeConnectionService.ConnectionId;
            Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(target.SceneId), Is.True);
            if (OwnsSelectedLock()) Assert.That(TeamForgeTransformSyncService.ReleaseSelectedLock(), Is.True);
            Selection.activeObject = null;
            yield return Wait(() => !TeamForgeAuthorityView.Current.Locks.TryGet(target.SceneId, target.ObjectId, out _),
                15, "Release the prior Scene lease before switching focus");
            if (shared.isDirty) Assert.That(EditorSceneManager.SaveScene(shared, _cleanup.ScenePath), Is.True);
            Assert.That(shared.isDirty, Is.False);
            var count = messages.Count;
            var snapshots = new List<TeamForgeComponentMessage>();
            void Capture(string type, string json)
            {
                if (type == "component_snapshot") snapshots.Add(JsonUtility.FromJson<TeamForgeComponentMessage>(json));
            }
            TeamForgeConnectionService.ComponentMessageReceived += Capture;
            try
            {
                var other = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                if (saveOther)
                {
                    _cleanup.AdditiveScenePath = Folder + "/" + Guid.NewGuid().ToString("N") + ".unity";
                    Assert.That(EditorSceneManager.SaveScene(other, _cleanup.AdditiveScenePath), Is.True);
                }
                else Assert.That(other.path, Is.Empty);
                if (SceneManager.GetActiveScene() != other) Assert.That(SceneManager.SetActiveScene(other), Is.True);
                for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(shared.isLoaded, Is.True);
                Assert.That(TeamForgeColliderSyncService.Ready, Is.True, "Another active Scene changes nothing here.");
                Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(target.SceneId), Is.True);
                Assert.That(messages, Has.Count.EqualTo(count));
                Assert.That(box.isTrigger, Is.EqualTo(!trigger));
                Selection.activeGameObject = box.gameObject;
                yield return Wait(OwnsSelectedLock, 15, "Reacquire the shared object after focus returns");
                using (var inspector = new SerializedObject(box))
                {
                    inspector.Update();
                    inspector.FindProperty("m_IsTrigger").boolValue = trigger;
                    Assert.That(inspector.ApplyModifiedProperties(), Is.True);
                }
                yield return Wait(() => messages.Count > count && !TeamForgeColliderSyncService.Pending, 15,
                    "Box Inspector edit accepted after focus returns");
                Assert.That(messages, Has.Count.EqualTo(count + 1));
                var ack = JsonUtility.FromJson<TeamForgeComponentMessage>(messages[count]);
                Assert.That(ack.requestId, Is.Not.Null.And.Not.Empty);
                Assert.That(ack.operationId, Is.Not.Null.And.Not.Empty);
                Assert.That(ack.replayed, Is.False);
                Assert.That(ack.userId, Is.EqualTo(TeamForgeConnectionService.Settings.UserId));
                Assert.That(TeamForgeColliderProperty.TryParseRow(messages[count], out var row, out var error), Is.True, error);
                Assert.That(row.SceneId, Is.EqualTo(target.SceneId));
                Assert.That(row.ObjectId, Is.EqualTo(target.ObjectId));
                Assert.That(row.ComponentId, Is.EqualTo(target.ComponentId));
                Assert.That(row.Revision, Is.EqualTo(ack.serverRevision));
                Assert.That(row.TypeName, Is.EqualTo(target.TypeName));
                Assert.That(row.Path, Is.EqualTo("m_IsTrigger"));
                Assert.That(row.Boolean, Is.EqualTo(trigger));
                Assert.That(box.isTrigger, Is.EqualTo(trigger));
                Assert.That(TeamForgeColliderSyncService.Ready, Is.True);
                Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.Zero);
                Assert.That(TeamForgeConnectionService.ConnectionId, Is.EqualTo(connection));
                Assert.That(snapshots, Is.Empty);
                Assert.That(other.isLoaded && other == SceneManager.GetActiveScene(), Is.True);
                if (!saveOther) Assert.That(other.path, Is.Empty);
                Assert.That(EditorSceneManager.CloseScene(other, true), Is.True);
                Assert.That(SceneManager.GetActiveScene(), Is.EqualTo(shared));
                Assert.That(TeamForgeColliderSyncService.IsSceneEditReady(target.SceneId), Is.True);
                _diagnostics += saveOther
                    ? " | saved additive Scene active: Box trigger enabled on same connection"
                    : " | untitled additive Scene active: Box trigger disabled on same connection";
            }
            finally { TeamForgeConnectionService.ComponentMessageReceived -= Capture; }
        }

        private IEnumerator VerifyAutomaticReconnect(string fixtureRoot)
        {
            var settings = TeamForgeConnectionService.Settings;
            var previous = TeamForgeConnectionService.ConnectionId;
            Assert.That(previous, Is.Not.Empty);
            var heldRetryObserved = false;
            Action reconnecting = () =>
            {
                if (TeamForgeConnectionService.State == TeamForgeConnectionState.Reconnecting &&
                    TeamForgeConnectionService.ConnectionId == string.Empty &&
                    TeamForgeConnectionService.ReconnectAttempt >= 2)
                    heldRetryObserved = true;
            };
            TeamForgeConnectionService.Changed += reconnecting;
            settings.AutoReconnect = true;
            try
            {
                var phasePath = Path.Combine(fixtureRoot, "phase.json");
                var interrupted = Path.Combine(fixtureRoot, "relay-interrupted.json");
                var released = Path.Combine(fixtureRoot, "relay-released.json");
                Assert.That(File.Exists(interrupted) || File.Exists(released), Is.False, "Expected fresh relay evidence.");
                WriteAtomic(phasePath, JsonUtility.ToJson(new FixturePhase { phase = "interrupt_owned_relay" }));
                yield return Wait(() => File.Exists(interrupted) && heldRetryObserved, 20,
                    "Unexpected transport loss and a failed automatic retry while relay is held");
                var interruptedReceipt = JsonUtility.FromJson<RelayReceipt>(File.ReadAllText(interrupted));
                Assert.That(interruptedReceipt.closed, Is.True);
                Assert.That(TeamForgeColliderSyncService.Ready, Is.False, "Disconnected Collider state must not look ready.");
                WriteAtomic(phasePath, JsonUtility.ToJson(new FixturePhase { phase = "release_owned_relay" }));
                yield return Wait(() => File.Exists(released), 10, "Relay release receipt");
                var releasedReceipt = JsonUtility.FromJson<RelayReceipt>(File.ReadAllText(released));
                Assert.That(releasedReceipt.released, Is.True);
                Assert.That(releasedReceipt.blockedAttempts, Is.GreaterThan(0));
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Connected &&
                    !string.IsNullOrEmpty(TeamForgeConnectionService.ConnectionId) &&
                    TeamForgeConnectionService.ConnectionId != previous && TeamForgeProjectService.RegistrySnapshotReceived &&
                    TeamForgeHierarchySyncService.SnapshotReady && TeamForgeColliderSyncService.Ready, 30,
                    "Automatic reconnect and fresh signed Project, Hierarchy and Collider snapshots");
            }
            finally
            {
                TeamForgeConnectionService.Changed -= reconnecting;
                settings.AutoReconnect = false; // Restore the enclosing test's manual policy; teardown restores user settings.
            }
        }

        [UnityTearDown]
        public IEnumerator RestoreAfterActualTransportDisconnect()
        {
            var cleanup = _cleanup;
            if (cleanup == null) yield break;
            if (EditorApplication.isPlaying) yield return new ExitPlayMode();
            try
            {
                BeginCleanupDisconnect();
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                    10, "E2E cleanup waits for the real socket-close generation");
                // Let the connection/authority/hierarchy services observe the
                // completed close before another fixture snapshots shared state.
                yield return null;
                Assert.That(TeamForgeColliderSyncService.LeaveScene(true, out var error), Is.True,
                    "E2E Collider cleanup: " + error);
                Assert.That(TeamForgeConnectionService.TrySetComponentPropertySyncOptIn(cleanup.WasOptedIn, out error), Is.True,
                    "E2E capability cleanup: " + error);
                EditorJsonUtility.FromJsonOverwrite(cleanup.OriginalSettings, cleanup.Settings);
                cleanup.Settings.SaveSettings();
                if (cleanup.OriginalDescriptor != null) File.WriteAllBytes(cleanup.DescriptorPath, cleanup.OriginalDescriptor);
                else if (File.Exists(cleanup.DescriptorPath)) File.Delete(cleanup.DescriptorPath);
                TeamForgeProjectService.ReloadDescriptor();
                using (TeamForgeTransformSyncService.SuppressSelectionLock()) Selection.activeObject = null;
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                if (!string.IsNullOrEmpty(cleanup.PrefabPath))
                {
                    AssetDatabase.DeleteAsset(cleanup.PrefabPath + ".unity");
                    AssetDatabase.DeleteAsset(cleanup.PrefabPath);
                }
                if (!string.IsNullOrEmpty(cleanup.ScenePath)) AssetDatabase.DeleteAsset(cleanup.ScenePath);
                if (!string.IsNullOrEmpty(cleanup.AdditiveScenePath)) AssetDatabase.DeleteAsset(cleanup.AdditiveScenePath);
                if (AssetDatabase.IsValidFolder(Folder) && AssetDatabase.FindAssets(string.Empty, new[] { Folder }).Length == 0)
                    AssetDatabase.DeleteAsset(Folder);
                Assert.That(TeamForgeConnectionService.State, Is.EqualTo(TeamForgeConnectionState.Disconnected));
                yield return null;
            }
            finally { _cleanup = null; }
        }
        private static void BeginCleanupDisconnect()
        {
            // Calling Disconnect again while already Disconnecting would take
            // its null-transport shortcut and falsely settle the visible state
            // while an earlier close callback can still arrive in a later test.
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnecting &&
                TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                TeamForgeConnectionService.Disconnect();
        }

        private IEnumerator VerifyPersonalColliderHistory(SphereCollider sphere, TeamForgeWp6ComponentIdentity.Record target,
            TeamForgeComponentMessage previous, List<string> messages)
        {
            // After one Undo, Undo and Redo would both restore 2.5. Check
            // the exact inverse ID, not just the value or a plain set.
            var values = new[] { 3.5f, 2.5f, 3.5f, 2.5f, 3.5f, 2.5f };
            var inverse = new[] { -1, -1, 1, 0, 3, 2 };
            var receipts = new List<string>();
            var directions = new List<bool>();
            var expectedDirections = new List<bool>();
            void Observe(in UndoRedoInfo info) => directions.Add(info.isRedo);
            Undo.undoRedoEvent += Observe;
            try
            {
                for (var step = 0; step < values.Length; step++)
                {
                    var count = messages.Count;
                    Assert.That(OwnsSelectedLock(), Is.True);
                    if (step < 2)
                    {
                        Undo.IncrementCurrentGroup();
                        using (var inspector = new SerializedObject(sphere))
                        {
                            inspector.Update();
                            inspector.FindProperty("m_Radius").floatValue = values[step];
                            Assert.That(inspector.ApplyModifiedProperties(), Is.True);
                        }
                        Undo.FlushUndoRecordObjects();
                        Undo.IncrementCurrentGroup();
                        if (step == 1)
                        {
                            // Send now, but do not yield to the main-thread WebSocket
                            // pump until both native gestures have run. Step 2 must
                            // still compensate this exact receipt once it arrives.
                            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
                            var service = typeof(TeamForgeColliderSyncService);
                            service.GetField("_nextObservation", flags).SetValue(null, 0d);
                            service.GetMethod("Update", flags).Invoke(null, null);
                            Assert.That(TeamForgeColliderSyncService.Pending, Is.True);
                            Undo.PerformUndo();
                            Assert.That(sphere.radius, Is.EqualTo(values[0]));
                            Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.EqualTo(1));
                            Undo.PerformRedo();
                            Assert.That(sphere.radius, Is.EqualTo(values[1]));
                            Assert.That(directions, Is.EqualTo(new[] { false, true }));
                            directions.Clear();
                            Assert.That(TeamForgeColliderSyncService.Pending, Is.True);
                            Assert.That(messages.Count, Is.EqualTo(count));
                        }
                    }
                    else
                    {
                        var redo = step >= 4;
                        if (redo) Undo.PerformRedo(); else Undo.PerformUndo();
                        expectedDirections.Add(redo);
                        if (step == 2 || step == 4)
                        {
                            // Reverse and restore this native compensation before its
                            // ACK. This must still be one receipt, not three writes.
                            Assert.That(TeamForgeColliderSyncService.Pending, Is.True);
                            if (redo) Undo.PerformUndo(); else Undo.PerformRedo();
                            Assert.That(sphere.radius, Is.EqualTo(values[step - 1]));
                            Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.EqualTo(1));
                            if (redo) Undo.PerformRedo(); else Undo.PerformUndo();
                            Assert.That(sphere.radius, Is.EqualTo(values[step]));
                            Assert.That(TeamForgeColliderSyncService.Pending, Is.True);
                            Assert.That(messages.Count, Is.EqualTo(count));
                            expectedDirections.Add(!redo);
                            expectedDirections.Add(redo);
                        }
                    }

                    yield return Wait(() => messages.Count > count && !TeamForgeColliderSyncService.Pending,
                        15, "Native personal radius receipt " + step);
                    Assert.That(messages.Count, Is.EqualTo(count + 1));
                    Assert.That(TeamForgeColliderSyncService.Ready, Is.True);
                    Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.Zero);
                    Assert.That(sphere.radius, Is.EqualTo(values[step]));
                    Assert.That(directions, Is.EqualTo(expectedDirections));
                    var receipt = JsonUtility.FromJson<TeamForgeComponentMessage>(messages[count]);
                    Assert.That(receipt.requestId, Is.Not.Null.And.Not.Empty);
                    Assert.That(receipt.operationId, Is.Not.Null.And.Not.Empty);
                    Assert.That(receipt.userId, Is.EqualTo(TeamForgeConnectionService.Settings.UserId));
                    Assert.That(receipt.replayed, Is.False);
                    Assert.That(receipt.epoch, Is.EqualTo(previous.epoch));
                    Assert.That(receipt.serverRevision, Is.GreaterThan(previous.serverRevision));
                    Assert.That(receipts, Does.Not.Contain(receipt.operationId));
                    Assert.That(receipt.compensatesOperationId, Is.EqualTo(inverse[step] < 0 ? string.Empty : receipts[inverse[step]]));
                    Assert.That(TeamForgeColliderProperty.TryParseRow(messages[count], out var row, out var error), Is.True, error);
                    Assert.That(row.SceneId, Is.EqualTo(target.SceneId));
                    Assert.That(row.ObjectId, Is.EqualTo(target.ObjectId));
                    Assert.That(row.ComponentId, Is.EqualTo(target.ComponentId));
                    Assert.That(row.TypeName, Is.EqualTo(target.TypeName));
                    Assert.That(row.Revision, Is.EqualTo(receipt.serverRevision));
                    Assert.That(row.Path, Is.EqualTo("m_Radius"));
                    Assert.That(row.Number, Is.EqualTo(values[step]));
                    receipts.Add(receipt.operationId);
                    previous = receipt;
                }
            }
            finally { Undo.undoRedoEvent -= Observe; }
        }

        private IEnumerator Wait(Func<bool> predicate, double timeout, string step)
        {
            var until = EditorApplication.timeSinceStartup + timeout;
            while (!predicate() && EditorApplication.timeSinceStartup < until) yield return null;
            Assert.That(predicate(), Is.True, step + ": " + TeamForgeColliderSyncService.Status +
                " | " + TeamForgeConnectionService.LastError + " | " + _diagnostics +
                " | Connection=" + TeamForgeConnectionService.State + " pending=" + TeamForgeColliderSyncService.Pending +
                " ready=" + TeamForgeColliderSyncService.Ready + " recovery=" + TeamForgeColliderSyncService.RecoveryCount);
        }
        private static bool OwnsSelectedLock() => TeamForgeTransformSyncService.TryGetSelectedLock(out var lease) &&
            lease.ownerConnectionId == TeamForgeConnectionService.ConnectionId;
        private static void WriteAtomic(string path, string json)
        {
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, json, new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(temporary, path);
        }
        [Serializable] private sealed class FixtureRequest
        {
            public string scenePath; public string sceneId; public string objectId;
            public string componentId; public string typeName; public string unityVersion;
            public bool exerciseAutomaticReconnect; public string prefabPath;
        }
        [Serializable] private sealed class IdentityRow
        { public string objectId; public string componentId; public string typeName; }
        [Serializable] private sealed class FixtureReady
        { public string serverAddress; public string projectId; public string sessionId; public TeamForgeProjectDescriptor descriptor; }
        [Serializable] private sealed class FixturePhase
        { public string phase; public long serverRevision; public string sceneId; public string objectId; public string componentId; }
        [Serializable] private sealed class RelayReceipt
        { public bool closed; public bool released; public int blockedAttempts; }
        [Serializable] private sealed class RadiusReceipt
        { public string operationId; public long serverRevision; }
        [Serializable] private sealed class ClosedEdit
        { public string operationId; public long serverRevision; public string snapshotHash; public string releaseRequestId; }
        [Serializable] private sealed class PeerResult
        {
            public bool remoteCommitted; public string releaseRequestId; public string releasedOwnerConnectionId;
            public RadiusReceipt[] radiusHistory;
        }
        [Serializable] private sealed class FixtureResult
        {
            public bool passed; public string unityVersion; public int editorCount; public int nodePeerCount;
            public bool continuousEdit; public bool conditionalUndoRedo; public bool remoteApply; public bool reconnectRecovery;
            public bool nativeUndoConflict; public bool pendingAckLossRecovery; public bool automaticReconnect; public string diagnostics;
        }
    }
}
