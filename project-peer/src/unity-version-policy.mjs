// Read the marker as a text file: the Launcher reader also strips a leading
// UTF-8 BOM. Do not change the bytes used for signing or broaden version admission.
export function parseUnityProjectVersionMarker(source, { requireInline = false } = {}) {
  const marker = source.replace(/^\uFEFF/u, "");
  // A merge or manual edit can leave competing Editor fields. Do not select
  // the first parseable value and ignore the other declaration.
  if (marker.match(/^m_EditorVersion:/gmu)?.length !== 1) return null;
  const field = marker.match(/^m_EditorVersion:(\s*)(\S+)[ \t]*\r?$/mu);
  // Matching-copy reuse has always required the value on the same line.
  if (!field || (requireInline && /[^ \t]/u.test(field[1]))) return null;
  return field[2];
}

// Source-project admission only. Keep the full version token for descriptors,
// hashes and exact Editor matching; a family classification is not release proof.
export function classifyUnityProjectVersion(value) {
  if (typeof value !== "string" || value.length === 0 || value.length > 64) return null;
  const match = /^6000\.(3|6)\.[0-9]+f[0-9]+$/u.exec(value);
  // JavaScript's $ can match before a final newline. Require the entire token.
  if (!match || match[0] !== value) return null;
  return match[1] === "3" ? "lts" : "experimental";
}
