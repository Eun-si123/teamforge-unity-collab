import { createHash } from 'node:crypto';
import { lstatSync, mkdirSync, openSync, closeSync, readSync, fstatSync, constants } from 'node:fs';
import { createRequire } from 'node:module';
import path from 'node:path';
import { isDeepStrictEqual, types } from 'node:util';
import { pathToFileURL } from 'node:url';

const SCHEMA_VERSION = 1;
const APPLICATION_ID = 0x54465247;
const require = createRequire(import.meta.url);
const SCOPE_COLUMNS = 'project_id = ? AND session_id = ? AND project_uuid = ?';

export class DurableSessionStoreError extends Error {
  constructor(code, message, cause) {
    super(message, cause ? { cause } : undefined);
    this.name = 'DurableSessionStoreError';
    this.code = code;
  }
}

function refuse(code, message) {
  throw new DurableSessionStoreError(code, message);
}

function integer(value, name, min = 0, max = Number.MAX_SAFE_INTEGER) {
  if (!Number.isSafeInteger(value) || value < min || value > max)
    refuse('INVALID_INPUT', `Invalid ${name}.`);
  return value;
}

function identity(value, name, maximum = 256) {
  if (typeof value !== 'string' || value.length === 0 || value.length > maximum ||
      value.trim() !== value || /[\u0000-\u001f\u007f]/u.test(value) || !value.isWellFormed())
    refuse('INVALID_INPUT', `Invalid ${name}.`);
  return value;
}

function scopeOf(value) {
  if (!value || typeof value !== 'object' || types.isProxy(value))
    refuse('INVALID_INPUT', 'Invalid durable session scope.');
  const fields = ['projectId', 'sessionId', 'projectUuid'];
  const descriptors = Object.getOwnPropertyDescriptors(value);
  if (Reflect.ownKeys(descriptors).length !== fields.length || fields.some(key =>
    !Object.hasOwn(descriptors, key) || !Object.hasOwn(descriptors[key], 'value')))
    refuse('INVALID_INPUT', 'Invalid durable session scope.');
  return Object.fromEntries(fields.map(key => [key, identity(descriptors[key].value, key)]));
}

function scopeArgs(scope) {
  return [scope.projectId, scope.sessionId, scope.projectUuid];
}

// Canonical text of deeply frozen plain JSON subtrees. Such a subtree can
// never change, so the text, size and shape measured when it was first
// written stay exact. A large Scene's checkpoint reuses the frozen record of
// every object that did not change, so a confirmed move no longer re-encodes
// thousands of unchanged objects (#1143). Entries live as long as the object.
const frozenCanonical = new WeakMap();

// Do not call toJSON or access getters supplied by application or network state.
// This format is deliberately narrower than JSON.stringify's coercion rules.
// Every value costs at least two bytes of JSON with its separator, so the byte
// limit already bounds the work; the node limit only adds a floor for small
// budgets. A fixed 250,000 refused a large Scene's checkpoint far below its
// byte limit (8,000 objects with 4,000 of them moved), and a refused
// checkpoint stops realtime editing for the whole Session (#1143).
function canonical(value, maximumBytes) {
  const maximumNodes = Math.max(250_000, Math.ceil(maximumBytes / 2));
  let bytes = 0;
  let nodes = 0;
  const chunks = [];
  const ancestors = new Set();
  // Encoded object keys repeat across rows; encode and measure each once.
  // The cache is bounded, and every cached key was also written once.
  const encodedKeys = new Map();
  function append(text, length) {
    bytes += length;
    if (bytes > maximumBytes) refuse('INVALID_INPUT', 'Durable data exceeds its byte limit.');
    chunks.push(text);
  }
  // Returns how many levels an immutable value reaches below its own depth
  // (0 for a primitive or an empty container), or -1 when it can change.
  function visit(item, depth) {
    const frozen = frozenCanonical.get(item);
    if (frozen !== undefined) {
      if ((nodes += frozen.nodes) > maximumNodes || depth + frozen.height > 64)
        refuse('INVALID_INPUT', 'Durable data exceeds its structural limit.');
      append(frozen.text, frozen.bytes);
      return frozen.height;
    }
    if (++nodes > maximumNodes || depth > 64)
      refuse('INVALID_INPUT', 'Durable data exceeds its structural limit.');
    if (typeof item === 'string') {
      if (item.length > maximumBytes - bytes) refuse('INVALID_INPUT', 'Durable data exceeds its byte limit.');
      const text = JSON.stringify(item);
      append(text, Buffer.byteLength(text));
      return 0;
    }
    // These encodings are ASCII, so their length is their UTF-8 byte count.
    if (item === null || typeof item === 'boolean') {
      const text = item === null ? 'null' : item ? 'true' : 'false';
      append(text, text.length);
      return 0;
    }
    if (typeof item === 'number') {
      if (!Number.isFinite(item)) refuse('INVALID_INPUT', 'Durable numbers must be finite.');
      // JSON.stringify of a finite number is its String form, -0 included.
      const text = String(item);
      append(text, text.length);
      return 0;
    }
    if (!item || typeof item !== 'object' || types.isProxy(item) || ancestors.has(item))
      refuse('INVALID_INPUT', 'Durable data must contain only acyclic plain JSON values.');
    const array = Array.isArray(item);
    const prototype = Object.getPrototypeOf(item);
    if (array ? prototype !== Array.prototype : prototype !== Object.prototype && prototype !== null)
      refuse('INVALID_INPUT', 'Durable data must contain only plain objects and arrays.');
    const keys = Reflect.ownKeys(item);
    if (keys.length > 250_000 || keys.some(key => typeof key !== 'string'))
      refuse('INVALID_INPUT', 'Invalid durable object keys.');
    if (array && (item.length > 250_000 || keys.length !== item.length + 1))
      refuse('INVALID_INPUT', 'Durable arrays must be dense and contain no extra properties.');
    if (!array) keys.sort();
    const count = array ? item.length : keys.length;
    const start = { chunk: chunks.length, bytes, nodes: nodes - 1 };
    let height = Object.isFrozen(item) ? 0 : -1;
    ancestors.add(item);
    append(array ? '[' : '{', 1);
    for (let index = 0; index < count; index += 1) {
      const key = array ? String(index) : keys[index];
      // One descriptor at a time: all of an object's at once costs several
      // times more, and the key list above is already complete and checked.
      const descriptor = Object.getOwnPropertyDescriptor(item, key);
      if (!descriptor || !Object.hasOwn(descriptor, 'value') || !descriptor.enumerable)
        refuse('INVALID_INPUT', 'Durable data cannot contain accessors or hidden properties.');
      if (index > 0) append(',', 1);
      if (!array) {
        if (key.length > maximumBytes - bytes)
          refuse('INVALID_INPUT', 'Durable data exceeds its byte limit.');
        let encoded = encodedKeys.get(key);
        if (encoded === undefined) {
          const text = JSON.stringify(key);
          encoded = { text, bytes: Buffer.byteLength(text) };
          if (encodedKeys.size < 4096) encodedKeys.set(key, encoded);
        }
        append(encoded.text, encoded.bytes);
        append(':', 1);
      }
      const child = visit(descriptor.value, depth + 1);
      if (height >= 0) height = child < 0 ? -1 : Math.max(height, child + 1);
    }
    append(array ? ']' : '}', 1);
    ancestors.delete(item);
    if (height < 0) return -1;
    // Every value below is frozen, validated plain JSON: remember its text.
    frozenCanonical.set(item, { text: chunks.slice(start.chunk).join(''), bytes: bytes - start.bytes,
      nodes: nodes - start.nodes, height });
    return height;
  }
  visit(value, 0);
  return chunks.join('');
}

// The checkpoint a result carries is the caller's own copy, parsed from the
// stored canonical JSON only when first read.
function withCheckpoint(result, json) {
  let value;
  let materialized = false;
  // Freezing a public receipt before its first read must not make that read fail.
  const current = () => Object.getOwnPropertyDescriptor(result, 'checkpoint');
  const own = next => Object.defineProperty(result, 'checkpoint',
    { value: next, writable: true, enumerable: true, configurable: true });
  return Object.defineProperty(result, 'checkpoint', {
    enumerable: true, configurable: true,
    get() {
      if (!materialized) {
        value = JSON.parse(json);
        json = undefined;
        materialized = true;
      }
      if (current().configurable) own(value);
      return value;
    },
    set(next) {
      if (current().configurable) own(next);
      else {
        if (Object.isFrozen(result)) throw new TypeError('Cannot assign a frozen checkpoint.');
        value = next;
        json = undefined;
        materialized = true;
      }
    },
  });
}

function digest(kind, metadata, json) {
  return createHash('sha256').update(`teamforge-durable-${kind}-v1\n`)
    .update(canonical(metadata, 128 * 1024)).update('\n').update(json).digest('hex');
}

function checkpointChecksum(scope, epoch, revision, json) {
  return digest('checkpoint', { schemaVersion: SCHEMA_VERSION, scope, epoch, revision }, json);
}

function operationChecksum(row) {
  return digest('operation', {
    schemaVersion: SCHEMA_VERSION,
    scope: { projectId: row.project_id, sessionId: row.session_id, projectUuid: row.project_uuid },
    epoch: row.epoch, operationId: row.operation_id, userId: row.user_id,
    fingerprint: row.fingerprint, baseRevision: row.base_revision,
    revision: row.revision, checkpointChecksum: row.checkpoint_checksum,
  }, row.result_json);
}

function checkPath(filePath, existingOnly) {
  if (typeof filePath !== 'string' || !path.isAbsolute(filePath) || filePath.includes('\0') ||
      path.normalize(filePath) !== filePath || path.basename(filePath) === path.parse(filePath).root)
    refuse('INVALID_INPUT', 'The durable database requires an absolute normalized file path.');
  const parent = path.dirname(filePath);
  let current = path.parse(parent).root;
  for (const part of parent.slice(current.length).split(path.sep).filter(Boolean)) {
    current = path.join(current, part);
    try {
      const entry = lstatSync(current);
      if (entry.isSymbolicLink() || !entry.isDirectory())
        refuse('STORAGE_ERROR', 'The durable database parent must be a real directory.');
    } catch (error) {
      if (error.code !== 'ENOENT' || existingOnly) throw error;
      mkdirSync(current, { mode: 0o700 });
    }
  }
  for (const suffix of ['', '-wal', '-shm', '-journal']) {
    try {
      const entry = lstatSync(`${filePath}${suffix}`);
      if (entry.isSymbolicLink() || !entry.isFile() || entry.nlink !== 1)
        refuse('STORAGE_ERROR', 'The durable database and sidecars must be regular files without aliases.');
    } catch (error) {
      if (error.code !== 'ENOENT' || (existingOnly && suffix === '')) throw error;
    }
  }
}

const CREATE_SCHEMA = `
CREATE TABLE session_checkpoints (
  project_id TEXT NOT NULL, session_id TEXT NOT NULL, project_uuid TEXT NOT NULL,
  epoch TEXT NOT NULL, revision INTEGER NOT NULL CHECK(revision >= 0),
  checkpoint_json TEXT NOT NULL, checksum TEXT NOT NULL,
  PRIMARY KEY(project_id, session_id, project_uuid), UNIQUE(project_id, session_id)
) STRICT;
CREATE TABLE operation_results (
  project_id TEXT NOT NULL, session_id TEXT NOT NULL, project_uuid TEXT NOT NULL,
  epoch TEXT NOT NULL, operation_id TEXT NOT NULL, user_id TEXT NOT NULL,
  fingerprint TEXT NOT NULL, base_revision INTEGER NOT NULL CHECK(base_revision >= 0),
  revision INTEGER NOT NULL CHECK(revision = base_revision + 1),
  result_json TEXT NOT NULL, checkpoint_checksum TEXT NOT NULL, checksum TEXT NOT NULL,
  PRIMARY KEY(project_id, session_id, project_uuid, epoch, operation_id),
  FOREIGN KEY(project_id, session_id, project_uuid)
    REFERENCES session_checkpoints(project_id, session_id, project_uuid)
) STRICT;`;

// A checkpoint holds the Hierarchy and Transform snapshots, the Collider
// snapshot and the Collider's saved and primitive owner IDs. The Hierarchy and
// Transform snapshots may each reach the 16 MiB assembled budget by default when
// Editors exchange them in parts; the Collider snapshot stays within 1 MiB, and
// the owner lists add at most about 1.2 MiB more. Changed assets and new asset
// files may take 4 MiB each. A checkpoint above this limit
// stops every Editor's realtime editing, so the default leaves room for all of
// them at their default limits. At 2 MiB, a large Scene after a long Session
// reached it (#1143).
export const DEFAULT_MAX_CHECKPOINT_BYTES = 48 * 1024 * 1024;

// How many of a Session's latest operations the store remembers. Their number
// and size decide how long the Coordinator takes to start, and an hour of
// dragging makes hundreds of thousands (#1143).
export const DEFAULT_MAX_OPERATIONS = 8192;

const CREATE_GENERATION_BINDING = `
CREATE TABLE generation_binding (
  singleton INTEGER PRIMARY KEY CHECK(singleton = 1),
  descriptor_hash TEXT NOT NULL
) STRICT;`;

function validateExistingDatabase(db, DatabaseSync, descriptorHash, schema) {
  const version = db.prepare('PRAGMA user_version').get().user_version;
  const application = db.prepare('PRAGMA application_id').get().application_id;
  if (version !== SCHEMA_VERSION || application !== APPLICATION_ID)
    refuse('SCHEMA_MISMATCH', 'Unsupported durable database schema; the existing file was preserved.');
  const definitions = db.prepare("SELECT name, sql FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' ORDER BY name").all();
  const reference = new DatabaseSync(':memory:');
  let expected;
  try {
    reference.exec(schema);
    expected = reference.prepare("SELECT name, sql FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%' ORDER BY name").all();
  } finally { reference.close(); }
  if (JSON.stringify(definitions) !== JSON.stringify(expected))
    refuse('SCHEMA_MISMATCH', 'Durable database definitions do not match this schema version.');
  if (descriptorHash &&
      db.prepare('SELECT descriptor_hash FROM generation_binding WHERE singleton = 1').get()?.descriptor_hash !== descriptorHash)
    refuse('SCOPE_CONFLICT', 'The existing Session database belongs to a different Baseline.');
  if (db.prepare('PRAGMA quick_check').get().quick_check !== 'ok')
    refuse('INTEGRITY_ERROR', 'Durable database integrity validation failed.');
}

// Private preparation validates only a *closed* successor. Opening the
// production writable store to check an occupied path could checkpoint its
// WAL or change SQLite settings before refusing it. Immutable read-only
// mode is valid here only because all sidecars must be absent.
function inspectClosedDurableSessionGeneration(filePath, descriptorHash, inspect) {
  if (typeof descriptorHash !== 'string' || !/^[a-f0-9]{64}$/u.test(descriptorHash))
    refuse('INVALID_INPUT', 'A Session generation requires a canonical descriptor hash.');
  checkPath(filePath, true);
  const before = lstatSync(filePath, { bigint: true });
  function refuseSidecars() {
    for (const suffix of ['-wal', '-shm', '-journal']) {
      try { lstatSync(filePath + suffix); }
      catch (error) { if (error.code === 'ENOENT') continue; throw error; }
      refuse('STORAGE_ERROR', 'A private Session generation must be closed without sidecars.');
    }
  }
  refuseSidecars();
  const result = inspectImmutableGeneration(filePath, descriptorHash, inspect);
  refuseSidecars();
  const after = lstatSync(filePath, { bigint: true });
  if (!sameGenerationFile(before, after))
    refuse('STORAGE_ERROR', 'The private Session generation changed during verification.');
  return result;
}

function sameGenerationFile(a,b) {
  return a.isFile() && b.isFile() && a.nlink === 1n && b.nlink === 1n &&
    a.dev === b.dev && a.ino === b.ino && a.size === b.size && a.mtimeNs === b.mtimeNs && a.uid === b.uid;
}

function inspectImmutableGeneration(filePath,descriptorHash,inspect) {
  const { DatabaseSync } = require('node:sqlite');
  const uri = pathToFileURL(filePath);
  uri.searchParams.set('mode', 'ro');
  uri.searchParams.set('immutable', '1');
  const db = new DatabaseSync(uri.href, { readOnly: true });
  let result;
  try {
    db.exec('PRAGMA trusted_schema=OFF;');
    validateExistingDatabase(db, DatabaseSync, descriptorHash, CREATE_SCHEMA + CREATE_GENERATION_BINDING);
    result=inspect(db);
  } finally { db.close(); }
  return result;
}

function inspectEmptyGeneration(db) {
  if (db.prepare('SELECT 1 FROM session_checkpoints LIMIT 1').get() ||
      db.prepare('SELECT 1 FROM operation_results LIMIT 1').get())
    refuse('SCOPE_CONFLICT', 'A private successor Session generation must be empty.');
}
// Shared verification for exact read-only inspection of closed checkpoints.
function verifyClosedCheckpointRow(scope, row, descriptorHash) {
  if (typeof row?.checkpoint_json !== 'string') refuse('INTEGRITY_ERROR', 'Closed checkpoint exceeds its budget.');
  identity(row.epoch, 'stored epoch');
  integer(row.revision, 'stored revision');
  const checkpoint = JSON.parse(row.checkpoint_json);
  if (canonical(checkpoint, DEFAULT_MAX_CHECKPOINT_BYTES) !== row.checkpoint_json ||
      checkpointChecksum(scope, row.epoch, row.revision, row.checkpoint_json) !== row.checksum ||
      checkpoint.project?.descriptorHash !== descriptorHash || checkpoint.project?.projectUuid !== scope.projectUuid ||
      checkpoint.realtime?.revision !== row.revision)
    refuse('INTEGRITY_ERROR', 'Closed checkpoint identity or checksum differs.');
  return {scope,epoch:row.epoch,lineageId:identity(checkpoint.lineageId,'stored lineage'),revision:row.revision,checksum:row.checksum};
}

// Read only the requested checkpoint in the exact closed, descriptor-bound
// generation. Absence is not proof of an empty collaboration: an older
// runtime, an external coordinator or an unclosed store may be unverifiable.
export function hasClosedDurableSessionCheckpoint(filePath, descriptorHash, candidate) {
  const scope = scopeOf(candidate);
  return inspectClosedDurableSessionGeneration(filePath, descriptorHash, db => {
    const row = db.prepare(`SELECT epoch,revision,checksum,
      CASE WHEN length(CAST(checkpoint_json AS BLOB)) <= ? THEN checkpoint_json END AS checkpoint_json
      FROM session_checkpoints WHERE ${SCOPE_COLUMNS}`).get(DEFAULT_MAX_CHECKPOINT_BYTES, ...scopeArgs(scope));
    if (!row) return false;
    verifyClosedCheckpointRow(scope, row, descriptorHash);
    return true;
  });
}

export function verifyEmptyDurableSessionGeneration(filePath,descriptorHash) {
  inspectClosedDurableSessionGeneration(filePath,descriptorHash,inspectEmptyGeneration);
}

// A confirmed close is checked against the actual old database without
// creating WAL/journal files or rotating epoch/lineage. B is not selected.
function inspectExpectedCut(db,descriptorHash,expected) {
  if(!Array.isArray(expected)||!expected.length||expected.length>128)
    refuse('INVALID_INPUT','Expected exact closed Session cut.');
  const ordered=rows=>[...rows].sort((a,b)=>a.scope.sessionId<b.scope.sessionId?-1:a.scope.sessionId>b.scope.sessionId?1:0);
  const indexes=db.prepare('SELECT project_id,session_id,project_uuid FROM session_checkpoints ORDER BY project_id,session_id LIMIT 129').all();
  if(indexes.length!==expected.length)refuse('SCOPE_CONFLICT','Closed Session scope set differs.');
  const query=db.prepare(`SELECT epoch,revision,checksum,
    CASE WHEN length(CAST(checkpoint_json AS BLOB)) <= ? THEN checkpoint_json END AS checkpoint_json
    FROM session_checkpoints WHERE project_id=? AND session_id=? AND project_uuid=?`);
  const actual=indexes.map(index=>{
    const scope=scopeOf({projectId:index.project_id,sessionId:index.session_id,projectUuid:index.project_uuid});
    const row=query.get(DEFAULT_MAX_CHECKPOINT_BYTES,...scopeArgs(scope));
    return verifyClosedCheckpointRow(scope, row, descriptorHash);
  });
  if(!isDeepStrictEqual(ordered(actual),ordered(expected)))
    refuse('SCOPE_CONFLICT','Closed Session cut differs.');
  return ordered(actual);
}

export function verifyClosedDurableSessionCut(filePath,descriptorHash,expected) {
  return inspectClosedDurableSessionGeneration(filePath,descriptorHash,db=>inspectExpectedCut(db,descriptorHash,expected));
}

// Logical read-only preflight for an already verified, unrouted interrupted
// generation. The caller MUST hold the owner/publication fencing and obtain
// native filesystem/ACL observations before and after this check on Windows.
// This function is never proof of ownership, exclusion, or route authority.
export function inspectPrivateZeroWalGeneration(filePath,descriptorHash,{expectedCut,expectedBytes}={}) {
  if ((expectedCut===undefined)===(expectedBytes===undefined) ||
      (expectedBytes!==undefined && (!Buffer.isBuffer(expectedBytes) || !expectedBytes.length ||
       expectedBytes.length>16*1024*1024)) || !/^[a-f0-9]{64}$/u.test(descriptorHash??''))
    refuse('INVALID_INPUT','An exact previous cut or empty staged generation image is required.');
  const unsafe=()=>refuse('STORAGE_ERROR','Interrupted generation does not match an immutable zero-WAL observation.');
  const observe=()=>{
    checkPath(filePath,true);
    const result=new Map();
    for(const suffix of ['', '-wal','-shm','-journal']){
      let info;
      try{info=lstatSync(filePath+suffix,{bigint:true});}
      catch(error){if(error.code==='ENOENT'&&suffix!=='')continue;throw error;}
      if(!info.isFile()||info.nlink!==1n||info.ino<=0n||suffix==='-journal'||
          (suffix===''&&info.size<=0n)||(suffix!==''&&!eligibleZeroWalSidecar(info,suffix,result.get(''))))unsafe();
      result.set(suffix,info);
    }
    if(result.has('-shm')&&!result.has('-wal'))unsafe();
    return result;
  };
  const before=observe(), main=before.get('');
  const compare=()=>{
    const after=observe();
    if(before.size!==after.size||[...before].some(([name,info])=>
      !after.has(name)||!sameGenerationFile(info,after.get(name))))unsafe();
  };
  const exact=()=>{
    if(expectedBytes===undefined)return;
    if(main.size!==BigInt(expectedBytes.length))unsafe();
    // Native Windows observations are a separate prerequisite. POSIX
    // additionally refuses following any final symlink at open time.
    const fd=openSync(filePath,constants.O_RDONLY|(process.platform==='win32'?0:constants.O_NOFOLLOW|constants.O_NONBLOCK));
    try{
      if(!sameGenerationFile(main,fstatSync(fd,{bigint:true})))unsafe();
      const bytes=Buffer.alloc(expectedBytes.length);
      let offset=0;
      while(offset<bytes.length){const count=readSync(fd,bytes,offset,bytes.length-offset,offset);if(!count)break;offset+=count;}
      if(offset!==bytes.length||!bytes.equals(expectedBytes)||!sameGenerationFile(main,fstatSync(fd,{bigint:true})))unsafe();
    }finally{closeSync(fd);}
  };
  exact();compare();
  // A zero-byte WAL has no committed frames. Immutable SQLite cannot
  // reconstruct SHM, checkpoint, create sidecars, or repair the main DB.
  const result=inspectImmutableGeneration(filePath,descriptorHash,expectedCut===undefined?
    inspectEmptyGeneration:db=>inspectExpectedCut(db,descriptorHash,expectedCut));
  compare();exact();compare();
  return result;
}

// Acquire the same SQLite writer exclusion required by ordinary Host startup.
// Revalidate the exact old cut inside the transaction, with no writes to A.
export function holdClosedDurableSessionCut(filePath,descriptorHash,expected) {
  return holdClosedGeneration(filePath,descriptorHash,db=>inspectExpectedCut(db,descriptorHash,expected));
}

// Same writer exclusion for a previously verified, existing empty B.
// Reconciliation only needs a query-only lease; no writable store pragmas
// or checkpoint operations are required to hold it.
export function holdClosedEmptyDurableSessionGeneration(filePath,descriptorHash) {
  return holdClosedGeneration(filePath,descriptorHash,inspectEmptyGeneration);
}
function holdClosedGeneration(filePath,descriptorHash,inspect) {
  inspectClosedDurableSessionGeneration(filePath,descriptorHash,inspect);
  const before=lstatSync(filePath,{bigint:true});
  const {DatabaseSync}=require('node:sqlite');
  const uri=pathToFileURL(filePath);
  uri.searchParams.set('mode','rw');
  let db;
  try {
    db=new DatabaseSync(uri.href);
    db.exec('PRAGMA busy_timeout=100; PRAGMA trusted_schema=OFF; PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE; PRAGMA query_only=ON;');
    validateExistingDatabase(db,DatabaseSync,descriptorHash,CREATE_SCHEMA+CREATE_GENERATION_BINDING);
    inspect(db);
    const after=lstatSync(filePath,{bigint:true});
    if(!after.isFile() || after.nlink!==1n || before.dev!==after.dev || before.ino!==after.ino ||
       before.size!==after.size || before.mtimeNs!==after.mtimeNs)
      refuse('STORAGE_ERROR','The previous Session generation changed during lease acquisition.');
  } catch(error) {
    try { db?.close(); } catch {}
    if(error instanceof DurableSessionStoreError) throw error;
    throw new DurableSessionStoreError('STORAGE_ERROR','Unable to hold the previous Session generation.',error);
  }
  return Object.freeze({close(){ if(db){ const connection=db;db=null;connection.close(); } }});
}

// Identical sidecar eligibility in immutable preflight and cleanup.
// Windows still requires independent native ownership/ACL observations.
function eligibleZeroWalSidecar(info,suffix,main){
  return info.isFile()&&info.nlink===1n&&info.ino>0n&&info.uid===main.uid&&
    ((suffix==='-wal'&&info.size===0n)||(suffix==='-shm'&&info.size===32768n));
}

// Only the zero-byte WAL aftermath of an interrupted *blocked* successor
// is eligible for reconciliation. A nonempty WAL may carry committed edits
// and is never repaired here. SQLite itself owns sidecar cleanup on close;
// no filesystem removal, replacement, or journal mode switch.
export function recoverPrivateZeroWalGeneration(filePath,descriptorHash,{expectedCut,expectedBytes}={}) {
  if ((expectedCut===undefined)===(expectedBytes===undefined) ||
      (expectedBytes!==undefined && (!Buffer.isBuffer(expectedBytes) || expectedBytes.length>16*1024*1024)))
    refuse('INVALID_INPUT','An exact previous cut or empty staged database image is required.');
  if (!/^[a-f0-9]{64}$/u.test(descriptorHash??''))
    refuse('INVALID_INPUT','An exact Session generation binding is required.');
  checkPath(filePath,true);
  const before=lstatSync(filePath,{bigint:true});
  const same=sameGenerationFile;
  const unsafe=()=>refuse('STORAGE_ERROR','Only an unchanged generation with an empty SQLite WAL can be reconciled.');
  function checkZeroWal(){
    let foundWal=false,foundShm=false;
    for(const suffix of ['-journal','-wal','-shm']){
      let e;try{e=lstatSync(filePath+suffix,{bigint:true});}catch(error){if(error.code==='ENOENT')continue;throw error;}
      if(!eligibleZeroWalSidecar(e,suffix,before))unsafe();
      if(suffix==='-wal')foundWal=true;
      if(suffix==='-shm')foundShm=true;
    }
    // An orphan shared-memory file is not evidence of an empty WAL.
    if(foundShm&&!foundWal)unsafe();
    return foundWal;
  }
  // B is compared with the retained exact private DB bytes, not merely an
  // empty-looking schema. Never read an unbounded or redirected file.
  function checkExactBytes(){
    if(!same(before,lstatSync(filePath,{bigint:true})))unsafe();
    if(expectedBytes===undefined)return;
    if(before.size!==BigInt(expectedBytes.length))unsafe();
    const fd=openSync(filePath,constants.O_RDONLY|(process.platform==='win32'?0:constants.O_NOFOLLOW|constants.O_NONBLOCK));
    try{
      if(!same(before,fstatSync(fd,{bigint:true})))unsafe();
      const bytes=Buffer.alloc(expectedBytes.length);
      let offset=0;
      while(offset<bytes.length){const n=readSync(fd,bytes,offset,bytes.length-offset,offset);if(!n)break;offset+=n;}
      if(offset!==bytes.length||!bytes.equals(expectedBytes)||!same(before,fstatSync(fd,{bigint:true})))unsafe();
    }finally{closeSync(fd);}
  }
  checkExactBytes();
  if(checkZeroWal()){
    const {DatabaseSync}=require('node:sqlite');
    const uri=pathToFileURL(filePath);uri.searchParams.set('mode','rw');
    let db;
    try{
      db=new DatabaseSync(uri.href);
      db.exec('PRAGMA busy_timeout=100; PRAGMA trusted_schema=OFF; BEGIN IMMEDIATE; PRAGMA query_only=ON;');
      checkZeroWal();
      // Never open/close a second descriptor for this SQLite file while
      // holding POSIX process-associated locks.
      if(!same(before,lstatSync(filePath,{bigint:true})))unsafe();
      validateExistingDatabase(db,DatabaseSync,descriptorHash,CREATE_SCHEMA+CREATE_GENERATION_BINDING);
      if(expectedCut!==undefined)inspectExpectedCut(db,descriptorHash,expectedCut);
      else if(db.prepare('SELECT 1 FROM session_checkpoints LIMIT 1').get()||
              db.prepare('SELECT 1 FROM operation_results LIMIT 1').get())unsafe();
    }catch(error){
      if(error instanceof DurableSessionStoreError)throw error;
      throw new DurableSessionStoreError('STORAGE_ERROR','Unable to reconcile the interrupted private generation.',error);
    }finally{db?.close();}
  }
  checkExactBytes();
  if(expectedCut!==undefined)verifyClosedDurableSessionCut(filePath,descriptorHash,expectedCut);
  else verifyEmptyDurableSessionGeneration(filePath,descriptorHash);
}

/** Synchronous SQLite owner. Open only when durable mode is enabled by the caller. */
export function openDurableSessionStore(options = {}) {
  return openStore(options,false);
}

// Only for a newly reserved empty owner-private SQLite scratch file. Normal
// startup never interprets an existing zero-length file as a new store.
export function initializeReservedEmptyDurableSessionGeneration(options = {}) {
  return openStore(options,true);
}

function openStore(options,reservedEmpty) {
  const filePath = options.filePath;
  const descriptorHash = options.generationDescriptorHash ?? '';
  if (typeof descriptorHash !== 'string' || (descriptorHash && !/^[a-f0-9]{64}$/u.test(descriptorHash)))
    refuse('INVALID_INPUT', 'A Session generation requires a canonical descriptor hash.');
  if(options.requireEmptyGeneration===true && (options.existingOnly!==true || !descriptorHash))
    refuse('INVALID_INPUT','An empty successor requires an existing, descriptor-bound generation.');
  if(reservedEmpty && (!descriptorHash || options.existingOnly===true || options.requireEmptyGeneration===true))
    refuse('INVALID_INPUT','An explicitly reserved empty generation requires a descriptor binding.');
  const schema = CREATE_SCHEMA + (descriptorHash ? CREATE_GENERATION_BINDING : '');
  const maxCheckpointBytes = integer(options.maxCheckpointBytes ?? DEFAULT_MAX_CHECKPOINT_BYTES,
    'checkpoint byte limit', 128, 64 * 1024 * 1024);
  const maxResultBytes = integer(options.maxResultBytes ?? 1024 * 1024,
    'result byte limit', 128, 64 * 1024 * 1024);
  const maxDatabaseBytes = integer(options.maxDatabaseBytes ?? 1024 * 1024 * 1024,
    'database byte limit', 32768, 64 * 1024 * 1024 * 1024);
  const maxSessions = integer(options.maxSessions ?? 128, 'session limit', 1, 4096);
  const maxOperations = integer(options.maxOperations ?? DEFAULT_MAX_OPERATIONS, 'operation limit', 1, 1024 * 1024);
  // Forgetting looks at every operation of a Session, so it is done now and then.
  const forgetEvery = Math.ceil(maxOperations / 8);
  // By Session: the last revision without its operation, and how many came since.
  const forgotten = new Map();
  let db;
  let closed = false;
  let lastCheckpoint;
  let priorCheckpoint;
  try {
    const existingOnly = options.existingOnly === true;
    checkPath(filePath, existingOnly || reservedEmpty);
    const { DatabaseSync } = require('node:sqlite');
    let fresh = false;
    if (reservedEmpty) {
      for(const suffix of ['-wal','-shm','-journal']) {
        try { lstatSync(filePath+suffix); }
        catch(error){ if(error.code==='ENOENT') continue; throw error; }
        refuse('STORAGE_ERROR','The reserved private SQLite scratch has unexpected sidecars.');
      }
      const before=lstatSync(filePath,{bigint:true});
      if(!before.isFile() || before.nlink!==1n || before.size!==0n)
        refuse('STORAGE_ERROR','The reserved private SQLite scratch is not an empty regular file.');
      const uri=pathToFileURL(filePath);
      uri.searchParams.set('mode','rw'); // never create if the reserved file disappears
      db=new DatabaseSync(uri.href);
      const after=lstatSync(filePath,{bigint:true});
      if(!after.isFile() || after.nlink!==1n || after.size!==0n || after.dev!==before.dev || after.ino!==before.ino)
        refuse('STORAGE_ERROR','The reserved private SQLite scratch changed during open.');
      fresh=true;
    } else if (existingOnly) {
      // The file may disappear after checkPath. SQLite must not recreate it.
      const databaseUri = pathToFileURL(filePath);
      databaseUri.searchParams.set('mode', 'rw');
      db = new DatabaseSync(databaseUri.href);
    } else {
      try { const fd = openSync(filePath, 'wx', 0o600); closeSync(fd); fresh = true; }
      catch (error) { if (error.code !== 'EEXIST') throw error; }
      db = new DatabaseSync(filePath);
    }
    db.exec('PRAGMA busy_timeout=100; PRAGMA foreign_keys=ON; PRAGMA trusted_schema=OFF;');
    if (fresh) {
      db.exec(`BEGIN IMMEDIATE; ${schema}
        PRAGMA application_id=${APPLICATION_ID}; PRAGMA user_version=${SCHEMA_VERSION};`);
      if (descriptorHash)
        db.prepare('INSERT INTO generation_binding VALUES (1, ?)').run(descriptorHash);
      db.exec('COMMIT;');
    } else {
      validateExistingDatabase(db, DatabaseSync, descriptorHash, schema);
    }
    // One process owns a durable authority. SQLite releases this lock after a crash.
    db.exec('PRAGMA locking_mode=EXCLUSIVE; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA wal_autocheckpoint=256;');
    const pageSize = db.prepare('PRAGMA page_size').get().page_size;
    const pageLimit = Math.floor(maxDatabaseBytes / pageSize);
    if (db.prepare(`PRAGMA max_page_count=${pageLimit}`).get().max_page_count > pageLimit)
      refuse('STORAGE_ERROR', 'The durable database exceeds the configured page budget.');
    db.exec('BEGIN EXCLUSIVE; COMMIT;');
    if(options.requireEmptyGeneration===true && (db.prepare('SELECT 1 FROM session_checkpoints LIMIT 1').get() ||
        db.prepare('SELECT 1 FROM operation_results LIMIT 1').get()))
      refuse('SCOPE_CONFLICT','The paused successor Session generation must be existing and empty.');
  } catch (error) {
    try { db?.close(); } catch { /* Preserve the original opening failure. */ }
    if (error instanceof DurableSessionStoreError) throw error;
    throw new DurableSessionStoreError('STORAGE_ERROR', 'Unable to open the durable database.', error);
  }

  function ready() {
    if (closed) refuse('CLOSED', 'The durable database is closed.');
  }

  function checkpointRow(scope) {
    const row = db.prepare(`SELECT project_id, session_id, project_uuid, epoch, revision, checksum,
      length(CAST(checkpoint_json AS BLOB)) AS bytes,
      CASE WHEN length(CAST(checkpoint_json AS BLOB)) <= ? THEN checkpoint_json END AS checkpoint_json
      FROM session_checkpoints WHERE project_id = ? AND session_id = ?`).get(
      maxCheckpointBytes, scope.projectId, scope.sessionId);
    if (row && row.project_uuid !== scope.projectUuid)
      refuse('SCOPE_CONFLICT', 'The durable session belongs to a different project identity.');
    return row;
  }

  function decodeCheckpoint(row) {
    if (!row) return null;
    try {
      const scope = scopeOf({ projectId: row.project_id, sessionId: row.session_id, projectUuid: row.project_uuid });
      identity(row.epoch, 'stored epoch');
      integer(row.revision, 'stored revision');
      if (typeof row.checkpoint_json !== 'string' || row.bytes > maxCheckpointBytes)
        refuse('INTEGRITY_ERROR', 'Stored checkpoint exceeds its byte limit.');
      // Still read SQLite; reuse verification only for the exact canonical bytes
      // and all receipt fields of a commit completed by this store instance.
      const matches = (receipt) => receipt &&
        row.project_id === receipt.projectId && row.session_id === receipt.sessionId &&
        row.project_uuid === receipt.projectUuid && row.epoch === receipt.epoch &&
        row.revision === receipt.revision && row.checksum === receipt.checksum &&
        row.checkpoint_json === receipt.json;
      const sameReceipt = matches(lastCheckpoint) || matches(priorCheckpoint);
      const result = { scope, epoch: row.epoch, revision: row.revision, checksum: row.checksum };
      // A receipt's bytes are this store's own canonical JSON, so they parse.
      // Commit and receipt lookups read only the revision and epoch; parsing a
      // large Scene's checkpoint there cost about 10 ms per edit (#1143).
      if (sameReceipt) return withCheckpoint(result, row.checkpoint_json);
      const checkpoint = JSON.parse(row.checkpoint_json);
      if (canonical(checkpoint, maxCheckpointBytes) !== row.checkpoint_json ||
          checkpointChecksum(scope, row.epoch, row.revision, row.checkpoint_json) !== row.checksum)
        refuse('INTEGRITY_ERROR', 'Stored checkpoint checksum validation failed.');
      return { ...result, checkpoint };
    } catch (error) {
      if (error instanceof DurableSessionStoreError && error.code === 'INTEGRITY_ERROR') throw error;
      throw new DurableSessionStoreError('INTEGRITY_ERROR', 'Stored checkpoint is malformed.', error);
    }
  }

  function operationRow(scope, epoch, operationId) {
    return db.prepare(`SELECT project_id, session_id, project_uuid, epoch, operation_id, user_id,
      fingerprint, base_revision, revision, checkpoint_checksum, checksum,
      length(CAST(result_json AS BLOB)) AS bytes,
      CASE WHEN length(CAST(result_json AS BLOB)) <= ? THEN result_json END AS result_json
      FROM operation_results WHERE ${SCOPE_COLUMNS} AND epoch = ? AND operation_id = ?`).get(
      maxResultBytes, ...scopeArgs(scope), epoch, operationId);
  }

  function forgetOperations(scope, revision) {
    const until = revision - maxOperations;
    if (until > 0) db.prepare(`DELETE FROM operation_results WHERE ${SCOPE_COLUMNS} AND revision <= ?`).run(...scopeArgs(scope), until);
    return Math.max(0, until);
  }

  function decodeOperation(row) {
    if (!row) return null;
    try {
      const scope = scopeOf({ projectId: row.project_id, sessionId: row.session_id, projectUuid: row.project_uuid });
      identity(row.epoch, 'stored epoch'); identity(row.operation_id, 'stored operation');
      identity(row.user_id, 'stored user'); identity(row.fingerprint, 'stored fingerprint', 32768);
      integer(row.base_revision, 'stored base revision'); integer(row.revision, 'stored revision', 1);
      if (row.revision !== row.base_revision + 1 || !/^[a-f0-9]{64}$/u.test(row.checkpoint_checksum) ||
          typeof row.result_json !== 'string' || row.bytes > maxResultBytes)
        refuse('INTEGRITY_ERROR', 'Stored operation identity is malformed.');
      const result = JSON.parse(row.result_json);
      if (canonical(result, maxResultBytes) !== row.result_json || operationChecksum(row) !== row.checksum)
        refuse('INTEGRITY_ERROR', 'Stored operation checksum validation failed.');
      return { scope, epoch: row.epoch, operationId: row.operation_id, userId: row.user_id,
        fingerprint: row.fingerprint, baseRevision: row.base_revision, revision: row.revision,
        result, checkpointChecksum: row.checkpoint_checksum };
    } catch (error) {
      if (error instanceof DurableSessionStoreError && error.code === 'INTEGRITY_ERROR') throw error;
      throw new DurableSessionStoreError('INTEGRITY_ERROR', 'Stored operation is malformed.', error);
    }
  }

  function storageCall(action) {
    ready();
    try { return action(); }
    catch (error) {
      if (error instanceof DurableSessionStoreError) throw error;
      throw new DurableSessionStoreError('STORAGE_ERROR', 'The durable database operation failed.', error);
    }
  }

  function rollback() {
    try { db.exec('ROLLBACK;'); }
    catch (error) {
      // SQLite may have already rolled back on space exhaustion. Otherwise,
      // do not reuse an authoritative connection with an uncertain result.
      if (!String(error.message).includes('no transaction is active')) {
        try { db.close(); } finally { closed = true; }
      }
    }
  }

  const store = {
    load(scope) {
      return storageCall(() => decodeCheckpoint(checkpointRow(scopeOf(scope))));
    },
    loadAll() {
      return storageCall(() => {
        const scopes = db.prepare('SELECT project_id, session_id, project_uuid FROM session_checkpoints ORDER BY project_id, session_id LIMIT ?').all(maxSessions + 1);
        if (scopes.length > maxSessions) refuse('INTEGRITY_ERROR', 'Stored sessions exceed their configured limit.');
        return scopes.map(row => decodeCheckpoint(checkpointRow({ projectId: row.project_id,
          sessionId: row.session_id, projectUuid: row.project_uuid })));
      });
    },
    // A development-only offline cut must not read unrelated Projects' bytes.
    loadProject(projectId) {
      return storageCall(() => {
        identity(projectId, "project ID");
        const scopes = db.prepare('SELECT project_id, session_id, project_uuid FROM session_checkpoints WHERE project_id = ? ORDER BY session_id LIMIT ?').all(projectId,maxSessions + 1);
        if (scopes.length > maxSessions) refuse('INTEGRITY_ERROR', 'Stored sessions exceed their configured limit.');
        return scopes.map(row => decodeCheckpoint(checkpointRow({projectId:row.project_id,
          sessionId:row.session_id, projectUuid:row.project_uuid})));
      });
    },
    // Startup only: retire the exact previously loaded epochs as a group.
    // No caller-supplied checkpoint replaces the verified saved bytes.
    rotateRestoredEpochs(entries, retainedEntries = []) {
      return storageCall(() => {
        if (!Array.isArray(entries) || !Array.isArray(retainedEntries) ||
            entries.length + retainedEntries.length > maxSessions)
          refuse('INVALID_INPUT', 'Invalid restored epoch set.');
        const replacements = [...entries.map(entry => ({ entry, rotate: true })),
          ...retainedEntries.map(entry => ({ entry, rotate: false }))].map(({ entry, rotate }) => {
          const scope = scopeOf(entry?.scope);
          const previousEpoch = identity(entry.previousEpoch, 'previous epoch');
          const epoch = rotate ? identity(entry.epoch, 'new epoch') : undefined;
          const revision = integer(entry.revision, 'restored revision');
          const previousChecksum = entry.previousChecksum;
          if (typeof previousChecksum !== 'string' || !/^[a-f0-9]{64}$/u.test(previousChecksum) ||
              epoch === previousEpoch)
            refuse('INVALID_INPUT', 'An exact previous receipt and a different epoch are required.');
          return { scope, previousEpoch, previousChecksum, revision, epoch, rotate };
        });
        const uniqueScopes = new Set(replacements.map(({scope}) => JSON.stringify(scopeArgs(scope))));
        if (uniqueScopes.size !== replacements.length)
          refuse('SCOPE_CONFLICT', 'A restored Session appears more than once.');

        db.exec('BEGIN IMMEDIATE;');
        try {
          if (db.prepare('SELECT count(*) AS count FROM session_checkpoints').get().count !== replacements.length)
            refuse('SCOPE_CONFLICT', 'The restored Session set changed before epoch rotation.');
          const update = db.prepare(`UPDATE session_checkpoints SET epoch = ?, checksum = ? WHERE ${SCOPE_COLUMNS}`);
          for (const {scope, previousEpoch, previousChecksum, revision, epoch, rotate} of replacements) {
            const row = checkpointRow(scope);
            const current = decodeCheckpoint(row);
            if (!current) refuse('SCOPE_CONFLICT', 'A restored Session is no longer retained.');
            if (current.revision !== revision || current.checksum !== previousChecksum)
              refuse('REVISION_CONFLICT', 'A restored checkpoint changed before epoch rotation.');
            if (current.epoch !== previousEpoch)
              refuse('EPOCH_CONFLICT', 'A restored Session epoch changed before rotation.');
            if (!rotate) continue;
            update.run(epoch, checkpointChecksum(scope, epoch, revision, row.checkpoint_json), ...scopeArgs(scope));
            forgetOperations(scope, revision);
          }
          db.exec('COMMIT;');
        } catch (error) {
          rollback();
          throw error;
        }
        lastCheckpoint = priorCheckpoint = undefined;
      });
    },
    // Read-only admission check for a scope's FIRST checkpoint, so callers can
    // refuse a new Session before mutating any in-memory authority state.
    hasCapacityFor(input) {
      return storageCall(() => {
        const scope = scopeOf(input);
        if (checkpointRow(scope)) return true;
        return db.prepare('SELECT count(*) AS count FROM session_checkpoints').get().count < maxSessions;
      });
    },
    findOperation(input) {
      return storageCall(() => {
        const scope = scopeOf(input.scope);
        const epoch = identity(input.epoch, 'epoch');
        const operationId = identity(input.operationId, 'operation ID');
        const userId = identity(input.userId, 'user ID');
        const fingerprint = identity(input.fingerprint, 'operation fingerprint', 32768);
        const row = operationRow(scope, epoch, operationId);
        // A live runtime already owns the exact admitted checkpoint. On a
        // miss the subsequent commit validates it, so skip another full read.
        if (!row && input.skipCheckpointOnMiss === true) return null;
        const checkpoint = decodeCheckpoint(checkpointRow(scope));
        const result = decodeOperation(row);
        if (result && (!checkpoint || result.revision > checkpoint.revision))
          refuse('INTEGRITY_ERROR', 'Stored operation is ahead of its checkpoint.');
        if (result && (result.userId !== userId || result.fingerprint !== fingerprint))
          refuse('OPERATION_CONFLICT', 'The operation identity has a different durable outcome.');
        return result;
      });
    },
    commit(input) {
      return storageCall(() => {
        const scope = scopeOf(input.scope);
        const epoch = identity(input.epoch, 'epoch');
        const baseRevision = integer(input.baseRevision, 'base revision');
        const revision = integer(input.revision, 'revision');
        const checkpointJson = canonical(input.checkpoint, maxCheckpointBytes);
        const checksum = checkpointChecksum(scope, epoch, revision, checkpointJson);
        // One operation, or several consecutive ones saved with the checkpoint
        // that first contains them all (a realtime batch, #1143). Each keeps
        // its own revision; together they advance the checkpoint by their count.
        if (input.operation != null && input.operations !== undefined)
          refuse('REVISION_CONFLICT', 'Give one operation or a list of operations, not both.');
        const operations = input.operations ?? (input.operation == null ? [] : [input.operation]);
        if (!Array.isArray(operations) || (input.operations !== undefined && operations.length === 0))
          refuse('REVISION_CONFLICT', 'An operation list must hold at least one operation.');
        if (operations.length > 0 && revision !== baseRevision + operations.length)
          refuse('REVISION_CONFLICT', 'Operations must each advance exactly one revision.');
        const nextOperations = operations.map((operation, index) => {
          const row = { project_id: scope.projectId, session_id: scope.sessionId, project_uuid: scope.projectUuid,
            epoch, operation_id: identity(operation?.operationId, 'operation ID'),
            user_id: identity(operation.userId, 'user ID'),
            fingerprint: identity(operation.fingerprint, 'operation fingerprint', 32768),
            base_revision: baseRevision + index, revision: baseRevision + index + 1,
            result_json: canonical(operation.result, maxResultBytes), checkpoint_checksum: checksum };
          row.checksum = operationChecksum(row);
          return row;
        });
        if (new Set(nextOperations.map(row => row.operation_id)).size !== nextOperations.length)
          refuse('OPERATION_CONFLICT', 'An operation identity appears twice in one commit.');
        const nextOperation = nextOperations.length === 1 ? nextOperations[0] : null;
        let transaction = false;
        try {
          db.exec('BEGIN IMMEDIATE;');
          transaction = true;
          const current = decodeCheckpoint(checkpointRow(scope));
          // An exact retry of one recorded operation is a replay. Within a
          // list, any recorded identity is a conflict: nothing is written.
          if (nextOperations.length > 1 &&
              nextOperations.some(row => operationRow(scope, epoch, row.operation_id)))
            refuse('OPERATION_CONFLICT', 'An operation in this commit is already recorded.');
          const prior = nextOperation && operationRow(scope, epoch, nextOperation.operation_id);
          if (prior) {
            decodeOperation(prior);
            if (prior.checksum !== nextOperation.checksum)
              refuse('OPERATION_CONFLICT', 'The operation identity has a different durable outcome.');
            db.exec('COMMIT;'); transaction = false;
            return { ...current, replayed: true, operationRevision: prior.revision };
          }
          if (current ? current.revision !== baseRevision : baseRevision !== 0)
            refuse('REVISION_CONFLICT', 'The durable revision changed before this checkpoint.');
          if (current && current.epoch !== epoch) {
            if (nextOperations.length || revision !== baseRevision || input.previousEpoch !== current.epoch)
              refuse('EPOCH_CONFLICT', 'Durable epoch rotation requires the exact previous epoch and an unchanged revision.');
          } else if (input.previousEpoch !== undefined) {
            refuse('EPOCH_CONFLICT', 'The requested durable epoch rotation does not match the current epoch.');
          }
          if (!nextOperations.length && (current ? revision !== baseRevision : revision !== 0 && revision !== 1))
            refuse('REVISION_CONFLICT', 'A checkpoint must retain its revision, except for the first seed.');
          // An expected quota refusal, NOT an unknown storage outcome: the
          // transaction is rolled back below and nothing was written.
          if (!current && db.prepare('SELECT count(*) AS count FROM session_checkpoints').get().count >= maxSessions)
            refuse('CAPACITY_EXCEEDED', 'The durable session limit has been reached.');
          db.prepare(`INSERT INTO session_checkpoints VALUES (?, ?, ?, ?, ?, ?, ?)
            ON CONFLICT(project_id, session_id, project_uuid) DO UPDATE SET
            epoch=excluded.epoch, revision=excluded.revision,
            checkpoint_json=excluded.checkpoint_json, checksum=excluded.checksum`).run(
            ...scopeArgs(scope), epoch, revision, checkpointJson, checksum);
          const insertOperation = db.prepare('INSERT INTO operation_results VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)');
          for (const row of nextOperations) insertOperation.run(
            ...scopeArgs(scope), epoch, row.operation_id, row.user_id,
            row.fingerprint, row.base_revision, row.revision, row.result_json, checksum, row.checksum);
          const scopeKey = JSON.stringify(scopeArgs(scope));
          const memory = { until: 0, since: 0, ...forgotten.get(scopeKey) };
          memory.since += nextOperations.length;
          if (memory.since >= forgetEvery) Object.assign(memory, { until: forgetOperations(scope, revision), since: 0 });
          db.exec('COMMIT;'); transaction = false;
          forgotten.set(scopeKey, memory);
          // Up to two receipts, bounded together to one checkpoint's byte limit.
          // A Scene near the Editor limits writes a checkpoint of 1 MiB or more on
          // every confirmed edit; re-validating the stored copy doubled that cost
          // and blocked the event loop for every Editor in the Session (#1143).
          // Keep the latest other scope if it fits, not two copies of one scope.
          const bytes = Buffer.byteLength(checkpointJson);
          const sameScope = (receipt) => receipt &&
            scope.projectId === receipt.projectId && scope.sessionId === receipt.sessionId &&
            scope.projectUuid === receipt.projectUuid;
          const other = sameScope(lastCheckpoint) ? priorCheckpoint : lastCheckpoint;
          priorCheckpoint = other && bytes + other.bytes <= maxCheckpointBytes ? other : undefined;
          lastCheckpoint = bytes <= maxCheckpointBytes
            ? { ...scope, epoch, revision, checksum, json: checkpointJson, bytes } : undefined;
          return withCheckpoint({ scope, epoch, revision, checksum, replayed: false, forgottenRevision: memory.until }, checkpointJson);
        } catch (error) {
          if (transaction) rollback();
          throw error;
        }
      });
    },
    close() {
      if (closed) return;
      try { db.close(); closed = true; lastCheckpoint = priorCheckpoint = undefined; }
      catch (error) { throw new DurableSessionStoreError('STORAGE_ERROR', 'Unable to close the durable database.', error); }
    },
  };
  // Validate every checkpoint and journal before making restored state available.
  // A corrupt outcome must not silently become an uncommitted operation. Older
  // ones than the store remembers are never asked for.
  try {
    for (const { scope, revision } of store.loadAll()) {
      const rows = db.prepare(`SELECT epoch, operation_id FROM operation_results
        WHERE ${SCOPE_COLUMNS} AND revision > ?`).iterate(...scopeArgs(scope), revision - maxOperations);
      for (const row of rows) decodeOperation(operationRow(scope, row.epoch, row.operation_id));
    }
    if (db.prepare('PRAGMA foreign_key_check').get())
      refuse('INTEGRITY_ERROR', 'Durable operation results have no matching checkpoint.');
    if (db.prepare(`SELECT 1 FROM operation_results AS operation
      JOIN session_checkpoints AS checkpoint USING(project_id, session_id, project_uuid)
      WHERE operation.revision > checkpoint.revision LIMIT 1`).get())
      refuse('INTEGRITY_ERROR', 'A durable operation is newer than its checkpoint.');
  } catch (error) {
    store.close();
    throw error;
  }
  return store;
}
