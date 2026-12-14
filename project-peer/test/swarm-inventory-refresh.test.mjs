import assert from "node:assert/strict";
import test from "node:test";
import path from "node:path";
import { DirectTransferServer, createTransferToken } from "../src/direct-transfer-server.mjs";
import { ChunkStore } from "../src/content-store.mjs";
import { uniqueManifestChunks } from "../src/manifest.mjs";
import { SwarmDownloader } from "../src/swarm-downloader.mjs";
import { cleanup, publicationFixture, temporaryRoot } from "./helpers.mjs";

test("missing coverage refreshes each partial Seed only once across simultaneous workers", async (t) => {
  for (const scenario of ["same-count replacement", "no growth", "wrong baseline", "cancelled refresh"]) {
    await t.test(scenario, async () => {
      const root = await temporaryRoot();
      let server;
      try {
        const fixture = await publicationFixture(root, { assetFiles: {
          "Assets/One.txt": "one", "Assets/Two.txt": "two",
          "Assets/Three.txt": "three", "Assets/Four.txt": "four",
        } });
        const chunks = uniqueManifestChunks(fixture.manifest);
        assert.ok(chunks.length >= 4, "fixture requires two cached and two uncached hashes");
        const cached = chunks.slice(0, 2);
        const pending = chunks.slice(2, 4);
        const store = new ChunkStore(path.join(root, "guest"));
        for (const { hash, size } of [...cached, ...chunks.slice(4)]) {
          await store.put(await fixture.store.read(hash, size), hash);
        }
        const controller = new AbortController();
        let inventories = 0;
        const requests = [];
        const client = {
          descriptor: async () => fixture.descriptor,
          manifest: async () => fixture.manifest,
          async inventory(signal) {
            inventories += 1;
            if (inventories === 2 && scenario === "cancelled refresh") {
              controller.abort();
              assert.equal(signal.aborted, true);
            }
            const stale = inventories === 1 || scenario === "no growth";
            return {
              projectUuid: fixture.projectUuid,
              manifestHash: inventories === 2 && scenario === "wrong baseline"
                ? "0".repeat(64) : fixture.manifest.manifestHash,
              chunks: (stale ? cached : pending).map(({ hash }) => hash),
            };
          },
          async chunk(hash, size) {
            requests.push(hash);
            return fixture.store.read(hash, size);
          },
        };
        let seed = { id: "partial", client };
        if (scenario === "same-count replacement") {
          const transferToken = createTransferToken();
          server = new DirectTransferServer({
            projectUuid: fixture.projectUuid, sessionId: "editors",
            manifest: fixture.manifest, descriptor: fixture.descriptor, transferToken,
            store: {
              inventory: async () => (await client.inventory(controller.signal)).chunks,
              read: client.chunk,
            },
          });
          const { endpoint } = await server.start();
          seed = { id: "partial", endpoint, transferToken };
        }
        const downloader = new SwarmDownloader({
          store, maxConcurrency: 4, retryRounds: 0, minimumPeerIntervalMilliseconds: 0,
        });
        const result = downloader.download({
          manifest: fixture.manifest, seeds: [seed],
          sessionId: "editors", signal: controller.signal,
        });
        if (scenario === "same-count replacement") {
          assert.equal((await result).transferredChunks, pending.length);
          assert.deepEqual(requests.sort(), pending.map(({ hash }) => hash).sort());
        } else {
          await assert.rejects(result, {
            code: scenario === "cancelled refresh" ? "download_cancelled" : "direct_transfer_unavailable",
          });
          assert.deepEqual(requests, []);
          assert.equal(await store.has(pending[0].hash, pending[0].size, true), false);
        }
        assert.equal(inventories, 2, "one initial inventory and at most one shared refresh");
      } finally {
        try { await server?.stop(); } finally { await cleanup(root); }
      }
    });
  }
});

test("a failed advertiser can hand off to a different same-count partial HTTP Seed", async (t) => {
  for (const scenario of ["replacement", "unchanged", "wrong bytes", "no other Seed"]) {
    await t.test(scenario, async () => {
      const root = await temporaryRoot();
      const servers = [];
      try {
        const fixture = await publicationFixture(root);
        const [missing, ...cached] = uniqueManifestChunks(fixture.manifest);
        const store = new ChunkStore(path.join(root, "guest"));
        for (const { hash, size } of cached) await store.put(await fixture.store.read(hash, size), hash);
        const inventories = [0, 0];
        const requests = [[], []];
        const seeds = [];
        for (const index of scenario === "no other Seed" ? [0] : [0, 1]) {
          const transferToken = createTransferToken();
          const server = new DirectTransferServer({
            projectUuid: fixture.projectUuid, sessionId: "editors",
            manifest: fixture.manifest, descriptor: fixture.descriptor, transferToken,
            store: {
              async inventory() {
                inventories[index]++;
                const replaced = requests[0].length > 0 && scenario !== "unchanged";
                return [index === 0 || replaced ? missing.hash : cached[0].hash];
              },
              async read(hash, size) {
                requests[index].push(hash);
                if (index === 0) throw new Error("source no longer has the advertised chunk");
                if (scenario === "wrong bytes") return Buffer.alloc(size, 0xff);
                return fixture.store.read(hash, size);
              },
            },
          });
          servers.push(server);
          const { endpoint } = await server.start();
          seeds.push({ id: "same-label", endpoint, transferToken });
        }
        const downloader = new SwarmDownloader({
          store, retryRounds: 0, minimumPeerIntervalMilliseconds: 0,
        });
        const download = downloader.download({ manifest: fixture.manifest, seeds, sessionId: "editors" });
        if (scenario === "replacement") {
          const result = await download;
          assert.equal(result.transferredChunks, 1);
          assert.equal(result.resumedChunks, cached.length);
          assert.equal(result.failures[0].httpStatus, 404);
          assert.deepEqual(result.peers.map(peer => peer.verifiedBytes), [0, missing.size]);
        } else {
          await assert.rejects(download, { code: "direct_transfer_unavailable" });
        }
        assert.equal(await store.has(missing.hash, missing.size, true), scenario === "replacement");
        assert.deepEqual(inventories, [1, seeds.length === 2 ? 2 : 0], "never poll an exhausted source");
        assert.deepEqual(requests, [[missing.hash],
          scenario === "replacement" || scenario === "wrong bytes" ? [missing.hash] : []]);
      } finally {
        try { await Promise.all(servers.map(server => server.stop())); } finally { await cleanup(root); }
      }
    });
  }
});

test("parallel failures share inventory reads, not each other's exhausted sources", { timeout: 5_000 }, async () => {
  const root = await temporaryRoot();
  try {
    const fixture = await publicationFixture(root);
    const chunks = uniqueManifestChunks(fixture.manifest);
    const store = new ChunkStore(path.join(root, "guest"));
    for (const { hash, size } of chunks.slice(2)) await store.put(await fixture.store.read(hash, size), hash);
    const bothStarted = Promise.withResolvers();
    const inventories = [0, 0];
    const requests = [[], []];
    const seeds = [0, 1].map(index => ({
      id: String(index),
      client: {
        descriptor: async () => fixture.descriptor,
        manifest: async () => fixture.manifest,
        async inventory() {
          const source = ++inventories[index] === 1 ? index : 1 - index;
          return {
            projectUuid: fixture.projectUuid,
            manifestHash: fixture.manifest.manifestHash,
            chunks: [chunks[source].hash],
          };
        },
        async chunk(hash, size) {
          requests[index].push(hash);
          if (requests[index].length === 1) {
            if (requests[1 - index].length) bothStarted.resolve();
            await bothStarted.promise;
            throw new Error("the two sources exchanged chunks");
          }
          return fixture.store.read(hash, size);
        },
      },
    }));
    const downloader = new SwarmDownloader({
      store, maxConcurrency: 2, retryRounds: 0, minimumPeerIntervalMilliseconds: 0,
    });
    const result = await downloader.download({ manifest: fixture.manifest, seeds, sessionId: "editors" });
    assert.equal(result.transferredChunks, 2);
    assert.deepEqual(inventories, [2, 2]);
    assert.deepEqual(requests, [[chunks[0].hash, chunks[1].hash], [chunks[1].hash, chunks[0].hash]]);
  } finally {
    await cleanup(root);
  }
});
