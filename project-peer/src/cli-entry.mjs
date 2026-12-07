import path from "node:path";
import { fileURLToPath } from "node:url";

// CLI entry seam for the Project Peer bridge modules.
//
// Importing a bridge module must stay side-effect free, so each executable
// starts only when Node was given that exact module file as its script
// argument. The three bridges used the same argv[1] comparison inline; it now
// lives here so the seam is stated once and can be characterized by one test.
//
// This is deliberately the historical comparison, not a stronger check: it
// compares the resolved script path with the module's file URL path, so entry
// through a symlink or an unescaped path spelling leaves the bridge inert. That
// entrypoint behavior is a separate fix (issue #732 territory), not a side
// effect of this extraction.
export function isCliEntry(importMetaUrl, argv = process.argv) {
  return Boolean(argv[1]) && path.resolve(argv[1]) === fileURLToPath(importMetaUrl);
}
