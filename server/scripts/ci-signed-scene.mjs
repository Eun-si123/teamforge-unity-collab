import { mkdir, writeFile } from "node:fs/promises";
import path from "node:path";
import { ProjectPeerEngine } from "../../project-peer/src/project-peer.mjs";
import { ChunkStore } from "../../project-peer/src/content-store.mjs";
import { buildManifest } from "../../project-peer/src/manifest.mjs";
import { createDescriptor } from "../../project-peer/src/descriptor.mjs";
import { createUnityProject } from "../../project-peer/test/helpers.mjs";

// Both Editors use the same saved native seed and owner. Each version gets
// its own signed manifest, managed store and approved pointer.
export async function signGeneration(root, request, sceneBytes, metaBytes, { projectId, projectUuid, baselineRevision, ownerIdentity,
  managedRoot = path.join(root, "managed") }) {
  const sourceRoot = path.join(root, "source");
  const assetFiles = { [request.scenePath]: sceneBytes, [request.scenePath + ".meta"]: metaBytes };
  if (baselineRevision === 2) assetFiles["Assets/GenerationB.txt"] = "Signed fixture version B\n";
  await createUnityProject(sourceRoot, { unityVersion: request.unityVersion, assetFiles });
  const engine = new ProjectPeerEngine({ managedRoot });
  await engine.ensureProject({ projectId, projectUuid });
  const metadataRoot = engine.metadataRoot(projectUuid);
  const store = new ChunkStore(path.join(metadataRoot, "chunks"));
  const { manifest } = await buildManifest({ projectRoot: sourceRoot, projectUuid, baselineRevision, store });
  const descriptor = createDescriptor({
    projectId, projectUuid, baselineRevision, manifestHash: manifest.manifestHash,
    unityVersion: request.unityVersion, ownerIdentity,
  });
  for (const [directory, hash, value] of [
    ["manifests", manifest.manifestHash, manifest], ["descriptors", descriptor.descriptorHash, descriptor],
  ]) {
    await mkdir(path.join(metadataRoot, directory), { recursive: true });
    await writeFile(path.join(metadataRoot, directory, hash + ".json"), JSON.stringify(value));
  }
  await writeFile(engine.publishedPointerPath(projectUuid), JSON.stringify({
    schemaVersion: 1, projectUuid, baselineRevision, manifestHash: manifest.manifestHash,
    descriptorHash: descriptor.descriptorHash, ownerKeyId: descriptor.ownerKeyId, approvedAtUnixMs: Date.now(),
  }));
  return descriptor;
}
