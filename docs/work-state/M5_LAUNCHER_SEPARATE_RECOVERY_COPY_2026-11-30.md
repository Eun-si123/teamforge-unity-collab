# M5 Guest Launcher separate signed recovery copy

Base: Draft #684 f1cca3f. Scope: connect the existing offline separate-copy implementation to the Guest Launcher, without changing the original Active, trust, handoff, journal, or collaboration authorization.

## Workflow

Save and close Unity and stop competing writers. Choose the existing managed Projects folder, select **Create separate recovery copy…**, paste the Host's exact transition inspection request, and select previous or candidate signed version. Choose an existing local recovery parent outside the original managed root, Launcher state and private Runtime. No fresh invite is required.

The verified bridge previews the target using the existing recovery engine with approval declined: no output directory is created. It checks current signed Active and trust, cached target descriptor/manifest, and target chunks. The Launcher validates the exact scoped preview and displays the version, descriptor, file count, byte count, original saved-manifest state and destination. Only an explicit affirmative local review requests creation. The bridge repeats verification and compares the entire reviewed summary, including the observed Active descriptor; differing summaries decline without creating a copy. The existing engine additionally rechecks the source and destination across its approval boundary.

A new unique teamforge-recovery-* directory receives the selected signed baseline. Original local changes remain in their original location; the separate copy is not a backup of local or unsaved changes. Incomplete copies are preserved and identified, not automatically removed or opened. The response is local-only; Launcher validates the returned location against the chosen parent. Shutdown signals the copy worker to abort; a process interruption may still leave partial artifacts. No distributed writer lock or independent proof that all Editors stopped is claimed. This preview is not Host authorization; it is a local review of cached signed content, and it is not a signed participant receipt. No rebind, launch, rollback, or collaboration resume is authorized.

## Validation

- Seven focused recovery tests passed, including two real Guest bridge cases for no-write preview, dirty-work preservation, stale or altered review refusal, forbidden output root, separate signed copy, and overlap exclusion. Existing direct tests cover retained files, distinct copies, and partial copy on chunk loss.
- Full Server: 559 passed, 0 failed.
- Full Project Peer: 775 passed, 0 failed, 6 environment skips (781 total).
- Launcher Core on Linux with installed SDK 10.0.115: 54/59 vs unmodified f1cca3f 53/58. Same five existing Windows-specific failures. New review and result validation passed.
- Windows WPF Launcher and UI-test projects cross-built without errors or warnings. Native Windows UI execution and pinned SDK 10.0.303 are not verified locally.
- Peer syntax, engineering, docs, workflow and public-source validation passed. Draft / FIELD_BLOCKED remains. Native Unity, physical two-PC, packaged runtime and explicit user-facing rebind/reconciliation remain separate.
