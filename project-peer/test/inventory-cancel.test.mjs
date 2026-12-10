import assert from "node:assert/strict";
import test from "node:test";
import { writeFile } from "node:fs/promises";
import { setImmediate as nextTurn } from "node:timers/promises";
import { DirectTransferServer, createTransferToken } from "../src/direct-transfer-server.mjs";
import { uniqueManifestChunks } from "../src/manifest.mjs";
import { cleanup, publicationFixture, temporaryRoot } from "./helpers.mjs";

function within(promise, milliseconds, description) {
  let timer;
  return Promise.race([
    promise,
    new Promise((_, reject) => {
      timer = setTimeout(() => reject(new Error(description)), milliseconds);
    }),
  ]).finally(() => clearTimeout(timer));
}

function holdInventoryChecks(fixture) {
  const started = Promise.withResolvers();
  const release = Promise.withResolvers();
  const aborted = Promise.withResolvers();
  const settled = Promise.withResolvers();
  const store = fixture.store;
  const originalHas = store.has.bind(store);
  const originalInventory = store.inventory.bind(store);
  const expected = uniqueManifestChunks(fixture.manifest).map(({ hash }) => hash);
  const visited = [];
  assert(expected.length >= 3, "fixture must extend past the maximum initial batch");
  store.has = async (hash, ...args) => {
    visited.push(hash);
    const checked = originalHas(hash, ...args);
    started.resolve();
    // Hold completion for every admitted read, without deferring the real
    // signed-size and hash checks or allowing the next batch to run.
    const [available] = await Promise.all([checked, release.promise]);
    return available;
  };
  store.inventory = async (hashes, options) => {
    const signal = options.signal;
    const onAbort = () => aborted.resolve([...visited]);
    signal.addEventListener("abort", onAbort, { once: true });
    try {
      return await originalInventory(hashes, options);
    } finally {
      signal.removeEventListener("abort", onAbort);
      settled.resolve();
    }
  };

  function assertInitialPrefix(hashes) {
    assert(hashes.length >= 1 && hashes.length <= 2,
      `Inventory admitted ${hashes.length} reads before cancellation; expected 1–2.`);
    assert.deepEqual(hashes, expected.slice(0, hashes.length));
  }

  return {
    release: release.resolve,
    async beforeAbort() {
      await within(started.promise, 2_000, "Inventory never began its first hash check.");
      // Drain admissions already scheduled for the first batch while all
      // started work remains held.
      await nextTurn();
      const initial = [...visited];
      assertInitialPrefix(initial);
      return initial;
    },
    async afterAbort(initial) {
      const atAbort = await within(aborted.promise, 2_000, "Seed did not abort the inventory.");
      assertInitialPrefix(atAbort);
      assert.deepEqual(atAbort.slice(0, initial.length), initial);
      assert.deepEqual(visited, atAbort, "Inventory began a new verified read after abort.");
      release.resolve();
      await within(settled.promise, 2_000, "Cancelled inventory did not settle after held reads finished.");
      assert.deepEqual(visited, atAbort, "Cancelled inventory continued hashing after abort.");
    },
  };
}

async function servingInventoryFixture(root) {
  const fixture = await publicationFixture(root, {
    assetFiles: {
      "Assets/First.bin": Buffer.from("first distinct asset"),
      "Assets/Second.bin": Buffer.from("second distinct asset"),
      "Assets/Third.bin": Buffer.from("third distinct asset"),
    },
  });
  const transferToken = createTransferToken();
  const server = new DirectTransferServer({
    host: "127.0.0.1", port: 0, projectUuid: fixture.projectUuid,
    sessionId: "editors", manifest: fixture.manifest,
    descriptor: fixture.descriptor, store: fixture.store, transferToken,
  });
  const headers = {
    authorization: `Bearer ${transferToken}`,
    "x-teamforge-project-uuid": fixture.projectUuid,
    "x-teamforge-manifest-hash": fixture.manifest.manifestHash,
    "x-teamforge-session-id": "editors",
  };
  return { fixture, server, headers };
}

test("stopping a Direct Transfer inventory prevents subsequent chunk hash checks", async () => {
  const root = await temporaryRoot();
  let server;
  let checks;
  try {
    const owned = await servingInventoryFixture(root);
    ({ server } = owned);
    checks = holdInventoryChecks(owned.fixture);
    const { endpoint } = await server.start();
    const request = fetch(`${endpoint}/inventory/${owned.fixture.manifest.manifestHash}`, {
      headers: owned.headers,
    }).then(() => false, () => true);
    const initial = await checks.beforeAbort();
    await within(server.stop(), 2_000, "Server waited for held inventory reads to finish.");
    await checks.afterAbort(initial);
    assert.equal(await within(request, 2_000, "Stopped inventory did not disconnect."), true);
  } finally {
    checks?.release();
    await server?.stop();
    await cleanup(root);
  }
});

test("client-aborted inventory stops further hashes without stopping the seed", async () => {
  const root = await temporaryRoot();
  let server;
  let checks;
  try {
    const owned = await servingInventoryFixture(root);
    ({ server } = owned);
    checks = holdInventoryChecks(owned.fixture);
    const { endpoint } = await server.start();
    const controller = new AbortController();
    const request = fetch(`${endpoint}/inventory/${owned.fixture.manifest.manifestHash}`, {
      headers: owned.headers, signal: controller.signal,
    }).then(() => false, () => true);
    const initial = await checks.beforeAbort();
    controller.abort();
    assert.equal(await within(request, 2_000, "Client abort did not settle."), true);
    await checks.afterAbort(initial);

    const descriptor = await within(fetch(`${endpoint}/descriptor`, { headers: owned.headers }),
      2_000, "Seed stopped serving after client cancellation.");
    assert.equal(descriptor.status, 200);
    assert.equal((await descriptor.json()).descriptorHash, owned.fixture.descriptor.descriptorHash);
  } finally {
    checks?.release();
    await server?.stop();
    await cleanup(root);
  }
});

test("authenticated inventory passes signed sizes to reject oversized cache entries", async () => {
  const root = await temporaryRoot();
  let server;
  try {
    const fixture = await publicationFixture(root);
    const chunks = uniqueManifestChunks(fixture.manifest);
    assert(chunks.length > 0);
    const expectedSizes = new Map(chunks.map(({ hash, size }) => [hash, size]));
    // A damaged cache can contain more bytes than the signed manifest permits.
    // Every entry is oversized, so none should need a full file read.
    for (const { hash, size } of chunks) {
      await writeFile(fixture.store.pathForHash(hash), Buffer.alloc(size + 1, 0x58));
    }

    const seenSizes = new Map();
    const originalHas = fixture.store.has.bind(fixture.store);
    fixture.store.has = async (hash, expectedSize, verify) => {
      seenSizes.set(hash, expectedSize);
      return originalHas(hash, expectedSize, verify);
    };

    const transferToken = createTransferToken();
    server = new DirectTransferServer({
      host: "127.0.0.1", port: 0, projectUuid: fixture.projectUuid,
      sessionId: "editors", manifest: fixture.manifest,
      descriptor: fixture.descriptor, store: fixture.store, transferToken,
    });
    const { endpoint } = await server.start();
    const response = await fetch(`${endpoint}/inventory/${fixture.manifest.manifestHash}`, {
      headers: {
        authorization: `Bearer ${transferToken}`,
        "x-teamforge-project-uuid": fixture.projectUuid,
        "x-teamforge-manifest-hash": fixture.manifest.manifestHash,
        "x-teamforge-session-id": "editors",
      },
    });
    assert.equal(response.status, 200);
    const inventory = await response.json();
    assert.equal(inventory.availableChunkCount, 0);
    assert.deepEqual(inventory.chunks, []);
    assert.equal(inventory.complete, false);
    assert.deepEqual(seenSizes, expectedSizes,
      "inventory must supply signed manifest sizes for every verified lookup");
  } finally {
    await server?.stop();
    await cleanup(root);
  }
});
