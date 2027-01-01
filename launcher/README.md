# TeamForge Launcher

This directory contains the source and tests for the standalone Windows Launcher (Guest receive and Host project setup).

This module README describes **Launcher behavior and trust boundaries**, not current release readiness. Use [STATUS.md](../docs/STATUS.md) for live readiness and [`release-contract.json`](../release-contract.json) for exact framework/runtime/candidate selections.

## Reopen the last received Guest project

Under **Last project sent to Unity**, choose **Open this local project in Unity**
when you want to work on the current copy without receiving it again. No invite,
access code or running Seed is needed. The Launcher checks the stored approval,
signed current revision, local project identity and exact Editor version. It
does not restore a session, hand credentials to Unity, change the current
revision, or replace your edited assets. **Show project folder** lets you inspect
the remembered location if it still exists. If you moved the folder, find it
at its new location yourself; the Launcher does not search for moved copies.
An explicitly opened earlier offline copy is remembered separately under
**Last earlier project opened without joining**. The folder can be copied or
shown in Explorer, including after restarting the Launcher, but this receipt
does not replace the current preference or grant automatic reopening or joining.
If Unity startup cannot be confirmed, **Last Unity startup that needed checking**
remembers the exact folder separately, even after restarting the Launcher.
Check the existing Unity window and save there if available. The folder action
does not launch Unity, and hiding the reminder does not remove the startup
record. If there is no usable Unity window, a new invite received into a
separate Projects folder leaves existing saved edits in the original copy; it
does not recover them automatically. The older-work recovery feature does
not copy saved edits from the current revision.

This is a local launch, not a guarantee that the Editor will make no network
requests. The Launcher leaves Unity's existing project and user settings alone;
for example, the installed package can resume a previously interrupted connection
if its saved resume and auto-reconnect options are both active. Joining using a
fresh invite is still a separate action.

## Host project setup

In the complete extracted release, choose **Hosting? Set up an existing Unity project…**
and select the actual project root (the folder containing Assets, Packages and
ProjectSettings). Close that project's Unity Editor first. The Launcher reviews
the matching package, project version, exact destination and size without
writing to the project. Confirm **Install TeamForge** to add the verified
embedded package under Packages/com.eunsung.teamforge. Choose **Open exact Unity version**
(or select the exact Unity.exe if the standard location is unavailable), wait
for Unity to import the package, then use TeamForge Home. Opening the project
normally in Unity is also supported.

The initial setup action does not change Assets, ProjectSettings, the manifest
or packages-lock.json. The Unity Package Manager may update its lock when it
imports the embedded package. Installation does not automatically launch Unity.
The separate, explicit open action checks the package and project again after
verifying the Editor version; it does not register with Hub, join a session,
carry Guest credentials, or globally install an Editor plugin. A byte-identical embedded
package is a verified no-op; a modified/custom package or a pre-existing
registry/Git/local reference is refused rather than silently replaced. Unity's
[embedded package behavior](https://docs.unity3d.com/Manual/upm-embed.html)
makes installing into the project appropriate for portable Git/Guest workflows.

Keep the complete release's launcher and unity-package folders together. The
Launcher verifies the package against an inventory hash and byte length built
into the executable before copying. It stages on the selected project's volume,
rechecks the project and staged files, and moves the package without replacing
an occupied destination. A cancellation before the final move leaves no newly
installed package; an interrupted process can leave its temporary stage.
This is not a cross-process filesystem lock or proof that Unity imported or
compiled the package; concurrent external editing is not supported. Existing
release/field evidence requirements remain separate.

## Source versus packaged output

A fresh source checkout contains the Launcher project, Runtime loader and tests. Generated packaged output such as `launcher/win-x64/` is intentionally **not committed to the public source checkout** and is not canonical source.

A packaged Launcher contains a self-contained app plus a manifest-pinned Runtime. The normal packaged path does not fall back to system Node/npm, arbitrary PATH executables, project-local runtimes or a source workspace.

## Trusted packaged layout

A packaged candidate is closed over app-owned paths similar to:

```text
win-x64/
  TeamForge.Launcher.exe
  runtime-loader.mjs
  host-package-inventory.json
  Runtime/
    runtime-manifest.json
    platforms/win-x64/node.exe
    platforms/win-x64/private-storage/...
    backend/...
  <self-contained .NET files>
```

The release packaging flow must finalize Runtime content and generated pins/manifests before the Launcher is treated as a valid packaged artifact.

The generated Windows private-storage helper has its own pinned self-contained .NET runtime under the platform directory. The Runtime manifest identifies its executable, protocol, runtime version and every payload file; source and staged verification reject missing, changed, redirected or unlisted content. This packages the owner-local storage primitive, not a Windows M5 activation gate: the helper does not approve a Baseline, replace accepted records or expose a network listener. Its app-root binding selects the fixed private checkpoint directory under Windows Local Application Data and refuses unsafe existing ownership, ACLs and redirected paths; it never repairs or takes over an existing root. The full Windows Host/Editor transition still requires its separate end-to-end evidence.

A development checkout may contain placeholder/generated values that are intentionally insufficient for release-runtime startup. An arbitrary local `dotnet publish` directory is not automatically an official TeamForge candidate.

## Build and focused tests

```powershell
dotnet restore launcher/src/TeamForge.Launcher/TeamForge.Launcher.csproj -r win-x64
dotnet run --project launcher/tests/TeamForge.Launcher.Core.Tests/TeamForge.Launcher.Core.Tests.csproj -c Release
dotnet run --project launcher/tests/TeamForge.Diagnostics.Tests/TeamForge.Diagnostics.Tests.csproj -c Release
dotnet run --project launcher/tests/TeamForge.Launcher.Ui.Tests/TeamForge.Launcher.Ui.Tests.csproj -c Release
dotnet publish launcher/src/TeamForge.Launcher/TeamForge.Launcher.csproj -c Release -r win-x64 --self-contained true --no-restore -o launcher/win-x64
```

Core/Runtime validation is available through `npm run testlab -- plan launcher`
and `npm run testlab -- run launcher`. The separate `launcher-ui` scenario requires
Windows x64 and the .NET SDK; it executes actual STA WPF controls and credential
cleanup handlers, plus real BridgeClient lifecycle/request regressions with a
public synthetic child. CI runs it in the existing Windows Launcher job. Native UI
automation does not establish an exact packaged or physical Host/Guest result.

The exact target framework, SDK/runtime selections and bundled Runtime versions belong to [`../release-contract.json`](../release-contract.json).

A complete packaged candidate additionally requires the repository Runtime/pin/manifest generation and staged-release validation steps described in [SOURCE.md](../docs/SOURCE.md) and the release tooling.

## Language

The window is in Korean when the display language of Windows is Korean, and in English else. Error codes and diagnostics are the same in both. A text of the layout, or one in `Of("…")`, has its Korean in `LauncherLanguage.Korean.cs`; one that is put together has it beside the English in `T(…, …)`. The Core tests name every text that has none.

## Startup behavior on slow Windows PCs

Normal interactive launch permits one Guest Launcher window per Windows logon session. Repeated clicks notify the existing first instance, including while its first window is loading; they do not start another receive operation or transmit invite/access-code data. After the owner closes, a subsequent launch can start normally. The `--self-test-runtime` automation mode stays separate from interactive ownership.

A small startup window appears after the .NET/WPF process initializes but before the full Launcher window is prepared. The startup and bundled-runtime health phases use indeterminate progress, not a fabricated percent. Windows process creation and .NET startup **before WPF can draw** are not measured by the UI; this does not claim an instant response on slow hardware.

Closing the startup window cancels startup and allows a later launch. Once the full Launcher appears, its normal shutdown cleanup applies.

## Runtime integrity boundary

The Launcher verifies the packaged Runtime layout before starting the Guest bridge.

Trust-relevant responsibilities include:

- manifest/layout/hash verification for app-owned Runtime files;
- an explicit allowlisted bridge entry point;
- child-process environment scrubbing/policy;
- absolute verified executable selection;
- bounded NDJSON communication with the Guest bridge;
- no shell-based arbitrary launch path.

Environment convenience must not become a fallback that bypasses the packaged Runtime contract.

Bridge request values cannot replace the NDJSON envelope's reserved `id` or `type`.
That local validation runs before pending-request registration, so a rejected
payload is neither sent nor retained and other in-flight requests remain intact.

## Guest trust and handoff boundary

The Launcher drives the fresh-Guest flow but does not become Project authority.

Before Unity starts, the flow must preserve:

- signed Collaboration Invite/bootstrap validation;
- Project/Owner/Publisher trust review;
- verified receive/staging/activation;
- exact Active Project identity;
- Unity-version/project handoff checks;
- fail-closed handling of mismatched or tampered state.

Invite/access-code values should use bounded IPC rather than being exposed as process command-line arguments or persistent raw logs.

The access-code input is masked by default and provides explicit **Show/Hide**
and **Clear** actions. Hiding retires the cleartext view while preserving the
masked input selected for same-invite retries. Switching windows, collapsing
advanced details or starting receive hides the code automatically. Clear, invite
replacement, retention opt-out and Launcher close forget it. Session retention
remains an explicit checkbox; there is no permanent credential storage or
automatic clipboard copy. `AccessCodeInput.xaml(.cs)` owns presentation;
MainWindow owns invite-scoped lifetime, transient bridge/Unity copies and redaction.

Unity selection/open work is owned by `MainWindow.UnityLaunch.cs`. Each operation
captures its project context and rechecks it after asynchronous validation, probe,
handoff and path stages. Invite/destination replacement cancels old work; late
success or error cannot restore or clear a newer context. Only one Unity selection
or open operation runs per window. Existing-Active opening stays separate from the
Active realtime handoff and never receives its access code or session handoff.

When Receive finds a newer Host-approved Project revision, **Review Project
update** shows the current and proposed revisions, file change counts, and a
short list of changed paths from the signed manifests. Choose **Receive revision**
to fetch the missing verified chunks and activate the new revision. Choose
**Keep current revision** to leave the current revision active. The earlier
Project folder and its local edits stay available after an update. Reopen the
new revision using the Launcher when it is ready. Verification describes the
received revision at activation. Once you work in its Active folder it is a
local working copy; a new revision does not merge your unsent local edits.

**Unity starting is not the same as joining the session.** Wait for Unity to
finish resolving any required packages, importing assets and compiling scripts.
If Unity is still loading or reports a package or compile error, check the
Editor first instead of downloading again. Once it has loaded, check the
collaboration connection in **TeamForge Home**.

The storage selection is a parent folder, not the actual Unity Project root.
After the Editor process starts for a current copy, **Last project sent to Unity**
displays that canonical local revision folder, including after reopening the Launcher.
It may be copied or shown in Explorer. This local preference contains only a
folder path; it does not keep a handoff, authorization, or a ready-to-launch
action. A removed folder is reported when the user tries to show it. The
Launcher starts the Editor directly, not through automatic Unity Hub registration.
For a normally accessible project root, Unity Hub's Projects tab can add an
existing project from its actual folder; use the exact required Editor version.
If the Launcher uses a short execution alias for path compatibility, retain that
verified Launcher workflow instead of assuming direct opening of the long
canonical path will work. Opening a local folder does not join a session.

If automatic Editor verification fails and the Launcher still offers
**Choose Unity executable**, select the exact matching Unity version and open
the verified copy; there is no need to receive it again for that Editor
selection problem. **Open existing verified project (without joining)** after a failed receive
opens the earlier working copy without joining that failed session.

Receive feedback distinguishes transferred bytes from file verification and
Project preparation. When the runtime supplies consistent byte counts, the Launcher
shows how much verified data was reused locally and how much was newly received.
These are unique payload bytes, not network usage including retries.
Verification remains visibly busy after all bytes arrive;
progress alone never enables Unity launch. Non-finite/malformed percentages use
an indeterminate indicator, and queued progress cannot overwrite a confirmed
pause. Diagnostics retain the current verification/paused phase.
`ReceiveProgressPresentation.cs` owns this pure presentation policy; MainWindow
applies it to the WPF controls. Core tests exercise numeric/phase edge cases;
Windows UI tests exercise the actual indicator, status and pause/resume handlers.
Pause/resume acknowledgements apply the requested state, so a runtime event
that arrived first cannot be toggled back by a late acknowledgement.
Only one pause/resume request and one cancellation request may be pending per
receive lifetime. Cancellation remains available while pause is pending and
takes priority over late pause events/ACKs. When receiving ends or starts again,
old control results, errors and already-queued events cannot change the new UI.
Transport failure or close retires controls without an unhandled UI callback.
Cancel during invite/previous-Active inspection stops before the receive starts.
If activation already committed while cancellation was requested, the completed
Project is still validated and offered for manual opening; Unity does not open
automatically. Closing during final validation cannot publish a new ready state.

Closing cancels this operation and waits for its cleanup before final window close.
Unused refreshed handoffs are retired through the existing targeted Core policy;
successful starts retain the handoff for Unity's one-shot consumption. Editor-probe
cancellation terminates/reaps its owned child; the ordinary 45-second probe timeout
is unchanged. Private stage seams use the existing production verification/path/
process policies; gated native tests do not establish actual Unity launch or
physical/package evidence.

## Path-resilience boundary

The Windows flow uses a bounded managed path strategy rather than promising arbitrary path depth.

A TeamForge-owned short execution alias may be used only when policy can prove that it resolves to the expected canonical Active Project and remains valid immediately before launch.

Path shortening must not:

- escape the managed destination;
- weaken Runtime/hash verification;
- change Project trust;
- accept arbitrary external reparse/symlink/junction roots;
- turn an unverified received directory into a valid Unity handoff.

Canonical Active Project identity and Unity-visible execution path are related but distinct concepts.

## Diagnostics / recovery boundary

Launcher diagnostics and recovery actions are bounded, secret-redacted and based on known state.

Two manual diagnostics surfaces are available:

- **Copy diagnostics** — a compact, bounded current-run text summary for quick inspection/paste.
- **Save support bundle** — creates a local ZIP containing a manifest, safe structured state summary, short human-readable summary, and bounded redacted current-run history.

The default support bundle is deliberately **not a dump of the machine**. It does not automatically include raw local paths, raw endpoint addresses, environment-variable dumps, Collaboration Invite contents, Project files, private keys, access credentials, arbitrary process dumps, or unbounded logs. Endpoint troubleshooting retains only coarse classification such as loopback/private/public/DNS plus a useful port where available.

Support bundles are created locally and are **not uploaded automatically**. The manifest records the default privacy boundary so a user can review what the bundle represents before sharing it.

A recovery or diagnostics action must not bypass invite signatures, Project trust, activation, Runtime integrity, path validation or final handoff checks merely to make the workflow continue.

When a remembered Unity startup still needs checking, **Create copy of saved work…** creates a separate copy of the exact current or retained local signed revision without a network session. Save the open Editor first if possible. Choose a separate existing destination outside TeamForge and other Unity Projects. This copies saved Unity content under the existing file-selection policy, not unsaved changes, local settings, caches, excluded files or a full backup; it does not merge revisions. The original project, startup record and current revision selection remain untouched. The operation uses the existing recovery cancellation and cannot overlap a receive. The Launcher shows a confirmed candidate folder only after the committed saved-copy.json report and signed revision name match the returned result. The folder action opens Explorer, not Unity, and requires review before using the candidate. If the filesystem cannot safely create a new report without replacing an existing file, no copy is confirmed; keep the original and select another folder or drive. An incomplete folder may remain. No automatic start or collaboration join is performed.

For a received Project with a retained older revision, **Recover saved work from an older revision…** uses the verified bundled runtime without reconnecting. Save the older Project in Unity first, select its project name and older revision from the verified local list, then choose a separate existing destination outside TeamForge and other Unity Projects. The list shows the current revision used for comparison and requires a fresh selection if either signed identity changes. Manual folder browsing remains available; missing or unavailable entries are reported rather than treated as verified. The Launcher reads the signed identity and existing Guest trust; no hashes or command line are required. The action can be cancelled and cannot overlap a receive. It creates a detached draft, preserves conflicting files separately, and displays actual whole-file changes, Scene/Prefab text-merge counts, remaining conflicts and GUID coverage counts. Scene ID collision proposals are counted separately, retain the original Guest file for review, and do not establish distinct-object intent or complete external reference validity. The offline reference review displays possible GUID/fileID issues, unverified references and scan coverage separately; inspect recovery-review.json for source paths and details. It is not an Editor import or complete dependency check. The scrollable completion dialog offers explicit review-folder, candidate-folder and preserved-files folder actions (the last is available only when that folder exists). Start with recovery-review.txt, a bounded human-readable inventory, or recovery-review.json for detailed evidence. Folder actions are revalidated before opening and never launch Unity. See [Project Peer recovery](../project-peer/README.md#recover-saved-changes-into-a-detached-draft) for limitations, disk requirements and the source CLI. This is not automatic rejoin, semantic merge or a release-readiness claim.

Interrupted receive/shutdown should converge into a handled recoverable state where possible; physical field evidence for current source/candidates is tracked in [STATUS.md](../docs/STATUS.md), not this module README.

MainWindow's first close retires access-code copies and disables workflow input.
Repeated close requests wait for the same BridgeClient cleanup to finish; only
then is final Close dispatched. The existing bridge policy cancels pending requests
with `runtime_shutdown`, allows two seconds for graceful child exit, and terminates
a nonresponsive process tree. Queued bridge UI events and cancellation failures
cannot reopen the closing workflow. Late runtime verification cannot start a child
after close, and shutdown-cancelled startup health cannot mark the UI ready. The
private initialization seam keeps production's pinned verifier and verified
BridgeClient.Start; native tests inject only a public synthetic child.

## Distribution boundary

Code signing, current packaged-platform availability, exact candidate hashes and release-readiness state are distribution facts owned by [STATUS.md](../docs/STATUS.md), [compatibility.md](../docs/compatibility.md), [`release-contract.json`](../release-contract.json), and [`../builds/README.md`](../builds/README.md).

Do not duplicate those changing values here unless they are essential to a source-level explanation.

See [How TeamForge works](../docs/HOW_IT_WORKS.md) for the end-to-end flow, [architecture.md](../docs/architecture.md) for complete topology/trust boundaries, [TEST_LAB.md](../docs/TEST_LAB.md) for named validation scenarios, and [CODEMAP.md](../CODEMAP.md) for file-level navigation.
