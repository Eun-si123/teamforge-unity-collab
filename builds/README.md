# TeamForge build archive

This directory records how packaged TeamForge builds are classified. Large binary archives are **not committed to Git history**; publish them as assets on the corresponding GitHub Release instead.

Current capability/release-readiness claims belong to **[docs/STATUS.md](../docs/STATUS.md)**. This file owns packaged-artifact classification and byte-identity rules. The exact identity of the latest published package is mirrored in [`published-candidate.json`](published-candidate.json) for machine validation so tooling does not need to depend on this Markdown layout.

## Identity rules

TeamForge distinguishes **product/source-line identity** from **byte-level artifact identity**:

- Product version identifies a compatible product line, for example `0.5.1`.
- Release/work-package identity identifies a source/candidate lineage.
- A packaged ZIP is identified by its exact filename plus SHA-256. **If the bytes change, the artifact identity changes**, even when the product version and work-package lineage stay the same.
- A privacy sanitization, metadata correction, bug fix, rebuild or other repack produces a replacement artifact with a new SHA-256.
- Once a ZIP/SHA-256 pair is published as evidence, treat those bytes as immutable. Supersede them rather than silently changing what the hash is supposed to identify.
- A newer source commit does **not** retroactively update an already-published ZIP.
- A packaged candidate and current `main` may share a product/release lineage while still differing in behavior. Claims about packaged behavior must follow the exact source commit and artifact identity used to build those bytes.
- `published-candidate.json` is a machine-readable mirror of the current published candidate identity, not a replacement for Release evidence. It must agree with this section, `docs/STATUS.md`, and the live GitHub Release metadata.

## Current published candidate

Windows x64 test pre-release **r12**, published 2026-12-26 (UTC).

- Product version: 0.5.1
- Release identity: 0.5.1-wp5.1-path-resilience
- GitHub Release tag: v0.5.1-prealpha-wp5.1-r12
- Source/tag commit: a35100dda4658c1cda5e661834a64db4d7413629
- File: Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r12-win-x64.zip
- SHA-256: 29e31f1400686a4007df0e70999cbb4e221be6ebaab5388e4df370ed35421063

The [r12 release](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r12) passed [exact Windows ZIP validation](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51951473831). Verify this digest before extraction. **FIELD BLOCKED**: real two-PC collaboration and recovery are not established by these automated checks.

## Historical r11 and r10

The previous SHA-256-pinned Windows x64 test pre-release is **r11**, published 2026-11-21 (UTC).

- Product version: 0.5.1
- Release identity: 0.5.1-wp5.1-path-resilience
- GitHub Release tag: v0.5.1-prealpha-wp5.1-r11
- Source/tag commit: 5868efe02975aa94b2acd79f5dec39a7b830aa26
- File: Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r11-win-x64.zip
- SHA-256: 28774bccb9fb20da0d72fce38d9bab7645dac1b876de182fbd33ee421170a989
- Readiness: **FIELD BLOCKED**. Exact Windows ZIP validation passed, but newly packaged M1–M4 features have not passed two-physical-Editor Windows acceptance.

The [r11 Release](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed [Exact Release Validation #44869428591](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/44869428591) on the exact ZIP identified above, with hash/manifest verification, fresh Windows extraction under a Korean/space path and packaged Runtime/Launcher tests. GitHub does not lock this pre-release as immutable. Verify the downloaded ZIP against the recorded SHA-256 before treating it as the artifact that passed those checks. This proves the artifact checks that ran, **not** physical two-PC editing, power/network interruption, or real-user onboarding.

**Historical r10** remains immutable at [r10 Release](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r10), source/tag 693d3a9d647f9a511012f1ebba3209834531656e, original SHA-256 01afb269bd6235470bd75d1dda6a6c0119d0e21acea87087fe1115d0cd002f89. Its [Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102) passed for r10 bytes. Earlier r9 and r10 two-PC user reports are historical; exact installed ZIP hashes and the full field-failure matrix were not independently confirmed.

## Historical r10 versus later source

r10 targets 693d3a9d647f9a511012f1ebba3209834531656e. Later source changes on `main`, including post-r10 Launcher single-instance improvements, are **not included** in the immutable r10 ZIP. The r9 source was 8b4f8ec00e452c8901e0a47ba689d7e368d5ba00. The former [r8 Release](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r8) and its SHA-256 `3a003791043c067009250bf59da4d916e75eb6dc1b1ed0e93d54984a2d23eb21` are unchanged historical evidence. Source CI, packaged validation and physical tests retain different evidence boundaries.

Changes on current `main` do not retroactively change immutable released ZIP bytes, and source, packaged and physical evidence must again be treated separately.

## Earlier candidates and superseded builds

The r8 candidate (`Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r8-win-x64.zip`) was superseded by r9 and is retained for reference. Older published candidates remain useful for historical reproducibility and regression investigation; use the **Current published candidate** section above to identify the current download.

Known WP5.1 older/superseded artifact classes include:

- early path-resilience ZIPs superseded because release/verifier identity still referred to the older WP5 line;
- replacement final ZIPs superseded when fresh-extraction validation still carried obsolete project-state assertions;
- `v0.5.1-prealpha-wp5.1-r2`, which predates the PR #81 post-fix packaged candidate;
- `v0.5.1-prealpha-wp5.1-r3`, superseded after exact-release validation exposed stale legacy WP4 release-file requirements and a publisher native-exit-code masking bug;
- `v0.5.1-prealpha-wp5.1-r4`, which remains valid exact historical evidence for its own bytes;
- `v0.5.1-prealpha-wp5.1-r5`, which remains the exact physical-evidence package for the 2026-08-31 field scenarios but is superseded as the latest downloadable candidate by r6 and then r7;
- `v0.5.1-prealpha-wp5.1-r6`, which remains the immutable exact package used for the 2026-10-03 field pass that exposed the Guest retry defect, but is superseded as the latest downloadable candidate by r7;
- `v0.5.1-prealpha-wp5.1-r7`, the immutable exact package and mixed r6/r7 field evidence from 2026-10-03/04; superseded by r8 but retained for historical reproduction.
- any pre-sanitization byte variant replaced for distribution by a privacy-sanitized archive.

If superseded archives are retained in Releases, label them clearly enough that users do not mistake them for the current candidate, and preserve their exact historical hashes where available.

## Historical

`historical/` is for older milestone builds that were valid for their own point in development but are no longer the current candidate. Historical artifacts may be valuable for reproducibility or regression investigation, but are not current supported downloads.

## Storage policy

- Source history belongs in Git commits and tags.
- Current candidate and milestone binaries belong in GitHub Releases.
- Every published binary used as evidence should have an exact cryptographic hash associated with those exact bytes.
- Superseded binaries may be retained when historical/debugging value justifies it, but must be clearly labeled.
- CI-only or disposable builds should normally remain temporary Actions artifacts.
- Do not commit large ZIP/runtime packages under `builds/`; this directory keeps classification metadata only.
