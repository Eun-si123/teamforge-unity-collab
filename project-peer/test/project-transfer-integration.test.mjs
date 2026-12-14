import assert from "node:assert/strict";
import test from "node:test";
import { access, cp, lstat, mkdir, readFile, readdir, rename, rmdir, unlink } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { DirectTransferServer, createTransferToken } from "../src/direct-transfer-server.mjs";
import { descriptorCoordinatorFields } from "../src/coordinator-client.mjs";
import { createInvite, saveInvite } from "../src/invite.mjs";
import { sha256 } from "../src/hash.mjs";
import { ManagedProjectStore } from "../src/managed-project.mjs";
import { cleanup, createUnityProject, publicationFixture, temporaryRoot } from "./helpers.mjs";

const testDirectory = path.dirname(fileURLToPath(import.meta.url));

test("signed Project transfer preserves nested empty Asset folders and their GUIDs across updates (#674)", async () => {
  const root = await temporaryRoot("teamforge-folder-transfer-");
  try {
    const source = path.join(root, "source");
    const folderMeta = (guid) => `fileFormatVersion: 2\r\nguid: ${guid}\r\nfolderAsset: yes\r\nDefaultImporter:\r\n  externalObjects: {}\r\n`;
    const empty = folderMeta("3cc0a8baeda1408aa82f7b671969112b");
    const leaf = folderMeta("4de54eeac9fc4819a65da2bfc951242c");
    const nested = folderMeta("576dd7e614554c1aa125b280bfd8ffbf");
    const collision = folderMeta("6aaea6258f3e4b04be585f9a47821113");
    const duplicate = folderMeta("772b58894f804c9da1640d525d626d5f") + "folderAsset: no\r\n";
    const historical = (guid, licence) => folderMeta(guid).replace("DefaultImporter:",
      `timeCreated: 1488201031\r\nlicenseType: ${licence}\r\nDefaultImporter:`);
    const historicalPro = historical("81e0a3e634d640d39c7f7a79d7cdf1e5", "Pro");
    const historicalFree = historical("823e4cda94944ebaae867529b04d1633", "Free");
    const historicalUnknown = historical("b7ae11c6bf324caeaef04e7ab1328a97", "Unknown");
    await createUnityProject(source, {
      dependencies: { "com.eunsung.teamforge": "0.5.1" },
      assetFiles: {
        "Assets/Empty.meta": empty,
        "Assets/Nested.meta": nested,
        "Assets/Nested/Leaf.meta": leaf,
        "Assets/Missing.txt.meta": "fileFormatVersion: 2\nguid: c033a8aaeda1408aa82f7b672769112b\nDefaultImporter:\n",
        "Assets/Collision": "signed file occupies the path",
        "Assets/collision.meta": collision,
        "Assets/Ambiguous.meta": duplicate,
        "Assets/Older Pro.meta": historicalPro,
        "Assets/Older Free.meta": historicalFree,
        "Assets/Older Unknown.meta": historicalUnknown,
        "Assets/Unsafe..meta": folderMeta("89cb840de9fb40bdae357fc4392f1f1b"),
      },
    });
    await mkdir(path.join(source, "Assets", "Empty"));
    await mkdir(path.join(source, "Assets", "Nested", "Leaf"));
    await mkdir(path.join(source, "Assets", "Older Pro"));
    await mkdir(path.join(source, "Assets", "Older Free"));
    const projectId = "signed-folders";
    const sessionId = "signed-folders";
    const host = new ProjectPeerEngine({ managedRoot: path.join(root, "host") });
    const guest = new ProjectPeerEngine({ managedRoot: path.join(root, "guest") });
    async function receive(baselineRevision) {
      const publication = await host.preparePublication({ projectRoot: source, projectId, baselineRevision });
      const transferToken = createTransferToken();
      const seed = new DirectTransferServer({
        ...publication, projectUuid: publication.project.projectUuid, sessionId, transferToken,
      });
      let received;
      try {
        const { endpoint } = await seed.start();
        const identity = descriptorCoordinatorFields(publication.descriptor);
        received = await guest.syncFromSnapshot({
          projectId, sessionId, trustApproval: async () => true,
          snapshot: { baseline: identity, peers: [{ ...identity, connectionId: "folder-seed", seedRank: 0, endpoint, transferToken }] },
        });
        const managed = new ManagedProjectStore({
          managedRoot: guest.managedRoot, projectUuid: publication.project.projectUuid,
          chunkStore: received.partialServer.store,
        });
        const current = await managed.validatedCurrent();
        assert.equal(current.manifestHash, publication.manifest.manifestHash);
        return current.activePath;
      } finally {
        await received?.partialServer.stop();
        await seed.stop();
      }
    }

    const first = await receive(1);
    const firstAssets = path.join(first, "Assets");
    assert.deepEqual(await readdir(path.join(firstAssets, "Empty")), []);
    assert.deepEqual(await readdir(path.join(firstAssets, "Nested", "Leaf")), []);
    assert.equal(await readFile(path.join(firstAssets, "Empty.meta"), "utf8"), empty);
    assert.equal(await readFile(path.join(firstAssets, "Nested", "Leaf.meta"), "utf8"), leaf);
    assert.equal(await readFile(path.join(firstAssets, "Collision"), "utf8"), "signed file occupies the path");
    assert.equal((await readdir(firstAssets)).includes("Unsafe."), false);
    assert.equal((await lstat(path.join(firstAssets, "Unsafe..meta"))).isFile(), true);
    for (const [name, bytes] of [["Older Pro", historicalPro], ["Older Free", historicalFree]]) {
      assert.deepEqual(await readdir(path.join(firstAssets, name)), []);
      assert.equal(await readFile(path.join(firstAssets, name + ".meta"), "utf8"), bytes);
    }
    assert.equal(await readFile(path.join(firstAssets, "Older Unknown.meta"), "utf8"), historicalUnknown);
    for (const absent of ["Missing.txt", "Ambiguous", "Older Unknown"]) {
      await assert.rejects(lstat(path.join(firstAssets, absent)), { code: "ENOENT" });
    }

    const sourceAssets = path.join(source, "Assets");
    await rename(path.join(sourceAssets, "Nested", "Leaf"), path.join(sourceAssets, "Nested", "Moved"));
    await rename(path.join(sourceAssets, "Nested", "Leaf.meta"), path.join(sourceAssets, "Nested", "Moved.meta"));
    await rmdir(path.join(sourceAssets, "Empty"));
    await unlink(path.join(sourceAssets, "Empty.meta"));
    const second = await receive(2);
    const secondAssets = path.join(second, "Assets");
    assert.deepEqual(await readdir(path.join(secondAssets, "Nested", "Moved")), []);
    assert.equal(await readFile(path.join(secondAssets, "Nested", "Moved.meta"), "utf8"), leaf);
    await assert.rejects(lstat(path.join(secondAssets, "Nested", "Leaf")), { code: "ENOENT" });
    await assert.rejects(lstat(path.join(secondAssets, "Empty")), { code: "ENOENT" });
    assert.deepEqual(await readdir(path.join(firstAssets, "Empty")), []);
  } finally {
    await cleanup(root);
  }
});

async function treeHashes(root, relative = "", result = new Map()) {
  const entries = await readdir(path.join(root, ...relative.split("/").filter(Boolean)), {
    withFileTypes: true,
  });
  entries.sort((left, right) => left.name.localeCompare(right.name, "en"));
  for (const entry of entries) {
    const child = relative ? `${relative}/${entry.name}` : entry.name;
    if (entry.isDirectory()) {
      await treeHashes(root, child, result);
    } else if (entry.isFile()) {
      result.set(child, sha256(await readFile(path.join(root, ...child.split("/")))));
    }
  }
  return result;
}

test("signed Project Peer transfers imported Prefab, Mesh, Material, Texture and .meta GUIDs verbatim", async () => {
  // Synthetic example only: never redistribute a real Asset Store package.
  // Unity imports these source bytes after receiving the Project, so keeping
  // exact GUID sidecars and dependency files is part of the baseline contract.
  const root = await temporaryRoot("teamforge-external-assets-");
  let seed;
  let partial;
  const guid = {
    prefab: "7cbb23be3d7b47a996676459b5db4301",
    model: "9f6a625a38ef41da8b0cf6c3aad97c02",
    material: "acc8896d8acb4ae6bdd6fb9614474003",
    texture: "6cdf4686d5a744eca41ee82988f77304",
  };
  const assetFiles = {
    "Assets/ThirdParty/Sample.prefab":
      "%YAML 1.1\n--- !u!1 &1000\nGameObject:\n  m_Name: Imported Sample\n" +
      "  m_SourcePrefab: {fileID: 1000, guid: " + guid.model + ", type: 3}\n" +
      "  m_Material: {fileID: 2100000, guid: " + guid.material + ", type: 2}\n",
    "Assets/ThirdParty/Sample.prefab.meta": "fileFormatVersion: 2\nguid: " + guid.prefab + "\nPrefabImporter:\n",
    "Assets/ThirdParty/Meshes/Model.fbx": Buffer.from([0x4b, 0x61, 0x79, 0x64, 0x61, 0x72, 0x61, 0x00, 0x10, 0xff]),
    "Assets/ThirdParty/Meshes/Model.fbx.meta": "fileFormatVersion: 2\nguid: " + guid.model + "\nModelImporter:\n",
    "Assets/ThirdParty/Materials/Sample.mat":
      "%YAML 1.1\n--- !u!21 &2100000\nMaterial:\n" +
      "  m_Texture: {fileID: 2800000, guid: " + guid.texture + ", type: 3}\n",
    "Assets/ThirdParty/Materials/Sample.mat.meta": "fileFormatVersion: 2\nguid: " + guid.material + "\nNativeFormatImporter:\n",
    "Assets/ThirdParty/Textures/Sample.png": Buffer.from([137, 80, 78, 71, 13, 10, 26, 10, 0, 1, 2, 3]),
    "Assets/ThirdParty/Textures/Sample.png.meta": "fileFormatVersion: 2\nguid: " + guid.texture + "\nTextureImporter:\n",
    "Assets/ThirdParty/Scripts/ExternalBehavior.cs": "using UnityEngine; public class ExternalBehavior : MonoBehaviour {}\n",
    "Assets/ThirdParty/Scripts/ExternalBehavior.cs.meta":
      "fileFormatVersion: 2\nguid: 0d8a832f30e04980a17a5e479dd13005\nMonoImporter:\n",
  };
  try {
    const fixture = await publicationFixture(root, {
      projectId: "third-party-asset-fixture", assetFiles,
    });
    for (const [relative, original] of Object.entries(assetFiles)) {
      const entry = fixture.manifest.files.find((file) => file.path === relative);
      assert(entry, "Manifest omitted a third-party asset or its GUID sidecar: " + relative);
      assert.equal(entry.fileHash, sha256(Buffer.from(original)), relative);
    }
    const token = createTransferToken();
    seed = new DirectTransferServer({
      projectUuid: fixture.projectUuid,
      sessionId: "third-party-baseline",
      manifest: fixture.manifest,
      descriptor: fixture.descriptor,
      store: fixture.store,
      transferToken: token,
    });
    const bound = await seed.start();
    const snapshot = {
      baseline: descriptorCoordinatorFields(fixture.descriptor),
      peers: [{
        ...descriptorCoordinatorFields(fixture.descriptor),
        connectionId: "signed-source",
        endpoint: bound.endpoint,
        transferToken: token,
        seedRank: 0,
      }],
    };
    const guest = new ProjectPeerEngine({ managedRoot: path.join(root, "guest") });
    const accepted = await guest.syncFromSnapshot({
      projectId: fixture.projectId,
      snapshot,
      sessionId: "third-party-baseline",
      trustApproval: async (summary) => summary.ownerKeyId === fixture.owner.keyId,
    });
    partial = accepted.partialServer;
    assert.equal(accepted.activation.state, "Complete");
    for (const [relative, original] of Object.entries(assetFiles)) {
      const bytes = await readFile(path.join(accepted.activation.activePath, ...relative.split("/")));
      assert.deepEqual(bytes, Buffer.from(original),
        "Activated Project changed asset, GUID metadata or script bytes: " + relative);
    }
    assert.equal(accepted.descriptor.manifestHash, fixture.manifest.manifestHash);
  } finally {
    await partial?.stop();
    await seed?.stop();
    await cleanup(root);
  }
});

test("invalid advertised endpoints release Host and Guest Seed listeners", { timeout: 10_000 }, async (t) => {
  const root = await temporaryRoot();
  const started = [];
  const start = DirectTransferServer.prototype.start;
  t.mock.method(DirectTransferServer.prototype, "start", async function (...args) {
    const result = await start.apply(this, args);
    started.push(this);
    return result;
  });
  try {
    const fixture = await publicationFixture(root);
    const source = new DirectTransferServer({
      ...fixture, sessionId: "editors", transferToken: createTransferToken(), port: 0,
    });
    const bound = await source.start();
    const snapshot = {
      baseline: descriptorCoordinatorFields(fixture.descriptor),
      peers: [{
        ...descriptorCoordinatorFields(fixture.descriptor), connectionId: "source",
        endpoint: bound.endpoint, transferToken: source.transferToken, seedRank: 0,
      }],
    };
    for (const kind of ["Host", "Guest"]) {
      for (const endpoints of [
        { advertisedHost: "0.0.0.0" },
        { advertisedEndpoint: bound.endpoint, advertisedHost: "127.0.0.1" },
      ]) {
        await t.test(`${kind}: ${Object.keys(endpoints).join("+")}`, async () => {
          const engine = new ProjectPeerEngine({ managedRoot: path.join(root, `managed-${started.length}`) });
          const operation = kind === "Host"
            ? engine.startSeed({
              publication: { ...fixture, project: fixture },
              sessionId: "editors", port: 0, ...endpoints,
            })
            : engine.syncFromSnapshot({
              projectId: fixture.projectId, snapshot, sessionId: "editors",
              port: 0, trustApproval: async () => true, ...endpoints,
            });
          await assert.rejects(operation, { code: "invalid_peer_endpoint" });
          assert.ok(started.filter(server => server !== source).every(server => !server.httpServer.listening),
            "a reported startup failure must not leave an authenticated payload listener running");
          // Also covers idempotent cleanup of the now-stopped servers.
          for (const server of started.filter(server => server !== source)) await server.stop();
          assert.equal(source.httpServer.listening, true, "unrelated source remains available");
        });
      }
    }
  } finally {
    for (const server of started) await server.stop();
    await cleanup(root);
  }
});

test("Guest cancellation at Publisher approval preserves cache and stops the partial Seed before retry", async () => {
  const root = await temporaryRoot();
  let source;
  let received;
  try {
    const fixture = await publicationFixture(root);
    source = new DirectTransferServer({
      ...fixture, sessionId: "editors", transferToken: createTransferToken(), port: 0,
    });
    const bound = await source.start();
    const requests = [];
    source.httpServer.on("request", ({ url }) => {
      for (const operation of ["descriptor", "manifests", "inventory", "chunks"]) {
        if (url.includes(`/${operation}`)) requests.push(operation);
      }
    });
    const engine = new ProjectPeerEngine({ managedRoot: path.join(root, "guest") });
    const snapshot = {
      baseline: descriptorCoordinatorFields(fixture.descriptor),
      peers: [{
        ...descriptorCoordinatorFields(fixture.descriptor), connectionId: "source",
        endpoint: bound.endpoint, transferToken: source.transferToken, seedRank: 0,
      }],
    };
    const controller = new AbortController();
    await assert.rejects(engine.syncFromSnapshot({
      projectId: fixture.projectId, snapshot, sessionId: "editors", port: 0,
      signal: controller.signal,
      trustApproval: async () => { controller.abort(); return true; },
    }), { code: "download_cancelled" });
    const beforeRetry = await engine.status({ projectId: fixture.projectId });
    assert.equal(beforeRetry.active, false);
    assert.equal(beforeRetry.activePath, "");
    assert.ok(requests.includes("inventory") && requests.includes("chunks"));
    requests.length = 0;
    let approvals = 0;
    received = await engine.syncFromSnapshot({
      projectId: fixture.projectId, snapshot, sessionId: "editors", port: 0,
      trustApproval: async () => { approvals += 1; return true; },
    });
    assert.deepEqual(requests, ["descriptor", "manifests"],
      "A full cache still needs signed metadata but not Seed inventory or payloads");
    assert.equal(approvals, 1);
    assert.equal(received.download.peerInventoryHealth.skippedBecauseCached, true);
    assert.equal(received.download.peerInventoryHealth.validatedInventories, 0);
    assert.equal(received.download.peerInventoryHealth.unknownInventories, 1);
    assert.equal(received.activation.state, "Complete");
    assert.equal(received.download.transferredChunks, 0, "verified cached Chunks remain resumable");
    assert.equal(received.download.resumedChunks, received.download.totalChunks);
    assert.equal(source.httpServer.listening, true);
  } finally {
    await received?.partialServer.stop();
    await source?.stop();
    await cleanup(root);
  }
});

test("two direct seeds transfer and activate a baseline using coordinator metadata only", async () => {
  const root = await temporaryRoot();
  const servers = [];
  let partialServer;
  try {
    const fixture = await publicationFixture(root, {
      assetFiles: Object.fromEntries(Array.from({ length: 6 }, (_, index) => [
        `Assets/Payload-${index}.bin`, Buffer.alloc(65_536, index + 10),
      ])),
    });
    const reads = [0, 0];
    const peers = [];
    for (let index = 0; index < 2; index += 1) {
      const store = {
        inventory: (...arguments_) => fixture.store.inventory(...arguments_),
        async read(...arguments_) {
          reads[index] += 1;
          return fixture.store.read(...arguments_);
        },
      };
      const transferToken = createTransferToken();
      const server = new DirectTransferServer({
        projectUuid: fixture.projectUuid,
        sessionId: "editors",
        manifest: fixture.manifest,
        descriptor: fixture.descriptor,
        store,
        transferToken,
      });
      const bound = await server.start();
      servers.push(server);
      peers.push({
        connectionId: `seed-${index}`,
        projectUuid: fixture.projectUuid,
        baselineRevision: fixture.baselineRevision,
        manifestHash: fixture.manifest.manifestHash,
        seedRank: index,
        endpoint: bound.endpoint,
        transferToken,
      });
    }

    const replicaRoot = path.join(root, "replica-managed");
    const engine = new ProjectPeerEngine({ managedRoot: replicaRoot });
    const invitePath = path.join(root, "invite.json");
    await saveInvite(invitePath, createInvite({
      serverAddress: "https://coordinator.invalid",
      realtimePath: "ws",
      projectId: fixture.projectId,
      projectUuid: fixture.projectUuid,
      sessionId: "editors",
      ownerIdentity: fixture.owner,
    }));
    await engine.importInvite({ invitePath });
    const snapshot = {
      type: "project_registry_snapshot",
      protocolVersion: 1,
      projectId: fixture.projectId,
      projectUuid: fixture.projectUuid,
      baseline: {
        ...descriptorCoordinatorFields(fixture.descriptor),
        projectId: fixture.projectId,
        publishedConnectionId: "owner",
        publishedUserId: "owner-user",
        publishedAtUnixMs: Date.now(),
      },
      peers,
      serverTimestampUnixMs: Date.now(),
    };
    const synced = await engine.syncFromSnapshot({
      projectId: fixture.projectId,
      snapshot,
      sessionId: "editors",
      maxConcurrency: 4,
      trustApproval: async (summary) => summary.ownerKeyId === fixture.owner.keyId,
    });
    partialServer = synced.partialServer;
    assert.equal(synced.activation.state, "Complete");
    assert.equal(synced.descriptor.baselineRevision, snapshot.baseline.baselineRevision);
    assert(reads[0] > 0 && reads[1] > 0, "Both direct peers should serve Project chunks.");
    const unityDescriptor = JSON.parse(await readFile(
      path.join(synced.activation.activePath, "ProjectSettings", "TeamForgeProject.json"), "utf8",
    ));
    assert.equal(unityDescriptor.projectUuid, fixture.projectUuid);
    assert.equal(unityDescriptor.manifestHash, fixture.manifest.manifestHash);
    assert.equal(await readFile(
      path.join(synced.activation.activePath, "Assets", "Payload-5.bin"),
    ).then((bytes) => bytes.length), 65_536);
  } finally {
    await partialServer?.stop();
    for (const server of servers) await server.stop();
    await cleanup(root);
  }
});

test("real Embedded TeamForge Package survives Publish to Sync and Active activation", async () => {
  const root = await temporaryRoot();
  let seedServer;
  let partialServer;
  try {
    const sourceRoot = path.join(root, "source");
    const ownerManaged = path.join(root, "owner-managed");
    const receiverManaged = path.join(root, "receiver-managed");
    await createUnityProject(sourceRoot, {
      assetFiles: { "Assets/SampleScene.unity": "--- !u!1 &1\nGameObject:\n  m_Name: Cube\n" },
    });
    const packageSource = path.resolve(testDirectory, "..", "..", "unity-package", "com.eunsung.teamforge");
    const sourcePackage = path.join(sourceRoot, "Packages", "com.eunsung.teamforge");
    await cp(
      packageSource,
      sourcePackage,
      { recursive: true },
    );
    const expectedPackage = await treeHashes(packageSource);
    const ownerEngine = new ProjectPeerEngine({ managedRoot: ownerManaged });
    const publication = await ownerEngine.preparePublication({
      projectRoot: sourceRoot,
      projectId: "embedded-teamforge-regression",
      baselineRevision: 1,
    });
    assert(publication.embeddedPackages.some((candidate) =>
      candidate.name === "com.eunsung.teamforge" && candidate.version === "0.5.1"));
    const packageEntry = publication.manifest.files.find((file) =>
      file.path === "Packages/com.eunsung.teamforge/package.json");
    assert(packageEntry, "Publish Manifest must include the real Embedded TeamForge package.json.");
    const manifestPackage = new Set(publication.manifest.files
      .filter((file) => file.path.startsWith("Packages/com.eunsung.teamforge/"))
      .map((file) => file.path.slice("Packages/com.eunsung.teamforge/".length)));
    assert.deepEqual([...manifestPackage].sort(), [...expectedPackage.keys()].sort());

    const transferToken = createTransferToken();
    seedServer = new DirectTransferServer({
      projectUuid: publication.project.projectUuid,
      sessionId: "editors",
      manifest: publication.manifest,
      descriptor: publication.descriptor,
      store: publication.store,
      transferToken,
    });
    const bound = await seedServer.start();
    const receiver = new ProjectPeerEngine({ managedRoot: receiverManaged });
    const invitePath = path.join(root, "embedded-invite.json");
    await saveInvite(invitePath, createInvite({
      serverAddress: "https://coordinator.invalid",
      realtimePath: "ws",
      projectId: publication.project.projectId,
      projectUuid: publication.project.projectUuid,
      sessionId: "editors",
      ownerIdentity: publication.ownerIdentity,
    }));
    await receiver.importInvite({ invitePath });
    const snapshot = {
      type: "project_registry_snapshot",
      protocolVersion: 1,
      projectId: publication.project.projectId,
      projectUuid: publication.project.projectUuid,
      baseline: {
        ...descriptorCoordinatorFields(publication.descriptor),
        projectId: publication.project.projectId,
        publishedConnectionId: "owner",
        publishedUserId: "owner-user",
        publishedAtUnixMs: Date.now(),
      },
      peers: [{
        connectionId: "owner-seed",
        projectUuid: publication.project.projectUuid,
        baselineRevision: 1,
        manifestHash: publication.manifest.manifestHash,
        seedRank: 0,
        endpoint: bound.endpoint,
        transferToken,
      }],
      serverTimestampUnixMs: Date.now(),
    };
    const synced = await receiver.syncFromSnapshot({
      projectId: publication.project.projectId,
      snapshot,
      sessionId: "editors",
      trustApproval: async (summary) => summary.publisherFingerprint === publication.descriptor.publisherKeyId,
    });
    partialServer = synced.partialServer;
    assert.equal(synced.activation.state, "Complete");
    const activePackage = JSON.parse(await readFile(
      path.join(synced.activation.activePath, "Packages", "com.eunsung.teamforge", "package.json"),
      "utf8",
    ));
    assert.equal(activePackage.name, "com.eunsung.teamforge");
    assert.equal(activePackage.version, "0.5.1");
    assert.deepEqual(
      [...await treeHashes(path.join(synced.activation.activePath, "Packages", "com.eunsung.teamforge"))],
      [...expectedPackage],
    );
    assert.match(await readFile(path.join(synced.activation.activePath, "Assets", "SampleScene.unity"), "utf8"), /Cube/u);
    for (const excluded of ["Library", "UserSettings", ".env"]) {
      await assert.rejects(() => access(path.join(synced.activation.activePath, excluded)));
    }
  } finally {
    await partialServer?.stop();
    await seedServer?.stop();
    await cleanup(root);
  }
});
