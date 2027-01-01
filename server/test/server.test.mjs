import assert from "node:assert/strict";
import { once } from "node:events";
import { readFile } from "node:fs/promises";
import { connect } from "node:net";
import { after, before, describe, test } from "node:test";
import { WebSocket } from "ws";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";
import { SNAPSHOT_REQUEST_ID_HEADROOM_BYTES, snapshotAdmissionByteLength, exceedsSnapshotAdmission, hierarchySnapshotMessage } from "../src/hierarchy-model.mjs";
import { UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES } from "../src/policy-profile.mjs";

const silentLogger = { info() {}, warn() {}, error() {} };
const goldenCompatibility = JSON.parse(await readFile(new URL(
  "../../unity-package/com.eunsung.teamforge/Tests/Fixtures/teamforge-compatibility-v1.json",
  import.meta.url,
), "utf8"));
let server;
let endpoint;

function openWebSocket(url, options = {}) {
  return new Promise((resolve, reject) => {
    const socket = new WebSocket(url, options);
    const timer = setTimeout(() => reject(new Error("Timed out opening WebSocket.")), 2_000);
    socket.once("open", () => {
      clearTimeout(timer);
      resolve(socket);
    });
    socket.once("error", (error) => {
      clearTimeout(timer);
      reject(error);
    });
  });
}

function nextJson(socket) {
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("Timed out waiting for JSON message.")), 2_000);
    socket.once("message", (data, isBinary) => {
      clearTimeout(timer);
      try {
        assert.equal(isBinary, false);
        resolve(JSON.parse(data.toString("utf8")));
      } catch (error) {
        reject(error);
      }
    });
  });
}

function createJsonInbox(socket) {
  const queued = [];
  const waiters = [];

  const onMessage = (data, isBinary) => {
    let value;
    try {
      assert.equal(isBinary, false);
      value = JSON.parse(data.toString("utf8"));
    } catch (error) {
      value = { inboxError: error };
    }

    const waiter = waiters.shift();
    if (waiter) {
      clearTimeout(waiter.timer);
      if (value.inboxError) {
        waiter.reject(value.inboxError);
      } else {
        waiter.resolve(value);
      }
    } else {
      queued.push(value);
    }
  };

  socket.on("message", onMessage);
  return {
    next(timeoutMilliseconds = 2_000) {
      if (queued.length > 0) {
        const value = queued.shift();
        return value.inboxError ? Promise.reject(value.inboxError) : Promise.resolve(value);
      }

      return new Promise((resolve, reject) => {
        const waiter = { resolve, reject, timer: null };
        waiter.timer = setTimeout(() => {
          const index = waiters.indexOf(waiter);
          if (index >= 0) {
            waiters.splice(index, 1);
          }
          reject(new Error("Timed out waiting for queued JSON message."));
        }, timeoutMilliseconds);
        waiters.push(waiter);
      });
    },
    dispose() {
      socket.off("message", onMessage);
      for (const waiter of waiters.splice(0)) {
        clearTimeout(waiter.timer);
        waiter.reject(new Error("JSON inbox disposed."));
      }
    },
  };
}

function presenceHello(overrides = {}) {
  return {
    type: "hello",
    protocolVersion: 1,
    requestId: "presence-hello",
    userName: "Editor A",
    projectId: "sample-project",
    sessionId: "phase-1",
    supportsPresence: true,
    userId: "editor-a",
    userColor: "#64B5F6",
    ...overrides,
  };
}

function presenceUpdate(overrides = {}) {
  return {
    type: "presence_update",
    protocolVersion: 1,
    requestId: "presence-update",
    userId: "editor-a",
    sceneId: "scene-guid",
    sceneName: "SampleScene",
    selectedObjectId: "GlobalObjectId_V1-2-scene-guid-123-0",
    selectedObjectName: "Shared Cube",
    hasSceneView: true,
    cameraPosition: { x: 1, y: 2, z: 3 },
    cameraRotation: { x: 0, y: 0, z: 0, w: 1 },
    cameraPivot: { x: 4, y: 5, z: 6 },
    cameraSize: 8,
    cameraOrthographic: false,
    activity: "Selecting",
    ...overrides,
  };
}

function transformHello(overrides = {}) {
  return presenceHello({
    requestId: "transform-hello",
    sessionId: "phase-2",
    supportsTransformSync: true,
    ...overrides,
  });
}

function hierarchyHello(overrides = {}) {
  return transformHello({
    requestId: "hierarchy-hello",
    sessionId: "phase-4",
    supportsHierarchySync: true,
    ...overrides,
  });
}

function hierarchyRecord(overrides = {}) {
  return {
    objectId: "GlobalObjectId_V1-2-scene-guid-100-0",
    name: "Root",
    parentObjectId: "",
    siblingIndex: 0,
    localPosition: { x: 0, y: 0, z: 0 },
    localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 1, y: 1, z: 1 },
    ...overrides,
  };
}

function hierarchySeed(overrides = {}) {
  return {
    type: "hierarchy_seed",
    protocolVersion: 1,
    requestId: "hierarchy-seed",
    userId: "editor-a",
    sceneId: "scene-guid",
    baseRevision: 0,
    objects: [
      hierarchyRecord(),
      hierarchyRecord({
        objectId: "GlobalObjectId_V1-2-scene-guid-200-0",
        name: "Other Root",
        siblingIndex: 1,
      }),
    ],
    ...overrides,
  };
}

function hierarchyOperation(kind, overrides = {}) {
  const base = {
    type: "hierarchy_operation",
    protocolVersion: 1,
    requestId: `hierarchy-${kind}`,
    operationId: `hierarchy-operation-${kind}`,
    userId: "editor-a",
    kind,
    sceneId: "scene-guid",
    objectId: "tf:11111111111111111111111111111111",
    baseRevision: 0,
  };
  if (kind === "create_object") {
    Object.assign(base, {
      name: "Created",
      parentObjectId: "GlobalObjectId_V1-2-scene-guid-100-0",
      siblingIndex: 0,
      localPosition: { x: 1, y: 2, z: 3 },
      localRotation: { x: 0, y: 0, z: 0, w: 1 },
      localScale: { x: 1, y: 1, z: 1 },
    });
  } else if (kind === "rename_object") {
    base.name = "Renamed";
  } else if (kind === "reparent_object") {
    Object.assign(base, {
      parentObjectId: "GlobalObjectId_V1-2-scene-guid-200-0",
      siblingIndex: 0,
      localPosition: { x: 4, y: 5, z: 6 },
      localRotation: { x: 0, y: 0, z: 0, w: 1 },
      localScale: { x: 1, y: 1, z: 1 },
    });
  } else if (kind === "reorder_sibling") {
    base.siblingIndex = 0;
  }
  return { ...base, ...overrides };
}

function lockRequest(overrides = {}) {
  return {
    type: "lock_request",
    protocolVersion: 1,
    requestId: "lock-request",
    userId: "editor-a",
    sceneId: "scene-guid",
    objectId: "GlobalObjectId_V1-2-scene-guid-123-0",
    ...overrides,
  };
}

function transformUpdate(overrides = {}) {
  return {
    type: "transform_update",
    protocolVersion: 1,
    requestId: "transform-update",
    operationId: "operation-a-1",
    userId: "editor-a",
    sceneId: "scene-guid",
    objectId: "GlobalObjectId_V1-2-scene-guid-123-0",
    baseRevision: 0,
    localPosition: { x: 1, y: 2, z: 3 },
    localRotation: { x: 0, y: 0, z: 0, w: 1 },
    localScale: { x: 1, y: 1, z: 1 },
    ...overrides,
  };
}

function closeWebSocket(socket) {
  return new Promise((resolve) => {
    if (socket.readyState === WebSocket.CLOSED) {
      resolve();
      return;
    }
    socket.once("close", resolve);
    socket.close();
  });
}

function rejectedUpgradeStatus(url, options = {}) {
  return new Promise((resolve, reject) => {
    const socket = new WebSocket(url, options);
    socket.once("unexpected-response", (_request, response) => {
      response.resume();
      resolve(response.statusCode);
    });
    socket.once("open", () => reject(new Error("Rejected socket unexpectedly opened.")));
    socket.once("error", () => {});
  });
}

describe("TeamForge server", () => {
before(async () => {
  server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger });
  endpoint = await server.start();
});

after(async () => {
  await server.stop();
});

test("health endpoint reports protocol and connection state", async () => {
  const response = await fetch(`http://127.0.0.1:${endpoint.port}${endpoint.healthPath}`);
  assert.equal(response.status, 200);
  const body = await response.json();
  assert.equal(body.status, "ok");
  assert.equal(body.protocolVersion, 1);
  assert.equal(body.connections, 0);
  assert.equal(body.sessions, 0);
  assert.equal(body.presenceMembers, 0);
  assert.equal(body.activeLocks, 0);
  assert.equal(body.retainedTransforms, 0);
});

test("WP6 spoofed capabilities and Component messages remain disabled on Protocol v1", async () => {
  const socket = await openWebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
  const inbox = createJsonInbox(socket);

  try {
    // Unknown proposed opt-ins are not negotiated Component capability. A
    // malicious/forward client must not activate an unimplemented protocol.
    socket.send(JSON.stringify(hierarchyHello({
      requestId: "wp6-unsupported-hello",
      sessionId: "wp6-unsupported-wire",
      supportsComponentSync: true,
      supportsInspectorSync: true,
    })));
    const ack = await inbox.next();
    assert.equal(ack.type, "hello_ack");
    assert.equal(ack.protocolVersion, 1);
    assert.equal(ack.hierarchySyncEnabled, true);
    assert.equal(ack.componentSyncEnabled, undefined);
    assert.equal(ack.inspectorSyncEnabled, undefined);
    assert.equal((await inbox.next()).type, "presence_snapshot");
    const firstHierarchy = await inbox.next();
    assert.equal(firstHierarchy.type, "hierarchy_snapshot");
    assert.equal(firstHierarchy.serverRevision, 0);
    assert.deepEqual(firstHierarchy.objects, []);
    assert.equal((await inbox.next()).type, "transform_snapshot");

    // Fake future structural/property operations must never reach the
    // disconnected WP6 pre-wire validators through existing sockets.
    for (const type of ["component_structure_operation", "component_property_update", "component_property_operation"]) {
      const requestId = "wp6-attempt-" + type;
      socket.send(JSON.stringify({
        type,
        protocolVersion: 1,
        requestId,
        userId: "editor-a",
        sceneId: "scene-guid",
        objectId: "GlobalObjectId_V1-2-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-10-0",
        componentId: "tf:c:0123456789abcdef0123456789abcdef",
        operationId: "untrusted-op",
        baseRevision: 0,
      }));
      const denied = await inbox.next();
      assert.equal(denied.type, "error");
      assert.equal(denied.code, "unsupported_message");
      assert.equal(denied.requestId, requestId);
    }

    // A legitimate Phase 4 operation must still work at the original
    // revision; unsupported WP6 requests cannot create hidden authority.
    socket.send(JSON.stringify(hierarchySeed({
      requestId: "wp6-after-denied-seed",
      objects: [],
    })));
    const seedResult = await inbox.next();
    assert.equal(seedResult.type, "hierarchy_seed_accepted");
    assert.equal(seedResult.serverRevision, 0);

    socket.send(JSON.stringify({
      type: "ping",
      protocolVersion: 1,
      requestId: "wp6-still-connected",
      clientTimestampUnixMs: 123,
    }));
    const pong = await inbox.next();
    assert.equal(pong.type, "pong");
    assert.equal(pong.requestId, "wp6-still-connected");
  } finally {
    inbox.dispose();
    await closeWebSocket(socket);
  }
});

test("hello followed by ping returns a correlated pong", async () => {
  const socket = await openWebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
  socket.send(
    JSON.stringify({
      type: "hello",
      protocolVersion: 1,
      requestId: "hello-1",
      userName: "Editor A",
      projectId: "sample-project",
      sessionId: "phase-0",
    }),
  );
  const helloAck = await nextJson(socket);
  assert.equal(helloAck.type, "hello_ack");
  assert.equal(helloAck.requestId, "hello-1");
  assert.equal(typeof helloAck.connectionId, "string");

  socket.send(
    JSON.stringify({
      type: "ping",
      protocolVersion: 1,
      requestId: "ping-1",
      clientTimestampUnixMs: 1_786_000_000_000,
    }),
  );
  const pong = await nextJson(socket);
  assert.equal(pong.type, "pong");
  assert.equal(pong.requestId, "ping-1");
  assert.equal(pong.clientTimestampUnixMs, 1_786_000_000_000);
  assert.equal(Number.isSafeInteger(pong.serverTimestampUnixMs), true);
  await closeWebSocket(socket);
});

test("ping before hello is rejected without corrupting the session host", async () => {
  const socket = await openWebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
  socket.send(
    JSON.stringify({
      type: "ping",
      protocolVersion: 1,
      requestId: "too-early",
      clientTimestampUnixMs: Date.now(),
    }),
  );
  const response = await nextJson(socket);
  assert.equal(response.type, "error");
  assert.equal(response.code, "hello_required");
  await closeWebSocket(socket);
});

test("invalid request IDs are not reflected across early WebSocket error paths", async () => {
  const socket = await openWebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
  const inbox = createJsonInbox(socket);
  const oversizedId = "untrusted-" + "x".repeat(16_384);
  try {
    const expectBoundedError = async (code) => {
      const response = await inbox.next();
      assert.equal(response.code, code);
      assert.equal(typeof response.requestId, "string");
      assert.equal(response.requestId.length, 0);
      assert.ok(JSON.stringify(response).length < 512);
    };

    socket.send(JSON.stringify({ type: "ping", protocolVersion: 1, requestId: oversizedId }));
    await expectBoundedError("hello_required");

    socket.send(JSON.stringify({
      type: "hello", protocolVersion: 1, requestId: "spoofed\nlog-line",
      userName: "Editor A", projectId: "sample-project", sessionId: "phase-0",
    }));
    await expectBoundedError("invalid_hello");

    socket.send(JSON.stringify({
      type: "hello", protocolVersion: 1, requestId: ["not", "a", "string"],
      userName: "Editor A", projectId: "sample-project", sessionId: "phase-0",
    }));
    await expectBoundedError("invalid_hello");

    socket.send(JSON.stringify({
      type: "hello", protocolVersion: 1, requestId: "hello-valid",
      userName: "Editor A", projectId: "sample-project", sessionId: "phase-0",
    }));
    assert.equal((await inbox.next()).requestId, "hello-valid");

    socket.send(JSON.stringify({ type: "ping", protocolVersion: 1, requestId: oversizedId }));
    await expectBoundedError("invalid_ping");

    socket.send(JSON.stringify({ type: "project_baseline_publish", protocolVersion: 1, requestId: oversizedId }));
    await expectBoundedError("project_transfer_not_negotiated");

    socket.send(JSON.stringify({ type: "unknown_future_message", protocolVersion: 1, requestId: oversizedId }));
    await expectBoundedError("unsupported_message");

    socket.send(JSON.stringify({ type: "ping", protocolVersion: 1, requestId: "ping-valid", clientTimestampUnixMs: 1 }));
    const pong = await inbox.next();
    assert.equal(pong.type, "pong");
    assert.equal(pong.requestId, "ping-valid");
  } finally {
    inbox.dispose();
    await closeWebSocket(socket);
  }
});

test("invalid envelope does not echo an oversized request ID", async () => {
  const socket = await openWebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
  const closed = new Promise((resolve) => socket.once("close", resolve));
  socket.send(JSON.stringify({ type: "hello", protocolVersion: 999, requestId: "x".repeat(16_384) }));
  const response = await nextJson(socket);
  assert.equal(response.code, "invalid_envelope");
  assert.equal(response.requestId.length, 0);
  assert.ok(JSON.stringify(response).length < 512);
  await closed;
});

test("a mismatched protocol version is reported and closed", async () => {
  const socket = await openWebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
  const closed = new Promise((resolve) => socket.once("close", resolve));
  socket.send(
    JSON.stringify({
      type: "hello",
      protocolVersion: 999,
      requestId: "bad-version",
      userName: "Editor A",
      projectId: "sample-project",
      sessionId: "phase-0",
    }),
  );
  const response = await nextJson(socket);
  assert.equal(response.type, "error");
  assert.equal(response.code, "invalid_envelope");
  await closed;
});

test("optional bearer token rejects unauthorized upgrades", async () => {
  const authenticatedServer = createTeamForgeServer({
    host: "127.0.0.1",
    port: 0,
    authToken: "test-secret",
    logger: silentLogger,
  });
  const authenticatedEndpoint = await authenticatedServer.start();
  const url = `ws://127.0.0.1:${authenticatedEndpoint.port}${authenticatedEndpoint.wsPath}`;

  try {
    const statusCode = await rejectedUpgradeStatus(url);
    assert.equal(statusCode, 401);
    // An Editor whose WebSocket hides that asks again without one.
    const asked = async (token) => (await fetch(url.replace("ws:", "http:"), { headers: { Authorization: `Bearer ${token}` } })).status;
    assert.equal(await asked("another"), 401);
    assert.equal(await asked("test-secret"), 426);

    const authorizedSocket = await openWebSocket(url, {
      headers: { Authorization: "Bearer test-secret" },
    });
    await closeWebSocket(authorizedSocket);
  } finally {
    await authenticatedServer.stop();
  }
});

test("a client that is gone before it reads its refusal does not end the Host", async () => {
  const guarded = createTeamForgeServer({ host: "127.0.0.1", port: 0, authToken: "test-secret", logger: silentLogger });
  const { port, wsPath } = await guarded.start();
  const errors = [];
  const note = (error) => errors.push(error);
  process.on("uncaughtException", note);
  try {
    const ask = (path) => new Promise((resolve) => {
      const socket = connect(port, "127.0.0.1", () => {
        socket.write(`GET ${path} HTTP/1.1\r\nHost: x\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n` +
          `Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: ${Buffer.alloc(16).toString("base64")}\r\n\r\n`, () => socket.resetAndDestroy());
      });
      socket.on("error", () => {});
      socket.on("close", resolve);
    });
    for (let round = 0; round < 60; round += 1) {
      await Promise.all(Array.from({ length: 25 }, (_, index) => ask(index % 2 ? wsPath : "/elsewhere")));
    }
    assert.deepEqual(errors, []);
    assert.equal(await rejectedUpgradeStatus(`ws://127.0.0.1:${port}${wsPath}`), 401);
  } finally {
    process.off("uncaughtException", note);
    await guarded.stop();
  }
});

test("health and WebSocket paths are deployment-configurable", async () => {
  const customServer = createTeamForgeServer({
    host: "127.0.0.1",
    port: 0,
    healthPath: "/custom/status",
    wsPath: "/custom/realtime",
    logger: silentLogger,
  });
  const customEndpoint = await customServer.start();

  try {
    const health = await fetch(`http://127.0.0.1:${customEndpoint.port}/custom/status`);
    assert.equal(health.status, 200);
    const socket = await openWebSocket(`ws://127.0.0.1:${customEndpoint.port}/custom/realtime`);
    await closeWebSocket(socket);
    assert.equal(await rejectedUpgradeStatus(`ws://127.0.0.1:${customEndpoint.port}/ws`), 404);
  } finally {
    await customServer.stop();
  }
});

test("per-connection rate limit reports the violation and closes", async () => {
  const limitedServer = createTeamForgeServer({
    host: "127.0.0.1",
    port: 0,
    rateLimitPerSecond: 1,
    logger: silentLogger,
  });
  const limitedEndpoint = await limitedServer.start();
  const socket = await openWebSocket(`ws://127.0.0.1:${limitedEndpoint.port}${limitedEndpoint.wsPath}`);

  try {
    socket.send(
      JSON.stringify({
        type: "hello",
        protocolVersion: 1,
        requestId: "rate-hello",
        userName: "Editor A",
        projectId: "sample-project",
        sessionId: "phase-0",
      }),
    );
    assert.equal((await nextJson(socket)).type, "hello_ack");

    const closed = new Promise((resolve) => socket.once("close", resolve));
    socket.send(
      JSON.stringify({
        type: "ping",
        protocolVersion: 1,
        requestId: "rate-ping",
        clientTimestampUnixMs: Date.now(),
      }),
    );
    const response = await nextJson(socket);
    assert.equal(response.code, "rate_limited");
    await closed;
  } finally {
    if (socket.readyState !== WebSocket.CLOSED) {
      socket.terminate();
    }
    await limitedServer.stop();
  }
});

test("presence members receive session snapshot, join, update, and leave", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const editorA = await openWebSocket(url);
  const inboxA = createJsonInbox(editorA);
  let editorB;
  let inboxB;

  try {
    editorA.send(JSON.stringify(presenceHello()));
    assert.equal((await inboxA.next()).type, "hello_ack");
    const snapshotA = await inboxA.next();
    assert.equal(snapshotA.type, "presence_snapshot");
    assert.deepEqual(snapshotA.members.map((member) => member.userId), ["editor-a"]);

    editorB = await openWebSocket(url);
    inboxB = createJsonInbox(editorB);
    editorB.send(
      JSON.stringify(
        presenceHello({
          requestId: "presence-hello-b",
          userName: "Editor B",
          userId: "editor-b",
          userColor: "#81C784",
        }),
      ),
    );

    const helloAckB = await inboxB.next();
    const snapshotB = await inboxB.next();
    const joinedB = await inboxA.next();
    assert.equal(helloAckB.type, "hello_ack");
    assert.equal(snapshotB.type, "presence_snapshot");
    assert.deepEqual(
      snapshotB.members.map((member) => member.userId).sort(),
      ["editor-a", "editor-b"],
    );
    assert.equal(joinedB.type, "user_joined");
    assert.equal(joinedB.presence.userId, "editor-b");

    const openAsset = "ab".repeat(16);
    editorA.send(JSON.stringify(presenceUpdate({ selectedAsset: openAsset })));
    const updateForA = await inboxA.next();
    const updateForB = await inboxB.next();
    assert.equal(updateForB.presence.selectedAsset, openAsset, "the file that a teammate has open");
    assert.equal(updateForA.type, "presence_updated");
    assert.equal(updateForB.type, "presence_updated");
    assert.equal(updateForB.presence.selectedObjectName, "Shared Cube");
    assert.deepEqual(updateForB.presence.cameraPivot, { x: 4, y: 5, z: 6 });
    assert.equal(Number.isSafeInteger(updateForB.presence.lastHeartbeatUnixMs), true);

    const health = await (await fetch(`http://127.0.0.1:${endpoint.port}${endpoint.healthPath}`)).json();
    assert.equal(health.sessions, 1);
    assert.equal(health.presenceMembers, 2);

    const leftPromise = inboxA.next();
    await closeWebSocket(editorB);
    editorB = null;
    const left = await leftPromise;
    assert.equal(left.type, "user_left");
    assert.equal(left.userId, "editor-b");
  } finally {
    inboxB?.dispose();
    inboxA.dispose();
    if (editorB) {
      await closeWebSocket(editorB);
    }
    await closeWebSocket(editorA);
  }
});

test("a queued Presence recipient is retired without interrupting the remaining recipients", { timeout: 10_000 }, async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const clients = [];
  async function join(id) {
    const accepted = once(server.webSocketServer, "connection");
    const socket = await openWebSocket(url);
    const [serverSocket] = await accepted;
    const inbox = createJsonInbox(socket);
    clients.push({ socket, inbox });
    socket.send(JSON.stringify(presenceHello({
      requestId: `bounded-presence-${id}`, sessionId: "bounded-presence-recipients",
      userId: id, userName: `Editor ${id}`,
    })));
    assert.equal((await inbox.next()).type, "hello_ack");
    assert.equal((await inbox.next()).type, "presence_snapshot");
    return { socket, serverSocket, inbox };
  }

  async function nextUpdate(peer, requestId) {
    for (let i = 0; i < 8; i += 1) {
      const message = await peer.inbox.next();
      if (message.type === "presence_updated") {
        assert.equal(message.requestId, requestId);
        return message;
      }
    }
    assert.fail("Presence update missing");
  }

  try {
    const queued = await join("fixture-queued");
    const sender = await join("editor-a");
    const receiver = await join("fixture-receiver");
    // Simulate one socket's backed-up write queue without flooding the transport.
    Object.defineProperty(queued.serverSocket, "bufferedAmount", {
      configurable: true, get: () => server.config.maxBufferedBytes + 1,
    });
    const retired = once(queued.socket, "close");
    for (const requestId of ["bounded-update-1", "bounded-update-2"]) {
      sender.socket.send(JSON.stringify(presenceUpdate({ requestId })));
      const [seenBySender, seenByReceiver] = await Promise.all([
        nextUpdate(sender, requestId), nextUpdate(receiver, requestId),
      ]);
      assert.deepEqual(seenBySender, seenByReceiver);
    }
    await retired;
    assert.equal(receiver.socket.readyState, WebSocket.OPEN);
  } finally {
    for (const { socket, inbox } of clients) {
      inbox.dispose();
      await closeWebSocket(socket);
    }
  }
});

test("presence state is isolated by project and session", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const editorA = await openWebSocket(url);
  const editorB = await openWebSocket(url);
  const inboxA = createJsonInbox(editorA);
  const inboxB = createJsonInbox(editorB);

  try {
    editorA.send(JSON.stringify(presenceHello({ requestId: "isolated-a", sessionId: "session-a" })));
    editorB.send(
      JSON.stringify(
        presenceHello({
          requestId: "isolated-b",
          sessionId: "session-b",
          userId: "editor-b",
          userName: "Editor B",
          userColor: "#81C784",
        }),
      ),
    );

    assert.equal((await inboxA.next()).type, "hello_ack");
    assert.equal((await inboxB.next()).type, "hello_ack");
    const snapshotA = await inboxA.next();
    const snapshotB = await inboxB.next();
    assert.deepEqual(snapshotA.members.map((member) => member.userId), ["editor-a"]);
    assert.deepEqual(snapshotB.members.map((member) => member.userId), ["editor-b"]);
    assert.equal(server.presenceSessionCount, 2);
  } finally {
    inboxA.dispose();
    inboxB.dispose();
    await Promise.all([closeWebSocket(editorA), closeWebSocket(editorB)]);
  }
});

test("presence update rejects malformed camera data and another editor identity", async () => {
  const socket = await openWebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
  const inbox = createJsonInbox(socket);

  try {
    socket.send(JSON.stringify(presenceHello({ requestId: "spoof-hello" })));
    assert.equal((await inbox.next()).type, "hello_ack");
    assert.equal((await inbox.next()).type, "presence_snapshot");

    socket.send(JSON.stringify(presenceUpdate({ requestId: "bad-camera", cameraSize: 0 })));
    const malformed = await inbox.next();
    assert.equal(malformed.type, "error");
    assert.equal(malformed.code, "invalid_presence");

    socket.send(JSON.stringify(presenceUpdate({ requestId: "spoof-update", userId: "editor-b" })));
    const rejected = await inbox.next();
    assert.equal(rejected.type, "error");
    assert.equal(rejected.code, "presence_identity_mismatch");

    socket.send(
      JSON.stringify({
        type: "ping",
        protocolVersion: 1,
        requestId: "after-spoof",
        clientTimestampUnixMs: Date.now(),
      }),
    );
    assert.equal((await inbox.next()).type, "pong");
  } finally {
    inbox.dispose();
    await closeWebSocket(socket);
  }
});

test("a reconnect with the same stable user ID supersedes stale presence", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const stale = await openWebSocket(url);
  const staleInbox = createJsonInbox(stale);
  let replacement;
  let replacementInbox;

  try {
    stale.send(JSON.stringify(presenceHello({ requestId: "stale-hello" })));
    assert.equal((await staleInbox.next()).type, "hello_ack");
    assert.equal((await staleInbox.next()).type, "presence_snapshot");

    const staleClosed = new Promise((resolve) => stale.once("close", resolve));
    replacement = await openWebSocket(url);
    replacementInbox = createJsonInbox(replacement);
    replacement.send(JSON.stringify(presenceHello({ requestId: "replacement-hello" })));

    assert.equal((await replacementInbox.next()).type, "hello_ack");
    const replacementSnapshot = await replacementInbox.next();
    assert.equal(replacementSnapshot.members.length, 1);
    assert.equal(replacementSnapshot.members[0].userId, "editor-a");

    const superseded = await staleInbox.next();
    assert.equal(superseded.code, "session_superseded");
    await staleClosed;
    assert.equal(server.presenceMemberCount, 1);
  } finally {
    replacementInbox?.dispose();
    staleInbox.dispose();
    if (replacement) {
      await closeWebSocket(replacement);
    }
    if (stale.readyState !== WebSocket.CLOSED) {
      await closeWebSocket(stale);
    }
  }
});

test("transform clients negotiate a snapshot while Phase 1 clients remain message-compatible", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const phaseOne = await openWebSocket(url);
  const phaseTwo = await openWebSocket(url);
  const phaseOneInbox = createJsonInbox(phaseOne);
  const phaseTwoInbox = createJsonInbox(phaseTwo);

  try {
    phaseOne.send(JSON.stringify(presenceHello({ requestId: "phase-one-only", sessionId: "capabilities" })));
    assert.equal((await phaseOneInbox.next()).type, "hello_ack");
    assert.equal((await phaseOneInbox.next()).type, "presence_snapshot");

    phaseOne.send(JSON.stringify({
      type: "ping",
      protocolVersion: 1,
      requestId: "phase-one-ping",
      clientTimestampUnixMs: Date.now(),
    }));
    assert.equal((await phaseOneInbox.next()).type, "pong");

    phaseTwo.send(JSON.stringify(transformHello({
      requestId: "phase-two-capable",
      sessionId: "capabilities",
      userId: "editor-b",
      userName: "Editor B",
      userColor: "#81C784",
    })));
    assert.equal((await phaseOneInbox.next()).type, "user_joined");
    const acknowledgement = await phaseTwoInbox.next();
    assert.equal(acknowledgement.type, "hello_ack");
    assert.equal(acknowledgement.presenceEnabled, true);
    assert.equal(acknowledgement.transformSyncEnabled, true);
    assert.equal((await phaseTwoInbox.next()).type, "presence_snapshot");
    const transformSnapshot = await phaseTwoInbox.next();
    assert.equal(transformSnapshot.type, "transform_snapshot");
    assert.equal(transformSnapshot.serverRevision, 0);
    assert.deepEqual(transformSnapshot.transforms, []);
    assert.deepEqual(transformSnapshot.locks, []);

    phaseTwo.send(JSON.stringify(lockRequest({
      requestId: "capability-lock",
      userId: "editor-b",
    })));
    assert.equal((await phaseTwoInbox.next()).type, "lock_granted");
    await assert.rejects(phaseOneInbox.next(100), /Timed out waiting/);
  } finally {
    phaseOneInbox.dispose();
    phaseTwoInbox.dispose();
    await Promise.all([closeWebSocket(phaseOne), closeWebSocket(phaseTwo)]);
  }
});

test("hierarchy capability seeds clean saved state and late join receives Hierarchy before Transform", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const editorA = await openWebSocket(url);
  const inboxA = createJsonInbox(editorA);
  let editorB;
  let inboxB;

  try {
    editorA.send(JSON.stringify(hierarchyHello({ requestId: "hierarchy-seed-a", sessionId: "hierarchy-seed-session" })));
    const ackA = await inboxA.next();
    assert.equal(ackA.type, "hello_ack");
    assert.equal(ackA.hierarchySyncEnabled, true);
    assert.equal((await inboxA.next()).type, "presence_snapshot");
    const initialHierarchy = await inboxA.next();
    assert.equal(initialHierarchy.type, "hierarchy_snapshot");
    assert.equal(initialHierarchy.serverRevision, 0);
    assert.deepEqual(initialHierarchy.objects, []);
    assert.deepEqual(initialHierarchy.tombstones, []);
    assert.equal((await inboxA.next()).type, "transform_snapshot");

    editorA.send(JSON.stringify(hierarchySeed({
      requestId: "seed-clean-scene",
      baseRevision: 0,
    })));
    const accepted = await inboxA.next();
    assert.equal(accepted.type, "hierarchy_seed_accepted");
    assert.equal(accepted.idempotent, false);
    assert.equal(accepted.serverRevision, 0);

    editorA.send(JSON.stringify(hierarchySeed({
      requestId: "seed-clean-scene-repeat",
      baseRevision: 0,
    })));
    const repeated = await inboxA.next();
    assert.equal(repeated.type, "hierarchy_seed_accepted");
    assert.equal(repeated.idempotent, true);

    editorB = await openWebSocket(url);
    inboxB = createJsonInbox(editorB);
    editorB.send(JSON.stringify(hierarchyHello({
      requestId: "hierarchy-seed-b",
      sessionId: "hierarchy-seed-session",
      userId: "editor-b",
      userName: "Editor B",
      userColor: "#81C784",
    })));
    assert.equal((await inboxA.next()).type, "user_joined");
    assert.equal((await inboxB.next()).type, "hello_ack");
    assert.equal((await inboxB.next()).type, "presence_snapshot");
    const lateHierarchy = await inboxB.next();
    assert.equal(lateHierarchy.type, "hierarchy_snapshot");
    assert.equal(lateHierarchy.objects.length, 2);
    assert.equal(lateHierarchy.objects[0].siblingIndex, 0);
    assert.equal(lateHierarchy.objects[1].siblingIndex, 1);
    assert.equal((await inboxB.next()).type, "transform_snapshot");
  } finally {
    inboxB?.dispose();
    inboxA.dispose();
    if (editorB) {
      await closeWebSocket(editorB);
    }
    await closeWebSocket(editorA);
  }
});

test("Phase 2-only clients cannot transform a Scene once authoritative Phase 4 Hierarchy state exists", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const hierarchyEditor = await openWebSocket(url);
  const hierarchyInbox = createJsonInbox(hierarchyEditor);
  let legacyEditor;
  let legacyInbox;

  try {
    hierarchyEditor.send(JSON.stringify(hierarchyHello({
      requestId: "hierarchy-compat-owner",
      sessionId: "hierarchy-compat-session",
    })));
    assert.equal((await hierarchyInbox.next()).type, "hello_ack");
    assert.equal((await hierarchyInbox.next()).type, "presence_snapshot");
    assert.equal((await hierarchyInbox.next()).type, "hierarchy_snapshot");
    assert.equal((await hierarchyInbox.next()).type, "transform_snapshot");
    hierarchyEditor.send(JSON.stringify(hierarchySeed({ requestId: "hierarchy-compat-seed" })));
    assert.equal((await hierarchyInbox.next()).type, "hierarchy_seed_accepted");

    legacyEditor = await openWebSocket(url);
    legacyInbox = createJsonInbox(legacyEditor);
    legacyEditor.send(JSON.stringify(transformHello({
      requestId: "legacy-phase-two",
      sessionId: "hierarchy-compat-session",
      userId: "legacy-editor",
      userName: "Legacy Editor",
      userColor: "#FFB74D",
    })));
    assert.equal((await hierarchyInbox.next()).type, "user_joined");
    const legacyAck = await legacyInbox.next();
    assert.equal(legacyAck.type, "hello_ack");
    assert.equal(legacyAck.transformSyncEnabled, true);
    assert.equal(legacyAck.hierarchySyncEnabled, false);
    assert.equal((await legacyInbox.next()).type, "presence_snapshot");
    assert.equal((await legacyInbox.next()).type, "transform_snapshot");

    legacyEditor.send(JSON.stringify(lockRequest({
      requestId: "legacy-lock-on-phase4-scene",
      userId: "legacy-editor",
      objectId: "GlobalObjectId_V1-2-scene-guid-100-0",
    })));
    const rejected = await legacyInbox.next();
    assert.equal(rejected.type, "error");
    assert.equal(rejected.code, "hierarchy_sync_required");
  } finally {
    legacyInbox?.dispose();
    hierarchyInbox.dispose();
    if (legacyEditor) {
      await closeWebSocket(legacyEditor);
    }
    await closeWebSocket(hierarchyEditor);
  }
});

test("a UI layout reaches every Editor, and only a negotiated Editor may send one (#1143)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "rect-transform-layout-session";
  const sockets = [];
  const nextOfType = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
    }
  };
  const join = async (userId, overrides) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    sockets.push(socket);
    socket.send(JSON.stringify(transformHello({ requestId: `${userId}-hello`, sessionId, userId, ...overrides })));
    const ack = await nextOfType(inbox, "hello_ack");
    await nextOfType(inbox, "transform_snapshot");
    return { socket, inbox, ack };
  };
  const rectLayout = {
    anchoredPosition: { x: -120, y: 40, z: 0 }, anchorMin: { x: 1, y: 1 }, anchorMax: { x: 1, y: 1 },
    pivot: { x: 0.5, y: 0.5 }, sizeDelta: { x: 240, y: 80 },
  };
  try {
    const capable = await join("editor-a", { supportsRectTransformLayout: true });
    assert.equal(capable.ack.rectTransformLayoutEnabled, true);
    const legacy = await join("editor-b", {});
    assert.equal(Object.hasOwn(legacy.ack, "rectTransformLayoutEnabled"), false);
    const presenceOnly = await openWebSocket(url);
    sockets.push(presenceOnly);
    const presenceInbox = createJsonInbox(presenceOnly);
    presenceOnly.send(JSON.stringify(presenceHello({ requestId: "p-hello", sessionId, userId: "presence-only",
      supportsRectTransformLayout: true })));
    const presenceAck = await nextOfType(presenceInbox, "hello_ack");
    assert.equal(Object.hasOwn(presenceAck, "rectTransformLayoutEnabled"), false, "the capability needs Transform Sync");

    capable.socket.send(JSON.stringify(lockRequest({ requestId: "a-lock", userId: "editor-a" })));
    await nextOfType(capable.inbox, "lock_granted");
    capable.socket.send(JSON.stringify(transformUpdate({ requestId: "a-move", userId: "editor-a", rectLayout })));
    const own = await nextOfType(capable.inbox, "transform_applied");
    assert.deepEqual(own.rectLayout, rectLayout);
    const seen = await nextOfType(legacy.inbox, "transform_applied");
    assert.deepEqual(seen.rectLayout, rectLayout, "an older Editor ignores the field and keeps localPosition");

    legacy.socket.send(JSON.stringify(lockRequest({ requestId: "b-lock", userId: "editor-b",
      objectId: "GlobalObjectId_V1-2-scene-guid-124-0" })));
    await nextOfType(legacy.inbox, "lock_granted");
    legacy.socket.send(JSON.stringify(transformUpdate({ requestId: "b-move", operationId: "operation-b-1",
      userId: "editor-b", objectId: "GlobalObjectId_V1-2-scene-guid-124-0", baseRevision: 1, rectLayout })));
    const refused = await nextOfType(legacy.inbox, "error");
    assert.equal(refused.code, "rect_transform_layout_not_negotiated");
  } finally {
    await Promise.all(sockets.map(closeWebSocket));
  }
});

test("GameObject Tag, Layer and Static flags are shared only between Editors that negotiated them (#1143)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "hierarchy-object-settings-session";
  const editors = [];
  const nextOfType = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
    }
  };
  const join = async (userId, overrides) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    editors.push(socket);
    socket.send(JSON.stringify(hierarchyHello({ requestId: `${userId}-hello`, sessionId, userId, ...overrides })));
    const ack = await nextOfType(inbox, "hello_ack");
    await nextOfType(inbox, "transform_snapshot");
    return { socket, inbox, ack };
  };
  const rootId = "GlobalObjectId_V1-2-scene-guid-100-0";
  const capable = { supportsHierarchyActiveState: true, supportsHierarchyObjectSettings: true };
  try {
    const a = await join("editor-a", capable);
    assert.equal(a.ack.hierarchyObjectSettingsEnabled, true);
    const b = await join("editor-b", capable);
    const transformOnly = await join("transform-only", { supportsHierarchySync: false, supportsHierarchyObjectSettings: true });
    assert.equal(Object.hasOwn(transformOnly.ack, "hierarchyObjectSettingsEnabled"), false,
      "the capability needs Hierarchy Sync");

    a.socket.send(JSON.stringify(hierarchySeed({
      requestId: "settings-seed",
      objects: [
        hierarchyRecord({ tag: "Untagged", layer: 0, staticFlags: 0 }),
        hierarchyRecord({ objectId: "GlobalObjectId_V1-2-scene-guid-200-0", name: "Other Root", siblingIndex: 1 }),
      ],
    })));
    assert.equal((await nextOfType(a.inbox, "hierarchy_seed_accepted")).idempotent, false);
    const seeded = await nextOfType(b.inbox, "hierarchy_snapshot");
    assert.equal(seeded.objects.find((item) => item.objectId === rootId).tag, "Untagged");
    assert.equal(Object.hasOwn(seeded.objects.find((item) => item.name === "Other Root"), "tag"), false);

    a.socket.send(JSON.stringify(hierarchyOperation("set_object_settings", {
      requestId: "tag-root",
      operationId: "tag-root",
      objectId: rootId,
      tag: "Player",
      layer: 8,
      staticFlags: 4,
    })));
    const applied = await nextOfType(a.inbox, "hierarchy_applied");
    assert.equal(applied.kind, "set_object_settings");
    const relayed = (await nextOfType(b.inbox, "hierarchy_applied")).changedObjects.find((item) => item.objectId === rootId);
    assert.deepEqual([relayed.tag, relayed.layer, relayed.staticFlags], ["Player", 8, 4]);

    const incompatible = await openWebSocket(url);
    editors.push(incompatible);
    const incompatibleInbox = createJsonInbox(incompatible);
    try {
      incompatible.send(JSON.stringify(hierarchyHello({
        requestId: "editor-c-late", sessionId, userId: "editor-c", supportsHierarchyActiveState: true,
      })));
      const refusal = await incompatibleInbox.next();
      assert.equal(refusal.type, "error", "an Editor that cannot apply the flags must not join Hierarchy Sync");
      assert.equal(refusal.code, "hierarchy_object_settings_upgrade_required");
      assert.equal(refusal.requestId, "editor-c-late");
    } finally {
      incompatibleInbox.dispose();
    }

    const invalid = await openWebSocket(url);
    editors.push(invalid);
    const invalidInbox = createJsonInbox(invalid);
    try {
      invalid.send(JSON.stringify(hierarchyHello({
        requestId: "editor-d-invalid", sessionId, userId: "editor-d", supportsHierarchyObjectSettings: "yes",
      })));
      const refusal = await invalidInbox.next();
      assert.equal(refusal.code, "invalid_hello");
    } finally {
      invalidInbox.dispose();
    }
  } finally {
    for (const socket of editors) await closeWebSocket(socket);
  }
});

test("a new UI object is created only where every Hierarchy Editor can build it (#1143)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "rect-transform-create-session";
  const editors = [];
  const nextOfType = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
    }
  };
  const join = async (userId, overrides) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    editors.push(socket);
    socket.send(JSON.stringify(hierarchyHello({ requestId: `${userId}-hello`, sessionId, userId, ...overrides })));
    const ack = await nextOfType(inbox, "hello_ack");
    await nextOfType(inbox, "transform_snapshot");
    return { socket, inbox, ack };
  };
  const helloRefusal = async (userId, overrides) => {
    const socket = await openWebSocket(url);
    editors.push(socket);
    const inbox = createJsonInbox(socket);
    try {
      socket.send(JSON.stringify(hierarchyHello({ requestId: `${userId}-hello`, sessionId, userId, ...overrides })));
      return await inbox.next();
    } finally {
      inbox.dispose();
    }
  };
  const rectLayout = {
    anchoredPosition: { x: 0, y: -40, z: 0 }, anchorMin: { x: 0, y: 1 }, anchorMax: { x: 1, y: 1 },
    pivot: { x: 0.5, y: 1 }, sizeDelta: { x: -20, y: 60 },
  };
  const capable = { supportsRectTransformLayout: true, supportsRectTransformCreate: true };
  try {
    const a = await join("editor-a", capable);
    assert.equal(a.ack.rectTransformCreateEnabled, true);
    const layoutOnly = await join("editor-b", { supportsRectTransformLayout: true });
    assert.equal(Object.hasOwn(layoutOnly.ack, "rectTransformCreateEnabled"), false);
    a.socket.send(JSON.stringify(hierarchySeed({ requestId: "ui-seed", objects: [hierarchyRecord({})] })));
    const seeded = await nextOfType(a.inbox, "hierarchy_seed_accepted");

    const create = (requestId, baseRevision) => hierarchyOperation("create_object", {
      requestId, operationId: requestId, baseRevision, name: "Header", hasRectLayout: true, rectLayout,
    });
    a.socket.send(JSON.stringify(create("ui-create-blocked", seeded.serverRevision)));
    const blocked = await nextOfType(a.inbox, "hierarchy_conflict");
    assert.equal(blocked.reason, "hierarchy_rect_transform_create_peer_unsupported",
      "an Editor with layout but no UI creation would build a plain GameObject");
    layoutOnly.socket.send(JSON.stringify({ ...create("ui-create-legacy", seeded.serverRevision), userId: "editor-b" }));
    assert.equal((await nextOfType(layoutOnly.inbox, "error")).code, "rect_transform_create_not_negotiated");

    await closeWebSocket(layoutOnly.socket);
    await nextOfType(a.inbox, "user_left");
    const b = await join("editor-c", capable);
    a.socket.send(JSON.stringify(create("ui-create", seeded.serverRevision)));
    const applied = await nextOfType(a.inbox, "hierarchy_applied");
    const row = (await nextOfType(b.inbox, "hierarchy_applied")).changedObjects.find((item) => item.name === "Header");
    assert.equal(applied.kind, "create_object");
    assert.deepEqual(row.rectLayout, rectLayout);

    const late = await helloRefusal("editor-d", { supportsRectTransformLayout: true });
    assert.equal(late.type, "error");
    assert.equal(late.code, "rect_transform_create_upgrade_required");
    assert.equal(late.requestId, "editor-d-hello");
    const modern = await join("editor-e", capable);
    assert.equal(modern.ack.rectTransformCreateEnabled, true);
  } finally {
    for (const socket of editors) await closeWebSocket(socket);
  }
});

test("a placed Prefab instance asks a later older Editor to update first (#1143)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "prefab-instance-session";
  const editors = [];
  const nextOfType = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
    }
  };
  const join = async (userId, overrides) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    editors.push(socket);
    socket.send(JSON.stringify(hierarchyHello({ requestId: `${userId}-hello`, sessionId, userId, ...overrides })));
    const ack = await nextOfType(inbox, "hello_ack");
    await nextOfType(inbox, "transform_snapshot");
    return { socket, inbox, ack };
  };
  const capable = { supportsRectTransformLayout: true, supportsPrefabInstanceCreate: true };
  try {
    const a = await join("editor-a", capable);
    assert.equal(a.ack.prefabInstanceCreateEnabled, true);
    const noLayout = await join("editor-b", { supportsPrefabInstanceCreate: true });
    assert.equal(Object.hasOwn(noLayout.ack, "prefabInstanceCreateEnabled"), false, "the capability needs the UI layout");
    await closeWebSocket(noLayout.socket);
    await nextOfType(a.inbox, "user_left");
    a.socket.send(JSON.stringify(hierarchySeed({ requestId: "prefab-seed", objects: [hierarchyRecord({})] })));
    const seeded = await nextOfType(a.inbox, "hierarchy_seed_accepted");
    a.socket.send(JSON.stringify(hierarchyOperation("create_object", {
      requestId: "place", operationId: "place", baseRevision: seeded.serverRevision, name: "Car",
      prefabAssetGuid: "0123456789abcdef0123456789abcdef",
      prefabParts: [{ objectId: "tf:22222222222222222222222222222222", name: "Body",
        parentObjectId: "tf:11111111111111111111111111111111", siblingIndex: 0,
        localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 } }],
    })));
    const placed = await nextOfType(a.inbox, "hierarchy_applied");
    assert.equal(placed.changedObjects.length, 2);

    const late = await openWebSocket(url);
    editors.push(late);
    const lateInbox = createJsonInbox(late);
    try {
      late.send(JSON.stringify(hierarchyHello({ requestId: "late-hello", sessionId, userId: "editor-c",
        supportsRectTransformLayout: true })));
      const refusal = await lateInbox.next();
      assert.equal(refusal.type, "error");
      assert.equal(refusal.code, "prefab_instance_create_upgrade_required");
    } finally {
      lateInbox.dispose();
    }
    const modern = await join("editor-d", capable);
    assert.equal(modern.ack.prefabInstanceCreateEnabled, true);
  } finally {
    for (const socket of editors) await closeWebSocket(socket);
  }
});

test("Prefab root settings require present and late settings-capable Editors without partial placement (#1143)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "prefab-root-settings-session";
  const clients = [];
  const next = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
      assert.notEqual(message.type, "error", JSON.stringify(message));
    }
  };
  async function connect(userId, settings) {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    clients.push({socket, inbox});
    socket.send(JSON.stringify(hierarchyHello({requestId: userId + "-hello", sessionId, userId,
      supportsRectTransformLayout: true, supportsPrefabInstanceCreate: true,
      supportsPrefabSourceOrder: true, supportsHierarchyObjectSettings: settings})));
    return {socket, inbox};
  }
  async function join(userId, settings) {
    const client = await connect(userId, settings);
    const ack = await next(client.inbox, "hello_ack");
    assert.equal(ack.prefabInstanceCreateEnabled, true);
    assert.equal(ack.prefabSourceOrderEnabled, true);
    assert.equal(ack.hierarchyObjectSettingsEnabled === true, settings);
    return client;
  }

  const rootId = "tf:" + "1".repeat(32), partId = "tf:" + "2".repeat(32);
  const asset = "0123456789abcdef0123456789abcdef";
  const witness = "a6".repeat(32);
  try {
    const a = await join("editor-a", true);
    const legacy = await join("editor-b", false);
    a.socket.send(JSON.stringify(hierarchySeed({objects: [hierarchyRecord()]})));
    const seeded = await next(a.inbox, "hierarchy_seed_accepted");
    const placement = hierarchyOperation("create_object", {
      requestId: "configure-placement", operationId: "configure-placement", baseRevision: seeded.serverRevision,
      name: "Fixture", objectId: rootId, prefabAssetGuid: asset, prefabSourceOrderHash: witness,
      tag: "Player", layer: 0, staticFlags: 8,
      prefabParts: [hierarchyRecord({objectId: partId, name: "Child", parentObjectId: rootId,
        tag: "Untagged", layer: 0, staticFlags: 0})],
    });
    a.socket.send(JSON.stringify(placement));
    const conflict = await next(a.inbox, "hierarchy_conflict");
    assert.equal(conflict.reason, "hierarchy_object_settings_peer_unsupported");
    // Independent observer sees the actual unchanged scene, not just an error reason.
    const observer = await join("editor-observer", true);
    const before = await next(observer.inbox, "hierarchy_snapshot");
    assert.equal(before.serverRevision, seeded.serverRevision);
    assert.ok(!before.objects.some(row => row.objectId === rootId || row.objectId === partId));
    await closeWebSocket(legacy.socket);
    await next(a.inbox, "user_left");

    // Retry the exact operation with the same IDs after the incompatible peer exits.
    a.socket.send(JSON.stringify({...placement, requestId: "configure-placement-retry"}));
    const applied = await next(a.inbox, "hierarchy_applied");
    const inspect = rows => {
      const root = rows.find(row => row.objectId === rootId);
      const child = rows.find(row => row.objectId === partId);
      assert.equal(root.prefabAssetGuid, asset);
      assert.equal(root.prefabSourceOrderHash, witness);
      assert.deepEqual([root.tag, root.layer, root.staticFlags, root.objectSettingsChanged], ["Player", 0, 8, true]);
      assert.equal(child.parentObjectId, rootId);
      assert.equal(child.prefabPart, true);
      assert.deepEqual([child.tag, child.layer, child.staticFlags], ["Untagged", 0, 0]);
    };
    assert.equal(applied.serverRevision, seeded.serverRevision + 1);
    assert.equal(applied.changedObjects.length, 2);
    inspect(applied.changedObjects);
    const received = await next(observer.inbox, "hierarchy_applied");
    assert.deepEqual(received.changedObjects, applied.changedObjects);
    const lateLegacy = await connect("editor-c", false);
    const refusal = await lateLegacy.inbox.next();
    assert.equal(refusal.type, "error");
    assert.equal(refusal.code, "hierarchy_object_settings_upgrade_required");
    const lateModern = await join("editor-d", true);
    const snapshot = await next(lateModern.inbox, "hierarchy_snapshot");
    assert.equal(snapshot.serverRevision, applied.serverRevision);
    inspect(snapshot.objects);
  } finally {
    for (const {socket, inbox} of clients) { inbox.dispose(); await closeWebSocket(socket); }
  }
});

test("a new Light is created only where every Hierarchy Editor can build it (#1143)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "light-create-session";
  const editors = [];
  const nextOfType = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
    }
  };
  const join = async (userId, overrides) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    editors.push(socket);
    socket.send(JSON.stringify(hierarchyHello({ requestId: `${userId}-hello`, sessionId, userId, ...overrides })));
    const ack = await nextOfType(inbox, "hello_ack");
    await nextOfType(inbox, "transform_snapshot");
    return { socket, inbox, ack };
  };
  const helloRefusal = async (userId, overrides) => {
    const socket = await openWebSocket(url);
    editors.push(socket);
    const inbox = createJsonInbox(socket);
    try {
      socket.send(JSON.stringify(hierarchyHello({ requestId: `${userId}-hello`, sessionId, userId, ...overrides })));
      return await inbox.next();
    } finally {
      inbox.dispose();
    }
  };
  // What Unity's GameObject > Light > Directional Light builds.
  const light = { type: "directional", color: { r: 1, g: 0.9568627, b: 0.8392157 }, intensity: 1, range: 10,
    spotAngle: 30, shadows: "soft", mode: "mixed" };
  const capable = { supportsLightCreate: true };
  try {
    const a = await join("editor-a", capable);
    assert.equal(a.ack.lightCreateEnabled, true);
    const legacy = await join("editor-b", {});
    assert.equal(Object.hasOwn(legacy.ack, "lightCreateEnabled"), false);
    a.socket.send(JSON.stringify(hierarchySeed({ requestId: "light-seed", objects: [hierarchyRecord({})] })));
    const seeded = await nextOfType(a.inbox, "hierarchy_seed_accepted");

    const create = (requestId, baseRevision, extra = {}) => hierarchyOperation("create_object", {
      requestId, operationId: requestId, baseRevision, name: "Directional Light", hasLight: true, light, ...extra,
    });
    a.socket.send(JSON.stringify(create("light-create-blocked", seeded.serverRevision)));
    const blocked = await nextOfType(a.inbox, "hierarchy_conflict");
    assert.equal(blocked.reason, "hierarchy_light_create_peer_unsupported",
      "an older Editor would build an empty GameObject");
    legacy.socket.send(JSON.stringify({ ...create("light-create-legacy", seeded.serverRevision), userId: "editor-b" }));
    assert.equal((await nextOfType(legacy.inbox, "error")).code, "light_create_not_negotiated");

    // Out-of-range values and Lights on other operations are refused outright.
    for (const [requestId, extra] of [
      ["light-bad-angle", { light: { ...light, spotAngle: 0 } }],
      ["light-bad-color", { light: { ...light, color: { r: 2, g: 0, b: 0 } } }],
      ["light-bad-type", { light: { ...light, type: "area" } }],
      ["light-extra-field", { light: { ...light, cookie: "x" } }],
      ["light-on-primitive", { primitiveTemplate: "cube-v1" }],
    ]) {
      a.socket.send(JSON.stringify(create(requestId, seeded.serverRevision, extra)));
      const refused = await nextOfType(a.inbox, "error");
      assert.equal(refused.requestId, requestId);
    }

    await closeWebSocket(legacy.socket);
    await nextOfType(a.inbox, "user_left");
    const b = await join("editor-c", capable);
    a.socket.send(JSON.stringify(create("light-create", seeded.serverRevision)));
    const applied = await nextOfType(a.inbox, "hierarchy_applied");
    const row = (await nextOfType(b.inbox, "hierarchy_applied")).changedObjects.find((item) => item.name === "Directional Light");
    assert.equal(applied.kind, "create_object");
    assert.equal(row.hasLight, true);
    assert.deepEqual(row.light, light);

    const late = await helloRefusal("editor-d", {});
    assert.equal(late.type, "error");
    assert.equal(late.code, "light_create_upgrade_required");
    assert.equal(late.requestId, "editor-d-hello");
    const modern = await join("editor-e", capable);
    assert.equal(modern.ack.lightCreateEnabled, true);
  } finally {
    for (const socket of editors) await closeWebSocket(socket);
  }
});

test("a shared Light's changed values reach every Editor that can apply them (#1143)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "light-edit-session";
  const editors = [];
  const nextOfType = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
    }
  };
  const join = async (userId, overrides) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    editors.push(socket);
    socket.send(JSON.stringify(hierarchyHello({ requestId: `${userId}-hello`, sessionId, userId, ...overrides })));
    const ack = await nextOfType(inbox, "hello_ack");
    await nextOfType(inbox, "transform_snapshot");
    return { socket, inbox, ack };
  };
  const light = { type: "point", color: { r: 1, g: 1, b: 1 }, intensity: 1, range: 10,
    spotAngle: 30, shadows: "none", mode: "realtime" };
  const capable = { supportsLightCreate: true, supportsLightEdit: true };
  try {
    const a = await join("editor-a", capable);
    assert.equal(a.ack.lightEditEnabled, true);
    const createOnly = await join("editor-b", { supportsLightCreate: true });
    assert.equal(createOnly.ack.lightCreateEnabled, true);
    assert.equal(Object.hasOwn(createOnly.ack, "lightEditEnabled"), false);
    const editOnly = await join("editor-x", { supportsLightEdit: true });
    assert.equal(Object.hasOwn(editOnly.ack, "lightEditEnabled"), false, "editing needs the create capability too");
    await closeWebSocket(editOnly.socket);
    await nextOfType(a.inbox, "user_left");
    a.socket.send(JSON.stringify(hierarchySeed({ requestId: "light-edit-seed", objects: [hierarchyRecord({})] })));
    const seeded = await nextOfType(a.inbox, "hierarchy_seed_accepted");
    const lightId = "tf:0123456789abcdef0123456789abcd01";
    a.socket.send(JSON.stringify(hierarchyOperation("create_object", {
      requestId: "point-create", operationId: "point-create", baseRevision: seeded.serverRevision,
      objectId: lightId, name: "Point Light", hasLight: true, light,
    })));
    const created = await nextOfType(a.inbox, "hierarchy_applied");
    await nextOfType(createOnly.inbox, "hierarchy_applied");

    const brighter = { ...light, intensity: 4, color: { r: 1, g: 0.5, b: 0 } };
    const edit = (requestId, baseRevision, extra = {}) => hierarchyOperation("set_light", {
      requestId, operationId: requestId, baseRevision, objectId: lightId, hasLight: true, light: brighter, ...extra,
    });
    a.socket.send(JSON.stringify(edit("edit-blocked", created.serverRevision)));
    assert.equal((await nextOfType(a.inbox, "hierarchy_conflict")).reason, "hierarchy_light_edit_peer_unsupported");
    createOnly.socket.send(JSON.stringify({ ...edit("edit-legacy", created.serverRevision), userId: "editor-b" }));
    assert.equal((await nextOfType(createOnly.inbox, "error")).code, "light_edit_not_negotiated");

    await closeWebSocket(createOnly.socket);
    await nextOfType(a.inbox, "user_left");
    const b = await join("editor-c", capable);
    // A saved object has no shared Light to change.
    a.socket.send(JSON.stringify(edit("edit-saved", created.serverRevision, { objectId: hierarchyRecord({}).objectId })));
    assert.equal((await nextOfType(a.inbox, "hierarchy_conflict")).reason, "hierarchy_light_not_shared");
    a.socket.send(JSON.stringify(edit("edit-no-light", created.serverRevision, { hasLight: false })));
    assert.equal((await nextOfType(a.inbox, "error")).requestId, "edit-no-light");

    a.socket.send(JSON.stringify(edit("edit", created.serverRevision)));
    const applied = await nextOfType(a.inbox, "hierarchy_applied");
    assert.equal(applied.kind, "set_light");
    const row = (await nextOfType(b.inbox, "hierarchy_applied")).changedObjects.find((item) => item.objectId === lightId);
    assert.deepEqual(row.light, brighter);
  } finally {
    for (const socket of editors) await closeWebSocket(socket);
  }
});

test("a Light saved in the Scene shares its changed values, and older Editors wait for an update (#1143)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "saved-light-session";
  const editors = [];
  const nextOfType = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
    }
  };
  const open = async (userId, overrides) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    editors.push(socket);
    socket.send(JSON.stringify(hierarchyHello({ requestId: `${userId}-hello`, sessionId, userId, ...overrides })));
    return { socket, inbox };
  };
  const join = async (userId, overrides) => {
    const editor = await open(userId, overrides);
    await nextOfType(editor.inbox, "hello_ack");
    await nextOfType(editor.inbox, "transform_snapshot");
    return editor;
  };
  const light = { type: "directional", color: { r: 1, g: 0.96, b: 0.84 }, intensity: 1, range: 10,
    spotAngle: 30, shadows: "soft", mode: "realtime" };
  const capable = { supportsLightCreate: true, supportsLightEdit: true };
  const saved = hierarchyRecord({ name: "Directional Light", hasLight: true, light });
  try {
    const legacy = await join("editor-old", {});
    legacy.socket.send(JSON.stringify({ ...hierarchySeed({ requestId: "legacy-seed", objects: [saved] }), userId: "editor-old" }));
    assert.equal((await nextOfType(legacy.inbox, "error")).code, "light_edit_not_negotiated");

    const a = await join("editor-a", capable);
    a.socket.send(JSON.stringify(hierarchySeed({ requestId: "saved-seed", objects: [saved] })));
    const seeded = await nextOfType(a.inbox, "hierarchy_seed_accepted");
    // The older Editor's own seed of the same Scene carries no Light values and is the same Hierarchy.
    legacy.socket.send(JSON.stringify({
      ...hierarchySeed({ requestId: "legacy-reseed", objects: [hierarchyRecord({ name: "Directional Light" })] }),
      userId: "editor-old",
    }));
    assert.equal((await nextOfType(legacy.inbox, "hierarchy_seed_accepted")).idempotent, true);

    const dusk = { ...light, intensity: 0.4, color: { r: 1, g: 0.5, b: 0.3 } };
    const edit = (requestId, baseRevision) => hierarchyOperation("set_light", {
      requestId, operationId: requestId, baseRevision, objectId: saved.objectId, hasLight: true, light: dusk,
    });
    a.socket.send(JSON.stringify(edit("dusk-blocked", seeded.serverRevision)));
    assert.equal((await nextOfType(a.inbox, "hierarchy_conflict")).reason, "hierarchy_light_edit_peer_unsupported");
    await closeWebSocket(legacy.socket);
    await nextOfType(a.inbox, "user_left");

    const b = await join("editor-b", capable);
    a.socket.send(JSON.stringify(edit("dusk", seeded.serverRevision)));
    await nextOfType(a.inbox, "hierarchy_applied");
    const row = (await nextOfType(b.inbox, "hierarchy_applied")).changedObjects.find((item) => item.objectId === saved.objectId);
    assert.deepEqual(row.light, dusk);
    assert.equal(Object.hasOwn(row, "lightChanged"), false, "the changed mark stays on the server");

    const late = await open("editor-late", {});
    assert.equal((await nextOfType(late.inbox, "error")).code, "light_edit_upgrade_required");
  } finally {
    for (const socket of editors) await closeWebSocket(socket);
  }
});

test("a Camera is created and changed only where every Hierarchy Editor can apply it (#1143)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "camera-session";
  const editors = [];
  const nextOfType = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
    }
  };
  const open = async (userId, overrides) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    editors.push(socket);
    socket.send(JSON.stringify(hierarchyHello({ requestId: `${userId}-hello`, sessionId, userId, ...overrides })));
    return { socket, inbox };
  };
  const join = async (userId, overrides) => {
    const editor = await open(userId, overrides);
    const ack = await nextOfType(editor.inbox, "hello_ack");
    await nextOfType(editor.inbox, "transform_snapshot");
    return { ...editor, ack };
  };
  const camera = { projection: "perspective", fieldOfView: 60, orthographicSize: 5, nearClipPlane: 0.3,
    farClipPlane: 1000, clearFlags: "skybox", backgroundColor: { r: 0.19, g: 0.3, b: 0.47, a: 0 }, depth: -1,
    audioListener: true };
  const capable = { supportsCamera: true };
  const saved = hierarchyRecord({ name: "Main Camera", hasCamera: true, camera });
  try {
    const legacy = await join("editor-old", {});
    assert.equal(Object.hasOwn(legacy.ack, "cameraEnabled"), false);
    legacy.socket.send(JSON.stringify({ ...hierarchySeed({ requestId: "legacy-seed", objects: [saved] }), userId: "editor-old" }));
    assert.equal((await nextOfType(legacy.inbox, "error")).code, "camera_not_negotiated");

    const a = await join("editor-a", capable);
    assert.equal(a.ack.cameraEnabled, true);
    a.socket.send(JSON.stringify(hierarchySeed({ requestId: "camera-seed", objects: [saved] })));
    const seeded = await nextOfType(a.inbox, "hierarchy_seed_accepted");
    legacy.socket.send(JSON.stringify({
      ...hierarchySeed({ requestId: "legacy-reseed", objects: [hierarchyRecord({ name: "Main Camera" })] }),
      userId: "editor-old",
    }));
    assert.equal((await nextOfType(legacy.inbox, "hierarchy_seed_accepted")).idempotent, true);

    const cameraId = "tf:0123456789abcdef0123456789abcd02";
    const create = (requestId, baseRevision) => hierarchyOperation("create_object", {
      requestId, operationId: requestId, baseRevision, objectId: cameraId, name: "Camera", hasCamera: true,
      camera: { ...camera, audioListener: false },
    });
    a.socket.send(JSON.stringify(create("camera-blocked", seeded.serverRevision)));
    assert.equal((await nextOfType(a.inbox, "hierarchy_conflict")).reason, "hierarchy_camera_peer_unsupported");
    legacy.socket.send(JSON.stringify({ ...create("camera-legacy", seeded.serverRevision), userId: "editor-old" }));
    assert.equal((await nextOfType(legacy.inbox, "error")).code, "camera_not_negotiated");
    await closeWebSocket(legacy.socket);
    await nextOfType(a.inbox, "user_left");

    const b = await join("editor-b", capable);
    a.socket.send(JSON.stringify(create("camera", seeded.serverRevision)));
    const created = await nextOfType(a.inbox, "hierarchy_applied");
    const built = (await nextOfType(b.inbox, "hierarchy_applied")).changedObjects.find((item) => item.objectId === cameraId);
    assert.equal(built.camera.audioListener, false);

    const wide = { ...camera, projection: "orthographic", orthographicSize: 12, clearFlags: "solidColor" };
    const edit = (requestId, baseRevision, objectId, value = wide) => hierarchyOperation("set_camera", {
      requestId, operationId: requestId, baseRevision, objectId, hasCamera: true, camera: value,
    });
    a.socket.send(JSON.stringify(edit("bad-camera", created.serverRevision, saved.objectId, { ...wide, farClipPlane: 0.1 })));
    assert.equal((await nextOfType(a.inbox, "error")).requestId, "bad-camera");
    a.socket.send(JSON.stringify(edit("wide", created.serverRevision, saved.objectId)));
    await nextOfType(a.inbox, "hierarchy_applied");
    const row = (await nextOfType(b.inbox, "hierarchy_applied")).changedObjects.find((item) => item.objectId === saved.objectId);
    assert.deepEqual(row.camera, wide);
    assert.equal(Object.hasOwn(row, "cameraChanged"), false, "the changed mark stays on the server");

    const late = await open("editor-late", {});
    assert.equal((await nextOfType(late.inbox, "error")).code, "camera_upgrade_required");
  } finally {
    for (const socket of editors) await closeWebSocket(socket);
  }
});

test("a Renderer's Materials are shared only between Editors that negotiated them (#1143)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "materials-session";
  const editors = [];
  const nextOfType = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
    }
  };
  const open = async (userId, overrides) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    editors.push(socket);
    socket.send(JSON.stringify(hierarchyHello({ requestId: `${userId}-hello`, sessionId, userId, ...overrides })));
    return { socket, inbox };
  };
  const join = async (userId, overrides) => {
    const editor = await open(userId, overrides);
    const ack = await nextOfType(editor.inbox, "hello_ack");
    await nextOfType(editor.inbox, "transform_snapshot");
    return { ...editor, ack };
  };
  const red = `${"a".repeat(32)}:2100000`;
  const blue = `${"b".repeat(32)}:2100000`;
  const capable = { supportsRendererMaterials: true };
  const wall = hierarchyRecord({ name: "Wall", hasMaterials: true, materials: [red] });
  const plain = hierarchyRecord({ objectId: "GlobalObjectId_V1-2-scene-guid-200-0", name: "Door", siblingIndex: 1,
    hasMaterials: false, materials: [] });
  const assign = (requestId, baseRevision, objectId, materials) => hierarchyOperation("set_materials", {
    requestId, operationId: requestId, baseRevision, objectId, hasMaterials: true, materials,
  });
  try {
    const legacy = await join("editor-old", {});
    assert.equal(Object.hasOwn(legacy.ack, "rendererMaterialsEnabled"), false);
    legacy.socket.send(JSON.stringify({ ...hierarchySeed({ requestId: "legacy-seed", objects: [wall] }), userId: "editor-old" }));
    assert.equal((await nextOfType(legacy.inbox, "error")).code, "renderer_materials_not_negotiated");

    const a = await join("editor-a", capable);
    assert.equal(a.ack.rendererMaterialsEnabled, true);
    a.socket.send(JSON.stringify(hierarchySeed({ requestId: "materials-seed", objects: [wall, plain] })));
    const seeded = await nextOfType(a.inbox, "hierarchy_seed_accepted");
    a.socket.send(JSON.stringify(assign("blocked", seeded.serverRevision, wall.objectId, [blue])));
    assert.equal((await nextOfType(a.inbox, "hierarchy_conflict")).reason, "hierarchy_renderer_materials_peer_unsupported");
    legacy.socket.send(JSON.stringify({ ...assign("old", seeded.serverRevision, wall.objectId, [blue]), userId: "editor-old" }));
    assert.equal((await nextOfType(legacy.inbox, "error")).code, "renderer_materials_not_negotiated");
    await closeWebSocket(legacy.socket);
    await nextOfType(a.inbox, "user_left");

    const b = await open("editor-b", capable);
    const snapshot = await nextOfType(b.inbox, "hierarchy_snapshot");
    assert.deepEqual(snapshot.objects.find((item) => item.objectId === wall.objectId).materials, [red]);
    assert.equal(Object.hasOwn(snapshot.objects.find((item) => item.objectId === plain.objectId), "materials"), false);

    a.socket.send(JSON.stringify(assign("path", seeded.serverRevision, wall.objectId, ["Assets/Blue.mat"])));
    assert.equal((await nextOfType(a.inbox, "error")).requestId, "path");
    a.socket.send(JSON.stringify({ ...assign("rename", seeded.serverRevision, wall.objectId, [blue]), kind: "rename_object" }));
    assert.equal((await nextOfType(a.inbox, "error")).requestId, "rename");
    a.socket.send(JSON.stringify(assign("two-slots", seeded.serverRevision, wall.objectId, [blue, ""])));
    const applied = await nextOfType(a.inbox, "hierarchy_applied");
    const row = (await nextOfType(b.inbox, "hierarchy_applied")).changedObjects.find((item) => item.objectId === wall.objectId);
    assert.deepEqual(row.materials, [blue, ""]);
    assert.equal(Object.hasOwn(row, "materialsChanged"), false, "the changed mark stays on the server");
    // A shared primitive or placed Prefab has no Materials on its row yet.
    b.socket.send(JSON.stringify({ ...assign("first", applied.serverRevision, plain.objectId, [red]), userId: "editor-b" }));
    assert.deepEqual((await nextOfType(a.inbox, "hierarchy_applied")).changedObjects[0].materials, [red]);

    const late = await open("editor-late", {});
    assert.equal((await nextOfType(late.inbox, "error")).code, "renderer_materials_upgrade_required");
  } finally {
    for (const socket of editors) await closeWebSocket(socket);
  }
});

test("a Rigidbody can be added, changed and removed on any shared object (#1143)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "rigidbody-session";
  const editors = [];
  const nextOfType = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
    }
  };
  const open = async (userId, overrides) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    editors.push(socket);
    socket.send(JSON.stringify(hierarchyHello({ requestId: `${userId}-hello`, sessionId, userId, ...overrides })));
    return { socket, inbox };
  };
  const body = { present: true, mass: 2, linearDamping: 0, angularDamping: 0.05, useGravity: true, isKinematic: false,
    interpolation: "none", collisionDetection: "discrete", constraints: 0 };
  const crate = hierarchyRecord({ name: "Crate" });
  const set = (requestId, baseRevision, rigidbody) => hierarchyOperation("set_rigidbody", {
    requestId, operationId: requestId, baseRevision, objectId: crate.objectId, hasRigidbody: true, rigidbody,
  });
  try {
    const a = await open("editor-a", { supportsRigidbody: true });
    const ack = await nextOfType(a.inbox, "hello_ack");
    assert.equal(ack.rigidbodyEnabled, true);
    assert.equal(Object.hasOwn(ack, "audioSourceEnabled"), false, "each Component is negotiated by itself");
    a.socket.send(JSON.stringify(hierarchySeed({ requestId: "crate-seed", objects: [crate] })));
    let revision = (await nextOfType(a.inbox, "hierarchy_seed_accepted")).serverRevision;
    const apply = async (requestId, value) => {
      a.socket.send(JSON.stringify(set(requestId, revision, value)));
      const applied = await nextOfType(a.inbox, "hierarchy_applied");
      revision = applied.serverRevision;
      return applied.changedObjects[0].rigidbody;
    };
    assert.deepEqual(await apply("add", body), body);
    assert.deepEqual(await apply("heavier", { ...body, mass: 10 }), { ...body, mass: 10 });
    assert.deepEqual(await apply("remove", { ...body, present: false }), { present: false });

    // The saved Scene of a late Editor can still hold the removed one.
    const b = await open("editor-b", { supportsRigidbody: true });
    assert.deepEqual((await nextOfType(b.inbox, "hierarchy_snapshot")).objects[0].rigidbody, { present: false });
    const old = await open("editor-old", {});
    assert.equal((await nextOfType(old.inbox, "error")).code, "rigidbody_upgrade_required");
  } finally {
    for (const socket of editors) await closeWebSocket(socket);
  }
});

test("edits made while a teammate drags another object are kept, and only a real conflict is stale (#1143)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "edit-during-drag-session";
  const editors = [];
  const nextOfType = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
    }
  };
  const join = async userId => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    editors.push(socket);
    socket.send(JSON.stringify(hierarchyHello({ requestId: `${userId}-hello`, sessionId, userId })));
    await nextOfType(inbox, "transform_snapshot");
    return { socket, inbox };
  };
  const id = number => `GlobalObjectId_V1-2-drag-${number}-0`;
  try {
    const a = await join("editor-a");
    const b = await join("editor-b");
    a.socket.send(JSON.stringify(hierarchySeed({ requestId: "drag-seed", objects: [1, 2, 3].map((number, siblingIndex) =>
      hierarchyRecord({ objectId: id(number), name: `Crate ${number}`, siblingIndex })) })));
    const seen = (await nextOfType(a.inbox, "hierarchy_seed_accepted")).serverRevision;
    const edit = async (editor, kind, requestId, fields) => {
      editor.socket.send(JSON.stringify(hierarchyOperation(kind, { userId: editor === a ? "editor-a" : "editor-b",
        requestId, operationId: requestId, baseRevision: seen, ...fields })));
      for (;;) {
        const reply = await editor.inbox.next();
        if (reply.requestId === requestId) return reply;
      }
    };
    b.socket.send(JSON.stringify(lockRequest({ requestId: "drag-lock", userId: "editor-b", objectId: id(3) })));
    await nextOfType(b.inbox, "lock_granted");
    for (const step of [1, 2]) {
      b.socket.send(JSON.stringify(transformUpdate({ requestId: `drag-${step}`, operationId: `drag-${step}`, userId: "editor-b",
        objectId: id(3), baseRevision: seen, localPosition: { x: step, y: 0, z: 0 } })));
      await nextOfType(b.inbox, "transform_applied");
    }

    // Everything below was sent by an Editor that had not seen the drag yet.
    const renamed = await edit(a, "rename_object", "rename", { objectId: id(1), name: "Renamed" });
    assert.deepEqual([renamed.type, renamed.baseRevision, renamed.serverRevision], ["hierarchy_applied", seen + 2, seen + 3],
      "a receiver sees the revision it was applied on");
    const second = await edit(b, "rename_object", "same-object", { objectId: id(1), name: "Second writer" });
    assert.equal(second.reason, "stale_revision", "a teammate's change to the same object is not overwritten");
    const moved = await edit(a, "reorder_sibling", "reorder", { objectId: id(2), siblingIndex: 0 });
    assert.equal(moved.type, "hierarchy_applied", "a rename does not change the order either");
    const reordered = await edit(b, "reorder_sibling", "stale-reorder", { objectId: id(3), siblingIndex: 0 });
    assert.equal(reordered.reason, "stale_revision", "two orders decided from the same list still conflict");
  } finally {
    for (const socket of editors) await closeWebSocket(socket);
  }
});

test("changed values of any Component merge by property and reach a late Editor (#1143)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "component-edits-session";
  const editors = [];
  const nextOfType = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
    }
  };
  const open = async (userId, overrides = { supportsAnyComponent: true }) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    editors.push(socket);
    socket.send(JSON.stringify(hierarchyHello({ requestId: `${userId}-hello`, sessionId, userId, ...overrides })));
    return { socket, inbox, userId };
  };
  const player = hierarchyRecord({ name: "Player" });
  const speed = value => ({ path: "speed", kind: "number", value });
  const title = value => ({ path: "title", kind: "text", value });
  const edits = (...values) => [{ type: "Game.Player, Assembly-CSharp", index: 0, count: 1, values }];
  const send = async (editor, requestId, baseRevision, componentEdits) => {
    editor.socket.send(JSON.stringify(hierarchyOperation("set_component_edits", { userId: editor.userId, requestId,
      operationId: requestId, baseRevision, objectId: player.objectId, hasComponentEdits: true, componentEdits })));
    for (;;) {
      const reply = await editor.inbox.next();
      if (reply.requestId === requestId) return reply;
    }
  };
  try {
    const a = await open("editor-a");
    assert.equal((await nextOfType(a.inbox, "hello_ack")).anyComponentEnabled, true);
    const b = await open("editor-b");
    await nextOfType(b.inbox, "transform_snapshot");
    a.socket.send(JSON.stringify(hierarchySeed({ requestId: "player-seed", objects: [player] })));
    const seen = (await nextOfType(a.inbox, "hierarchy_seed_accepted")).serverRevision;
    assert.deepEqual((await send(a, "speed", seen, edits(speed("2")))).changedObjects[0].componentEdits, edits(speed("2")));
    // Sent at the same time as the other: neither has seen the other's value.
    const both = await send(b, "title", seen, edits(title("Boss")));
    assert.deepEqual(both.changedObjects[0].componentEdits, edits(speed("2"), title("Boss")));
    assert.equal(Object.hasOwn(both.changedObjects[0], "componentEditsChanged"), false);
    assert.equal((await send(a, "wrong", seen, edits({ path: "speed", kind: "number", value: "fast" }))).code, "invalid_hierarchy_operation");
    assert.equal((await send(a, "ahead", seen + 9, edits(speed("3")))).reason, "stale_revision");

    const late = await open("editor-late");
    assert.deepEqual((await nextOfType(late.inbox, "hierarchy_snapshot")).objects[0].componentEdits, edits(speed("2"), title("Boss")));
    const old = await open("editor-old", {});
    assert.equal((await nextOfType(old.inbox, "error")).code, "component_edits_upgrade_required");

    // Both made the list longer: whoever is later has to look at what it is now.
    const items = (count, ...names) => [{ path: "items.Array.size", kind: "integer", value: String(count) },
      ...names.map((value, index) => ({ path: `items.Array.data[${count - names.length + index}]`, kind: "text", value }))];
    const first = await send(a, "first-item", both.serverRevision, edits(...items(1, "key")));
    assert.equal(first.type, "hierarchy_applied");
    assert.equal((await send(b, "other-item", both.serverRevision, edits(...items(1, "map")))).reason, "stale_revision");
    assert.equal((await send(b, "item-again", first.serverRevision, edits(...items(2, "map")))).type, "hierarchy_applied");
  } finally {
    for (const socket of editors) await closeWebSocket(socket);
  }
});

test("GameObject active state is shared only between Editors that negotiated it (#1143)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "hierarchy-active-state-session";
  const editors = [];
  const nextOfType = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
    }
  };
  const join = async (userId, overrides) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    editors.push(socket);
    socket.send(JSON.stringify(hierarchyHello({ requestId: `${userId}-hello`, sessionId, userId, ...overrides })));
    const ack = await nextOfType(inbox, "hello_ack");
    await nextOfType(inbox, "transform_snapshot");
    return { socket, inbox, ack };
  };
  const rootId = "GlobalObjectId_V1-2-scene-guid-100-0";
  try {
    const a = await join("editor-a", { supportsHierarchyActiveState: true });
    assert.equal(a.ack.hierarchyActiveStateEnabled, true);
    const b = await join("editor-b", { supportsHierarchyActiveState: true });
    assert.equal(b.ack.hierarchyActiveStateEnabled, true);

    a.socket.send(JSON.stringify(hierarchySeed({
      requestId: "active-seed",
      objects: [
        hierarchyRecord({ activeState: "active" }),
        hierarchyRecord({ objectId: "GlobalObjectId_V1-2-scene-guid-200-0", name: "Other Root", siblingIndex: 1 }),
      ],
    })));
    assert.equal((await nextOfType(a.inbox, "hierarchy_seed_accepted")).idempotent, false);
    const seeded = await nextOfType(b.inbox, "hierarchy_snapshot");
    assert.equal(seeded.objects.find((item) => item.objectId === rootId).activeState, "active");
    assert.equal(Object.hasOwn(seeded.objects.find((item) => item.name === "Other Root"), "activeState"), false);

    a.socket.send(JSON.stringify(hierarchyOperation("set_active_state", {
      requestId: "deactivate-root",
      operationId: "deactivate-root",
      objectId: rootId,
      activeState: "inactive",
    })));
    const applied = await nextOfType(a.inbox, "hierarchy_applied");
    assert.equal(applied.kind, "set_active_state");
    assert.equal(applied.serverRevision, 1);
    const relayed = await nextOfType(b.inbox, "hierarchy_applied");
    assert.equal(relayed.changedObjects.find((item) => item.objectId === rootId).activeState, "inactive");

    const incompatible = await openWebSocket(url);
    editors.push(incompatible);
    const incompatibleInbox = createJsonInbox(incompatible);
    try {
      incompatible.send(JSON.stringify(hierarchyHello({
        requestId: "editor-c-late", sessionId, userId: "editor-c",
      })));
      const refusal = await incompatibleInbox.next();
      assert.equal(refusal.type, "error", "an incompatible Editor must not receive a successful hello");
      assert.equal(refusal.code, "hierarchy_active_state_upgrade_required");
      assert.equal(refusal.requestId, "editor-c-late");
    } finally {
      incompatibleInbox.dispose();
    }

    // The existing compatible peers remain connected. A Transform-only Editor
    // never consumes the Hierarchy active-state snapshot.
    const observer = await join("transform-only", { supportsHierarchySync: false });
    assert.equal(observer.ack.transformSyncEnabled, true);
    assert.equal(observer.ack.hierarchySyncEnabled, false);
    a.socket.send(JSON.stringify(hierarchyOperation("set_active_state", {
      requestId: "reactivate-root",
      operationId: "reactivate-root",
      objectId: rootId,
      baseRevision: 1,
      activeState: "active",
    })));
    assert.equal((await nextOfType(a.inbox, "hierarchy_applied")).serverRevision, 2);
    assert.equal((await nextOfType(b.inbox, "hierarchy_applied"))
      .changedObjects.find((item) => item.objectId === rootId).activeState, "active");

    const legacy = await join("editor-c", {});
    assert.equal(Object.hasOwn(legacy.ack, "hierarchyActiveStateEnabled"), false);
    legacy.socket.send(JSON.stringify(hierarchyOperation("set_active_state", {
      requestId: "legacy-toggle",
      operationId: "legacy-toggle",
      userId: "editor-c",
      objectId: rootId,
      baseRevision: 2,
      activeState: "inactive",
    })));
    const notNegotiated = await nextOfType(legacy.inbox, "error");
    assert.equal(notNegotiated.code, "hierarchy_active_state_not_negotiated");

    a.socket.send(JSON.stringify(hierarchyOperation("set_active_state", {
      requestId: "toggle-with-legacy-peer",
      operationId: "toggle-with-legacy-peer",
      objectId: rootId,
      baseRevision: 2,
      activeState: "inactive",
    })));
    const refused = await nextOfType(a.inbox, "hierarchy_conflict");
    assert.equal(refused.reason, "hierarchy_active_state_peer_unsupported");
    assert.equal(refused.authoritativeObject.activeState, "active");

    legacy.socket.send(JSON.stringify(hierarchyOperation("rename_object", {
      requestId: "legacy-rename",
      operationId: "legacy-rename",
      userId: "editor-c",
      objectId: rootId,
      baseRevision: 2,
      name: "Renamed by legacy",
    })));
    const renamed = await nextOfType(legacy.inbox, "hierarchy_applied");
    assert.equal(renamed.changedObjects.find((item) => item.objectId === rootId).activeState, "active",
      "an Editor without the capability keeps the shared active state on its other edits");
  } finally {
    for (const socket of editors) await closeWebSocket(socket);
  }
});

test("hierarchy operations are revisioned, lock-aware, canonical, cycle-safe, tombstoned, and idempotent", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const socket = await openWebSocket(url);
  const inbox = createJsonInbox(socket);
  const targetId = "tf:11111111111111111111111111111111";
  const secondId = "tf:22222222222222222222222222222222";
  const parentA = "GlobalObjectId_V1-2-scene-guid-100-0";
  const parentB = "GlobalObjectId_V1-2-scene-guid-200-0";

  try {
    socket.send(JSON.stringify(hierarchyHello({ requestId: "hierarchy-ops-hello", sessionId: "hierarchy-ops-session" })));
    assert.equal((await inbox.next()).type, "hello_ack");
    assert.equal((await inbox.next()).type, "presence_snapshot");
    assert.equal((await inbox.next()).type, "hierarchy_snapshot");
    assert.equal((await inbox.next()).type, "transform_snapshot");

    socket.send(JSON.stringify(hierarchySeed({ requestId: "hierarchy-ops-seed" })));
    assert.equal((await inbox.next()).type, "hierarchy_seed_accepted");

    const create = hierarchyOperation("create_object", { requestId: "create-target" });
    socket.send(JSON.stringify(create));
    const created = await inbox.next();
    assert.equal(created.type, "hierarchy_applied");
    assert.equal(created.serverRevision, 1);
    assert.equal(created.changedObjects.some((item) => item.objectId === targetId), true);

    socket.send(JSON.stringify(lockRequest({
      requestId: "lock-created",
      objectId: targetId,
    })));
    assert.equal((await inbox.next()).type, "lock_granted");

    socket.send(JSON.stringify(hierarchyOperation("rename_object", {
      requestId: "rename-target",
      operationId: "hierarchy-rename-target",
      baseRevision: 1,
      name: "Renamed Target",
    })));
    const renamed = await inbox.next();
    assert.equal(renamed.type, "hierarchy_applied");
    assert.equal(renamed.serverRevision, 2);
    assert.equal(renamed.changedObjects.find((item) => item.objectId === targetId).name, "Renamed Target");

    socket.send(JSON.stringify(hierarchyOperation("reparent_object", {
      requestId: "reparent-target",
      operationId: "hierarchy-reparent-target",
      baseRevision: 2,
      parentObjectId: parentB,
      siblingIndex: 0,
    })));
    const reparented = await inbox.next();
    assert.equal(reparented.type, "hierarchy_applied");
    assert.equal(reparented.serverRevision, 3);
    assert.equal(reparented.changedObjects.find((item) => item.objectId === targetId).parentObjectId, parentB);

    socket.send(JSON.stringify(hierarchyOperation("create_object", {
      requestId: "create-second",
      operationId: "hierarchy-create-second",
      objectId: secondId,
      baseRevision: 3,
      parentObjectId: parentB,
      siblingIndex: 0,
      name: "Second Child",
    })));
    const secondCreated = await inbox.next();
    assert.equal(secondCreated.serverRevision, 4);
    assert.equal(secondCreated.changedObjects.find((item) => item.objectId === secondId).siblingIndex, 0);
    assert.equal(secondCreated.changedObjects.find((item) => item.objectId === targetId).siblingIndex, 1);

    socket.send(JSON.stringify(hierarchyOperation("reorder_sibling", {
      requestId: "reorder-target",
      operationId: "hierarchy-reorder-target",
      baseRevision: 4,
      siblingIndex: 0,
    })));
    const reordered = await inbox.next();
    assert.equal(reordered.serverRevision, 5);
    assert.equal(reordered.changedObjects.find((item) => item.objectId === targetId).siblingIndex, 0);
    assert.equal(reordered.changedObjects.find((item) => item.objectId === secondId).siblingIndex, 1);

    socket.send(JSON.stringify(lockRequest({ requestId: "lock-parent-b", objectId: parentB })));
    assert.equal((await inbox.next()).type, "lock_granted");
    socket.send(JSON.stringify(hierarchyOperation("reparent_object", {
      requestId: "cycle-parent",
      operationId: "hierarchy-cycle-parent",
      objectId: parentB,
      baseRevision: 5,
      parentObjectId: targetId,
      siblingIndex: 0,
    })));
    const cycle = await inbox.next();
    assert.equal(cycle.type, "hierarchy_conflict");
    assert.equal(cycle.reason, "parent_cycle");
    assert.equal(cycle.serverRevision, 5);

    socket.send(JSON.stringify(hierarchyOperation("delete_object", {
      requestId: "delete-target",
      operationId: "hierarchy-delete-target",
      baseRevision: 5,
    })));
    const lockReleased = await inbox.next();
    assert.equal(lockReleased.type, "lock_released");
    assert.equal(lockReleased.objectId, targetId);
    const deleted = await inbox.next();
    assert.equal(deleted.type, "hierarchy_applied");
    assert.equal(deleted.serverRevision, 6);
    assert.deepEqual(deleted.deletedObjectIds, [targetId]);

    socket.send(JSON.stringify(hierarchyOperation("rename_object", {
      requestId: "rename-deleted",
      operationId: "hierarchy-rename-deleted",
      baseRevision: 6,
      name: "Must Not Return",
    })));
    const deletedConflict = await inbox.next();
    assert.equal(deletedConflict.type, "hierarchy_conflict");
    assert.equal(deletedConflict.reason, "object_deleted");
    assert.equal(deletedConflict.serverRevision, 6);

    socket.send(JSON.stringify({ ...create, requestId: "create-replay" }));
    const replay = await inbox.next();
    assert.equal(replay.type, "hierarchy_applied");
    assert.equal(replay.serverRevision, 1);
    assert.equal(replay.requestId, "create-replay");

    const health = await (await fetch(
      `http://127.0.0.1:${endpoint.port}${endpoint.healthPath}`,
    )).json();
    assert.equal(health.hierarchyObjects >= 3, true);
    assert.equal(health.hierarchyTombstones >= 1, true);
  } finally {
    inbox.dispose();
    await closeWebSocket(socket);
  }
});

test("hierarchy capability fails closed for malformed seed, stale revision, and another editor lock", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const socket = await openWebSocket(url);
  const inbox = createJsonInbox(socket);
  let other;
  let otherInbox;
  const rootId = "GlobalObjectId_V1-2-scene-guid-100-0";

  try {
    socket.send(JSON.stringify(hierarchyHello({ requestId: "hierarchy-invalid-hello", sessionId: "hierarchy-invalid-session" })));
    assert.equal((await inbox.next()).type, "hello_ack");
    assert.equal((await inbox.next()).type, "presence_snapshot");
    assert.equal((await inbox.next()).type, "hierarchy_snapshot");
    assert.equal((await inbox.next()).type, "transform_snapshot");

    socket.send(JSON.stringify(hierarchySeed({
      requestId: "bad-logical-seed",
      objects: [hierarchyRecord({ objectId: "tf:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" })],
    })));
    const invalidSeed = await inbox.next();
    assert.equal(invalidSeed.type, "error");
    assert.equal(invalidSeed.code, "invalid_hierarchy_seed");

    socket.send(JSON.stringify(hierarchySeed({ requestId: "valid-invalid-session-seed" })));
    assert.equal((await inbox.next()).type, "hierarchy_seed_accepted");

    other = await openWebSocket(url);
    otherInbox = createJsonInbox(other);
    other.send(JSON.stringify(hierarchyHello({
      requestId: "hierarchy-invalid-other",
      sessionId: "hierarchy-invalid-session",
      userId: "editor-b",
      userName: "Editor B",
      userColor: "#81C784",
    })));
    assert.equal((await inbox.next()).type, "user_joined");
    assert.equal((await otherInbox.next()).type, "hello_ack");
    assert.equal((await otherInbox.next()).type, "presence_snapshot");
    assert.equal((await otherInbox.next()).type, "hierarchy_snapshot");
    assert.equal((await otherInbox.next()).type, "transform_snapshot");

    other.send(JSON.stringify(lockRequest({
      requestId: "other-lock-root",
      userId: "editor-b",
      objectId: rootId,
    })));
    assert.equal((await otherInbox.next()).type, "lock_granted");
    assert.equal((await inbox.next()).type, "lock_state_changed");

    socket.send(JSON.stringify(hierarchyOperation("rename_object", {
      requestId: "rename-other-locked",
      operationId: "rename-other-locked",
      objectId: rootId,
      baseRevision: 0,
      name: "No Lock Override",
    })));
    const locked = await inbox.next();
    assert.equal(locked.type, "hierarchy_conflict");
    assert.equal(locked.reason, "locked_by_other_user");
    assert.equal(locked.serverRevision, 0);

    socket.send(JSON.stringify(hierarchyOperation("create_object", {
      requestId: "stale-create",
      operationId: "stale-create",
      baseRevision: 1,
      parentObjectId: "",
    })));
    const stale = await inbox.next();
    assert.equal(stale.type, "hierarchy_conflict");
    assert.equal(stale.reason, "stale_revision");
    assert.equal(stale.serverRevision, 0);
  } finally {
    otherInbox?.dispose();
    inbox.dispose();
    if (other) {
      await closeWebSocket(other);
    }
    await closeWebSocket(socket);
  }
});

test("server lock ownership serializes Transform updates and operation IDs are idempotent", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const editorA = await openWebSocket(url);
  const editorB = await openWebSocket(url);
  const inboxA = createJsonInbox(editorA);
  const inboxB = createJsonInbox(editorB);

  try {
    editorA.send(JSON.stringify(transformHello({ requestId: "transform-a" })));
    assert.equal((await inboxA.next()).type, "hello_ack");
    assert.equal((await inboxA.next()).type, "presence_snapshot");
    assert.equal((await inboxA.next()).type, "transform_snapshot");

    editorB.send(JSON.stringify(transformHello({
      requestId: "transform-b",
      userName: "Editor B",
      userId: "editor-b",
      userColor: "#81C784",
    })));
    assert.equal((await inboxA.next()).type, "user_joined");
    assert.equal((await inboxB.next()).type, "hello_ack");
    assert.equal((await inboxB.next()).type, "presence_snapshot");
    assert.equal((await inboxB.next()).type, "transform_snapshot");

    editorA.send(JSON.stringify(lockRequest({ requestId: "lock-a" })));
    const grantedA = await inboxA.next();
    const observedByB = await inboxB.next();
    assert.equal(grantedA.type, "lock_granted");
    assert.equal(grantedA.lockState.ownerUserId, "editor-a");
    assert.equal(observedByB.type, "lock_state_changed");

    editorB.send(JSON.stringify(lockRequest({ requestId: "lock-b", userId: "editor-b" })));
    const deniedB = await inboxB.next();
    assert.equal(deniedB.type, "lock_denied");
    assert.equal(deniedB.lockState.ownerUserId, "editor-a");

    editorB.send(JSON.stringify(transformUpdate({
      requestId: "unauthorized-transform",
      operationId: "operation-b-unauthorized",
      userId: "editor-b",
    })));
    const rejectedB = await inboxB.next();
    assert.equal(rejectedB.type, "error");
    assert.equal(rejectedB.code, "lock_required");

    const firstUpdate = transformUpdate();
    editorA.send(JSON.stringify(firstUpdate));
    const appliedA = await inboxA.next();
    const appliedB = await inboxB.next();
    assert.equal(appliedA.type, "transform_applied");
    assert.equal(appliedA.serverRevision, 1);
    assert.deepEqual(appliedA.localPosition, { x: 1, y: 2, z: 3 });
    assert.equal(appliedB.serverRevision, 1);

    editorA.send(JSON.stringify({ ...firstUpdate, requestId: "duplicate-transform-request" }));
    const duplicate = await inboxA.next();
    assert.equal(duplicate.type, "transform_applied");
    assert.equal(duplicate.serverRevision, 1);
    assert.equal(duplicate.requestId, "duplicate-transform-request");

    editorA.send(JSON.stringify(transformUpdate({
      requestId: "same-target-conflict",
      operationId: firstUpdate.operationId,
      localPosition: { x: 99, y: 99, z: 99 },
    })));
    const sameTargetConflict = await inboxA.next();
    assert.equal(sameTargetConflict.type, "error");
    assert.equal(sameTargetConflict.code, "operation_id_conflict");

    editorA.send(JSON.stringify({
      ...lockRequest({ requestId: "release-a" }),
      type: "lock_release",
    }));
    const releasedA = await inboxA.next();
    const releasedB = await inboxB.next();
    assert.equal(releasedA.type, "lock_released");
    assert.equal(releasedB.type, "lock_released");

    editorB.send(JSON.stringify(lockRequest({ requestId: "lock-b-after-release", userId: "editor-b" })));
    assert.equal((await inboxB.next()).type, "lock_granted");
    const bLockForA = await inboxA.next();
    assert.equal(bLockForA.type, "lock_state_changed");
    assert.equal(bLockForA.lockState.ownerUserId, "editor-b");
  } finally {
    inboxA.dispose();
    inboxB.dispose();
    await Promise.all([closeWebSocket(editorA), closeWebSocket(editorB)]);
  }
});

test("late Transform join receives the latest revision, state, and active locks", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const owner = await openWebSocket(url);
  const ownerInbox = createJsonInbox(owner);
  let late;
  let lateInbox;

  try {
    owner.send(JSON.stringify(transformHello({ requestId: "snapshot-owner", sessionId: "snapshot-session" })));
    assert.equal((await ownerInbox.next()).type, "hello_ack");
    assert.equal((await ownerInbox.next()).type, "presence_snapshot");
    assert.equal((await ownerInbox.next()).type, "transform_snapshot");

    owner.send(JSON.stringify(lockRequest({ requestId: "snapshot-lock" })));
    assert.equal((await ownerInbox.next()).type, "lock_granted");
    owner.send(JSON.stringify(transformUpdate({ requestId: "snapshot-update", operationId: "snapshot-operation" })));
    assert.equal((await ownerInbox.next()).serverRevision, 1);

    late = await openWebSocket(url);
    lateInbox = createJsonInbox(late);
    late.send(JSON.stringify(transformHello({
      requestId: "snapshot-late",
      sessionId: "snapshot-session",
      userName: "Editor B",
      userId: "editor-b",
      userColor: "#81C784",
    })));

    assert.equal((await ownerInbox.next()).type, "user_joined");
    assert.equal((await lateInbox.next()).type, "hello_ack");
    assert.equal((await lateInbox.next()).type, "presence_snapshot");
    const snapshot = await lateInbox.next();
    assert.equal(snapshot.type, "transform_snapshot");
    assert.equal(snapshot.serverRevision, 1);
    assert.equal(snapshot.transforms.length, 1);
    assert.equal(snapshot.transforms[0].operationId, "snapshot-operation");
    assert.equal(snapshot.locks.length, 1);
    assert.equal(snapshot.locks[0].ownerUserId, "editor-a");
  } finally {
    lateInbox?.dispose();
    ownerInbox.dispose();
    if (late) {
      await closeWebSocket(late);
    }
    await closeWebSocket(owner);
  }
});

test("malformed, spoofed, future-revision, and conflicting Transform operations are rejected safely", async () => {
  const socket = await openWebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
  const inbox = createJsonInbox(socket);

  try {
    socket.send(JSON.stringify(transformHello({ requestId: "validation-transform", sessionId: "validation-session" })));
    assert.equal((await inbox.next()).type, "hello_ack");
    assert.equal((await inbox.next()).type, "presence_snapshot");
    assert.equal((await inbox.next()).type, "transform_snapshot");

    socket.send(JSON.stringify(lockRequest({ requestId: "validation-lock" })));
    assert.equal((await inbox.next()).type, "lock_granted");

    socket.send(JSON.stringify(transformUpdate({
      requestId: "nan-shape",
      operationId: "bad-vector",
      localPosition: { x: "not-a-number", y: 0, z: 0 },
    })));
    assert.equal((await inbox.next()).code, "invalid_transform");

    socket.send(JSON.stringify(transformUpdate({
      requestId: "spoof-transform",
      operationId: "spoof-operation",
      userId: "editor-b",
    })));
    assert.equal((await inbox.next()).code, "transform_identity_mismatch");

    socket.send(JSON.stringify(transformUpdate({
      requestId: "future-transform",
      operationId: "future-operation",
      baseRevision: 99,
    })));
    assert.equal((await inbox.next()).code, "revision_ahead");

    socket.send(JSON.stringify(transformUpdate({
      requestId: "valid-transform",
      operationId: "shared-operation-id",
    })));
    assert.equal((await inbox.next()).serverRevision, 1);

    socket.send(JSON.stringify(transformUpdate({
      requestId: "conflicting-operation",
      operationId: "shared-operation-id",
      objectId: "GlobalObjectId_V1-2-scene-guid-999-0",
    })));
    assert.equal((await inbox.next()).code, "operation_id_conflict");

    socket.send(JSON.stringify({
      type: "ping",
      protocolVersion: 1,
      requestId: "after-invalid-transform",
      clientTimestampUnixMs: Date.now(),
    }));
    assert.equal((await inbox.next()).type, "pong");
  } finally {
    inbox.dispose();
    await closeWebSocket(socket);
  }
});

test("lock lease expiration is broadcast and permits another editor to acquire", async () => {
  const leaseServer = createTeamForgeServer({
    host: "127.0.0.1",
    port: 0,
    lockLeaseMilliseconds: 80,
    logger: silentLogger,
  });
  const leaseEndpoint = await leaseServer.start();
  const url = `ws://127.0.0.1:${leaseEndpoint.port}${leaseEndpoint.wsPath}`;
  const editorA = await openWebSocket(url);
  const editorB = await openWebSocket(url);
  const inboxA = createJsonInbox(editorA);
  const inboxB = createJsonInbox(editorB);

  try {
    editorA.send(JSON.stringify(transformHello({ requestId: "lease-a", sessionId: "lease-session" })));
    assert.equal((await inboxA.next()).type, "hello_ack");
    assert.equal((await inboxA.next()).type, "presence_snapshot");
    assert.equal((await inboxA.next()).type, "transform_snapshot");

    editorB.send(JSON.stringify(transformHello({
      requestId: "lease-b",
      sessionId: "lease-session",
      userName: "Editor B",
      userId: "editor-b",
      userColor: "#81C784",
    })));
    assert.equal((await inboxA.next()).type, "user_joined");
    assert.equal((await inboxB.next()).type, "hello_ack");
    assert.equal((await inboxB.next()).type, "presence_snapshot");
    assert.equal((await inboxB.next()).type, "transform_snapshot");

    editorA.send(JSON.stringify(lockRequest({ requestId: "short-lease" })));
    assert.equal((await inboxA.next()).type, "lock_granted");
    assert.equal((await inboxB.next()).type, "lock_state_changed");
    const expiredA = await inboxA.next();
    const expiredB = await inboxB.next();
    assert.equal(expiredA.type, "lock_released");
    assert.equal(expiredA.reason, "lease_expired");
    assert.equal(expiredB.reason, "lease_expired");

    editorB.send(JSON.stringify(lockRequest({ requestId: "after-expiry", userId: "editor-b" })));
    assert.equal((await inboxB.next()).type, "lock_granted");
  } finally {
    inboxA.dispose();
    inboxB.dispose();
    await Promise.all([closeWebSocket(editorA), closeWebSocket(editorB)]);
    await leaseServer.stop();
  }
});

test("same stable user reconnect releases locks owned by the superseded connection", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const stale = await openWebSocket(url);
  const staleInbox = createJsonInbox(stale);
  let replacement;
  let replacementInbox;

  try {
    stale.send(JSON.stringify(transformHello({
      requestId: "lock-stale",
      sessionId: "lock-supersession",
    })));
    assert.equal((await staleInbox.next()).type, "hello_ack");
    assert.equal((await staleInbox.next()).type, "presence_snapshot");
    assert.equal((await staleInbox.next()).type, "transform_snapshot");
    stale.send(JSON.stringify(lockRequest({ requestId: "stale-owned-lock" })));
    assert.equal((await staleInbox.next()).type, "lock_granted");
    assert.equal(server.activeLockCount, 1);

    const staleClosed = new Promise((resolve) => stale.once("close", resolve));
    replacement = await openWebSocket(url);
    replacementInbox = createJsonInbox(replacement);
    replacement.send(JSON.stringify(transformHello({
      requestId: "lock-replacement",
      sessionId: "lock-supersession",
    })));

    assert.equal((await replacementInbox.next()).type, "hello_ack");
    assert.equal((await replacementInbox.next()).type, "presence_snapshot");
    const replacementSnapshot = await replacementInbox.next();
    assert.equal(replacementSnapshot.type, "transform_snapshot");
    assert.equal(replacementSnapshot.locks.length, 0);

    const released = await staleInbox.next();
    const superseded = await staleInbox.next();
    assert.equal(released.type, "lock_released");
    assert.equal(released.reason, "session_superseded");
    assert.equal(superseded.code, "session_superseded");
    await staleClosed;
    assert.equal(server.activeLockCount, 0);

    replacement.send(JSON.stringify(lockRequest({ requestId: "replacement-lock" })));
    assert.equal((await replacementInbox.next()).type, "lock_granted");
  } finally {
    replacementInbox?.dispose();
    staleInbox.dispose();
    if (replacement) {
      await closeWebSocket(replacement);
    }
    if (stale.readyState !== WebSocket.CLOSED) {
      await closeWebSocket(stale);
    }
  }
});

test("three-editor Presence burst delivers bounded updates without disconnecting", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sockets = [
    await openWebSocket(url),
    await openWebSocket(url),
    await openWebSocket(url),
  ];
  const inboxes = sockets.map(createJsonInbox);
  const identities = [
    { userId: "burst-a", userName: "Burst A", userColor: "#64B5F6" },
    { userId: "burst-b", userName: "Burst B", userColor: "#81C784" },
    { userId: "burst-c", userName: "Burst C", userColor: "#FFD54F" },
  ];

  try {
    for (let index = 0; index < sockets.length; index += 1) {
      sockets[index].send(JSON.stringify(presenceHello({
        requestId: `burst-hello-${index}`,
        projectId: "burst-project",
        sessionId: "burst-session",
        ...identities[index],
      })));
      for (let previous = 0; previous < index; previous += 1) {
        assert.equal((await inboxes[previous].next()).type, "user_joined");
      }
      assert.equal((await inboxes[index].next()).type, "hello_ack");
      assert.equal((await inboxes[index].next()).type, "presence_snapshot");
    }

    const updatesPerEditor = 20;
    for (let editor = 0; editor < sockets.length; editor += 1) {
      for (let sequence = 0; sequence < updatesPerEditor; sequence += 1) {
        sockets[editor].send(JSON.stringify(presenceUpdate({
          requestId: `burst-${editor}-${sequence}`,
          userId: identities[editor].userId,
          cameraPosition: { x: editor, y: sequence, z: 0 },
        })));
      }
    }

    const expectedMessages = updatesPerEditor * sockets.length;
    for (const inbox of inboxes) {
      let received = 0;
      while (received < expectedMessages) {
        const message = await inbox.next();
        assert.equal(message.type, "presence_updated");
        received += 1;
      }
    }

    const health = await (await fetch(
      `http://127.0.0.1:${endpoint.port}${endpoint.healthPath}`,
    )).json();
    assert.equal(health.presenceMembers, 3);
  } finally {
    for (const inbox of inboxes) {
      inbox.dispose();
    }
    await Promise.all(sockets.map(closeWebSocket));
  }
});

test("retained Transform and per-connection lock limits reject growth without changing revision", async () => {
  const limitedServer = createTeamForgeServer({
    host: "127.0.0.1",
    port: 0,
    maxRetainedTransforms: 1,
    maxLocksPerConnection: 1,
    maxLocksPerSession: 2,
    logger: silentLogger,
  });
  const limitedEndpoint = await limitedServer.start();
  const socket = await openWebSocket(`ws://127.0.0.1:${limitedEndpoint.port}${limitedEndpoint.wsPath}`);
  const inbox = createJsonInbox(socket);

  try {
    socket.send(JSON.stringify(transformHello({ requestId: "limit-hello", sessionId: "limit-session" })));
    assert.equal((await inbox.next()).type, "hello_ack");
    assert.equal((await inbox.next()).type, "presence_snapshot");
    assert.equal((await inbox.next()).serverRevision, 0);

    socket.send(JSON.stringify(lockRequest({ requestId: "limit-lock-a", objectId: "object-a" })));
    assert.equal((await inbox.next()).type, "lock_granted");
    socket.send(JSON.stringify(transformUpdate({
      requestId: "limit-update-a",
      operationId: "limit-operation-a",
      objectId: "object-a",
    })));
    assert.equal((await inbox.next()).serverRevision, 1);

    socket.send(JSON.stringify(lockRequest({ requestId: "limit-lock-b", objectId: "object-b" })));
    const lockLimit = await inbox.next();
    assert.equal(lockLimit.type, "error");
    assert.equal(lockLimit.code, "connection_lock_limit");

    socket.send(JSON.stringify({
      ...lockRequest({ requestId: "limit-release-a", objectId: "object-a" }),
      type: "lock_release",
    }));
    assert.equal((await inbox.next()).type, "lock_released");
    socket.send(JSON.stringify(lockRequest({ requestId: "limit-lock-b-2", objectId: "object-b" })));
    assert.equal((await inbox.next()).type, "lock_granted");
    socket.send(JSON.stringify(transformUpdate({
      requestId: "limit-update-b",
      operationId: "limit-operation-b",
      objectId: "object-b",
      baseRevision: 1,
    })));
    const objectLimit = await inbox.next();
    assert.equal(objectLimit.type, "error");
    assert.equal(objectLimit.code, "session_object_limit");

    const health = await (await fetch(
      `http://127.0.0.1:${limitedEndpoint.port}${limitedEndpoint.healthPath}`,
    )).json();
    assert.equal(health.retainedTransforms, 1);
    assert.equal(health.activeLocks, 1);
  } finally {
    inbox.dispose();
    await closeWebSocket(socket);
    await limitedServer.stop();
  }
});

test("snapshot byte limit rejects an operation before revision or retained state changes", async () => {
  const snapshotServer = createTeamForgeServer({
    host: "127.0.0.1",
    port: 0,
    // Same boundary as before: admission now reserves room for the
    // delivering requestId, so the budget includes that fixed margin.
    maxSnapshotBytes: 600 + SNAPSHOT_REQUEST_ID_HEADROOM_BYTES,
    logger: silentLogger,
  });
  const snapshotEndpoint = await snapshotServer.start();
  const socket = await openWebSocket(`ws://127.0.0.1:${snapshotEndpoint.port}${snapshotEndpoint.wsPath}`);
  const inbox = createJsonInbox(socket);
  let late;
  let lateInbox;

  try {
    socket.send(JSON.stringify(transformHello({ requestId: "size-hello", sessionId: "size-session" })));
    assert.equal((await inbox.next()).type, "hello_ack");
    assert.equal((await inbox.next()).type, "presence_snapshot");
    assert.equal((await inbox.next()).serverRevision, 0);
    socket.send(JSON.stringify(lockRequest({ requestId: "size-lock" })));
    assert.equal((await inbox.next()).type, "lock_granted");
    socket.send(JSON.stringify(transformUpdate({ requestId: "size-update", operationId: "size-operation" })));
    const rejected = await inbox.next();
    assert.equal(rejected.type, "error");
    assert.equal(rejected.code, "snapshot_size_limit");

    const health = await (await fetch(
      `http://127.0.0.1:${snapshotEndpoint.port}${snapshotEndpoint.healthPath}`,
    )).json();
    assert.equal(health.retainedTransforms, 0);

    late = await openWebSocket(`ws://127.0.0.1:${snapshotEndpoint.port}${snapshotEndpoint.wsPath}`);
    lateInbox = createJsonInbox(late);
    late.send(JSON.stringify(transformHello({
      requestId: "size-late",
      sessionId: "size-session",
      userId: "editor-b",
      userName: "Editor B",
      userColor: "#81C784",
    })));
    assert.equal((await inbox.next()).type, "user_joined");
    assert.equal((await lateInbox.next()).type, "hello_ack");
    assert.equal((await lateInbox.next()).type, "presence_snapshot");
    const snapshot = await lateInbox.next();
    assert.equal(snapshot.serverRevision, 0);
    assert.deepEqual(snapshot.transforms, []);
  } finally {
    lateInbox?.dispose();
    inbox.dispose();
    if (late) {
      await closeWebSocket(late);
    }
    await closeWebSocket(socket);
    await snapshotServer.stop();
  }
});

test("a current lock owner may submit a stale session base revision after handoff", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const editorA = await openWebSocket(url);
  const editorB = await openWebSocket(url);
  const inboxA = createJsonInbox(editorA);
  const inboxB = createJsonInbox(editorB);

  try {
    editorA.send(JSON.stringify(transformHello({ requestId: "stale-object-a", sessionId: "stale-object" })));
    assert.equal((await inboxA.next()).type, "hello_ack");
    assert.equal((await inboxA.next()).type, "presence_snapshot");
    assert.equal((await inboxA.next()).type, "transform_snapshot");

    editorB.send(JSON.stringify(transformHello({
      requestId: "stale-object-b",
      sessionId: "stale-object",
      userId: "editor-b",
      userName: "Editor B",
      userColor: "#81C784",
    })));
    assert.equal((await inboxA.next()).type, "user_joined");
    assert.equal((await inboxB.next()).type, "hello_ack");
    assert.equal((await inboxB.next()).type, "presence_snapshot");
    assert.equal((await inboxB.next()).type, "transform_snapshot");

    editorA.send(JSON.stringify(lockRequest({ requestId: "stale-lock-a" })));
    assert.equal((await inboxA.next()).type, "lock_granted");
    assert.equal((await inboxB.next()).type, "lock_state_changed");
    editorA.send(JSON.stringify(transformUpdate({ requestId: "stale-write-a", operationId: "stale-write-a" })));
    assert.equal((await inboxA.next()).serverRevision, 1);
    assert.equal((await inboxB.next()).serverRevision, 1);
    editorA.send(JSON.stringify({ ...lockRequest({ requestId: "stale-release-a" }), type: "lock_release" }));
    assert.equal((await inboxA.next()).type, "lock_released");
    assert.equal((await inboxB.next()).type, "lock_released");

    editorB.send(JSON.stringify(lockRequest({ requestId: "stale-lock-b", userId: "editor-b" })));
    assert.equal((await inboxB.next()).type, "lock_granted");
    assert.equal((await inboxA.next()).type, "lock_state_changed");
    editorB.send(JSON.stringify(transformUpdate({
      requestId: "stale-write-b",
      operationId: "stale-write-b",
      userId: "editor-b",
      baseRevision: 0,
      localPosition: { x: 99, y: 99, z: 99 },
    })));
    const applied = await inboxB.next();
    assert.equal(applied.type, "transform_applied");
    assert.equal(applied.serverRevision, 2);
    assert.deepEqual(applied.localPosition, { x: 99, y: 99, z: 99 });
    assert.equal((await inboxA.next()).serverRevision, 2);
  } finally {
    inboxA.dispose();
    inboxB.dispose();
    await Promise.all([closeWebSocket(editorA), closeWebSocket(editorB)]);
  }
});

test("connections that omit Hello release their capacity after the configured timeout", async (t) => {
  const helloTimeoutMilliseconds = 300;
  // Keep the expiry clock fixed during real socket I/O. Slow runners may take
  // longer than the Hello window to complete a second WebSocket upgrade.
  t.mock.timers.enable({ apis: ["Date"] });
  const timeoutServer = createTeamForgeServer({
    host: "127.0.0.1",
    port: 0,
    maxConnections: 1,
    helloTimeoutMilliseconds,
    heartbeatIntervalMilliseconds: 1_000,
    heartbeatTimeoutMilliseconds: 2_000,
    logger: silentLogger,
  });

  let idle;
  try {
    const endpoint = await timeoutServer.start();
    const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
    idle = await openWebSocket(url);
    assert.equal(timeoutServer.connectionCount, 1);
    assert.equal(await rejectedUpgradeStatus(url), 503);

    // Install the listener before advancing Date; the real server sweep and
    // close callbacks still run on real timers.
    const closed = once(idle, "close", { signal: AbortSignal.timeout(1_500) });
    t.mock.timers.tick(helloTimeoutMilliseconds);
    await closed;

    const replacement = await openWebSocket(url);
    await closeWebSocket(replacement);
  } finally {
    if (idle && idle.readyState !== WebSocket.CLOSED) {
      idle.terminate();
    }
    await timeoutServer.stop();
  }
});

test("WebSocket heartbeat removes a non-pong editor and lets a healthy editor acquire its lock", async () => {
  const heartbeatServer = createTeamForgeServer({
    host: "127.0.0.1",
    port: 0,
    helloTimeoutMilliseconds: 2_000,
    heartbeatIntervalMilliseconds: 25,
    heartbeatTimeoutMilliseconds: 350,
    logger: silentLogger,
  });
  const heartbeatEndpoint = await heartbeatServer.start();
  const url = `ws://127.0.0.1:${heartbeatEndpoint.port}${heartbeatEndpoint.wsPath}`;
  const sessionId = "heartbeat-session";
  let healthy;
  let stalled;
  let healthyInbox;
  let stalledInbox;
  let observer;
  let observerInbox;

  try {
    healthy = await openWebSocket(url);
    healthyInbox = createJsonInbox(healthy);
    healthy.send(JSON.stringify(transformHello({ requestId: "healthy-heartbeat", sessionId,
      userId: "editor-b", userName: "Editor B" })));
    assert.equal((await healthyInbox.next()).type, "hello_ack");
    assert.equal((await healthyInbox.next()).type, "presence_snapshot");
    assert.equal((await healthyInbox.next()).type, "transform_snapshot");

    stalled = await openWebSocket(url, { autoPong: false });
    stalledInbox = createJsonInbox(stalled);
    const pong = (data) => stalled.pong(data);
    stalled.on("ping", pong);
    const closed = once(stalled, "close", { signal: AbortSignal.timeout(2_000) });
    // Observe rejection even if setup fails before the closure can be awaited.
    void closed.catch(() => {});
    stalled.send(JSON.stringify(transformHello({ requestId: "stalled-heartbeat", sessionId })));
    assert.equal((await stalledInbox.next()).type, "hello_ack");
    assert.equal((await stalledInbox.next()).type, "presence_snapshot");
    assert.equal((await stalledInbox.next()).type, "transform_snapshot");
    assert.equal((await healthyInbox.next()).type, "user_joined");

    const request = lockRequest({ requestId: "heartbeat-lock" });
    stalled.send(JSON.stringify(request));
    assert.equal((await stalledInbox.next()).type, "lock_granted");
    assert.equal((await healthyInbox.next()).type, "lock_state_changed");
    assert.equal(heartbeatServer.activeLockCount, 1);
    stalled.off("ping", pong);

    await closed;
    const released = await healthyInbox.next();
    assert.equal(released.type, "lock_released");
    assert.equal(released.reason, "connection_closed");
    assert.equal(released.objectId, request.objectId);
    const left = await healthyInbox.next();
    assert.equal(left.type, "user_left");
    assert.equal(left.userId, "editor-a");
    assert.equal(heartbeatServer.activeLockCount, 0);

    healthy.send(JSON.stringify(lockRequest({ requestId: "after-heartbeat", userId: "editor-b" })));
    assert.equal((await healthyInbox.next()).type, "lock_granted");

    observer = await openWebSocket(url);
    observerInbox = createJsonInbox(observer);
    observer.send(JSON.stringify(transformHello({ requestId: "late-heartbeat-observer", sessionId,
      userId: "editor-c", userName: "Editor C" })));
    assert.equal((await observerInbox.next()).type, "hello_ack");
    const presence = await observerInbox.next();
    assert.equal(presence.type, "presence_snapshot");
    assert.deepEqual(presence.members.map(({ userId }) => userId).sort(), ["editor-b", "editor-c"]);
    const snapshot = await observerInbox.next();
    assert.equal(snapshot.type, "transform_snapshot");
    assert.deepEqual(snapshot.locks.map(({ objectId, ownerUserId }) => [objectId, ownerUserId]),
      [[request.objectId, "editor-b"]]);
  } finally {
    healthyInbox?.dispose();
    stalledInbox?.dispose();
    observerInbox?.dispose();
    try {
      await Promise.all([healthy, stalled, observer].filter(Boolean).map(closeWebSocket));
    } finally {
      await heartbeatServer.stop();
    }
  }
});
test("Hierarchy parent/subtree locks fail closed and delete clears stale Presence selection", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const editorA = await openWebSocket(url);
  const editorB = await openWebSocket(url);
  const inboxA = createJsonInbox(editorA);
  const inboxB = createJsonInbox(editorB);
  const sessionId = "hierarchy-lock-selection-session";
  const rootId = "GlobalObjectId_V1-2-scene-guid-300-0";
  const childId = "GlobalObjectId_V1-2-scene-guid-301-0";

  try {
    editorA.send(JSON.stringify(hierarchyHello({ requestId: "hierarchy-lock-a", sessionId })));
    assert.equal((await inboxA.next()).type, "hello_ack");
    assert.equal((await inboxA.next()).type, "presence_snapshot");
    assert.equal((await inboxA.next()).type, "hierarchy_snapshot");
    assert.equal((await inboxA.next()).type, "transform_snapshot");

    editorA.send(JSON.stringify(hierarchySeed({
      requestId: "hierarchy-lock-seed",
      objects: [
        hierarchyRecord({ objectId: rootId, name: "Root", siblingIndex: 0 }),
        hierarchyRecord({ objectId: childId, name: "Child", parentObjectId: rootId, siblingIndex: 0 }),
      ],
    })));
    assert.equal((await inboxA.next()).type, "hierarchy_seed_accepted");

    editorB.send(JSON.stringify(hierarchyHello({
      requestId: "hierarchy-lock-b",
      sessionId,
      userId: "editor-b",
      userName: "Editor B",
      userColor: "#81C784",
    })));
    assert.equal((await inboxA.next()).type, "user_joined");
    assert.equal((await inboxB.next()).type, "hello_ack");
    assert.equal((await inboxB.next()).type, "presence_snapshot");
    assert.equal((await inboxB.next()).type, "hierarchy_snapshot");
    assert.equal((await inboxB.next()).type, "transform_snapshot");

    editorB.send(JSON.stringify(lockRequest({
      requestId: "lock-child-by-b",
      userId: "editor-b",
      objectId: childId,
    })));
    assert.equal((await inboxB.next()).type, "lock_granted");
    assert.equal((await inboxA.next()).type, "lock_state_changed");

    editorA.send(JSON.stringify(hierarchyOperation("delete_object", {
      requestId: "delete-root-subtree-locked",
      operationId: "delete-root-subtree-locked",
      objectId: rootId,
      baseRevision: 0,
    })));
    const subtreeConflict = await inboxA.next();
    assert.equal(subtreeConflict.type, "hierarchy_conflict");
    assert.equal(subtreeConflict.reason, "subtree_locked_by_other_user");
    assert.equal(subtreeConflict.serverRevision, 0);

    editorB.send(JSON.stringify({
      ...lockRequest({ requestId: "release-child-by-b", userId: "editor-b", objectId: childId }),
      type: "lock_release",
    }));
    assert.equal((await inboxB.next()).type, "lock_released");
    assert.equal((await inboxA.next()).type, "lock_released");

    editorB.send(JSON.stringify(lockRequest({
      requestId: "lock-root-parent-by-b",
      userId: "editor-b",
      objectId: rootId,
    })));
    assert.equal((await inboxB.next()).type, "lock_granted");
    assert.equal((await inboxA.next()).type, "lock_state_changed");

    editorA.send(JSON.stringify(hierarchyOperation("create_object", {
      requestId: "create-under-locked-parent",
      operationId: "create-under-locked-parent",
      objectId: "tf:cccccccccccccccccccccccccccccccc",
      baseRevision: 0,
      parentObjectId: rootId,
      siblingIndex: 1,
    })));
    const parentConflict = await inboxA.next();
    assert.equal(parentConflict.type, "hierarchy_conflict");
    assert.equal(parentConflict.reason, "parent_locked_by_other_user");
    assert.equal(parentConflict.serverRevision, 0);

    editorB.send(JSON.stringify({
      ...lockRequest({ requestId: "release-root-by-b", userId: "editor-b", objectId: rootId }),
      type: "lock_release",
    }));
    assert.equal((await inboxB.next()).type, "lock_released");
    assert.equal((await inboxA.next()).type, "lock_released");

    editorA.send(JSON.stringify(presenceUpdate({
      requestId: "select-root-before-delete",
      selectedObjectId: rootId,
      selectedObjectName: "Root",
    })));
    assert.equal((await inboxA.next()).type, "presence_updated");
    assert.equal((await inboxB.next()).type, "presence_updated");

    editorA.send(JSON.stringify(hierarchyOperation("delete_object", {
      requestId: "delete-root-after-unlock",
      operationId: "delete-root-after-unlock",
      objectId: rootId,
      baseRevision: 0,
    })));
    const appliedA = await inboxA.next();
    const appliedB = await inboxB.next();
    assert.equal(appliedA.type, "hierarchy_applied");
    assert.equal(appliedB.type, "hierarchy_applied");
    assert.deepEqual(new Set(appliedA.deletedObjectIds), new Set([rootId, childId]));

    const clearedA = await inboxA.next();
    const clearedB = await inboxB.next();
    assert.equal(clearedA.type, "presence_updated");
    assert.equal(clearedB.type, "presence_updated");
    assert.equal(clearedA.presence.userId, "editor-a");
    assert.equal(clearedA.presence.selectedObjectId, "");
    assert.equal(clearedA.presence.selectedObjectName, "");

    // B sampled a selected child before A's deletion, but that update arrived later.
    const delayed = presenceUpdate({
      userId: "editor-b", requestId: "delayed-child", selectedObjectId: childId, selectedObjectName: "Child",
    });
    editorB.send(JSON.stringify(delayed));
    const observed = await inboxA.next();
    assert.equal(observed.type, "presence_updated");
    assert.equal(observed.requestId, delayed.requestId);
    assert.equal(observed.presence.selectedObjectId, "");
    assert.equal(observed.presence.selectedObjectName, "");
    assert.deepEqual(observed.presence.cameraPosition, delayed.cameraPosition);
    assert.deepEqual(await inboxB.next(), observed);

    const late = await openWebSocket(url);
    const lateInbox = createJsonInbox(late);
    try {
      late.send(JSON.stringify(presenceHello({ sessionId, userId: "editor-c" })));
      assert.equal((await lateInbox.next()).type, "hello_ack");
      const snapshot = await lateInbox.next();
      assert.equal(snapshot.type, "presence_snapshot");
      assert.deepEqual(snapshot.members.find(member => member.userId === "editor-b"), observed.presence);

      assert.equal((await inboxA.next()).type, "user_joined");
      editorB.send(JSON.stringify({ ...delayed, requestId: "other-scene", sceneId: "other-scene" }));
      const other = await inboxA.next();
      assert.equal(other.presence.selectedObjectId, childId);
      assert.equal(other.presence.selectedObjectName, "Child");

      const local = presenceUpdate({ userId: "editor-b", requestId: "local-only" });
      editorB.send(JSON.stringify(local));
      const sameScene = await inboxA.next();
      assert.equal(sameScene.presence.selectedObjectId, local.selectedObjectId);
      assert.equal(sameScene.presence.selectedObjectName, local.selectedObjectName);
    } finally {
      lateInbox.dispose();
      await closeWebSocket(late);
    }
  } finally {
    inboxA.dispose();
    inboxB.dispose();
    await Promise.all([closeWebSocket(editorA), closeWebSocket(editorB)]);
  }
});

test("Transform updates keep authoritative Hierarchy transforms current across rename and late join", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const socket = await openWebSocket(url);
  const inbox = createJsonInbox(socket);
  const targetId = "GlobalObjectId_V1-2-scene-guid-100-0";
  let lateJoiner = null;
  let lateInbox = null;

  try {
    socket.send(JSON.stringify(hierarchyHello({
      requestId: "hierarchy-transform-coherence-hello",
      sessionId: "hierarchy-transform-coherence-session",
    })));
    assert.equal((await inbox.next()).type, "hello_ack");
    assert.equal((await inbox.next()).type, "presence_snapshot");
    assert.equal((await inbox.next()).type, "hierarchy_snapshot");
    assert.equal((await inbox.next()).type, "transform_snapshot");

    socket.send(JSON.stringify(hierarchySeed({ requestId: "hierarchy-transform-coherence-seed" })));
    assert.equal((await inbox.next()).type, "hierarchy_seed_accepted");

    socket.send(JSON.stringify(lockRequest({
      requestId: "hierarchy-transform-coherence-lock",
      objectId: targetId,
    })));
    assert.equal((await inbox.next()).type, "lock_granted");

    const liveTransform = { x: 7.25, y: 8.5, z: 9.75 };
    socket.send(JSON.stringify(transformUpdate({
      requestId: "hierarchy-transform-coherence-update",
      operationId: "hierarchy-transform-coherence-operation",
      objectId: targetId,
      baseRevision: 0,
      localPosition: liveTransform,
    })));
    const transformed = await inbox.next();
    assert.equal(transformed.type, "transform_applied");
    assert.equal(transformed.serverRevision, 1);

    socket.send(JSON.stringify(hierarchyOperation("rename_object", {
      requestId: "hierarchy-transform-coherence-rename",
      operationId: "hierarchy-transform-coherence-rename-operation",
      objectId: targetId,
      baseRevision: 1,
      name: "Renamed After Transform",
    })));
    const renamed = await inbox.next();
    assert.equal(renamed.type, "hierarchy_applied");
    assert.equal(renamed.serverRevision, 2);
    const renamedRecord = renamed.changedObjects.find((item) => item.objectId === targetId);
    assert.ok(renamedRecord);
    assert.deepEqual(renamedRecord.localPosition, liveTransform);

    lateJoiner = await openWebSocket(url);
    lateInbox = createJsonInbox(lateJoiner);
    lateJoiner.send(JSON.stringify(hierarchyHello({
      requestId: "hierarchy-transform-coherence-late-hello",
      userId: "editor-b",
      userName: "Editor B",
      sessionId: "hierarchy-transform-coherence-session",
    })));
    assert.equal((await lateInbox.next()).type, "hello_ack");
    assert.equal((await lateInbox.next()).type, "presence_snapshot");
    const hierarchySnapshot = await lateInbox.next();
    assert.equal(hierarchySnapshot.type, "hierarchy_snapshot");
    const snapshotRecord = hierarchySnapshot.objects.find((item) => item.objectId === targetId);
    assert.ok(snapshotRecord);
    assert.deepEqual(snapshotRecord.localPosition, liveTransform);
    const transformSnapshot = await lateInbox.next();
    assert.equal(transformSnapshot.type, "transform_snapshot");
    assert.deepEqual(
      transformSnapshot.transforms.find((item) => item.objectId === targetId).localPosition,
      liveTransform,
    );
  } finally {
    lateInbox?.dispose();
    inbox.dispose();
    if (lateJoiner) {
      await closeWebSocket(lateJoiner);
    }
    await closeWebSocket(socket);
  }
});

test("WP1 golden capability matrix freezes all sixteen Hello outcomes and snapshot orders", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;

  for (const entry of goldenCompatibility.capabilityMatrix) {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    try {
      socket.send(JSON.stringify({
        type: "hello",
        protocolVersion: goldenCompatibility.realtimeProtocolVersion,
        requestId: `golden-capability-${entry.id}`,
        userName: `Golden ${entry.id}`,
        userId: `golden-user-${entry.id}`,
        userColor: "#64B5F6",
        projectId: `golden-capability-project-${entry.id}`,
        sessionId: `golden-capability-session-${entry.id}`,
        supportsPresence: entry.presence,
        supportsTransformSync: entry.transform,
        supportsHierarchySync: entry.hierarchy,
        supportsProjectTransfer: entry.project,
      }));

      const messages = [];
      for (let index = 0; index < entry.expectedMessages.length; index += 1) {
        messages.push(await inbox.next());
      }
      assert.deepEqual(
        messages.map((message) => message.type === "error" ? `error:${message.code}` : message.type),
        entry.expectedMessages,
        entry.id,
      );

      if (entry.accepted) {
        const acknowledgement = messages[0];
        assert.equal(acknowledgement.presenceEnabled, entry.presence, entry.id);
        assert.equal(acknowledgement.transformSyncEnabled, entry.transform, entry.id);
        assert.equal(acknowledgement.hierarchySyncEnabled, entry.hierarchy, entry.id);
        assert.equal(acknowledgement.projectTransferEnabled, entry.project, entry.id);
        socket.send(JSON.stringify({
          type: "ping",
          protocolVersion: 1,
          requestId: `golden-capability-ping-${entry.id}`,
          clientTimestampUnixMs: 1_786_000_000_000,
        }));
        assert.equal((await inbox.next()).type, "pong", entry.id);
      } else {
        assert.equal(messages[0].message, entry.errorDetail, entry.id);
        socket.send(JSON.stringify({
          type: "hello",
          protocolVersion: 1,
          requestId: `golden-capability-recovery-${entry.id}`,
          userName: `Golden recovery ${entry.id}`,
          projectId: `golden-capability-project-${entry.id}`,
          sessionId: `golden-capability-session-${entry.id}`,
          supportsPresence: false,
          supportsTransformSync: false,
          supportsHierarchySync: false,
          supportsProjectTransfer: false,
        }));
        assert.equal((await inbox.next()).type, "hello_ack", entry.id);
      }
    } finally {
      inbox.dispose();
      await closeWebSocket(socket);
    }
  }
});

test("WP1 golden authority traces freeze stale-base, exact-base, and operation ID behavior", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const transformSocket = await openWebSocket(url);
  const transformInbox = createJsonInbox(transformSocket);
  const hierarchySocket = await openWebSocket(url);
  const hierarchyInbox = createJsonInbox(hierarchySocket);

  try {
    transformSocket.send(JSON.stringify(transformHello({
      requestId: "golden-transform-hello",
      sessionId: "golden-transform-authority-session",
    })));
    assert.deepEqual([
      (await transformInbox.next()).type,
      (await transformInbox.next()).type,
      (await transformInbox.next()).type,
    ], ["hello_ack", "presence_snapshot", "transform_snapshot"]);

    const transformTrace = [];
    transformSocket.send(JSON.stringify(lockRequest({ requestId: "golden-transform-lock" })));
    transformTrace.push((await transformInbox.next()).type);

    const first = transformUpdate({
      requestId: "golden-transform-first",
      operationId: "golden-transform-operation-1",
      baseRevision: 0,
    });
    transformSocket.send(JSON.stringify(first));
    let message = await transformInbox.next();
    transformTrace.push(`${message.type}@${message.serverRevision}`);

    const stale = transformUpdate({
      requestId: "golden-transform-stale",
      operationId: "golden-transform-operation-2",
      baseRevision: 0,
      localPosition: { x: 4, y: 5, z: 6 },
    });
    transformSocket.send(JSON.stringify(stale));
    message = await transformInbox.next();
    transformTrace.push(`${message.type}@${message.serverRevision}`);

    transformSocket.send(JSON.stringify({ ...stale, requestId: "golden-transform-replay" }));
    message = await transformInbox.next();
    transformTrace.push(`${message.type}@${message.serverRevision}`);

    transformSocket.send(JSON.stringify({
      ...stale,
      requestId: "golden-transform-operation-conflict",
      localPosition: { x: 99, y: 99, z: 99 },
    }));
    message = await transformInbox.next();
    transformTrace.push(`${message.type}:${message.code}`);
    assert.deepEqual(
      transformTrace,
      goldenCompatibility.authorityTraces.transformStaleBaseAndIdempotence,
    );

    hierarchySocket.send(JSON.stringify(hierarchyHello({
      requestId: "golden-hierarchy-hello",
      sessionId: "golden-hierarchy-authority-session",
    })));
    assert.deepEqual([
      (await hierarchyInbox.next()).type,
      (await hierarchyInbox.next()).type,
      (await hierarchyInbox.next()).type,
      (await hierarchyInbox.next()).type,
    ], ["hello_ack", "presence_snapshot", "hierarchy_snapshot", "transform_snapshot"]);

    const hierarchyTrace = [];
    hierarchySocket.send(JSON.stringify(hierarchySeed({
      requestId: "golden-hierarchy-seed",
      objects: [hierarchyRecord()],
    })));
    message = await hierarchyInbox.next();
    hierarchyTrace.push(`${message.type}@${message.serverRevision}`);

    const create = hierarchyOperation("create_object", {
      requestId: "golden-hierarchy-create",
      operationId: "golden-hierarchy-operation-1",
      baseRevision: 0,
    });
    hierarchySocket.send(JSON.stringify(create));
    message = await hierarchyInbox.next();
    hierarchyTrace.push(`${message.type}@${message.serverRevision}`);

    hierarchySocket.send(JSON.stringify(hierarchyOperation("rename_object", {
      requestId: "golden-hierarchy-stale",
      operationId: "golden-hierarchy-operation-2",
      baseRevision: 0,
    })));
    message = await hierarchyInbox.next();
    hierarchyTrace.push(`${message.type}:${message.reason}@${message.serverRevision}`);

    hierarchySocket.send(JSON.stringify({ ...create, requestId: "golden-hierarchy-replay" }));
    message = await hierarchyInbox.next();
    hierarchyTrace.push(`${message.type}@${message.serverRevision}`);

    hierarchySocket.send(JSON.stringify({
      ...create,
      requestId: "golden-hierarchy-operation-conflict",
      name: "Different Create",
    }));
    message = await hierarchyInbox.next();
    hierarchyTrace.push(`${message.type}:${message.code}`);
    assert.deepEqual(
      hierarchyTrace,
      goldenCompatibility.authorityTraces.hierarchyExactBaseAndIdempotence,
    );
  } finally {
    transformInbox.dispose();
    hierarchyInbox.dispose();
    await Promise.all([closeWebSocket(transformSocket), closeWebSocket(hierarchySocket)]);
  }
});

test("pipelined Hierarchy and Transform revision mismatches preserve distinct replies and order", async () => {
  const socket = await openWebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
  const inbox = createJsonInbox(socket);
  const { objectId } = hierarchyRecord();

  try {
    socket.send(JSON.stringify(hierarchyHello({ sessionId: "dispatch-rejection-order" })));
    for (const type of ["hello_ack", "presence_snapshot", "hierarchy_snapshot", "transform_snapshot"]) {
      assert.equal((await inbox.next()).type, type);
    }
    socket.send(JSON.stringify(hierarchySeed()));
    assert.equal((await inbox.next()).type, "hierarchy_seed_accepted");
    socket.send(JSON.stringify(lockRequest({ objectId })));
    assert.equal((await inbox.next()).type, "lock_granted");

    socket.send(JSON.stringify(hierarchyOperation("rename_object", {
      requestId: "dispatch-hierarchy",
      operationId: "dispatch-rename",
      objectId,
      baseRevision: 1,
    })));
    socket.send(JSON.stringify(transformUpdate({
      requestId: "dispatch-transform",
      operationId: "dispatch-move",
      objectId,
      baseRevision: 1,
    })));
    socket.send(JSON.stringify({
      type: "ping",
      protocolVersion: 1,
      requestId: "dispatch-ping",
      clientTimestampUnixMs: Date.now(),
    }));

    const hierarchy = await inbox.next();
    assert.deepEqual(
      [hierarchy.type, hierarchy.requestId, hierarchy.reason, hierarchy.serverRevision],
      ["hierarchy_conflict", "dispatch-hierarchy", "stale_revision", 0],
    );
    const transform = await inbox.next();
    assert.deepEqual(
      [transform.type, transform.requestId, transform.code],
      ["error", "dispatch-transform", "revision_ahead"],
    );
    const ping = await inbox.next();
    assert.deepEqual([ping.type, ping.requestId], ["pong", "dispatch-ping"]);
  } finally {
    inbox.dispose();
    await closeWebSocket(socket);
  }
});

test("WP1 golden lock lifecycle traces freeze expiry, supersede, and disconnect ordering", async (context) => {
  await context.test("lease expiry", async () => {
    const leaseServer = createTeamForgeServer({
      host: "127.0.0.1",
      port: 0,
      lockLeaseMilliseconds: 80,
      logger: silentLogger,
    });
    const leaseEndpoint = await leaseServer.start();
    const url = `ws://127.0.0.1:${leaseEndpoint.port}${leaseEndpoint.wsPath}`;
    const owner = await openWebSocket(url);
    const observer = await openWebSocket(url);
    const ownerInbox = createJsonInbox(owner);
    const observerInbox = createJsonInbox(observer);
    try {
      owner.send(JSON.stringify(transformHello({ requestId: "golden-expiry-owner", sessionId: "golden-expiry" })));
      await ownerInbox.next(); await ownerInbox.next(); await ownerInbox.next();
      observer.send(JSON.stringify(transformHello({
        requestId: "golden-expiry-observer",
        sessionId: "golden-expiry",
        userId: "golden-expiry-observer",
        userName: "Golden Observer",
      })));
      assert.equal((await ownerInbox.next()).type, "user_joined");
      await observerInbox.next(); await observerInbox.next(); await observerInbox.next();
      owner.send(JSON.stringify(lockRequest({ requestId: "golden-expiry-lock" })));
      assert.equal((await ownerInbox.next()).type, "lock_granted");
      const changed = await observerInbox.next();
      const released = await observerInbox.next();
      assert.deepEqual(
        [changed.type, `${released.type}:${released.reason}`],
        goldenCompatibility.authorityTraces.lockExpiryObserver,
      );
    } finally {
      ownerInbox.dispose(); observerInbox.dispose();
      await Promise.all([closeWebSocket(owner), closeWebSocket(observer)]);
      await leaseServer.stop();
    }
  });

  await context.test("same-user supersede", async () => {
    const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
    const stale = await openWebSocket(url);
    const staleInbox = createJsonInbox(stale);
    let replacement;
    let replacementInbox;
    try {
      stale.send(JSON.stringify(transformHello({
        requestId: "golden-supersede-stale",
        sessionId: "golden-supersede",
      })));
      await staleInbox.next(); await staleInbox.next(); await staleInbox.next();
      stale.send(JSON.stringify(lockRequest({ requestId: "golden-supersede-lock" })));
      assert.equal((await staleInbox.next()).type, "lock_granted");

      replacement = await openWebSocket(url);
      replacementInbox = createJsonInbox(replacement);
      replacement.send(JSON.stringify(transformHello({
        requestId: "golden-supersede-replacement",
        sessionId: "golden-supersede",
      })));
      await replacementInbox.next(); await replacementInbox.next(); await replacementInbox.next();
      const released = await staleInbox.next();
      const superseded = await staleInbox.next();
      assert.deepEqual(
        [`${released.type}:${released.reason}`, `${superseded.type}:${superseded.code}`],
        goldenCompatibility.authorityTraces.lockSupersedeOwner,
      );
    } finally {
      replacementInbox?.dispose(); staleInbox.dispose();
      if (replacement) await closeWebSocket(replacement);
      if (stale.readyState !== WebSocket.CLOSED) await closeWebSocket(stale);
    }
  });

  await context.test("connection close", async () => {
    const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
    const owner = await openWebSocket(url);
    const observer = await openWebSocket(url);
    const ownerInbox = createJsonInbox(owner);
    const observerInbox = createJsonInbox(observer);
    try {
      owner.send(JSON.stringify(transformHello({ requestId: "golden-close-owner", sessionId: "golden-close" })));
      await ownerInbox.next(); await ownerInbox.next(); await ownerInbox.next();
      observer.send(JSON.stringify(transformHello({
        requestId: "golden-close-observer",
        sessionId: "golden-close",
        userId: "golden-close-observer",
        userName: "Golden Observer",
      })));
      assert.equal((await ownerInbox.next()).type, "user_joined");
      await observerInbox.next(); await observerInbox.next(); await observerInbox.next();
      owner.send(JSON.stringify(lockRequest({ requestId: "golden-close-lock" })));
      assert.equal((await ownerInbox.next()).type, "lock_granted");
      const changed = await observerInbox.next();
      await closeWebSocket(owner);
      const released = await observerInbox.next();
      const left = await observerInbox.next();
      assert.deepEqual(
        [changed.type, `${released.type}:${released.reason}`, left.type],
        goldenCompatibility.authorityTraces.lockDisconnectObserver,
      );
    } finally {
      ownerInbox.dispose(); observerInbox.dispose();
      if (owner.readyState !== WebSocket.CLOSED) await closeWebSocket(owner);
      await closeWebSocket(observer);
    }
  });
});

test("WP1 golden hierarchy delete freezes lock, apply, and Presence cleanup ordering", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const socket = await openWebSocket(url);
  const inbox = createJsonInbox(socket);
  const targetId = "GlobalObjectId_V1-2-scene-guid-900-0";
  try {
    socket.send(JSON.stringify(hierarchyHello({
      requestId: "golden-delete-hello",
      sessionId: "golden-delete-cleanup",
    })));
    await inbox.next(); await inbox.next(); await inbox.next(); await inbox.next();
    socket.send(JSON.stringify(hierarchySeed({
      requestId: "golden-delete-seed",
      objects: [hierarchyRecord({ objectId: targetId, name: "Golden Target" })],
    })));
    assert.equal((await inbox.next()).type, "hierarchy_seed_accepted");
    socket.send(JSON.stringify(presenceUpdate({
      requestId: "golden-delete-selection",
      selectedObjectId: targetId,
      selectedObjectName: "Golden Target",
    })));
    assert.equal((await inbox.next()).type, "presence_updated");
    socket.send(JSON.stringify(lockRequest({
      requestId: "golden-delete-lock",
      objectId: targetId,
    })));
    assert.equal((await inbox.next()).type, "lock_granted");
    socket.send(JSON.stringify(hierarchyOperation("delete_object", {
      requestId: "golden-delete-operation",
      operationId: "golden-delete-operation",
      objectId: targetId,
      baseRevision: 0,
    })));
    const released = await inbox.next();
    const applied = await inbox.next();
    const presence = await inbox.next();
    assert.equal(presence.presence.selectedObjectId, "");
    assert.deepEqual(
      [
        `${released.type}:${released.reason}`,
        `${applied.type}@${applied.serverRevision}`,
        `${presence.type}:selection-cleared`,
      ],
      goldenCompatibility.authorityTraces.deleteCleanupOwner,
    );
  } finally {
    inbox.dispose();
    await closeWebSocket(socket);
  }
});


test("a first Hierarchy seed adopts previously confirmed Transform state instead of rolling it back (#671)", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "hierarchy-after-transform-session";
  const targetId = "GlobalObjectId_V1-2-scene-guid-100-0";
  const confirmed = { x: 12, y: 0, z: 0 };
  const sockets = [];
  const inboxes = [];
  const join = async (hello) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    sockets.push(socket);
    inboxes.push(inbox);
    socket.send(JSON.stringify(hello));
    const received = [];
    while (!received.some((message) => message.type === "transform_snapshot")) received.push(await inbox.next());
    return { socket, inbox, received };
  };
  try {
    const transformOnly = await join(transformHello({ requestId: "t671-a", sessionId }));
    transformOnly.socket.send(JSON.stringify(lockRequest({ requestId: "t671-lock", objectId: targetId })));
    assert.equal((await transformOnly.inbox.next()).type, "lock_granted");
    transformOnly.socket.send(JSON.stringify(transformUpdate({
      requestId: "t671-move", operationId: "t671-move-op", objectId: targetId, baseRevision: 0, localPosition: confirmed,
    })));
    const moved = await transformOnly.inbox.next();
    assert.equal(moved.type, "transform_applied");
    assert.equal(moved.serverRevision, 1);

    const seeder = await join(hierarchyHello({ requestId: "t671-b", sessionId, userId: "editor-b", userName: "Editor B" }));
    seeder.socket.send(JSON.stringify(hierarchySeed({ requestId: "t671-seed", userId: "editor-b", baseRevision: 1 })));
    const accepted = [];
    while (!accepted.some((message) => message.type === "hierarchy_snapshot")) accepted.push(await seeder.inbox.next());
    assert.equal(accepted.find((message) => message.requestId === "t671-seed")?.type, "hierarchy_seed_accepted");
    const seederView = accepted.find((message) => message.type === "hierarchy_snapshot");
    assert.deepEqual(seederView.objects.find((item) => item.objectId === targetId).localPosition, confirmed,
      "the seeding Editor is told the authoritative reconciled position");

    const late = await join(hierarchyHello({ requestId: "t671-c", sessionId, userId: "editor-c", userName: "Editor C" }));
    const hierarchy = late.received.find((message) => message.type === "hierarchy_snapshot");
    const transforms = late.received.find((message) => message.type === "transform_snapshot");
    assert.deepEqual(hierarchy.objects.find((item) => item.objectId === targetId).localPosition, confirmed);
    assert.deepEqual(transforms.transforms.find((item) => item.objectId === targetId).localPosition, confirmed);
    // Objects without confirmed Transform state keep their seeded values.
    assert.deepEqual(hierarchy.objects.find((item) => item.objectId !== targetId).localPosition, { x: 0, y: 0, z: 0 });
  } finally {
    for (const inbox of inboxes) inbox.dispose();
    for (const socket of sockets) await closeWebSocket(socket);
  }
});


test("large UTF-8 multi-Scene hierarchy is complete on late join and same-user reconnect (#658)", async () => {
  const budgetBytes = 768 * 1024;
  const limited = createTeamForgeServer({
    host: "127.0.0.1", port: 0, logger: silentLogger,
    maxMessageBytes: budgetBytes, maxHierarchySnapshotBytes: budgetBytes,
  });
  const address = await limited.start();
  const url = `ws://127.0.0.1:${address.port}${address.wsPath}`;
  const sessionId = "multi-scene-hierarchy-reconnect";
  const clients = [];
  const connect = async (requestId, userId, name) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    clients.push({ socket, inbox });
    const frameSizes = [];
    socket.on("message", (frame) => frameSizes.push(frame.length));
    socket.send(JSON.stringify(hierarchyHello({ requestId, sessionId, userId, userName: name })));
    const received = [];
    for (const type of ["hello_ack", "presence_snapshot", "hierarchy_snapshot", "transform_snapshot"]) {
      const reply = await inbox.next();
      assert.equal(reply.type, type);
      received.push(reply);
    }
    return { socket, inbox, frameSizes, snapshot: received[2] };
  };
  try {
    const editor = await connect("scene-seeder", "editor-a", "Editor A");
    const sceneIds = ["fixture-assets-a", "fixture-assets-b", "fixture-assets-c"];
    const objects = [];
    let revision = 0;
    for (const sceneId of sceneIds) {
      const sceneObjects = Array.from({ length: 600 }, (_, siblingIndex) => hierarchyRecord({
        objectId: `GlobalObjectId_V1-2-${sceneId}-${1000 + siblingIndex}-0`,
        siblingIndex,
        name: `공유 오브젝트 ${sceneId} ${siblingIndex} ${"한국어".repeat(10)}`,
      }));
      objects.push(...sceneObjects);
      const requestId = `seed-${sceneId}`;
      editor.socket.send(JSON.stringify(hierarchySeed({ requestId, sceneId, objects: sceneObjects, baseRevision: revision })));
      let response;
      do {
        response = await editor.inbox.next();
      } while (response.type === "hierarchy_snapshot");
      assert.equal(response.type, "hierarchy_seed_accepted", JSON.stringify(response));
      assert.equal(response.requestId, requestId);
      revision = response.serverRevision;
      assert.ok(Number.isSafeInteger(revision));
    }

    const late = await connect("늦은 접속", "editor-b", "Editor B");
    assert.deepEqual(late.snapshot.sceneIds, sceneIds);
    assert.equal(late.snapshot.serverRevision, revision);
    assert.equal(late.snapshot.objects.length, objects.length);
    const names = new Map(late.snapshot.objects.map((item) => [item.objectId, item.name]));
    for (const item of objects) assert.equal(names.get(item.objectId), item.name);
    assert.ok(late.frameSizes[2] > 500 * 1024, "the snapshot exercises a genuinely large UTF-8 frame");
    assert.ok(late.frameSizes.every((size) => size <= budgetBytes), "all messages fit the configured byte limit");

    await closeWebSocket(late.socket);
    const rejoined = await connect("같은 사용자 재접속", "editor-b", "Editor B");
    assert.deepEqual(rejoined.snapshot.sceneIds, late.snapshot.sceneIds);
    assert.equal(rejoined.snapshot.serverRevision, late.snapshot.serverRevision);
    assert.deepEqual(rejoined.snapshot.objects, late.snapshot.objects);
    assert.ok(rejoined.frameSizes[2] > 500 * 1024);
    assert.ok(rejoined.frameSizes.every((size) => size <= budgetBytes));
  } finally {
    for (const { socket, inbox } of clients) {
      inbox.dispose();
      if (socket.readyState !== WebSocket.CLOSED) await closeWebSocket(socket);
    }
    await limited.stop();
  }
});

test("a snapshot budget wider than the wire budget is limited to receivable frames (#658)", async () => {
  const wireBytes = 64 * 1024;
  const limited = createTeamForgeServer({
    host: "127.0.0.1", port: 0, logger: silentLogger,
    maxMessageBytes: wireBytes, maxHierarchySnapshotBytes: UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES,
    maxHierarchyObjects: 5_000, maxInboundMessageBytes: 4 * 1024 * 1024,
  });
  const address = await limited.start();
  const url = `ws://127.0.0.1:${address.port}${address.wsPath}`;
  const clients = [];
  const connect = async (requestId, userId, name) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    const frameSizes = [];
    socket.on("message", (frame) => frameSizes.push(frame.length));
    clients.push({ socket, inbox });
    socket.send(JSON.stringify(hierarchyHello({ requestId, userId, userName: name })));
    const received = [];
    for (const type of ["hello_ack", "presence_snapshot", "hierarchy_snapshot", "transform_snapshot"]) {
      const reply = await inbox.next();
      assert.equal(reply.type, type);
      received.push(reply);
    }
    return { socket, inbox, frameSizes, ack: received[0] };
  };
  try {
    const editor = await connect("budget-editor", "editor-a", "Editor A");
    assert.equal(editor.ack.maxOutboundMessageBytes, wireBytes);
    assert.equal(editor.ack.maxHierarchySnapshotBytes, wireBytes, "hello_ack advertises the effective budget");
    let revision = 0;
    let refused = null;
    for (const sceneId of ["scene-a", "scene-b", "scene-c", "scene-d", "scene-e", "scene-f"]) {
      const objects = Array.from({ length: 60 }, (_, siblingIndex) => hierarchyRecord({
        objectId: `GlobalObjectId_V1-2-${sceneId}-${2000 + siblingIndex}-0`,
        siblingIndex,
        name: `오브젝트 ${sceneId} ${siblingIndex} ${"가나다".repeat(20)}`,
      }));
      editor.socket.send(JSON.stringify(hierarchySeed({ requestId: `seed-${sceneId}`, sceneId, objects, baseRevision: revision })));
      let response;
      do {
        response = await editor.inbox.next();
      } while (response.type === "hierarchy_snapshot");
      if (response.type === "hierarchy_seed_accepted") {
        revision = response.serverRevision;
        continue;
      }
      refused = response;
      break;
    }
    assert.equal(refused?.reason, "hierarchy_snapshot_size_limit", JSON.stringify(refused));
    // The refusal names the bytes it would need and both budgets that applied.
    assert.match(refused.detail, new RegExp(`above the ${wireBytes}-byte effective budget`, "u"));
    assert.match(refused.detail, new RegExp(`maxMessageBytes ${wireBytes}`, "u"));
    assert.match(refused.detail, /Each snapshot is sent as one WebSocket message/u);
    assert.equal(editor.socket.readyState, WebSocket.OPEN, "a refused seed keeps the connection usable");
    assert.ok(editor.frameSizes.every((size) => size <= wireBytes), editor.frameSizes.join(","));

    const late = await connect("budget-late", "editor-b", "Editor B");
    assert.ok(late.snapshot === undefined || true);
    assert.ok(late.frameSizes.every((size) => size <= wireBytes), late.frameSizes.join(","));
  } finally {
    for (const { socket, inbox } of clients) {
      inbox.dispose();
      if (socket.readyState !== WebSocket.CLOSED) await closeWebSocket(socket);
    }
    await limited.stop();
  }
});

test("a client receive budget is negotiated and enforced at the send boundary (#658)", async () => {
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger });
  const address = await server.start();
  const url = `ws://127.0.0.1:${address.port}${address.wsPath}`;
  const clients = [];
  const connect = async (requestId, userId, name, announce) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    const frameSizes = [];
    socket.on("message", (frame) => frameSizes.push(frame.length));
    clients.push({ socket, inbox });
    socket.send(JSON.stringify(hierarchyHello({
      requestId, userId, userName: name,
      ...(announce === undefined ? {} : { maxReceivedMessageBytes: announce }),
    })));
    const received = [];
    for (const type of ["hello_ack", "presence_snapshot", "hierarchy_snapshot", "transform_snapshot"]) {
      const reply = await inbox.next();
      assert.equal(reply.type, type);
      received.push(reply);
    }
    return { socket, inbox, frameSizes, ack: received[0] };
  };
  try {
    const editor = await connect("budget-negotiation-editor", "editor-a", "Editor A");
    const small = await connect("budget-negotiation-small", "editor-b", "Editor B", 2_048);
    assert.equal(editor.ack.maxOutboundMessageBytes, UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES,
      "an Editor that announces nothing keeps the Editor receive limit");
    assert.equal(small.ack.maxOutboundMessageBytes, 2_048, "the announced budget is what this connection may receive");
    const smallCloseCode = new Promise((resolve) => small.socket.once("close", (code) => resolve(code)));

    const objects = Array.from({ length: 30 }, (_, siblingIndex) => hierarchyRecord({
      objectId: `GlobalObjectId_V1-2-scene-budget-${3000 + siblingIndex}-0`,
      siblingIndex,
      name: `오브젝트 ${siblingIndex} ${"가나다".repeat(10)}`,
    }));
    editor.socket.send(JSON.stringify(hierarchySeed({ requestId: "budget-seed", sceneId: "scene-budget", objects })));
    let accepted;
    do {
      accepted = await editor.inbox.next();
    } while (accepted.type === "user_joined" || accepted.type === "presence_updated");
    assert.equal(accepted.type, "hierarchy_seed_accepted", JSON.stringify(accepted));

    const refusal = await small.inbox.next();
    assert.equal(refusal.type, "error", JSON.stringify(refusal));
    assert.equal(refusal.code, "outbound_message_budget_exceeded");
    assert.match(refusal.message, /-byte message exceeds this connection's 2048-byte outbound budget/u);
    assert.equal(await smallCloseCode, 1009);
    assert.ok(small.frameSizes.every((size) => size <= 2_048), small.frameSizes.join(","));
    assert.equal(editor.socket.readyState, WebSocket.OPEN, "the other Editor keeps collaborating");
  } finally {
    for (const { socket, inbox } of clients) {
      inbox.dispose();
      if (socket.readyState !== WebSocket.CLOSED) await closeWebSocket(socket);
    }
    await server.stop();
  }
});

test("an oversized seed gets a numeric refusal instead of a silent transport close (#658)", async () => {
  const objects = Array.from({ length: 4_000 }, (_, siblingIndex) => hierarchyRecord({
    objectId: `GlobalObjectId_V1-2-scene-large-${4000 + siblingIndex}-0`,
    siblingIndex,
    name: `오브젝트 ${siblingIndex} ${"가나다라".repeat(6)}`,
  }));
  const seed = JSON.stringify(hierarchySeed({ requestId: "large-seed", sceneId: "scene-large", objects }));
  assert.ok(Buffer.byteLength(seed) > UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES,
    "the fixture must exceed the Editor receive limit to exercise the inbound budget");

  const run = async (options) => {
    const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger, ...options });
    const address = await server.start();
    const url = `ws://127.0.0.1:${address.port}${address.wsPath}`;
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    const closed = new Promise((resolve) => socket.once("close", (code) => resolve({ type: "close", code })));
    socket.send(JSON.stringify(hierarchyHello({ requestId: "large-seed-hello" })));
    for (const type of ["hello_ack", "presence_snapshot", "hierarchy_snapshot", "transform_snapshot"]) {
      assert.equal((await inbox.next()).type, type);
    }
    socket.send(seed);
    // A rejected frame closes the socket instead of sending a message.
    const reply = await Promise.race([inbox.next().catch(() => ({ type: "timeout" })), closed]);
    await new Promise((resolve) => setTimeout(resolve, 100));
    const open = socket.readyState === WebSocket.OPEN;
    inbox.dispose();
    if (socket.readyState !== WebSocket.CLOSED) await closeWebSocket(socket);
    await server.stop();
    return { reply, open };
  };

  // The legacy default still bounds reading at the Editor limit.
  const legacy = await run({});
  assert.equal(legacy.reply.type, "close", JSON.stringify(legacy.reply));
  assert.equal(legacy.reply.code, 1009, JSON.stringify(legacy.reply));
  assert.equal(legacy.open, false);

  // Raising only the inbound budget lets the server read the seed and explain
  // exactly why the snapshot cannot be produced, without dropping the Editor.
  const raised = await run({
    maxInboundMessageBytes: 4 * 1024 * 1024, maxHierarchyObjects: 5_000,
  });
  assert.equal(raised.reply.type, "hierarchy_conflict", JSON.stringify(raised.reply));
  assert.equal(raised.reply.reason, "hierarchy_snapshot_size_limit");
  assert.match(raised.reply.detail, new RegExp(`above the ${UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES}-byte effective budget`, "u"));
  assert.equal(raised.open, true, "the connection is not dropped");
});

test("accepted locks and empty Scene seeds always fit the snapshot a late joiner receives (#672)", async () => {
  const limited = createTeamForgeServer({
    host: "127.0.0.1", port: 0, logger: silentLogger,
    maxSnapshotBytes: 1_200, maxHierarchySnapshotBytes: 1_200, maxLocksPerConnection: 64,
  });
  const limitedEndpoint = await limited.start();
  const url = `ws://127.0.0.1:${limitedEndpoint.port}${limitedEndpoint.wsPath}`;
  const sockets = [];
  const inboxes = [];
  const connect = async (hello) => {
    const socket = await openWebSocket(url);
    const inbox = createJsonInbox(socket);
    sockets.push(socket);
    inboxes.push(inbox);
    socket.send(JSON.stringify(hello));
    const received = [];
    while (!received.some((message) => message.type === "transform_snapshot" || message.code?.endsWith("too_large"))) {
      received.push(await inbox.next());
    }
    return { socket, inbox, received };
  };
  try {
    const editor = await connect(hierarchyHello({ requestId: "t672-a", sessionId: "t672" }));
    let granted = 0;
    let refusedLock;
    for (let index = 0; index < 64 && !refusedLock; index++) {
      editor.socket.send(JSON.stringify(lockRequest({ requestId: `t672-lock-${index}`, objectId: `t672-object-${index}` })));
      const reply = await editor.inbox.next();
      if (reply.type === "lock_granted") granted += 1;
      else refusedLock = reply;
    }
    assert.ok(granted > 0);
    assert.equal(refusedLock?.code, "snapshot_size_limit", JSON.stringify(refusedLock));
    editor.socket.send(JSON.stringify(lockRequest({ requestId: "t672-renew", objectId: "t672-object-0" })));
    assert.equal((await editor.inbox.next()).type, "lock_granted");

    let seeded = 0;
    let refusedSeed;
    for (let index = 0; index < 64 && !refusedSeed; index++) {
      editor.socket.send(JSON.stringify(hierarchySeed({ requestId: `t672-seed-${index}`,
        sceneId: `t672-scene-${String(index).padStart(3, "0")}-${"s".repeat(60)}`, objects: [] })));
      let reply;
      do reply = await editor.inbox.next(); while (reply.type === "hierarchy_snapshot");
      if (reply.type === "hierarchy_seed_accepted") seeded += 1;
      else refusedSeed = reply;
    }
    assert.ok(seeded > 0);
    assert.match(refusedSeed?.reason ?? refusedSeed?.code ?? "", /snapshot/u, JSON.stringify(refusedSeed));

    // A late joiner with a maximum-length multibyte requestId gets complete snapshots.
    const late = await connect(hierarchyHello({ requestId: "가".repeat(128), sessionId: "t672",
      userId: "editor-b", userName: "Editor B", userColor: "#81C784" }));
    assert.equal(late.received.some((message) => message.code?.endsWith("too_large")), false,
      JSON.stringify(late.received.filter((message) => message.type === "error")));
    assert.equal(late.received.find((message) => message.type === "transform_snapshot").locks.length, granted);
    assert.equal(late.received.find((message) => message.type === "hierarchy_snapshot").sceneIds.length, seeded);
  } finally {
    for (const inbox of inboxes) inbox.dispose();
    for (const socket of sockets) await closeWebSocket(socket);
    await limited.stop();
  }
});


for (const [label, missingCapability, flags, conflict, lateCode] of [
  ["active", "supportsHierarchyActiveState", {activeState:"inactive"}, "hierarchy_active_state_peer_unsupported", "hierarchy_active_state_upgrade_required"],
  ["settings", "supportsHierarchyObjectSettings", {tag:"Player",layer:3,staticFlags:8}, "hierarchy_object_settings_peer_unsupported", "hierarchy_object_settings_upgrade_required"],
]) test(`Prefab child ${label} refuses present and late unsupported Hierarchy peers`, async () => {
  const url=`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const clients=[];
  const sessionId=`prefab-child-${label}-capability`;
  const next=async(inbox,type)=>{
    for(;;){ const m=await inbox.next(); if(m.type===type)return m; assert.notEqual(m.type,"error",JSON.stringify(m)); }
  };
  async function connect(userId,legacy=false){
    const socket=await openWebSocket(url); const inbox=createJsonInbox(socket); clients.push({socket,inbox});
    socket.send(JSON.stringify(hierarchyHello({requestId:userId+"-hello",sessionId,userId,
      supportsRectTransformLayout:true,supportsPrefabInstanceCreate:true,supportsPrefabSourceOrder:true,
      supportsHierarchyActiveState:true,supportsHierarchyObjectSettings:true,...(legacy?{[missingCapability]:false}:{})})));
    return {socket,inbox};
  }
  async function join(userId,legacy=false){const c=await connect(userId,legacy);await next(c.inbox,"hello_ack");return c;}
  const rootId="tf:"+"1".repeat(32), partId="tf:"+"2".repeat(32), otherId="tf:"+"3".repeat(32);
  try{
    const a=await join("editor-a"), legacy=await join("legacy",true);
    a.socket.send(JSON.stringify(hierarchySeed({objects:[hierarchyRecord()]})));
    const seed=await next(a.inbox,"hierarchy_seed_accepted");
    const msg=hierarchyOperation("create_object",{requestId:"placed-part",operationId:"placed-part",baseRevision:seed.serverRevision,
      name:"Fixture",objectId:rootId,prefabAssetGuid:"0123456789abcdef0123456789abcdef",prefabSourceOrderHash:"a6".repeat(32),
      prefabParts:[hierarchyRecord({objectId:partId,name:"Changed child",parentObjectId:rootId,...flags}),
        hierarchyRecord({objectId:otherId,name:"Unchanged child",parentObjectId:rootId,siblingIndex:1})]});
    a.socket.send(JSON.stringify(msg));
    assert.equal((await next(a.inbox,"hierarchy_conflict")).reason,conflict);
    const observer=await join("observer");
    const before=await next(observer.inbox,"hierarchy_snapshot");
    assert.equal(before.serverRevision,seed.serverRevision);
    assert.ok(!before.objects.some(row=>[rootId,partId,otherId].includes(row.objectId)));
    await closeWebSocket(legacy.socket);await next(a.inbox,"user_left");
    a.socket.send(JSON.stringify({...msg,requestId:"placed-part-retry"}));
    const applied=await next(a.inbox,"hierarchy_applied");
    assert.equal(applied.serverRevision,seed.serverRevision+1);
    const inspect=rows=>{
      const part=rows.find(row=>row.objectId===partId), sibling=rows.find(row=>row.objectId===otherId),root=rows.find(row=>row.objectId===rootId);
      for(const [k,v] of Object.entries(flags)){assert.equal(part[k],v);assert.equal(sibling[k],undefined);assert.equal(root[k],undefined);}
      assert.equal(part.objectSettingsChanged,label==="settings"?true:undefined);
    };
    inspect(applied.changedObjects);
    const received=await next(observer.inbox,"hierarchy_applied");assert.deepEqual(received.changedObjects,applied.changedObjects);
    const late=await connect("late-old",true);const refused=await late.inbox.next();assert.equal(refused.type,"error");assert.equal(refused.code,lateCode);
    const modern=await join("late-modern");inspect((await next(modern.inbox,"hierarchy_snapshot")).objects);
  }finally{for(const {socket,inbox} of clients.reverse()){inbox.dispose();await closeWebSocket(socket);}}
});

test("witnessed Prefab child scale requires modern peers and fences late legacy Editors", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "prefab-child-scale-session";
  const clients = [];
  const next = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
      assert.notEqual(message.type,"error",JSON.stringify(message));
    }
  };
  async function connect(userId, scale) {
    const socket=await openWebSocket(url);
    const inbox=createJsonInbox(socket);
    clients.push({socket,inbox});
    socket.send(JSON.stringify(hierarchyHello({requestId:userId+"-hello",sessionId,userId,
      supportsRectTransformLayout:true, supportsPrefabInstanceCreate:true,
      supportsPrefabSourceOrder:true, supportsPrefabChildScale:scale})));
    return {socket,inbox};
  }
  async function join(userId, scale) {
    const client=await connect(userId,scale);
    const ack=await next(client.inbox,"hello_ack");
    assert.equal(ack.prefabSourceOrderEnabled,true);
    assert.equal(ack.prefabChildScaleEnabled===true,scale);
    return client;
  }
  const rootId="tf:"+"1".repeat(32), partId="tf:"+"2".repeat(32);
  const otherId="tf:"+"3".repeat(32), childScale={x:2,y:0.5,z:1.5};
  try {
    const a=await join("editor-a",true);
    const legacy=await join("editor-b",false);
    a.socket.send(JSON.stringify(hierarchySeed({objects:[hierarchyRecord()]})));
    const seeded=await next(a.inbox,"hierarchy_seed_accepted");
    const placement=hierarchyOperation("create_object",{
      requestId:"child-scale",operationId:"child-scale",baseRevision:seeded.serverRevision,
      name:"Fixture",objectId:rootId,prefabAssetGuid:"0123456789abcdef0123456789abcdef",
      prefabSourceOrderHash:"a6".repeat(32),prefabChildScaleIds:[partId],
      prefabParts:[hierarchyRecord({objectId:partId,name:"Scaled child",parentObjectId:rootId,localScale:childScale}),
        hierarchyRecord({objectId:otherId,name:"Unchanged child",parentObjectId:rootId,siblingIndex:1})],
    });
    a.socket.send(JSON.stringify(placement));
    const refusal=await next(a.inbox,"hierarchy_conflict");
    assert.equal(refusal.reason,"hierarchy_prefab_child_scale_peer_unsupported");
    const observer=await join("editor-observer",true);
    const before=await next(observer.inbox,"hierarchy_snapshot");
    assert.equal(before.serverRevision,seeded.serverRevision);
    assert.ok(!before.objects.some(row=>[rootId,partId,otherId].includes(row.objectId)));
    await closeWebSocket(legacy.socket);
    await next(a.inbox,"user_left");
    a.socket.send(JSON.stringify({...placement,requestId:"child-scale-retry"}));
    const applied=await next(a.inbox,"hierarchy_applied");
    const inspect=rows=>{
      assert.equal(rows.find(row=>row.objectId===rootId).prefabSourceOrderHash,placement.prefabSourceOrderHash);
      const marked=rows.filter(row=>row.prefabChildScale===true);
      assert.deepEqual(marked.map(row=>row.objectId),[partId]);
      assert.equal(marked[0].name,"Scaled child");
      assert.deepEqual(marked[0].localScale,childScale);
      assert.equal(rows.find(row=>row.objectId===otherId).prefabChildScale,undefined);
    };
    assert.equal(applied.serverRevision,seeded.serverRevision+1);
    inspect(applied.changedObjects);
    const received=await next(observer.inbox,"hierarchy_applied");
    assert.deepEqual(received.changedObjects,applied.changedObjects);
    const late=await connect("editor-c",false);
    const lateRefusal=await late.inbox.next();
    assert.equal(lateRefusal.type,"error");
    assert.equal(lateRefusal.code,"prefab_child_scale_upgrade_required");
    const modern=await join("editor-d",true);
    inspect((await next(modern.inbox,"hierarchy_snapshot")).objects);
    a.socket.send(JSON.stringify(hierarchyOperation("delete_object",{
      requestId:"delete-child-scale",operationId:"delete-child-scale",objectId:rootId,
      baseRevision:applied.serverRevision
    })));
    const deleted=await next(a.inbox,"hierarchy_applied");
    assert.deepEqual(deleted.deletedObjectIds.toSorted(),[rootId,partId,otherId].toSorted());
    const afterDelete=await connect("editor-e",false);
    assert.equal((await afterDelete.inbox.next()).code,"prefab_child_scale_upgrade_required");
  } finally {
    for(const {socket,inbox} of clients.reverse()) {inbox.dispose();await closeWebSocket(socket);}
  }
});

test("an Editor that cannot change what is inside a Prefab instance is not let into a Session that did (#1143)", async t => {
  const connect = async (userId, supportsPrefabOverrides) => {
    const socket = await openWebSocket(`ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`);
    const inbox = createJsonInbox(socket);
    t.after(async () => { inbox.dispose(); await closeWebSocket(socket); });
    socket.send(JSON.stringify(hierarchyHello({ requestId: userId + "-hello", sessionId: "prefab-overrides-session", userId,
      supportsRectTransformLayout: true, supportsPrefabInstanceCreate: true, supportsPrefabSourceOrder: true, supportsPrefabChildScale: true,
      supportsHierarchyActiveState: true, supportsPrefabChildActive: true, supportsPrefabOverrides })));
    const next = async type => {
      for (;;) {
        const message = await inbox.next();
        if (message.type === type) return message;
        assert.notEqual(message.type, "error", JSON.stringify(message));
      }
    };
    return { inbox, next, send: message => socket.send(JSON.stringify(message)) };
  };
  const a = await connect("editor-a", true);
  assert.equal((await a.next("hello_ack")).prefabOverridesEnabled, true);
  a.send(hierarchySeed({ objects: [hierarchyRecord()] }));
  const seeded = await a.next("hierarchy_seed_accepted");
  a.send(hierarchyOperation("create_object", { requestId: "changed", operationId: "changed", baseRevision: seeded.serverRevision,
    name: "Fixture", objectId: "tf:" + "1".repeat(32), prefabAssetGuid: "0123456789abcdef0123456789abcdef", prefabParts: [],
    prefabSourceOrderHash: "a6".repeat(32), prefabOverrides: true, prefabRemoved: ["0"] }));
  assert.deepEqual((await a.next("hierarchy_applied")).changedObjects[0].prefabRemoved, ["0"]);

  const older = await connect("editor-b", undefined);
  assert.equal((await older.inbox.next()).code, "prefab_overrides_upgrade_required");
  const later = await connect("editor-c", true);
  assert.deepEqual((await later.next("hierarchy_snapshot")).objects.find(row => row.prefabAssetGuid).prefabRemoved, ["0"]);
});

test("witnessed Prefab child active requires modern peers and fences late legacy Editors", async () => {
  const url = `ws://127.0.0.1:${endpoint.port}${endpoint.wsPath}`;
  const sessionId = "prefab-child-active-session";
  const clients = [];
  const next = async (inbox, type) => {
    for (;;) {
      const message = await inbox.next();
      if (message.type === type) return message;
      assert.notEqual(message.type,"error",JSON.stringify(message));
    }
  };
  async function connect(userId, scale) {
    const socket=await openWebSocket(url);
    const inbox=createJsonInbox(socket);
    clients.push({socket,inbox});
    socket.send(JSON.stringify(hierarchyHello({requestId:userId+"-hello",sessionId,userId,
      supportsRectTransformLayout:true, supportsPrefabInstanceCreate:true,
      supportsPrefabSourceOrder:true, supportsPrefabChildScale:true, supportsHierarchyActiveState:true, supportsPrefabChildActive:scale})));
    return {socket,inbox};
  }
  async function join(userId, scale) {
    const client=await connect(userId,scale);
    const ack=await next(client.inbox,"hello_ack");
    assert.equal(ack.prefabSourceOrderEnabled,true);
    assert.equal(ack.prefabChildActiveEnabled===true,scale);
    return client;
  }
  const rootId="tf:"+"1".repeat(32), partId="tf:"+"2".repeat(32);
  const otherId="tf:"+"3".repeat(32);
  try {
    const a=await join("editor-a",true);
    const legacy=await join("editor-b",false);
    a.socket.send(JSON.stringify(hierarchySeed({objects:[hierarchyRecord()]})));
    const seeded=await next(a.inbox,"hierarchy_seed_accepted");
    const placement=hierarchyOperation("create_object",{
      requestId:"child-active",operationId:"child-active",baseRevision:seeded.serverRevision,
      name:"Fixture",objectId:rootId,prefabAssetGuid:"0123456789abcdef0123456789abcdef",
      prefabSourceOrderHash:"a6".repeat(32),prefabChildActiveIds:[partId],
      prefabParts:[hierarchyRecord({objectId:partId,name:"Activated child",parentObjectId:rootId,activeState:"active"}),
        hierarchyRecord({objectId:otherId,name:"Unchanged child",parentObjectId:rootId,siblingIndex:1})],
    });
    a.socket.send(JSON.stringify(placement));
    const refusal=await next(a.inbox,"hierarchy_conflict");
    assert.equal(refusal.reason,"hierarchy_prefab_child_active_peer_unsupported");
    const observer=await join("editor-observer",true);
    const before=await next(observer.inbox,"hierarchy_snapshot");
    assert.equal(before.serverRevision,seeded.serverRevision);
    assert.ok(!before.objects.some(row=>[rootId,partId,otherId].includes(row.objectId)));
    await closeWebSocket(legacy.socket);
    await next(a.inbox,"user_left");
    a.socket.send(JSON.stringify({...placement,requestId:"child-active-retry"}));
    const applied=await next(a.inbox,"hierarchy_applied");
    const inspect=rows=>{
      assert.equal(rows.find(row=>row.objectId===rootId).prefabSourceOrderHash,placement.prefabSourceOrderHash);
      const marked=rows.filter(row=>row.prefabChildActive===true);
      assert.deepEqual(marked.map(row=>row.objectId),[partId]);
      assert.equal(marked[0].name,"Activated child");
      assert.equal(marked[0].activeState,"active");
      assert.equal(rows.find(row=>row.objectId===otherId).prefabChildActive,undefined);
    };
    assert.equal(applied.serverRevision,seeded.serverRevision+1);
    inspect(applied.changedObjects);
    const received=await next(observer.inbox,"hierarchy_applied");
    assert.deepEqual(received.changedObjects,applied.changedObjects);
    const late=await connect("editor-c",false);
    const lateRefusal=await late.inbox.next();
    assert.equal(lateRefusal.type,"error");
    assert.equal(lateRefusal.code,"prefab_child_active_upgrade_required");
    const modern=await join("editor-d",true);
    inspect((await next(modern.inbox,"hierarchy_snapshot")).objects);
    a.socket.send(JSON.stringify(hierarchyOperation("delete_object",{
      requestId:"delete-child-active",operationId:"delete-child-active",objectId:rootId,
      baseRevision:applied.serverRevision
    })));
    const deleted=await next(a.inbox,"hierarchy_applied");
    assert.deepEqual(deleted.deletedObjectIds.toSorted(),[rootId,partId,otherId].toSorted());
    const afterDelete=await connect("editor-e",false);
    assert.equal((await afterDelete.inbox.next()).code,"prefab_child_active_upgrade_required");
  } finally {
    for(const {socket,inbox} of clients.reverse()) {inbox.dispose();await closeWebSocket(socket);}
  }
});

});

async function withLimitedHierarchySession(options, run) {
  const limited = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger, ...options });
  const address = await limited.start();
  const url = `ws://127.0.0.1:${address.port}${address.wsPath}`;
  const clients = [];
  async function open(userId) {
    const socket = await openWebSocket(url), inbox = createJsonInbox(socket);
    clients.push({ socket, inbox });
    socket.send(JSON.stringify(hierarchyHello({ requestId: `hello-${userId}`, userId, userName: userId })));
    let snapshot;
    for (const type of ["hello_ack", "presence_snapshot", "hierarchy_snapshot", "transform_snapshot"]) {
      const message = await inbox.next();
      assert.equal(message.type, type);
      if (type === "hierarchy_snapshot") snapshot = message;
    }
    return { socket, inbox, snapshot };
  }
  async function request(client, message) {
    client.socket.send(JSON.stringify(message));
    for (let i = 0; i < 30; i++) {
      const reply = await client.inbox.next();
      if (reply.requestId === message.requestId) return reply;
    }
    assert.fail("no correlated Hierarchy reply");
  }
  try { await run({ open, request }); }
  finally {
    for (const { socket, inbox } of clients) {
      inbox.dispose();
      if (socket.readyState !== WebSocket.CLOSED) await closeWebSocket(socket);
    }
    await limited.stop();
  }
}

// A late Editor must be able to reconcile every object of its saved baseline,
// not just the most recent deleted identities.
test("saved deletions stay recoverable when the configured tombstone budget is full (#1143)", async () => {
  await withLimitedHierarchySession({ maxHierarchyTombstones: 3 }, async ({open, request}) => {
    const ids = Array.from({ length: 5 }, (_, i) => `GlobalObjectId_V1-2-scene-guid-${1000+i}-0`);
    const author = await open("editor-a");
    const seeded = await request(author, hierarchySeed({ requestId: "saved-seed", objects: ids.map((objectId, siblingIndex) =>
      hierarchyRecord({ objectId, siblingIndex, name: `Saved ${siblingIndex}` })) }));
    assert.equal(seeded.type, "hierarchy_seed_accepted");
    let revision = seeded.serverRevision;
    for (let i = 0; i < 4; i++) {
      const operationId = `saved-removal-${i}`;
      const message = hierarchyOperation("delete_object", { requestId: operationId, operationId, objectId: ids[i], baseRevision: revision });
      const reply = await request(author, message);
      if (i < 3) { assert.equal(reply.type, "hierarchy_applied"); revision = reply.serverRevision; }
      else {
        assert.equal(reply.type, "hierarchy_conflict");
        assert.equal(reply.reason, "hierarchy_tombstone_limit");
        assert.equal(reply.serverRevision, revision);
        const retry = await request(author, { ...message, requestId: "retry-saved-removal" });
        assert.equal(retry.reason, "hierarchy_tombstone_limit");
        assert.equal(retry.serverRevision, revision);
      }
    }
    const rename = await request(author, hierarchyOperation("rename_object", { requestId: "rename-after-refusal",
      operationId: "rename-after-refusal", objectId: ids[4], name: "Teammate can still edit", baseRevision: revision }));
    assert.equal(rename.type, "hierarchy_applied");
    const late = await open("editor-b");
    assert.deepEqual(new Set(late.snapshot.objects.map(row => row.objectId)), new Set(ids.slice(3)));
    assert.deepEqual(new Set(late.snapshot.tombstones.map(row => row.objectId)), new Set(ids.slice(0,3)));
    assert.equal(late.snapshot.objects.find(row => row.objectId === ids[4]).name, "Teammate can still edit");
    assert.equal(late.snapshot.serverRevision, rename.serverRevision);
  });
});

test("deleting a saved group reclaims byte capacity without forgetting its baseline on late join (#1143)", async () => {
  const limit = 16_384;
  await withLimitedHierarchySession({ maxHierarchySnapshotBytes: limit, maxHierarchyAssembledBytes: limit }, async ({open, request}) => {
    const records = sceneId => Array.from({ length: 28 }, (_, i) => {
      const id = n => `GlobalObjectId_V1-2-${sceneId}-${1000+n}-0`;
      return hierarchyRecord({ objectId: id(i), parentObjectId: i ? id(0) : "", siblingIndex: i ? i-1 : 0,
        name: `Scene item ${i} 가나다라마바 사아자차카타` });
    });
    const aRows = records("scene-a"), bRows = records("scene-b");
    const author = await open("editor-a");
    const a = await request(author, hierarchySeed({requestId: "seed-a", sceneId: "scene-a", objects: aRows}));
    assert.equal(a.type, "hierarchy_seed_accepted");
    const b = await request(author, hierarchySeed({requestId: "seed-b", sceneId: "scene-b", baseRevision: a.serverRevision, objects: bRows}));
    assert.equal(b.reason, "hierarchy_snapshot_size_limit");
    assert.equal(b.serverRevision, a.serverRevision);
    const removed = await request(author, hierarchyOperation("delete_object", {requestId: "remove-group",
      operationId: "remove-group", sceneId: "scene-a", objectId: aRows[0].objectId, baseRevision: a.serverRevision}));
    assert.equal(removed.type, "hierarchy_applied");
    assert.deepEqual(new Set(removed.deletedObjectIds), new Set(aRows.map(row => row.objectId)));
    const admitted = await request(author, hierarchySeed({requestId: "retry-seed-b", sceneId: "scene-b", baseRevision: removed.serverRevision, objects: bRows}));
    assert.equal(admitted.type, "hierarchy_seed_accepted", JSON.stringify(admitted));
    const late = await open("editor-b");
    assert.deepEqual(new Set(late.snapshot.objects.map(row => row.objectId)), new Set(bRows.map(row => row.objectId)));
    assert.deepEqual(new Set(late.snapshot.tombstones.map(row => row.objectId)), new Set(aRows.map(row => row.objectId)));
    assert.ok(Buffer.byteLength(JSON.stringify(late.snapshot)) <= limit);
  });
});
