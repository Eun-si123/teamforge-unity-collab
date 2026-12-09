import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { guestErrorInfo } from "../src/guest-orchestrator.mjs";

const guestSource = new URL("../src/guest-orchestrator.mjs", import.meta.url);

test("Guest friendly error table has one entry per error code", async () => {
  const source = (await readFile(guestSource, "utf8")).replace(/\r\n/gu, "\n");
  const block = /const FRIENDLY_ERRORS = Object\.freeze\(\{\n([\s\S]*?)^\}\);/mu.exec(source)?.[1];
  assert.ok(block, "Guest friendly error table was not found");
  // This table intentionally uses two statically defined strings per key.
  const entries = /^  ([a-z0-9_]+): \[\n(?:    "(?:[^"\\\n]|\\.)*",\n){2}  \],$/gmu;
  const keys = [...block.matchAll(entries)].map(entry => entry[1]);
  assert.ok(keys.length && !block.replace(entries, "").trim(), "Unexpected Guest error table entry shape");
  assert.deepEqual([...new Set(keys.filter((key, i) => keys.indexOf(key) !== i))], []);
});

test("Guest package errors retain their existing user messages and recovery actions", () => {
  for (const [code, userMessage, recoveryAction] of [
    ["active_teamforge_package_missing", "The received Project does not contain TeamForge.",
      "Ask the Host to publish the Project with the TeamForge Package included."],
    ["active_teamforge_package_incompatible", "This Project needs a different TeamForge version.",
      "Update TeamForge or ask the Host to send a compatible Project."],
  ]) {
    const result = guestErrorInfo({ code, message: "fixture" });
    assert.equal(result.code, code);
    assert.equal(result.userMessage, userMessage);
    assert.equal(result.recoveryAction, recoveryAction);
  }
});
