# TeamForge STATUS source-delta review: 2026-12-12 UTC

The English STATUS checkpoint and all 15 published localized STATUS pages describe the same source-only change, without rewriting their historical snapshots.

- #1151 supports Capsule/Cylinder creation and typed Collider data. The three-Editor-version native primitive test verifies creation, adoption of the original Collider and explicit shared deletion. The two primitive shapes are deleted before the later save/reopen sequence; that sequence is not proof that both shapes complete an edit/save/reopen lifecycle. No complete native deletion, real URP/HDRP project, or physical pair claim.
- #1149 previews candidate asset moves, without claiming Unity asset-reference migration.
- #1150 reports counts of saved work when comparison succeeds, not filenames or contents. Detected changes at final pre-activation recheck require a fresh review without replacing the existing project. No automatic merge.
- General native Prefab creation and in-place durable M4-to-M5 rotation remain outside supported scope. r11 is still the latest published ZIP; field gate remains blocked.

A separate review checked the canonical checkpoint against the authoritative source paths and the English, Korean, and Simplified Chinese wording. The remaining locales received an AI-assisted semantic delta checked against the same English note; native-speaker review is not claimed. The 20 homepage manifests have unchanged copy; none describe these exact changes. Only their STATUS source pin and the 15 maintained STATUS page pins advance. Other source pins, untranslated fallback routes, and packaged release evidence are unchanged.
