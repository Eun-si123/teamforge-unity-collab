// Read only the canonical top-level Unity metadata identity fields from
// verified chunks. This is not a YAML parser or dependency/fileID validator.
import { createHash } from "node:crypto";
import { fail, throwIfDownloadCancelled } from "./errors.mjs";

export function isAssetMetadata(file) {
  return /^(Assets|Packages)\//u.test(file.path) && file.path.endsWith(".meta");
}

async function readGuid(file, store, signal) {
  const hash = createHash("sha256");
  const decoder = new TextDecoder("utf-8", { fatal: true });
  let prefix = "", truncated = false, validText = true, size = 0;
  let versions = 0, guids = 0, guid = null, invalid = false;
  let importerCount = 0, modelImporter = false;
  function line() {
    const value = prefix.replace(/\r$/u, "");
    if (/^[A-Za-z][A-Za-z0-9]*Importer:/u.test(value)) {
      importerCount++;
      if (!truncated && value.trimEnd() === "ModelImporter:") modelImporter = true;
    }
    if (value.startsWith("fileFormatVersion:")) {
      versions++;
      if (truncated || value !== "fileFormatVersion: 2") invalid = true;
    }
    if (value.startsWith("guid:")) {
      guids++;
      const match = !truncated && /^guid: ([0-9a-fA-F]{32})$/u.exec(value);
      if (!match || /^0{32}$/u.test(match[1])) invalid = true;
      else guid = match[1].toLowerCase();
    }
    prefix = "";
    truncated = false;
  }
  function consume(text) {
    // Only header fields matter; do not retain arbitrarily large importer
    // lines, including userData or generated platform settings.
    let start = 0;
    while (start < text.length) {
      const newline = text.indexOf("\n", start);
      const end = newline < 0 ? text.length : newline;
      const remaining = 128 - prefix.length;
      if (end - start > remaining) truncated = true;
      prefix += text.slice(start, Math.min(end, start + remaining));
      if (newline < 0) break;
      line();
      start = newline + 1;
    }
  }
  for (const chunk of file.chunks) {
    throwIfDownloadCancelled(signal);
    const bytes = await store.read(chunk.hash, chunk.size);
    size += bytes.length;
    hash.update(bytes);
    if (validText) {
      try { consume(decoder.decode(bytes, { stream: true })); }
      catch (error) { if (!(error instanceof TypeError)) throw error; validText = false; }
    }
  }
  throwIfDownloadCancelled(signal);
  if (size !== file.size || hash.digest("hex") !== file.fileHash)
    fail("file_verification_failed", "Asset metadata differs from its verified Manifest entry.");
  if (validText) {
    try { consume(decoder.decode()); }
    catch (error) { if (!(error instanceof TypeError)) throw error; validText = false; }
  }
  line();
  return validText && !invalid && versions === 1 && guids === 1 && guid
    ? { guid, modelImporter: modelImporter && importerCount === 1 } : { reason: "unrecognized_metadata_identity" };
}

// Hash equality remains useful when old cache bytes are no longer available.
// Do not call such an identity verified; keep the explicit coverage result.
export async function inspectRecoveryAssetIdentities(manifests, store, signal) {
  const byHash = new Map();
  const snapshots = {};
  for (const [name, manifest] of Object.entries(manifests)) {
    const identities = new Map(), modelSources = new Set(), unidentified = [];
    for (const file of manifest.files) {
      if (!isAssetMetadata(file)) continue;
      throwIfDownloadCancelled(signal);
      let identity = byHash.get(file.fileHash);
      if (!identity) {
        try {
          identity = await readGuid(file, store, signal);
          byHash.set(file.fileHash, identity);
        } catch (error) {
          if (!["chunk_unavailable", "invalid_stored_chunk"].includes(error.code)) throw error;
          identity = { reason: "metadata_bytes_unavailable" };
          // Another retained snapshot might have the same verified bytes
          // stored in a different chunk layout; do not cache this failure.
        }
      }
      if (identity.guid) {
        identities.set(file.path, identity.guid);
        if (identity.modelImporter) modelSources.add(file.path);
      }
      else unidentified.push({ path: file.path, reason: identity.reason });
    }
    snapshots[name] = { identities, unidentified, modelSources };
  }
  return { snapshots, byHash };
}

export function duplicateAssetGuids(identities) {
  const grouped = new Map();
  for (const [file, guid] of identities) {
    if (!grouped.has(guid)) grouped.set(guid, []);
    grouped.get(guid).push(file);
  }
  return [...grouped].filter(([, paths]) => paths.length > 1)
    .map(([guid, paths]) => ({ guid, paths: paths.sort() }))
    .sort((a, b) => a.guid.localeCompare(b.guid));
}
