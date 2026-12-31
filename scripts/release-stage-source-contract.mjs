import assert from "node:assert/strict";

export const excludedSourceDirectories = new Set([
  ".git", ".agents", ".codex", ".vs", ".vscode", "Library", "Temp", "Logs", "UserSettings",
  "node_modules", "obj", "bin", "work", "validation-output",
  "test-results", "artifacts",
]);

// The package inventory and final staging must describe the same file set.
export function includeReleaseSourceEntry(relative, isDirectory, allowGeneratedRuntime) {
  const runtimeDependency = /^(?:unity-package\/com\.eunsung\.teamforge\/Runtime~|launcher\/win-x64\/Runtime)\/backend\/(?:server|project-peer)\/node_modules(?:$|\/ws(?:$|\/))/u
    .test(relative);
  if (relative.split("/").includes("node_modules") && !(allowGeneratedRuntime && runtimeDependency)) return false;
  const name = relative.split("/").at(-1);
  return !(isDirectory && excludedSourceDirectories.has(name) && !(allowGeneratedRuntime && runtimeDependency));
}

// Keep this list aligned with the current public-source contract. Historical WP4/WP5
// release-only evidence files that are no longer part of the public repository must
// not be resurrected as release requirements.
export const sourceSpecs = [
  ".editorconfig", ".gitattributes", ".gitignore",
  "AGENTS.md", "AUTHORS.md", "CHANGELOG.md", "CODEMAP.md", "LICENSE", "NOTICE",
  "README.md", "README.ko.md", "TeamForge-readme-demo-hq-1280-12fps.gif", "llms.txt",
  "package.json", "package-lock.json", "release-contract.json", "global.json",
  "quality-gates.json", "test-lab.json",
  "site/i18n/README.md",
  "builds/README.md", "builds/published-candidate.json",
  ".github",
  "docs",
  "server/src", "server/test", "server/scripts", "server/package.json", "server/package-lock.json",
  "server/README.md", "server/LICENSE", "server/THIRD_PARTY_NOTICES.md", "server/Dockerfile", "server/compose.yaml",
  "project-peer/src", "project-peer/test", "project-peer/scripts", "project-peer/support",
  "project-peer/package.json", "project-peer/package-lock.json", "project-peer/README.md",
  "scripts",
  "unity-package/com.eunsung.teamforge",
  "unity-project/Assets", "unity-project/Packages/manifest.json",
  "unity-project/ProjectSettings/ProjectVersion.txt", "unity-project/README.md",
  "launcher/README.md", "launcher/Directory.Build.props", "launcher/runtime-loader.mjs", "launcher/src", "launcher/test", "launcher/tests", "launcher/win-x64",
];

export function assertReleaseTextPrivacy(relative, text) {
  // CHANGELOG documents the already-redacted generic fixture C:\Users\Dev\...
  // from the privacy migration. Ignore only that exact literal while keeping all
  // other user-profile paths fail-closed. Synthetic tests should assemble realistic
  // user-profile fixtures at runtime rather than adding broader scanner exemptions here.
  const localPathProbe = text.replaceAll("C:\\Users\\Dev\\...", "C:\\Users\\<generic>\\...");
  assert(!/(?:[A-Za-z]:\\Users\\[^<\\\r\n]+|\/Users\/[^<\/\r\n]+|\/home\/[^<\/\r\n]+)/u.test(localPathProbe),
    `Local user path leaked in ${relative}`);
  assert(!/-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----/u.test(text), `Private key leaked in ${relative}`);
}
