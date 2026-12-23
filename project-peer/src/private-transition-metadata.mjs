// Canonical signed payload and bounds shared by private transport writers/readers.
import {validateDescriptor} from "./descriptor.mjs";
import {validateManifest,uniqueManifestChunks} from "./manifest.mjs";
import {hasExactOwnKeys} from "./exact-keys.mjs";
import {assertPublicationMetadataFits} from "./publication-metadata.mjs";
import {fail} from "./errors.mjs";

export function assertPrivateTransitionMetadata(descriptor, manifest) {
  if (!hasExactOwnKeys(descriptor, ["descriptorSchemaVersion","projectId","projectUuid","baselineRevision",
      "manifestHash","unityVersion","teamForgePackageVersion","realtimeProtocolVersion","transferProtocolVersion",
      "manifestSchemaVersion","ownerKeyId","ownerPublicKey","publisherKeyId","publisherPublicKey",
      "publisherAuthorization","baselineSignature","descriptorHash"]) ||
      !hasExactOwnKeys(manifest, ["manifestSchemaVersion","projectUuid","baselineRevision","chunkSize","totalFiles",
        "totalBytes","totalChunks","files","manifestHash"])) {
    fail("invalid_checkpoint_record", "Only canonical signed publication fields can be transferred.");
  }
  validateDescriptor(descriptor);
  validateManifest(manifest, { expectedProjectUuid: descriptor.projectUuid, expectedManifestHash: descriptor.manifestHash });
  if (descriptor.baselineRevision !== manifest.baselineRevision ||
      manifest.files.some(file => !hasExactOwnKeys(file, ["path","size","fileHash","chunks","kind","executable","script"]) ||
        file.chunks.some(chunk => !hasExactOwnKeys(chunk, ["hash","size","offset"])))) {
    fail("invalid_checkpoint_record", "Only canonical signed publication fields can be transferred.");
  }
  assertPublicationMetadataFits({ descriptor, manifest });
  const chunks = uniqueManifestChunks(manifest);
  // Bound both disk transfer and expanded materialization, including
  // repeated file references to the same chunks.
  if (chunks.length > 65_536 || manifest.totalBytes > 1024 ** 3)
    fail("checkpoint_storage_budget", "Candidate exceeds the bounded local bundle size.");
  return chunks;
}
