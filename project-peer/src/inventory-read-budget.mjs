// Limits only verified HTTP inventory reads. Chunk serving, local inventory
// and the Seed's background availability audits do not use this budget.
const MAX_INVENTORY_READS = 2;

export class InventoryReadBudget {
  #running = 0;
  #waiters = new Set();

  async #acquire(signal) {
    signal?.throwIfAborted();
    await new Promise((resolve, reject) => {
      const waiter = { signal, resolve, onAbort: () => {
        if (!this.#waiters.delete(waiter)) return;
        reject(signal.reason);
        this.#grant();
      } };
      signal?.addEventListener("abort", waiter.onAbort, { once: true });
      this.#waiters.add(waiter);
      this.#grant();
    });
  }

  #grant() {
    while (this.#running < MAX_INVENTORY_READS && this.#waiters.size > 0) {
      const waiter = this.#waiters.values().next().value;
      this.#waiters.delete(waiter);
      waiter.signal?.removeEventListener("abort", waiter.onAbort);
      this.#running += 1;
      waiter.resolve();
    }
  }

  async #checked(hash, signal, verify, retireQueuedSibling) {
    await this.#acquire(signal);
    try {
      // An abort may land after this request was granted a slot.
      signal.throwIfAborted();
      const present = await verify(hash);
      signal.throwIfAborted();
      return present;
    } catch (error) {
      retireQueuedSibling?.(error);
      throw error;
    } finally {
      // An HTTP request may finish before an already-started cache read.
      // Keep its lease until the original read and verification actually settle.
      this.#running -= 1;
      this.#grant();
    }
  }

  async collect(hashes, signal, verify) {
    const failure = new AbortController();
    const readSignal = signal ? AbortSignal.any([signal, failure.signal]) : failure.signal;
    const retireQueuedSibling = (error) => failure.abort(error);
    const available = [];
    const collectBatch = async (batch) => {
      // Observe every rejection, then consume in input order. With two
      // reads, failure of the first cancels a sibling still in the queue
      // before releasing the slot. An already-started read keeps its lease.
      const reads = batch.map((hash, index) => this.#checked(
        hash, readSignal, verify, index === 0 ? retireQueuedSibling : undefined,
      ).then((value) => ({ ok: true, value }), (error) => ({ ok: false, error })));
      for (const [index, read] of reads.entries()) {
        const result = await read;
        if (!result.ok) throw result.error;
        if (result.value) available.push(batch[index]);
      }
    };
    let batch = [];
    for (const hash of hashes) {
      signal?.throwIfAborted();
      batch.push(hash);
      if (batch.length === MAX_INVENTORY_READS) {
        await collectBatch(batch);
        batch = [];
      }
    }
    if (batch.length > 0) await collectBatch(batch);
    return available.sort();
  }
}
