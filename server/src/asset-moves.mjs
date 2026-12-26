import { isAssetPath, isNewAssetPath, isScenePath } from "./asset-files.mjs";
import { ASSET_GUID, isCodePath, isMediaPath, isPortablePath } from "./asset-media.mjs";
import { validateEnvelope, validateText } from "./protocol.mjs";

// Where an asset is that someone renamed or moved in the Project window during
// this Session (#1143), by GUID. The Session keeps the last place of each, also
// for a file of the Project Baseline, whose contents it does not have. What it
// says of a file's contents stays as it is: this place is the one that counts.

const MAXIMUM_MOVES = 4_096;
const MAXIMUM_AT_ONCE = 50;
export const MAXIMUM_ASSET_MOVE_BYTES = 1_048_576;
// Data whose contents come with the Project Baseline.
const OTHER_DATA = /\.(?:txt|json|xml|ya?ml|csv|md|bytes|html?|shadergraph|shadersubgraph|vfx|spriteatlas|spriteatlasv2|cubemap|flare|guiskin|fontsettings|brush|preset|signal|uxml|uss|tss|inputactions|blend|dae|3ds|max|m[ab]|svg|mp4|m4v|mov|webm|avi)$/i;

const bytesOf = move => Buffer.byteLength(JSON.stringify(move));

// The Project Baseline names its Scene by path, so Scenes stay where they are.
export const isMovedPath = path => isAssetPath(path) && isPortablePath(path) && !isScenePath(path) &&
  (isNewAssetPath(path) || isMediaPath(path) || OTHER_DATA.test(path));

const isMove = move => move !== null && typeof move === "object" && typeof move.asset === "string" && ASSET_GUID.test(move.asset) && isMovedPath(move.path);
/** Scripts go only to Editors that ask their user first, so never in one message with other files. */
export const hasMovedCode = moves => moves.some(move => isCodePath(move.path));
const areDifferent = moves => new Set(moves.map(move => move.asset)).size === moves.length;

/** An empty path forgets the move: where the asset is now comes with the next Project Baseline. */
export function validateAssetMoves(message) {
  const { moves } = message;
  return validateEnvelope(message) ?? validateText(message.requestId, "requestId", 128) ?? validateText(message.userId, "userId", 128) ??
    (Array.isArray(moves) && moves.length > 0 && moves.length <= MAXIMUM_AT_ONCE && areDifferent(moves.filter(Boolean)) &&
      moves.every(move => isMove(move?.path === "" ? { ...move, path: "Assets/a.mat" } : move)) ? null
      : `moves must name 1-${MAXIMUM_AT_ONCE} different assets by GUID, each with a path under Assets.`) ??
    (hasMovedCode(moves) && !moves.every(move => move.path === "" || isCodePath(move.path)) ? "Scripts must be moved in a message of their own." : null);
}

/** "moved", "kept" when all of them are there already, or why the Session cannot take them. */
export function commitAssetMoves(session, moves) {
  const changed = moves.filter(({ asset, path }) => (session.assetMoves.get(asset)?.path ?? "") !== path)
    .map(({ asset, path }) => Object.freeze({ asset, path }));
  if (changed.length === 0) return "kept";
  let { size } = session.assetMoves;
  let bytes = session.assetMoveBytes;
  for (const move of changed) {
    const prior = session.assetMoves.get(move.asset);
    if (prior) bytes -= bytesOf(prior);
    if (move.path !== "") bytes += bytesOf(move);
    size += (move.path !== "") - (prior !== undefined);
  }
  if (size > MAXIMUM_MOVES || bytes > MAXIMUM_ASSET_MOVE_BYTES) return "asset_moves_limit";
  for (const move of changed) {
    if (move.path === "") session.assetMoves.delete(move.asset);
    else session.assetMoves.set(move.asset, move);
  }
  session.assetMoveBytes = bytes;
  return "moved";
}

export function restoreAssetMoves(session, moves) {
  if (moves === undefined) return;
  if (!Array.isArray(moves) || !moves.every(isMove) || !areDifferent(moves) ||
      (moves.length > 0 && commitAssetMoves(session, moves) !== "moved"))
    throw new Error("The stored realtime Session has invalid asset moves.");
}
