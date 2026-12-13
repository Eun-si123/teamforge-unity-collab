import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { copyFile, mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { spawnSync } from "node:child_process";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { fieldWorksheetRows, renderFieldWorksheet } from "./test-lab-field-sheet.mjs";

const guide = await readFile(new URL("../docs/TEST_LAB.md", import.meta.url), "utf8");
const current = JSON.parse(await readFile(new URL("../builds/published-candidate.json", import.meta.url), "utf8"));

test("field guide order supplies every worksheet row without a second list", () => {
  const rows = fieldWorksheetRows(guide);
  assert.equal(rows.length, 7);
  assert.equal(rows[0].title, "Clean Windows Launcher boot");
  assert.equal(rows[6].title, "Negative boundary & cleanup");
  assert.throws(() => fieldWorksheetRows(guide.replace("| 2. Host", "| 1. Host")), /not consecutive/u);
  assert.throws(() => fieldWorksheetRows(guide.replace("<!-- testlab:field-worksheet:end -->", "")), /markers/u);
});

test("local expected bytes create a blank worksheet; wrong bytes cannot emit one", async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), "testlab-field-sheet-"));
  try {
    const archive = path.join(dir, "case sample 파일.zip");
    const bytes = Buffer.from("synthetic candidate data (not a release)");
    const candidate = { ...current, sha256: createHash("sha256").update(bytes).digest("hex") };
    await writeFile(archive, bytes);
    const sheet = await renderFieldWorksheet({ archive, candidate, guide });
    assert.match(sheet, /No field tests ran/u);
    assert.ok(sheet.includes(candidate.sourceCommit));
    assert.ok(sheet.includes(candidate.sha256));
    assert.equal((sheet.match(/^Status: NOT RUN$/gmu) ?? []).length, 7);
    assert.doesNotMatch(sheet, /^Status: PASS$/mu);
    assert.ok(!sheet.includes(dir));
    assert.ok(!sheet.includes(path.basename(archive)));
    await assert.rejects(renderFieldWorksheet({ archive, candidate: current, guide }), /does not match/u);
    await assert.rejects(renderFieldWorksheet({ archive, candidate: { ...candidate, tag: "bad\n# markdown" }, guide }), /identity is invalid/u);
    const cli = fileURLToPath(new URL("./test-lab.mjs", import.meta.url));
    const mismatch = spawnSync(process.execPath, [cli, "field-sheet", archive], { encoding: "utf8", timeout: 10_000 });
    assert.equal(mismatch.status, 1);
    assert.equal(mismatch.stdout, "");
    assert.match(mismatch.stderr, /does not match/u);
    assert.ok(!mismatch.stderr.includes(dir));
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
});

test("CLI emits a fillable Markdown worksheet from another working directory", async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), "testlab-field-cli-"));
  try {
    const checkout = path.join(dir, "checkout");
    for (const subdir of ["builds", "docs", "scripts"]) await mkdir(path.join(checkout, subdir), { recursive: true });
    for (const relative of ["docs/TEST_LAB.md", "scripts/test-lab.mjs",
      "scripts/test-lab-command.mjs", "scripts/test-lab-environment.mjs", "scripts/test-lab-field-sheet.mjs"]) {
      await copyFile(fileURLToPath(new URL(`../${relative}`, import.meta.url)), path.join(checkout, relative));
    }
    const plan = {
      schemaVersion: 1, scenarios: {
        field: { description: "Physical", steps: [
          { id: "physical", kind: "manual", reference: "docs/TEST_LAB.md", reason: "Hands-on only" },
        ] },
      },
    };
    await writeFile(path.join(checkout, "test-lab.json"), JSON.stringify(plan));
    const filename = "검증 후보 sample.zip";
    const bytes = Buffer.from("synthetic archive input");
    const candidate = { ...current, sha256: createHash("sha256").update(bytes).digest("hex") };
    await writeFile(path.join(checkout, "builds/published-candidate.json"), JSON.stringify(candidate));
    await writeFile(path.join(dir, filename), bytes);
    const result = spawnSync(process.execPath, [path.join(checkout, "scripts/test-lab.mjs"), "field-sheet", filename],
      { cwd: dir, encoding: "utf8", timeout: 10_000 });
    assert.equal(result.status, 0, result.stderr);
    assert.equal(result.stderr, "");
    assert.match(result.stdout, /^# TeamForge physical field worksheet/u);
    assert.equal((result.stdout.match(/^Status: NOT RUN$/gmu) ?? []).length, 7);
    assert.ok(result.stdout.includes(candidate.sha256));
    assert.ok(!result.stdout.includes(filename));
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
});
