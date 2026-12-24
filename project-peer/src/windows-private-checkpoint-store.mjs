import { MAXIMUM_CHUNK_SIZE, SHA256_PATTERN } from "./constants.mjs";
import { sha256 } from "./hash.mjs";
import { fail } from "./errors.mjs";

// Adapter for the existing Unity manifest builder and shared content
// verifier. Caller owns the identity-bound native helper and lifecycle.
// No paths or general filesystem operations cross this interface.
export function createWindowsPrivateCheckpointStore(client,{writeBudgetBytes}={}) {
  if(!client || typeof client.readChunk!=="function" || typeof client.putChunk!=="function" ||
      (writeBudgetBytes!==undefined && (!Number.isSafeInteger(writeBudgetBytes) ||
       writeBudgetBytes<1 || writeBudgetBytes>1024**3)))
    fail("invalid_checkpoint_record","A bound helper and bounded private storage limit are required.");
  let written=0;
  return Object.freeze({
    async put(data,expectedHash) {
      if(writeBudgetBytes===undefined) fail("checkpoint_storage_read_only","Private checkpoint storage is read only.");
      if(!(data instanceof Uint8Array) || data.byteLength<1 || data.byteLength>MAXIMUM_CHUNK_SIZE)
        fail("invalid_checkpoint_record","Invalid private chunk.");
      const bytes=Buffer.from(data);
      const hash=sha256(bytes);
      if(expectedHash!==undefined && expectedHash!==hash)
        fail("checkpoint_content_changed","Private checkpoint content failed verification.");
      if(written+bytes.length>writeBudgetBytes)
        fail("checkpoint_storage_budget","Private checkpoint exceeds the local chunk budget.");
      written+=bytes.length; // Count attempts, including repeats; never refund an uncertain write.
      await client.putChunk(hash,bytes);
      return hash;
    },
    async read(hash,size) {
      if(typeof hash!=="string" || !SHA256_PATTERN.test(hash) || !Number.isSafeInteger(size) || size<1 || size>MAXIMUM_CHUNK_SIZE)
        fail("invalid_checkpoint_record","Invalid private chunk.");
      return client.readChunk(hash,size);
    },
  });
}
