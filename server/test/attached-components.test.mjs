import assert from "node:assert/strict";
import { test } from "node:test";
import { AUDIO_SOURCE, RIGIDBODY } from "../src/attached-components.mjs";

const rigidbody = Object.freeze({ present: true, mass: 1, linearDamping: 0, angularDamping: 0.05, useGravity: true,
  isKinematic: false, interpolation: "none", collisionDetection: "discrete", constraints: 0 });
const audioSource = Object.freeze({ present: true, enabled: true, clip: `${"a".repeat(32)}:8300000`, output: "", mute: false,
  bypassEffects: false, bypassListenerEffects: false, bypassReverbZones: false, playOnAwake: true, loop: false, priority: 128,
  volume: 1, pitch: 1, panStereo: 0, spatialBlend: 0, reverbZoneMix: 1, dopplerLevel: 1, spread: 0, rolloff: "logarithmic",
  minDistance: 1, maxDistance: 500 });

const errorOf = (value, field, changes) => value.validateOptional({ [value.field]: { ...field, ...changes } });

test("an added Component holds only the Inspector values Unity can build again (#1143)", () => {
  assert.equal(errorOf(RIGIDBODY, rigidbody, {}), null);
  assert.equal(errorOf(RIGIDBODY, rigidbody, { mass: 1e6, constraints: 126, collisionDetection: "continuousSpeculative" }), null);
  for (const [changes, expected] of [[{ mass: 0 }, /rigidbody\.mass/], [{ mass: Infinity }, /mass/], [{ constraints: 127 }, /constraints/],
    [{ constraints: 1.5 }, /constraints/], [{ useGravity: 1 }, /useGravity/], [{ interpolation: "both" }, /interpolation/],
    [{ present: "yes" }, /present/], [{ velocity: 1 }, /not a Rigidbody field/]])
    assert.match(errorOf(RIGIDBODY, rigidbody, changes), expected);
  assert.equal(errorOf(AUDIO_SOURCE, audioSource, {}), null);
  assert.equal(errorOf(AUDIO_SOURCE, audioSource, { clip: "", rolloff: "linear", pitch: -3 }), null);
  for (const [changes, expected] of [[{ clip: "Assets/Door.wav" }, /clip/], [{ volume: 1.5 }, /volume/], [{ priority: 300 }, /priority/],
    [{ rolloff: "custom" }, /rolloff/], [{ loop: undefined }, /loop/], [{ time: 0 }, /not an Audio Source field/]])
    assert.match(errorOf(AUDIO_SOURCE, audioSource, changes), expected);
});

test("a removed Component keeps no values, whatever JsonUtility wrote beside it", () => {
  const removed = { hasRigidbody: true, rigidbody: { present: false, mass: 0, linearDamping: 0, interpolation: "" } };
  assert.equal(RIGIDBODY.validateOptional(removed), null);
  assert.deepEqual(RIGIDBODY.fieldOf(removed), { hasRigidbody: true, rigidbody: { present: false } });
});

test("the operation and field names follow the Component", () => {
  assert.deepEqual([AUDIO_SOURCE.kind, AUDIO_SOURCE.has, AUDIO_SOURCE.changed], ["set_audio_source", "hasAudioSource", "audioSourceChanged"]);
});
