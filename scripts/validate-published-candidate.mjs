import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const root = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const live = process.argv.includes("--live");

function escapeRegExp(value) {
  return value.replace(/[.*+?^${}()|[\]\\]/gu, "\\$&");
}

function markdownSection(text, heading) {
  const escaped = escapeRegExp(heading);
  const match = new RegExp(`^## ${escaped}\\s*$([\\s\\S]*?)(?=^## |(?![\\s\\S]))`, "mu").exec(text);
  assert(match, `Missing required section: ## ${heading}`);
  return match[1];
}

const [candidateText, buildsReadme, status] = await Promise.all([
  readFile(join(root, "builds", "published-candidate.json"), "utf8"),
  readFile(join(root, "builds", "README.md"), "utf8"),
  readFile(join(root, "docs", "STATUS.md"), "utf8"),
]);

const candidate = JSON.parse(candidateText);
assert.equal(candidate.schemaVersion, 1, "builds/published-candidate.json schemaVersion must be 1.");
assert.match(candidate.productVersion, /^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$/u,
  "Published candidate Product version must be semver-like.");
assert.match(candidate.releaseIdentity, /^[0-9A-Za-z][0-9A-Za-z._-]*$/u,
  "Published candidate Release identity contains unexpected characters.");
assert.match(candidate.tag, /^v[0-9A-Za-z][0-9A-Za-z._-]*$/u,
  "Published candidate GitHub Release tag is malformed.");
assert.match(candidate.sourceCommit, /^[0-9a-f]{40}$/u,
  "Published candidate source commit must be an exact 40-character lowercase Git commit SHA.");
assert.match(candidate.filename, /^Unity-TeamForge-[^/\\]+\.zip$/u,
  "Published candidate filename must be one TeamForge ZIP basename.");
assert.match(candidate.sha256, /^[0-9a-f]{64}$/u,
  "Published candidate SHA-256 must be an exact 64-character lowercase hex digest.");

const candidateSection = markdownSection(buildsReadme, "Current published candidate");
const statusSummary = markdownSection(status, "Current state at a glance");

for (const [surface, text, fields] of [
  ["builds/README.md Current published candidate", candidateSection, [
    ["product version", candidate.productVersion],
    ["release identity", candidate.releaseIdentity],
    ["GitHub Release tag", candidate.tag],
    ["source commit", candidate.sourceCommit],
    ["ZIP filename", candidate.filename],
    ["SHA-256", candidate.sha256],
  ]],
  ["docs/STATUS.md Current state at a glance", statusSummary, [
    ["GitHub Release tag", candidate.tag],
    ["source commit", candidate.sourceCommit],
    ["ZIP filename", candidate.filename],
    ["SHA-256", candidate.sha256],
  ]],
]) {
  for (const [label, value] of fields) {
    assert(text.toLowerCase().includes(value.toLowerCase()),
      `${surface} is stale: it does not contain published-candidate ${label} (${value}).`);
  }
}

const registry = JSON.parse(await readFile(join(root, "site/i18n/locales.json"), "utf8"));
const candidateOrdinal = /-(r\d+)$/u.exec(candidate.tag)?.[1];
let localizedStatuses = 0;
for (const locale of registry.locales) {
  const source = locale.documents?.["status/"]?.repoSource;
  if (locale.publish === false || !source) continue;
  const text = await readFile(join(root, source), "utf8");
  const summary = /^## .+?\r?\n([\s\S]*?)(?=^## |(?![\s\S]))/mu.exec(text)?.[1];
  assert(summary, source + " is missing its current overview.");
  for (const [label, value] of [
    ["GitHub Release tag", candidate.tag],
    ["source commit", candidate.sourceCommit],
    ["ZIP filename", candidate.filename],
    ["SHA-256", candidate.sha256],
  ]) {
    assert(summary.toLowerCase().includes(value.toLowerCase()),
      source + " current overview is stale: missing published-candidate " + label + ".");
  }
  if (candidateOrdinal) {
    const commitLine = summary.split(/\r?\n/u).find((line) => line.includes(candidate.sourceCommit));
    for (const ordinal of commitLine.match(/\br\d+\b/gu) ?? []) {
      assert.equal(ordinal, candidateOrdinal, source + " labels the current source commit as a different candidate.");
    }
    // The first field task selects the package; later tasks may explicitly
    // preserve older physical evidence and must not be relabeled.
    const firstTask = text.split(/\r?\n/u).find((line) => /^1\.\s/u.test(line)) ?? "";
    for (const ordinal of firstTask.match(/\br\d+\b/gu) ?? []) {
      assert.equal(ordinal, candidateOrdinal, source + " asks for a superseded candidate in its first field task.");
    }
  }
  localizedStatuses += 1;
}

console.log("Localized published-candidate summaries agree: " + localizedStatuses + " status documents.");
console.log(`Published candidate repository metadata agrees: ${candidate.tag} / ${candidate.filename}.`);

if (live) {
  const repository = process.env.GITHUB_REPOSITORY || "Eun-si123/teamforge-unity-collab";
  assert.match(repository, /^[^/\s]+\/[^/\s]+$/u, `Invalid GITHUB_REPOSITORY value: ${repository}`);

  const apiBase = (process.env.GITHUB_API_URL || "https://api.github.com").replace(/\/$/u, "");
  const headers = {
    Accept: "application/vnd.github+json",
    "User-Agent": "TeamForge-published-candidate-drift-validator",
    "X-GitHub-Api-Version": "2022-11-28",
  };
  if (process.env.GITHUB_TOKEN) headers.Authorization = `Bearer ${process.env.GITHUB_TOKEN}`;

  async function githubApi(pathname) {
    const response = await fetch(`${apiBase}${pathname}`, { headers });
    if (!response.ok) {
      const body = await response.text();
      throw new Error(`GitHub API ${response.status} for ${pathname}: ${body.slice(0, 500)}`);
    }
    return response.json();
  }

  const releases = await githubApi(`/repos/${repository}/releases?per_page=100`);
  assert(Array.isArray(releases), "GitHub Releases API did not return an array.");

  const packagedCandidates = releases
    .filter((release) => !release.draft && release.prerelease && Array.isArray(release.assets) &&
      release.assets.some((asset) => /^Unity-TeamForge-.+\.zip$/u.test(asset.name || "")))
    .sort((left, right) => new Date(right.published_at || 0).getTime() - new Date(left.published_at || 0).getTime());

  assert(packagedCandidates.length > 0,
    "No published TeamForge pre-release with a Unity-TeamForge-*.zip asset was found.");

  const latest = packagedCandidates[0];
  assert.equal(latest.tag_name, candidate.tag,
    `Published-candidate drift: builds/published-candidate.json records ${candidate.tag}, but the newest packaged GitHub pre-release is ${latest.tag_name}.`);

  // target_commitish is a release-creation hint. An existing tag can point
  // elsewhere, and a branch supplied as the hint may advance after release.
  const tagged = await githubApi(`/repos/${repository}/commits/${encodeURIComponent(`tags/${latest.tag_name}`)}`);
  const liveSourceCommit = String(tagged.sha || "").toLowerCase();
  assert.equal(liveSourceCommit, candidate.sourceCommit,
    `Published-candidate drift: ${candidate.tag} tag resolves to ${liveSourceCommit}, but builds/published-candidate.json records ${candidate.sourceCommit}.`);

  const zipAsset = latest.assets.find((asset) => asset.name === candidate.filename);
  assert(zipAsset,
    `Published-candidate drift: ${candidate.tag} does not contain the recorded ZIP asset ${candidate.filename}.`);
  assert.equal(String(zipAsset.digest || "").toLowerCase(), `sha256:${candidate.sha256}`,
    `Published-candidate drift: GitHub reports ${zipAsset.digest || "no digest"} for ${candidate.filename}, but builds/published-candidate.json records sha256:${candidate.sha256}.`);

  const sidecar = latest.assets.find((asset) => asset.name === `${candidate.filename}.sha256`);
  assert(sidecar,
    `Published-candidate drift: ${candidate.tag} is missing the expected ${candidate.filename}.sha256 sidecar.`);

  assert(Number.isSafeInteger(sidecar.id) && sidecar.id > 0,
    "Published-candidate drift: checksum sidecar asset ID is invalid.");
  // Fetch from the public Release download route, never forwarding the API token.
  // Build it from the pinned coordinates rather than following a metadata-provided URL.
  const releaseBase = (process.env.GITHUB_SERVER_URL || "https://github.com").replace(/\/$/u, "");
  const repoPath = repository.split("/").map(encodeURIComponent).join("/");
  const downloadPath = `${repoPath}/releases/download/${encodeURIComponent(candidate.tag)}/${encodeURIComponent(sidecar.name)}`;
  const response = await fetch(`${releaseBase}/${downloadPath}`, {
    headers: { Accept: "application/octet-stream", "User-Agent": headers["User-Agent"] },
    signal: AbortSignal.timeout(8_000),
  });
  assert(response.ok && response.body,
    `Could not download the published checksum sidecar: HTTP ${response.status}.`);
  const limit = 1024;
  const chunks = [];
  let length = 0;
  for await (const chunk of response.body) {
    length += chunk.byteLength;
    assert(length <= limit, `Published checksum sidecar exceeds the ${limit}-byte limit.`);
    chunks.push(chunk);
  }
  const checksum = new TextDecoder("utf-8", { fatal: true }).decode(Buffer.concat(chunks, length));
  const match = /^([0-9a-f]{64}) [ *]([^\r\n]+)(?:\r?\n)?$/iu.exec(checksum);
  assert(match && match[0] === checksum, "Published sidecar must contain exactly one checksum line.");
  assert.equal(match[1].toLowerCase(), candidate.sha256, "Published sidecar SHA-256 does not match the pinned candidate.");
  assert.equal(match[2], candidate.filename, "Published sidecar ZIP filename does not match the pinned candidate.");

  console.log(`Live GitHub Release metadata agrees: ${latest.tag_name} @ ${liveSourceCommit}, sha256:${candidate.sha256}.`);
}
