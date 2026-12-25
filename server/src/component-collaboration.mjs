import { primitiveRequiresExtendedCollider, requiresExtendedColliderRows } from "./component-collider-compatibility.mjs";
// Collider property collaboration. Signed Project bytes establish the initial
// ledger; current Session authority owns all subsequent dirty-Scene edits.
import { createHash, randomUUID } from "node:crypto";
import { loadStoredPublication } from "../../project-peer/src/stored-publication.mjs";
import { ChunkStore } from "../../project-peer/src/content-store.mjs";
import { verifyWp6PublishedSceneSource } from "../../project-peer/src/wp6-signed-scene-source.mjs";
import { inspectSerializedColliderSceneValues }
  from "./serialized-collider-scene.mjs";
import { prepareComponentIdentityBaseline } from "./component-foundation.mjs";
import { prepareColliderPropertySnapshot, validateComponentPropertyCandidate }
  from "./component-property-foundation.mjs";
import { inspectCompleteSavedColliderObservation, seedCompleteSavedColliderTransaction }
  from "./component-collider-completeness.mjs";
import { activateComponentPropertyRuntime, commitComponentPropertyTransaction,
  readComponentPropertyTransaction, retireComponentPropertyTransaction, activateComponentStructureRuntime,
  commitComponentStructureTransaction, preparePrimitiveTopologyTransaction, hasPrimitiveOwnerIdentity, hasColliderOwnedBy,
  captureColliderCheckpoint, restoreColliderCheckpoint, runtimeComponentPropertyFingerprint }
  from "./component-property-transaction.mjs";
import { componentPropertyFingerprint } from "./component-operation-preflight.mjs";
import { inspectCurrentSignedProjectForRecoveryPreview }
  from "./component-recovery-project-gate.mjs";
import { validateText } from "./protocol.mjs";
import { hierarchySnapshotMessage, isPrimitiveTemplate, isStockSurface } from "./hierarchy-model.mjs";
import { MAX_COLLIDERS, MAX_COLLIDER_PROPERTIES, colliderProperty, colliderPropertyPolicy, colliderValueInRange } from "./component-collider-contract.mjs";
import { hierarchySnapshotBudget } from "./policy-profile.mjs";

const MAX_SCENE_BYTES = 16 * 1024 * 1024;
const MAX_LEDGERS = 128;
// Retirement never happens implicitly. The caller must repeat this exact token
// together with the exact retained ledger identity and content digest.
const RETIREMENT_CONFIRMATION = "retire_ledger";
const SHA = /^[0-9a-f]{64}$/u;
const GUID = /^(?!0{32}$)[0-9a-f]{32}$/u;
const envelope = ["type", "protocolVersion", "requestId"];
const STALE_BASELINE = "signed_baseline_replaced";
// Every M2 recovery view must also fit its largest possible structural result
// envelope, including an old operation replayed against a newer full snapshot.
const MAX_STRUCTURE_RESULT_OVERHEAD = Buffer.byteLength(JSON.stringify({
  type:"component_structure_applied",operationId:"\uffff".repeat(128),userId:"\uffff".repeat(128),
  kind:"remove_component",objectId:"\uffff".repeat(512),componentId:"\uffff".repeat(512),
  typeName:"\uffff".repeat(256),baseRevision:Number.MAX_SAFE_INTEGER,
  compensatesOperationId:"\uffff".repeat(128),operationRevision:Number.MAX_SAFE_INTEGER,
  replayed:false,currentServerRevision:Number.MAX_SAFE_INTEGER,
}));
const identityFields = ["sceneId", "objectId", "componentId", "typeName", "propertyPath", "valueKind"];
function canonicalValue(kind, value) {
  if (kind === "float") return typeof value === "number" ? Math.fround(value) : value;
  if (kind === "vector3" && value && typeof value === "object" && !Array.isArray(value) &&
      Object.keys(value).length === 3 && ["x","y","z"].every(k=>Object.hasOwn(value,k) && typeof value[k] === "number"))
    return {x:Math.fround(value.x),y:Math.fround(value.y),z:Math.fround(value.z)};
  return value;
}
function floatHex(value) {
  const bytes = Buffer.allocUnsafe(4); bytes.writeFloatBE(value); return bytes.toString("hex");
}
// Portable digest: each field on its own LF-separated line, no final LF.
// All strings are canonical identities; numeric values use IEEE754 binary32
// big-endian lowercase hex (negative zero is normalized to positive zero).
export function componentSnapshotHash(snapshot) {
  const fields = [snapshot.structureVersion === 1 ? "teamforge-collider-snapshot-v2" : "teamforge-collider-snapshot-v1",snapshot.source.projectUuid,
    String(snapshot.source.baselineRevision),snapshot.source.manifestHash,snapshot.source.descriptorHash,
    snapshot.source.scenePath,snapshot.source.sceneFileSha256,snapshot.source.sceneMetaSha256,
    snapshot.epoch,snapshot.sceneId,String(snapshot.serverRevision)];
  if (snapshot.structureVersion === 1) {
    fields.push(String(snapshot.structureRevision),"components",String(snapshot.components.length));
    for (const row of snapshot.components) fields.push(row.sceneId,row.objectId,row.componentId,row.typeName,String(row.serverRevision));
    fields.push("tombstones",String(snapshot.tombstones.length));
    for (const row of snapshot.tombstones) fields.push(row.sceneId,row.objectId,row.componentId,row.typeName,String(row.serverRevision));
    fields.push("properties",String(snapshot.properties.length));
  }
  for (const row of snapshot.properties) {
    fields.push(row.sceneId,row.objectId,row.componentId,row.typeName,
      row.propertyPath,row.valueKind,String(row.serverRevision));
    const encode = value=>floatHex(Object.is(value,-0)?0:value);
    fields.push(row.valueKind === "boolean" ? (row.value ? "1" : "0") :
      row.valueKind === "vector3" ? [row.value.x,row.value.y,row.value.z].map(encode).join("") : encode(row.value));
  }
  return createHash("sha256").update(fields.join("\n"),"utf8").digest("hex");
}
const sameValue = (a, b) => typeof a === "object" && a !== null
  ? b !== null && typeof b === "object" && a.x === b.x && a.y === b.y && a.z === b.z
  : a === b;
const targetKey = x => JSON.stringify(identityFields.map(k => x[k]));
const cloneValue = x => x !== null && typeof x === "object" ? Object.freeze({x:x.x,y:x.y,z:x.z}) : x;
function exact(value, fields) {
  return value !== null && typeof value === "object" && !Array.isArray(value) &&
    Object.keys(value).length === fields.length && Object.keys(value).every(k => fields.includes(k));
}
function denied(error, reason, repair = "resnapshot_required", extra = null) {
  return extra ? {error, reason, repair, ...extra} : {error, reason, repair};
}
function requestValid(message) {
  return validateText(message.requestId, "requestId", 128) === null &&
    message.requestId === message.requestId.trim();
}
function sourcePin(coordinator, connection) {
  const project = coordinator.projects.get(connection.projectId);
  const b = project?.baseline;
  return b && Object.freeze({ projectId: connection.projectId,
    projectUuid: project.projectUuid, baselineRevision: b.baselineRevision,
    manifestHash: b.manifestHash, descriptorHash: b.descriptorHash, ownerKeyId: project.ownerKeyId });
}
function samePin(a, b) { return b && Object.keys(a).every(k => a[k] === b[k]); }
const propertyPolicy = colliderPropertyPolicy;
function canonicalIdentities(records) {
  return JSON.stringify([...records].sort((a,b)=>a.componentId.localeCompare(b.componentId))
    .map(x=>[x.objectId,x.componentId,x.typeName]));
}

export class ComponentCollaboration {
  constructor({ coordinator, authority, managedRoot, maximumBytes, maximumOperations, enableStructure = false, enablePrimitives = false }) {
    this.enableStructure = enableStructure;
    this.enablePrimitives = enablePrimitives;
    this.coordinator = coordinator;
    this.authority = authority;
    this.managedRoot = managedRoot;
    this.maximumBytes = Math.min(maximumBytes, 1024 * 1024);
    this.maximumOperations = Math.min(4096, maximumOperations);
    this.ledgers = new Map();
    this.pending = new WeakSet();
    this.joined = new WeakMap();
  }

  inspectBaselinePublication(connection,message) {
    for (const state of this.ledgers.values()) {
      if (state.pin.projectId === connection.projectId &&
          (message.baselineRevision !== state.pin.baselineRevision ||
           message.manifestHash !== state.pin.manifestHash ||
           message.descriptorHash !== state.pin.descriptorHash))
        return denied("component_checkpoint_required",
          "Changing the Project baseline requires a checkpoint/refresh transition while Collider collaboration retains accepted edits. Current shared work was preserved.");
    }
    return null;
  }

  context(connection, sceneId, epoch = undefined) {
    if (!connection.supportsComponentPropertySync)
      return denied("component_sync_not_negotiated", "Collider property synchronization was not negotiated.");
    if (this.enableStructure && !connection.supportsComponentStructureSync)
      return denied("component_structure_sync_required", "This Scene requires negotiated Component structure synchronization.");
    if (this.enablePrimitives && !connection.supportsPrimitiveTemplateSync)
      return denied("primitive_template_sync_required", "This Session requires primitive template synchronization.");
    const signed = inspectCurrentSignedProjectForRecoveryPreview(this.coordinator, this.authority, connection);
    if (signed.error) return signed;
    const active = this.authority.activeSession(connection);
    if (!active) return denied("component_session_not_registered", "The Editor connection was replaced.");
    const state = this.ledgers.get(active.session);
    const pin = sourcePin(this.coordinator, connection);
    if (state) {
      // A divergent ledger is never dropped implicitly: every request names the
      // exact retained identity so an Editor can retire it explicitly instead of
      // losing the only authoritative statement of accepted work.
      const stale = !samePin(state.pin, pin) ? "signed_baseline_replaced"
        : state.sceneId !== sceneId ? "scene_changed" : null;
      if (stale)
        return denied("component_source_epoch_changed", "The signed Project baseline or admitted Scene changed. The retained Collider ledger is only released by an explicit retirement.", "ledger_retirement_required", {stale, ledger:this.retirementHint(state, stale === STALE_BASELINE)});
    }
    if (epoch !== undefined && (!state || state.epoch !== epoch))
      return denied("component_epoch_mismatch", "The Collider Session epoch changed. Rejoin and recover the current snapshot.");
    return {session:active.session, state, pin};
  }

  // Exact identity and content digest of one retained ledger. A ledger whose
  // signed baseline diverged is frozen (no edit, snapshot or recovery is
  // authorized), so its identity is cached; a live ledger is re-read per call.
  ledgerIdentity(state) {
    const view = this.snapshot(state);
    if (view.error) return Object.freeze({sceneId:state.sceneId, epoch:state.epoch,
      serverRevision:state.session.revision, snapshotHash:"", unavailable:view.error});
    return Object.freeze({sceneId:state.sceneId, epoch:state.epoch,
      serverRevision:view.serverRevision, snapshotHash:view.snapshotHash,
      counts:Object.freeze({properties:view.properties.length,
        components:view.components?.length ?? 0, tombstones:view.tombstones?.length ?? 0})});
  }

  retirementHint(state, frozen) {
    if (!frozen) return this.ledgerIdentity(state);
    if (!state.retirement) state.retirement = this.ledgerIdentity(state);
    return state.retirement;
  }

  // Explicit authority-controlled retirement of this Session's own retained
  // ledger. It preserves accepted work by requiring the caller to present the
  // exact current identity, by returning that identity in the receipt, and by
  // refusing when the ledger cannot be described exactly. Releasing the ledger
  // reclaims one bounded capacity slot; nothing is merged into any baseline.
  retire(connection, message, nowUnixMs) {
    if (!connection.supportsComponentPropertySync)
      return denied("component_sync_not_negotiated", "Collider property synchronization was not negotiated.");
    const fields = [...envelope, "sceneId", "epoch", "serverRevision", "snapshotHash", "confirm"];
    if (!exact(message, fields) || !requestValid(message) || !GUID.test(message.sceneId ?? "") ||
        !SHA.test(message.snapshotHash ?? "") || !Number.isSafeInteger(message.serverRevision) ||
        message.serverRevision < 0 || !Number.isSafeInteger(nowUnixMs) || nowUnixMs < 0)
      return denied("component_ledger_retire_invalid", "An exact retained Collider ledger identity, revision and content digest are required.");
    if (message.confirm !== RETIREMENT_CONFIRMATION)
      return denied("component_ledger_retire_confirmation_required", "Only an explicit retirement may release accepted Collider work.");
    const signed = inspectCurrentSignedProjectForRecoveryPreview(this.coordinator, this.authority, connection);
    if (signed.error) return denied(signed.error, signed.reason);
    const active = this.authority.activeSession(connection);
    if (!active) return denied("component_session_not_registered", "The Editor connection was replaced.");
    const state = this.ledgers.get(active.session);
    if (!state) return denied("component_ledger_retire_none", "This Session retains no Collider ledger to retire.");
    const current = sourcePin(this.coordinator, connection);
    const stale = !samePin(state.pin, current);
    const hint = this.retirementHint(state, stale);
    if (hint.unavailable)
      return denied(hint.unavailable, "The retained Collider ledger cannot be described exactly. Preserve current work and review this state.", "manual_review_required");
    if (hint.sceneId !== message.sceneId || hint.epoch !== message.epoch ||
        hint.serverRevision !== message.serverRevision || hint.snapshotHash !== message.snapshotHash)
      return denied("component_ledger_retire_stale_view", "The request does not describe the retained Collider ledger that is current now. Review the returned identity before retiring it.", "ledger_retirement_required", {ledger:hint});
    const receipt = Object.freeze({
      type:"component_ledger_retired", protocolVersion:1, requestId:message.requestId,
      status:stale ? "stale_ledger_retired" : "checkpoint_handoff",
      sceneId:state.sceneId, epoch:state.epoch, serverRevision:hint.serverRevision,
      snapshotHash:hint.snapshotHash, source:state.source, counts:hint.counts,
      currentBaseline:Object.freeze({projectUuid:current.projectUuid,
        baselineRevision:current.baselineRevision, manifestHash:current.manifestHash,
        descriptorHash:current.descriptorHash, ownerKeyId:current.ownerKeyId}),
      capacity:Object.freeze({retainedLedgers:this.ledgers.size - 1, maximumLedgers:MAX_LEDGERS}),
      preservedAcceptedWork:true, serverCommitted:true,
      editorApplyVerified:false, diskSaved:false, serverTimestampUnixMs:nowUnixMs,
    });
    if (Buffer.byteLength(JSON.stringify({...receipt,requestId:"\uffff".repeat(128)})) > this.maximumBytes)
      return denied("component_ledger_retire_size_limit", "The retirement receipt exceeds the configured message budget.");
    if (!retireComponentPropertyTransaction(state.session))
      return denied("component_ledger_retire_unavailable", "The retained Collider ledger cannot be released exactly.");
    const connectionIds = this.recipientConnectionIds(state);
    this.ledgers.delete(state.session);
    if (state.session.componentPropertySceneId === state.sceneId) delete state.session.componentPropertySceneId;
    if (state.session.componentStructureSceneId === state.sceneId) delete state.session.componentStructureSceneId;
    // Keep a Set so a late removeConnection() of a member that still points at
    // this retired state cannot fail while the Session becomes reapable.
    state.session.componentPropertyConnections = new Set();
    return Object.freeze({message:receipt, connectionIds});
  }

  snapshot(state, requestId = "", projectedView = null, hierarchyObjects = state.session.hierarchyObjects, joining = null) {
    const view = projectedView ?? readComponentPropertyTransaction(state.session);
    if (view.error) return view;
    for (const row of view.properties) {
      if (!hierarchyObjects.has(JSON.stringify([state.sceneId,row.objectId])))
        return denied("component_owner_missing", "An admitted Collider owner was removed. Structure recovery is required.");
    }
    const snapshotHash = componentSnapshotHash({epoch:state.epoch,sceneId:state.sceneId,
      serverRevision:view.serverRevision,properties:view.properties,source:state.source,
      ...(view.structureVersion === 1 ? {structureVersion:1,structureRevision:view.structureRevision,components:view.components,tombstones:view.tombstones} : {})});
    const response = { type:"component_snapshot", protocolVersion:1, requestId,
      sceneId:state.sceneId, epoch:state.epoch, serverRevision:view.serverRevision,
      properties:view.properties, source:state.source, snapshotHash,
      ...(view.structureVersion === 1 ? {structureVersion:1,structureRevision:view.structureRevision,components:view.components,tombstones:view.tombstones} : {}),
      serverCommitted:true, editorApplyVerified:false, diskSaved:false };
    // Collider snapshots are single-frame even when generic parts are negotiated.
    // A joining client bounds its admission; only joined recipients constrain edits.
    let ceiling = Math.min(this.maximumBytes, joining?.componentSnapshotBytes ?? this.maximumBytes);
    for (const id of this.recipientConnectionIds(state))
      ceiling = Math.min(ceiling, this.connections.get(id)?.state.componentSnapshotBytes ?? this.maximumBytes);
    if (Buffer.byteLength(JSON.stringify({...response,requestId:"\uffff".repeat(128)})) +
        (view.structureVersion === 1 ? MAX_STRUCTURE_RESULT_OVERHEAD : 0) > ceiling)
      return denied("component_snapshot_size_limit", "The Collider recovery snapshot exceeds the configured message budget.");
    return response;
  }

  captureCheckpoint(session) {
    const state = this.ledgers.get(session);
    if (!state) return null;
    const collider = captureColliderCheckpoint(session);
    if (!collider) throw new Error("The admitted signed Scene is missing its active Collider ledger.");
    return { collider, source: state.source };
  }

  async restoreCheckpoint(session, stored, pin, epoch) {
    if (this.ledgers.size >= MAX_LEDGERS || !stored?.collider || !stored.source || !samePin(pin, stored.source))
      throw new Error("The durable Collider source does not match the approved Project baseline.");
    const sceneId = stored.collider.sceneId;
    const publication = await loadStoredPublication({managedRoot:this.managedRoot,
      projectId:pin.projectId,projectUuid:pin.projectUuid,manifestHash:pin.manifestHash,requireApproved:true});
    const verified = await verifyWp6PublishedSceneSource({publication,expectedBaseline:pin,
      scenePath:stored.source.scenePath,sceneGuid:sceneId,maxSceneBytes:MAX_SCENE_BYTES});
    if (verified.scenePath !== stored.source.scenePath || verified.sceneFileSha256 !== stored.source.sceneFileSha256 ||
        verified.sceneMetaSha256 !== stored.source.sceneMetaSha256)
      throw new Error("The durable Collider source bytes differ from the current approved signed Scene.");
    restoreColliderCheckpoint(session, stored.collider, propertyPolicy(), this.maximumOperations, this.enableStructure);
    const state = {session,pin,sceneId,scenePath:verified.scenePath,epoch,sceneRequirementPending:false,
      identities:stored.collider.identities ? canonicalIdentities(stored.collider.identities) : "",
      results:new Map(),reports:new Map(),source:Object.freeze({...pin,scenePath:verified.scenePath,
        sceneFileSha256:verified.sceneFileSha256,sceneMetaSha256:verified.sceneMetaSha256})};
    const snapshot = this.snapshot(state);
    if (snapshot.error) {
      retireComponentPropertyTransaction(session);
      throw new Error("The restored Collider snapshot cannot be delivered: " + snapshot.reason);
    }
    this.ledgers.set(session,state);
    session.componentPropertySceneId = sceneId;
    if (this.enableStructure) session.componentStructureSceneId = sceneId;
    session.componentPropertyConnections = new Set();
  }

  extendedColliderCompatibility(session, connection) {
    const legacy = [...session.members.values()].some(member => {
      const peer = this.connections.get(member.connectionId)?.state;
      return peer?.supportsHierarchySync && !peer.supportsExtendedCollider;
    });
    if (legacy || !connection.supportsExtendedCollider)
      return denied("extended_collider_editor_required",
        "Update the TeamForge Editor package on every connected Hierarchy Editor before sharing Capsule Collider state.");
    return null;
  }

  async join(connection, message, isConnectionLive) {
    const fields = [...envelope, "sceneId", "scenePath", "sceneFileSha256", "sceneMetaSha256",
      "baseRevision", "components", "properties"];
    if (connection.supportsDurableSessionRecovery) fields.push("authorityEpoch");
    if (!exact(message, fields) || !requestValid(message) || !GUID.test(message.sceneId ?? "") ||
        !SHA.test(message.sceneFileSha256 ?? "") || !SHA.test(message.sceneMetaSha256 ?? "") ||
        typeof message.scenePath !== "string" || message.scenePath.length > 1024)
      return denied("component_join_invalid", "An exact bounded saved Scene observation and source hashes are required.");
    const context = this.context(connection, message.sceneId);
    if (context.error) return context;
    const {session,pin} = context;
    if (this.pending.has(session)) return denied("component_admission_busy", "Signed Scene admission is already in progress. Retry after its result.");
    // Only the first join turns this observation into shared state. A later one
    // receives the current snapshot, so a teammate dragging something is no
    // reason to refuse it.
    const recovering = Boolean(context.state && this.enableStructure);
    if (recovering ? message.baseRevision > session.revision : message.baseRevision !== session.revision)
      return denied("component_property_stale_revision", "Join must observe the current shared Session revision.");
    if (recovering) {
      if (context.state.scenePath !== message.scenePath ||
          context.state.source.sceneFileSha256 !== message.sceneFileSha256 || context.state.source.sceneMetaSha256 !== message.sceneMetaSha256 ||
          !Array.isArray(message.components) || message.components.length > MAX_COLLIDERS ||
          !Array.isArray(message.properties) || message.properties.length > MAX_COLLIDER_PROPERTIES)
        return denied("component_join_source_mismatch", "Runtime recovery must retain the verified Scene source pin and bounded observation shape.");
      const reply = this.snapshot(context.state,message.requestId,null,session.hierarchyObjects,connection);
      if (reply.error) return reply;
      this.joined.set(connection,context.state);
      session.componentPropertyConnections.add(connection.connectionId);
      return reply;
    }
    const policy = propertyPolicy();
    // The Editor joins with what the Scene's file has. Where Colliders have
    // been shared as other Components are, everyone goes on with that.
    if (!context.state) for (const row of session.hierarchyObjects.values())
      if (row.sceneId === message.sceneId && !row.objectId.startsWith("tf:") &&
          row.componentEdits?.some(edit => policy.allowedProperties.has(edit.type.split(",")[0])))
        return denied("component_scene_shared_otherwise", "Colliders of this Scene are shared with the other Components in this Session.");
    const identity = prepareComponentIdentityBaseline(session, {
      sceneId:message.sceneId, baseRevision:message.baseRevision, components:message.components,
    }, {maxComponents:MAX_COLLIDERS,supportedTypes:new Set(policy.allowedProperties.keys())});
    if (identity.error) return identity;
    const rawProperties = prepareColliderPropertySnapshot(session,identity,{
      sceneId:message.sceneId,baseRevision:message.baseRevision,properties:message.properties,
    });
    if (rawProperties.error) return rawProperties;
    const rawComplete = inspectCompleteSavedColliderObservation(session,identity,rawProperties,{allowEmpty:this.enableStructure});
    if (rawComplete.error) return rawComplete;
    const properties = prepareColliderPropertySnapshot(session, identity, {
      sceneId:message.sceneId,baseRevision:message.baseRevision,
      properties:message.properties.map(row=>({...row,value:canonicalValue(row.valueKind,row.value)})),
    });
    if (properties.error) return properties;
    const complete = inspectCompleteSavedColliderObservation(session, identity, properties,{allowEmpty:this.enableStructure});
    if (complete.error) return complete;
    if (context.state) {
      if (context.state.scenePath !== message.scenePath ||
          context.state.identities !== canonicalIdentities(identity.records))
        return denied("component_join_identity_mismatch", "Runtime recovery requires exactly the admitted Collider owners and types.");
      // A saved runtime edit legitimately differs from the original source bytes.
      // The Editor must preserve differing local values before applying recovery.
      const reply = this.snapshot(context.state,message.requestId,null,session.hierarchyObjects,connection);
      if (reply.error) return reply;
      this.joined.set(connection, context.state);
      session.componentPropertyConnections.add(connection.connectionId);
      return reply;
    }
    if (this.ledgers.size >= MAX_LEDGERS)
      return denied("component_session_capacity", "The bounded Collider Session capacity is full.");
    this.pending.add(session);
    const initialRevision = session.revision;
    try {
      const publication = await loadStoredPublication({managedRoot:this.managedRoot,
        projectId:pin.projectId,projectUuid:pin.projectUuid,
        manifestHash:pin.manifestHash,requireApproved:true,
      });
      const source = await verifyWp6PublishedSceneSource({
        publication,expectedBaseline:pin,scenePath:message.scenePath,sceneGuid:message.sceneId,
        maxSceneBytes:MAX_SCENE_BYTES,
      });
      if (source.sceneFileSha256 !== message.sceneFileSha256 || source.sceneMetaSha256 !== message.sceneMetaSha256)
        return denied("component_join_source_mismatch", "The initial Editor source hashes differ from the signed Scene source.");
      const entry = publication.manifest.files.find(x=>x.path===source.scenePath);
      if (!entry || entry.size > MAX_SCENE_BYTES || entry.chunks.length > 2048)
        return denied("component_join_source_limit", "The signed Scene exceeds the bounded text Scene budget.");
      const buffers = []; let size = 0;
      const hash = createHash("sha256");
      for (const part of entry.chunks) {
        const bytes = await ChunkStore.prototype.read.call(publication.store,part.hash,part.size);
        size += bytes.length;
        if (size > entry.size || size > MAX_SCENE_BYTES)
          return denied("component_join_source_limit", "Stored Scene bytes exceed the signed size.");
        hash.update(bytes); buffers.push(bytes);
      }
      if (size !== entry.size || hash.digest("hex") !== source.sceneFileSha256)
        return denied("component_join_source_changed", "The exact bytes read differ from the signed Scene hash.");
      const witness = inspectSerializedColliderSceneValues({
        sceneBytes:Buffer.concat(buffers,size),sceneGuid:message.sceneId,
        identityBaseline:identity,propertySnapshot:properties,allowEmpty:this.enableStructure,
      });
      if (witness.error) return witness;
      const after = this.context(connection,message.sceneId);
      if (after.error) return after;
      if (!isConnectionLive() || after.session !== session || after.state || session.revision !== initialRevision ||
          !samePin(pin,after.pin))
        return denied("component_admission_changed", "Project, membership or Session revision changed during signed source verification.");
      // Other Sessions may have consumed the remaining capacity while this
      // admission awaited source IO. Recheck at the synchronous seed boundary.
      if (this.ledgers.size >= MAX_LEDGERS)
        return denied("component_session_capacity", "The bounded Collider Session capacity is full.");
      const incompatible = requiresExtendedColliderRows({components: identity.records}) &&
        this.extendedColliderCompatibility(session, connection);
      if (incompatible) return incompatible;
      const seeded = seedCompleteSavedColliderTransaction(
        session,identity,properties,policy,this.maximumOperations,{allowEmpty:this.enableStructure});
      if (seeded.error) return seeded;
      activateComponentPropertyRuntime(session);
      if (this.enableStructure && !activateComponentStructureRuntime(session,witness.savedOwnerIds)) {
        retireComponentPropertyTransaction(session);
        return denied("component_structure_activation_failed","The verified Scene structure could not be activated.");
      }
      const state = {session,pin,sceneId:message.sceneId,scenePath:message.scenePath,
        sceneRequirementPending:true,epoch:session.durableEpoch ?? randomUUID(),identities:canonicalIdentities(identity.records),results:new Map(),
        reports:new Map(), source:Object.freeze({...pin,scenePath:source.scenePath,
          sceneFileSha256:source.sceneFileSha256,sceneMetaSha256:source.sceneMetaSha256})};
      const reply = this.snapshot(state,message.requestId,null,session.hierarchyObjects,connection);
      if (reply.error || Buffer.byteLength(JSON.stringify(reply)) > this.maximumBytes) {
        retireComponentPropertyTransaction(session);
        return reply.error ? reply : denied("component_snapshot_size_limit", "The full Collider snapshot exceeds the configured message budget.");
      }
      this.ledgers.set(session,state);
      session.componentPropertySceneId = message.sceneId;
      if (this.enableStructure) session.componentStructureSceneId = message.sceneId;
      session.componentPropertyConnections = new Set([connection.connectionId]);
      this.joined.set(connection,state);
      this.persistAdmission?.(connection,session);
      return reply;
    } catch (error) {
      return denied("component_signed_source_unavailable", "Signed Scene admission failed: " + String(error?.code ?? "verification_failed").slice(0,80));
    } finally { this.pending.delete(session); }
  }

  requireJoined(connection, message) {
    const context = this.context(connection,message.sceneId,message.epoch);
    if (context.error) return context;
    if (this.joined.get(connection) !== context.state)
      return denied("component_scene_join_required", "This connection must join the verified Collider Scene first.");
    return context;
  }

  recover(connection, message) {
    if (!exact(message,[...envelope,"sceneId","epoch"]) || !requestValid(message))
      return denied("component_snapshot_request_invalid", "Exact Scene and epoch recovery fields are required.");
    const context = this.requireJoined(connection,message);
    return context.error ? context : this.snapshot(context.state,message.requestId);
  }

  commit(connection, message, nowUnixMs) {
    const fields = [...envelope,"operationId","epoch",...identityFields,"value","baseRevision",
      "expectedRevision","expectedValue","compensatesOperationId"];
    if (!exact(message,fields) || !requestValid(message) ||
        validateText(message.operationId,"operationId",128) !== null ||
        message.operationId !== message.operationId.trim() ||
        typeof message.compensatesOperationId !== "string" || message.compensatesOperationId.length > 128 ||
        (message.compensatesOperationId !== "" && validateText(message.compensatesOperationId,"compensatesOperationId",128) !== null) ||
        !Number.isSafeInteger(message.expectedRevision) || message.expectedRevision < 0)
      return denied("component_operation_invalid", "Exact Collider set/conditional compensation fields are required.");
    const context = this.requireJoined(connection,message);
    if (context.error) return context;
    const {session,state} = context;
    const intent = Object.fromEntries([...identityFields,"value","baseRevision"].map(k=>[k,message[k]]));
    // Validate exact raw shape before numeric normalization, so extra vector
    // keys or an out-of-range double cannot disappear during canonicalization.
    const invalid = validateComponentPropertyCandidate(intent,{allowLogicalComponentId:this.enableStructure});
    const expectedInvalid = validateComponentPropertyCandidate({...intent,value:message.expectedValue},{allowLogicalComponentId:this.enableStructure});
    if (invalid || expectedInvalid) return denied("component_operation_invalid", invalid ?? expectedInvalid);
    // Unknown paths and kind mismatches keep their own downstream rejection.
    const entry = colliderProperty(message.typeName, message.propertyPath);
    const rangeValid = value => entry?.kind !== message.valueKind ||
      colliderValueInRange(message.typeName, message.propertyPath, message.valueKind, value);
    if (!rangeValid(message.value) || !rangeValid(message.expectedValue))
      return denied("component_property_range_exceeded", "Raw Collider values must be within their exact property bounds.");
    message = {...message,value:canonicalValue(message.valueKind,message.value),
      expectedValue:canonicalValue(message.valueKind,message.expectedValue)};
    intent.value = message.value;
    if (message.propertyPath === "m_Size" && message.valueKind === "vector3" &&
        [message.value.x,message.value.y,message.value.z].some(axis=>axis<0))
      return denied("component_property_range_exceeded", "BoxCollider size axes must be nonnegative.");
    const fingerprint = JSON.stringify([connection.userId,message.epoch,
      identityFields.map(k=>message[k]),message.baseRevision,message.valueKind === "vector3"
        ? [message.value.x,message.value.y,message.value.z] : message.value,
      message.expectedRevision,message.valueKind === "vector3"
        ? [message.expectedValue.x,message.expectedValue.y,message.expectedValue.z] : message.expectedValue,
      message.compensatesOperationId]);
    const retained = this.authority.inspectDurableOperation?.(connection, session, message.operationId,
      this.enableStructure ? runtimeComponentPropertyFingerprint(intent, connection.userId) :
        componentPropertyFingerprint(intent, message.operationId, connection.userId));
    if (retained) return denied(retained.error, retained.reason);
    // expectedRevision and expectedValue below say whether this property
    // changed. What teammates did elsewhere since is no reason to refuse.
    if (!session.operations.has(message.operationId) &&
        (this.enableStructure ? message.baseRevision > session.revision : message.baseRevision !== session.revision))
      return denied("component_property_stale_revision", "New edits must observe the current shared Session revision.");
    // Reuse the bounded receipt sweep. Never reconstruct ownership or a
    // predecessor from a matching value, or carry these links across restart.
    let head;
    for (const [id,receipt] of state.results) {
      if (!session.operations.has(id)) state.results.delete(id);
      else if (receipt.reply.serverRevision === message.expectedRevision) head = receipt;
    }
    const cached = state.results.get(message.operationId);
    if (cached) {
      if (cached.fingerprint !== fingerprint) return denied("operation_id_conflict", "The operation ID already belongs to a different request.");
      return {...cached.reply,requestId:message.requestId,replayed:true,currentServerRevision:session.revision};
    }
    const before = this.snapshot(state);
    if (before.error) return before;
    const previous = before.properties.find(x=>targetKey(x)===targetKey(message));
    if (!previous) return denied("component_property_target_missing", "The exact Collider property was not admitted.");
    if (previous.serverRevision !== message.expectedRevision || !sameValue(previous.value,message.expectedValue))
      return denied("component_property_conflict", "The property changed after the local before-image. Preserve local work and recover.");
    // Only this live editor may step back through a proven chain of
    // inverses on this exact field. Other editors, topology changes and
    // history eviction break continuity even if the value went A -> B -> A.
    const sameEditor = receipt => receipt && connection.connectionId &&
      receipt.connectionId === connection.connectionId && receipt.reply.userId === connection.userId &&
      receipt.reply.epoch === state.epoch && receipt.reply.structureRevision === before.structureRevision &&
      targetKey(receipt.reply) === targetKey(message);
    const cursor = sameEditor(head) && sameValue(head.reply.value,previous.value) ? head : null;
    let undone, redone;
    if (message.compensatesOperationId) {
      const receipt = state.results.get(message.compensatesOperationId);
      const original = receipt?.reply;
      if (cursor && sameEditor(receipt)) {
        if (cursor.undo === original.serverRevision) undone = receipt;
        else if (cursor.redo === original.serverRevision) redone = receipt;
      }
      if (!original || original.userId !== connection.userId || targetKey(original)!==targetKey(message) ||
          (original.serverRevision !== previous.serverRevision && !undone && !redone) ||
          !sameValue(original.value,previous.value) || !sameValue(original.previousValue,message.value))
        return denied("component_compensation_conflict", "Undo/Redo requires the current matching personal property history.");
    }
    const projected = {...before,requestId:"\uffff".repeat(128),serverRevision:session.revision+1,
      properties:before.properties.map(row=>targetKey(row)===targetKey(message)
        ? {...row,value:message.value,serverRevision:session.revision+1} : row)};
    // Use the same complete recovery/result-envelope ceiling as structure
    // commits. A small float/text growth must not publish a state that can
    // subsequently neither be acknowledged nor recovered.
    const projectedSnapshot = this.snapshot(state,"\uffff".repeat(128),projected);
    if (projectedSnapshot.error) return projectedSnapshot;
    const result = commitComponentPropertyTransaction(session,intent,message.operationId,connection,nowUnixMs);
    if (result.error) return result;
    const current = this.snapshot(state);
    // All snapshot budgets and identities were checked before the synchronous
    // commit. Property sets cannot change topology or grow record count.
    const reply = {...result.applied,protocolVersion:1,requestId:message.requestId,epoch:state.epoch,
      previousValue:cloneValue(previous.value),compensatesOperationId:message.compensatesOperationId,
      snapshotHash:current.snapshotHash,
      ...(current.structureVersion === 1 ? {structureVersion:1,structureRevision:current.structureRevision} : {}),serverCommitted:true,editorApplyVerified:false,diskSaved:false,
      replayed:result.status==="replayed"};
    // One link to the next receipt on the same stack, plus its two heads.
    // Store only revisions, not object chains that pin evicted history.
    state.results.set(message.operationId,{fingerprint,reply,connectionId:connection.connectionId,
      earlier:undone ? cursor.redo : cursor?.undo,
      undo:undone ? undone.earlier : reply.serverRevision,
      redo:undone ? reply.serverRevision : redone?.earlier});
    return reply;
  }

  structure(connection,message,nowUnixMs) {
    const fields = [...envelope,"operationId","epoch","sceneId","baseRevision","kind","objectId","componentId","typeName","expectedComponentRevision","compensatesOperationId"];
    if (!this.enableStructure || !exact(message,fields) || !requestValid(message))
      return denied("component_structure_invalid","A negotiated exact structural request is required.");
    const context = this.requireJoined(connection,message);
    if (context.error) return context;
    const intent = Object.fromEntries(["sceneId","objectId","componentId","typeName","baseRevision","kind","expectedComponentRevision","compensatesOperationId"].map(k=>[k,message[k]]));
    const result = commitComponentStructureTransaction(context.session,intent,message.operationId,connection,nowUnixMs,
      view => (requiresExtendedColliderRows(view) && this.extendedColliderCompatibility(context.session, connection)) ||
        this.snapshot(context.state,"\uffff".repeat(128),view), this.authority.inspectDurableOperation);
    if (result.error) return result;
    const snapshot = this.snapshot(context.state,message.requestId);
    if (snapshot.error) return snapshot;
    return {...snapshot,type:"component_structure_applied",operationId:result.applied.operationId,
      userId:result.applied.userId,kind:result.applied.kind,objectId:result.applied.objectId,
      componentId:result.applied.componentId,typeName:result.applied.typeName,
      baseRevision:result.applied.baseRevision,compensatesOperationId:result.applied.compensatesOperationId,
      operationRevision:result.applied.serverRevision,replayed:result.status==="replayed",currentServerRevision:context.session.revision};
  }

  primitiveContext(connection,message,session) {
    if (!this.enablePrimitives || !connection.supportsPrimitiveTemplateSync)
      return denied("primitive_template_sync_required","Primitive template synchronization was not negotiated.");
    if (typeof message.componentEpoch !== "string" || !message.componentEpoch)
      return denied("component_epoch_mismatch","A current Component epoch is required for primitive operations.");
    const context = this.requireJoined(connection,{sceneId:message.sceneId.trim(),epoch:message.componentEpoch});
    if (context.error) return context;
    if (context.session !== session) return denied("primitive_session_mismatch","Primitive authority belongs to another Session.");
    return context;
  }

  prepareHierarchyTopology(connection,message,session,prepared,applied,timestamp) {
    if (message.kind === "create_object" && !isPrimitiveTemplate(message.primitiveTemplate)) {
      return hasPrimitiveOwnerIdentity(session,message.objectId.trim())
        ? denied("primitive_identity_reused","A retired primitive owner ID cannot be recreated as an empty object.") : null;
    }
    const deletesPrimitive = message.kind === "delete_object" && prepared.deletedObjectIds.some(id=>
      isPrimitiveTemplate(session.hierarchyObjects.get(JSON.stringify([message.sceneId.trim(),id]))?.primitiveTemplate));
    // An Editor that names its Component epoch deletes shared Colliders with
    // their objects; one that does not keeps the refusal it always had.
    const deletesCollider = message.kind === "delete_object" && Boolean(message.componentEpoch) &&
      hasColliderOwnedBy(session,message.sceneId.trim(),prepared.deletedObjectIds);
    if (!isPrimitiveTemplate(message.primitiveTemplate) && !deletesPrimitive && !deletesCollider) return null;
    const context = this.primitiveContext(connection,message,session);
    if (context.error) return context;
    const incompatible = message.kind === "create_object" && primitiveRequiresExtendedCollider(message.primitiveTemplate) &&
      this.extendedColliderCompatibility(session,connection);
    if (incompatible) return incompatible;
    const componentId = message.kind === "create_object" && !isStockSurface(message.primitiveTemplate) ? "tf:c:" + randomUUID().replaceAll("-","") : "";
    const plan = preparePrimitiveTopologyTransaction(session,message,prepared,connection,timestamp,componentId);
    if (plan.error) return plan;
    const snapshot = this.snapshot(context.state,"",plan.view,prepared.nextObjects);
    if (snapshot.error) return snapshot;
    const hierarchyView = hierarchySnapshotMessage({...session,hierarchyObjects:prepared.nextObjects,
      hierarchyTombstones:prepared.nextTombstones,revision:prepared.serverRevision},"\uffff".repeat(128),Number.MAX_SAFE_INTEGER);
    const hierarchyResult = {...applied,componentTopologyChanged:true,requestId:"\uffff".repeat(128),serverTimestampUnixMs:Number.MAX_SAFE_INTEGER};
    // The recovery view is a Hierarchy snapshot, so it has the Session's
    // Hierarchy budget (sent in parts when every Editor can take them).
    if (Buffer.byteLength(JSON.stringify(hierarchyView)) > hierarchySnapshotBudget(this.authority.config,session) ||
        Buffer.byteLength(JSON.stringify(hierarchyResult)) > this.maximumBytes)
      return denied("primitive_hierarchy_snapshot_size_limit","The complete primitive Hierarchy result/recovery view exceeds its message budget.");
    const topology = Object.freeze({...snapshot,type:"component_topology_changed",requestId:""});
    return Object.freeze({commit:publishHierarchy=>{
      const result = plan.commit(publishHierarchy);
      return result.error ? result : {topology,connectionIds:this.recipientConnectionIds(context.state)};
    }});
  }

  replayHierarchyTopology(connection,message,session,original,timestamp) {
    const context = this.primitiveContext(connection,message,session);
    if (context.error) return context;
    const snapshot = this.snapshot(context.state);
    if (snapshot.error) return snapshot;
    // Rehydrate only current authoritative records. Replaying a lost create ACK
    // after a move, edit or deletion must not resurrect its old native object.
    const sceneId = message.sceneId.trim();
    const ids = new Set([original.objectId,...original.changedObjects.map(row=>row.objectId),...original.deletedObjectIds]);
    const full = hierarchySnapshotMessage(session);
    const changedObjects = full.objects.filter(row=>row.sceneId === sceneId && ids.has(row.objectId));
    const active = new Set(changedObjects.map(row=>row.objectId));
    const deletedObjectIds = [...ids].filter(id=>!active.has(id) &&
      (session.hierarchyTombstones.has(JSON.stringify([sceneId,id])) || original.deletedObjectIds.includes(id) || hasPrimitiveOwnerIdentity(session,id)));
    const hierarchy = {...original,requestId:message.requestId,serverRevision:session.revision,
      operationRevision:original.serverRevision,changedObjects,deletedObjectIds,replayed:true,serverTimestampUnixMs:timestamp};
    if (Buffer.byteLength(JSON.stringify({...hierarchy,requestId:"\uffff".repeat(128)})) > this.maximumBytes)
      return denied("primitive_hierarchy_snapshot_size_limit","The current primitive replay result exceeds its message budget.");
    return {hierarchy,topology:{...snapshot,type:"component_topology_changed",requestId:""}};
  }

  report(connection,message) {
    if (!exact(message,[...envelope,"sceneId","epoch","serverRevision","snapshotHash","status"]) ||
        !requestValid(message) || !["applied","conflict"].includes(message.status) ||
        !SHA.test(message.snapshotHash ?? ""))
      return denied("component_apply_report_invalid", "An exact current snapshot cursor and Editor apply status are required.");
    const context = this.requireJoined(connection,message);
    if (context.error) return context;
    const snapshot = this.snapshot(context.state);
    if (snapshot.error) return snapshot;
    if (snapshot.serverRevision !== message.serverRevision || snapshot.snapshotHash !== message.snapshotHash)
      return denied("component_apply_report_stale", "The Editor reported a stale snapshot; request current state.");
    context.state.reports.set(connection.userId,{connectionId:connection.connectionId,
      serverRevision:message.serverRevision,status:message.status});
    return {type:"component_apply_report_ack",protocolVersion:1,requestId:message.requestId,
      sceneId:message.sceneId,epoch:message.epoch,serverRevision:message.serverRevision,
      status:"editor_report_recorded",editorStatus:message.status,
      serverCommitted:true,editorApplyVerified:false,diskSaved:false};
  }

  clear() {
    for (const state of this.ledgers.values()) {
      retireComponentPropertyTransaction(state.session);
      delete state.session.componentPropertySceneId;
      delete state.session.componentStructureSceneId;
      delete state.session.componentPropertyConnections;
    }
    this.ledgers.clear();
    this.joined = new WeakMap();
  }

  removeConnection(connection) {
    const state = this.joined.get(connection);
    if (state) {
      state.session.componentPropertyConnections.delete(connection.connectionId);
      if (state.reports.get(connection.userId)?.connectionId === connection.connectionId)
        state.reports.delete(connection.userId);
      this.joined.delete(connection);
    }
  }

  recipientConnectionIds(state) {
    return [...state.session.members.values()].filter(member=>{
      const connection = this.connections?.get(member.connectionId)?.state;
      return connection && this.joined.get(connection)===state &&
        (!this.enableStructure || connection.supportsComponentStructureSync);
    }).map(member=>member.connectionId);
  }
}
