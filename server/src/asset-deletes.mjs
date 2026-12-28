import { isScenePath } from "./asset-files.mjs";
import { ASSET_GUID } from "./asset-media.mjs";
import { isMovedPath } from "./asset-moves.mjs";
import { validateEnvelope, validateText } from "./protocol.mjs";

// The files that someone deleted in the Project window during this Session
// (#1143), by GUID. Nobody else's file is touched: teammates are told who
// deleted what, and each decides. A file that comes back is taken off the list.

const MAXIMUM_DELETES = 4_096;
const MAXIMUM_AT_ONCE = 50;
export const MAXIMUM_ASSET_DELETE_BYTES = 1_572_864;

const bytesOf = file => Buffer.byteLength(JSON.stringify(file));

// Whoever joins next needs the Scene of the Project Baseline, so Scenes are not part of this.
export const isDeletedPath = path => isMovedPath(path) && !isScenePath(path);

const isDelete = file => file !== null && typeof file === "object" && typeof file.asset === "string" && ASSET_GUID.test(file.asset) && isDeletedPath(file.path);
const areDifferent = files => new Set(files.map(file => file.asset)).size === files.length;

/** An empty path takes the asset off the list: it is back. */
export function validateAssetDeletes(message) {
  const { deletes } = message;
  return validateEnvelope(message) ?? validateText(message.requestId, "requestId", 128) ?? validateText(message.userId, "userId", 128) ??
    (Array.isArray(deletes) && deletes.length > 0 && deletes.length <= MAXIMUM_AT_ONCE && areDifferent(deletes.filter(Boolean)) &&
      deletes.every(file => isDelete(file?.path === "" ? { ...file, path: "Assets/a.mat" } : file)) ? null
      : `deletes must name 1-${MAXIMUM_AT_ONCE} different assets by GUID, each with the path under Assets it had.`);
}

/** What changed, with who deleted it, or null when the Session cannot hold more. */
export function commitAssetDeletes(session, deletes, by) {
  const changed = deletes.filter(({ asset, path }) => session.assetDeletes.has(asset) === (path === ""))
    .map(({ asset, path }) => Object.freeze({ asset, path, by: path === "" ? "" : by }));
  let { size } = session.assetDeletes;
  let bytes = session.assetDeleteBytes;
  for (const file of changed) {
    if (file.path === "") bytes -= bytesOf(session.assetDeletes.get(file.asset));
    else bytes += bytesOf(file);
    size += file.path === "" ? -1 : 1;
  }
  if (size > MAXIMUM_DELETES || bytes > MAXIMUM_ASSET_DELETE_BYTES) return null;
  for (const file of changed) {
    if (file.path === "") session.assetDeletes.delete(file.asset);
    else session.assetDeletes.set(file.asset, file);
  }
  session.assetDeleteBytes = bytes;
  return changed;
}

/** Someone shared the file again. Whoever hears of that takes it off their own list. */
export const forgetAssetDelete = (session, asset) => { commitAssetDeletes(session, [{ asset, path: "" }], ""); };

export function restoreAssetDeletes(session, deletes) {
  if (deletes === undefined) return;
  const isStored = file => isDelete(file) && validateText(file.by, "by", 64) === null;
  if (!Array.isArray(deletes) || !deletes.every(isStored) || !areDifferent(deletes) ||
      deletes.some(file => commitAssetDeletes(session, [file], file.by) === null))
    throw new Error("The stored realtime Session has invalid deleted assets.");
}
