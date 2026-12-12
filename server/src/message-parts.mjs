import { randomUUID } from "node:crypto";
import { PROTOCOL_VERSION } from "./protocol.mjs";

// A message larger than one WebSocket frame a peer can read travels as
// consecutive `message_part` frames that carry slices of its exact JSON text.
// The receiver joins them, parses the result and handles it as the original
// message, so a Scene is applied all at once or not at all (#1143, #814).
export const MESSAGE_PART_TYPE = "message_part";

// Only these complete messages may be split. Anything else keeps the
// single-frame budgets it always had.
export const OUTBOUND_PART_MESSAGE_TYPES = Object.freeze(new Set(["hierarchy_snapshot", "transform_snapshot"]));
export const INBOUND_PART_MESSAGE_TYPES = Object.freeze(new Set(["hierarchy_seed"]));

// At least 64 KiB of text per part keeps a split message to a few dozen frames
// at most, under any per-connection message rate the server allows.
const MINIMUM_PART_FRAME_BYTES = 64 * 1024;
const MAXIMUM_PARTS = 1_024;
const TRANSFER_ID = /^[a-f0-9]{32}$/u;

function partFrame(transferId, partIndex, partCount, text) {
  return JSON.stringify({
    type: MESSAGE_PART_TYPE,
    protocolVersion: PROTOCOL_VERSION,
    requestId: "",
    transferId,
    partIndex,
    partCount,
    text,
  });
}

// Split `payload` (the complete message's JSON text) into frames of at most
// `maximumFrameBytes` UTF-8 bytes each. Returns null when the payload fits one
// frame, or when splitting it would need more parts than the limit allows.
export function splitIntoParts(payload, maximumFrameBytes, transferId = randomUUID().replaceAll("-", "")) {
  if (typeof payload !== "string" || payload.length === 0 || !Number.isSafeInteger(maximumFrameBytes) ||
      maximumFrameBytes < MINIMUM_PART_FRAME_BYTES || !TRANSFER_ID.test(transferId)) return null;
  // Frame overhead with the largest index and count digits this can produce.
  const overhead = Buffer.byteLength(partFrame(transferId, MAXIMUM_PARTS, MAXIMUM_PARTS, ""));
  // `overhead` already counts the two quotes around the text.
  const room = maximumFrameBytes - overhead;
  // One pass: add each code unit's escaped UTF-8 size until the next one
  // would not fit. The size of every frame is checked again below.
  const slices = [];
  let start = 0;
  let bytes = 0;
  for (let index = 0; index < payload.length;) {
    const code = payload.charCodeAt(index);
    const pair = code >= 0xd800 && code <= 0xdbff && index + 1 < payload.length &&
      (payload.charCodeAt(index + 1) & 0xfc00) === 0xdc00;
    const units = pair ? 2 : 1;
    const size = pair ? 4 : escapedSize(code);
    if (bytes + size > room) {
      if (index === start || slices.length + 1 >= MAXIMUM_PARTS) return null;
      // Never split a surrogate pair across two parts: a pair moves whole.
      slices.push(payload.slice(start, index));
      start = index;
      bytes = 0;
      continue;
    }
    bytes += size;
    index += units;
  }
  slices.push(payload.slice(start));
  // A message that fits one frame is sent whole, never as parts.
  if (slices.length < 2) return null;
  const frames = slices.map((text, index) => partFrame(transferId, index, slices.length, text));
  return frames.every(frame => Buffer.byteLength(frame, "utf8") <= maximumFrameBytes) ? frames : null;
}

// UTF-8 bytes of one code unit inside a JSON string, as JSON.stringify writes
// it: quote and backslash are escaped, controls use short or \u escapes, and
// a lone surrogate is written as a \u escape.
function escapedSize(code) {
  if (code === 0x22 || code === 0x5c) return 2;
  if (code < 0x20) return code === 0x08 || code === 0x09 || code === 0x0a || code === 0x0c || code === 0x0d ? 2 : 6;
  if (code < 0x80) return 1;
  if (code < 0x800) return 2;
  if (code >= 0xd800 && code <= 0xdfff) return 6;
  return 3;
}

export function validatePartMessage(message) {
  if (typeof message.transferId !== "string" || !TRANSFER_ID.test(message.transferId))
    return "transferId must be 32 lowercase hexadecimal characters.";
  if (!Number.isSafeInteger(message.partCount) || message.partCount < 2 || message.partCount > MAXIMUM_PARTS)
    return `partCount must be an integer between 2 and ${MAXIMUM_PARTS}.`;
  if (!Number.isSafeInteger(message.partIndex) || message.partIndex < 0 || message.partIndex >= message.partCount)
    return "partIndex must be an integer below partCount.";
  if (typeof message.text !== "string" || message.text.length === 0)
    return "text must be a non-empty string.";
  return null;
}

// One message at a time per connection. Parts arrive in order; part 0 starts a
// transfer and discards an unfinished one, so a client that reconnected its
// sender logic never leaves memory behind. Text is bounded by `maximumBytes`.
export class MessagePartAssembler {
  #maximumBytes;
  #transfer = null;

  constructor(maximumBytes) {
    if (!Number.isSafeInteger(maximumBytes) || maximumBytes < 1) throw new RangeError("maximumBytes must be positive.");
    this.#maximumBytes = maximumBytes;
  }

  get pending() { return this.#transfer !== null; }

  // Returns { error } (the transfer is dropped), { complete: text } or {}.
  accept(message) {
    const invalid = validatePartMessage(message);
    if (invalid) { this.#transfer = null; return { error: invalid }; }
    if (message.partIndex === 0) {
      this.#transfer = { transferId: message.transferId, partCount: message.partCount, next: 0, bytes: 0, slices: [] };
    }
    const transfer = this.#transfer;
    if (!transfer || transfer.transferId !== message.transferId || transfer.partCount !== message.partCount ||
        transfer.next !== message.partIndex) {
      this.#transfer = null;
      return { error: "Message parts must arrive in order for one transfer at a time." };
    }
    transfer.bytes += Buffer.byteLength(message.text, "utf8");
    if (transfer.bytes > this.#maximumBytes) {
      this.#transfer = null;
      return { error: `The assembled message exceeds this connection's ${this.#maximumBytes}-byte budget.` };
    }
    transfer.slices.push(message.text);
    transfer.next += 1;
    if (transfer.next < transfer.partCount) return {};
    this.#transfer = null;
    return { complete: transfer.slices.join("") };
  }

  reset() { this.#transfer = null; }
}
