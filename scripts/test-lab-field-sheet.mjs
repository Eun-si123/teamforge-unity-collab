import { createHash } from "node:crypto";
import { open, readFile } from "node:fs/promises";
import path from "node:path";

const worksheetFooter = "Replace NOT RUN with PASS, FAIL or BLOCKED only from direct observation; preserve failed attempts and leave dependent steps NOT RUN.";
const observationLabel = "Actual observation / sanitized evidence:";
const sectionStart = "<!-- testlab:field-worksheet:start -->";
const sectionEnd = "<!-- testlab:field-worksheet:end -->";

export function fieldWorksheetRows(guide) {
  const opens = guide.split(sectionStart);
  const closes = opens.length === 2 ? opens[1].split(sectionEnd) : [];
  if (closes.length !== 2) throw new Error("Field guide worksheet markers are invalid.");
  const lines = closes[0].trim().split(/\r?\n/u);
  if (lines.shift() !== "| Order | Hands-on scenario | Required observation / failure proof |" ||
      lines.shift() !== "| --- | --- | --- |" || lines.length === 0) {
    throw new Error("Field guide worksheet table is missing.");
  }
  return lines.map((line, index) => {
    const match = /^\| (\d+)\. ([^|]+) \| ([^|]+) \| ([^|]+) \|$/u.exec(line);
    if (!match || match[1] !== String(index)) throw new Error("Field guide worksheet steps are not consecutive.");
    return { title: match[2], steps: match[3], evidence: match[4] };
  });
}

function validateCandidate(candidate) {
  if (!candidate || candidate.schemaVersion !== 1 || !/^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$/u.test(candidate.tag ?? "") ||
      !/^[a-z0-9][a-z0-9._-]{0,179}\.zip$/iu.test(candidate.filename ?? "") ||
      !/^[a-f0-9]{40}$/u.test(candidate.sourceCommit ?? "") || !/^[a-f0-9]{64}$/u.test(candidate.sha256 ?? "")) {
    throw new Error("Published candidate identity is invalid.");
  }
}

export async function renderFieldWorksheet({ archive, candidate, guide }) {
  validateCandidate(candidate);
  const rows = fieldWorksheetRows(guide);
  const file = await open(archive, "r");
  let actual;
  try {
    const before = await file.stat({ bigint: true });
    if (!before.isFile() || before.size === 0n || before.size > BigInt(Number.MAX_SAFE_INTEGER)) throw new Error("Select a non-empty regular file.");
    const hash = createHash("sha256");
    let bytes = 0n;
    for await (const chunk of file.createReadStream({ autoClose: false, end: Number(before.size - 1n) })) {
      hash.update(chunk);
      bytes += BigInt(chunk.length);
    }
    const after = await file.stat({ bigint: true });
    if (bytes !== before.size || before.size !== after.size ||
        before.mtimeNs !== after.mtimeNs || before.ctimeNs !== after.ctimeNs) {
      throw new Error("Archive changed while checking; retry with an immutable copy.");
    }
    actual = hash.digest("hex");
  } finally {
    await file.close();
  }
  if (actual !== candidate.sha256) throw new Error("Archive SHA-256 does not match the checked-in published candidate.");

  return [
    "# TeamForge physical field worksheet",
    "",
    `- Candidate: \`${candidate.tag}\``,
    `- Source commit: \`${candidate.sourceCommit}\``,
    `- Expected asset: \`${candidate.filename}\``,
    `- Local bytes match checked-in SHA-256: \`${actual}\``,
    "- Test date/time + timezone:",
    "- Windows / Unity versions (Host and Guest):",
    "- Launcher/runtime and network setup:",
    "",
    "**No field tests ran.** This checks archive identity against this checkout only; it does not validate extraction, release readiness or the latest remote candidate.",
    "Use the Test Lab field guide before touching either PC. Do not put access codes, addresses or private paths in shared evidence.",
    "",
    ...rows.flatMap(({ title, steps, evidence }, index) => [
      `## ${index}. ${title}`,
      "",
      "Status: NOT RUN",
      "",
      steps,
      "",
      `Required evidence: ${evidence}`,
      "",
      observationLabel,
      "",
    ]),
    worksheetFooter,
    "",
  ].join("\n");
}

export async function createFieldWorksheet(repoRoot, archive) {
  const [candidate, guide] = await Promise.all([
    readFile(path.join(repoRoot, "builds/published-candidate.json"), "utf8"),
    readFile(path.join(repoRoot, "docs/TEST_LAB.md"), "utf8"),
  ]);
  return renderFieldWorksheet({ archive, candidate: JSON.parse(candidate), guide });
}

const normalizePrompt = text => text.trim().replace(/\s+/gu, " ");
const bareOutcome = /^(?:\*{1,3}|_{1,3}|`)?(?:NOT RUN|PASS|FAIL|BLOCKED)[.!]?(?:\*{1,3}|_{1,3}|`)?[.!]?$/iu;

function hasObservation(lines, guidePrompts) {
  // Pasting the worksheet's own directions is not a field observation,
  // even if a Markdown editor turns them into a quote, list or checklist.
  // Compare the remaining text, not its formatting; free-form observations
  // are still self-reported, not semantically verified here.
  let fence;
  const plainLines = lines.map(line => line.replace(/^\s*(?:>\s*)+/u, "")
    .replace(/^[ \t]*(?:[-+*]|\d{1,9}[.)])(?:[ \t]+(?:\[[ xX]\](?:[ \t]+|$))?|$)/u, ""))
    // Markdown wrappers carry no observation on their own. Keep each
    // enclosed line so pasted guidance is recognized but actual notes remain.
    .filter(line => {
      const delimiter = /^(```+|~~~+)(.*)$/u.exec(line.trim());
      if (!delimiter) return true;
      const [, marker, info] = delimiter;
      if (fence) {
        if (marker[0] !== fence[0] || marker.length < fence.length || info.trim()) return true;
        fence = undefined;
        return false;
      }
      if (marker[0] === "`" && info.includes("`")) return true;
      fence = marker;
      return false;
    });
  // The outcome is already recorded in Status. A bare restatement is not
  // an observation, but an outcome on a line with concrete details may be.
  const observations = plainLines.filter(line => !bareOutcome.test(line.trim()));
  return observations.join("\n").split(/\n[ \t]*\n/u).some(block => {
    let remaining = normalizePrompt(block);
    while (remaining) {
      const copied = guidePrompts.find(prompt => remaining === prompt || remaining.startsWith(prompt + " "));
      if (!copied) return !bareOutcome.test(remaining);
      remaining = remaining.slice(copied.length).trimStart();
    }
    return false;
  });
}

export function reviewFieldWorksheet({ sheet, candidate, guide }) {
  validateCandidate(candidate);
  const lines = sheet.split(/\r?\n/u);
  const identity = [
    "# TeamForge physical field worksheet", "",
    "- Candidate: \`" + candidate.tag + "\`",
    "- Source commit: \`" + candidate.sourceCommit + "\`",
    "- Expected asset: \`" + candidate.filename + "\`",
    "- Local bytes match checked-in SHA-256: \`" + candidate.sha256 + "\`",
  ];
  if (!identity.every((line, index) => lines[index] === line)) {
    throw new Error("Worksheet identity does not match this checkout’s published candidate.");
  }
  const metadataPrefixes = ["- Test date/time + timezone:", "- Windows / Unity versions (Host and Guest):", "- Launcher/runtime and network setup:"];
  const missingSetup = metadataPrefixes.filter((prefix, index) =>
    !lines[identity.length + index]?.startsWith(prefix) || !lines[identity.length + index].slice(prefix.length).trim()).length;
  const rows = fieldWorksheetRows(guide);
  const guidePrompts = rows.flatMap(({ steps, evidence }) => [steps, evidence, `Required evidence: ${evidence}`])
    .map(normalizePrompt).filter(Boolean).sort((left, right) => right.length - left.length);
  const headings = lines.flatMap((line, index) => /^## \d+\./u.test(line) ? [index] : []);
  if (headings.length !== rows.length) throw new Error("Worksheet is missing a scenario or has extra scenarios.");
  const footer = lines.findLastIndex(line => line.trim().length > 0);
  if (lines[footer] !== worksheetFooter || footer <= headings.at(-1)) {
    throw new Error("Worksheet footer is missing or has text after it.");
  }
  const results = rows.map(({ title, steps, evidence }, index) => {
    const start = headings[index];
    const end = headings[index + 1] ?? footer;
    if (lines[start] !== "## " + index + ". " + title) throw new Error("Worksheet scenarios do not match the current guide.");
    const status = /^Status: (NOT RUN|PASS|FAIL|BLOCKED)$/u.exec(lines[start + 2] ?? "")?.[1];
    const structure = ["", steps, "", `Required evidence: ${evidence}`, "", observationLabel];
    if (!status || lines[start + 1] !== "" || start + 3 + structure.length > end ||
        !structure.every((line, offset) => lines[start + 3 + offset] === line)) {
      throw new Error("Invalid worksheet status or evidence fields in scenario " + index + ".");
    }
    const observationLines = lines.slice(start + 3 + structure.length, end);
    if (observationLines.some(line => line.trim() === observationLabel || line.trim() === worksheetFooter ||
        /^Status: (?:NOT RUN|PASS|FAIL|BLOCKED)$/u.test(line.trim()))) {
      throw new Error("Duplicate worksheet evidence fields in scenario " + index + ".");
    }
    return { title, status, missingObservation: status !== "NOT RUN" && !hasObservation(observationLines, guidePrompts) };
  });
  return { missingSetup, results, filled: missingSetup === 0 && results.every(row => row.status === "PASS" && !row.missingObservation) };
}

// Windows PowerShell redirection emits UTF-16LE with a BOM. Accept explicit
// Unicode encodings without guessing from notes or silently replacing bad bytes.
function decodeWorksheet(bytes) {
  const littleEndian = bytes[0] === 0xff && bytes[1] === 0xfe;
  const bigEndian = bytes[0] === 0xfe && bytes[1] === 0xff;
  try {
    const format = littleEndian ? "utf-16le" : bigEndian ? "utf-16be" : "utf-8";
    const text = new TextDecoder(format, { fatal: true }).decode(bytes);
    if (!text.includes("\0")) return text;
  } catch (error) {
    if (!(error instanceof TypeError)) throw error;
  }
  throw new Error("Worksheet text encoding is invalid. Use UTF-8 or UTF-16 with a byte-order mark.");
}

export async function inspectFieldWorksheet(repoRoot, worksheet) {
  const [candidate, guide, sheet] = await Promise.all([
    readFile(path.join(repoRoot, "builds/published-candidate.json"), "utf8"),
    readFile(path.join(repoRoot, "docs/TEST_LAB.md"), "utf8"),
    readFile(worksheet),
  ]);
  return reviewFieldWorksheet({ sheet: decodeWorksheet(sheet), candidate: JSON.parse(candidate), guide });
}
