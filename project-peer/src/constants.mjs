export const PRODUCT_VERSION = "0.5.1";
export const REALTIME_PROTOCOL_VERSION = 1;
export const TRANSFER_PROTOCOL_VERSION = 1;
export const MANIFEST_SCHEMA_VERSION = 1;
export const DEFAULT_CHUNK_SIZE = 1_048_576;
export const MINIMUM_CHUNK_SIZE = 65_536;
export const MAXIMUM_CHUNK_SIZE = 4_194_304;
export const DEFAULT_TRANSFER_BASE_PATH = "/teamforge-transfer/v1";
// Every file of a Project takes some 300 bytes of its Manifest, and every asset has a .meta file too.
// This holds about 50,000 files; at 2 MiB a Project with one large asset pack could not be shared.
export const SIGNED_PUBLICATION_METADATA_LIMIT_BYTES = 16_777_216;
// What Guests from before that can read. Within it the Manifest is saved the way they expect.
export const EARLIER_PUBLICATION_METADATA_LIMIT_BYTES = 2_097_152;
// A Manifest and its Descriptor together in one private record, no more than the Windows store takes.
export const MAXIMUM_PRIVATE_RECORD_BYTES = 16_777_216;
export const SHA256_PATTERN = /^[0-9a-f]{64}$/;
export const UUID_PATTERN =
  /^[0-9a-f]{8}-[0-9a-f]{4}-[1-8][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;

export const DOWNLOAD_STATES = Object.freeze({
  Discovering: "Discovering",
  Downloading: "Downloading",
  Materializing: "Materializing",
  Verifying: "Verifying",
  AwaitingTrust: "AwaitingTrust",
  Activating: "Activating",
  Complete: "Complete",
  BaselineUnavailable: "BaselineUnavailable",
  DirectTransferUnavailable: "DirectTransferUnavailable",
  Rejected: "Rejected",
});
