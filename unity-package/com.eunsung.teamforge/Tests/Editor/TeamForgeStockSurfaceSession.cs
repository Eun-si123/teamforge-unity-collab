using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Process = System.Diagnostics.Process;
using Connection = EunSung.TeamForge.TeamForgeConnectionService;
using Hierarchy = EunSung.TeamForge.TeamForgeHierarchySyncService;
using Colliders = EunSung.TeamForge.TeamForgeColliderSyncService;

namespace EunSung.TeamForge.Tests
{
    // Only the disposable validation project creates this session. The independent
    // Node participant observes normal production WebSocket messages.
    public sealed class TeamForgeStockSurfaceSession
    {
        private Process _peer;
        private string _originalSettings, _descriptorPath, _scenePath;
        private byte[] _originalDescriptor;
        private Reply _reply;
        private bool _legacy;
        private System.Threading.Tasks.Task<string> _errors;

        public IEnumerator VerifyMenuAndReconstruction(bool legacy = true)
        {
            _legacy = legacy;
            Assert.That(Application.isBatchMode, Is.True);
            Assert.That(Environment.GetCommandLineArgs(), Does.Contain("-teamforgePrimitiveE2E"));
            Assert.That(Connection.State, Is.EqualTo(TeamForgeConnectionState.Disconnected));
            Assert.That(Connection.ConnectionDesired, Is.False);
            for (var i = 0; i < SceneManager.sceneCount; i++)
                Assert.That(SceneManager.GetSceneAt(i).isDirty, Is.False, "Preserve unsaved scenes.");
            Assert.That(Colliders.LeaveScene(false, out var error), Is.True, error);
            var project = Directory.GetParent(Application.dataPath);
            _descriptorPath = Path.Combine(project.FullName, "ProjectSettings", "TeamForgeProject.json");
            _originalDescriptor = File.Exists(_descriptorPath) ? File.ReadAllBytes(_descriptorPath) : null;
            _originalSettings = EditorJsonUtility.ToJson(Connection.Settings);
            _scenePath = "Assets/TeamForgeDuplicate-" + Guid.NewGuid().ToString("N") + ".unity";
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var group = new GameObject("Surface group");
            Assert.That(EditorSceneManager.SaveScene(scene, _scenePath), Is.True);
            yield return StartPeer(project.Parent.FullName);
            Connection.Connect();
            yield return Wait(() => Connection.State == TeamForgeConnectionState.Connected && Hierarchy.SnapshotReady &&
                Hierarchy.TrackedObjectCount == 1 && !Hierarchy.HasPendingOperation, "Initial shared Hierarchy");
            Assert.That(Colliders.SharesWithOtherComponents, Is.True, "A new Session uses ordinary Component mode");
            if (_legacy) Assert.That(Colliders.JoinActiveScene(out error), Is.True, error);
            yield return Settled(1, _legacy ? "Explicit legacy Collider admission" : "Ordinary Component admission");
            var groupId = Id(group);

            yield return Read("observe");
            Assert.That(_reply.objects.Single().objectId, Is.EqualTo(groupId));
            var ids = new string[2];
            var shapes = new[] { PrimitiveType.Plane, PrimitiveType.Quad };
            var templates = new[] { TeamForgeStockSurface.Plane, TeamForgeStockSurface.Quad };
            var meshes = new (string, long)[2];
            var material = AssetIdentity(UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline.defaultMaterial);
            for (var i = 0; i < shapes.Length; i++)
            {
                Selection.activeObject = null;
                Assert.That(EditorApplication.ExecuteMenuItem("GameObject/3D Object/" + shapes[i]), Is.True);
                var source = Selection.activeGameObject;
                if (i == 1) GameObjectUtility.SetParentAndAlign(source, group);
                Selection.activeObject = null;
                var collider = source.GetComponent<MeshCollider>();
                var originalMesh = source.GetComponent<MeshFilter>().sharedMesh;
                meshes[i] = AssetIdentity(originalMesh);
                Assert.That(AssetIdentity(source.GetComponent<MeshRenderer>().sharedMaterial), Is.EqualTo(material));
                yield return Settled(i + 2, "Share " + shapes[i]);
                if (!_legacy) yield return Wait(() => TeamForgeSurfaceDuplicateTests.SurfaceShared(source), "Shared mesh and Collider");
                ids[i] = Id(source);
                Assert.That(source.GetComponents<Collider>().Single(), Is.SameAs(collider));
                Assert.That(source.GetComponent<MeshFilter>().sharedMesh, Is.SameAs(originalMesh));
                CheckSurface(source, i);
            }
            yield return Read("check");
            Assert.That(_reply.creations, Is.EqualTo(ids));
            CheckPeer();

            // The original signed scene contains only the group. The receiver
            // must materialize both objects from the session, without saved copies.
            yield return Disconnect();
            scene = EditorSceneManager.OpenScene(_scenePath, OpenSceneMode.Single);
            Assert.That(scene.GetRootGameObjects().Single().transform.childCount, Is.Zero);
            Connection.Connect();
            yield return Settled(3, "Reconstruct both surfaces");
            for (var i = 0; i < ids.Length; i++)
            {
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(ids[i], out var target), Is.True);
                if (!_legacy) yield return Wait(() => target.GetComponent<MeshFilter>()?.sharedMesh != null &&
                    target.GetComponent<MeshCollider>()?.sharedMesh != null && target.GetComponent<MeshRenderer>()?.sharedMaterial != null,
                    "Reconstructed ordinary Components");
                Assert.That(Id(target), Is.EqualTo(ids[i]));
                if (i == 0) Assert.That(target.transform.parent, Is.Null);
                else Assert.That(Id(target.transform.parent.gameObject), Is.EqualTo(groupId));
                CheckSurface(target, i);
            }
            Assert.That(Colliders.CatalogRows(), Is.Empty);
            yield return Read("check");
            Assert.That(_reply.creations, Is.EqualTo(ids), "Snapshot application must not echo a creation.");
            CheckPeer();

            // Close the live observer, check a late participant, then return
            // under the original observer identity with an empty local cache.
            foreach (var participant in new[] { "fresh", "observe" })
            {
                yield return Read(participant);
                Assert.That(_reply.creations, Is.Empty, "A new snapshot must not replay creates.");
                CheckPeer();
            }

            void CheckSurface(GameObject target, int i)
            {
                Assert.That(TeamForgePrimitiveTemplateRuntime.ValidateExisting(templates[i], target, out var why), Is.True, why);
                var mesh = target.GetComponent<MeshFilter>().sharedMesh;
                Assert.That(AssetIdentity(mesh), Is.EqualTo(meshes[i]));
                Assert.That(((MeshCollider)target.GetComponents<Collider>().Single()).sharedMesh, Is.SameAs(mesh));
                var renderer = target.GetComponent<MeshRenderer>();
                Assert.That(AssetIdentity(renderer.sharedMaterial), Is.EqualTo(material));
                Assert.That(renderer.sharedMaterial == UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline.defaultMaterial,
                    Is.True, "The current pipeline default must still be assigned.");
                Assert.That(renderer.renderingLayerMask, Is.EqualTo(1u));
            }

            void CheckPeer()
            {
                Assert.That(_reply.objects.Length, Is.EqualTo(3));
                for (var i = 0; i < ids.Length; i++)
                {
                    var row = _reply.objects.Single(item => item.objectId == ids[i]);
                    if (_legacy) Assert.That(row.primitiveTemplate, Is.EqualTo(templates[i]));
                    else
                    {
                        Assert.That(row.primitiveTemplate, Is.Null.Or.Empty);
                        Assert.That(TeamForgeSurfaceDuplicateTests.HasSurfaceComponents(row.componentEdits), Is.True);
                    }
                    Assert.That(row.parentObjectId, Is.EqualTo(i == 0 ? string.Empty : groupId));
                }
            }
        }

        // Import and scene reload can replace a managed asset wrapper. Compare
        // the actual persistent asset identity across those boundaries.
        private static (string, long) AssetIdentity(UnityEngine.Object asset)
        {
            Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long id), Is.True);
            Assert.That(guid, Is.Not.Empty);
            Assert.That(id, Is.Not.Zero);
            return (guid, id);
        }

        private static string Id(GameObject target)
        {
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(target, out var id), Is.True, target.name);
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(id, out var resolved), Is.True, id);
            Assert.That(resolved, Is.EqualTo(target), id);
            return id;
        }

        private IEnumerator Settled(int count, string step) => Wait(() =>
            Connection.State == TeamForgeConnectionState.Connected && Connection.StockSurfacesAvailable &&
            Hierarchy.SnapshotReady && Hierarchy.TrackedObjectCount == count && !Hierarchy.HasPendingOperation &&
            (_legacy ? Colliders.StructureReady : Colliders.SharesWithOtherComponents) && !Colliders.Pending, step);

        private static IEnumerator Wait(Func<bool> ready, string step)
        {
            var end = EditorApplication.timeSinceStartup + 25;
            while (!ready() && EditorApplication.timeSinceStartup < end) yield return null;
            Assert.That(ready(), Is.True, step + " | " + Connection.LastError + " | " + Hierarchy.StatusSummary +
                " | " + Hierarchy.TrackedObjectCount + " | " + Colliders.Status);
        }

        private IEnumerator StartPeer(string repo)
        {
            _peer = Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = Path.Combine(repo, "test-results", "host-bridge-node", "node"),
                WorkingDirectory = repo,
                Arguments = "server/test-support/surface-duplicate-peer.mjs " + _scenePath + " " + Application.unityVersion + (_legacy ? " legacy" : " modern"),
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            });
            _errors = _peer.StandardError.ReadToEndAsync();
            yield return Read(null);
            Assert.That(TeamForgeProjectValidation.TryValidateDescriptor(_reply.descriptor, out var error), Is.True, error);
            File.WriteAllText(_descriptorPath, JsonUtility.ToJson(_reply.descriptor), new UTF8Encoding(false));
            TeamForgeProjectService.ReloadDescriptor();
            var settings = Connection.Settings;
            settings.ServerAddress = _reply.serverAddress;
            settings.RealtimePath = "ws";
            settings.UserId = "surface-unity";
            settings.UserName = "Surface Unity";
            settings.UserColorHtml = "#E57373";
            settings.ProjectId = _reply.projectId;
            settings.SessionId = _reply.sessionId;
            settings.AuthenticationToken = string.Empty;
            settings.AutoReconnect = settings.ResumeAfterAssemblyReload = false;
        }

        private IEnumerator Read(string command)
        {
            if (command != null) _peer.StandardInput.WriteLine(command);
            var read = _peer.StandardOutput.ReadLineAsync();
            yield return Wait(() => read.IsCompleted, command ?? "Start surface observer");
            if (read.Result == null)
            {
                yield return Wait(() => _errors.IsCompleted, "Observer exit");
                Assert.Fail("Observer stopped: " + _errors.Result);
            }
            _reply = JsonUtility.FromJson<Reply>(read.Result);
        }

        private static IEnumerator Disconnect()
        {
            if (Connection.State != TeamForgeConnectionState.Disconnected &&
                Connection.State != TeamForgeConnectionState.Disconnecting)
            {
                Connection.Disconnect();
            }
            yield return Wait(() => Connection.State == TeamForgeConnectionState.Disconnected, "Disconnect");
        }

        public IEnumerator Restore()
        {
            if (_originalSettings == null) yield break;
            try
            {
                yield return Disconnect();
                Assert.That(Colliders.LeaveScene(false, out var error), Is.True, error);
            }
            finally
            {
                if (_peer != null)
                {
                    _peer.StandardInput.Close();
                    if (!_peer.WaitForExit(5000)) _peer.Kill();
                    _peer.Dispose();
                }
                EditorJsonUtility.FromJsonOverwrite(_originalSettings, Connection.Settings);
                Connection.Settings.SaveSettings();
                if (_originalDescriptor != null) File.WriteAllBytes(_descriptorPath, _originalDescriptor);
                else if (File.Exists(_descriptorPath)) File.Delete(_descriptorPath);
                TeamForgeProjectService.ReloadDescriptor();
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(_scenePath);
            }
        }

        [Serializable]
        private sealed class Reply
        {
            public string serverAddress, projectId, sessionId;
            public TeamForgeProjectDescriptor descriptor;
            public Row[] objects;
            public string[] creations;
        }

        [Serializable]
        private sealed class Row
        {
            public string objectId, parentObjectId, primitiveTemplate;
            public TeamForgeComponentEditDto[] componentEdits;
        }
    }
}
