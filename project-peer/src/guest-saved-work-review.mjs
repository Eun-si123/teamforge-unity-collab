import { buildManifest } from "./manifest.mjs";
import { throwIfDownloadCancelled } from "./errors.mjs";

// Compare saved bytes only. Local file permissions may differ on Windows;
// a path-level match is not proof of equivalent Unity GUIDs or dependencies.
// Never write the local scan to the signed metadata or chunk cache.
export async function reviewGuestSavedWork(current, incoming, signal, captureRecheck) {
  throwIfDownloadCancelled(signal);
  let local, recheck;
  try {
    ({ manifest: local, assertSourceUnchanged: recheck } = await buildManifest({
      projectRoot: current.activePath,
      projectUuid: current.projectUuid,
      baselineRevision: current.baselineRevision,
      chunkSize: current.manifest.chunkSize,
      checkPublicationBudget: true,
      signal,
      retainSourceCheck: typeof captureRecheck === "function",
      store: { put() {} },
    }));
  } catch {
    throwIfDownloadCancelled(signal);
    // A changing source, unsupported local package or unreadable file does
    // not turn into a false "no edits" result. The existing receive path
    // still preserves the old folder and can be declined explicitly.
    return { state: "unavailable" };
  }
  throwIfDownloadCancelled(signal);
  const fingerprints = manifest => new Map(manifest.files.map(file => [file.path, file.fileHash]));
  const base = fingerprints(current.manifest);
  const ours = fingerprints(local);
  const theirs = fingerprints(incoming);
  const paths = new Set([...base.keys(), ...ours.keys()]);
  let localOnly = 0;
  let sameAsHost = 0;
  let differentOnBoth = 0;
  for (const path of paths) {
    const original = base.get(path);
    const saved = ours.get(path);
    const proposed = theirs.get(path);
    if (saved === original) continue;
    if (saved === proposed) sameAsHost++;
    else if (proposed === original) localOnly++;
    else differentOnBoth++;
  }
  // Only counts cross the local bridge: private, unpublished filenames
  // and content are not included in transfer diagnostics or review events.
  captureRecheck?.(recheck);
  return { state: "compared", localOnly, sameAsHost, differentOnBoth };
}
