import assert from "node:assert/strict";
import { once } from "node:events";
import { test } from "node:test";
import { WebSocket } from "ws";
import { DEFAULTS } from "../src/config.mjs";
import { createSessionAuthority, makeSessionKey } from "../src/session-authority.mjs";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";
import { LEGACY_SERVER_CONNECTION_DEFAULTS } from "../src/policy-profile.mjs";
import {
  REALTIME_BATCH_ITEMS_PER_RATE_UNIT,
  realtimeBatchError,
  realtimeBatchItemLimit,
  realtimeBatchRateWeight,
} from "../src/realtime-batch.mjs";

// A multi-object selection locks, moves and releases every selected object in
// one Editor tick. Sent one frame each, a selection of a few dozen objects
// closed the connection for its message rate. A negotiated realtime batch
// carries the messages of one tick in one frame, and the server handles each
// item exactly as if it had arrived alone (#1143).

const silentLogger = { info() {}, warn() {}, error() {} };
const objectId = index => `GlobalObjectId_V1-2-scene-guid-${1_000 + index}-0`;

async function withServer(options, run) {
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: silentLogger, ...options });
  const address = await server.start();
  try {
    await run(`ws://127.0.0.1:${address.port}${address.wsPath}`);
  } finally {
    await server.stop();
  }
}

async function connect(url, { userId = "editor-a", sessionId = "batch", batch = true, transform = true, hierarchy = false } = {}) {
  const socket = new WebSocket(url);
  await once(socket, "open");
  const received = [];
  const waiters = [];
  socket.on("message", data => {
    received.push(JSON.parse(data.toString("utf8")));
    for (const waiter of waiters.splice(0)) waiter();
  });
  const closed = new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("Timed out waiting for the connection to close.")), 5_000);
    timer.unref();
    socket.once("close", (code, reason) => { clearTimeout(timer); resolve({ code, reason: reason.toString() }); });
  });
  closed.catch(() => {});
  // Resolves with the first not yet taken message that matches.
  let taken = 0;
  const next = (predicate = () => true) => new Promise((resolve, reject) => {
    const timer = setTimeout(() => reject(new Error("Timed out waiting for a message.")), 5_000);
    const look = () => {
      for (let index = taken; index < received.length; index += 1) {
        if (!predicate(received[index])) continue;
        const [message] = received.splice(index, 1);
        clearTimeout(timer);
        resolve(message);
        return;
      }
      waiters.push(look);
    };
    look();
  });
  const send = message => socket.send(JSON.stringify(message));
  send({
    type: "hello", protocolVersion: 1, requestId: `hello-${userId}`, userName: userId, projectId: "batch-project",
    sessionId, userId, userColor: "#64B5F6", supportsPresence: true,
    ...(transform ? { supportsTransformSync: true } : {}),
    ...(hierarchy ? { supportsHierarchySync: true, supportsHierarchyActiveState: true } : {}),
    ...(batch === null ? {} : { supportsRealtimeBatch: batch }),
  });
  const ack = await next(message => message.type === "hello_ack" || message.type === "error");
  return { socket, send, next, ack, closed, received };
}

const lock = (index, overrides = {}) => ({
  type: "lock_request", protocolVersion: 1, requestId: `lock-${index}`, userId: "editor-a",
  sceneId: "scene-guid", objectId: objectId(index), ...overrides,
});
const release = (index, overrides = {}) => ({
  type: "lock_release", protocolVersion: 1, requestId: `release-${index}`, userId: "editor-a",
  sceneId: "scene-guid", objectId: objectId(index), ...overrides,
});
const move = (index, baseRevision, overrides = {}) => ({
  type: "transform_update", protocolVersion: 1, requestId: `move-${index}`, operationId: `op-${index}-${baseRevision}`,
  userId: "editor-a", sceneId: "scene-guid", objectId: objectId(index), baseRevision,
  localPosition: { x: index, y: 1, z: 2 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 },
  ...overrides,
});
const batch = (messages, requestId = "batch") => ({ type: "realtime_batch", protocolVersion: 1, requestId, messages });
const forRequest = requestId => message => message.requestId === requestId;

test("hello_ack advertises realtime batches and the lock budget only when asked", async () => {
  await withServer({}, async url => {
    const asked = await connect(url);
    assert.equal(asked.ack.type, "hello_ack");
    assert.equal(asked.ack.realtimeBatchEnabled, true);
    assert.equal(asked.ack.maxLocksPerConnection, LEGACY_SERVER_CONNECTION_DEFAULTS.maxLocksPerConnection);
    assert.equal(asked.ack.maxRealtimeBatchItems, 2 * LEGACY_SERVER_CONNECTION_DEFAULTS.maxLocksPerConnection);
    assert.equal(asked.ack.realtimeBatchItemsPerRateUnit, REALTIME_BATCH_ITEMS_PER_RATE_UNIT);
    assert.equal(asked.ack.rateLimitPerSecond, LEGACY_SERVER_CONNECTION_DEFAULTS.rateLimitPerSecond);
    asked.socket.close();

    const legacy = await connect(url, { userId: "editor-b", batch: null });
    assert.equal(legacy.ack.type, "hello_ack");
    for (const field of ["realtimeBatchEnabled", "maxRealtimeBatchItems", "maxLocksPerConnection",
      "realtimeBatchItemsPerRateUnit", "rateLimitPerSecond"])
      assert.equal(Object.hasOwn(legacy.ack, field), false, field);
    legacy.socket.close();

    // Like message parts, the flag is ignored where it cannot apply.
    const presenceOnly = await connect(url, { userId: "editor-c", transform: false });
    assert.equal(presenceOnly.ack.type, "hello_ack");
    assert.equal(Object.hasOwn(presenceOnly.ack, "realtimeBatchEnabled"), false);
    presenceOnly.send(batch([lock(0, { userId: "editor-c" })]));
    assert.equal((await presenceOnly.next(message => message.type === "error")).code, "realtime_batch_not_negotiated");
    presenceOnly.socket.close();
  });
});

test("one frame locks, moves and releases many selected objects, with every reply as if sent alone", async () => {
  await withServer({}, async url => {
    const editor = await connect(url);
    const count = 48;
    const indexes = Array.from({ length: count }, (_, index) => index);

    editor.send(batch(indexes.map(index => lock(index)), "lock-all"));
    for (const index of indexes) {
      const granted = await editor.next(forRequest(`lock-${index}`));
      assert.equal(granted.type, "lock_granted");
      assert.equal(granted.lockState.objectId, objectId(index));
    }

    editor.send(batch(indexes.map(index => move(index, index)), "move-all"));
    for (const index of indexes) {
      const applied = await editor.next(forRequest(`move-${index}`));
      assert.equal(applied.type, "transform_applied");
      assert.equal(applied.serverRevision, index + 1, "items commit in the order given");
    }

    // A deselect sends a final pose and a release for every object: twice
    // the selection, in one frame, well inside the connection's rate.
    editor.send(batch(indexes.flatMap(index => [
      move(index, count + index, { requestId: `final-${index}` }),
      release(index),
    ]), "finish-all"));
    for (const index of indexes) {
      assert.equal((await editor.next(forRequest(`final-${index}`))).type, "transform_applied");
      const released = await editor.next(forRequest(`release-${index}`));
      assert.equal(released.type, "lock_released");
      assert.equal(released.reason, "client_release");
    }
    assert.equal(editor.socket.readyState, WebSocket.OPEN);
    editor.socket.close();
  });
});

test("the same selection sent one frame per message would close the connection", async () => {
  // This is the failure a batch avoids: 2 x 48 frames in one second.
  await withServer({}, async url => {
    const editor = await connect(url, { batch: null });
    for (let index = 0; index < 48; index += 1) {
      editor.send(lock(index));
      editor.send(release(index));
    }
    const closed = await editor.closed;
    assert.equal(closed.code, 1008);
    assert.equal(closed.reason, "rate_limited");
  });
});

test("an item that fails its own checks is answered alone and the rest still apply", async () => {
  await withServer({}, async url => {
    const owner = await connect(url, { userId: "editor-b" });
    owner.send(lock(1, { userId: "editor-b", requestId: "held" }));
    assert.equal((await owner.next(forRequest("held"))).type, "lock_granted");

    const editor = await connect(url);
    editor.send(batch([
      lock(0),
      lock(1),
      lock(2, { userId: "someone-else" }),
      move(3, 0),
      lock(4),
    ]));
    assert.equal((await editor.next(forRequest("lock-0"))).type, "lock_granted");
    const denied = await editor.next(forRequest("lock-1"));
    assert.equal(denied.type, "lock_denied");
    assert.equal(denied.reason, "locked_by_other_user");
    assert.equal((await editor.next(forRequest("lock-2"))).code, "lock_identity_mismatch");
    assert.equal((await editor.next(forRequest("move-3"))).code, "lock_required");
    assert.equal((await editor.next(forRequest("lock-4"))).type, "lock_granted");
    owner.socket.close();
    editor.socket.close();
  });
});

test("a malformed batch is refused as a whole before any item is handled", async () => {
  await withServer({}, async url => {
    const editor = await connect(url);
    const limit = editor.ack.maxRealtimeBatchItems;
    const cases = [
      [batch([lock(0), { type: "hello", protocolVersion: 1, requestId: "nested" }], "wrong-type"), /cannot be sent in a realtime batch/u],
      [batch([lock(0), batch([lock(1)], "inner")], "nested"), /cannot be sent in a realtime batch/u],
      [batch([lock(0), { type: "lock_request", protocolVersion: 2 }], "bad-version"), /messages\[1\]: Unsupported protocol version/u],
      [batch([lock(0), "lock"], "not-object"), /messages\[1\]: Message must be a JSON object/u],
      [batch([], "empty"), /array of 1 to/u],
      [batch(Array.from({ length: limit + 1 }, (_, index) => lock(index)), "too-many"), /array of 1 to/u],
      [{ ...batch([lock(0)]), messages: { 0: lock(0) }, requestId: "not-array" }, /array of 1 to/u],
      [{ ...batch([lock(0)]), requestId: 7 }, /requestId/u],
    ];
    for (const [message, reason] of cases) {
      editor.send(message);
      const refused = await editor.next(item => item.type === "error");
      assert.equal(refused.code, "invalid_realtime_batch", JSON.stringify(refused));
      assert.match(refused.message, reason);
    }
    // No valid first item took effect: the same object is still free.
    editor.send(lock(0, { requestId: "after" }));
    assert.equal((await editor.next(forRequest("after"))).type, "lock_granted");
    assert.equal(editor.received.some(message => message.requestId === "lock-0"), false);
    editor.socket.close();
  });
});

test("a connection that did not negotiate batches is told so and nothing applies", async () => {
  await withServer({}, async url => {
    const editor = await connect(url, { batch: null });
    editor.send(batch([lock(0)]));
    const refused = await editor.next(message => message.type === "error");
    assert.equal(refused.code, "realtime_batch_not_negotiated");
    assert.equal(refused.requestId, "batch");
    editor.send(lock(0, { requestId: "after" }));
    assert.equal((await editor.next(forRequest("after"))).type, "lock_granted");
    editor.socket.close();
  });
});

const sceneId = "0123456789abcdef0123456789abcdef";
const madeId = index => `tf:${index.toString(16).padStart(32, "0")}`;
const pose = { localPosition: { x: 0, y: 0, z: 0 }, localRotation: { x: 0, y: 0, z: 0, w: 1 }, localScale: { x: 1, y: 1, z: 1 } };
const create = (index, baseRevision, parentObjectId = "", siblingIndex = 0, overrides = {}) => ({
  type: "hierarchy_operation", protocolVersion: 1, requestId: `create-${index}`, operationId: `created-${index}`, userId: "editor-a",
  kind: "create_object", sceneId, objectId: madeId(index), baseRevision, name: `Made ${index}`, parentObjectId, siblingIndex, ...pose, ...overrides,
});

test("one frame makes all the objects of a paste, each shared and answered as if sent alone (#1143)", async () => {
  await withServer({}, async url => {
    const editor = await connect(url, { hierarchy: true });
    assert.equal(editor.ack.realtimeBatchHierarchy, true);
    const saved = "GlobalObjectId_V1-2-0123456789abcdef0123456789abcdef-1-0";
    editor.send({ type: "hierarchy_seed", protocolVersion: 1, requestId: "seed", userId: "editor-a", sceneId, baseRevision: 0,
      objects: [{ objectId: saved, name: "Saved", parentObjectId: "", siblingIndex: 0, ...pose }] });
    const base = (await editor.next(message => message.type === "hierarchy_seed_accepted")).serverRevision;
    const teammate = await connect(url, { userId: "editor-b", hierarchy: true });
    await teammate.next(message => message.type === "hierarchy_snapshot");

    // A tree and its neighbour, parents first, all made at the same revision.
    editor.send(batch([create(1, base, "", 1), create(2, base, madeId(1)), create(3, base, madeId(1), 1), create(4, base, madeId(3)), create(5, base, "", 2)]));
    for (const side of [editor, teammate])
      for (let index = 1; index <= 5; index += 1) {
        const applied = await side.next(message => message.type === "hierarchy_applied");
        assert.equal(applied.operationId, `created-${index}`);
        assert.equal(applied.serverRevision, base + index);
      }

    // What a teammate did among them meanwhile is still news to the sender. What does not depend on it goes on.
    teammate.send({ ...create(9, base + 5, madeId(1), 0), userId: "editor-b" });
    await editor.next(message => message.operationId === "created-9");
    editor.send(batch([create(10, base + 5, saved), create(11, base + 5, madeId(1), 2), create(12, base + 5, madeId(11)), create(13, base + 5, saved, 1)]));
    const answers = [];
    for (let index = 0; index < 4; index += 1)
      answers.push(await editor.next(message => message.type === "hierarchy_applied" || message.type === "hierarchy_conflict"));
    assert.deepEqual(answers.map(message => message.operationId), ["created-10", "created-11", "created-12", "created-13"]);
    assert.deepEqual(answers.map(message => message.reason ?? "applied"), ["applied", "stale_revision", "stale_revision", "applied"]);

    // What someone changes on many objects at once comes together too. Only the one that a teammate changed is refused.
    teammate.send({ ...create(1, base + 8), kind: "rename_object", name: "Theirs", requestId: "their-name", operationId: "their-name", userId: "editor-b" });
    await editor.next(message => message.operationId === "their-name");
    const edit = (index, kind, fields) => ({ ...create(index, base + 8), requestId: `${kind}-${index}`, operationId: `${kind}-${index}`, kind, ...fields });
    editor.send(batch([edit(1, "rename_object", { name: "Mine" }), edit(2, "rename_object", { name: "Mine 2" }),
      edit(4, "set_active_state", { activeState: "inactive" }), edit(5, "set_active_state", { activeState: "inactive" })]));
    const edits = [];
    for (let index = 0; index < 4; index += 1)
      edits.push(await editor.next(message => message.type === "hierarchy_applied" || message.type === "hierarchy_conflict"));
    assert.deepEqual(edits.map(message => message.reason ?? "applied"), ["stale_revision", "applied", "applied", "applied"]);

    // A teammate has just selected the parent of a whole tree. All of it can be sent again, also when nothing else changed.
    const now = base + 12;
    teammate.send(lock(0, { requestId: "their-lock", userId: "editor-b", sceneId, objectId: saved }));
    await teammate.next(forRequest("their-lock"));
    editor.send(batch([create(30, now, saved), create(31, now, madeId(30)), create(32, now, madeId(31)), create(33, now, "", 3)]));
    // And one paste can take more than one frame.
    editor.send(batch([create(34, now, madeId(30), 1), create(35, now, madeId(33)), create(36, now, "", 4)], "second"));
    const reasons = [];
    for (let index = 0; index < 7; index += 1)
      reasons.push((await editor.next(message => message.type === "hierarchy_applied" || message.type === "hierarchy_conflict")).reason ?? "applied");
    assert.deepEqual(reasons, ["parent_locked_by_other_user", "stale_revision", "stale_revision", "applied", "stale_revision", "applied", "applied"]);

    // What changes a list in another way, and what a Collider belongs to, comes alone.
    editor.send(batch([create(20, base + 8), { ...create(5, base + 8), kind: "reorder_sibling" }], "mixed"));
    assert.equal((await editor.next(forRequest("mixed"))).code, "invalid_realtime_batch");
    editor.send(batch([create(20, base + 8), create(22, base + 8, "", 0, { primitiveTemplate: "unity-cube-v1" })], "shape"));
    assert.equal((await editor.next(forRequest("shape"))).code, "invalid_realtime_batch");
    editor.socket.close();
    teammate.socket.close();
  });
});

test("one frame moves several objects out of one list into another (#1143)", async () => {
  await withServer({}, async url => {
    const editor = await connect(url, { hierarchy: true });
    editor.send({ type: "hierarchy_seed", protocolVersion: 1, requestId: "seed", userId: "editor-a", sceneId, baseRevision: 0, objects: [] });
    let seen = (await editor.next(message => message.type === "hierarchy_seed_accepted")).serverRevision;
    const teammate = await connect(url, { userId: "editor-b", hierarchy: true });
    await teammate.next(message => message.type === "hierarchy_snapshot");
    const reasons = async count => {
      const all = [];
      for (let index = 0; index < count; index += 1) {
        const answer = await editor.next(message => message.type === "hierarchy_applied" || message.type === "hierarchy_conflict");
        seen = Math.max(seen, answer.serverRevision);
        all.push(answer.reason ?? "applied");
      }
      return all;
    };
    editor.send(batch([1, 2, 3, 4, 5].map(index => create(index, seen, "", index - 1))));
    await reasons(5);

    let sent = 0;
    const move = (index, siblingIndex, parentObjectId, baseRevision = seen) => ({ ...create(index, baseRevision, parentObjectId, siblingIndex),
      kind: "reparent_object", requestId: `moved-${sent}`, operationId: `moved-${sent++}` });
    // Each gives the ones behind it in the old list another place.
    editor.send(batch([move(2, 0, madeId(1)), move(3, 1, madeId(1)), move(5, 2, madeId(1))]));
    assert.deepEqual(await reasons(3), ["applied", "applied", "applied"]);

    // A teammate has another one there now, which is news to all of them. What is behind the first is refused too.
    teammate.send({ ...move(4, 0, madeId(1)), userId: "editor-b" });
    const before = seen;
    await reasons(1);
    editor.send(batch([move(2, 0, "", before), move(3, 1, "", before)]));
    assert.deepEqual(await reasons(2), ["stale_revision", "stale_revision"]);
    editor.send(batch([move(2, 0, ""), move(3, 1, "")]));
    assert.deepEqual(await reasons(2), ["applied", "applied"]);

    // A place that only its own move changed does not hide a name that a teammate gave it. Two cannot be in each other.
    teammate.send({ ...create(1, seen), kind: "rename_object", name: "Theirs", requestId: "name", operationId: "name", userId: "editor-b" });
    const known = seen;
    await reasons(1);
    editor.send(batch([move(3, 0, madeId(5), known), { ...create(1, known), kind: "rename_object", name: "Mine", requestId: "mine", operationId: "mine" }, move(5, 0, madeId(3), known)]));
    assert.deepEqual(await reasons(3), ["applied", "stale_revision", "stale_revision"]);
    editor.socket.close();
    teammate.socket.close();
  });
});

test("what was put in a part of a Prefab instance can be sent again with the instance (#1143)", () => {
  const authority = createSessionAuthority({ ...DEFAULTS });
  const join = (connectionId, userId) => {
    const connection = { connectionId, userId, userName: userId, userColor: "#336699", projectId: "project", sessionId: "session",
      sessionKey: makeSessionKey("project", "session"), supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true,
      supportsPrefabInstanceCreate: true, supportsPrefabSourceOrder: true };
    authority.dispatch({ type: "register_presence", connection, requestId: "hello", nowUnixMs: 1000 });
    return connection;
  };
  const [editor, teammate] = [join("a", "editor-a"), join("b", "editor-b")];
  const shelf = "GlobalObjectId_V1-2-0123456789abcdef0123456789abcdef-1-0";
  authority.dispatch({ type: "hierarchy_seed", connection: editor, nowUnixMs: 2000, message: { requestId: "seed", userId: "editor-a", sceneId, baseRevision: 0,
    objects: [{ objectId: shelf, name: "Shelf", parentObjectId: "", siblingIndex: 0, ...pose }] } });
  authority.dispatch({ type: "lock_request", connection: teammate, nowUnixMs: 2500,
    message: { type: "lock_request", requestId: "lock", userId: "editor-b", sceneId, objectId: shelf } });
  const sent = { revisions: new Set(), refused: new Map() };
  const base = authority.sessions.get(editor.sessionKey).revision;
  const answerOf = message => authority.dispatch({ type: "hierarchy_operation", connection: editor, batch: sent, nowUnixMs: 3000, message }).effects.at(-1).message;
  assert.equal(answerOf(create(1, base, shelf, 0, { prefabAssetGuid: "0123456789abcdef0123456789abcdef",
    prefabParts: [{ objectId: madeId(2), name: "Body", parentObjectId: madeId(1), siblingIndex: 0, ...pose }] })).reason, "parent_locked_by_other_user");
  assert.equal(answerOf(create(3, base, madeId(2))).reason, "stale_revision");
});

test("batched items still count toward the message rate", async () => {
  await withServer({ rateLimitPerSecond: 20 }, async url => {
    const editor = await connect(url);
    const limit = editor.ack.maxRealtimeBatchItems;
    assert.equal(realtimeBatchRateWeight(limit), limit / REALTIME_BATCH_ITEMS_PER_RATE_UNIT);
    // Each full batch costs 16 units: the second one passes 20.
    for (let round = 0; round < 2; round += 1) {
      editor.send(batch(Array.from({ length: limit }, (_, index) =>
        release(index, { requestId: `release-${round}-${index}` })), `round-${round}`));
    }
    const closed = await editor.closed;
    assert.equal(closed.code, 1008);
    assert.equal(closed.reason, "rate_limited");
    assert.ok(editor.received.some(message => message.code === "rate_limited"));
  });
});

test("batch limits follow the per-connection lock budget", () => {
  assert.equal(realtimeBatchItemLimit({ maxLocksPerConnection: 1 }), 16);
  assert.equal(realtimeBatchItemLimit({ maxLocksPerConnection: 8 }), 16);
  assert.equal(realtimeBatchItemLimit({ maxLocksPerConnection: 64 }), 128);
  assert.equal(realtimeBatchItemLimit({ maxLocksPerConnection: 128 }), 256);
  assert.equal(realtimeBatchRateWeight(1), 1);
  assert.equal(realtimeBatchRateWeight(16), 1);
  assert.equal(realtimeBatchRateWeight(17), 2);
  assert.equal(realtimeBatchError(batch([lock(0)]), 16), null);
});

test("many siblings deleted together go in a few frames, and what a teammate made in one keeps that one (#1143)", async () => {
  await withServer({}, async url => {
    const editor = await connect(url, { hierarchy: true });
    editor.send({ type: "hierarchy_seed", protocolVersion: 1, requestId: "seed", userId: "editor-a", sceneId, baseRevision: 0, objects: [] });
    let seen = (await editor.next(message => message.type === "hierarchy_seed_accepted")).serverRevision;
    const answers = async count => {
      const all = [];
      for (let index = 0; index < count; index += 1) {
        const answer = await editor.next(message => message.type === "hierarchy_applied" || message.type === "hierarchy_conflict");
        seen = Math.max(seen, answer.serverRevision);
        all.push(answer.reason ?? "applied");
      }
      return all;
    };
    const numbers = Array.from({ length: 96 }, (_, index) => index + 1);
    for (let index = 0; index < 96; index += 32) {
      editor.send(batch(numbers.slice(index, index + 32).map(number => create(number, seen, "", number - 1)), `make-${index}`));
      assert.deepEqual(new Set(await answers(32)), new Set(["applied"]));
    }
    const remove = (number, baseRevision) => {
      const { objectId } = create(number, baseRevision);
      return { type: "hierarchy_operation", protocolVersion: 1, requestId: `delete-${number}`, operationId: `delete-${number}`,
        userId: "editor-a", kind: "delete_object", sceneId, objectId, baseRevision };
    };
    for (let index = 0; index < 64; index += 32) {
      editor.send(batch(numbers.slice(index, index + 32).map(number => remove(number, seen)), `delete-${index}`));
      assert.deepEqual(new Set(await answers(32)), new Set(["applied"]));
    }

    const teammate = await connect(url, { userId: "editor-b", hierarchy: true });
    await teammate.next(message => message.type === "hierarchy_snapshot");
    const before = seen;
    teammate.send({ ...create(200, seen, create(70, 0).objectId), userId: "editor-b" });
    await answers(1);
    editor.send(batch([68, 70, 72].map(number => remove(number, before)), "late"));
    assert.deepEqual(await answers(3), ["applied", "stale_revision", "applied"]);
    editor.socket.close();
    teammate.socket.close();
  });
});
