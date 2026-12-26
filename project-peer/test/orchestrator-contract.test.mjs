import assert from "node:assert/strict";
import test from "node:test";
import {
  ORCHESTRATOR_API_VERSION,
  ORCHESTRATOR_FAILURE_KINDS,
  ORCHESTRATOR_OPERATIONS,
  ORCHESTRATOR_STATES,
  normalizeOrchestratorFailure,
} from "../src/orchestrator-contract.mjs";

test("WP0 freezes an inactive v1 orchestration seam without weakening confirmations", () => {
  assert.equal(ORCHESTRATOR_API_VERSION, 1);
  assert.equal(new Set(ORCHESTRATOR_STATES).size, ORCHESTRATOR_STATES.length);
  assert(Object.isFrozen(ORCHESTRATOR_STATES));
  assert.deepEqual(
    Object.keys(ORCHESTRATOR_OPERATIONS),
    ["inspect", "planHost", "commitHost", "createInvite", "join", "openActiveProject", "stop"],
  );
  assert.equal(ORCHESTRATOR_OPERATIONS.planHost.mutatesRemoteState, false);
  assert.equal(ORCHESTRATOR_OPERATIONS.commitHost.confirmation, "publish_review");
  assert.equal(ORCHESTRATOR_OPERATIONS.join.confirmation, "publisher_trust");
  assert.equal(ORCHESTRATOR_OPERATIONS.openActiveProject.confirmation, "open_project");
  assert.equal(ORCHESTRATOR_OPERATIONS.stop.ownedProcessesOnly, true);
  for (const operation of Object.values(ORCHESTRATOR_OPERATIONS)) {
    assert(Object.isFrozen(operation));
  }
});

test("WP0 failure seam maps known field friction without claiming port ownership", () => {
  assert.deepEqual(
    normalizeOrchestratorFailure({ code: "ERR_MODULE_NOT_FOUND", message: "Cannot find package 'ws'" }),
    {
      kind: ORCHESTRATOR_FAILURE_KINDS.dependenciesNotReady,
      rawCode: "ERR_MODULE_NOT_FOUND",
      message: "Cannot find package 'ws'",
      recoverable: true,
      action: "repair_dependencies",
    },
  );
  assert.deepEqual(
    normalizeOrchestratorFailure({
      code: "EADDRINUSE",
      message: "listen EADDRINUSE 127.0.0.1:5091",
    }),
    {
      kind: ORCHESTRATOR_FAILURE_KINDS.portConflict,
      rawCode: "EADDRINUSE",
      message: "listen EADDRINUSE 127.0.0.1:5091",
      recoverable: true,
      action: "inspect_port_owner",
    },
  );
  assert.deepEqual(
    normalizeOrchestratorFailure({
      code: "transfer_bind_unavailable",
      message: "Direct transfer server could not bind 127.0.0.1:5091.",
    }),
    {
      kind: ORCHESTRATOR_FAILURE_KINDS.portConflict,
      rawCode: "transfer_bind_unavailable",
      message: "Direct transfer server could not bind 127.0.0.1:5091.",
      recoverable: true,
      action: "inspect_port_owner",
    },
  );
  assert.equal(
    normalizeOrchestratorFailure({ code: "ECONNREFUSED" }).action,
    "start_or_select_server",
  );
  assert.equal(
    normalizeOrchestratorFailure({ code: "project_not_initialized" }).action,
    "resolve_managed_root_or_publish",
  );
  assert.equal(
    normalizeOrchestratorFailure({ state: "AwaitingTrust" }).action,
    "review_publisher_fingerprint",
  );
  assert.equal(
    normalizeOrchestratorFailure({ code: "invalid_current_pointer" }).recoverable,
    false,
  );
  assert.equal(
    normalizeOrchestratorFailure({ code: "dependency_missing" }).action,
    "repair_dependencies",
  );
  assert.equal(
    normalizeOrchestratorFailure({ code: "port_occupied_unverified" }).action,
    "inspect_port_owner",
  );
  assert.equal(
    normalizeOrchestratorFailure({ code: "unsupported_unity_version" }).kind,
    ORCHESTRATOR_FAILURE_KINDS.launchSettingsInvalid,
  );
  assert.deepEqual(
    normalizeOrchestratorFailure({ code: "realtime_session_missing" }),
    {
      kind: ORCHESTRATOR_FAILURE_KINDS.realtimeSessionMissing,
      rawCode: "realtime_session_missing",
      message: "",
      recoverable: true,
      action: "restart_host_from_unity",
    },
  );
  assert.equal(
    normalizeOrchestratorFailure({ code: "port_conflict" }).kind,
    ORCHESTRATOR_FAILURE_KINDS.portConflict,
  );
  assert.equal(
    normalizeOrchestratorFailure({ code: "server_authentication_unavailable" }).kind,
    ORCHESTRATOR_FAILURE_KINDS.serverUnavailable,
  );
});


test("failure normalization stays bounded for malformed error codes and null errors", () => {
  assert.deepEqual(normalizeOrchestratorFailure(null), {
    kind: ORCHESTRATOR_FAILURE_KINDS.unexpected, rawCode: "unexpected_error", message: "",
    recoverable: false, action: "export_diagnostics",
  });
  for (const code of ["bad\nlog", "x".repeat(16_384), " bad ", "bad\u0000code"]) {
    const failure = normalizeOrchestratorFailure({ code, message: "A bounded diagnostic code is required." });
    assert.equal(failure.rawCode, "unexpected_error");
    assert.equal(failure.kind, ORCHESTRATOR_FAILURE_KINDS.unexpected);
    assert.equal(failure.message, "A bounded diagnostic code is required.");
  }
  assert.equal(normalizeOrchestratorFailure({ code: "bad\nlog", state: "AwaitingTrust" }).action,
    "review_publisher_fingerprint", "valid fallback state must remain actionable");
  assert.equal(normalizeOrchestratorFailure({ code: "A".repeat(64) }).rawCode, "A".repeat(64));
  assert.equal(normalizeOrchestratorFailure({ code: "A".repeat(65) }).rawCode, "unexpected_error");
  assert.equal(normalizeOrchestratorFailure({ code: "EADDRINUSE" }).rawCode, "EADDRINUSE");
});

test("Project registry capacity tells the Host who to contact without altering retry policy", () => {
  const message = "Publishing Seed failed before readiness.";
  const full = normalizeOrchestratorFailure({ code: "project_registry_limit", message });
  assert.equal(full.rawCode, "project_registry_limit");
  assert.equal(full.recoverable, false);
  assert.equal(full.action, "export_diagnostics");
  assert.match(full.message, /did not register this Project/u);
  assert.match(full.message, /Coordinator administrator to review capacity before retrying/u);
  assert.doesNotMatch(full.message, /restart|disable|raise the limit/u);
  const unrelated = normalizeOrchestratorFailure({ code: "seed_start_timeout", message });
  assert.equal(unrelated.message, message);
});

test("only the exact path collision code selects fixed, path-free guidance", () => {
  const localFixture = ["", "home", "fixture", "Assets", "model"].join("/");
  const message = "Path conflict: C:\\PrivateProject\\Assets\\Model and " + localFixture;
  const collision = normalizeOrchestratorFailure({ code: "case_collision", message });
  assert.equal(collision.rawCode, "case_collision");
  assert.match(collision.message, /differ only by case/);
  assert.doesNotMatch(collision.message, /PrivateProject|fixture|Assets/i);
  assert.equal(collision.recoverable, false);
  assert.equal(collision.action, "export_diagnostics");
  assert.equal(normalizeOrchestratorFailure({ code: "case_collision_other", message }).message, message);
});
