import assert from "node:assert/strict";
import test from "node:test";
import { HELLO_CAPABILITIES, helloValidationError, requestedHelloCapabilities } from "../src/hello-negotiation.mjs";
import { MAX_INBOUND_MESSAGE_BYTES } from "../src/policy-profile.mjs";

const editor = Object.freeze({
  requestId: "hello-1", userName: "Editor", projectId: "project", sessionId: "session",
  userId: "user-a", userColor: "#12ABEF",
  supportsPresence: true, supportsTransformSync: true, supportsHierarchySync: true, supportsProjectTransfer: true,
  supportsDurableSessionRecovery: true, supportsComponentPropertySync: true, supportsComponentStructureSync: true,
  supportsPrimitiveTemplateSync: true,
});
const plain = { durable: false, enablePrimitiveTemplateSync: false };
const check = (message, settings = plain) => helloValidationError(message, requestedHelloCapabilities(message), settings);

test("a capability counts as requested only when it is exactly true", () => {
  const wants = requestedHelloCapabilities({ supportsPresence: true, supportsTransformSync: "true", supportsHierarchySync: 1 });
  assert.deepEqual(Object.keys(wants), HELLO_CAPABILITIES);
  assert.equal(wants.supportsPresence, true);
  assert.equal(wants.supportsTransformSync, false);
  assert.equal(wants.supportsHierarchySync, false);
});

test("a complete Editor hello is accepted under every server setting", () => {
  for (const durable of [false, true]) {
    for (const enablePrimitiveTemplateSync of [false, true]) {
      assert.equal(check(editor, { durable, enablePrimitiveTemplateSync }), null);
    }
  }
  assert.equal(check({ requestId: "r", userName: "Viewer", projectId: "p", sessionId: "s" }), null);
});

test("text fields are checked before capability flags, and flags in their listed order", () => {
  assert.match(check({ ...editor, sessionId: "", supportsPresence: "yes" }), /^sessionId /);
  for (const [index, name] of HELLO_CAPABILITIES.entries()) {
    const message = { ...editor };
    for (const later of HELLO_CAPABILITIES.slice(index)) message[later] = 1;
    assert.equal(check(message), `${name} must be a boolean.`);
  }
});

test("missing capability dependencies and server settings are refused with their reason", () => {
  const without = (...names) => Object.fromEntries(Object.entries(editor).filter(([name]) => !names.includes(name)));
  assert.equal(check(without("supportsDurableSessionRecovery"), { durable: true, enablePrimitiveTemplateSync: false }),
    "Durable realtime editing requires the Session recovery capability and Project Transfer.");
  assert.equal(check(without("supportsComponentStructureSync")),
    "Primitive template synchronization requires Component property/structure, Hierarchy and Project Transfer capabilities.");
  assert.equal(check(without("supportsPrimitiveTemplateSync"), { durable: false, enablePrimitiveTemplateSync: true }),
    "This operator-enabled Session requires primitive template and Component structure capabilities for Editor connections.");
  assert.equal(check(without("supportsPresence", "supportsHierarchySync", "supportsComponentPropertySync",
    "supportsComponentStructureSync", "supportsPrimitiveTemplateSync")), "Transform Sync requires Presence capability.");
  assert.equal(check({ ...editor, supportsHierarchySync: false, supportsComponentPropertySync: false,
    supportsComponentStructureSync: false, supportsPrimitiveTemplateSync: false, supportsComponentRecoveryPreview: true }),
  "Read-only Component preview requires Hierarchy Sync capability.");
});

test("identity and receive budget are checked last, only where the capabilities need them", () => {
  assert.equal(check({ ...editor, userColor: "red" }), "userColor must use the #RRGGBB format.");
  assert.equal(check({ requestId: "r", userName: "Viewer", projectId: "p", sessionId: "s", userColor: "red" }), null);
  assert.equal(check({ ...editor, maxReceivedMessageBytes: 1_024 }), null);
  assert.equal(check({ ...editor, maxReceivedMessageBytes: MAX_INBOUND_MESSAGE_BYTES }), null);
  for (const value of [1_023, MAX_INBOUND_MESSAGE_BYTES + 1, 2_048.5, "4096"]) {
    assert.equal(check({ ...editor, maxReceivedMessageBytes: value }),
      `maxReceivedMessageBytes must be an integer between 1024 and ${MAX_INBOUND_MESSAGE_BYTES}.`);
  }
});

test("Prefab child scale requires every witnessed placement capability", () => {
  const capable={...editor,supportsRectTransformLayout:true,supportsPrefabInstanceCreate:true,
    supportsPrefabSourceOrder:true,supportsPrefabChildScale:true};
  assert.equal(check(capable),null);
  for(const field of ["supportsRectTransformLayout","supportsPrefabInstanceCreate","supportsPrefabSourceOrder"])
    assert.match(check({...capable,[field]:false}),/^Prefab child scale requires/);
  assert.equal(check({...capable,supportsPrefabChildScale:false,supportsPrefabSourceOrder:false}),null);
});

test("Prefab child checkbox requires witnessed scale and active-state negotiation", () => {
  const capable={...editor,supportsRectTransformLayout:true,supportsPrefabInstanceCreate:true,
    supportsPrefabSourceOrder:true,supportsPrefabChildScale:true,supportsHierarchyActiveState:true,
    supportsPrefabChildActive:true};
  assert.equal(check(capable),null);
  for (const field of ["supportsPrefabChildScale","supportsHierarchyActiveState"])
    assert.match(check({...capable,[field]:false}),/^Prefab child activation requires/);
  assert.equal(check({...capable,supportsPrefabChildActive:undefined,supportsHierarchyActiveState:false}),null);
  assert.equal(check({...capable,supportsPrefabOverrides:true}),null);
  assert.match(check({...capable,supportsPrefabOverrides:true,supportsPrefabChildActive:false}),/^Prefab overrides require/);
});
