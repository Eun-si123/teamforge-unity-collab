# TeamForge deployment and rollback

This page describes the **intended packaged Windows deployment and rollback workflow**.

It is a how-to guide, not a release-readiness declaration.

- Current readiness / field gates → [STATUS.md](STATUS.md)
- Exact product/runtime/protocol/candidate selections → [`../release-contract.json`](../release-contract.json)
- Current/superseded packaged artifact identity → [`../builds/README.md`](../builds/README.md) + GitHub Release SHA-256

> [!WARNING]
> Do not use these steps to infer that a particular candidate is ready for an important project. Check [STATUS.md](STATUS.md) first.

## Normal packaged Windows deployment

For a first test, use a disposable project with a saved Scene and keep a separate backup. Install the [same exact Unity 6.3 LTS patch](compatibility.md#unity-compatibility) on both Windows x64 PCs. Start on the same LAN. For separate networks, check [Host network settings](#host-network-settings) before sharing an invite.

1. Follow the exact Release link in the [current build archive](../builds/README.md#current-published-candidate), or select the intended older candidate explicitly for a documented test. Read that release’s quick-start guide and known limitations. Under **Assets**, download the named Windows x64 package and compare its filename with the release record. GitHub's automatic **Source code (zip)** and **Source code (tar.gz)** downloads are not packaged Windows builds. A published pre-release is not a stable release.
2. Before extracting or running anything, compute the ZIP's SHA-256 in Windows PowerShell. Replace the example path with the downloaded ZIP's actual path:

   ```powershell
   Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $HOME 'Downloads\candidate-win-x64.zip')
   ```

   Compare the entire value in the `Hash` column with the SHA-256 published for **that exact filename** on the Release page; uppercase versus lowercase does not matter. If it differs, or if no matching published hash is available, stop. Do not extract or launch that download.
3. Extract the complete ZIP into a new, short local folder you can write to. Leave the old installation separate; do not extract over it or copy individual files between candidates.
4. **Host.** Close Unity. Copy the extracted `unity-package/com.eunsung.teamforge` folder to `Packages/com.eunsung.teamforge` inside the test project. Do not overwrite an existing package. Open the project, save the Scene and open **Window → TeamForge → Collaboration**. Select **Start Collaboration**. Review what will be shared before choosing **Publish & Start** or **Start Existing Baseline**, as offered.
5. **Invite.** At **Host Ready**, use **Copy Guest Launcher Invite**. Send the signed invite privately and share the access code through a separate channel.
6. **Guest.** Open `launcher\win-x64\TeamForge.Launcher.exe` in the extracted package. Keep the adjacent `Runtime` directory in place. Paste the invite, select **Preview invite** and confirm the owner, publisher and project with the Host. Stop if they differ from what you expected.
7. Choose a new empty destination. If the Host supplied an access code, enter it under **Advanced / Technical Details**. Select **Receive and open in Unity** and allow time for transfer and import. For older packages, follow the corresponding release notes.

### Check the first shared edit

Open the same saved Scene in both Editors. Start with a Cube already present in that Scene. Move it on the Host and confirm the Guest sees the new position. Release the selection before the Guest moves it back; confirm the Host sees that change. Save and reopen both copies and compare. If this basic test succeeds, try creating a Cube and repeat the comparison. Keep using your normal Git or backup workflow. If the Editors disagree or an edit stays pending or is refused, preserve both copies and [report the steps and redacted diagnostics](../.github/CONTRIBUTING.md#good-bug-and-test-reports). Omit invites, access codes and private paths.

Generated packaged Launcher/Runtime output is a release artifact and is intentionally absent from a normal public source checkout.

Normal packaged Host/Guest operation should not depend on a caller working directory, a source workspace or arbitrary system Node/npm fallback.

## Host network settings

The Host flow separates:

- **Coordinator listen address** — local bind/interface selection;
- **Host address (Guests connect here)** — the Host's advertised origin, reachable from each Guest machine; never enter a Guest PC's own address;
- **Project Peer Seed endpoint** — direct Project payload source reachable by the Guest.

A remote two-PC invite must not advertise wildcard/unspecified/loopback destinations as if they were reachable Guest endpoints.

Non-loopback listening requires authentication according to current policy. Firewall and LAN/VPN routing must allow the intended Coordinator and Seed endpoints.

**Current source conveniences (not a guarantee in previously published artifacts):** A first LAN Host without an existing secret can explicitly approve generation of a cryptographically random access code within Unity; existing codes are never silently rotated. Reveal and clipboard copy require direct user action and carry the risk of disclosing the reusable credential. Under Manual connection settings, **Detect / choose Host network address** offers a preferred-route suggestion and an explicit list of active Host IPv4 adapters, including VPNs. Selecting an adapter only changes the advertised origin: it does **not** prove the Guest can reach the Coordinator/Seed, configure a tunnel, or bypass the authenticated LAN policy. If a previously typed Host origin is invalid, selection uses the documented default port `5080` rather than guessing the missing IP. VPN/public exposure still requires correct external routing and the existing security checks. Explicit unauthenticated trusted-LAN mode and one-paste scoped join capabilities remain design work, not implemented.

Current source keeps one remembered exact Seed port per local Unity Project, defaulting to TCP `5091`. If that preferred port is occupied by an unverified/other listener, TeamForge leaves that listener untouched and asks the OS to bind one available fallback port; the actual bound port becomes the next preferred port.

On Windows, TeamForge-managed firewall onboarding uses only two named inbound rules: the current Coordinator TCP port and the actual bound Seed TCP port. Both are limited to the Private profile and `LocalSubnet`; changing the Seed port replaces the named Seed rule instead of accumulating old ports. **Remove LAN firewall rules when Host stops** is enabled by default: after TeamForge proves its Host lifecycle is idle, it removes those two named rules. Turn the option off to keep the narrow rules for faster restart; the listeners still close, but another program that later binds the same port could benefit from the retained inbound allowance. Automatic cleanup cannot run after an abrupt Unity/Windows termination. **Manual connection settings → Remove TeamForge LAN firewall rules** remains available after Host stop, and administrator approval is requested only when named rules are actually present.

Current TeamForge does not provide automatic Internet NAT traversal, relay, discovery or silent transport fallback.

## Invite handling

Use the normal signed **Collaboration Invite** produced by Host Ready for a fresh Guest.

The access code is shared separately from the Invite.

A lower-level realtime-only/session-only value is not a substitute for the complete fresh-Guest bootstrap contract.

Do not edit signed invite content manually and assume it remains trusted.

## Guest receive / activation

The packaged Guest flow should preserve the following order:

1. validate the bootstrap/Invite structure and signatures;
2. validate Project/Owner/Publisher identity/trust;
3. receive Project content through the direct Project Peer transfer path;
4. verify manifests/files/chunks and filesystem/path policy;
5. stage content without replacing the previous known-good Active revision;
6. activate only after full verification;
7. revalidate the exact Unity handoff/project path before launch.

A partially received or unverified Project should not become the current Active Project merely to make the workflow continue.

## Windows path handling

Keep normal extraction and managed Project destinations reasonably short.

Current path-resilience can use an approved TeamForge-owned short execution path when the canonical Project identity can be proven. This does not authorize arbitrary external symlinks/junctions/reparse points or bypass the managed destination/trust model.

Arbitrarily deep Windows paths are not a supported promise.

## Developer source execution

Source developers should follow [SOURCE.md](SOURCE.md) instead of treating the packaged deployment steps as a source-build guide.

Typical source validation starts with:

```powershell
npm run install:all
npm run validate
npm test
```

Exact supported tool/runtime selections belong to `release-contract.json`.

## Update

Before updating:

- stop collaboration cleanly when practical;
- back up important Unity Project/Scene/`.meta` state;
- identify the exact replacement artifact and verify its hash;
- keep the packaged Server/Project Peer/Unity package/Runtime/Launcher set together;
- review release/status notes for changes that affect compatibility or trust.

Do not hand-copy individual generated binaries, manifests or Runtime pins between candidates.

If the update changes Project/Publisher identity or a trust-boundary contract, require the explicit review path rather than silently preserving an incompatible binding.

### Changing the Unity Editor version

Changing the Editor is separate from updating TeamForge. In current source, an already-shared Project remains bound to the exact Editor version recorded in its verified descriptor. Opening the Host source in a different Editor patch can change `ProjectSettings/ProjectVersion.txt`; TeamForge then refuses to prepare a new publication while that version differs from the descriptor. It does not migrate the existing share. The descriptor repair command restores approved metadata for the same version; it is not an Editor migration tool.

Before changing Editors, stop collaboration cleanly and keep a complete private backup of the original Project and any local recovery records. Keep the existing shared Project on its original Editor. To evaluate a different Editor, create a fresh disposable Unity Project in that Editor and validate it as a new share with its own trust review. Do not copy the existing Project identity or its recovery records into the test Project. Do not edit the version marker or signed metadata to make an in-place upgrade pass. This procedure does not carry pending edits or trust into a new Project, and is not evidence for any particular packaged candidate.

## Rollback

Rollback only to a **complete previously verified artifact set**.

- stop current collaboration;
- preserve relevant logs/evidence if investigating a regression;
- restore the complete older artifact rather than mixing files;
- retain Project Owner/trust material only according to the documented compatibility/trust contract;
- confirm the old artifact is compatible with the Project state you intend to reopen;
- do not treat rollback as a way to bypass an activation/baseline mismatch.

Immutable Active Project revisions should remain preferable to destructive in-place replacement where the implemented flow supports them.

## Failure / recovery expectations

- A failed update or transfer should preserve the previous verified Active Project when possible.
- A process/network interruption should fail visibly and resume/recover only through a validated state transition.
- Server restart currently does not imply durable old-session authority recovery; see [STATUS.md](STATUS.md) for the current persistence boundary.
- Exact physical field evidence applies only to the artifact/source and scenario actually tested.

### Before clearing Unity's Library

Do not clear `Library` while there are unconfirmed edits you may still need to recover. TeamForge currently keeps local recovery records for unconfirmed Transform, Hierarchy and Collider edits under `Library/TeamForge`. Unity can regenerate its cache, but that does not recreate those records.

If a cache rebuild is necessary, close Unity first and keep a private backup of the original workspace, including the actual `Library/TeamForge` recovery folder. Its location is relative to Unity's working directory, which can differ from the Project folder. If you cannot find it where you expect, do not treat the backup as complete or clear the cache. Keep it separate from shared Assets and do not apply it to a different Project or Session. This backup is not a supported migration or a substitute for Server persistence of confirmed edits. For the open storage and migration work, see [#656](https://github.com/Eun-si123/teamforge-unity-collab/issues/656).

The local hierarchy alias snapshot (hierarchy-ids-v1.json) is limited to 16 MiB on disk. An existing larger file is not loaded or overwritten; a new snapshot that exceeds the limit is not written. Keep the original private file and diagnostics for recovery. Restarting Unity will not reduce the file, and deleting it is not a migration. Aliases accumulate across Scenes, so this byte limit is independent of the server's live object count.

## Release evidence boundary

Source CI, Unity automation, package validation and physical field testing are separate evidence classes.

Before calling a packaged release dependable, use [STATUS.md](STATUS.md) to confirm that the intended exact artifact has completed the required physical/user-facing gates rather than inferring readiness from source tests alone.
