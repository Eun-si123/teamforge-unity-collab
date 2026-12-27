/**
 * An object made, deleted or moved among many renumbers all the siblings
 * behind it. An Editor that has their rows is only told by how much (#1143):
 * `count` of them, from the one that was at `first`, are `by` places further.
 */
export const FEWEST_SHIFTED = 8;

const onlyMoved = (before, after) => before !== undefined && before.siblingIndex !== after.siblingIndex &&
  before.parentObjectId === after.parentObjectId && before.objectId === after.objectId;

/**
 * The applied message with shifts in place of rows, or null when it would not
 * be smaller. `before` finds the row an object had, and `sameOtherwise` tells
 * whether two rows differ in nothing but their place.
 */
export function withSiblingShifts(applied, before, sameOtherwise) {
  if (applied.changedObjects.length < FEWEST_SHIFTED) return null;
  const changedObjects = [];
  const shifted = [];
  for (const row of applied.changedObjects) {
    const previous = row.objectId === applied.objectId ? undefined : before(row);
    if (onlyMoved(previous, row) && sameOtherwise(previous, row)) {
      shifted.push({ parentObjectId: row.parentObjectId, first: previous.siblingIndex, by: row.siblingIndex - previous.siblingIndex });
    } else {
      changedObjects.push(row);
    }
  }
  if (shifted.length < FEWEST_SHIFTED) return null;
  shifted.sort((left, right) => left.parentObjectId.localeCompare(right.parentObjectId) || left.first - right.first);
  const siblingShifts = [];
  for (const row of shifted) {
    const last = siblingShifts.at(-1);
    if (last?.parentObjectId === row.parentObjectId && last.by === row.by && last.first + last.count === row.first) last.count += 1;
    else siblingShifts.push({ parentObjectId: row.parentObjectId, first: row.first, count: 1, by: row.by });
  }
  return { ...applied, changedObjects, siblingShifts };
}
