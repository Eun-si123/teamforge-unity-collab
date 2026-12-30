export const PROFILE_NAME = "LegacyPhase4Compatible";

export class ConnectionPolicy {
  constructor(values) {
    Object.assign(this, values);
    Object.freeze(this);
  }
}

export class TeamForgeProfile {
  constructor({ connectionPolicy }) {
    this.name = PROFILE_NAME;
    this.connectionPolicy = connectionPolicy;
    Object.freeze(this);
  }
}

// Mirrors ClientWebSocketTransport.MaximumReceivedMessageBytes in the Unity
// package: the largest single WebSocket message a Unity Editor accepts. Any
// server budget for a message sent to Editors must not exceed it (#658).
export const UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES = 1_048_576;

// Server budgets that bound a single outbound message an Editor receives.
export const EDITOR_OUTBOUND_MESSAGE_BUDGETS = Object.freeze([
  "maxMessageBytes", "maxHierarchySnapshotBytes", "maxSnapshotBytes",
]);

// Snapshot budgets and maxMessageBytes bound the same single WebSocket frame,
// so a snapshot message is only receivable when it fits both (#658).
export const SNAPSHOT_MESSAGE_BUDGETS = Object.freeze([
  "maxHierarchySnapshotBytes", "maxSnapshotBytes",
]);

// The largest single client-to-server message the server reads. A Unity Editor
// can send far more than it can receive (one large Scene seed of a multi-Scene
// project), so the inbound budget is kept separate from the Editor receive
// budget instead of forcing one knob to serve both directions (#658).
export const MAX_INBOUND_MESSAGE_BYTES = 16 * 1024 * 1024;

// The largest Hierarchy snapshot or seed an Editor that negotiated message
// parts can send or receive as consecutive frames (#1143). The same assembled
// budget bounds the late-join Transform snapshot sent in parts. Older Editors
// keep the single-message budget, so a Session only grows past it while every
// Editor in it that receives that snapshot can take parts.
export const MAX_HIERARCHY_ASSEMBLED_BYTES = 16 * 1024 * 1024;

// The budget of one late-join snapshot in one Session: the assembled budget
// when every Editor there that receives it (`receives`) negotiated message
// parts, otherwise the single-message budget `budgetName`. With no `session`,
// the largest budget any Session may hold (used when restoring stored state).
function partsAwareSnapshotBudget(config, session, budgetName, receives) {
  const single = effectiveSnapshotBudget(config, budgetName);
  const assembled = config?.maxHierarchyAssembledBytes;
  if (!Number.isSafeInteger(assembled) || assembled <= single) return single;
  for (const member of session?.members?.values?.() ?? [])
    if (member[receives] && !member.supportsMessageParts) return single;
  return assembled;
}

export function hierarchySnapshotBudget(config, session) {
  return partsAwareSnapshotBudget(config, session, "maxHierarchySnapshotBytes", "supportsHierarchySync");
}

// The confirmed Transforms and locks a late Editor receives (#1143).
export function transformSnapshotBudget(config, session) {
  return partsAwareSnapshotBudget(config, session, "maxSnapshotBytes", "supportsTransformSync");
}

// A client may announce the receive budget it can actually handle in its Hello
// (maxReceivedMessageBytes). Connections that do not announce one are bounded
// by the Unity Editor limit, which is what every current Editor honours.
export function clientReceiveBudget(announced) {
  if (announced === undefined || announced === null) return UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES;
  return announced;
}

// Legacy configs predate maxInboundMessageBytes and used maxMessageBytes for
// both directions; keep that meaning until an operator sets it explicitly.
export function inboundMessageBudget(config) {
  if (Number.isSafeInteger(config?.maxInboundMessageBytes)) return config.maxInboundMessageBytes;
  if (Number.isSafeInteger(config?.maxMessageBytes)) return config.maxMessageBytes;
  return UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES;
}

// The effective budget for one outbound snapshot message. Both the snapshot's
// own budget and the wire message budget apply to the same serialized frame, so
// the smaller one wins and no admitted snapshot can exceed what it can be sent
// as (#658). A config that omits either value is bounded by the one present.
// The serialized frame's envelope, UTF-8 bytes and requestId escapes are
// already part of that measurement; see exceedsSnapshotAdmission().
export function effectiveSnapshotBudget(config, budgetName) {
  const own = Number.isSafeInteger(config?.[budgetName]) ? config[budgetName] : Number.MAX_SAFE_INTEGER;
  const wire = Number.isSafeInteger(config?.maxMessageBytes) ? config.maxMessageBytes : Number.MAX_SAFE_INTEGER;
  return Math.min(own, wire);
}

// One sentence a refusal can carry: how large the operation needs to be, which
// budget applied, and the one client limit neither may exceed (#658).
export function snapshotBudgetRefusal(label, requiredBytes, config, budgetName) {
  const budget = effectiveSnapshotBudget(config, budgetName);
  const own = config?.[budgetName];
  const wire = config?.maxMessageBytes;
  const limited = Number.isSafeInteger(own) && Number.isSafeInteger(wire) && own > wire
    ? ` (${budgetName} ${own} is limited by maxMessageBytes ${wire})` : "";
  return `${label} would need a ${requiredBytes}-byte snapshot message, above the ${budget}-byte effective budget${limited}. ` +
    "Each snapshot is sent as one WebSocket message and Unity Editors receive at most " +
    `${UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES} bytes.`;
}

// The parts-aware counterpart of snapshotBudgetRefusal(): says which budget
// applied to this Session and, when an older Editor holds it to one message,
// that updating that Editor lifts it (#1143).
function partsAwareBudgetRefusal(label, requiredBytes, config, session, kind) {
  const { budgetName, budget, noun, remedy } = kind === "transform"
    ? { budgetName: "maxSnapshotBytes", budget: transformSnapshotBudget, noun: "Transform snapshot",
        remedy: "An Editor in this Session cannot receive moved objects in parts; update TeamForge there to keep sharing moves in a larger Scene." }
    : { budgetName: "maxHierarchySnapshotBytes", budget: hierarchySnapshotBudget, noun: "Hierarchy snapshot",
        remedy: "An Editor in this Session cannot receive the Hierarchy in parts; update TeamForge there to share a larger Scene." };
  const applied = budget(config, session);
  const single = effectiveSnapshotBudget(config, budgetName);
  if (applied > single)
    return `${label} would need a ${requiredBytes}-byte ${noun}, above this Session's ${applied}-byte ` +
      "limit (maxHierarchyAssembledBytes).";
  const refusal = snapshotBudgetRefusal(label, requiredBytes, config, budgetName);
  return budget(config) > single ? `${refusal} ${remedy}` : refusal;
}

export function hierarchyBudgetRefusal(label, requiredBytes, config, session) {
  return partsAwareBudgetRefusal(label, requiredBytes, config, session, "hierarchy");
}

export function transformBudgetRefusal(label, requiredBytes, config, session) {
  return partsAwareBudgetRefusal(label, requiredBytes, config, session, "transform");
}

export function assertEditorReceivableBudgets(config) {
  for (const name of EDITOR_OUTBOUND_MESSAGE_BUDGETS) {
    if (config[name] > UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES) {
      throw new Error(`${name} (${config[name]}) exceeds the ${UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES}-byte message ` +
        "limit Unity Editors can receive; Editors could never load such a snapshot.");
    }
  }
  const inbound = config.maxInboundMessageBytes;
  const assembled = config.maxHierarchyAssembledBytes;
  if (assembled !== undefined &&
      (!Number.isSafeInteger(assembled) || assembled < 16_384 || assembled > MAX_HIERARCHY_ASSEMBLED_BYTES)) {
    throw new Error(`maxHierarchyAssembledBytes (${assembled}) must be an integer between 16384 and ` +
      `${MAX_HIERARCHY_ASSEMBLED_BYTES} bytes.`);
  }
  if (inbound !== undefined &&
      (!Number.isSafeInteger(inbound) || inbound < 1_024 || inbound > MAX_INBOUND_MESSAGE_BYTES)) {
    throw new Error(`maxInboundMessageBytes (${inbound}) must be an integer between 1024 and ` +
      `${MAX_INBOUND_MESSAGE_BYTES} bytes.`);
  }
}

// Configurations whose snapshot budget is wider than the wire message budget
// still run, but the smaller value is what actually applies. Say so at startup
// instead of failing later with a snapshot the server cannot send (#658).
export function budgetAlignmentWarnings(config) {
  const warnings = [];
  for (const name of SNAPSHOT_MESSAGE_BUDGETS) {
    const own = config?.[name];
    const wire = config?.maxMessageBytes;
    if (Number.isSafeInteger(own) && Number.isSafeInteger(wire) && own > wire) {
      warnings.push(`${name} (${own}) is above maxMessageBytes (${wire}); the effective limit is ` +
        `${effectiveSnapshotBudget(config, name)} bytes because each snapshot is one WebSocket message. ` +
        "Lower the snapshot budget or raise TEAMFORGE_MAX_MESSAGE_BYTES up to the " +
        `${UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES}-byte Unity Editor receive limit.`);
    }
  }
  return warnings;
}

export const LEGACY_SERVER_CONNECTION_DEFAULTS = Object.freeze({
  host: "127.0.0.1",
  port: 5080,
  wsPath: "/ws",
  healthPath: "/health",
  maxMessageBytes: 1_048_576,
  maxInboundMessageBytes: 1_048_576,
  maxConnections: 32,
  rateLimitPerSecond: 60,
  lockLeaseMilliseconds: 15_000,
  maxRecentOperations: 4_096,
  // One confirmed Transform row per object moved in the Session. The count
  // matches maxHierarchyObjects; snapshot bytes bound the late-join
  // transform_snapshot: maxSnapshotBytes for older Editors, the assembled
  // budget when every Editor takes parts. At 512, the 513th different object
  // anyone moved in a long Session was refused (#1143).
  maxRetainedTransforms: 16_384,
  // Hierarchy objects and tombstones are bounded by snapshot bytes as well;
  // these counts only stop a Session from growing without limit. It holds all
  // Scenes that are shared, and one level of a game can have ten thousand. A Scene of a
  // few thousand GameObjects fits once Editors exchange snapshots in parts
  // (#1143); older Editors stay within the single-message budget.
  maxHierarchyObjects: 16_384,
  maxHierarchyTombstones: 16_384,
  maxHierarchySnapshotBytes: 1_048_576,
  // 16,384 objects take about 8 MiB before anyone changed a Component on them.
  maxHierarchyAssembledBytes: MAX_HIERARCHY_ASSEMBLED_BYTES,
  maxHierarchyDepth: 256,
  maxHierarchyNameLength: 128,
  // One Editor's multi-object selection: a lock per selected object. A
  // whole cycle of 128 (lock, move, then a final pose and a release each)
  // costs 33 of the 60 rate units in one second; above it the Editor refuses
  // to share the move at all (#1143). The Session budget leaves room for
  // four such selections at once.
  maxLocksPerConnection: 128,
  maxLocksPerSession: 512,
  maxSnapshotBytes: 921_600,
  maxBufferedBytes: 1_048_576,
  helloTimeoutMilliseconds: 10_000,
  heartbeatIntervalMilliseconds: 15_000,
  heartbeatTimeoutMilliseconds: 45_000,
  maxProjectRegistries: 1_024,
  maxProjectPeersPerSession: 32,
  // Images, sounds, models and fonts added during a Session (#1143). 0 for one
  // file turns them off. Without a durable store the Session's are in memory.
  maxAssetMediaFileBytes: 67_108_864,
  maxAssetMediaSessionBytes: 536_870_912,
});

// With a durable store they are on the Host's disk, where a large asset pack and a long video fit.
export const STORED_ASSET_MEDIA_DEFAULTS = Object.freeze({
  maxAssetMediaFileBytes: 268_435_456,
  maxAssetMediaSessionBytes: 4_294_967_296,
});

export function legacyServerProfile(connectionValues = LEGACY_SERVER_CONNECTION_DEFAULTS) {
  return new TeamForgeProfile({
    connectionPolicy: new ConnectionPolicy(connectionValues),
  });
}

export const LegacyPhase4Compatible = legacyServerProfile();
