import { ASSET_REFERENCE } from "./component-value-field.mjs";
import { mergedValues, TYPE_NAME, valuesError } from "./component-edits.mjs";
import { validateEnvelope, validateText } from "./protocol.mjs";

// Values of a Project asset that every Editor already has, such as a Material
// or a ScriptableObject (#1143). The Session keeps only what changed in it:
// which asset ("<asset GUID>:<local file id>") and, per property, the last
// value, in the text form of Component values. An asset has no place in a
// Scene, so its values may refer to other assets only. A property that an
// Editor took out again, such as an override of a Material Variant, is "gone".

const MAXIMUM_ASSETS = 1_024;
// A list of a thousand items has some thousand values, and one put in front changes them all.
const MAXIMUM_ASSET_BYTES = 524_288;
const LIST_BYTES = 49_152;
export const MAXIMUM_ASSET_EDIT_BYTES = 4_194_304;
const KIND_IS_FINE = value => value.kind === "gone" ? value.value === ""
  : value.kind !== "reference" || value.value === "" || value.value.startsWith("asset:");

const bytesOf = entry => Buffer.byteLength(JSON.stringify(entry));

function entryError(entry) {
  if (typeof entry.asset !== "string" || !ASSET_REFERENCE.test(entry.asset)) return "asset must name a Project asset by GUID and local file id.";
  if (typeof entry.assetType !== "string" || !TYPE_NAME.test(entry.assetType)) return "assetType is not a type name.";
  if (!Array.isArray(entry.values) || entry.values.length === 0) return "values must not be empty.";
  return valuesError(entry.values.map(value => value?.kind === "gone" ? { ...value, kind: "text" } : value), "values") ??
    (entry.values.every(KIND_IS_FINE) ? null : "values may refer to other assets only.") ??
    (bytesOf(entry.values) <= MAXIMUM_ASSET_BYTES ? null : `values must be at most ${MAXIMUM_ASSET_BYTES} bytes.`);
}

export function validateAssetEdit(message) {
  return validateEnvelope(message) ?? validateText(message.requestId, "requestId", 128) ??
    validateText(message.userId, "userId", 128) ?? entryError(message);
}

const frozen = (asset, assetType, values) => Object.freeze({ asset, assetType,
  values: Object.freeze(values.map(({ path, kind, value }) => Object.freeze({ path, kind, value }))) });

/** Takes an edit into the Session's assets. Text says why it cannot. */
export function commitAssetEdit(session, { asset, assetType, values }) {
  const prior = session.assetEdits.get(asset);
  if (prior && prior.assetType !== assetType) return "asset_type_changed";
  const next = frozen(asset, assetType, prior ? mergedValues(prior.values, values) : values);
  const bytes = session.assetEditBytes - (prior ? bytesOf(prior) : 0) + bytesOf(next);
  if (bytesOf(next.values) > MAXIMUM_ASSET_BYTES || bytes > MAXIMUM_ASSET_EDIT_BYTES || (!prior && session.assetEdits.size >= MAXIMUM_ASSETS))
    return "asset_edits_limit";
  session.assetEdits.set(asset, next);
  session.assetEditBytes = bytes;
  return null;
}

/** What a joining Editor needs, in lists that each fit a message. */
export const assetEditLists = session => listsOf(session.assetEdits.values());

/** Splits entries into lists that each fit a message. A large one has a list of its own. */
export function listsOf(entries) {
  const lists = [];
  let room = 0;
  for (const entry of entries) {
    const bytes = bytesOf(entry);
    if (lists.length === 0 || bytes > room) {
      lists.push([]);
      room = LIST_BYTES;
    }
    lists.at(-1).push(entry);
    room -= bytes;
  }
  return lists;
}

export function restoreAssetEdits(session, entries) {
  if (entries === undefined) return;
  if (!Array.isArray(entries)) throw new Error("The stored realtime Session has invalid asset values.");
  for (const entry of entries)
    if (entry === null || typeof entry !== "object" || session.assetEdits.has(entry.asset) || entryError(entry) || commitAssetEdit(session, entry))
      throw new Error("The stored realtime Session has invalid asset values.");
}
