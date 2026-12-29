using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using Values = System.Collections.Generic.Dictionary<string, EunSung.TeamForge.TeamForgePropertyValue>;

namespace EunSung.TeamForge
{
    // Shares Inspector values of Materials, ScriptableObjects and a few other
    // assets, a Scene's Environment and the names of Layers, while they are edited (#1143). Unity says which asset changed
    // and only its changed values are sent. The last value of each property
    // that reaches the Coordinator counts, and everyone applies them in that
    // order. A teammate's value is not part of this user's Undo, and the file
    // is written when the user saves the Project.
    [InitializeOnLoad]
    internal static class TeamForgeAssetEditService
    {
        private const double IntervalSeconds = 0.1;
        private const double EnvironmentIntervalSeconds = 0.25;
        private const int MaximumObserved = 64;

        private sealed class Entry
        {
            internal Object Asset;
            // What everyone has, as far as this Editor knows. Null until seen.
            internal Values Shared;
            internal bool Changed;
            // What its file has while something in it is not saved.
            internal Values OnDisk;
            // Added to its file since, or taken out of it, which its type then says.
            internal bool IsMade;
            internal string Gone;
            // Sizes of lists with which the Coordinator did not take the last edit.
            internal Values OutdatedSizes;
            // Of an Environment as Unity was closed.
            internal string SceneHash;
        }

        private sealed class Sent
        {
            internal string RequestId;
            internal string Reference;
            internal Dictionary<string, TeamForgeComponentValueDto> Values;
            internal TeamForgeComponentValueDto[] ListSizes;
            // Teammates' values of the same properties, which came before the answer.
            internal readonly List<TeamForgeComponentValueDto> Theirs = new List<TeamForgeComponentValueDto>();
        }

        private static readonly Dictionary<string, Entry> Entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        // Teammates' values for an asset, or with a reference to one, that is not here yet.
        private static readonly Dictionary<string, TeamForgeAssetEditDto> Waiting = new Dictionary<string, TeamForgeAssetEditDto>(StringComparer.Ordinal);
        // What was changed in each Scene's Environment. One opened again has what its file says.
        private static readonly Dictionary<string, TeamForgeAssetEditDto> Environments = new Dictionary<string, TeamForgeAssetEditDto>(StringComparer.Ordinal);
        private static readonly HashSet<string> Notices = new HashSet<string>(StringComparer.Ordinal);
        // The Session these belong to, also while the connection is gone.
        private static string _session = string.Empty;
        private static string _connection = string.Empty;
        private static bool _ready;
        private static bool _anyChanged;
        private static double _nextSettingsCheck;
        // Since the settings were last looked at.
        private static bool _hasPlayed;
        private static Sent _inFlight;
        // The connection was lost before the answer. The next snapshot says whether it arrived.
        private static Sent _unanswered;
        private static double _notBefore;
        private static double _nextEnvironmentCheck;
        // By local file id: the settings of the active Scene.
        private static readonly Dictionary<string, (Object Asset, string Reference)> OfScene =
            new Dictionary<string, (Object, string)>(StringComparer.Ordinal);

        static TeamForgeAssetEditService()
        {
            TeamForgeConnectionService.Changed += FollowConnection;
            TeamForgeConnectionService.AssetMessageReceived += OnMessage;
            TeamForgeConnectionService.ProtocolErrorReceived += OnRefused;
            ObjectChangeEvents.changesPublished += NoteChanges;
            Selection.selectionChanged += ObserveSelected;
            EditorApplication.projectChanged += RetryWaiting;
            EditorApplication.playModeStateChanged += change =>
            {
                if (change == PlayModeStateChange.EnteredEditMode) RetryWaiting();
                if (change != PlayModeStateChange.ExitingEditMode) return;
                NoteUnseen(TeamForgeLayerNames.Reference);
                foreach (var reference in TeamForgeProjectSettings.References) NoteUnseen(reference);
            };
            EditorApplication.update += Update;
            EditorSceneManager.sceneClosing += (scene, _) => ForgetUnsavedEnvironment(scene);
            AssemblyReloadEvents.beforeAssemblyReload += KeepForReload;
            EditorApplication.quitting += KeepForRestart;
            RestoreAfterReload();
        }

        // Compiling a script ends the connection and forgets all of this, while
        // the Session goes on and the user may go on editing.
        [Serializable]
        private sealed class Kept
        {
            public string session;
            public bool isRestarted;
            public List<KeptEntry> entries = new List<KeptEntry>();
            public List<string> notices = new List<string>();
            public List<TeamForgeDifferences.Item> differences = new List<TeamForgeDifferences.Item>();
            public List<TeamForgeComponentValueDto> lists = new List<TeamForgeComponentValueDto>();
            public TeamForgeNewAssets.Kept files;
            public string unanswered;
            public List<TeamForgeComponentValueDto> unansweredValues = new List<TeamForgeComponentValueDto>();
        }

        [Serializable]
        private sealed class KeptEntry
        {
            public string reference;
            public bool changed;
            public bool isKnown;
            public bool isMade;
            public string gone;
            public string sceneHash;
            public List<TeamForgeComponentValueDto> shared = new List<TeamForgeComponentValueDto>();
            public bool isUnsaved;
            public List<TeamForgeComponentValueDto> onDisk = new List<TeamForgeComponentValueDto>();
        }

        private const string KeptKey = "TeamForge.AssetEdits.Kept";
        private const string KeptFile = "Library/TeamForge/shared-assets.json";
        // Unity was closed since this was the Session.
        private static bool _isRestarted;

        private static void KeepForReload()
        {
            if (_session.Length != 0) SessionState.SetString(KeptKey, JsonUtility.ToJson(Keep(_isRestarted)));
        }

        // The same for when Unity is opened again.
        private static void KeepForRestart()
        {
            if (_session.Length == 0) return;
            try
            {
                // Or the files would be older than what is written down here.
                foreach (var entry in Entries.Values)
                {
                    if (entry.Asset == null || !EditorUtility.IsDirty(entry.Asset) || !EditorUtility.IsPersistent(entry.Asset)) continue;
                    AssetDatabase.SaveAssets();
                    break;
                }
                for (var index = 0; index < SceneManager.sceneCount; index++) ForgetUnsavedEnvironment(SceneManager.GetSceneAt(index));
                foreach (var pair in Entries) if (TeamForgeSceneEnvironment.IsReference(pair.Key)) pair.Value.SceneHash ??= HashOfScene(pair.Key);
                var kept = Keep(true);
                Directory.CreateDirectory(Path.GetDirectoryName(KeptFile));
                File.WriteAllText(KeptFile, JsonUtility.ToJson(kept));
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                TeamForgeDiagnostics.Warning($"What was shared of the Project could not be written down: {exception.Message}");
            }
        }

        private static string ReadKeptFile()
        {
            try { return File.Exists(KeptFile) ? File.ReadAllText(KeptFile) : string.Empty; }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { return string.Empty; }
        }

        // It holds until teammates' changes come in: when Unity ends in another way after that, the files are newer.
        private static void ForgetKeptFile()
        {
            try { if (File.Exists(KeptFile)) File.Delete(KeptFile); }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { }
        }

        private static Kept Keep(bool isRestarted)
        {
            if (_inFlight != null) MarkChanged(_inFlight.Reference);
            var kept = new Kept { session = _session, isRestarted = isRestarted, files = TeamForgeNewAssets.Keep(), lists = TeamForgeSharedList.Keep() };
            kept.notices.AddRange(Notices);
            kept.differences = TeamForgeDifferences.Keep();
            if ((_inFlight ?? _unanswered) is { } sent)
            {
                kept.unanswered = sent.Reference;
                kept.unansweredValues.AddRange(sent.Values.Values);
            }
            foreach (var pair in Entries)
            {
                if (pair.Value.Shared == null && !pair.Value.Changed) continue;
                var entry = new KeptEntry { reference = pair.Key, changed = pair.Value.Changed, isKnown = pair.Value.Shared != null,
                    isMade = pair.Value.IsMade, gone = pair.Value.Gone, sceneHash = pair.Value.SceneHash, isUnsaved = pair.Value.OnDisk != null };
                if (entry.isKnown) foreach (var value in pair.Value.Shared) entry.shared.Add(DtoOf(value.Key, value.Value));
                if (entry.isUnsaved) foreach (var value in pair.Value.OnDisk) entry.onDisk.Add(DtoOf(value.Key, value.Value));
                kept.entries.Add(entry);
            }
            return kept;
        }

        private static void RestoreAfterReload()
        {
            var text = SessionState.GetString(KeptKey, string.Empty);
            SessionState.EraseString(KeptKey);
            if (text.Length == 0) text = ReadKeptFile();
            if (text.Length == 0 || !(JsonUtility.FromJson<Kept>(text) is { } kept) || string.IsNullOrEmpty(kept.session)) return;
            _session = kept.session;
            _isRestarted = kept.isRestarted;
            Notices.UnionWith(kept.notices);
            TeamForgeDifferences.Restore(kept.differences);
            if (!string.IsNullOrEmpty(kept.unanswered)) _unanswered = new Sent { Reference = kept.unanswered, Values = ByPath(kept.unansweredValues) };
            TeamForgeSharedList.Restore(kept.lists);
            TeamForgeNewAssets.Restore(kept.files);
            foreach (var entry in kept.entries)
            {
                Values ValuesOf(List<TeamForgeComponentValueDto> list)
                {
                    var values = new Values(StringComparer.Ordinal);
                    foreach (var value in list) values[value.path] = new TeamForgePropertyValue(value.kind, value.value);
                    return values;
                }
                // The asset is found when it is needed.
                Entries[entry.reference] = new Entry { Shared = entry.isKnown ? ValuesOf(entry.shared) : null, Changed = entry.changed, IsMade = entry.isMade,
                    OnDisk = entry.isUnsaved ? ValuesOf(entry.onDisk) : null,
                    Gone = string.IsNullOrEmpty(entry.gone) ? null : entry.gone, SceneHash = string.IsNullOrEmpty(entry.sceneHash) ? null : entry.sceneHash };
                _anyChanged |= entry.changed;
            }
        }

        internal static bool IsReady => _ready;
        // What teammates have is known here, so what was saved since can be told from it. Unity was closed in the usual way.
        internal static bool Knows(string projectId, string sessionId) => _session.Contains("\n" + projectId + "\n" + sessionId + "\n");
        internal static bool HasUnsent => _anyChanged || _inFlight != null;

        private static bool IsPlaying => EditorApplication.isPlayingOrWillChangePlaymode;

        // For the report of a test that waited in vain.
        internal static string Pending
        {
            get
            {
                var changed = new List<string>();
                foreach (var pair in Entries) if (pair.Value.Changed) changed.Add(pair.Key);
                var waiting = new List<string>();
                foreach (var edit in Waiting.Values) waiting.Add(edit.asset + " " + string.Join(", ", Array.ConvertAll(edit.values, value => value.path + " " + value.value)));
                return $"ready {_ready}, playing {IsPlaying}, on its way {_inFlight?.Reference}, changed {string.Join(", ", changed)}, waiting {string.Join("; ", waiting)}, told {string.Join(", ", Notices)}";
            }
        }

        private static void FollowConnection()
        {
            var connection = TeamForgeConnectionService.State == TeamForgeConnectionState.Connected && TeamForgeConnectionService.AssetEditsAvailable
                ? TeamForgeConnectionService.ConnectionId : string.Empty;
            if (connection == _connection) return;
            _connection = connection;
            _ready = false;
            if (_inFlight != null)
            {
                MarkChanged(_inFlight.Reference);
                _unanswered = _inFlight;
            }
            _inFlight = null;
            TeamForgeNewAssets.Lost();
            if (connection.Length == 0) return;
            var settings = TeamForgeConnectionService.Settings;
            var session = TeamForgeConnectionService.SessionIdentity;
            // By then the same Host can have another address.
            var isSame = TeamForgeConnectionService.IsSameSession(session, _session) ||
                (_isRestarted && Knows(settings.ProjectId, settings.SessionId));
            _session = session;
            _isRestarted = false;
            ForgetKeptFile();
            if (isSame) return;
            Entries.Clear();
            _unanswered = null;
            Waiting.Clear();
            Environments.Clear();
            Notices.Clear();
            TeamForgeDifferences.Clear();
            TeamForgeLayerNames.Clear();
            TeamForgeSharedList.Clear();
            OfScene.Clear();
            TeamForgeNewAssets.Clear();
            _anyChanged = false;
        }

        private static void MarkChanged(string reference)
        {
            if (!Entries.TryGetValue(reference, out var entry)) return;
            entry.Changed = true;
            _anyChanged = true;
        }

        private static void NoteChanges(ref ObjectChangeEventStream stream)
        {
            if (_session.Length == 0) return;
            for (var index = 0; index < stream.length; index++)
            {
                if (stream.GetEventType(index) != ObjectChangeKind.ChangeAssetObjectProperties) continue;
                stream.GetChangeAssetObjectPropertiesEvent(index, out var change);
#if UNITY_6000_6_OR_NEWER
                var asset = Resources.EntityIdToObject(change.entityId);
#else
                var asset = EditorUtility.InstanceIDToObject(change.instanceId);
#endif
                if (!TeamForgeAssetEdits.IsShareable(asset)) NoteBaseline(AssetDatabase.GetAssetPath(asset), DateTime.MinValue);
                if (!TeamForgeAssetEdits.IsShareable(asset) || !(TeamForgeAssetReference.Of(asset) is { } reference)) continue;
                // Without a connection, only a change to what this Editor saw before can be told from what
                // teammates did meanwhile. A tool changes one that nobody selected, and its file has what it was.
                if (_connection.Length == 0) EntryOf(reference, asset).Shared ??= TeamForgeAssetEdits.ReadSaved(asset);
                var entry = EntryOf(reference, asset);
                NoteOnDisk(entry);
                if (entry.Shared != null || _connection.Length != 0) MarkChanged(reference);
                else Notice(reference, $"What was changed in '{asset.name}' without a connection is not shared, because TeamForge had not read it before. " +
                    "Teammates get it with the next Project Baseline.",
                    $"연결이 끊긴 동안 '{asset.name}'에서 바꾼 것은 공유되지 않습니다. TeamForge가 바꾸기 전 값을 읽지 못했습니다. Host가 Project를 다시 올리면 전달됩니다.");
            }
        }

        // Before the first change that is not saved. `before` are its values as long as none was changed.
        private static void NoteOnDisk(Entry entry, Values before = null)
        {
            if (entry.OnDisk != null || !AssetDatabase.IsMainAsset(entry.Asset)) return;
            if (!EditorUtility.IsDirty(entry.Asset)) entry.OnDisk = before;
            // Not read again and again where that cannot be told.
            else entry.OnDisk = TeamForgeAssetEdits.ReadSaved(entry.Asset) ?? new Values(StringComparer.Ordinal);
        }

        internal static void NoteSaved(string guid)
        {
            foreach (var pair in Entries) if (pair.Value.OnDisk != null && pair.Key.StartsWith(guid, StringComparison.Ordinal)) pair.Value.OnDisk = null;
        }

        // By another program, or by a tool that writes the file itself.
        internal static void NoteWrittenOutside(string path)
        {
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (_session.Length == 0 || !TeamForgeAssetEdits.IsShareable(asset) || !(TeamForgeAssetReference.Of(asset) is { } reference)) return;
            var entry = EntryOf(reference, asset);
            var onDisk = entry.OnDisk;
            entry.OnDisk = null;
            // Unity took back what was not saved, and that is nobody's edit.
            if (onDisk != null) PutSharedBack(entry, onDisk);
            // Then teammates' values of the next snapshot count before these.
            if (entry.Shared == null) MarkChanged(reference);
            else NoteDifference(reference, entry);
        }

        // One that was deleted here has what everyone has, and not what its file had.
        internal static void NoteRestored(string path)
        {
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (asset == null || !(TeamForgeAssetReference.Of(asset) is { } reference) || !Entries.TryGetValue(reference, out var entry)) return;
            entry.Asset = asset;
            entry.OnDisk = null;
            PutSharedBack(entry, null);
        }

        // Its file went to someone who had deleted it, without what was changed in it during the Session.
        internal static void ShareAll(string reference)
        {
            if (!Entries.TryGetValue(reference, out var entry) || entry.Shared == null) return;
            entry.Shared = null;
            MarkChanged(reference);
        }

        // It is made here anew.
        internal static void Forget(string reference) => Entries.Remove(reference);

        // Where the file still has what it had before, or everywhere without that.
        private static void PutSharedBack(Entry entry, Values onDisk)
        {
            if (entry.Shared == null || !TeamForgeAssetEdits.IsShareable(entry.Asset) || !(TeamForgeAssetEdits.Read(entry.Asset) is { } now)) return;
            bool IsAsBefore(string path) => onDisk == null || (now.TryGetValue(path, out var value) ? onDisk.TryGetValue(path, out var had) && had.Equals(value) : !onDisk.ContainsKey(path));
            var values = new List<TeamForgeComponentValueDto>();
            foreach (var pair in entry.Shared)
                if (!pair.Value.IsLocal && IsAsBefore(pair.Key) && !(now.TryGetValue(pair.Key, out var here) && here.Equals(pair.Value))) values.Add(DtoOf(pair.Key, pair.Value));
            if (values.Count == 0) return;
            NoteOnDisk(entry, now);
            // A list has its size before its elements.
            values = values.OrderBy(value => value.path.EndsWith(".Array.size", StringComparison.Ordinal) ? value.path.Length : int.MaxValue).ToList();
            using (TeamForgeRemoteApplyScope.Enter()) TeamForgeAssetEdits.Write(entry.Asset, values);
        }

        private static TeamForgeComponentValueDto DtoOf(string path, TeamForgePropertyValue value) =>
            new TeamForgeComponentValueDto { path = path, kind = value.Kind, value = value.Text };

        // Data that painting a Terrain or a bake writes: too large to send while
        // it changes, and nothing in the Scene shows that teammates lack it.
        private static readonly HashSet<string> BaselineTypes = new HashSet<string>(StringComparer.Ordinal)
            { "TerrainData", "NavMeshData", "LightingDataAsset", "OcclusionCullingData" };

        internal static void NoteBaseline(string path, DateTime changedSince)
        {
            if (_connection.Length == 0 || string.IsNullOrEmpty(path) || Notices.Contains(path) ||
                !BaselineTypes.Contains(TeamForgeMediaAssets.TypeNameOf(path)) ||
                // Unity also imports a file again that nobody changed.
                (changedSince != DateTime.MinValue && File.GetLastWriteTimeUtc(path) <= changedSince)) return;
            if (TeamForgeConnectionService.AssetMediaAvailable && TeamForgeMediaAssets.IsData(path))
            {
                if (changedSince == DateTime.MinValue && Notices.Add(path)) TeamForgeDiagnostics.Warning(TeamForgeEditorLanguage.UseKorean()
                    ? $"'{path}'은(는) Project를 저장할 때마다 팀원에게 갑니다." : $"'{path}' goes to teammates each time you save the Project.");
                return;
            }
            Notice(path, $"'{path}' is not sent to teammates while you change it. They get it with the next Project Baseline.",
                $"'{path}'은(는) 바꾸는 동안 팀원에게 가지 않습니다. Host가 Project를 다시 올리면 전달됩니다.");
        }

        private static Entry EntryOf(string reference, Object asset)
        {
            if (!Entries.TryGetValue(reference, out var entry)) Entries[reference] = entry = new Entry();
            entry.Asset = asset;
            return entry;
        }

        // Remembers the values before the user changes one: an Inspector
        // shows an asset, or a Renderer's Materials, only when selected.
        private static void ObserveSelected()
        {
            // Without a connection, what is here is still what everyone had when it ended.
            if (!_ready && (_session.Length == 0 || _connection.Length != 0)) return;
            var left = MaximumObserved;
            foreach (var selected in Selection.objects)
            {
                if (left <= 0) return;
                if (!(selected is GameObject target)) { Observe(selected); left--; continue; }
                foreach (var renderer in target.GetComponents<Renderer>())
                    foreach (var material in renderer.sharedMaterials) { Observe(material); left--; }
            }
        }

        private static void Observe(Object asset)
        {
            if (!TeamForgeAssetEdits.IsShareable(asset) || !(TeamForgeAssetReference.Of(asset) is { } reference)) return;
            TeamForgeSharedParts.ReadNow(asset);
            var entry = EntryOf(reference, asset);
            if (!entry.Changed && _inFlight?.Reference != reference) entry.Shared = TeamForgeAssetEdits.Read(asset);
        }

        // Unity does not say that an Environment changed, so it is compared.
        private static void NoteEnvironment()
        {
            foreach (var id in TeamForgeSceneEnvironment.LocalFileIds) NoteEnvironment(id);
        }

        private static void NoteEnvironment(string localFileId)
        {
            string reference = null;
            var environment = IsPlaying ? null : TeamForgeSceneEnvironment.Current(localFileId, out reference);
            OfScene.TryGetValue(localFileId, out var before);
            if (environment != before.Asset || reference != before.Reference ||
                (environment != null && Entries.TryGetValue(reference, out var restored) && restored.Asset == null))
            {
                OfScene[localFileId] = (environment, reference);
                if (environment == null) return;
                // Before scripts were compiled, or its Scene was saved and closed, it was the same one.
                Entries.TryGetValue(reference, out var known);
                if (known != null && known.Asset == null && (known.SceneHash == null || known.SceneHash == HashOfScene(reference)))
                {
                    known.Asset = environment;
                    known.SceneHash = null;
                    _anyChanged |= known.Changed;
                }
                else if (known == null || known.Asset != environment)
                    Entries[reference] = new Entry { Asset = environment, Shared = TeamForgeAssetEdits.Read(environment) };
                if (_connection.Length != 0 && Environments.TryGetValue(reference, out var changed)) Apply(changed, true);
            }
            if (environment == null || !Entries.TryGetValue(reference, out var entry) || entry.Changed || entry.Shared == null ||
                _inFlight?.Reference == reference) return;
            NoteDifference(reference, entry);
        }

        // When it is another one after Unity was closed, someone replaced the file, and that is nobody's edit.
        private static string HashOfScene(string reference)
        {
            var path = AssetDatabase.GUIDToAssetPath(reference.Substring(0, 32));
            if (path.Length == 0 || !File.Exists(path)) return string.Empty;
            using (var file = File.OpenRead(path)) return TeamForgeMediaFiles.Sha256Of(file);
        }

        // One closed without saving has what its file says when it is opened again.
        private static void ForgetUnsavedEnvironment(Scene scene)
        {
            if (!scene.isDirty) return;
            foreach (var id in TeamForgeSceneEnvironment.LocalFileIds) Entries.Remove(AssetDatabase.AssetPathToGUID(scene.path) + id);
        }

        // Nor that a Layer got a name, or that another setting changed.
        private static void NoteSettings()
        {
            // It is typed letter by letter.
            if (EditorGUIUtility.editingTextField) return;
            NoteSettings(TeamForgeLayerNames.Reference, TeamForgeLayerNames.Asset);
            var isDue = EditorApplication.timeSinceStartup >= _nextSettingsCheck;
            if (isDue) _nextSettingsCheck = EditorApplication.timeSinceStartup + 1.0;
            foreach (var reference in TeamForgeProjectSettings.References)
            {
                Entries.TryGetValue(reference, out var known);
                // What a running game did to them is nobody's edit.
                if (_hasPlayed && known?.Changed == false) known.Shared = null;
                if (isDue || known?.Shared == null) NoteSettings(reference, TeamForgeProjectSettings.Of(reference));
            }
            _hasPlayed = false;
        }

        private static void NoteSettings(string reference, Object settings)
        {
            if (settings == null) return;
            var entry = EntryOf(reference, settings);
            entry.Shared ??= TeamForgeAssetEdits.Read(settings);
            if (entry.Changed || _inFlight?.Reference == reference) return;
            if (!TeamForgeProjectSettings.IsReference(reference) || TeamForgeProjectSettings.IsWorthALook(reference, settings)) NoteDifference(reference, entry);
        }

        // A change since the last look, before something else changes them.
        private static void NoteUnseen(string reference)
        {
            if (!_hasPlayed && Entries.TryGetValue(reference, out var entry) && entry.Shared != null && !entry.Changed && _inFlight?.Reference != reference &&
                TryLoad(reference, out var settings)) NoteDifference(reference, EntryOf(reference, settings));
        }

        private static void NoteDifference(string reference, Entry entry)
        {
            foreach (var pair in TeamForgeAssetEdits.Read(entry.Asset))
                if (!entry.Shared.TryGetValue(pair.Key, out var shared) || !shared.Equals(pair.Value))
                {
                    MarkChanged(reference);
                    return;
                }
        }

        private static void Update()
        {
            _hasPlayed |= IsPlaying;
            if (_ready && !IsPlaying) TeamForgeNewAssets.Update();
            if (_connection.Length != 0) TeamForgeMediaAssets.Update();
            TeamForgeSharedScripts.Update();
            TeamForgeSharedDeletes.Refresh();
            TeamForgeSharedPackages.Refresh();
            // Also without a connection: the Scene can be closed, or a game run, before there is one again.
            if ((_ready || (_connection.Length == 0 && _session.Length != 0)) && !IsPlaying && EditorApplication.timeSinceStartup >= _nextEnvironmentCheck)
            {
                _nextEnvironmentCheck = EditorApplication.timeSinceStartup + EnvironmentIntervalSeconds;
                NoteEnvironment();
                NoteSettings();
            }
            if (!_anyChanged || !_ready || _inFlight != null || IsPlaying || EditorApplication.timeSinceStartup < _notBefore) return;
            // A new part first: what it is in refers to it.
            if (SendChanged(true) || SendChanged(false)) return;
            _anyChanged = false;
        }

        private static bool SendChanged(bool made)
        {
            foreach (var pair in Entries)
            {
                if (!pair.Value.Changed || (made && !pair.Value.IsMade)) continue;
                // The values are in its Scene, so they go once that is open again.
                if (pair.Value.Asset == null && TeamForgeSceneEnvironment.IsReference(pair.Key)) continue;
                pair.Value.Changed = false;
                if (TrySend(pair.Key, pair.Value)) return true;
            }
            return false;
        }

        // An object that this user added to a file that everyone has.
        internal static void ShareMade(string reference, Object part)
        {
            var entry = EntryOf(reference, part);
            entry.Gone = null;
            entry.IsMade = true;
            entry.Shared = new Values(StringComparer.Ordinal);
            MarkChanged(reference);
        }

        // One that this user took out of it. The type is null when its script is gone too.
        internal static void ShareGone(string reference, string type)
        {
            Entries.TryGetValue(reference, out var entry);
            // Unity's part of a destroyed object is gone, and its C# object is not.
            type = entry?.Asset is { } was ? TeamForgeComponentProperties.TypeNameOf(was.GetType()) : type;
            Waiting.Remove(reference);
            if (type == null) return;
            Entries[reference] = new Entry { Gone = type };
            MarkChanged(reference);
        }

        // False when there is nothing to send.
        private static bool TrySend(string reference, Entry entry)
        {
            if (entry.Asset == null && entry.Gone == null && TryLoad(reference, out Object asset)) entry.Asset = asset;
            if (entry.Asset == null && entry.Gone == null) return false;
            var now = entry.Gone != null ? null : TeamForgeAssetEdits.Read(entry.Asset);
            var values = entry.Gone != null ? new List<TeamForgeComponentValueDto> { TeamForgeSharedParts.GoneValue() } : now == null ? null : ChangedValues(entry, now);
            if (values != null && entry.IsMade) TeamForgeSharedParts.AddBeside(entry.Asset, values);
            if (values != null && values.Count == 0) return false;
            if (values != null && entry.Gone == null) TeamForgeSharedList.AddBeside(reference, values, entry.Shared);
            var sizes = values == null || entry.Shared == null ? Array.Empty<TeamForgeComponentValueDto>()
                : TeamForgeListAdditions.SizesOf(values, entry.Shared, entry.OutdatedSizes);
            var message = new AssetEditMessage
            {
                type = "asset_edit",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = Guid.NewGuid().ToString("N"),
                userId = TeamForgeConnectionService.Settings.UserId.Trim(),
                asset = reference,
                assetType = entry.Gone ?? TeamForgeComponentProperties.TypeNameOf(entry.Asset.GetType()),
                values = values?.ToArray(),
                listSizes = sizes,
            };
            if (values == null || Encoding.UTF8.GetByteCount(JsonUtility.ToJson(message)) > TeamForgeAssetEdits.MaximumAssetBytes)
            {
                entry.Shared = now;
                entry.IsMade = false;
                Notice(reference, $"'{entry.Asset.name}' has more values than TeamForge can share while it is edited. Share the file instead.",
                    $"'{entry.Asset.name}'은(는) 값이 너무 많아 고치는 동안 공유할 수 없습니다. 파일을 직접 전달하세요.");
                return false;
            }
            foreach (var value in values) TeamForgeSharedDeletes.NoteUse(value.value);
            if (!TeamForgeConnectionService.SendAssetEdit(message))
            {
                entry.Changed = true;
                return true;
            }
            _inFlight = new Sent { RequestId = message.requestId, Reference = reference, Values = ByPath(values), ListSizes = sizes };
            // Mine is later than a teammate's value that could not be written here.
            Forget(reference, _inFlight.Values);
            _notBefore = EditorApplication.timeSinceStartup + IntervalSeconds;
            return true;
        }

        private static bool TryLoad(string reference, out Object asset) => reference == TeamForgeLayerNames.Reference
            ? (asset = TeamForgeLayerNames.Asset) != null
            : TeamForgeProjectSettings.IsReference(reference) ? (asset = TeamForgeProjectSettings.Of(reference)) != null : TeamForgeAssetReference.TryLoad(reference, out asset);

        private static List<TeamForgeComponentValueDto> ChangedValues(Entry entry, Values now)
        {
            // Nobody looked at it before it changed, so which value did is not known.
            entry.Shared ??= new Values(StringComparer.Ordinal);
            TeamForgeManagedReferences.ForgetReplaced(entry.Shared, now);
            var values = new List<TeamForgeComponentValueDto>();
            foreach (var pair in now)
                if (!pair.Value.IsLocal && !(entry.Shared.TryGetValue(pair.Key, out var shared) && shared.Equals(pair.Value)))
                    values.Add(new TeamForgeComponentValueDto { path = pair.Key, kind = pair.Value.Kind, value = pair.Value.Text });
            foreach (var path in new List<string>(entry.Shared.Keys))
            {
                if (now.ContainsKey(path)) continue;
                // An element past the end of its list goes with the list's new size.
                if (entry.Asset is Material) values.Add(new TeamForgeComponentValueDto { path = path, kind = TeamForgeAssetEdits.Gone, value = string.Empty });
                else entry.Shared.Remove(path);
            }
            return values;
        }

        private static void OnMessage(string type, string json)
        {
            FollowConnection();
            if (type.StartsWith("asset_media", StringComparison.Ordinal))
            {
                TeamForgeMediaAssets.OnMessage(type, json, _connection);
                return;
            }
            if (type.StartsWith("asset_moves", StringComparison.Ordinal))
            {
                TeamForgeAssetMoves.OnMessage(type, json, _connection);
                return;
            }
            if (type.StartsWith("asset_deletes", StringComparison.Ordinal))
            {
                TeamForgeSharedDeletes.OnMessage(type, json, _connection);
                return;
            }
            if (type.StartsWith("asset_packages", StringComparison.Ordinal))
            {
                TeamForgeSharedPackages.OnMessage(type, json, _connection);
                return;
            }
            if (type.StartsWith("asset_file", StringComparison.Ordinal))
            {
                TeamForgeNewAssets.OnMessage(type, json, _connection);
                return;
            }
            if (type == "asset_edits_snapshot")
            {
                var snapshot = TeamForgeProtocol.Deserialize<AssetEditsSnapshotMessage>(json);
                var edits = snapshot?.assets ?? Array.Empty<TeamForgeAssetEditDto>();
                if (_unanswered != null && Array.Find(edits, edit => edit.asset == _unanswered.Reference) is { values: { } } last && HasArrived(_unanswered, last.values))
                    SettleTaken(_unanswered);
                MakeParts(edits);
                foreach (var edit in edits) Apply(edit, true);
                if (snapshot == null || snapshot.more) return;
                _unanswered = null;
                _ready = true;
                TeamForgeNewAssets.ForgetUnanswered();
                if (TeamForgeConnectionService.AssetFilesAvailable) TeamForgeNewAssets.Start();
                ObserveSelected();
                return;
            }
            var applied = TeamForgeProtocol.Deserialize<AssetEditAppliedMessage>(json);
            if (applied == null) return;
            if (_inFlight != null && applied.requestId == _inFlight.RequestId && applied.connectionId == _connection)
            {
                SettleTaken(_inFlight);
                _inFlight = null;
            }
            else if (applied.connectionId != _connection)
                Apply(new TeamForgeAssetEditDto { asset = applied.asset, assetType = applied.assetType, values = applied.values }, false);
        }

        private static void OnRefused(ProtocolErrorMessage error)
        {
            TeamForgeNewAssets.OnRefused(error);
            if (_inFlight == null || error == null || error.requestId != _inFlight.RequestId) return;
            if (error.code == "asset_list_outdated")
            {
                SendAgain();
                return;
            }
            // The edit stays in this Project; it is not sent again by itself.
            var name = Entries.TryGetValue(_inFlight.Reference, out var entry) && entry.Asset != null ? entry.Asset.name : _inFlight.Reference;
            Notice("refused " + _inFlight.Reference, $"What you changed in '{name}' is not shared: {error.message} Teammates get it with the next Project Baseline.",
                $"'{name}'에서 바꾼 것은 공유되지 않습니다. Session이 받지 않았습니다({error.code}). Host가 Project를 다시 올리면 전달됩니다.");
            Settle(_inFlight);
            _inFlight = null;
        }

        // A teammate changed the list first, which is here already. What differs from it now goes out.
        private static void SendAgain()
        {
            var sent = _inFlight;
            _inFlight = null;
            if (!Entries.TryGetValue(sent.Reference, out var entry)) return;
            if (entry.Shared != null)
            {
                foreach (var value in sent.Theirs) TeamForgeListAdditions.ForgetPastEnd(entry.Shared, value);
                foreach (var value in sent.Theirs) Put(entry.Shared, value);
            }
            // Where the teammate's size could not be written here, the next edit would be refused again and again.
            entry.OutdatedSizes = new Values(StringComparer.Ordinal);
            foreach (var size in sent.ListSizes) Put(entry.OutdatedSizes, size);
            MarkChanged(sent.Reference);
        }

        private static bool HasArrived(Sent sent, IEnumerable<TeamForgeComponentValueDto> now)
        {
            // Of an object that was added or taken out, all is sent again.
            if (sent.Values.ContainsKey(TeamForgeSharedParts.Made)) return false;
            var values = ByPath(now);
            foreach (var value in sent.Values.Values)
                if (!values.TryGetValue(value.path, out var there) || there.kind != value.kind ||
                    (there.value != value.value && !TeamForgeListAdditions.IsLonger(there, value))) return false;
            return true;
        }

        private static void Settle(Sent sent)
        {
            if (Entries.TryGetValue(sent.Reference, out var entry) && sent.Values.TryGetValue(TeamForgeSharedParts.Made, out var part))
            {
                if (part.kind != TeamForgeAssetEdits.Gone) entry.IsMade = false;
                else if (entry.Gone != null) Entries.Remove(sent.Reference);
            }
            if (entry?.Shared != null)
            {
                entry.OutdatedSizes = null;
                foreach (var value in sent.Values.Values) TeamForgeListAdditions.ForgetPastEnd(entry.Shared, value);
                foreach (var value in sent.Values.Values) Put(entry.Shared, value);
                if (TeamForgeSceneEnvironment.Is(entry.Asset))
                    Merge(Environments, sent.Reference, TeamForgeComponentProperties.TypeNameOf(entry.Asset.GetType()), sent.Values.Values);
            }
            if (sent.Reference == TeamForgeLayerNames.Reference) TeamForgeLayerNames.NoteShared(sent.Values.Values);
            TeamForgeSharedList.NoteShared(sent.Reference, sent.Values.Values);
        }

        private static void SettleTaken(Sent sent)
        {
            Settle(sent);
            // It replaced what a teammate had changed before and could not be written here yet.
            Forget(sent.Reference, sent.Values);
        }

        private static void Put(Values values, TeamForgeComponentValueDto value)
        {
            if (value.kind == TeamForgeAssetEdits.Gone) values.Remove(value.path);
            else values[value.path] = new TeamForgePropertyValue(value.kind, value.value);
        }

        private static bool Has(Values values, TeamForgeComponentValueDto value) => values.TryGetValue(value.path, out var own)
            ? own.Equals(new TeamForgePropertyValue(value.kind, value.value)) : value.kind == TeamForgeAssetEdits.Gone;

        private static void MakeParts(IReadOnlyCollection<TeamForgeAssetEditDto> edits)
        {
            if (IsPlaying || EditorApplication.isUpdating) return;
            var wanted = new List<TeamForgeAssetEditDto>();
            foreach (var edit in edits)
                if (TeamForgeAssetEdits.AreValid(edit) && !(Entries.TryGetValue(edit.asset, out var entry) && entry.Gone != null)) wanted.Add(edit);
            foreach (var made in TeamForgeSharedParts.Make(wanted)) Entries.Remove(made);
        }

        private static void Apply(TeamForgeAssetEditDto edit, bool snapshot)
        {
            if (!TeamForgeAssetEdits.AreValid(edit))
            {
                TeamForgeDiagnostics.Warning("Rejected invalid asset values.");
                return;
            }
            var values = edit.values;
            // Of an object that is not here yet, and not of the one that still is.
            if (Waiting.TryGetValue(edit.asset, out var waiting) && Array.Exists(waiting.values, type => TeamForgeManagedReferences.IsType(type.path) &&
                Array.Exists(values, value => TeamForgeManagedReferences.IsPartOf(type.path, value.path)) && !Array.Exists(values, value => value.path == type.path)))
            {
                Merge(Waiting, edit.asset, edit.assetType, values);
                values = Waiting[edit.asset].values;
            }
            Forget(edit.asset, ByPath(values));
            // A part of a file that was added to it or taken out.
            if (Array.Find(values, value => value.path == TeamForgeSharedParts.Made) is { } part)
            {
                var isGone = part.kind == TeamForgeAssetEdits.Gone;
                if (isGone) Waiting.Remove(edit.asset);
                if (IsPlaying || EditorApplication.isUpdating)
                {
                    Merge(Waiting, edit.asset, edit.assetType, isGone ? new[] { part } : values);
                    return;
                }
                // What this user did to it meanwhile goes out next.
                if (Entries.TryGetValue(edit.asset, out var mine) && (isGone ? mine.IsMade : mine.Gone != null)) return;
                if (isGone)
                {
                    TeamForgeSharedParts.Remove(edit.asset);
                    if (!TeamForgeAssetReference.TryLoad(edit.asset, out Object _)) Entries.Remove(edit.asset);
                    return;
                }
                MakeParts(new[] { edit });
            }
            Object asset;
            if (TeamForgeSceneEnvironment.IsReference(edit.asset))
            {
                Merge(Environments, edit.asset, edit.assetType, values);
                // What was changed here since the last look is an edit as well.
                NoteEnvironment();
                // Applied once its Scene is the active one.
                asset = null;
                foreach (var one in OfScene.Values) if (one.Reference == edit.asset) asset = one.Asset;
                if (asset == null) return;
            }
            else if (IsPlaying || !TryLoad(edit.asset, out asset) || asset == null)
            {
                Merge(Waiting, edit.asset, edit.assetType, values);
                return;
            }
            var isLayers = edit.asset == TeamForgeLayerNames.Reference;
            var isSettings = isLayers || TeamForgeProjectSettings.IsReference(edit.asset);
            if (isSettings) NoteUnseen(edit.asset);
            var now = (isSettings || TeamForgeAssetEdits.IsShareable(asset)) && TeamForgeComponentProperties.TypeNameOf(asset.GetType()) == edit.assetType
                ? TeamForgeAssetEdits.Read(asset) : null;
            if (now == null)
            {
                Notice("theirs " + edit.asset, $"A teammate changed '{asset.name}', which is a different or read-only asset in your Project. Your copy was kept.",
                    $"팀원이 '{asset.name}'을(를) 바꿨지만, 내 프로젝트의 것은 다른 asset이거나 읽기 전용이라 그대로 뒀습니다.");
                return;
            }

            var entry = EntryOf(edit.asset, asset);
            var write = new List<TeamForgeComponentValueDto>();
            // Mine reaches the Coordinator after this one.
            bool IsSent(TeamForgeComponentValueDto value) => _inFlight?.Reference == edit.asset && _inFlight.Values.ContainsKey(value.path);
            // An edit still to be sent is the later one, except where a
            // teammate changed the same value while this Editor was away.
            bool IsLater(TeamForgeComponentValueDto value) => entry.Changed && entry.Shared != null &&
                !(now.TryGetValue(value.path, out var own)
                    ? entry.Shared.TryGetValue(value.path, out var shared) && shared.Equals(own) : !entry.Shared.ContainsKey(value.path)) &&
                (!snapshot || Has(entry.Shared, value));
            TeamForgeComponentValueDto unsentTo = null;
            var additions = TeamForgeListAdditions.Of(values, now, entry.Changed || _inFlight?.Reference == edit.asset ? entry.Shared : null);
            var objects = TeamForgeManagedReferences.Plan.Of(values, now, entry.Changed || _inFlight?.Reference == edit.asset ? entry.Shared : null, value => IsSent(value) || IsLater(value));
            if (entry.Shared != null) foreach (var value in values) TeamForgeListAdditions.ForgetPastEnd(entry.Shared, value);
            foreach (var value in values)
            {
                if (TeamForgeSharedList.IsBeside(edit.asset, value.path) || TeamForgeSharedParts.IsBeside(value.path) || additions.Has(value.path)) continue;
                if (TeamForgeSharedList.Is(edit.asset, value.path))
                {
                    if (!now.TryGetValue(value.path, out var mine))
                    {
                        Notice(value.path, TeamForgeSharedList.WhyNotShared(value.path, false), TeamForgeSharedList.WhyNotShared(value.path, true));
                        continue;
                    }
                    // What each of two people did to the list counts, whoever was later.
                    if (IsSent(value) || (entry.Shared != null && entry.Shared.TryGetValue(value.path, out var had) && !had.Equals(mine))) unsentTo = value;
                    var both = TeamForgeSharedList.Merge(edit, value, mine.Text, entry.Shared != null && entry.Shared.TryGetValue(value.path, out var known) ? known.Text : null);
                    if (both != mine.Text) write.Add(new TeamForgeComponentValueDto { path = value.path, kind = value.kind, value = both });
                    if (both != mine.Text && Array.Find(values, other => other.path == value.path + TeamForgeSharedList.Places) is { } places) write.Add(places);
                    continue;
                }
                if (IsSent(value) || objects.IsKept(value.path))
                {
                    if (IsSent(value)) _inFlight.Theirs.Add(value);
                    // Of a new object, also what this Editor sent before.
                    if (IsSent(value) && objects.IsMade(value.path)) write.Add(_inFlight.Values[value.path]);
                    continue;
                }
                var isLater = IsLater(value);
                if (entry.Shared != null) Put(entry.Shared, value);
                // All of a new object's values, whatever the one before it had.
                if (objects.IsMade(value.path) || (!Has(now, value) && !isLater)) write.Add(value);
            }
            objects.AddShared(write);
            write.AddRange(additions.Write);
            if (write.Count != 0) Write(edit, entry, now, write);
            if (additions.Any && TeamForgeAssetEdits.Read(asset) is { } together)
            {
                additions.SetShared(entry.Shared, together);
                _inFlight?.Theirs.RemoveAll(value => _inFlight.Reference == edit.asset && additions.Has(value.path));
                MarkChanged(edit.asset);
            }
            // The list with both goes out next. One that only had more all along does not.
            if (unsentTo != null && entry.Shared != null) Put(entry.Shared, unsentTo);
            if (isLayers) TeamForgeLayerNames.NoteShared(values);
            TeamForgeSharedList.NoteShared(edit.asset, values);
            if (!entry.Changed) entry.Shared ??= TeamForgeAssetEdits.Read(asset);
        }

        private static void Write(TeamForgeAssetEditDto edit, Entry entry, Values before, List<TeamForgeComponentValueDto> values)
        {
            Dictionary<string, string> refused;
            // Undoing an older edit of it would bring back what it replaced.
            Undo.ClearUndo(entry.Asset);
            NoteOnDisk(entry, before);
            using (TeamForgeRemoteApplyScope.Enter()) refused = TeamForgeAssetEdits.Write(entry.Asset, values);
            var after = TeamForgeAssetEdits.Read(entry.Asset);
            if (entry.Shared != null && after != null)
            {
                // Also what Unity changed along with them, and what stayed as it was.
                foreach (var pair in after)
                    if (!before.TryGetValue(pair.Key, out var prior) || !prior.Equals(pair.Value)) entry.Shared[pair.Key] = pair.Value;
                foreach (var path in refused.Keys)
                    if (after.TryGetValue(path, out var kept)) entry.Shared[path] = kept;
                    else entry.Shared.Remove(path);
            }
            if (refused.Count != 0)
            {
                Merge(Waiting, edit.asset, edit.assetType, values.FindAll(value => refused.ContainsKey(value.path)));
                // Those have a notice of their own.
                if (!TeamForgeLayerNames.Is(entry.Asset)) foreach (var pair in refused)
                {
                    Notice("theirs " + edit.asset, $"A teammate's change of '{entry.Asset.name}' could not be applied: {pair.Key} {pair.Value}.",
                        $"팀원이 '{entry.Asset.name}'에서 바꾼 '{pair.Key}' 값을 넣지 못했습니다.");
                    break;
                }
            }
            else if (!Waiting.ContainsKey(edit.asset) && Notices.Remove("theirs " + edit.asset)) TeamForgeDifferences.Remove("theirs " + edit.asset);
            SceneView.RepaintAll();
        }

        private static void Merge(Dictionary<string, TeamForgeAssetEditDto> into, string reference, string type, IEnumerable<TeamForgeComponentValueDto> values)
        {
            var all = into.TryGetValue(reference, out var held) && held.assetType == type
                ? ByPath(held.values) : new Dictionary<string, TeamForgeComponentValueDto>(StringComparer.Ordinal);
            TeamForgeManagedReferences.ForgetReplaced(all, values);
            foreach (var value in values) all[value.path] = value;
            into[reference] = new TeamForgeAssetEditDto { asset = reference, assetType = type, values = ToArray(all) };
        }

        private static void Forget(string reference, Dictionary<string, TeamForgeComponentValueDto> newer)
        {
            if (!Waiting.TryGetValue(reference, out var waiting)) return;
            var still = ByPath(waiting.values);
            TeamForgeManagedReferences.ForgetReplaced(still, newer.Values);
            foreach (var path in newer.Keys) still.Remove(path);
            waiting.values = ToArray(still);
            if (waiting.values.Length == 0) Waiting.Remove(reference);
        }

        private static void RetryWaiting()
        {
            if (Waiting.Count == 0 || IsPlaying) return;
            var edits = new List<TeamForgeAssetEditDto>(Waiting.Values);
            MakeParts(edits);
            foreach (var edit in edits) Apply(edit, false);
        }

        // Once in a Session.
        internal static void Notice(string reference, string english, string korean, string listedAs = null)
        {
            if (Notices.Add(reference)) TeamForgeDifferences.Warn(listedAs ?? reference, english, korean);
        }

        private static Dictionary<string, TeamForgeComponentValueDto> ByPath(IEnumerable<TeamForgeComponentValueDto> values)
        {
            var byPath = new Dictionary<string, TeamForgeComponentValueDto>(StringComparer.Ordinal);
            foreach (var value in values) byPath[value.path] = value;
            return byPath;
        }

        private static TeamForgeComponentValueDto[] ToArray(Dictionary<string, TeamForgeComponentValueDto> values)
        {
            var array = new TeamForgeComponentValueDto[values.Count];
            values.Values.CopyTo(array, 0);
            return array;
        }
    }
}
