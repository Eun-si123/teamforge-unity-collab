import { createHash } from "node:crypto";
import { fail } from "./errors.mjs";

// Shared integrity check for a previously validated manifest. The storage
// backend independently validates each addressed chunk. This also checks
// the complete reconstructed file, including empty files, in order.
export async function verifyPrivateCheckpointContent(manifest,store,signal) {
  for(const file of manifest.files){
    signal?.throwIfAborted();
    let size=0;
    const digest=createHash("sha256");
    for(const chunk of file.chunks){
      signal?.throwIfAborted();
      const data=await store.read(chunk.hash,chunk.size);
      size+=data.length;
      digest.update(data);
    }
    if(size!==file.size || digest.digest("hex")!==file.fileHash)
      fail("checkpoint_content_changed","Private checkpoint content failed verification.");
  }
}
