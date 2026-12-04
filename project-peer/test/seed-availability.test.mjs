import assert from "node:assert/strict";
import test from "node:test";
import { SeedAvailability } from "../src/seed-availability.mjs";

test("Seed audit rotates with a ceiling on chunks and signed bytes per pass (#666)", async () => {
  for (const { size, batch } of [{ size: 65_536, batch: 64 }, { size: 4_194_304, batch: 8 }]) {
    const chunks = Array.from({ length: batch + 1 }, (_, index) => ({ hash: String(index), size }));
    const calls = [];
    const availability = new SeedAvailability(chunks, {
      async has(hash, expectedSize, verify) {
        calls.push({ hash, size: expectedSize, verify });
        return hash !== String(batch);
      },
    });
    await availability.refresh(() => true);
    assert.deepEqual(calls, chunks.slice(0, batch).map((chunk) => ({ ...chunk, verify: true })));
    await availability.refresh(() => true);
    assert.equal(calls[batch].hash, String(batch), "the next pass starts with the deferred chunk");
    assert.equal(availability.snapshot().availableChunkCount, batch);
  }
});

test("unreadable chunks stay unavailable and disconnected reads cannot restore availability (#666)", async () => {
  let isConnected = true;
  let attempt = 0;
  const availability = new SeedAvailability([{ hash: "required", size: 65_536 }], {
    async has() {
      attempt += 1;
      if (attempt === 1) throw Object.assign(new Error("Storage read denied"), { code: "EACCES" });
      if (attempt === 2) isConnected = false;
      return true;
    },
  });
  const isCurrent = () => isConnected;
  await availability.refresh(isCurrent, { full: true });
  assert.deepEqual(availability.snapshot(), { availableChunkCount: 0, totalChunkCount: 1 });
  await availability.refresh(isCurrent);
  assert.equal(availability.snapshot().availableChunkCount, 0);
  await availability.refresh(isCurrent);
  assert.equal(attempt, 2);
  isConnected = true;
  await availability.refresh(isCurrent);
  assert.equal(availability.snapshot().availableChunkCount, 1);
});

test("a stale Seed audit cannot undo a newer verified cache write (#675)", { timeout: 5_000 }, async () => {
  const chunk = { hash: "required", size: 65_536 };
  const readStarted = Promise.withResolvers();
  const heldRead = Promise.withResolvers();
  const checks = [];
  const availability = new SeedAvailability([chunk], {
    async has(hash, expectedSize, verify) {
      checks.push({ hash, size: expectedSize, verify });
      if (checks.length === 1) {
        readStarted.resolve();
        return heldRead.promise;
      }
      return false;
    },
  });
  const isCurrent = () => true;

  const staleAudit = availability.refresh(isCurrent);
  await readStarted.promise;
  try {
    availability.recordVerifiedWrite(chunk.hash);
    assert.equal(availability.snapshot().availableChunkCount, 1);
  } finally {
    heldRead.resolve(false);
    await staleAudit;
  }
  assert.equal(availability.snapshot().availableChunkCount, 1,
    "the in-flight absence check predates the verified write");

  await availability.refresh(isCurrent);
  assert.equal(availability.snapshot().availableChunkCount, 0,
    "a fresh absence check must still mark the chunk unavailable");
  assert.deepEqual(checks, Array.from({ length: 2 }, () => ({ ...chunk, verify: true })));
});
