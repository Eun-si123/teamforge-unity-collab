import { randomUUID } from "node:crypto";
import { constants } from "node:fs";
import {
  chmod,
  link,
  lstat,
  open,
  rename,
  rm,
  writeFile,
} from "node:fs/promises";
import path from "node:path";
import {
  MANIFEST_SCHEMA_VERSION,
  PRODUCT_VERSION,
  REALTIME_PROTOCOL_VERSION,
  SHA256_PATTERN,
  TRANSFER_PROTOCOL_VERSION,
  UUID_PATTERN,
} from "./constants.mjs";
import { sha256 } from "./hash.mjs";
import { fail, TeamForgePeerError } from "./errors.mjs";
import { withProcessBoundLock } from "./process-bound-lock.mjs";
import { replaceBundledWindowsReviewedSource } from "./windows-private-storage-bundle.mjs";

export const UNITY_DESCRIPTOR_RELATIVE_PATH = "ProjectSettings/TeamForgeProject.json";
const MAXIMUM_DESCRIPTOR_BYTES = 65_536;
const DESCRIPTOR_FIELDS = new Set([
  "schemaVersion",
  "projectUuid",
  "baselineRevision",
  "manifestHash",
  "descriptorHash",
  "unityVersion",
  "teamForgePackageVersion",
  "realtimeProtocolVersion",
  "transferProtocolVersion",
  "manifestSchemaVersion",
]);

function canonicalUuid(value) {
  return typeof value === "string" && UUID_PATTERN.test(value) && value === value.toLowerCase();
}

function validVersion(value) {
  return typeof value === "string" && value.length > 0 && value.length <= 64 &&
    !/[\u0000-\u001f\u007f]/u.test(value);
}

export function validateUnityProjectDescriptor(descriptor, {
  expectedProjectUuid = undefined,
  expectedUnityVersion = undefined,
} = {}) {
  if (!descriptor || typeof descriptor !== "object" || Array.isArray(descriptor) ||
      Object.getPrototypeOf(descriptor) !== Object.prototype) {
    fail("invalid_unity_descriptor", "Unity Project descriptor must be a JSON object.");
  }
  const keys = Object.keys(descriptor);
  if (keys.some((key) => !DESCRIPTOR_FIELDS.has(key)) || keys.length !== DESCRIPTOR_FIELDS.size) {
    fail(
      "invalid_unity_descriptor",
      "Unity Project descriptor contains missing, unknown, or potentially secret-bearing fields.",
    );
  }
  if (descriptor.schemaVersion !== 1 || !canonicalUuid(descriptor.projectUuid) ||
      !Number.isSafeInteger(descriptor.baselineRevision) || descriptor.baselineRevision < 0 ||
      !validVersion(descriptor.unityVersion) || descriptor.teamForgePackageVersion !== PRODUCT_VERSION ||
      descriptor.realtimeProtocolVersion !== REALTIME_PROTOCOL_VERSION ||
      descriptor.transferProtocolVersion !== TRANSFER_PROTOCOL_VERSION ||
      descriptor.manifestSchemaVersion !== MANIFEST_SCHEMA_VERSION) {
    fail("invalid_unity_descriptor", "Unity Project descriptor metadata is invalid or incompatible.");
  }
  if (descriptor.baselineRevision === 0) {
    if (descriptor.manifestHash !== "" || descriptor.descriptorHash !== "") {
      fail("invalid_unity_descriptor", "An unpublished Unity Project descriptor cannot contain Baseline hashes.");
    }
  } else if (!SHA256_PATTERN.test(descriptor.manifestHash ?? "") ||
      !SHA256_PATTERN.test(descriptor.descriptorHash ?? "")) {
    fail("invalid_unity_descriptor", "A published Unity Project descriptor requires valid Baseline hashes.");
  }
  if (expectedProjectUuid && descriptor.projectUuid !== expectedProjectUuid.toLowerCase()) {
    fail("project_uuid_conflict", "Unity Project descriptor UUID conflicts with the managed Project identity.");
  }
  if (expectedUnityVersion && descriptor.unityVersion !== expectedUnityVersion) {
    fail("unity_version_mismatch", "Unity Project descriptor version differs from ProjectVersion.txt.");
  }
  return descriptor;
}

export function unityProjectDescriptorFromBaseline(descriptor) {
  return validateUnityProjectDescriptor({
    schemaVersion: 1,
    projectUuid: descriptor.projectUuid,
    baselineRevision: descriptor.baselineRevision,
    manifestHash: descriptor.manifestHash,
    descriptorHash: descriptor.descriptorHash,
    unityVersion: descriptor.unityVersion,
    teamForgePackageVersion: descriptor.teamForgePackageVersion,
    realtimeProtocolVersion: descriptor.realtimeProtocolVersion,
    transferProtocolVersion: descriptor.transferProtocolVersion,
    manifestSchemaVersion: descriptor.manifestSchemaVersion,
  });
}

function descriptorPath(projectRoot, explicitPath = undefined) {
  const root = path.resolve(projectRoot);
  const destination = explicitPath
    ? path.resolve(explicitPath)
    : path.join(root, ...UNITY_DESCRIPTOR_RELATIVE_PATH.split("/"));
  const relative = path.relative(root, destination);
  if (relative !== UNITY_DESCRIPTOR_RELATIVE_PATH.replaceAll("/", path.sep)) {
    fail(
      "invalid_unity_descriptor_path",
      `Unity descriptor must be exactly ${UNITY_DESCRIPTOR_RELATIVE_PATH} inside the source Project.`,
    );
  }
  return destination;
}

async function readRegularBounded(destination) {
  let information;
  try {
    information = await lstat(destination, { bigint: true });
  } catch (error) {
    if (error.code === "ENOENT") return null;
    fail("invalid_unity_descriptor_file", "Could not inspect Unity Project descriptor.");
  }
  if (!information.isFile() || information.isSymbolicLink() ||
      information.size <= 0n || information.size > BigInt(MAXIMUM_DESCRIPTOR_BYTES)) {
    fail("invalid_unity_descriptor_file", "Unity Project descriptor must be a bounded regular file, not a link.");
  }
  // Pin the opened file rather than reading the path again after lstat().
  // A one-byte read margin detects growth without ever allocating an
  // unbounded buffer. POSIX O_NOFOLLOW also rejects a final symlink swap.
  let handle;
  try {
    const flags = constants.O_RDONLY | (process.platform === "win32" ? 0 :
      ((constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0)));
    handle = await open(destination, flags);
    const opened = await handle.stat({ bigint: true });
    if (!opened.isFile() || opened.size !== information.size ||
        opened.dev !== information.dev || opened.ino !== information.ino) {
      fail("invalid_unity_descriptor_file", "Unity Project descriptor changed before it could be read.");
    }
    const buffer = Buffer.allocUnsafe(Number(opened.size) + 1);
    let length = 0;
    while (length < buffer.length) {
      const { bytesRead } = await handle.read(buffer, length, buffer.length - length, length);
      if (bytesRead === 0) break;
      length += bytesRead;
    }
    if (BigInt(length) !== opened.size) {
      fail("unity_descriptor_changed", "Unity Project descriptor size changed while being read.");
    }
    const [after, current] = await Promise.all([
      handle.stat({ bigint: true }),
      lstat(destination, { bigint: true }),
    ]);
    if (!after.isFile() || after.size !== opened.size ||
        after.dev !== opened.dev || after.ino !== opened.ino ||
        after.mtimeNs !== opened.mtimeNs || after.ctimeNs !== opened.ctimeNs ||
        !current.isFile() || current.isSymbolicLink() ||
        current.dev !== opened.dev || current.ino !== opened.ino ||
        current.size !== opened.size) {
      fail("invalid_unity_descriptor_file", "Unity Project descriptor changed while being read.");
    }
    return buffer.subarray(0, length);
  } catch (error) {
    if (error instanceof TeamForgePeerError) throw error;
    fail("invalid_unity_descriptor_file", "Could not safely read Unity Project descriptor.");
  } finally {
    await handle?.close();
  }
}

export async function readUnityProjectDescriptor(projectRoot, {
  explicitPath = undefined,
  expectedProjectUuid = undefined,
  expectedUnityVersion = undefined,
  required = false,
} = {}) {
  const destination = descriptorPath(projectRoot, explicitPath);
  const bytes = await readRegularBounded(destination);
  if (!bytes) {
    if (required) {
      fail("unity_descriptor_missing", `Unity Project descriptor is missing at ${UNITY_DESCRIPTOR_RELATIVE_PATH}.`);
    }
    return { descriptor: null, destination, digest: null };
  }
  let parsed;
  try {
    parsed = JSON.parse(bytes.toString("utf8"));
  } catch (error) {
    fail(
      "invalid_unity_descriptor",
      error instanceof SyntaxError
        ? "Unity Project descriptor is not valid JSON."
        : `Unity Project descriptor is not valid JSON: ${error.message}`,
    );
  }
  return {
    descriptor: validateUnityProjectDescriptor(parsed, { expectedProjectUuid, expectedUnityVersion }),
    destination,
    digest: sha256(bytes),
  };
}

export async function assertUnityProjectDescriptorUnchanged({
  projectRoot,
  explicitPath = undefined,
  expectedDigest,
}) {
  const destination = descriptorPath(projectRoot, explicitPath);
  const bytes = await readRegularBounded(destination);
  const actualDigest = bytes ? sha256(bytes) : null;
  if (actualDigest !== expectedDigest) {
    fail("unity_descriptor_changed", "Unity Project descriptor changed during publication; Publish was not sent.");
  }
  return true;
}

async function createNewFromTemporary(temporary, destination) {
  try {
    await link(temporary, destination);
  } catch (error) {
    if (error.code === "EEXIST") {
      fail("unity_descriptor_changed", "Unity Project descriptor appeared while publication was in progress.");
    }
    throw error;
  }
}

export async function writeUnityProjectDescriptor({
  projectRoot,
  baselineDescriptor,
  explicitPath = undefined,
  expectedDigest = undefined,
}) {
  const destination = descriptorPath(projectRoot, explicitPath);
  const descriptor = unityProjectDescriptorFromBaseline(baselineDescriptor);
  const bytes = Buffer.from(`${JSON.stringify(descriptor, null, 2)}\n`, "utf8");
  const lockPath = `${destination}.lock`;
  return withProcessBoundLock(lockPath, async () => {
    const current = await readRegularBounded(destination);
    const currentDigest = current ? sha256(current) : null;
    if (expectedDigest !== undefined && currentDigest !== expectedDigest) {
      fail("unity_descriptor_changed", "Unity Project descriptor changed during publication; it was not overwritten.");
    }
    const temporary = `${destination}.${randomUUID()}.tmp`;
    try {
      await writeFile(temporary, bytes, { flag: "wx", mode: 0o644, flush: true });
      await chmod(temporary, 0o644).catch(() => {});
      if (current === null) {
        await createNewFromTemporary(temporary, destination);
      } else {
        await rename(temporary, destination);
      }
    } finally {
      await rm(temporary, { force: true });
    }
    const verified = await readUnityProjectDescriptor(projectRoot, {
      explicitPath: destination,
      expectedProjectUuid: descriptor.projectUuid,
      expectedUnityVersion: descriptor.unityVersion,
      required: true,
    });
    if (verified.descriptor.baselineRevision !== descriptor.baselineRevision ||
        verified.descriptor.manifestHash !== descriptor.manifestHash ||
        verified.descriptor.descriptorHash !== descriptor.descriptorHash) {
      fail("unity_descriptor_write_failed", "Unity Project descriptor did not verify after its atomic update.");
    }
    return { descriptor, destination, digest: verified.digest };
  }, { busyCode: "unity_descriptor_busy", busyMessage: "Another Unity descriptor update is already in progress." });
}

// Internal Windows owner-local successor path. Keep the existing descriptor
// CAS mutex and exact digest, and do not rewrite an already-selected B during
// reconciliation. The fixed native operation must confirm the actual bytes.
export async function replaceWindowsReviewedUnityProjectDescriptor({projectRoot,baselineDescriptor,explicitPath,expectedDigest,windowsRuntime,beforeReplace}){
  if(process.platform!=="win32"||!windowsRuntime||typeof beforeReplace!=="function"||!SHA256_PATTERN.test(expectedDigest??""))
    fail("private_successor_unavailable","Verified Windows descriptor replacement is required.");
  const destination=descriptorPath(projectRoot,explicitPath);
  const descriptor=unityProjectDescriptorFromBaseline(baselineDescriptor);
  const bytes=Buffer.from(`${JSON.stringify(descriptor,null,2)}\n`,"utf8");
  return withProcessBoundLock(`${destination}.lock`,async()=>{
    const current=await readUnityProjectDescriptor(projectRoot,{explicitPath:destination,expectedProjectUuid:descriptor.projectUuid,
      expectedUnityVersion:descriptor.unityVersion,required:true});
    if(current.digest!==expectedDigest)fail("unity_descriptor_changed","Unity Project descriptor changed during publication.");
    const alreadySelected=current.descriptor.baselineRevision===descriptor.baselineRevision&&
      current.descriptor.descriptorHash===descriptor.descriptorHash&&current.descriptor.manifestHash===descriptor.manifestHash;
    const operation={...windowsRuntime,sourceRoot:path.resolve(projectRoot),oldSha256:expectedDigest,data:bytes};
    // Keep this source CAS lock through the authoritative pointer decision.
    // A normal cooperating descriptor writer cannot change the reviewed A
    // between native eligibility and actual replacement.
    if(!alreadySelected)await replaceBundledWindowsReviewedSource({...operation,validateOnly:true});
    await beforeReplace();
    if(!alreadySelected){
      const digest=await replaceBundledWindowsReviewedSource(operation);
      if(digest!==sha256(bytes))fail("unity_descriptor_write_failed","The reviewed Windows descriptor was not confirmed.");
    }
    const verified=await readUnityProjectDescriptor(projectRoot,{explicitPath:destination,expectedProjectUuid:descriptor.projectUuid,
      expectedUnityVersion:descriptor.unityVersion,required:true});
    if(verified.descriptor.baselineRevision!==descriptor.baselineRevision||
       verified.descriptor.descriptorHash!==descriptor.descriptorHash||verified.descriptor.manifestHash!==descriptor.manifestHash||
       verified.digest!==(alreadySelected?expectedDigest:sha256(bytes)))fail("unity_descriptor_write_failed","Reviewed Windows descriptor did not verify.");
    return {descriptor,destination,digest:verified.digest};
  },{busyCode:"unity_descriptor_busy",busyMessage:"Another Unity descriptor update is already in progress."});
}
