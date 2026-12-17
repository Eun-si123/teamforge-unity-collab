# M5 saved Project preview while hosting

Convergence Agent owns `agent/teamforge/m5-host-checkpoint-preview-20261120`
in a separate worktree based on main `65c3bfe9c94d9c59904543b61dd7a6f4ed116326`.
The hourly development task continues independent work. The Guest comparison
and refresh work is tracked in [#578](https://github.com/Eun-si123/teamforge-unity-collab/pull/578).

Host Ready exposes a saved-file review against the exact signed revision that
the current host serves. A separate, owned worker uses the existing transfer
manifest scanner and reports additions, changes, and deletions. The worker
checks the source descriptor, launch settings, and approved pointer around the
scan. The preview has no authority to publish, write shared artifacts, save
Unity assets, or restart the Coordinator and Seed. Stop remains available
during a scan.

The PR tracks exact Node, Unity, and packaged evidence. An active Session's
signed baseline transition remains tracked in [#560](https://github.com/Eun-si123/teamforge-unity-collab/issues/560).

## Opt-in, Linux-only private preparation

The source CLI's existing no-subcommand invocation remains a read-only preview.
Development and review may also explicitly run `prepare-private` with the same
exact baseline pins and an explicit `--max-chunk-bytes` (at most 1 GiB). This
prepares one signed successor in the local user's dedicated per-project slot.
It does not update the approved baseline, publish chunks, start or stop a Host,
change what a Guest receives, or perform a running Session handover.

A successful preparation prints both candidate hashes. Use `read-private` with
the same baseline pins and both `--candidate-manifest-hash` and
`--candidate-descriptor-hash` to verify persisted bytes without writing or
repairing them. If preparation was interrupted after commit and its output
was lost, `recover-private` with the same exact baseline pins authenticates
the one committed slot and its bytes before returning both hashes. This does
not identify a particular attempt or change what is shared. A committed slot is never replaced by another prepare. A
retry only reclaims recognized incomplete chunk staging tied to the same pin
after the process-bound lock is available. Unknown staging is preserved, as is
staging that exceeds the bounded inspection. No deletion or promotion command
is exposed. This does not claim power-loss durability or Windows support.

Use `check-private-current` with the same exact pins and two candidate hashes
as `read-private` to compare its verified bytes with a fresh scan of the saved
Project. A later save can leave the private candidate readable while producing
`checkpoint_source_differs` for this check. Its optional `failure.fileDelta`
counts added, changed and deleted files relative to the candidate (not the
approved baseline); it contains no paths. A mismatch remains a failure even
if no file-level difference is reported. A match is a point-in-time
observation, not a reservation, active Session check, or permission to promote.
Unsaved Editor changes are outside this comparison.
