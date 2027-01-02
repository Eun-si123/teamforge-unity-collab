import { createHash } from "node:crypto";
import { open, readFile } from "node:fs/promises";
import path from "node:path";

const worksheetFooter = "Replace NOT RUN with PASS, FAIL or BLOCKED only from direct observation; preserve failed attempts and leave dependent steps NOT RUN.";
const setupFields = ["Test date/time + timezone", "Windows / Unity versions (Host and Guest)",
  "Launcher/runtime and network setup"];
const setupPrefix = label => "- " + label + ":";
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
    ...setupFields.map(setupPrefix),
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

// Strip ordinary Markdown comments across lines in one observation, but not
// literals inside a code span. Match the exact backtick run.
function stripEvidenceComments(line, state, laterTicks, lineIndex) {
  let literal = "";
  if (state.codeTicks) {
    const closer = Array.from(line.matchAll(/`+/gu)).find(match => match[0] === state.codeTicks);
    if (!closer) return line;
    const end = closer.index + closer[0].length;
    literal = line.slice(0, end);
    line = line.slice(end);
    state.codeTicks = null;
  }
  if (state.commentOpen) {
    const end = line.indexOf("-->");
    if (end < 0) return "";
    line = line.slice(end + 3);
    state.commentOpen = false;
  }
  if (!line.includes("<!--") && !line.includes("`")) return literal + line;
  const markers = [...line.matchAll(/`+|<!--/gu)];
  const nextBackticks = new Map();
  const next = markers.map(() => null);
  for (let i = markers.length - 1; i >= 0; i--) {
    const mark = markers[i][0];
    if (mark === "<!--") continue;
    next[i] = nextBackticks.get(mark) ?? null;
    nextBackticks.set(mark, i);
  }

  const parts = [literal];
  let cursor = 0;
  for (let i = 0; i < markers.length; i++) {
    const { 0: mark, index } = markers[i];
    if (index < cursor) continue;
    let start = index;
    while (start > 0 && line[start - 1] === "\\") start--;
    if ((index - start) % 2) continue;
    if (mark !== "<!--") {
      if (next[i] !== null) i = next[i];
      else if (laterTicks?.get(mark) > lineIndex) {
        state.codeTicks = mark;
        break;
      }
      continue;
    }
    const end = line.indexOf("-->", index + mark.length);
    parts.push(line.slice(cursor, index));
    if (end < 0) {
      state.commentOpen = true;
      return parts.join("");
    }
    cursor = end + 3;
  }
  parts.push(line.slice(cursor));
  return parts.join("");
}

function visibleEvidenceLines(lines) {
  // Pasting the worksheet's own directions is not a field observation,
  // even if a Markdown editor turns them into a quote, list or checklist.
  // Compare the remaining text, not its formatting; free-form observations
  // are still self-reported, not semantically verified here.
  let fence;
  const thematicBreak = /^ {0,3}([-*_])(?:[ \t]*\1){2,}[ \t]*$/u;
  const normalizedLines = lines.map(line => {
    const unquoted = line.replace(/^\s*(?:>\s*)+/u, "");
    // A spaced thematic break is not a list item. Preserve it until we
    // know whether it is formatting or literal output inside a code block.
    return thematicBreak.test(unquoted) ? unquoted :
      unquoted.replace(/^[ \t]*(?:[-+*]|\d{1,9}[.)])(?:[ \t]+(?:\[[ xX]\](?:[ \t]+|$))?|$)/u, "");
  });
  const state = { commentOpen: false, codeTicks: null };
  const plainLines = [];
  const fenceDelimiter = line => /^(`{3,}|~~~+)(.*)$/u.exec(line.trim());
  const validOpening = delimiter => delimiter && (delimiter[1][0] !== "`" || !delimiter[2].includes("`"));
  // A line break does not end a code span, but a paragraph boundary
  // does. Keep the last occurrence per tick width for each paragraph.
  let lastTicks = new Map();
  const paragraphTicks = normalizedLines.map(() => undefined);
  for (let index = normalizedLines.length - 1; index >= 0; index--) {
    const line = normalizedLines[index];
    if (!line.trim() || validOpening(fenceDelimiter(line))) {
      lastTicks = new Map();
      continue;
    }
    paragraphTicks[index] = lastTicks;
    for (const [mark] of line.matchAll(/`+/gu)) {
      if (!lastTicks.has(mark)) lastTicks.set(mark, index);
    }
  }
  let canStartIndentedLiteral = true;
  for (let index = 0; index < normalizedLines.length; index++) {
    const value = normalizedLines[index];
    // Indented code starts at a block boundary, not inside a hidden note.
    if (!fence && !state.commentOpen && canStartIndentedLiteral && /^(?: {4}| {0,3}\t)/u.test(value)) {
      plainLines.push(value);
      continue;
    }
    let line = value;
    let delimiter = fenceDelimiter(line);
    if (!fence && (state.commentOpen || !validOpening(delimiter))) {
      line = stripEvidenceComments(value, state, paragraphTicks[index], index);
      delimiter = fenceDelimiter(line);
    }
    if (delimiter) {
      const [, marker, info] = delimiter;
      if (fence && marker[0] === fence[0] && marker.length >= fence.length && !info.trim()) {
        fence = undefined;
        canStartIndentedLiteral = true;
        continue;
      }
      if (!fence && !state.commentOpen && validOpening(delimiter)) {
        fence = marker;
        canStartIndentedLiteral = false;
        continue;
      }
    }
    if (!fence && !state.codeTicks && thematicBreak.test(line)) line = "";
    plainLines.push(line);
    canStartIndentedLiteral = !line.trim();
  }
  return plainLines;
}

// The Test Lab can copy its default report before recording any checkpoint.
// Match only the complete empty output of TeamForgeEditComparisonBatch.Summary,
// not individual NOT RUN lines in a real partial report or an operator's note.
const emptyEditComparison = [
  "Selected edit comparison — observations only",
  "Visual scope: renderer/mesh presence, renderer enabled and recognized built-in mesh references, not geometry.",
  "Before edit: NOT RUN",
  "After edit: NOT RUN",
  "After local save/reopen: NOT RUN",
  "After local reconnect: NOT RUN",
  "This is not signed or full release verification.",
];

const foldedEmptyEditComparison = emptyEditComparison.join(" ");

// Unity's Test Lab and Compare Edits display these before any observation
// exists. Exclude only known prompts, not actual comparison failures or notes.
const unrunUnityLabels = [
  "NOT RUN — Start Host on PC A, then join from PC B.",
  "NOT RUN — select the same Scene object on each PC to compare Inspector components.",
  "NOT RUN — select a loaded Scene GameObject (not a Project asset).",
  "NOT RUN — connect to a verified Host session first.",
  "NOT RUN — the connection changed after the last check. Run checks on the current session.",
  "NOT RUN — the remote connections from the last check are no longer in Presence. Run checks again with a peer.",
  "NOT RUN — PC A에서 Host를 시작하고 PC B에서 참가하세요.",
  "NOT RUN — 각 PC에서 같은 Scene 오브젝트를 선택해 비교하세요.",
  "NOT RUN — 먼저 Host의 세션에 연결하세요.",
  "NOT RUN — 열린 Scene에 있는 오브젝트를 선택하세요. Project의 파일은 안 돼요.",
  "NOT RUN — 지난번에 확인한 사람이 나갔어요. 다른 사람이 있을 때 다시 확인하세요.",
  "NOT RUN — 확인한 뒤에 연결이 바뀌었어요. 지금 세션에서 다시 확인하세요.",
  "NOT RUN — capture or compare the current selection again.",
  "NOT RUN — choose the same shared Scene object in both Editors.",
  "NOT COMPARABLE — paste a fresh code from the other Editor.",
  "NOT COMPARABLE — paste the other Editor’s observation code.",
].flatMap(label => [label, ...["`", "``", "*", "**", "***", "_", "__", "___"]
  .map(mark => mark + label + mark)]);


function withoutEmptyEditComparisons(lines) {
  const evidence = [];
  for (let i = 0; i < lines.length; i++) {
    if (emptyEditComparison.every((expected, offset) => lines[i + offset]?.trim() === expected)) {
      i += emptyEditComparison.length - 1;
    } else {
      evidence.push(lines[i]);
    }
  }
  return evidence;
}

function hasObservation(lines, guidePrompts) {
  // The outcome is already recorded in Status. A bare restatement is not
  // an observation, but an outcome on a line with concrete details may be.
  const boilerplate = [...unrunUnityLabels, ...guidePrompts];
  const observations = withoutEmptyEditComparisons(visibleEvidenceLines(lines))
    .filter(line => !bareOutcome.test(line.trim()));
  return observations.join("\n").split(/\n[ \t]*\n/u).some(block => {
    let remaining = normalizePrompt(block);
    while (remaining) {
      const copied = boilerplate.find(prompt => remaining === prompt || remaining.startsWith(prompt + " "));
      if (!copied) return remaining !== foldedEmptyEditComparison && !bareOutcome.test(remaining);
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
  const missingSetupFields = setupFields.filter((label, index) => {
    const prefix = setupPrefix(label);
    const field = lines[identity.length + index];
    return !field?.startsWith(prefix) || !hasObservation([field.slice(prefix.length)], []);
  });
  const missingSetup = missingSetupFields.length;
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
  return { missingSetup, missingSetupFields, results, filled: missingSetup === 0 && results.every(row => row.status === "PASS" && !row.missingObservation) };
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
