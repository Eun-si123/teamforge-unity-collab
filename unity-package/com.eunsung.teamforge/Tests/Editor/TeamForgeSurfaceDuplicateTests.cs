using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Process = System.Diagnostics.Process;
using Connection = EunSung.TeamForge.TeamForgeConnectionService;
using Hierarchy = EunSung.TeamForge.TeamForgeHierarchySyncService;
using Colliders = EunSung.TeamForge.TeamForgeColliderSyncService;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeSurfaceDuplicateTests
    {
        private Process _peer;
        private string _originalSettings, _descriptorPath, _scenePath;
        private byte[] _originalDescriptor;
        private Reply _reply;
        private bool _legacy;
        private System.Threading.Tasks.Task<string> _errors;

        [UnityTest]
        public IEnumerator HierarchyDuplicatePreservesStockSurfacesAndSiblingOrderAcrossRejoin() => VerifyDuplicate(true);

        [UnityTest]
        public IEnumerator OrdinaryComponentSurfaceDuplicatePreservesMeshesAndSiblingOrderAcrossRejoin() => VerifyDuplicate(false);

        private IEnumerator VerifyDuplicate(bool legacy)
        {
            _legacy = legacy;
            if (!Application.isBatchMode || Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgePrimitiveE2E") < 0)
                Assert.Ignore("Requires the disposable primitive E2E project and its staged Node runtime.");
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
                TeamForgeProjectService.RegistrySnapshotReceived && Hierarchy.TrackedObjectCount == 1 && !Hierarchy.HasPendingOperation, "Initial shared Hierarchy");
            Assert.That(Colliders.SharesWithOtherComponents, Is.True, "This new Session starts in ordinary Component mode");
            if (_legacy) Assert.That(Colliders.JoinActiveScene(out error), Is.True, error);
            yield return Settled(1, _legacy ? "Explicit legacy Collider admission" : "Ordinary Component admission");
            var groupId = Id(group);

            var surfaces = new Dictionary<string, string>();
            var originals = new List<GameObject>();
            foreach (var shape in new[] { PrimitiveType.Plane, PrimitiveType.Quad })
            {
                Selection.activeObject = null;
                Assert.That(EditorApplication.ExecuteMenuItem("GameObject/3D Object/" + shape), Is.True);
                var source = Selection.activeGameObject;
                GameObjectUtility.SetParentAndAlign(source, group);
                Selection.activeObject = null;
                originals.Add(source);
                yield return Settled(1 + originals.Count, "Menu create " + shape);
                if (!_legacy) yield return Wait(() => SurfaceShared(source), "Shared mesh and Collider");
                surfaces.Add(Id(source), shape == PrimitiveType.Plane ? TeamForgeStockSurface.Plane : TeamForgeStockSurface.Quad);
            }
            var tail = new GameObject("Tail");
            tail.transform.SetParent(group.transform, false);
            yield return Settled(4, "Trailing sibling");
            var order = new[] { originals[0], originals[1], tail };
            var copies = new List<string>();
            yield return ComparePeer("observe", groupId, order, surfaces, copies);

            foreach (var source in originals)
            {
                var sourceId = Id(source);
                var originalCollider = source.GetComponent<MeshCollider>();
                var copy = Duplicate(source);
                var copyCollider = copy.GetComponent<MeshCollider>();
                Assert.That(copyCollider, Is.Not.SameAs(originalCollider));
                // Capture Unity's actual placement before the first Editor update or network response.
                var native = Children(group);
                Assert.That(native.Where(child => child != copy), Is.EqualTo(order));
                yield return Settled(1 + native.Length, "Duplicate " + source.name);
                if (!_legacy) yield return Wait(() => SurfaceShared(copy), "Shared duplicate mesh and Collider");
                Assert.That(Children(group), Is.EqualTo(native));
                Assert.That(Id(source), Is.EqualTo(sourceId));
                Assert.That(source.GetComponent<MeshCollider>(), Is.SameAs(originalCollider));
                Assert.That(copy.GetComponent<MeshCollider>(), Is.SameAs(copyCollider));
                Assert.That(copyCollider.sharedMesh, Is.EqualTo(originalCollider.sharedMesh));
                Assert.That(copy.GetComponent<MeshRenderer>().sharedMaterial,
                    Is.EqualTo(source.GetComponent<MeshRenderer>().sharedMaterial));
                order = native;
                copies.Add(Id(copy));
                surfaces.Add(Id(copy), surfaces[sourceId]);
                yield return ComparePeer("check", groupId, order, surfaces, copies);
            }

            var savedOrder = order.Select(Id).ToArray();
            // First reload the untouched signed source. Unity must reconstruct every
            // surface from authority. Then save that result and rebind the same IDs.
            foreach (var saved in new[] { false, true })
            {
                if (saved) Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                if (saved) AssertSavedIdentities(order, savedOrder, "after save");
                yield return Disconnect();
                if (saved) AssertSavedIdentities(order, savedOrder, "after disconnect");
                scene = EditorSceneManager.OpenScene(_scenePath, OpenSceneMode.Single);
                group = scene.GetRootGameObjects().Single();
                Assert.That(group.transform.childCount, Is.EqualTo(saved ? savedOrder.Length : 0));
                if (saved) AssertSavedIdentities(Children(group), savedOrder, "before reconnect");
                Connection.Connect();
                yield return Settled(6, saved ? "Rejoin saved scene" : "Reconstruct from snapshot");
                Assert.That(Id(group), Is.EqualTo(groupId));
                order = Children(group);
                if (!_legacy)
                {
                    yield return Wait(() => surfaces.Keys.All(SurfaceMaterialized), "Reconstructed ordinary Components");
                    order = Children(group);
                }
                Assert.That(order.Select(Id), Is.EqualTo(savedOrder));
                yield return ComparePeer("check", groupId, order, surfaces, copies);
            }
            yield return ComparePeer("fresh", groupId, order, surfaces, new List<string>());
        }

        private static void AssertSavedIdentities(GameObject[] children, string[] ids, string stage)
        {
            for (var i = 0; i < ids.Length; i++)
                Assert.That(TeamForgeHierarchyIdentityRegistry.HasCurrentSavedAlias(ids[i], children[i]),
                    Is.True, "Missing saved identity for " + children[i].name + " " + stage);
        }

        private static GameObject Duplicate(GameObject source)
        {
            // SceneHierarchy.DuplicateGO dispatches here. Edit/Duplicate otherwise
            // depends on the focused window, which is absent in batch mode.
            var duplicate = typeof(ClipboardUtility).GetMethod("DuplicateGO", BindingFlags.Static | BindingFlags.Public |
                BindingFlags.NonPublic, null, new[] { typeof(Transform) }, null);
            Assert.That(duplicate, Is.Not.Null, "Unity Hierarchy Duplicate command changed");
            Selection.activeGameObject = source;
            duplicate.Invoke(null, new object[] { null });
            var copy = Selection.activeGameObject;
            Selection.activeObject = null;
            Assert.That(copy, Is.Not.Null.And.Not.SameAs(source));
            return copy;
        }

        private static GameObject[] Children(GameObject group) =>
            group.transform.Cast<Transform>().Select(child => child.gameObject).ToArray();

        private static string Id(GameObject target)
        {
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(target, out var id), Is.True, target.name);
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(id, out var resolved), Is.True, id);
            Assert.That(resolved, Is.EqualTo(target), id);
            return id;
        }

        private IEnumerator ComparePeer(string command, string parent, GameObject[] order,
            Dictionary<string, string> surfaces, List<string> copies)
        {
            yield return Read(command);
            Assert.That(_reply.creations, Is.EqualTo(copies));
            Assert.That(_reply.objects.Length, Is.EqualTo(1 + order.Length));
            var children = _reply.objects.Where(row => row.parentObjectId == parent).OrderBy(row => row.siblingIndex).ToArray();
            Assert.That(children.Select(row => row.objectId), Is.EqualTo(order.Select(Id)));
            Assert.That(children.Select(row => row.name), Is.EqualTo(order.Select(child => child.name)));
            for (var i = 0; i < order.Length; i++)
            {
                var row = children[i];
                Assert.That(row.siblingIndex, Is.EqualTo(i));
                if (!surfaces.TryGetValue(row.objectId, out var template)) continue;
                Assert.That(TeamForgeHierarchyIdentityRegistry.IsLogicalId(row.objectId), Is.True);
                if (_legacy) Assert.That(row.primitiveTemplate, Is.EqualTo(template));
                else
                {
                    Assert.That(row.primitiveTemplate, Is.Null.Or.Empty);
                    Assert.That(HasSurfaceComponents(row.componentEdits), Is.True, "The independent peer must receive the actual mesh and Collider");
                }
                Assert.That(TeamForgePrimitiveTemplateRuntime.ValidateExisting(template, order[i], out var error), Is.True, error);
                var collider = order[i].GetComponents<Collider>().Single();
                Assert.That(collider, Is.TypeOf<MeshCollider>());
                Assert.That(((MeshCollider)collider).sharedMesh, Is.EqualTo(order[i].GetComponent<MeshFilter>().sharedMesh));
            }
            Assert.That(Colliders.CatalogRows(), Is.Empty);
            if (!_legacy) Assert.That(Colliders.SharesWithOtherComponents, Is.True);
        }

        private IEnumerator Settled(int count, string step) => Wait(() =>
            Connection.State == TeamForgeConnectionState.Connected && Connection.StockSurfacesAvailable &&
            Hierarchy.SnapshotReady && Hierarchy.TrackedObjectCount == count && !Hierarchy.HasPendingOperation &&
            (_legacy ? Colliders.StructureReady : Colliders.SharesWithOtherComponents) && !Colliders.Pending, step);

        // Unity GetComponent can return a detached managed wrapper in the
        // Editor. The CLR null-conditional operator does not use Unity's null
        // equality. Poll the actual components and assets, not the wrapper.
        internal static bool SurfaceMaterialized(string objectId)
        {
            if (!TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var target) || target == null) return false;
            return SurfaceComponentsReady(target);
        }

        internal static bool SurfaceComponentsReady(GameObject target)
        {
            if (target == null || !target.TryGetComponent<MeshFilter>(out var filter) || filter == null ||
                !target.TryGetComponent<MeshCollider>(out var collider) || collider == null ||
                !target.TryGetComponent<MeshRenderer>(out var renderer) || renderer == null) return false;
            return filter.sharedMesh != null && collider.sharedMesh != null &&
                filter.sharedMesh == collider.sharedMesh && renderer.sharedMaterial != null;
        }

        internal static bool SurfaceShared(GameObject target) =>
            Hierarchy.TryFindSharedRow(target, out var row) && HasSurfaceComponents(row.ComponentEdits);

        internal static bool HasSurfaceComponents(TeamForgeComponentEditDto[] edits)
        {
            if (edits == null) return false;
            var mesh = edits.SingleOrDefault(edit => edit.type.StartsWith("UnityEngine.MeshFilter, ", StringComparison.Ordinal) && edit.count == 1);
            var collider = edits.SingleOrDefault(edit => edit.type.StartsWith("UnityEngine.MeshCollider, ", StringComparison.Ordinal) && edit.count == 1);
            var meshRef = mesh?.values?.SingleOrDefault(value => value.path == "m_Mesh" && value.kind == "reference")?.value;
            var colliderRef = collider?.values?.SingleOrDefault(value => value.path == "m_Mesh" && value.kind == "reference")?.value;
            return !string.IsNullOrEmpty(meshRef) && meshRef.StartsWith("asset:", StringComparison.Ordinal) && meshRef == colliderRef;
        }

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
            settings.UserId = "duplicate-unity";
            settings.UserName = "Duplicate Unity";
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
            yield return Wait(() => read.IsCompleted, command ?? "Start duplicate observer");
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
                Assert.That(Hierarchy.SnapshotReady, Is.False, "A disconnected hierarchy must stop scanning immediately");
            }
            yield return Wait(() => Connection.State == TeamForgeConnectionState.Disconnected, "Disconnect");
        }

        [UnityTearDown]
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
                    _peer = null;
                }
                EditorJsonUtility.FromJsonOverwrite(_originalSettings, Connection.Settings);
                Connection.Settings.SaveSettings();
                if (_originalDescriptor != null) File.WriteAllBytes(_descriptorPath, _originalDescriptor);
                else if (File.Exists(_descriptorPath)) File.Delete(_descriptorPath);
                TeamForgeProjectService.ReloadDescriptor();
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(_scenePath);
                _originalSettings = null;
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
            public string objectId, parentObjectId, name, primitiveTemplate;
            public int siblingIndex;
            public TeamForgeComponentEditDto[] componentEdits;
        }
    }

    // This pure readiness test owns no network process or saved project state.
    // Keep it separate from the Unity coroutine fixture and its teardown.
    public sealed class TeamForgeSurfaceReadinessTests
    {
        [Test]
        public void SurfaceReadinessWaitsForMissingUnityComponentsAndMesh()
        {
            var bare = new GameObject("Pending surface");
            var surface = GameObject.CreatePrimitive(PrimitiveType.Plane);
            try
            {
                Assert.That(TeamForgeSurfaceDuplicateTests.SurfaceComponentsReady(bare), Is.False);
                var filter = bare.AddComponent<MeshFilter>();
                var collider = bare.AddComponent<MeshCollider>();
                var renderer = bare.AddComponent<MeshRenderer>();
                Assert.That(TeamForgeSurfaceDuplicateTests.SurfaceComponentsReady(bare), Is.False);
                filter.sharedMesh = surface.GetComponent<MeshFilter>().sharedMesh;
                renderer.sharedMaterial = surface.GetComponent<MeshRenderer>().sharedMaterial;
                Assert.That(TeamForgeSurfaceDuplicateTests.SurfaceComponentsReady(bare), Is.False);
                collider.sharedMesh = filter.sharedMesh;
                Assert.That(TeamForgeSurfaceDuplicateTests.SurfaceComponentsReady(bare), Is.True);
                UnityEngine.Object.DestroyImmediate(bare);
                Assert.That(TeamForgeSurfaceDuplicateTests.SurfaceComponentsReady(bare), Is.False);
            }
            finally
            {
                if (bare != null) UnityEngine.Object.DestroyImmediate(bare);
                if (surface != null) UnityEngine.Object.DestroyImmediate(surface);
            }
        }
    }
}
