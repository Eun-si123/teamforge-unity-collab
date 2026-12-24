using System;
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
        [Serializable] private sealed class PrefabFields { public string prefabAssetGuid; public TeamForgePrefabPartDto[] prefabParts; }
        [Serializable] private sealed class PrefabSourceField { public string prefabSourceOrderHash; }
        [Serializable] private sealed class PrefabChildScaleField { public string[] prefabChildScaleIds; }
        [Serializable] private sealed class PrefabChildActiveField { public string[] prefabChildActiveIds; }
        [Serializable] private sealed class LegacyRecord
        {
            public string sceneId, objectId, name, parentObjectId;
            public int siblingIndex;
            public TeamForgeVector3Dto localPosition;
            public TeamForgeQuaternionDto localRotation;
            public TeamForgeVector3Dto localScale;
            public long createdRevision, hierarchyRevision;
        }
        [Serializable] private sealed class LegacySeed : ProtocolEnvelope
        {
            public string userId, sceneId;
            public long baseRevision;
            public LegacyRecord[] objects;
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
        [Serializable] private sealed class TrackedSeed : ProtocolEnvelope
        {
            public string userId, sceneId;
            public long baseRevision;
            public TrackedRecord[] objects;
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
            if (message.hasLight && message.light != null)
                json = Append(json, new LightFields { light = message.light });
            if (message.hasCamera && message.camera != null)
                json = Append(json, new CameraFields { camera = message.camera });
            if (!string.IsNullOrEmpty(message.prefabAssetGuid))
                json = Append(json, new PrefabFields
                { prefabAssetGuid = message.prefabAssetGuid, prefabParts = message.prefabParts ?? Array.Empty<TeamForgePrefabPartDto>() });
            if (!string.IsNullOrEmpty(message.prefabSourceOrderHash))
                json = Append(json, new PrefabSourceField { prefabSourceOrderHash = message.prefabSourceOrderHash });
            if (message.prefabChildScaleIds != null && message.prefabChildScaleIds.Length > 0)
                json = Append(json, new PrefabChildScaleField { prefabChildScaleIds = message.prefabChildScaleIds });
            if (message.prefabChildActiveIds != null && message.prefabChildActiveIds.Length > 0)
                json = Append(json, new PrefabChildActiveField { prefabChildActiveIds = message.prefabChildActiveIds });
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
            if (tracked)
            {
                json = SerializeTrackedSeed(message);
                return true;
            }
            var rows = new LegacyRecord[message.objects.Length];
            for (var index = 0; index < rows.Length; index++)
            {
                var row = message.objects[index];
                rows[index] = new LegacyRecord
                {
                    sceneId = row.sceneId, objectId = row.objectId, name = row.name, parentObjectId = row.parentObjectId,
                    siblingIndex = row.siblingIndex, localPosition = row.localPosition,
                    localRotation = row.localRotation, localScale = row.localScale,
                    createdRevision = row.createdRevision, hierarchyRevision = row.hierarchyRevision,
                };
            }
            json = JsonUtility.ToJson(new LegacySeed
            { type = message.type, protocolVersion = message.protocolVersion, requestId = message.requestId,
                userId = message.userId, sceneId = message.sceneId, baseRevision = message.baseRevision, objects = rows });
            return true;
        }

        // Untracked rows write "" and 0, which the server reads as "not tracked".
        private static string SerializeTrackedSeed(HierarchySeedMessage message)
        {
            var rows = new TrackedRecord[message.objects.Length];
            for (var index = 0; index < rows.Length; index++)
            {
                var row = message.objects[index];
                var settings = !string.IsNullOrEmpty(row.tag);
                rows[index] = new TrackedRecord
                {
                    sceneId = row.sceneId, objectId = row.objectId, name = row.name, parentObjectId = row.parentObjectId,
                    siblingIndex = row.siblingIndex, localPosition = row.localPosition,
                    localRotation = row.localRotation, localScale = row.localScale,
                    createdRevision = row.createdRevision, hierarchyRevision = row.hierarchyRevision,
                    activeState = row.activeState ?? string.Empty, tag = settings ? row.tag : string.Empty,
                    layer = settings ? row.layer : 0, staticFlags = settings ? row.staticFlags : 0,
                };
            }
            return JsonUtility.ToJson(new TrackedSeed
            { type = message.type, protocolVersion = message.protocolVersion, requestId = message.requestId,
                userId = message.userId, sceneId = message.sceneId, baseRevision = message.baseRevision, objects = rows });
        }
    }
}
