using System;
using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace EunSung.TeamForge
{
    public sealed class TeamForgeHierarchyState
    {
        public string SceneId = string.Empty;
        public string ObjectId = string.Empty;
        public string Name = string.Empty;
        public string ParentObjectId = string.Empty;
        public string PrimitiveTemplate = string.Empty;
        // GameObject.activeSelf as "active"/"inactive"; empty means not tracked.
        public string ActiveState = string.Empty;
        // GameObject tag, layer and StaticEditorFlags; an empty Tag means not tracked.
        public string Tag = string.Empty;
        public int Layer;
        public int StaticFlags;
        public int SiblingIndex;
        public TeamForgeTransformState Transform = new TeamForgeTransformState();
        // A Prefab instance placed in this Session: the root names its asset,
        // and every object the asset defines inside it is a part (#1143).
        public string PrefabAssetGuid = string.Empty;
        public string PrefabSourceOrderHash = string.Empty;
        public bool PrefabPart;
        public bool PrefabChildScale;
        public bool PrefabChildActive;
        // The objects of its asset this instance no longer has, each as child
        // indices in the asset; empty for the usual instance. Read only.
        internal string[] PrefabRemoved = Array.Empty<string>();
        // A Light created in this Session, or a saved Scene Light whose values
        // are shared, or null (#1143).
        internal TeamForgeLightSettings Light;
        // A Camera created in this Session, or a saved Scene Camera whose
        // values are shared, or null (#1143).
        internal TeamForgeCameraSettings Camera;
        // The Material assets a saved object's Renderer had when the Scene was
        // first shared, or that someone assigned since, or null (#1143).
        internal TeamForgeRendererMaterials Materials;
        // The Rigidbody and Audio Source, or that the object has none; null
        // when nobody has said (#1143).
        internal TeamForgeRigidbodyValues Rigidbody;
        internal TeamForgeAudioSourceValues AudioSource;
        // Values of any other Component that changed in this Session, or null.
        // Read only: rows share it (#1143).
        internal TeamForgeComponentEditDto[] ComponentEdits;
        public long CreatedRevision;
        public long HierarchyRevision;

        public TeamForgeHierarchyState Clone()
        {
            return new TeamForgeHierarchyState
            {
                SceneId = SceneId,
                ObjectId = ObjectId,
                Name = Name,
                ParentObjectId = ParentObjectId,
                PrimitiveTemplate = PrimitiveTemplate,
                ActiveState = ActiveState,
                Tag = Tag,
                Layer = Layer,
                StaticFlags = StaticFlags,
                SiblingIndex = SiblingIndex,
                Transform = Transform?.Clone(),
                PrefabAssetGuid = PrefabAssetGuid,
                PrefabSourceOrderHash = PrefabSourceOrderHash,
                PrefabPart = PrefabPart,
                PrefabChildScale = PrefabChildScale,
                PrefabChildActive = PrefabChildActive,
                PrefabRemoved = PrefabRemoved,
                Light = Light?.Clone(),
                Camera = Camera?.Clone(),
                Materials = Materials,
                Rigidbody = Rigidbody,
                AudioSource = AudioSource,
                ComponentEdits = ComponentEdits,
                CreatedRevision = CreatedRevision,
                HierarchyRevision = HierarchyRevision,
            };
        }

        public TeamForgeHierarchyObjectRecord ToRecord()
        {
            var transform = Transform ?? new TeamForgeTransformState();
            return new TeamForgeHierarchyObjectRecord
            {
                sceneId = SceneId,
                objectId = ObjectId,
                name = Name,
                parentObjectId = ParentObjectId,
                primitiveTemplate = PrimitiveTemplate,
                activeState = ActiveState,
                tag = Tag,
                layer = Layer,
                staticFlags = StaticFlags,
                siblingIndex = SiblingIndex,
                localPosition = transform.PositionDto(),
                localRotation = transform.RotationDto(),
                localScale = transform.ScaleDto(),
                hasRectLayout = transform.HasRectLayout,
                rectLayout = transform.HasRectLayout ? transform.RectLayoutDto() : null,
                hasLight = Light != null,
                light = Light?.ToDto(),
                hasCamera = Camera != null,
                camera = Camera?.ToDto(),
                hasMaterials = Materials != null,
                materials = Materials?.ToSlots(),
                hasRigidbody = Rigidbody != null,
                rigidbody = Rigidbody?.ToDto(),
                hasAudioSource = AudioSource != null,
                audioSource = AudioSource?.ToDto(),
                hasComponentEdits = ComponentEdits != null,
                componentEdits = ComponentEdits,
                prefabAssetGuid = PrefabAssetGuid,
                prefabSourceOrderHash = PrefabSourceOrderHash,
                prefabPart = PrefabPart,
                prefabChildScale = PrefabChildScale,
                prefabChildActive = PrefabChildActive,
                prefabRemoved = PrefabRemoved,
                createdRevision = CreatedRevision,
                hierarchyRevision = HierarchyRevision,
            };
        }

        public static bool TryFromRecord(TeamForgeHierarchyObjectRecord record, out TeamForgeHierarchyState state, out string error)
        {
            state = null;
            if (record == null ||
                !ValidText(record.sceneId, 128) ||
                !ValidText(record.objectId, 512) ||
                !ValidName(record.name, 128) ||
                !ValidTextOrEmpty(record.parentObjectId, 512) ||
                !TeamForgePrimitiveTemplateRuntime.IsTemplateOrEmpty(record.primitiveTemplate) ||
                (!string.IsNullOrEmpty(record.primitiveTemplate) && !TeamForgeHierarchyIdentityRegistry.IsLogicalId(record.objectId)) ||
                !IsActiveStateOrEmpty(record.activeState) ||
                (!string.IsNullOrEmpty(record.tag) && !IsObjectSettings(record.tag, record.layer, record.staticFlags)) ||
                record.siblingIndex < 0 ||
                (!string.IsNullOrEmpty(record.prefabAssetGuid) &&
                 (!IsPrefabAssetGuid(record.prefabAssetGuid) || record.prefabPart ||
                  !TeamForgeHierarchyIdentityRegistry.IsLogicalId(record.objectId))) ||
                (record.prefabPart && !TeamForgeHierarchyIdentityRegistry.IsLogicalId(record.objectId)) ||
                (record.prefabChildScale && (!record.prefabPart || record.hasRectLayout)) ||
                (record.prefabChildActive && (!record.prefabPart || record.hasRectLayout || string.IsNullOrEmpty(record.activeState))) ||
                (!string.IsNullOrEmpty(record.prefabSourceOrderHash) &&
                 (string.IsNullOrEmpty(record.prefabAssetGuid) ||
                  !TeamForgeProjectValidation.TryValidateSha256(record.prefabSourceOrderHash, "Prefab source order", out _))) ||
                (record.prefabRemoved != null && record.prefabRemoved.Length != 0 && string.IsNullOrEmpty(record.prefabSourceOrderHash)) ||
                record.createdRevision < 0 ||
                record.hierarchyRevision < 0)
            {
                error = "Hierarchy object metadata is invalid.";
                return false;
            }

            TeamForgeLightSettings light = null;
            if (record.hasLight &&
                (record.hasRectLayout ||
                 !string.IsNullOrEmpty(record.primitiveTemplate) || !string.IsNullOrEmpty(record.prefabAssetGuid) ||
                 record.prefabPart || !TeamForgeLightSettings.TryFromDto(record.light, out light)))
            {
                error = "Hierarchy Light metadata is invalid.";
                return false;
            }

            TeamForgeCameraSettings camera = null;
            if (record.hasCamera &&
                (record.hasRectLayout ||
                 !string.IsNullOrEmpty(record.primitiveTemplate) || !string.IsNullOrEmpty(record.prefabAssetGuid) ||
                 record.prefabPart || !TeamForgeCameraSettings.TryFromDto(record.camera, out camera)))
            {
                error = "Hierarchy Camera metadata is invalid.";
                return false;
            }

            TeamForgeRendererMaterials materials = null;
            if (record.hasMaterials && !TeamForgeRendererMaterials.TryFromSlots(record.materials, out materials))
            {
                error = "Hierarchy Material metadata is invalid.";
                return false;
            }

            TeamForgeRigidbodyValues rigidbody = null;
            TeamForgeAudioSourceValues audioSource = null;
            if ((record.hasRigidbody && !TeamForgeRigidbodyValues.TryFromDto(record.rigidbody, out rigidbody)) ||
                (record.hasAudioSource && !TeamForgeAudioSourceValues.TryFromDto(record.audioSource, out audioSource)) ||
                (record.hasComponentEdits && !TeamForgeComponentEdits.AreValid(record.componentEdits)))
            {
                error = "Hierarchy Component metadata is invalid.";
                return false;
            }

            var synthetic = new TransformAppliedMessage
            {
                localPosition = record.localPosition,
                localRotation = record.localRotation,
                localScale = record.localScale,
                hasRectLayout = record.hasRectLayout,
                rectLayout = record.rectLayout,
            };
            if (!TeamForgeTransformState.TryFromMessage(synthetic, out var transform, out error))
            {
                return false;
            }

            state = new TeamForgeHierarchyState
            {
                SceneId = record.sceneId.Trim(),
                ObjectId = record.objectId.Trim(),
                Name = record.name,
                ParentObjectId = record.parentObjectId?.Trim() ?? string.Empty,
                PrimitiveTemplate = record.primitiveTemplate ?? string.Empty,
                ActiveState = record.activeState ?? string.Empty,
                Tag = record.tag ?? string.Empty,
                Layer = string.IsNullOrEmpty(record.tag) ? 0 : record.layer,
                StaticFlags = string.IsNullOrEmpty(record.tag) ? 0 : record.staticFlags,
                SiblingIndex = record.siblingIndex,
                Transform = transform,
                PrefabAssetGuid = record.prefabAssetGuid ?? string.Empty,
                PrefabSourceOrderHash = record.prefabSourceOrderHash ?? string.Empty,
                PrefabPart = record.prefabPart,
                PrefabChildScale = record.prefabChildScale,
                PrefabChildActive = record.prefabChildActive,
                PrefabRemoved = record.prefabRemoved ?? Array.Empty<string>(),
                Light = light,
                Camera = camera,
                Materials = materials,
                Rigidbody = rigidbody,
                AudioSource = audioSource,
                ComponentEdits = record.hasComponentEdits ? record.componentEdits : null,
                CreatedRevision = record.createdRevision,
                HierarchyRevision = record.hierarchyRevision,
            };
            error = string.Empty;
            return true;
        }

        public bool StructuralEquals(TeamForgeHierarchyState other)
        {
            return other != null &&
                   string.Equals(Name, other.Name, StringComparison.Ordinal) &&
                   string.Equals(ParentObjectId, other.ParentObjectId, StringComparison.Ordinal) &&
                   string.Equals(PrimitiveTemplate, other.PrimitiveTemplate, StringComparison.Ordinal) &&
                   SiblingIndex == other.SiblingIndex;
        }

        public const string Active = "active";
        public const string Inactive = "inactive";

        public static string ActiveStateOf(GameObject target) => target.activeSelf ? Active : Inactive;

        public static bool IsActiveStateOrEmpty(string value) =>
            string.IsNullOrEmpty(value) || value == Active || value == Inactive;

        // False for an untracked state: nothing to apply or compare.
        public static bool TryGetActiveSelf(string activeState, out bool activeSelf)
        {
            activeSelf = activeState == Active;
            return activeState == Active || activeState == Inactive;
        }

        public const string DefaultTag = "Untagged";
        public bool TracksObjectSettings => !string.IsNullOrEmpty(Tag);

        public static bool IsObjectSettings(string tag, int layer, int staticFlags) =>
            TeamForgeTagManager.IsName(tag) && layer >= 0 && layer <= 31 && staticFlags >= 0;

        public void CaptureObjectSettings(GameObject target)
        {
            Tag = target.tag;
            Layer = target.layer;
            StaticFlags = StaticFlagsOf(target);
        }

        public static int StaticFlagsOf(GameObject target) => (int)GameObjectUtility.GetStaticEditorFlags(target);

        // One array per call; pass it to ObjectSettingsDiffer for many objects.
        public static HashSet<string> DefinedTags() => new HashSet<string>(InternalEditorUtility.tags, StringComparer.Ordinal);

        // False for an untracked state. CompareTag avoids allocating each
        // object's tag string; it is only used for a tag this Project defines.
        public bool ObjectSettingsDiffer(GameObject target, HashSet<string> definedTags = null)
        {
            if (!TracksObjectSettings) return false;
            if (target.layer != Layer || StaticFlagsOf(target) != StaticFlags) return true;
            return definedTags != null && definedTags.Contains(Tag) ? !target.CompareTag(Tag) : target.tag != Tag;
        }

        // Unity refuses an undefined tag, so one that a teammate added is added
        // here too. False when it cannot be; another tag is never guessed.
        public bool CanApplyObjectSettings(out string error)
        {
            error = string.Empty;
            return !TracksObjectSettings || TeamForgeTagManager.TryAddTag(Tag, out error);
        }

        public void ApplyObjectSettings(GameObject target)
        {
            if (!TracksObjectSettings) return;
            if (target.tag != Tag) target.tag = Tag;
            if (target.layer != Layer) target.layer = Layer;
            if (StaticFlagsOf(target) != StaticFlags)
                GameObjectUtility.SetStaticEditorFlags(target, (StaticEditorFlags)StaticFlags);
        }

        // Unity takes any name, a shared row only 1 to 128 printable characters
        // (#1143). What an object is called in a row then stands for its name
        // here: every Editor gets the same from the same Scene, and leaves an
        // object alone whose own name comes down to the shared one.
        internal static string SharedNameOf(GameObject target)
        {
            var name = target.name;
            if (TeamForgeHierarchyRenameRecoveryRow.ValidName(name)) return name;
            var text = new StringBuilder();
            foreach (var character in name)
            {
                if (text.Length == 128) break;
                text.Append(char.IsControl(character) || character == '\u2028' || character == '\u2029' ? ' ' : character);
            }
            // Not half of an emoji.
            if (text.Length == 128 && char.IsHighSurrogate(text[127])) text.Length = 127;
            var shared = text.ToString();
            return string.IsNullOrWhiteSpace(shared) ? "(no name)" : shared;
        }

        private static bool ValidName(string value, int maximumLength)
        {
            if (value == null || value.Length == 0 || value.Length > maximumLength || value.Trim().Length == 0)
            {
                return false;
            }
            foreach (var character in value)
            {
                if (char.IsControl(character))
                {
                    return false;
                }
            }
            return true;
        }

        // A Unity asset GUID: 32 lowercase hexadecimal digits.
        internal static bool IsPrefabAssetGuid(string value)
        {
            if (value == null || value.Length != 32)
            {
                return false;
            }
            foreach (var character in value)
            {
                if (!((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f')))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool ValidText(string value, int maximumLength)
        {
            var candidate = value?.Trim() ?? string.Empty;
            if (candidate.Length == 0 || candidate.Length > maximumLength)
            {
                return false;
            }
            foreach (var character in candidate)
            {
                if (char.IsControl(character))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool ValidTextOrEmpty(string value, int maximumLength)
        {
            var candidate = value?.Trim() ?? string.Empty;
            if (candidate.Length > maximumLength)
            {
                return false;
            }
            foreach (var character in candidate)
            {
                if (char.IsControl(character))
                {
                    return false;
                }
            }
            return true;
        }
    }

    public sealed class TeamForgeHierarchyRegistry
    {
        private readonly Dictionary<string, TeamForgeHierarchyState> _objects =
            new Dictionary<string, TeamForgeHierarchyState>(StringComparer.Ordinal);
        // By Scene and parent, for what is asked about each change that arrives.
        private readonly Dictionary<string, HashSet<string>> _children = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        private readonly HashSet<string> _tombstones = new HashSet<string>(StringComparer.Ordinal);

        public int Count => _objects.Count;
        public int TombstoneCount => _tombstones.Count;

        public bool TryGet(string sceneId, string objectId, out TeamForgeHierarchyState state)
        {
            if (_objects.TryGetValue(Key(sceneId, objectId), out var stored))
            {
                state = stored.Clone();
                return true;
            }
            state = null;
            return false;
        }

        // Allocation-free lookup for the frequent property-change pre-check.
        // The stored instance; callers must only read it.
        internal bool TryPeekByKey(string key, out TeamForgeHierarchyState state) =>
            _objects.TryGetValue(key ?? string.Empty, out state) && state != null;

        public bool Contains(string sceneId, string objectId)
        {
            return _objects.ContainsKey(Key(sceneId, objectId));
        }

        public bool IsTombstoned(string sceneId, string objectId)
        {
            return _tombstones.Contains(Key(sceneId, objectId));
        }

        public void Upsert(TeamForgeHierarchyState state)
        {
            if (state == null || string.IsNullOrWhiteSpace(state.SceneId) || string.IsNullOrWhiteSpace(state.ObjectId))
            {
                return;
            }
            var key = Key(state.SceneId, state.ObjectId);
            RemoveObject(key);
            _objects[key] = state.Clone();
            var parent = Key(state.SceneId, state.ParentObjectId);
            if (!_children.TryGetValue(parent, out var siblings)) _children[parent] = siblings = new HashSet<string>(StringComparer.Ordinal);
            siblings.Add(key);
            _tombstones.Remove(key);
        }

        private void RemoveObject(string key)
        {
            if (!_objects.TryGetValue(key, out var state)) return;
            _objects.Remove(key);
            var parent = Key(state.SceneId, state.ParentObjectId);
            if (_children.TryGetValue(parent, out var siblings) && siblings.Remove(key) && siblings.Count == 0) _children.Remove(parent);
        }

        public void Remove(string sceneId, string objectId, bool tombstone)
        {
            var key = Key(sceneId, objectId);
            RemoveObject(key);
            if (tombstone)
            {
                _tombstones.Add(key);
            }
        }

        public void ReplaceAll(IEnumerable<TeamForgeHierarchyState> states, IEnumerable<TeamForgeHierarchyTombstoneRecord> tombstones)
        {
            Clear();
            if (states != null)
            {
                foreach (var state in states)
                {
                    Upsert(state);
                }
            }
            if (tombstones != null)
            {
                foreach (var tombstone in tombstones)
                {
                    if (tombstone == null || string.IsNullOrWhiteSpace(tombstone.sceneId) || string.IsNullOrWhiteSpace(tombstone.objectId))
                    {
                        continue;
                    }
                    var key = Key(tombstone.sceneId, tombstone.objectId);
                    RemoveObject(key);
                    _tombstones.Add(key);
                }
            }
        }

        public List<TeamForgeHierarchyState> SceneSnapshot(string sceneId)
        {
            var result = new List<TeamForgeHierarchyState>();
            foreach (var state in _objects.Values)
            {
                if (state.SceneId == sceneId)
                {
                    result.Add(state.Clone());
                }
            }
            result.Sort((left, right) =>
            {
                var parent = string.CompareOrdinal(left.ParentObjectId, right.ParentObjectId);
                if (parent != 0) return parent;
                var sibling = left.SiblingIndex.CompareTo(right.SiblingIndex);
                return sibling != 0 ? sibling : string.CompareOrdinal(left.ObjectId, right.ObjectId);
            });
            return result;
        }

        // SceneSnapshot already orders a single Scene by parent, then sibling.
        // Keep every member (including gaps or duplicate indices) for recovery validation.
        internal IEnumerable<List<TeamForgeHierarchyState>> SceneSiblingGroups(string sceneId)
        {
            var states = SceneSnapshot(sceneId);
            for (var start = 0; start < states.Count;)
            {
                var end = start + 1;
                while (end < states.Count && states[end].ParentObjectId == states[start].ParentObjectId) end++;
                yield return states.GetRange(start, end - start);
                start = end;
            }
        }

        internal int ChildCount(string sceneId, string parentObjectId) =>
            _children.TryGetValue(Key(sceneId, parentObjectId), out var siblings) ? siblings.Count : 0;

        // Not copies: only to look at.
        internal List<TeamForgeHierarchyState> PeekChildren(string sceneId, string parentObjectId)
        {
            var children = new List<TeamForgeHierarchyState>();
            if (!_children.TryGetValue(Key(sceneId, parentObjectId), out var siblings)) return children;
            foreach (var key in siblings) children.Add(_objects[key]);
            children.Sort((left, right) => left.SiblingIndex.CompareTo(right.SiblingIndex));
            return children;
        }

        public List<TeamForgeHierarchyState> Snapshot()
        {
            var result = new List<TeamForgeHierarchyState>();
            foreach (var state in _objects.Values)
            {
                result.Add(state.Clone());
            }
            return result;
        }

        public void Clear()
        {
            _objects.Clear();
            _children.Clear();
            _tombstones.Clear();
        }

        private static string Key(string sceneId, string objectId)
        {
            return (sceneId ?? string.Empty) + "\n" + (objectId ?? string.Empty);
        }
    }

    public sealed class TeamForgePendingHierarchyOperation
    {
        public TeamForgePendingHierarchyOperation(string operationId, string requestId, string sceneId, string objectId, string kind, bool authorityBeforeLocalMutation = false, long baseRevision = 0)
        {
            OperationId = operationId;
            RequestId = requestId;
            SceneId = sceneId;
            ObjectId = objectId;
            Kind = kind;
            AuthorityBeforeLocalMutation = authorityBeforeLocalMutation;
            BaseRevision = baseRevision;
        }

        public string OperationId { get; }
        public string RequestId { get; }
        public string SceneId { get; }
        public string ObjectId { get; }
        public string Kind { get; }
        public bool AuthorityBeforeLocalMutation { get; }
        public long BaseRevision { get; }
        // The objects that a placed Prefab instance brings along.
        internal string[] PartIds { get; set; } = Array.Empty<string>();
        // What it changes about an object that everyone has.
        internal HierarchyOperationMessage Edit { get; set; }
    }
}
