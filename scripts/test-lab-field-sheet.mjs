import { createHash } from "node:crypto";
import { open, readFile } from "node:fs/promises";
import path from "node:path";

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

export async function renderFieldWorksheet({ archive, candidate, guide }) {
  if (!candidate || candidate.schemaVersion !== 1 || !/^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$/u.test(candidate.tag ?? "") ||
      !/^[a-z0-9][a-z0-9._-]{0,179}\.zip$/iu.test(candidate.filename ?? "") ||
      !/^[a-f0-9]{40}$/u.test(candidate.sourceCommit ?? "") || !/^[a-f0-9]{64}$/u.test(candidate.sha256 ?? "")) {
    throw new Error("Published candidate identity is invalid.");
  }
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
      "Actual observation / sanitized evidence:",
      "",
    ]),
    "Replace NOT RUN with PASS, FAIL or BLOCKED only from direct observation; preserve failed attempts and leave dependent steps NOT RUN.",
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
