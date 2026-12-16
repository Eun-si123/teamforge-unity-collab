import assert from "node:assert/strict";
import test from "node:test";

import { createComponentFixtureWait } from "../scripts/ci-component-fixture-deadline.mjs";

const minute = 60_000;

function fixture(trafficMinutes, messages) {
  let time = 0;
  let stopping = false;
  const wait = createComponentFixtureWait({
    trafficMinutes,
    now: () => time,
    delay: async ms => { time += ms; },
    isStopping: () => stopping,
    readJson: async name => {
      if (!messages.has(name)) throw Object.assign(new Error("missing"), { code: "ENOENT" });
      const value = messages.get(name);
      if (typeof value === "function") return value();
      return value;
    },
  });
  return { ...wait, advanceTo: value => { time = value; }, stop: () => { stopping = true; } };
}

for (const [lane, originalMinutes, requestAt] of [
  ["M1", 15, 18 * minute + 22_000],
  ["M2", 20, 20 * minute + 4_000],
]) {
  test(`${lane}: an Editor request after the old deadline still gets the fixture traffic budget`, async () => {
    const request = { scene: lane };
    const probe = fixture(originalMinutes, new Map([["request.json", request], ["phase.json", { phase: "remote" }]]));
    probe.advanceTo(requestAt);
    assert.deepEqual(await probe.waitForEditorRequest(), request);
    probe.advanceTo(requestAt + 500);
    assert.deepEqual(await probe.waitForTraffic("phase.json", v => v.phase === "remote"), { phase: "remote" });
  });

  test(`${lane}: traffic budget starts once and later phases do not refresh it`, async () => {
    const probe = fixture(originalMinutes, new Map([["request.json", {}], ["yes.json", 42]]));
    probe.advanceTo(minute);
    await probe.waitForEditorRequest();
    probe.advanceTo((originalMinutes + 1) * minute - 1);
    await assert.rejects(probe.waitForEditorRequest(), /already received its Editor request/);
    assert.equal(await probe.waitForTraffic("yes.json"), 42);
    await assert.rejects(probe.waitForTraffic("later.json"), /timed out during fixture traffic: later\.json/);
  });
}

test("a genuinely missing request is refused at the startup boundary", async () => {
  const probe = fixture(15, new Map());
  probe.advanceTo(25 * minute - 1);
  await assert.rejects(probe.waitForEditorRequest(), /timed out during Editor startup: request\.json/);
  await assert.rejects(probe.waitForTraffic("phase.json"), /has not received an Editor request/);
});

test("a late request does not lift the overall peer ceiling", async () => {
  const probe = fixture(20, new Map([["request.json", {}]]));
  probe.advanceTo(25 * minute - 1);
  await probe.waitForEditorRequest();
  probe.advanceTo(28 * minute - 1);
  await assert.rejects(probe.waitForTraffic("result.json"), /timed out during fixture traffic: result\.json/);
});

test("unexpected read errors still propagate and shutdown never accepts success", async () => {
  const bad = new Error("fixture permissions");
  const probe = fixture(15, new Map([["request.json", {}], ["bad.json", () => { throw bad; }]]));
  await probe.waitForEditorRequest();
  await assert.rejects(probe.waitForTraffic("bad.json"), error => error === bad);
  probe.stop();
  await assert.rejects(probe.waitForTraffic("bad.json"), /stopped during fixture traffic: bad\.json/);
});
