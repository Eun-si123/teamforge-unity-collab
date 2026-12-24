// Bounded stdio client for the owner-local Windows storage helper. The
// caller owns the child process and must launch the verified runtime binary;
// this module never selects an executable from PATH or environment. It does
// not enable the Windows M5 gate, approve a baseline or open a public socket.
import path from "node:path";
import { createHash } from "node:crypto";
import { MAXIMUM_CHUNK_SIZE } from "./constants.mjs";

const MAX_RECORD_BYTES = 16 * 1024 * 1024;
const MAX_FRAME_BYTES = 24 * 1024 * 1024;
const MAX_ID = 0x7fffffff;
const utf8 = new TextDecoder("utf-8", { fatal: true });

function error(code) {
  return Object.assign(new Error(code), { code });
}
function exact(value, keys) {
  return value !== null && typeof value === "object" && !Array.isArray(value) &&
    Object.keys(value).length === keys.length && keys.every(key => Object.hasOwn(value, key));
}
function directoryIdentity(value) {
  if(!value || typeof value.volume!=="string" || typeof value.index!=="string" ||
      !/^[a-f0-9]{8}$/u.test(value.volume) || !/^[a-f0-9]{16}$/u.test(value.index) ||
      value.index==="0000000000000000") throw error("private_storage_invalid_identity");
  return {volume:value.volume,index:value.index};
}
function recordBytes(value) {
  if (!(value instanceof Uint8Array) || value.byteLength < 1 || value.byteLength > MAX_RECORD_BYTES)
    throw error("private_storage_invalid_data");
  return Buffer.from(value);
}
function relativeTarget(value) {
  if (typeof value !== "string" || !value.length || value.length > 32767 || path.win32.isAbsolute(value) ||
      value.split("\\").some(part => !part || part === "." || part === ".." ||
        /[/:*?"<>|\u0000]/u.test(part) || /[. ]$/u.test(part)))
    throw error("private_storage_invalid_path");
  return value;
}
function decodeData(value, maximum) {
  if (typeof value !== "string" || !value.length || value.length > Math.ceil(maximum / 3) * 4)
    throw error("private_storage_invalid_reply");
  const data = Buffer.from(value, "base64");
  if (!data.length || data.length > maximum || data.toString("base64") !== value)
    throw error("private_storage_invalid_reply");
  return data;
}

async function* frames(stream) {
  const header = Buffer.alloc(4);
  let headerBytes = 0, packet = null, packetBytes = 0;
  for await (const chunk of stream) {
    if (!Buffer.isBuffer(chunk)) throw error("private_storage_invalid_reply");
    let cursor = 0;
    while (cursor < chunk.length) {
      if (!packet) {
        const count = Math.min(4 - headerBytes, chunk.length - cursor);
        chunk.copy(header, headerBytes, cursor, cursor + count);
        headerBytes += count;
        cursor += count;
        if (headerBytes < 4) continue;
        const length = header.readInt32LE(0);
        if (length < 1 || length > MAX_FRAME_BYTES) throw error("private_storage_invalid_reply");
        packet = Buffer.alloc(length);
        packetBytes = 0;
      }
      const count = Math.min(packet.length - packetBytes, chunk.length - cursor);
      chunk.copy(packet, packetBytes, cursor, cursor + count);
      packetBytes += count;
      cursor += count;
      if (packetBytes === packet.length) {
        const complete = packet;
        packet = null;
        headerBytes = 0;
        yield complete;
      }
    }
  }
  if (packet || headerBytes) throw error("private_storage_truncated_reply");
}

export class WindowsPrivateStorageClient {
  #child;
  #frames;
  #exit;
  #lastId = 0;
  #bound = false;
  #busy = false;
  #closed = false;
  #timeout;

  constructor(verifiedOwnedChild, { timeoutMilliseconds = 30000 } = {}) {
    if (!verifiedOwnedChild?.stdin || !verifiedOwnedChild?.stdout ||
        typeof verifiedOwnedChild.kill !== "function" ||
        !Number.isSafeInteger(timeoutMilliseconds) || timeoutMilliseconds < 1)
      throw error("private_storage_invalid_child");
    this.#child = verifiedOwnedChild;
    this.#timeout = timeoutMilliseconds;
    this.#frames = frames(verifiedOwnedChild.stdout)[Symbol.asyncIterator]();
    this.#exit = new Promise(resolve => {
      if (verifiedOwnedChild.exitCode !== null || verifiedOwnedChild.signalCode !== null)
        resolve({ code: verifiedOwnedChild.exitCode, signal: verifiedOwnedChild.signalCode });
      else {
        verifiedOwnedChild.once("exit", (code, signal) => resolve({ code, signal }));
        verifiedOwnedChild.once("error", () => resolve({ code: null, signal: "spawn_error" }));
      }
    });
    // stream events may occur after a callback or timeout. They must never
    // become uncaught errors or leak helper input/output into diagnostics.
    verifiedOwnedChild.stdin.on("error", () => {});
    verifiedOwnedChild.stdout.on("error", () => {});
  }

  async bind(root) {
    if (this.#bound || typeof root !== "string" || root.length > 32767 || root.includes("\u0000") ||
        !/^[A-Za-z]:\\/u.test(root))
      throw error("private_storage_invalid_root");
    const result = await this.#call("bind", { root }, "bound");
    this.#bound = true;
    return result.state;
  }

  // Root identity comes from the inspected/created directory, not from
  // its pathname alone, and is checked before binding a new child.
  async bindVerifiedRoot(root, identity) {
    if(this.#bound || typeof root!=="string" || root.length>32767 || root.includes("\u0000") ||
       !/^[A-Za-z]:\\/u.test(root)) throw error("private_storage_invalid_root");
    const result=await this.#call("bindVerifiedRoot",{root,...directoryIdentity(identity)},"bound");
    this.#bound=true;
    return result.state;
  }

  // No root path is sent: the native helper owns the fixed app-root
  // selection and validates/creates the protected directory on Windows.
  async bindAppRoot({create = true} = {}) {
    if(this.#bound || typeof create!=="boolean") throw error("private_storage_invalid_root");
    const result=await this.#call(create?"bindAppRoot":"bindExistingAppRoot",{},"bound",["root","created"]);
    if(typeof result.root!=="string" || result.root.length>32767 || result.root.includes("\u0000") ||
        !/^[A-Za-z]:\\/u.test(result.root) || path.win32.normalize(result.root)!==result.root ||
        path.win32.basename(result.root)!=="TeamForgePrivateCheckpoints" || typeof result.created!=="boolean" || (!create && result.created)){
      this.#abort();throw error("private_storage_invalid_reply");
    }
    this.#bound=true;
    return Object.freeze({root:result.root,created:result.created});
  }

  // A native managed-generation target has a fixed descriptor-addressed
  // layout beneath the reviewed managed root; it is never a generic path.
  async bindManagedGeneration(managedRoot,descriptorHash,{create=false}={}) {
    if(this.#bound||typeof managedRoot!=="string"||managedRoot.length>32767||managedRoot.includes("\u0000")||
        !/^[A-Za-z]:\\/u.test(managedRoot)||path.win32.normalize(managedRoot)!==managedRoot||
        typeof descriptorHash!=="string"||!/^[a-f0-9]{64}$/u.test(descriptorHash)||typeof create!=="boolean")
      throw error("private_storage_invalid_root");
    const expected=path.win32.join(managedRoot,".teamforge-coordinator","generations",descriptorHash);
    const result=await this.#call("bindManagedGeneration",{managedRoot,descriptorHash,create},"bound",["root","created"]);
    if(typeof result.root!=="string"||result.root.toLowerCase()!==expected.toLowerCase()||
        typeof result.created!=="boolean"||(!create&&result.created)){
      this.#abort();throw error("private_storage_invalid_reply");
    }
    this.#bound=true;
    return Object.freeze({root:result.root,created:result.created});
  }

  // One-shot read-only native observation, not a SQLite lease or repair.
  // Only the exact descriptor-addressed generation and fixed leaf names can
  // be inspected. A consumed client cannot accidentally perform mutations.
  async inspectZeroWalGeneration(managedRoot,descriptorHash,{successor}={}) {
    if(this.#bound||typeof managedRoot!=="string"||managedRoot.length>32767||managedRoot.includes("\u0000")||
        !/^[A-Za-z]:\\/u.test(managedRoot)||path.win32.normalize(managedRoot)!==managedRoot||
        typeof descriptorHash!=="string"||!/^[a-f0-9]{64}$/u.test(descriptorHash)||typeof successor!=="boolean")
      throw error("private_storage_invalid_root");
    this.#bound=true;
    const result=await this.#call("inspectZeroWalGeneration",{managedRoot,descriptorHash,successor},"observed",
      ["rootToken","databaseToken","databaseLength","walToken","shmToken"]);
    const token=value=>typeof value==="string"&&/^[a-f0-9]{64}$/u.test(value);
    const optional=value=>value===null||token(value);
    if(!token(result.rootToken)||!token(result.databaseToken)||!Number.isSafeInteger(result.databaseLength)||
        result.databaseLength<=0||!optional(result.walToken)||!optional(result.shmToken)||
        (result.walToken===null&&result.shmToken!==null)){
      this.#abort();throw error("private_storage_invalid_reply");
    }
    return Object.freeze({rootToken:result.rootToken,databaseToken:result.databaseToken,databaseLength:result.databaseLength,
      walToken:result.walToken,shmToken:result.shmToken});
  }

  // A route marker has no record/lease operations. The native helper pins
  // only the reviewed ordinary parent and empty protected descriptor leaf.
  async bindManagedRoute(managedRoot,projectUuid,descriptorHash,{mode="existing"}={}) {
    if(this.#bound||typeof managedRoot!=="string"||managedRoot.length>32767||managedRoot.includes("\u0000")||
        !/^[A-Za-z]:\\/u.test(managedRoot)||path.win32.normalize(managedRoot)!==managedRoot||
        typeof projectUuid!=="string"||!/^[a-f0-9]{8}-[a-f0-9]{4}-[1-8][a-f0-9]{3}-[89ab][a-f0-9]{3}-[a-f0-9]{12}$/u.test(projectUuid)||
        typeof descriptorHash!=="string"||!/^[a-f0-9]{64}$/u.test(descriptorHash)||!["existing","absent","create"].includes(mode))
      throw error("private_storage_invalid_root");
    const expected=path.win32.join(managedRoot,".teamforge-coordinator","generation-routes",projectUuid,descriptorHash);
    const result=await this.#call("bindManagedRoute",{managedRoot,projectUuid,descriptorHash,mode},mode==="absent"?"absent":"bound",["root","created"]);
    if(typeof result.root!=="string"||result.root.toLowerCase()!==expected.toLowerCase()||
        typeof result.created!=="boolean"||(mode!=="create"&&result.created)){
      this.#abort();throw error("private_storage_invalid_reply");
    }
    this.#bound=true;
    return Object.freeze({root:result.root,created:result.created});
  }

  // Owner-local one-shot native ordinary metadata replacement. The caller
  // holds the existing CAS lock and validates the signed decision; no path
  // other than the two fixed filenames can be selected. No automatic retry
  // after dispatch: a lost reply does not establish whether rename occurred.
  async replaceReviewedPointer(managedRoot,projectUuid,oldSha256,data,{validateOnly=false}={}) {
    if(typeof validateOnly!=="boolean")throw error("private_storage_invalid_data");
    if(typeof projectUuid!=="string"||!/^[a-f0-9]{8}-[a-f0-9]{4}-[1-8][a-f0-9]{3}-[89ab][a-f0-9]{3}-[a-f0-9]{12}$/u.test(projectUuid))
      throw error("private_storage_invalid_root");
    return this.#replaceReviewed(validateOnly?"validateReviewedPointer":"replaceReviewedPointer","managedRoot",managedRoot,{projectUuid},oldSha256,data);
  }

  async replaceReviewedSource(sourceRoot,oldSha256,data,{validateOnly=false}={}) {
    if(typeof validateOnly!=="boolean")throw error("private_storage_invalid_data");
    return this.#replaceReviewed(validateOnly?"validateReviewedSource":"replaceReviewedSource","sourceRoot",sourceRoot,{},oldSha256,data);
  }

  async #replaceReviewed(operation,rootField,root,binding,oldSha256,data) {
    if(this.#bound||typeof root!=="string"||root.length>32767||root.includes("\u0000")||
       !/^[A-Za-z]:\\/u.test(root)||path.win32.normalize(root)!==root||
       typeof oldSha256!=="string"||!/^[a-f0-9]{64}$/u.test(oldSha256))
      throw error("private_storage_invalid_root");
    const bytes=recordBytes(data);
    if(bytes.length>65536)throw error("private_storage_invalid_data");
    // Once dispatched, this client is consumed even on refusal. A fresh
    // owner-local recovery must re-read the actual decision pointer.
    this.#bound=true;
    const result=await this.#call(operation,{[rootField]:root,...binding,oldSha256,data:bytes.toString("base64")},
      operation.startsWith("validate")?"validated":"replaced",["sha256"]);
    if(result.sha256!==createHash("sha256").update(bytes).digest("hex")){
      this.#abort();throw error("private_storage_invalid_reply");
    }
    return result.sha256;
  }

  // No caller-provided lock path; the native helper owns the fixed slot lease.
  // The lease is released only when this child exits.
  async acquirePrepareLease() {
    this.#requireBind();
    const result=await this.#call("acquirePrepareLease",{},"acquired");
    return result.state;
  }

  async readCheckpointRecord(record, maximumBytes) {
    this.#requireBind();
    if (!["intent","candidate","generation"].includes(record) || !Number.isSafeInteger(maximumBytes) ||
        maximumBytes < 1 || maximumBytes > MAX_RECORD_BYTES) throw error("private_storage_invalid_data");
    const result=await this.#call("readCheckpointRecord",{record,maximumBytes},["missing","read"],["data"]);
    try {
      if(result.state==="missing") {
        if(result.data!=="") throw error("private_storage_invalid_reply");
        return null;
      }
      return decodeData(result.data,maximumBytes);
    } catch(failure) { this.#abort();throw failure; }
  }

  async writePrepareIntent(relative,data) {
    this.#requireBind();
    if(typeof relative!=="string" || !/^\.prepare-intent-[0-9a-f-]{36}\.tmp$/u.test(relative))
      throw error("private_storage_invalid_path");
    const result=await this.#call("writePrepareIntent",{path:relative,data:recordBytes(data).toString("base64")},"staged");
    return result.state;
  }

  async sealPrepareIntent(relative,data,{recover=false}={}) {
    this.#requireBind();
    if(typeof relative!=="string" || !/^\.prepare-intent-[0-9a-f-]{36}\.tmp$/u.test(relative) || typeof recover!=="boolean")
      throw error("private_storage_invalid_data");
    const result=await this.#call("sealPrepareIntent",{path:relative,data:recordBytes(data).toString("base64"),recover},
      recover?["sealed","alreadySealed"]:"sealed");
    return result.state;
  }

  async reserveGenerationScratch(relative) {
    this.#requireBind();
    if(typeof relative!=="string" || !/^\.g-[0-9a-f]{32}\\g\.db$/u.test(relative))
      throw error("private_storage_invalid_path");
    const result=await this.#call("reserveGenerationScratch",{path:relative},"reserved");
    return result.state;
  }

  async sealGeneration(relative,data,{recover=false}={}) {
    this.#requireBind();
    if(typeof relative!=="string" || !/^\.candidate-[0-9a-f-]{36}\.tmp$/u.test(relative) || typeof recover!=="boolean")
      throw error("private_storage_invalid_data");
    const result=await this.#call("sealGeneration",{path:relative,data:recordBytes(data).toString("base64"),recover},
      recover?["sealed","alreadySealed"]:"sealed");
    return result.state;
  }

  async sealManagedGeneration(data,{recover=false}={}) {
    this.#requireBind();
    if(typeof recover!=="boolean")throw error("private_storage_invalid_data");
    const result=await this.#call("sealGeneration",{path:".g.tmp",data:recordBytes(data).toString("base64"),recover},
      recover?["sealed","alreadySealed"]:"sealed");
    return result.state;
  }

  async read(relative, maximumBytes) {
    this.#requireBind();
    if (!Number.isSafeInteger(maximumBytes) || maximumBytes < 1 || maximumBytes > MAX_RECORD_BYTES)
      throw error("private_storage_invalid_data");
    const result = await this.#call("read", { path: relativeTarget(relative), maximumBytes }, "read", ["data"]);
    try { return decodeData(result.data, maximumBytes); }
    catch (failure) { this.#abort(); throw failure; }
  }

  async createDirectory(relative) {
    this.#requireBind();
    const result = await this.#call("createDirectory", { path: relativeTarget(relative) }, "created");
    return result.state;
  }

  async inspectDirectory(relative) { return this.#directory(relative,false); }
  async ensureDirectory(relative) { return this.#directory(relative,true); }
  async #directory(relative,create){
    this.#requireBind();
    const result=await this.#call(create?"ensureDirectory":"inspectDirectory",
      {path:relativeTarget(relative)},"directory",["volume","index","created"]);
    try {
      if(typeof result.created!=="boolean" || (!create && result.created)) throw error("private_storage_invalid_reply");
      return Object.freeze({...directoryIdentity(result),created:result.created});
    } catch {this.#abort();throw error("private_storage_invalid_reply");}
  }

  async putChunk(hash,data) {
    this.#requireBind();
    if(typeof hash!=="string" || !/^[0-9a-f]{64}$/u.test(hash) || !(data instanceof Uint8Array) ||
        data.byteLength<1 || data.byteLength>MAXIMUM_CHUNK_SIZE) throw error("private_storage_invalid_data");
    const bytes=Buffer.from(data);
    if(createHash("sha256").update(bytes).digest("hex")!==hash) throw error("private_storage_invalid_data");
    const result=await this.#call("putChunk",{hash,data:bytes.toString("base64")},["stored","alreadyStored"]);
    return result.state;
  }

  async readChunk(hash,expectedSize) {
    this.#requireBind();
    if(typeof hash!=="string" || !/^[0-9a-f]{64}$/u.test(hash) || !Number.isSafeInteger(expectedSize) ||
        expectedSize<1 || expectedSize>MAXIMUM_CHUNK_SIZE) throw error("private_storage_invalid_data");
    const result=await this.#call("readChunk",{hash,expectedSize},"read",["data"]);
    try {
      const bytes=decodeData(result.data,expectedSize);
      if(bytes.length!==expectedSize || createHash("sha256").update(bytes).digest("hex")!==hash)
        throw error("private_storage_invalid_reply");
      return bytes;
    } catch(failure) {this.#abort();throw failure;}
  }

  async writeStage(relative, data) {
    this.#requireBind();
    const result = await this.#call("writeStage", { path: relativeTarget(relative), data: recordBytes(data).toString("base64") }, "staged");
    return result.state;
  }

  async seal(relative, data, { recover = false } = {}) {
    this.#requireBind();
    if (typeof recover !== "boolean") throw error("private_storage_invalid_data");
    const result = await this.#call("seal", { path: relativeTarget(relative), data: recordBytes(data).toString("base64"), recover },
      recover ? ["sealed", "alreadySealed"] : "sealed");
    return result.state;
  }

  #requireBind() {
    if (!this.#bound) throw error("private_storage_not_bound");
  }

  async #call(op, arguments_, state, additional = []) {
    if (this.#closed || this.#busy || this.#lastId >= MAX_ID) throw error("private_storage_unavailable");
    const id = this.#lastId + 1;
    const payload = Buffer.from(JSON.stringify({ v: 1, id, op, ...arguments_ }), "utf8");
    if (!payload.length || payload.length > MAX_FRAME_BYTES) throw error("private_storage_invalid_data");
    this.#lastId = id;
    this.#busy = true;
    try {
      const work = async () => {
        const header = Buffer.alloc(4);
        header.writeInt32LE(payload.length);
        await new Promise((resolve, reject) => {
          this.#child.stdin.write(Buffer.concat([header, payload]), failure =>
            failure ? reject(error("private_storage_transport_failed")) : resolve());
        });
        const frame = await this.#frames.next();
        if (frame.done) throw error("private_storage_missing_reply");
        let reply;
        try { reply = JSON.parse(utf8.decode(frame.value)); }
        catch { throw error("private_storage_invalid_reply"); }
        if (reply?.v !== 1 || reply?.id !== id || typeof reply?.ok !== "boolean")
          throw error("private_storage_invalid_reply");
        if (reply.ok === false) {
          if (!exact(reply, ["v", "id", "ok", "error"]) || reply.error !== "private_storage_refused")
            throw error("private_storage_invalid_reply");
          throw error("private_storage_refused");
        }
        if (!exact(reply, ["v", "id", "ok", "result"]) || !exact(reply.result, ["state", ...additional]) ||
            !(Array.isArray(state) ? state.includes(reply.result.state) : state === reply.result.state))
          throw error("private_storage_invalid_reply");
        return reply.result;
      };
      return await this.#bounded(work());
    } catch (failure) {
      if (failure?.code === "private_storage_refused") throw failure;
      this.#abort();
      throw error(failure?.code?.startsWith?.("private_storage_") ? failure.code : "private_storage_transport_failed");
    } finally { this.#busy = false; }
  }

  async #bounded(promise) {
    let timer;
    try {
      return await Promise.race([promise, new Promise((_, reject) => {
        timer = setTimeout(() => reject(error("private_storage_timeout")), this.#timeout);
      })]);
    } finally { clearTimeout(timer); }
  }

  #abort() {
    this.#closed = true;
    this.#child.stdin.destroy();
    this.#child.stdout.destroy();
    if (this.#child.exitCode === null && this.#child.signalCode === null) this.#child.kill();
  }

  async close() {
    if (this.#closed) {
      // A transport-aborted child must still be reaped by its owner.
      await this.#bounded(this.#exit).catch(() => {});
      return;
    }
    if (this.#busy) throw error("private_storage_unavailable");
    this.#closed = true;
    this.#child.stdin.end();
    try {
      const outcome = await this.#bounded(this.#exit);
      if (outcome.code !== 0 || outcome.signal !== null) throw error("private_storage_transport_failed");
    } catch (failure) {
      this.#abort();
      throw failure;
    } finally { this.#child.stdout.destroy(); }
  }
}
