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

        [TestCase(false)]
        [TestCase(true)]
        public void ReopenedSceneAppliesHeldTransformOnlyWhenTheLocalPoseIsClean(bool dirtyBeforeReplay) =>
            CheckReopening(dirtyBeforeReplay, false);

        [Test]
        public void ReopenedHierarchyDoesNotOverwritePoseProtectedByTransformReplay() =>
            CheckReopening(true, true);

        [TestCase(false)]
        [TestCase(true)]
        public void HierarchyManagedReopenWaitsForCallbacksAndKeepsNewestReceipt(bool lateLocalEdit) =>
            CheckReopening(lateLocalEdit, true, true);

        [TestCase(false)]
        [TestCase(true)]
        public void PlayReceiptWaitsForReopenPreflightAndKeepsLocalUndo(bool lateLocalEdit) =>
            CheckReopening(lateLocalEdit, true, true, playReceipt: true);

        [TestCase("Active")]
        [TestCase("Tag")]
        [TestCase("Layer")]
        [TestCase("Static")]
        [Category("Trial")] public void ReopenedInspectorEditKeepsItsUndoAndDeferredPose(string field) =>
            CheckReopening(false, true, true, field);

        [TestCase("Active")]
        [TestCase("Tag")]
        [TestCase("Layer")]
        [TestCase("Static")]
        [TestCase("Name")]
        public void UnrelatedDirtyObjectDoesNotBlockTeammateInspectorReplay(string field) =>
            CheckReopenedInspectorSource(field, false);

        [TestCase(false)]
        [TestCase(true)]
        public void ReopenedLocalizedNameRequiresUnchangedBytesBeforePeerReplay(bool replaced) =>
            CheckReopenedInspectorSource("Name", false, changedAfterClose: replaced, savedName: "큐브 (1)");

        [Test]
        public void ReopenedLayerEditedBackToStaleLiveValueIsNotOverwritten() =>
            CheckReopenedInspectorSource("Layer", true);

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [Category("Trial")] public void ReopenedRenameKeepsItsUndoBeforeAnySharedWrite(bool peerRenamed, bool staleAtClose) =>
            CheckReopenedInspectorSource("Name", staleAtClose, true, peerRenamed);

        [Test]
        [Category("Trial")] public void ReopenedRenameNeedsTheSameBytesEvenWhenTheVisibleNameMatches() =>
            CheckReopenedInspectorSource("Name", false, changedAfterClose: true);

        [TestCase("Name", "local")]
        [TestCase("Active", "local")]
        [TestCase("Layer", "local")]
        [TestCase("Delete", "local")]
        [TestCase("Delete", "clean")]
        [TestCase("ShiftedDelete", "local")]
        [TestCase("ShiftedDelete", "sibling")]
        [TestCase("ShiftedDelete", "move")]
        [TestCase("ShiftedDelete", "inactive")]
        [TestCase("ShiftedDelete", "siblingLayer")]
        [TestCase("ShiftedDelete", "siblingActive")]
        [TestCase("ShiftedDelete", "peerActive")]
        [TestCase("ShiftedDelete", "peerPose")]
        [TestCase("ShiftedDelete", "activeAgain")]
        [TestCase("ShiftedDelete", "layerAgain")]
        [TestCase("ShiftedDelete", "clean")]
        [TestCase("ShiftedDelete", "other")]
        [TestCase("Name", "other")]
        public void LiveReceiptBeforeReopenUpdateUsesTheSameUnsavedEditPreflight(string field, string edit) =>
            CheckReopenedInspectorSource(field, false, duringReopen: edit);

        [TestCase("local")]
        [TestCase("sibling")]
        [TestCase("move")]
        [TestCase("inactive")]
        [TestCase("siblingLayer")]
        [TestCase("siblingActive")]
        [TestCase("peerActive")]
        [TestCase("peerPose")]
        [TestCase("activeAgain")]
        [TestCase("layerAgain")]
        [TestCase("clean")]
        [TestCase("other")]
        [TestCase("otherRoot")]
        [TestCase("nestedLocal")]
        [TestCase("prefix")]
        public void ReopenedChildDeletionChecksTheSavedSiblingGroupBeforeAnyWrite(string edit) =>
            CheckReopenedInspectorSource("ChildDelete", false, duringReopen: edit);

        private static void CheckPendingReceipt(string field, string edit, string path,
            TeamForgeHierarchyRegistry registry, TeamForgeHierarchyState initial, TeamForgeHierarchyState sibling,
            System.Collections.Generic.HashSet<string> pending)
        {
            var service = typeof(TeamForgeHierarchySyncService);
            var revision = service.GetField("_appliedHierarchyRevision", StaticNonPublic);
            var status = service.GetField("_status", StaticNonPublic);
            var oldRevision = revision.GetValue(null);
            var oldStatus = status.GetValue(null);
            var shifted = field == "ShiftedDelete" || field == "ChildDelete";
            var change = shifted ? sibling.Clone() : initial.Clone();
            var id = initial.ObjectId;
            var sceneId = initial.SceneId;
            var deleting = field == "Delete" || shifted;
            if (field == "Active" || edit == "peerActive" || edit == "siblingLayer" || edit == "activeAgain")
            {
                // Peer deactivated the object while closed. For a shifted
                // sibling this stale disk flag alone is not an unsent edit.
                change.ActiveState = TeamForgeHierarchyState.Inactive;
                registry.Upsert(change);
            }
            else if (edit == "layerAgain")
            {
                change.Layer = 4;
                registry.Upsert(change);
            }
            else if (edit == "peerPose")
            {
                // The saved pose is stale, but no local edit followed reopen.
                var moved = initial.Transform.Clone();
                moved.LocalPosition = Vector3.right;
                TeamForgeHierarchySyncService.ObserveAuthoritativeTransform(
                    sceneId, id, moved, TeamForgeAuthorityView.Current.SessionRevision);
                Assert.That(registry.TryGet(sceneId, id, out var updated), Is.True);
                Assert.That(updated.Transform.LocalPosition, Is.EqualTo(Vector3.right));
            }
            var reopened = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
            Assert.That(pending.Contains(sceneId), Is.True);
            var roots = reopened.GetRootGameObjects();
            var nested = edit == "nestedLocal" || edit == "prefix";
            var first = nested ? 1 : 0;
            if (edit == "nestedLocal") edit = "local";
            var parent = nested ? roots.Single().transform.Find("Parent") :
                field == "ChildDelete" ? roots.Single(item => item.name == "Parent").transform : null;
            if (field == "ChildDelete")
            {
                Assert.That(parent != null, Is.True);
                var byKey = (System.Collections.IDictionary)service.GetField("LocalObjectByKey", StaticNonPublic).GetValue(null);
                Assert.That(byKey[sceneId + "\n" + initial.ParentObjectId], Is.SameAs(parent.gameObject));
            }
            var a = parent != null ? parent.GetChild(first).gameObject : roots.Single(item => item.name == "A");
            var b = (parent != null ? parent.GetChild(first + 1).gameObject : roots.Single(item => item.name == "B"))
                .GetComponent<BoxCollider>();
            var otherRoot = edit == "otherRoot" ? roots.Single(item => item.name == "Other").GetComponent<BoxCollider>() : null;
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();
            try
            {
                if (edit == "local")
                {
                    Undo.RegisterCompleteObjectUndo(a, "Edit before Hierarchy replay");
                    if (field == "Active") a.SetActive(false);
                    else if (field == "Layer") a.layer = 2;
                    else a.name = "Local";
                }
                else if (edit == "sibling")
                {
                    Undo.RegisterCompleteObjectUndo(b.gameObject, "Rename shifted sibling before Hierarchy replay");
                    b.gameObject.name = "Local B";
                }
                else if (edit == "move")
                {
                    Undo.RegisterCompleteObjectUndo(a.transform, "Move before Hierarchy replay");
                    a.transform.localPosition = new Vector3(7, 2, 4);
                }
                else if (edit == "inactive" || edit == "siblingActive" || edit == "siblingLayer")
                {
                    var target = edit == "inactive" ? a : b.gameObject;
                    Undo.RegisterCompleteObjectUndo(target, "Edit Inspector before Hierarchy replay");
                    if (edit == "siblingLayer") target.layer = 2;
                    else target.SetActive(false);
                }
                else if (edit == "other" || edit == "peerActive") b.center = new Vector3(3, 5, 7);
                else if (edit == "otherRoot") otherRoot.center = new Vector3(2, 4, 6);
                else if (edit == "prefix") parent.GetChild(0).GetComponent<BoxCollider>().center = Vector3.right;
                if (edit == "peerPose") Assert.That(a.transform.localPosition, Is.EqualTo(Vector3.zero));
                if (edit != "clean" && edit != "peerPose") EditorSceneManager.MarkSceneDirty(reopened);
                else Assert.That(reopened.isDirty, Is.False);
                if (field == "Name") change.Name = "Peer";
                if (field == "Active") change.ActiveState = TeamForgeHierarchyState.Active;
                if (field == "Layer") change.Layer = 4;
                var next = TeamForgeAuthorityView.Current.SessionRevision + 1;
                if (shifted)
                {
                    Assert.That(a.transform.GetSiblingIndex(), Is.EqualTo(first));
                    Assert.That(b.transform.GetSiblingIndex(), Is.EqualTo(first + 1));
                    change.SiblingIndex = first;
                    revision.SetValue(null, next - 1);
                }
                change.HierarchyRevision = next;
                var message = new HierarchyAppliedMessage
                {
                    type = "hierarchy_applied", userId = "peer", sceneId = sceneId, objectId = id,
                    operationId = Guid.NewGuid().ToString("N"), baseRevision = next - 1, serverRevision = next,
                    kind = deleting ? "delete_object" : field == "Active" ? "set_active_state" :
                        field == "Layer" ? "set_object_settings" : "rename_object",
                    changedObjects = deleting && !shifted ? Array.Empty<TeamForgeHierarchyObjectRecord>() : new[] { change.ToRecord() },
                    deletedObjectIds = deleting ? new[] { id } : Array.Empty<string>(),
                };
                void Deliver() => service.GetMethod("OnHierarchyMessageReceived", StaticNonPublic)
                    .Invoke(null, new object[] { message.type, JsonUtility.ToJson(message) });
                Deliver();
                if (shifted && (edit == "local" || edit == "sibling" || edit == "move" ||
                    edit == "inactive" || edit == "siblingActive" || edit == "siblingLayer"))
                {
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                    Assert.That(status.GetValue(null) as string, Does.Contain("local Scene was kept"));
                    Deliver(); // A later receipt must not bypass the refusal.
                    Assert.That(TeamForgeAuthorityView.Current.SessionRevision, Is.EqualTo(next - 1));
                    Assert.That(registry.IsTombstoned(sceneId, id), Is.False);
                    Assert.That(registry.TryGet(sceneId, sibling.ObjectId, out var survivor), Is.True);
                    Assert.That(survivor.SiblingIndex, Is.EqualTo(first + 1));
                    Assert.That(pending.Contains(sceneId), Is.True);
                    Assert.That(a != null, Is.True);
                    Assert.That(a.name, Is.EqualTo(edit == "local" ? "Local" : "A"));
                    Assert.That(b.gameObject.name, Is.EqualTo(edit == "sibling" ? "Local B" : "B"));
                    Assert.That(b.transform.GetSiblingIndex(), Is.EqualTo(first + 1));
                    Assert.That(a.transform.localPosition, Is.EqualTo(edit == "move" ? new Vector3(7, 2, 4) : Vector3.zero));
                    Assert.That(a.activeSelf, Is.EqualTo(edit != "inactive"));
                    Assert.That(b.gameObject.activeSelf, Is.EqualTo(edit != "siblingActive"));
                    Assert.That(b.gameObject.layer, Is.EqualTo(edit == "siblingLayer" ? 2 : 0));
                    Undo.PerformUndo();
                    Assert.That(a.transform.localPosition, Is.EqualTo(Vector3.zero));
                    Assert.That(a.activeSelf && b.gameObject.activeSelf, Is.True);
                    Assert.That(b.gameObject.layer, Is.Zero);
                    Assert.That(a.name, Is.EqualTo("A"));
                    Assert.That(b.gameObject.name, Is.EqualTo("B"));
                    return;
                }
                Assert.That(TeamForgeAuthorityView.Current.SessionRevision, Is.EqualTo(next));
                Assert.That(registry.IsTombstoned(sceneId, id), Is.EqualTo(deleting));
                if (!deleting)
                {
                    Assert.That(registry.TryGet(sceneId, id, out var row), Is.True);
                    Assert.That(row.HierarchyRevision, Is.EqualTo(next));
                }
                if (shifted)
                {
                    Assert.That(a == null, Is.True);
                    Assert.That(b.transform.GetSiblingIndex(), Is.EqualTo(first));
                    if (edit == "activeAgain" || edit == "layerAgain")
                    {
                        // The first live write consumed this field's disk value.
                        // A new edit back to that value must keep its Undo, and is shared like any other.
                        var activeAgain = edit == "activeAgain";
                        Assert.That(b.gameObject.activeSelf, Is.EqualTo(!activeAgain));
                        Assert.That(b.gameObject.layer, Is.EqualTo(activeAgain ? 0 : 4));
                        Undo.RegisterCompleteObjectUndo(b.gameObject, "Edit after a sibling shift");
                        if (activeAgain) b.gameObject.SetActive(true);
                        else b.gameObject.layer = 0;
                        Assert.That(service.GetMethod("ReconcileReopenedScenes", StaticNonPublic).Invoke(null, null), Is.True);
                        Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True);
                        Assert.That(pending.Contains(sceneId), Is.False);
                        Assert.That(b.gameObject.activeSelf, Is.True);
                        Assert.That(b.gameObject.layer, Is.Zero);
                        Undo.PerformUndo();
                        Assert.That(b.gameObject.activeSelf, Is.EqualTo(!activeAgain));
                        Assert.That(b.gameObject.layer, Is.EqualTo(activeAgain ? 0 : 4));
                        return;
                    }
                    Assert.That(service.GetMethod("ReconcileReopenedScenes", StaticNonPublic).Invoke(null, null), Is.True);
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True);
                    Assert.That(pending.Contains(sceneId), Is.False);
                    if (edit == "prefix")
                        Assert.That(parent.GetChild(0).GetComponent<BoxCollider>().center, Is.EqualTo(Vector3.right));
                    if (edit == "otherRoot") Assert.That(otherRoot.center, Is.EqualTo(new Vector3(2, 4, 6)));
                    if (edit == "peerActive") Assert.That(b.gameObject.activeSelf, Is.False);
                    if (edit == "other" || edit == "peerActive") Assert.That(b.center, Is.EqualTo(new Vector3(3, 5, 7)));
                    return;
                }
                Assert.That(a != null, Is.True, "The receipt must not delete A ahead of deferred preflight.");
                Assert.That(pending.Contains(sceneId), Is.True);
                Assert.That(service.GetMethod("ReconcileReopenedScenes", StaticNonPublic).Invoke(null, null),
                    Is.EqualTo(edit != "local"));
                Assert.That(pending.Contains(sceneId), Is.EqualTo(edit == "local"));
                if (edit == "local")
                {
                    Assert.That(a != null, Is.True);
                    Assert.That(a.name, Is.EqualTo(field == "Name" || deleting ? "Local" : "A"));
                    Assert.That(a.activeSelf, Is.EqualTo(field != "Active"));
                    Assert.That(a.layer, Is.EqualTo(field == "Layer" ? 2 : 0));
                    Undo.PerformUndo();
                    Assert.That(a.name, Is.EqualTo("A"));
                    Assert.That(a.activeSelf, Is.True);
                    Assert.That(a.layer, Is.Zero);
                }
                else if (deleting) Assert.That(a == null, Is.True);
                else
                {
                    Assert.That(a.name, Is.EqualTo("Peer"));
                    Assert.That(b.center, Is.EqualTo(new Vector3(3, 5, 7)));
                }
            }
            finally
            {
                using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                if (deleting) registry.Upsert(initial); // Drop this fixture's tombstone before outer cleanup.
                revision.SetValue(null, oldRevision);
                status.SetValue(null, oldStatus);
            }
        }

        private static void CheckReopenedInspectorSource(string field, bool externalEdit,
            bool localRename = false, bool peerRenamed = true, bool changedAfterClose = false,
            string duringReopen = null, string savedName = "A")
        {
            using var shared = new TeamForgeSharedEditorStateScope();
            var hierarchy = typeof(TeamForgeHierarchySyncService);
            var registry = (TeamForgeHierarchyRegistry)hierarchy.GetField("Authoritative", StaticNonPublic).GetValue(null);
            var byKey = (System.Collections.IDictionary)hierarchy.GetField("LocalObjectByKey", StaticNonPublic).GetValue(null);
            var receipts = (System.Collections.IDictionary)hierarchy.GetField("ClosedInspectorFlags", StaticNonPublic).GetValue(null);
            var known = (System.Collections.Generic.HashSet<string>)hierarchy.GetField("AuthoritativeSceneIds", StaticNonPublic).GetValue(null);
            var pending = (System.Collections.Generic.HashSet<string>)hierarchy.GetField("ReopenedSceneIds", StaticNonPublic).GetValue(null);
            var active = typeof(TeamForgeConnectionService).GetField("<HierarchyActiveStateAvailable>k__BackingField", StaticNonPublic);
            var oldActive = active.GetValue(null);
            var rename = typeof(TeamForgeConnectionService).GetField("<HierarchyRenameRecoveryAvailable>k__BackingField", StaticNonPublic);
            var oldRename = rename.GetValue(null);
            var connected = hierarchy.GetField("_wasConnected", StaticNonPublic);
            var path = $"Assets/TeamForgeReopenFlags-{Guid.NewGuid():N}.unity";
            string sceneId = null;
            var states = Array.Empty<TeamForgeHierarchyState>();
            try
            {
                connected.SetValue(null, false);
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var objects = new[] { new GameObject(savedName), new GameObject("B") };
                objects[1].AddComponent<BoxCollider>();
                if (field == "Delete") objects[0].transform.SetAsLastSibling(); // No shifted rows.
                if (field == "ChildDelete")
                {
                    var parent = new GameObject("Parent");
                    foreach (var item in objects) item.transform.SetParent(parent.transform, false);
                    objects = new[] { objects[0], objects[1], parent };
                    if (duringReopen == "otherRoot")
                    {
                        var other = new GameObject("Other");
                        other.AddComponent<BoxCollider>();
                        objects = new[] { objects[0], objects[1], parent, other };
                    }
                    else if (duringReopen == "nestedLocal" || duringReopen == "prefix")
                    {
                        var ancestor = new GameObject("Ancestor");
                        parent.transform.SetParent(ancestor.transform, false);
                        var prefix = new GameObject("Prefix");
                        prefix.AddComponent<BoxCollider>();
                        prefix.transform.SetParent(parent.transform, false);
                        prefix.transform.SetAsFirstSibling();
                        objects = new[] { objects[0], objects[1], parent, ancestor, prefix };
                    }
                }
                Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
                sceneId = AssetDatabase.AssetPathToGUID(path);
                states = new TeamForgeHierarchyState[objects.Length];
                for (int i = 0; i < objects.Length; ++i)
                {
                    var item = objects[i];
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(item, out var id), Is.True);
                    states[i] = new TeamForgeHierarchyState
                    {
                        SceneId = sceneId, ObjectId = id, Name = item.name, SiblingIndex = item.transform.GetSiblingIndex(),
                        ActiveState = TeamForgeHierarchyState.ActiveStateOf(item),
                        Transform = TeamForgeTransformState.Capture(item.transform),
                    };
                    if (item.transform.parent != null)
                    {
                        Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(item.transform.parent.gameObject, out var parentId), Is.True);
                        states[i].ParentObjectId = parentId;
                    }
                    states[i].CaptureObjectSettings(item);
                    registry.Upsert(states[i]);
                    byKey[sceneId + "\n" + id] = item;
                }
                known.Add(sceneId);
                connected.SetValue(null, true);
                hierarchy.GetField("_receivedSnapshot", StaticNonPublic).SetValue(null, true);
                hierarchy.GetField("_recoveryBlocked", StaticNonPublic).SetValue(null, false);
                active.SetValue(null, true);
                rename.SetValue(null, false);
                typeof(TeamForgeConnectionService).GetField("<HierarchyObjectSettingsAvailable>k__BackingField", StaticNonPublic)
                    .SetValue(null, true);
                if (externalEdit)
                {
                    // Change just A in this disposable file: Unity still has
                    // Layer 0 / name A in memory, but disk has Layer 4 or name X.
                    var file = TeamForgeBaselineFingerprint.ResolveProjectScenePath(path);
                    var text = System.IO.File.ReadAllText(file);
                    Assert.That(GlobalObjectId.TryParse(states[0].ObjectId, out var saved), Is.True);
                    var marker = "--- !u!1 &" + unchecked((long)saved.targetObjectId).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var start = text.IndexOf(marker, StringComparison.Ordinal);
                    Assert.That(start, Is.GreaterThanOrEqualTo(0));
                    var line = localRename ? "  m_Name: A" : "  m_Layer: 0";
                    var found = text.IndexOf(line, start, StringComparison.Ordinal);
                    Assert.That(found, Is.InRange(start, text.IndexOf("--- !u!", start + 1, StringComparison.Ordinal) - 1));
                    var index = found + line.Length - 1;
                    System.IO.File.WriteAllText(file, text.Substring(0, index) + (localRename ? "X" : "4") + text.Substring(index + 1));
                    Assert.That(objects[0].name, Is.EqualTo("A"));
                    Assert.That(objects[0].layer, Is.Zero);
                    Assert.That(scene.isDirty, Is.False);
                }
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.That(receipts.Contains(sceneId), Is.True, "Capture a clean, saved Scene before it closes.");
                if (duringReopen != null)
                {
                    CheckPendingReceipt(field, duringReopen, path, registry, states[0], states[1], pending);
                    return;
                }
                if (changedAfterClose)
                    System.IO.File.AppendAllText(TeamForgeBaselineFingerprint.ResolveProjectScenePath(path), "\n");
                var change = states[0];
                if (field == "Name") change.Name = peerRenamed ? "Peer" : "A";
                else if (field == "Active") change.ActiveState = TeamForgeHierarchyState.Inactive;
                else if (field == "Tag") change.Tag = "EditorOnly";
                else if (field == "Layer") change.Layer = externalEdit ? 2 : 4;
                else change.StaticFlags = (int)StaticEditorFlags.OccluderStatic;
                registry.Upsert(change);
                if (localRename)
                {
                    states[1].Layer = 4;
                    registry.Upsert(states[1]);
                }
                var reopened = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                Assert.That(pending.Contains(sceneId), Is.True);
                var original = localRename && externalEdit ? "X" : savedName;
                var a = reopened.GetRootGameObjects().Single(item => item.name == original);
                var b = reopened.GetRootGameObjects().Single(item => item.name == "B").GetComponent<BoxCollider>();
                if (localRename)
                {
                    Undo.IncrementCurrentGroup();
                    var group = Undo.GetCurrentGroup();
                    try
                    {
                        Undo.RegisterCompleteObjectUndo(a, "Immediate local rename");
                        var desired = externalEdit ? "A" : "내 이름";
                        a.name = desired;
                        EditorSceneManager.MarkSceneDirty(reopened);
                        var replay = new object[] { reopened, sceneId, null };
                        Assert.That(hierarchy.GetMethod("ReconcileReopenedScene", StaticNonPublic)
                            .Invoke(null, replay), Is.False);
                        Assert.That(replay[2] as string, Does.Contain("unsaved"));
                        Assert.That(receipts.Contains(sceneId), Is.False);
                        Assert.That(a.name, Is.EqualTo(desired));
                        Assert.That(b.gameObject.layer, Is.Zero, "Preflight precedes even unrelated writes.");
                        Undo.PerformUndo();
                        Assert.That(a.name, Is.EqualTo(original));
                    }
                    finally
                    {
                        using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
                    }
                    return;
                }
                if (externalEdit)
                {
                    Assert.That(a.layer, Is.EqualTo(4));
                    a.layer = 0;
                }
                else b.center = new Vector3(3, 5, 7);
                EditorSceneManager.MarkSceneDirty(reopened);
                var args = new object[] { reopened, sceneId, null };
                Assert.That(hierarchy.GetMethod("ReconcileReopenedScene", StaticNonPublic)
                    .Invoke(null, args), Is.EqualTo(!externalEdit && !changedAfterClose), args[2] as string);
                Assert.That(receipts.Contains(sceneId), Is.False);
                if (externalEdit || changedAfterClose)
                {
                    Assert.That(args[2] as string, Does.Contain("unsaved"));
                    Assert.That(a.name, Is.EqualTo(savedName));
                    if (changedAfterClose) Assert.That(b.center, Is.EqualTo(new Vector3(3, 5, 7)));
                    Assert.That(a.layer, Is.Zero);
                    return;
                }
                Assert.That(a.name, Is.EqualTo(change.Name));
                Assert.That(change.ObjectSettingsDiffer(a), Is.False);
                Assert.That(TeamForgeHierarchyState.ActiveStateOf(a), Is.EqualTo(change.ActiveState));
                Assert.That(b.center, Is.EqualTo(new Vector3(3, 5, 7)));
            }
            finally
            {
                connected.SetValue(null, false);
                active.SetValue(null, oldActive);
                rename.SetValue(null, oldRename);
                if (sceneId != null)
                {
                    known.Remove(sceneId);
                    pending.Remove(sceneId);
                    receipts.Remove(sceneId);
                    foreach (var state in states)
                    {
                        if (state == null) continue;
                        registry.Remove(sceneId, state.ObjectId, false);
                        byKey.Remove(sceneId + "\n" + state.ObjectId);
                    }
                }
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(path);
            }
        }

        private static void CheckReopening(bool dirtyBeforeReplay, bool reconcileHierarchy, bool coordinated = false,
            string inspectorEdit = null, bool playReceipt = false)
        {
            using (var shared = new TeamForgeSharedEditorStateScope())
            {
                if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "__TeamForgeTransformClosedSceneTests");
                var path = $"{Folder}/{Guid.NewGuid():N}.unity";
                GameObject reopenedTarget = null;
                var sceneId = string.Empty;
                var objectId = string.Empty;
                var hierarchy = typeof(TeamForgeHierarchySyncService);
                var hierarchyConnected = hierarchy.GetField("_wasConnected", StaticNonPublic);
                var hierarchySnapshot = hierarchy.GetField("_receivedSnapshot", StaticNonPublic);
                var hierarchyBlocked = hierarchy.GetField("_recoveryBlocked", StaticNonPublic);
                var oldConnected = hierarchyConnected.GetValue(null);
                var oldSnapshot = hierarchySnapshot.GetValue(null);
                var oldBlocked = hierarchyBlocked.GetValue(null);
                var knownScenes = (System.Collections.Generic.HashSet<string>)hierarchy
                    .GetField("AuthoritativeSceneIds", StaticNonPublic).GetValue(null);
                var pendingScenes = (System.Collections.Generic.HashSet<string>)hierarchy
                    .GetField("ReopenedSceneIds", StaticNonPublic).GetValue(null);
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
                    sceneId = AssetDatabase.AssetPathToGUID(path);
                    Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out objectId), Is.True);
                    TeamForgeTransformSyncService.SelectionBaseline.Upsert(sceneId, objectId, string.Empty);

                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    var older = Pose(new Vector3(7, 11, 13));
                    var newest = Pose(new Vector3(17, 19, 23));
                    Receive(Applied(sceneId, objectId, newest, 3));
                    Receive(Applied(sceneId, missing, newest, 4));
                    Receive(Applied(sceneId, objectId, older, 2));
                    Assert.That(TeamForgeTransformSyncService.ClosedSceneTransformCount, Is.EqualTo(2),
                        "One held update each for the present and missing objects.");

                    if (playReceipt)
                    {
                        // Model a receipt during Play before the restored Scene opens.
                        var previous = TeamForgeTransformSyncService.PlayModeOverrideForTests;
                        try
                        {
                            TeamForgeTransformSyncService.PlayModeOverrideForTests = () => true;
                            newest = Pose(new Vector3(47, 53, 59));
                            Receive(Applied(sceneId, objectId, newest, 5));
                            Assert.That(TeamForgeTransformSyncService.PlayModeDeferredTransformCount, Is.EqualTo(1));
                        }
                        finally { TeamForgeTransformSyncService.PlayModeOverrideForTests = previous; }
                    }

                    var queue = (System.Collections.IDictionary)typeof(TeamForgeTransformSyncService)
                        .GetField("ClosedSceneTransforms", StaticNonPublic).GetValue(null);
                    if (coordinated)
                    {
                        hierarchyConnected.SetValue(null, true);
                        hierarchySnapshot.SetValue(null, true);
                        hierarchyBlocked.SetValue(null, false);
                        knownScenes.Add(sceneId);
                    }
                    var savedQueue = dirtyBeforeReplay && !coordinated ? new System.Collections.Hashtable(queue) : null;
                    if (savedQueue != null) queue.Clear();
                    var reopened = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                    reopenedTarget = reopened.GetRootGameObjects().Single(root => root.name == TargetName);

                    var expected = newest;
                    if (coordinated)
                    {
                        Assert.That(pendingScenes.Contains(sceneId), Is.True);
                        Assert.That(reopenedTarget.transform.localPosition, Is.EqualTo(new Vector3(2, 3, 5)),
                            "No remote Transform should run inside sceneOpened for a Hierarchy-managed reopen.");
                        if (inspectorEdit != null)
                        {
                            CheckInspectorEdit(reopened, sceneId, objectId, reopenedTarget, inspectorEdit);
                            return;
                        }
                        if (dirtyBeforeReplay)
                        {
                            if (playReceipt)
                            {
                                Undo.IncrementCurrentGroup();
                                Undo.RegisterCompleteObjectUndo(reopenedTarget.transform, "Move on return to Edit Mode");
                            }
                            reopenedTarget.transform.localPosition = new Vector3(31, 37, 41);
                            EditorSceneManager.MarkSceneDirty(reopened);
                            expected = TeamForgeTransformState.Capture(reopenedTarget.transform);
                        }
                        if (playReceipt)
                        {
                            TeamForgeTransformSyncService.ApplyPlayModeDeferredTransforms();
                            Assert.That(TeamForgeTransformSyncService.PlayModeDeferredTransformCount, Is.Zero);
                        }
                        else
                        {
                            newest = Pose(new Vector3(47, 53, 59));
                            Receive(Applied(sceneId, objectId, newest, 5));
                        }
                        Assert.That(queue.Count, Is.EqualTo(2), "A newer receipt replaces the held one before replay.");
                        Assert.That(reopenedTarget.transform.localPosition, Is.EqualTo(dirtyBeforeReplay
                            ? new Vector3(31, 37, 41) : new Vector3(2, 3, 5)));
                        if (!dirtyBeforeReplay) expected = newest;
                        ReconcileHierarchyAndAssertProtected(reopened, sceneId, objectId, reopenedTarget, expected, newest);
                    }
                    if (savedQueue != null)
                    {
                        // Stage an earlier sceneOpened callback without relying on
                        // global event subscriber order in the Editor test runner.
                        reopenedTarget.transform.localPosition = new Vector3(31, 37, 41);
                        EditorSceneManager.MarkSceneDirty(reopened);
                        Assert.That(reopened.isDirty, Is.True);
                        var conflictsBeforeReplay = TeamForgeTransformSyncService.SnapshotConflictCount;
                        expected = TeamForgeTransformState.Capture(reopenedTarget.transform);
                        foreach (System.Collections.DictionaryEntry entry in savedQueue) queue.Add(entry.Key, entry.Value);
                        typeof(TeamForgeTransformSyncService).GetMethod("OnSceneOpened", StaticNonPublic)
                            .Invoke(null, new object[] { reopened, OpenSceneMode.Single });
                        Assert.That(TeamForgeTransformSyncService.SnapshotConflictCount, Is.EqualTo(conflictsBeforeReplay + 1));
                    }
                    Assert.That(TeamForgeTransformState.Capture(reopenedTarget.transform).ApproximatelyEquals(expected),
                        Is.True, "Only a clean local pose can be safely replaced on reopen.");
                    if (reconcileHierarchy && !coordinated)
                        ReconcileHierarchyAndAssertProtected(reopened, sceneId, objectId, reopenedTarget, expected, newest);
                    Assert.That(TeamForgeTransformSyncService.ClosedSceneTransformCount, Is.Zero);
                    Assert.That(TeamForgeDiagnostics.Snapshot(),
                        Does.Contain($"Applied {(dirtyBeforeReplay ? 0 : 1)} Transform change(s) confirmed while {reopened.name} was closed."));
                    Assert.That(TeamForgeDiagnostics.Snapshot(),
                        Does.Not.Contain($"Applied 2 Transform change(s) confirmed while {reopened.name} was closed."));
                    if (playReceipt && dirtyBeforeReplay)
                    {
                        Assert.That(TeamForgeTransformSyncService.HasProtectedUnsavedReopenPose(sceneId, objectId), Is.True);
                        Undo.PerformUndo();
                        Assert.That(reopenedTarget.transform.localPosition, Is.EqualTo(new Vector3(2, 3, 5)));
                    }
                }
                finally
                {
                    if (playReceipt)
                        ((System.Collections.IDictionary)typeof(TeamForgeTransformSyncService)
                            .GetField("PlayModeDeferredTransforms", StaticNonPublic).GetValue(null)).Remove(sceneId + "\n" + objectId);
                    if (coordinated)
                    {
                        knownScenes.Remove(sceneId);
                        pendingScenes.Remove(sceneId);
                        hierarchyConnected.SetValue(null, oldConnected);
                        hierarchySnapshot.SetValue(null, oldSnapshot);
                        hierarchyBlocked.SetValue(null, oldBlocked);
                    }
                    if (!string.IsNullOrEmpty(sceneId) && !string.IsNullOrEmpty(objectId))
                    {
                        var registry = (TeamForgeTransformConflictRecoveryRegistry)typeof(TeamForgeTransformSyncService)
                            .GetField("RecoverableTransformConflicts", StaticNonPublic).GetValue(null);
                        registry.Remove(sceneId, objectId);
                    }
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

        private static void CheckInspectorEdit(Scene scene, string sceneId, string objectId, GameObject target, string field)
        {
            var hierarchy = typeof(TeamForgeHierarchySyncService);
            var registry = (TeamForgeHierarchyRegistry)hierarchy.GetField("Authoritative", StaticNonPublic).GetValue(null);
            var capability = typeof(TeamForgeConnectionService).GetField(field == "Active"
                ? "<HierarchyActiveStateAvailable>k__BackingField" : "<HierarchyObjectSettingsAvailable>k__BackingField", StaticNonPublic);
            var previous = capability.GetValue(null);
            var state = new TeamForgeHierarchyState
            {
                SceneId = sceneId, ObjectId = objectId, Name = "Teammate rename",
                Transform = TeamForgeTransformState.Capture(target.transform),
                ActiveState = TeamForgeHierarchyState.ActiveStateOf(target),
            };
            state.CaptureObjectSettings(target);
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();
            try
            {
                capability.SetValue(null, true);
                registry.Upsert(state);
                Undo.RecordObject(target, "Local Inspector edit");
                if (field == "Active") target.SetActive(false);
                else if (field == "Tag") target.tag = "EditorOnly";
                else if (field == "Layer") target.layer = 4;
                else GameObjectUtility.SetStaticEditorFlags(target, StaticEditorFlags.OccluderStatic);
                Undo.FlushUndoRecordObjects();
                EditorSceneManager.MarkSceneDirty(scene);
                bool Edited() => !target.activeSelf || state.ObjectSettingsDiffer(target);
                Assert.That(Edited(), Is.True);
                var args = new object[] { scene, sceneId, null };
                Assert.That(hierarchy.GetMethod("ReconcileReopenedScene", StaticNonPublic)
                    .Invoke(null, args), Is.EqualTo(false));
                Assert.That(args[2] as string, Does.Contain("unsaved"));
                Assert.That(Edited(), Is.True);
                Assert.That(target.name, Is.EqualTo(TargetName));
                Assert.That(TeamForgeTransformSyncService.ClosedSceneTransformCount, Is.EqualTo(2));
                Undo.PerformUndo();
                Assert.That(Edited(), Is.False);
            }
            finally
            {
                capability.SetValue(null, previous);
                registry.Remove(sceneId, objectId, false);
                ((System.Collections.IDictionary)hierarchy.GetField("LocalObjectByKey", StaticNonPublic)
                    .GetValue(null)).Remove(sceneId + "\n" + objectId);
                using (TeamForgeRemoteApplyScope.Enter()) Undo.RevertAllDownToGroup(group);
            }
        }

        private static void ReconcileHierarchyAndAssertProtected(
            Scene scene, string sceneId, string objectId, GameObject target,
            TeamForgeTransformState localPose, TeamForgeTransformState sharedPose)
        {
            var hierarchy = typeof(TeamForgeHierarchySyncService);
            var registry = (TeamForgeHierarchyRegistry)hierarchy
                .GetField("Authoritative", StaticNonPublic).GetValue(null);
            var byKey = (System.Collections.IDictionary)hierarchy
                .GetField("LocalObjectByKey", StaticNonPublic).GetValue(null);
            try
            {
                registry.Upsert(new TeamForgeHierarchyState
                {
                    SceneId = sceneId, ObjectId = objectId, Name = "Teammate rename",
                    ParentObjectId = string.Empty, SiblingIndex = 0, Transform = sharedPose,
                });
                var args = new object[] { scene, sceneId, null };
                Assert.That(hierarchy.GetMethod("ReconcileReopenedScene", StaticNonPublic)
                    .Invoke(null, args), Is.EqualTo(true), args[2] as string);
                Assert.That(target.name, Is.EqualTo("Teammate rename"));
                Assert.That(TeamForgeTransformState.Capture(target.transform).ApproximatelyEquals(localPose),
                    Is.True, "Hierarchy replay must not overwrite the pose held for the user choice.");
            }
            finally
            {
                registry.Remove(sceneId, objectId, false);
                byKey.Remove(sceneId + "\n" + objectId);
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
