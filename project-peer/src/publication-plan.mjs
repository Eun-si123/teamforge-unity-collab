import { constants } from "node:fs";
import { lstat, open } from "node:fs/promises";
import { fail, TeamForgePeerError } from "./errors.mjs";
import { sha256 } from "./hash.mjs";

function sortedPreview(values, { isPreviewPathEligible, displayedMovePaths }) {
  const paths = (isPreviewPathEligible ? values.filter(isPreviewPathEligible) : [...values]).sort();
  const preview = paths.slice(0, 20);
  if (!displayedMovePaths || paths.length <= preview.length) return Object.freeze(preview);

  // The Host checkpoint already displays exact move candidates separately.
  // Keep one other visible Scene and Prefab per group, even after bulk imports.
  const featured = [/\.unity$/i, /\.prefab$/i].map(type =>
    paths.find(name => type.test(name) && !displayedMovePaths.has(name))).filter(Boolean);
  return Object.freeze([...new Set([...featured, ...preview])].slice(0, 20).sort());
}

// The Publish fingerprint must not hash an unbounded or swapped file after
// loadLaunchSettings has inspected the path. Keep its byte budget identical.
const MAXIMUM_LAUNCH_SETTINGS_BYTES = 65_536;

export async function launchSettingsDigest(filePath) {
  let handle;
  try {
    const before = await lstat(filePath, { bigint: true });
    if (!before.isFile() || before.isSymbolicLink() ||
        before.size <= 0n || before.size > BigInt(MAXIMUM_LAUNCH_SETTINGS_BYTES)) {
      fail("invalid_launch_settings_file", "Publish review requires a bounded regular launch settings file.");
    }
    const flags = constants.O_RDONLY | (process.platform === "win32" ? 0 :
      (constants.O_NOFOLLOW ?? 0) | (constants.O_NONBLOCK ?? 0));
    handle = await open(filePath, flags);
    const opened = await handle.stat({ bigint: true });
    if (!opened.isFile() || opened.size !== before.size ||
        opened.dev !== before.dev || opened.ino !== before.ino) {
      fail("invalid_launch_settings_file", "Launch settings changed before Publish review hashing.");
    }
    // The 64 KiB size budget makes this conversion exact and bounded.
    const bytes = Buffer.allocUnsafe(Number(opened.size) + 1);
    let length = 0;
    while (length < bytes.length) {
      const { bytesRead } = await handle.read(bytes, length, bytes.length - length, length);
      if (bytesRead === 0) break;
      length += bytesRead;
    }
    if (BigInt(length) !== opened.size) {
      fail("invalid_launch_settings_file", "Launch settings changed while Publish review was hashing.");
    }
    const [after, current] = await Promise.all([
      handle.stat({ bigint: true }), lstat(filePath, { bigint: true }),
    ]);
    if (!after.isFile() || after.size !== opened.size ||
        after.mtimeNs !== opened.mtimeNs || after.ctimeNs !== opened.ctimeNs ||
        !current.isFile() || current.isSymbolicLink() ||
        current.dev !== opened.dev || current.ino !== opened.ino ||
        current.size !== opened.size) {
      fail("invalid_launch_settings_file", "Launch settings changed while Publish review was hashing.");
    }
    return sha256(bytes.subarray(0, length));
  } catch (error) {
    if (error instanceof TeamForgePeerError) throw error;
    fail("launch_settings_load_failed", "Could not safely hash launch settings for Publish review.");
  } finally {
    await handle?.close();
  }
}

export function publicPublishReview(review, options = {}) {
  const addedPreview = sortedPreview(review.added, options);
  const changedPreview = sortedPreview(review.changed, options);
  const deletedPreview = sortedPreview(review.deleted, options);
  return Object.freeze({
    firstPublish: review.firstPublish,
    ...(review.requiresCompactGuest ? { requiresCompactGuest: true } : {}),
    reuseExistingBaseline: review.reuseExistingBaseline === true,
    added: review.addedCount,
    changed: review.changedCount,
    deleted: review.deletedCount,
    unchanged: review.unchangedCount,
    totalFiles: review.totalFiles,
    totalBytes: review.totalBytes,
    totalChunks: review.totalChunks,
    embeddedPackages: Object.freeze(review.embeddedPackages.map((item) => Object.freeze({ ...item }))),
    ...(review.omitted?.count > 0 ? { omitted: review.omitted.count, omittedPreview: Object.freeze([...review.omitted.paths]) } : {}),
    ...(review.lfsMissing?.length ? { lfsMissing: review.lfsMissing.length,
      lfsMissingPreview: sortedPreview(review.lfsMissing.map(file=>file.path), {}) } : {}),
    ...(review.lfsUnverifiedPaths?.length ? { lfsUnverified: review.lfsUnverifiedPaths.length,
      lfsUnverifiedPreview: sortedPreview(review.lfsUnverifiedPaths, {}) } : {}),
    addedPreview,
    changedPreview,
    deletedPreview,
    previewTruncated: addedPreview.length < review.added.length ||
      changedPreview.length < review.changed.length || deletedPreview.length < review.deleted.length,
  });
}

export function createPublishReviewFingerprint({
  launchDigest,
  sourceDescriptorDigest,
  baselineRevision,
  manifestHash,
  review,
  hostMode = "publish",
}) {
  const payload = {
    contract: "teamforge-publish-review-v1",
    hostMode,
    launchSettingsDigest: launchDigest,
    sourceDescriptorDigest,
    baselineRevision,
    manifestHash,
    review: {
      firstPublish: review.firstPublish,
      added: [...review.added].sort(),
      changed: [...review.changed].sort(),
      deleted: [...review.deleted].sort(),
      totalFiles: review.totalFiles,
      totalBytes: review.totalBytes,
      totalChunks: review.totalChunks,
      ...(review.lfsMissing?.length ? { lfsMissingPaths: review.lfsMissing.map(file=>file.path).sort() } : {}),
      ...(review.lfsUnverifiedPaths?.length ? { lfsUnverifiedPaths: [...review.lfsUnverifiedPaths].sort() } : {}),
    },
  };
  return sha256(JSON.stringify(payload));
}
