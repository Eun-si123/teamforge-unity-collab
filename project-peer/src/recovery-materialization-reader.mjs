// Operation-local reader for sequential detached materialization. Retain
// actual verified bytes only when a later output chunk can reuse them.
// Consumers must treat returned buffers as read-only. Never share this
// cache with analysis, capture, activation or another recovery operation.
import { fail, throwIfDownloadCancelled } from "./errors.mjs";

export function createRecoveryMaterializationReader(store, files, signal, {
  maxBytes = 16 * 1024 * 1024, maxEntries = 128,
} = {}) {
  const remaining = new Map();
  for (const file of files) {
    throwIfDownloadCancelled(signal);
    for (const chunk of file.chunks)
      remaining.set(chunk.hash,(remaining.get(chunk.hash)??0)+1);
  }
  // Keep no occurrence map for unique chunks. Those are streamed once.
  for (const [hash,count] of remaining) if (count===1) remaining.delete(hash);
  const cache = new Map();
  let retainedBytes = 0;
  const metrics = {storeReads:0,storeReadBytes:0,reusedReads:0,reusedBytes:0,
    peakRetainedBytes:0,peakRetainedChunks:0,evictions:0};
  function remove(hash) {
    const bytes=cache.get(hash);
    if (!bytes) return;
    retainedBytes-=bytes.length;
    cache.delete(hash);
  }
  return {
    metrics,
    async read(hash,size) {
      throwIfDownloadCancelled(signal);
      const cached=cache.get(hash);
      let bytes;
      if (cached) {
        if (cached.length!==size) fail("invalid_stored_chunk","Cached recovery chunk size differs from its manifest.");
        bytes=cached;
        metrics.reusedReads++;
        metrics.reusedBytes+=size;
      } else {
        // The underlying ChunkStore verifies the opened bytes, size and
        // SHA256. Do not substitute a cached successful has() assertion.
        bytes=await store.read(hash,size);
        throwIfDownloadCancelled(signal);
        metrics.storeReads++;
        metrics.storeReadBytes+=bytes.length;
      }
      const count=remaining.get(hash);
      if (count===undefined || count<=1) {
        remove(hash);
        remaining.delete(hash);
        return bytes;
      }
      remaining.set(hash,count-1);
      if (cached) {
        // Refresh LRU order without retaining a second allocation.
        cache.delete(hash);
        cache.set(hash,cached);
      } else if (bytes.length<=maxBytes && maxEntries>0) {
        while (cache.size && (cache.size>=maxEntries || retainedBytes+bytes.length>maxBytes)) {
          remove(cache.keys().next().value);
          metrics.evictions++;
        }
        // Copy the view into an exact-size buffer so retained-byte accounting
        // doesn't hide the extra capacity of a bounded ChunkStore read.
        const retained=Buffer.allocUnsafeSlow(bytes.length);
        bytes.copy(retained);
        cache.set(hash,retained);
        retainedBytes+=retained.length;
        metrics.peakRetainedBytes=Math.max(metrics.peakRetainedBytes,retainedBytes);
        metrics.peakRetainedChunks=Math.max(metrics.peakRetainedChunks,cache.size);
      }
      return bytes;
    },
    clear() {cache.clear();remaining.clear();retainedBytes=0;},
  };
}
