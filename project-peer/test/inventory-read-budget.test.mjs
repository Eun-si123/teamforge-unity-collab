import assert from "node:assert/strict";
import test from "node:test";
import { setImmediate as nextTurn } from "node:timers/promises";
import { InventoryReadBudget } from "../src/inventory-read-budget.mjs";

const observeError = (operation) => operation.then(() => null, (error) => error);

test("inventory reports the first input error regardless of a sibling's completion order", async () => {
  const first = new Error("first input");
  const second = new Error("second input");
  for (const heldHash of ["first", "second"]) {
    const budget = new InventoryReadBudget();
    const held = Promise.withResolvers();
    const started = [];
    let observed;
    const result = observeError(budget.collect(["first", "second", "unused"], undefined, async (hash) => {
      started.push(hash);
      if (hash === heldHash) return held.promise;
      throw hash === "first" ? first : second;
    })).then((error) => { observed = error; return error; });
    try {
      await nextTurn();
      assert.deepEqual(started, ["first", "second"]);
      assert.equal(observed, heldHash === "first" ? undefined : first);
    } finally {
      held.reject(heldHash === "first" ? first : second);
      await result;
    }
    assert.equal(observed, first);
    assert.deepEqual(started, ["first", "second"]);
  }
});

test("an earlier inventory failure removes its sibling before the queued check can start", async () => {
  const budget = new InventoryReadBudget();
  const occupied = Promise.withResolvers();
  const failing = Promise.withResolvers();
  const firstError = new Error("first input");
  const active = budget.collect(["independent"], undefined, () => occupied.promise);
  const started = [];
  const failure = observeError(budget.collect(["first", "queued", "unused"], undefined, async (hash) => {
    started.push(hash);
    return hash === "first" ? failing.promise : true;
  }));
  try {
    await nextTurn();
    assert.deepEqual(started, ["first"]);
    failing.reject(firstError);
    assert.equal(await failure, firstError);
    await nextTurn();
    assert.deepEqual(started, ["first"]);
  } finally {
    failing.reject(firstError);
    occupied.resolve(true);
    await failure;
    assert.deepEqual(await active, ["independent"]);
  }
});

test("an already-started sibling keeps its inventory lease after caller failure", async () => {
  const budget = new InventoryReadBudget();
  const held = Promise.withResolvers();
  const followup = Promise.withResolvers();
  const firstError = new Error("first input");
  const started = [];
  const failure = observeError(budget.collect(["first", "held"], undefined, async (hash) => {
    started.push(hash);
    if (hash === "first") throw firstError;
    return held.promise;
  }));
  const following = [];
  let next;
  try {
    await nextTurn();
    assert.deepEqual(started, ["first", "held"]);
    assert.equal(await Promise.race([failure, nextTurn()]), firstError);
    next = budget.collect(["new-first", "new-second"], undefined, async (hash) => {
      following.push(hash);
      return followup.promise;
    });
    await nextTurn();
    assert.deepEqual(following, ["new-first"]);
    held.resolve(false);
    await nextTurn();
    assert.deepEqual(following, ["new-first", "new-second"]);
  } finally {
    held.resolve(false);
    followup.resolve(true);
    await failure;
    if (next) assert.deepEqual(await next, ["new-first", "new-second"]);
  }
});
