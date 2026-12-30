import path from "node:path";
import {
  LEGACY_SERVER_CONNECTION_DEFAULTS,
  MAX_INBOUND_MESSAGE_BYTES,
  MAX_HIERARCHY_ASSEMBLED_BYTES,
  STORED_ASSET_MEDIA_DEFAULTS,
  UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES,
  legacyServerProfile,
} from "./policy-profile.mjs";

const DEFAULTS = LEGACY_SERVER_CONNECTION_DEFAULTS;

function parseInteger(name, rawValue, fallback, minimum, maximum, maximumHint) {
  if (rawValue === undefined || rawValue === "") {
    return fallback;
  }

  const value = Number(rawValue);
  if (
    (typeof rawValue === "string" && rawValue.trim() === "") ||
    !Number.isInteger(value) ||
    value < minimum ||
    value > maximum
  ) {
    if (maximumHint && Number.isInteger(value) && value > maximum) {
      throw new Error(`${name} must not exceed ${maximum} bytes, ${maximumHint}`);
    }
    throw new Error(`${name} must be an integer between ${minimum} and ${maximum}.`);
  }

  // Preserve accepted exact decimal, exponent and radix spellings, but
  // reject fractional text that Number rounded to an in-range integer.
  const decimal = typeof rawValue === "string"
    ? /^[+-]?([0-9]*)(?:\.([0-9]*))?(?:e([+-]?[0-9]+))?$/iu.exec(rawValue.trim())
    : null;
  if (decimal) {
    const digits = decimal[1] + (decimal[2] ?? "");
    let significantLength = digits.length;
    while (significantLength > 0 && digits[significantLength - 1] === "0") significantLength -= 1;
    const integerLength = decimal[1].length + Number(decimal[3] ?? "0");
    if (significantLength > 0 && significantLength > integerLength) {
      throw new Error(`${name} must be an integer between ${minimum} and ${maximum}.`);
    }
  }
  return value;
}

const EDITOR_MESSAGE_BUDGET_HINT =
  "the largest message Unity Editors can receive. Choose a lower byte budget before starting TeamForge.";

function parseEditorMessageBudget(name, rawValue, fallback, minimum) {
  return parseInteger(name, rawValue, fallback, minimum, UNITY_EDITOR_MAX_RECEIVED_MESSAGE_BYTES,
    EDITOR_MESSAGE_BUDGET_HINT);
}

export function normalizeHttpPath(value, fallback) {
  const candidate = (value ?? fallback).trim();
  if (candidate.length === 0 || candidate.includes("?") || candidate.includes("#")) {
    throw new Error("Endpoint paths must be non-empty and cannot contain a query or fragment.");
  }

  const normalized = `/${candidate.replace(/^\/+|\/+$/g, "")}`;
  if (normalized === "/") {
    throw new Error("Endpoint paths cannot be the server root.");
  }
  // HTTP/WS routing compares this literal path with requestPath(), which
  // parses requests using WHATWG URL. Reject configurations the same parser
  // rewrites (dot segments, backslashes, spaces) instead of advertising an
  // endpoint that cannot match an incoming request.
  if (new URL(normalized, "http://teamforge.invalid").pathname !== normalized) {
    throw new Error("Endpoint paths must not be rewritten by URL parsing.");
  }

  return normalized;
}

export function profileFromEnv(env = process.env) {
  const maximumMessageBytes = parseEditorMessageBudget(
    "TEAMFORGE_MAX_MESSAGE_BYTES",
    env.TEAMFORGE_MAX_MESSAGE_BYTES,
    DEFAULTS.maxMessageBytes,
    1_024,
  );
  return legacyServerProfile({
    host: (env.TEAMFORGE_HOST ?? DEFAULTS.host).trim() || DEFAULTS.host,
    port: parseInteger("TEAMFORGE_PORT", env.TEAMFORGE_PORT, DEFAULTS.port, 0, 65_535),
    wsPath: normalizeHttpPath(env.TEAMFORGE_WS_PATH, DEFAULTS.wsPath),
    healthPath: normalizeHttpPath(env.TEAMFORGE_HEALTH_PATH, DEFAULTS.healthPath),
    maxMessageBytes: maximumMessageBytes,
    // This budget bounds messages Clients send to the server, not messages an
    // Editor receives, so it may exceed the Editor receive limit (#658). An
    // unset value keeps the legacy behaviour of following maxMessageBytes.
    maxInboundMessageBytes: parseInteger(
      "TEAMFORGE_MAX_INBOUND_MESSAGE_BYTES",
      env.TEAMFORGE_MAX_INBOUND_MESSAGE_BYTES,
      maximumMessageBytes,
      1_024,
      MAX_INBOUND_MESSAGE_BYTES,
    ),
    maxConnections: parseInteger(
      "TEAMFORGE_MAX_CONNECTIONS",
      env.TEAMFORGE_MAX_CONNECTIONS,
      DEFAULTS.maxConnections,
      1,
      10_000,
    ),
    rateLimitPerSecond: parseInteger(
      "TEAMFORGE_RATE_LIMIT_PER_SECOND",
      env.TEAMFORGE_RATE_LIMIT_PER_SECOND,
      DEFAULTS.rateLimitPerSecond,
      1,
      10_000,
    ),
    lockLeaseMilliseconds: parseInteger(
      "TEAMFORGE_LOCK_LEASE_MS",
      env.TEAMFORGE_LOCK_LEASE_MS,
      DEFAULTS.lockLeaseMilliseconds,
      1_000,
      300_000,
    ),
    maxRecentOperations: parseInteger(
      "TEAMFORGE_MAX_RECENT_OPERATIONS",
      env.TEAMFORGE_MAX_RECENT_OPERATIONS,
      DEFAULTS.maxRecentOperations,
      128,
      100_000,
    ),
    maxRetainedTransforms: parseInteger(
      "TEAMFORGE_MAX_RETAINED_TRANSFORMS",
      env.TEAMFORGE_MAX_RETAINED_TRANSFORMS,
      DEFAULTS.maxRetainedTransforms,
      1,
      100_000,
    ),
    maxHierarchyObjects: parseInteger(
      "TEAMFORGE_MAX_HIERARCHY_OBJECTS",
      env.TEAMFORGE_MAX_HIERARCHY_OBJECTS,
      DEFAULTS.maxHierarchyObjects,
      1,
      100_000,
    ),
    maxHierarchyTombstones: parseInteger(
      "TEAMFORGE_MAX_HIERARCHY_TOMBSTONES",
      env.TEAMFORGE_MAX_HIERARCHY_TOMBSTONES,
      DEFAULTS.maxHierarchyTombstones,
      1,
      200_000,
    ),
    maxHierarchySnapshotBytes: parseEditorMessageBudget(
      "TEAMFORGE_MAX_HIERARCHY_SNAPSHOT_BYTES",
      env.TEAMFORGE_MAX_HIERARCHY_SNAPSHOT_BYTES,
      DEFAULTS.maxHierarchySnapshotBytes,
      16_384,
    ),
    maxHierarchyAssembledBytes: parseInteger(
      "TEAMFORGE_MAX_HIERARCHY_ASSEMBLED_BYTES",
      env.TEAMFORGE_MAX_HIERARCHY_ASSEMBLED_BYTES,
      DEFAULTS.maxHierarchyAssembledBytes,
      16_384,
      MAX_HIERARCHY_ASSEMBLED_BYTES,
    ),
    maxHierarchyDepth: parseInteger(
      "TEAMFORGE_MAX_HIERARCHY_DEPTH",
      env.TEAMFORGE_MAX_HIERARCHY_DEPTH,
      DEFAULTS.maxHierarchyDepth,
      1,
      4_096,
    ),
    maxHierarchyNameLength: parseInteger(
      "TEAMFORGE_MAX_HIERARCHY_NAME_LENGTH",
      env.TEAMFORGE_MAX_HIERARCHY_NAME_LENGTH,
      DEFAULTS.maxHierarchyNameLength,
      1,
      1_024,
    ),
    maxLocksPerConnection: parseInteger(
      "TEAMFORGE_MAX_LOCKS_PER_CONNECTION",
      env.TEAMFORGE_MAX_LOCKS_PER_CONNECTION,
      DEFAULTS.maxLocksPerConnection,
      1,
      10_000,
    ),
    maxLocksPerSession: parseInteger(
      "TEAMFORGE_MAX_LOCKS_PER_SESSION",
      env.TEAMFORGE_MAX_LOCKS_PER_SESSION,
      DEFAULTS.maxLocksPerSession,
      1,
      100_000,
    ),
    maxSnapshotBytes: parseEditorMessageBudget(
      "TEAMFORGE_MAX_SNAPSHOT_BYTES",
      env.TEAMFORGE_MAX_SNAPSHOT_BYTES,
      DEFAULTS.maxSnapshotBytes,
      16_384,
    ),
    maxBufferedBytes: parseInteger(
      "TEAMFORGE_MAX_BUFFERED_BYTES",
      env.TEAMFORGE_MAX_BUFFERED_BYTES,
      DEFAULTS.maxBufferedBytes,
      16_384,
      16_777_216,
    ),
    helloTimeoutMilliseconds: parseInteger(
      "TEAMFORGE_HELLO_TIMEOUT_MS",
      env.TEAMFORGE_HELLO_TIMEOUT_MS,
      DEFAULTS.helloTimeoutMilliseconds,
      1_000,
      120_000,
    ),
    heartbeatIntervalMilliseconds: parseInteger(
      "TEAMFORGE_HEARTBEAT_INTERVAL_MS",
      env.TEAMFORGE_HEARTBEAT_INTERVAL_MS,
      DEFAULTS.heartbeatIntervalMilliseconds,
      1_000,
      300_000,
    ),
    heartbeatTimeoutMilliseconds: parseInteger(
      "TEAMFORGE_HEARTBEAT_TIMEOUT_MS",
      env.TEAMFORGE_HEARTBEAT_TIMEOUT_MS,
      DEFAULTS.heartbeatTimeoutMilliseconds,
      2_000,
      900_000,
    ),
    maxProjectRegistries: parseInteger(
      "TEAMFORGE_MAX_PROJECT_REGISTRIES",
      env.TEAMFORGE_MAX_PROJECT_REGISTRIES,
      DEFAULTS.maxProjectRegistries,
      1,
      100_000,
    ),
    maxProjectPeersPerSession: parseInteger(
      "TEAMFORGE_MAX_PROJECT_PEERS_PER_SESSION",
      env.TEAMFORGE_MAX_PROJECT_PEERS_PER_SESSION,
      DEFAULTS.maxProjectPeersPerSession,
      1,
      10_000,
    ),
    maxAssetMediaFileBytes: parseInteger(
      "TEAMFORGE_MAX_ASSET_MEDIA_FILE_BYTES",
      env.TEAMFORGE_MAX_ASSET_MEDIA_FILE_BYTES,
      DEFAULTS.maxAssetMediaFileBytes,
      0,
      1_073_741_824,
    ),
    maxAssetMediaSessionBytes: parseInteger(
      "TEAMFORGE_MAX_ASSET_MEDIA_SESSION_BYTES",
      env.TEAMFORGE_MAX_ASSET_MEDIA_SESSION_BYTES,
      DEFAULTS.maxAssetMediaSessionBytes,
      1,
      68_719_476_736,
    ),
  });
}

export function configFromEnv(env = process.env) {
  const profile = profileFromEnv(env);
  const { host, port, wsPath, healthPath, ...limits } = profile.connectionPolicy;
  // This capability may mutate Editor state, so only an explicit operator
  // opt-in may expose it. Keep it and the machine-local root out of the
  // inspectable legacy connection policy and preserve the disabled surface.
  const flag = env.TEAMFORGE_COMPONENT_PROPERTY_SYNC;
  if (flag !== undefined && typeof flag !== "string") {
    throw new Error("TEAMFORGE_COMPONENT_PROPERTY_SYNC must be true, false, 1 or 0.");
  }
  const normalizedFlag = (flag ?? "").trim().toLowerCase();
  if (!["", "true", "false", "1", "0"].includes(normalizedFlag)) {
    throw new Error("TEAMFORGE_COMPONENT_PROPERTY_SYNC must be true, false, 1 or 0.");
  }
  const componentOptions = {};
  if (normalizedFlag === "true" || normalizedFlag === "1") {
    const root = env.TEAMFORGE_COMPONENT_PROJECT_ROOT;
    if (typeof root !== "string" || !root.trim() || root.includes("\0") ||
        !path.isAbsolute(root.trim())) {
      throw new Error("TEAMFORGE_COMPONENT_PROJECT_ROOT must be a non-empty absolute managed-store path when Collider sync is enabled.");
    }
    componentOptions.enableComponentPropertySync = true;
    componentOptions.componentProjectManagedRoot = root.trim();
  }
  const structureFlag = env.TEAMFORGE_COMPONENT_STRUCTURE_SYNC;
  if (structureFlag !== undefined && typeof structureFlag !== "string")
    throw new Error("TEAMFORGE_COMPONENT_STRUCTURE_SYNC must be true, false, 1 or 0.");
  const normalizedStructure = (structureFlag ?? "").trim().toLowerCase();
  if (!["", "true", "false", "1", "0"].includes(normalizedStructure))
    throw new Error("TEAMFORGE_COMPONENT_STRUCTURE_SYNC must be true, false, 1 or 0.");
  if (["true","1"].includes(normalizedStructure)) {
    if (!componentOptions.enableComponentPropertySync)
      throw new Error("TEAMFORGE_COMPONENT_STRUCTURE_SYNC requires TEAMFORGE_COMPONENT_PROPERTY_SYNC and its managed root.");
    componentOptions.enableComponentStructureSync = true;
  }
  const primitiveFlag = env.TEAMFORGE_PRIMITIVE_TEMPLATE_SYNC;
  if (primitiveFlag !== undefined && typeof primitiveFlag !== "string")
    throw new Error("TEAMFORGE_PRIMITIVE_TEMPLATE_SYNC must be true, false, 1 or 0.");
  const normalizedPrimitive = (primitiveFlag ?? "").trim().toLowerCase();
  if (!["", "true", "false", "1", "0"].includes(normalizedPrimitive))
    throw new Error("TEAMFORGE_PRIMITIVE_TEMPLATE_SYNC must be true, false, 1 or 0.");
  if (["true","1"].includes(normalizedPrimitive)) {
    if (!componentOptions.enableComponentPropertySync || !componentOptions.enableComponentStructureSync)
      throw new Error("TEAMFORGE_PRIMITIVE_TEMPLATE_SYNC requires Component property/structure synchronization and its managed root.");
    componentOptions.enablePrimitiveTemplateSync = true;
  }
  const sessionDatabase = env.TEAMFORGE_DURABLE_SESSION_DB;
  if (sessionDatabase !== undefined && sessionDatabase !== "") {
    const root = env.TEAMFORGE_COMPONENT_PROJECT_ROOT;
    if (typeof sessionDatabase !== "string" || sessionDatabase.includes("\0") || !path.isAbsolute(sessionDatabase.trim()) ||
        typeof root !== "string" || root.includes("\0") || !path.isAbsolute(root.trim()))
      throw new Error("Durable Sessions require absolute TEAMFORGE_DURABLE_SESSION_DB and TEAMFORGE_COMPONENT_PROJECT_ROOT paths.");
    componentOptions.durableSessionDatabasePath = sessionDatabase.trim();
    componentOptions.componentProjectManagedRoot = root.trim();
  }
  // Only a limit that nobody set.
  if (componentOptions.durableSessionDatabasePath !== undefined) {
    if (!env.TEAMFORGE_MAX_ASSET_MEDIA_FILE_BYTES) limits.maxAssetMediaFileBytes = STORED_ASSET_MEDIA_DEFAULTS.maxAssetMediaFileBytes;
    if (!env.TEAMFORGE_MAX_ASSET_MEDIA_SESSION_BYTES) limits.maxAssetMediaSessionBytes = STORED_ASSET_MEDIA_DEFAULTS.maxAssetMediaSessionBytes;
  }
  return {
    host,
    port,
    wsPath,
    healthPath,
    // Credentials remain runtime input, not inspectable policy/profile data.
    authToken: env.TEAMFORGE_AUTH_TOKEN ?? "",
    ...limits,
    ...componentOptions,
  };
}

export { DEFAULTS };
