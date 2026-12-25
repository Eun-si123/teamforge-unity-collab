import process from "node:process";
import { fail } from "./errors.mjs";
import { CASE_COLLISION_GUIDANCE } from "./orchestrator-contract.mjs";
import { packageMetadataBomMessage } from "./path-policy.mjs";
import { previewHostCheckpoint } from "./host-checkpoint-preview.mjs";

const maximumResponseBytes = 65_536;
const optionNames = new Set([
  "--launch-settings", "--launch-digest", "--project-uuid", "--baseline-revision", "--manifest-hash", "--descriptor-hash",
]);
const failureMessages = new Map([
  ["invalid_host_checkpoint_request", "Use the canonical Project UUID, exact revision and hashes, and a valid private storage limit."],
  ["checkpoint_platform_unverified", "Private checkpoint preparation is currently verified on Linux only."],
  ["host_checkpoint_stale", "The approved Host version changed. Review the current version before trying again."],
  ["invalid_checkpoint_directory", "TeamForge could not verify the private checkpoint directory."],
  ["checkpoint_slot_occupied", "A private checkpoint already exists or is being prepared."],
  ["checkpoint_bundle_occupied", "The selected local bundle folder already exists. Choose a new private folder."],
  ["checkpoint_review_changed", "Saved Project files changed since review. Preview them again before preparing."],
  ["checkpoint_no_saved_changes", "There are no saved changes to prepare."],
  ["checkpoint_storage_budget", "The private checkpoint would exceed the supplied space limit."],
  ["checkpoint_commit_unconfirmed", "The disk result is uncertain. Verify the committed slot before trying again."],
  ["invalid_stored_chunk", "Private checkpoint bytes failed verification; no shared files were changed."],
  ["checkpoint_content_changed", "The saved private checkpoint content failed verification."],
  ["checkpoint_source_differs", "Saved Project files differ from the private checkpoint. Review the saved changes before proceeding."],
  ["invalid_checkpoint_record", "The saved private checkpoint does not match the requested hashes."],
  ["case_collision", CASE_COLLISION_GUIDANCE],
  ["invalid_host_preview_request", "An exact Host baseline is required before checking saved Project changes."],
  ["host_preview_baseline_changed", "The current approved Project changed. Check Host status and review again."],
  ["metadata_too_large", "The saved Project file list is too large to publish. The limit applies to the file list, not the total asset size. Keep your project files and copy diagnostics to report the limit."],
  ["required_packages_manifest_missing", "Check that Packages/manifest.json exists as a regular file and retry."],
  ["required_packages_lock_missing", "Check that Packages/packages-lock.json exists as a regular file and retry."],
  ["invalid_packages_manifest", "Packages/manifest.json must be a readable JSON object."],
  ["invalid_packages_lock", "Packages/packages-lock.json must be a readable JSON object."],
  ["invalid_embedded_package", "Check that each local package has a readable package.json with a valid name and version, then try again."],
  ["source_changed", "A saved source file changed during the check. Wait for any saves to finish and try again."],
  ["invalid_launch_settings_file", "TeamForge could not safely read the active Host launch settings."],
  ["launch_settings_load_failed", "TeamForge could not safely read the active Host launch settings."],
  ["source_project_not_authorized", "The Host launch settings must allow the current Project as a saved source."],
]);

function request(args, additional = [], optional = []) {
  const required = new Set([...optionNames, ...additional]);
  const allowed = new Set([...required, ...optional]);
  const options = new Map();
  for (let index = 0; index < args.length; index += 2) {
    const name = args[index];
    const value = args[index + 1];
    if (!allowed.has(name) || options.has(name) || !value) invalidRequest();
    options.set(name, value);
  }
  const revision = options.get("--baseline-revision");
  if ([...required].some(name => !options.has(name)) || !/^[1-9][0-9]*$/u.test(revision)) invalidRequest();
  return {
    launchSettingsPath: options.get("--launch-settings"),
    launchSettingsDigest: options.get("--launch-digest"),
    projectUuid: options.get("--project-uuid"),
    revision: Number(revision),
    manifestHash: options.get("--manifest-hash"),
    descriptorHash: options.get("--descriptor-hash"),
    ...Object.fromEntries([...additional, ...optional].map(name => [name, options.get(name)])),
  };
}

function invalidRequest() {
  fail("invalid_host_preview_request", failureMessages.get("invalid_host_preview_request"));
}

try {
  const argv = process.argv.slice(2);
  const mode = argv[0];
  let result;
  const reviewed = mode === "prepare-reviewed-private";
  if (reviewed || mode === "prepare-private" || mode === "read-private" || mode === "recover-private" || mode === "check-private-current" || mode === "review-private" || mode === "export-private") {
    const { SHA256_PATTERN } = await import("./constants.mjs");
    const { resolvePrivateCheckpointSlot } = await import("./private-checkpoint-slot.mjs");
    const { checkPrivateHostCheckpoint, exportPrivateHostCheckpoint, preparePrivateHostCheckpoint, readPrivateHostCheckpoint, recoverPrivateHostCheckpoint, reviewPrivateHostCheckpoint } = await import("./host-private-checkpoint.mjs");
    const prepare = reviewed || mode === "prepare-private";
    const recover = mode === "recover-private";
    const exporting = mode === "export-private";
    const input = request(argv.slice(1), prepare ? ["--max-chunk-bytes", ...(reviewed ? ["--reviewed-manifest-hash"] : [])]
      : recover ? [] : ["--candidate-manifest-hash", "--candidate-descriptor-hash", ...(exporting ? ["--bundle-root"] : [])], ["--candidate-slot"]);
    if (![input.launchSettingsDigest, input.manifestHash, input.descriptorHash].every(value => SHA256_PATTERN.test(value)) ||
        !Number.isSafeInteger(input.revision) || input.revision >= Number.MAX_SAFE_INTEGER) invalidRequest();
    const maxChunkBytes = Number(input["--max-chunk-bytes"]);
    const expectedManifestHash = input["--candidate-manifest-hash"];
    const expectedDescriptorHash = input["--candidate-descriptor-hash"];
    if (prepare ? (!/^[1-9][0-9]*$/u.test(input["--max-chunk-bytes"]) || maxChunkBytes > 1024 ** 3)
      : !recover && (!SHA256_PATTERN.test(expectedManifestHash) || !SHA256_PATTERN.test(expectedDescriptorHash))) invalidRequest();
    if (reviewed) {
      input.reviewedManifestHash = input["--reviewed-manifest-hash"];
      if (!SHA256_PATTERN.test(input.reviewedManifestHash)) invalidRequest();
    }
    const slotId = input["--candidate-slot"];
    const directory = await resolvePrivateCheckpointSlot(input, { create: prepare, slotId });
    result = prepare ? await preparePrivateHostCheckpoint(input, { directory, maxChunkBytes })
      : recover ? await recoverPrivateHostCheckpoint(input, { directory })
        : await (mode === "review-private" ? reviewPrivateHostCheckpoint
          : mode === "check-private-current" ? checkPrivateHostCheckpoint : exporting ? exportPrivateHostCheckpoint : readPrivateHostCheckpoint)(
          input, { directory, expectedManifestHash, expectedDescriptorHash, ...(exporting ? { bundleRoot: input["--bundle-root"] } : {}) });
    if (slotId !== undefined) result = { ...result, slotId };
  } else {
    result = await previewHostCheckpoint(request(argv));
  }
  const response = `${JSON.stringify(result)}\n`;
  if (Buffer.byteLength(response, "utf8") > maximumResponseBytes) {
    fail("host_preview_response_limit", "The saved changes report exceeded its display limit.");
  }
  process.stdout.write(response);
} catch (error) {
  // Parser and filesystem error messages can contain source paths or bytes.
  const rawCode = failureMessages.has(error?.code) ? error.code : "host_preview_unavailable";
  const packageFile = rawCode === "invalid_packages_manifest" ? "Packages/manifest.json"
    : rawCode === "invalid_packages_lock" ? "Packages/packages-lock.json" : null;
  const failure = packageFile && error.details?.reason === "utf8_bom"
    ? { rawCode, message: packageMetadataBomMessage(packageFile), reason: "utf8_bom" }
    : { rawCode, message: failureMessages.get(rawCode) ?? "TeamForge could not verify the approved revision and saved source files." };
  // Only the verified saved-source comparison may expose aggregate counts.
  // Path names and the underlying filesystem/parse error stay private.
  const delta = rawCode === "checkpoint_source_differs" ? error.details?.fileDelta : null;
  if (delta && [delta.added, delta.changed, delta.deleted].every(count => Number.isSafeInteger(count) && count >= 0))
    failure.fileDelta = { added: delta.added, changed: delta.changed, deleted: delta.deleted };
  const recovery = rawCode === "checkpoint_commit_unconfirmed" && error.recovery &&
      /^[a-f0-9]{64}$/u.test(error.recovery.expectedManifestHash) && /^[a-f0-9]{64}$/u.test(error.recovery.expectedDescriptorHash)
    ? { manifestHash: error.recovery.expectedManifestHash, descriptorHash: error.recovery.expectedDescriptorHash } : undefined;
  process.stdout.write(`${JSON.stringify({ state: "needs_action", failure, recovery })}\n`);
}
