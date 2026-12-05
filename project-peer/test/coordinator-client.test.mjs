import assert from "node:assert/strict";
import test from "node:test";
import { createServer } from "node:http";
import { WebSocket, WebSocketServer } from "ws";
import { CoordinatorClient, descriptorCoordinatorFields } from "../src/coordinator-client.mjs";
import { cleanup, publicationFixture, temporaryRoot } from "./helpers.mjs";

async function coordinatorHarness(onMessage) {
  const server = new WebSocketServer({ host: "127.0.0.1", port: 0 });
  await new Promise((resolve, reject) => {
    server.once("listening", resolve);
    server.once("error", reject);
  });
  server.on("connection", (socket) => {
    socket.on("message", (bytes) => onMessage(socket, JSON.parse(bytes.toString("utf8"))));
  });
  const address = server.address();
  return {
    server,
    address: `ws://127.0.0.1:${address.port}`,
    async stop() {
      for (const client of server.clients) client.terminate();
      await new Promise((resolve) => server.close(resolve));
    },
  };
}

function options(address) {
  return {
    serverAddress: address,
    realtimePath: "ws",
    userId: "peer-user",
    userName: "Peer User",
    projectId: "test-project",
    sessionId: "editors",
    timeoutMilliseconds: 500,
  };
}

test("Coordinator timeout identifies the last completed handshake stage without endpoint details", { timeout: 6_000 }, async (t) => {
  for (const [name, onMessage, expectedStage, expectedMessage] of [
    ["no hello acknowledgement", () => {}, "hello_ack", /acknowledge the hello request/u],
    ["hello acknowledged without registry snapshot", (socket, message) => {
      socket.send(JSON.stringify({
        type: "hello_ack", protocolVersion: 1, requestId: message.requestId,
        connectionId: "connection-one", projectTransferEnabled: true,
      }));
    }, "project_registry_snapshot", /Project registry snapshot/u],
  ]) {
    await t.test(name, async () => {
      const harness = await coordinatorHarness(onMessage);
      const client = new CoordinatorClient({ ...options(harness.address), timeoutMilliseconds: 700 });
      try {
        await assert.rejects(client.connect(), (error) => {
          assert.equal(error.code, "coordinator_timeout");
          assert.equal(error.details?.stage, expectedStage);
          assert.match(error.message, expectedMessage);
          assert(!error.message.includes(harness.address), "timeout must not expose the endpoint");
          return true;
        });
        assert.equal(client.pendingConnect, null);
        assert.equal(client.snapshot, null);
        assert.equal(client.projectTransferEnabled, false);
      } finally {
        client.close();
        await harness.stop();
      }
    });
  }
});

test("Coordinator timeout before WebSocket upgrade reports connect stage", { timeout: 4_000 }, async () => {
  const server = createServer();
  const sockets = new Set();
  server.on("upgrade", (_request, socket) => {
    sockets.add(socket);
    socket.on("error", () => {});
    socket.once("close", () => sockets.delete(socket));
    // Deliberately never complete the WebSocket upgrade.
  });
  let client;
  try {
    await new Promise((resolve, reject) => {
      server.once("error", reject);
      server.listen(0, "127.0.0.1", resolve);
    });
    client = new CoordinatorClient({
      ...options(`ws://127.0.0.1:${server.address().port}`), timeoutMilliseconds: 700,
    });
    await assert.rejects(client.connect(), (error) => {
      assert.equal(error.code, "coordinator_timeout");
      assert.equal(error.details?.stage, "websocket_open");
      assert.match(error.message, /WebSocket did not open/u);
      return true;
    });
    assert.equal(client.pendingConnect, null);
  } finally {
    client?.close();
    for (const socket of sockets) socket.destroy();
    await new Promise((resolve) => server.close(resolve));
  }
});

test("Coordinator rejects numeric IPv4 aliases before opening a connection", () => {
  for (const address of [
    "http://192.168.219.:5080", "http://192.168..5:5080",
    "http://192.168.219.999:5080", "http://127.1:5080",
    "http://0x7f.0.0.1:5080", "http://0177.0.0.1:5080",
    "http://2130706433:5080", "http://%31%32%37.0.0.1:5080",
    "http:127.1:5080", "http:/127.1:5080",
    "http:\\127.1:5080", "http://127.1\\@example.com",
  ]) {
    assert.throws(() => new CoordinatorClient(options(address)),
      { code: "invalid_server_address" }, address);
  }
  for (const [address, expected] of [
    ["http://127.0.0.1:5080", "ws://127.0.0.1:5080/ws"],
    ["https://192.168.10.25:5080/base", "wss://192.168.10.25:5080/base/ws"],
    ["ws://localhost:5080", "ws://localhost:5080/ws"],
    ["wss://123.example.com/base", "wss://123.example.com/base/ws"],
    ["ws://[::1]:5080", "ws://[::1]:5080/ws"],
  ]) {
    assert.equal(new CoordinatorClient(options(address)).url.href, expected, address);
  }
});

function handshake(socket, message, snapshot) {
  assert.equal(message.type, "hello");
  assert.equal(message.supportsPresence, false);
  assert.equal(message.supportsTransformSync, false);
  assert.equal(message.supportsProjectTransfer, true);
  socket.send(JSON.stringify({
    type: "hello_ack",
    protocolVersion: 1,
    requestId: message.requestId,
    connectionId: "connection-one",
    projectTransferEnabled: true,
  }));
  socket.send(JSON.stringify(snapshot));
}

function emptySnapshot() {
  return {
    type: "project_registry_snapshot", protocolVersion: 1,
    projectId: "test-project", projectUuid: "", baseline: null, peers: [],
  };
}

test("overlapping Coordinator connects share one handshake and one transport", { timeout: 3_000 }, async () => {
  const firstHello = Promise.withResolvers();
  let hellos = 0;
  const harness = await coordinatorHarness((socket, message) => {
    hellos += 1;
    if (hellos === 1) firstHello.resolve({ socket, message });
    else handshake(socket, message, emptySnapshot());
  });
  const client = new CoordinatorClient(options(harness.address));
  try {
    const first = client.connect();
    const hello = await firstHello.promise;
    const second = client.connect();
    const settled = Promise.allSettled([first, second]);
    handshake(hello.socket, hello.message, emptySnapshot());
    const results = await settled;
    assert.deepEqual(results.map(value => value.status), ["fulfilled", "fulfilled"]);
    assert.equal(hellos, 1, "one client must not open competing Coordinator transports");
    assert.equal(client.pendingConnect, null);
  } finally {
    client.close();
    await harness.stop();
  }
});

test("a rejected reconnect cannot reuse a previous Project snapshot", { timeout: 3_000 }, async () => {
  let hellos = 0;
  const harness = await coordinatorHarness((socket, message) => {
    if (++hellos === 1) handshake(socket, message, emptySnapshot());
    else socket.send(JSON.stringify({
      type: "error", protocolVersion: 1, requestId: message.requestId,
      code: "baseline_unavailable", message: "Current baseline unavailable.",
    }));
  });
  const client = new CoordinatorClient(options(harness.address));
  try {
    await client.connect();
    const previous = client.socket;
    const closed = new Promise(resolve => previous.once("close", resolve));
    client.close();
    await closed;
    await assert.rejects(client.connect(), { code: "baseline_unavailable" });
    assert.equal(client.projectTransferEnabled, false);
    assert.equal(client.snapshot, null, "a failed attempt has no current authoritative snapshot");
    assert.equal(client.connectionId, "");
    assert.equal(client.pendingConnect, null);
  } finally {
    client.close();
    await harness.stop();
  }
});

test("closing during a replacement handshake settles it before its deadline", { timeout: 3_000 }, async () => {
  let hellos = 0;
  const replacementHello = Promise.withResolvers();
  const harness = await coordinatorHarness((socket, message) => {
    if (++hellos === 1) handshake(socket, message, emptySnapshot());
    else replacementHello.resolve();
  });
  const client = new CoordinatorClient({ ...options(harness.address), timeoutMilliseconds: 1_000 });
  try {
    await client.connect();
    const previous = client.socket;
    const closed = new Promise(resolve => previous.once("close", resolve));
    client.close();
    await closed;
    const reconnect = client.connect();
    const rejected = assert.rejects(reconnect, { code: "coordinator_closed" });
    await replacementHello.promise;
    client.close();
    await rejected;
    assert.equal(client.projectTransferEnabled, false);
    assert.equal(client.pendingConnect, null);
  } finally {
    client.close();
    await harness.stop();
  }
});

test("late events from a replaced Coordinator cannot revoke its successor", { timeout: 3_000 }, async () => {
  const harness = await coordinatorHarness((socket, message) => handshake(socket, message, emptySnapshot()));
  const client = new CoordinatorClient(options(harness.address));
  try {
    await client.connect();
    const previous = client.socket;
    const retiredClose = previous.listeners("close")[0];
    const closed = new Promise(resolve => previous.once("close", resolve));
    client.close();
    await closed;
    await client.connect();
    const current = client.socket;
    let closeEvents = 0;
    let snapshotEvents = 0;
    client.on("close", () => { closeEvents += 1; });
    client.on("snapshot", () => { snapshotEvents += 1; });
    // Deterministically model a callback queued by a retired transport.
    previous.emit("message", Buffer.from(JSON.stringify({ ...emptySnapshot(), peers: [{ stale: true }] })), false);
    previous.emit("message", Buffer.from("bad-json"), false);
    retiredClose(1006, Buffer.from("stale"));
    assert.equal(client.socket, current);
    assert.equal(current.readyState, WebSocket.OPEN);
    assert.equal(client.projectTransferEnabled, true);
    assert.deepEqual(client.snapshot, emptySnapshot());
    assert.equal(closeEvents, 0);
    assert.equal(snapshotEvents, 0);
  } finally {
    client.close();
    await harness.stop();
  }
});

test("Coordinator rejected upgrades release the connection and preserve the HTTP error", async (t) => {
  for (const status of [401, 403, 503]) {
    for (const unfinishedBody of [false, true]) {
      await t.test(`HTTP ${status}, ${unfinishedBody ? "unfinished" : "complete"} body`, {
        timeout: 5_000,
      }, async (t) => {
        const server = createServer();
        const sockets = new Set();
        let resolveTransportClosed;
        const transportClosed = new Promise((resolve) => { resolveTransportClosed = resolve; });
        server.on("connection", (socket) => {
          sockets.add(socket);
          socket.on("error", () => {});
          socket.on("end", () => socket.end());
          socket.once("close", () => {
            sockets.delete(socket);
            resolveTransportClosed();
          });
        });
        server.on("upgrade", (_request, socket) => {
          socket.write(`HTTP/1.1 ${status} Rejected\r\nContent-Length: ${unfinishedBody ? 100 : 1}\r\nConnection: keep-alive\r\n\r\nx`);
        });
        let client;
        try {
          await new Promise((resolve, reject) => {
            server.once("error", reject);
            server.listen(0, "127.0.0.1", resolve);
          });
          client = new CoordinatorClient(options(`ws://127.0.0.1:${server.address().port}`));
          const connection = client.connect();
          const socket = client.socket;
          const closed = new Promise((resolve) => socket.once("close", resolve));
          await assert.rejects(connection, {
            code: status === 401 || status === 403 ? "access_code_incorrect" : "coordinator_error",
            details: { httpStatus: status },
          });
          assert.notEqual(socket.readyState, WebSocket.CONNECTING,
            "a rejected upgrade must abort the opening handshake");
          await Promise.race([
            Promise.all([closed, transportClosed]),
            new Promise((_, reject) => {
              const timer = setTimeout(() => reject(new Error("rejected connection did not close")), 2_000);
              t.after(() => clearTimeout(timer));
            }),
          ]);
          assert.equal(socket.readyState, WebSocket.CLOSED);
          assert.equal(client.projectTransferEnabled, false);
          assert.equal(client.pendingConnect, null);
        } finally {
          client?.close();
          for (const socket of sockets) socket.destroy();
          await new Promise((resolve) => server.close(resolve));
        }
      });
    }
  }
});

test("Coordinator Sidecar opts out of Presence/Transform and Publish resolves only on matching ack", async () => {
  const root = await temporaryRoot();
  let harness;
  let client;
  try {
    const fixture = await publicationFixture(root);
    const snapshot = {
      type: "project_registry_snapshot",
      protocolVersion: 1,
      projectId: fixture.projectId,
      projectUuid: fixture.projectUuid,
      baseline: null,
      peers: [],
      serverTimestampUnixMs: Date.now(),
    };
    const received = [];
    let differentAvailability = false;
    harness = await coordinatorHarness((socket, message) => {
      received.push(message);
      if (message.type === "hello") {
        handshake(socket, message, snapshot);
      } else if (message.type === "project_baseline_publish") {
        setTimeout(() => socket.send(JSON.stringify({
          type: "project_baseline_changed",
          protocolVersion: 1,
          requestId: message.requestId,
          baseline: { ...descriptorCoordinatorFields(fixture.descriptor), projectId: fixture.projectId },
          idempotent: false,
          serverTimestampUnixMs: Date.now(),
        })), 25);
      } else if (message.type === "project_peer_announce") {
        socket.send(JSON.stringify({
          type: "project_peer_joined", protocolVersion: 1, requestId: message.requestId,
          peer: {
            connectionId: "announced-peer",
            projectUuid: message.projectUuid,
            baselineRevision: message.baselineRevision,
            manifestHash: message.manifestHash,
            endpoint: message.endpoint,
            transferToken: message.transferToken,
            completeBaseline: differentAvailability ? false : message.completeBaseline,
            availableChunkCount: differentAvailability ? message.availableChunkCount - 1 : message.availableChunkCount,
            totalChunkCount: message.totalChunkCount,
          },
          serverTimestampUnixMs: Date.now(),
        }));
      }
    });
    client = new CoordinatorClient(options(harness.address));
    assert.deepEqual(await client.connect(), snapshot);
    let settled = false;
    const publication = client.publishBaseline(fixture.descriptor).then((value) => {
      settled = true;
      return value;
    });
    await new Promise((resolve) => setTimeout(resolve, 5));
    assert.equal(settled, false);
    const acknowledgement = await publication;
    assert.equal(acknowledgement.baseline.baselineRevision, fixture.descriptor.baselineRevision);
    const sent = received.find((message) => message.type === "project_baseline_publish");
    assert(sent);
    assert.equal(sent.baselineRevision, 1);
    for (const forbidden of ["descriptorSchemaVersion", "files", "chunks", "payload", "bytes"]) {
      assert.equal(Object.hasOwn(sent, forbidden), false);
    }
    const advertisement = {
      descriptor: fixture.descriptor,
      completeBaseline: true,
      availableChunkCount: 4,
      totalChunkCount: 4,
      endpoint: "http://127.0.0.1:5091/teamforge-transfer/v1",
      transferToken: "ephemeral-transfer-token-value",
      ownerProofSignature: "proof-signature",
    };
    await client.announce(advertisement);
    differentAvailability = true;
    await assert.rejects(client.announce(advertisement), { code: "invalid_announce_acknowledgement" });
    const announce = received.find((message) => message.type === "project_peer_announce");
    assert(announce);
    assert.equal(announce.baselineRevision, fixture.descriptor.baselineRevision);
    assert.equal(announce.availableChunkCount, 4);
    for (const forbidden of ["descriptorSchemaVersion", "files", "chunks", "payload", "bytes"]) {
      assert.equal(Object.hasOwn(announce, forbidden), false);
    }

    const peerEvent = new Promise((resolve) => client.once("project_peer_joined", resolve));
    const socket = [...harness.server.clients][0];
    socket.send(JSON.stringify({
      type: "project_peer_joined", protocolVersion: 1, peer: { connectionId: "seed" },
    }));
    assert.equal((await peerEvent).peer.connectionId, "seed");
  } finally {
    client?.close();
    await harness?.stop();
    await cleanup(root);
  }
});

test("Coordinator M5 transition preview never changes the published pointer or accepts fabricated approval", async () => {
  let forged = null;
  let observedRequest;
  const preview = {
    type:"project_baseline_transition_preview", protocolVersion:1,
    currentBaselineRevision:1, candidateBaselineRevision:2,
    status:"source_inputs_unchanged", blockerCount:0,
    retainedSceneCount:1, retainedComponentSessions:1,
    retainedRealtimeSessions:2, retainedDurableCheckpoints:2,
    sceneSourceChangeCount:0, priorMetadataChangeCount:0,
    runtimeSourceChangeCount:0, existingPrefabChangeCount:0, priorAssetChangeCount:0,
    identicalMetaCount:0, duplicateGuidCount:0, invalidGuidCount:0,
    candidateMetadataAuditStatus:"verified",auditedMetadataFiles:2,
    candidateContentAuditStatus:"verified",candidateVerifiedFileCount:12,
    candidateVerifiedByteCount:512,candidateVerifiedChunkCount:12,
    candidateStoredChunksVerified:true, durableCheckpointRequired:true,
    peerRefreshRequired:true, commitPermitted:false,
  };
  const harness = await coordinatorHarness((socket, message) => {
    if (message.type === "hello") handshake(socket, message, emptySnapshot());
    else if (message.type === "project_baseline_transition_preview") {
      observedRequest = message;
      socket.send(JSON.stringify({ ...preview, requestId:message.requestId,
        ...(forged ?? {}) }));
    }
  });
  const client = new CoordinatorClient(options(harness.address));
  const descriptor = { projectUuid:"11111111-2222-4333-8444-555555555555",
    baselineRevision:2, manifestHash:"a".repeat(64), descriptorHash:"b".repeat(64),
    ownerKeyId:"c".repeat(64), ownerPublicKey:"synthetic-owner-key",
    publisherKeyId:"c".repeat(64), publisherPublicKey:"synthetic-publisher-key",
    publisherAuthorization:"", baselineSignature:"synthetic-signature",
    unityVersion:"6000.3.21f1", teamForgePackageVersion:"0.5.1",
    realtimeProtocolVersion:1, transferProtocolVersion:1, manifestSchemaVersion:1,
  };
  try {
    const baseline = await client.connect();
    const response = await client.previewBaselineTransition(descriptor);
    assert.equal(response.commitPermitted, false);
    assert.equal(response.status, "source_inputs_unchanged");
    assert.equal(observedRequest.userId, "peer-user");
    assert.equal(observedRequest.baselineRevision, 2);
    for (const unsafe of ["descriptorSchemaVersion", "files", "chunks", "payload", "bytes"])
      assert.equal(Object.hasOwn(observedRequest, unsafe), false);
    assert.equal(client.snapshot, baseline, "Preview must not synthesize a Project publication.");
    for (const invalid of [
      {commitPermitted:true},
      {retainedRealtimeSessions:0},
      {retainedDurableCheckpoints:3},
      {identicalMetaCount:1},
      {candidateStoredChunksVerified:false},
      {candidateContentAuditStatus:"unknown"},
      {candidateContentAuditStatus:"resource_limit"},
      {candidateContentAuditStatus:"resource_limit",candidateStoredChunksVerified:false,candidateVerifiedFileCount:0},
      {candidateVerifiedChunkCount:-1},
      {status:"source_reconciliation_required"},
    ]) {
      forged = invalid;
      await assert.rejects(client.previewBaselineTransition(descriptor),
        {code:"invalid_transition_preview"});
      assert.equal(client.snapshot, baseline,
        "Rejecting a forged source/Session preview cannot silently activate a Project.");
    }
    assert.equal(client.pendingRequests.size, 0);
  } finally {
    client.close();
    await harness.stop();
  }
});

test("Coordinator applies verified Peer updates by connection within the cached Project", { timeout: 3_000 }, async () => {
  const root = await temporaryRoot();
  let harness;
  let client;
  try {
    const fixture = await publicationFixture(root);
    const baseline = descriptorCoordinatorFields(fixture.descriptor);
    const snapshot = { ...emptySnapshot(), projectUuid: fixture.projectUuid, baseline };
    harness = await coordinatorHarness((socket, message) => {
      if (message.type === "hello") handshake(socket, message, snapshot);
    });
    client = new CoordinatorClient(options(harness.address));
    const initial = await client.connect();
    const socket = [...harness.server.clients][0];
    const peer = { ...baseline, connectionId: "seed", descriptorVerified: true, seedRank: 2,
      observedLatencyMilliseconds: 0, availableChunkCount: 1 };
    const event = async (type, advertisement) => {
      const received = new Promise((resolve) => client.once(type, resolve));
      socket.send(JSON.stringify({ type, protocolVersion: 1, peer: advertisement }));
      await received;
      return (await client.connect()).peers;
    };
    assert.deepEqual(await event("project_peer_joined", { ...peer, projectUuid: "ca1ae088-5d2f-451f-b314-4f98b62cabf4" }), []);
    assert.deepEqual(await event("project_peer_joined", { ...peer, descriptorVerified: false }), []);
    assert.deepEqual(await event("project_peer_joined", peer), [peer]);
    assert.deepEqual(await event("project_peer_joined", peer), [peer]);
    const grown = { ...peer, availableChunkCount: 2 };
    assert.deepEqual(await event("project_peer_updated", grown), [grown]);
    assert.deepEqual(initial.peers, []);
    assert.deepEqual(await event("project_peer_left", grown), []);
    assert.deepEqual(await event("project_peer_left", grown), []);
  } finally {
    client?.close();
    await harness?.stop();
    await cleanup(root);
  }
});

test("Coordinator Publish rejects server conflict/error and timeout instead of reporting success", async () => {
  const root = await temporaryRoot();
  let rejecting;
  let timingOut;
  let client;
  let timeoutClient;
  try {
    const fixture = await publicationFixture(root);
    const snapshot = {
      type: "project_registry_snapshot", protocolVersion: 1, projectId: fixture.projectId,
      projectUuid: fixture.projectUuid, baseline: null, peers: [], serverTimestampUnixMs: Date.now(),
    };
    rejecting = await coordinatorHarness((socket, message) => {
      if (message.type === "hello") handshake(socket, message, snapshot);
      if (message.type === "project_baseline_publish") {
        socket.send(JSON.stringify({
          type: "error", protocolVersion: 1, requestId: message.requestId,
          code: "baseline_revision_conflict", message: "conflict",
        }));
      } else if (message.type === "project_peer_announce") {
        socket.send(JSON.stringify({
          type: "error", protocolVersion: 1, requestId: message.requestId,
          code: "invalid_project_message", message: "invalid endpoint",
        }));
      }
    });
    client = new CoordinatorClient(options(rejecting.address));
    await client.connect();
    await assert.rejects(() => client.publishBaseline(fixture.descriptor), {
      code: "baseline_revision_conflict",
    });
    await assert.rejects(() => client.announce({
      descriptor: fixture.descriptor,
      completeBaseline: true,
      availableChunkCount: 1,
      totalChunkCount: 1,
      endpoint: "not-a-direct-endpoint",
      transferToken: "ephemeral-transfer-token-value",
    }), { code: "invalid_project_message" });

    timingOut = await coordinatorHarness((socket, message) => {
      if (message.type === "hello") handshake(socket, message, snapshot);
    });
    timeoutClient = new CoordinatorClient({ ...options(timingOut.address), timeoutMilliseconds: 100 });
    await timeoutClient.connect();
    await assert.rejects(() => timeoutClient.publishBaseline(fixture.descriptor), {
      code: "coordinator_timeout",
    });
  } finally {
    client?.close();
    timeoutClient?.close();
    await rejecting?.stop();
    await timingOut?.stop();
    await cleanup(root);
  }
});

test("Coordinator error envelopes cannot inject oversized or control-filled diagnostics", async () => {
  const harness = await coordinatorHarness((socket, message) => {
    if (message.type === "hello") handshake(socket, message, emptySnapshot());
  });
  const client = new CoordinatorClient(options(harness.address));
  try {
    await client.connect();
    const socket = [...harness.server.clients][0];
    for (const [payload, expected] of [
      [
        { code: "X".repeat(20_000), message: "Y".repeat(20_000), requestId: "Z".repeat(20_000) },
        { code: "coordinator_protocol_error", message: "Coordinator returned an error.", requestId: "" },
      ],
      [
        { code: "bad\ncode", message: "line1\nline2", requestId: "bad\rrequest" },
        { code: "coordinator_protocol_error", message: "Coordinator returned an error.", requestId: "" },
      ],
      [
        { code: "valid_code", message: "safe\u202Ereversed", requestId: "ok\u2066spoof\u2069" },
        { code: "valid_code", message: "Coordinator returned an error.", requestId: "" },
      ],
      [
        { code: "valid_code", message: "invalid\uD800surrogate", requestId: "bad\uDC00id" },
        { code: "valid_code", message: "Coordinator returned an error.", requestId: "" },
      ],
      [
        { code: "valid_code", message: "Emoji 👩\u200D💻 are valid.", requestId: "req-emoji" },
        { code: "valid_code", message: "Emoji 👩\u200D💻 are valid.", requestId: "req-emoji" },
      ],
      [
        { code: { unexpected: true }, message: { unexpected: true }, requestId: { unexpected: true } },
        { code: "coordinator_protocol_error", message: "Coordinator returned an error.", requestId: "" },
      ],
      [
        { code: "baseline_revision_conflict", message: "Baseline revision conflict.", requestId: "req-123" },
        { code: "baseline_revision_conflict", message: "Baseline revision conflict.", requestId: "req-123" },
      ],
    ]) {
      const received = new Promise((resolve) => client.once("protocolError", resolve));
      socket.send(JSON.stringify({ type: "error", protocolVersion: 1, ...payload }));
      const error = await received;
      assert.equal(error.code, expected.code);
      assert.equal(error.message, expected.message);
      assert.equal(error.details.requestId, expected.requestId);
    }
  } finally {
    client.close();
    await harness.stop();
  }
});
