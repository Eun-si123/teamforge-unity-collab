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
