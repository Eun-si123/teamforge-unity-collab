# TeamForge repository scripts

These scripts support development, validation, packaging, and the generated project website. Prefer the documented entry points below instead of invoking internal helpers blindly.

## Common developer entry points

- `teamforge.ps1` — Windows development helper for server, install, test, smoke, verify, and related workflows.
- `windows/` — small Windows convenience wrappers that call `teamforge.ps1` by script-relative path.
- `run-unity-tests.sh` — Unity test helper for automation/Linux; requires Python 3 and fresh passing NUnit XML with executed tests. Each invocation retains its own artifacts under `artifacts/unity-tests/run.*` and prints their paths, isolating concurrent runs. Wrapper regressions: `python3 -m unittest discover -s scripts -p test_run_unity_tests.py` (synthetic Editor only).
- `verify-wp6-editmode-results.py` — WP6 EditMode source-to-NUnit execution evidence gate. The primary Unity CI job runs it against **this runner's exact** `editmode-results.xml` after GameCI. It discovers every WP6 `[Test]` from current C# sources and requires exactly one passing NUnit result per method (and consistent suite counts), rejecting skipped, removed, duplicated or missing tests even when GameCI's overall result says green. Supports older branches with no WP6 test classes. Proven on the actual 2026-11-09 three-version primary Unity artifacts: **31/31 WP6 source-declared tests passed in each version**; entire runs respectively 540/543, 539/543 and 539/543 passed. Regression fixtures: `python3 -m unittest discover -s scripts -p test_verify_wp6_editmode_results.py`.
- `test-lab.mjs` — lists, plans, validates, and runs named validation scenarios from `test-lab.json` without pretending external/manual lanes passed.
- `field-two-pc.mjs` — Host-controlled, SSH-invoked Windows Guest test for real physical LAN Direct Peer authentication, chunk integrity and verified resume (source-level only; not Unity/Launcher field evidence).
- `field-realtime-two-pc.mjs` + `field-realtime-guest.mjs` — Windows Host Unity EditMode and authenticated physical-LAN Guest Node collaboration runner. Reuses existing Unity authority/lock E2E and CI peers; **does not run Unity on the Guest**.
- `classify-change.mjs` — classifies changed paths into risk and recommended validation lanes using `quality-gates.json`.
- `agent-workqueue.mjs` — read-only live GitHub Issue/PR triage, claim checks and audit snapshots; `npm run agent:queue -- plan`, `npm run agent:queue -- check --issue N`, `npm run agent:queue -- audit`. A scheduled [hourly GitHub Actions audit](../.github/workflows/agent-workqueue-audit.yml) collects a job summary and JSON artifact; no code mutation or LLM development is performed. Regression: `npm run test:agent-queue`. See `docs/AGENT_WORK_QUEUE.md`.
- `validate-engineering.mjs` — validates the engineering-process / quality-gate contract.
- `validate-documentation.mjs` — validates documentation ownership, governance, and local Markdown links.
- `status_source_delta.py` — `npm run status:live` compares checkout HEAD with the last `docs/STATUS.md` edit, reporting runtime/release-path commits and changed files. GitHub quality gate publishes the read-only result to its job summary. A shallow checkout reports UNKNOWN rather than a false zero when the history boundary obscures the last STATUS edit or later source commits; deepen only as needed. This never turns source changes into physical validation or release readiness; `npm run test:status-live` checks the classification and failure cases.
- `validate-published-candidate.mjs` — reads exact candidate identity from `builds/published-candidate.json`, checks the current human-facing build/status summaries, and with `--live` compares it against the newest packaged GitHub pre-release.
- `validate-public-source.mjs` — validates an ordinary public source checkout.
- `validate-workflows.mjs` and `validate-workflows.test.mjs` — check GitHub Actions for explicit permissions, immutable action references, bounded job runtimes, unsafe `pull_request_target` usage, and dangerous cache overrides. The Authority Chaos Stress workflow explicitly uses static `cache-mode: read` (no cache saves even for trusted pushes); standard CI and Unity Tests retain GitHub's event-derived secure defaults. Negative regression fixtures reject explicit write-capable workflow/job cache modes on low-trust workflows.
- `validate-repository.mjs` — validates a fully staged release-candidate tree; it is not the normal fresh-clone validator.

## Test Lab

Test Lab is an orchestration layer over existing tests and validators. Its scenario definitions live in `test-lab.json`.

Useful commands:

```powershell
npm run testlab -- list
npm run testlab -- plan all-local
npm run testlab -- run source
npm run testlab -- run launcher
npm run testlab -- run all-local
npm run testlab:validate
npm run test:testlab
```

Successful command logs are discarded by default; failed command logs are retained with a size cap. `--keep-logs` retains successful command logs for focused debugging. External/manual steps such as Unity/field evidence remain `INCOMPLETE` until their real environment supplies evidence.

See `docs/TEST_LAB.md` for scenario and evidence semantics.

## Runtime and release tooling

New release automation should use these **WP-neutral entry points**:

- `build-launcher.mjs` — current Launcher build entry point.
- `verify-launcher.mjs` — current Launcher verification entry point.
- `stage-release.mjs` — current release staging entry point.

The current implementation of those entry points delegates to historical WP4-named implementation files while the internals are migrated. The old names remain compatibility implementation details; do not create new work-package-specific entry points for WP6/WP7-style work.

Other release/runtime helpers include:

- `build-runtime-bundle.mjs` / `verify-runtime-bundle.mjs` — build and verify packaged Runtime contents.
- `verify-current-release-archive.ps1` — verifies an exact candidate ZIP/manifest/file-hash layout.
- `validate-repository.mjs` — validates a fully staged release tree including generated evidence.
- `builds/published-candidate.json` — small machine-readable record for the currently published package identity (tag, source commit, ZIP filename and SHA-256). Human wording can evolve independently as long as it still reflects these values.
- `validate-published-candidate.mjs` — guards the repository-facing published-candidate record. The normal mode checks the machine-readable record against the current build/status summaries; `--live` also checks the newest GitHub pre-release containing a `Unity-TeamForge-*.zip` asset, including tag, source commit, ZIP filename, GitHub-reported SHA-256 digest, and `.sha256` sidecar.

The repository check also verifies each published localized STATUS overview against the exact tag/commit/ZIP/hash, its source-commit candidate label, and the first field-test package selection. Historical evidence remains separate; passing these identity checks does not prove semantic translation equivalence. Run `npm run test:published-candidate` for drift rejection fixtures.

Use `npm run validate:published-candidate` for the repository-only check and `npm run validate:published-candidate:live` when network access to GitHub Releases is available. `.github/workflows/published-candidate-drift.yml` runs the live comparison on relevant PRs/main changes, release publication/edit events, and a daily fallback schedule so a newly published candidate cannot silently leave the machine record / human summaries pointing at the previous package.

The live check uses GitHub's versioned REST JSON API rather than scraping github.com HTML, so normal web UI/layout changes do not affect it. If GitHub changes the API contract or stops exposing an expected digest, the check fails closed instead of silently accepting unknown metadata.

## Website, search, and LLM discovery

- `build-agent-web.py` — enriches the generated Pages site with current project/search metadata.
- `build-repository-manifest.py` — generates the exhaustive source-commit-pinned tracked-file inventory.
- `build-sitemap.py` — generates crawler-facing sitemap data.
- `build-update-feeds.py` / `add-update-feed-discovery.py` — generate/advertise RSS/Atom updates and run the final Pages discovery post-processing pass.
- `llms_v2.py` — generates page-level `index.md` mirrors, advertises `llms.txt` with `rel="describedby"`, advertises Markdown page variants with `rel="alternate" type="text/markdown"`, and validates the v2-compatible `llms.txt` structure.
- `render_doc_pages.py` — renders selected canonical Markdown documents as normal HTML pages.
- `verify-agent-site.py` — validates generated search/agent outputs and internal discovery links.

The v2 helper is additive: existing `.txt` mirrors and `llms-full.txt` remain available for older or simpler clients. GitHub Pages cannot set per-resource HTTP `Link:` headers in this build, so v2 discovery is expressed with standard HTML `<link>` relations on generated HTML pages.

## Engineering workflow

For substantial changes, read `docs/ENGINEERING_GUIDE.md` and use `docs/templates/CHANGE_PLAN.md` when a written plan helps.

Examples:

```powershell
npm run classify:change -- server/src/index.mjs project-peer/src/filesystem-safety.mjs
npm run validate:engineering
npm run testlab:validate
npm run validate:docs
npm run validate:published-candidate
npm run validate:workflows
```

Path classification is a routing aid. It does not prove that the required Unity/chaos/release/field evidence passed.

For supported developer commands, start with the root `package.json`, `docs/SOURCE.md`, `docs/TEST_LAB.md`, and `.github/CONTRIBUTING.md`.

## Local website preview

After building `.pages-site` with the Pages workflow command, run `npm run dev`.
The dependency-free static preview server rewrites production site links only in
local responses, so navigation stays within the preview. Production output keeps
its canonical URLs. `site/index.html` and `site/site-theme.css` own product layout
and shared styling; `render_doc_pages.py` owns generated reading-page chrome.

### Website experience checks

`python3 scripts/verify-site-experience.py .pages-site` checks all generated human
routes for one page title, local links/fragments/assets, required landing targets,
and user-controlled evidence video. Pages CI runs this beside the existing
discovery validator. `node --test site/locale-picker.test.mjs site/i18n.test.mjs`
checks locale selection policy and the locale registry (not Unity product
evidence). Full visual/browser QA remains necessary for layout changes.
