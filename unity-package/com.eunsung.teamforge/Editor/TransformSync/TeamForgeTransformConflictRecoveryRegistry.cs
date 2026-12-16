using System;
using System.Collections.Generic;

namespace EunSung.TeamForge
{
    /// <summary>
    /// Tracks the protected Transform conflicts that can be resolved without a
    /// reconnect, each with the newest shared Transform seen for it. A
    /// lock-required conflict is recovered automatically when local lock
    /// authority is known to be lost: either the server rejected a Transform
    /// with lock_required or an authoritative foreign lock owner was observed
    /// during a local edit. An unsaved-local conflict, a snapshot that met an
    /// unsaved local pose, waits for the user to take the shared pose or keep
    /// theirs; a kept pose is sent once the user holds the object's lock.
    /// Generic protected conflicts remain fail-closed.
    /// </summary>
    internal sealed class TeamForgeTransformConflictRecoveryRegistry
    {
        private readonly HashSet<string> _lockRequiredKeys =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _unsavedLocalKeys =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _keepLocalKeys =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, TransformAppliedMessage> _deferredAuthoritativeTransforms =
            new Dictionary<string, TransformAppliedMessage>(StringComparer.Ordinal);

        internal int Count => _lockRequiredKeys.Count;

        internal void MarkLockRequired(string sceneId, string objectId)
        {
            var key = Key(sceneId, objectId);
            _unsavedLocalKeys.Remove(key);
            _keepLocalKeys.Remove(key);
            _lockRequiredKeys.Add(key);
        }

        internal void MarkUnsavedLocal(TransformAppliedMessage message)
        {
            if (message == null)
            {
                return;
            }

            var key = Key(message.sceneId, message.objectId);
            _lockRequiredKeys.Remove(key);
            _keepLocalKeys.Remove(key);
            _unsavedLocalKeys.Add(key);
            StoreNewest(key, message);
        }

        internal bool IsUnsavedLocal(string sceneId, string objectId)
        {
            return _unsavedLocalKeys.Contains(Key(sceneId, objectId));
        }

        internal bool BeginKeepingLocal(string sceneId, string objectId)
        {
            var key = Key(sceneId, objectId);
            if (!_unsavedLocalKeys.Remove(key))
            {
                return false;
            }

            _keepLocalKeys.Add(key);
            return true;
        }

        internal bool IsKeepingLocal(string sceneId, string objectId)
        {
            return _keepLocalKeys.Contains(Key(sceneId, objectId));
        }

        internal void MarkNonRecoverable(string sceneId, string objectId)
        {
            Remove(sceneId, objectId);
        }

        internal bool IsLockRequired(string sceneId, string objectId)
        {
            return _lockRequiredKeys.Contains(Key(sceneId, objectId));
        }

        internal void DeferAuthoritativeTransform(TransformAppliedMessage message)
        {
            if (message == null)
            {
                return;
            }

            var key = Key(message.sceneId, message.objectId);
            if (_lockRequiredKeys.Contains(key) ||
                _unsavedLocalKeys.Contains(key) ||
                _keepLocalKeys.Contains(key))
            {
                StoreNewest(key, message);
            }
        }

        private void StoreNewest(string key, TransformAppliedMessage message)
        {
            if (!_deferredAuthoritativeTransforms.TryGetValue(key, out var current) ||
                current == null ||
                message.serverRevision > current.serverRevision)
            {
                _deferredAuthoritativeTransforms[key] = message;
            }
        }

        internal bool TryGetDeferredAuthoritativeTransform(
            string sceneId,
            string objectId,
            out TransformAppliedMessage message)
        {
            return _deferredAuthoritativeTransforms.TryGetValue(
                Key(sceneId, objectId),
                out message);
        }

        internal void Remove(string sceneId, string objectId)
        {
            var key = Key(sceneId, objectId);
            _lockRequiredKeys.Remove(key);
            _unsavedLocalKeys.Remove(key);
            _keepLocalKeys.Remove(key);
            _deferredAuthoritativeTransforms.Remove(key);
        }

        internal void Clear()
        {
            _lockRequiredKeys.Clear();
            _unsavedLocalKeys.Clear();
            _keepLocalKeys.Clear();
            _deferredAuthoritativeTransforms.Clear();
        }

        private static string Key(string sceneId, string objectId)
        {
            return (sceneId ?? string.Empty) + "\n" + (objectId ?? string.Empty);
        }
    }
}
