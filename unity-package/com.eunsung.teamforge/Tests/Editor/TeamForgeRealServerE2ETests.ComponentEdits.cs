using System;
using System.Collections;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private const string TeammateId = "ci-teammate";

        // The whole way of an Inspector edit on a saved object (#1143): the
        // Scene's first share, Unity's own change events, the real Server, and
        // an Editor that joins later with the Scene as it was saved. Joining
        // later is this same Editor again; it is not a check on two PCs.
        [UnityTest]
        public IEnumerator RealServer_InspectorEditsOfASavedObjectReachAnEditorThatJoinsLater()
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") < 0)
                Assert.Ignore("Real-server E2E is enabled only by the GitHub Actions Unity workflow.");

            TeamForgeConnectionService.Disconnect();
            Selection.activeObject = null;
            var settings = TeamForgeConnectionService.Settings;
            var previousSettings = new SettingsSnapshot(settings);
            var scenePath = string.Empty;
            var sessionId = "ci-component-edits-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            using var stop = new CancellationTokenSource();
            using var teammate = new ClientWebSocket();
            var playOptionsEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var playOptions = EditorSettings.enterPlayModeOptions;
            try
            {
                EnsureTemporaryFolder();
                scenePath = $"{TemporaryFolder}/{Guid.NewGuid():N}.unity";
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var lamp = new GameObject("Lamp", typeof(Light), typeof(TeamForgeComponentEditProbe));
                var door = new GameObject("Door", typeof(MeshRenderer));
                Assert.That(EditorSceneManager.SaveScene(lamp.scene, scenePath), Is.True);
                EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                lamp = GameObject.Find("Lamp");
                door = GameObject.Find("Door");

                // Stays in the Session, so it goes on while this Editor is away.
                var joined = Join(teammate, sessionId, stop.Token);
                yield return Until(() => joined.IsCompleted, "the teammate to join");
                Assert.That(joined.Exception, Is.Null);

                settings.ServerAddress = "http://127.0.0.1:5080";
                settings.RealtimePath = "ws";
                settings.UserName = "CI Inspector A";
                settings.UserId = "ci-inspector-a";
                settings.ProjectId = "ci-e2e-project";
                settings.SessionId = sessionId;
                settings.AuthenticationToken = string.Empty;
                settings.ConnectionTimeoutSeconds = 10;
                settings.AutoReconnect = false;
                settings.ResumeAfterAssemblyReload = false;
                settings.SaveSettings();
                TeamForgeConnectionService.Connect();
                yield return Until(() => SharedRow(lamp) != null && SharedRow(door) != null, "the saved Scene to be shared");
                Assert.That(TeamForgeConnectionService.ComponentEditsAvailable, Is.True);

                // As a user does: select it, then change it in the Inspector.
                Selection.activeGameObject = lamp;
                for (var frame = 0; frame < 10; frame++) yield return null;
                Edit(lamp.GetComponent<TeamForgeComponentEditProbe>(), "speed", property => property.floatValue = 7.5f);
                Edit(lamp.GetComponent<TeamForgeComponentEditProbe>(), "target", property => property.objectReferenceValue = door);
                yield return Until(() => SharedRow(lamp)?.ComponentEdits != null, "the Server to confirm the script's values");
                Edit(lamp.GetComponent<Light>(), "m_Intensity", property => property.floatValue = 3.25f);
                yield return Until(() => Mathf.Approximately(SharedRow(lamp)?.Light?.Intensity ?? 0f, 3.25f), "the Server to confirm the Light");
                // Without a selection, as a script or an Editor tool does.
                Selection.activeObject = null;
                Edit(door.GetComponent<MeshRenderer>(), "m_SortingOrder", property => property.intValue = 12);
                yield return Until(() => SharedRow(door)?.ComponentEdits != null, "the Server to confirm the Renderer");

                // The lock on what was selected ends a moment later.
                yield return Until(() => !IsLocked(lamp), "the lock on the Lamp to end");
                var probe = lamp.GetComponent<TeamForgeComponentEditProbe>();
                _ = Send(teammate, TeammateEdit(lamp, probe, "title", TeamForgeComponentEdits.Text, "from a teammate"), stop.Token);
                yield return Until(() => probe.title == "from a teammate", "a teammate's value");

                // Play Mode's own changes are nobody's, and a value that
                // arrives meanwhile is there afterwards.
                EditorSettings.enterPlayModeOptionsEnabled = true;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
                var duringPlay = TeammateEdit(lamp, probe, "title", TeamForgeComponentEdits.Text, "during Play Mode");
                var sceneId = SharedRow(lamp).SceneId;
                var lampId = SharedRow(lamp).ObjectId;
                yield return new EnterPlayMode(false);
                // Checked after Play Mode, so a failure cannot leave the Editor in it.
                var played = Application.isPlaying;
                var playedCopy = GameObject.Find("Lamp").GetComponent<TeamForgeComponentEditProbe>();
                using (var serialized = new SerializedObject(playedCopy))
                {
                    serialized.FindProperty("speed").floatValue = 99f;
                    serialized.ApplyModifiedProperties();
                }
                _ = Send(teammate, duringPlay, stop.Token);
                for (var end = EditorApplication.timeSinceStartup + 3.0; EditorApplication.timeSinceStartup < end;) yield return null;
                var playedTitle = playedCopy.title;
                yield return new ExitPlayMode();
                Assert.That(played, Is.True);
                Assert.That(playedTitle, Is.EqualTo("from a teammate"), "a running game is left alone");
                lamp = GameObject.Find("Lamp");
                door = GameObject.Find("Door");
                probe = lamp.GetComponent<TeamForgeComponentEditProbe>();
                yield return Until(() => probe.title == "during Play Mode", "the value that arrived during Play Mode");
                Assert.That(probe.speed, Is.EqualTo(7.5f));
                Edit(probe, "hidden", property => property.intValue = 4);
                yield return Until(() => HasShared(sceneId, lampId, "hidden", "4"), "an edit after Play Mode");
                Assert.That(HasShared(sceneId, lampId, "speed", "7.5"), Is.True, "nothing from Play Mode was shared");

                TeamForgeConnectionService.Disconnect();
                yield return Until(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected, "the first Editor to leave");
                EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                lamp = GameObject.Find("Lamp");
                door = GameObject.Find("Door");
                probe = lamp.GetComponent<TeamForgeComponentEditProbe>();
                Assert.That(probe.speed, Is.EqualTo(1f), "the file still has the old values");
                Assert.That(probe.target == null, Is.True);

                settings.UserName = "CI Inspector B";
                settings.UserId = "ci-inspector-b";
                settings.SaveSettings();
                TeamForgeConnectionService.Connect();
                yield return Until(() => probe.speed == 7.5f && probe.target == door && probe.title == "during Play Mode" &&
                    Mathf.Approximately(lamp.GetComponent<Light>().intensity, 3.25f) &&
                    door.GetComponent<MeshRenderer>().sortingOrder == 12, "the shared values to arrive");
            }
            finally
            {
                stop.Cancel();
                teammate.Abort();
                EditorSettings.enterPlayModeOptionsEnabled = playOptionsEnabled;
                EditorSettings.enterPlayModeOptions = playOptions;
                Selection.activeObject = null;
                TeamForgeConnectionService.Disconnect();
                previousSettings.Restore(settings);
                settings.SaveSettings();
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(scenePath);
                RemoveTemporaryFolderIfEmpty();
            }
        }

        private static void Edit(Component component, string path, Action<SerializedProperty> change)
        {
            using (var serialized = new SerializedObject(component))
            {
                change(serialized.FindProperty(path));
                Assert.That(serialized.ApplyModifiedProperties(), Is.True, path);
            }
        }

        private static TeamForgeHierarchyRegistry SharedRows =>
            (TeamForgeHierarchyRegistry)typeof(TeamForgeHierarchySyncService).GetField("Authoritative",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);

        private static TeamForgeHierarchyState SharedRow(GameObject target) =>
            TeamForgeObjectIdentity.TryGetCollaborativeObjectId(target, out var objectId) &&
            SharedRows.TryGet(AssetDatabase.AssetPathToGUID(target.scene.path), objectId, out var state) ? state : null;

        private static bool HasShared(string sceneId, string objectId, string path, string value) =>
            SharedRows.TryGet(sceneId, objectId, out var state) && state.ComponentEdits != null &&
            Array.Exists(state.ComponentEdits, edit => Array.Exists(edit.values, item => item.path == path && item.value == value));

        private static bool IsLocked(GameObject target) => SharedRow(target) is { } row &&
            TeamForgeAuthorityView.Current.Locks.TryGet(row.SceneId, row.ObjectId, out _);

        // The next test connects at once.
        [UnityTearDown]
        public IEnumerator WaitUntilDisconnected()
        {
            var deadline = EditorApplication.timeSinceStartup + 10.0;
            while (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected &&
                   EditorApplication.timeSinceStartup < deadline) yield return null;
        }

        private static IEnumerator Until(Func<bool> condition, string what)
        {
            var deadline = EditorApplication.timeSinceStartup + 20.0;
            while (!condition() && EditorApplication.timeSinceStartup < deadline) yield return null;
            Assert.That(condition(), Is.True, $"Waited 20 seconds for {what}. " +
                $"{TeamForgeConnectionService.State} {TeamForgeConnectionService.LastError} {TeamForgeHierarchySyncService.Status}");
        }

        private static async Task Join(ClientWebSocket socket, string sessionId, CancellationToken stop)
        {
            await socket.ConnectAsync(new Uri("ws://127.0.0.1:5080/ws"), stop);
            await Send(socket, new HelloMessage
            {
                type = "hello", protocolVersion = TeamForgeProtocol.Version, requestId = "ci-teammate", userName = "CI Teammate",
                userId = TeammateId, userColor = "#64B5F6", projectId = "ci-e2e-project", sessionId = sessionId,
                supportsPresence = true, supportsTransformSync = true, supportsHierarchySync = true,
            }, stop);
            var buffer = new ArraySegment<byte>(new byte[65536]);
            await socket.ReceiveAsync(buffer, stop);
            _ = Listen(socket, buffer, stop);
        }

        private static HierarchyOperationMessage TeammateEdit(GameObject target, Component component, string path, string kind, string value)
        {
            var row = SharedRow(target);
            return new HierarchyOperationMessage
            {
                type = "hierarchy_operation", protocolVersion = TeamForgeProtocol.Version, requestId = Guid.NewGuid().ToString("N"),
                operationId = Guid.NewGuid().ToString("N"), userId = TeammateId, kind = TeamForgeComponentEdits.OperationKind,
                sceneId = row.SceneId, objectId = row.ObjectId, baseRevision = row.HierarchyRevision, hasComponentEdits = true,
                componentEdits = new[]
                {
                    new TeamForgeComponentEditDto
                    {
                        type = TeamForgeComponentProperties.TypeNameOf(component), index = 0, count = 1,
                        values = new[] { new TeamForgeComponentValueDto { path = path, kind = kind, value = value } },
                    },
                },
            };
        }

        private static Task Send(ClientWebSocket socket, ProtocolEnvelope message, CancellationToken stop)
        {
            var json = message is HierarchyOperationMessage operation
                ? TeamForgePrimitiveHierarchyWire.SerializeOperation(operation) : JsonUtility.ToJson(message);
            return socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)), WebSocketMessageType.Text, true, stop);
        }

        // Reads what the Server sends until the test ends.
        private static async Task Listen(ClientWebSocket socket, ArraySegment<byte> buffer, CancellationToken stop)
        {
            try
            {
                while (socket.State == WebSocketState.Open) await socket.ReceiveAsync(buffer, stop);
            }
            catch (Exception) when (stop.IsCancellationRequested || socket.State != WebSocketState.Open) { }
        }
    }
}
