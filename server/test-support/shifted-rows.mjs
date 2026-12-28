import assert from "node:assert/strict";

/** The rows an Editor makes of `siblingShifts` from those it had before the message. */
export function shiftedRows(rows, message) {
  const shifts = message.siblingShifts ?? [];
  const shifted = shifts.length === 0 ? [] : [...rows].flatMap(row => shifts
    .filter(shift => row.sceneId === message.sceneId && row.parentObjectId === shift.parentObjectId &&
      row.siblingIndex >= shift.first && row.siblingIndex < shift.first + shift.count)
    .map(shift => ({ ...row, siblingIndex: row.siblingIndex + shift.by, hierarchyRevision: message.serverRevision })));
  assert.equal(shifted.length, shifts.reduce((count, shift) => count + shift.count, 0), "every shifted sibling is known");
  return shifted;
}
