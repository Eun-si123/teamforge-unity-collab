import { timingSafeEqual } from "node:crypto";
import process from "node:process";
import { configFromEnv } from "./config.mjs";
import { DurableSessionStoreError } from "./durable-session-store.mjs";
import { createTeamForgeServer } from "./teamforge-server.mjs";

const CHANNEL = "teamforge-lifecycle-v1";
const instanceId = String(process.env.TEAMFORGE_LIFECYCLE_INSTANCE_ID ?? "");
const token = String(process.env.TEAMFORGE_LIFECYCLE_TOKEN ?? "");

function safeEqual(left, right) {
  const leftBytes = Buffer.from(String(left), "utf8");
  const rightBytes = Buffer.from(String(right), "utf8");
  return leftBytes.length === rightBytes.length && timingSafeEqual(leftBytes, rightBytes);
}

function send(type, payload = {}) {
  if (!process.send || !process.connected) return;
  process.send({ channel: CHANNEL, type, kind: "coordinator", instanceId, ...payload }, () => {});
}

if (!instanceId || token.length < 32 || typeof process.send !== "function") {
  throw new Error("Coordinator lifecycle child requires an authenticated IPC parent.");
}

const config = configFromEnv(process.env);
const server = createTeamForgeServer({
  ...config, lifecycleInstanceId: instanceId, logger: console,
  ownedProjectId: process.env.TEAMFORGE_LIFECYCLE_OWNED_PROJECT_ID ?? "",
  generationDescriptorHash: process.env.TEAMFORGE_LIFECYCLE_GENERATION_DESCRIPTOR_HASH ?? "",
  resumeOwnedStore: process.env.TEAMFORGE_LIFECYCLE_RESUME_OWNED_STORE === "1",
  ownedLegacyStore: process.env.TEAMFORGE_LIFECYCLE_OWNED_LEGACY === "1",
});
let endpoint = null;
let stoppingPromise = null;

async function stop(reason, requestId = "") {
  if (stoppingPromise) return stoppingPromise;
  stoppingPromise = (async () => {
    await server.stop();
    send("stopped", { reason, requestId, graceful: true });
    process.exitCode ??= 0;
    if (process.connected) process.disconnect();
  })().catch((error) => {
    send("failure", { requestId, code: error.code ?? "coordinator_stop_failed" });
    process.exitCode = 1;
    if (process.connected) process.disconnect();
  });
  return stoppingPromise;
}

process.on("message", (message) => {
  if (!message || message.channel !== CHANNEL || message.instanceId !== instanceId ||
      !safeEqual(message.token, token)) {
    return;
  }
  if (message.type === "status") {
    send("status", { requestId: message.requestId ?? "", endpoint, stopping: Boolean(stoppingPromise) });
  } else if (message.type === "stop") {
    void stop("ipc", message.requestId ?? "");
  }
});
process.once("disconnect", () => void stop("parent_disconnect"));
process.once("SIGINT", () => void stop("SIGINT"));
process.once("SIGTERM", () => void stop("SIGTERM"));

try {
  endpoint = await server.start();
  if (!stoppingPromise) send("ready", { endpoint });
} catch (error) {
  // An authenticated stop/disconnect during startup owns the final IPC and
  // exit status. Its expected startup cancellation is not a separate failure.
  if (!stoppingPromise) {
    const sqlite = error instanceof DurableSessionStoreError && error.code === "STORAGE_ERROR"
      && error.cause?.code === "ERR_SQLITE_ERROR" ? error.cause.errcode : undefined;
    const busy = Number.isInteger(sqlite) && ((sqlite & 255) === 5 || (sqlite & 255) === 6);
    if (busy && process.connected) {
      // Wait for the bounded, static reason to reach the parent before closing IPC.
      await new Promise(resolve => process.send({
        channel: CHANNEL, type: "failure", kind: "coordinator", instanceId, code: "durable_store_busy",
      }, () => resolve()));
    } else {
      send("failure", { code: error.code ?? "coordinator_start_failed" });
    }
    process.exitCode = 1;
    if (process.connected) process.disconnect();
  }
}
