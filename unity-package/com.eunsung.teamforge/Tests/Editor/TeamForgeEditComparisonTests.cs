using System.Collections;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;
using UnityEngine.TestTools;

namespace EunSung.TeamForge
{
    public sealed class TeamForgeEditComparisonTests
    {
        private static readonly string TestCandidateKey = TeamForgeEditComparisonReport.KeyForLabel("source-candidate-A");

        private static TeamForgeEditComparison.Receipt Receipt(string peer) => new TeamForgeEditComparison.Receipt
        {
            Context = TeamForgeEditComparison.Fingerprint("same candidate and object"),
            Connection = TeamForgeEditComparison.Fingerprint("connection", peer),
            Revision = 9007199254740991,
            Hierarchy = TeamForgeEditComparison.Fingerprint("same hierarchy"),
            Pose = TeamForgeEditComparison.Fingerprint("same pose"),
            Visual = TeamForgeEditComparison.Fingerprint("same visuals"),
            Collider = TeamForgeEditComparison.Fingerprint("same collider"),
        };

        [Test]
        public void UiComparisonIgnoresViewportSizeButReportsARealResizeAndRejectsOldCodes()
        {
            var canvas = new GameObject("Parent", typeof(RectTransform));
            var panel = new GameObject("Panel", typeof(RectTransform));
            try
            {
                var parent = (RectTransform)canvas.transform;
                var rect = (RectTransform)panel.transform;
                rect.SetParent(parent, false);
                parent.sizeDelta = new Vector2(1920, 1080);
                rect.anchorMin = rect.anchorMax = Vector2.one;
                rect.anchoredPosition3D = new Vector3(-120, -40, 2);
                rect.sizeDelta = new Vector2(240, 80);

                TeamForgeEditComparison.Receipt Read(string actor)
                {
                    var result = Receipt(actor);
                    Assert.That(TeamForgeEditComparisonWindow.TryCapturePose(TeamForgeTransformState.Capture(rect), true,
                        out var policy, out result.Pose, out _), Is.True);
                    result.Context = TeamForgeEditComparison.Fingerprint(policy, "same panel");
                    Assert.That(TeamForgeEditComparison.TryDecode(TeamForgeEditComparison.Encode(result), out var decoded), Is.True);
                    return decoded;
                }

                var host = Read("host");
                var before = rect.localPosition;
                parent.sizeDelta = new Vector2(1280, 720);
                Assert.That(rect.localPosition, Is.Not.EqualTo(before));
                var guest = Read("guest");
                Assert.That(TeamForgeEditComparison.Compare(host, guest, _ => true), Does.StartWith("MATCH"));

                guest.Context = TeamForgeEditComparison.Fingerprint("built-in-mesh-v1", "same panel");
                Assert.That(TeamForgeEditComparison.Compare(host, guest, _ => true), Does.StartWith("NOT COMPARABLE"));

                before = rect.localPosition;
                rect.sizeDelta += new Vector2(20, 0);
                Assert.That(rect.localPosition, Is.EqualTo(before));
                Assert.That(TeamForgeEditComparison.Compare(host, Read("guest"), _ => true),
                    Does.StartWith("DIFFERENT").And.Contain("Transform"));
            }
            finally
            {
                Object.DestroyImmediate(panel);
                Object.DestroyImmediate(canvas);
            }
        }

        [Test]
        public void ComparisonKeepsPlainTransformCodesAndRejectsNonFiniteLayouts()
        {
            var state = new TeamForgeTransformState { LocalPosition = new Vector3(1, 2, 3) };
            Assert.That(TeamForgeEditComparisonWindow.TryCapturePose(state, false, out var policy, out var pose, out _), Is.True);
            Assert.That(policy, Is.EqualTo("built-in-mesh-v1"));
            Assert.That(pose, Is.EqualTo(TeamForgeEditComparison.Fingerprint("1,2,3", "0", "0", "0", "1", "1,1,1")));
            state.HasRectLayout = true;
            Assert.That(TeamForgeEditComparisonWindow.TryCapturePose(state, false, out _, out _, out var error), Is.False);
            Assert.That(error, Does.Contain("RectTransform"));
            state.Pivot = new Vector2(float.NaN, 0);
            Assert.That(TeamForgeEditComparisonWindow.TryCapturePose(state, true, out _, out _, out _), Is.False);
        }

        [Test]
        public void BuiltInMeshReferencesDistinguishCapsuleAndCylinderOnTheSameCollider()
        {
            var target = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            var cylinder = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            try
            {
                var filter = target.GetComponent<MeshFilter>();
                var original = filter.sharedMesh;
                var alternate = cylinder.GetComponent<MeshFilter>().sharedMesh;
                var local = Receipt("host");
                var peer = Receipt("guest");
                local.Collider = TeamForgeEditComparisonWindow.ColliderFingerprint(target);
                TeamForgeEditComparisonWindow.CaptureVisual(target, local);
                Assert.That(filter.sharedMesh, Is.EqualTo(original), "Comparison must not instantiate the mesh.");
                filter.sharedMesh = alternate;
                peer.Collider = TeamForgeEditComparisonWindow.ColliderFingerprint(target);
                TeamForgeEditComparisonWindow.CaptureVisual(target, peer);
                Assert.That(filter.sharedMesh, Is.EqualTo(alternate));
                Assert.That(local.Collider, Is.EqualTo(peer.Collider).And.Not.EqualTo("-"));
                Assert.That(local.UnverifiedMesh || peer.UnverifiedMesh, Is.False);
                Assert.That(TeamForgeEditComparison.TryDecode(TeamForgeEditComparison.Encode(peer), out var decoded), Is.True);
                Assert.That(TeamForgeEditComparison.Compare(local, decoded, _ => true),
                    Does.StartWith("DIFFERENT").And.Contain("built-in shape"));
            }
            finally
            {
                Object.DestroyImmediate(cylinder);
                Object.DestroyImmediate(target);
            }
        }

        [Test]
        public void SameNamedCustomMeshIsNotIdentifiedAndKeptReportsPreserveTheGap()
        {
            var target = GameObject.CreatePrimitive(PrimitiveType.Cube);
            var filter = target.GetComponent<MeshFilter>();
            var copy = Object.Instantiate(filter.sharedMesh);
            try
            {
                copy.name = filter.sharedMesh.name;
                var known = Receipt("guest");
                TeamForgeEditComparisonWindow.CaptureVisual(target, known);
                Assert.That(known.UnverifiedMesh, Is.False);
                filter.sharedMesh = copy;
                TeamForgeEditComparison.Receipt Pair(string actor)
                {
                    var first = Receipt(actor);
                    TeamForgeEditComparisonWindow.CaptureVisual(target, first);
                    var second = Receipt(actor);
                    second.Context = TeamForgeEditComparison.Fingerprint("second object");
                    Assert.That(TeamForgeEditComparison.TryCombine(new[] { first, second }, out var pair), Is.True);
                    return pair;
                }
                var custom = Receipt("host");
                TeamForgeEditComparisonWindow.CaptureVisual(target, custom);
                Assert.That(TeamForgeEditComparison.Compare(custom, known, _ => true),
                    Does.StartWith("DIFFERENT").And.Contain("coverage"));
                var local = Pair("host");
                var peer = Pair("guest");
                peer.CopyId = System.Guid.NewGuid().ToString("N");
                Assert.That(TeamForgeEditComparison.TryDecode(TeamForgeEditComparison.Encode(peer), out var decoded), Is.True);
                Assert.That(TeamForgeEditComparison.Compare(local, decoded, _ => true),
                    Does.StartWith("MATCH").And.Contain("Mesh identity not covered"));
                var batch = new TeamForgeEditComparisonBatch();
                Assert.That(batch.TryRecord(batch.Next, "case", local, decoded, _ => true, 0, out _, TestCandidateKey), Is.True);
                var kept = new TeamForgeEditComparisonReport();
                Assert.That(kept.TryKeep(batch), Is.True);
                var restored = new TeamForgeEditComparisonReport();
                Assert.That(restored.TryRestore(kept.Export(), kept.CandidateKey), Is.True);
                Assert.That(restored.Summary(), Does.Contain("Visual scope:").And.Contain("mesh identity not covered"));
            }
            finally
            {
                Object.DestroyImmediate(target);
                Object.DestroyImmediate(copy);
            }
        }

        [Test]
        public void VisualOnlyChangeCannotProveASharedEditButIsRecheckedAfterReopen()
        {
            var batch = new TeamForgeEditComparisonBatch();
            var local = Receipt("host");
            var peer = Receipt("guest");
            bool Record(long reopen = 0)
            {
                peer.CopyId = System.Guid.NewGuid().ToString("N");
                return batch.TryRecord(batch.Next, "case", local, peer, _ => true, reopen, out _, TestCandidateKey);
            }
            Assert.That(Record(), Is.True);
            local.Revision = peer.Revision = local.Revision + 1;
            local.Visual = peer.Visual = TeamForgeEditComparison.Fingerprint("local mesh assignment");
            Assert.That(Record(), Is.False, "A different object's revision cannot prove mesh sharing.");
            Assert.That(batch.Summary(), Does.Contain("After edit: NOT RUN"));
            local.Hierarchy = peer.Hierarchy = TeamForgeEditComparison.Fingerprint("new shared name");
            Assert.That(Record(), Is.True);
            local.Visual = peer.Visual = TeamForgeEditComparison.Fingerprint("different reference after reopen");
            Assert.That(Record(1), Is.False);
            Assert.That(batch.Summary(), Does.Contain("After local save/reopen: STATE CHANGED"));
        }

        [Test]
        public void LiveSelectionDisplayExpiresWhenPeerLeavesWithoutARevisionChange()
        {
            var observed = new TeamForgeEditComparison.DisplayStamp("editor-A", "epoch", 18, "user-B", "editor-B");
            bool Current(string user, string connection) => user == "user-B" && connection == "editor-B";
            Assert.That(observed.IsCurrent(true, "editor-A", "epoch", 18, Current), Is.True);
            Assert.That(observed.IsCurrent(true, "editor-A", "epoch", 18, (user, connection) => false), Is.False);
            Assert.That(observed.IsCurrent(true, "editor-A", "epoch", 18, (user, connection) => connection == "new-editor-B"), Is.False);
            Assert.That(observed.IsCurrent(true, "editor-A", "next-epoch", 18, Current), Is.False);
            Assert.That(observed.IsCurrent(true, "editor-A", "epoch", 19, Current), Is.False);
            Assert.That(observed.IsCurrent(true, "new-editor-A", "epoch", 18, Current), Is.False);
            Assert.That(observed.IsCurrent(false, "editor-A", "epoch", 18, Current), Is.False);
            var copied = new TeamForgeEditComparison.DisplayStamp("editor-A", "epoch", 18, null, null);
            Assert.That(copied.IsCurrent(true, "editor-A", "epoch", 18, (_, __) => false), Is.True);
        }

        [Test]
        public void LiveCatalogCoverageTracksOnlyTheObservedScenesAtTheSameRevision()
        {
            var scenes = new[] { "scene-A", "scene-B" };
            var match = new TeamForgeEditComparison.DisplayStamp("local", "epoch", 4, "peer", "other", scenes, "scene-B");
            Assert.That(match.HasSameCatalog("scene-B"), Is.True, "An apply report ACK must not expire a live result.");
            Assert.That(match.HasSameCatalog(null), Is.False, "Refresh suspended coverage.");
            Assert.That(match.HasSameCatalog("scene-A"), Is.False, "A different selected Scene gained coverage.");
            Assert.That(match.HasSameCatalog("scene-C"), Is.False, "The selected Scene lost coverage.");

            var copy = new TeamForgeEditComparison.DisplayStamp("local", "epoch", 4, null, null, scenes, "scene-C");
            Assert.That(copy.HasSameCatalog(null), Is.True, "Only an unrelated Scene lost coverage.");
            Assert.That(copy.HasSameCatalog("scene-D"), Is.True);
            Assert.That(copy.HasSameCatalog("scene-B"), Is.False, "The selected Scene became ready.");
            Assert.That(new TeamForgeEditComparison.DisplayStamp("local", "epoch", 4, null, null)
                .HasSameCatalog("scene-A"), Is.True);
        }

        [Test]
        public void ColliderStatusListenerExpiresOnlyLiveResultsAndDetachesWhenClosed()
        {
            var changed = typeof(TeamForgeColliderSyncService).GetField("Changed",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.That(changed, Is.Not.Null);
            var window = ScriptableObject.CreateInstance<TeamForgeEditComparisonWindow>();
            System.Delegate[] Listeners() => System.Array.FindAll(
                ((System.Action)changed.GetValue(null))?.GetInvocationList() ?? System.Array.Empty<System.Delegate>(),
                callback => ReferenceEquals(callback.Target, window));
            try
            {
                window.CreateGUI();
                var listeners = Listeners();
                Assert.That(listeners, Has.Length.EqualTo(1));
                // Call just this window's real subscription. Never replace the live service
                // context, dispatch other subscribers or touch the system clipboard.
                var notify = (System.Action)listeners[0];
                var stamp = typeof(TeamForgeEditComparisonWindow).GetField("_displayStamp",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var selected = System.Guid.NewGuid().ToString("N");
                stamp.SetValue(window, new TeamForgeEditComparison.DisplayStamp(
                    "local", "epoch", 4, "peer", "other", new[] { selected }, selected));
                var result = window.rootVisualElement.Q<Label>("comparison-result");
                result.text = "MATCH";
                notify();
                Assert.That(stamp.GetValue(window), Is.Null);
                Assert.That(result.text, Does.StartWith("NOT RUN"));
                result.text = "Recorded checkpoint";
                notify();
                Assert.That(result.text, Is.EqualTo("Recorded checkpoint"));
            }
            finally { Object.DestroyImmediate(window); }
            Assert.That(Listeners(), Is.Empty);
        }

        [Test]
        public void InspectorChangesExpireOnlyTheCurrentSelectionObservation()
        {
            var selection = Selection.objects;
            var first = new GameObject("observed");
            var second = new GameObject("also observed");
            var unrelated = new GameObject("unrelated");
            var window = ScriptableObject.CreateInstance<TeamForgeEditComparisonWindow>();
            try
            {
                Selection.objects = new UnityEngine.Object[] { first, second };
                window.CreateGUI();
                var stamp = typeof(TeamForgeEditComparisonWindow).GetField("_displayStamp",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Assert.That(stamp, Is.Not.Null);
                var result = window.rootVisualElement.Q<Label>("comparison-result");
                var observed = new TeamForgeEditComparison.DisplayStamp("editor-A", "epoch", 2, "user-B", "editor-B");
                stamp.SetValue(window, observed);
                result.text = "MATCH — selected live observation only";
                Assert.That(window.ExpireSelectionObservation(unrelated.transform), Is.False);
                Assert.That(result.text, Does.StartWith("MATCH"));
                Assert.That(window.ExpireSelectionObservation(second.transform), Is.True);
                Assert.That(result.text, Does.StartWith("NOT RUN"));
                Assert.That(stamp.GetValue(window), Is.Null);

                // No outstanding live observation: do not replace a recorded batch detail.
                result.text = "Observation recorded.";
                Assert.That(window.ExpireSelectionObservation(first), Is.False);
                Assert.That(result.text, Is.EqualTo("Observation recorded."));

                stamp.SetValue(window, observed);
                Assert.That(window.ExpireSelectionObservation(first), Is.True);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(window);
                Selection.objects = selection;
                UnityEngine.Object.DestroyImmediate(first);
                UnityEngine.Object.DestroyImmediate(second);
                UnityEngine.Object.DestroyImmediate(unrelated);
            }
        }

        [TestCase("reorder")]
        [TestCase("remove")]
        [TestCase("reparent")]
        public void IndirectPlacementChangesExpireOnlyTheLiveObservation(string action)
        {
            var selection = Selection.objects;
            var parent = new GameObject("parent");
            var destination = new GameObject("destination");
            var first = new GameObject("first");
            var sibling = new GameObject("sibling");
            var second = new GameObject("second");
            var window = ScriptableObject.CreateInstance<TeamForgeEditComparisonWindow>();
            try
            {
                sibling.transform.SetParent(parent.transform);
                second.transform.SetParent(parent.transform);
                first.transform.SetParent(destination.transform);
                Selection.objects = new Object[] { first, second };
                window.CreateGUI();
                window.TrackObservation(new[] { first, second });
                var result = window.rootVisualElement.Q<Label>("comparison-result");
                result.text = "MATCH";
                new GameObject("after").transform.SetParent(parent.transform);
                window.OnHierarchyChanged();
                Assert.That(result.text, Is.EqualTo("MATCH"), "Appending after the observed index is unrelated.");

                Assert.That(second.transform.GetSiblingIndex(), Is.EqualTo(1));
                if (action == "remove") Object.DestroyImmediate(sibling);
                else if (action == "reorder") sibling.transform.SetAsLastSibling();
                else
                {
                    second.transform.SetParent(destination.transform);
                    Assert.That(second.transform.GetSiblingIndex(), Is.EqualTo(1), "Parent changed at the same index.");
                }
                window.OnHierarchyChanged();
                Assert.That(result.text, Does.StartWith("NOT RUN"));
                result.text = "Observation recorded.";
                window.OnHierarchyChanged();
                Assert.That(result.text, Is.EqualTo("Observation recorded."));
            }
            finally
            {
                Object.DestroyImmediate(window);
                Selection.objects = selection;
                Object.DestroyImmediate(parent);
                Object.DestroyImmediate(destination);
            }
        }

        [TestCase("published")]
        [TestCase("updated")]
        [TestCase("removed")]
        public void ProjectPublicationChangesExpireOnlyTheLiveObservation(string change)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("Preserve a live Project registry.");

            var service = typeof(TeamForgeProjectService);
            const System.Reflection.BindingFlags staticPrivate = System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic;
            var snapshotField = service.GetField("_receivedRegistrySnapshot", staticPrivate);
            var stateField = service.GetField("<State>k__BackingField", staticPrivate);
            var versionField = service.GetField("<Version>k__BackingField", staticPrivate);
            var refresh = service.GetMethod("RefreshState", staticPrivate);
            var registry = TeamForgeProjectService.Registry;
            var baselineField = typeof(TeamForgeProjectRegistry).GetField("_baseline",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var savedSnapshot = snapshotField.GetValue(null);
            var savedState = stateField.GetValue(null);
            var savedVersion = versionField.GetValue(null);
            var savedBaseline = baselineField.GetValue(registry);
            var selection = Selection.objects;
            var selected = new GameObject("publication observation");
            var window = ScriptableObject.CreateInstance<TeamForgeEditComparisonWindow>();
            try
            {
                snapshotField.SetValue(null, true);
                var baseline = Tests.TestProjectData.ValidBaseline();
                baselineField.SetValue(registry, change == "published" ? null : baseline);
                Selection.activeGameObject = selected;
                window.CreateGUI();
                window.TrackObservation(new[] { selected });
                var result = window.rootVisualElement.Q<Label>("comparison-result");
                result.text = "MATCH";
                var revision = TeamForgeAuthorityView.Current.SessionRevision;
                refresh.Invoke(null, new object[] { true });
                Assert.That(result.text, Is.EqualTo("MATCH"), "Project service notifications alone do not expire a result.");

                if (change == "updated") baseline.baselineRevision++;
                baselineField.SetValue(registry, change == "removed" ? null : baseline);
                refresh.Invoke(null, new object[] { true });
                Assert.That(TeamForgeAuthorityView.Current.SessionRevision, Is.EqualTo(revision));
                Assert.That(result.text, Does.StartWith("NOT RUN"));

                result.text = "Observation recorded.";
                refresh.Invoke(null, new object[] { true });
                Assert.That(result.text, Is.EqualTo("Observation recorded."));
            }
            finally
            {
                Object.DestroyImmediate(window);
                baselineField.SetValue(registry, savedBaseline);
                snapshotField.SetValue(null, savedSnapshot);
                stateField.SetValue(null, savedState);
                versionField.SetValue(null, savedVersion);
                Selection.objects = selection;
                Object.DestroyImmediate(selected);
            }
        }

        [TestCase(TeamForgeProjectBootstrapState.SyncRequired, true)]
        [TestCase(TeamForgeProjectBootstrapState.DescriptorInvalid, true)]
        [TestCase(TeamForgeProjectBootstrapState.DescriptorMissing, true)]
        [TestCase(TeamForgeProjectBootstrapState.SyncRequired, false)]
        public void LocalProjectReadinessExpiresOnlyAnObservationOfTheSamePublishedProject(
            TeamForgeProjectBootstrapState nextState, bool published)
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("Preserve a live Project registry.");

            var service = typeof(TeamForgeProjectService);
            const System.Reflection.BindingFlags staticPrivate = System.Reflection.BindingFlags.Static |
                System.Reflection.BindingFlags.NonPublic;
            var snapshot = service.GetField("_receivedRegistrySnapshot", staticPrivate);
            var state = service.GetField("<State>k__BackingField", staticPrivate);
            var changed = service.GetField("Changed", staticPrivate);
            var registry = TeamForgeProjectService.Registry;
            var baseline = typeof(TeamForgeProjectRegistry).GetField("_baseline",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var savedSnapshot = snapshot.GetValue(null);
            var savedState = state.GetValue(null);
            var savedBaseline = baseline.GetValue(registry);
            var selected = new GameObject("local descriptor observation");
            var window = ScriptableObject.CreateInstance<TeamForgeEditComparisonWindow>();
            try
            {
                snapshot.SetValue(null, true);
                baseline.SetValue(registry, published ? Tests.TestProjectData.ValidBaseline() : null);
                state.SetValue(null, TeamForgeProjectBootstrapState.Ready);
                window.CreateGUI();
                window.TrackObservation(new[] { selected });
                var result = window.rootVisualElement.Q<Label>("comparison-result");
                result.text = "MATCH";
                state.SetValue(null, TeamForgeProjectBootstrapState.BaselineAvailableNoSeed);
                ((System.Action)changed.GetValue(null)).Invoke();
                Assert.That(result.text, Is.EqualTo("MATCH"), "Losing a Seed alone does not change which Project is open.");

                state.SetValue(null, nextState);
                ((System.Action)changed.GetValue(null)).Invoke();
                if (published) Assert.That(result.text, Does.StartWith("NOT RUN"));
                else Assert.That(result.text, Is.EqualTo("MATCH"), "An unpublished comparison has no Project pin.");
                result.text = "Observation recorded.";
                state.SetValue(null, TeamForgeProjectBootstrapState.Ready);
                ((System.Action)changed.GetValue(null)).Invoke();
                Assert.That(result.text, Is.EqualTo("Observation recorded."));
            }
            finally
            {
                Object.DestroyImmediate(window);
                baseline.SetValue(registry, savedBaseline);
                snapshot.SetValue(null, savedSnapshot);
                state.SetValue(null, savedState);
                Object.DestroyImmediate(selected);
            }
        }

        [UnityTest]
        public IEnumerator NativeSiblingInsertionExpiresCopiedSelectionWithoutARevision()
        {
            if (!Application.isBatchMode || TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                EditorApplication.isPlayingOrWillChangePlaymode)
                Assert.Ignore("The hierarchy fixture uses an isolated Editor batch.");
            var selection = Selection.objects;
            var parent = new GameObject("parent");
            var selected = new GameObject("observed");
            var sibling = new GameObject("other");
            var window = ScriptableObject.CreateInstance<TeamForgeEditComparisonWindow>();
            try
            {
                selected.transform.SetParent(parent.transform);
                sibling.transform.SetParent(parent.transform);
                Selection.activeGameObject = selected;
                window.CreateGUI();
                yield return null;
                yield return null;
                window.TrackObservation(new[] { selected });
                var result = window.rootVisualElement.Q<Label>("comparison-result");
                result.text = "COPIED";

                var laterSibling = new GameObject("Unrelated appended sibling");
                laterSibling.transform.SetParent(parent.transform);
                yield return null;
                yield return null;
                Assert.That(selected.transform.GetSiblingIndex(), Is.Zero);
                Assert.That(result.text, Is.EqualTo("COPIED"),
                    "Unrelated hierarchy events must not invalidate the current observation.");
                sibling.transform.SetAsFirstSibling();
                Assert.That(selected.transform.GetSiblingIndex(), Is.EqualTo(1));
                var deadline = EditorApplication.timeSinceStartup + 5;
                while (result.text == "COPIED" && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(Selection.activeGameObject, Is.SameAs(selected));
                Assert.That(result.text, Does.StartWith("NOT RUN"));
            }
            finally
            {
                Object.DestroyImmediate(window);
                Selection.objects = selection;
                Object.DestroyImmediate(parent);
            }
        }

        [UnityTest]
        public IEnumerator NativeUndoableInspectorEditInvalidatesTheLiveDisplay()
        {
            if (!Application.isBatchMode || TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                EditorApplication.isPlayingOrWillChangePlaymode)
                Assert.Ignore("The Inspector event fixture uses an isolated Editor batch.");
            var selection = Selection.objects;
            var selected = new GameObject("observed");
            var other = new GameObject("other");
            var window = ScriptableObject.CreateInstance<TeamForgeEditComparisonWindow>();
            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();
            try
            {
                Selection.objects = new UnityEngine.Object[] { selected };
                window.CreateGUI();
                // Drain selection/create events before establishing the live result.
                yield return null;
                yield return null;
                Assert.That(Selection.Contains(selected), Is.True);
                var stamp = typeof(TeamForgeEditComparisonWindow).GetField("_displayStamp",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                stamp.SetValue(window, new TeamForgeEditComparison.DisplayStamp("editor-A", "epoch", 2, "user-B", "editor-B"));
                var result = window.rootVisualElement.Q<Label>("comparison-result");
                result.text = "MATCH — selected live observation only";
                Undo.RecordObject(other.transform, "Unrelated Inspector edit");
                other.transform.localPosition = Vector3.one;
                Undo.FlushUndoRecordObjects();
                yield return null;
                yield return null;
                Assert.That(result.text, Does.StartWith("MATCH"));

                Undo.RecordObject(selected.transform, "Observed Inspector edit");
                selected.transform.localPosition = Vector3.one;
                Undo.FlushUndoRecordObjects();
                var deadline = EditorApplication.timeSinceStartup + 5;
                while (stamp.GetValue(window) != null && EditorApplication.timeSinceStartup < deadline)
                    yield return null;
                Assert.That(stamp.GetValue(window), Is.Null, "The native property-change event must expire the selected receipt.");
                Assert.That(result.text, Does.StartWith("NOT RUN"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(window);
                Selection.objects = selection;
                Undo.RevertAllDownToGroup(group);
                UnityEngine.Object.DestroyImmediate(selected);
                UnityEngine.Object.DestroyImmediate(other);
            }
        }

        [UnityTest]
        public IEnumerator NativeColliderAddAndRemoveExpireOnlyTheSelectedLiveResult()
        {
            if (!Application.isBatchMode || TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected ||
                EditorApplication.isPlayingOrWillChangePlaymode)
                Assert.Ignore("The component event fixture uses an isolated Editor batch.");
            var selection = Selection.objects;
            var first = new GameObject("first");
            var second = new GameObject("second");
            var unrelated = new GameObject("unrelated");
            var window = ScriptableObject.CreateInstance<TeamForgeEditComparisonWindow>();
            GameObject observed = null;
            ChangeGameObjectStructureEventArgs? observedChange = null;
            var sawUnrelated = false;
            void Watch(ref ObjectChangeEventStream stream)
            {
                for (var i = 0; i < stream.length; i++)
                {
                    if (stream.GetEventType(i) != ObjectChangeKind.ChangeGameObjectStructure) continue;
                    stream.GetChangeGameObjectStructureEvent(i, out var change);
#if UNITY_6000_6_OR_NEWER
                    var owner = Resources.EntityIdToObject(change.entityId);
#else
                    var owner = EditorUtility.InstanceIDToObject(change.instanceId);
#endif
                    if (owner == observed) observedChange = change;
                    if (owner == unrelated) sawUnrelated = true;
                }
            }

            Undo.IncrementCurrentGroup();
            var group = Undo.GetCurrentGroup();
            ObjectChangeEvents.changesPublished += Watch;
            try
            {
                Selection.objects = new UnityEngine.Object[] { first, second };
                window.CreateGUI();
                yield return null;
                yield return null;
                Assert.That(Selection.activeGameObject == first || Selection.activeGameObject == second, Is.True);
                observed = Selection.activeGameObject == first ? second : first;
                Assert.That(Selection.Contains(observed), Is.True);
                var stamp = typeof(TeamForgeEditComparisonWindow).GetField("_displayStamp",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var result = window.rootVisualElement.Q<Label>("comparison-result");
                var receipt = new TeamForgeEditComparison.DisplayStamp("editor-A", "epoch", 2, "user-B", "editor-B");
                stamp.SetValue(window, receipt);
                result.text = "MATCH — selected live observation only";
                var before = TeamForgeEditComparisonWindow.ColliderFingerprint(observed);
                sawUnrelated = false;
                Undo.AddComponent<BoxCollider>(unrelated);
                var deadline = EditorApplication.timeSinceStartup + 5;
                while (!sawUnrelated && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(sawUnrelated, Is.True);
                Assert.That(result.text, Does.StartWith("MATCH"));

                observedChange = null;
                var added = Undo.AddComponent<BoxCollider>(observed);
                deadline = EditorApplication.timeSinceStartup + 5;
                while (!observedChange.HasValue && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(observedChange.HasValue, Is.True);
                Assert.That(TeamForgeEditComparisonWindow.ColliderFingerprint(observed), Is.Not.EqualTo(before));
                Assert.That(stamp.GetValue(window), Is.Null);
                Assert.That(result.text, Does.StartWith("NOT RUN"));

                stamp.SetValue(window, receipt);
                result.text = "COPIED";
                observedChange = null;
                Undo.DestroyObjectImmediate(added);
                deadline = EditorApplication.timeSinceStartup + 5;
                while (!observedChange.HasValue && EditorApplication.timeSinceStartup < deadline) yield return null;
                Assert.That(observedChange.HasValue, Is.True);
                Assert.That(Selection.Contains(observed), Is.True);
                Assert.That(TeamForgeEditComparisonWindow.ColliderFingerprint(observed), Is.EqualTo(before));
                Assert.That(stamp.GetValue(window), Is.Null);
                Assert.That(result.text, Does.StartWith("NOT RUN"));

                // Native Undo can publish a property change in the same frame.
                // Replay only the actual structure event, without another edit.
                var removal = observedChange.Value;
                var builder = new ObjectChangeEventStream.Builder(Unity.Collections.Allocator.Temp);
                try
                {
                    builder.PushChangeGameObjectStructureEvent(ref removal);
                    var isolated = builder.ToStream(Unity.Collections.Allocator.Temp);
                    try
                    {
                        stamp.SetValue(window, receipt);
                        result.text = "MATCH";
                        window.OnLocalSelectionEdited(ref isolated);
                        Assert.That(stamp.GetValue(window), Is.Null);
                        Assert.That(result.text, Does.StartWith("NOT RUN"));
                    }
                    finally { isolated.Dispose(); }
                }
                finally { builder.Dispose(); }
            }
            finally
            {
                ObjectChangeEvents.changesPublished -= Watch;
                UnityEngine.Object.DestroyImmediate(window);
                Selection.objects = selection;
                Undo.RevertAllDownToGroup(group);
                UnityEngine.Object.DestroyImmediate(first);
                UnityEngine.Object.DestroyImmediate(second);
                UnityEngine.Object.DestroyImmediate(unrelated);
            }
        }

        [Test]
        public void SelectionComparisonIsOrderIndependentAndNamesChangedGroups()
        {
            var a = Receipt("a");
            var b = Receipt("a");
            b.Context = TeamForgeEditComparison.Fingerprint("second object");
            var c = Receipt("b");
            var d = Receipt("b");
            d.Context = b.Context;
            b.Collider = d.Collider = "-";
            Assert.That(TeamForgeEditComparison.TryCombine(new[] { a, b }, out var first), Is.True);
            Assert.That(TeamForgeEditComparison.TryCombine(new[] { d, c }, out var other), Is.True);
            Assert.That(TeamForgeEditComparison.Compare(first, other, _ => true),
                Does.StartWith("MATCH").And.Contain("2 objects").And.Contain("not covered"));
            other.CopyId = System.Guid.NewGuid().ToString("N");
            var token = TeamForgeEditComparison.Encode(other);
            Assert.That(token.Length, Is.LessThan(TeamForgeEditComparison.MaxCodeLength));
            Assert.That(TeamForgeEditComparison.TryDecode(token, out var decoded), Is.True);
            Assert.That(decoded.SelectionSize, Is.EqualTo(2));
            Assert.That(decoded.PartialCollider, Is.True);
            Assert.That(TeamForgeEditComparison.Encode(decoded), Is.EqualTo(token));
            decoded.PartialCollider = false;
            Assert.That(TeamForgeEditComparison.TryDecode(TeamForgeEditComparison.Encode(decoded), out var coverageDiffers), Is.True);
            Assert.That(TeamForgeEditComparison.Compare(first, coverageDiffers, _ => true),
                Does.StartWith("DIFFERENT").And.Contain("Collider coverage"));

            Assert.That(TeamForgeEditComparison.TryDecode(token.Substring(0, token.Length - 4) + ".02.1", out _), Is.False);
            Assert.That(TeamForgeEditComparison.TryDecode(token.Substring(0, token.Length - 1) + "x", out _), Is.False);

            c.Collider = TeamForgeEditComparison.Fingerprint("changed supported Collider");
            Assert.That(TeamForgeEditComparison.TryCombine(new[] { c, d }, out other), Is.True);
            Assert.That(TeamForgeEditComparison.Compare(first, other, _ => true),
                Does.StartWith("DIFFERENT").And.Contain("Collider").And.Contain("not covered"));

            d.Context = TeamForgeEditComparison.Fingerprint("some unrelated object");
            Assert.That(TeamForgeEditComparison.TryCombine(new[] { c, d }, out other), Is.True);
            Assert.That(TeamForgeEditComparison.Compare(first, other, _ => true), Does.StartWith("NOT COMPARABLE"));
        }

        [Test]
        public void SelectionComparisonRefusesDuplicateMixedRevisionOrMixedConnection()
        {
            var a = Receipt("one connection");
            var b = Receipt("one connection");
            Assert.That(TeamForgeEditComparison.TryCombine(new[] { a, b }, out _), Is.False);
            b.Context = TeamForgeEditComparison.Fingerprint("another object");
            b.Revision++;
            Assert.That(TeamForgeEditComparison.TryCombine(new[] { a, b }, out _), Is.False);
            b.Revision = a.Revision;
            b.Connection = Receipt("different connection").Connection;
            Assert.That(TeamForgeEditComparison.TryCombine(new[] { a, b }, out _), Is.False);
            Assert.That(TeamForgeEditComparison.TryCombine(new TeamForgeEditComparison.Receipt[17], out _), Is.False);
        }

        [TestCase(2)]
        [TestCase(16)]
        public void MultiObjectBatchPinsSelectionAndRequiresSaveAndReconnect(int count)
        {
            var batch = new TeamForgeEditComparisonBatch();
            var local = new TeamForgeEditComparison.Receipt[count];
            var peer = new TeamForgeEditComparison.Receipt[count];
            for (var i = 0; i < count; i++)
            {
                local[i] = Receipt("editor-a");
                peer[i] = Receipt("editor-b");
                local[i].Context = peer[i].Context = TeamForgeEditComparison.Fingerprint("selected object " + i);
            }
            local[0].Collider = peer[0].Collider = "-";
            bool Record(bool reopened = false)
            {
                Assert.That(TeamForgeEditComparison.TryCombine(local, out var ours), Is.True);
                Assert.That(TeamForgeEditComparison.TryCombine(peer, out var theirs), Is.True);
                theirs.CopyId = System.Guid.NewGuid().ToString("N");
                Assert.That(TeamForgeEditComparison.TryDecode(TeamForgeEditComparison.Encode(theirs), out var decoded), Is.True);
                return batch.TryRecord(batch.Next, "selection fingerprint", ours, decoded, _ => true, reopened ? 1 : 0, out _, TestCandidateKey);
            }

            Assert.That(Record(), Is.True);
            foreach (var selected in local) selected.Revision++;
            foreach (var selected in peer) selected.Revision++;
            local[1].Collider = peer[1].Collider = TeamForgeEditComparison.Fingerprint("changed with partial coverage");
            Assert.That(Record(), Is.False, "Partial Collider coverage alone must not qualify an edit.");
            local[1].Pose = peer[1].Pose = TeamForgeEditComparison.Fingerprint("edited pose");
            var selectedContext = local[1].Context;
            local[1].Context = peer[1].Context = TeamForgeEditComparison.Fingerprint("another object");
            Assert.That(Record(), Is.False, "A different selection of the same size still does not match.");
            local[1].Context = peer[1].Context = selectedContext;
            System.Array.Reverse(local);
            Assert.That(Record(), Is.True, "Selection order does not change the batch.");
            Assert.That(Record(), Is.False, "A clean reopen witness is required.");
            Assert.That(Record(reopened: true), Is.True);
            Assert.That(Record(), Is.False, "Reusing the same local connection does not prove reconnect.");
            foreach (var selected in local) selected.Connection = Receipt("editor-a-reconnected").Connection;
            Assert.That(Record(), Is.True);
            Assert.That(batch.Complete, Is.True);
            Assert.That(batch.Summary(), Does.Contain("After local reconnect: MATCH OBSERVED (some Collider configurations not covered)")
                .And.Contain("Selected objects: " + count + "\n").And.Contain("Observed edit groups: Transform\n"));
        }

        [Test]
        public void BatchRequiresObservedEditCleanReopenAndNewConnectionToSamePeer()
        {
            var batch = new TeamForgeEditComparisonBatch();
            var local = Receipt("original-host");
            var peer = Receipt("original-guest");
            bool Record(bool reopened = false, string key = "private case key") =>
                batch.TryRecord(batch.Next, key, local, peer, _ => true, reopened ? 1 : 0, out _, TestCandidateKey);

            Assert.That(Record(), Is.False, "Old observation tokens remain comparable but cannot be recorded.");
            peer.CopyId = System.Guid.NewGuid().ToString("N");
            Assert.That(Record(), Is.True);
            var baselineCopy = peer.CopyId;
            peer.CopyId = System.Guid.NewGuid().ToString("N");
            local.Revision = peer.Revision = local.Revision + 1;
            Assert.That(Record(), Is.False, "Unrelated revision does not prove an edit.");
            local.Pose = "changed";
            Assert.That(Record(), Is.False, "Both Editors must see the changed value.");
            peer.Pose = local.Pose;
            peer.CopyId = baselineCopy;
            Assert.That(Record(), Is.False, "A recorded peer code cannot be reused.");
            peer.CopyId = System.Guid.NewGuid().ToString("N");
            Assert.That(Record(key: "unrelated selection"), Is.False);
            Assert.That(Record(), Is.True);
            Assert.That(Record(reopened: true), Is.False, "After-edit code cannot be reused at reopen.");
            peer.CopyId = System.Guid.NewGuid().ToString("N");
            Assert.That(Record(), Is.False, "A clean Scene-open event is required.");
            Assert.That(Record(reopened: true), Is.True);
            local.Connection = "new-host";
            Assert.That(Record(), Is.False, "Reopen code cannot be reused at reconnect.");
            local.Connection = Receipt("original-host").Connection;
            peer.CopyId = System.Guid.NewGuid().ToString("N");
            Assert.That(Record(), Is.False, "An unchanged connection is not a reconnect.");
            local.Connection = "new-host";
            peer.Connection = "replacement-guest";
            Assert.That(Record(), Is.False, "Do not silently substitute a different peer.");
            peer.Connection = Receipt("original-guest").Connection;
            local.Context = peer.Context = "replacement authority";
            Assert.That(Record(), Is.False, "A new authority is not a transport-only reconnect.");
            local.Context = peer.Context = Receipt("original-host").Context;
            Assert.That(Record(), Is.True);
            Assert.That(batch.Complete, Is.True);
            Assert.That(batch.Summary(), Does.Contain("After local reconnect: MATCH OBSERVED")
                .And.Not.Contain("private case key").And.Not.Contain("new-host"));
        }

        [Test]
        public void BatchReportsComparableDifferencesAndRetainsThemAcrossMatchingRetries()
        {
            var batch = new TeamForgeEditComparisonBatch();
            var local = Receipt("original-host");
            var peer = Receipt("original-guest");
            bool Record(long reopened = 0, bool present = true, string key = "private case") =>
                batch.TryRecord(batch.Next, key, local, peer, _ => present, reopened, out _, TestCandidateKey);
            void Copy() => peer.CopyId = System.Guid.NewGuid().ToString("N");

            Copy();
            peer.Pose = "private different pose";
            Assert.That(Record(present: false), Is.False);
            peer.Revision--;
            Assert.That(Record(), Is.False);
            Assert.That(batch.Summary(), Does.Contain("Before edit: NOT RUN"));
            peer.Revision++;
            Assert.That(Record(), Is.False);
            Assert.That(batch.Summary(), Does.Contain("Before edit: DIFFERENT").And.Contain("Transform"));
            peer.Pose = local.Pose;
            Assert.That(Record(), Is.False, "A recorded discrepancy consumes that copy, too.");
            Copy();
            Assert.That(Record(key: "another selection"), Is.False);
            Assert.That(Record(), Is.True);
            peer.Revision = ++local.Revision;
            Copy();
            peer.Hierarchy = "private different hierarchy";
            peer.Connection = "replacement";
            Assert.That(Record(), Is.False);
            Assert.That(batch.Summary(), Does.Contain("After edit: NOT RUN"));
            peer.Connection = Receipt("original-guest").Connection;
            Assert.That(Record(), Is.False);
            Assert.That(batch.Summary(), Does.Contain("After edit: DIFFERENT").And.Contain("Hierarchy"));
            local.Hierarchy = peer.Hierarchy;
            Copy();
            Assert.That(Record(), Is.True);

            Copy();
            local.Hierarchy = "another state";
            Assert.That(Record(), Is.False);
            Assert.That(batch.Summary(), Does.Contain("After local save/reopen: NOT RUN"));
            Assert.That(Record(reopened: 1), Is.False);
            Assert.That(batch.Summary(), Does.Contain("After local save/reopen: DIFFERENT — Hierarchy"));
            peer.Hierarchy = local.Hierarchy;
            Copy();
            Assert.That(Record(reopened: 1), Is.False, "A local mismatch already disqualified this reopen.");
            Assert.That(batch.Summary(), Does.Contain("After local save/reopen: DIFFERENT"));
            Assert.That(Record(reopened: 2), Is.False);
            Assert.That(batch.Summary(), Does.Contain("After local save/reopen: STATE CHANGED"));
            peer.Hierarchy = local.Hierarchy = "private different hierarchy";
            Copy();
            Assert.That(Record(reopened: 2), Is.False, "Correction after a disproved reopen is not persistence.");
            Assert.That(Record(reopened: 3), Is.True);
            Copy();
            peer.Collider = "-";
            Assert.That(Record(), Is.False);
            Assert.That(batch.Summary(), Does.Contain("After local reconnect: NOT RUN"));
            local.Connection = "reconnected-host";
            Assert.That(Record(), Is.False);
            Assert.That(batch.Summary(), Does.Contain("After local reconnect: DIFFERENT").And.Contain("Collider coverage"));
            peer.Collider = local.Collider;
            Copy();
            Assert.That(Record(), Is.True);
            Assert.That(batch.Complete, Is.True);
            Assert.That(batch.Summary(), Does.Contain("After local reconnect: MATCH OBSERVED")
                .And.Contain("Transform").And.Contain("Hierarchy").And.Contain("STATE CHANGED").And.Contain("Collider coverage")
                .And.Not.Contain("private").And.Not.Contain(peer.CopyId).And.Not.Contain(peer.Connection).And.Not.Contain(local.Connection));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CorrectedLocalValueNeedsAnotherReconnectButLiveCompareRemainsAvailable(bool peerAlsoChanged)
        {
            var batch = new TeamForgeEditComparisonBatch();
            var local = Receipt("host");
            var peer = Receipt("guest");
            bool Record()
            {
                peer.CopyId = System.Guid.NewGuid().ToString("N");
                return batch.TryRecord(batch.Next, "case", local, peer, _ => true, 1, out _, TestCandidateKey);
            }

            local.Revision = peer.Revision = 10;
            Assert.That(Record(), Is.True);
            local.Revision = peer.Revision = 11;
            local.Hierarchy = peer.Hierarchy = "edited";
            Assert.That(Record(), Is.True);
            Assert.That(Record(), Is.True);
            local.Connection = Receipt("first reconnect").Connection;
            local.Revision = peer.Revision = 12;
            local.Hierarchy = "changed while disconnected";
            if (peerAlsoChanged) peer.Hierarchy = local.Hierarchy;
            Assert.That(Record(), Is.False);
            var discrepancy = peerAlsoChanged ? "STATE CHANGED" : "DIFFERENT";
            var failed = batch.Summary();
            Assert.That(failed, Does.Contain("After local reconnect: " + discrepancy));

            local.Revision = peer.Revision = 13;
            local.Hierarchy = peer.Hierarchy = "edited";
            Assert.That(TeamForgeEditComparison.Compare(local, peer, _ => true), Does.StartWith("MATCH"));
            Assert.That(Record(), Is.False, "Correcting the edit does not demonstrate a new reconnect.");
            Assert.That(batch.Summary(), Is.EqualTo(failed));
            local.Connection = Receipt("second reconnect").Connection;
            Assert.That(Record(), Is.True);
            Assert.That(batch.Summary(), Does.Contain("After local reconnect: MATCH OBSERVED")
                .And.Contain("last discrepancy before retry: " + discrepancy));
        }

        [Test]
        public void ComparisonRequiresUsableOpaqueConnections()
        {
            Assert.That(TeamForgeEditComparison.UsableConnection("editor A"), Is.True);
            Assert.That(TeamForgeEditComparison.UsableConnection(new string('a', 128)), Is.True);
            foreach (var invalid in new[] { null, "", "  ", "editor\nA", new string('a', 129) })
                Assert.That(TeamForgeEditComparison.UsableConnection(invalid), Is.False);
        }

        [Test]
        public void ReopenEvidenceRequiresFreshSaveAndKeepsPeerOnlyRetryComparable()
        {
            var events = new TeamForgeEditComparisonReopenEvidence();
            events.Opened(true);
            Assert.That(events.Current, Is.Zero);
            events.Saved();
            events.Opened(false);
            events.Opened(true);
            Assert.That(events.Current, Is.Zero, "A dirty open cannot lend its save to the next open.");
            events.Saved();
            events.Opened(true);
            var earlier = events.Current;
            Assert.That(earlier, Is.Positive);
            events.Opened(true);
            Assert.That(events.Current, Is.Zero, "A second open alone supplies no save witness.");
            events.Saved();
            events.Invalidate();
            events.Opened(true);
            Assert.That(events.Current, Is.Zero, "A save from before the edited observation is not eligible.");

            var batch = new TeamForgeEditComparisonBatch();
            var local = Receipt("original-host");
            var peer = Receipt("original-guest");
            bool Record()
            {
                peer.CopyId = System.Guid.NewGuid().ToString("N");
                return batch.TryRecord(batch.Next, "case", local, peer, _ => true, events.Current, out _, TestCandidateKey);
            }

            Assert.That(Record(), Is.True);
            local.Revision = peer.Revision = local.Revision + 1;
            local.Pose = peer.Pose = "edited";
            Assert.That(Record(), Is.True);
            events.Saved();
            events.Opened(true);
            Assert.That(events.Current, Is.GreaterThan(earlier));
            peer.Pose = "different peer only";
            Assert.That(Record(), Is.False);
            peer.Pose = local.Pose;
            Assert.That(Record(), Is.True, "A peer-only difference did not disprove the locally reopened value.");
            Assert.That(batch.Summary(), Does.Contain("last discrepancy before retry"));
        }

        [Test]
        public void WindowCountsOnlyFreshSaveAndReopenEventsForItsTrackedScene()
        {
            for (var i = 0; i < SceneManager.sceneCount; i++)
                if (SceneManager.GetSceneAt(i).isDirty) Assert.Ignore("Restore or save dirty Scenes before running this fixture.");
            var originalSetup = EditorSceneManager.GetSceneManagerSetup();
            var anchorPath = "Assets/__TeamForgeReopen_" + System.Guid.NewGuid().ToString("N") + ".unity";
            var targetPath = "Assets/__TeamForgeReopen_" + System.Guid.NewGuid().ToString("N") + ".unity";
            var otherPath = "Assets/__TeamForgeReopen_" + System.Guid.NewGuid().ToString("N") + ".unity";
            var window = ScriptableObject.CreateInstance<TeamForgeEditComparisonWindow>();
            Scene target = default, other = default;
            try
            {
                using (TeamForgeRemoteApplyScope.Enter())
                {
                    // Unity refuses additive Scene creation while an untitled
                    // Scene is open. Start with our own saved, disposable anchor.
                    var anchor = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    Assert.That(EditorSceneManager.SaveScene(anchor, anchorPath), Is.True);
                    target = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                    Assert.That(EditorSceneManager.SaveScene(target, targetPath), Is.True);
                    window.TrackSceneForReopen(target);
                    Assert.That(EditorSceneManager.CloseScene(target, true), Is.True);
                    target = EditorSceneManager.OpenScene(targetPath, OpenSceneMode.Additive);
                    Assert.That(window.ReopenEvidenceFor(target), Is.Zero, "The initial save preceded the edited checkpoint.");

                    other = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                    Assert.That(EditorSceneManager.SaveScene(other, otherPath), Is.True);
                    Assert.That(EditorSceneManager.CloseScene(target, true), Is.True);
                    target = EditorSceneManager.OpenScene(targetPath, OpenSceneMode.Additive);
                    Assert.That(window.ReopenEvidenceFor(target), Is.Zero, "Saving another Scene cannot qualify.");

                    Assert.That(EditorSceneManager.MarkSceneDirty(target), Is.True);
                    Assert.That(EditorSceneManager.SaveScene(target), Is.True);
                    Assert.That(window.ReopenEvidenceFor(target), Is.Zero, "Save alone is not a clean reopen.");
                    Assert.That(EditorSceneManager.CloseScene(target, true), Is.True);
                    target = EditorSceneManager.OpenScene(targetPath, OpenSceneMode.Additive);
                    var first = window.ReopenEvidenceFor(target);
                    Assert.That(first, Is.Positive);
                    Assert.That(window.ReopenEvidenceFor(other), Is.Zero);
                    Assert.That(EditorSceneManager.CloseScene(target, true), Is.True);
                    target = EditorSceneManager.OpenScene(targetPath, OpenSceneMode.Additive);
                    Assert.That(window.ReopenEvidenceFor(target), Is.Zero, "A second open cannot reuse the earlier save.");
                    Assert.That(EditorSceneManager.MarkSceneDirty(target), Is.True);
                    Assert.That(EditorSceneManager.SaveScene(target), Is.True);
                    Assert.That(EditorSceneManager.CloseScene(target, true), Is.True);
                    target = EditorSceneManager.OpenScene(targetPath, OpenSceneMode.Additive);
                    Assert.That(window.ReopenEvidenceFor(target), Is.GreaterThan(first));
                }
            }
            finally
            {
                Object.DestroyImmediate(window);
                using (TeamForgeRemoteApplyScope.Enter())
                {
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    AssetDatabase.DeleteAsset(targetPath);
                    AssetDatabase.DeleteAsset(otherPath);
                    AssetDatabase.DeleteAsset(anchorPath);
                    if (originalSetup.Length > 0 && System.Array.TrueForAll(originalSetup, scene => !string.IsNullOrEmpty(scene.path)))
                        EditorSceneManager.RestoreSceneManagerSetup(originalSetup);
                }
            }
        }

        [Test]
        public void BatchBoundsRetriesAndDoesNotAdvanceOnDisagreement()
        {
            var batch = new TeamForgeEditComparisonBatch();
            var local = Receipt("original-host");
            var peer = Receipt("original-guest");
            peer.Visual = "different";
            for (var i = 0; i < 128; i++)
            {
                peer.CopyId = System.Guid.NewGuid().ToString("N");
                Assert.That(batch.TryRecord(batch.Next, "case", local, peer, _ => true, 0, out var detail, TestCandidateKey), Is.False);
                Assert.That(detail, Does.StartWith("DIFFERENT"));
            }
            peer.CopyId = System.Guid.NewGuid().ToString("N");
            peer.Visual = local.Visual;
            Assert.That(batch.TryRecord(batch.Next, "case", local, peer, _ => true, 0, out var limit, TestCandidateKey), Is.False);
            Assert.That(limit, Does.Contain("reset"));
            Assert.That(batch.Next, Is.EqualTo(TeamForgeEditComparisonBatch.Checkpoint.BeforeEdit));
            Assert.That(batch.Summary(), Does.Contain("renderer/mesh presence").And.Not.Contain("MATCH OBSERVED"));
        }

        [Test]
        public void KeptReportPreservesUnfinishedAndDifferentBatchesWithoutRawCodes()
        {
            var report = new TeamForgeEditComparisonReport();
            var batch = new TeamForgeEditComparisonBatch();
            var local = Receipt("private-host");
            var peer = Receipt("private-guest");
            peer.CopyId = System.Guid.NewGuid().ToString("N");
            Assert.That(report.TryKeep(batch), Is.False);
            Assert.That(batch.TryRecord(batch.Next, "private-case", local, peer, _ => false, 0, out _, TestCandidateKey), Is.False);
            Assert.That(report.TryKeep(batch), Is.False);
            Assert.That(batch.TryRecord(batch.Next, "private-case", local, peer, _ => true, 0, out _, TestCandidateKey), Is.True);
            Assert.That(report.TryKeep(batch), Is.True);

            var different = new TeamForgeEditComparisonBatch();
            peer.Pose = TeamForgeEditComparison.Fingerprint("private-different-pose");
            Assert.That(different.TryRecord(different.Next, "private-case", local, peer, _ => true, 0, out _, TestCandidateKey), Is.False);
            Assert.That(report.TryKeep(different), Is.True);
            var summary = report.Summary();
            Assert.That(summary, Does.Contain("Batch 1").And.Contain("Batch 2").And.Contain("Before edit: MATCH OBSERVED")
                .And.Contain("After edit: NOT RUN").And.Contain("Before edit: DIFFERENT").And.Contain("Transform")
                .And.Not.Contain(peer.CopyId).And.Not.Contain("private"));
        }

        [TestCase(true, false, false, "Hierarchy")]
        [TestCase(false, true, false, "Transform")]
        [TestCase(false, false, true, "Collider")]
        [TestCase(true, true, true, "Hierarchy, Transform, Collider")]
        public void KeptBatchReportsOnlyConfirmedEditGroupsAfterRestore(bool rename, bool move, bool resize, string groups)
        {
            var batch = new TeamForgeEditComparisonBatch();
            var local = Receipt("private-host");
            var peer = Receipt("private-guest");
            bool Record(long reopen = 0)
            {
                peer.CopyId = System.Guid.NewGuid().ToString("N");
                return batch.TryRecord(batch.Next, "private-case", local, peer, _ => true, reopen, out _, TestCandidateKey);
            }

            Assert.That(batch.Summary(), Does.Not.Contain("Selected objects:"));
            Assert.That(Record(), Is.True);
            peer.Revision = ++local.Revision;
            if (rename) local.Hierarchy = peer.Hierarchy = "private rename";
            if (move) local.Pose = peer.Pose = "private move";
            if (resize) local.Collider = peer.Collider = "private radius";
            local.Visual = "private mesh";
            Assert.That(Record(), Is.False);
            Assert.That(batch.Summary(), Does.Contain("After edit: DIFFERENT").And.Not.Contain("Observed edit groups:"));

            peer.Visual = local.Visual;
            Assert.That(Record(), Is.True);
            Assert.That(Record(1), Is.True);
            local.Connection = "private-reconnect";
            Assert.That(Record(), Is.True);
            var report = new TeamForgeEditComparisonReport();
            Assert.That(report.TryKeep(batch), Is.True);
            var restored = new TeamForgeEditComparisonReport();
            Assert.That(restored.TryRestore(report.Export(), report.CandidateKey), Is.True);
            Assert.That(restored.Summary(), Does.Contain("Selected objects: 1\n")
                .And.Contain("Observed edit groups: " + groups + "\n").And.Contain("last discrepancy before retry")
                .And.Not.Contain("private").And.Not.Contain(peer.CopyId).And.Not.Contain(TestCandidateKey));
        }

        [Test]
        public void KeptReportRejectsDifferentCandidateAfterRestoreWithoutDiscardingEitherBatch()
        {
            var report = new TeamForgeEditComparisonReport();
            var otherKey = TeamForgeEditComparisonReport.KeyForLabel("source-candidate-B");
            TeamForgeEditComparisonBatch Record(string key)
            {
                var batch = new TeamForgeEditComparisonBatch();
                var local = Receipt("host");
                var peer = Receipt("guest");
                peer.CopyId = System.Guid.NewGuid().ToString("N");
                Assert.That(batch.TryRecord(batch.Next, "case", local, peer, _ => true, 0, out _, key), Is.True);
                return batch;
            }
            Assert.That(TeamForgeEditComparisonReport.KeyForLabel(" source-candidate-A "), Is.EqualTo(TestCandidateKey));
            var first = Record(TestCandidateKey);
            Assert.That(report.TryKeep(first), Is.True);
            var original = report.Summary();
            var restored = new TeamForgeEditComparisonReport();
            Assert.That(restored.TryRestore(report.Export(), "invalid key"), Is.False);
            Assert.That(restored.TryRestore(report.Export(), report.CandidateKey), Is.True);
            var second = Record(otherKey);
            Assert.That(restored.TryKeep(second), Is.False);
            Assert.That(restored.Summary(), Is.EqualTo(original)
                .And.Not.Contain(TestCandidateKey).And.Not.Contain("source-candidate-A"));
            Assert.That(second.HasObservations, Is.True);
            Assert.That(restored.TryKeep(Record(TestCandidateKey)), Is.True);
            restored.Clear();
            Assert.That(restored.TryKeep(second), Is.True);
            Assert.That(restored.CandidateKey, Is.EqualTo(otherKey));

            var legacy = new TeamForgeEditComparisonReport();
            Assert.That(legacy.TryRestore(report.Export(), null), Is.True);
            Assert.That(legacy.IsLegacy, Is.True);
            Assert.That(legacy.Summary(), Is.EqualTo(original));
            Assert.That(legacy.TryKeep(first), Is.False);
        }

        [Test]
        public void CandidateReportPinComesFromConsumedObservationNotCurrentInput()
        {
            var batch = new TeamForgeEditComparisonBatch();
            var local = Receipt("host");
            var peer = Receipt("guest");
            peer.CopyId = System.Guid.NewGuid().ToString("N");
            peer.Pose = "different";
            Assert.That(batch.TryRecord(batch.Next, "case", local, peer, _ => false, 0, out _, TestCandidateKey), Is.False);
            Assert.That(batch.CandidateKey, Is.Null);
            Assert.That(batch.TryRecord(batch.Next, "case", local, peer, _ => true, 0, out _, TestCandidateKey), Is.False);
            Assert.That(batch.HasObservations, Is.True, "A comparable mismatch is retained and pins its candidate.");
            Assert.That(batch.CandidateKey, Is.EqualTo(TestCandidateKey));
            peer.CopyId = System.Guid.NewGuid().ToString("N");
            peer.Pose = local.Pose;
            var other = TeamForgeEditComparisonReport.KeyForLabel("source-candidate-B");
            Assert.That(batch.TryRecord(batch.Next, "case", local, peer, _ => true, 0, out _, other), Is.False);
            Assert.That(batch.TryRecord(batch.Next, "case", local, peer, _ => true, 0, out _, TestCandidateKey), Is.True);
        }

        [Test]
        public void CompareEditsStartsWithEmptyReportAndUnavailableCopy()
        {
            var key = TeamForgeEditComparisonWindow.ReportSessionKey;
            var previous = SessionState.GetString(key, string.Empty);
            SessionState.EraseString(key);
            var window = ScriptableObject.CreateInstance<TeamForgeEditComparisonWindow>();
            try
            {
                window.CreateGUI();
                Assert.That(window.rootVisualElement.Q<Label>("kept-batch-count").text, Is.EqualTo("Kept batches: 0"));
                Assert.That(window.rootVisualElement.Q<Button>("keep-edit-batch").enabledSelf, Is.False);
                Assert.That(window.rootVisualElement.Q<Button>("copy-kept-batches").enabledSelf, Is.False);
            }
            finally
            {
                Object.DestroyImmediate(window);
                RestoreReportSession(key, previous);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DiscardCurrentBatchRequiresConfirmationForRecordedObservations(bool different)
        {
            var key = TeamForgeEditComparisonWindow.ReportSessionKey;
            var previous = SessionState.GetString(key, string.Empty);
            TeamForgeEditComparisonWindow window = null;
            try
            {
                var kept = new TeamForgeEditComparisonReport();
                var keptBatch = new TeamForgeEditComparisonBatch();
                var local = Receipt("host");
                var peer = Receipt("guest");
                peer.CopyId = System.Guid.NewGuid().ToString("N");
                Assert.That(keptBatch.TryRecord(keptBatch.Next, "kept", local, peer, _ => true, 0, out _, TestCandidateKey), Is.True);
                Assert.That(kept.TryKeep(keptBatch), Is.True);
                TeamForgeEditComparisonWindow.SaveKeptReport(kept);
                var originalKept = SessionState.GetString(key, string.Empty);

                var current = new TeamForgeEditComparisonBatch();
                peer.CopyId = System.Guid.NewGuid().ToString("N");
                if (different) peer.Pose = "different pose in the current batch";
                Assert.That(current.TryRecord(current.Next, "current", local, peer, _ => true, 0, out _, TestCandidateKey), Is.EqualTo(!different));
                Assert.That(current.HasObservations, Is.True, "Both a match and a recorded difference are evidence.");
                window = ScriptableObject.CreateInstance<TeamForgeEditComparisonWindow>();
                var field = typeof(TeamForgeEditComparisonWindow).GetField("_batch",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                Assert.That(field, Is.Not.Null);
                field.SetValue(window, current);
                window.CreateGUI();
                var summary = window.rootVisualElement.Q<Label>("batch-summary");
                var code = window.rootVisualElement.Q<TextField>("peer-observation");
                code.SetValueWithoutNotify("temporary comparison input");
                var original = summary.text;
                Assert.That(original, Does.Contain(different ? "Before edit: DIFFERENT" : "Before edit: MATCH OBSERVED"));

                var prompts = 0;
                window.DiscardCurrentBatch(() => { prompts++; return false; });
                Assert.That(prompts, Is.EqualTo(1));
                Assert.That(summary.text, Is.EqualTo(original));
                Assert.That(code.value, Is.EqualTo("temporary comparison input"));
                Assert.That(SessionState.GetString(key, string.Empty), Is.EqualTo(originalKept));

                window.DiscardCurrentBatch(() => { prompts++; return true; });
                Assert.That(prompts, Is.EqualTo(2));
                Assert.That(summary.text, Does.Contain("Before edit: NOT RUN"));
                Assert.That(code.value, Is.Empty);
                Assert.That(window.rootVisualElement.Q<Label>("kept-batch-count").text, Is.EqualTo("Kept batches: 1"));
                Assert.That(SessionState.GetString(key, string.Empty), Is.EqualTo(originalKept));

                code.SetValueWithoutNotify("scratch input");
                window.DiscardCurrentBatch(() => { prompts++; return false; });
                Assert.That(prompts, Is.EqualTo(2), "No prompt is needed on an empty batch.");
                Assert.That(code.value, Is.Empty);
            }
            finally
            {
                if (window != null) Object.DestroyImmediate(window);
                RestoreReportSession(key, previous);
            }
        }

        [Test]
        public void KeptSummaryReopensInTheSameEditorSessionAndClearsExplicitly()
        {
            var key = TeamForgeEditComparisonWindow.ReportSessionKey;
            var previous = SessionState.GetString(key, string.Empty);
            TeamForgeEditComparisonWindow window = null;
            try
            {
                var report = new TeamForgeEditComparisonReport();
                var batch = new TeamForgeEditComparisonBatch();
                var local = Receipt("private-host");
                var peer = Receipt("private-guest");
                peer.CopyId = System.Guid.NewGuid().ToString("N");
                Assert.That(batch.TryRecord(batch.Next, "private-case", local, peer, _ => true, 0, out _, TestCandidateKey), Is.True);
                Assert.That(report.TryKeep(batch), Is.True);
                TeamForgeEditComparisonWindow.SaveKeptReport(report);
                Assert.That(SessionState.GetString(key, string.Empty),
                    Does.Contain("MATCH OBSERVED").And.Not.Contain(peer.CopyId).And.Not.Contain("private"));

                window = ScriptableObject.CreateInstance<TeamForgeEditComparisonWindow>();
                window.CreateGUI();
                Assert.That(window.rootVisualElement.Q<Label>("kept-batch-count").text, Is.EqualTo("Kept batches: 1"));
                Assert.That(window.rootVisualElement.Q<Button>("copy-kept-batches").enabledSelf, Is.True);
                Assert.That(window.rootVisualElement.Q<Label>("batch-summary").text, Does.Not.Contain("MATCH OBSERVED"));

                report.Clear();
                TeamForgeEditComparisonWindow.SaveKeptReport(report);
                Assert.That(SessionState.GetString(key, string.Empty), Is.Empty);
                Object.DestroyImmediate(window);

                var legacy = UnityEngine.JsonUtility.ToJson(new LegacyKeptReport { summaries = new[] { batch.Summary() } });
                SessionState.SetString(key, legacy);
                window = ScriptableObject.CreateInstance<TeamForgeEditComparisonWindow>();
                window.CreateGUI();
                Assert.That(window.rootVisualElement.Q<Label>("kept-batch-count").text, Does.Contain("earlier Test Lab version"));
                Assert.That(window.rootVisualElement.Q<Button>("copy-kept-batches").enabledSelf, Is.True);
                Assert.That(window.rootVisualElement.Q<Button>("keep-edit-batch").enabledSelf, Is.False);
                Assert.That(SessionState.GetString(key, string.Empty), Is.EqualTo(legacy));
                Object.DestroyImmediate(window);

                SessionState.SetString(key, "{");
                window = ScriptableObject.CreateInstance<TeamForgeEditComparisonWindow>();
                window.CreateGUI();
                Assert.That(window.rootVisualElement.Q<Label>("kept-batch-count").text, Is.EqualTo("Kept batches: 0"));
                Assert.That(SessionState.GetString(key, string.Empty), Is.Empty);
            }
            finally
            {
                if (window != null) Object.DestroyImmediate(window);
                RestoreReportSession(key, previous);
            }
        }

        [System.Serializable]
        private sealed class LegacyKeptReport
        {
            public string[] summaries;
        }

        private static void RestoreReportSession(string key, string previous)
        {
            if (string.IsNullOrEmpty(previous)) SessionState.EraseString(key);
            else SessionState.SetString(key, previous);
        }

        [Test]
        public void KeptReportCapacityDoesNotDiscardTheCurrentBatch()
        {
            var report = new TeamForgeEditComparisonReport();
            for (var i = 0; i <= TeamForgeEditComparisonReport.MaxBatches; i++)
            {
                var batch = new TeamForgeEditComparisonBatch();
                var local = Receipt("host");
                var peer = Receipt("guest");
                peer.CopyId = System.Guid.NewGuid().ToString("N");
                Assert.That(batch.TryRecord(batch.Next, "case", local, peer, _ => true, 0, out _, TestCandidateKey), Is.True);
                Assert.That(report.TryKeep(batch), Is.EqualTo(i < TeamForgeEditComparisonReport.MaxBatches));
                if (i < TeamForgeEditComparisonReport.MaxBatches) continue;
                Assert.That(report.Count, Is.EqualTo(TeamForgeEditComparisonReport.MaxBatches));
                Assert.That(batch.HasObservations, Is.True);
                report.Clear();
                Assert.That(report.Count, Is.Zero);
                Assert.That(report.TryKeep(batch), Is.True);
            }
            Assert.That(report.Summary(), Does.Contain("Batch 1").And.Not.Contain("Batch 2"));
        }

        [Test]
        public void ComparisonCodeCarriesOnlyFingerprintsAndRoundTripsLargeRevision()
        {
            var original = Receipt("private peer name");
            var code = TeamForgeEditComparison.Encode(original);
            Assert.That(code.Length, Is.LessThan(TeamForgeEditComparison.MaxCodeLength));
            Assert.That(code, Does.Not.Contain("private peer name").And.Not.Contain("same hierarchy"));
            Assert.That(TeamForgeEditComparison.TryDecode(code, out var decoded), Is.True);
            Assert.That(TeamForgeEditComparison.Encode(decoded), Is.EqualTo(code));
            Assert.That(decoded.Revision, Is.EqualTo(original.Revision));
            Assert.That(TeamForgeEditComparison.Fingerprint("A", "BC"), Is.Not.EqualTo(TeamForgeEditComparison.Fingerprint("AB", "C")));
            Assert.That(TeamForgeEditComparison.TryDecode(new string('x', 513), out _), Is.False);
            Assert.That(TeamForgeEditComparison.TryDecode(code.Replace(".9007199254740991.", ".9223372036854775808."), out _), Is.False);
            Assert.That(TeamForgeEditComparison.TryDecode(code + ".", out _), Is.False);
            original.CopyId = System.Guid.NewGuid().ToString("N");
            Assert.That(TeamForgeEditComparison.TryDecode(TeamForgeEditComparison.Encode(original), out var copy), Is.True);
            Assert.That(copy.CopyId, Is.EqualTo(original.CopyId));
            var withCopyId = TeamForgeEditComparison.Encode(original);
            Assert.That(TeamForgeEditComparison.TryDecode(withCopyId + ".", out _), Is.False);
            Assert.That(TeamForgeEditComparison.TryDecode(withCopyId.Substring(0, withCopyId.Length - 1), out _), Is.False);
            Assert.That(TeamForgeEditComparison.TryDecode(withCopyId.Substring(0, withCopyId.Length - 1) + "z", out _), Is.False);
            Assert.That(TeamForgeEditComparison.TryDecode(code.Replace(".9007199254740991.", ".09007199254740991."), out _), Is.False);
            Assert.That(TeamForgeEditComparison.TryDecode(code.Replace(".9007199254740991.", ".9007199254740991\0."), out _), Is.False);
        }

        [Test]
        public void ComparisonRejectsOwnDisconnectedDifferentTargetAndOldRevisionCodes()
        {
            var local = Receipt("host");
            var peer = Receipt("guest");
            bool Present(string connection) => connection == peer.Connection;
            Assert.That(TeamForgeEditComparison.Compare(local, peer, Present), Does.StartWith("MATCH"));
            Assert.That(TeamForgeEditComparison.Compare(local, local, _ => true), Does.StartWith("NOT COMPARABLE"));
            Assert.That(TeamForgeEditComparison.Compare(local, peer, _ => false), Does.Contain("currently"));
            peer.Context = TeamForgeEditComparison.Fingerprint("different Scene selection");
            Assert.That(TeamForgeEditComparison.Compare(local, peer, Present), Does.Contain("selected object"));
            peer.Context = local.Context;
            peer.Revision--;
            Assert.That(TeamForgeEditComparison.Compare(local, peer, Present), Does.Contain("revision changed"));
        }

        [Test]
        public void ComparisonNamesDifferentObservationsAndDoesNotPassUnsupportedColliders()
        {
            var local = Receipt("host");
            var peer = Receipt("guest");
            peer.Hierarchy = peer.Pose = peer.Visual = peer.Collider = TeamForgeEditComparison.Fingerprint("changed");
            Assert.That(TeamForgeEditComparison.Compare(local, peer, _ => true),
                Does.StartWith("DIFFERENT").And.Contain("Hierarchy").And.Contain("Transform").And.Contain("mesh").And.Contain("Collider"));
            local.Collider = peer.Collider = "-";
            Assert.That(TeamForgeEditComparison.Compare(local, peer, _ => true), Does.Contain("Collider configuration not covered"));
        }

        [Test]
        public void ComparisonColliderProbeReadsActualUnityPropertiesWithoutMutatingObjects()
        {
            var left = new GameObject("Left");
            var right = new GameObject("Right");
            try
            {
                var leftBox = left.AddComponent<BoxCollider>();
                var rightBox = right.AddComponent<BoxCollider>();
                Assert.That(TeamForgeEditComparisonWindow.ColliderFingerprint(left), Is.EqualTo(TeamForgeEditComparisonWindow.ColliderFingerprint(right)));
                rightBox.center = Vector3.right;
                Assert.That(TeamForgeEditComparisonWindow.ColliderFingerprint(left), Is.Not.EqualTo(TeamForgeEditComparisonWindow.ColliderFingerprint(right)));
                Assert.That(leftBox.center, Is.EqualTo(Vector3.zero));
                right.AddComponent<SphereCollider>();
                Assert.That(TeamForgeEditComparisonWindow.ColliderFingerprint(right), Is.EqualTo("-"));
            }
            finally
            {
                Object.DestroyImmediate(left);
                Object.DestroyImmediate(right);
            }
        }
    }
}
