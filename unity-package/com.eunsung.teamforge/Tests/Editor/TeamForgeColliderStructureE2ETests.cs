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

namespace EunSung.TeamForge.Tests
{
    // Drives production authority/transport/apply paths in one actual Editor.
    // The other participant is Node; this is not two-Editor field evidence.
    public sealed partial class TeamForgeColliderStructureE2ETests
    {
        private const string Folder = "Assets/__TeamForgeM2E2E";
        private const string BoxType = "UnityEngine.BoxCollider";
        private const string SphereType = "UnityEngine.SphereCollider";
        private const string CapsuleType = "UnityEngine.CapsuleCollider";
        private const string InterruptedOwnerName = "M4 unconfirmed name before disconnect";
        private const string RecoveredOwnerName = "M4 reviewed local Hierarchy name";
        private static readonly Vector3 RecoveredChildPosition = new Vector3(0.25f, 0.5f, 0.75f);
        private CleanupState _cleanup;
        private string _diagnostics = string.Empty;
        private string _sourceSha = string.Empty;
        private bool _primitiveEnabled;
        private bool _primitiveCreate;
        private bool _primitiveRemoteApply;
        private bool _primitiveColliderEdit;
        private bool _primitiveReconnectDelete;
        private readonly List<TeamForgeColliderComponentCatalogRow> _nativeCapsuleRows = new List<TeamForgeColliderComponentCatalogRow>();
        private bool _durableEnabled;
        private bool _durableRestartVerified;
        private bool _durableTransformEnabled;
        private bool _durableTransformVerified;
        private bool _durableHierarchyEnabled;
        private bool _durableHierarchyVerified;
        private bool _durableReparentEnabled;
        private bool _durableReparentVerified;
        private bool _durableSiblingEnabled;
        private bool _durableSiblingVerified;
        private bool _durableDeleteVerified;

        private sealed class CleanupState
        {
            internal TeamForgeConnectionSettings Settings;
            internal string OriginalSettings;
            internal bool WasPropertyOptedIn;
            internal bool WasStructureOptedIn;
            internal bool WasPrimitiveOptedIn;
            internal string DescriptorPath;
            internal byte[] OriginalDescriptor;
            internal string ScenePath;
            internal string RetainedRenameKey;
        }

        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_ColliderAddEditSaveReopenRemoveAndReconnect()
        {
            var enabled = false;
            foreach (var argument in Environment.GetCommandLineArgs())
            {
                if (string.Equals(argument, "-teamforgeComponentStructureE2E", StringComparison.OrdinalIgnoreCase))
                    enabled = true;
                if (string.Equals(argument, "-teamforgePrimitiveE2E", StringComparison.OrdinalIgnoreCase))
                    _primitiveEnabled = true;
                if (string.Equals(argument, "-teamforgeDurableE2E", StringComparison.OrdinalIgnoreCase))
                    _durableEnabled = true;
                if (string.Equals(argument, "-teamforgeDurableTransformE2E", StringComparison.OrdinalIgnoreCase))
                    _durableTransformEnabled = true;
                if (string.Equals(argument, "-teamforgeDurableHierarchyE2E", StringComparison.OrdinalIgnoreCase))
                    _durableHierarchyEnabled = true;
                if (string.Equals(argument, "-teamforgeDurableReparentE2E", StringComparison.OrdinalIgnoreCase))
                    _durableReparentEnabled = true;
                if (string.Equals(argument, "-teamforgeDurableSiblingE2E", StringComparison.OrdinalIgnoreCase))
                    _durableSiblingEnabled = true;
            }
            if (!enabled)
                Assert.Ignore("Production Collider lifecycle E2E requires its Node fixture and -teamforgeComponentStructureE2E.");
            Assert.That(!_durableEnabled || _primitiveEnabled, Is.True,
                "Durable restart E2E requires the full shared primitive E2E.");
            Assert.That(!_durableTransformEnabled || _durableEnabled, Is.True,
                "Transform recovery E2E requires durable restart E2E.");
            Assert.That(!_durableHierarchyEnabled || _durableTransformEnabled, Is.True,
                "Hierarchy recovery E2E requires the full durable recovery sequence.");
            Assert.That(!_durableReparentEnabled || _durableHierarchyEnabled, Is.True,
                "Reparent recovery E2E requires the full durable recovery sequence.");
            Assert.That(!_durableSiblingEnabled || _durableReparentEnabled, Is.True,
                "Sibling recovery E2E follows restored root placement.");
            for (var index = 0; index < SceneManager.sceneCount; index++)
            {
                var openScene = SceneManager.GetSceneAt(index);
                if (openScene.IsValid() && openScene.isLoaded && openScene.isDirty)
                    Assert.Ignore("M2 E2E requires clean open Scenes; existing unsaved work was preserved.");
            }

            var settings = TeamForgeConnectionService.Settings;
            var projectRoot = Directory.GetParent(Application.dataPath).FullName;
            var descriptorPath = Path.Combine(projectRoot, "ProjectSettings", "TeamForgeProject.json");
            var fixtureRoot = Path.GetFullPath(Path.Combine(projectRoot, "..", "test-results", "component-structure-e2e"));
            _cleanup = new CleanupState
            {
                Settings = settings, OriginalSettings = EditorJsonUtility.ToJson(settings),
                WasPropertyOptedIn = TeamForgeConnectionService.ComponentPropertySyncOptIn,
                WasStructureOptedIn = TeamForgeConnectionService.ComponentStructureSyncOptIn,
                WasPrimitiveOptedIn = TeamForgeConnectionService.PrimitiveTemplateSyncOptIn,
                DescriptorPath = descriptorPath,
                OriginalDescriptor = File.Exists(descriptorPath) ? File.ReadAllBytes(descriptorPath) : null,
            };
            // Arm cleanup before Disconnect mutates ResumeAfterAssemblyReload.
            BeginCleanupDisconnect();
            yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                10, "Disconnect before M2 E2E");
            var appliedProperties = new List<string>();
            var appliedTransforms = new List<string>();
            var appliedRenames = new List<HierarchyAppliedMessage>();
            var appliedPlacements = new List<HierarchyAppliedMessage>();
            Action<string, string> capture = (type, json) =>
            {
                if (type == "component_property_applied") appliedProperties.Add(json);
            };
            Action<string, string> captureTransform = (type, json) =>
            {
                if (type == "transform_applied") appliedTransforms.Add(json);
            };
            Action<string, string> captureHierarchy = (type, json) =>
            {
                if (!_durableHierarchyEnabled || type != "hierarchy_applied") return;
                var applied = JsonUtility.FromJson<HierarchyAppliedMessage>(json);
                if (applied.kind == "rename_object" && !applied.replayed) appliedRenames.Add(applied);
                if (_durableReparentEnabled && applied.kind == "reparent_object" && !applied.replayed)
                    appliedPlacements.Add(applied);
                if (_durableSiblingEnabled && applied.kind == "reorder_sibling" && !applied.replayed)
                    appliedPlacements.Add(applied);
            };
            TeamForgeConnectionService.ComponentMessageReceived += capture;
            TeamForgeConnectionService.TransformMessageReceived += captureTransform;
            TeamForgeConnectionService.HierarchyMessageReceived += captureHierarchy;
            var passed = false;
            try
            {
                Assert.That(TeamForgeColliderSyncService.LeaveScene(true, out var error), Is.True, error);
                // This scenario drives each join itself (ACK loss, reopen, durable
                // rejoin). The production M1 E2E covers automatic admission.
                TeamForgeColliderSyncService.AutomaticAdmission = false;
                Assert.That(TeamForgeConnectionService.TrySetComponentPropertySyncOptIn(true, out error), Is.True, error);
                Assert.That(TeamForgeConnectionService.TrySetComponentStructureSyncOptIn(true, out error), Is.True, error);
                Assert.That(TeamForgeConnectionService.TrySetPrimitiveTemplateSyncOptIn(_primitiveEnabled, out error), Is.True, error);
                using (TeamForgeTransformSyncService.SuppressSelectionLock()) Selection.activeObject = null;
                if (!AssetDatabase.IsValidFolder(Folder))
                    AssetDatabase.CreateFolder("Assets", "__TeamForgeM2E2E");
                var scenePath = Folder + "/" + Guid.NewGuid().ToString("N") + ".unity";
                _cleanup.ScenePath = scenePath;
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var owner = new GameObject("M2 exact Collider owner");
                var initialBox = owner.AddComponent<BoxCollider>();
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                AssetDatabase.ImportAsset(scenePath, ImportAssetOptions.ForceSynchronousImport);
                Assert.That(TeamForgeWp6SceneInventory.TryCapture(scene, out var inventory, out error), Is.True, error);
                Assert.That(TeamForgeWp6ComponentIdentity.TryCapture(initialBox, out var initialIdentity, out error),
                    Is.True, error);
                var sceneId = inventory.SceneId;
                var objectId = initialIdentity.ObjectId;
                var savedSceneFile = Path.Combine(projectRoot, scenePath);
                var originalSavedSceneBytes = File.ReadAllBytes(savedSceneFile);
                var originalSavedMetaBytes = File.ReadAllBytes(savedSceneFile + ".meta");
                Directory.CreateDirectory(fixtureRoot);
                WriteFixtureRequest(fixtureRoot, scenePath, inventory, initialIdentity, owner,
                    _primitiveEnabled, _durableEnabled, _durableTransformEnabled, _durableHierarchyEnabled, _durableReparentEnabled,
                    _durableSiblingEnabled);
                var readyPath = Path.Combine(fixtureRoot, "ready.json");
                yield return Wait(() => File.Exists(readyPath), 90, "M2 signed real Scene publication");
                var ready = JsonUtility.FromJson<FixtureReady>(File.ReadAllText(readyPath));
                Assert.That(ready, Is.Not.Null);
                Assert.That(ready.serverAddress, Is.EqualTo("http://127.0.0.1:5084"));
                Assert.That(ready.lateJoinServerRevision, Is.GreaterThan(0));
                Assert.That(ready.primitiveEnabled, Is.EqualTo(_primitiveEnabled),
                    "The Node fixture and real Editor must exercise the same negotiated feature scope.");
                Assert.That(ready.durableEnabled, Is.EqualTo(_durableEnabled));
                Assert.That(ready.durableTransformEnabled, Is.EqualTo(_durableTransformEnabled));
                Assert.That(ready.durableHierarchyEnabled, Is.EqualTo(_durableHierarchyEnabled));
                Assert.That(ready.durableReparentEnabled, Is.EqualTo(_durableReparentEnabled));
                Assert.That(ready.durableSiblingEnabled, Is.EqualTo(_durableSiblingEnabled));
                _sourceSha = ready.sourceSha;
                ConfigureFixtureEditor(ready, descriptorPath, settings);
                Assert.That(scene.isDirty, Is.False, "A genuinely fresh Editor starts from the clean saved source.");
                Assert.That(owner.name, Is.EqualTo("M2 exact Collider owner"));
                Assert.That(owner.transform.localPosition, Is.EqualTo(Vector3.zero));
                Assert.That(TeamForgeColliderSyncService.SceneId, Is.Empty,
                    "This Editor must not reuse a prior local Collider admission.");
                Assert.That(TeamForgeColliderSyncService.CatalogRows(), Is.Empty);
                TeamForgeConnectionService.Connect();
                yield return Wait(ConnectionReady, 30, "Negotiated M2 connection and Project/Hierarchy registry");
                if (_durableEnabled)
                {
                    Assert.That(TeamForgeConnectionService.AuthorityEpoch, Is.EqualTo(ready.authorityEpoch));
                    Assert.That(TeamForgeConnectionService.DurableSessionId, Is.EqualTo(ready.durableSessionId));
                }
                yield return Wait(() => owner.name == ready.lateJoinOwnerName &&
                    owner.transform.localPosition == ready.lateJoinLocalPosition && scene.isDirty,
                    30, "Retained authority changes dirty the fresh Scene before Collider admission");
                Assert.That(TeamForgeAuthorityView.Current.SessionRevision,
                    Is.GreaterThanOrEqualTo(ready.lateJoinServerRevision));
                Assert.That(TeamForgeColliderSyncService.Ready, Is.False,
                    "Hierarchy/Transform snapshot apply must precede this Editor's first Collider join.");
                Assert.That(owner.GetComponent<BoxCollider>(), Is.SameAs(initialBox));
                Assert.That(owner.GetComponents<BoxCollider>(), Has.Length.EqualTo(1));
                Assert.That(initialBox.center, Is.EqualTo(Vector3.zero));
                Assert.That(initialBox.size, Is.EqualTo(Vector3.one));
                Assert.That(File.ReadAllBytes(savedSceneFile), Is.EqualTo(originalSavedSceneBytes),
                    "Authoritative loaded-Scene changes must not rewrite the signed source on disk.");
                Assert.That(File.ReadAllBytes(savedSceneFile + ".meta"), Is.EqualTo(originalSavedMetaBytes));
                Assert.That(TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out _, out error), Is.True, error);
                Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out error), Is.True, error);
                yield return Wait(() => CatalogReady(1), 30, "Fresh dirty-Scene join to the retained signed M2 catalog");
                Assert.That(FindRow(initialIdentity.ComponentId), Is.Not.Null);
                Assert.That(Resolve<BoxCollider>(FindRow(initialIdentity.ComponentId)), Is.SameAs(initialBox));
                Assert.That(owner.name, Is.EqualTo(ready.lateJoinOwnerName));
                Assert.That(owner.transform.localPosition, Is.EqualTo(ready.lateJoinLocalPosition));
                Assert.That(scene.isDirty, Is.True);
                Assert.That(File.ReadAllBytes(savedSceneFile), Is.EqualTo(originalSavedSceneBytes));
                Assert.That(File.ReadAllBytes(savedSceneFile + ".meta"), Is.EqualTo(originalSavedMetaBytes));
                Selection.activeGameObject = owner;
                yield return Wait(OwnsSelectedLock, 15, "M2 owner lock");
                var singleBox = TeamForgeEditComparisonWindow.ColliderFingerprint(owner, sceneId, objectId);
                Assert.That(singleBox, Is.EqualTo(TeamForgeEditComparisonWindow.ColliderFingerprint(owner)));

                var beforeIds = CatalogIds();
                Assert.That(TeamForgeColliderSyncService.AddColliderToSelection(BoxType, out error), Is.True, error);
                yield return Wait(() => CatalogReady(2), 15, "First authorized BoxCollider add");
                var first = NewlyAdded(beforeIds, BoxType, objectId);
                var firstId = first.componentId;
                var firstBox = Resolve<BoxCollider>(first);
                beforeIds = CatalogIds();
                Assert.That(TeamForgeColliderSyncService.AddColliderToSelection(BoxType, out error), Is.True, error);
                yield return Wait(() => CatalogReady(3), 15, "Second same-type authorized BoxCollider add");
                var second = NewlyAdded(beforeIds, BoxType, objectId);
                var secondId = second.componentId;
                var secondBox = Resolve<BoxCollider>(second);
                Assert.That(firstId, Is.Not.EqualTo(secondId));
                Assert.That(firstBox, Is.Not.SameAs(secondBox));
                Assert.That(owner.GetComponents<BoxCollider>(), Has.Length.EqualTo(3));
                var beforeEdit = TeamForgeEditComparisonWindow.ColliderFingerprint(owner, sceneId, objectId);
                Assert.That(beforeEdit, Is.Not.EqualTo("-").And.Not.EqualTo(singleBox));

                var propertyCount = appliedProperties.Count;
                firstBox.center = Vector3.right * 100001f;
                yield return Wait(() => TeamForgeColliderSyncService.Status.Contains("outside"),
                    15, "Observe the unshareable center on the still-present logical Collider");
                Assert.That(CatalogReady(3) && OwnsSelectedLock(), Is.True);
                Assert.That(TeamForgeColliderSyncService.StructureRecoveryCount, Is.Zero);
                Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.Zero);
                Assert.That(appliedProperties.Count, Is.EqualTo(propertyCount));
                Assert.That(firstBox.center.x, Is.EqualTo(100001f));

                firstBox.center = new Vector3(1f, 2f, 3f);
                EditorSceneManager.MarkSceneDirty(scene);
                yield return Wait(() => appliedProperties.Count > propertyCount && !TeamForgeColliderSyncService.Pending,
                    15, "Property commit on the first logical Component");
                Assert.That(TeamForgeColliderProperty.TryParseRow(appliedProperties[propertyCount], out var correctedCenter, out _), Is.True);
                Assert.That(correctedCenter.ComponentId, Is.EqualTo(firstId));
                Assert.That(correctedCenter.Path, Is.EqualTo("m_Center"));
                Assert.That(correctedCenter.Vector, Is.EqualTo(new Vector3(1f, 2f, 3f)));
                var centerOnly = TeamForgeEditComparisonWindow.ColliderFingerprint(owner, sceneId, objectId);
                Assert.That(centerOnly, Is.Not.EqualTo("-").And.Not.EqualTo(beforeEdit));
                propertyCount = appliedProperties.Count;
                firstBox.size = new Vector3(2f, 3f, 4f);
                yield return Wait(() => appliedProperties.Count > propertyCount && !TeamForgeColliderSyncService.Pending,
                    15, "Continuous logical Component property commit");
                var editedBoxes = TeamForgeEditComparisonWindow.ColliderFingerprint(owner, sceneId, objectId);
                Assert.That(editedBoxes, Is.Not.EqualTo("-").And.Not.EqualTo(centerOnly));
                Assert.That(secondBox.center, Is.EqualTo(Vector3.zero));
                Assert.That(initialBox.center, Is.EqualTo(Vector3.zero));
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                Assert.That(TeamForgeColliderComponentBindings.RefreshSavedBindings(out error), Is.True, error);
                TeamForgeConnectionService.Disconnect();
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                    10, "Disconnect after saving native aliases");
                using (TeamForgeTransformSyncService.SuppressSelectionLock()) Selection.activeObject = null;
                scene = ReopenWithoutBase(scenePath);
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(objectId, out owner), Is.True);
                Assert.That(AssetDatabase.AssetPathToGUID(scene.path), Is.EqualTo(sceneId));
                TeamForgeConnectionService.Connect();
                yield return Wait(ConnectionReady, 30, "Reconnect after actual Scene reopen");
                Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out error), Is.True, error);
                yield return Wait(() => CatalogReady(3), 30, "Runtime catalog after saved Scene reopen");
                first = FindRow(firstId); second = FindRow(secondId);
                Assert.That(first, Is.Not.Null); Assert.That(second, Is.Not.Null);
                firstBox = Resolve<BoxCollider>(first); secondBox = Resolve<BoxCollider>(second);
                Assert.That(firstBox.center, Is.EqualTo(new Vector3(1f, 2f, 3f)));
                Assert.That(firstBox.size, Is.EqualTo(new Vector3(2f, 3f, 4f)));
                Assert.That(secondBox.center, Is.EqualTo(Vector3.zero));
                Assert.That(owner.GetComponents<BoxCollider>(), Has.Length.EqualTo(3),
                    "Reopen must recover exact aliases instead of adding duplicate Colliders.");
                Assert.That(TeamForgeEditComparisonWindow.ColliderFingerprint(owner, sceneId, objectId), Is.EqualTo(editedBoxes));
                var reversed = owner.GetComponents<Collider>().Reverse().ToArray();
                var copiedRows = TeamForgeColliderSyncService.ComparisonRows(sceneId, objectId);
                Assert.That(TeamForgeEditComparisonWindow.MultipleColliderFingerprint(reversed, copiedRows), Is.EqualTo(editedBoxes));
                Array.Reverse(copiedRows);
                Assert.That(TeamForgeEditComparisonWindow.MultipleColliderFingerprint(reversed, copiedRows), Is.EqualTo(editedBoxes));
                Assert.That(TeamForgeEditComparisonWindow.MultipleColliderFingerprint(reversed.Take(1).ToArray(), copiedRows), Is.EqualTo("-"));
                // A copied row using the local saved alias cannot attest to
                // the original shared ID, even if it resolves to the same Box.
                var substitute = copiedRows.Single(row => row.componentId == secondId);
                substitute.componentId = GlobalObjectId.GetGlobalObjectIdSlow(secondBox).ToString();
                Assert.That(TeamForgeEditComparisonWindow.MultipleColliderFingerprint(reversed, copiedRows),
                    Is.Not.EqualTo(editedBoxes));
                substitute.componentId = firstId;
                Assert.That(TeamForgeEditComparisonWindow.MultipleColliderFingerprint(reversed, copiedRows), Is.EqualTo("-"));

                Selection.activeGameObject = owner;
                yield return Wait(OwnsSelectedLock, 15, "Reopened owner lock");
                Assert.That(TeamForgeColliderSyncService.RemoveCollider(first, out error), Is.True, error);
                yield return Wait(() => CatalogReady(2) && FindRow(firstId) == null, 15, "Remove the exact first logical Collider");
                Assert.That(TeamForgeColliderComponentBindings.TryResolve(sceneId, objectId, firstId, BoxType,
                    out _, out _), Is.False);
                Assert.That(Resolve<BoxCollider>(FindRow(secondId)), Is.SameAs(secondBox));
                Assert.That(secondBox.center, Is.EqualTo(Vector3.zero));
                Assert.That(owner.GetComponents<BoxCollider>(), Has.Length.EqualTo(2));

                Assert.That(TeamForgeColliderSyncService.UndoOwnEdit(), Is.True);
                yield return Wait(() => CatalogReady(3) && FindRow(firstId) != null, 15, "Conditional own remove compensation");
                firstBox = Resolve<BoxCollider>(FindRow(firstId));
                Assert.That(firstBox.center, Is.EqualTo(new Vector3(1f, 2f, 3f)));
                Assert.That(firstBox.size, Is.EqualTo(new Vector3(2f, 3f, 4f)));
                Assert.That(Resolve<BoxCollider>(FindRow(secondId)), Is.SameAs(secondBox));
                Assert.That(TeamForgeColliderSyncService.RedoOwnEdit(), Is.True);
                yield return Wait(() => CatalogReady(2) && FindRow(firstId) == null, 15, "Conditional own structural Redo");
                Assert.That(owner.GetComponents<BoxCollider>(), Has.Length.EqualTo(2));

                Assert.That(TeamForgeTransformSyncService.ReleaseSelectedLock(), Is.True);
                Selection.activeObject = null;
                WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
                { phase = "remote", sceneId = sceneId, objectId = objectId, componentId = secondId }));
                var peerResultPath = Path.Combine(fixtureRoot, "peer-result.json");
                yield return Wait(() => File.Exists(peerResultPath) && secondBox.center == new Vector3(7f, 8f, 9f) &&
                    CatalogReady(3), 30, "Remote Node structure add and logical property apply");
                var peerResult = JsonUtility.FromJson<PeerResult>(File.ReadAllText(peerResultPath));
                Assert.That(peerResult.remoteCommitted, Is.True);
                var remoteSphere = Resolve<SphereCollider>(FindRow(peerResult.addedComponentId));
                Assert.That(remoteSphere.radius, Is.EqualTo(1.75f));
                Assert.That(Resolve<BoxCollider>(FindRow(secondId)), Is.SameAs(secondBox));

                WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
                { phase = "hold_next_ack", sceneId = sceneId, objectId = objectId, componentId = secondId }));
                yield return Wait(() => File.Exists(Path.Combine(fixtureRoot, "fault-ready.json")),
                    15, "Owned relay armed for structural ACK loss");
                Selection.activeGameObject = owner;
                yield return Wait(OwnsSelectedLock, 15, "Lock before lost structural ACK");
                Assert.That(TeamForgeColliderSyncService.AddColliderToSelection(BoxType, out error), Is.True, error);
                var heldPath = Path.Combine(fixtureRoot, "held-ack.json");
                yield return Wait(() => TeamForgeColliderSyncService.Pending && File.Exists(heldPath),
                    15, "Server accepted an add whose origin ACK is held");
                var held = JsonUtility.FromJson<HeldAcknowledgement>(File.ReadAllText(heldPath));
                Assert.That(TeamForgeColliderComponentCatalogRow.IsLogicalComponentId(held.componentId), Is.True);
                TeamForgeConnectionService.Disconnect();
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                    10, "Disconnect as the last peer after the accepted add");
                TeamForgeConnectionService.Connect();
                yield return Wait(ConnectionReady, 30, "Reconnect after accepted add ACK loss");
                Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out error), Is.True, error);
                yield return Wait(() => CatalogReady(4) && FindRow(held.componentId) != null,
                    30, "Recover the accepted logical addition exactly once");
                Assert.That(Resolve<BoxCollider>(FindRow(held.componentId)), Is.Not.Null);
                Assert.That(owner.GetComponents<BoxCollider>(), Has.Length.EqualTo(3));
                Assert.That(owner.GetComponents<SphereCollider>(), Has.Length.EqualTo(1));
                Assert.That(secondBox.center, Is.EqualTo(new Vector3(7f, 8f, 9f)));

                // Exercise the zero-state transition as the sole remaining peer.
                Selection.activeGameObject = owner;
                yield return Wait(OwnsSelectedLock, 15, "Lock before removing the remaining catalog");
                while (TeamForgeColliderSyncService.CatalogRows().Count > 0)
                {
                    var row = TeamForgeColliderSyncService.CatalogRows()[0];
                    var remaining = TeamForgeColliderSyncService.CatalogRows().Count - 1;
                    Assert.That(TeamForgeColliderSyncService.RemoveCollider(row, out error), Is.True, error);
                    yield return Wait(() => CatalogReady(remaining), 15, "Remove remaining exact catalog target");
                }
                Assert.That(owner.GetComponents<Collider>(), Is.Empty);
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                TeamForgeConnectionService.Disconnect();
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                    10, "Last peer disconnect with an empty catalog");
                using (TeamForgeTransformSyncService.SuppressSelectionLock()) Selection.activeObject = null;
                scene = ReopenWithoutBase(scenePath);
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(objectId, out owner), Is.True);
                Assert.That(owner.GetComponents<Collider>(), Is.Empty,
                    "Saving and reopening must preserve the exact removals.");
                TeamForgeConnectionService.Connect();
                yield return Wait(ConnectionReady, 30, "Reconnect to retained empty catalog after Scene reopen");
                Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out error), Is.True, error);
                yield return Wait(() => CatalogReady(0), 30, "Apply retained empty catalog");
                Assert.That(owner.GetComponents<Collider>(), Is.Empty,
                    "Applying retained tombstones after reopen must be idempotent.");
                Selection.activeGameObject = owner;
                yield return Wait(OwnsSelectedLock, 15, "Empty catalog owner lock");
                Assert.That(TeamForgeColliderSyncService.AddColliderToSelection(SphereType, out error), Is.True, error);
                yield return Wait(() => CatalogReady(1), 15, "Add after empty-catalog reconnect");
                var finalRow = TeamForgeColliderSyncService.CatalogRows()[0];
                Assert.That(finalRow.typeName, Is.EqualTo(SphereType));
                Assert.That(Resolve<SphereCollider>(finalRow).radius, Is.EqualTo(0.5f));
                Assert.That(owner.GetComponents<Collider>(), Has.Length.EqualTo(1));
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                if (_primitiveEnabled)
                    yield return ExerciseSharedPrimitives(sceneId, scene, owner, finalRow.componentId,
                        fixtureRoot, appliedProperties, appliedTransforms, appliedRenames, appliedPlacements);
                var transition = Environment.GetCommandLineArgs().Contains("-teamforgeCiExportClone");
                if (transition)
                    yield return SaveUnsentVersionA(fixtureRoot, projectRoot, sceneId, objectId, ready);
                passed = true;
                WriteAtomic(Path.Combine(fixtureRoot, "result.json"), JsonUtility.ToJson(new FixtureResult
                {
                    passed = true, versionTransition = transition, sourceSha = _sourceSha, unityVersion = Application.unityVersion,
                    editorCount = 1, nodePeerCount = 1, logicalAddRemove = true, multipleSameType = true,
                    propertyEdit = true, saveReopenBinding = true, conditionalUndoRedo = true,
                    reconnectRecovery = true, pendingAckLossRecovery = true, diagnostics = _diagnostics,
                    primitiveCreate = _primitiveCreate, primitiveRemoteApply = _primitiveRemoteApply,
                    primitiveColliderEdit = _primitiveColliderEdit, primitiveReconnectDelete = _primitiveReconnectDelete,
                    nativeCapsuleRows = _nativeCapsuleRows.ToArray(),
                    durableRestartVerified = _durableRestartVerified,
                    durableTransformVerified = _durableTransformVerified,
                    durableHierarchyVerified = _durableHierarchyVerified,
                    durableReparentVerified = _durableReparentVerified,
                    durableSiblingVerified = _durableSiblingVerified,
                    durableDeleteVerified = _durableDeleteVerified,
                }));
            }
            finally
            {
                TeamForgeConnectionService.ComponentMessageReceived -= capture;
                TeamForgeConnectionService.TransformMessageReceived -= captureTransform;
                TeamForgeConnectionService.HierarchyMessageReceived -= captureHierarchy;
                BeginCleanupDisconnect();
                if (!passed && Directory.Exists(fixtureRoot))
                    WriteAtomic(Path.Combine(fixtureRoot, "result.json"), JsonUtility.ToJson(new FixtureResult
                    {
                        passed = false, sourceSha = _sourceSha, unityVersion = Application.unityVersion,
                        editorCount = 1, nodePeerCount = 1,
                        diagnostics = _diagnostics + " | " + TeamForgeColliderSyncService.Status,
                    }));
            }
        }

        [UnityTearDown]
        public IEnumerator RestoreAfterActualTransportDisconnect()
        {
            TeamForgeColliderSyncService.AutomaticAdmission = true;
            var cleanup = _cleanup;
            if (cleanup == null) yield break;
            try
            {
                BeginCleanupDisconnect();
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                    10, "M2 cleanup waits for the actual transport close");
                yield return null;
                // Only after the real disconnect has persisted A, isolate the rest
                // of the source suite (including LeaveScene and quit callbacks).
                // Never rewrite or reinsert A's checkpoint in the returning Editor.
                if (cleanup.RetainedRenameKey != null)
                {
                    var slot = typeof(TeamForgeColliderSyncService).GetField("_stateSessionId",
                        BindingFlags.Static | BindingFlags.NonPublic);
                    Assert.That(slot.GetValue(null), Is.EqualTo(cleanup.Settings.SessionId));
                    slot.SetValue(null, "ci-disposed-" + Guid.NewGuid().ToString("N"));
                }
                Assert.That(TeamForgeColliderSyncService.LeaveScene(true, out var error), Is.True, error);
                if (_durableTransformEnabled)
                    foreach (var row in TeamForgeTransformSyncService.RecoveryRows())
                        if (row.scenePath == cleanup.ScenePath)
                            Assert.That(TeamForgeTransformSyncService.DiscardRecovery(row.Key, out error), Is.True, error);
                if (_durableHierarchyEnabled)
                    foreach (var row in TeamForgeHierarchySyncService.RecoveryRenameRows())
                        if (row.scenePath == cleanup.ScenePath && row.Key != cleanup.RetainedRenameKey)
                            Assert.That(TeamForgeHierarchySyncService.DiscardRecoveryRename(row.Key, out error), Is.True, error);
                if (_durableReparentEnabled)
                    foreach (var row in TeamForgeHierarchySyncService.RecoveryReparentRows())
                        if (row.scenePath == cleanup.ScenePath)
                            Assert.That(TeamForgeHierarchySyncService.DiscardRecoveryReparent(row.Key, out error), Is.True, error);
                if (_durableSiblingEnabled)
                {
                    foreach (var row in TeamForgeHierarchySyncService.RecoverySiblingRows())
                        if (row.scenePath == cleanup.ScenePath)
                            Assert.That(TeamForgeHierarchySyncService.DiscardRecoverySibling(row.Key, out error), Is.True, error);
                    foreach (var row in TeamForgeHierarchySyncService.RecoveryPrimitiveDeletes())
                        if (row.scenePath == cleanup.ScenePath)
                            Assert.That(TeamForgeHierarchySyncService.DiscardRecoveryPrimitiveDelete(row.Key, out error), Is.True, error);
                }
                Assert.That(TeamForgeConnectionService.TrySetPrimitiveTemplateSyncOptIn(cleanup.WasPrimitiveOptedIn, out error),
                    Is.True, error);
                Assert.That(TeamForgeConnectionService.TrySetComponentStructureSyncOptIn(cleanup.WasStructureOptedIn, out error),
                    Is.True, error);
                Assert.That(TeamForgeConnectionService.TrySetComponentPropertySyncOptIn(cleanup.WasPropertyOptedIn, out error),
                    Is.True, error);
                EditorJsonUtility.FromJsonOverwrite(cleanup.OriginalSettings, cleanup.Settings);
                cleanup.Settings.SaveSettings();
                if (cleanup.RetainedRenameKey == null)
                {
                    if (cleanup.OriginalDescriptor != null)
                        File.WriteAllBytes(cleanup.DescriptorPath, cleanup.OriginalDescriptor);
                    else if (File.Exists(cleanup.DescriptorPath)) File.Delete(cleanup.DescriptorPath);
                    TeamForgeProjectService.ReloadDescriptor();
                }
                using (TeamForgeTransformSyncService.SuppressSelectionLock()) Selection.activeObject = null;
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                if (!string.IsNullOrEmpty(cleanup.ScenePath) && cleanup.RetainedRenameKey == null)
                    AssetDatabase.DeleteAsset(cleanup.ScenePath);
                if (AssetDatabase.IsValidFolder(Folder) &&
                    AssetDatabase.FindAssets(string.Empty, new[] { Folder }).Length == 0)
                    AssetDatabase.DeleteAsset(Folder);
                Assert.That(TeamForgeConnectionService.State, Is.EqualTo(TeamForgeConnectionState.Disconnected));
                yield return null;
            }
            finally { _cleanup = null; }
        }

        private IEnumerator ExerciseInspectorAdd(string root, TeamForgeColliderComponentCatalogRow original,
            BoxCollider native, string action)
        {
            var owner = native.gameObject;
            var name = "inspector-" + action;
            string FileFor(string step) => Path.Combine(root, name + "-" + step + ".json");
            WriteAtomic(Path.Combine(root, "phase.json"), JsonUtility.ToJson(new FixturePhase
                { phase = name, sceneId = original.sceneId, objectId = original.objectId, componentId = original.componentId }));
            yield return Wait(() => File.Exists(FileFor("ready")) && OwnsSelectedLock(), 15, name + " peer ready");
            Undo.IncrementCurrentGroup();
            // Unity 6 AddComponentWindow.OnItemSelected dispatches this exact
            // menu command on the Inspector's targets (also for a locked
            // Inspector). Keep the internal Editor entry point test-only.
            var dispatch = typeof(EditorApplication).GetMethod("ExecuteMenuItemOnGameObjects",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null,
                new[] { typeof(string), typeof(GameObject[]) }, null);
            Assert.That(dispatch, Is.Not.Null, "Unity Inspector Add Component dispatch");
            Assert.That(dispatch.Invoke(null, new object[] { "Component/Physics/Box Collider", new[] { owner } }),
                Is.EqualTo(true), name);
            var added = owner.GetComponents<BoxCollider>().Single(box => box != native);
            Undo.IncrementCurrentGroup();
            if (action == "unsent")
            {
                yield return Wait(() => File.Exists(FileFor("dropped")), 12, "The original request never reached the server");
                var dropped = JsonUtility.FromJson<HeldAcknowledgement>(File.ReadAllText(FileFor("dropped")));
                TeamForgeConnectionService.Disconnect();
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                    10, "Disconnect after the dropped request");
                TeamForgeConnectionService.Connect();
                yield return Wait(ConnectionReady, 30, "Reconnect with the local-only proposal");
                Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out var retryError), Is.True, retryError);
                Selection.activeGameObject = owner;
                yield return Wait(() => CatalogReady(2) && OwnsSelectedLock(), 20, "No automatic add replay");
                Assert.That(TeamForgeColliderSyncService.StructureRecoveryCount, Is.EqualTo(1));
                Assert.That(FindRow(dropped.componentId), Is.Null);
                WriteAtomic(FileFor("retry"), JsonUtility.ToJson(dropped));
                yield return Wait(() => File.Exists(FileFor("retry-ready")), 10, "Allow the reviewed recovery operation");
                Assert.That(TeamForgeColliderSyncService.ResubmitStructureRecovery(out retryError), Is.True, retryError);
            }
            yield return Wait(() => File.Exists(FileFor("held")) && TeamForgeColliderSyncService.Pending,
                12, name + " peer received the new native Collider before the Editor ACK");
            var held = JsonUtility.FromJson<HeldAcknowledgement>(File.ReadAllText(FileFor("held")));
            Assert.That(FindRow(held.componentId), Is.Null);
            if (action == "edit")
            {
                using var inspector = new SerializedObject(added);
                inspector.FindProperty("m_Center").vector3Value = Vector3.right * 6;
                Assert.That(inspector.ApplyModifiedProperties(), Is.True);
            }
            else if (action == "undo")
            {
                Undo.PerformUndo();
                Assert.That(added == null, Is.True, "Unity removed the in-flight addition");
            }
            else if (action == "disconnect")
            {
                TeamForgeConnectionService.Disconnect();
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                    10, "Disconnect before Inspector add acknowledgement");
            }
            WriteAtomic(FileFor("release"), JsonUtility.ToJson(held));
            if (action == "disconnect")
            {
                TeamForgeConnectionService.Connect();
                yield return Wait(ConnectionReady, 30, "Reconnect to the retained Inspector addition");
                Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out var joinError), Is.True, joinError);
                Selection.activeGameObject = owner;
            }
            if (action != "undo")
            {
                yield return Wait(() => CatalogReady(3) && FindRow(held.componentId) != null && OwnsSelectedLock(),
                    20, name + " exact addition and lease");
                Assert.That(Resolve<BoxCollider>(FindRow(held.componentId)), Is.SameAs(added));
                Assert.That(owner.GetComponents<BoxCollider>(), Has.Length.EqualTo(2));
                if (action == "edit")
                {
                    yield return Wait(() => File.Exists(FileFor("edited")) && !TeamForgeColliderSyncService.Pending,
                        15, "Inspector edit delivered after approval");
                    Assert.That(added.center, Is.EqualTo(Vector3.right * 6));
                    // Use the accepted property change as the observable boundary;
                    // do not wait for or inject a private removal witness.
                    Undo.DestroyObjectImmediate(added);
                }
                else
                {
                    Assert.That(TeamForgeColliderSyncService.RemoveCollider(FindRow(held.componentId), out var error),
                        Is.True, error);
                }
            }
            yield return Wait(() => File.Exists(FileFor("done")) && CatalogReady(2) && FindRow(held.componentId) == null,
                15, name + " one peer add and one exact removal");
            Assert.That(owner.GetComponents<BoxCollider>().Single(), Is.SameAs(native));
            Assert.That(Resolve<BoxCollider>(original), Is.SameAs(native));
            Assert.That(native.center, Is.EqualTo(Vector3.zero));
            if (action == "edit")
            {
                TeamForgeConnectionService.Disconnect();
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                    10, "Disconnect after native removal has been observed by the peer");
                TeamForgeConnectionService.Connect();
                yield return Wait(ConnectionReady, 30, "Reconnect after native add and removal");
                Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out var error), Is.True, error);
                Selection.activeGameObject = owner;
                yield return Wait(() => CatalogReady(2) && OwnsSelectedLock(), 20,
                    "Rejoined catalog and lease after native add and removal");
                Assert.That(FindRow(held.componentId), Is.Null, "Removal must survive rejoin");
                Assert.That(Resolve<BoxCollider>(FindRow(original.componentId)), Is.SameAs(native));
                Assert.That(owner.GetComponents<BoxCollider>().Single(), Is.SameAs(native));
                Assert.That(native.center, Is.EqualTo(Vector3.zero), "The original Collider center survives rejoin");
                Assert.That(TeamForgeColliderSyncService.StructureRecoveryCount, Is.Zero);
                WriteAtomic(FileFor("rejoined"), JsonUtility.ToJson(new NativeInspectorRejoinEvidence
                {
                    sourceSha = _sourceSha, componentId = held.componentId, originalComponentId = original.componentId
                }));
                yield return Wait(() => File.Exists(FileFor("rejoin-verified")), 15,
                    "The separate peer confirms no extra add or remove after the Editor rejoins");
            }
        }

        private IEnumerator ExerciseAdditionalPrimitiveCollider(TeamForgeColliderComponentCatalogRow original,
            BoxCollider native, List<string> properties)
        {
            var prior = CatalogIds();
            Assert.That(TeamForgeColliderSyncService.AddColliderToSelection(BoxType, out var error), Is.True, error);
            yield return Wait(() => CatalogReady(prior.Count + 1), 15, "Second BoxCollider on the accepted Unity Cube");
            var added = NewlyAdded(prior, BoxType, original.objectId);
            var second = Resolve<BoxCollider>(added);
            Assert.That(second.gameObject, Is.SameAs(native.gameObject));
            Assert.That(second, Is.Not.SameAs(native));
            Assert.That(Resolve<BoxCollider>(original), Is.SameAs(native));
            // Only the Inspector center edit is shared. Preserve these local
            // physics settings through native removal and conditional restore.
            second.contactOffset = 0.025f;
            second.enabled = false;
            var before = properties.Count;
            using (var inspector = new SerializedObject(second))
            {
                inspector.FindProperty("m_Center").vector3Value = Vector3.right * 3;
                Assert.That(inspector.ApplyModifiedProperties(), Is.True);
            }
            yield return Wait(() => properties.Count > before && CatalogReady(prior.Count + 1), 15,
                "Inspector edit reaches the second logical Collider");
            Assert.That(JsonUtility.FromJson<TeamForgeComponentMessage>(properties[before]).componentId,
                Is.EqualTo(added.componentId));
            Assert.That(native.center, Is.EqualTo(Vector3.zero));
            Undo.DestroyObjectImmediate(second);
            yield return Wait(() => CatalogReady(prior.Count) && FindRow(added.componentId) == null, 15,
                "Native Inspector removal on only the second BoxCollider");
            Assert.That(TeamForgeColliderSyncService.UndoOwnEdit(), Is.True);
            yield return Wait(() => CatalogReady(prior.Count + 1) && FindRow(added.componentId) != null, 15,
                "Restore the edited sibling beside the original primitive Collider");
            var restored = Resolve<BoxCollider>(FindRow(added.componentId));
            Assert.That(restored.center, Is.EqualTo(Vector3.right * 3));
            Assert.That(restored.enabled, Is.False);
            Assert.That(restored.contactOffset, Is.EqualTo(0.025f).Within(0.000001f));
            Assert.That(TeamForgeColliderSyncService.RedoOwnEdit(), Is.True);
            yield return Wait(() => CatalogReady(prior.Count) && FindRow(added.componentId) == null, 15,
                "Redo the second BoxCollider removal");
            Assert.That(Resolve<BoxCollider>(original), Is.SameAs(native));
            Assert.That(native.gameObject.GetComponents<Collider>(), Has.Length.EqualTo(1));
        }

        // The Delete key and Undo, not the TeamForge menu (#1143).
        private IEnumerator ExerciseNativeDeletion(TeamForgeColliderComponentCatalogRow row, GameObject cube)
        {
            void Delete(GameObject target)
            {
                Undo.IncrementCurrentGroup();
                Undo.DestroyObjectImmediate(target);
            }
            bool Shared(int count) => CatalogReady(count) && TeamForgeHierarchySyncService.SnapshotReady && !TeamForgeHierarchySyncService.HasPendingOperation;

            var hierarchy = (TeamForgeHierarchyRegistry)typeof(TeamForgeHierarchySyncService).GetField("Authoritative",
                BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var name = cube.name;
            Delete(cube);
            yield return Wait(() => Shared(1) && FindRow(row.componentId) == null &&
                TeamForgeHierarchySyncService.IsAuthoritativelyDeleted(row.sceneId, row.objectId), 20, "Delete key on a shared Cube");
            var known = CatalogIds();
            Undo.PerformUndo();
            var again = GameObject.Find(name);
            Assert.That(again, Is.Not.Null);
            yield return Wait(() => Shared(2), 20, "Undo shares the Cube again");
            var back = NewlyCreatedPrimitive(known, BoxType);
            Assert.That(ResolvePrimitiveOwner(back), Is.SameAs(again));
            Assert.That(back.objectId, Is.Not.EqualTo(row.objectId));
            Assert.That(again.GetComponents<Collider>(), Has.Length.EqualTo(1));

            // An object that is no built-in shape, but has a shared Collider.
            var plain = new GameObject("Plain Collider owner");
            Undo.RegisterCreatedObjectUndo(plain, "Create");
            var plainId = string.Empty;
            yield return Wait(() => Shared(2) && TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(plain, out plainId) &&
                hierarchy.Contains(row.sceneId, plainId), 20, "Shared empty object");
            Selection.activeGameObject = plain;
            yield return Wait(OwnsSelectedLock, 15, "Plain owner lease");
            Assert.That(TeamForgeColliderSyncService.AddColliderToSelection(BoxType, out var error), Is.True, error);
            yield return Wait(() => Shared(3), 15, "Shared Collider on the plain object");
            // Nobody has to have selected what goes.
            Selection.activeObject = null;
            yield return Wait(() => !TeamForgeAuthorityView.Current.Locks.TryGet(row.sceneId, plainId, out _), 15, "Released plain owner");
            Delete(plain);
            yield return Wait(() => Shared(2) && TeamForgeHierarchySyncService.IsAuthoritativelyDeleted(row.sceneId, plainId), 20,
                "Delete key on an object with a shared Collider");
            Delete(again);
            yield return Wait(() => Shared(1) && TeamForgeHierarchySyncService.IsAuthoritativelyDeleted(row.sceneId, back.objectId), 20,
                "Delete key on a Cube nobody has selected");
            Assert.That(TeamForgeColliderSyncService.StructureRecoveryCount, Is.Zero);
        }

        private IEnumerator ExerciseUnpolledCenter(string root, GameObject otherOwner,
            TeamForgeColliderComponentCatalogRow cube, BoxCollider box, List<string> properties, string peerPath)
        {
            Selection.activeGameObject = box.gameObject;
            yield return Wait(OwnsSelectedLock, 15, "Cube lease before an unrelated peer structure edit");
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(otherOwner, out var otherId), Is.True);
            Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.Zero);
            Assert.That(TeamForgeColliderSyncService.StructureRecoveryCount, Is.Zero);
            Assert.That(box.center, Is.EqualTo(Vector3.zero));
            var previous = CatalogIds();
            var count = properties.Count;
            var desired = Vector3.right * 73f;
            // Keep the real transport, leases and topology apply running. Defer
            // only the ordinary Inspector poll until the peer's addition applies.
            var poll = typeof(TeamForgeColliderSyncService).GetField("_nextObservation",
                BindingFlags.Static | BindingFlags.NonPublic);
            var resume = poll.GetValue(null);
            TeamForgeColliderComponentCatalogRow addition;
            try
            {
                box.center = desired;
                EditorSceneManager.MarkSceneDirty(box.gameObject.scene);
                poll.SetValue(null, double.MaxValue);
                WriteAtomic(Path.Combine(root, "phase.json"), JsonUtility.ToJson(new FixturePhase
                { phase = "center-armed", sceneId = cube.sceneId, objectId = cube.objectId, componentId = cube.componentId }));
                var until = EditorApplication.timeSinceStartup + 15;
                while (!CatalogReady(4) && EditorApplication.timeSinceStartup < until) yield return null;
                Assert.That(CatalogReady(4), Is.True, TeamForgeColliderSyncService.Status);
                addition = NewlyAdded(previous, BoxType, otherId);
                Assert.That(Resolve<BoxCollider>(addition).gameObject, Is.SameAs(otherOwner));
                Assert.That(Resolve<BoxCollider>(cube), Is.SameAs(box));
                Assert.That(box.center, Is.EqualTo(desired), "Peer topology must not overwrite a different leased Inspector edit.");
                Assert.That(FindRecovery(cube.componentId, "m_Center"), Is.Null);
                Assert.That(properties.Count, Is.EqualTo(count));
            }
            finally { poll.SetValue(null, resume); }

            var armed = Path.Combine(root, "sibling-armed.json");
            yield return Wait(() => File.Exists(armed) && CatalogReady(3) && properties.Count > count,
                30, "Ordinary Cube center ACK, peer receipt and removal of its temporary Box");
            Assert.That(properties.Count, Is.EqualTo(count + 1));
            Assert.That(FindRow(addition.componentId), Is.Null);
            Assert.That(box.center, Is.EqualTo(desired));
            var ack = JsonUtility.FromJson<TeamForgeComponentMessage>(properties[count]);
            Assert.That(ack.requestId, Is.Not.Null.And.Not.Empty);
            Assert.That(ack.replayed, Is.False);
            Assert.That(ack.baseRevision, Is.EqualTo(addition.serverRevision));
            Assert.That(ack.operationId, Is.EqualTo(JsonUtility.FromJson<PrimitivePeerResult>(File.ReadAllText(armed)).centerOperationId));

            var history = (IList)typeof(TeamForgeColliderSyncService).GetField("Undoable",
                BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var receipts = history.Cast<object>().ToArray();
            EditCubeTrigger(box);
            yield return Wait(() => File.Exists(peerPath) && CatalogReady(3) && properties.Count >= count + 4,
                30, "Two Sphere edits of a teammate and the Cube edit that was on its way");
            Assert.That(properties.Count, Is.EqualTo(count + 4));
            var fresh = JsonUtility.FromJson<TeamForgeComponentMessage>(properties[count + 3]);
            Assert.That(fresh.requestId, Is.Not.Null.And.Not.Empty);
            Assert.That(fresh.replayed, Is.False);
            Assert.That(fresh.operationId, Is.EqualTo(JsonUtility.FromJson<PrimitivePeerResult>(File.ReadAllText(peerPath)).triggerOperationId));
            Assert.That(TeamForgeColliderSyncService.RecoveryCount, Is.Zero);
            Assert.That(box.isTrigger, Is.True);
            Assert.That(history.Count, Is.EqualTo(receipts.Length + 1));

            Assert.That(TeamForgeTransformSyncService.ReleaseSelectedLock(), Is.True);
            Selection.activeObject = null;
        }

        private static void EditCubeTrigger(BoxCollider box)
        {
            var callbacks = 0;
            var initialDirty = EditorUtility.GetDirtyCount(box);
            var observedDirty = -1;
            UndoPropertyModification[] Observe(UndoPropertyModification[] edits)
            {
                callbacks++;
                if (edits.Length == 1 && edits[0].currentValue?.target == box &&
                    edits[0].currentValue.propertyPath == "m_IsTrigger")
                    observedDirty = EditorUtility.GetDirtyCount(box);
                return edits;
            }
            Undo.IncrementCurrentGroup();
            Undo.postprocessModifications += Observe;
            try
            {
                using (var inspector = new SerializedObject(box))
                {
                    inspector.Update();
                    inspector.FindProperty("m_IsTrigger").boolValue = true;
                    Assert.That(inspector.ApplyModifiedProperties(), Is.True);
                }
                Undo.FlushUndoRecordObjects();
                Undo.IncrementCurrentGroup();
                Assert.That(observedDirty, Is.GreaterThan(initialDirty),
                    "The callback must already see this serialized edit.");
                Assert.That(EditorUtility.GetDirtyCount(box), Is.EqualTo(observedDirty));
                Assert.That(callbacks, Is.EqualTo(1));
            }
            finally { Undo.postprocessModifications -= Observe; }
        }

        private IEnumerator ExerciseSharedPrimitives(string sceneId, Scene scene, GameObject originalOwner,
            string originalColliderId, string fixtureRoot, List<string> appliedProperties, List<string> appliedTransforms,
            List<HierarchyAppliedMessage> appliedRenames, List<HierarchyAppliedMessage> appliedPlacements)
        {
            Assert.That(TeamForgeConnectionService.PrimitiveTemplateSyncAvailable, Is.True);
            var beforeIds = CatalogIds();
            var objectsBeforeApproval = CountSceneObjects(scene);
            Assert.That(TeamForgeHierarchySyncService.CreateSharedPrimitive("cube-v1", out var error), Is.True, error);
            Assert.That(CountSceneObjects(scene), Is.EqualTo(objectsBeforeApproval),
                "Sending a primitive intent must not create a native GameObject before the authority reply.");
            Assert.That(TeamForgeColliderSyncService.CatalogRows(), Has.Count.EqualTo(beforeIds.Count));
            yield return Wait(() => CatalogReady(2), 20, "Authoritative Cube template and Collider creation");
            var cubeRow = NewlyCreatedPrimitive(beforeIds, BoxType);
            var cubeId = cubeRow.objectId;
            var cubeColliderId = cubeRow.componentId;
            var cube = ResolvePrimitiveOwner(cubeRow);
            AssertPrimitive(cube, cubeRow, "Cube");
            var cubeBox = Resolve<BoxCollider>(cubeRow);
            _primitiveCreate = true;

            Selection.activeGameObject = cube;
            yield return Wait(OwnsSelectedLock, 15, "Shared Cube edit lease");
            var propertiesBefore = appliedProperties.Count;
            cubeBox.size = new Vector3(2f, 3f, 4f);
            EditorSceneManager.MarkSceneDirty(scene);
            yield return Wait(() => appliedProperties.Count > propertiesBefore && !TeamForgeColliderSyncService.Pending,
                15, "Shared primitive Collider property commit");
            var cubePosition = new Vector3(4f, 1f, -2f);
            var cubeScale = new Vector3(1.5f, 2f, 0.75f);
            cube.transform.localPosition = cubePosition;
            cube.transform.localRotation = Quaternion.Euler(0f, 30f, 0f);
            cube.transform.localScale = cubeScale;
            EditorSceneManager.MarkSceneDirty(scene);
            yield return Wait(() => HasTransformCommit(appliedTransforms, cubeId, cubePosition, cubeScale),
                20, "Shared primitive Transform commit");
            Assert.That(TeamForgeTransformSyncService.ReleaseSelectedLock(), Is.True);
            Selection.activeObject = null;
            Assert.That(TeamForgeConnectionService.StockSurfacesAvailable, Is.True);
            yield return CreateMenuPlane(originalOwner);
            var plane = originalOwner.transform.GetChild(0).gameObject;
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(plane, out var planeId), Is.True);
            var beforeSphere = CatalogIds();
            WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
            { phase = "primitive", sceneId = sceneId, objectId = cubeId, componentId = cubeColliderId, otherObjectId = planeId }));
            yield return Wait(() => CatalogReady(3), 30, "Node creates a remote shared Sphere");
            var sphereRow = NewlyCreatedPrimitive(beforeSphere, SphereType);
            var sphere = ResolvePrimitiveOwner(sphereRow);
            AssertPrimitive(sphere, sphereRow, "Sphere");
            yield return Wait(() => Resolve<SphereCollider>(sphereRow).radius == 1.25f &&
                sphere.transform.localPosition == new Vector3(-3f, 2f, 1f), 15,
                "Remote primitive Sphere geometry, transform and Collider property apply");
            Assert.That(cubeBox.size, Is.EqualTo(new Vector3(2f, 3f, 4f)));
            _primitiveRemoteApply = true;

            var peerPath = Path.Combine(fixtureRoot, "primitive-peer-result.json");
            yield return ExerciseUnpolledCenter(fixtureRoot, originalOwner, cubeRow, cubeBox, appliedProperties, peerPath);
            var remote = JsonUtility.FromJson<PrimitivePeerResult>(File.ReadAllText(peerPath));
            Assert.That(remote.primitiveVerified, Is.True);
            Assert.That(remote.planeId, Is.EqualTo(planeId));
            Assert.That(AssertSurface(planeId, originalOwner, TeamForgeStockSurface.Plane, 0), Is.SameAs(plane));
            var quad = AssertSurface(remote.quadId, originalOwner, TeamForgeStockSurface.Quad, 1);
            var planePhysics = TeamForgeEditComparisonWindow.ColliderFingerprint(plane, sceneId, planeId);
            var quadPhysics = TeamForgeEditComparisonWindow.ColliderFingerprint(quad, sceneId, remote.quadId);
            Assert.That(planePhysics, Is.Not.EqualTo("-"));
            Assert.That(quadPhysics, Is.Not.EqualTo("-").And.Not.EqualTo(planePhysics));
            Assert.That(quad.transform.localPosition, Is.EqualTo(new Vector3(0, 1, 2)));
            Assert.That(remote.cubeObjectId, Is.EqualTo(cubeId));
            Assert.That(remote.cubeComponentId, Is.EqualTo(cubeColliderId));
            Assert.That(remote.sphereComponentId, Is.EqualTo(sphereRow.componentId));
            Assert.That(remote.sphereObjectId, Is.EqualTo(sphereRow.objectId));
            Assert.That(Resolve<SphereCollider>(sphereRow).isTrigger, Is.True);
            Assert.That(Resolve<SphereCollider>(sphereRow).center, Is.EqualTo(Vector3.right * 3f));
            _primitiveColliderEdit = true;

            // The fixture's Node peer closes before publishing its result.
            // This disconnect therefore tests retained templates and topology
            // while no Editor or Node peer remains in the Session.
            var scenePath = scene.path;
            var oldAuthorityEpoch = TeamForgeConnectionService.AuthorityEpoch;
            var durableSessionId = TeamForgeConnectionService.DurableSessionId;
            var savedObjectCount = CountSceneObjects(scene);
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(originalOwner, out var originalOwnerId), Is.True);
            var confirmedOwnerName = originalOwner.name;
            const float unconfirmedRadius = 2.5f;
            var unconfirmedPosition = new Vector3(6f, 1f, -2f);
            if (_durableTransformEnabled)
            {
                Selection.activeGameObject = cube;
                yield return Wait(OwnsSelectedLock, 15, "Cube lease before preserving an unsent Transform intent");
                Assert.That(cube.transform.localPosition, Is.EqualTo(cubePosition));
            }
            if (_durableEnabled)
            {
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                yield return Wait(() => TeamForgeHierarchyIdentityRegistry.HasCurrentSavedAlias(cubeId, cube) &&
                    TeamForgeHierarchyIdentityRegistry.HasCurrentSavedAlias(remote.sphereObjectId, sphere), 10,
                    "Persist exact native aliases for both accepted primitives");
                if (!_durableTransformEnabled) Assert.That(Selection.activeObject, Is.Null);
                Assert.That(TeamForgeColliderSyncService.Pending, Is.False);
                if (_durableTransformEnabled) cube.transform.localPosition = unconfirmedPosition;
                if (_durableHierarchyEnabled) originalOwner.name = InterruptedOwnerName;
                if (_durableReparentEnabled)
                {
                    sphere.transform.SetParent(cube.transform, false);
                    sphere.transform.SetSiblingIndex(0);
                    sphere.transform.localPosition = RecoveredChildPosition;
                }
                Resolve<SphereCollider>(sphereRow).radius = unconfirmedRadius;
                EditorSceneManager.MarkSceneDirty(scene);
            }
            // Save while the approved owner bindings are active. No Editor
            // update runs between the unconfirmed value, save, and disconnect.
            Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
            Assert.That(TeamForgeColliderComponentBindings.RefreshSavedBindings(out error), Is.True, error);
            TeamForgeHierarchyIdentityRegistry.RefreshAndPersist();
            Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(cube, out var savedCubeLogical), Is.True,
                "The accepted Cube must retain its live identity through save.");
            Assert.That(savedCubeLogical, Is.EqualTo(cubeId));
            Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(cube, out var savedCubeGlobal), Is.True,
                "Saving the Scene must give the native Cube a GlobalObjectId.");
            var aliasAfterSave = TeamForgeHierarchyIdentityRegistry.SavedAliasFor(cubeId);
            TeamForgeConnectionService.Disconnect();
            yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                10, "Last peer disconnect with both shared primitive templates");
            if (_durableEnabled)
            {
                Assert.That(FindRecovery(remote.sphereComponentId, "m_Radius"), Is.Not.Null);
                Assert.That(FindRecovery(remote.sphereComponentId, "m_Radius").Number, Is.EqualTo(unconfirmedRadius));
            }
            if (_durableTransformEnabled)
            {
                var unsent = FindTransformRecovery(sceneId, cubeId);
                Assert.That(unsent, Is.Not.Null, "Disconnect must preserve the selected Cube's unsent native pose.");
                Assert.That(unsent.desired.LocalPosition, Is.EqualTo(unconfirmedPosition));
                Assert.That(unsent.before.LocalPosition, Is.EqualTo(cubePosition));
                Assert.That(unsent.authorityEpoch, Is.EqualTo(oldAuthorityEpoch));
                Assert.That(unsent.scope.durableSessionId, Is.EqualTo(durableSessionId));
            }
            if (_durableHierarchyEnabled)
            {
                var archived = TeamForgeHierarchySyncService.RecoveryRenameRows().Single(
                    row => row.sceneId == sceneId && row.objectId == originalOwnerId);
                Assert.That(archived.beforeName, Is.EqualTo(confirmedOwnerName));
                Assert.That(archived.desiredName, Is.EqualTo(InterruptedOwnerName));
                var archivePath = Path.Combine(Directory.GetParent(Application.dataPath).FullName,
                    "Library", "TeamForge", "HierarchyRenameRecovery-v1.json");
                Assert.That(File.Exists(archivePath), Is.True, "Disconnect must write the archive to disk before recovery.");
                StringAssert.Contains(InterruptedOwnerName, File.ReadAllText(archivePath));
                originalOwner.name = RecoveredOwnerName;
                EditorSceneManager.MarkSceneDirty(scene);
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
            }
            if (_durableReparentEnabled)
            {
                var archived = TeamForgeHierarchySyncService.RecoveryReparentRows().Single(
                    row => row.sceneId == sceneId && row.objectId == remote.sphereObjectId);
                Assert.That(archived.before.parentObjectId, Is.Empty);
                Assert.That(archived.desired.parentObjectId, Is.EqualTo(cubeId));
                Assert.That(archived.desired.siblingIndex, Is.Zero);
                Assert.That(archived.desired.pose.LocalPosition, Is.EqualTo(RecoveredChildPosition));
                var archivePath = Path.Combine(Directory.GetParent(Application.dataPath).FullName,
                    "Library", "TeamForge", "HierarchyReparentRecovery-v1.json");
                Assert.That(File.Exists(archivePath), Is.True, "The unconfirmed placement must be saved before reconnect.");
            }
            using (TeamForgeTransformSyncService.SuppressSelectionLock()) Selection.activeObject = null;
            var aliasAfterDisconnect = TeamForgeHierarchyIdentityRegistry.SavedAliasFor(cubeId);
            TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(cubeId);
            TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(remote.sphereObjectId);
            TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(planeId);
            TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(remote.quadId);
            TeamForgeColliderComponentBindings.ClearContext();
            var aliasAfterClearingLiveHints = TeamForgeHierarchyIdentityRegistry.SavedAliasFor(cubeId);
            scene = ReopenWithoutBase(scenePath);
            Assert.That(AssetDatabase.AssetPathToGUID(scene.path), Is.EqualTo(sceneId));
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(originalOwnerId, out originalOwner), Is.True);
            if (_durableHierarchyEnabled)
                Assert.That(originalOwner.name, Is.EqualTo(RecoveredOwnerName),
                    "The reopened Scene still holds the unconfirmed local name before recovery.");
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(savedCubeGlobal, out var savedCube), Is.True,
                "Unity must reopen the saved Cube by its direct GlobalObjectId.");
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(cubeId, out var reopenedCube), Is.True,
                $"Stored Cube alias must resolve. Native={savedCubeGlobal}; saved={aliasAfterSave}; disconnected={aliasAfterDisconnect}; " +
                $"cleared={aliasAfterClearingLiveHints}; reopened={TeamForgeHierarchyIdentityRegistry.SavedAliasFor(cubeId)}");
            Assert.That(reopenedCube, Is.SameAs(savedCube));
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(remote.sphereObjectId, out var reopenedSphere), Is.True,
                "The saved Sphere logical alias must resolve before connecting to the Coordinator.");
            if (_durableReparentEnabled)
            {
                Assert.That(reopenedSphere.transform.parent, Is.SameAs(reopenedCube.transform));
                Assert.That(reopenedSphere.transform.localPosition, Is.EqualTo(RecoveredChildPosition));
            }
            Assert.That(reopenedCube.GetComponents<BoxCollider>(), Has.Length.EqualTo(1),
                "The saved primitive must reopen with its single exact native Collider.");
            Assert.That(reopenedSphere.GetComponents<SphereCollider>(), Has.Length.EqualTo(1));
            var savedPlane = AssertSurface(planeId, originalOwner, TeamForgeStockSurface.Plane, 0).GetComponent<MeshCollider>();
            var savedQuad = AssertSurface(remote.quadId, originalOwner, TeamForgeStockSurface.Quad, 1).GetComponent<MeshCollider>();
            if (_durableTransformEnabled)
                Assert.That(reopenedCube.transform.localPosition, Is.EqualTo(unconfirmedPosition));
            if (_durableEnabled)
                Assert.That(reopenedSphere.GetComponent<SphereCollider>().radius, Is.EqualTo(unconfirmedRadius),
                    "The reopened Scene contains the unconfirmed local value before recovery applies server state.");
            Assert.That(reopenedCube.GetComponent<MeshFilter>().sharedMesh, Is.Not.Null);
            Assert.That(reopenedSphere.GetComponent<MeshRenderer>().sharedMaterial, Is.Not.Null);
            DurableRestartResult restart = null;
            if (_durableEnabled)
            {
                WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
                { phase = "durable-restart", sceneId = sceneId, objectId = cubeId, componentId = cubeColliderId }));
                var restartPath = Path.Combine(fixtureRoot, "durable-restart-result.json");
                yield return Wait(() => File.Exists(restartPath), 90, "Actual Node authority stop and SQLite restart");
                restart = JsonUtility.FromJson<DurableRestartResult>(File.ReadAllText(restartPath));
                Assert.That(restart.durableRestartVerified, Is.True);
                Assert.That(restart.sourceSha, Is.EqualTo(_sourceSha));
                Assert.That(restart.oldEpoch, Is.EqualTo(oldAuthorityEpoch));
                Assert.That(Guid.TryParseExact(restart.newEpoch, "D", out var epoch) && epoch != Guid.Empty, Is.True);
                Assert.That(restart.newEpoch, Is.Not.EqualTo(oldAuthorityEpoch));
                Assert.That(restart.durableSessionId, Is.EqualTo(durableSessionId));
                Assert.That(restart.serverRevision, Is.GreaterThanOrEqualTo(remote.serverRevision));
                Assert.That(restart.cubeObjectId, Is.EqualTo(cubeId));
                Assert.That(restart.cubeComponentId, Is.EqualTo(cubeColliderId));
                Assert.That(restart.sphereObjectId, Is.EqualTo(remote.sphereObjectId));
                Assert.That(restart.sphereComponentId, Is.EqualTo(remote.sphereComponentId));
            }
            TeamForgeConnectionService.Connect();
            yield return Wait(ConnectionReady, 30, "Shared primitive reconnect registry after real Scene reopen");
            Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out error), Is.True, error);
            yield return Wait(() => CatalogReady(3), 30, "Reload saved primitive aliases and recover their exact catalog");
            cubeRow = FindRow(cubeColliderId); sphereRow = FindRow(remote.sphereComponentId);
            cube = ResolvePrimitiveOwner(cubeRow); sphere = ResolvePrimitiveOwner(sphereRow);
            AssertPrimitive(cube, cubeRow, "Cube"); AssertPrimitive(sphere, sphereRow, "Sphere");
            Assert.That(Resolve<BoxCollider>(cubeRow).size, Is.EqualTo(new Vector3(2f, 3f, 4f)));
            Assert.That(Resolve<BoxCollider>(cubeRow).center, Is.EqualTo(Vector3.right * 73f));
            Assert.That(Resolve<SphereCollider>(sphereRow).radius, Is.EqualTo(1.25f));
            Assert.That(Resolve<BoxCollider>(cubeRow).isTrigger, Is.True);
            Assert.That(Resolve<SphereCollider>(sphereRow).isTrigger, Is.True);
            Assert.That(Resolve<SphereCollider>(sphereRow).center, Is.EqualTo(Vector3.right * 3f));
            if (_durableTransformEnabled)
            {
                var unsent = FindTransformRecovery(sceneId, cubeId);
                Assert.That(unsent, Is.Not.Null);
                Assert.That(unsent.desired.LocalPosition, Is.EqualTo(unconfirmedPosition));
                Assert.That(TeamForgeTransformSyncService.TryRecoveryShared(unsent.Key, out var shared, out _), Is.True);
                Assert.That(shared.LocalPosition, Is.EqualTo(cubePosition),
                    "The restarted authority retains the confirmed Transform separately from local unsent work.");
                Assert.That(TeamForgeTransformSyncService.RestoreSharedRecoveryTarget(unsent.Key, out error), Is.True, error);
                Assert.That(FindTransformRecovery(sceneId, cubeId).desired.LocalPosition, Is.EqualTo(unconfirmedPosition),
                    "Explicitly restoring the shared pose must retain the user's desired pose for review.");
            }
            Assert.That(cube.transform.localPosition, Is.EqualTo(cubePosition));
            Assert.That(cube.transform.localScale, Is.EqualTo(cubeScale));
            Assert.That(Quaternion.Angle(cube.transform.localRotation, Quaternion.Euler(0f, 30f, 0f)),
                Is.LessThan(0.01f));
            if (_durableEnabled)
            {
                Assert.That(TeamForgeConnectionService.AuthorityEpoch, Is.EqualTo(restart.newEpoch));
                Assert.That(TeamForgeConnectionService.AuthorityEpoch, Is.Not.EqualTo(oldAuthorityEpoch));
                Assert.That(TeamForgeConnectionService.DurableSessionId, Is.EqualTo(durableSessionId));
                Assert.That(cube, Is.SameAs(reopenedCube));
                Assert.That(sphere, Is.SameAs(reopenedSphere));
                Assert.That(AssertSurface(planeId, originalOwner, TeamForgeStockSurface.Plane, 0)
                    .GetComponent<MeshCollider>(), Is.SameAs(savedPlane));
                Assert.That(AssertSurface(remote.quadId, originalOwner, TeamForgeStockSurface.Quad, 1)
                    .GetComponent<MeshCollider>(), Is.SameAs(savedQuad));
                Assert.That(TeamForgeEditComparisonWindow.ColliderFingerprint(savedPlane.gameObject, sceneId, planeId),
                    Is.EqualTo(planePhysics));
                Assert.That(TeamForgeEditComparisonWindow.ColliderFingerprint(savedQuad.gameObject, sceneId, remote.quadId),
                    Is.EqualTo(quadPhysics));
                Assert.That(CountSceneObjects(scene), Is.EqualTo(savedObjectCount),
                    "Durable recovery must reuse the saved native owners rather than duplicate primitives.");
                var recovered = FindRecovery(remote.sphereComponentId, "m_Radius");
                Assert.That(recovered, Is.Not.Null,
                    "Restoring the confirmed radius must preserve the unconfirmed local intent for review.");
                Assert.That(recovered.Number, Is.EqualTo(unconfirmedRadius));
                Selection.activeGameObject = sphere;
                yield return Wait(OwnsSelectedLock, 15, "Fresh epoch lease for explicit recovery resubmission");
                propertiesBefore = appliedProperties.Count;
                Assert.That(TeamForgeColliderSyncService.ResubmitRecovery(recovered.Key), Is.True);
                yield return Wait(() => appliedProperties.Count > propertiesBefore && !TeamForgeColliderSyncService.Pending &&
                    Resolve<SphereCollider>(FindRow(remote.sphereComponentId)).radius == unconfirmedRadius,
                    20, "Explicit recovery commits the preserved Inspector value against the fresh authority");
                var committed = JsonUtility.FromJson<RecoveryPropertyCommit>(appliedProperties[appliedProperties.Count - 1]);
                Assert.That(committed.epoch, Is.EqualTo(restart.newEpoch));
                Assert.That(committed.objectId, Is.EqualTo(remote.sphereObjectId));
                Assert.That(committed.componentId, Is.EqualTo(remote.sphereComponentId));
                Assert.That(committed.propertyPath, Is.EqualTo("m_Radius"));
                Assert.That(committed.value, Is.EqualTo(unconfirmedRadius));
                Assert.That(committed.serverRevision, Is.GreaterThan(restart.serverRevision));
                Assert.That(FindRecovery(remote.sphereComponentId, "m_Radius"), Is.Null);
                WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
                { phase = "durable-resubmit", sceneId = sceneId, objectId = remote.sphereObjectId,
                    componentId = remote.sphereComponentId }));
                var resubmitPath = Path.Combine(fixtureRoot, "durable-resubmit-result.json");
                yield return Wait(() => File.Exists(resubmitPath), 30, "Node independently verifies the recovered value commit");
                var resubmit = JsonUtility.FromJson<DurableResubmitResult>(File.ReadAllText(resubmitPath));
                Assert.That(resubmit.durableResubmitVerified, Is.True);
                Assert.That(resubmit.sourceSha, Is.EqualTo(_sourceSha));
                Assert.That(resubmit.authorityEpoch, Is.EqualTo(restart.newEpoch));
                Assert.That(resubmit.componentId, Is.EqualTo(remote.sphereComponentId));
                Assert.That(resubmit.value, Is.EqualTo(unconfirmedRadius));
                Assert.That(resubmit.serverRevision, Is.EqualTo(committed.serverRevision));
            }
            if (_durableTransformEnabled)
            {
                var unsent = FindTransformRecovery(sceneId, cubeId);
                Assert.That(unsent, Is.Not.Null);
                Assert.That(TeamForgeTransformSyncService.SelectRecoveryTarget(unsent.Key, out error), Is.True, error);
                Assert.That(TeamForgeTransformSyncService.RestoreSharedRecoveryTarget(unsent.Key, out error), Is.True, error);
                Assert.That(TeamForgeTransformSyncService.RequestSelectedLock(), Is.True);
                yield return Wait(OwnsSelectedLock, 15, "Fresh Cube lease for explicit Transform recovery");
                Assert.That(TeamForgeTransformSyncService.TryRecoveryShared(unsent.Key, out var shared,
                    out var reviewedRevision), Is.True);
                Assert.That(shared.LocalPosition, Is.EqualTo(cubePosition));
                var transformsBefore = appliedTransforms.Count;
                Assert.That(TeamForgeTransformSyncService.ResubmitRecovery(unsent.Key, reviewedRevision, out error), Is.True, error);
                var submitted = FindTransformRecovery(sceneId, cubeId);
                Assert.That(submitted, Is.Not.Null);
                Assert.That(submitted.authorityEpoch, Is.EqualTo(restart.newEpoch));
                Assert.That(submitted.operationId, Is.Not.Empty);
                var submittedOperationId = submitted.operationId;
                yield return Wait(() => appliedTransforms.Count > transformsBefore &&
                    HasTransformCommit(appliedTransforms, cubeId, unconfirmedPosition, cubeScale) &&
                    cube.transform.localPosition == unconfirmedPosition && FindTransformRecovery(sceneId, cubeId) == null,
                    20, "Reviewed Transform CAS commits under the restarted authority");
                var committed = JsonUtility.FromJson<PrimitiveTransformCommit>(appliedTransforms[appliedTransforms.Count - 1]);
                Assert.That(committed.operationId, Is.EqualTo(submittedOperationId));
                Assert.That(committed.objectId, Is.EqualTo(cubeId));
                Assert.That(committed.localPosition, Is.EqualTo(unconfirmedPosition));
                Assert.That(committed.serverRevision, Is.GreaterThan(reviewedRevision));
                WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
                { phase = "durable-transform-resubmit", sceneId = sceneId, objectId = cubeId, componentId = cubeColliderId }));
                var transformPath = Path.Combine(fixtureRoot, "durable-transform-result.json");
                yield return Wait(() => File.Exists(transformPath), 30, "Node independently verifies the recovered Transform");
                var result = JsonUtility.FromJson<DurableTransformResult>(File.ReadAllText(transformPath));
                Assert.That(result.durableTransformVerified, Is.True);
                Assert.That(result.sourceSha, Is.EqualTo(_sourceSha));
                Assert.That(result.authorityEpoch, Is.EqualTo(restart.newEpoch));
                Assert.That(result.durableSessionId, Is.EqualTo(durableSessionId));
                Assert.That(result.objectId, Is.EqualTo(cubeId));
                Assert.That(result.localPosition, Is.EqualTo(unconfirmedPosition));
                Assert.That(result.localScale, Is.EqualTo(cubeScale));
                Assert.That(Quaternion.Angle(result.localRotation, Quaternion.Euler(0f, 30f, 0f)), Is.LessThan(0.01f));
                Assert.That(result.serverRevision, Is.EqualTo(committed.serverRevision));
                _durableTransformVerified = true;
            }
            if (_durableHierarchyEnabled)
                yield return ExerciseReviewedRename(sceneId, originalOwnerId, originalOwner, confirmedOwnerName,
                    restart, fixtureRoot, appliedRenames);
            if (_durableReparentEnabled)
                yield return ExerciseReviewedReparent(sceneId, remote.sphereObjectId, cubeId, sphere, cube,
                    restart, fixtureRoot, appliedPlacements);
            if (_durableSiblingEnabled)
            {
                yield return ExerciseReviewedSibling(scene, sceneId, originalOwnerId, cubeId, remote.sphereObjectId,
                    originalOwner, restart, fixtureRoot, appliedPlacements);
                scene = SceneManager.GetActiveScene();
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(originalOwnerId, out originalOwner), Is.True);
                cube = ResolvePrimitiveOwner(FindRow(cubeColliderId));
                sphere = ResolvePrimitiveOwner(FindRow(remote.sphereComponentId));
            }
            if (_durableSiblingEnabled)
            {
                yield return ExerciseRecoveredPrimitiveDelete(scene, sceneId, cube, cubeId, cubeColliderId, restart, fixtureRoot);
                scene = SceneManager.GetActiveScene();
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(originalOwnerId, out originalOwner), Is.True);
                sphere = ResolvePrimitiveOwner(FindRow(remote.sphereComponentId));
            }
            else
            {
                Selection.activeGameObject = cube;
                yield return Wait(OwnsSelectedLock, 15, "Shared Cube deletion lease");
                Assert.That(TeamForgeHierarchySyncService.DeleteSelectedSharedPrimitive(out error), Is.True, error);
                yield return Wait(() => CatalogReady(2) && FindRow(cubeColliderId) == null &&
                    !TeamForgeObjectIdentity.TryResolveGameObject(cubeId, out _), 20,
                    "Atomic shared Cube and Collider deletion");
            }
            AssertPrimitive(sphere, FindRow(remote.sphereComponentId), "Sphere");
            Assert.That(Resolve<SphereCollider>(FindRow(remote.sphereComponentId)).radius,
                Is.EqualTo(_durableEnabled ? unconfirmedRadius : 1.25f));
            Selection.activeGameObject = sphere;
            yield return Wait(OwnsSelectedLock, 15, "Shared Sphere deletion lease");
            Assert.That(TeamForgeHierarchySyncService.DeleteSelectedSharedPrimitive(out error), Is.True, error);
            yield return Wait(() => CatalogReady(1) && FindRow(remote.sphereComponentId) == null &&
                !TeamForgeObjectIdentity.TryResolveGameObject(remote.sphereObjectId, out _), 20,
                "Atomic shared Sphere and Collider deletion");
            Assert.That(FindRow(originalColliderId), Is.Not.Null);
            Assert.That(Resolve<SphereCollider>(FindRow(originalColliderId)).gameObject, Is.SameAs(originalOwner));
            Assert.That(originalOwner.GetComponents<Collider>(), Has.Length.EqualTo(1));

            foreach (var id in new[] { remote.quadId, planeId })
            {
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(id, out var surface), Is.True);
                Selection.activeGameObject = surface;
                yield return Wait(OwnsSelectedLock, 15, "Stock surface deletion lease");
                Assert.That(TeamForgeHierarchySyncService.DeleteSelectedSharedPrimitive(out error), Is.True, error);
                yield return Wait(() => CatalogReady(1) && !TeamForgeObjectIdentity.TryResolveGameObject(id, out _),
                    20, "Shared surface and its exact MeshCollider removed");
            }

            // Exercise the actual Unity GameObject > 3D Object > Cube creation
            // path, without invoking the TeamForge-specific M3 menu. The
            // existing local Cube/Collider must survive the signed M3 ack.
            var nativeIds = CatalogIds();
            var nativeCube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var nativeBox = nativeCube.GetComponent<BoxCollider>();
            Assert.That(nativeBox, Is.Not.Null);
            Assert.That(TeamForgePrimitiveTemplateRuntime.TryIdentifyNativeDefault(
                nativeCube, out var nativeTemplate), Is.True);
            Assert.That(nativeTemplate, Is.EqualTo(TeamForgePrimitiveTemplateRuntime.Cube));
            EditorSceneManager.MarkSceneDirty(scene);
            yield return Wait(() => CatalogReady(2), 20,
                "Normal Unity Cube creation receives signed M3 Component admission");
            var nativeRow = NewlyCreatedPrimitive(nativeIds, BoxType);
            Assert.That(ResolvePrimitiveOwner(nativeRow), Is.SameAs(nativeCube),
                "Approval must reuse the exact GameObject the user made through Unity.");
            Assert.That(Resolve<BoxCollider>(nativeRow), Is.SameAs(nativeBox),
                "Approved Collider identity must reuse the original native component, not create a duplicate.");
            Assert.That(nativeCube.GetComponents<BoxCollider>(), Has.Length.EqualTo(1));
            Assert.That(nativeCube.GetComponents<MeshRenderer>(), Has.Length.EqualTo(1));
            Selection.activeGameObject = nativeCube;
            yield return Wait(OwnsSelectedLock, 15, "Native Unity Cube shared edits lease");
            foreach (var action in new[] { "edit", "undo", "disconnect", "unsent" })
                yield return ExerciseInspectorAdd(fixtureRoot, nativeRow, nativeBox, action);
            yield return ExerciseAdditionalPrimitiveCollider(nativeRow, nativeBox, appliedProperties);
            yield return ExerciseNativeDeletion(nativeRow, nativeCube);

            // Both native shapes use a CapsuleCollider. The signed creation
            // must preserve each mesh and adopt Unity's exact component.
            Assert.That(TeamForgeConnectionService.ExtendedColliderAvailable, Is.True);
            foreach (var shape in new[] { PrimitiveType.Cylinder, PrimitiveType.Capsule })
            {
                nativeIds = CatalogIds();
                var native = GameObject.CreatePrimitive(shape);
                var collider = native.GetComponent<CapsuleCollider>();
                Assert.That(collider, Is.Not.Null);
                var expected = shape == PrimitiveType.Cylinder
                    ? TeamForgePrimitiveTemplateRuntime.Cylinder : TeamForgePrimitiveTemplateRuntime.Capsule;
                EditorSceneManager.MarkSceneDirty(scene);
                yield return Wait(() => CatalogReady(2), 20, "Native " + shape + " signed Collider admission");
                var row = NewlyCreatedPrimitive(nativeIds, CapsuleType);
                Assert.That(ResolvePrimitiveOwner(row), Is.SameAs(native));
                Assert.That(TeamForgePrimitiveTemplateRuntime.ValidateExisting(expected, native, out error), Is.True, error);
                Assert.That(Resolve<CapsuleCollider>(row), Is.SameAs(collider));
                Assert.That(native.GetComponents<Collider>(), Has.Length.EqualTo(1));
                Assert.That(collider.radius, Is.EqualTo(0.5f));
                Assert.That(collider.height, Is.EqualTo(2f));
                Assert.That(collider.direction, Is.EqualTo(1));
                Selection.activeGameObject = native;
                yield return Wait(OwnsSelectedLock, 15, "Native " + shape + " Collider edit lease");
                var axis = shape == PrimitiveType.Cylinder ? 0 : 2;
                var beforeAxis = appliedProperties.Count;
                var beforeAxisRevision = TeamForgeAuthorityView.Current.SessionRevision;
                using (var inspector = new SerializedObject(collider))
                {
                    var direction = inspector.FindProperty("m_Direction");
                    Assert.That(direction, Is.Not.Null, "The native CapsuleCollider Inspector must expose its direction.");
                    Assert.That(direction.propertyType, Is.EqualTo(SerializedPropertyType.Integer)
                        .Or.EqualTo(SerializedPropertyType.Enum), "Direction must preserve the integer wire value.");
                    direction.intValue = axis;
                    Assert.That(inspector.ApplyModifiedProperties(), Is.True);
                }
                TeamForgeColliderProperty committedAxis = null;
                yield return Wait(() =>
                {
                    if (TeamForgeColliderSyncService.Pending) return false;
                    for (var index = beforeAxis; index < appliedProperties.Count; index++)
                    {
                        if (TeamForgeColliderProperty.TryParseRow(appliedProperties[index], out var applied, out _) &&
                            IsTypedAxis(applied, row, axis) && applied.Revision > beforeAxisRevision)
                        {
                            committedAxis = applied;
                            return true;
                        }
                    }
                    return false;
                }, 20, "Native " + shape + " receives an authoritative, typed axis edit");
                Assert.That(Resolve<CapsuleCollider>(FindRow(row.componentId)), Is.SameAs(collider));
                Assert.That(collider.direction, Is.EqualTo(axis));

                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                Assert.That(TeamForgeColliderComponentBindings.RefreshSavedBindings(out error), Is.True, error);
                TeamForgeHierarchyIdentityRegistry.RefreshAndPersist();
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(native, out var savedNativeId), Is.True);
                var beforeReopenObjects = CountSceneObjects(scene);
                var beforeReconnectId = TeamForgeConnectionService.ConnectionId;
                Assert.That(beforeReconnectId, Is.Not.Empty);
                TeamForgeConnectionService.Disconnect();
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                    10, "Disconnect after saving native " + shape);
                using (TeamForgeTransformSyncService.SuppressSelectionLock()) Selection.activeObject = null;
                TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(row.objectId);
                TeamForgeColliderComponentBindings.ClearContext();
                scene = ReopenWithoutBase(scenePath);
                Assert.That(AssetDatabase.AssetPathToGUID(scene.path), Is.EqualTo(sceneId));
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(originalOwnerId, out originalOwner), Is.True);
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(savedNativeId, out var reopened), Is.True);
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(row.objectId, out var reopenedLogical), Is.True);
                Assert.That(reopenedLogical, Is.SameAs(reopened));
                Assert.That(CountSceneObjects(scene), Is.EqualTo(beforeReopenObjects),
                    "Reopening the Scene from disk must preserve its exact object count.");
                var reopenedCollider = reopened.GetComponent<CapsuleCollider>();
                Assert.That(reopenedCollider, Is.Not.Null);
                Assert.That(reopenedCollider.direction, Is.EqualTo(axis), "Disk value before receiving a new snapshot.");

                var sawAxisInSnapshot = false;
                void CaptureAxisSnapshot(string type, string json)
                {
                    if (type == "component_snapshot" &&
                        TeamForgeColliderProperty.TryParseRows(json, out var properties, out _))
                        sawAxisInSnapshot |= properties.Any(property =>
                            IsTypedAxis(property, row, axis) && property.Revision == committedAxis.Revision);
                }
                TeamForgeConnectionService.ComponentMessageReceived += CaptureAxisSnapshot;
                try
                {
                    TeamForgeConnectionService.Connect();
                    yield return Wait(ConnectionReady, 30, "Reconnect after reopening native " + shape);
                    Assert.That(TeamForgeConnectionService.ConnectionId, Is.Not.Empty);
                    Assert.That(TeamForgeConnectionService.ConnectionId, Is.Not.EqualTo(beforeReconnectId),
                        "The axis must be served on a newly negotiated connection.");
                    Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out error), Is.True, error);
                    yield return Wait(() => CatalogReady(2) && sawAxisInSnapshot, 30,
                        "Fresh Authority snapshot retains the exact edited native " + shape + " axis");
                }
                finally { TeamForgeConnectionService.ComponentMessageReceived -= CaptureAxisSnapshot; }
                Assert.That(Resolve<CapsuleCollider>(FindRow(row.componentId)), Is.SameAs(reopenedCollider));
                Assert.That(TeamForgePrimitiveTemplateRuntime.ValidateExisting(expected, reopened, out error), Is.True, error);
                Assert.That(reopened.GetComponents<Collider>(), Has.Length.EqualTo(1));
                Assert.That(CountSceneObjects(scene), Is.EqualTo(beforeReopenObjects),
                    "Rebinding the native primitive must not change the total Scene object count.");
                Assert.That(reopenedCollider.direction, Is.EqualTo(axis));

                Selection.activeGameObject = reopened;
                yield return Wait(OwnsSelectedLock, 15, "Native " + shape + " shared deletion lease");
                Assert.That(TeamForgeHierarchySyncService.DeleteSelectedSharedPrimitive(out error), Is.True, error);
                yield return Wait(() => CatalogReady(1) && FindRow(row.componentId) == null &&
                    !TeamForgeObjectIdentity.TryResolveGameObject(row.objectId, out _), 20,
                    "Native " + shape + " explicit shared deletion");
                _nativeCapsuleRows.Add(row);
            }
            Debug.Log("TeamForge verified Capsule and Cylinder axis edits through save, reopen and a fresh Authority snapshot.");
            Selection.activeObject = null;
            yield return ExerciseParentedPrimitives(sceneId, scene, originalOwner, fixtureRoot);
            Assert.That(originalOwner.GetComponents<Collider>(), Has.Length.EqualTo(1));
            Assert.That(EditorSceneManager.SaveScene(scene, scene.path), Is.True);
            if (_durableReparentEnabled)
                yield return ExerciseDirtyReopen(fixtureRoot, sceneId, originalOwnerId, originalOwner, appliedRenames);
            _primitiveReconnectDelete = true;
            _durableRestartVerified = _durableEnabled;
        }

        private IEnumerator CreateMenuPlane(GameObject parent)
        {
            var revision = TeamForgeAuthorityView.Current.SessionRevision;
            Assert.That(parent.transform.childCount, Is.Zero);
            Assert.That(EditorApplication.ExecuteMenuItem("GameObject/3D Object/Plane"), Is.True);
            var plane = Selection.activeGameObject;
            Assert.That(plane, Is.Not.Null);
            var collider = plane.GetComponent<MeshCollider>();
            Assert.That(collider, Is.Not.Null);
            GameObjectUtility.SetParentAndAlign(plane, parent);
            Selection.activeObject = null;
            yield return Wait(() => TeamForgeAuthorityView.Current.SessionRevision > revision &&
                !TeamForgeHierarchySyncService.HasPendingOperation && CatalogReady(2), 20,
                "Unity menu Plane accepted under the existing shared parent");
            Assert.That(parent.transform.GetChild(0).gameObject, Is.SameAs(plane));
            Assert.That(plane.GetComponent<MeshCollider>(), Is.SameAs(collider));
        }

        private static GameObject AssertSurface(string id, GameObject parent, string template, int sibling)
        {
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(id, out var target), Is.True);
            Assert.That(target.transform.parent, Is.SameAs(parent.transform));
            Assert.That(target.transform.GetSiblingIndex(), Is.EqualTo(sibling));
            Assert.That(target.GetComponents<Collider>(), Has.Length.EqualTo(1));
            Assert.That(TeamForgePrimitiveTemplateRuntime.ValidateExisting(template, target, out var error), Is.True, error);
            Assert.That(target.GetComponent<MeshCollider>().sharedMesh, Is.SameAs(target.GetComponent<MeshFilter>().sharedMesh));
            return target;
        }

        // Last stage of the disposable M3 Scene, after placement and layer
        // restoration. No live Scene or Editor connection is seeded.
        private IEnumerator ExerciseDirtyReopen(string root, string sceneId, string ownerId, GameObject owner,
            List<HierarchyAppliedMessage> renames)
        {
            const string phase = "durable-dirty-reopen";
            const string personal = "Private name held for review";
            var previous = JsonUtility.FromJson<DurableHierarchyResult>(File.ReadAllText(
                Path.Combine(root, "durable-inflight-insertion-result.json")));
            var id = previous.objectId;
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(id, out var child), Is.True);
            Assert.That(child.name, Is.EqualTo(previous.name));
            Assert.That(TeamForgeHierarchyIdentityRegistry.HasCurrentSavedAlias(id, child), Is.True);
            Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(child, out var nativeId), Is.True);
            yield return Wait(() => CatalogReady(1) && !TeamForgeHierarchySyncService.HasPendingOperation &&
                TeamForgeHierarchySyncService.TryGetComparisonPlacement(sceneId, ownerId, owner, out _) &&
                TeamForgeHierarchySyncService.TryGetComparisonPlacement(sceneId, id, child, out var parent) &&
                parent == ownerId, 20, "Parent layer restored before the final dirty reopen");
            Assert.That(TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out var pin, out var error), Is.True, error);
            var scenePath = owner.scene.path;
            Assert.That(scenePath, Is.EqualTo(_cleanup.ScenePath));
            TeamForgeHierarchyRenameRecoveryRow Draft() => TeamForgeHierarchySyncService.RecoveryRenameRows()
                .SingleOrDefault(row => row.sceneId == sceneId && row.objectId == id);
            Assert.That(Draft(), Is.Null);
            var count = renames.Count;
            WriteAtomic(Path.Combine(root, "phase.json"), JsonUtility.ToJson(new FixturePhase
                { phase = phase, sceneId = sceneId, objectId = id }));
            yield return Wait(() => TeamForgeAuthorityView.Current.Locks.TryGet(sceneId, id, out var lease) &&
                lease.ownerUserId == "ci-m2-peer" && lease.ownerConnectionId != pin.ConnectionId,
                15, "Peer owns the saved child before a normal local rename");
            // A connection or Editor that ends before a name is shared leaves a
            // draft. This writes one the same way, before a scan sees the name.
            child.name = personal;
            EditorSceneManager.MarkSceneDirty(child.scene);
            typeof(TeamForgeHierarchySyncService).GetMethod("PreserveRenamesBeforeDisconnect",
                BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            var draft = Draft();
            Assert.That(draft?.needsReview, Is.True);
            Assert.That(draft.desiredName, Is.EqualTo(personal));
            Assert.That(draft.beforeName, Is.EqualTo(previous.name));
            Assert.That(string.IsNullOrEmpty(draft.operationId), Is.True);
            Assert.That(TeamForgeHierarchySyncService.RestoreSharedRecoveryName(draft.Key, out error), Is.True, error);
            Assert.That(child.name, Is.EqualTo(previous.name));
            WriteAtomic(Path.Combine(root, phase + "-restored.json"), JsonUtility.ToJson(previous));
            yield return Wait(() => !TeamForgeAuthorityView.Current.Locks.TryGet(sceneId, id, out _), 15,
                "Release peer lease before saving");
            Assert.That(EditorSceneManager.SaveScene(owner.scene, scenePath), Is.True);
            Assert.That(owner.scene.isDirty, Is.False);
            var archive = Path.Combine(Directory.GetParent(Application.dataPath).FullName,
                "Library", "TeamForge", "HierarchyRenameRecovery-v1.json");
            var bytes = File.ReadAllBytes(archive);
            Assert.That(bytes.Length, Is.Positive);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Assert.That(child == null && owner == null, Is.True);
            WriteAtomic(Path.Combine(root, phase + "-closed.json"), JsonUtility.ToJson(previous));
            var resultPath = Path.Combine(root, phase + "-result.json");
            yield return Wait(() => File.Exists(resultPath) && renames.Count > count, 20,
                "The peer rename reaches this Editor with the Scene unloaded");
            var result = JsonUtility.FromJson<DurableHierarchyResult>(File.ReadAllText(resultPath));
            var remote = renames.Skip(count).Single();
            Assert.That(result.sourceSha, Is.EqualTo(_sourceSha));
            Assert.That(result.objectId, Is.EqualTo(id));
            Assert.That(result.authorityEpoch, Is.EqualTo(draft.authorityEpoch));
            Assert.That(result.durableSessionId, Is.EqualTo(draft.scope.durableSessionId));
            Assert.That(remote.operationId, Is.EqualTo(result.operationId));
            Assert.That(remote.serverRevision, Is.EqualTo(result.serverRevision));
            Assert.That(remote.objectId, Is.EqualTo(id));
            Assert.That(remote.changedObjects.Single().name, Is.EqualTo(result.name));
            Assert.That(TeamForgeHierarchySyncService.TryRecoveryRenameShared(draft.Key, out var shared, out var revision), Is.True);
            Assert.That(shared, Is.EqualTo(result.name).And.Not.EqualTo(previous.name));
            Assert.That(revision, Is.EqualTo(result.serverRevision));

            var reopened = ReopenWithoutBase(scenePath);
            Assert.That(TeamForgeHierarchySyncService.IsAwaitingReopenTransform(sceneId), Is.True);
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(id, out var current), Is.True);
            Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(current, out var currentId), Is.True);
            Assert.That(currentId, Is.EqualTo(nativeId));
            Assert.That(current.name, Is.EqualTo(previous.name), "The saved Scene still has the former shared name.");
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(ownerId, out var original), Is.True);
            var sphere = original.GetComponent<SphereCollider>();
            var center = sphere.center;
            var edited = center + new Vector3(1, 2, 3);
            sphere.center = edited;
            EditorSceneManager.MarkSceneDirty(reopened);
            yield return Wait(() => !TeamForgeHierarchySyncService.IsAwaitingReopenTransform(sceneId) ||
                !TeamForgeHierarchySyncService.SnapshotReady, 15, "Run the deferred Hierarchy replay");
            Assert.That(TeamForgeHierarchySyncService.TryGetComparisonPlacement(sceneId, id, current, out var parentId),
                Is.True, TeamForgeHierarchySyncService.Status);
            Assert.That(parentId, Is.EqualTo(ownerId));
            Assert.That(current.name, Is.EqualTo(result.name));
            Assert.That(sphere.center, Is.EqualTo(edited));
            Assert.That(TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out var after, out error), Is.True, error);
            Assert.That(pin.Same(after), Is.True);
            Assert.That(Draft()?.desiredName, Is.EqualTo(personal));
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(archive));
            var disk = new TeamForgeHierarchyRenameRecoveryStore(archive);
            Assert.That(disk.Load(out error), Is.True, error);
            Assert.That(disk.TryGet(draft.Key, out var stored), Is.True);
            Assert.That(stored.desiredName, Is.EqualTo(personal));
            Assert.That(stored.needsReview, Is.True);
            sphere.center = center;
            WriteAtomic(Path.Combine(root, phase + "-observed.json"), JsonUtility.ToJson(result));
            yield return Wait(() => File.Exists(Path.Combine(root, phase + "-verified.json")), 20,
                "A fresh peer verifies the single rename, unchanged Collider, and no local resend");
        }

        // Unity's own Hierarchy right-click > 3D Object > Cube makes the new
        // Cube a child of the clicked object. It must be shared in place under
        // that same shared parent, and the TeamForge menu must honour a parent
        // the same way. Neither path may move the object to the Scene root.
        private IEnumerator ExerciseParentedPrimitives(string sceneId, Scene scene, GameObject parent, string fixtureRoot)
        {
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(parent, out var parentId), Is.True);
            var accepted = new List<HierarchyAppliedMessage>();
            Action<string, string> capturePlacement = (type, json) =>
            {
                if (type != "hierarchy_applied") return;
                var applied = JsonUtility.FromJson<HierarchyAppliedMessage>(json);
                if (!applied.replayed && (applied.kind == "reparent_object" || applied.kind == "rename_object" ||
                    applied.kind == "set_active_state" || applied.kind == "set_object_settings" ||
                    (applied.kind == "create_object" && applied.componentTopologyChanged)))
                    accepted.Add(applied);
            };
            TeamForgeConnectionService.HierarchyMessageReceived += capturePlacement;
            var parentLayer = parent.layer;
            try
            {
                // Level geometry often lives on its own layer; Unity's creation
                // under it gives the child that layer.
                parent.layer = 4;
                var beforeSibling = TeamForgeHierarchySyncService.TrackedObjectCount;
                var existingChild = new GameObject("Existing shared child");
                GameObjectUtility.SetParentAndAlign(existingChild, parent);
                EditorSceneManager.MarkSceneDirty(scene);
                yield return Wait(() => TeamForgeHierarchySyncService.TrackedObjectCount == beforeSibling + 1 &&
                    !TeamForgeHierarchySyncService.HasPendingOperation, 20, "The parent already has an authoritative child");
                var childIndex = parent.transform.childCount;
                var targetSlot = existingChild.transform.GetSiblingIndex();
                var localPose = new Vector3(1.25f, -2f, 3.5f);
                var nativeIds = CatalogIds();
                var nativeChild = GameObject.CreatePrimitive(PrimitiveType.Cube);
                var nativeBox = nativeChild.GetComponent<BoxCollider>();
                GameObjectUtility.SetParentAndAlign(nativeChild, parent);
                nativeChild.transform.SetSiblingIndex(targetSlot);
                nativeChild.transform.localPosition = localPose;
                Assert.That(nativeChild.layer, Is.EqualTo(4));
                EditorSceneManager.MarkSceneDirty(scene);
                // Rename after the native create is sent, not before its first
                // capture. Use the pending notification so no network timing
                // assumption can turn this into a rename after approval.
                var submittedName = nativeChild.name;
                const string finalName = "입구 기둥";
                string pendingId = null;
                void RenameWhileCreating()
                {
                    if (pendingId != null ||
                        !TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(nativeChild, out var id) ||
                        !TeamForgeHierarchySyncService.IsOperationPendingFor(sceneId, id)) return;
                    pendingId = id;
                    nativeChild.name = "기둥";
                    nativeChild.name = finalName;
                    EditorSceneManager.MarkSceneDirty(scene);
                }
                TeamForgeHierarchySyncService.Changed += RenameWhileCreating;
                try
                {
                    yield return Wait(() => CatalogReady(2), 20,
                        "Normal Unity Cube created under a shared parent receives signed M3 admission");
                }
                finally { TeamForgeHierarchySyncService.Changed -= RenameWhileCreating; }
                var nativeRow = NewlyCreatedPrimitive(nativeIds, BoxType);
                Assert.That(pendingId, Is.EqualTo(nativeRow.objectId));
                Assert.That(nativeChild.name, Is.EqualTo(finalName));
                yield return Wait(() => !TeamForgeHierarchySyncService.HasPendingOperation &&
                    accepted.Any(message => message.kind == "rename_object" && message.objectId == nativeRow.objectId),
                    20, "The pending Cube name is shared as a separate ordinary rename");
                Assert.That(ResolvePrimitiveOwner(nativeRow), Is.SameAs(nativeChild),
                    "Approval must reuse the exact child GameObject the user made through Unity.");
                Assert.That(Resolve<BoxCollider>(nativeRow), Is.SameAs(nativeBox));
                Assert.That(nativeChild.transform.parent, Is.SameAs(parent.transform),
                    "Sharing must keep the native Cube under its parent.");
                var nativeCreate = accepted.Single(message => message.kind == "create_object" && message.objectId == nativeRow.objectId);
                var nativeRename = accepted.Single(message => message.kind == "rename_object" && message.objectId == nativeRow.objectId);
                var nativeRecord = nativeCreate.changedObjects.Single(record => record.objectId == nativeRow.objectId);
                Assert.That(nativeRecord.name, Is.EqualTo(submittedName));
                Assert.That(nativeRename.serverRevision, Is.GreaterThan(nativeCreate.serverRevision));
                Assert.That(nativeRename.changedObjects.Single().name, Is.EqualTo(finalName));
                Assert.That(nativeChild.name, Is.EqualTo(finalName));
                Assert.That(nativeRecord.sceneId, Is.EqualTo(sceneId));
                Assert.That(nativeRecord.parentObjectId, Is.EqualTo(parentId));
                Assert.That(nativeRecord.siblingIndex, Is.EqualTo(targetSlot));
                Assert.That(nativeChild.transform.GetSiblingIndex(), Is.EqualTo(targetSlot));
                Assert.That(existingChild.transform.GetSiblingIndex(), Is.EqualTo(targetSlot + 1));
                Assert.That(nativeChild.transform.localPosition, Is.EqualTo(localPose));
                Assert.That(nativeRecord.primitiveTemplate, Is.EqualTo(TeamForgePrimitiveTemplateRuntime.Cube));
                Debug.Log("TeamForge verified a pending native Cube rename after signed creation and Collider adoption.");

                var incoming = new GameObject(_durableReparentEnabled ? existingChild.name : "Incoming shared root");
                if (incoming.scene != scene) SceneManager.MoveGameObjectToScene(incoming, scene);
                EditorSceneManager.MarkSceneDirty(scene);
                yield return Wait(() => TeamForgeHierarchySyncService.TrackedObjectCount == beforeSibling + 3 &&
                    !TeamForgeHierarchySyncService.HasPendingOperation, 20, "The incoming root is already shared");
                Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(incoming, out var incomingId), Is.True);
                Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(existingChild, out var existingId), Is.True);

                if (_durableReparentEnabled)
                {
                    Assert.That(EditorSceneManager.SaveScene(scene, scene.path), Is.True);
                    yield return Wait(() => TeamForgeHierarchyIdentityRegistry.HasCurrentSavedAlias(incomingId, incoming) &&
                        !TeamForgeHierarchySyncService.HasPendingOperation, 15,
                        "Save the incoming logical identity before the durable move");
                }

                // In one scan, move a shared root in and duplicate the Cube
                // immediately after it, ahead of the existing plain child.
                var incomingSlot = existingChild.transform.GetSiblingIndex();
                var incomingPose = new Vector3(-3f, 2f, 1f);
                incoming.transform.SetParent(parent.transform, false);
                incoming.transform.SetSiblingIndex(incomingSlot);
                incoming.transform.localPosition = incomingPose;
                var copyIds = CatalogIds();
                var copy = UnityEngine.Object.Instantiate(nativeChild, parent.transform);
                copy.name = nativeChild.name + " (1)";
                copy.transform.SetSiblingIndex(incomingSlot + 1);
                var copyBox = copy.GetComponent<BoxCollider>();
                EditorSceneManager.MarkSceneDirty(scene);
                // Duplicate, then uncheck Active while the copied Cube is
                // pending. The sent create must retain its original value.
                string toggledId = null;
                void ToggleWhileCreating()
                {
                    if (toggledId != null ||
                        !TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(copy, out var id) ||
                        !TeamForgeHierarchySyncService.IsOperationPendingFor(sceneId, id)) return;
                    toggledId = id;
                    copy.SetActive(false);
                    EditorSceneManager.MarkSceneDirty(scene);
                }
                Assert.That(copy.activeSelf, Is.True);
                TeamForgeHierarchySyncService.Changed += ToggleWhileCreating;
                try
                {
                    yield return Wait(() => CatalogReady(3), 20, "A copy of a shared Cube receives its own signed M3 admission");
                }
                finally { TeamForgeHierarchySyncService.Changed -= ToggleWhileCreating; }
                var copyRow = NewlyCreatedPrimitive(copyIds, BoxType);
                Assert.That(toggledId, Is.EqualTo(copyRow.objectId));
                Assert.That(copy.activeSelf, Is.False);
                yield return Wait(() => !TeamForgeHierarchySyncService.HasPendingOperation &&
                    accepted.Any(message => message.kind == "set_active_state" && message.objectId == copyRow.objectId),
                    20, "The pending checkbox is shared as an ordinary toggle after Collider adoption");
                Assert.That(ResolvePrimitiveOwner(copyRow), Is.SameAs(copy),
                    "Approval must reuse the copied GameObject, not create another.");
                Assert.That(copyRow.objectId, Is.Not.EqualTo(nativeRow.objectId));
                Assert.That(copy.transform.parent, Is.SameAs(parent.transform));
                Assert.That(copy.layer, Is.EqualTo(4));
                AssertPrimitive(copy, copyRow, "Cube");
                Assert.That(Resolve<BoxCollider>(copyRow), Is.SameAs(copyBox));
                var moved = accepted.Single(message => message.kind == "reparent_object" && message.objectId == incomingId);
                var created = accepted.Single(message => message.kind == "create_object" && message.objectId == copyRow.objectId);
                Assert.That(moved.serverRevision, Is.LessThan(created.serverRevision));
                var placement = moved.changedObjects.Single(row => row.objectId == incomingId);
                Assert.That(placement.parentObjectId, Is.EqualTo(parentId));
                Assert.That(placement.siblingIndex, Is.EqualTo(incomingSlot));
                Assert.That(new Vector3(placement.localPosition.x, placement.localPosition.y, placement.localPosition.z),
                    Is.EqualTo(incomingPose));
                var inserted = created.changedObjects.Single(row => row.objectId == copyRow.objectId);
                Assert.That(inserted.parentObjectId, Is.EqualTo(parentId));
                Assert.That(inserted.siblingIndex, Is.EqualTo(incomingSlot + 1));
                Assert.That(inserted.activeState, Is.EqualTo(TeamForgeHierarchyState.Active));
                var toggled = accepted.Single(message => message.kind == "set_active_state" && message.objectId == copyRow.objectId);
                Assert.That(toggled.serverRevision, Is.GreaterThan(created.serverRevision));
                Assert.That(toggled.changedObjects.Single().activeState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                Assert.That(copy.activeSelf, Is.False);
                Assert.That(nativeChild.activeSelf, Is.True);
                Debug.Log("TeamForge verified a pending native Cube checkbox after signed creation and Collider adoption.");
                Assert.That(created.changedObjects.Single(row => row.objectId == existingId).siblingIndex, Is.EqualTo(incomingSlot + 2));
                Assert.That(incoming.transform.localPosition, Is.EqualTo(incomingPose));
                Assert.That(parent.transform.GetChild(incomingSlot), Is.SameAs(incoming.transform));
                Assert.That(parent.transform.GetChild(incomingSlot + 1), Is.SameAs(copy.transform));
                Assert.That(parent.transform.GetChild(incomingSlot + 2), Is.SameAs(existingChild.transform));
                yield return DeleteSharedPrimitive(copy, copyRow, 2, "Copied native Cube");
                yield return ExerciseNativePair(parent, parentId, nativeChild, accepted, null);
                yield return ExerciseNativePair(parent, parentId, nativeChild, accepted, existingId);
                yield return ExerciseNativePair(parent, parentId, nativeChild, accepted, null, sceneId);
                yield return ExerciseNativePair(parent, parentId, nativeChild, accepted, existingId, sceneId);

                // The previous pairs have restored sibling order. Pace independent scenarios
                // across the server's one-second message window, never the two copies in a pair.
                var inspectorPairsAt = EditorApplication.timeSinceStartup + 1;
                while (EditorApplication.timeSinceStartup < inspectorPairsAt) yield return null;

                yield return ExerciseNativePair(parent, parentId, nativeChild, accepted, null, sceneId, editInspector: true);
                yield return ExerciseNativePair(parent, parentId, nativeChild, accepted, existingId, sceneId, editInspector: true);

                // The checkbox can change in the same Editor frame as Duplicate.
                // It must travel on the create itself, not a later toggle.
                Debug.Log("TeamForge M2 inactive copy: start first duplicate.");
                var inactiveIds = CatalogIds();
                var inactive = UnityEngine.Object.Instantiate(nativeChild, parent.transform);
                inactive.name = nativeChild.name + " (inactive)";
                inactive.SetActive(false);
                var inactiveBox = inactive.GetComponent<BoxCollider>();
                EditorSceneManager.MarkSceneDirty(scene);
                yield return Wait(() => CatalogReady(3), 20, "Inactive native duplicate receives signed admission");
                var inactiveRow = NewlyCreatedPrimitive(inactiveIds, BoxType);
                Assert.That(ResolvePrimitiveOwner(inactiveRow), Is.SameAs(inactive));
                Assert.That(Resolve<BoxCollider>(inactiveRow), Is.SameAs(inactiveBox));
                Assert.That(inactive.activeSelf, Is.False);
                Assert.That(nativeChild.activeSelf, Is.True);
                var inactiveRecord = accepted.Single(message => message.objectId == inactiveRow.objectId)
                    .changedObjects.Single(record => record.objectId == inactiveRow.objectId);
                Assert.That(inactiveRecord.activeState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                Assert.That(inactiveRecord.parentObjectId, Is.EqualTo(parentId));
                Debug.Log("TeamForge M2 inactive copy: first duplicate confirmed.");

                // Creating an inactive copy in the same frame and duplicating
                // an already inactive source are separate Editor operations.
                Debug.Log("TeamForge M2 inactive copy: start inherited duplicate.");
                var inheritedInactiveIds = CatalogIds();
                var inheritedInactive = UnityEngine.Object.Instantiate(inactive, parent.transform);
                inheritedInactive.name = inactive.name + " (duplicate)";
                Assert.That(inheritedInactive.activeSelf, Is.False);
                var inheritedBox = inheritedInactive.GetComponent<BoxCollider>();
                EditorSceneManager.MarkSceneDirty(scene);
                yield return Wait(() => CatalogReady(4), 20, "Duplicate of an already inactive Cube remains inactive");
                var inheritedRow = NewlyCreatedPrimitive(inheritedInactiveIds, BoxType);
                Assert.That(Resolve<BoxCollider>(inheritedRow), Is.SameAs(inheritedBox));
                Assert.That(ResolvePrimitiveOwner(inheritedRow), Is.SameAs(inheritedInactive));
                var inheritedRecord = accepted.Single(message => message.objectId == inheritedRow.objectId)
                    .changedObjects.Single(record => record.objectId == inheritedRow.objectId);
                Assert.That(inheritedRecord.activeState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                Assert.That(inheritedRecord.parentObjectId, Is.EqualTo(parentId));
                Assert.That(inactive.activeSelf, Is.False);
                Debug.Log("TeamForge M2 inactive copy: start deleting inherited duplicate.");
                yield return DeleteSharedPrimitive(inheritedInactive, inheritedRow, 3, "Duplicate of inactive source");
                Debug.Log("TeamForge M2 inactive copy: inherited deletion confirmed; start deleting first duplicate.");
                yield return DeleteSharedPrimitive(inactive, inactiveRow, 2, "Inactive native copy");
                Debug.Log("TeamForge verified inactive native copies and their existing Colliders.");
                // Duplicate can retain a child's own layer rather than the
                // parent's. All three values must arrive on the create itself.
                Assert.That(TeamForgeConnectionService.HierarchyObjectSettingsAvailable, Is.True);
                var configuredIds = CatalogIds();
                var configured = UnityEngine.Object.Instantiate(nativeChild, parent.transform);
                configured.name = nativeChild.name + " (configured)";
                configured.tag = "Player";
                configured.layer = 2;
                GameObjectUtility.SetStaticEditorFlags(configured, StaticEditorFlags.BatchingStatic);
                var configuredBox = configured.GetComponent<BoxCollider>();
                EditorSceneManager.MarkSceneDirty(scene);
                yield return Wait(() => CatalogReady(3), 20, "Native Cube duplicate with independent GameObject settings");
                var configuredRow = NewlyCreatedPrimitive(configuredIds, BoxType);
                Assert.That(Resolve<BoxCollider>(configuredRow), Is.SameAs(configuredBox));
                Assert.That(ResolvePrimitiveOwner(configuredRow), Is.SameAs(configured));
                var configuredRecord = accepted.Single(message => message.objectId == configuredRow.objectId)
                    .changedObjects.Single(record => record.objectId == configuredRow.objectId);
                Assert.That(configuredRecord.tag, Is.EqualTo("Player"));
                Assert.That(configuredRecord.layer, Is.EqualTo(2));
                Assert.That(configuredRecord.staticFlags, Is.EqualTo((int)StaticEditorFlags.BatchingStatic));
                Assert.That(configuredRecord.parentObjectId, Is.EqualTo(parentId));
                Assert.That(configured.tag, Is.EqualTo("Player"));
                Assert.That(configured.layer, Is.EqualTo(2));
                Assert.That(GameObjectUtility.GetStaticEditorFlags(configured), Is.EqualTo(StaticEditorFlags.BatchingStatic));
                Assert.That(nativeChild.layer, Is.EqualTo(4));
                yield return DeleteSharedPrimitive(configured, configuredRow, 2, "Configured native Cube");
                Debug.Log("TeamForge verified native copy Tag, Layer and Static flags on creation.");
                yield return ExercisePendingNativeSettings(sceneId, nativeChild, accepted, false);
                yield return ExercisePendingNativeSettings(sceneId, nativeChild, accepted, true);
                yield return ExercisePendingNativePose(sceneId, nativeChild, accepted, PendingPoseEdit.Position);
                yield return ExercisePendingNativePose(sceneId, nativeChild, accepted, PendingPoseEdit.Rotation);
                yield return ExercisePendingNativePose(sceneId, nativeChild, accepted, PendingPoseEdit.Scale);
                yield return ExercisePendingNativePose(sceneId, nativeChild, accepted, PendingPoseEdit.Combined,
                    localOcclusionOverride: true);
                yield return ExercisePendingNativePose(sceneId, nativeChild, accepted, PendingPoseEdit.Combined, rename: true);
                yield return ExercisePendingNativePose(sceneId, nativeChild, accepted, PendingPoseEdit.Position,
                    fittedCylinder: true);
                yield return DeleteSharedPrimitive(nativeChild, nativeRow, 1, "Parented native Cube");

                var menuIds = CatalogIds();
                Assert.That(TeamForgeHierarchySyncService.CreateSharedPrimitive(
                    TeamForgePrimitiveTemplateRuntime.Sphere, out var error, parent), Is.True, error);
                yield return Wait(() => CatalogReady(2), 20, "TeamForge Sphere created under a shared parent");
                var menuRow = NewlyCreatedPrimitive(menuIds, SphereType);
                var menuSphere = ResolvePrimitiveOwner(menuRow);
                AssertPrimitive(menuSphere, menuRow, "Sphere");
                Assert.That(menuSphere.transform.parent, Is.SameAs(parent.transform),
                    "The authoritative Sphere must be materialized under the requested parent.");
                Assert.That(menuSphere.layer, Is.EqualTo(4),
                    "A shared primitive is materialized with its parent's layer, as Unity's own creation does.");
                var menuRecord = accepted.Single(message => message.objectId == menuRow.objectId)
                    .changedObjects.Single(record => record.objectId == menuRow.objectId);
                Assert.That(menuRecord.parentObjectId, Is.EqualTo(parentId));
                yield return DeleteSharedPrimitive(menuSphere, menuRow, 1, "Parented TeamForge Sphere");
                Assert.That(parent.transform.childCount, Is.EqualTo(childIndex + 1));
                Assert.That(incoming.transform.parent, Is.SameAs(parent.transform));
                if (_durableReparentEnabled)
                {
                    yield return ExerciseNativeReparentUndo(fixtureRoot, sceneId, incoming, existingChild, accepted);
                    yield return ExerciseReceivedReparentUndo(fixtureRoot, sceneId, incoming, existingChild);
                    yield return ExerciseHeldInsertion(fixtureRoot, sceneId, incoming, existingChild, accepted, false);
                    yield return ExerciseHeldInsertion(fixtureRoot, sceneId, incoming, existingChild, accepted, true);
                }
            }
            finally
            {
                TeamForgeConnectionService.HierarchyMessageReceived -= capturePlacement;
                if (parent != null) parent.layer = parentLayer;
                Selection.activeObject = null;
            }
        }

        private IEnumerator ExercisePendingNativeSettings(string sceneId, GameObject source,
            List<HierarchyAppliedMessage> accepted, bool renameAndDisable)
        {
            var prior = CatalogIds();
            var copy = UnityEngine.Object.Instantiate(source, source.transform.parent);
            var box = copy.GetComponent<BoxCollider>();
            var initialName = copy.name;
            var editedName = initialName + " edited";
            string pendingId = null;
            void EditWhileCreating()
            {
                if (pendingId != null ||
                    !TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(copy, out var id) ||
                    !TeamForgeHierarchySyncService.IsOperationPendingFor(sceneId, id)) return;
                pendingId = id;
                if (renameAndDisable)
                {
                    copy.name = editedName;
                    copy.SetActive(false);
                }
                copy.tag = "Player";
                copy.layer = 2;
                GameObjectUtility.SetStaticEditorFlags(copy, StaticEditorFlags.BatchingStatic);
                EditorSceneManager.MarkSceneDirty(copy.scene);
            }
            EditorSceneManager.MarkSceneDirty(copy.scene);
            TeamForgeHierarchySyncService.Changed += EditWhileCreating;
            try
            {
                yield return Wait(() => CatalogReady(3), 20, "Adopt the native Collider despite the pending Inspector edit");
            }
            finally { TeamForgeHierarchySyncService.Changed -= EditWhileCreating; }
            var row = NewlyCreatedPrimitive(prior, BoxType);
            Assert.That(pendingId, Is.EqualTo(row.objectId));
            yield return Wait(() => !TeamForgeHierarchySyncService.HasPendingOperation &&
                accepted.Any(message => message.kind == "set_object_settings" && message.objectId == row.objectId),
                20, "The Inspector group is shared separately from the signed native create");
            var creation = accepted.Single(message => message.kind == "create_object" && message.objectId == row.objectId);
            var submitted = creation.changedObjects.Single(record => record.objectId == row.objectId);
            Assert.That(submitted.name, Is.EqualTo(initialName));
            Assert.That(submitted.activeState, Is.EqualTo(TeamForgeHierarchyState.Active));
            Assert.That(submitted.tag, Is.EqualTo("Untagged"));
            Assert.That(submitted.layer, Is.EqualTo(4));
            Assert.That(submitted.staticFlags, Is.Zero);
            var edit = accepted.Single(message => message.kind == "set_object_settings" && message.objectId == row.objectId);
            Assert.That(edit.serverRevision, Is.GreaterThan(creation.serverRevision));
            var result = edit.changedObjects.Single();
            if (renameAndDisable)
            {
                var rename = accepted.Single(message => message.kind == "rename_object" && message.objectId == row.objectId);
                var toggle = accepted.Single(message => message.kind == "set_active_state" && message.objectId == row.objectId);
                Assert.That(rename.serverRevision, Is.GreaterThan(creation.serverRevision));
                Assert.That(toggle.serverRevision, Is.GreaterThan(rename.serverRevision));
                Assert.That(edit.serverRevision, Is.GreaterThan(toggle.serverRevision));
                var renamed = rename.changedObjects.Single();
                Assert.That(renamed.name, Is.EqualTo(editedName));
                Assert.That(renamed.activeState, Is.EqualTo(submitted.activeState));
                var toggled = toggle.changedObjects.Single();
                Assert.That(toggled.name, Is.EqualTo(editedName));
                Assert.That(toggled.activeState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
                Assert.That(toggled.tag, Is.EqualTo(submitted.tag));
                Assert.That(toggled.layer, Is.EqualTo(submitted.layer));
                Assert.That(toggled.staticFlags, Is.EqualTo(submitted.staticFlags));
            }
            Assert.That(result.name, Is.EqualTo(renameAndDisable ? editedName : initialName));
            Assert.That(result.activeState, Is.EqualTo(renameAndDisable ? TeamForgeHierarchyState.Inactive : TeamForgeHierarchyState.Active));
            Assert.That(copy.name, Is.EqualTo(result.name));
            Assert.That(copy.activeSelf, Is.EqualTo(!renameAndDisable));
            Assert.That(result.tag, Is.EqualTo("Player"));
            Assert.That(result.layer, Is.EqualTo(2));
            Assert.That(result.staticFlags, Is.EqualTo((int)StaticEditorFlags.BatchingStatic));
            Assert.That(ResolvePrimitiveOwner(row), Is.SameAs(copy));
            Assert.That(Resolve<BoxCollider>(row), Is.SameAs(box));
            Assert.That(copy.tag, Is.EqualTo(result.tag));
            Assert.That(copy.layer, Is.EqualTo(result.layer));
            Assert.That((int)GameObjectUtility.GetStaticEditorFlags(copy), Is.EqualTo(result.staticFlags));
            Assert.That(source.layer, Is.EqualTo(4));
            yield return DeleteSharedPrimitive(copy, row, 2, "Native Cube edited during creation");
            Debug.Log(renameAndDisable
                ? "TeamForge verified pending native Cube rename, checkbox and settings after Collider adoption."
                : "TeamForge verified pending native Cube settings after signed creation and Collider adoption.");
        }

        private enum PendingPoseEdit { Position, Rotation, Scale, Combined }

        private static void AssertPendingPose(TeamForgeTransformState actual, TeamForgeTransformState expected,
            string context)
        {
            Assert.That(actual.LocalPosition, Is.EqualTo(expected.LocalPosition), context);
            Assert.That(Quaternion.Angle(actual.LocalRotation, expected.LocalRotation), Is.LessThan(0.01f), context);
            Assert.That(actual.LocalScale, Is.EqualTo(expected.LocalScale), context);
        }

        private IEnumerator ExercisePendingNativePose(string sceneId, GameObject source,
            List<HierarchyAppliedMessage> accepted, PendingPoseEdit edit, bool rename = false,
            bool fittedCylinder = false, bool localOcclusionOverride = false)
        {
            var prior = CatalogIds();
            var copy = fittedCylinder ? ObjectFactory.CreatePrimitive(PrimitiveType.Cylinder) :
                UnityEngine.Object.Instantiate(source, source.transform.parent);
            var colliderType = fittedCylinder ? CapsuleType : BoxType;
            var collider = copy.GetComponent<Collider>();
            if (fittedCylinder)
            {
                Assert.That(collider, Is.TypeOf<CapsuleCollider>());
                Assert.That(TeamForgePrimitiveTemplateRuntime.HasFittedCylinderProfile(collider), Is.True,
                    "This case needs the non-ideal geometry generated by the actual Unity Editor factory.");
                GameObjectUtility.SetParentAndAlign(copy, source.transform.parent.gameObject);
                copy.transform.localPosition = source.transform.localPosition;
                copy.transform.localRotation = source.transform.localRotation;
                copy.transform.localScale = source.transform.localScale;
            }
            var submittedName = copy.name;
            const string newName = "출입구 기둥";
            var original = TeamForgeTransformState.Capture(copy.transform);
            var parent = copy.transform.parent;
            var parentPose = TeamForgeTransformState.Capture(parent);
            var desired = original.Clone();
            if (edit == PendingPoseEdit.Position || edit == PendingPoseEdit.Combined)
                desired.LocalPosition += new Vector3(5f, 2f, -3f);
            if (edit == PendingPoseEdit.Rotation || edit == PendingPoseEdit.Combined)
                desired.LocalRotation = new Quaternion(0f, 1f, 0f, 0f);
            if (edit == PendingPoseEdit.Scale || edit == PendingPoseEdit.Combined)
                desired.LocalScale = new Vector3(2f, 0.5f, 1.5f);
            Assert.That(original.ApproximatelyEquals(desired), Is.False);
            Selection.objects = new UnityEngine.Object[] { copy };
            string pendingId = null;
            var adoptedAtGrant = false;
            var ownedAtGrant = false;
            var ordered = new List<string>();
            var moved = new List<TransformAppliedMessage>();
            void EditWhileCreating()
            {
                if (pendingId != null ||
                    !TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(copy, out var id) ||
                    !TeamForgeHierarchySyncService.IsOperationPendingFor(sceneId, id)) return;
                pendingId = id;
                Assert.That(Selection.activeGameObject, Is.SameAs(copy));
                Assert.That(Selection.gameObjects, Has.Length.EqualTo(1));
                if (rename)
                {
                    Undo.RecordObject(copy, "Rename native copy");
                    copy.name = newName;
                }
                if (localOcclusionOverride)
                {
                    var renderer = copy.GetComponent<MeshRenderer>();
                    Assert.That(renderer.allowOcclusionWhenDynamic, Is.True);
                    Undo.RecordObject(renderer, "Disable dynamic occlusion locally");
                    renderer.allowOcclusionWhenDynamic = false;
                }
                Undo.RecordObject(copy.transform, "Edit native copy");
                if (edit == PendingPoseEdit.Combined) copy.transform.localScale = Vector3.one * 3f;
                if (edit == PendingPoseEdit.Position || edit == PendingPoseEdit.Combined)
                    copy.transform.localPosition = desired.LocalPosition;
                if (edit == PendingPoseEdit.Rotation || edit == PendingPoseEdit.Combined)
                    copy.transform.localRotation = desired.LocalRotation;
                if (edit == PendingPoseEdit.Scale || edit == PendingPoseEdit.Combined)
                    copy.transform.localScale = desired.LocalScale;
                EditorSceneManager.MarkSceneDirty(copy.scene);
            }
            void RecordFrames(string type, string json)
            {
                if (pendingId == null) return;
                if (type == "lock_granted")
                {
                    var lease = JsonUtility.FromJson<LockStateMessage>(json).lockState;
                    if (lease.sceneId != sceneId || lease.objectId != pendingId) return;
                    adoptedAtGrant = CatalogReady(3);
                    ownedAtGrant = lease.ownerConnectionId == TeamForgeConnectionService.ConnectionId;
                    ordered.Add(type);
                }
                else if (type == "transform_applied")
                {
                    var apply = JsonUtility.FromJson<TransformAppliedMessage>(json);
                    if (apply.sceneId != sceneId || apply.objectId != pendingId) return;
                    moved.Add(apply);
                    ordered.Add(type);
                }
            }
            var projected = false;
            var replayedCatalog = false;
            var hierarchy = typeof(TeamForgeHierarchySyncService);
            var projectedPose = fittedCylinder ? hierarchy.GetMethod("IsPendingNativePose",
                BindingFlags.Static | BindingFlags.NonPublic) : null;
            var colliderListener = fittedCylinder ? typeof(TeamForgeColliderSyncService).GetMethod("OnMessage",
                BindingFlags.Static | BindingFlags.NonPublic) : null;
            void CaptureProjectedPose(string type, string json)
            {
                if (!fittedCylinder || type != "hierarchy_applied" || pendingId == null) return;
                var receipt = JsonUtility.FromJson<HierarchyAppliedMessage>(json);
                if (receipt.kind != "create_object" || receipt.objectId != pendingId ||
                    receipt.sceneId != sceneId || !receipt.componentTopologyChanged || receipt.replayed) return;
                Assert.That(projectedPose, Is.Not.Null);
                Assert.That(projectedPose.Invoke(null, new object[] { sceneId, pendingId, copy }), Is.EqualTo(true));
                Assert.That(TeamForgePrimitiveTemplateRuntime.HasFittedCylinderProfile(collider), Is.True,
                    "Waiting for the first catalog must not change native geometry.");
                AssertPendingPose(TeamForgeTransformState.Capture(copy.transform), desired, "Projected pose before catalog.");
                projected = true;
            }
            void ReplayExactCatalog(string type, string json)
            {
                if (!fittedCylinder || type != "component_topology_changed" || !projected || replayedCatalog) return;
                var row = NewlyCreatedPrimitive(prior, CapsuleType);
                var snapshot = JsonUtility.FromJson<TeamForgeComponentMessage>(json);
                Assert.That(snapshot.sceneId, Is.EqualTo(sceneId));
                Assert.That(snapshot.serverRevision, Is.EqualTo(row.serverRevision));
                Assert.That(row.objectId, Is.EqualTo(pendingId));
                var capsule = (CapsuleCollider)collider;
                void AssertCommitted()
                {
                    Assert.That(CatalogReady(3) && TeamForgeHierarchySyncService.SnapshotReady, Is.True);
                    Assert.That(Resolve<CapsuleCollider>(FindRow(row.componentId)), Is.SameAs(collider));
                    Assert.That(copy.GetComponents<Collider>(), Has.Length.EqualTo(1));
                    Assert.That(capsule.center.Equals(Vector3.zero), Is.True);
                    Assert.That(capsule.radius, Is.EqualTo(0.5f));
                    Assert.That(capsule.height, Is.EqualTo(2f));
                    Assert.That(capsule.direction, Is.EqualTo(1));
                    AssertPendingPose(TeamForgeTransformState.Capture(copy.transform), desired, "Local pose after catalog.");
                }
                AssertCommitted();
                Assert.That(moved, Is.Empty, "The projected edit has not been published yet.");
                var status = TeamForgeColliderSyncService.EditorApplyStatus;
                Assert.That(colliderListener, Is.Not.Null);
                // The first frame is real authenticated Node traffic. Replay
                // its exact bytes at the local listener while still current,
                // with a newer native Collider edit not yet seen by an Editor tick.
                var intervening = new Vector3(0f, 0.000004f, 0f);
                capsule.center = intervening;
                try
                {
                    Assert.That(capsule.center.Equals(intervening), Is.True);
                    colliderListener.Invoke(null, new object[] { type, json });
                    Assert.That(TeamForgeColliderSyncService.EditorApplyStatus, Is.EqualTo(status));
                    Assert.That(capsule.center.Equals(intervening), Is.True);
                    Assert.That(TeamForgeColliderSyncService.RecoveryRows().Any(item => item.ComponentId == row.componentId),
                        Is.False, "An exact repeat must not turn the newer edit into a recovery draft.");
                }
                finally { capsule.center = Vector3.zero; } // Restore before any later local scan.
                AssertCommitted();
                replayedCatalog = true;
            }
            EditorSceneManager.MarkSceneDirty(copy.scene);
            if (fittedCylinder)
            {
                TeamForgeConnectionService.HierarchyMessageReceived += CaptureProjectedPose;
                TeamForgeConnectionService.ComponentMessageReceived += ReplayExactCatalog;
            }
            TeamForgeHierarchySyncService.Changed += EditWhileCreating;
            TeamForgeConnectionService.TransformMessageReceived += RecordFrames;
            try
            {
                yield return Wait(() =>
                {
                    if (pendingId != null)
                    {
                        if (rename) Assert.That(copy.name, Is.EqualTo(newName));
                        AssertPendingPose(TeamForgeTransformState.Capture(copy.transform), desired,
                            $"The signed first pose must not overwrite the pending {edit} edit.");
                    }
                    return CatalogReady(3) && moved.Count > 0;
                }, 20, $"The selected native copy keeps its {edit} edit through creation and lease approval");
                yield return null;
                Assert.That(ordered, Is.EqualTo(new[] { "lock_granted", "transform_applied" }));
                Assert.That(adoptedAtGrant, Is.True, "The exact native Collider is adopted by the time of the Transform lease.");
                Assert.That(ownedAtGrant, Is.True);
                if (fittedCylinder) Assert.That(replayedCatalog, Is.True, "The exact first catalog must have been replayed.");
                var row = NewlyCreatedPrimitive(prior, colliderType);
                Assert.That(pendingId, Is.EqualTo(row.objectId));
                var creation = accepted.Single(item => item.kind == "create_object" && item.objectId == row.objectId);
                var record = creation.changedObjects.Single(item => item.objectId == row.objectId);
                var sent = moved.Single();
                Assert.That(TeamForgeHierarchyState.TryFromRecord(record, out var signed, out var createError),
                    Is.True, createError);
                AssertPendingPose(signed.Transform, original, "The create must keep the submitted pose.");
                if (rename)
                {
                    Assert.That(signed.Name, Is.EqualTo(submittedName));
                    var renamed = accepted.Single(item => item.kind == "rename_object" && item.objectId == row.objectId);
                    Assert.That(renamed.serverRevision, Is.GreaterThan(creation.serverRevision));
                    Assert.That(sent.serverRevision, Is.GreaterThan(renamed.serverRevision));
                    Assert.That(TeamForgeHierarchyState.TryFromRecord(renamed.changedObjects.Single(),
                        out var named, out var error), Is.True, error);
                    Assert.That(named.Name, Is.EqualTo(newName));
                    AssertPendingPose(named.Transform, original, "The rename cannot publish the pending pose.");
                    Assert.That(copy.name, Is.EqualTo(newName));
                }
                Assert.That(TeamForgeTransformState.TryFromMessage(sent, out var delta, out var transformError),
                    Is.True, transformError);
                AssertPendingPose(delta, desired, "The leased Transform must carry the final pose.");
                Assert.That(sent.operationId, Is.Not.EqualTo(creation.operationId));
                Assert.That(sent.serverRevision, Is.GreaterThan(creation.serverRevision));
                Assert.That(ResolvePrimitiveOwner(row), Is.SameAs(copy));
                Assert.That(Resolve<Collider>(row), Is.SameAs(collider));
                Assert.That(copy.transform.parent, Is.SameAs(parent));
                AssertPendingPose(TeamForgeTransformState.Capture(parent), parentPose, "Parent changed.");
                AssertPendingPose(TeamForgeTransformState.Capture(source.transform), original, "Source changed.");
                AssertPendingPose(TeamForgeTransformState.Capture(copy.transform), desired, "The copy changed.");
                if (localOcclusionOverride)
                {
                    Assert.That(copy.GetComponent<MeshRenderer>().allowOcclusionWhenDynamic, Is.False,
                        "The accepted create and subsequent leased pose must keep the local renderer override.");
                    Assert.That(source.GetComponent<MeshRenderer>().allowOcclusionWhenDynamic, Is.True);
                    Debug.Log("TeamForge verified a post-submission Dynamic Occlusion override and independently leased native pose.");
                }
                yield return DeleteSharedPrimitive(copy, row, 2, $"Selected native copy {edit} during creation");
                if (fittedCylinder)
                {
                    _nativeCapsuleRows.Add(row);
                    Debug.Log("TeamForge verified the fitted native Cylinder, exact catalog replay and separate leased pose.");
                }
                else if (rename) Debug.Log("TeamForge verified a selected native copy's pending rename before its separately leased pose.");
                else Debug.Log($"TeamForge verified the selected native copy's first in-flight {edit.ToString().ToLowerInvariant()}, exact Collider adoption and separate leased Transform.");
            }
            finally
            {
                TeamForgeConnectionService.TransformMessageReceived -= RecordFrames;
                TeamForgeHierarchySyncService.Changed -= EditWhileCreating;
                if (fittedCylinder)
                {
                    TeamForgeConnectionService.HierarchyMessageReceived -= CaptureProjectedPose;
                    TeamForgeConnectionService.ComponentMessageReceived -= ReplayExactCatalog;
                }
            }
        }

        private IEnumerator ExerciseNativePair(GameObject parent, string parentId, GameObject source,
            List<HierarchyAppliedMessage> accepted, string suffixId, string pendingSceneId = null, bool editInspector = false)
        {
            // Two native copies before Unity can deliver one hierarchyChanged scan.
            var priorOrder = parent.transform.Cast<Transform>().ToArray();
            var interior = suffixId != null;
            var start = priorOrder.Length - (interior ? 1 : 0);
            if (interior)
            {
                Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(priorOrder[start].gameObject, out var id), Is.True);
                Assert.That(id, Is.EqualTo(suffixId));
            }
            var first = UnityEngine.Object.Instantiate(source, parent.transform);
            var second = UnityEngine.Object.Instantiate(source, parent.transform);
            if (interior)
            {
                first.transform.SetSiblingIndex(start);
                second.transform.SetSiblingIndex(start + 1);
            }
            var label = interior ? "Inserted pair" : "Native pair";
            first.name = label + " A";
            second.name = label + " B";
            first.transform.localPosition = new Vector3(10, 1, -2);
            second.transform.localPosition = new Vector3(11, 1, -2);
            second.SetActive(editInspector && !interior);
            var boxes = new[] { first.GetComponent<BoxCollider>(), second.GetComponent<BoxCollider>() };
            var prior = accepted.Count;
            EditorSceneManager.MarkSceneDirty(parent.scene);
            string submitted = null;
            string reserved = null;
            var editedName = label + " B edited";
            var editedPosition = new Vector3(18, 9, -1);
            void EditSecondCopy()
            {
                if (submitted != null ||
                    !TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(first, out var firstId) ||
                    !TeamForgeHierarchySyncService.IsOperationPendingFor(pendingSceneId, firstId) ||
                    !TeamForgeHierarchyIdentityRegistry.TryGetSessionLogicalId(second, out var secondId) ||
                    TeamForgeHierarchySyncService.IsOperationPendingFor(pendingSceneId, secondId)) return;
                submitted = firstId;
                reserved = secondId;
                // Tail: checkbox alone. Interior: combine settings, checkbox,
                // name and pose before this copy's first signed create.
                if (!editInspector || interior)
                {
                    second.name = editedName;
                    second.transform.localPosition = editedPosition;
                }
                if (editInspector)
                {
                    second.SetActive(interior);
                    if (interior)
                    {
                        second.tag = "Player";
                        second.layer = 2;
                        GameObjectUtility.SetStaticEditorFlags(second, StaticEditorFlags.BatchingStatic);
                    }
                }
                EditorSceneManager.MarkSceneDirty(parent.scene);
            }
            if (pendingSceneId != null) TeamForgeHierarchySyncService.Changed += EditSecondCopy;
            try
            {
                yield return Wait(() => CatalogReady(4), 20, label + ": both copies receive signed admission");
            }
            finally { TeamForgeHierarchySyncService.Changed -= EditSecondCopy; }

            var creates = accepted.Skip(prior).Where(row => row.kind == "create_object").ToArray();
            Assert.That(creates, Has.Length.EqualTo(2));
            if (pendingSceneId != null)
            {
                Assert.That(submitted, Is.EqualTo(creates[0].objectId));
                Assert.That(reserved, Is.EqualTo(creates[1].objectId));
                Assert.That(creates[0].changedObjects.Any(row => row.objectId == reserved), Is.False);
                Assert.That(accepted.Skip(prior).Count(receipt => receipt.objectId == reserved), Is.EqualTo(1));
            }
            Assert.That(creates[0].operationId, Is.Not.EqualTo(creates[1].operationId));
            Assert.That(creates[0].serverRevision, Is.LessThan(creates[1].serverRevision));
            Assert.That(parent.transform.Cast<Transform>().ToArray(),
                Is.EqualTo(priorOrder.Take(start).Concat(new[] { first.transform, second.transform }).Concat(priorOrder.Skip(start)).ToArray()));
            var rows = new TeamForgeColliderComponentCatalogRow[2];
            for (var i = 0; i < creates.Length; i++)
            {
                var native = i == 0 ? first : second;
                var receipt = creates[i];
                Assert.That(accepted.Take(prior).Any(row => row.operationId == receipt.operationId || row.objectId == receipt.objectId), Is.False);
                Assert.That(receipt.changedObjects, Has.Length.EqualTo(interior ? 2 : 1));
                var record = receipt.changedObjects.Single(row => row.objectId == receipt.objectId);
                if (interior)
                {
                    var shifted = receipt.changedObjects.Single(row => row.objectId == suffixId);
                    Assert.That(shifted.parentObjectId, Is.EqualTo(parentId));
                    Assert.That(shifted.siblingIndex, Is.EqualTo(start + i + 1));
                }
                Assert.That(record.primitiveTemplate, Is.EqualTo(TeamForgePrimitiveTemplateRuntime.Cube));
                Assert.That(record.parentObjectId, Is.EqualTo(parentId));
                Assert.That(record.siblingIndex, Is.EqualTo(start + i));
                var edited = pendingSceneId != null && i == 1 && (!editInspector || interior);
                var configured = editInspector && interior && i == 1;
                var active = i == 0 || configured;
                var expectedPosition = edited ? editedPosition : new Vector3(10 + i, 1, -2);
                Assert.That(record.name, Is.EqualTo(edited ? editedName : label + (i == 0 ? " A" : " B")));
                Assert.That(native.name, Is.EqualTo(record.name));
                Assert.That(record.activeState, Is.EqualTo(active ? TeamForgeHierarchyState.Active : TeamForgeHierarchyState.Inactive));
                Assert.That(record.tag, Is.EqualTo(configured ? "Player" : "Untagged"));
                Assert.That(record.layer, Is.EqualTo(configured ? 2 : 4));
                Assert.That(record.staticFlags, Is.EqualTo(configured ? (int)StaticEditorFlags.BatchingStatic : 0));
                Assert.That(native.tag, Is.EqualTo(record.tag));
                Assert.That(native.layer, Is.EqualTo(record.layer));
                Assert.That((int)GameObjectUtility.GetStaticEditorFlags(native), Is.EqualTo(record.staticFlags));
                Assert.That(new Vector3(record.localPosition.x, record.localPosition.y, record.localPosition.z),
                    Is.EqualTo(expectedPosition));
                rows[i] = TeamForgeColliderSyncService.CatalogRows().Single(row => row.objectId == record.objectId);
                Assert.That(ResolvePrimitiveOwner(rows[i]), Is.SameAs(native));
                Assert.That(native.transform.localPosition, Is.EqualTo(expectedPosition));
                Assert.That(native.activeSelf, Is.EqualTo(active));
                Assert.That(Resolve<BoxCollider>(rows[i]), Is.SameAs(boxes[i]));
            }
            Assert.That(rows[0].componentId, Is.Not.EqualTo(rows[1].componentId));
            yield return DeleteSharedPrimitive(second, rows[1], 3, "Second simultaneous native copy");
            yield return DeleteSharedPrimitive(first, rows[0], 2, "First simultaneous native copy");
            Assert.That(parent.transform.Cast<Transform>().ToArray(), Is.EqualTo(priorOrder));
            if (editInspector)
                Debug.Log("TeamForge verified unsent copy Inspector edits on its own signed create: " + label);
            else if (pendingSceneId != null)
                Debug.Log("TeamForge verified an unsent copy moved and renamed during first admission: " + label);
            else if (interior) Debug.Log("TeamForge verified two signed native copies inserted before the same shared sibling.");
        }

        private IEnumerator ExerciseNativeReparentUndo(string fixtureRoot, string sceneId, GameObject mover,
            GameObject other, List<HierarchyAppliedMessage> accepted)
        {
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(mover, out var moverId), Is.True);
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(other, out var otherId), Is.True);
            Assert.That(moverId, Is.Not.EqualTo(otherId));
            Assert.That(mover.name, Is.EqualTo(other.name));
            Assert.That(TeamForgeHierarchyIdentityRegistry.HasCurrentSavedAlias(moverId, mover), Is.True);
            Assert.That(TeamForgeHierarchyIdentityRegistry.HasCurrentSavedAlias(otherId, other), Is.True);
            var parent = mover.transform.parent;
            Assert.That(parent, Is.SameAs(other.transform.parent));
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(parent.gameObject, out var parentId), Is.True);
            var originalIndex = mover.transform.GetSiblingIndex();
            var originalOtherIndex = other.transform.GetSiblingIndex();
            var originalPose = TeamForgeTransformState.Capture(mover.transform);
            var originalWorldPosition = mover.transform.position;
            var otherPose = TeamForgeTransformState.Capture(other.transform);
            var count = CountSceneObjects(mover.scene);
            var name = "native-reparent-undo";
            var received = accepted.Count;
            var conflictCount = TeamForgeHierarchySyncService.ConflictCount;
            WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
            { phase = name, sceneId = sceneId, objectId = moverId, otherObjectId = otherId }));
            var ready = Path.Combine(fixtureRoot, name + "-ready.json");
            yield return Wait(() => File.Exists(ready), 20, "The independent peer captured the ordinary native move baseline");
            var operationIds = new HashSet<string>();
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Native Hierarchy root move");
            for (var index = 0; index < 4; index++)
            {
                if (index == 0)
                {
                    Undo.SetTransformParent(mover.transform, null, "Native Hierarchy root move");
                    Undo.FlushUndoRecordObjects();
                    Undo.CollapseUndoOperations(group);
                    Undo.IncrementCurrentGroup();
                }
                else if (index == 2) Undo.PerformRedo();
                else Undo.PerformUndo();
                var step = index;
                var peerPath = Path.Combine(fixtureRoot, name + "-" + step + ".json");
                var expectedParent = step % 2 == 0 ? string.Empty : parentId;
                yield return Wait(() => File.Exists(peerPath) &&
                    accepted.Skip(received).Count(row => row.kind == "reparent_object" && row.objectId == moverId) >= step + 1 &&
                    !TeamForgeHierarchySyncService.HasPendingOperation, 25, "Native reparent/Undo/Redo receipt " + step);
                var proof = JsonUtility.FromJson<NativeReparentUndoReceipt>(File.ReadAllText(peerPath));
                var applied = accepted.Skip(received).Where(row => row.kind == "reparent_object" && row.objectId == moverId).ToArray();
                Assert.That(applied, Has.Length.EqualTo(step + 1));
                var receipt = applied[step];
                Assert.That(proof.sourceSha, Is.EqualTo(_sourceSha));
                Assert.That(proof.authorityEpoch, Is.EqualTo(TeamForgeConnectionService.AuthorityEpoch));
                Assert.That(proof.durableSessionId, Is.EqualTo(TeamForgeConnectionService.DurableSessionId));
                Assert.That(proof.objectId, Is.EqualTo(moverId));
                Assert.That(proof.otherObjectId, Is.EqualTo(otherId));
                Assert.That(proof.operationId, Is.EqualTo(receipt.operationId));
                Assert.That(operationIds.Add(receipt.operationId), Is.True);
                Assert.That(proof.serverRevision, Is.EqualTo(receipt.serverRevision));
                Assert.That(proof.parentObjectId, Is.EqualTo(expectedParent));
                Assert.That(receipt.changedObjects.Single(row => row.objectId == moverId).parentObjectId, Is.EqualTo(expectedParent));
                Assert.That(mover.transform.parent, Is.SameAs(step % 2 == 0 ? null : parent));
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(moverId, out var live), Is.True);
                Assert.That(live, Is.SameAs(mover));
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(otherId, out var twin), Is.True);
                Assert.That(twin, Is.SameAs(other));
                Assert.That(other.transform.parent, Is.SameAs(parent));
                Assert.That(TeamForgeTransformState.Capture(other.transform).ApproximatelyEquals(otherPose), Is.True);
                Assert.That(CountSceneObjects(mover.scene), Is.EqualTo(count));
                Assert.That(Vector3.Distance(mover.transform.position, originalWorldPosition), Is.LessThan(0.0001f));
                if (step % 2 == 1)
                {
                    Assert.That(mover.transform.GetSiblingIndex(), Is.EqualTo(originalIndex));
                    Assert.That(other.transform.GetSiblingIndex(), Is.EqualTo(originalOtherIndex));
                    Assert.That(TeamForgeTransformState.Capture(mover.transform).ApproximatelyEquals(originalPose), Is.True);
                }
                else Assert.That(mover.transform.GetSiblingIndex(), Is.EqualTo(mover.scene.rootCount - 1));
                Assert.That(TeamForgeHierarchySyncService.ConflictCount, Is.EqualTo(conflictCount));
                WriteAtomic(Path.Combine(fixtureRoot, name + "-" + step + "-observed.json"), JsonUtility.ToJson(proof));
            }
            var verified = Path.Combine(fixtureRoot, name + "-verified.json");
            yield return Wait(() => File.Exists(verified), 20, "The peer verified no extra reparent or unrelated Hierarchy edit");
            Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True);
            Undo.IncrementCurrentGroup();
            Debug.Log("TeamForge verified four exact ordinary native reparent, Undo, Redo and Undo receipts.");
        }

        // The independent Node participant moves the exact saved sibling while
        // the actual receiving Editor has an ordinary native Transform Undo
        // record. The peer audits every outgoing hierarchy/transform command.
        private IEnumerator ExerciseReceivedReparentUndo(string root, string sceneId, GameObject mover, GameObject twin)
        {
            const string phase = "received-reparent-undo";
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(mover, out var moverId), Is.True);
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(twin, out var twinId), Is.True);
            var parent = mover.transform.parent;
            Assert.That(parent, Is.SameAs(twin.transform.parent));
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(parent.gameObject, out var parentId), Is.True);
            var moverPose = TeamForgeTransformState.Capture(mover.transform);
            var twinPose = TeamForgeTransformState.Capture(twin.transform);
            var originalChildren = parent.Cast<Transform>().ToArray();
            var originalRoots = mover.scene.GetRootGameObjects();
            var transforms = new List<TransformAppliedMessage>();
            var hierarchy = new List<HierarchyAppliedMessage>();
            void CaptureTransform(string type, string json)
            {
                if (type == "transform_applied") transforms.Add(JsonUtility.FromJson<TransformAppliedMessage>(json));
            }
            void CaptureHierarchy(string type, string json)
            {
                if (type != "hierarchy_applied") return;
                var message = JsonUtility.FromJson<HierarchyAppliedMessage>(json);
                if (!message.replayed) hierarchy.Add(message);
            }
            TeamForgeConnectionService.TransformMessageReceived += CaptureTransform;
            TeamForgeConnectionService.HierarchyMessageReceived += CaptureHierarchy;
            try
            {
                WriteAtomic(Path.Combine(root, "phase.json"), JsonUtility.ToJson(new FixturePhase
                { phase = phase, sceneId = sceneId, objectId = moverId, otherObjectId = twinId }));
                var readyPath = Path.Combine(root, phase + "-ready.json");
                yield return Wait(() => File.Exists(readyPath), 20, "Peer creates an independent root for native Transform Undo");
                var ready = JsonUtility.FromJson<ReceivedReparentUndoReceipt>(File.ReadAllText(readyPath));
                Assert.That(ready.sourceSha, Is.EqualTo(_sourceSha));
                Assert.That(ready.authorityEpoch, Is.EqualTo(TeamForgeConnectionService.AuthorityEpoch));
                Assert.That(ready.durableSessionId, Is.EqualTo(TeamForgeConnectionService.DurableSessionId));
                Assert.That(ready.objectId, Is.EqualTo(moverId));
                Assert.That(ready.otherObjectId, Is.EqualTo(twinId));
                Assert.That(ready.independentId, Is.Not.EqualTo(moverId).And.Not.EqualTo(twinId).And.Not.EqualTo(parentId));
                GameObject independent = null;
                yield return Wait(() => TeamForgeObjectIdentity.TryResolveGameObject(ready.independentId, out independent)
                    && independent != null && !TeamForgeHierarchySyncService.HasPendingOperation,
                    20, "The receiving Editor resolves the independent root");
                Assert.That(independent.transform.parent, Is.Null);
                var baseRoots = originalRoots.Concat(new[] { independent }).ToArray();
                Assert.That(mover.scene.GetRootGameObjects(), Is.EqualTo(baseRoots));
                var independentBefore = TeamForgeTransformState.Capture(independent.transform);
                var desired = independentBefore.LocalPosition + new Vector3(3f, -2f, 1f);
                var detachedPose = new Vector3(7f, -3f, 2f);
                var conflicts = TeamForgeHierarchySyncService.ConflictCount;
                Selection.activeGameObject = independent;
                yield return Wait(OwnsSelectedLock, 15, "Own the independent ordinary Transform edit lease");
                Undo.IncrementCurrentGroup();
                var group = Undo.GetCurrentGroup();
                Undo.SetCurrentGroupName("Independent native Transform");
                Undo.RecordObject(independent.transform, "Independent native Transform");
                independent.transform.localPosition = desired;
                Undo.FlushUndoRecordObjects();
                Undo.CollapseUndoOperations(group);
                Undo.IncrementCurrentGroup();
                var operations = new HashSet<string>();
                for (var step = 0; step < 6; step++)
                {
                    Assert.That(TeamForgeRemoteApplyScope.IsActive, Is.False);
                    if (step == 2 || step == 4) Undo.PerformUndo();
                    else if (step == 3) Undo.PerformRedo();
                    var path = Path.Combine(root, phase + "-" + step + ".json");
                    yield return Wait(() => File.Exists(path), 30, "Receive independent authoritative step " + step);
                    var proof = JsonUtility.FromJson<ReceivedReparentUndoReceipt>(File.ReadAllText(path));
                    var move = step == 1 || step == 5;
                    var isDetached = step >= 1 && step < 5;
                    var expectedPosition = step == 0 || step == 1 || step == 3 ? desired : independentBefore.LocalPosition;
                    Assert.That(proof.sourceSha, Is.EqualTo(_sourceSha));
                    Assert.That(proof.authorityEpoch, Is.EqualTo(ready.authorityEpoch));
                    Assert.That(proof.durableSessionId, Is.EqualTo(ready.durableSessionId));
                    Assert.That(proof.objectId, Is.EqualTo(moverId));
                    Assert.That(proof.otherObjectId, Is.EqualTo(twinId));
                    Assert.That(proof.independentId, Is.EqualTo(ready.independentId));
                    Assert.That(proof.serverRevision, Is.EqualTo(ready.serverRevision + step + 1));
                    Assert.That(operations.Add(proof.operationId), Is.True);
                    if (move)
                    {
                        Assert.That(proof.kind, Is.EqualTo("reparent_object"));
                        yield return Wait(() => hierarchy.Any(row => row.operationId == proof.operationId) &&
                            mover.transform.parent == (isDetached ? null : parent), 15, "Apply remote move " + step);
                        var received = hierarchy.Single(row => row.operationId == proof.operationId);
                        Assert.That(received.userId, Is.EqualTo("ci-m2-peer"));
                        Assert.That(received.serverRevision, Is.EqualTo(proof.serverRevision));
                        Assert.That(received.objectId, Is.EqualTo(moverId));
                    }
                    else
                    {
                        Assert.That(proof.kind, Is.EqualTo("transform_update"));
                        yield return Wait(() => transforms.Any(row => row.operationId == proof.operationId),
                            15, "Observe the actual local Transform receipt " + step);
                        var received = transforms.Single(row => row.operationId == proof.operationId);
                        Assert.That(received.userId, Is.EqualTo("ci-m2-unity"));
                        Assert.That(received.serverRevision, Is.EqualTo(proof.serverRevision));
                        Assert.That(received.objectId, Is.EqualTo(ready.independentId));
                        Assert.That(new Vector3(received.localPosition.x, received.localPosition.y, received.localPosition.z),
                            Is.EqualTo(expectedPosition));
                    }
                    // Allow the normal selection publication and Hierarchy scan to
                    // settle; the relay counts any delayed extra outgoing command.
                    var until = EditorApplication.timeSinceStartup + 1.5;
                    while (EditorApplication.timeSinceStartup < until) yield return null;
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(moverId, out var live), Is.True);
                    Assert.That(live, Is.SameAs(mover));
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(twinId, out var other), Is.True);
                    Assert.That(other, Is.SameAs(twin));
                    Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(ready.independentId, out var local), Is.True);
                    Assert.That(local, Is.SameAs(independent));
                    Assert.That(mover.transform.parent, Is.SameAs(isDetached ? null : parent));
                    Assert.That(mover.scene.GetRootGameObjects(), Is.EqualTo(isDetached
                        ? baseRoots.Concat(new[] { mover }).ToArray() : baseRoots));
                    Assert.That(parent.Cast<Transform>().ToArray(), Is.EqualTo(isDetached
                        ? originalChildren.Where(value => value != mover.transform).ToArray() : originalChildren));
                    Assert.That(mover.transform.localPosition, Is.EqualTo(isDetached ? detachedPose : moverPose.LocalPosition));
                    Assert.That(mover.transform.localRotation, Is.EqualTo(moverPose.LocalRotation));
                    Assert.That(mover.transform.localScale, Is.EqualTo(moverPose.LocalScale));
                    Assert.That(hierarchy.Count(row => row.serverRevision > ready.serverRevision), Is.EqualTo(step < 1 ? 0 : step < 5 ? 1 : 2));
                    Assert.That(transforms.Count(row => row.serverRevision > ready.serverRevision), Is.EqualTo(step switch
                    {
                        0 => 1, 1 => 1, 2 => 2, 3 => 3, 4 => 4, _ => 4,
                    }));

                    Assert.That(TeamForgeTransformState.Capture(twin.transform).ApproximatelyEquals(twinPose), Is.True);
                    Assert.That(independent.transform.localPosition, Is.EqualTo(expectedPosition));
                    Assert.That(independent.transform.localRotation, Is.EqualTo(independentBefore.LocalRotation));
                    Assert.That(independent.transform.localScale, Is.EqualTo(independentBefore.LocalScale));
                    Assert.That(TeamForgeHierarchySyncService.ConflictCount, Is.EqualTo(conflicts));
                    Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);
                    Assert.That(OwnsSelectedLock(), Is.True);
                    WriteAtomic(Path.Combine(root, phase + "-" + step + "-observed.json"), JsonUtility.ToJson(proof));
                }
                Selection.activeObject = null;
                yield return Wait(() => !TeamForgeAuthorityView.Current.Locks.TryGet(sceneId, ready.independentId, out _),
                    15, "Release the independent test root before peer cleanup");
                WriteAtomic(Path.Combine(root, phase + "-cleanup.json"), JsonUtility.ToJson(ready));
                yield return Wait(() => File.Exists(Path.Combine(root, phase + "-verified.json")) && independent == null,
                    20, "Peer removes the independent fixture root after all commands are audited");
                Assert.That(mover.scene.GetRootGameObjects(), Is.EqualTo(originalRoots));
                Assert.That(parent.Cast<Transform>().ToArray(), Is.EqualTo(originalChildren));
                Assert.That(TeamForgeTransformState.Capture(mover.transform).ApproximatelyEquals(moverPose), Is.True);
                Undo.IncrementCurrentGroup();
            }
            finally
            {
                TeamForgeConnectionService.TransformMessageReceived -= CaptureTransform;
                TeamForgeConnectionService.HierarchyMessageReceived -= CaptureHierarchy;
                Selection.activeObject = null;
            }
        }

        private IEnumerator ExerciseHeldInsertion(string fixtureRoot, string sceneId, GameObject mover, GameObject other,
            List<HierarchyAppliedMessage> accepted, bool inFlight)
        {
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(mover, out var moverId), Is.True);
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(other, out var otherId), Is.True);
            Assert.That(TeamForgeHierarchyIdentityRegistry.HasCurrentSavedAlias(moverId, mover), Is.True);
            Assert.That(TeamForgeHierarchyIdentityRegistry.HasCurrentSavedAlias(otherId, other), Is.True);
            var originalParent = mover.transform.parent;
            var originalPose = TeamForgeTransformState.Capture(mover.transform);
            var originalIndex = mover.transform.GetSiblingIndex();
            var conflicts = TeamForgeHierarchySyncService.ConflictCount;
            var received = accepted.Count;
            var phase = inFlight ? "durable-inflight-insertion" : "durable-held-insertion";
            WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
            { phase = phase, sceneId = sceneId, objectId = moverId, otherObjectId = otherId }));
            if (inFlight)
            {
                var ready = Path.Combine(fixtureRoot, phase + "-ready.json");
                yield return Wait(() => File.Exists(ready), 20, "Arm the owned relay for one in-flight placement");
                Assert.That(JsonUtility.FromJson<FixturePhase>(File.ReadAllText(ready)).objectId, Is.EqualTo(moverId));
                Assert.That(TeamForgeAuthorityView.Current.Locks.TryGet(sceneId, moverId, out _), Is.False);
            }
            else
                yield return Wait(() => TeamForgeAuthorityView.Current.Locks.TryGet(sceneId, moverId, out var lease) &&
                    lease.ownerUserId == "ci-m2-peer" && lease.ownerConnectionId != TeamForgeConnectionService.ConnectionId,
                    20, "Observe the real peer lease before moving a saved target");

            var desired = new Vector3(8f, 9f, -2f);
            mover.transform.SetParent(null, false);
            mover.transform.SetSiblingIndex(0);
            mover.transform.localPosition = desired;
            other.name = inFlight ? "큐브 (1)" : "Renamed while placement held";
            EditorSceneManager.MarkSceneDirty(mover.scene);

            var resultPath = Path.Combine(fixtureRoot, phase + "-result.json");
            yield return Wait(() => File.Exists(resultPath) && !TeamForgeHierarchySyncService.HasPendingOperation &&
                !TeamForgeAuthorityView.Current.Locks.TryGet(sceneId, moverId, out _), 30,
                "Only the independent rename reaches the peer; the object goes back to its shared place");
            var peer = JsonUtility.FromJson<DurableHierarchyResult>(File.ReadAllText(resultPath));
            var rename = accepted.Skip(received).Single(row => row.kind == "rename_object" && row.objectId == otherId);
            Assert.That(TeamForgeHierarchySyncService.ConflictCount, Is.EqualTo(conflicts + 1));
            Assert.That(peer.sourceSha, Is.EqualTo(_sourceSha));
            Assert.That(peer.authorityEpoch, Is.EqualTo(TeamForgeConnectionService.AuthorityEpoch));
            Assert.That(peer.durableSessionId, Is.EqualTo(TeamForgeConnectionService.DurableSessionId));
            Assert.That(peer.operationId, Is.EqualTo(rename.operationId));
            Assert.That(peer.serverRevision, Is.EqualTo(rename.serverRevision));
            Assert.That(peer.objectId, Is.EqualTo(otherId));
            Assert.That(peer.name, Is.EqualTo(other.name));

            if (inFlight) Assert.That(string.IsNullOrEmpty(peer.refusedOperationId), Is.False);
            Assert.That(TeamForgeHierarchySyncService.RecoveryReparentRows().Any(row => row.sceneId == sceneId && row.objectId == moverId), Is.False,
                "A move that a teammate's selection blocks leaves nothing to review.");
            Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
            Assert.That(mover.transform.parent, Is.SameAs(originalParent));
            Assert.That(mover.transform.GetSiblingIndex(), Is.EqualTo(originalIndex));
            Assert.That(TeamForgeTransformState.Capture(mover.transform).ApproximatelyEquals(originalPose), Is.True);
            WriteAtomic(Path.Combine(fixtureRoot, phase + "-restored.json"), JsonUtility.ToJson(peer));
            var observed = Path.Combine(fixtureRoot, phase + "-observed.json");
            yield return Wait(() => File.Exists(observed), 20, "The peer finished counting this placement and rename");
            Assert.That(JsonUtility.FromJson<DurableHierarchyResult>(File.ReadAllText(observed)).operationId, Is.EqualTo(rename.operationId));
        }

        private IEnumerator DeleteSharedPrimitive(GameObject target, TeamForgeColliderComponentCatalogRow row,
            int remaining, string label)
        {
            Selection.activeGameObject = target;
            yield return Wait(OwnsSelectedLock, 15, label + " exact shared deletion lease");
            Assert.That(TeamForgeHierarchySyncService.DeleteSelectedSharedPrimitive(out var error), Is.True, error);
            yield return Wait(() => CatalogReady(remaining) && FindRow(row.componentId) == null &&
                !TeamForgeObjectIdentity.TryResolveGameObject(row.objectId, out _), 20, label + " exact shared deletion");
            var retired = (Dictionary<string, TeamForgeColliderComponentCatalogRow>)typeof(TeamForgeColliderSyncService)
                .GetField("Tombstones", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            Assert.That(retired.TryGetValue(row.componentId, out var deleted), Is.True, label);
            Assert.That(deleted.sceneId, Is.EqualTo(row.sceneId));
            Assert.That(deleted.objectId, Is.EqualTo(row.objectId));
            Assert.That(deleted.typeName, Is.EqualTo(row.typeName));
            Assert.That(deleted.serverRevision, Is.GreaterThan(row.serverRevision));
            Selection.activeObject = null;
        }

        private IEnumerator ExerciseReviewedRename(string sceneId, string objectId, GameObject target, string confirmedName,
            DurableRestartResult restart, string fixtureRoot, List<HierarchyAppliedMessage> appliedRenames)
        {
            var archived = TeamForgeHierarchySyncService.RecoveryRenameRows().Single(
                row => row.sceneId == sceneId && row.objectId == objectId);
            Assert.That(archived.desiredName, Is.EqualTo(RecoveredOwnerName));
            Assert.That(TeamForgeHierarchySyncService.TryRecoveryRenameShared(archived.Key, out var shared, out var revision), Is.True);
            Assert.That(shared, Is.EqualTo(confirmedName), "A reconnect must never submit the archived name automatically.");
            Assert.That(TeamForgeHierarchySyncService.SelectRecoveryRenameTarget(archived.Key, out var error), Is.True, error);
            Assert.That(TeamForgeHierarchySyncService.RestoreSharedRecoveryName(archived.Key, out error), Is.True, error);
            Assert.That(target.name, Is.EqualTo(confirmedName));
            Assert.That(TeamForgeHierarchySyncService.RecoveryRenameRows().Any(
                row => row.objectId == objectId && row.desiredName == RecoveredOwnerName), Is.True);
            yield return Wait(() => TeamForgeTransformSyncService.TrackedObject == target, 15,
                "The original owner becomes the explicitly selected lock target");
            Assert.That(TeamForgeTransformSyncService.RequestSelectedLock(), Is.True);
            yield return Wait(OwnsSelectedLock, 15, "Fresh original owner lease for explicit Hierarchy recovery");

            WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
            { phase = "durable-hierarchy-before", sceneId = sceneId, objectId = objectId }));
            var readyPath = Path.Combine(fixtureRoot, "durable-hierarchy-ready.json");
            yield return Wait(() => File.Exists(readyPath), 30, "Node observes the confirmed name before explicit review");
            var before = JsonUtility.FromJson<DurableHierarchyResult>(File.ReadAllText(readyPath));
            Assert.That(before.name, Is.EqualTo(confirmedName));
            Assert.That(before.sourceSha, Is.EqualTo(_sourceSha));
            Assert.That(before.authorityEpoch, Is.EqualTo(restart.newEpoch));
            Assert.That(before.objectId, Is.EqualTo(objectId));
            Assert.That(before.hierarchyRevision, Is.EqualTo(revision));

            var renameCount = appliedRenames.Count;
            Assert.That(TeamForgeHierarchySyncService.ResubmitRecoveryRename(archived.Key, revision, out error), Is.True, error);
            yield return Wait(() => appliedRenames.Count == renameCount + 1 && target.name == RecoveredOwnerName &&
                !TeamForgeHierarchySyncService.RecoveryRenameRows().Any(row => row.objectId == objectId),
                20, "Reviewed Hierarchy rename commits and applies to the same native owner");
            var committed = appliedRenames[renameCount];
            Assert.That(committed.objectId, Is.EqualTo(objectId));
            Assert.That(committed.sceneId, Is.EqualTo(sceneId));
            Assert.That(committed.serverRevision, Is.GreaterThan(before.serverRevision));
            Assert.That(committed.changedObjects, Has.Length.EqualTo(1));
            Assert.That(committed.changedObjects[0].name, Is.EqualTo(RecoveredOwnerName));

            var resultPath = Path.Combine(fixtureRoot, "durable-hierarchy-result.json");
            yield return Wait(() => File.Exists(resultPath), 30, "Node verifies the reviewed rename broadcast and shared snapshot");
            var result = JsonUtility.FromJson<DurableHierarchyResult>(File.ReadAllText(resultPath));
            Assert.That(result.durableHierarchyVerified, Is.True);
            Assert.That(result.sourceSha, Is.EqualTo(_sourceSha));
            Assert.That(result.authorityEpoch, Is.EqualTo(restart.newEpoch));
            Assert.That(result.durableSessionId, Is.EqualTo(restart.durableSessionId));
            Assert.That(result.objectId, Is.EqualTo(objectId));
            Assert.That(result.name, Is.EqualTo(RecoveredOwnerName));
            Assert.That(result.operationId, Is.EqualTo(committed.operationId));
            Assert.That(result.serverRevision, Is.EqualTo(committed.serverRevision));
            _durableHierarchyVerified = true;
        }

        private IEnumerator ExerciseReviewedReparent(string sceneId, string childId, string parentId, GameObject child,
            GameObject parent, DurableRestartResult restart, string fixtureRoot, List<HierarchyAppliedMessage> appliedReparents)
        {
            var archived = TeamForgeHierarchySyncService.RecoveryReparentRows().Single(
                row => row.sceneId == sceneId && row.objectId == childId);
            Assert.That(archived.desired.parentObjectId, Is.EqualTo(parentId));
            Assert.That(archived.desired.pose.LocalPosition, Is.EqualTo(RecoveredChildPosition));
            Assert.That(TeamForgeHierarchySyncService.RestoreSharedRecoveryPlacement(archived.Key, out var error), Is.True, error);
            Assert.That(child.transform.parent, Is.Null);
            var confirmedPosition = child.transform.localPosition;
            var parentPosition = parent.transform.localPosition;
            Assert.That(TeamForgeHierarchySyncService.SelectRecoveryReparentTarget(archived.Key, out error), Is.True, error);
            yield return Wait(() => TeamForgeTransformSyncService.TrackedObject == child, 15,
                "The recovered placement target becomes the selected lock target");
            Assert.That(TeamForgeTransformSyncService.RequestSelectedLock(), Is.True);
            yield return Wait(OwnsSelectedLock, 15, "Fresh child lease for explicit placement recovery");

            WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
            { phase = "durable-reparent-before", sceneId = sceneId, objectId = childId }));
            var readyPath = Path.Combine(fixtureRoot, "durable-reparent-ready.json");
            yield return Wait(() => File.Exists(readyPath), 30, "Node observes the confirmed root before review");
            var before = JsonUtility.FromJson<DurableReparentResult>(File.ReadAllText(readyPath));
            Assert.That(before.sourceSha, Is.EqualTo(_sourceSha));
            Assert.That(before.authorityEpoch, Is.EqualTo(restart.newEpoch));
            Assert.That(before.durableSessionId, Is.EqualTo(restart.durableSessionId));
            Assert.That(before.objectId, Is.EqualTo(childId));
            Assert.That(before.parentObjectId, Is.Empty);
            Assert.That(before.localPosition, Is.EqualTo(confirmedPosition));
            Assert.That(TeamForgeHierarchySyncService.TryRecoveryReparentShared(archived.Key, out var shared,
                out var reviewedSessionRevision, out var reviewedTransformRevision), Is.True);
            Assert.That(shared.ParentObjectId, Is.Empty);
            Assert.That(shared.HierarchyRevision, Is.EqualTo(before.hierarchyRevision));
            Assert.That(reviewedSessionRevision, Is.EqualTo(before.serverRevision));
            Assert.That(reviewedTransformRevision, Is.EqualTo(before.transformRevision));

            var appliedBefore = appliedReparents.Count;
            Assert.That(TeamForgeHierarchySyncService.ResubmitRecoveryReparent(archived.Key,
                reviewedSessionRevision, shared.HierarchyRevision, reviewedTransformRevision, out error), Is.True, error);
            yield return Wait(() => appliedReparents.Count == appliedBefore + 1 && child.transform.parent == parent.transform &&
                child.transform.localPosition == RecoveredChildPosition &&
                !TeamForgeHierarchySyncService.RecoveryReparentRows().Any(row => row.objectId == childId),
                25, "Reviewed placement commits to the same native child and exact parent");
            var committed = appliedReparents[appliedBefore];
            var accepted = committed.changedObjects.Single(row => row.objectId == childId);
            Assert.That(accepted.parentObjectId, Is.EqualTo(parentId));
            Assert.That(accepted.siblingIndex, Is.Zero);
            Assert.That(parent.transform.localPosition, Is.EqualTo(parentPosition), "The parent pose survives the child move.");
            var resultPath = Path.Combine(fixtureRoot, "durable-reparent-result.json");
            yield return Wait(() => File.Exists(resultPath), 30, "Node checks the placement broadcast and a fresh snapshot");
            var result = JsonUtility.FromJson<DurableReparentResult>(File.ReadAllText(resultPath));
            Assert.That(result.durableReparentVerified, Is.True);
            Assert.That(result.sourceSha, Is.EqualTo(_sourceSha));
            Assert.That(result.authorityEpoch, Is.EqualTo(restart.newEpoch));
            Assert.That(result.durableSessionId, Is.EqualTo(restart.durableSessionId));
            Assert.That(result.objectId, Is.EqualTo(childId));
            Assert.That(result.parentObjectId, Is.EqualTo(parentId));
            Assert.That(result.localPosition, Is.EqualTo(RecoveredChildPosition));
            Assert.That(result.operationId, Is.EqualTo(committed.operationId));
            Assert.That(result.serverRevision, Is.EqualTo(committed.serverRevision));
            _durableReparentVerified = true;

            // Return the Sphere to the Scene root through the normal live
            // operation so both existing primitive deletion checks still run.
            child.transform.SetParent(null, false);
            child.transform.localPosition = confirmedPosition;
            child.transform.SetAsLastSibling();
            EditorSceneManager.MarkSceneDirty(child.scene);
            yield return Wait(() => appliedReparents.Count == appliedBefore + 2 &&
                !TeamForgeHierarchySyncService.HasPendingOperation, 20, "Normal live reparent restores the Sphere to the root");
            Assert.That(appliedReparents[appliedBefore + 1].changedObjects.Single(row => row.objectId == childId).parentObjectId,
                Is.Empty);
        }

        private IEnumerator ExerciseReviewedSibling(Scene scene, string sceneId, string ownerId, string cubeId,
            string sphereId, GameObject owner, DurableRestartResult restart, string fixtureRoot,
            List<HierarchyAppliedMessage> appliedPlacements)
        {
            var sharedOrder = new[] { ownerId, cubeId, sphereId };
            var draftOrder = new[] { cubeId, sphereId, ownerId };
            CollectionAssert.AreEqual(sharedOrder, RootIds(scene));
            Selection.activeGameObject = owner;
            yield return Wait(OwnsSelectedLock, 15, "Owner lease before the interrupted sibling order change");
            var committedCount = appliedPlacements.Count;
            owner.transform.SetAsLastSibling();
            EditorSceneManager.MarkSceneDirty(scene);
            var scenePath = scene.path;
            Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
            TeamForgeConnectionService.Disconnect();
            yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                15, "Disconnect before the native sibling order reaches the Coordinator");
            Assert.That(appliedPlacements, Has.Count.EqualTo(committedCount));
            var archived = TeamForgeHierarchySyncService.RecoverySiblingRows().Single(
                row => row.sceneId == sceneId && row.objectId == ownerId);
            Assert.That(archived.needsReview, Is.True);
            var archivePath = Path.Combine(Directory.GetCurrentDirectory(), "Library", "TeamForge", "HierarchySiblingRecovery-v1.json");
            var diskArchive = new TeamForgeHierarchySiblingRecoveryStore(archivePath);
            Assert.That(diskArchive.Load(out var error), Is.True, error);
            Assert.That(diskArchive.TryGet(archived.Key, out var onDisk), Is.True);
            Assert.That(onDisk.parentObjectId, Is.Empty);
            CollectionAssert.AreEqual(sharedOrder, onDisk.beforeOrder.Select(member => member.objectId));
            CollectionAssert.AreEqual(draftOrder, onDisk.desiredOrder.Select(member => member.objectId));
            using (TeamForgeTransformSyncService.SuppressSelectionLock()) Selection.activeObject = null;
            scene = ReopenWithoutBase(scenePath);
            CollectionAssert.AreEqual(draftOrder, RootIds(scene), "The local Scene retained the native draft order.");
            TeamForgeConnectionService.Connect();
            yield return Wait(ConnectionReady, 30, "Rejoin the same durable Session with a pending sibling order");
            Assert.That(TeamForgeConnectionService.AuthorityEpoch, Is.EqualTo(restart.newEpoch));
            Assert.That(TeamForgeConnectionService.DurableSessionId, Is.EqualTo(restart.durableSessionId));
            Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out error), Is.True, error);
            yield return Wait(() => CatalogReady(3), 30, "Rejoin the same Collider catalog before reviewing sibling order");
            CollectionAssert.AreEqual(sharedOrder, RootIds(scene), "The archived order must await explicit review.");
            Assert.That(appliedPlacements, Has.Count.EqualTo(committedCount));
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(ownerId, out owner), Is.True);
            var nativePoses = scene.GetRootGameObjects().ToDictionary(
                target => target, target => target.transform.localToWorldMatrix);
            Assert.That(TeamForgeHierarchySyncService.TryRecoverySiblingShared(archived.Key, out var shared, out var reviewRevision), Is.True);
            Assert.That(shared.SiblingIndex, Is.Zero);
            Assert.That(TeamForgeHierarchySyncService.RestoreSharedRecoverySiblingOrder(archived.Key, out error), Is.True, error);
            Assert.That(TeamForgeHierarchySyncService.SelectRecoverySiblingTarget(archived.Key, out error), Is.True, error);
            yield return Wait(() => TeamForgeTransformSyncService.TrackedObject == owner, 15, "Select the exact saved owner");
            Assert.That(TeamForgeHierarchySyncService.RequestRecoverySiblingLock(archived.Key, out error), Is.True, error);
            yield return Wait(OwnsSelectedLock, 15, "New owner lease for the reviewed sibling order");

            WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
            { phase = "durable-sibling-before", sceneId = sceneId, objectId = ownerId }));
            var readyPath = Path.Combine(fixtureRoot, "durable-sibling-ready.json");
            yield return Wait(() => File.Exists(readyPath), 30, "Independent Node peer confirms the original order");
            var before = JsonUtility.FromJson<DurableSiblingResult>(File.ReadAllText(readyPath));
            Assert.That(before.sourceSha, Is.EqualTo(_sourceSha));
            Assert.That(before.authorityEpoch, Is.EqualTo(restart.newEpoch));
            Assert.That(before.durableSessionId, Is.EqualTo(restart.durableSessionId));
            Assert.That(before.objectId, Is.EqualTo(ownerId));
            Assert.That(before.serverRevision, Is.EqualTo(reviewRevision));
            Assert.That(before.hierarchyRevision, Is.EqualTo(shared.HierarchyRevision));
            CollectionAssert.AreEqual(sharedOrder, before.order);
            Assert.That(TeamForgeHierarchySyncService.ResubmitRecoverySibling(archived.Key,
                before.serverRevision - 1, before.hierarchyRevision, out _), Is.False);
            Assert.That(TeamForgeHierarchySyncService.RecoverySiblingRows().Any(row => row.Key == archived.Key), Is.True);
            Assert.That(TeamForgeHierarchySyncService.ResubmitRecoverySibling(archived.Key,
                before.serverRevision, before.hierarchyRevision, out error), Is.True, error);
            yield return Wait(() => appliedPlacements.Count == committedCount + 1 && RootIds(scene).SequenceEqual(draftOrder) &&
                !TeamForgeHierarchySyncService.RecoverySiblingRows().Any(row => row.Key == archived.Key),
                20, "A single reviewed sibling move applies to the exact native root group");
            var committed = appliedPlacements[committedCount];
            Assert.That(committed.kind, Is.EqualTo("reorder_sibling"));
            Assert.That(committed.objectId, Is.EqualTo(ownerId));
            Assert.That(committed.serverRevision, Is.EqualTo(before.serverRevision + 1));
            foreach (var entry in nativePoses)
                Assert.That(entry.Key.transform.localToWorldMatrix, Is.EqualTo(entry.Value));
            var resultPath = Path.Combine(fixtureRoot, "durable-sibling-result.json");
            yield return Wait(() => File.Exists(resultPath), 30, "Node independently verifies the reviewed order and retained poses");
            var result = JsonUtility.FromJson<DurableSiblingResult>(File.ReadAllText(resultPath));
            Assert.That(result.durableSiblingVerified, Is.True);
            Assert.That(result.transformUnchanged, Is.True);
            Assert.That(result.sourceSha, Is.EqualTo(_sourceSha));
            Assert.That(result.authorityEpoch, Is.EqualTo(restart.newEpoch));
            Assert.That(result.durableSessionId, Is.EqualTo(restart.durableSessionId));
            Assert.That(result.operationId, Is.EqualTo(committed.operationId));
            Assert.That(result.serverRevision, Is.EqualTo(committed.serverRevision));
            CollectionAssert.AreEqual(draftOrder, result.order);
            yield return ExerciseConcurrentSiblingDelete(scene, sceneId, cubeId, draftOrder, restart, fixtureRoot, appliedPlacements);
            _durableSiblingVerified = true;
        }

        private IEnumerator ExerciseConcurrentSiblingDelete(Scene scene, string sceneId, string movedId, string[] sharedOrder,
            DurableRestartResult restart, string fixtureRoot, List<HierarchyAppliedMessage> appliedPlacements)
        {
            WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
            { phase = "durable-sibling-concurrent-arm", sceneId = sceneId, objectId = movedId }));
            var readyPath = Path.Combine(fixtureRoot, "durable-sibling-concurrent-ready.json");
            yield return Wait(() => File.Exists(readyPath), 30, "Node creates an ordinary last root and locks the first root");
            var before = JsonUtility.FromJson<DurableSiblingConcurrentResult>(File.ReadAllText(readyPath));
            Assert.That(before.movedObjectId, Is.EqualTo(movedId));
            yield return Wait(() => RootIds(scene).SequenceEqual(before.beforeOrder) &&
                TeamForgeAuthorityView.Current.Locks.TryGet(sceneId, movedId, out var lease) &&
                lease.ownerConnectionId != TeamForgeConnectionService.ConnectionId, 20, "Observe the exact root group and foreign mover lease");
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(movedId, out var mover), Is.True);
            CollectionAssert.AreEqual(sharedOrder.Concat(new[] { before.deletedObjectId }), RootIds(scene));
            var committedCount = appliedPlacements.Count;
            mover.transform.SetAsLastSibling();
            CollectionAssert.AreEqual(before.draftOrder, RootIds(scene));
            // The peer reconnects to check its deletion, which lets go of the
            // root it has selected. The move would then be shared.
            yield return Wait(() => RootIds(scene).SequenceEqual(before.beforeOrder), 10, "The selected root goes back to its shared place");
            WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
            { phase = "durable-sibling-concurrent-delete", sceneId = sceneId, objectId = before.deletedObjectId }));
            var resultPath = Path.Combine(fixtureRoot, "durable-sibling-concurrent-result.json");
            yield return Wait(() => File.Exists(resultPath) && RootIds(scene).SequenceEqual(sharedOrder) &&
                TeamForgeHierarchySyncService.SnapshotReady, 30, "Apply Node's deletion after the restored root order");
            Assert.That(appliedPlacements, Has.Count.EqualTo(committedCount));
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(before.deletedObjectId, out _), Is.False);
            Assert.That(TeamForgeHierarchySyncService.RecoverySiblingRows().Any(row => row.sceneId == sceneId && row.objectId == movedId), Is.False,
                "A move that a teammate's selection blocks leaves nothing to review.");
            var result = JsonUtility.FromJson<DurableSiblingConcurrentResult>(File.ReadAllText(resultPath));
            Assert.That(result.sourceSha, Is.EqualTo(_sourceSha));
            Assert.That(result.authorityEpoch, Is.EqualTo(restart.newEpoch));
            Assert.That(result.durableSessionId, Is.EqualTo(restart.durableSessionId));
            Assert.That(result.serverRevision, Is.EqualTo(before.serverRevision + 1));
            CollectionAssert.AreEqual(sharedOrder, result.finalOrder);
        }

        private IEnumerator ExerciseRecoveredPrimitiveDelete(Scene scene, string sceneId, GameObject cube, string cubeId,
            string colliderId, DurableRestartResult restart, string fixtureRoot)
        {
            var scenePath = scene.path;
            Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
            TeamForgeConnectionService.Disconnect();
            yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                15, "Disconnect before recording a primitive deletion");
            using (TeamForgeTransformSyncService.SuppressSelectionLock()) Selection.activeGameObject = cube;
            var localChild = new GameObject("Local work outside the shared deletion");
            localChild.transform.SetParent(cube.transform, false);
            Assert.That(TeamForgeHierarchySyncService.DeleteSelectedSharedPrimitive(out _), Is.False);
            Assert.That(localChild.transform.parent, Is.EqualTo(cube.transform));
            UnityEngine.Object.DestroyImmediate(localChild);
            Assert.That(TeamForgeHierarchySyncService.DeleteSelectedSharedPrimitive(out var error), Is.True, error);
            Assert.That(TeamForgeHierarchySyncService.DeleteSelectedSharedPrimitive(out _), Is.False);
            Assert.That(cube.GetComponent<BoxCollider>(), Is.Not.Null);
            var archive = TeamForgeHierarchySyncService.RecoveryPrimitiveDeletes().Single(row => row.sceneId == sceneId && row.objectId == cubeId);
            var path = Path.Combine(Directory.GetCurrentDirectory(), "Library", "TeamForge", "PrimitiveDeleteRecovery-v1.json");
            var disk = new TeamForgePrimitiveDeleteRecoveryStore(path);
            Assert.That(disk.Load(out error), Is.True, error);
            Assert.That(disk.TryGet(archive.Key, out var saved), Is.True);
            Assert.That(saved.createdRevision, Is.EqualTo(archive.createdRevision));
            Assert.That(saved.CanDiscard, Is.True, "An offline draft can still be discarded before submission.");
            Assert.That(saved.scope.durableSessionId, Is.EqualTo(restart.durableSessionId));
            Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(cube, out var savedNativeId), Is.True);
            Assert.That(saved.savedObjectId, Is.EqualTo(savedNativeId));
            Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);

            using (TeamForgeTransformSyncService.SuppressSelectionLock()) Selection.activeObject = null;
            ReopenWithoutBase(scenePath);
            TeamForgeConnectionService.Connect();
            yield return Wait(ConnectionReady, 30, "Reconnect with an offline deletion preserved");
            Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out error), Is.True, error);
            yield return Wait(() => CatalogReady(3), 25, "Rejoin Collider collaboration before reviewing the deletion");
            cube = ResolvePrimitiveOwner(FindRow(colliderId));
            Assert.That(cube.GetComponent<BoxCollider>(), Is.Not.Null, "A preserved deletion must await review.");
            Assert.That(TeamForgeHierarchySyncService.TryRecoveryPrimitiveDeleteShared(archive.Key, out var shared, out var revision, out error), Is.True, error);
            Assert.That(shared.CreatedRevision, Is.EqualTo(archive.createdRevision));
            Assert.That(TeamForgeHierarchySyncService.SelectRecoveryPrimitiveDelete(archive.Key, out error), Is.True, error);
            yield return Wait(() => TeamForgeTransformSyncService.TrackedObject == cube, 15, "Select the exact preserved primitive");
            Assert.That(TeamForgeHierarchySyncService.RequestRecoveryPrimitiveDeleteLock(archive.Key, out error), Is.True, error);
            yield return Wait(OwnsSelectedLock, 15, "Acquire the new connection's primitive deletion lock");
            Assert.That(TeamForgeHierarchySyncService.ResubmitRecoveryPrimitiveDelete(archive.Key, revision - 1, out _), Is.False);

            WriteAtomic(Path.Combine(fixtureRoot, "phase.json"), JsonUtility.ToJson(new FixturePhase
            { phase = "durable-delete-before", sceneId = sceneId, objectId = cubeId, componentId = colliderId }));
            var beforePath = Path.Combine(fixtureRoot, "durable-delete-before.json");
            yield return Wait(() => File.Exists(beforePath), 25, "Independent peer observes the exact undeleted object and arms receipt loss");
            var before = JsonUtility.FromJson<DurableDeleteResult>(File.ReadAllText(beforePath));
            Assert.That(before.objectId, Is.EqualTo(cubeId));
            Assert.That(before.createdRevision, Is.EqualTo(archive.createdRevision));
            Assert.That(before.serverRevision, Is.EqualTo(revision));
            Assert.That(TeamForgeHierarchySyncService.ResubmitRecoveryPrimitiveDelete(archive.Key, revision, out error), Is.True, error);
            Assert.That(cube, Is.Not.Null, "The native primitive remains until authority acts.");
            var heldPath = Path.Combine(fixtureRoot, "durable-delete-held.json");
            var resultPath = Path.Combine(fixtureRoot, "durable-delete-result.json");
            yield return Wait(() => File.Exists(heldPath) && File.Exists(resultPath), 25, "Node verifies the committed deletion while the Editor receipts are held");
            var held = JsonUtility.FromJson<DurableDeleteResult>(File.ReadAllText(heldPath));
            var result = JsonUtility.FromJson<DurableDeleteResult>(File.ReadAllText(resultPath));
            Assert.That(result.sourceSha, Is.EqualTo(_sourceSha));
            Assert.That(result.authorityEpoch, Is.EqualTo(restart.newEpoch));
            Assert.That(result.durableSessionId, Is.EqualTo(restart.durableSessionId));
            Assert.That(held.operationId, Is.EqualTo(result.operationId));
            Assert.That(result.serverRevision, Is.EqualTo(revision + 1));
            Assert.That(held.serverRevision, Is.EqualTo(result.serverRevision));
            Assert.That(result.hierarchyTombstone && result.colliderTombstone, Is.True);
            Assert.That(cube.GetComponent<BoxCollider>(), Is.Not.Null);
            Assert.That(TeamForgeHierarchySyncService.RecoveryPrimitiveDeletes().Any(row => row.Key == archive.Key), Is.True);

            TeamForgeConnectionService.Disconnect();
            yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                15, "Disconnect without receiving the committed deletion");
            Assert.That(disk.Load(out error), Is.True, error);
            Assert.That(disk.TryGet(archive.Key, out var submitted), Is.True);
            Assert.That(submitted.CanDiscard, Is.False, "Submit must persist the recovery guard before sending.");
            Assert.That(TeamForgeHierarchySyncService.DiscardRecoveryPrimitiveDelete(archive.Key, out error), Is.False);
            Assert.That(error, Does.Contain("may already have been submitted"));

            // The disk row describes the submitted native identities and values. An old
            // inbox row is still readable but cannot approve a destructive reconciliation.
            Assert.That(TeamForgeHierarchySyncService.MatchesReviewedColliders(saved, cube, out error), Is.True, error);
            var legacy = saved.Copy();
            legacy.colliderDigest = null;
            Assert.That(TeamForgeHierarchySyncService.MatchesReviewedColliders(legacy, cube, out _), Is.False);
            var originalBox = cube.GetComponent<BoxCollider>();
            var originalSize = originalBox.size;
            originalBox.size = originalSize + Vector3.one;
            Assert.That(TeamForgeHierarchySyncService.MatchesReviewedColliders(saved, cube, out _), Is.False);
            originalBox.size = originalSize;

            // Even a replacement with the exact same serialized properties has a different native identity.
            var originalEntityId = originalBox.GetEntityId();
            var originalCenter = originalBox.center;
            var originalTrigger = originalBox.isTrigger;
            UnityEngine.Object.DestroyImmediate(originalBox);
            var replacementBox = cube.AddComponent<BoxCollider>();
            replacementBox.size = originalSize;
            replacementBox.center = originalCenter;
            replacementBox.isTrigger = originalTrigger;
            Assert.That(replacementBox.GetEntityId(), Is.Not.EqualTo(originalEntityId));
            Assert.That(TeamForgeHierarchySyncService.MatchesReviewedColliders(saved, cube, out _), Is.False);
            // Discard only these unsaved edits to the disposable fixture by reopening the saved Scene.
            ReopenWithoutBase(scenePath);
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(cubeId, out cube), Is.True);
            Assert.That(TeamForgeHierarchySyncService.MatchesReviewedColliders(saved, cube, out error), Is.True, error);

            foreach (var localType in new[] { typeof(AudioSource), typeof(BoxCollider) })
            {
                var localWork = cube.AddComponent(localType);
                Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), scenePath), Is.True);
                var localId = GlobalObjectId.GetGlobalObjectIdSlow(localWork);
                using (TeamForgeTransformSyncService.SuppressSelectionLock()) Selection.activeObject = null;
                ReopenWithoutBase(scenePath);
                if (localType == typeof(BoxCollider))
                {
                    Assert.That(TeamForgeConnectionService.PrimitiveTemplateSyncAvailable, Is.False);
                    var apply = typeof(TeamForgeHierarchySyncService).GetMethod("TryApplyAuthoritativeTombstones",
                        BindingFlags.Static | BindingFlags.NonPublic);
                    Assert.That(apply, Is.Not.Null);
                    var tombstone = new TeamForgeHierarchyTombstoneRecord
                    { sceneId = sceneId, objectId = cubeId, deletedRevision = result.serverRevision };
                    var arguments = new object[] { new[] { tombstone }, null };
                    Assert.That(apply.Invoke(null, arguments), Is.EqualTo(false),
                        "A retained deletion must preserve the added Collider even when M3 is unavailable.");
                    Assert.That(arguments[1], Does.Contain("durable Session for this preserved deletion could not be verified"));
                    Assert.That(GlobalObjectId.GlobalObjectIdentifierToObjectSlow(localId), Is.Not.Null);
                }
                TeamForgeConnectionService.Connect();
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Connected &&
                    TeamForgeHierarchySyncService.Status.Contains("snapshot rejected"), 30,
                    "The reconnect tombstone must preserve the local " + localType.Name + " added after submission");
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(cubeId, out cube), Is.True);
                localWork = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(localId) as Component;
                Assert.That(localWork, Is.Not.Null);
                Assert.That(localWork.gameObject, Is.SameAs(cube));
                Assert.That(TeamForgeHierarchySyncService.RecoveryPrimitiveDeletes().Any(row => row.Key == archive.Key), Is.True);
                TeamForgeConnectionService.Disconnect();
                yield return Wait(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected,
                    15, "Disconnect before moving the test's local-only work out of the shared primitive");
                UnityEngine.Object.DestroyImmediate(localWork);
                Assert.That(EditorSceneManager.SaveScene(SceneManager.GetActiveScene(), scenePath), Is.True);
            }
            TeamForgeConnectionService.Connect();
            yield return Wait(ConnectionReady, 30, "Reconnect after lost deletion receipt");
            Assert.That(TeamForgeColliderSyncService.JoinActiveScene(out error), Is.True, error);
            yield return Wait(() => CatalogReady(2) && FindRow(colliderId) == null &&
                !TeamForgeObjectIdentity.TryResolveGameObject(cubeId, out _) &&
                !TeamForgeHierarchySyncService.RecoveryPrimitiveDeletes().Any(row => row.Key == archive.Key), 25,
                "Reconcile the committed native and Collider tombstones and retire the review entry");
            Assert.That(TeamForgeAuthorityView.Current.SessionRevision, Is.EqualTo(result.serverRevision));
            _durableDeleteVerified = true;
        }

        private static string[] RootIds(Scene scene) => scene.GetRootGameObjects()
            .OrderBy(target => target.transform.GetSiblingIndex())
            .Select(target => TeamForgeHierarchyIdentityRegistry.TryGetKnownId(target, out var id) ? id : string.Empty)
            .ToArray();

        private static TeamForgeColliderComponentCatalogRow NewlyCreatedPrimitive(HashSet<string> previous, string type)
        {
            TeamForgeColliderComponentCatalogRow found = null;
            foreach (var row in TeamForgeColliderSyncService.CatalogRows())
            {
                if (previous.Contains(row.componentId)) continue;
                Assert.That(found, Is.Null, "A primitive template must admit exactly one Collider.");
                Assert.That(row.typeName, Is.EqualTo(type));
                Assert.That(TeamForgeHierarchyIdentityRegistry.IsLogicalId(row.objectId), Is.True);
                Assert.That(TeamForgeColliderComponentCatalogRow.IsLogicalComponentId(row.componentId), Is.True);
                found = row;
            }
            Assert.That(found, Is.Not.Null);
            return found;
        }

        private static GameObject ResolvePrimitiveOwner(TeamForgeColliderComponentCatalogRow row)
        {
            Assert.That(row, Is.Not.Null);
            Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(row.objectId, out var owner), Is.True);
            Assert.That(TeamForgeObjectIdentity.TryGetCollaborativeObjectId(owner, out var id), Is.True);
            Assert.That(id, Is.EqualTo(row.objectId));
            return owner;
        }

        private static void AssertPrimitive(GameObject owner, TeamForgeColliderComponentCatalogRow row, string meshName)
        {
            var filter = owner.GetComponent<MeshFilter>();
            var renderer = owner.GetComponent<MeshRenderer>();
            Assert.That(filter, Is.Not.Null, "A shared primitive must contain a real MeshFilter.");
            Assert.That(filter.sharedMesh, Is.Not.Null);
            Assert.That(filter.sharedMesh.vertexCount, Is.GreaterThan(0));
            var builtinMeshPath = meshName == "Cube" ? "Cube.fbx" : "New-Sphere.fbx";
            Assert.That(filter.sharedMesh, Is.EqualTo(Resources.GetBuiltinResource<Mesh>(builtinMeshPath)),
                "The primitive must reference the concrete built-in mesh.");
            Assert.That(renderer, Is.Not.Null, "A shared primitive must contain a real MeshRenderer.");
            Assert.That(renderer.enabled, Is.True);
            Assert.That(renderer.sharedMaterial, Is.Not.Null);
            Assert.That(renderer.sharedMaterial.shader, Is.Not.Null);
            Assert.That(owner.GetComponents<Collider>(), Has.Length.EqualTo(1));
            Assert.That(Resolve<Collider>(row).gameObject, Is.SameAs(owner));
            if (meshName == "Cube") Assert.That(owner.GetComponent<BoxCollider>(), Is.Not.Null);
            else Assert.That(owner.GetComponent<SphereCollider>(), Is.Not.Null);
        }

        private static bool HasTransformCommit(List<string> frames, string objectId, Vector3 position, Vector3 scale)
        {
            foreach (var json in frames)
            {
                var committed = JsonUtility.FromJson<PrimitiveTransformCommit>(json);
                if (committed != null && committed.objectId == objectId &&
                    committed.localPosition == position && committed.localScale == scale) return true;
            }
            return false;
        }

        private static TeamForgeColliderProperty FindRecovery(string componentId, string propertyPath)
        {
            foreach (var row in TeamForgeColliderSyncService.RecoveryRows())
                if (row.ComponentId == componentId && row.Path == propertyPath) return row;
            return null;
        }

        // As one saved by an older TeamForge: with what TeamForge writes down
        // beside a saved Scene, it is merged at once, which has tests of its
        // own. Without it, everything unconfirmed waits in Session Recovery.
        private static Scene ReopenWithoutBase(string scenePath)
        {
            File.Delete("Library/TeamForge/saved-scenes/" + AssetDatabase.AssetPathToGUID(scenePath) + ".json");
            return EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
        }

        private static TeamForgeTransformRecoveryRow FindTransformRecovery(string sceneId, string objectId)
        {
            foreach (var row in TeamForgeTransformSyncService.RecoveryRows())
                if (row.sceneId == sceneId && row.objectId == objectId) return row;
            return null;
        }

        private static int CountSceneObjects(Scene scene)
        {
            var count = 0;
            foreach (var root in scene.GetRootGameObjects())
                count += root.GetComponentsInChildren<Transform>(true).Length;
            return count;
        }

        private static void WriteFixtureRequest(string root, string scenePath,
            TeamForgeWp6SceneInventory.Snapshot inventory, TeamForgeWp6ComponentIdentity.Record initial,
            GameObject owner, bool primitiveEnabled, bool durableEnabled, bool durableTransformEnabled,
            bool durableHierarchyEnabled, bool durableReparentEnabled, bool durableSiblingEnabled)
        {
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
            var json = JsonUtility.ToJson(new FixtureRequest
            {
                scenePath = scenePath, sceneId = inventory.SceneId,
                objectId = initial.ObjectId, unityVersion = Application.unityVersion,
                ownerName = owner.name, localPosition = owner.transform.localPosition,
                localRotation = owner.transform.localRotation, localScale = owner.transform.localScale,
                primitiveEnabled = primitiveEnabled,
                durableEnabled = durableEnabled,
                durableTransformEnabled = durableTransformEnabled,
                durableHierarchyEnabled = durableHierarchyEnabled,
                durableReparentEnabled = durableReparentEnabled,
                durableSiblingEnabled = durableSiblingEnabled,
            });
            json = json.Substring(0, json.Length - 1) + ",\"components\":[" + identities +
                "],\"properties\":[" + properties + "]}";
            WriteAtomic(Path.Combine(root, "request.json"), json);
        }

        private static HashSet<string> CatalogIds()
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in TeamForgeColliderSyncService.CatalogRows()) ids.Add(row.componentId);
            return ids;
        }

        private static TeamForgeColliderComponentCatalogRow NewlyAdded(HashSet<string> previous, string type, string owner)
        {
            TeamForgeColliderComponentCatalogRow found = null;
            foreach (var row in TeamForgeColliderSyncService.CatalogRows())
            {
                if (previous.Contains(row.componentId)) continue;
                Assert.That(found, Is.Null, "Exactly one catalog entry must be added per accepted operation.");
                Assert.That(row.typeName, Is.EqualTo(type));
                Assert.That(row.objectId, Is.EqualTo(owner));
                Assert.That(TeamForgeColliderComponentCatalogRow.IsLogicalComponentId(row.componentId), Is.True);
                found = row;
            }
            Assert.That(found, Is.Not.Null);
            return found;
        }

        private static TeamForgeColliderComponentCatalogRow FindRow(string componentId)
        {
            foreach (var row in TeamForgeColliderSyncService.CatalogRows())
                if (row.componentId == componentId) return row;
            return null;
        }

        private static T Resolve<T>(TeamForgeColliderComponentCatalogRow row) where T : Component
        {
            Assert.That(row, Is.Not.Null, "The expected canonical Component must be in the current catalog.");
            Assert.That(TeamForgeColliderComponentBindings.TryResolve(row.sceneId, row.objectId,
                row.componentId, row.typeName, out var component, out var error), Is.True, error);
            var target = component as T;
            Assert.That(target, Is.Not.Null, "The logical Component must resolve to the exact allowlisted native type.");
            return target;
        }

        private static bool IsTypedAxis(TeamForgeColliderProperty property,
            TeamForgeColliderComponentCatalogRow row, int axis) =>
            property.SceneId == row.sceneId && property.ObjectId == row.objectId &&
            property.ComponentId == row.componentId && property.TypeName == CapsuleType &&
            property.Path == "m_Direction" && property.Kind == "int32" && property.Number == axis;

        private static void ConfigureFixtureEditor(FixtureReady ready, string descriptorPath, TeamForgeConnectionSettings settings)
        {
            Assert.That(TeamForgeProjectValidation.TryValidateDescriptor(ready.descriptor, out var error), Is.True, error);
            File.WriteAllText(descriptorPath, JsonUtility.ToJson(ready.descriptor), new UTF8Encoding(false));
            TeamForgeProjectService.ReloadDescriptor();
            settings.ServerAddress = ready.serverAddress; settings.RealtimePath = "ws";
            settings.UserId = "ci-m2-unity"; settings.UserName = "CI M2 Unity";
            settings.UserColorHtml = "#E57373"; settings.ProjectId = ready.projectId;
            settings.SessionId = ready.sessionId; settings.AuthenticationToken = string.Empty;
            settings.AutoReconnect = false; settings.ConnectionTimeoutSeconds = 10;
            settings.ResumeAfterAssemblyReload = false; settings.LogLevel = TeamForgeLogLevel.Info;
            settings.SaveSettings();
        }

        private static bool CatalogReady(int count) => TeamForgeColliderSyncService.Ready &&
            !TeamForgeColliderSyncService.Pending && TeamForgeColliderSyncService.CatalogRows().Count == count;

        private bool ConnectionReady() => TeamForgeConnectionService.State == TeamForgeConnectionState.Connected &&
            TeamForgeConnectionService.ComponentPropertySyncAvailable && TeamForgeConnectionService.ComponentStructureSyncAvailable &&
            (!_primitiveEnabled || TeamForgeConnectionService.PrimitiveTemplateSyncAvailable) &&
            (!_durableEnabled || TeamForgeConnectionService.DurableSessionRecoveryAvailable) &&
            (!_durableHierarchyEnabled || TeamForgeConnectionService.HierarchyRenameRecoveryAvailable) &&
            (!_durableReparentEnabled || TeamForgeConnectionService.HierarchyReparentRecoveryAvailable) &&
            (!_durableSiblingEnabled || TeamForgeConnectionService.HierarchySiblingRecoveryAvailable) &&
            TeamForgeProjectService.RegistrySnapshotReceived && TeamForgeHierarchySyncService.SnapshotReady;

        private static bool OwnsSelectedLock()
        {
            var selected = Selection.activeGameObject;
            return selected != null &&
                TeamForgeObjectIdentity.TryGetCollaborativeObjectId(selected, out var objectId) &&
                TeamForgeTransformSyncService.TryGetSelectedLock(out var lease) &&
                lease.sceneId == AssetDatabase.AssetPathToGUID(selected.scene.path) && lease.objectId == objectId &&
                lease.ownerConnectionId == TeamForgeConnectionService.ConnectionId;
        }

        private static void BeginCleanupDisconnect()
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnecting &&
                TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                TeamForgeConnectionService.Disconnect();
        }

        private IEnumerator Wait(Func<bool> predicate, double seconds, string step)
        {
            var until = EditorApplication.timeSinceStartup + seconds;
            while (!predicate() && EditorApplication.timeSinceStartup < until) yield return null;
            _diagnostics = step + " | " + TeamForgeConnectionService.State + " | " +
                TeamForgeColliderSyncService.Status + " | pending=" + TeamForgeColliderSyncService.Pending +
                " ready=" + TeamForgeColliderSyncService.Ready + " catalog=" + TeamForgeColliderSyncService.CatalogRows().Count +
                " | Hierarchy=" + TeamForgeHierarchySyncService.Status;
            Assert.That(predicate(), Is.True, _diagnostics + " | " + TeamForgeConnectionService.LastError);
        }

        private static void WriteAtomic(string path, string json)
        {
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, json, new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(temporary, path);
        }

        [Serializable] private sealed class FixtureRequest
        {
            public string scenePath; public string sceneId; public string objectId; public string unityVersion;
            public string ownerName; public Vector3 localPosition; public Quaternion localRotation; public Vector3 localScale;
            public bool primitiveEnabled; public bool durableEnabled; public bool durableTransformEnabled;
            public bool durableHierarchyEnabled;
            public bool durableReparentEnabled;
            public bool durableSiblingEnabled;
        }
        [Serializable] private sealed class IdentityRow
        { public string objectId; public string componentId; public string typeName; }
        [Serializable] private sealed class FixtureReady
        {
            public string serverAddress; public string projectId; public string sessionId;
            public TeamForgeProjectDescriptor descriptor; public string sourceSha; public string guestSha256;
            public string lateJoinOwnerName; public Vector3 lateJoinLocalPosition; public long lateJoinServerRevision;
            public bool primitiveEnabled; public bool durableEnabled; public bool durableTransformEnabled;
            public bool durableHierarchyEnabled;
            public bool durableReparentEnabled;
            public bool durableSiblingEnabled;
            public string authorityEpoch; public string durableSessionId;
        }
        [Serializable] private sealed class FixturePhase
        { public string phase; public string sceneId; public string objectId; public string componentId; public string otherObjectId; }
        [Serializable] private sealed class HeldAcknowledgement
        { public string componentId; public string operationId; public long serverRevision; }
        [Serializable] private sealed class PeerResult
        { public bool remoteCommitted; public string addedComponentId; }
        [Serializable] private sealed class PrimitivePeerResult
        {
            public bool primitiveVerified; public string cubeObjectId; public string cubeComponentId;
            public string planeId; public string quadId;
            public string sphereObjectId; public string sphereComponentId; public long serverRevision;
            public string centerOperationId; public string triggerOperationId;
        }
        [Serializable] private sealed class PrimitiveTransformCommit
        {
            public string operationId; public string objectId; public Vector3 localPosition; public Vector3 localScale;
            public long serverRevision;
        }
        [Serializable] private sealed class DurableRestartResult
        {
            public bool durableRestartVerified; public string sourceSha; public string oldEpoch; public string newEpoch;
            public string durableSessionId; public long serverRevision;
            public string cubeObjectId; public string cubeComponentId; public string sphereObjectId; public string sphereComponentId;
        }
        [Serializable] private sealed class RecoveryPropertyCommit
        {
            public string epoch; public string objectId; public string componentId; public string propertyPath;
            public float value; public long serverRevision;
        }
        [Serializable] private sealed class DurableResubmitResult
        {
            public bool durableResubmitVerified; public string sourceSha; public string authorityEpoch;
            public string componentId; public float value; public long serverRevision;
        }
        [Serializable] private sealed class DurableTransformResult
        {
            public bool durableTransformVerified; public string sourceSha; public string authorityEpoch; public string durableSessionId;
            public string objectId; public Vector3 localPosition; public Quaternion localRotation; public Vector3 localScale;
            public long serverRevision;
        }
        [Serializable] private sealed class DurableHierarchyResult
        {
            public bool durableHierarchyVerified; public string sourceSha; public string authorityEpoch; public string durableSessionId;
            public string objectId; public string name; public string operationId; public string refusedOperationId;
            public long hierarchyRevision; public long serverRevision;
        }
        [Serializable] private sealed class DurableReparentResult
        {
            public bool durableReparentVerified; public string sourceSha; public string authorityEpoch; public string durableSessionId;
            public string objectId; public string parentObjectId; public string operationId;
            public long hierarchyRevision; public long transformRevision; public long serverRevision;
            public Vector3 localPosition;
        }
        [Serializable] private sealed class DurableSiblingResult
        {
            public bool durableSiblingVerified; public bool transformUnchanged;
            public string sourceSha; public string authorityEpoch; public string durableSessionId;
            public string objectId; public string operationId; public string[] order;
            public long hierarchyRevision; public long serverRevision;
        }
        [Serializable] private sealed class NativeReparentUndoReceipt
        {
            public string sourceSha, authorityEpoch, durableSessionId, objectId, otherObjectId, parentObjectId, operationId;
            public long serverRevision;
        }
        [Serializable] private sealed class ReceivedReparentUndoReceipt
        {
            public string sourceSha, authorityEpoch, durableSessionId, objectId, otherObjectId, independentId, operationId, kind;
            public long serverRevision;
        }
        [Serializable] private sealed class DurableSiblingConcurrentResult
        {
            public string sourceSha; public string authorityEpoch; public string durableSessionId;
            public string movedObjectId; public string deletedObjectId;
            public string[] beforeOrder; public string[] draftOrder; public string[] finalOrder;
            public long serverRevision;
        }
        [Serializable] private sealed class DurableDeleteResult
        {
            public string sourceSha, authorityEpoch, durableSessionId, objectId, componentId, operationId;
            public long createdRevision, serverRevision;
            public bool hierarchyTombstone, colliderTombstone;
        }
        [Serializable]
        private sealed class NativeInspectorRejoinEvidence
        {
            public string sourceSha, componentId, originalComponentId;
        }

        [Serializable] private sealed class FixtureResult
        {
            public bool versionTransition;
            public bool passed; public string sourceSha; public string unityVersion;
            public int editorCount; public int nodePeerCount;
            public bool logicalAddRemove; public bool multipleSameType; public bool propertyEdit;
            public bool saveReopenBinding; public bool conditionalUndoRedo; public bool reconnectRecovery;
            public bool pendingAckLossRecovery; public string diagnostics;
            public bool primitiveCreate; public bool primitiveRemoteApply; public bool primitiveColliderEdit;
            public bool primitiveReconnectDelete;
            public TeamForgeColliderComponentCatalogRow[] nativeCapsuleRows;
            public bool durableRestartVerified;
            public bool durableTransformVerified;
            public bool durableHierarchyVerified;
            public bool durableReparentVerified;
            public bool durableSiblingVerified;
            public bool durableDeleteVerified;
        }
    }
}
