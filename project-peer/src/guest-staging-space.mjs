// Advisory only for the fresh-tree path: an alreadyActive or verified-orphan
// activation does not materialize another complete Project. totalBytes comes
// from validateManifest; every output file counts even if chunks are cached.
import { statfs } from "node:fs/promises";
import { assertNoRedirectedDirectorySegments, assertOrdinaryLocalPathSyntax } from "./filesystem-safety.mjs";

export function describeGuestStagingSpace(logicalFileBytes, usage) {
  if (!Number.isSafeInteger(logicalFileBytes) || logicalFileBytes < 0)
    throw new RangeError("Expected a validated manifest byte count.");
  const measured = typeof usage?.bavail === "bigint" && usage.bavail >= 0n &&
    typeof usage.bsize === "bigint" && usage.bsize > 0n;
  const available = measured ? usage.bavail * usage.bsize : null;
  // Decimal text preserves the full OS counter in JSON. A comparison with
  // logical bytes is not a guarantee of success (metadata, quotas, other I/O).
  return { logicalFileBytes, availableBytes: available?.toString() ?? null,
    comparison: available === null ? "unknown" :
      available < BigInt(logicalFileBytes) ? "below_payload" : "at_or_above_payload" };
}

export async function inspectGuestStagingSpace(existingStagingRoot, logicalFileBytes) {
  let usage;
  try {
    assertOrdinaryLocalPathSyntax(existingStagingRoot);
    const directory = await assertNoRedirectedDirectorySegments(existingStagingRoot);
    usage = await statfs(directory, { bigint: true });
  } catch {
    // Do not probe cwd, another volume or the parent of a missing mount.
    // Activation still enforces its own path and space requirements.
  }
  return describeGuestStagingSpace(logicalFileBytes, usage);
}
