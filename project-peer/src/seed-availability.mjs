// Scan the signed cache once on registration, then rotate through bounded
// batches. A healthy sweep visits every chunk even when some remain missing.
export const SEED_AUDIT_INTERVAL_MS = 1_000;
const SEED_AUDIT_MAX_CHUNKS = 64;
const SEED_AUDIT_MAX_BYTES = 32 * 1024 * 1024;

export class SeedAvailability {
  #missing = new Set();
  #cursor = 0;

  constructor(chunks, store) {
    this.chunks = chunks;
    this.store = store;
  }

  snapshot() {
    return {
      totalChunkCount: this.chunks.length,
      availableChunkCount: this.chunks.length - this.#missing.size,
    };
  }

  async refresh(isCurrent, { full = false } = {}) {
    const maxChunks = full ? this.chunks.length : Math.min(this.chunks.length, SEED_AUDIT_MAX_CHUNKS);
    const maxBytes = full ? Infinity : SEED_AUDIT_MAX_BYTES;
    let bytes = 0;
    for (let visited = 0; visited < maxChunks && isCurrent(); visited += 1) {
      const chunk = this.chunks[this.#cursor];
      if (bytes + chunk.size > maxBytes) break;
      bytes += chunk.size;
      // A locally unreadable chunk is unavailable until a later successful
      // hash check. The audit does not repair, delete or republish data.
      let usable;
      try {
        usable = await this.store.has(chunk.hash, chunk.size, true);
      } catch {
        usable = false;
      }
      if (!isCurrent()) return;
      if (usable) this.#missing.delete(chunk.hash);
      else this.#missing.add(chunk.hash);
      this.#cursor = (this.#cursor + 1) % this.chunks.length;
    }
  }
}
