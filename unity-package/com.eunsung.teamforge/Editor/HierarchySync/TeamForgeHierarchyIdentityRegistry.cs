using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge
{
    [InitializeOnLoad]
    public static class TeamForgeHierarchyIdentityRegistry
    {
        private const string LogicalPrefix = "tf:";
        private const string PersistencePath = "Library/TeamForge/hierarchy-ids-v1.json";
        private static readonly Dictionary<EntityId, string> LogicalByEntityId = new Dictionary<EntityId, string>();
        private static readonly Dictionary<string, EntityId> EntityIdByLogical = new Dictionary<string, EntityId>(StringComparer.Ordinal);
        private static readonly SavedAliasFile AliasFile = new SavedAliasFile(PersistencePath);
        private static readonly Dictionary<string, string> GlobalByLogical;
        private static readonly Dictionary<string, string> LogicalByGlobal;
        private const string RetiredKey = "TeamForge.HierarchyIds.Retired";
        private static readonly Dictionary<string, string> RetiredByGlobal = LoadRetired();
        // What Unity does not find by the identity that it has, which it looks through all open Scenes for.
        private static readonly Dictionary<EntityId, string> NotInFile = new Dictionary<EntityId, string>();
        // Since the file was read or written.
        private static bool _aliasesChanged;
        private static readonly HashSet<string> SessionCanonicalLogicalIds = new HashSet<string>(StringComparer.Ordinal);
        private static string _connectionIdentityEpoch = string.Empty;
        private static bool _preserveDurableIdentities;

        internal static event Action SessionIdentityChanged;

        static TeamForgeHierarchyIdentityRegistry()
        {
            var loaded = AliasFile.TryLoad();
            GlobalByLogical = AliasFile.GlobalByLogical;
            LogicalByGlobal = AliasFile.LogicalByGlobal;
            if (!loaded)
            {
                TeamForgeDiagnostics.Warning(AliasFile.SizeLimitExceeded
                    ? "Hierarchy identity cache exceeds the 16 MiB limit and was left untouched. Keep a backup of the original before attempting recovery."
                    : "Hierarchy identity cache could not be loaded. TeamForge will not overwrite it before Unity reloads the cache.");
            }
            AssemblyReloadEvents.beforeAssemblyReload += Persist;
            AssemblyReloadEvents.beforeAssemblyReload += KeepRetired;
            EditorApplication.quitting += Persist;
            EditorSceneManager.sceneSaved += _ => NotInFile.Clear();
            EditorSceneManager.sceneOpened += (_, __) => NotInFile.Clear();
        }

        public static bool IsLogicalId(string objectId)
        {
            if (string.IsNullOrWhiteSpace(objectId) || !objectId.StartsWith(LogicalPrefix, StringComparison.Ordinal) || objectId.Length != 35)
            {
                return false;
            }
            for (var index = LogicalPrefix.Length; index < objectId.Length; index += 1)
            {
                var character = objectId[index];
                if (!((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f')))
                {
                    return false;
                }
            }
            return true;
        }

        internal static bool BeginConnectionIdentityEpoch(string connectionId)
        {
            var nextEpoch = connectionId?.Trim() ?? string.Empty;
            if (string.Equals(_connectionIdentityEpoch, nextEpoch, StringComparison.Ordinal))
            {
                return false;
            }

            _connectionIdentityEpoch = nextEpoch;
            var changed = SessionCanonicalLogicalIds.Count > 0;
            SessionCanonicalLogicalIds.Clear();
            if (changed)
            {
                SessionIdentityChanged?.Invoke();
            }
            return true;
        }

        internal static void PreserveIdentitiesUntilReconnect() => _preserveDurableIdentities = true;
        internal static void AllowIdentityBinding() => _preserveDurableIdentities = false;

        internal static bool IsSessionCanonicalLogicalId(string logicalId)
        {
            return IsLogicalId(logicalId) && SessionCanonicalLogicalIds.Contains(logicalId);
        }

        internal static bool TryGetSessionLogicalId(GameObject target, out string logicalId)
        {
            if (TryGetLogicalId(target, out logicalId) && SessionCanonicalLogicalIds.Contains(logicalId))
            {
                return true;
            }
            logicalId = string.Empty;
            return false;
        }

        // The name that the Session has for it, whatever its file says. Asks Unity for nothing.
        internal static bool TryGetNamed(GameObject target, out string logicalId) =>
            LogicalByEntityId.TryGetValue(target.GetEntityId(), out logicalId) && SessionCanonicalLogicalIds.Contains(logicalId);

        public static bool TryGetKnownId(GameObject target, out string objectId)
        {
            objectId = string.Empty;
            if (target == null || !target.scene.IsValid() || !target.scene.isLoaded)
            {
                return false;
            }

            var entityId = target.GetEntityId();
            if (LogicalByEntityId.TryGetValue(entityId, out objectId) && IsLogicalId(objectId))
            {
                if (BindGlobalIfAvailable(objectId, target))
                {
                    SessionIdentityChanged?.Invoke();
                }
                return true;
            }

            if (TeamForgeObjectIdentity.TryGetFileObjectId(target, out var globalObjectId))
            {
                if (LogicalByGlobal.TryGetValue(globalObjectId, out var logicalId) && IsLogicalId(logicalId) && !IsAnother(logicalId, target))
                {
                    BindLogicalCore(logicalId, target, false);
                    objectId = logicalId;
                    return true;
                }
                objectId = globalObjectId;
                return !TeamForgeSavedIdentityOwners.IsReused(objectId);
            }
            return false;
        }

        public static bool TryGetLogicalId(GameObject target, out string logicalId)
        {
            logicalId = string.Empty;
            if (target == null)
            {
                return false;
            }
            var entityId = target.GetEntityId();
            if (LogicalByEntityId.TryGetValue(entityId, out logicalId) && IsLogicalId(logicalId))
            {
                return true;
            }
            if (TeamForgeObjectIdentity.TryGetFileObjectId(target, out var globalObjectId) &&
                LogicalByGlobal.TryGetValue(globalObjectId, out logicalId) && IsLogicalId(logicalId) && !IsAnother(logicalId, target))
            {
                BindLogicalCore(logicalId, target, false);
                return true;
            }
            logicalId = string.Empty;
            return false;
        }

        // An object dragged in from another Scene can have the number of this one, which is still here.
        private static bool IsAnother(string logicalId, GameObject target) =>
            EntityIdByLogical.TryGetValue(logicalId, out var entityId) && entityId != target.GetEntityId() &&
            Resources.EntityIdToObject(entityId) is GameObject bound && bound != null && bound.scene == target.scene &&
            (!PrefabUtility.IsPartOfPrefabInstance(target) ||
                PrefabUtility.GetOutermostPrefabInstanceRoot(bound) != PrefabUtility.GetOutermostPrefabInstanceRoot(target));

        public static string GetOrCreateLogicalId(GameObject target)
        {
            if (target == null)
            {
                return string.Empty;
            }
            if (_preserveDurableIdentities && TryGetLogicalId(target, out var retained))
            {
                return retained;
            }
            if (LogicalByEntityId.TryGetValue(target.GetEntityId(), out var existing) &&
                IsLogicalId(existing) && SessionCanonicalLogicalIds.Contains(existing))
            {
                return existing;
            }

            var logicalId = LogicalPrefix + Guid.NewGuid().ToString("N");
            BindLogical(logicalId, target);
            return logicalId;
        }

        public static bool BindLogical(string logicalId, GameObject target)
        {
            return BindLogicalCore(logicalId, target, true);
        }

        // One that was only just made. It has an identity of its own already, and looking for each takes long.
        internal static void BindNew(string logicalId, GameObject target) => BindLogicalCore(logicalId, target, true, true);

        // After a reload that forgot whose it is. The Session has to name it
        // before it counts for the current connection.
        internal static bool BindAgain(string logicalId, GameObject target) => BindLogicalCore(logicalId, target, false);

        private static bool BindLogicalCore(string logicalId, GameObject target, bool sessionCanonical, bool isNew = false)
        {
            if (!IsLogicalId(logicalId) || target == null || !target.scene.IsValid() || !target.scene.isLoaded)
            {
                return false;
            }

            var entityId = target.GetEntityId();
            var sessionIdentityChanged = false;
            if (LogicalByEntityId.TryGetValue(entityId, out var previousLogicalId) && previousLogicalId != logicalId)
            {
                if (_preserveDurableIdentities) return false;
                EntityIdByLogical.Remove(previousLogicalId);
                sessionIdentityChanged |= SessionCanonicalLogicalIds.Remove(previousLogicalId);
            }
            if (EntityIdByLogical.TryGetValue(logicalId, out var previousEntityId) && previousEntityId != entityId)
            {
                LogicalByEntityId.Remove(previousEntityId);
            }
            LogicalByEntityId[entityId] = logicalId;
            EntityIdByLogical[logicalId] = entityId;
            if (sessionCanonical)
            {
                sessionIdentityChanged |= SessionCanonicalLogicalIds.Add(logicalId);
            }
            sessionIdentityChanged |= BindGlobalIfAvailable(logicalId, target, isNew);
            if (sessionIdentityChanged)
            {
                SessionIdentityChanged?.Invoke();
            }
            return true;
        }

        // The one that Unity knows it by. Null when it is in no file.
        internal static string SavedIdOf(string objectId) => !IsLogicalId(objectId) ? objectId : GlobalByLogical.TryGetValue(objectId, out var saved) ? saved : null;

        public static bool TryResolve(string logicalId, out GameObject target)
        {
            target = null;
            if (!IsLogicalId(logicalId))
            {
                return false;
            }

            if (EntityIdByLogical.TryGetValue(logicalId, out var entityId))
            {
                target = Resources.EntityIdToObject(entityId) as GameObject;
                if (target != null && target.scene.IsValid() && target.scene.isLoaded)
                {
                    return true;
                }
                EntityIdByLogical.Remove(logicalId);
                LogicalByEntityId.Remove(entityId);
            }

            if (!GlobalByLogical.TryGetValue(logicalId, out var globalObjectId) ||
                !GlobalObjectId.TryParse(globalObjectId, out var parsed) || parsed.identifierType == 0)
            {
                return false;
            }

            if (!TeamForgeObjectIdentity.TryResolveSaved(parsed, globalObjectId, out target)) return false;
            // Its Scene was opened from its file again, where this is still the one before.
            if (LogicalByEntityId.TryGetValue(target.GetEntityId(), out var current) && current != logicalId)
            {
                target = null;
                return false;
            }
            BindLogicalCore(logicalId, target, false);
            return true;
        }

        public static void ForgetLiveObject(string logicalId)
        {
            if (!IsLogicalId(logicalId))
            {
                return;
            }
            if (EntityIdByLogical.TryGetValue(logicalId, out var entityId))
            {
                EntityIdByLogical.Remove(logicalId);
                LogicalByEntityId.Remove(entityId);
            }
            if (SessionCanonicalLogicalIds.Remove(logicalId))
            {
                SessionIdentityChanged?.Invoke();
            }
        }

        // The object goes on under another identity. In its saved Scene it is still the one that
        // had this: when that is opened again and the new one was never shared, it is that.
        internal static void Retire(string logicalId)
        {
            if (GlobalByLogical.TryGetValue(logicalId, out var globalObjectId)) RetiredByGlobal[globalObjectId] = logicalId;
            Forget(logicalId);
        }

        // Compiling a script changes nothing about that. Neither ID has a space.
        private static void KeepRetired()
        {
            var kept = new StringBuilder();
            foreach (var pair in RetiredByGlobal) kept.Append(pair.Key).Append(' ').Append(pair.Value).Append('\n');
            SessionState.SetString(RetiredKey, kept.ToString());
        }

        private static Dictionary<string, string> LoadRetired()
        {
            var retired = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in SessionState.GetString(RetiredKey, string.Empty).Split('\n'))
                if (line.IndexOf(' ') is var space && space > 0) retired[line.Substring(0, space)] = line.Substring(space + 1);
            return retired;
        }

        internal static void TakeBackRetired(GameObject target, HashSet<string> shared)
        {
            if (RetiredByGlobal.Count == 0 || !TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var globalObjectId) || shared.Contains(globalObjectId) ||
                !RetiredByGlobal.TryGetValue(globalObjectId, out var retired) || !shared.Contains(retired) ||
                (TryGetLogicalId(target, out var logicalId) && shared.Contains(logicalId))) return;
            BindAgain(retired, target);
        }

        // The object keeps nothing of this identity, not even in its saved Scene.
        internal static void Forget(string logicalId)
        {
            ForgetLiveObject(logicalId);
            if (!GlobalByLogical.TryGetValue(logicalId, out var globalObjectId)) return;
            GlobalByLogical.Remove(logicalId);
            _aliasesChanged = true;
            if (LogicalByGlobal.TryGetValue(globalObjectId, out var current) && current == logicalId)
                LogicalByGlobal.Remove(globalObjectId);
        }

        // Asking Unity which object an ID is means looking through the Scene. With `afterEdit`,
        // only in Scenes without changes: the IDs in any other one are new once it is saved,
        // which RefreshSavedSceneAliases follows.
        public static void RefreshAndPersist(bool afterEdit = false)
        {
            var sessionIdentityChanged = false;
            if (!afterEdit) NotInFile.Clear();
            foreach (var pair in new List<KeyValuePair<string, EntityId>>(EntityIdByLogical))
            {
                var target = Resources.EntityIdToObject(pair.Value) as GameObject;
                if (target != null && !(afterEdit && target.scene.isDirty))
                {
                    sessionIdentityChanged |= BindGlobalIfAvailable(pair.Key, target);
                }
            }
            if (sessionIdentityChanged)
            {
                SessionIdentityChanged?.Invoke();
            }
            Persist();
        }

        internal static void RefreshSavedSceneAliases(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded || string.IsNullOrEmpty(scene.path)) return;
            if (scene.isDirty)
            {
                // Something changed right after it was saved, but the IDs are new.
                RefreshAndPersist();
                return;
            }
            TeamForgeSavedIdentityOwners.SceneSaved(scene);
            NotInFile.Clear();
            var changed = false;
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var transform in root.GetComponentsInChildren<Transform>(true))
                {
                    var target = transform.gameObject;
                    if (LogicalByEntityId.TryGetValue(target.GetEntityId(), out var logicalId))
                        changed |= BindGlobalIfAvailable(logicalId, target);
                }
            }
            if (changed) SessionIdentityChanged?.Invoke();
            Persist();
        }

        internal static bool HasCurrentSavedAlias(string logicalId, GameObject target) =>
            target != null && GlobalByLogical.TryGetValue(logicalId, out var alias) &&
            TeamForgeObjectIdentity.TryGetFileObjectId(target, out var current) && current == alias &&
            GlobalObjectId.TryParse(alias, out var parsed) && parsed.targetObjectId != 0UL &&
            GlobalObjectId.GlobalObjectIdentifierToObjectSlow(parsed) == target;

        internal static string SavedAliasFor(string logicalId) => GlobalByLogical.TryGetValue(logicalId, out var alias) ? alias : string.Empty;

        private static bool BindGlobalIfAvailable(string logicalId, GameObject target, bool isNew = false)
        {
            if (!TeamForgeObjectIdentity.TryGetFileObjectId(target, out var globalObjectId) ||
                !GlobalObjectId.TryParse(globalObjectId, out var parsed) || parsed.targetObjectId == 0UL)
            {
                return false;
            }
            if (GlobalByLogical.TryGetValue(logicalId, out var currentGlobal) && currentGlobal == globalObjectId &&
                LogicalByGlobal.TryGetValue(globalObjectId, out var currentLogical) && currentLogical == logicalId)
                return false;
            // An object created into a saved Scene can expose a provisional
            // file ID before Unity writes it. Only a currently resolving alias
            // may become the fallback after save/reopen.
            if (NotInFile.TryGetValue(target.GetEntityId(), out var missing) && missing == globalObjectId) return false;
            var resolved = isNew ? target : TeamForgeObjectIdentity.Find(parsed, globalObjectId);
            if (resolved == null) NotInFile[target.GetEntityId()] = globalObjectId;
            var resolvedOwner = resolved as GameObject ?? (resolved as Component)?.gameObject;
            if (resolvedOwner != target) return false;

            if (_preserveDurableIdentities && LogicalByGlobal.TryGetValue(globalObjectId, out var retainedLogical) && retainedLogical != logicalId)
                return false;

            var sessionIdentityChanged = false;
            if (GlobalByLogical.TryGetValue(logicalId, out var previousGlobal) && previousGlobal != globalObjectId)
            {
                LogicalByGlobal.Remove(previousGlobal);
                RetiredByGlobal[previousGlobal] = logicalId;
            }
            if (LogicalByGlobal.TryGetValue(globalObjectId, out var previousLogical) && previousLogical != logicalId)
            {
                GlobalByLogical.Remove(previousLogical);
                if (!EntityIdByLogical.TryGetValue(previousLogical, out var previousEntityId) ||
                    previousEntityId == target.GetEntityId() || Resources.EntityIdToObject(previousEntityId) == null)
                {
                    EntityIdByLogical.Remove(previousLogical);
                    if (LogicalByEntityId.TryGetValue(previousEntityId, out var boundLogical) &&
                        boundLogical == previousLogical)
                    {
                        LogicalByEntityId.Remove(previousEntityId);
                    }
                    sessionIdentityChanged |= SessionCanonicalLogicalIds.Remove(previousLogical);
                }
            }
            GlobalByLogical[logicalId] = globalObjectId;
            LogicalByGlobal[globalObjectId] = logicalId;
            _aliasesChanged = true;
            return sessionIdentityChanged;
        }

        private static void Persist()
        {
            if (!_aliasesChanged || !AliasFile.CanPersist) return;
            _aliasesChanged = !AliasFile.TryPersist();
            if (_aliasesChanged)
            {
                TeamForgeDiagnostics.Warning(AliasFile.SizeLimitExceeded
                    ? "Hierarchy identity cache was not saved because the new snapshot exceeds the 16 MiB limit. The existing file was left untouched."
                    : "Hierarchy identity cache could not be saved.");
            }
        }

        internal sealed class SavedAliasFile
        {
            // The v1 writer emits entries as its only top-level field.
            // JsonUtility treats an explicit null array as empty, so validate
            // the wire type before accepting a genuinely empty cache.
            private static readonly Regex EntryArrayStart = new Regex(
                @"\A[ \t\r\n]*\{[ \t\r\n]*""entries""[ \t\r\n]*:[ \t\r\n]*\[", RegexOptions.CultureInvariant);
            // Aliases accumulate across Scenes, not just the current live object set.
            // Keep room for large existing projects while bounding disk reads and avoiding
            // writing a snapshot that a later Editor could not load.
            private const int MaximumSnapshotBytes = 16 * 1024 * 1024;
            private readonly string _path;
            private readonly int _maximumBytes;
            private readonly Action<string, string> _commit;
            private bool _preserveOriginal;
            internal bool CanPersist => !_preserveOriginal;
            internal bool SizeLimitExceeded { get; private set; }
            internal Dictionary<string, string> GlobalByLogical { get; private set; } = new Dictionary<string, string>(StringComparer.Ordinal);
            internal Dictionary<string, string> LogicalByGlobal { get; private set; } = new Dictionary<string, string>(StringComparer.Ordinal);

            internal SavedAliasFile(string path, Action<string, string> commit = null,
                int maximumBytes = MaximumSnapshotBytes)
            {
                if (maximumBytes <= 0 || maximumBytes > MaximumSnapshotBytes)
                    throw new ArgumentOutOfRangeException(nameof(maximumBytes));
                _path = path;
                _maximumBytes = maximumBytes;
                _commit = commit ?? CommitSnapshot;
            }

            private string ReadSnapshot()
            {
                using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var length = stream.Length;
                    if (length > _maximumBytes)
                    {
                        SizeLimitExceeded = true;
                        throw new InvalidDataException();
                    }
                    var bytes = new byte[(int)length];
                    var count = 0;
                    while (count < bytes.Length)
                    {
                        var read = stream.Read(bytes, count, bytes.Length - count);
                        if (read == 0) throw new InvalidDataException();
                        count += read;
                    }
                    // Preserve the original if the file changes size during the read.
                    if (stream.ReadByte() != -1) throw new InvalidDataException();
                    using (var reader = new StreamReader(new MemoryStream(bytes, false), Encoding.UTF8, true))
                        return reader.ReadToEnd();
                }
            }

            private static void CommitSnapshot(string temporary, string destination)
            {
                if (File.Exists(destination)) File.Replace(temporary, destination, null);
                else File.Move(temporary, destination);
            }

            internal bool TryLoad()
            {
                SizeLimitExceeded = false;
                try
                {
                    string json;
                    try { json = ReadSnapshot(); }
                    catch (FileNotFoundException) { return true; }
                    catch (DirectoryNotFoundException) { return true; }

                    if (!EntryArrayStart.IsMatch(json)) throw new InvalidDataException();
                    var snapshot = JsonUtility.FromJson<PersistedSnapshot>(json);
                    if (snapshot?.entries == null) throw new InvalidDataException();

                    var byLogical = new Dictionary<string, string>(StringComparer.Ordinal);
                    var byGlobal = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var entry in snapshot.entries)
                    {
                        if (entry == null || !IsLogicalId(entry.logicalId) ||
                            string.IsNullOrWhiteSpace(entry.globalObjectId) ||
                            !GlobalObjectId.TryParse(entry.globalObjectId, out var parsed) ||
                            parsed.identifierType == 0 || parsed.targetObjectId == 0UL ||
                            !string.Equals(entry.globalObjectId, parsed.ToString(), StringComparison.Ordinal) ||
                            !byLogical.TryAdd(entry.logicalId, entry.globalObjectId) ||
                            !byGlobal.TryAdd(entry.globalObjectId, entry.logicalId))
                        {
                            throw new InvalidDataException();
                        }
                    }

                    // Publish only a complete one-to-one map; an invalid row
                    // cannot leave half of either lookup pointing at another object.
                    GlobalByLogical = byLogical;
                    LogicalByGlobal = byGlobal;
                    return true;
                }
                catch (Exception)
                {
                    _preserveOriginal = true;
                    return false;
                }
            }

            internal bool TryPersist()
            {
                // A failed startup read must not become an empty/partial
                // replacement at reconnect, assembly reload, or Editor exit.
                // The load warning already explains why this save is skipped.
                if (!CanPersist) return false;
                SizeLimitExceeded = false;

                var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                var ownsTemporary = false;
                try
                {
                    var directory = Path.GetDirectoryName(_path);
                    if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
                    var entries = new List<PersistedEntry>();
                    foreach (var pair in GlobalByLogical)
                    {
                        entries.Add(new PersistedEntry { logicalId = pair.Key, globalObjectId = pair.Value });
                    }
                    entries.Sort((left, right) => string.CompareOrdinal(left.logicalId, right.logicalId));
                    var json = JsonUtility.ToJson(new PersistedSnapshot { entries = entries.ToArray() }, true);
                    if (Encoding.UTF8.GetByteCount(json) > _maximumBytes)
                    {
                        SizeLimitExceeded = true;
                        return false;
                    }
                    var bytes = Encoding.UTF8.GetBytes(json);
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        ownsTemporary = true;
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush(true);
                    }

                    _commit(temporary, _path);
                    ownsTemporary = false;
                    return true;
                }
                catch (Exception) { return false; }
                finally
                {
                    if (ownsTemporary)
                    {
                        try { File.Delete(temporary); }
                        catch (Exception) { TeamForgeDiagnostics.Warning("Hierarchy identity cache temporary file cleanup failed."); }
                    }
                }
            }
        }

        [Serializable]
        private sealed class PersistedSnapshot
        {
            public PersistedEntry[] entries;
        }

        [Serializable]
        private sealed class PersistedEntry
        {
            public string logicalId;
            public string globalObjectId;
        }
    }
}
