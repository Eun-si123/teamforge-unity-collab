import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { copyFile, mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { spawnSync } from "node:child_process";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";
import { fieldWorksheetRows, renderFieldWorksheet, reviewFieldWorksheet } from "./test-lab-field-sheet.mjs";

const expiredPeers = "NOT RUN — the remote connections from the last check are no longer in Presence. Run checks again with a peer.";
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

    const worksheet = path.join(dir, "private worksheet.md");
    const review = () => spawnSync(process.execPath, [path.join(checkout, "scripts/test-lab.mjs"), "field-review", worksheet],
      { cwd: dir, encoding: "utf8", timeout: 10_000 });
    const inspect = sheet => reviewFieldWorksheet({ sheet, candidate, guide });
    await writeFile(worksheet, result.stdout);
    const blank = review();
    assert.equal(blank.status, 2, blank.stderr);
    assert.match(blank.stdout, /Unfilled setup fields: 3/u);
    assert.equal(inspect(result.stdout).results.filter(row => row.status === "NOT RUN").length, 7);

    const setup = result.stdout.replace(/^(- (?:Test date|Windows \/ Unity|Launcher\/runtime).+:)$/gmu, "$1 synthetic setup");
    const noObservations = setup.replaceAll("Status: NOT RUN", "Status: PASS");
    assert.equal(inspect(noObservations).results.filter(row => row.missingObservation).length, 7);
    const label = "Actual observation / sanitized evidence:";
    const footer = noObservations.trimEnd().split("\n").at(-1);
    // Previously e.g. a pasted marker counted as a nonempty observation.
    for (const placeholder of [label, "Status: NOT RUN", footer]) {
      const malformed = noObservations.replaceAll(label, label + "\n" + placeholder);
      assert.throws(() => inspect(malformed), /Duplicate worksheet evidence fields/u);
    }
    const instructions = fieldWorksheetRows(guide);
    const paste = makeText => {
      let row = 0;
      return noObservations.replaceAll(label + "\n", () => label + "\n" + makeText(instructions[row++]) + "\n");
    };
    // Check the current visual probe as well as the initial and reset
    // prompts. A paste containing only these labels is still incomplete.
    const unrun = [];
    for (const source of ["TeamForgeTestLabWindow", "TeamForgeEditComparisonWindow", "TeamForgeTwoPcSmokeCheck"]) {
      const file = new URL("../unity-package/com.eunsung.teamforge/Editor/Testing/" + source + ".cs", import.meta.url);
      const labels = [...(await readFile(file, "utf8")).matchAll(/"((?:NOT RUN — |NOT COMPARABLE — paste )[^"\r\n]+)"/gu)];
      assert.ok(labels.length, source);
      for (const [, label] of labels) unrun.push(label);
    }
    for (const form of [
      () => unrun.join("\n"),
      () => expiredPeers,
      () => "> - [x] **" + expiredPeers + "**",
      row => row.steps,
      () => "PASS",
      () => "<!-- record observations here -->",
      () => "> - <!-- first placeholder --> <!-- second placeholder -->",
      () => "<!-- hidden placeholder\nGuest connected\n-->",
      row => "<!-- placeholder --> " + row.steps,
      () => "PASS <!-- fill this in -->",
      () => "PASS <!-- left an editor note\nthis is still an editor note\n-->",
      row => row.steps + " <!-- copied instructions\nfill this in -->",
      () => "PASS <!-- incomplete editor note\nstill not an observation",
      () => "PASS <!-- editing note\n    not a literal block while comment is active\n -->",
      row => row.steps + " <!-- fill this in -->",
      () => "PASS <!-- first --> <!-- second -->",
      () => "> **PASS**",
      () => "- [x] PASS.\n- BLOCKED",
      () => "~~~text\nPASS\n~~~",
      row => row.steps + "\nPASS",
      row => row.steps + " **PASS**.",
      row => "```text\n" + row.steps + "\n" + row.evidence + "\n```",
      row => "````text title=\"worksheet\"\n" + row.steps + "\n" + row.evidence + "\n`````",
      row => "```{.text}\n" + row.steps + "\n" + row.evidence + "\n```",
      row => "> ~~~~markdown\n> " + row.steps + "\n> " + row.evidence + "\n> ~~~~",
      () => "```\n```",
      row => "Required evidence: " + row.evidence,
      row => "- " + row.steps,
      row => "1. Required evidence: " + row.evidence,
      row => "> - [x] " + row.steps + "\n> 2) " + row.evidence,
      row => "- [ ] " + row.steps + "\n  " + row.evidence,
      row => "- " + row.steps + "\n-",
      row => "1. " + row.evidence + "\n2)",
      row => "> " + row.steps.replace(/ /u, "\n> ") + "\n\n> " + row.evidence,
      row => "> " + row.steps.replace(/ /u, "\n> ") + "\n> " +
        ("Required evidence: " + row.evidence).replace(/: (.+?) /u, ": $1\n> "),

    ]) {
      const copied = paste(form);
      assert.equal(inspect(copied).filled, false, "Copies of worksheet prompts are not actual observations");
      assert.equal(inspect(copied).results.filter(row => row.missingObservation).length, 7);
      await writeFile(worksheet, copied);
      assert.equal(review().status, 2);
    }
    assert.equal(inspect(paste(() => "`````text\n```literal-code\n`````")).filled, true);
    assert.equal(inspect(paste(row => "```text\n" + row.steps + "\n관찰: 다시 열어도 값이 남았음.\n```")).filled, true);
    assert.equal(inspect(paste(row => "> ~~~\n> " + row.evidence + "\n> -3.50 → -4.25 (Host/Guest).\n> ~~~")).filled, true);
    assert.equal(inspect(paste(row => row.steps + "\nActual follow-up detail: the Guest opened the saved Scene.")).filled, true);
    assert.equal(inspect(paste(() => "PASS. Guest reopened the Scene; X remained 3.5.")).filled, true);
    assert.equal(inspect(paste(() => "<!-- placeholder --> 관찰: 다시 열어도 X=3.5.")).filled, true);
    assert.equal(inspect(paste(() => "관찰: 다시 열어도 X=3.5. <!-- placeholder -->")).filled, true);
    assert.equal(inspect(paste(() => "`<!-- exact literal evidence -->`")).filled, true);
    assert.equal(inspect(paste(() => "`` <!-- exact literal with ` --> `` <!-- placeholder -->")).filled, true);
    assert.equal(inspect(paste(() => "PASS <!-- typed an editing note\nwith several lines --> 관찰: 다시 연 뒤 X=3.5.")).filled, true);
    assert.equal(inspect(paste(() => "~~~html\noutput <!-- literal\nmore literal output\n~~~")).filled, true);
    assert.equal(inspect(paste(() => "~~~text title=\"<!--\"\nPASS\n~~~\n관찰: 게스트가 다시 참가함.")).filled, true);
    assert.equal(inspect(paste(() => "    <!-- actual truncated XML\n    last Unity output line")).filled, true);
    assert.equal(inspect(paste(() => "\x60PASS <!--\nGuest rejoined; X=3.5. -->\nPASS\x60")).filled, true);
    assert.equal(inspect(paste(() => "관찰: 이전 `PASS` 그대로. <!-- placeholder -->")).filled, true);
    assert.equal(inspect(paste(() => "~~~html\n<!-- observed exact output -->\n~~~")).filled, true);
    assert.equal(inspect(paste(row => row.steps + " PASS: Guest observed X=3.5.")).filled, true);
    assert.equal(inspect(paste(() => "PASS\n관찰: 다시 참가한 뒤에도 X가 3.5였다.")).filled, true);
    assert.equal(inspect(paste(row => "> " + row.steps + "\n> Guest opened.")).filled, true);
    assert.equal(inspect(paste(row => "- " + row.steps + "\n- Guest reopened the same Scene; observed X=3.5.")).filled, true);
    assert.equal(inspect(paste(row => "1. " + row.evidence + "\n2. 관찰: 장면을 다시 열어도 값이 그대로였다.")).filled, true);
    assert.equal(inspect(paste(row => "- " + row.steps + "\n-3.50 → -4.25 (Host/Guest).")).filled, true);

    for (const separator of ["---", "***", "___", "- - -", "> * * *", "_ _ _"]) {
      const prepared = paste(() => "PASS\n" + separator);
      assert.equal(inspect(prepared).filled, false, separator);
      await writeFile(worksheet, prepared);
      assert.equal(review().status, 2, separator);
      assert.equal(inspect(paste(() => separator + "\n관찰: Guest가 새로 참가했다.")).filled, true);
    }

    assert.equal(inspect(paste(row => row.steps + "\n---\n" + row.evidence)).filled, false);
    assert.equal(inspect(paste(() => "~~~text\n---\n~~~")).filled, true, "Literal output is preserved");

    const observed = paste(() => "> **" + expiredPeers + "**\n관찰: 게스트가 다시 참가한 뒤 새 Ping 응답을 받음.");
    assert.equal(inspect(observed).filled, true);
    await writeFile(worksheet, observed);
    assert.equal(review().status, 0);

    assert.throws(() => inspect(noObservations.replace("Required evidence:", "Copied instructions:")), /evidence fields/u);
    assert.throws(() => inspect(noObservations.replace(footer, "An unrelated note.")), /footer/u);
    assert.throws(() => inspect(noObservations + "An unrelated note.\n"), /footer/u);
    const filled = noObservations.replaceAll("Actual observation / sanitized evidence:\n", "Actual observation / sanitized evidence:\nSynthetic observation non-public marker.\n");
    assert.equal(inspect(filled.replaceAll("\n", "\r\n")).filled, true);
    const commentedSetup = filled.replaceAll("synthetic setup", "<!-- fill this field -->");
    assert.equal(inspect(commentedSetup).missingSetup, 3);
    assert.equal(inspect(commentedSetup).filled, false);
    assert.equal(inspect(commentedSetup.replaceAll("-->", "--> Windows 11 / Unity 6000.3")).filled, true);
    await writeFile(worksheet, commentedSetup);
    const incomplete = review();
    assert.equal(incomplete.status, 2);
    assert.match(incomplete.stdout, /Unfilled setup fields: 3/u);
    const setupFields = ["Test date/time + timezone", "Windows / Unity versions (Host and Guest)", "Launcher/runtime and network setup"];
    assert.deepEqual(inspect(commentedSetup).missingSetupFields, setupFields);
    for (const field of setupFields) {
      const otherValues = filled.replaceAll("synthetic setup", "setup input not printed");
      const missingField = otherValues.replace(field + ": setup input not printed",
        field + ": PASS <!-- hidden setup marker -->");
      const outcome = inspect(missingField);
      assert.deepEqual(outcome.missingSetupFields, [field]);
      assert.equal(outcome.missingSetup, 1);
      assert.equal(outcome.filled, false);
      await writeFile(worksheet, missingField);
      const diagnosis = review();
      assert.equal(diagnosis.status, 2, diagnosis.stderr);
      const lines = diagnosis.stdout.split(/\r?\n/u);
      assert.ok(lines.includes("Unfilled setup fields: 1"));
      assert.deepEqual(lines.filter(line => line.startsWith("  - ")), ["  - " + field]);
      assert.doesNotMatch(diagnosis.stdout, /hidden setup marker|setup input not printed/u);
    }
    for (const placeholder of ["NOT RUN", "**PASS** <!-- template placeholder -->", "> - [x] BLOCKED", "1)"]) {
      const missingDetails = filled.replaceAll("synthetic setup", placeholder);
      const result = inspect(missingDetails);
      assert.equal(result.missingSetup, 3, "Setup fields need more than an outcome or formatting");
      assert.equal(result.filled, false);
      await writeFile(worksheet, missingDetails);
      assert.equal(review().status, 2);
    }
    assert.equal(inspect(filled.replace("synthetic setup", "PASS: Windows 11 / Unity 6000.3")).filled, true);
    assert.equal(inspect(filled.replace("synthetic setup", "`Windows 11` / Unity 6000.3")).filled, true);
    assert.equal(inspect(filled.replace("synthetic setup", "관찰: 호스트와 게스트는 유선 LAN 사용")).filled, true);
    assert.equal(inspect(filled.replace("Status: PASS", "Status: FAIL")).filled, false);
    assert.equal(inspect(filled.replace("Status: PASS", "Status: BLOCKED")).filled, false);
    assert.throws(() => inspect(filled.replace(candidate.sha256, "0".repeat(64))), /identity does not match/u);
    assert.throws(() => inspect(filled.replace("## 1. Host", "## 0. Host")), /do not match/u);
    assert.throws(() => inspect(filled.replace("Status: PASS", "Status: UNKNOWN")), /Invalid worksheet status/u);
    await writeFile(worksheet, filled);
    const reviewed = review();
    assert.equal(reviewed.status, 0, reviewed.stderr);
    assert.match(reviewed.stdout, /reported outcomes were not verified/u);
    assert.doesNotMatch(reviewed.stdout, /Unfilled setup fields/u);
    assert.ok(!reviewed.stdout.includes("non-public marker"));
    assert.ok(!reviewed.stdout.includes(dir));
    const unicodeWindowsText = filled.replaceAll("Synthetic observation", "정상 동작 관찰 ✓").replaceAll("\n", "\r\n");
    const littleEndian = Buffer.from(unicodeWindowsText, "utf16le");
    for (const bytes of [
      Buffer.concat([Buffer.from([0xef, 0xbb, 0xbf]), Buffer.from(unicodeWindowsText)]),
      Buffer.concat([Buffer.from([0xff, 0xfe]), littleEndian]),
      Buffer.concat([Buffer.from([0xfe, 0xff]), Buffer.from(littleEndian).swap16()]),
    ]) {
      await writeFile(worksheet, bytes);
      const windowsReview = review();
      assert.equal(windowsReview.status, 0, windowsReview.stderr);
      assert.equal(windowsReview.stdout, reviewed.stdout);
      assert.ok(!windowsReview.stdout.includes("정상 동작"));
    }
    await writeFile(worksheet, Buffer.concat([Buffer.from([0xff, 0xfe]), littleEndian.subarray(0, -1)]));
    const truncated = review();
    assert.equal(truncated.status, 1);
    assert.match(truncated.stderr, /Worksheet text encoding is invalid/u);
    assert.ok(!truncated.stderr.includes(dir));
    await writeFile(worksheet, littleEndian);
    assert.equal(review().status, 1, "Do not guess an unmarked encoding.");
    await writeFile(worksheet, filled.replace(candidate.sha256, "0".repeat(64)));
    const wrong = review();
    assert.equal(wrong.status, 1);
    assert.match(wrong.stderr, /identity does not match/u);
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
});

test("an unrun Compare Edits summary is not a field observation", async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), "tf-compare-field-"));
  try {
    const archive = path.join(dir, "fixture.zip");
    const bytes = Buffer.from("synthetic candidate for comparison evidence");
    await writeFile(archive, bytes);
    const candidate = { ...current, sha256: createHash("sha256").update(bytes).digest("hex") };
    const sheet = (await renderFieldWorksheet({ archive, candidate, guide }))
      .replace(/^(- (?:Test date|Windows \/ Unity|Launcher\/runtime).+:)$/gmu, "$1 supplied")
      .replaceAll("Status: NOT RUN", "Status: PASS");
    const label = "Actual observation / sanitized evidence:\n";
    const compareSummary = [
      "Selected edit comparison — observations only",
      "Visual scope: renderer/mesh presence, renderer enabled and recognized built-in mesh references, not geometry.",
      "Before edit: NOT RUN",
      "After edit: NOT RUN",
      "After local save/reopen: NOT RUN",
      "After local reconnect: NOT RUN",
      "This is not signed or full release verification.",
    ].join("\n");
    function review(note) {
      let index = 0;
      const filled = sheet.replaceAll(label, () => label + (index++ === 5 ? note : "Recorded direct test observation.") + "\n");
      return reviewFieldWorksheet({ sheet: filled, candidate, guide });
    }
    for (const form of [
      compareSummary,
      compareSummary.split("\n").map(line => "> " + line).join("\n"),
      "~~~text\n" + compareSummary + "\n~~~",
      compareSummary.replaceAll("\n", "\r\n"),
      compareSummary.replaceAll("\n", " "),
      compareSummary.replace("renderer enabled", "renderer\nenabled"),
      compareSummary + "\n\n**PASS**",
      compareSummary + "\n<!-- editing note, not evidence -->",
    ]) {
      const result = review(form);
      assert.equal(result.results[5].missingObservation, true);
      assert.equal(result.filled, false);
    }
    for (const form of [
      compareSummary + "\n호스트 재시작 후 위치 X=21 확인.",
      "호스트 재시작 후 위치 X=21 확인.\n" + compareSummary,
      compareSummary.replaceAll("\n", " ") + " 호스트 재시작 후 위치 X=21 확인.",
      compareSummary.replace("Before edit: NOT RUN", "Before edit: MATCH OBSERVED"),
      compareSummary.replace("Before edit: NOT RUN", "Before edit: Transform differs"),
      "TeamForge Test Lab — selected edit batches (observations only)\n\nBatch 1\n" +
        compareSummary.replace("Before edit: NOT RUN", "Before edit: MATCH OBSERVED"),
      "Before edit: NOT RUN\nFailed to finish: Guest disconnected while saving.",
    ]) {
      const result = review(form);
      assert.equal(result.results[5].missingObservation, false);
      assert.equal(result.filled, true);
    }
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
});

test("copied unrun Unity Test Lab labels are not direct field observations", async () => {
  const dir = await mkdtemp(path.join(os.tmpdir(), "tf-field-unrun-label-"));
  try {
    const archive = path.join(dir, "fixture.zip");
    const bytes = Buffer.from("synthetic candidate for Test Lab status evidence");
    await writeFile(archive, bytes);
    const candidate = { ...current, sha256: createHash("sha256").update(bytes).digest("hex") };
    const sheet = (await renderFieldWorksheet({ archive, candidate, guide }))
      .replace(/^(- (?:Test date|Windows \/ Unity|Launcher\/runtime).+:)$/gmu, "$1 supplied")
      .replaceAll("Status: NOT RUN", "Status: PASS");
    const label = "Actual observation / sanitized evidence:\n";
    const statuses = [
      "NOT RUN — Start Host on PC A, then join from PC B.",
      "NOT RUN — select the same Scene object on each PC to compare Inspector components.",
      "NOT RUN — connect to a verified Host session first.",
      "NOT RUN — the connection changed after the last check. Run checks on the current session.",
      expiredPeers,
      "NOT RUN — capture or compare the current selection again.",
      "NOT RUN — choose the same shared Scene object in both Editors.",
      "NOT COMPARABLE — paste a fresh code from the other Editor.",
      "NOT COMPARABLE — paste the other Editor’s observation code.",
      "NOT RUN — select a loaded Scene GameObject (not a Project asset).",
    ];
    function review(note, setup) {
      let index = 0;
      const form = (setup === undefined ? sheet : sheet.replace(/(^- Test date[^:\n]*:) supplied$/mu, "$1 " + setup))
        .replaceAll(label, () => label + (index++ === 0 ? note : "Recorded direct test observation.") + "\n");
      return reviewFieldWorksheet({ sheet: form, candidate, guide });
    }
    for (const status of statuses) {
      for (const form of [status, "> " + status, "- [x] **" + status + "**",
        status.replace(" — ", " —\n"), status + " <!-- not evidence -->"]) {
        const result = review(form);
        assert.equal(result.results[0].missingObservation, true, form);
        assert.equal(result.filled, false);
      }
      for (const mark of ["`", "``", "*", "**", "***", "_", "__", "___"]) {
        const wrapped = mark + status + mark;
        assert.equal(review(wrapped).results[0].missingObservation, true, wrapped);
        assert.equal(review(wrapped + "\n다른 PC에서 접속 후 이름이 공유됐어요.").filled, true, wrapped);
      }
      assert.equal(review(status + "\n다른 PC에서 접속 후 이름이 공유됐어요.").filled, true, status);
      assert.equal(review("Observed after session change: " + status).filled, true, status);
    }
    assert.equal(review(statuses.join("\n")).results[0].missingObservation, true);
    assert.equal(review("NOT RUN — Guest disconnected before reconnect could finish.").filled, true);
    assert.equal(review("NOT COMPARABLE — shared revision changed. Wait for the edit to settle and copy a fresh code.").filled, true);
    const setup = review("Connected from both machines.", statuses[2]);
    assert.equal(setup.missingSetup, 1);
    assert.equal(setup.filled, false);
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
});
