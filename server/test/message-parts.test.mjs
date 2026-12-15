import assert from "node:assert/strict";
import { test } from "node:test";
import { MESSAGE_PART_TYPE, MessagePartAssembler, splitIntoParts, validatePartMessage } from "../src/message-parts.mjs";

const FRAME = 64 * 1024;
const ID = "0123456789abcdef0123456789abcdef";

function largeSnapshot(count, name = index => `Object ${index}`) {
  return JSON.stringify({
    type: "hierarchy_snapshot",
    objects: Array.from({ length: count }, (_, index) => ({ objectId: `obj-${index}`, name: name(index) })),
  });
}

function assemble(frames, maximumBytes = 64 * 1024 * 1024) {
  const assembler = new MessagePartAssembler(maximumBytes);
  let result = {};
  for (const frame of frames) {
    assert.equal(result.complete, undefined, "A transfer completed before its last part.");
    result = assembler.accept(JSON.parse(frame));
    assert.equal(result.error, undefined);
  }
  return result.complete;
}

test("a split message reassembles to its exact text and every frame fits the budget", () => {
  for (const name of [
    index => `Object ${index}`,
    // Quotes, backslashes and controls grow when escaped; non-ASCII takes
    // two to four UTF-8 bytes; emoji are surrogate pairs.
    index => `"q\\b\u0001 ${index}`,
    index => `Café 한글 ${index}`,
    index => `🙂🙂🙂 ${index}`,
    // Lone surrogates are written as \u escapes; DEL and U+2028 are not.
    index => `\ud800 lone \udfff ${index}\u007f\u2028\b\t`,
  ]) {
    const payload = largeSnapshot(6_000, name);
    const frames = splitIntoParts(payload, FRAME, ID);
    assert.ok(frames && frames.length > 2, "The payload should need several parts.");
    for (const frame of frames) {
      assert.ok(Buffer.byteLength(frame, "utf8") <= FRAME);
      const part = JSON.parse(frame);
      assert.equal(part.type, MESSAGE_PART_TYPE);
      assert.equal(validatePartMessage(part), null);
      // No part may start or end inside a surrogate pair.
      assert.doesNotMatch(part.text, /^[\udc00-\udfff]|[\ud800-\udbff]$/u);
    }
    assert.equal(assemble(frames), payload);
  }
});

test("a message that fits one frame, or would need too many parts, is not split", () => {
  assert.equal(splitIntoParts(largeSnapshot(10), FRAME, ID), null);
  assert.equal(splitIntoParts("x".repeat(FRAME * 1_100), FRAME, ID), null);
  assert.equal(splitIntoParts(largeSnapshot(6_000), FRAME - 1, ID), null, "Frames below 64 KiB are refused.");
  assert.equal(splitIntoParts(largeSnapshot(6_000), FRAME, "not-an-id"), null);
});

test("parts out of order, from another transfer or past the byte budget drop the transfer", () => {
  const frames = splitIntoParts(largeSnapshot(6_000), FRAME, ID).map(frame => JSON.parse(frame));

  const skipped = new MessagePartAssembler(1 << 24);
  assert.deepEqual(skipped.accept(frames[0]), {});
  assert.match(skipped.accept(frames[2]).error, /in order/);
  assert.equal(skipped.pending, false);
  assert.match(skipped.accept(frames[1]).error, /in order/, "A dropped transfer cannot be resumed.");

  const mixed = new MessagePartAssembler(1 << 24);
  mixed.accept(frames[0]);
  assert.match(mixed.accept({ ...frames[1], transferId: "f".repeat(32) }).error, /in order/);

  const recount = new MessagePartAssembler(1 << 24);
  recount.accept(frames[0]);
  assert.match(recount.accept({ ...frames[1], partCount: frames.length + 1 }).error, /in order/);

  const small = new MessagePartAssembler(FRAME);
  small.accept(frames[0]);
  assert.match(small.accept(frames[1]).error, /budget/);
  assert.equal(small.pending, false);

  const malformed = new MessagePartAssembler(1 << 24);
  for (const bad of [
    { ...frames[0], transferId: ID.toUpperCase() },
    { ...frames[0], partCount: 1 },
    { ...frames[0], partCount: 1_025 },
    { ...frames[0], partIndex: frames.length },
    { ...frames[0], partIndex: -1 },
    { ...frames[0], partIndex: 0.5 },
    { ...frames[0], text: "" },
    { ...frames[0], text: 7 },
  ]) assert.ok(malformed.accept(bad).error, JSON.stringify({ ...bad, text: typeof bad.text }));
});

test("part 0 restarts an unfinished transfer, and reset discards it", () => {
  const first = splitIntoParts(largeSnapshot(6_000), FRAME, ID).map(frame => JSON.parse(frame));
  const payload = largeSnapshot(5_000, index => `Second ${index}`);
  const second = splitIntoParts(payload, FRAME, "f".repeat(32)).map(frame => JSON.parse(frame));
  const assembler = new MessagePartAssembler(1 << 24);
  assembler.accept(first[0]);
  assembler.accept(first[1]);
  let result = {};
  for (const part of second) result = assembler.accept(part);
  assert.equal(result.complete, payload);

  assembler.accept(first[0]);
  assert.equal(assembler.pending, true);
  assembler.reset();
  assert.equal(assembler.pending, false);
  assert.match(assembler.accept(first[1]).error, /in order/);
});
