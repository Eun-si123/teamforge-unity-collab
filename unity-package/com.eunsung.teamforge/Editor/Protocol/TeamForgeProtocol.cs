using System;
using System.Collections.Generic;
using UnityEngine;

namespace EunSung.TeamForge
{
    public static class TeamForgeProtocol
    {
        public const int Version = 1;

        public static string Serialize(object message)
        {
            if (message == null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            return JsonUtility.ToJson(message);
        }

        public static bool TryReadEnvelope(string json, out ProtocolEnvelope envelope, out string error)
        {
            envelope = null;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(json))
            {
                error = "Message is empty.";
                return false;
            }

            try
            {
                envelope = JsonUtility.FromJson<ProtocolEnvelope>(json);
            }
            catch (Exception exception)
            {
                error = $"Message is not valid JSON: {exception.Message}";
                return false;
            }

            if (envelope == null || string.IsNullOrWhiteSpace(envelope.type))
            {
                error = "Message type is missing.";
                return false;
            }

            if (envelope.protocolVersion != Version)
            {
                error = $"Protocol version mismatch. Expected {Version}, received {envelope.protocolVersion}.";
                return false;
            }

            return true;
        }

        public static T Deserialize<T>(string json) where T : class
        {
            return JsonUtility.FromJson<T>(json);
        }
    }

    [Serializable]
    public class ProtocolEnvelope
    {
        public string type;
        public int protocolVersion;
        public string requestId;
    }

    [Serializable]
    public class HelloMessage : ProtocolEnvelope
    {
        public bool supportsDurableSessionRecovery = true;
        public bool supportsHierarchyRenameRecovery = true;
        public bool supportsHierarchyReparentRecovery = true;
        public bool supportsHierarchySiblingRecovery = true;
        public bool supportsHierarchyActiveState = true;
        public bool supportsHierarchyObjectSettings = true;
        // Share a UI object's anchors, pivot, size and anchored position (#1143).
        public bool supportsRectTransformLayout = true;
        // Build a UI object a teammate created with a RectTransform (#1143).
        public bool supportsRectTransformCreate = true;
        // Build a Light a teammate created with its Inspector values (#1143).
        public bool supportsLightCreate = true;
        // Apply a teammate's change to such a Light's values (#1143).
        public bool supportsLightEdit = true;
        // Build a Camera a teammate created, and apply changes to a shared
        // Camera's values (#1143).
        public bool supportsCamera = true;
        // Share which Material assets a Renderer uses (#1143).
        public bool supportsRendererMaterials = true;
        // Add, change and remove these Components on a shared object (#1143).
        public bool supportsRigidbody = true;
        public bool supportsAudioSource = true;
        // Change, add and remove any other Component (#1143).
        public bool supportsAnyComponent = true;
        // Place a Prefab instance from the shared Project asset (#1143).
        public bool supportsPrefabInstanceCreate = true;
        public bool supportsPrefabSourceOrder = true;
        public bool supportsPrefabChildScale = true;
        public bool supportsPrefabChildActive = true;
        // Whatever an instance changes, and the objects of its asset it lacks.
        public bool supportsPrefabOverrides = true;
        // Be told how far siblings moved up or down, not each of their rows (#1143).
        public bool supportsSiblingShifts = true;
        // Inspector values of Materials and other Project assets (#1143).
        public bool supportsAssetEdits = true;
        public bool supportsAssetFiles = true;
        // Get an image, sound, model or font a teammate put into the Project (#1143).
        public bool supportsAssetMedia = true;
        // Offer the user a teammate's script, and write it only once they take it (#1143).
        public bool supportsAssetScripts = true;
        // Rename and move assets in the Project window for everyone (#1143).
        public bool supportsAssetMoves = true;
        // Tell the user which files a teammate deleted, and delete none by itself (#1143).
        public bool supportsAssetDeletes = true;
        // Tell the user which Unity packages a teammate installed, and install none by itself (#1143).
        public bool supportsAssetPackages = true;
        // Receive a Hierarchy snapshot larger than one message in parts (#1143).
        public bool supportsMessageParts = true;
        // Send many objects' lock and Transform messages in one frame (#1143).
        public bool supportsRealtimeBatch = true;
        public string userName;
        public string projectId;
        public string sessionId;
        public bool supportsPresence;
        public bool supportsTransformSync;
        public bool supportsHierarchySync;
        public bool supportsProjectTransfer;
        public string userId;
        public string userColor;
    }

    // Only constructed by an explicit Test Lab opt-in. A plain HelloMessage
    // intentionally omits this field to preserve the Protocol v1 wire shape.
    [Serializable]
    public sealed class ComponentRecoveryPreviewHelloMessage : HelloMessage
    {
        public bool supportsComponentRecoveryPreview = true;
    }

    // Offered only by the explicit Collider collaboration switch.
    [Serializable]
    public sealed class ComponentPropertyHelloMessage : HelloMessage
    {
        public bool supportsComponentPropertySync = true;
        public bool supportsExtendedCollider = true;
        public bool supportsComponentStructureSync = false;
        public bool supportsComponentRecoveryPreview;
    }

    // A separate derived wire shape keeps the unrequested v1 Hello unchanged.
    [Serializable]
    public sealed class PrimitiveTemplateHelloMessage : HelloMessage
    {
        public bool supportsComponentPropertySync = true;
        public bool supportsExtendedCollider = true;
        public bool supportsComponentStructureSync = true;
        public bool supportsPrimitiveTemplateSync = true;
        public bool supportsStockSurfaces;
        public bool supportsComponentRecoveryPreview;
    }

    [Serializable]
    public sealed class HelloAckMessage : ProtocolEnvelope
    {
        public bool durableSessionRecoveryEnabled;
        public bool hierarchyRenameRecoveryEnabled;
        public bool hierarchyReparentRecoveryEnabled;
        public bool hierarchySiblingRecoveryEnabled;
        public bool hierarchyActiveStateEnabled;
        public bool hierarchyObjectSettingsEnabled;
        public bool rectTransformLayoutEnabled;
        public bool rectTransformCreateEnabled;
        public bool lightCreateEnabled;
        public bool lightEditEnabled;
        public bool cameraEnabled;
        public bool rendererMaterialsEnabled;
        public bool rigidbodyEnabled;
        public bool audioSourceEnabled;
        public bool anyComponentEnabled;
        public bool prefabInstanceCreateEnabled;
        public bool prefabSourceOrderEnabled;
        public bool prefabChildScaleEnabled;
        public bool prefabChildActiveEnabled;
        public bool prefabOverridesEnabled;
        public bool assetEditsEnabled;
        public bool assetFilesEnabled;
        public bool assetMovesEnabled;
        public bool assetDeletesEnabled;
        public bool assetPackagesEnabled;
        // The two limits are sent only with assetMediaEnabled.
        public bool assetMediaEnabled;
        public long maxAssetMediaFileBytes;
        public int maxAssetMediaChunkBytes;
        public bool assetScriptsEnabled;
        public string authorityEpoch;
        public string durableSessionId;
        public string connectionId;
        public string serverVersion;
        public long serverTimestampUnixMs;
        public bool presenceEnabled;
        public bool transformSyncEnabled;
        public bool hierarchySyncEnabled;
        // Missing on older servers: JsonUtility defaults to false.
        public bool componentRecoveryPreviewEnabled;
        public bool componentPropertySyncEnabled;
        public string componentPropertySceneId;
        public bool componentStructureSyncEnabled;
        public bool primitiveTemplateSyncEnabled;
        public bool stockSurfacesEnabled;
        public bool extendedColliderEnabled;
        public string componentStructureSceneId;
        public bool projectTransferEnabled;
        public string userId;
        public string userColor;
        // Largest single frame the server reads; 0 from older servers.
        public long maxInboundMessageBytes;
        // Missing on older servers. maxAssembledMessageBytes is sent only with
        // messagePartsEnabled: the largest Hierarchy message sent in parts.
        public bool messagePartsEnabled;
        public long maxAssembledMessageBytes;
        // Missing on older servers. The two limits are sent only with
        // realtimeBatchEnabled, which needs Transform Sync.
        public bool realtimeBatchEnabled;
        public int maxRealtimeBatchItems;
        // Whether new objects, and what changed on many of them, can come in batches too.
        public bool realtimeBatchHierarchy;
        public int maxLocksPerConnection;
        // Sent with realtimeBatchEnabled by newer servers only; 0 otherwise.
        // How many batched items one rate unit covers, and the units allowed
        // per second, so a large drag can be paced to this server.
        public int realtimeBatchItemsPerRateUnit;
        public int rateLimitPerSecond;
    }

    // One slice of a larger message's exact JSON text (#1143).
    [Serializable]
    public sealed class MessagePartMessage : ProtocolEnvelope
    {
        public string transferId;
        public int partIndex;
        public int partCount;
        public string text;
    }

    // Server-owned metadata: this Scene requires Collider admission before
    // any outgoing edit authority. It carries no property values or grant.
    [Serializable]
    public sealed class ComponentSceneRequiredMessage : ProtocolEnvelope
    {
        public string sceneId;
        public long serverRevision;
        public bool requiresStructure;
    }

    // Read-only WP6 request. Unknown/unsafe property shapes must never be
    // deserialized into Unity objects or applied to a Scene.
    [Serializable]
    public sealed class ComponentRecoveryPreviewRequestMessage : ProtocolEnvelope
    {
        public string sceneId;
        public long knownRevision;
        public string knownFingerprint;
    }

    [Serializable]
    public sealed class ComponentRecoveryPreviewMetadataMessage : ProtocolEnvelope
    {
        public string status;
        public string sceneId;
        public long serverRevision;
        public string fingerprint;
        // Deliberately NO observedProperties field: this is metadata-only.
    }

    // Strictly opt-in WP6 one-time *Server nonce freshness* probe.
    // Deliberately no Component values, Scene bytes, write or apply receipt.
    [Serializable]
    public sealed class ComponentSourceChallengeRequestMessage : ProtocolEnvelope
    {
        public string sceneId;
    }

    [Serializable]
    public sealed class ComponentSourceChallengeMessage : ProtocolEnvelope
    {
        public string status;
        public string nonce;
        public string sceneId;
        public string projectUuid;
        public long baselineRevision;
        public long sessionRevision;
        public string manifestHash;
        public string descriptorHash;
        public long expiresAtUnixMs;
        public bool sceneBytesAttested;
        public bool editorApplyVerified;
        public bool networkWriteAuthorized;
    }

    [Serializable]
    public sealed class ComponentSourceChallengeEchoMessage : ProtocolEnvelope
    {
        public string sceneId;
        public string nonce;
    }

    [Serializable]
    public sealed class ComponentSourceChallengeEchoResultMessage : ProtocolEnvelope
    {
        public string status;
        public bool challengeConsumed;
        public string sceneId;
        public string projectUuid;
        public long baselineRevision;
        public long sessionRevision;
        public string manifestHash;
        public string descriptorHash;
        public bool sceneBytesAttested;
        public bool editorApplyVerified;
        public bool networkWriteAuthorized;
    }

    [Serializable]
    public sealed class PingMessage : ProtocolEnvelope
    {
        public long clientTimestampUnixMs;
    }

    [Serializable]
    public sealed class PongMessage : ProtocolEnvelope
    {
        public long clientTimestampUnixMs;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class ProtocolErrorMessage : ProtocolEnvelope
    {
        public string code;
        public string message;
    }

    [Serializable]
    public sealed class TeamForgeVector3Dto
    {
        public float x;
        public float y;
        public float z;
    }

    [Serializable]
    public sealed class TeamForgeVector2Dto
    {
        public float x;
        public float y;
    }

    // The resolution-independent layout a RectTransform keeps in its Scene
    // file. JsonUtility always writes it, so hasRectLayout says whether it
    // means anything (#1143).
    [Serializable]
    public sealed class TeamForgeRectLayoutDto
    {
        public TeamForgeVector3Dto anchoredPosition = new TeamForgeVector3Dto();
        public TeamForgeVector2Dto anchorMin = new TeamForgeVector2Dto();
        public TeamForgeVector2Dto anchorMax = new TeamForgeVector2Dto();
        public TeamForgeVector2Dto pivot = new TeamForgeVector2Dto();
        public TeamForgeVector2Dto sizeDelta = new TeamForgeVector2Dto();
    }

    // A Light's Inspector values; see server/src/light-settings.mjs (#1143).
    [Serializable]
    public sealed class TeamForgeColorDto
    {
        public float r;
        public float g;
        public float b;
    }

    [Serializable]
    public sealed class TeamForgeLightDto
    {
        public string type;
        public TeamForgeColorDto color = new TeamForgeColorDto();
        public float intensity;
        public float range;
        public float spotAngle;
        public string shadows;
        public string mode;
    }

    // An added Component; see server/src/attached-components.mjs (#1143).
    [Serializable]
    public sealed class TeamForgeRigidbodyDto
    {
        public bool present;
        public float mass;
        public float linearDamping;
        public float angularDamping;
        public bool useGravity;
        public bool isKinematic;
        public string interpolation;
        public string collisionDetection;
        public int constraints;
    }

    [Serializable]
    public sealed class TeamForgeAudioSourceDto
    {
        public bool present;
        public bool enabled;
        public string clip;
        public string output;
        public bool mute;
        public bool bypassEffects;
        public bool bypassListenerEffects;
        public bool bypassReverbZones;
        public bool playOnAwake;
        public bool loop;
        public int priority;
        public float volume;
        public float pitch;
        public float panStereo;
        public float spatialBlend;
        public float reverbZoneMix;
        public float dopplerLevel;
        public float spread;
        public string rolloff;
        public float minDistance;
        public float maxDistance;
    }

    // Changed values of one Component; see server/src/component-edits.mjs (#1143).
    [Serializable]
    public sealed class TeamForgeComponentEditDto
    {
        public string type;
        // Which of `count` Components of this type on the object.
        public int index;
        public int count;
        // Someone added or removed one: the row holds every Component of this
        // type with all its values, or one entry with count 0 when none is left.
        public bool whole;
        public TeamForgeComponentValueDto[] values;
    }

    [Serializable]
    public sealed class TeamForgeComponentValueDto
    {
        public string path;
        public string kind;
        public string value;
    }

    // A Camera's Inspector values; see server/src/camera-settings.mjs (#1143).
    [Serializable]
    public sealed class TeamForgeColorAlphaDto
    {
        public float r;
        public float g;
        public float b;
        public float a;
    }

    [Serializable]
    public sealed class TeamForgeCameraDto
    {
        public string projection;
        public float fieldOfView;
        public float orthographicSize;
        public float nearClipPlane;
        public float farClipPlane;
        public string clearFlags;
        public TeamForgeColorAlphaDto backgroundColor = new TeamForgeColorAlphaDto();
        public float depth;
        public bool audioListener;
    }

    [Serializable]
    public sealed class TeamForgeQuaternionDto
    {
        public float x;
        public float y;
        public float z;
        public float w = 1f;
    }

    [Serializable]
    public sealed class PresenceRecord
    {
        public string userId;
        public string connectionId;
        public string displayName;
        public string color;
        public string sceneId;
        public string sceneName;
        public string selectedObjectId;
        public string selectedObjectName;
        // The GUID of the file they have open (#1143). Empty from a TeamForge without it.
        public string selectedAsset;
        public bool hasSceneView;
        public TeamForgeVector3Dto cameraPosition;
        public TeamForgeQuaternionDto cameraRotation;
        public TeamForgeVector3Dto cameraPivot;
        public float cameraSize;
        public bool cameraOrthographic;
        public string activity;
        public long lastHeartbeatUnixMs;
    }

    [Serializable]
    public sealed class PresenceUpdateMessage : ProtocolEnvelope
    {
        public string userId;
        public string sceneId;
        public string sceneName;
        public string selectedObjectId;
        public string selectedObjectName;
        // The GUID of the file they have open (#1143). Empty from a TeamForge without it.
        public string selectedAsset;
        public bool hasSceneView;
        public TeamForgeVector3Dto cameraPosition;
        public TeamForgeQuaternionDto cameraRotation;
        public TeamForgeVector3Dto cameraPivot;
        public float cameraSize;
        public bool cameraOrthographic;
        public string activity;
    }

    [Serializable]
    public sealed class PresenceSnapshotMessage : ProtocolEnvelope
    {
        public PresenceRecord[] members;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class PresenceChangedMessage : ProtocolEnvelope
    {
        public PresenceRecord presence;
    }

    [Serializable]
    public sealed class PresenceLeftMessage : ProtocolEnvelope
    {
        public string userId;
        public string connectionId;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class TeamForgeLockRecord
    {
        public string sceneId;
        public string objectId;
        public string ownerUserId;
        public string ownerConnectionId;
        public string ownerDisplayName;
        public string ownerColor;
        public long expiresAtUnixMs;
    }

    [Serializable]
    public sealed class LockRequestMessage : ProtocolEnvelope
    {
        public string userId;
        public string sceneId;
        public string objectId;
    }

    [Serializable]
    public sealed class LockReleaseMessage : ProtocolEnvelope
    {
        public string userId;
        public string sceneId;
        public string objectId;
    }

    [Serializable]
    public sealed class LockStateMessage : ProtocolEnvelope
    {
        public TeamForgeLockRecord lockState;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class LockDeniedMessage : ProtocolEnvelope
    {
        public string reason;
        public TeamForgeLockRecord lockState;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class LockReleasedMessage : ProtocolEnvelope
    {
        public string sceneId;
        public string objectId;
        public string previousOwnerUserId;
        public string previousOwnerConnectionId;
        public string reason;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class TransformUpdateMessage : ProtocolEnvelope
    {
        public string operationId;
        public string userId;
        public string sceneId;
        public string objectId;
        public long baseRevision;
        public TeamForgeVector3Dto localPosition;
        public TeamForgeQuaternionDto localRotation;
        public TeamForgeVector3Dto localScale;
        public bool hasRectLayout;
        public TeamForgeRectLayoutDto rectLayout = new TeamForgeRectLayoutDto();
    }

    [Serializable]
    public sealed class TransformAppliedMessage : ProtocolEnvelope
    {
        public string operationId;
        public string userId;
        public string sceneId;
        public string objectId;
        public long baseRevision;
        public long serverRevision;
        public TeamForgeVector3Dto localPosition;
        public TeamForgeQuaternionDto localRotation;
        public TeamForgeVector3Dto localScale;
        public bool hasRectLayout;
        public TeamForgeRectLayoutDto rectLayout;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class TransformSnapshotMessage : ProtocolEnvelope
    {
        public long serverRevision;
        public TransformAppliedMessage[] transforms;
        public TeamForgeLockRecord[] locks;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class TeamForgeHierarchyObjectRecord
    {
        public string primitiveTemplate;
        // "active", "inactive", or empty when the shared state does not track it.
        public string activeState;
        // GameObject tag, layer and StaticEditorFlags. An empty tag means the
        // shared state does not track them; layer and staticFlags are then ignored.
        public string tag;
        public int layer;
        public int staticFlags;
        public string sceneId;
        public string objectId;
        public string name;
        public string parentObjectId;
        public int siblingIndex;
        public TeamForgeVector3Dto localPosition;
        public TeamForgeQuaternionDto localRotation;
        public TeamForgeVector3Dto localScale;
        // A UI object's anchored layout, when the server has one (#1143).
        public bool hasRectLayout;
        public TeamForgeRectLayoutDto rectLayout;
        // A Light created in this Session and its Inspector values (#1143).
        public bool hasLight;
        public TeamForgeLightDto light;
        // A Camera created in this Session, or a saved one, and its values (#1143).
        public bool hasCamera;
        public TeamForgeCameraDto camera;
        // A Renderer's Material assets, one "<GUID>:<local file id>" or empty
        // string for each slot (#1143).
        public bool hasMaterials;
        public string[] materials;
        // Components added to the object; present is false for a removed one.
        public bool hasRigidbody;
        public TeamForgeRigidbodyDto rigidbody;
        public bool hasAudioSource;
        public TeamForgeAudioSourceDto audioSource;
        // Values of any other Component that changed in this Session (#1143).
        public bool hasComponentEdits;
        public TeamForgeComponentEditDto[] componentEdits;
        // The asset GUID of a Prefab instance placed in this Session, or empty.
        public string prefabAssetGuid;
        public string prefabSourceOrderHash;
        // An object the placed instance's asset defines inside it.
        public bool prefabPart;
        public bool prefabChildScale;
        public bool prefabChildActive;
        // The objects of its asset this instance no longer has, each as child
        // indices in the asset, such as "0/2".
        public string[] prefabRemoved;
        public long createdRevision;
        public long hierarchyRevision;
    }

    // One object Unity builds inside a placed Prefab instance, in the asset's
    // order: parent first, then its children by sibling index (#1143).
    [Serializable]
    public sealed class TeamForgePrefabPartDto
    {
        public string objectId;
        public string name;
        public string parentObjectId;
        public int siblingIndex;
        public TeamForgeVector3Dto localPosition;
        public TeamForgeQuaternionDto localRotation;
        public TeamForgeVector3Dto localScale;
        public string activeState;
        public string tag;
        public int layer;
        public int staticFlags;
        public bool hasRectLayout;
        public TeamForgeRectLayoutDto rectLayout;
    }

    [Serializable]
    public sealed class TeamForgeHierarchyTombstoneRecord
    {
        public string sceneId;
        public string objectId;
        public long deletedRevision;
        public string deletedByUserId;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class HierarchySnapshotMessage : ProtocolEnvelope
    {
        public long serverRevision;
        public string[] sceneIds;
        public TeamForgeHierarchyObjectRecord[] objects;
        public TeamForgeHierarchyTombstoneRecord[] tombstones;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class HierarchySeedMessage : ProtocolEnvelope
    {
        public string userId;
        public string sceneId;
        public long baseRevision;
        public TeamForgeHierarchyObjectRecord[] objects;
    }

    [Serializable]
    public sealed class HierarchySeedAcceptedMessage : ProtocolEnvelope
    {
        public string sceneId;
        public long serverRevision;
        public bool idempotent;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class HierarchyOperationMessage : ProtocolEnvelope
    {
        public string primitiveTemplate;
        public string activeState;
        public string tag;
        public int layer;
        public int staticFlags;
        public string componentEpoch;
        public string operationId;
        public string userId;
        public string kind;
        public string sceneId;
        public string objectId;
        public long baseRevision;
        public string name;
        public string parentObjectId;
        public int siblingIndex;
        public TeamForgeVector3Dto localPosition;
        public TeamForgeQuaternionDto localRotation;
        public TeamForgeVector3Dto localScale;
        // A created or reparented UI object's anchored layout; sent only on
        // a connection that negotiated it (#1143).
        public bool hasRectLayout;
        public TeamForgeRectLayoutDto rectLayout;
        // A created Light's Inspector values; sent only on a connection that
        // negotiated Light creation (#1143).
        public bool hasLight;
        public TeamForgeLightDto light;
        // A Camera's Inspector values; sent only on a connection that
        // negotiated Cameras (#1143).
        public bool hasCamera;
        public TeamForgeCameraDto camera;
        // A Renderer's Material assets; sent only with set_materials (#1143).
        public bool hasMaterials;
        public string[] materials;
        // Sent only with set_rigidbody and set_audio_source (#1143).
        public bool hasRigidbody;
        public TeamForgeRigidbodyDto rigidbody;
        public bool hasAudioSource;
        public TeamForgeAudioSourceDto audioSource;
        // Sent only with set_component_edits (#1143).
        public bool hasComponentEdits;
        public TeamForgeComponentEditDto[] componentEdits;
        // A placed Prefab instance: its asset and the objects inside it.
        public string prefabAssetGuid;
        public string prefabSourceOrderHash;
        public string[] prefabChildScaleIds;
        public string[] prefabChildActiveIds;
        public bool prefabOverrides;
        public string[] prefabRemoved;
        public TeamForgePrefabPartDto[] prefabParts;
    }

    [Serializable]
    public sealed class HierarchyAppliedMessage : ProtocolEnvelope
    {
        public bool componentTopologyChanged;
        public bool replayed;
        public long operationRevision;
        public string operationId;
        public string userId;
        public string kind;
        public string sceneId;
        public string objectId;
        public long baseRevision;
        public long serverRevision;
        public TeamForgeHierarchyObjectRecord[] changedObjects;
        // Siblings that only have another place now, or null.
        public TeamForgeSiblingShiftDto[] siblingShifts;
        // Those of `changedObjects` that stand for them here, or null.
        [NonSerialized] internal HashSet<string> Shifted;
        public string[] deletedObjectIds;
        public long serverTimestampUnixMs;
    }

    // `count` siblings, from the one that was at `first`, are `by` places further.
    [Serializable]
    public sealed class TeamForgeSiblingShiftDto
    {
        public string parentObjectId;
        public int first;
        public int count;
        public int by;
    }

    [Serializable]
    public sealed class HierarchyConflictMessage : ProtocolEnvelope
    {
        public string operationId;
        public string sceneId;
        public string objectId;
        public string reason;
        public string detail;
        public long serverRevision;
        public TeamForgeHierarchyObjectRecord authoritativeObject;
        public long serverTimestampUnixMs;
    }

    // Changed values of one Project asset, "<asset GUID>:<local file id>" (#1143).
    [Serializable]
    public class TeamForgeAssetEditDto
    {
        public string asset;
        public string assetType;
        public TeamForgeComponentValueDto[] values;
    }

    [Serializable]
    public class AssetEditMessage : ProtocolEnvelope
    {
        public string userId;
        public string asset;
        public string assetType;
        public TeamForgeComponentValueDto[] values;
        // How long the lists that this changes were for its sender.
        public TeamForgeComponentValueDto[] listSizes;
    }

    [Serializable]
    public sealed class AssetEditAppliedMessage : AssetEditMessage
    {
        public string connectionId;
    }

    // What a joining Editor needs. More of these follow while `more` is set.
    [Serializable]
    public sealed class AssetEditsSnapshotMessage : ProtocolEnvelope
    {
        public TeamForgeAssetEditDto[] assets;
        public bool more;
    }

    // A text asset someone made during the Session, compressed, as base64 (#1143).
    [Serializable]
    public sealed class TeamForgeAssetFileDto
    {
        public string asset;
        public string path;
        public string data;
        // For a changed Prefab: the files it took the place of, by hash.
        public string[] replaces;
        // What data holds, once it was checked, and the assets it names, by GUID.
        [NonSerialized] public string text;
        [NonSerialized] public HashSet<string> uses;
        // Who sent it. Null for what came while this Editor was away.
        [NonSerialized] public string by;
    }

    // Empty data takes the file back.
    [Serializable]
    public class AssetFileMessage : ProtocolEnvelope
    {
        public string userId;
        public string asset;
        public string path;
        public string data;
        // The file a changed Prefab was made from, by hash. Empty for a new one.
        public string changedFrom;
    }

    [Serializable]
    public sealed class AssetFileAppliedMessage : AssetFileMessage
    {
        public string connectionId;
        public string outcome;
        public string[] replaces;
    }

    [Serializable]
    public sealed class AssetFilesSnapshotMessage : ProtocolEnvelope
    {
        public TeamForgeAssetFileDto[] files;
    }

    // Where the asset with this GUID is now. An empty path forgets its move.
    [Serializable]
    public sealed class TeamForgeAssetMoveDto
    {
        public string asset;
        public string path;
    }

    [Serializable]
    public class AssetMovesMessage : ProtocolEnvelope
    {
        public string userId;
        public TeamForgeAssetMoveDto[] moves;
    }

    [Serializable]
    public sealed class AssetMovesAppliedMessage : AssetMovesMessage
    {
        public string connectionId;
        public string outcome;
    }

    [Serializable]
    public sealed class AssetMovesSnapshotMessage : ProtocolEnvelope
    {
        public TeamForgeAssetMoveDto[] moves;
    }

    // A file that `by` deleted. An empty path takes it off the list: it is back.
    [Serializable]
    public sealed class TeamForgeAssetDeleteDto
    {
        public string asset;
        public string path;
        public string by;
    }

    [Serializable]
    public class AssetDeletesMessage : ProtocolEnvelope
    {
        public string userId;
        public TeamForgeAssetDeleteDto[] deletes;
    }

    [Serializable]
    public sealed class AssetDeletesAppliedMessage : AssetDeletesMessage
    {
        public string connectionId;
        public string outcome;
    }

    [Serializable]
    public sealed class AssetDeletesSnapshotMessage : ProtocolEnvelope
    {
        public TeamForgeAssetDeleteDto[] deletes;
    }

    // A Unity package that `by` installed or changed, or removed when the version is empty.
    [Serializable]
    public sealed class TeamForgeAssetPackageDto
    {
        public string name;
        public string version;
        public string by;
    }

    [Serializable]
    public class AssetPackagesMessage : ProtocolEnvelope
    {
        public string userId;
        public TeamForgeAssetPackageDto[] packages;
    }

    [Serializable]
    public sealed class AssetPackagesAppliedMessage : AssetPackagesMessage
    {
        public string connectionId;
        public string outcome;
    }

    [Serializable]
    public sealed class AssetPackagesSnapshotMessage : ProtocolEnvelope
    {
        public TeamForgeAssetPackageDto[] packages;
    }

    // An image, sound, model, font or script: what it is, without its contents. An
    // empty sha256 takes the file back.
    [Serializable]
    public class TeamForgeAssetMediaDto
    {
        // The asset's GUID.
        public string asset;
        public string path;
        public string sha256;
        public long size;
        // The .meta file with its import settings, compressed.
        public string meta;
        // The versions it took the place of, by hash.
        public string[] replaces;
        // The name of whoever sent a script. Empty for any other file.
        public string by;
    }

    [Serializable]
    public class AssetMediaMessage : ProtocolEnvelope
    {
        public string userId;
        public string asset;
        public string path;
        public string sha256;
        public long size;
        public string meta;
        // The version a changed one was made from, by hash. Empty for a new file.
        public string changedFrom;
    }

    [Serializable]
    public sealed class AssetMediaAppliedMessage : AssetMediaMessage
    {
        public string connectionId;
        public string outcome;
        public string[] replaces;
        public string by;
    }

    [Serializable]
    public sealed class AssetMediaSnapshotMessage : ProtocolEnvelope
    {
        public TeamForgeAssetMediaDto[] files;
    }

    // The Coordinator asks for the contents from `offset` on with
    // asset_media_wanted, an Editor for `length` bytes with asset_media_get.
    [Serializable]
    public sealed class AssetMediaPartMessage : ProtocolEnvelope
    {
        public string sha256;
        public long offset;
        public int length;
    }

    [Serializable]
    public sealed class AssetMediaChunkMessage : ProtocolEnvelope
    {
        public string sha256;
        public long offset;
        public string data;
    }

    // Project Coordinator messages contain discovery and trust metadata only.
    // Manifest bodies, file paths, chunks, archives, private keys, and local paths
    // deliberately have no representation in the realtime protocol DTOs.
    [Serializable]
    public sealed class ProjectBaselineRecord
    {
        public string projectUuid;
        public long baselineRevision;
        public string manifestHash;
        public string descriptorHash;
        public string unityVersion;
        public string teamForgePackageVersion;
        public int realtimeProtocolVersion;
        public int transferProtocolVersion;
        public int manifestSchemaVersion;
        public string ownerKeyId;
        public string ownerPublicKey;
        public string publisherKeyId;
        public string publisherPublicKey;
        public string publisherAuthorization;
        public string baselineSignature;
        public string publishedByUserId;
        public string publishedByConnectionId;
        public long publishedAtUnixMs;
    }

    [Serializable]
    public sealed class ProjectPeerRecord
    {
        public string userId;
        public string connectionId;
        public string userName;
        public string projectUuid;
        public long baselineRevision;
        public string manifestHash;
        public string descriptorHash;
        public bool completeBaseline;
        public long availableChunkCount;
        public long totalChunkCount;
        public string endpoint;
        public string transferToken;
        public string unityVersion;
        public string teamForgePackageVersion;
        public int realtimeProtocolVersion;
        public int transferProtocolVersion;
        public int manifestSchemaVersion;
        public string ownerKeyId;
        public string ownerPublicKey;
        public string publisherKeyId;
        public string publisherPublicKey;
        public string publisherAuthorization;
        public string baselineSignature;
        public string ownerProofSignature;
        public bool ownerProofVerified;
        public bool descriptorVerified;
        public int seedRank;
        public long observedLatencyMilliseconds;
        public long announcedAtUnixMs;
        public long lastUpdatedUnixMs;
        public string leaveReason;
    }

    [Serializable]
    public sealed class ProjectPeerAnnounceMessage : ProtocolEnvelope
    {
        public string userId;
        public string projectUuid;
        public long baselineRevision;
        public string manifestHash;
        public string descriptorHash;
        public bool completeBaseline;
        public long availableChunkCount;
        public long totalChunkCount;
        public string endpoint;
        public string transferToken;
        public string unityVersion;
        public string teamForgePackageVersion;
        public int realtimeProtocolVersion;
        public int transferProtocolVersion;
        public int manifestSchemaVersion;
        public string ownerKeyId;
        public string ownerPublicKey;
        public string publisherKeyId;
        public string publisherPublicKey;
        public string publisherAuthorization;
        public string baselineSignature;
        public string ownerProofSignature;
    }

    [Serializable]
    public sealed class ProjectBaselinePublishMessage : ProtocolEnvelope
    {
        public string userId;
        public string projectUuid;
        public long baselineRevision;
        public string manifestHash;
        public string descriptorHash;
        public string unityVersion;
        public string teamForgePackageVersion;
        public int realtimeProtocolVersion;
        public int transferProtocolVersion;
        public int manifestSchemaVersion;
        public string ownerKeyId;
        public string ownerPublicKey;
        public string publisherKeyId;
        public string publisherPublicKey;
        public string publisherAuthorization;
        public string baselineSignature;
    }

    [Serializable]
    public sealed class ProjectRegistrySnapshotMessage : ProtocolEnvelope
    {
        public string projectId;
        public string projectUuid;
        public ProjectBaselineRecord baseline;
        public ProjectPeerRecord[] peers;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class ProjectPeerChangedMessage : ProtocolEnvelope
    {
        public ProjectPeerRecord peer;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class ProjectPeerLeftMessage : ProtocolEnvelope
    {
        public ProjectPeerRecord peer;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class ProjectBaselineChangedMessage : ProtocolEnvelope
    {
        public ProjectBaselineRecord baseline;
        public bool idempotent;
        public long serverTimestampUnixMs;
    }

    [Serializable]
    public sealed class ProjectSyncRequiredMessage : ProtocolEnvelope
    {
        public ProjectBaselineRecord baseline;
        public string reason;
        public long serverTimestampUnixMs;
    }
}
