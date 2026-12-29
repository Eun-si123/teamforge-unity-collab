import { validateEnvelope, validateText } from "./protocol.mjs";

// A multi-object selection locks, moves and releases every selected object
// in the same Editor tick. Sent one frame each, a large selection would trip
// the per-connection message rate limit and close the connection. An Editor
// that negotiated realtime batches sends those messages of one tick together
// in a single frame instead (#1143).
//
// The server handles each item exactly as if it had arrived as its own frame,
// in the order given: the same validation, authority checks, durable commit
// and replies. A batch adds no meaning of its own. It is not atomic.
export const REALTIME_BATCH_TYPE = "realtime_batch";

// Only the per-object Transform authority messages and the Hierarchy edits below
// may be batched. Their replies are already addressed by each item's own requestId.
export const REALTIME_BATCH_ITEM_TYPES = Object.freeze(new Set(["lock_request", "lock_release", "transform_update"]));

// Everything that one paste makes comes in one frame, parents first, and so does
// what changed on many selected objects or was deleted with them, so that each object does not wait for
// the answer to the one before it. A built-in shape comes alone, since its
// Collider has to be answered with it. So does what was reviewed after a
// connection was lost, and another order of what stays in a list.
const isBatchedHierarchyEdit = ({ type, kind, primitiveTemplate, expectedHierarchyRevision }) => type === "hierarchy_operation" &&
  !primitiveTemplate && expectedHierarchyRevision === undefined &&
  typeof kind === "string" && (kind === "create_object" || kind === "delete_object" || kind === "reparent_object" || kind === "rename_object" || kind.startsWith("set_"));

// Every batched item still counts toward the message rate limit, at one unit
// per started group of this many items. A frame of up to sixteen items costs
// what one frame always cost; the largest batch costs a fraction of sending
// its items one by one, and the work one frame can ask for stays bounded.
// At 8, releasing a selection of more than 240 objects (a final pose and a
// release each) passed a whole second's 60 units by itself, so the lock
// budget could not grow past 64 safely (#1143). An Editor that still paces
// its moves by 8 items per unit only sends more slowly than allowed.
export const REALTIME_BATCH_ITEMS_PER_RATE_UNIT = 16;

/**
 * The most items one batch may carry: a lock or Transform and a release for
 * every object this connection may lock at once, and never fewer than 16.
 */
export function realtimeBatchItemLimit(config) {
  return Math.max(16, 2 * config.maxLocksPerConnection);
}

/** Rate-limit units one batch of `count` items uses. */
export function realtimeBatchRateWeight(count) {
  return Math.max(1, Math.ceil(count / REALTIME_BATCH_ITEMS_PER_RATE_UNIT));
}

/**
 * The first reason this batch cannot be handled, or null. A batch with any
 * malformed item is refused as a whole before any item is handled, so a
 * client never has to work out which part of a broken frame took effect.
 */
export function realtimeBatchError(message, limit) {
  const requestIdError = validateText(message.requestId, "requestId", 128);
  if (requestIdError) return requestIdError;
  const items = message.messages;
  if (!Array.isArray(items) || items.length === 0 || items.length > limit) {
    return `messages must be an array of 1 to ${limit} realtime messages.`;
  }
  for (let index = 0; index < items.length; index += 1) {
    const item = items[index];
    const envelopeError = validateEnvelope(item);
    if (envelopeError) return `messages[${index}]: ${envelopeError}`;
    if (!REALTIME_BATCH_ITEM_TYPES.has(item.type) && !isBatchedHierarchyEdit(item)) {
      return `messages[${index}]: ${item.type} cannot be sent in a realtime batch.`;
    }
  }
  return null;
}
