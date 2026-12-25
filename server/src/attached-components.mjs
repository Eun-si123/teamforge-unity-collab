import { assetRule, booleanRule, choiceRule, componentValueField, integerRule, numberRule, removableComponent }
  from "./component-value-field.mjs";

// Components someone adds to, changes on or removes from a shared object
// (#1143). An asset such as the Audio Clip stays in the Project; only the
// reference to it travels.

const rigidbody = removableComponent("a Rigidbody", {
  mass: numberRule(1e-7, 1e9),
  linearDamping: numberRule(0, 1e9),
  angularDamping: numberRule(0, 1e9),
  useGravity: booleanRule,
  isKinematic: booleanRule,
  interpolation: choiceRule("none", "interpolate", "extrapolate"),
  collisionDetection: choiceRule("discrete", "continuous", "continuousDynamic", "continuousSpeculative"),
  // Unity's RigidbodyConstraints bits: freeze position and rotation per axis.
  constraints: integerRule(0, 126),
});

const audioSource = removableComponent("an Audio Source", {
  enabled: booleanRule,
  clip: assetRule,
  output: assetRule,
  mute: booleanRule,
  bypassEffects: booleanRule,
  bypassListenerEffects: booleanRule,
  bypassReverbZones: booleanRule,
  playOnAwake: booleanRule,
  loop: booleanRule,
  priority: integerRule(0, 256),
  volume: numberRule(0, 1),
  pitch: numberRule(-3, 3),
  panStereo: numberRule(-1, 1),
  spatialBlend: numberRule(0, 1),
  reverbZoneMix: numberRule(0, 1.1),
  dopplerLevel: numberRule(0, 5),
  spread: numberRule(0, 360),
  rolloff: choiceRule("logarithmic", "linear"),
  minDistance: numberRule(0, 1e9),
  maxDistance: numberRule(0, 1e9),
});

export const RIGIDBODY = componentValueField({
  field: "rigidbody", label: "Rigidbody", ...rigidbody,
  anyRow: { capability: "supportsRigidbody", ack: "rigidbodyEnabled", code: "rigidbody", words: "Rigidbodies" },
});

export const AUDIO_SOURCE = componentValueField({
  field: "audioSource", label: "Audio Source", ...audioSource,
  anyRow: { capability: "supportsAudioSource", ack: "audioSourceEnabled", code: "audio_source", words: "Audio Sources" },
});
