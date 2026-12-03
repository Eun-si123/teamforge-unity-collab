#!/usr/bin/env node
import path from "node:path";
import { fileURLToPath } from "node:url";
import { exportOfflineTransitionCandidate, stageOfflineTransitionCandidate } from "./offline-transition-candidate.mjs";

const HELP = `Usage:
  guest-transition-candidate-cli.mjs export <Host managed root> <new bundle folder> <project ID> <project UUID> <previous descriptor hash> <candidate descriptor hash> <candidate manifest hash>
  guest-transition-candidate-cli.mjs stage <Guest managed root> <Launcher state root> <bundle folder> <previous descriptor hash> <candidate descriptor hash>
Use absolute paths and exact hashes confirmed with the Host. Staging preserves the current Guest selection.
`;
const absolute = value => typeof value === "string" && path.isAbsolute(value) && path.normalize(value) === value;

async function main([command, ...args]) {
  if (command === "--help" && args.length === 0) {
    process.stdout.write(HELP);
    return;
  }
  const paths = command === "export" && args.length === 7 ? args.slice(0, 2) :
    command === "stage" && args.length === 5 ? args.slice(0, 3) : [];
  if (!paths.length || !paths.every(absolute)) {
    process.stderr.write(HELP);
    process.exitCode = 2;
    return;
  }
  const controller = new AbortController();
  const stop = () => controller.abort();
  const options = { signal: controller.signal,
    forbiddenRoots: [path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..")] };
  process.once("SIGINT", stop);
  process.once("SIGTERM", stop);
  try {
    let result;
    if (command === "export") {
      const [managedRoot, bundleRoot, projectId, projectUuid, previousDescriptorHash, candidateDescriptorHash, candidateManifestHash] = args;
      result = await exportOfflineTransitionCandidate({ ...options, managedRoot, bundleRoot, projectId, projectUuid,
        previousDescriptorHash, candidateDescriptorHash, candidateManifestHash });
    } else {
      const [managedRoot, stateRoot, bundleRoot, previousDescriptorHash, candidateDescriptorHash] = args;
      result = await stageOfflineTransitionCandidate({ ...options, managedRoot, stateRoot, bundleRoot,
        previousDescriptorHash, candidateDescriptorHash });
    }
    process.stdout.write(`${JSON.stringify(result)}\n`);
  } catch (error) {
    const code = /^[a-z0-9_]{1,80}$/u.test(error?.code ?? "") ? error.code : "offline_candidate_unavailable";
    process.stderr.write(`Offline candidate preparation did not complete (${code}). Preserve the existing Project and confirm the exact candidate and folder with your Host.\n`);
    process.exitCode = 1;
  } finally {
    process.removeListener("SIGINT", stop);
    process.removeListener("SIGTERM", stop);
  }
}

if (import.meta.main) await main(process.argv.slice(2));
