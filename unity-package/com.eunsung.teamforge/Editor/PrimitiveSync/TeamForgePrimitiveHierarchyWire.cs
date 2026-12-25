using System;
using System.Text;
using UnityEngine;

namespace EunSung.TeamForge
{
    // JsonUtility writes empty string fields. Keep legacy commands/seeds at
    // their original shape when the optional primitive contract is unused.
    internal static class TeamForgePrimitiveHierarchyWire
    {
        [Serializable] private sealed class LegacyOperation : ProtocolEnvelope
        {
            public string operationId, userId, kind, sceneId, objectId;
            public long baseRevision;
            public string name, parentObjectId;
            public int siblingIndex;
            public TeamForgeVector3Dto localPosition;
            public TeamForgeQuaternionDto localRotation;
            public TeamForgeVector3Dto localScale;
        }
        [Serializable] private sealed class TemplateFields { public string primitiveTemplate, componentEpoch; }
        [Serializable] private sealed class EpochField { public string componentEpoch; }
        // Negotiated Hierarchy values; written only when the sender tracks them.
        [Serializable] private sealed class ActiveStateField { public string activeState; }
        [Serializable] private sealed class ObjectSettingsFields { public string tag; public int layer, staticFlags; }
        [Serializable] private sealed class RectLayoutFields { public bool hasRectLayout = true; public TeamForgeRectLayoutDto rectLayout; }
        [Serializable] private sealed class LightFields { public bool hasLight = true; public TeamForgeLightDto light; }
        [Serializable] private sealed class CameraFields { public bool hasCamera = true; public TeamForgeCameraDto camera; }
        [Serializable] private sealed class MaterialsFields { public bool hasMaterials = true; public string[] materials; }
        [Serializable] private sealed class RigidbodyFields { public bool hasRigidbody = true; public TeamForgeRigidbodyDto rigidbody; }
        [Serializable] private sealed class AudioSourceFields { public bool hasAudioSource = true; public TeamForgeAudioSourceDto audioSource; }
        [Serializable] private sealed class ComponentEditsFields { public bool hasComponentEdits = true; public TeamForgeComponentEditDto[] componentEdits; }
        [Serializable] private sealed class PrefabFields { public string prefabAssetGuid; public TeamForgePrefabPartDto[] prefabParts; }
        [Serializable] private sealed class PrefabSourceField { public string prefabSourceOrderHash; }
        [Serializable] private sealed class PrefabChildScaleField { public string[] prefabChildScaleIds; }
        [Serializable] private sealed class PrefabChildActiveField { public string[] prefabChildActiveIds; }
        [Serializable] private sealed class PrefabOverridesField { public bool prefabOverrides = true; }
        [Serializable] private sealed class PrefabRemovedField { public string[] prefabRemoved; }
        [Serializable] private sealed class LegacyRecord
        {
            public string sceneId, objectId, name, parentObjectId;
            public int siblingIndex;
            public TeamForgeVector3Dto localPosition;
            public TeamForgeQuaternionDto localRotation;
            public TeamForgeVector3Dto localScale;
            public long createdRevision, hierarchyRevision;
        }
        // A seed's rows are written one by one after these fields.
        [Serializable] private sealed class SeedHead : ProtocolEnvelope
        {
            public string userId, sceneId;
            public long baseRevision;
        }
        [Serializable] private sealed class TrackedRecord
        {
            public string sceneId, objectId, name, parentObjectId;
            public int siblingIndex;
            public TeamForgeVector3Dto localPosition;
            public TeamForgeQuaternionDto localRotation;
            public TeamForgeVector3Dto localScale;
            public long createdRevision, hierarchyRevision;
            public string activeState, tag;
            public int layer, staticFlags;
        }

        internal static string SerializeOperation(HierarchyOperationMessage message)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            var json = JsonUtility.ToJson(new LegacyOperation
            {
                type = message.type, protocolVersion = message.protocolVersion, requestId = message.requestId,
                operationId = message.operationId, userId = message.userId, kind = message.kind,
                sceneId = message.sceneId, objectId = message.objectId, baseRevision = message.baseRevision,
                name = message.name, parentObjectId = message.parentObjectId, siblingIndex = message.siblingIndex,
                localPosition = message.localPosition, localRotation = message.localRotation, localScale = message.localScale,
            });
            if (!string.IsNullOrEmpty(message.primitiveTemplate))
                json = Append(json, new TemplateFields { primitiveTemplate = message.primitiveTemplate, componentEpoch = message.componentEpoch });
            else if (!string.IsNullOrEmpty(message.componentEpoch))
                json = Append(json, new EpochField { componentEpoch = message.componentEpoch });
            if (!string.IsNullOrEmpty(message.activeState))
                json = Append(json, new ActiveStateField { activeState = message.activeState });
            if (!string.IsNullOrEmpty(message.tag))
                json = Append(json, new ObjectSettingsFields { tag = message.tag, layer = message.layer, staticFlags = message.staticFlags });
            if (message.hasRectLayout && message.rectLayout != null)
                json = Append(json, new RectLayoutFields { rectLayout = message.rectLayout });
            json = AppendComponentValues(json, message.hasLight ? message.light : null, message.hasCamera ? message.camera : null,
                message.hasMaterials ? message.materials : null, message.hasRigidbody ? message.rigidbody : null,
                message.hasAudioSource ? message.audioSource : null);
            if (message.hasComponentEdits && message.componentEdits != null)
                json = Append(json, new ComponentEditsFields { componentEdits = message.componentEdits });
            if (!string.IsNullOrEmpty(message.prefabAssetGuid))
                json = Append(json, new PrefabFields
                { prefabAssetGuid = message.prefabAssetGuid, prefabParts = message.prefabParts ?? Array.Empty<TeamForgePrefabPartDto>() });
            if (!string.IsNullOrEmpty(message.prefabSourceOrderHash))
                json = Append(json, new PrefabSourceField { prefabSourceOrderHash = message.prefabSourceOrderHash });
            if (message.prefabChildScaleIds != null && message.prefabChildScaleIds.Length > 0)
                json = Append(json, new PrefabChildScaleField { prefabChildScaleIds = message.prefabChildScaleIds });
            if (message.prefabChildActiveIds != null && message.prefabChildActiveIds.Length > 0)
                json = Append(json, new PrefabChildActiveField { prefabChildActiveIds = message.prefabChildActiveIds });
            if (message.prefabOverrides) json = Append(json, new PrefabOverridesField());
            if (message.prefabRemoved != null && message.prefabRemoved.Length > 0)
                json = Append(json, new PrefabRemovedField { prefabRemoved = message.prefabRemoved });
            return json;
        }

        private static string Append(string json, object fields)
        {
            var extra = JsonUtility.ToJson(fields);
            return json.Substring(0, json.Length - 1) + "," + extra.Substring(1);
        }

        internal static bool TrySerializeSeed(HierarchySeedMessage message, out string json)
        {
            json = null;
            if (message == null || message.objects == null) return false;
            var tracked = false;
            foreach (var row in message.objects)
            {
                if (row == null || !string.IsNullOrEmpty(row.primitiveTemplate)) return false;
                tracked |= !string.IsNullOrEmpty(row.activeState) || !string.IsNullOrEmpty(row.tag);
            }
            var text = new StringBuilder(JsonUtility.ToJson(new SeedHead
            { type = message.type, protocolVersion = message.protocolVersion, requestId = message.requestId,
                userId = message.userId, sceneId = message.sceneId, baseRevision = message.baseRevision }));
            text.Length -= 1;
            text.Append(",\"objects\":[");
            for (var index = 0; index < message.objects.Length; index++)
            {
                var row = message.objects[index];
                if (index > 0) text.Append(',');
                text.Append(AppendComponentValues(tracked ? TrackedRow(row) : LegacyRow(row),
                    row.hasLight ? row.light : null, row.hasCamera ? row.camera : null,
                    row.hasMaterials ? row.materials : null,
                    // An object without the Component is the usual case and stays unsaid.
                    row.hasRigidbody && row.rigidbody.present ? row.rigidbody : null,
                    row.hasAudioSource && row.audioSource.present ? row.audioSource : null));
            }
            json = text.Append("]}").ToString();
            return true;
        }

        private static string LegacyRow(TeamForgeHierarchyObjectRecord row) => JsonUtility.ToJson(new LegacyRecord
        {
            sceneId = row.sceneId, objectId = row.objectId, name = row.name, parentObjectId = row.parentObjectId,
            siblingIndex = row.siblingIndex, localPosition = row.localPosition,
            localRotation = row.localRotation, localScale = row.localScale,
            createdRevision = row.createdRevision, hierarchyRevision = row.hierarchyRevision,
        });

        // Untracked rows write "" and 0, which the server reads as "not tracked".
        private static string TrackedRow(TeamForgeHierarchyObjectRecord row)
        {
            var settings = !string.IsNullOrEmpty(row.tag);
            return JsonUtility.ToJson(new TrackedRecord
            {
                sceneId = row.sceneId, objectId = row.objectId, name = row.name, parentObjectId = row.parentObjectId,
                siblingIndex = row.siblingIndex, localPosition = row.localPosition,
                localRotation = row.localRotation, localScale = row.localScale,
                createdRevision = row.createdRevision, hierarchyRevision = row.hierarchyRevision,
                activeState = row.activeState ?? string.Empty, tag = settings ? row.tag : string.Empty,
                layer = settings ? row.layer : 0, staticFlags = settings ? row.staticFlags : 0,
            });
        }

        // JsonUtility writes an absent nested object as an empty one, so these
        // are added only to an object that has them.
        private static string AppendComponentValues(string json, TeamForgeLightDto light, TeamForgeCameraDto camera, string[] materials,
            TeamForgeRigidbodyDto rigidbody, TeamForgeAudioSourceDto audioSource)
        {
            if (light != null) json = Append(json, new LightFields { light = light });
            if (camera != null) json = Append(json, new CameraFields { camera = camera });
            if (materials != null) json = Append(json, new MaterialsFields { materials = materials });
            if (rigidbody != null) json = Append(json, new RigidbodyFields { rigidbody = rigidbody });
            if (audioSource != null) json = Append(json, new AudioSourceFields { audioSource = audioSource });
            return json;
        }
    }
}
