import { randomUUID } from "node:crypto";
import { constants as fsConstants } from "node:fs";
import {
  lstat,
  link,
  mkdir,
  open,
  readdir,
  rm,
} from "node:fs/promises";
import path from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { PRODUCT_VERSION, UUID_PATTERN } from "./constants.mjs";
import { fail } from "./errors.mjs";
import { hasExactOwnKeys } from "./exact-keys.mjs";
import {
  isPathInsideOrEqual as isInside,
  assertNoRedirectedDirectorySegments,
  assertOrdinaryLocalPathSyntax,
  canonicalizeThroughExistingDirectory,
} from "./filesystem-safety.mjs";
import {
  isWindowsProjectIdentityCompatibilityFence,
  PROJECT_IDENTITY_LOCK_NAME,
} from "./project-identity-lock.mjs";

export const GUEST_MANAGED_ROOT_MARKER = ".teamforge-managed-root.json";
export const GUEST_MANAGED_ROOT_FORMAT = "teamforge-guest-managed-root-v1";

const MARKER_KEYS = Object.freeze([
  "createdAtUnixMs",
  "format",
  "productVersion",
  "rootId",
  "schemaVersion",
]);
const MAXIMUM_MARKER_BYTES = 16_384;
const INITIALIZATION_WAIT_MS = 2_000;

function isMarkerStagingFile(entry) {
  const prefix = GUEST_MANAGED_ROOT_MARKER + ".";
  if (!entry.isFile() || entry.isSymbolicLink() ||
      !entry.name.startsWith(prefix) || !entry.name.endsWith(".tmp")) return false;
  const id = entry.name.slice(prefix.length, -4);
  return UUID_PATTERN.test(id) && id === id.toLowerCase();
}
const MAXIMUM_PROJECT_IDENTITY_FENCE_BYTES = 4_096;

function validateDestinationText(destinationRoot) {
  if (typeof destinationRoot !== "string" || destinationRoot.trim().length === 0 ||
      destinationRoot.length > 4_096 || /[\u0000-\u001f\u007f]/u.test(destinationRoot)) {
    fail("invalid_guest_destination", "A bounded destination directory is required.");
  }
  if (!path.isAbsolute(destinationRoot)) {
    fail("invalid_guest_destination", "Guest destination must be an absolute path.");
  }
  assertOrdinaryLocalPathSyntax(destinationRoot, {
    code: "unsafe_guest_destination",
    message: "Guest destination must use an ordinary local drive without reserved or ambiguous segments.",
  });
  const resolved = path.resolve(destinationRoot);
  if (resolved === path.parse(resolved).root) {
    fail("unsafe_guest_destination", "A filesystem root cannot be used as a Guest destination.");
  }
  return resolved;
}

async function assertOutsideForbiddenRoots(destination, forbiddenRoots) {
  for (const candidate of forbiddenRoots ?? []) {
    if (typeof candidate !== "string" || !path.isAbsolute(candidate)) {
      fail("invalid_forbidden_root", "Protected runtime roots must be absolute paths.");
    }
    assertOrdinaryLocalPathSyntax(candidate, {
      code: "invalid_forbidden_root",
      message: "Protected runtime roots must use ordinary local paths.",
    });
    const protectedRoot = await canonicalizeThroughExistingDirectory(path.resolve(candidate), {
      code: "invalid_forbidden_root",
      message: "Protected runtime roots must resolve through safe real directories.",
    });
    if (isInside(protectedRoot, destination) || isInside(destination, protectedRoot)) {
      fail(
        "destination_overlaps_runtime",
        "Guest projects cannot be stored inside or around the trusted TeamForge runtime.",
      );
    }
  }
}

async function pathInformation(destination) {
  try {
    return await lstat(destination, { bigint: true });
  } catch (error) {
    if (error.code === "ENOENT") return null;
    throw error;
  }
}

async function assertDirectoryNotLink(destination, code = "unsafe_guest_destination") {
  const information = await pathInformation(destination);
  if (!information) return null;
  if (!information.isDirectory() || information.isSymbolicLink()) {
    fail(code, "Guest destination must be a real directory, not a file or link.");
  }
  return information;
}

// Guest ownership metadata must be read from the file inspected by lstat,
// not a path that can be replaced with a link or grown before readFile().
// The one-byte margin detects growth without allocating unbounded input.
async function readPinnedJson(destination, information, maximumBytes) {
  const maximumBytesBigInt = BigInt(maximumBytes);
  const flags = fsConstants.O_RDONLY | (process.platform === "win32" ? 0 :
    ((fsConstants.O_NOFOLLOW ?? 0) | (fsConstants.O_NONBLOCK ?? 0)));
  const handle = await open(destination, flags);
  try {
    const opened = await handle.stat({ bigint: true });
    if (!opened.isFile() || opened.size > maximumBytesBigInt ||
        opened.size !== information.size || opened.dev !== information.dev ||
        opened.ino !== information.ino) {
      throw new Error("Guest ownership metadata changed before read.");
    }
    const buffer = Buffer.alloc(maximumBytes + 1);
    let length = 0;
    while (length < buffer.length) {
      const { bytesRead } = await handle.read(buffer, length, buffer.length - length, length);
      if (bytesRead === 0) break;
      length += bytesRead;
    }
    const [after, atPath] = await Promise.all([
      handle.stat({ bigint: true }),
      lstat(destination, { bigint: true }),
    ]);
    if (BigInt(length) !== opened.size || after.size !== opened.size ||
        after.dev !== opened.dev || after.ino !== opened.ino ||
        after.mtimeNs !== opened.mtimeNs || after.ctimeNs !== opened.ctimeNs ||
        !atPath.isFile() || atPath.isSymbolicLink() ||
        atPath.size !== opened.size || atPath.dev !== opened.dev ||
        atPath.ino !== opened.ino) {
      throw new Error("Guest ownership metadata changed during read.");
    }
    return JSON.parse(buffer.toString("utf8", 0, length));
  } finally {
    await handle.close();
  }
}

function validateMarker(marker) {
  if (!hasExactOwnKeys(marker, MARKER_KEYS) || marker.schemaVersion !== 1 ||
      marker.format !== GUEST_MANAGED_ROOT_FORMAT || marker.productVersion !== PRODUCT_VERSION ||
      !UUID_PATTERN.test(marker.rootId ?? "") || marker.rootId !== marker.rootId.toLowerCase() ||
      !Number.isSafeInteger(marker.createdAtUnixMs) || marker.createdAtUnixMs < 1) {
    fail("invalid_guest_destination_marker", "TeamForge destination ownership marker is invalid.");
  }
  return marker;
}

async function readMarker(destination) {
  const markerPath = path.join(destination, GUEST_MANAGED_ROOT_MARKER);
  const information = await pathInformation(markerPath);
  if (!information) return null;
  if (!information.isFile() || information.isSymbolicLink() ||
      information.size <= 0n || information.size > BigInt(MAXIMUM_MARKER_BYTES)) {
    fail("invalid_guest_destination_marker", "TeamForge destination marker must be a bounded regular file.");
  }
  let marker;
  try {
    marker = await readPinnedJson(markerPath, information, MAXIMUM_MARKER_BYTES);
  } catch {
    fail("invalid_guest_destination_marker", "TeamForge destination marker is damaged.");
  }
  return validateMarker(marker);
}

async function validateProjectIdentityFence(destination, entry) {
  const fencePath = path.join(destination, PROJECT_IDENTITY_LOCK_NAME);
  if (!entry.isFile() || entry.isSymbolicLink()) {
    fail(
      "destination_contains_unmanaged_content",
      "The TeamForge Project identity fence is not a regular file.",
    );
  }
  const information = await pathInformation(fencePath);
  if (!information || !information.isFile() || information.isSymbolicLink() ||
      information.size <= 0n || information.size > BigInt(MAXIMUM_PROJECT_IDENTITY_FENCE_BYTES)) {
    fail(
      "destination_contains_unmanaged_content",
      "The TeamForge Project identity fence is missing or unsafe.",
    );
  }
  let fence;
  try {
    fence = await readPinnedJson(fencePath, information, MAXIMUM_PROJECT_IDENTITY_FENCE_BYTES);
  } catch {
    fail(
      "destination_contains_unmanaged_content",
      "The TeamForge Project identity fence is damaged.",
    );
  }
  if (!isWindowsProjectIdentityCompatibilityFence(fence)) {
    fail(
      "destination_contains_unmanaged_content",
      "The TeamForge Project identity fence is incompatible.",
    );
  }
}

async function validateManagedEntries(destination, entries, expectedProject) {
  const projects = [];
  const expectedId = expectedProject?.projectId.trim();
  let unreadableSibling = false;
  let verifiedTarget = false;
  for (const entry of entries) {
    if (entry.name === GUEST_MANAGED_ROOT_MARKER) continue;
    if (entry.name === PROJECT_IDENTITY_LOCK_NAME) {
      await validateProjectIdentityFence(destination, entry);
      continue;
    }
    if (!UUID_PATTERN.test(entry.name) || entry.name !== entry.name.toLowerCase() ||
        !entry.isDirectory() || entry.isSymbolicLink()) {
      fail(
        "destination_contains_unmanaged_content",
        "The selected TeamForge destination contains content that is not managed by TeamForge.",
      );
    }
    const projectRoot = path.join(destination, entry.name);
    await assertDirectoryNotLink(projectRoot, "destination_contains_unmanaged_content");
    await assertDirectoryNotLink(path.join(projectRoot, "metadata"), "destination_contains_unmanaged_content");
    const metadataPath = path.join(projectRoot, "metadata", "project.json");
    const information = await pathInformation(metadataPath);
    const isTarget = expectedProject?.projectUuid === entry.name;
    if (!information || !information.isFile() || information.isSymbolicLink()) {
      fail("destination_contains_unmanaged_content", "A managed Project identity is missing or unsafe.");
    }
    if (information.size > 65_536n) {
      if (isTarget) fail("invalid_project_metadata",
        "The requested TeamForge Project identity is too large. Restore it from a verified backup.");
      // Match ProjectPeerEngine: never read oversized bytes or use them to authorize a new Project.
      unreadableSibling = true;
      continue;
    }
    let metadata;
    try {
      metadata = await readPinnedJson(metadataPath, information, 65_536);
    } catch (error) {
      if (error instanceof SyntaxError && expectedProject) {
        if (isTarget) fail("invalid_project_metadata", "The requested TeamForge Project identity is damaged.");
        unreadableSibling = true;
        continue;
      }
      fail("destination_contains_unmanaged_content", "A managed Project identity is damaged.");
    }
    if (metadata?.schemaVersion !== 1 ||
        metadata?.projectUuid !== entry.name || typeof metadata?.projectId !== "string" ||
        metadata.projectId.trim().length === 0 || metadata.projectId.length > 128) {
      // A known v1 sibling missing only its ID is unidentified, just like
      // truncated JSON. It never authorizes registering a new Project.
      if (expectedProject && !isTarget &&
          hasExactOwnKeys(metadata, ["schemaVersion", "productVersion", "projectUuid", "createdAtUnixMs"]) &&
          metadata.schemaVersion === 1 && metadata.productVersion === PRODUCT_VERSION &&
          metadata.projectUuid === entry.name && Number.isSafeInteger(metadata.createdAtUnixMs) &&
          metadata.createdAtUnixMs > 0) {
        unreadableSibling = true;
        continue;
      }
      if (isTarget) fail("invalid_project_metadata", "The requested TeamForge Project identity is incompatible.");
      fail("destination_contains_unmanaged_content", "A managed Project identity is incompatible.");
    }
    const matchesExpectedId = metadata.projectId.trim() === expectedId;
    if ((isTarget && !matchesExpectedId) || (!isTarget && matchesExpectedId)) {
      fail("invite_conflict", "The signed invite conflicts with a stored TeamForge Project identity.");
    }
    const incompatible = metadata.productVersion !== PRODUCT_VERSION;
    if (incompatible || !Number.isSafeInteger(metadata.createdAtUnixMs)) {
      if (isTarget) fail("invalid_project_metadata", incompatible
        ? "The requested TeamForge Project identity is incompatible."
        : "The requested TeamForge Project identity is damaged. Restore it from a verified backup.");
      if (!expectedProject) fail("destination_contains_unmanaged_content", incompatible
        ? "A managed Project identity is incompatible."
        : "A managed Project identity is damaged.");
      unreadableSibling = true;
      continue;
    }
    if (isTarget) verifiedTarget = true;
    projects.push({ projectId: metadata.projectId, projectUuid: metadata.projectUuid });
  }
  // An unreadable sibling can conceal a conflicting ID. Only an existing
  // independently pinned target can be reused in such a root.
  if (unreadableSibling && !verifiedTarget) {
    fail("destination_contains_unmanaged_content", "An unavailable Project identity prevents creating a new Project here.");
  }
  projects.sort((left, right) => left.projectUuid.localeCompare(right.projectUuid, "en"));
  return projects;
}

export async function inspectGuestDestination(options) {
  const deadline = performance.now() + INITIALIZATION_WAIT_MS;
  for (;;) {
    const inspected = await inspectGuestDestinationOnce(options);
    if (inspected !== null) return inspected;
    if (performance.now() >= deadline) {
      fail("destination_contains_unmanaged_content",
        "Guest destination initialization is incomplete. Retry after other TeamForge processes finish, or select another empty folder. No files were removed.");
    }
    await delay(25);
  }
}

async function inspectGuestDestinationOnce({ destinationRoot, forbiddenRoots = [], expectedProject }) {
  const requestedDestination = validateDestinationText(destinationRoot);
  await assertNoRedirectedDirectorySegments(requestedDestination, {
    code: "unsafe_guest_destination",
    message: "Guest destination contains a redirected or non-directory path segment.",
  });
  const destination = await canonicalizeThroughExistingDirectory(requestedDestination, {
    code: "unsafe_guest_destination",
    message: "Guest destination must resolve through safe real local directories.",
  });
  await assertOutsideForbiddenRoots(destination, forbiddenRoots);
  await assertNoRedirectedDirectorySegments(destination, {
    code: "unsafe_guest_destination",
    message: "Guest destination contains a redirected or non-directory path segment.",
  });
  const information = await assertDirectoryNotLink(destination);
  if (!information) {
    return { destination, state: "available", managed: false, projects: [] };
  }
  // Enumerate before reading the marker. The initializer's final hard-link
  // cleanup changes the marker inode metadata; do not pin it mid-publication.
  const entries = await readdir(destination, { withFileTypes: true });
  const hasMarker = entries.some(entry => entry.name === GUEST_MANAGED_ROOT_MARKER);
  const staging = entries.filter(isMarkerStagingFile);
  if (staging.length && (hasMarker || staging.length === entries.length)) {
    // A staging-looking file is never accepted as managed content. Wait
    // briefly for the owner to remove it; an abandoned file fails closed.
    return null;
  }
  const marker = hasMarker ? await readMarker(destination) : null;
  if (!marker) {
    if (entries.length !== 0) {
      fail(
        "destination_contains_unmanaged_content",
        "Select an empty folder or an existing TeamForge Projects folder.",
      );
    }
    return { destination, state: "available", managed: false, projects: [] };
  }
  const projects = await validateManagedEntries(destination, entries, expectedProject);
  return { destination, state: "managed", managed: true, marker, projects };
}

export async function prepareGuestDestination({ destinationRoot, forbiddenRoots = [], expectedProject }) {
  const options = { forbiddenRoots, expectedProject };
  let inspected = await inspectGuestDestination({ destinationRoot, ...options });
  const destination = inspected.destination;
  if (!inspected.managed) {
    await mkdir(destination, { recursive: true });
    inspected = await inspectGuestDestination({ destinationRoot: destination, ...options });
    if (!inspected.managed) {
      const marker = {
        schemaVersion: 1,
        format: GUEST_MANAGED_ROOT_FORMAT,
        productVersion: PRODUCT_VERSION,
        rootId: randomUUID().toLowerCase(),
        createdAtUnixMs: Date.now(),
      };
      const markerPath = path.join(destination, GUEST_MANAGED_ROOT_MARKER);
      const temporary = `${markerPath}.${randomUUID()}.tmp`;
      const handle = await open(temporary, "wx", 0o600);
      try {
        try {
          await handle.writeFile(`${JSON.stringify(marker, null, 2)}\n`, "utf8");
          await handle.sync();
        } finally {
          await handle.close();
        }
        // Do not claim a folder that acquired unrelated content before link.
        const entries = await readdir(destination, { withFileTypes: true });
        if (!entries.some(entry => entry.name === GUEST_MANAGED_ROOT_MARKER) &&
            entries.some(entry => !isMarkerStagingFile(entry))) {
          fail("destination_contains_unmanaged_content",
            "The selected TeamForge destination contains content that is not managed by TeamForge.");
        }
        try {
          await link(temporary, markerPath);
        } catch (error) {
          if (error.code !== "EEXIST") throw error;
        }
      } finally {
        await rm(temporary, { force: true });
      }
      // Once published, the marker may already be used by another process.
      // Never roll back the shared identity based on a later scan failure.
      // Unknown entries still make the directory inadmissible.
      inspected = await inspectGuestDestination({ destinationRoot: destination, ...options });
      if (!inspected.managed) {
        fail("invalid_guest_destination_marker", "Guest destination ownership changed during initialization.");
      }
    }
  }
  return inspected;
}
