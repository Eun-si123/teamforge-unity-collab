import path from "node:path";
import { lstat, realpath } from "node:fs/promises";
import { createHash, randomUUID } from "node:crypto";
import { isDeepStrictEqual } from "node:util";
import { readPublishedBaseline } from "../../project-peer/src/stored-publication.mjs";
import { loadStoredPublication } from "../../project-peer/src/stored-publication.mjs";
import { descriptorIsCompatible, verifyProjectDescriptor } from "./project-coordinator.mjs";
import { validateText } from "./protocol.mjs";
import { captureRealtimeCheckpoint, makeSessionKey, restoreRealtimeCheckpoint } from "./session-authority.mjs";
import { openDurableSessionStore } from "./durable-session-store.mjs";

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/u;

function signedPin(scope, descriptor) {
  return { projectId:scope.projectId, projectUuid:scope.projectUuid,
    baselineRevision:descriptor.baselineRevision, manifestHash:descriptor.manifestHash,
    descriptorHash:descriptor.descriptorHash, ownerKeyId:descriptor.ownerKeyId };
}

function publicationRecord(baseline) {
  const { publishedByUserId, publishedByConnectionId, publishedAtUnixMs } = baseline ?? {};
  if (validateText(publishedByUserId, "Published-by user ID", 128) ||
      validateText(publishedByConnectionId, "Published-by connection ID", 128) ||
      !Number.isSafeInteger(publishedAtUnixMs) || publishedAtUnixMs <= 0 || publishedAtUnixMs > 253402300799999)
    throw new Error("The durable Project publication record is invalid.");
  return { publishedByUserId, publishedByConnectionId, publishedAtUnixMs };
}

// An edit's fingerprint holds everything it carries, such as every part of a
// placed Prefab. The store takes a short printable one, and a refused receipt
// stops editing for everyone, so any other is stored as its hash (#1143).
function storedFingerprint(fingerprint) {
  return /^[^\u0000-\u001f\u007f]{1,4096}$/u.test(fingerprint) ? fingerprint
    : `sha256:${createHash("sha256").update(fingerprint).digest("hex")}`;
}

export class DurableSessionRuntime {
  #parkedProjects = new Set();

  constructor({ filePath, managedRoot, authority, coordinator, components, ownedLegacyStore = false, existingOnly = false, generationDescriptorHash = "", requireEmptyGeneration = false, maxSessions }) {
    this.authority = authority;
    this.coordinator = coordinator;
    this.components = components;
    this.managedRoot = managedRoot;
    this.filePath = filePath;
    this.ownedLegacyStore = ownedLegacyStore;
    this.store = openDurableSessionStore({ filePath, existingOnly, generationDescriptorHash, requireEmptyGeneration, maxSessions });
    this.checkpoints = new Map();
    this.approvedProjects = new Map();
    this.ready = false;
  }

  async approveProject(projectId, baseline) {
    if (!baseline || !descriptorIsCompatible(baseline))
      throw new Error("Durable editing requires a compatible signed Project publication.");
    const verified = verifyProjectDescriptor(baseline, projectId);
    if (verified.error) throw new Error("Durable Project descriptor failed signature verification.");
    // userId belongs to the publishing wire request. A coordinator snapshot
    // carries the descriptor and signer keys without that transient field.
    const {userId: _publishingUser, ...descriptor} = verified.descriptor;
    const prior = this.approvedProjects.get(projectId);
    if (prior && prior.descriptorHash === descriptor.descriptorHash) return prior;
    if (prior) throw new Error("Durable Sessions require a Project checkpoint to change their signed baseline.");
    const stored = await loadStoredPublication({ managedRoot:this.managedRoot, projectId,
      projectUuid:descriptor.projectUuid, manifestHash:descriptor.manifestHash, requireApproved:true });
    if (stored.descriptor.descriptorHash !== descriptor.descriptorHash || stored.descriptor.ownerKeyId !== descriptor.ownerKeyId)
      throw new Error("Durable Project publication differs from the approved managed source.");
    // Another verified request may have completed during the store read.
    const current = this.approvedProjects.get(projectId);
    if (current && current.descriptorHash !== descriptor.descriptorHash)
      throw new Error("The approved durable Project changed during verification.");
    this.approvedProjects.set(projectId, Object.freeze(descriptor));
    return descriptor;
  }

  // Synchronous view of approveProject()'s cached fast path: the exact
  // descriptor this runtime already verified for the Project, or null.
  approvedFor(projectId, baseline) {
    const prior = this.approvedProjects.get(projectId);
    return prior && baseline && prior.descriptorHash === baseline.descriptorHash ? prior : null;
  }

  // A migrated row remains on disk and is not made live when another
  // project opens the original Host-owned store.
  async isSupersededOwnedLegacy(scope, old) {
    if (!this.ownedLegacyStore) return false;
    const host = path.join(await realpath(this.managedRoot), ".teamforge-coordinator");
    if (this.filePath !== path.join(host, "sessions", "durable-sessions.sqlite")) return false;
    const previous = verifyProjectDescriptor(old, scope.projectId);
    if (previous.error || previous.descriptor.projectUuid !== scope.projectUuid) return false;
    const current = await readPublishedBaseline({ managedRoot: this.managedRoot, projectUuid: scope.projectUuid });
    if (!current || current.ownerKeyId !== previous.descriptor.ownerKeyId ||
        current.baselineRevision <= previous.descriptor.baselineRevision ||
        !/^[a-f0-9]{64}$/u.test(current.descriptorHash)) return false;
    const checked = await loadStoredPublication({ managedRoot:this.managedRoot,
      projectId:scope.projectId, projectUuid:scope.projectUuid,
      manifestHash:current.manifestHash, requireApproved:true });
    if (checked.descriptor.descriptorHash !== current.descriptorHash ||
        checked.descriptor.baselineRevision !== current.baselineRevision ||
        checked.descriptor.ownerKeyId !== current.ownerKeyId) return false;
    const markerDir = path.join(host, "generation-routes", scope.projectUuid);
    for (const directory of [host,path.dirname(markerDir),markerDir,path.join(markerDir,current.descriptorHash)]) {
      const stat = await lstat(directory).catch(error => { if(error.code === "ENOENT") return null; throw error; });
      if (!stat?.isDirectory() || stat.isSymbolicLink()) return false;
    }
    // A signed successor keeps the previous rows dormant, even when that
    // successor's database is unavailable. Only its own Host may resume it.
    return true;
  }

  async prepareRestore() {
    const recovered = [];
    const retained = [];
    const projects = new Map();
    for (const record of this.store.loadAll()) {
      const {scope, checkpoint} = record;
      const key = makeSessionKey(scope.projectId, scope.sessionId);
      if (checkpoint?.version !== 1 || !UUID.test(checkpoint.lineageId) || checkpoint.realtime?.revision !== record.revision ||
          checkpoint.project?.projectUuid !== scope.projectUuid || recovered.some(entry => entry.key === key))
        throw new Error("A durable Session checkpoint has invalid scope, revision or lineage.");
      if (await this.isSupersededOwnedLegacy(scope, checkpoint.project)) {
        retained.push({ scope, previousEpoch:record.epoch, previousChecksum:record.checksum, revision:record.revision });
        continue;
      }
      const descriptor = await this.approveProject(scope.projectId, checkpoint.project);
      const publication = publicationRecord(checkpoint.publication);
      const existingProject = projects.get(scope.projectId);
      if (existingProject && !isDeepStrictEqual(publicationRecord(existingProject.baseline), publication))
        throw new Error("Durable Sessions for the same Project disagree on its publication record.");
      if (!existingProject) {
        projects.set(scope.projectId, { projectId:scope.projectId,
          projectUuid:descriptor.projectUuid, ownerKeyId:descriptor.ownerKeyId, ownerPublicKey:descriptor.ownerPublicKey,
          baseline:{ ...descriptor, ...publication }, bootstrapPublisherConnectionId:"" });
      }
      const session = restoreRealtimeCheckpoint(checkpoint.realtime, this.authority.config);
      session.durableEpoch = randomUUID();
      if ((!this.components?.enablePrimitives) &&
          ([...session.hierarchyObjects.values()].some(row => row.primitiveTemplate) || checkpoint.components?.collider?.primitiveOwners?.length))
        throw new Error("Enable shared primitive templates before opening this durable Session.");
      if (checkpoint.components) {
        if (!this.components) throw new Error("Enable Collider collaboration before opening this durable Session.");
        await this.components.restoreCheckpoint(session, checkpoint.components, signedPin(scope, descriptor), session.durableEpoch);
      }
      session.durableLineageId = checkpoint.lineageId;
      session.durableRetained = true;
      recovered.push({key, scope, session, record});
    }

    // The owner binds the real transport and checks for shutdown before
    // calling this synchronous commit; nothing is advertised until it returns.
    return () => {
      // No socket observes any restored state until the exact previous epochs
      // have been retired and every recovered Session has passed validation.
      this.store.rotateRestoredEpochs(recovered.map(({scope, session, record}) => ({
        scope, epoch:session.durableEpoch, previousEpoch:record.epoch,
        previousChecksum:record.checksum, revision:record.revision,
      })), retained);
      for (const {key, scope, session, record} of recovered) {
        this.checkpoints.set(key, {scope, revision:record.revision});
        this.authority.sessions.set(key, session);
      }
      // Original publication attribution is historical. Registration still
      // starts empty, with no restored Publisher, peers or transfer endpoints.
      for (const [projectId, project] of projects) this.coordinator.projects.set(projectId, project);
      this.#parkedProjects = new Set(retained.filter(({scope}) => !projects.has(scope.projectId))
        .map(({scope}) => scope.projectId));
      this.ready = true;
    };
  }

  isParkedProject(projectId) {
    return this.#parkedProjects.has(projectId);
  }

  lineageFor(session) {
    if (!session.durableLineageId) session.durableLineageId = randomUUID();
    if (!session.durableEpoch) session.durableEpoch = randomUUID();
    return session.durableLineageId;
  }

  // True when this Session already has a durable checkpoint, or the store can
  // admit its first one. A full store refuses only NEW scopes (#670).
  canAdmit(connection) {
    const key = makeSessionKey(connection.projectId, connection.sessionId);
    if (this.checkpoints.has(key)) return true;
    const projectUuid = this.approvedProjects.get(connection.projectId)?.projectUuid;
    if (!projectUuid) return true; // commit() refuses unapproved Projects itself.
    return this.store.hasCapacityFor({projectId:connection.projectId, sessionId:connection.sessionId, projectUuid});
  }

  // pending: accepted operations of this Session that wait for one shared
  // checkpoint; the store is still exact up to the retained revision.
  inspectOperation(connection, session, operationId, fingerprint, pending = 0) {
    const key = makeSessionKey(connection.projectId, connection.sessionId);
    const retained = this.checkpoints.get(key);
    if (!retained) return null;
    if (!this.ready || this.authority.sessions.get(key) !== session || retained.revision + pending !== session.revision)
      throw new Error("The durable Session changed before receipt inspection.");
    try {
      return this.store.findOperation({
        scope: retained.scope, epoch: session.durableEpoch, operationId,
        userId: connection.userId, fingerprint: storedFingerprint(fingerprint), skipCheckpointOnMiss: true,
      }) ? {
        error: "operation_already_recorded",
        reason: "This edit was already recorded. Refresh shared state before reviewing or retrying local work.",
      } : null;
    } catch (error) {
      if (error.code !== "OPERATION_CONFLICT") throw error;
      return { error: "operation_id_conflict", reason: "This operation ID already belongs to a different edit." };
    }
  }

  // operations: null, or a list of consecutive operations.
  commit(connection, session, operations = null) {
    const descriptor = this.approvedProjects.get(connection.projectId);
    const liveDescriptor = this.coordinator.projects.get(connection.projectId)?.baseline;
    if (!this.ready || !descriptor || descriptor.descriptorHash !== liveDescriptor?.descriptorHash)
      throw new Error("The exact current Project must be approved before committing durable edits.");
    const key = makeSessionKey(connection.projectId, connection.sessionId);
    if (this.authority.sessions.get(key) !== session) throw new Error("The durable Session changed before commit.");
    const scope = {projectId:connection.projectId, sessionId:connection.sessionId, projectUuid:descriptor.projectUuid};
    const prior = this.checkpoints.get(key);
    const checkpoint = {version:1, lineageId:this.lineageFor(session), project:descriptor,
      publication:publicationRecord(liveDescriptor),
      realtime:captureRealtimeCheckpoint(session), components:this.components?.captureCheckpoint(session) ?? null};
    const saved = this.store.commit({scope, epoch:session.durableEpoch, baseRevision:prior?.revision ?? 0,
      revision:session.revision, checkpoint,
      ...(operations ? {operations:operations.map(entry => ({...entry, fingerprint:storedFingerprint(entry.fingerprint)}))} : {})});
    this.checkpoints.set(key, {scope, revision:saved.revision});
    session.durableForgottenRevision = saved.forgottenRevision ?? 0;
    session.durableRetained = true;
    return saved;
  }

  // Local, read-only snapshot of already committed rows. This must be called
  // with the Coordinator admission fence installed and no writers pending.
  captureOfflineProject(projectId, descriptorHash) {
    const reject = () => { throw Object.assign(new Error("Retained Project is not an exact durable checkpoint."), {code:"private_pause_checkpoint_mismatch"}); };
    const descriptor = this.approvedFor(projectId, this.coordinator.projects.get(projectId)?.baseline);
    if (!this.ready || descriptor?.descriptorHash !== descriptorHash || this.isParkedProject(projectId)) reject();
    const retained = this.store.loadProject(projectId);
    if (!retained.length) reject();
    const keys = new Set();
    const result = [];
    for (const {scope, epoch, revision, checksum, checkpoint} of retained) {
      const key = makeSessionKey(scope.projectId,scope.sessionId);
      const live = this.authority.sessions.get(key);
      const prior = this.checkpoints.get(key);
      if (scope.projectUuid !== descriptor.projectUuid || checkpoint.version !== 1 ||
          !isDeepStrictEqual(checkpoint.project,descriptor) ||
          !isDeepStrictEqual(checkpoint.publication,publicationRecord(this.coordinator.projects.get(projectId)?.baseline)) ||
          !live?.durableRetained || !prior || !isDeepStrictEqual(prior.scope,scope) ||
          prior.revision !== revision || live.revision !== revision || live.durableEpoch !== epoch ||
          live.durableLineageId !== checkpoint.lineageId ||
          !isDeepStrictEqual(captureRealtimeCheckpoint(live),checkpoint.realtime) ||
          !isDeepStrictEqual(this.components?.captureCheckpoint(live) ?? null,checkpoint.components)) reject();
      keys.add(key);
      result.push({scope, epoch, revision, checksum, lineageId:checkpoint.lineageId});
    }
    for (const [key,live] of this.authority.sessions)
      if (JSON.parse(key)[0] === projectId && !keys.has(key) && (live.durableRetained || live.revision !== 0)) reject();
    for (const key of this.checkpoints.keys())
      if (JSON.parse(key)[0] === projectId && !keys.has(key)) reject();
    return result;
  }

  close() { this.store.close(); }
}
