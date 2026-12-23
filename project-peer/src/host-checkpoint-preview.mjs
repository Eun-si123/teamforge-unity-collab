import { isDeepStrictEqual } from "node:util";
import { SHA256_PATTERN, UUID_PATTERN } from "./constants.mjs";
import { fail } from "./errors.mjs";
import { loadLaunchSettings } from "./launch-settings.mjs";
import { buildManifest, calculateManifestHash } from "./manifest.mjs";
import { ProjectPeerEngine } from "./project-peer.mjs";
import { assertPublicationManifestFits } from "./publication-metadata.mjs";
import { publicPublishReview } from "./publication-plan.mjs";
import { loadStoredPublication, readPublishedBaseline } from "./stored-publication.mjs";
import { readUnityProjectDescriptor } from "./unity-project-descriptor.mjs";

const discardChunks = Object.freeze({ put() {} });
const unsafeDisplayCharacters = /[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/u;

function matchesBaseline(value, pin) {
  return value?.projectUuid === pin.projectUuid && value.baselineRevision === pin.revision &&
    value.manifestHash === pin.manifestHash && value.descriptorHash === pin.descriptorHash;
}

function changedBaseline() {
  fail("host_preview_baseline_changed", "The current approved Project changed. Check Host status and review again.");
}

async function capturePreviewSource(launch, pin) {
  if (launch.settings.projectUuid !== pin.projectUuid) changedBaseline();
  const [source, published] = await Promise.all([
    readUnityProjectDescriptor(launch.sourceProjectRoot, {
      explicitPath: launch.projectDescriptorPath, expectedProjectUuid: pin.projectUuid, required: true,
    }),
    readPublishedBaseline({ managedRoot: launch.managedRoot, projectUuid: pin.projectUuid }),
  ]);
  if (!matchesBaseline(source.descriptor, pin) || !matchesBaseline(published, pin)) changedBaseline();
  return { source, published };
}

// Host previews expose short relative filenames only. A very deep path can
// contribute to exact counts without overflowing the Editor's response limit.
const checkpointDisplayPath = value =>
  Buffer.byteLength(value, "utf8") <= 640 && !unsafeDisplayCharacters.test(value);

// Compare only verified manifest entries, never guess a GUID from a filename
// or read a live .meta again after the manifest scan. A matching pair is a
// review hint, not an authorization to merge or instantiate a Unity asset.
function reviewAssetChanges(beforeManifest, afterManifest, review) {
  const before = new Map(beforeManifest.files.map(file => [file.path, file]));
  const after = new Map(afterManifest.files.map(file => [file.path, file]));
  const changes = [...review.added, ...review.changed, ...review.deleted];
  const counts = { metaFiles: 0, codeFiles: 0, packageFiles: 0, settingsFiles: 0 };
  for (const path of changes) {
    const old = before.get(path);
    const next = after.get(path);
    if (path.endsWith(".meta")) counts.metaFiles++;
    if (old?.script || next?.script || old?.executable || next?.executable) counts.codeFiles++;
    if (old?.kind === "package" || next?.kind === "package") counts.packageFiles++;
    if (old?.kind === "projectSettings" || next?.kind === "projectSettings") counts.settingsFiles++;
  }

  function uniqueMetadata(files) {
    const result = new Map();
    for (const file of files.values()) {
      if (!file.path.endsWith(".meta")) continue;
      // A duplicated .meta fingerprint is ambiguous even if only one of
      // those paths is added or deleted.
      result.set(file.fileHash, result.has(file.fileHash) ? null : file.path);
    }
    return result;
  }
  const oldMeta = uniqueMetadata(before);
  const newMeta = uniqueMetadata(after);
  const added = new Set(review.added);
  const deleted = new Set(review.deleted);
  const moves = [];
  let moveCount = 0;
  const equal = (a, b) => a && b && a.fileHash === b.fileHash &&
    a.kind === b.kind && a.script === b.script && a.executable === b.executable;
  for (const from of review.deleted) {
    if (!from.startsWith("Assets/") || from.endsWith(".meta") || !deleted.has(from + ".meta")) continue;
    const meta = before.get(from + ".meta");
    if (!meta || meta.size === 0 || oldMeta.get(meta.fileHash) !== meta.path) continue;
    const toMeta = newMeta.get(meta.fileHash);
    if (!toMeta || !added.has(toMeta)) continue;
    const to = toMeta.slice(0, -5);
    if (!to.startsWith("Assets/") || to.endsWith(".meta") || !added.has(to) ||
        !equal(before.get(from), after.get(to)) || !equal(meta, after.get(toMeta))) continue;
    moveCount++;
    if (moves.length < 8 && [from, to].every(path =>
      checkpointDisplayPath(path) && Buffer.byteLength(path, "utf8") <= 256)) {
      moves.push({ from, to });
    }
  }
  return { ...counts, moveCount, moves };
}

// Shared bounded review of two verified manifests. Neither this summary
// nor a caller's freshness check grants authority to publish.
export function summarizeCheckpointReview(engine, previousManifest, candidateManifest) {
  const review = engine.summarizePublicationChanges(candidateManifest, previousManifest);
  review.reuseExistingBaseline = review.addedCount + review.changedCount + review.deletedCount === 0;
  const assetReview = reviewAssetChanges(previousManifest, candidateManifest, review);
  const displayedMovePaths = new Set(assetReview.moves.flatMap(({ from, to }) => [from, to]));
  return { review: publicPublishReview(review, { isPreviewPathEligible: checkpointDisplayPath, displayedMovePaths }),
    assetReview };
}

export async function previewHostCheckpoint({
  launchSettingsPath, launchSettingsDigest, projectUuid, revision, manifestHash, descriptorHash,
}, scanManifest = buildManifest) {
  if (typeof launchSettingsPath !== "string" || !launchSettingsPath ||
      typeof launchSettingsDigest !== "string" || !SHA256_PATTERN.test(launchSettingsDigest) ||
      typeof projectUuid !== "string" || !UUID_PATTERN.test(projectUuid) || projectUuid !== projectUuid.toLowerCase() ||
      !Number.isSafeInteger(revision) || revision < 1 ||
      typeof manifestHash !== "string" || !SHA256_PATTERN.test(manifestHash) ||
      typeof descriptorHash !== "string" || !SHA256_PATTERN.test(descriptorHash)) {
    fail("invalid_host_preview_request", "An exact Host baseline is required before checking saved Project changes.");
  }
  const baseline = Object.freeze({ projectUuid, revision, manifestHash, descriptorHash });
  const launch = await loadLaunchSettings(launchSettingsPath, { requireSeedSource: true });
  if (launch.digest !== launchSettingsDigest) changedBaseline();
  const before = await capturePreviewSource(launch, baseline);
  const approved = await loadStoredPublication({
    managedRoot: launch.managedRoot, projectId: launch.settings.projectId, projectUuid, manifestHash, requireApproved: true,
  });
  if (!matchesBaseline(approved.descriptor, baseline) || approved.descriptor.ownerKeyId !== before.published.ownerKeyId ||
      approved.descriptor.unityVersion !== before.source.descriptor.unityVersion) changedBaseline();

  const { manifest, assertSourceUnchanged } = await scanManifest({
    projectRoot: launch.sourceProjectRoot,
    projectUuid,
    baselineRevision: revision,
    chunkSize: approved.manifest.chunkSize,
    store: discardChunks,
    checkPublicationBudget: true,
    retainSourceCheck: true,
  });

  const currentLaunch = await loadLaunchSettings(launch.filePath, { requireSeedSource: true });
  if (currentLaunch.digest !== launch.digest) changedBaseline();
  const after = await capturePreviewSource(currentLaunch, baseline);
  if (after.source.digest !== before.source.digest || !isDeepStrictEqual(after.published, before.published)) changedBaseline();

  // Match the actual publication writer's exact saved-Manifest limit after
  // the early conservative estimate. Preview stays read-only.
  assertPublicationManifestFits(manifest);
  const engine = new ProjectPeerEngine({ managedRoot: launch.managedRoot });
  const response = { state: "preview_ready", baseline,
    ...summarizeCheckpointReview(engine, approved.manifest, manifest) };
  // Saving ordinary Project files during the pin re-read must not return
  // the preceding scan as the current on-disk result.
  // Pin the bytes being reviewed, not just the counts or filenames. This
  // optional local preparation pin is not a signed descriptor or approval.
  if (!response.review.reuseExistingBaseline && revision < Number.MAX_SAFE_INTEGER)
    response.reviewedManifestHash = calculateManifestHash({ ...manifest, baselineRevision: revision + 1 });
  await assertSourceUnchanged();
  return response;
}
