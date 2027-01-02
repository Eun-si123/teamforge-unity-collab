import { spawn } from "node:child_process";
import { isUtf8 } from "node:buffer";
import { access, lstat, realpath } from "node:fs/promises";
import { constants } from "node:fs";
import path from "node:path";
import { isPathInsideOrEqual } from "./filesystem-safety.mjs";
import { fail } from "./errors.mjs";

// Pointer format: https://github.com/git-lfs/git-lfs/blob/main/docs/spec.md
// Git LFS 3.7.1 accepts some noncanonical worktree encodings too (CRLF,
// outer whitespace, no trailing newline, noncanonical decimal spelling).
// Recognize those complete references without interpreting or modifying them:
// https://github.com/git-lfs/git-lfs/blob/v3.7.1/lfs/pointer.go
const POINTER_VERSIONS = new Set(["version https://git-lfs.github.com/spec/v1",
  "version https://hawser.github.com/spec/v1", "version http://git-media.io/v/2"]);
export function gitLfsPointerSize(buffer) {
  if (buffer.length === 0 || buffer.length >= 1024 || !buffer.includes("version ") || !isUtf8(buffer)) return null;
  const lines = buffer.toString("utf8").replace(/^\p{White_Space}+|\p{White_Space}+$/gu, "")
    .split(/\r?\n/).filter(line=>line.length);
  if (!POINTER_VERSIONS.has(lines.shift())) return null;
  let oid = null, size = null;
  const priorities = new Set();
  for (const line of lines) {
    // Git LFS 3.7.1 decodeKVData uses a single-digit
    // extension key recognizer before integer parsing; multi-digit keys are
    // not valid input to that client (checked with git lfs pointer --check).
    const ext = /^ext-([0-9])-([a-zA-Z0-9_.-]+) sha256:[0-9a-f]{64}$/.exec(line);
    if (ext && size === null && !priorities.has(ext[1])) {
      priorities.add(ext[1]);
      continue;
    }
    if (oid === null && /^oid sha256:[0-9a-f]{64}$/.test(line)) { oid = line; continue; }
    if (oid !== null && size === null && /^size \+?[0-9]+$/.test(line)) {
      size = BigInt(line.slice(5));
      continue;
    }
    return null;
  }
  // Git LFS stores the size as a non-negative signed 64-bit integer.
  return size !== null && size <= 0x7fffffffffffffffn ? String(size) : null;
}

// Resolve the user's installed Git, not a program in a shared project or an
// implicit current-directory/relative PATH entry.
async function installedGit(projectRoot, env) {
  const lexicalRoot = path.resolve(projectRoot);
  const root = await realpath(projectRoot);
  const search = Object.entries(env).find(([key]) => key.toLowerCase() === "path")?.[1] ?? "";
  for (const directory of search.split(path.delimiter)) {
    const absolute = directory.replace(/^"(.*)"$/, "$1");
    if (!path.isAbsolute(absolute)) continue;
    try {
      const entry = path.resolve(absolute, process.platform === "win32" ? "git.exe" : "git");
      if (isPathInsideOrEqual(lexicalRoot, entry) || isPathInsideOrEqual(root, entry)) continue;
      const resolvedDirectory = await realpath(absolute);
      if (isPathInsideOrEqual(root, resolvedDirectory)) continue;
      const executable = await realpath(entry);
      if (isPathInsideOrEqual(root, executable) || !(await lstat(executable)).isFile()) continue;
      await access(executable, constants.X_OK);
      return executable;
    } catch { /* optional Git integration */ }
  }
  return "";
}

// Ask Git only for files whose exact content was already recognized. The
// NUL protocol preserves path names and avoids command-line size limits.
// Git is optional: no repository, missing Git or failed attribute lookup
// cannot establish an LFS-tracked path. Distinguish uncertainty from a verified
// non-LFS literal; show the caller a warning instead of rejecting the file.
export async function inspectLfsSources(projectRoot, candidates, signal) {
  if (!candidates.size) return { missing: [], unverified: [] };
  const unavailable = { missing: [], unverified: [...candidates.keys()].sort() };
  signal?.throwIfAborted();
  const env = { ...process.env };
  const inheritedScope = new Set(["GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR", "GIT_PREFIX", "GIT_ATTR_SOURCE"]);
  for (const key of Object.keys(env)) if (inheritedScope.has(key.toUpperCase())) delete env[key];
  const executable = await installedGit(projectRoot, env);
  signal?.throwIfAborted();
  if (!executable) return unavailable;
  // Independent repositories/worktrees nested inside the Unity project may
  // have their own attributes (including .git/info/attributes). Query the
  // nearest such repository, checking directories once only for candidates.
  const scopes = new Map([[".", ""]]);
  async function nearestScope(directory) {
    if (scopes.has(directory)) return scopes.get(directory);
    signal?.throwIfAborted();
    let scope;
    try {
      const marker = await lstat(path.join(projectRoot, directory, ".git"));
      scope = !marker.isSymbolicLink() && (marker.isFile() || marker.isDirectory()) ? directory : null;
    } catch (error) {
      scope = error.code === "ENOENT" ? await nearestScope(path.posix.dirname(directory)) : null;
    }
    scopes.set(directory, scope);
    return scope;
  }
  const groups = new Map(), unverified = [], missing = [];
  for (const [file, expectedSize] of candidates) {
    const scope = await nearestScope(path.posix.dirname(file));
    if (scope === null) { unverified.push(file); continue; }
    if (!groups.has(scope)) groups.set(scope, new Map());
    const relative = scope ? file.slice(scope.length + 1) : file;
    groups.get(scope).set(relative, {path:file,expectedSize});
  }
  // Optional local Git attribute review must not hang the Host dialog.
  // One shared 30s budget for all repositories; expiry only marks unresolved
  // attributes as unverified, never caps the number of project files.
  const deadline = AbortSignal.timeout(30_000);
  const probeSignal = signal ? AbortSignal.any([signal,deadline]) : deadline;
  for (const [scope, files] of groups) {
    signal?.throwIfAborted();
    const result = deadline.aborted ? null
      : await readGitAttributes(executable, path.join(projectRoot,scope), files, env, probeSignal);
    if (result === null) unverified.push(...[...files.values()].map(file=>file.path));
    else missing.push(...result);
  }
  signal?.throwIfAborted();
  missing.sort((a,b)=>a.path < b.path ? -1 : a.path > b.path ? 1 : 0);
  return { missing, unverified: unverified.sort() };
}

async function readGitAttributes(executable, cwd, files, env, signal) {
  return new Promise(resolve => {
    const child = spawn(executable, ["check-attr", "-z", "--stdin", "filter"], {
      cwd, env, stdio: ["pipe", "pipe", "ignore"], windowsHide: true, signal,
    });
    let pending = "", fields = [], valid = true;
    const matches = [], seen = new Set();
    child.stdout.setEncoding("utf8");
    child.stdout.on("data", chunk => {
      pending += chunk;
      let end;
      while ((end = pending.indexOf("\0")) >= 0) {
        fields.push(pending.slice(0, end));
        pending = pending.slice(end + 1);
        if (fields.length !== 3) continue;
        const [file, attribute, value] = fields;
        fields = [];
        if (!files.has(file) || seen.has(file) || attribute !== "filter") {
          valid = false;
          continue;
        }
        seen.add(file);
        if (value === "lfs") matches.push(files.get(file));
      }
    });
    child.on("error", () => resolve(null));
    child.on("close", code => resolve(code === 0 && valid && !pending && !fields.length &&
      seen.size === files.size ? matches : null));
    child.stdin.on("error", () => {});
    child.stdin.end([...files.keys()].join("\0") + "\0");
  });
}

export function assertHydratedLfsSources(missing = []) {
  if (!missing.length) return;
  const first = missing[0];
  fail("git_lfs_source_unhydrated", `Git LFS content is missing for '${first.path}' (expected ${first.expectedSize} bytes)` +
    (missing.length > 1 ? ` and ${missing.length - 1} other file(s).` : ".") +
    " Download the actual files using your existing Git LFS client, then retry sharing. TeamForge did not download or modify them.");
}
