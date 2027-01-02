// A detached snapshot of one exact signed revision's locally saved Unity
// content, not a signed Active, migration, merge, backup of every file, or join.
import { link, lstat, mkdir, mkdtemp, readdir, realpath, rm, unlink, writeFile } from "node:fs/promises";
import path from "node:path";
import { ChunkStore } from "./content-store.mjs";
import { fail, throwIfDownloadCancelled } from "./errors.mjs";
import { assertNoRedirectedDirectorySegments, isPathInsideOrEqual } from "./filesystem-safety.mjs";
import { materializeProjectFiles } from "./managed-project.mjs";
import { createRecoveryMaterializationReader } from "./recovery-materialization-reader.mjs";
import { captureSavedProjectSnapshot, rejectProjectIdentity } from "./saved-project-snapshot.mjs";
import { sha256 } from "./hash.mjs";
import { readPublicationMetadata } from "./publication-metadata.mjs";
import { assertUnityProjectDescriptorUnchanged, readUnityProjectDescriptor } from "./unity-project-descriptor.mjs";

function sameSelection(one, two) {
  // Current may advance during capture; that alone is not a different copy.
  return path.relative(one.activePath, two.activePath) === "" &&
    ["projectUuid", "activeRevision", "activeUnityVersion", "activeManifestHash", "descriptorHash"]
      .every(key => one[key] === two[key]);
}

async function directoryIdentity(directory) {
  await assertNoRedirectedDirectorySegments(directory);
  const info = await lstat(directory, { bigint: true });
  if (!info.isDirectory() || info.isSymbolicLink() || path.relative(directory, await realpath(directory)) !== "")
    fail("saved_copy_output_changed", "The detached copy destination is no longer the selected ordinary directory.");
  return { dev: info.dev, ino: info.ino };
}
const sameDirectory = (one, two) => one.dev === two.dev && one.ino === two.ino;
// Creating/removing a hard link changes ctime and nlink, not these fields.
const sameReportFile = (one, two) => one.ino > 0n && two.isFile() &&
  ["dev", "ino", "birthtimeNs", "mtimeNs", "size", "mode"].every(key => one[key] === two[key]);

export async function createDetachedSavedCopy({ selected, outputParent, verify, signal, onCommitStart }) {
  throwIfDownloadCancelled(signal);
  const source = selected.result;
  // The caller is the existing signed local-revision verifier, not a wire
  // payload. Recheck the exact descriptor digest before and after capture.
  const { descriptor, digest } = await readUnityProjectDescriptor(source.activePath, {
    expectedProjectUuid: source.projectUuid, expectedUnityVersion: source.activeUnityVersion, required: true,
  });
  if (descriptor.baselineRevision !== source.activeRevision || descriptor.manifestHash !== source.activeManifestHash ||
      descriptor.descriptorHash !== source.descriptorHash)
    fail("saved_copy_source_changed", "The selected revision changed before capture.");
  const parentIdentity = await directoryIdentity(outputParent);
  throwIfDownloadCancelled(signal);
  const output = await mkdtemp(path.join(outputParent, "TeamForge-SavedCopy-"));
  let outputIdentity, outputChanged = false;
  const cache = path.join(output, "temporary-chunks");
  const candidatePath = path.join(output, "candidate");
  async function ensureOwnedOutput() {
    try {
      if (!outputIdentity || !sameDirectory(parentIdentity, await directoryIdentity(outputParent)) ||
          !sameDirectory(outputIdentity, await directoryIdentity(output)))
        fail("saved_copy_output_changed", "The detached copy destination changed during capture.");
    } catch {
      outputChanged = true;
      fail("saved_copy_output_changed", "The detached copy destination changed during capture.");
    }
  }
  try {
    outputIdentity = await directoryIdentity(output);
    await ensureOwnedOutput();
    await mkdir(cache);
    const cacheIdentity = await directoryIdentity(cache);
    const chunks = new ChunkStore(cache);
    const checkCache = async () => {
      await ensureOwnedOutput();
      try {
        if (!sameDirectory(cacheIdentity, await directoryIdentity(cache)))
          fail("saved_copy_output_changed", "The detached temporary chunk directory changed.");
      } catch {
        outputChanged = true;
        fail("saved_copy_output_changed", "The detached temporary chunk directory changed.");
      }
    };
    // These ordinary-path/identity checks catch observed relocations; they
    // are not a native OS handle lock against simultaneous hostile renames.
    const snapshot = await captureSavedProjectSnapshot({
      projectRoot: source.activePath, projectUuid: source.projectUuid, baselineRevision: source.activeRevision,
      signedManifest: selected.manifest, signedStore: selected.managed.chunkStore, signal,
      localStore: {
        async put(bytes, hash) { await checkCache(); return chunks.put(bytes, hash); },
        async read(hash, size) { await checkCache(); return chunks.read(hash, size); },
      },
    });
    rejectProjectIdentity(snapshot.manifest.files);
    await ensureOwnedOutput();
    const reader = createRecoveryMaterializationReader(snapshot.combinedStore, snapshot.manifest.files, signal);
    try { await materializeProjectFiles(candidatePath, snapshot.manifest, reader, signal); }
    finally { reader.clear(); }
    const candidateIdentity = await directoryIdentity(candidatePath);
    await ensureOwnedOutput();
    await checkCache();
    await rm(cache, { recursive: true, force: true });
    throwIfDownloadCancelled(signal);
    const report = {
      schemaVersion: 1, state: "unvalidated_saved_copy",
      sourceRevision: source.activeRevision, sourceManifestHash: source.activeManifestHash, sourceDescriptorHash: source.descriptorHash,
      snapshotManifestHash: snapshot.manifest.manifestHash,
      files: snapshot.manifest.totalFiles, bytes: snapshot.manifest.totalBytes,
      // This count is the existing path-policy's count of intentionally
      // excluded imported assets with .meta files, not all excluded paths.
      omittedImportedAssets: snapshot.omitted.count,
      captureStorage: snapshot.captureStorage,
      savedUnityContentOnly: true, includesUnsavedChanges: false, requiresUnityReview: true,
    };
    const pending = path.join(output, "saved-copy.pending.json");
    const reportBytes = Buffer.from(JSON.stringify(report, null, 2) + "\n");
    await writeFile(pending, reportBytes, { flag: "wx", mode: 0o600, flush: true });
    const reportHash = sha256(reportBytes);
    async function checkReport(file) {
      const saved = await readPublicationMetadata(file, reportBytes.length, { includeDigest: true });
      if (saved.digest !== reportHash) fail("saved_copy_output_changed", "The detached report changed during copying.");
      return saved.information;
    }
    let pendingIdentity;
    try {
      pendingIdentity = await checkReport(pending);
      if (pendingIdentity.ino <= 0n)
        fail("saved_copy_output_changed", "The pending detached report identity could not be established.");
    } catch {
      outputChanged = true;
      fail("saved_copy_output_changed", "The pending detached report could not be verified.");
    }
    async function checkOwnedReport(file) {
      if (!sameReportFile(pendingIdentity, await checkReport(file)))
        fail("saved_copy_output_changed", "The detached report file identity changed during copying.");
    }
    async function retirePending() {
      await ensureOwnedOutput();
      await checkOwnedReport(pending);
      await unlink(pending);
    }
    // Source can be saved during materialization. Reject observed source
    // changes and reverify the exact signed revision with its current state
    // trust; a successor may have activated while the selected copy remains.
    try {
      const latest = await verify();
      if (!sameSelection(source, latest.result))
        fail("saved_copy_source_changed", "The selected signed revision changed during copying.");
      await snapshot.assertSourceUnchanged(signal);
      await assertUnityProjectDescriptorUnchanged({ projectRoot: source.activePath, expectedDigest: digest });
    } catch (error) {
      throwIfDownloadCancelled(signal);
      if (["source_changed", "unity_descriptor_changed", "local_open_unavailable", "invalid_unity_descriptor", "unity_descriptor_missing"].includes(error?.code))
        fail("saved_copy_source_changed", "The selected saved work or signed revision changed during copying.");
      throw error;
    }
    await ensureOwnedOutput();
    try {
      if (!sameDirectory(candidateIdentity, await directoryIdentity(candidatePath)))
        fail("saved_copy_output_changed", "The detached candidate directory changed during copying.");
      await assertNoRedirectedDirectorySegments(path.join(candidatePath, "ProjectSettings"));
      if ((await readdir(path.join(candidatePath, "ProjectSettings"))).some(name =>
          /^teamforgeproject\.json(?:\.lock)?$/iu.test(name)))
        fail("saved_copy_output_changed", "A detached candidate unexpectedly contains an Active identity.");
      await checkOwnedReport(pending);
      try {
        await lstat(path.join(output, "saved-copy.json"));
        fail("saved_copy_output_changed", "A detached completion report already exists.");
      } catch (error) { if (error?.code !== "ENOENT") throw error; }
    } catch (error) {
      outputChanged = true; // Do not recursively remove unexpected replacement data.
      fail("saved_copy_output_changed", "The detached candidate or report changed during copying.");
    }
    throwIfDownloadCancelled(signal);
    // Only the committed report makes the already materialized folder a
    // completed result. No launch or Active pointer can be issued here.
    onCommitStart?.();
    const completed = path.join(output, "saved-copy.json");
    // Match the publication/descriptor create-new pattern: an independently
    // created report between checks must never be replaced by our commit.
    try { await link(pending, completed); }
    catch (error) {
      outputChanged = true; // Preserve any independently created output.
      try { await retirePending(); }
      catch { fail("saved_copy_output_changed", "The detached report could not be committed or safely retired; the incomplete output was preserved."); }
      if (error?.code === "EEXIST")
        fail("saved_copy_output_changed", "An independently created detached report was preserved.");
      fail("saved_copy_commit_unavailable", "The selected storage could not safely commit the detached report without replacing an existing file. No copy was confirmed.");
    }
    try {
      await ensureOwnedOutput(); await checkOwnedReport(completed);
      await retirePending(); await checkOwnedReport(completed);
    } catch {
      outputChanged = true;
      fail("saved_copy_output_changed", "The completed detached report or its temporary name could not be verified.");
    }
    return { state: report.state, output, sourceRevision: report.sourceRevision,
      sourceDescriptorHash: report.sourceDescriptorHash, files: report.files, bytes: report.bytes,
      omittedImportedAssets: report.omittedImportedAssets, requiresUnityReview: true };
  } catch (error) {
    // Never remove a replaced path or a directory whose identity is not
    // provable. That can leave incomplete staging for manual inspection.
    if (outputChanged) throw error;
    // Exclusive creation detected unexpected existing data. Do not assume
    // every descendant of our unique parent remains owned by this operation.
    if (error?.code === "EEXIST" || (["ENOTDIR", "EISDIR"].includes(error?.code) &&
        typeof error.path === "string" && isPathInsideOrEqual(output, path.resolve(error.path))))
      fail("saved_copy_output_changed", "An unexpected existing detached output entry was preserved.");
    try {
      await ensureOwnedOutput();
      if (parentIdentity.ino === 0n || outputIdentity.ino === 0n)
        fail("saved_copy_output_changed", "The incomplete output identity could not be established.");
      await rm(output, { recursive: true, force: true });
    } catch {
      fail("recovery_cleanup_failed", "Incomplete saved-copy staging could not be removed safely. The original project was not changed.");
    }
    throwIfDownloadCancelled(signal);
    if (["source_changed", "unity_descriptor_changed"].includes(error?.code))
      fail("saved_copy_source_changed", "The selected saved files changed during copying.");
    throw error;
  }
}
