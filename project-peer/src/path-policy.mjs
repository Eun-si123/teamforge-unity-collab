import { lstat, open, readFile, readdir, realpath } from "node:fs/promises";
import { constants } from "node:fs";
import { isUtf8 } from "node:buffer";
import { StringDecoder } from "node:string_decoder";
import path from "node:path";
import { isDeepStrictEqual } from "node:util";
import { fail } from "./errors.mjs";
import { isPathInsideOrEqual as isInside } from "./filesystem-safety.mjs";

const CONTROL_CHARACTERS = /[\u0000-\u001f\u007f]/;
const WINDOWS_ABSOLUTE = /^(?:[a-zA-Z]:[\\/]|\\\\|\/\/)/;
const WINDOWS_DRIVE_PREFIX = /^[a-zA-Z]:/;
const URI_SCHEME = /^[a-zA-Z][a-zA-Z0-9+.-]*:/;
const WINDOWS_INVALID_SEGMENT_CHARACTERS = /[<>:"|?*]/u;
const WINDOWS_RESERVED_DEVICE = /^(?:con|prn|aux|nul|conin\$|conout\$|com[1-9]|lpt[1-9])(?:\.|$)/iu;
const EXCLUDED_DIRECTORY_NAMES = new Set([
  "library", "temp", "logs", "obj", "usersettings", ".git", ".vs", ".idea",
  ".vscode", "build", "builds", "crash", "crashes", "memorycaptures",
  "recordings", "artifacts", "node_modules", ".secrets", "secrets",
]);
// An imported Unity Asset folder can legitimately be named Library, Build,
// Temp, etc. Only exempt these ambiguous names under Assets or in a package
// when Unity's regular sibling folder .meta exists. Security-sensitive directories such
// as .git, node_modules, and .secrets NEVER receive this exemption.
const UNITY_META_ASSET_DIRECTORY_NAMES = new Set([
  "library", "temp", "logs", "obj", "usersettings", "build", "builds",
  "crash", "crashes", "memorycaptures", "recordings", "artifacts",
]);
const EXCLUDED_FILE_NAMES = new Set([
  ".ds_store", "thumbs.db", "desktop.ini", "teamforgeproject.json", "teamforgeproject.json.lock",
]);
const EXCLUDED_FILE_PATTERNS = [
  /^\.env(?:\..*)?$/i,
  /^~\$/,
  /(?:^|\.)tmp$/i,
  /(?:^|\.)temp$/i,
  /\.dmp$/i,
  /\.crash$/i,
  /\.stackdump$/i,
  /\.pfx$/i,
  /\.p12$/i,
  /\.pem$/i,
  /\.key$/i,
  /\.token$/i,
  /^credentials(?:\..*)?$/i,
  /^(?:teamforge-)?owner-key(?:\..*)?\.json$/i,
  /(?:^|[-_.])(?:bearer|auth|transfer|server)[-_]?(?:token|secret)(?:[-_.]|$)/i,
];
const MAXIMUM_OMITTED_PATHS = 20;
const SCRIPT_EXTENSIONS = new Set([
  ".cs", ".js", ".mjs", ".cjs", ".ts", ".py", ".sh", ".bash", ".ps1",
  ".bat", ".cmd", ".exe", ".dll", ".so", ".dylib", ".asmdef", ".asmref", ".rsp",
]);

async function requireRegularFile(filePath, code, label) {
  const info = await lstat(filePath).catch((error) => {
    if (error.code === "ENOENT") {
      fail(code, `${label} is required and was not found.`);
    }
    throw error;
  });
  if (!info.isFile() || info.isSymbolicLink()) {
    fail(code, `${label} must be a regular file and cannot be a symbolic link or junction.`);
  }
  return info;
}

export function packageMetadataBomMessage(label) {
  return label + " starts with a UTF-8 byte order mark (BOM). Save it as UTF-8 without BOM and retry.";
}

function parsePackageObject(bytes, code, label) {
  const source = bytes.toString("utf8");
  const bom = source.startsWith("\uFEFF");
  let value;
  try {
    value = JSON.parse(bom ? source.slice(1) : source);
  } catch {
    fail(code, label + " is not valid JSON.");
  }
  const isObject = value !== null && typeof value === "object" && !Array.isArray(value);
  // Diagnose the encoding only when removing a single BOM would suffice.
  // Never repair, rewrite or admit the source on the user's behalf.
  if (bom) {
    if (!isObject || !isUtf8(bytes)) fail(code, label + " is not valid JSON.");
    fail(code, packageMetadataBomMessage(label), { reason: "utf8_bom" });
  }
  if (!isObject) {
    fail(code, label + " must contain a JSON object.");
  }
  return value;
}

async function requireJsonObject(filePath, code, label) {
  let bytes;
  try {
    bytes = await readFile(filePath);
  } catch (error) {
    fail(code, label + " is not valid JSON: " + error.message);
  }
  return parsePackageObject(bytes, code, label);
}

async function assertContainedRealPath(absoluteRoot, canonicalRoot, candidate, label) {
  const resolved = path.resolve(candidate);
  if (!isInside(absoluteRoot, resolved) || resolved === absoluteRoot) {
    fail("external_local_package", `${label} resolves outside the project root and cannot be transferred.`);
  }
  const relative = path.relative(absoluteRoot, resolved);
  let current = absoluteRoot;
  for (const segment of relative.split(path.sep)) {
    current = path.join(current, segment);
    const info = await lstat(current).catch((error) => {
      if (error.code === "ENOENT") {
        fail("invalid_embedded_package", `${label} does not exist inside the project root.`);
      }
      throw error;
    });
    if (info.isSymbolicLink()) {
      fail("symlink_rejected", `${label} traverses a symbolic link or junction: ${current}`);
    }
  }
  const canonicalCandidate = await realpath(resolved);
  if (!isInside(canonicalRoot, canonicalCandidate) || canonicalCandidate === canonicalRoot) {
    fail("external_local_package", `${label} resolves outside the canonical project root.`);
  }
  return resolved;
}

function validatePortableSegment(segment, value) {
  if (WINDOWS_INVALID_SEGMENT_CHARACTERS.test(segment)) {
    fail("non_portable_path", `Project path contains a Windows-invalid character: ${value}`);
  }
  if (/[. ]$/u.test(segment)) {
    fail("non_portable_path", `Project path segments cannot end in a dot or space: ${value}`);
  }
  if (WINDOWS_RESERVED_DEVICE.test(segment)) {
    fail("windows_reserved_path", `Project path uses a reserved Windows device name: ${value}`);
  }
}

export function normalizeRelativePath(value) {
  if (typeof value !== "string" || value.length === 0) {
    fail("invalid_path", "Project path must be a non-empty string.");
  }
  if (CONTROL_CHARACTERS.test(value)) {
    fail("invalid_path_control", "Project path cannot contain control characters.");
  }
  if (path.posix.isAbsolute(value) || path.win32.isAbsolute(value) || WINDOWS_ABSOLUTE.test(value)) {
    fail("absolute_path_rejected", `Absolute project path is not allowed: ${value}`);
  }
  if (value.includes("\\")) {
    fail("backslash_path_rejected", `Project paths must use '/' separators: ${value}`);
  }
  const portable = value;
  if (portable.normalize("NFC") !== portable) {
    fail("non_nfc_path", `Project path must already be Unicode NFC: ${value}`);
  }
  const segments = portable.split("/");
  if (segments.some((segment) => segment.length === 0 || segment === "." || segment === "..")) {
    fail("path_traversal_rejected", `Project path has an unsafe segment: ${value}`);
  }
  for (const segment of segments) {
    validatePortableSegment(segment, value);
  }
  return segments.join("/");
}

function normalizeFilesystemRelativePath(value) {
  return normalizeRelativePath(value.split(path.sep).join("/"));
}

function localPackageReferenceSegments(value) {
  if (typeof value !== "string" || value.length === 0 || CONTROL_CHARACTERS.test(value) ||
      path.posix.isAbsolute(value) || path.win32.isAbsolute(value) ||
      WINDOWS_ABSOLUTE.test(value) || WINDOWS_DRIVE_PREFIX.test(value) || URI_SCHEME.test(value)) {
    fail("external_local_package", "Local package reference must be a portable relative path.");
  }
  const portable = value.replaceAll("\\", "/");
  if (portable.normalize("NFC") !== portable) {
    fail("non_nfc_path", `Local package reference must already be Unicode NFC: ${value}`);
  }
  const segments = portable.split("/");
  if (segments.some((segment) => segment.length === 0)) {
    fail("path_traversal_rejected", `Local package reference has an empty segment: ${value}`);
  }
  for (const segment of segments) {
    if (segment !== "." && segment !== "..") {
      validatePortableSegment(segment, value);
    }
  }
  return segments;
}

function shouldExclude(relativePath, isDirectory, allowLockedRuntimeDependency = false,
  importedAssetDirectories = undefined) {
  const segments = relativePath.split("/");
  if (segments.some((segment, index) =>
    (EXCLUDED_DIRECTORY_NAMES.has(segment.toLowerCase()) &&
      !(allowLockedRuntimeDependency && segment.toLowerCase() === "node_modules") &&
      !importedAssetDirectories?.has(segments.slice(0, index + 1).join("/"))) ||
      /^\.env(?:\..*)?$/iu.test(segment))) {
    return true;
  }
  if (isDirectory) {
    return false;
  }
  const name = segments.at(-1);
  return EXCLUDED_FILE_NAMES.has(name.toLowerCase()) ||
    EXCLUDED_FILE_PATTERNS.some((pattern) => pattern.test(name));
}

// Scan bounded chunks rather than parsing arbitrary-size Unity JSON assets.
// JSON member names may encode ASCII letters as \\uXXXX, so literal-only
// matching must not let a renamed Owner identity escape the transfer guard.
function ownerIdentityMemberPattern(key) {
  const members = Array.from(key, (character) => {
    const hex = character.charCodeAt(0).toString(16).padStart(4, "0")
      .replace(/[a-f]/gu, (letter) => `[${letter}${letter.toUpperCase()}]`);
    return `(?:${character}|\\\\u${hex})`;
  });
  return new RegExp(`"${members.join("")}"\\s*:`, "u");
}

const OWNER_IDENTITY_MEMBER_PATTERNS = Object.freeze({
  privateKey: ownerIdentityMemberPattern("privateKey"),
  publicKey: ownerIdentityMemberPattern("publicKey"),
  keyId: ownerIdentityMemberPattern("keyId"),
});

export function sameSourceIdentity(left, right) {
  return left.isFile() && right.isFile() && left.dev === right.dev &&
    left.ino === right.ino && left.size === right.size && left.mtimeNs === right.mtimeNs &&
    left.ctimeNs === right.ctimeNs && left.mode === right.mode;
}

async function rejectOwnerPrivateKeyContent(absolutePath, relativePath, discovered, signal) {
  if (path.extname(relativePath).toLowerCase() !== ".json") {
    return;
  }
  const markers = {
    privateKey: false,
    publicKey: false,
    keyId: false,
  };
  let tail = "";
  const inspect = (chunk) => {
    // Keep a matched key in the bounded tail even when its permitted \s*
    // separator spans many reads. Compact only this decoded inspection view.
    const source = `${tail}${chunk}`.replace(/\s+/gu, " ");
    markers.privateKey ||= OWNER_IDENTITY_MEMBER_PATTERNS.privateKey.test(source);
    markers.publicKey ||= OWNER_IDENTITY_MEMBER_PATTERNS.publicKey.test(source);
    markers.keyId ||= OWNER_IDENTITY_MEMBER_PATTERNS.keyId.test(source);
    if (markers.privateKey && markers.publicKey && markers.keyId) {
      fail(
        "secret_file_rejected",
        `A JSON file matching the TeamForge Owner identity shape cannot be transferred: ${relativePath}`,
      );
    }
    tail = source.slice(-128);
  };
  let handle;
  try {
    const flags = constants.O_RDONLY | (process.platform === "win32" ? 0 :
      ((constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0)));
    handle = await open(absolutePath, flags);
  } catch {
    fail("source_changed", "Source JSON could not be safely opened during content discovery.");
  }
  let operationFailed = false;
  try {
    const opened = await handle.stat({ bigint: true }).catch(() => {
      fail("source_changed", "Source JSON could not be safely inspected during content discovery.");
    });
    if (!sameSourceIdentity(discovered, opened)) {
      fail("source_changed", "Source JSON changed before content inspection.");
    }
    const size = Number(discovered.size);
    const buffer = Buffer.allocUnsafe(Math.min(65_536, size));
    const decoder = new StringDecoder("utf8");
    let offset = 0;
    while (offset < size) {
      signal?.throwIfAborted();
      const length = Math.min(buffer.length, size - offset);
      const { bytesRead } = await handle.read(buffer, 0, length, offset).catch(() => {
        fail("source_changed", "Source JSON could not be safely read during content discovery.");
      });
      if (bytesRead === 0) fail("source_changed", "Source JSON ended during content inspection.");
      inspect(decoder.write(buffer.subarray(0, bytesRead)));
      offset += bytesRead;
    }
    inspect(decoder.end());
    const after = await handle.stat({ bigint: true }).catch(() => {
      fail("source_changed", "Source JSON could not be safely inspected after content discovery.");
    });
    if (!sameSourceIdentity(discovered, after)) {
      fail("source_changed", "Source JSON changed during content inspection.");
    }
  } catch (error) {
    operationFailed = true;
    throw error;
  } finally {
    try { await handle.close(); }
    catch {
      if (!operationFailed) fail("source_changed", "Source JSON could not be safely closed after content inspection.");
    }
  }
}

function fileKind(relativePath) {
  if (relativePath === "Packages/manifest.json" || relativePath === "Packages/packages-lock.json") {
    return "package";
  }
  if (relativePath.startsWith("Packages/")) {
    return "package";
  }
  if (relativePath.startsWith("ProjectSettings/")) {
    return "projectSettings";
  }
  return "asset";
}

function isScript(relativePath) {
  return SCRIPT_EXTENSIONS.has(path.posix.extname(relativePath).toLowerCase());
}

async function localPackageRoots(projectRoot, manifestPath) {
  let source;
  try {
    source = await readFile(manifestPath);
  } catch (error) {
    if (error.code === "ENOENT") {
      return [];
    }
    throw error;
  }

  const manifest = parsePackageObject(source, "invalid_packages_manifest", "Packages/manifest.json");

  const roots = [];
  for (const [packageName, specification] of Object.entries(manifest.dependencies ?? {})) {
    if (typeof specification !== "string" || !specification.startsWith("file:")) {
      continue;
    }
    let localReference;
    try {
      localReference = decodeURIComponent(specification.slice("file:".length));
    } catch {
      fail("invalid_local_package", `Local package ${packageName} has invalid URL encoding.`);
    }
    if (!localReference || localReference.includes("?") || localReference.includes("#")) {
      fail("invalid_local_package", `Local package ${packageName} has an unsafe file reference.`);
    }
    let referenceSegments;
    try {
      referenceSegments = localPackageReferenceSegments(localReference);
    } catch (error) {
      fail(
        "external_local_package",
        `Local package ${packageName} has an unsafe or traversing file reference and cannot be transferred.`,
        { packageName, specification, reason: error.code ?? "invalid_path" },
      );
    }
    const absolute = path.resolve(path.dirname(manifestPath), ...referenceSegments);
    if (!isInside(projectRoot, absolute) || absolute === projectRoot) {
      fail(
        "external_local_package",
        `Local package ${packageName} resolves outside the project root and cannot be transferred.`,
        { packageName, specification },
      );
    }
    try {
      normalizeFilesystemRelativePath(path.relative(projectRoot, absolute));
    } catch (error) {
      fail(
        "external_local_package",
        `Local package ${packageName} resolves to a non-portable project path.`,
        { packageName, specification, reason: error.code ?? "invalid_path" },
      );
    }
    roots.push({ absolutePath: absolute, packageName, source: "file" });
  }
  return roots;
}

async function readPackageIdentity(packageRoot, fallbackName, source) {
  const rootInfo = await lstat(packageRoot).catch((error) => {
    if (error.code === "ENOENT") {
      fail(
        "invalid_embedded_package",
        `Local package ${fallbackName} does not exist.`,
        { packageName: fallbackName, source },
      );
    }
    throw error;
  });
  if (!rootInfo.isDirectory() || rootInfo.isSymbolicLink()) {
    fail(
      "invalid_embedded_package",
      `Local package ${fallbackName} must be a real directory.`,
      { packageName: fallbackName, source },
    );
  }
  const packageJsonPath = path.join(packageRoot, "package.json");
  const info = await lstat(packageJsonPath).catch((error) => {
    if (error.code === "ENOENT") {
      fail(
        "invalid_embedded_package",
        `Local package ${fallbackName} is missing package.json.`,
        { packageName: fallbackName, source },
      );
    }
    throw error;
  });
  if (!info.isFile() || info.isSymbolicLink()) {
    fail(
      "invalid_embedded_package",
      `Local package ${fallbackName} must have a regular package.json file.`,
      { packageName: fallbackName, source },
    );
  }
  let value;
  try {
    value = JSON.parse(await readFile(packageJsonPath, "utf8"));
  } catch (error) {
    fail(
      "invalid_embedded_package",
      error instanceof SyntaxError
        ? `Local package ${fallbackName} has invalid package.json.`
        : `Local package ${fallbackName} has invalid package.json: ${error.message}`,
      { packageName: fallbackName, source },
    );
  }
  if (!value || typeof value !== "object" || Array.isArray(value) ||
      typeof value.name !== "string" || value.name.trim().length === 0 || value.name.length > 214 ||
      typeof value.version !== "string" || value.version.trim().length === 0 || value.version.length > 128 ||
      CONTROL_CHARACTERS.test(value.name) || CONTROL_CHARACTERS.test(value.version)) {
    fail(
      "invalid_embedded_package",
      `Local package ${fallbackName} package.json must declare a safe name and version.`,
      { packageName: fallbackName, source },
    );
  }
  return {
    absolutePath: packageRoot,
    name: value.name.trim(),
    version: value.version.trim(),
    source,
  };
}

/**
 * What an entry of a listing really is. On Windows a listing calls whatever OneDrive (or another
 * sync app) keeps a link, as it does a real one. Only lstat tells the two apart.
 */
export async function listedEntryKind(directory, entry) {
  return entry.isSymbolicLink() ? lstat(path.join(directory, entry.name)) : entry;
}

async function embeddedPackageRoots(projectRoot) {
  const packagesRoot = path.join(projectRoot, "Packages");
  const entries = await readdir(packagesRoot, { withFileTypes: true }).catch((error) => {
    if (error.code === "ENOENT") return [];
    throw error;
  });
  entries.sort((left, right) => left.name.localeCompare(right.name, "en"));
  const result = [];
  for (const entry of entries) {
    if (entry.name === "manifest.json" || entry.name === "packages-lock.json" || entry.name.endsWith(".meta")) {
      continue;
    }
    const candidate = path.join(packagesRoot, entry.name);
    const kind = await listedEntryKind(packagesRoot, entry);
    if (kind.isSymbolicLink()) {
      fail("symlink_rejected", `Symbolic links and junctions are not transferable: ${candidate}`);
    }
    if (!kind.isDirectory()) {
      continue;
    }
    const packageJson = path.join(candidate, "package.json");
    const packageJsonInfo = await lstat(packageJson).catch((error) => {
      if (error.code === "ENOENT") return null;
      throw error;
    });
    if (!packageJsonInfo) {
      continue;
    }
    result.push({ absolutePath: candidate, packageName: entry.name, source: "embedded" });
  }
  return result;
}

export async function requireUnityPackageMetadata(projectRoot) {
  const packageManifest = path.join(projectRoot, "Packages", "manifest.json");
  const packageLock = path.join(projectRoot, "Packages", "packages-lock.json");
  await requireRegularFile(packageManifest, "required_packages_manifest_missing", "Packages/manifest.json");
  await requireRegularFile(packageLock, "required_packages_lock_missing", "Packages/packages-lock.json");
  return { packageManifest, packageLock };
}

// Preflight checks only the two existing local JSON documents. Large files
// are left for publication, not rejected or reported as shape-verified.
async function verifyBoundedPackageObject(filePath, label, code, maximumBytes) {
  const before = await lstat(filePath, { bigint: true });
  if (!before.isFile() || before.isSymbolicLink()) {
    fail("source_changed", "Unity package metadata changed before preflight.");
  }
  if (before.size > BigInt(maximumBytes)) return false;
  const flags = constants.O_RDONLY | (process.platform === "win32" ? 0 :
    ((constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0)));
  const handle = await open(filePath, flags);
  try {
    if (!sameSourceIdentity(before, await handle.stat({ bigint: true }))) {
      fail("source_changed", "Unity package metadata changed before preflight.");
    }
    const bytes = Buffer.alloc(Number(before.size));
    for (let offset = 0; offset < bytes.length;) {
      const { bytesRead } = await handle.read(bytes, offset, bytes.length - offset, offset);
      if (bytesRead === 0) fail("source_changed", "Unity package metadata changed during preflight.");
      offset += bytesRead;
    }
    if (!sameSourceIdentity(before, await handle.stat({ bigint: true })) ||
        !sameSourceIdentity(before, await lstat(filePath, { bigint: true }))) {
      fail("source_changed", "Unity package metadata changed during preflight.");
    }
    parsePackageObject(bytes, code, label);
    return true;
  } finally {
    await handle.close();
  }
}

export async function validateUnityPackageMetadataShape(projectRoot, maximumBytes) {
  const absoluteRoot = path.resolve(projectRoot);
  const canonicalRoot = await realpath(absoluteRoot);
  const { packageManifest, packageLock } = await requireUnityPackageMetadata(absoluteRoot);
  await assertContainedRealPath(absoluteRoot, canonicalRoot, packageManifest, "Packages/manifest.json");
  await assertContainedRealPath(absoluteRoot, canonicalRoot, packageLock, "Packages/packages-lock.json");
  const lockChecked = await verifyBoundedPackageObject(packageLock, "Packages/packages-lock.json", "invalid_packages_lock", maximumBytes);
  const manifestChecked = await verifyBoundedPackageObject(packageManifest, "Packages/manifest.json", "invalid_packages_manifest", maximumBytes);
  return lockChecked && manifestChecked;
}

async function scanProjectContent(projectRoot, expectedFiles, signal) {
  signal?.throwIfAborted();
  const absoluteRoot = path.resolve(projectRoot);
  const rootInfo = await lstat(absoluteRoot, { bigint: true }).catch((error) => {
    fail("project_root_unavailable", `Project root is unavailable: ${error.message}`);
  });
  if (!rootInfo.isDirectory() || rootInfo.isSymbolicLink()) {
    fail("invalid_project_root", "Project root must be a real directory, not a symbolic link.");
  }
  signal?.throwIfAborted();
  const canonicalRoot = await realpath(absoluteRoot);
  if (canonicalRoot !== absoluteRoot && process.platform !== "win32") {
    fail("project_root_alias", "Project root must not resolve through a symbolic-link alias.");
  }

  const { packageManifest, packageLock } = await requireUnityPackageMetadata(absoluteRoot);
  await assertContainedRealPath(absoluteRoot, canonicalRoot, packageManifest, "Packages/manifest.json");
  await assertContainedRealPath(absoluteRoot, canonicalRoot, packageLock, "Packages/packages-lock.json");
  await requireJsonObject(packageLock, "invalid_packages_lock", "Packages/packages-lock.json");
  signal?.throwIfAborted();
  const localRoots = await localPackageRoots(absoluteRoot, packageManifest);
  signal?.throwIfAborted();
  const embeddedRoots = await embeddedPackageRoots(absoluteRoot);
  signal?.throwIfAborted();
  const packageRoots = new Map();
  for (const candidate of [...localRoots, ...embeddedRoots]) {
    const resolved = path.resolve(candidate.absolutePath);
    let entry = packageRoots.get(resolved);
    if (!entry) {
      entry = {
        absolutePath: resolved,
        sources: new Set(),
        declaredNames: new Set(),
        fallbackName: candidate.packageName ?? path.basename(resolved),
      };
      packageRoots.set(resolved, entry);
    }
    entry.sources.add(candidate.source);
    if (candidate.source === "file" && candidate.packageName) {
      entry.declaredNames.add(candidate.packageName);
    }
  }
  for (const candidate of packageRoots.values()) {
    signal?.throwIfAborted();
    candidate.absolutePath = await assertContainedRealPath(
      absoluteRoot,
      canonicalRoot,
      candidate.absolutePath,
      `Local package ${candidate.fallbackName}`,
    );
    const identity = await readPackageIdentity(
      candidate.absolutePath,
      candidate.fallbackName,
      Array.from(candidate.sources).sort().join("+"),
    );
    if (candidate.declaredNames.size > 1 ||
        (candidate.declaredNames.size === 1 && !candidate.declaredNames.has(identity.name))) {
      fail(
        "embedded_package_collision",
        `Package dependency name does not match package.json for ${candidate.fallbackName}.`,
      );
    }
    candidate.name = identity.name;
    candidate.version = identity.version;
    candidate.source = candidate.sources.has("embedded") ? "embedded" : "file";
  }
  const packageNames = new Map();
  for (const candidate of packageRoots.values()) {
    const existing = packageNames.get(candidate.name.toLowerCase());
    if (existing && existing.absolutePath !== candidate.absolutePath) {
      fail(
        "embedded_package_collision",
        `Package name '${candidate.name}' resolves to more than one project path.`,
      );
    }
    packageNames.set(candidate.name.toLowerCase(), candidate);
  }
  const roots = [
    path.join(absoluteRoot, "Assets"),
    path.join(absoluteRoot, "ProjectSettings"),
    packageManifest,
    packageLock,
    ...Array.from(packageRoots.values()).flatMap((candidate) => [
      candidate.absolutePath,
      `${candidate.absolutePath}.meta`,
    ]),
  ];

  const discovered = new Map();
  const caseFolded = new Map();
  const visitedRoots = new Set();
  const importedAssetDirectories = new Set();
  const lockedRuntimeDependencyPrefixes = Array.from(packageRoots.values())
    .filter((candidate) => candidate.name === "com.eunsung.teamforge")
    .flatMap((candidate) => ["server", "project-peer"].map((target) =>
      normalizeFilesystemRelativePath(path.relative(
        absoluteRoot,
        path.join(candidate.absolutePath, "Runtime~", "backend", target, "node_modules", "ws"),
      ))));
  const isLockedRuntimeDependencyPath = (relative) => lockedRuntimeDependencyPrefixes.some((prefix) =>
    relative === prefix || relative.startsWith(`${prefix}/`) || prefix.startsWith(`${relative}/`));

  // Siblings share package membership unless the directory straddles a
  // package boundary. Retain the original per-file predicate at boundaries.
  // This one-entry cache is local to this scan, never reused by the recheck.
  let lastDirectory;
  let lastUniformKind;
  function discoveredKind(relative, absolute) {
    const kind = fileKind(relative);
    if (kind !== "asset" || !packageRoots.size) return kind;
    const directory = path.dirname(absolute);
    if (directory !== lastDirectory) {
      lastDirectory = directory;
      lastUniformKind = "asset";
      for (const root of packageRoots.values()) {
        if (isInside(root.absolutePath, directory)) {
          lastUniformKind = "package";
          break;
        }
        if (isInside(directory, root.absolutePath)) lastUniformKind = null;
      }
    }
    if (lastUniformKind !== null) return lastUniformKind;
    for (const root of packageRoots.values()) {
      if (isInside(root.absolutePath, absolute)) return "package";
    }
    return "asset";
  }

  async function addFile(absolute, info) {
    const relative = normalizeFilesystemRelativePath(path.relative(absoluteRoot, absolute));
    if (shouldExclude(relative, false, isLockedRuntimeDependencyPath(relative),
      importedAssetDirectories)) {
      return;
    }
    if (info.size < 0n || info.size > BigInt(Number.MAX_SAFE_INTEGER)) {
      fail("source_changed", "Source file exceeds the supported manifest size.");
    }
    if (expectedFiles) {
      const expected = expectedFiles.get(relative);
      if (!expected || !sameSourceIdentity(expected.sourceIdentity, info)) {
        fail("source_changed", "Transfer source changed after content discovery.");
      }
    } else {
      await rejectOwnerPrivateKeyContent(absolute, relative, info, signal);
    }
    const folded = relative.toLowerCase();
    const collision = caseFolded.get(folded);
    if (collision && collision !== relative) {
      fail("case_collision", `Case-insensitive path collision: '${collision}' and '${relative}'.`);
    }
    caseFolded.set(folded, relative);
    if (!discovered.has(relative)) {
      discovered.set(relative, {
        absolutePath: absolute,
        path: relative,
        kind: discoveredKind(relative, absolute),
        // Keep the discovery snapshot for the later reader. Recapturing it
        // after an await could bind hashing to a replacement source inode.
        sourceIdentity: info,
        executable: (info.mode & 0o111n) !== 0n,
        script: isScript(relative),
      });
    }
  }

  // What Unity has imported here and a Guest will not have, so that the Host
  // can say so: only that has a .meta file.
  const omitted = { count: 0, paths: [] };
  const isUnityContent = (absolute, relative) => /^(?:Assets|Packages)\//u.test(relative) ||
    Array.from(packageRoots.values()).some((candidate) => isInside(candidate.absolutePath, absolute));
  async function noteOmitted(absolute, relative) {
    if (!isUnityContent(absolute, relative) || relative.endsWith(".meta")) return;
    if (!(await lstat(`${absolute}.meta`).catch(() => null))?.isFile()) return;
    omitted.count++;
    if (omitted.paths.length < MAXIMUM_OMITTED_PATHS) omitted.paths.push(relative);
  }

  async function walk(absolute) {
    signal?.throwIfAborted();
    const info = await lstat(absolute, { bigint: true }).catch((error) => {
      if (error.code === "ENOENT") {
        return null;
      }
      throw error;
    });
    signal?.throwIfAborted();
    if (!info) {
      return;
    }
    if (info.isSymbolicLink()) {
      fail("symlink_rejected", `Symbolic links and junctions are not transferable: ${absolute}`);
    }
    if (!isInside(absoluteRoot, absolute)) {
      fail("path_escape", `Discovered path escaped the project root: ${absolute}`);
    }
    const relativeRaw = path.relative(absoluteRoot, absolute);
    if (relativeRaw) {
      const relative = normalizeFilesystemRelativePath(relativeRaw);
      if (info.isDirectory() &&
          UNITY_META_ASSET_DIRECTORY_NAMES.has(path.basename(absolute).toLowerCase()) && isUnityContent(absolute, relative)) {
        const marker = await lstat(`${absolute}.meta`, { bigint: true }).catch(error => {
          if (error.code === "ENOENT") return null;
          throw error;
        });
        if (marker?.isFile() && !marker.isSymbolicLink() && marker.size > 0n) {
          importedAssetDirectories.add(relative);
        }
      }
      if (shouldExclude(relative, info.isDirectory(), isLockedRuntimeDependencyPath(relative),
        importedAssetDirectories)) {
        await noteOmitted(absolute, relative);
        return;
      }
    }
    if (info.isFile()) {
      await addFile(absolute, info);
      return;
    }
    if (!info.isDirectory()) {
      fail("special_file_rejected", `Only regular files and directories are transferable: ${absolute}`);
    }
    const entries = await readdir(absolute);
    entries.sort((left, right) => left.localeCompare(right, "en"));
    for (const entry of entries) {
      await walk(path.join(absolute, entry));
    }
  }

  for (const root of roots) {
    const resolved = path.resolve(root);
    if (visitedRoots.has(resolved)) {
      continue;
    }
    visitedRoots.add(resolved);
    await walk(resolved);
  }

  // A folder metadata marker must itself be present in the same discovered
  // snapshot. Its deletion or replacement cannot silently convert an omitted
  // generated directory into a partially transferable imported Asset.
  // Windows finds Build.meta also as build.meta.
  const names = importedAssetDirectories.size === 0 ? null : new Set(Array.from(discovered.keys(), (name) => name.toLowerCase()));
  for (const directory of importedAssetDirectories) {
    if (!names.has(`${directory}.meta`.toLowerCase())) {
      fail("source_changed", "Imported Unity folder metadata changed during content discovery.");
    }
  }
  const files = Array.from(discovered.values()).sort((left, right) =>
    left.path < right.path ? -1 : left.path > right.path ? 1 : 0);
  const embeddedPackages = Array.from(packageRoots.values())
    .filter((candidate) => candidate.source === "embedded")
    .map((candidate) => ({
      name: candidate.name,
      version: candidate.version,
      path: normalizeFilesystemRelativePath(path.relative(absoluteRoot, candidate.absolutePath)),
    }))
    .sort((left, right) => left.path.localeCompare(right.path, "en"));
  for (const embedded of embeddedPackages) {
    const packageJsonPath = `${embedded.path}/package.json`;
    if (!discovered.has(packageJsonPath)) {
      fail(
        "embedded_package_missing_from_manifest",
        `Embedded package ${embedded.name} is missing from the discovered project files.`,
        { packageName: embedded.name, packagePath: embedded.path },
      );
    }
  }
  signal?.throwIfAborted();
  return { files, embeddedPackages, omitted, canonicalRoot, rootIdentity: { dev: rootInfo.dev, ino: rootInfo.ino } };
}

export function discoverProjectContent(projectRoot, signal) {
  return scanProjectContent(projectRoot, null, signal);
}

// Reuse the exact include/exclude rules once after hashing. Identical file
// identities already passed Owner-file checks during discovery.
export async function assertProjectContentUnchanged(projectRoot, discovery, signal) {
  const expectedFiles = new Map(discovery.files.map(file => [file.path, file]));
  const checked = await scanProjectContent(projectRoot, expectedFiles, signal).catch(() => {
    signal?.throwIfAborted();
    fail("source_changed", "Publish source changed or could not be verified after hashing. Review the saved Project again.");
  });
  if (path.relative(checked.canonicalRoot, discovery.canonicalRoot) !== "" ||
      !isDeepStrictEqual(checked.rootIdentity, discovery.rootIdentity) ||
      !isDeepStrictEqual(checked.embeddedPackages, discovery.embeddedPackages) ||
      checked.files.length !== expectedFiles.size ||
      checked.files.some(file => file.kind !== expectedFiles.get(file.path).kind)) {
    fail("source_changed", "Publish source changed after hashing. Review the saved Project again.");
  }
}

export async function discoverProjectFiles(projectRoot) {
  return (await discoverProjectContent(projectRoot)).files;
}

export const PATH_POLICY_DEFAULTS = Object.freeze({
  excludedDirectories: Array.from(EXCLUDED_DIRECTORY_NAMES).sort(),
  excludedFiles: Array.from(EXCLUDED_FILE_NAMES).sort(),
});
