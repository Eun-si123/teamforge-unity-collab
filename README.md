# TeamForge — Real-time Collaboration for the Unity Editor

**English** · [한국어](README.ko.md) · [Status](docs/STATUS.md) · [How it works](docs/HOW_IT_WORKS.md) · [Contributing](.github/CONTRIBUTING.md) · [Security](.github/SECURITY.md)

![Status: Early Public Preview](https://img.shields.io/badge/status-early%20public%20preview-orange)
[![License: AGPL-3.0](https://img.shields.io/badge/license-AGPL--3.0-blue.svg)](LICENSE)

**TeamForge** (working name) is an open-source tool that lets teammates edit the same Scene in Unity. Move a Cube, rename it in the Hierarchy or change a supported Inspector field and check the result in another Editor. Keep using Git, Git LFS or Unity Version Control for project history.

> [!WARNING]
> **Windows x64 test preview.** General installation is not recommended. [Validation on two physical PCs is still open](docs/STATUS.md). Start with a disposable copy, keep a separate backup and only join projects you trust.

## Where to start

- **Try it with a teammate.** Get the [Windows release ZIP and SHA-256](builds/README.md#current-published-candidate). Open the release’s one-minute guide and known limitations. GitHub’s source ZIP lacks the Launcher. Follow the [Host and Guest steps](docs/deployment.md#normal-packaged-windows-deployment). Install the same exact Unity 6.3 LTS patch on both PCs. Start on a LAN. From separate homes, both the session server and file sender must be reachable, for example over an authorized VPN. There is no automatic relay.
- **Explore on your own.** Watch the [demo](#demo) or read [how an invitation becomes a shared Scene](docs/HOW_IT_WORKS.md). You can [check the source locally](#fresh-clone-validation) without a second PC.
- **Contribute.** Check [open issues](https://github.com/Eun-si123/teamforge-unity-collab/issues) and [work in progress](https://github.com/Eun-si123/teamforge-unity-collab/pulls), then use the [code map](CODEMAP.md) to find the implementation and its tests.

## Demo

![TeamForge live Unity Editor collaboration demo](TeamForge-readme-demo-hq-1280-12fps.gif)

A development capture showing two Unity Editor instances connected through TeamForge and sharing Editor changes in real time. It demonstrates prototype behavior, not production readiness.

[Roadmap](docs/ROADMAP.md) · [Changelog](CHANGELOG.md) · [Discussions](https://github.com/Eun-si123/teamforge-unity-collab/discussions)

## At a glance

The source supports selected Scene, Component, Prefab and asset edits. A change on `main` does not update a ZIP you already downloaded. Check [compatibility](docs/compatibility.md) before choosing a project.

<details>
<summary>See the feature list and current limits</summary>

| Area | Current state |
| --- | --- |
| Connected-user presence | ✅ Prototype exists |
| Selection / Editor awareness | ✅ Prototype exists |
| Transform synchronization | ✅ Prototype exists |
| Same-Scene Hierarchy create/delete/rename/reparent/order | 🟡 Implemented / stabilizing |
| Object Lock / Ownership | 🟡 Implemented / stabilizing |
| Project bootstrap / Collaboration Invite | 🟡 Implemented / stabilizing |
| Direct P2P Project transfer | 🟡 Implemented / stabilizing; direct reachability required |
| Resume, integrity checks, staging, diagnostics, recovery | 🟡 Implemented / stabilizing |
| Windows path resilience / managed short execution path | 🟡 Implemented / stabilizing |
| Collider property collaboration (M1) | 🟡 Bounded collaboration implemented, on by default in the Unity Host flow; see STATUS for package and field evidence |
| Collider add/remove (M2) | 🟡 Bounded component lifecycle implemented, on by default in the Unity Host flow; see STATUS for evidence |
| Shared Unity primitives (M3) | 🟡 Create and share Cube, Sphere, Capsule and Cylinder at the Scene root or under a shared non-Prefab parent. The source also shares stock Plane and Quad in Built-in, URP with package Lit and HDRP with package DefaultHDMaterial. All Hierarchy Editors must support stock surfaces. Custom materials and meshes stay local. Physical two-PC verification remains open. |
| Durable confirmed Session recovery (M4) | 🟡 SQLite-backed recovery implemented, on by default in the Unity Host flow; a changed Baseline started by the bundled Host gets its own store, leaving the previous Session in place; see STATUS for evidence |
| Project checkpoint / refresh (M5) | 🟡 Partial implementation; see STATUS for integration boundaries |
| Inspector, Prefab and asset edits | Selected fields, instance overrides and asset types are shared. Check [current coverage](docs/STATUS.md) for your workflow. |
| General-user packaged alpha | ⏳ Not ready yet |

Current source product version: **`0.5.1`** · Packaged target: **Windows x64** · Current candidate state: **FIELD BLOCKED**

For exact release ID, candidate tag, runtime/protocol identity, field evidence, and remaining release gates, use **[STATUS.md](docs/STATUS.md)** and **[release-contract.json](release-contract.json)**. For packaged artifact and SHA-256 identity rules, see **[builds/README.md](builds/README.md)**.

</details>

## Why TeamForge?

TeamForge did not begin as a public developer-tool project. I was building a Unity game with a friend and started wondering: **what would it look like if two Unity Editor instances could communicate, share useful editing context, and collaborate in real time?**

That question became an experiment we might eventually use ourselves. While building it, I started wondering whether the same idea could also help friends, students, small teams, and indie developers who run into their own collaboration friction.

Version control is extremely useful, and TeamForge is **not intended to replace Git, Unity Version Control, or another version-control / backup system**. It focuses on the awkward moments around close collaboration inside the Editor, such as:

- "Which version of the project do you have?"
- "Can you send me the project?"
- "Did you move that object, or did I?"
- "Are you editing this Scene right now?"
- "Why does it work on your PC but not mine?"
- waiting for project files before another developer can begin working

The experiment is to combine **live Editor collaboration** with **project bootstrap / transfer tooling** while keeping failure, recovery, identity, networking, and trust boundaries visible instead of hiding them behind "magic."

## Intended workflow

In **Window → TeamForge → Collaboration**, the Host reviews and publishes a project snapshot and sends a signed invite. The Guest verifies the publisher and project, receives a separate copy and opens the same saved Scene. Start with an existing shared Cube, move it in each direction without simultaneous edits, then save and reopen. If a change stays pending or is refused, keep both copies and [collect diagnostics](.github/CONTRIBUTING.md#good-bug-and-test-reports) before trying to recover.

## Important current boundaries

TeamForge is still an experimental collaboration layer, not a finished production platform. In particular:

- Only supported edits are shared live. Test the fields and asset types you rely on, especially when scripts recompile or imports affect many files. A connected Editor alone does not confirm that an edit was accepted.
- Optional M4 durable Session recovery restores confirmed supported edits under a new authority epoch. It does not restore old connections/locks or arbitrary offline edits; see STATUS for scope and evidence.
- `P2P` currently means **direct Project Peer payload transfer**. The same PC, LAN, or a managed VPN can provide direct reachability, but TeamForge does not currently provide automatic peer discovery, WebRTC/ICE/STUN/TURN, relay, or automatic Internet NAT traversal.
- The normal end-user path expects packaged runtime/launcher artifacts that are intentionally not committed as canonical source, so the source Git URL is **not a complete end-user installation path**.
- The current Windows Launcher is not Authenticode-signed.
- Arbitrarily deep Windows paths are not a supported promise; the current WP5.1 lineage uses a bounded managed path / short execution-path strategy.
- TeamForge has not completed an independent professional security audit and cannot guarantee safety against every data-loss scenario, malicious peer, implementation mistake, or edge case.

See **[STATUS.md](docs/STATUS.md)** for the full current validation, limitation, and release-readiness record.

## Source and validation

See the [source guide](docs/SOURCE.md) for prerequisites, the [directory map](docs/SOURCE.md#source-tree) for module ownership and [Unity tests](docs/SOURCE.md#unity-tests) for Editor checks. The public checkout excludes generated runtime and Launcher binaries, personal settings and credentials.

### Fresh-clone validation

For an ordinary public source checkout:

```powershell
npm run install:all
npm run validate
npm test
```

`npm run validate` is the **public-source validator** and does not require generated Runtime/Launcher/release-audit files. `npm run validate:release` is the stronger **staged release-candidate validator** and is expected to fail in a normal source checkout where those generated artifacts are intentionally absent.

For source, Server, and Project Peer checks together, install the dependencies above, then use **[Test Lab](docs/TEST_LAB.md)**:

```powershell
npm run testlab -- doctor source core
npm run testlab -- run source core --keep-going
```

`doctor` only checks readiness. `run` executes the batch and writes a `summary.json` with the observed checkout and each result. A local batch does not replace required PR checks, Unity, or field validation. Use `npm run testlab -- plan all-local` to preview broader local checks.

To check edits in the Editor, open **Window → TeamForge → Test Lab → Compare edits between Editors** in both Editors using a package built from the same source. Select the same 1–16 shared objects in one saved Scene, then copy an observation from one Editor into the other. The [four-step batch guide](docs/TEST_LAB.md#compare-selected-edits-between-editors) covers edits, save/reopen and reconnect. This source tool records observations. It cannot establish a complete [two-PC field result](docs/TEST_LAB.md#suggested-one-batch-physical-validation-for-the-next-exact-windows-candidate).

### Automated checks

[GitHub Actions](https://github.com/Eun-si123/teamforge-unity-collab/actions) covers the Server, Project Peer, Windows Launcher and repository checks. The [Unity workflow](.github/workflows/unity-tests.yml) includes 6.3 LTS and an experimental Editor. Check the actual jobs and results for the revision you are testing.

Green CI and automated scanning are useful evidence, but they are not substitutes for independent review or exact physical field validation. The current evidence and remaining two-PC Windows gates are tracked in **[STATUS.md](docs/STATUS.md)**.

## Development history

TeamForge has been developed incrementally from the initial Editor connection prototype through Presence, Transform/Lock synchronization, P2P project bootstrap, Hierarchy synchronization, and later stabilization work.

- **[Changelog](CHANGELOG.md)** — version-history entry point with links to detailed package history
- **[Phase notes](docs/phases/)** — Phase 0 through Phase 4 development records
- **[Work-state notes](docs/work-state/)** — implementation, debugging, hotfix, decision, and handoff notes

Some work-state files began as internal engineering notes and may be rough or superseded by newer documentation. They remain visible so the project's implementation and debugging history can be inspected rather than rewritten into a cleaner story after the fact.

## Help and feedback wanted

I do not want TeamForge to be validated only by the same person who is building it. Help is especially useful in these areas:

- 🧪 **testing and breaking the prototype on disposable projects**
- 🧩 **Unity / C# review**
- 🌐 **networking and P2P review**
- 🔐 **security review**
- 📝 **documentation, UX, and translations**

Start with **[Help wanted: testers, Unity/C# reviewers, networking & security feedback](https://github.com/Eun-si123/teamforge-unity-collab/issues/2)** or **[CONTRIBUTING.md](.github/CONTRIBUTING.md)**. For open-ended questions and ideas, use **[GitHub Discussions](https://github.com/Eun-si123/teamforge-unity-collab/discussions)**.

Early criticism is useful too. Questions I am especially interested in include:

- How do you currently collaborate on Unity projects?
- What part of that workflow causes the most friction?
- Would live Scene / Editor collaboration actually help you?
- Is easier project sharing / bootstrap more valuable than live editing?
- What would make you refuse to use a tool like this?
- What would TeamForge need before you would trust it on a real project?

You can also reply to **[Would you use TeamForge? Early feedback wanted](https://github.com/Eun-si123/teamforge-unity-collab/issues/1)**.

## AI-assisted development transparency

TeamForge is developed using a **human-directed, spec-driven workflow with substantial AI assistance**. I provide project intent, goals, desired behavior, constraints, feedback, test evidence, and final decisions; AI tools assist with requirements, design options, implementation, tests, analysis, and documentation.

This does **not** mean every line was manually written or professionally reviewed by me. TeamForge contains substantial AI-assisted and AI-generated material, and AI output is not treated as automatically correct. Independent review remains important, especially for architecture, race conditions, security, data-loss scenarios, and edge cases.

AI-assisted contributions are welcome as long as contributors meaningfully review, test, and take responsibility for what they submit. See **[CONTRIBUTING.md](.github/CONTRIBUTING.md)**.

## Safety and security

Treat every current TeamForge build as experimental software:

- keep backups
- prefer disposable test projects during early testing
- expect incomplete behavior and compatibility changes
- do not publish credentials, access tokens, invite secrets, or sensitive data in logs
- treat unfamiliar forks and builds as untrusted until you have reason to trust them

Security-sensitive reports should follow **[SECURITY.md](.github/SECURITY.md)**. If GitHub Private Vulnerability Reporting is available, prefer it for sensitive findings.

## Open-source direction and license

TeamForge is an open-source project under the **GNU Affero General Public License version 3 (AGPLv3)**.

The AGPLv3 was chosen because TeamForge is networking software and I want modified covered versions to remain inspectable rather than quietly becoming closed black boxes. Open source makes inspection possible, but it does **not** automatically make a build safe.

**TeamForge was originally conceived, initiated, and developed as a project by [Eun-si123](https://github.com/Eun-si123) / BlackProtogen.** Later contributors and forks should receive credit for their own work as well.

See **[LICENSE](LICENSE)**, **[NOTICE](NOTICE)**, and **[AUTHORS.md](AUTHORS.md)** for the actual project terms and attribution information.

## Repository guide

| Resource | What it is for |
| --- | --- |
| [HOW_IT_WORKS.md](docs/HOW_IT_WORKS.md) | User-action-to-internal-flow explanation: Host, Guest, transfer, realtime edit, reconnect, recovery |
| [STATUS.md](docs/STATUS.md) | Current capabilities, validation, limitations, and alpha readiness gates |
| [release-contract.json](release-contract.json) | Exact current product/release/runtime/protocol identity |
| [builds/README.md](builds/README.md) | Current/superseded packaged artifact classification and hash identity rules |
| [architecture.md](docs/architecture.md) | Current as-built topology and authority/trust boundaries |
| [CODEMAP.md](CODEMAP.md) | Question-to-code navigation for implementation and tests |
| [TEST_LAB.md](docs/TEST_LAB.md) | Named validation scenarios and PASS/FAIL/INCOMPLETE evidence semantics |
| [CHANGELOG.md](CHANGELOG.md) | Version milestones and links into detailed historical engineering records |
| [docs/phases/](docs/phases/) | Phase 0–4 development history |
| [docs/work-state/](docs/work-state/) | Raw implementation, debugging, and stabilization notes |
| [docs/SOURCE.md](docs/SOURCE.md) | Public source tree, fresh-clone validation, and review entry point |
| [ROADMAP.md](docs/ROADMAP.md) | Development direction and future work |
| [CONTRIBUTING.md](.github/CONTRIBUTING.md) | How to test, review, document, or contribute |
| [SECURITY.md](.github/SECURITY.md) | Security expectations and reporting |
| [SUPPORT.md](.github/SUPPORT.md) | Where to ask questions or report different kinds of problems |
| [AUTHORS.md](AUTHORS.md) | Project origin and contributor credit |
| [NOTICE](NOTICE) | Attribution / origin terms accompanying the AGPLv3 license |
| [LICENSE](LICENSE) | GNU AGPLv3 license text |

## Development pace

TeamForge is a **personal open-source project, not a full-time job or a company-backed product**. Development may slow down or pause around school, rest, friends, games, other hobbies, or everyday life.

A quiet period does **not automatically mean the project has been abandoned**. I would rather build TeamForge at a sustainable pace than pretend I can promise constant updates.