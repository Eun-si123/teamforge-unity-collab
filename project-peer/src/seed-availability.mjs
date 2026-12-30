// Scan the signed cache once on registration, then rotate through bounded
// batches. A healthy sweep visits every chunk even when some remain missing.
export const SEED_AUDIT_INTERVAL_MS = 1_000;
const SEED_AUDIT_MAX_CHUNKS = 64;
const SEED_AUDIT_MAX_BYTES = 32 * 1024 * 1024;

export class SeedAvailability {
  #unverified;
  #cursor = 0;
  #checking;

  constructor(chunks, store) {
    this.chunks = chunks;
    this.store = store;
    this.#unverified = new Set(chunks.map(chunk => chunk.hash));
  }

  snapshot() {
    return {
      totalChunkCount: this.chunks.length,
      availableChunkCount: this.chunks.length - this.#unverified.size,
    };
  }

  // The hashes that the last look at each chunk found to be good.
  verifiedHashes() {
    return this.chunks.map(chunk => chunk.hash).filter(hash => !this.#unverified.has(hash)).sort();
  }

  // Called only for a signed Manifest chunk after a verified cache write.
  recordVerifiedWrite(hash) {
    if (this.#checking?.hash === hash) this.#checking.verifiedByWrite = true;
    this.#unverified.delete(hash);
  }

  async refresh(isCurrent, { full = false } = {}) {
    const maxChunks = full ? this.chunks.length : Math.min(this.chunks.length, SEED_AUDIT_MAX_CHUNKS);
    const maxBytes = full ? Infinity : SEED_AUDIT_MAX_BYTES;
    let bytes = 0;
    for (let visited = 0; visited < maxChunks && isCurrent(); visited += 1) {
      const chunk = this.chunks[this.#cursor];
      if (bytes + chunk.size > maxBytes) break;
      bytes += chunk.size;
      // The Seed schedules only one audit at a time, alongside cache writes.
      const check = { hash: chunk.hash, verifiedByWrite: false };
      this.#checking = check;
      // A locally unreadable chunk is unavailable until a later successful
      // hash check. The audit does not repair, delete or republish data.
      let usable;
      try {
        usable = await this.store.has(chunk.hash, chunk.size, true);
      } catch {
        usable = false;
      }
      this.#checking = undefined;
      if (!isCurrent()) return;
      // A write verified while this check was in flight is newer evidence.
      if (usable || check.verifiedByWrite) this.#unverified.delete(chunk.hash);
      else this.#unverified.add(chunk.hash);
      this.#cursor = (this.#cursor + 1) % this.chunks.length;
    }
  }
}
