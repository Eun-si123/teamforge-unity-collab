// Shared read-only capture for detached saved-work operations. A local
// manifest is evidence of captured bytes, never a signed publication.
import { buildManifest } from "./manifest.mjs";
import { fail, throwIfDownloadCancelled } from "./errors.mjs";

export async function captureSavedProjectSnapshot({ projectRoot, projectUuid, baselineRevision,
  signedManifest, signedStore, localStore, checkPublicationBudget = false, signal }) {
  // Hash actual saved bytes regardless of reuse. Borrow only verified
  // signed content; unpublished chunks remain in the isolated local store.
  const signedHashes = new Set();
  for (const file of signedManifest.files)
    for (const chunk of file.chunks) signedHashes.add(chunk.hash);
  const captured = new Set(), borrowed = new Set();
  const captureStorage = { stagedChunks:0, stagedBytes:0, reusedSignedChunks:0,
    reusedSignedBytes:0, duplicateChunks:0, duplicateBytes:0 };
  const result = await buildManifest({
    projectRoot, projectUuid, baselineRevision, chunkSize: signedManifest.chunkSize,
    checkPublicationBudget, signal, retainSourceCheck: true,
    store: { async put(bytes, hash) {
      throwIfDownloadCancelled(signal);
      if (captured.has(hash) || borrowed.has(hash)) {
        captureStorage.duplicateChunks++;
        captureStorage.duplicateBytes += bytes.length;
        return hash;
      }
      if (signedHashes.has(hash) && await signedStore.has(hash, bytes.length, true)) {
        throwIfDownloadCancelled(signal);
        borrowed.add(hash);
        captureStorage.reusedSignedChunks++;
        captureStorage.reusedSignedBytes += bytes.length;
      } else {
        throwIfDownloadCancelled(signal);
        await localStore.put(bytes, hash);
        captured.add(hash);
        captureStorage.stagedChunks++;
        captureStorage.stagedBytes += bytes.length;
      }
      return hash;
    } },
  });
  // The store read verifies the actual addressed bytes; missing borrowed
  // content is a failure, not permission to reread a mutable source.
  const combinedStore = { read(hash, size) {
    return captured.has(hash) ? localStore.read(hash, size) : signedStore.read(hash, size);
  } };
  return { ...result, captured, captureStorage, combinedStore };
}

export function rejectProjectIdentity(files) {
  // The detached draft must never carry a signed Active identity marker.
  if (files.some(file => /^projectsettings\/teamforgeproject\.json(?:\.lock)?$/iu.test(file.path))) {
    fail("recovery_identity_present", "A recovery candidate cannot contain a TeamForge Project identity marker.");
  }
}
