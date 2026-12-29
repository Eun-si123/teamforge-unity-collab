import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { dirname, extname, join } from "node:path";
import { fileURLToPath } from "node:url";
import test from "node:test";
import { assertCacheAccessPolicy, assertReviewedGitleaksWorkflow, assertReviewedUnityRetryWorkflow, assertVerifiedNodeCaseSelection } from "./validate-workflows.mjs";

const reviewedGitleaksWorkflow = await readFile(
  new URL("../.github/workflows/gitleaks.yml", import.meta.url), "utf8");
test("Gitleaks pull_request_target security review rejects silent workflow changes", () => {
  assert.doesNotThrow(() => assertReviewedGitleaksWorkflow(reviewedGitleaksWorkflow));
  // Git for Windows may check out CRLF even though the reviewed Git blob uses LF.
  assert.doesNotThrow(() => assertReviewedGitleaksWorkflow(reviewedGitleaksWorkflow.replace(/\n/gu, "\r\n")));
  assert.throws(() => assertReviewedGitleaksWorkflow(
    reviewedGitleaksWorkflow.replace("contents: read", "contents: write")),
  /security review and digest update required/u);
  assert.throws(() => assertReviewedGitleaksWorkflow(
    reviewedGitleaksWorkflow.replace("trusted-policy\/.gitleaksignore", "scan-source\/.gitleaksignore")),
  /security review and digest update required/u);
});

const path = ".github/workflows/authority-chaos-stress.yml";
const fixture = (mode = "cache-mode: read", job = "") =>
  "on:\n  push:\n    branches: [main]\n  pull_request:\n" + mode +
  "\npermissions:\n  contents: read\njobs:\n  stress:\n" + job +
  "    steps:\n      - with:\n          cache: npm\n";

test("chaos stress is explicitly read-only even on trusted pushes", () => {
  assert.doesNotThrow(() => assertCacheAccessPolicy(fixture(), path));
  assert.throws(() => assertCacheAccessPolicy(fixture(""), path), /must prevent cache saves/u);
  assert.throws(() => assertCacheAccessPolicy(fixture("cache-mode: none"), path),
    /must prevent cache saves/u);
});

test("a cache-mode override must not bypass the low-trust default", () => {
  for (const mode of ["write", "write-only", "${{ github.event_name == 'push' && 'write' || 'read' }}"]) {
    assert.throws(() => assertCacheAccessPolicy(fixture("cache-mode: " + mode), "unsafe.yml"),
      /must not explicitly bypass/u);
    assert.throws(() => assertCacheAccessPolicy(fixture("cache-mode: read",
      "    cache-mode: " + mode + "\n"), "unsafe.yml"), /must not explicitly bypass/u);
  }
});

test("omitted cache-mode retains GitHub trigger-derived secure defaults", () => {
  assert.doesNotThrow(() => assertCacheAccessPolicy(fixture(""), "ordinary.yml"));
  assert.doesNotThrow(() => assertCacheAccessPolicy(fixture("cache-mode: read"), "ordinary.yml"));
  assert.doesNotThrow(() => assertCacheAccessPolicy(fixture("cache-mode: none"), "ordinary.yml"));
  assert.doesNotThrow(() => assertCacheAccessPolicy(fixture("cache-mode: read",
    "    cache-mode: none\n"), "ordinary.yml"));
});

test("commented-out or malformed overrides cannot satisfy explicit read-only policy", () => {
  assert.throws(() => assertCacheAccessPolicy(fixture("# cache-mode: read"), path),
    /must prevent cache saves/u);
  assert.throws(() => assertCacheAccessPolicy(fixture("cache-mode: write\ncache-mode: read"), path),
    /must not explicitly bypass/u);
});

const unityWorkflow = (await readFile(new URL("../.github/workflows/unity-tests.yml", import.meta.url), "utf8"))
  .replace(/\r\n/gu, "\n");
const releaseContract = JSON.parse(await readFile(new URL("../release-contract.json", import.meta.url), "utf8"));
const unityEditors = [releaseContract.unity.testedEditor, "6000.3.28f1", "6000.6.8f1"];
const unityFlows = [
  { id: "editmode", name: "Unity Realtime Authority E2E", artifact: "unity-realtime-e2e-results", parameter: "-teamforgeCiE2E",
    setup: "Start real TeamForge server and CI peer", verify: "Verify CI peer observed full Unity lock handoff", cleanup: "Stop E2E processes" },
  { id: "lock-contention-e2e", name: "Unity Lock Contention E2E", artifact: "unity-lock-contention-e2e-results", parameter: "-teamforgeCiLockContentionE2E",
    setup: "Start real server and remote lock owner", verify: "Verify contention evidence", cleanup: "Stop contention processes" },
];

// Inspect only the two owned jobs and their literal matrix fields. This is a
// focused workflow contract, not a general YAML parser or a test of Unity itself.
function assertUnityWorkflowMatrix(source) {
  const lines = source.split(/\r?\n/u).filter(line => !/^\s*#/u.test(line));
  const permissions = /^permissions:\n((?:  [^\n]+\n)+)/mu.exec(lines.join("\n"))?.[1];
  assert.equal(permissions, "  contents: read\n  checks: write\n", "Unity CI must retain its reviewed permissions");
  const artifacts = [];
  const checks = [];
  for (const flow of unityFlows) {
    const start = lines.indexOf(`  ${flow.id}:`);
    assert(start >= 0, `Missing Unity flow ${flow.id}`);
    let end = start + 1;
    while (end < lines.length && !/^  [\w-]+:\s*$/u.test(lines[end])) end += 1;
    const job = lines.slice(start + 1, end);
    const scalar = (indent, key, scope = job) => {
      const prefix = " ".repeat(indent) + key + ": ";
      const matches = scope.filter(line => line.startsWith(prefix));
      assert.equal(matches.length, 1, `${flow.id} must declare exactly one ${key} at its owned level`);
      return matches[0].slice(prefix.length);
    };
    assert.equal(scalar(6, "max-parallel"), "1", `${flow.id} must not increase concurrent Editors`);
    assert.equal(scalar(6, "fail-fast"), "false", `${flow.id} must preserve the other version's evidence after failure`);
    assert.equal(scalar(4, "runs-on"), "ubuntu-latest", `${flow.id} must retain isolated GitHub-managed runners`);

    const rows = [];
    const literal = value => {
      assert.match(value, /^'[^']*'$/u, "Unity matrix fields must be unambiguous quoted literals");
      return value.slice(1, -1);
    };
    for (const line of job) {
      const editor = /^          - editor: (.+)$/u.exec(line);
      if (editor) rows.push({ editor: literal(editor[1]) });
      const field = /^            (nameSuffix|artifactSuffix): (.+)$/u.exec(line);
      if (field) {
        assert(rows.length > 0, `${flow.id} has a suffix without an Editor`);
        assert.equal(rows.at(-1)[field[1]], undefined, `${flow.id} duplicates a matrix field`);
        rows.at(-1)[field[1]] = literal(field[2]);
      }
    }
    assert.deepEqual(rows.map(row => row.editor), unityEditors, `${flow.id} must exercise the baseline, selected LTS patch and experimental Editor`);
    const primaryName = flow.id === "editmode" ? "Run Unity EditMode tests" : "Run Unity lock contention tests";
    const primaryStart = job.indexOf(`      - name: ${primaryName}`);
    assert(primaryStart >= 0, `Missing primary Unity step ${primaryName}`);
    let primaryEnd = primaryStart + 1;
    while (primaryEnd < job.length && !job[primaryEnd].startsWith("      - name:")) primaryEnd += 1;
    const primary = job.slice(primaryStart, primaryEnd);
    assert.equal(scalar(10, "unityVersion", primary), "${{ matrix.editor }}", `${flow.id} must route the selected Editor to GameCI`);
    assert.equal(scalar(4, "name"), flow.name + "${{ matrix.nameSuffix }}", `${flow.id} must preserve baseline job identity`);
    assert.equal(scalar(10, "checkName", primary), "TeamForge " + flow.name + "${{ matrix.nameSuffix }}", `${flow.id} must preserve baseline check identity`);
    const artifactStep = job.slice(job.indexOf(`      - name: ${flow.id === "editmode" ? "Upload Unity and realtime E2E results" : "Upload contention evidence"}`));
    assert.equal(scalar(10, "name", artifactStep), flow.artifact + "${{ matrix.artifactSuffix }}", `${flow.id} must isolate matrix artifacts`);
    for (const [index, row] of rows.entries()) {
      const experimental = row.editor === "6000.6.8f1";
      assert.equal(row.nameSuffix, index === 0 ? "" : ` (${row.editor}${experimental ? " experimental" : ""})`, `${flow.id} has a wrong check suffix`);
      assert.equal(row.artifactSuffix, index === 0 ? "" : `-${row.editor}${experimental ? "-experimental" : ""}`, `${flow.id} has a wrong artifact suffix`);
      checks.push("TeamForge " + flow.name + row.nameSuffix);
      artifacts.push(flow.artifact + row.artifactSuffix);
    }

    const body = job.join("\n");
    assert.match(primary.join("\n"), /uses: game-ci\/unity-test-runner@32e57712352b500e17974b245a6dce9e11a73213/u);
    assert.equal(scalar(10, "cliVersion", primary), "v0.1.69");
    assert.equal(scalar(10, "node-version"), `'${releaseContract.node.version}'`);
    assert.equal(scalar(10, "customParameters", primary), flow.parameter +
      (flow.id === "editmode" ? " -teamforgeComponentE2E -teamforgeComponentStructureE2E -teamforgePrimitiveE2E -teamforgeDurableE2E -teamforgeDurableTransformE2E -teamforgeDurableHierarchyE2E -teamforgeDurableReparentE2E -teamforgeDurableSiblingE2E -teamforgeFineRotationE2E ${{ matrix.editor == '6000.3.21f1' && '-teamforgeComponentAutoReconnect' || '' }} ${{ matrix.editor == '6000.3.28f1' && '-teamforgeOwnedHostReloadE2E -teamforgePrefabPlacementE2E' || '' }} ${{ matrix.editor != '6000.3.28f1' && '-teamforgePackagedHostE2E' || '' }} ${{ steps.clone-init.outputs.exportParameters }}" : ""));
    assert.equal(scalar(10, "projectPath", primary), "unity-project");
    assert.equal(scalar(10, "UNITY_EMAIL", primary), "${{ secrets.UNITY_EMAIL }}");
    assert.equal(scalar(10, "UNITY_PASSWORD", primary), "${{ secrets.UNITY_PASSWORD }}");
    for (const step of ["Checkout", "Prepare disposable Unity runner disk", "Install locked server dependencies", flow.setup, flow.verify, flow.cleanup]) {
      assert(body.includes(`- name: ${step}\n`), `${flow.id} must retain ${step}`);
    }
    if (flow.id === "editmode") {
      assert(body.includes("TEAMFORGE_CI_FINE_ROTATION=1 node server/scripts/ci-presence-peer.mjs "),
        "the authority peer must require the Editor rotation before takeover");
      const verifyReload = body.slice(body.indexOf("- name: Verify actual WP6 EditMode NUnit execution evidence\n")).split("\n      - name:", 1)[0];
      assert(verifyReload.includes("if [ '${{ matrix.editor }}' = '6000.3.28f1' ]; then\n" +
        "            args+=(--require-method EunSung.TeamForge.Tests.TeamForgeHostRetainedRuntimeTests.ScriptCompilationReattachesTheSameOwnedBridgeAndKeepsStopAvailable)"),
      "the selected LTS must require the actual retained Host reload test");
      assert(verifyReload.includes('"${args[@]}"'), "the exact-method flags must reach the XML verifier");
    }
    const diskStart = job.indexOf("      - name: Prepare disposable Unity runner disk");
    assert(diskStart < primaryStart, "Unity disk preparation must precede image extraction");
    assert.equal(job[diskStart + 1], "        run: bash scripts/prepare-unity-runner.sh");
    const cleanup = body.slice(body.indexOf(`- name: ${flow.cleanup}\n`)).split("\n      - name:", 1)[0];
    assert.match(cleanup, /if: always\(\)/u, `${flow.id} must clean up after failures`);
  }
  assert.equal(new Set(checks).size, checks.length, "Unity versions must have separate check identities");
  assert.equal(new Set(artifacts).size, artifacts.length, "Unity versions must never overwrite evidence artifacts");
}

test("Unity Authority and Lock matrices retain baseline identities and route all three isolated Editor versions", () => {
  assert.doesNotThrow(() => assertUnityWorkflowMatrix(unityWorkflow));
});

test("Unity fine-rotation proof requires both the Editor and the authority peer", () => {
  assert.throws(() => assertUnityWorkflowMatrix(unityWorkflow.replace(" -teamforgeFineRotationE2E", "")));
  assert.throws(() => assertUnityWorkflowMatrix(unityWorkflow.replace("TEAMFORGE_CI_FINE_ROTATION=1 ", "")),
    /authority peer must require/u);
});

test("Unity retained Host reload cannot lose exact execution proof", () => {
  assert.throws(() => assertUnityWorkflowMatrix(unityWorkflow.replace(
    "--require-method EunSung.TeamForge.Tests.TeamForgeHostRetainedRuntimeTests.ScriptCompilationReattachesTheSameOwnedBridgeAndKeepsStopAvailable", "--ignored-method EunSung.TeamForge.Tests.TeamForgeHostRetainedRuntimeTests.ScriptCompilationReattachesTheSameOwnedBridgeAndKeepsStopAvailable")),
  /must require the actual retained Host reload test/u);
});

test("Unity matrices cannot silently drop the baseline or hardcode the selected Editor", () => {
  assert.throws(() => assertUnityWorkflowMatrix(unityWorkflow.replace("- editor: '6000.3.21f1'", "- editor: '6000.3.28f1'")),
    /baseline, selected LTS patch and experimental Editor/u);
  assert.throws(() => assertUnityWorkflowMatrix(unityWorkflow.replace("unityVersion: ${{ matrix.editor }}", "unityVersion: 6000.3.21f1")),
    /route the selected Editor/u);
});

for (const [label, newline] of [["LF", "\n"], ["CRLF", "\r\n"]]) {
  test(`experimental Editor coverage and its evidence label cannot silently disappear (${label})`, () => {
    const source = unityWorkflow.replace(/\r?\n/gu, newline);
    assert.doesNotThrow(() => assertUnityWorkflowMatrix(source));
    const experimentalRow = [
      "          - editor: '6000.6.8f1'",
      "            nameSuffix: ' (6000.6.8f1 experimental)'",
      "            artifactSuffix: '-6000.6.8f1-experimental'",
      "",
    ].join(newline);
    const withoutExperimental = source.replace(experimentalRow, "");
    assert.notEqual(withoutExperimental, source, "The negative fixture must remove the experimental row");
    assert.throws(() => assertUnityWorkflowMatrix(withoutExperimental),
      /baseline, selected LTS patch and experimental Editor/u);
    assert.throws(() => assertUnityWorkflowMatrix(source.replace("nameSuffix: ' (6000.6.8f1 experimental)'", "nameSuffix: ' (6000.6.8f1)'")),
      /wrong check suffix/u);
  });
}

test("Unity matrix failures cannot cancel sibling evidence or increase per-flow concurrency", () => {
  assert.throws(() => assertUnityWorkflowMatrix(unityWorkflow.replace("fail-fast: false", "fail-fast: true")),
    /other version's evidence/u);
  assert.throws(() => assertUnityWorkflowMatrix(unityWorkflow.replace("max-parallel: 1", "max-parallel: 2")),
    /concurrent Editors/u);
});

test("Unity jobs of all branches take turns, and none that waits is canceled", () => {
  for (const lane of ["realtime", "lock-contention"])
    assert.ok(unityWorkflow.includes(`    concurrency:\n      group: unity-license-seat-${lane}\n      queue: max\n`), lane);
});

test("Unity tests main again unless a pull request run passed with the same files", async () => {
  const [, tested, rest] = unityWorkflow.split(/^  (?:tested|editmode):\n/mu);
  // Only the same files and a run that succeeded count.
  assert.match(tested, /if: github\.event_name != 'workflow_dispatch'/u);
  assert.match(tested, /event=pull_request&status=success/u);
  assert.match(tested, /bash scripts\/find-tested-unity-run\.sh "\$GITHUB_SHA" <<< "\$runs"/u);
  // Every script that a skipped job would run is compared.
  const skipped = rest.split(/^  [\w-]+:\n/mu).filter(job => job.includes("    needs: tested\n")).join("");
  const finder = await readFile(new URL("./find-tested-unity-run.sh", import.meta.url), "utf8");
  for (const [script] of skipped.matchAll(/(?<!server\/)scripts\/[\w./-]+/gu))
    assert.ok(finder.includes(` ${script}`), script);
  assert.equal(rest.split("    needs: tested\n").length, 3);
  assert.equal(rest.split("    if: ${{ !cancelled() && !needs.tested.outputs.run }}\n").length, 3);
});

test("a tested run counts only when this has its commit and Unity reads the same files", async (t) => {
  const finder = fileURLToPath(new URL("./find-tested-unity-run.sh", import.meta.url));
  const read = (await readFile(finder, "utf8")).match(/read_by_unity=\(([^)]*)\)/u)[1].trim().split(/\s+/u);
  const directory = await mkdtemp(join(tmpdir(), "teamforge-tested-run-"));
  t.after(() => rm(directory, { recursive: true, force: true }));
  const git = (...args) => execFileSync("git", ["-c", "user.name=test", "-c", "user.email=test@example.invalid",
    "-c", "commit.gpgsign=false", ...args], { cwd: directory, encoding: "utf8", stdio: ["ignore", "pipe", "ignore"] }).trim();
  const commit = async (file, text) => {
    await mkdir(dirname(join(directory, file)), { recursive: true });
    await writeFile(join(directory, file), text);
    git("add", "-A"); git("commit", "-qm", file);
    return git("rev-parse", "HEAD");
  };
  const find = (target, ...heads) => execFileSync("bash", [finder, target],
    { cwd: directory, encoding: "utf8", input: heads.map(head => `${head}\trun-${head}\n`).join(""), stdio: ["pipe", "pipe", "ignore"] }).trim();
  git("init", "-q", "-b", "main");
  for (const file of read) await commit(extname(file) ? file : `${file}/file.txt`, "first");
  const tested = git("rev-parse", "HEAD");
  const released = await commit("scripts/release.mjs", "a release script");
  assert.equal(find(released, tested), `run-${tested}`);
  const nodeTest = await commit("server/test/some.test.mjs", "a Node test");
  assert.equal(find(nodeTest, "0".repeat(40), tested), `run-${tested}`);
  assert.equal(find(await commit("project-peer/test/detached-saved-work-recovery.test.mjs", "a Unity test starts it"), tested), "");
  git("checkout", "-qb", "other", tested);
  const unmerged = await commit("docs/note.md", "not merged");
  assert.equal(find(nodeTest, unmerged), "");
  git("checkout", "-q", "main");
  // A pull request into which main was brought: what GitHub tests is that merged with main.
  git("checkout", "-qb", "feature", tested);
  const feature = await commit("server/src/feature.mjs", "a change of the pull request");
  git("merge", "-q", "--no-edit", nodeTest);
  assert.equal(find("HEAD", tested), "");
  assert.equal(find("HEAD", feature), `run-${feature}`);
  git("checkout", "-q", "main");
  assert.equal(find(await commit("server/src/file.mjs", "a change of the server"), tested), "");
  git("checkout", "-q", "feature"); git("merge", "-q", "--no-edit", "main");
  assert.equal(find("HEAD", feature), "");
});

test("Unity matrices cannot collide artifact names or change baseline check names", () => {
  assert.throws(() => assertUnityWorkflowMatrix(unityWorkflow.replace("unity-realtime-e2e-results${{ matrix.artifactSuffix }}", "unity-realtime-e2e-results")),
    /isolate matrix artifacts/u);
  assert.throws(() => assertUnityWorkflowMatrix(unityWorkflow.replace("checkName: TeamForge Unity Realtime Authority E2E", "checkName: Renamed Unity Authority")),
    /baseline check identity/u);
});

test("Unity matrices keep reviewed permissions, managed runners and transient secret routing", () => {
  assert.throws(() => assertUnityWorkflowMatrix(unityWorkflow.replace("contents: read", "contents: write")),
    /reviewed permissions/u);
  assert.throws(() => assertUnityWorkflowMatrix(unityWorkflow.replaceAll("runs-on: ubuntu-latest", "runs-on: self-hosted")),
    /isolated GitHub-managed runners/u);
  assert.throws(() => assertUnityWorkflowMatrix(unityWorkflow.replace("UNITY_PASSWORD: ${{ secrets.UNITY_PASSWORD }}", "UNITY_PASSWORD: ${{ vars.UNITY_PASSWORD }}")));
});

test("both Unity flows retain disk preparation before their Editor action", () => {
  assert.throws(() => assertUnityWorkflowMatrix(unityWorkflow.replace("- name: Prepare disposable Unity runner disk", "- name: Omitted disk check")),
    /must retain Prepare disposable Unity runner disk/u);
  assert.throws(() => assertUnityWorkflowMatrix(unityWorkflow.replace("run: bash scripts/prepare-unity-runner.sh", "run: true")));
});

function assertSequentialCloneProbe(source) {
  const normalized = source.replace(/\r\n/gu, "\n");
  const authority = normalized.split("  editmode:\n")[1]?.split("  lock-contention-e2e:\n")[0];
  assert(authority, "The existing Authority job must own the sequential clone probe");
  const steps = [...authority.matchAll(/^      - name: ([^\n]+)\n/gmu)];
  const step = name => {
    const found = steps.filter(match => match[1] === name);
    assert.equal(found.length, 1, `Expected exactly one ${name} step`);
    const index = steps.indexOf(found[0]);
    return authority.slice(found[0].index, steps[index + 1]?.index ?? authority.length);
  };
  const ordered = ["Initialize owned clone Editor probe", "Test clone evidence boundaries before any Editor", "Run Unity EditMode tests",
    "Verify CI peer observed full Unity lock handoff", "Verify owned clone export", "Stop E2E processes", "Open clone in a separate sequential Editor",
    "Verify separate clone Editor evidence", "Return to the source Editor after B",
    "Verify source recovery evidence", "Upload clone Editor evidence", "Remove this run's owned clone"];
  const positions = ordered.map(name => authority.indexOf(`      - name: ${name}\n`));
  assert(positions.every((position, index) => position >= 0 && (!index || position > positions[index - 1])),
    "Export, E2E shutdown, probe, evidence upload and owned cleanup must remain sequential");
  for (const name of ordered.filter(name => !["Run Unity EditMode tests", "Stop E2E processes", "Verify CI peer observed full Unity lock handoff"].includes(name))) {
    assert.match(step(name), /        if: (?:success\(\) && |always\(\) && )?matrix\.editor == '6000\.3\.21f1'/u,
      "Only the baseline Authority cell may run clone stages");
  }
  const open = step("Open clone in a separate sequential Editor");
  const checked = "success() && matrix.editor == '6000.3.21f1' && steps.clone-export.outputs.ready == 'true'";
  assert(open.includes(`        if: ${checked}\n`), "A failed/unverified export cannot launch another Editor");
  assert(step("Verify separate clone Editor evidence").includes(`        if: ${checked}\n`));
  assert.match(open, /uses: game-ci\/unity-test-runner@32e57712352b500e17974b245a6dce9e11a73213/u);
  assert.match(open, /          unityVersion: \$\{\{ matrix\.editor \}\}\n/u);
  assert.match(open, /          cliVersion: v0\.1\.69\n/u);
  assert.match(open, /          projectPath: \$\{\{ steps\.clone-export\.outputs\.clonePath \}\}\n/u);
  assert.match(open, /          artifactsPath: \$\{\{ steps\.clone-init\.outputs\.probeResultsPath \}\}\n/u);
  assert.match(open, /          coverageEnabled: true\n/u);
  assert.match(open, /          checkName: TeamForge Unity Clone Editor Probe\n/u);
  assert.match(open, /          UNITY_EMAIL: \$\{\{ secrets\.UNITY_EMAIL \}\}\n/u);
  assert.match(open, /          UNITY_PASSWORD: \$\{\{ secrets\.UNITY_PASSWORD \}\}\n/u);
  assert(open.includes("          ENGINE_LAUNCH_WRAPPER: bash /github/workspace/scripts/unity-sequential-handoff.sh\n"));
  const parameters = open.match(/^          customParameters: (.+)$/mu)?.[1];
  assert.equal(parameters, "-testFilter EunSung.TeamForge.Tests.TeamForgeCloneEditorProbeTests.CloneEditorResolvesItsOwnEmbeddedPackage " +
    "-teamforgeCiCloneProbe -teamforgeCiCloneRun ${{ steps.clone-init.outputs.token }}",
  "Probe must run exactly its own test without export, bootstrap or collaboration flags");
  assert(!open.includes("continue-on-error:"), "Probe failure must remain visible");
  assert.match(step("Run Unity EditMode tests"), /artifactsPath: \$\{\{ steps\.clone-init\.outputs\.sourceResultsPath \|\| 'unity-test-results' \}\}/u);
  assert.match(step("Test clone evidence boundaries before any Editor"), /python3 -m unittest discover -s scripts -p test_unity_clone_probe\.py/u);
  for (const path of ["scripts/unity-sequential-handoff.sh", "scripts/unity-clone-probe.py", "scripts/test_unity_clone_probe.py", "scripts/validate-workflows.test.mjs", "scripts/prepare-unity-runner.sh"])
    assert.equal(normalized.split(`      - '${path}'`).length - 1, 2, "Helper-only changes must trigger push and PR Unity checks");
  assert.match(step("Verify owned clone export"), /unity-clone-probe\.py verify-export/u);
  assert.match(step("Verify separate clone Editor evidence"), /unity-clone-probe\.py verify-probe/u);
  assert.match(step("Upload clone Editor evidence"), /if: always\(\)/u);
  assert.match(step("Remove this run's owned clone"), /if: always\(\)/u);
  assert.match(step("Remove this run's owned clone"), /unity-clone-probe\.py cleanup/u);
  assert.match(step("Remove this run's owned clone"), /sudo -- python3 scripts\/unity-clone-probe\.py cleanup/u,
    "Root-owned container output requires bounded privileged cleanup of the validated run only");
  const reopen = step("Return to the source Editor after B");
  const verify = step("Verify source recovery evidence");
  assert(reopen.includes(`        if: ${checked}\n`) && verify.includes(`        if: ${checked}\n`));
  assert(!reopen.includes("continue-on-error:") && !verify.includes("continue-on-error:"));
  assert.equal(reopen, open.replace("Open clone in a separate sequential Editor", "Return to the source Editor after B")
    .replace("clone-tests", "return-tests").replace("${{ steps.clone-export.outputs.clonePath }}", "unity-project")
    .replace("probeResultsPath", "returnResultsPath").replace("Clone Editor Probe", "Source Recovery")
    .replace("CloneEditorResolvesItsOwnEmbeddedPackage -teamforgeCiCloneProbe", "ReopenSourceAndReviewSavedRename -teamforgeCiReturnToSource"));
  assert(verify.includes("unity-clone-probe.py verify-return") &&
    verify.includes("--return-results '${{ steps.clone-init.outputs.returnResultsPath }}'"));
  assert(step("Upload clone Editor evidence").includes("${{ steps.clone-init.outputs.returnResultsPath }}"));
  assert.equal((authority.match(/uses: game-ci\/unity-test-runner@/gu) ?? []).length, 3,
    "Only the source, verified clone and original source return may launch Editors");
  const rest = normalized.split("  lock-contention-e2e:\n")[1];
  assert(!rest.includes("unity-clone-probe.py") && !rest.includes("-teamforgeCiCloneProbe"),
    "Clone validation must not expand Lock or other jobs");
}

test("baseline Authority alone exports and reopens a clone sequentially with strict evidence and owned cleanup", () => {
  for (const newline of ["\n", "\r\n"])
    assert.doesNotThrow(() => assertSequentialCloneProbe(unityWorkflow.replace(/\r?\n/gu, newline)));
});

test("the sequential probe cannot mask a changed primary GameCI action pin", () => {
  const changed = unityWorkflow.replace("uses: game-ci/unity-test-runner@32e57712352b500e17974b245a6dce9e11a73213",
    "uses: game-ci/unity-test-runner@0000000000000000000000000000000000000000");
  assert.throws(() => assertUnityWorkflowMatrix(changed));
});

for (const newline of ["\n", "\r\n"]) {
  const source = unityWorkflow.replace(/\r?\n/gu, newline);
  for (const [label, before, after] of [
    ["wrong project", "projectPath: ${{ steps.clone-export.outputs.clonePath }}", "projectPath: unity-project"],
    ["unverified export", "if: success() && matrix.editor == '6000.3.21f1' && steps.clone-export.outputs.ready == 'true'", "if: matrix.editor == '6000.3.21f1'"],
    ["all-version export", "if: matrix.editor == '6000.3.21f1'", "if: success()"],
    ["wrong probe filter", "-testFilter EunSung.TeamForge.Tests.TeamForgeCloneEditorProbeTests.CloneEditorResolvesItsOwnEmbeddedPackage", "-testFilter TeamForgeRealServerE2ETests"],
    ["missing real Editor handoff", "ENGINE_LAUNCH_WRAPPER: bash /github/workspace/scripts/unity-sequential-handoff.sh", "ENGINE_LAUNCH_WRAPPER: true"],
    ["return with wrong filter", "ReopenSourceAndReviewSavedRename", "CloneEditorResolvesItsOwnEmbeddedPackage"],
    ["stale return XML", "artifactsPath: ${{ steps.clone-init.outputs.returnResultsPath }}", "artifactsPath: stale"],
    ["recursive export", "-teamforgeCiCloneProbe -teamforgeCiCloneRun", "-teamforgeCiCloneProbe -teamforgeCiExportClone -teamforgeCiCloneRun"],
    ["unsupported coverage negation", "coverageEnabled: true", "coverageEnabled: false"],
    ["stale artifact location", "artifactsPath: ${{ steps.clone-init.outputs.probeResultsPath }}", "artifactsPath: unity-test-results"],
    ["lost failure cleanup", /(- name: Remove this run's owned clone\r?\n\s+if: )always\(\) &&/u, "$1success() &&"],
    ["lost failure evidence upload", /(- name: Upload clone Editor evidence\r?\n\s+if: )always\(\) &&/u, "$1success() &&"],
  ]) {
    test(`clone Editor workflow rejects ${label} (${newline === "\n" ? "LF" : "CRLF"})`, () => {
      const changed = source.replace(before, after);
      assert.notEqual(changed, source, "The mutation must exercise the live workflow");
      assert.throws(() => assertSequentialCloneProbe(changed));
    });
  }
}

test("WP6 primary Unity EditMode jobs cannot skip fresh NUnit execution evidence", () => {
  const name = "      - name: Verify actual WP6 EditMode NUnit execution evidence";
  const step = unityWorkflow.slice(unityWorkflow.indexOf(name));
  assert(step.startsWith(name), "Exact WP6 NUnit verification step must be present");
  const body = step.split("\n      - name:", 1)[0];
  assert(body.includes("UNITY_RESULTS_ROOT: ${{ steps.tests.outputs.artifactsPath || steps.clone-init.outputs.sourceResultsPath || 'unity-test-results' }}"));
  assert.match(body, /python3 scripts\/verify-wp6-editmode-results\.py/u);
  assert.match(body, /--results "\$UNITY_RESULTS_ROOT\/editmode-results\.xml"/u);
  const primary = unityWorkflow.indexOf("      - name: Run Unity EditMode tests");
  const peer = unityWorkflow.indexOf("      - name: Verify CI peer observed full Unity lock handoff");
  assert(primary >= 0 && primary < unityWorkflow.indexOf(name) &&
    unityWorkflow.indexOf(name) < peer,
    "Evidence gate must run after Unity EditMode and before peer E2E acceptance");
  const unguarded = unityWorkflow.replace(body, "");
  assert.equal(unguarded.includes(name), false);
});

test("candidate identity snapshot tests execute with no credentials persisted", async () => {
  const ci = await readFile(new URL("../.github/workflows/ci.yml", import.meta.url), "utf8");
  const check = (source) => {
    const job = source.split(/^  source-contract:\s*$/mu)[1]?.split(/^  server:\s*$/mu)[0];
    assert(job, "Missing public source contract job");
    assert.match(job, /fetch-depth: 0\r?\n          persist-credentials: false/u);
    assert.match(job, /- name: Test candidate commit attribution snapshot binding offline\r?\n        run: node scripts\/check-commit-identity\.mjs --self-test/u);
  };
  check(ci);
  assert.throws(() => check(ci.replace(
    "run: node scripts/check-commit-identity.mjs --self-test", "run: true")));
});

test("source-contract CI executes WP6 NUnit XML validator regression fixtures", async () => {
  const ci = await readFile(new URL("../.github/workflows/ci.yml", import.meta.url), "utf8");
  assert.match(ci, /- name: Test WP6 NUnit evidence parser and fail-closed XML fixtures\r?\n        run: python3 -m unittest discover -s scripts -p test_verify_wp6_editmode_results\.py/u);
});

test("production Collider Editor E2E requires its fixture, explicit opt-in and actual NUnit evidence", () => {
  const authority = unityWorkflow.split("  editmode:\n")[1].split("  lock-contention-e2e:\n")[0];
  assert.match(authority, /node server\/scripts\/ci-component-peer\.mjs/u);
  assert.match(authority, /customParameters: -teamforgeCiE2E -teamforgeComponentE2E /u);
  const evidence = authority.split("      - name: Require actual production Collider Editor and peer evidence")[1]
    .split("\n      - name:", 1)[0];
  assert.match(evidence, /python3 scripts\/verify-component-e2e-results\.py/u);
  assert.match(evidence, /if \[ '\$\{\{ matrix\.editor \}\}' = '6000\.3\.21f1' \]; then\s+args\+=\(--require-automatic-reconnect\)/u);
  assert.match(evidence, /6000\.3\.28f1' \]; then\s+args\+=\(--require-prefab-placement\)/u);
  assert.match(evidence, /--source-sha "\$GITHUB_SHA" "\$\{args\[@\]\}"/u);
  assert.doesNotMatch(evidence, /\n\s+(?:if|continue-on-error):/u);
  assert.match(authority, /test-results\/component-e2e\/peer\.pid/u);
});

test("Two-Editor E2E runs beside a packaged Host fixture where its parameter says so", () => {
  const authority = unityWorkflow.split("  editmode:\n")[1].split("  lock-contention-e2e:\n")[0];
  const step = authority.split("      - name: Start a Coordinator as the packaged Host does\n")[1].split("\n      - name:", 1)[0];
  assert.match(step, /        if: matrix\.editor != '6000\.3\.28f1'\n/u);
  assert.match(step, /node server\/scripts\/ci-packaged-host\.mjs/u);
  assert.match(step, /\n          exit 1\n*$/u);
  assert(authority.indexOf(step) > authority.indexOf("run: npm run install:peer"), "the fixture signs with the Project Peer");
  assert(authority.indexOf(step) < authority.indexOf("      - name: Run Unity EditMode tests"));
  assert.match(authority, /customParameters: [^\n]*\$\{\{ matrix\.editor != '6000\.3\.28f1' && '-teamforgePackagedHostE2E' \|\| '' \}\}/u);
  assert.match(authority, /for pid_file in [^\n]*test-results\/e2e\/packaged-host\.pid/u);
});

test("Collider lifecycle requires its own actual Editor case, fixture and unskippable evidence gate", () => {
  const authority = unityWorkflow.split("  editmode:\n")[1].split("  lock-contention-e2e:\n")[0];
  assert.match(authority, /node server\/scripts\/ci-component-structure-peer\.mjs/u);
  assert.match(authority, /TEAMFORGE_PRIMITIVE_E2E: '1'/u);
  assert.match(authority, /TEAMFORGE_DURABLE_E2E: '1'/u);
  assert.match(authority, /TEAMFORGE_DURABLE_TRANSFORM_E2E: '1'/u);
  assert.match(authority, /TEAMFORGE_DURABLE_HIERARCHY_E2E: '1'/u);
  assert.match(authority, /TEAMFORGE_DURABLE_REPARENT_E2E: '1'/u);
  assert.match(authority, /TEAMFORGE_DURABLE_SIBLING_E2E: '1'/u);
  assert.match(authority, /customParameters: [^\n]*-teamforgeComponentStructureE2E -teamforgePrimitiveE2E -teamforgeDurableE2E -teamforgeDurableTransformE2E -teamforgeDurableHierarchyE2E -teamforgeDurableReparentE2E -teamforgeDurableSiblingE2E/u);
  const name = "      - name: Require actual production Collider lifecycle Editor and peer evidence";
  const start = authority.indexOf(name);
  assert(start > authority.indexOf("      - name: Run Unity EditMode tests"));
  const step = authority.slice(start).split("\n      - name:", 1)[0];
  assert.match(step, /python3 scripts\/verify-component-structure-e2e-results\.py/u);
  assert.match(step, /--source-sha "\$GITHUB_SHA" --require-primitive --require-durable --require-durable-transform --require-durable-hierarchy --require-durable-reparent --require-durable-sibling/u);
  assert.doesNotMatch(step, /\n\s+(?:if|continue-on-error):/u);
  assert.match(authority, /test-results\/component-structure-e2e\/peer\.pid/u);
  assert.match(authority, /test-results\/component-structure-e2e\/\*\.json/u);
});

test("source-contract CI executes Collider lifecycle evidence rejection fixtures", async () => {
  const ci = await readFile(new URL("../.github/workflows/ci.yml", import.meta.url), "utf8");
  assert.match(ci, /- name: Test production Collider lifecycle evidence rejection paths\r?\n        run: python3 -m unittest discover -s scripts -p test_verify_component_structure_e2e_results\.py/u);
});

const retryWorkflow = await readFile(new URL("../.github/workflows/unity-license-retry.yml", import.meta.url), "utf8");
const retryController = await readFile(new URL("./unity-license-retry.py", import.meta.url), "utf8");
test("privileged Unity retry binds the reviewed default-branch workflow and controller", () => {
  assert.doesNotThrow(() => assertReviewedUnityRetryWorkflow(retryWorkflow, retryController));
  assert.doesNotThrow(() => assertReviewedUnityRetryWorkflow(retryWorkflow.replace(/\n/gu, "\r\n"), retryController));
  assert.throws(() => assertReviewedUnityRetryWorkflow(retryWorkflow.replace("github.sha", "github.event.workflow_run.head_sha"), retryController), /security review/u);
  assert.throws(() => assertReviewedUnityRetryWorkflow(retryWorkflow, retryController.replace('run.get("run_attempt") == 1', 'True')), /security review/u);
});


test("CI named Node checks reject raw filtering that can pass without executing a case", async () => {
  const workflowPath = ".github/workflows/ci.yml";
  const source = await readFile(new URL("../.github/workflows/ci.yml", import.meta.url), "utf8");
  assert.doesNotThrow(() => assertVerifiedNodeCaseSelection(source, workflowPath));
  for (const command of [
    'run: node --test --test-name-pattern="missing case" example.test.mjs',
    'run: node --test --test-name-pattern "missing case" example.test.mjs',
    'run: |\n          node --test \\\n            --test-name-pattern="missing case" example.test.mjs',
  ]) {
    assert.throws(() => assertVerifiedNodeCaseSelection(command, workflowPath),
      /must use test-lab-verified-node-tests\.mjs --exact/u);
  }
  assert.doesNotThrow(() => assertVerifiedNodeCaseSelection(
    '# never use --test-name-pattern for a required case\nrun: node scripts/test-lab-verified-node-tests.mjs --exact "real case" example.test.mjs',
    workflowPath));
});
