using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    public sealed class TeamForgeEditComparisonWindow : EditorWindow
    {
        private TextField _candidate;
        private TextField _peerCode;
        private Label _result;
        private TeamForgeEditComparison.DisplayStamp _displayStamp;
        private (string ProjectUuid, long Revision, string ManifestHash, string DescriptorHash)? _displayPublication;
        private bool _displayRequiresReadyPublication;
        private (Transform Target, Scene Scene, Transform Parent, int Index)[] _displayPlacements;
        private TeamForgeEditComparisonBatch _batch = new TeamForgeEditComparisonBatch();
        private Label _batchSummary;
        private Button _record;
        private readonly TeamForgeEditComparisonReport _report = new TeamForgeEditComparisonReport();
        private Button _keepBatch;
        private Button _copyReport;
        private Label _reportStatus;
        internal const string ReportSessionKey = "EunSung.TeamForge.TestLab.KeptEditBatches.v1";

        [Serializable]
        private sealed class KeptReport
        {
            public string[] summaries;
            public string candidateKey;
        }

        internal static void SaveKeptReport(TeamForgeEditComparisonReport report)
        {
            if (report.Count == 0)
                SessionState.EraseString(ReportSessionKey);
            else
                SessionState.SetString(ReportSessionKey, JsonUtility.ToJson(new KeptReport
                {
                    summaries = report.Export(),
                    candidateKey = report.CandidateKey,
                }));
        }

        private void RestoreKeptReport()
        {
            var stored = SessionState.GetString(ReportSessionKey, string.Empty);
            if (string.IsNullOrEmpty(stored)) return;
            try
            {
                if (stored.Length <= 131072)
                {
                    var report = JsonUtility.FromJson<KeptReport>(stored);
                    if (_report.TryRestore(report?.summaries, report?.candidateKey)) return;
                }
            }
            catch (ArgumentException) { }
            SessionState.EraseString(ReportSessionKey);
        }
        private string _reopenPath;
        private string _reopenGuid;
        private readonly TeamForgeEditComparisonReopenEvidence _reopenEvidence = new TeamForgeEditComparisonReopenEvidence();

        private void OnSceneSaved(Scene scene)
        {
            if (!IsTargetScene(scene)) return;
            _reopenEvidence.Saved();
        }

        private void OnSceneOpened(Scene scene, OpenSceneMode mode)
        {
            if (mode != OpenSceneMode.AdditiveWithoutLoading && IsTargetScene(scene))
                _reopenEvidence.Opened(!scene.isDirty);
        }

        private bool IsTargetScene(Scene scene) => _reopenGuid != null && scene.isLoaded &&
            scene.path == _reopenPath && AssetDatabase.AssetPathToGUID(scene.path) == _reopenGuid;

        internal void TrackSceneForReopen(Scene scene)
        {
            _reopenPath = scene.path;
            _reopenGuid = AssetDatabase.AssetPathToGUID(_reopenPath);
            _reopenEvidence.Invalidate();
        }

        internal long ReopenEvidenceFor(Scene scene) =>
            IsTargetScene(scene) && !scene.isDirty ? _reopenEvidence.Current : 0;

        private void OnEnable()
        {
            RestoreKeptReport();
            TeamForgeAuthorityView.Changed += InvalidateIfStale;
            TeamForgePresenceService.Registry.Changed += InvalidateIfStale;
            TeamForgeProjectService.Changed += OnProjectPublicationChanged;
            TeamForgeColliderSyncService.Changed += OnColliderChanged;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            Selection.selectionChanged += InvalidateResult;
            EditorApplication.hierarchyChanged += OnHierarchyChanged;
            ObjectChangeEvents.changesPublished += OnLocalSelectionEdited;
            EditorSceneManager.sceneOpened += OnSceneOpened;
            EditorSceneManager.sceneSaved += OnSceneSaved;
        }

        private void OnDisable()
        {
            TeamForgeAuthorityView.Changed -= InvalidateIfStale;
            TeamForgePresenceService.Registry.Changed -= InvalidateIfStale;
            TeamForgeProjectService.Changed -= OnProjectPublicationChanged;
            TeamForgeColliderSyncService.Changed -= OnColliderChanged;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            Selection.selectionChanged -= InvalidateResult;
            EditorApplication.hierarchyChanged -= OnHierarchyChanged;
            ObjectChangeEvents.changesPublished -= OnLocalSelectionEdited;
            EditorSceneManager.sceneOpened -= OnSceneOpened;
            EditorSceneManager.sceneSaved -= OnSceneSaved;
            _reopenEvidence.Invalidate();
            ClearObservation();
        }

        internal void OnLocalSelectionEdited(ref ObjectChangeEventStream stream)
        {
            if (_displayStamp == null) return;
            for (var i = 0; i < stream.length; i++)
            {
                UnityEngine.Object edited;
                switch (stream.GetEventType(i))
                {
                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                        stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var change);
#if UNITY_6000_6_OR_NEWER
                        edited = Resources.EntityIdToObject(change.entityId);
#else
                        edited = EditorUtility.InstanceIDToObject(change.instanceId);
#endif
                        break;
                    case ObjectChangeKind.ChangeGameObjectStructure:
                        // A removed component is already gone. Unity identifies the live owner.
                        stream.GetChangeGameObjectStructureEvent(i, out var structure);
#if UNITY_6000_6_OR_NEWER
                        edited = Resources.EntityIdToObject(structure.entityId);
#else
                        edited = EditorUtility.InstanceIDToObject(structure.instanceId);
#endif
                        break;
                    default:
                        continue;
                }
                if (ExpireSelectionObservation(edited)) return;
            }
        }

        internal bool ExpireSelectionObservation(UnityEngine.Object edited)
        {
            var owner = edited is Component component ? component.gameObject : edited as GameObject;
            if (_displayStamp == null || owner == null || !Selection.Contains(owner)) return false;
            InvalidateResult();
            return true;
        }

        private void OnPlayModeChanged(PlayModeStateChange _) => InvalidateResult();

        private void InvalidateIfStale()
        {
            var authority = TeamForgeAuthorityView.Current;
            if (_displayStamp != null && !_displayStamp.IsCurrent(authority.IsConnected && authority.PresenceAvailable &&
                authority.TransformSyncAvailable && authority.HierarchySyncAvailable, authority.ConnectionId,
                TeamForgeConnectionService.AuthorityEpoch, authority.SessionRevision, IsSamePeerConnection))
                InvalidateResult();
        }

        // Project publication is a separate revision stream. Do not leave a
        // live match on screen for a previous publication when hierarchy has
        // not changed. Peer discovery and transfer progress are not new pins.
        private static (string ProjectUuid, long Revision, string ManifestHash, string DescriptorHash)? CurrentPublication()
        {
            var baseline = TeamForgeProjectService.RegistrySnapshotReceived ? TeamForgeProjectService.Registry.Baseline : null;
            return baseline == null ? null :
                (baseline.projectUuid, baseline.baselineRevision, baseline.manifestHash, baseline.descriptorHash);
        }

        private static bool IsLocalPublicationReady =>
            TeamForgeProjectService.State == TeamForgeProjectBootstrapState.Ready ||
            TeamForgeProjectService.State == TeamForgeProjectBootstrapState.BaselineAvailableNoSeed;

        private void OnProjectPublicationChanged()
        {
            if (_displayStamp != null && (_displayPublication != CurrentPublication() ||
                (_displayRequiresReadyPublication && !IsLocalPublicationReady)))
                InvalidateResult();
        }

        private void ClearObservation()
        {
            _displayStamp = null;
            _displayPublication = null;
            _displayRequiresReadyPublication = false;
            _displayPlacements = null;
        }

        // Moving a different sibling can change the observed index without a
        // property edit on the selection or a new server revision. Only check
        // the placements captured by the live display (at most 16 objects).
        internal void OnHierarchyChanged()
        {
            if (_displayStamp == null || _displayPlacements == null) return;
            foreach (var entry in _displayPlacements)
            {
                if (entry.Target == null || entry.Target.gameObject.scene != entry.Scene ||
                    !ReferenceEquals(entry.Target.parent, entry.Parent) || entry.Target.GetSiblingIndex() != entry.Index)
                {
                    InvalidateResult();
                    return;
                }
            }
        }

        private void InvalidateResult()
        {
            ClearObservation();
            if (_result != null) _result.text = "NOT RUN — capture or compare the current selection again.";
        }

        // Refresh and additive Scene switches can suspend and restore coverage at
        // the same revision. An unchanged report acknowledgement is not an edit.
        private static string ReadyCatalogScene => TeamForgeColliderSyncService.StructureReady &&
            !TeamForgeColliderSyncService.Pending && TeamForgeColliderComponentBindings.IsActiveFor(TeamForgeColliderSyncService.SceneId)
                ? TeamForgeColliderSyncService.SceneId : null;

        private void OnColliderChanged()
        {
            if (_displayStamp != null && !_displayStamp.HasSameCatalog(ReadyCatalogScene))
                InvalidateResult();
        }

        internal void TrackObservation(GameObject[] selected, PresenceRecord peer = null)
        {
            var authority = TeamForgeAuthorityView.Current;
            // Only resolve Scene IDs on explicit capture, never on a status notification.
            var scenes = TeamForgeConnectionService.ComponentStructureSyncAvailable
                ? selected.Select(item => AssetDatabase.AssetPathToGUID(item.scene.path)).ToArray() : null;
            _displayPlacements = selected.Select(item =>
                (item.transform, item.scene, item.transform.parent, item.transform.GetSiblingIndex())).ToArray();
            _displayPublication = CurrentPublication();
            _displayRequiresReadyPublication = _displayPublication.HasValue && IsLocalPublicationReady;
            _displayStamp = new TeamForgeEditComparison.DisplayStamp(authority.ConnectionId,
                TeamForgeConnectionService.AuthorityEpoch, authority.SessionRevision, peer?.userId, peer?.connectionId,
                scenes, ReadyCatalogScene);
        }

        [MenuItem("Window/TeamForge/Test Lab: Compare Edits", priority = 132)]
        public static void Open()
        {
            var window = GetWindow<TeamForgeEditComparisonWindow>();
            window.titleContent = new GUIContent("Compare Edits");
            window.minSize = new Vector2(480, 330);
        }

        public void CreateGUI()
        {
            var root = rootVisualElement;
            root.Clear();
            var content = new ScrollView();
            root.Add(content);
            content.Add(new HelpBox("Use the same candidate label on both Editors. After an ordinary edit, select the same shared object and wait for the edit to settle. Compare one object or select the same set of 2–16 objects on both Editors. Copy a code from one Editor and compare it on the other. Nothing is changed or sent by this tool. Built-in Cube, Sphere, Capsule, Cylinder, Plane and Quad mesh references are identified. A match compares this selection only, not geometry, materials, disk persistence, the Launcher or physical machine identity.", HelpBoxMessageType.Info));
            _candidate = new TextField("Candidate label") { name = "candidate-label", maxLength = 80 };
            _candidate.RegisterValueChangedCallback(_ => InvalidateResult());
            content.Add(_candidate);
            content.Add(new Button(CopyCode) { text = "Copy selected observation" });
            _peerCode = new TextField("Other Editor's code") { name = "peer-observation", maxLength = TeamForgeEditComparison.MaxCodeLength, isPasswordField = true };
            _peerCode.RegisterValueChangedCallback(_ => InvalidateResult());
            content.Add(_peerCode);
            content.Add(new Button(Compare) { text = "Compare with current selection" });
            _result = new Label("NOT RUN — choose the same shared Scene object in both Editors.") { name = "comparison-result" };
            _result.style.whiteSpace = WhiteSpace.Normal;
            content.Add(_result);
            content.Add(new HelpBox("Same-Scene batch (1–16 shared objects): compare before the edit, after it settles, after saving and reopening this Scene, then after reconnecting this Editor. At each step paste a new code from the other Editor after the action. Test Lab checks for reuse, not when a peer copied the code. Record keeps the latest discrepancy for each step, even after a matching retry. Keep this window open. The reopen step observes a save followed by opening a clean Scene; it does not inspect the saved bytes.", HelpBoxMessageType.Info));
            _batchSummary = new Label { name = "batch-summary" };
            _batchSummary.style.whiteSpace = WhiteSpace.Normal;
            content.Add(_batchSummary);
            _record = new Button(RecordCheckpoint);
            content.Add(_record);
            content.Add(new Button(() => EditorGUIUtility.systemCopyBuffer = _batch.Summary()) { text = "Copy batch summary" });
            content.Add(new Button(() => DiscardCurrentBatch(() => EditorUtility.DisplayDialogComplex(
                "Discard current Test Lab batch?",
                "This removes the observations and differences in the current batch. Kept reports are unchanged.",
                "Continue testing", "Cancel", "Discard current batch") == 2)) { text = "Discard current batch" });
            content.Add(new HelpBox("Keep multiple batches and copy them together. Kept summaries survive script reload and reopening this window in the same Editor session. Copy them before quitting Unity. The current unkept batch is not saved.", HelpBoxMessageType.Info));
            _keepBatch = new Button(() =>
            {
                if (!_report.TryKeep(_batch)) return;
                SaveKeptReport(_report);
                ResetBatch();
            }) { name = "keep-edit-batch", text = "Keep batch and start another" };
            content.Add(_keepBatch);
            _copyReport = new Button(() => EditorGUIUtility.systemCopyBuffer = _report.Summary()) { name = "copy-kept-batches", text = "Copy kept batches" };
            content.Add(_copyReport);
            _reportStatus = new Label { name = "kept-batch-count" };
            content.Add(_reportStatus);
            content.Add(new Button(() =>
            {
                if (!EditorUtility.DisplayDialog("Clear kept batches?", "This removes the kept reports for this Editor session. The current batch is unchanged.", "Clear kept batches", "Cancel")) return;
                _report.Clear();
                SaveKeptReport(_report);
                RefreshBatch();
            }) { text = "Clear kept batches" });
            RefreshBatch();
        }

        internal void DiscardCurrentBatch(Func<bool> confirmDiscard)
        {
            var batch = _batch;
            if (batch.HasObservations && !confirmDiscard()) return;
            if (!ReferenceEquals(_batch, batch)) return;
            ResetBatch();
        }

        private void ResetBatch()
        {
            _batch = new TeamForgeEditComparisonBatch();
            _peerCode.SetValueWithoutNotify(string.Empty);
            InvalidateResult();
            _reopenPath = null;
            _reopenGuid = null;
            _reopenEvidence.Invalidate();
            RefreshBatch();
        }

        private void RefreshBatch()
        {
            _batchSummary.text = _batch.Summary();
            _keepBatch.SetEnabled(_report.CanKeep(_batch));
            _copyReport.SetEnabled(_report.Count > 0);
            _reportStatus.text = _report.IsLegacy
                ? "Kept batches from an earlier Test Lab version. Copy and clear them before keeping another batch."
                : _report.Count > 0 && _batch.HasObservations && _report.CandidateKey != _batch.CandidateKey
                    ? "Candidate changed. Copy and clear the kept batches to keep this batch separately."
                    : _report.Count == TeamForgeEditComparisonReport.MaxBatches
                        ? "Report full. Copy and clear the kept batches to keep more."
                        : "Kept batches: " + _report.Count;
            _record.SetEnabled(!_batch.Complete);
            _record.text = _batch.Complete ? "Batch recorded" : "Record: " + _batch.NextLabel;
        }

        private bool TryCaptureSelection(out GameObject[] selected, out TeamForgeEditComparison.Receipt receipt, out string error)
        {
            selected = Selection.gameObjects;
            if (selected.Length <= 1)
            {
                selected = new[] { Selection.activeGameObject };
                return TryCapture(selected[0], _candidate.value, out receipt, out error);
            }

            return TryCaptureSelection(selected, _candidate.value, out receipt, out error);
        }

        internal static bool TryCaptureSelection(GameObject[] selected, string label,
            out TeamForgeEditComparison.Receipt receipt, out string error)
        {
            return TryCaptureSelection(selected, label, false, out receipt, out error, out _);
        }

        private static bool TryCaptureSelection(GameObject[] selected, string label, bool sameScene,
            out TeamForgeEditComparison.Receipt receipt, out string error, out string caseKey)
        {
            receipt = null;
            caseKey = null;
            if (selected == null || selected.Length < 2 || selected.Length > TeamForgeEditComparison.MaxSelection)
            {
                error = "NOT READY — select no more than 16 shared objects.";
                return false;
            }
            var observations = new TeamForgeEditComparison.Receipt[selected.Length];
            var keys = sameScene ? new string[selected.Length] : null;
            for (var i = 0; i < selected.Length; i++)
            {
                if (!TryCapture(selected[i], label, out observations[i], out error, out var key))
                {
                    error = "At least one object is not ready. " + error;
                    return false;
                }
                if (!sameScene) continue;
                if (!selected[i].scene.Equals(selected[0].scene))
                {
                    error = "NOT READY — put the batch selection in one saved shared Scene.";
                    return false;
                }
                keys[i] = key;
            }
            if (!TeamForgeEditComparison.TryCombine(observations, out receipt))
            {
                error = "NOT READY — wait for one shared revision and retry the selection.";
                return false;
            }
            if (keys != null)
                caseKey = TeamForgeEditComparison.Fingerprint("batch selection",
                    TeamForgeEditComparison.Fingerprint(keys.OrderBy(key => key, StringComparer.Ordinal).ToArray()));
            error = string.Empty;
            return true;
        }

        internal void RecordCheckpoint()
        {
            ClearObservation();
            var selection = Selection.gameObjects;
            var target = selection.Length > 1 ? selection[0] : Selection.activeGameObject;
            if (!TeamForgeEditComparison.TryDecode(_peerCode.value, out var peer))
            {
                _result.text = "NOT COMPARABLE — paste a fresh code from the other Editor.";
                return;
            }
            TeamForgeEditComparison.Receipt local;
            string error, caseKey;
            if (!(selection.Length <= 1
                ? TryCapture(target, _candidate.value, out local, out error, out caseKey)
                : TryCaptureSelection(selection, _candidate.value, true, out local, out error, out caseKey)))
            {
                _result.text = error;
                return;
            }
            var step = _batch.Next;
            if (_batch.TryRecord(step, caseKey, local, peer, IsCurrentPeer,
                ReopenEvidenceFor(target.scene), out var detail,
                TeamForgeEditComparisonReport.KeyForLabel(_candidate.value)))
            {
                if (step == TeamForgeEditComparisonBatch.Checkpoint.AfterEdit)
                    TrackSceneForReopen(target.scene);
                _peerCode.SetValueWithoutNotify(string.Empty);
            }
            RefreshBatch();
            _result.text = detail;
        }

        private void CopyCode()
        {
            ClearObservation();
            if (TryCaptureSelection(out var selected, out var receipt, out var error))
            {
                TrackObservation(selected);
                receipt.CopyId = Guid.NewGuid().ToString("N");
                EditorGUIUtility.systemCopyBuffer = TeamForgeEditComparison.Encode(receipt);
                _result.text = "COPIED — paste into Compare Edits on the other Editor. Copy again after another edit or reconnect.";
            }
            else _result.text = error;
        }

        internal void Compare()
        {
            ClearObservation();
            if (!TeamForgeEditComparison.TryDecode(_peerCode.value, out var remote))
            {
                _result.text = "NOT COMPARABLE — paste the other Editor’s observation code.";
                return;
            }
            if (!TryCaptureSelection(out var selected, out var local, out var error))
            {
                _result.text = error;
                return;
            }
            var peer = FindCurrentPeer(remote.Connection);
            _result.text = TeamForgeEditComparison.Compare(local, remote, _ => peer != null);
            if (remote.Connection != local.Connection && peer != null) TrackObservation(selected, peer);
        }

        private static bool IsCurrentPeer(string connection) => FindCurrentPeer(connection) != null;

        private static PresenceRecord FindCurrentPeer(string connection)
        {
            foreach (var member in TeamForgePresenceService.RemoteMembers())
                if (TeamForgeEditComparison.UsableConnection(member.connectionId) &&
                    TeamForgeEditComparison.Fingerprint("connection", member.connectionId) == connection) return member;
            return null;
        }

        private static bool IsSamePeerConnection(string userId, string connectionId) =>
            TeamForgePresenceService.Registry.TryGet(userId, out var member) && member.connectionId == connectionId;

        internal static bool TryCapture(GameObject selected, string label, out TeamForgeEditComparison.Receipt receipt, out string error)
            => TryCapture(selected, label, out receipt, out error, out _);

        private static bool TryCapture(GameObject selected, string label, out TeamForgeEditComparison.Receipt receipt,
            out string error, out string caseKey)
        {
            receipt = null;
            caseKey = null;
            if (string.IsNullOrWhiteSpace(label) || label.Trim().Length > 80)
            {
                error = "NOT READY — enter the same candidate label in both Editors.";
                return false;
            }
            var authority = TeamForgeAuthorityView.Current;
            if (EditorApplication.isPlayingOrWillChangePlaymode || !authority.IsConnected ||
                !authority.PresenceAvailable || !authority.TransformSyncAvailable || !authority.HierarchySyncAvailable ||
                !TeamForgeEditComparison.UsableConnection(authority.ConnectionId) || !TeamForgeHierarchySyncService.SnapshotReady)
            {
                error = "NOT READY — connect both Editors in Edit Mode and wait for Hierarchy.";
                return false;
            }
            if (selected == null || !selected.scene.IsValid() || !selected.scene.isLoaded ||
                string.IsNullOrEmpty(selected.scene.path) || PrefabStageUtility.GetPrefabStage(selected) != null)
            {
                error = "NOT READY — select an object in a saved shared Scene, outside Prefab Mode.";
                return false;
            }
            var settings = TeamForgeConnectionService.Settings;
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(TeamForgeEditComparisonWindow).Assembly);
            var sceneId = AssetDatabase.AssetPathToGUID(selected.scene.path);
            if (string.IsNullOrEmpty(sceneId) || string.IsNullOrEmpty(package?.version) ||
                string.IsNullOrWhiteSpace(settings.ProjectId) || string.IsNullOrWhiteSpace(settings.SessionId) ||
                !TeamForgeObjectIdentity.TryGetCollaborativeObjectId(selected, out var objectId) ||
                !TeamForgeHierarchySyncService.TryGetComparisonPlacement(sceneId, objectId, selected, out var parentId) ||
                TeamForgeTransformSyncService.ComparisonTransformPending(sceneId, objectId) ||
                (TeamForgeColliderSyncService.Pending && TeamForgeColliderSyncService.SceneId == sceneId))
            {
                error = "NOT READY — wait for the selected shared object and its edits to settle.";
                return false;
            }

            var baseline = "no-current-publication";
            if (TeamForgeProjectService.RegistrySnapshotReceived && TeamForgeProjectService.Registry.Baseline != null)
            {
                if (!TeamForgeWp6PreviewSourceGate.TryCaptureCurrentProjectPin(out var pin, out _) || !pin.DescriptorMatchesBaseline)
                {
                    error = "NOT READY — wait for the current published Project to match the local descriptor.";
                    return false;
                }
                baseline = TeamForgeEditComparison.Fingerprint(pin.ProjectUuid,
                    pin.BaselineRevision.ToString(CultureInfo.InvariantCulture), pin.ManifestHash, pin.DescriptorHash);
            }
            var tr = selected.transform;
            if (!TryCapturePose(TeamForgeTransformState.Capture(tr), TeamForgeConnectionService.RectTransformLayoutAvailable,
                out var policy, out var pose, out error)) return false;
            caseKey = TeamForgeEditComparison.Fingerprint(label.Trim(), Application.unityVersion, package.version,
                settings.ProjectId.Trim(), settings.SessionId.Trim(), TeamForgeConnectionService.DurableSessionId,
                baseline, sceneId, objectId);
            receipt = new TeamForgeEditComparison.Receipt
            {
                Context = TeamForgeEditComparison.Fingerprint(policy, label.Trim(), Application.unityVersion, package.version,
                    settings.ProjectId.Trim(), settings.SessionId.Trim(), TeamForgeConnectionService.DurableSessionId,
                    TeamForgeConnectionService.AuthorityEpoch, baseline, sceneId, objectId),
                Connection = TeamForgeEditComparison.Fingerprint("connection", authority.ConnectionId),
                Revision = authority.SessionRevision,
                Hierarchy = TeamForgeEditComparison.Fingerprint(selected.name, parentId,
                    tr.GetSiblingIndex().ToString(CultureInfo.InvariantCulture), Flag(selected.activeSelf), selected.tag,
                    selected.layer.ToString(CultureInfo.InvariantCulture),
                    ((int)GameObjectUtility.GetStaticEditorFlags(selected)).ToString(CultureInfo.InvariantCulture)),
                Pose = pose,
                Collider = ColliderFingerprint(selected, sceneId, objectId),
            };
            CaptureVisual(selected, receipt);
            error = string.Empty;
            return true;
        }

        internal static bool TryCapturePose(TeamForgeTransformState state, bool layoutAvailable,
            out string policy, out string pose, out string error)
        {
            // Use the session capability, not whether the last edit already carried a layout.
            // A first layout edit must still compare to the before-edit observation.
            policy = state.HasRectLayout ? "built-in-mesh-v1+rect-layout-v1" : "built-in-mesh-v1";
            pose = null;
            if (state.HasRectLayout && !layoutAvailable)
            {
                error = "NOT READY — this connection does not support RectTransform layout comparison.";
                return false;
            }
            error = "NOT READY — the selected Transform contains a non-finite value.";
            var q = state.LocalRotation;
            if (!Finite(state.LocalPosition) || !Finite(state.LocalScale) || !Finite(new Vector3(q.x, q.y, q.z)) || !Finite(q.w))
                return false;
            if (q.w < 0 || (q.w == 0 && (q.x < 0 || (q.x == 0 && (q.y < 0 || (q.y == 0 && q.z < 0))))))
                q = new Quaternion(-q.x, -q.y, -q.z, -q.w);

            string position;
            if (state.HasRectLayout)
            {
                // Screen-space localPosition changes when only the Game view resizes.
                if (!Finite(state.AnchoredPosition) || !Finite(state.AnchorMin) || !Finite(state.AnchorMax) ||
                    !Finite(state.Pivot) || !Finite(state.SizeDelta)) return false;
                position = TeamForgeEditComparison.Fingerprint(Vec(state.AnchoredPosition), Vec(state.AnchorMin),
                    Vec(state.AnchorMax), Vec(state.Pivot), Vec(state.SizeDelta));
            }
            else position = Vec(state.LocalPosition);
            pose = TeamForgeEditComparison.Fingerprint(position, Scalar(q.x), Scalar(q.y), Scalar(q.z), Scalar(q.w),
                Vec(state.LocalScale));
            error = string.Empty;
            return true;
        }

        internal static void CaptureVisual(GameObject selected, TeamForgeEditComparison.Receipt receipt)
        {
            var filter = selected.GetComponent<MeshFilter>();
            var renderer = selected.GetComponent<MeshRenderer>();
            var mesh = filter == null ? null : filter.sharedMesh;
            var template = TeamForgePrimitiveTemplateRuntime.BuiltInMeshTemplate(mesh);
            receipt.UnverifiedMesh = mesh != null && template == null;
            receipt.Visual = TeamForgeEditComparison.Fingerprint(Flag(filter != null), Flag(mesh != null),
                Flag(renderer != null), Flag(renderer != null && renderer.enabled), template);
        }

        internal static string ColliderFingerprint(GameObject selected, string sceneId = null, string objectId = null)
        {
            var colliders = selected.GetComponents<Collider>();
            // Those of a Plane or Quad, which have a Mesh.
            if (TeamForgeColliderSyncService.SharesWithOtherComponents && colliders.Length == 1 &&
                TeamForgeStockSurface.TryIdentify(selected, out var stock)) return TeamForgeEditComparison.Fingerprint("stock-surface", stock);
            // The order of those of one type is what everyone has in common.
            if (TeamForgeColliderSyncService.SharesWithOtherComponents && colliders.Length > 1)
            {
                var values = colliders.Select(ColliderValue).ToArray();
                return Array.IndexOf(values, "-") >= 0 ? "-" : TeamForgeEditComparison.Fingerprint("colliders-by-type",
                    TeamForgeEditComparison.Fingerprint(colliders.Select((collider, index) => (collider.GetType().Name, Value: values[index]))
                        .OrderBy(row => row.Name, StringComparer.Ordinal).Select(row => row.Value).ToArray()));
            }
            // Standalone and property-only observations have no negotiated topology.
            if (!TeamForgeConnectionService.ComponentStructureSyncAvailable || TeamForgeColliderSyncService.SharesWithOtherComponents ||
                string.IsNullOrEmpty(sceneId) || string.IsNullOrEmpty(objectId))
                return colliders.Length == 0 ? TeamForgeEditComparison.Fingerprint("none") :
                    colliders.Length == 1 ? ColliderValue(colliders[0]) : "-";

            // A missing/stale catalog is not evidence of an empty owner.
            if (TeamForgeColliderSyncService.Pending || TeamForgeColliderSyncService.SceneId != sceneId ||
                string.IsNullOrEmpty(TeamForgeColliderSyncService.CurrentStructureEpoch) ||
                !TeamForgeColliderComponentBindings.IsActiveFor(sceneId)) return "-";
            var rows = TeamForgeColliderSyncService.ComparisonRows(sceneId, objectId);
            var surface = TeamForgeHierarchySyncService.ComparisonSurface(sceneId, objectId);
            if (surface == null) return CatalogColliderFingerprint(colliders, rows);

            // The stock MeshCollider is bound by the Hierarchy template.
            // Any additional editable Colliders still need exact catalog IDs.
            if (!TeamForgeConnectionService.StockSurfacesAvailable ||
                !TeamForgeStockSurface.TryIdentify(selected, out var actual) || actual != surface) return "-";
            var editable = CatalogColliderFingerprint(colliders.Where(c => !(c is MeshCollider)).ToArray(), rows);
            return editable == "-" ? "-" : TeamForgeEditComparison.Fingerprint("stock-surface", surface, editable);
        }

        internal static string CatalogColliderFingerprint(Collider[] colliders, TeamForgeColliderComponentCatalogRow[] rows)
        {
            if (rows.Length != colliders.Length) return "-";
            if (colliders.Length == 0) return TeamForgeEditComparison.Fingerprint("none");
            if (colliders.Length > 1) return MultipleColliderFingerprint(colliders, rows);
            var row = rows[0];
            if (row == null || !row.IsValid || colliders[0] == null ||
                !TeamForgeColliderComponentBindings.TryResolve(row.sceneId, row.objectId, row.componentId, row.typeName,
                    out var resolved, out _) || resolved != colliders[0]) return "-";
            return ColliderValue(colliders[0]);
        }

        // Native component order and saved aliases can differ between Editors.
        // A shared ID must resolve to exactly one of the owner's live Colliders.
        internal static string MultipleColliderFingerprint(Collider[] colliders, TeamForgeColliderComponentCatalogRow[] rows)
        {
            if (colliders.Length < 2 || colliders.Length > TeamForgeColliderContract.MaximumColliders ||
                rows.Length != colliders.Length) return "-";
            var remaining = new HashSet<Collider>(colliders);
            var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (!row.IsValid || values.ContainsKey(row.componentId) ||
                    !TeamForgeColliderComponentBindings.TryResolve(row.sceneId, row.objectId, row.componentId, row.typeName,
                        out var resolved, out _) || !(resolved is Collider collider) || collider == null ||
                    !remaining.Remove(collider)) return "-";
                var value = ColliderValue(collider);
                if (value == "-") return "-";
                values.Add(row.componentId, TeamForgeEditComparison.Fingerprint(row.componentId, value));
            }
            return TeamForgeEditComparison.Fingerprint("shared-colliders-v1", TeamForgeEditComparison.Fingerprint(values.Values.ToArray()));
        }

        private static string ColliderValue(Collider collider)
        {
            switch (collider)
            {
                case BoxCollider box when Finite(box.center) && Finite(box.size):
                    return TeamForgeEditComparison.Fingerprint("box", Flag(box.enabled), Flag(box.isTrigger), ExactVec(box.center), ExactVec(box.size));
                case SphereCollider sphere when Finite(sphere.center) && Finite(sphere.radius):
                    return TeamForgeEditComparison.Fingerprint("sphere", Flag(sphere.enabled), Flag(sphere.isTrigger), ExactVec(sphere.center), Exact(sphere.radius));
                case CapsuleCollider capsule when Finite(capsule.center) && Finite(capsule.radius) && Finite(capsule.height):
                    return TeamForgeEditComparison.Fingerprint("capsule", Flag(capsule.enabled), Flag(capsule.isTrigger), ExactVec(capsule.center),
                        Exact(capsule.radius), Exact(capsule.height), capsule.direction.ToString(CultureInfo.InvariantCulture));
                default: return "-";
            }
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool Finite(Vector3 value) => Finite(value.x) && Finite(value.y) && Finite(value.z);
        private static string Flag(bool value) => value ? "1" : "0";
        private static string Scalar(float value)
        {
            var rounded = Math.Round(value, 5, MidpointRounding.ToEven);
            return (rounded == 0 ? 0 : rounded).ToString("R", CultureInfo.InvariantCulture);
        }
        private static string Vec(Vector3 value) => Scalar(value.x) + "," + Scalar(value.y) + "," + Scalar(value.z);
        private static string Exact(float value) => (value == 0 ? 0 : value).ToString("R", CultureInfo.InvariantCulture);
        private static string ExactVec(Vector3 value) => Exact(value.x) + "," + Exact(value.y) + "," + Exact(value.z);
    }

    internal static partial class TeamForgeColliderSyncService
    {
        // Only explicit Compare, Copy and Record actions need this owner's rows.
        internal static TeamForgeColliderComponentCatalogRow[] ComparisonRows(string sceneId, string objectId) =>
            !StructureReady || SceneId != sceneId || string.IsNullOrEmpty(objectId)
                ? Array.Empty<TeamForgeColliderComponentCatalogRow>()
                : Catalog.Values.Where(row => row.sceneId == sceneId && row.objectId == objectId)
                    .Select(row => row.Copy()).ToArray();
    }

    public static partial class TeamForgeHierarchySyncService
    {
        internal static string ComparisonSurface(string sceneId, string objectId) =>
            Authoritative.TryGet(sceneId, objectId, out var row) && TeamForgeStockSurface.IsTemplate(row.PrimitiveTemplate)
                ? row.PrimitiveTemplate : null;

        internal static bool TryGetComparisonPlacement(string sceneId, string objectId, GameObject target, out string parentId)
        {
            parentId = string.Empty;
            if (!_wasConnected || !SnapshotReady || IsAwaitingReopenTransform(sceneId) || !AuthoritativeSceneIds.Contains(sceneId) ||
                !Authoritative.TryGet(sceneId, objectId, out var observed) ||
                !TeamForgeObjectIdentity.TryResolveGameObject(objectId, out var resolved) || resolved != target ||
                IsReconciliationPendingFor(sceneId, objectId, target) ||
                (TeamForgeConnectionService.HierarchyActiveStateAvailable &&
                 TeamForgeHierarchyState.TryGetActiveSelf(observed.ActiveState, out var sharedActive) && target.activeSelf != sharedActive) ||
                (TeamForgeConnectionService.HierarchyObjectSettingsAvailable && observed.ObjectSettingsDiffer(target)) ||
                (observed.Transform == null ||
                 !observed.Transform.ApproximatelyEquals(TeamForgeTransformState.Capture(target.transform)))) return false;
            parentId = observed.ParentObjectId;
            return true;
        }
    }

    public static partial class TeamForgeTransformSyncService
    {
        internal static bool ComparisonTransformPending(string sceneId, string objectId) =>
            _awaitingInitialTransformSnapshot || HasPendingTransformForObject(sceneId, objectId) ||
            HasProtectedUnsavedReopenPose(sceneId, objectId) ||
            ProtectedConflictKeys.Contains(ObjectKey(sceneId, objectId)) ||
            HierarchyBlockedKeys.Contains(ObjectKey(sceneId, objectId)) ||
            RecoverableTransformConflicts.IsKeepingLocal(sceneId, objectId);
    }
}
