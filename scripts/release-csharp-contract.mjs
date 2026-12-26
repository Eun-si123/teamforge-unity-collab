import assert from "node:assert/strict";
import { relative } from "node:path";

export function removeCSharpStringsAndComments(source) {
  let output = "";
  let mode = "code";
  let escaped = false;

  for (let index = 0; index < source.length; index += 1) {
    const character = source[index];
    const next = source[index + 1] ?? "";

    if (mode === "line-comment") {
      if (character === "\n") {
        mode = "code";
        output += "\n";
      } else {
        output += " ";
      }
      continue;
    }

    if (mode === "block-comment") {
      if (character === "*" && next === "/") {
        output += "  ";
        index += 1;
        mode = "code";
      } else {
        output += character === "\n" ? "\n" : " ";
      }
      continue;
    }

    if (mode === "string" || mode === "character") {
      output += character === "\n" ? "\n" : " ";
      if (escaped) {
        escaped = false;
      } else if (character === "\\") {
        escaped = true;
      } else if ((mode === "string" && character === '"') || (mode === "character" && character === "'")) {
        mode = "code";
      }
      continue;
    }

    if (mode === "verbatim-string") {
      output += character === "\n" ? "\n" : " ";
      if (character === '"' && next === '"') {
        output += " ";
        index += 1;
      } else if (character === '"') {
        mode = "code";
      }
      continue;
    }

    if (character === "/" && next === "/") {
      output += "  ";
      index += 1;
      mode = "line-comment";
    } else if (character === "/" && next === "*") {
      output += "  ";
      index += 1;
      mode = "block-comment";
    } else if ((character === "@" && next === '"') ||
               (character === "$" && next === "@" && source[index + 2] === '"') ||
               (character === "@" && next === "$" && source[index + 2] === '"')) {
      const consumed = next === '"' ? 2 : 3;
      output += " ".repeat(consumed);
      index += consumed - 1;
      mode = "verbatim-string";
    } else if ((character === "$" && next === '"') || character === '"') {
      const consumed = character === "$" ? 2 : 1;
      output += " ".repeat(consumed);
      index += consumed - 1;
      mode = "string";
    } else if (character === "'") {
      output += " ";
      mode = "character";
    } else {
      output += character;
    }
  }

  assert.equal(mode, "code", `Unterminated C# lexical construct (${mode}).`);
  return output;
}

function assertBalancedCSharp(source, file, root) {
  const stripped = removeCSharpStringsAndComments(source);
  const pairs = { "{": "}", "(": ")", "[": "]" };
  const closing = new Set(Object.values(pairs));
  const stack = [];

  for (const character of stripped) {
    if (pairs[character]) {
      stack.push(pairs[character]);
    } else if (closing.has(character)) {
      assert.equal(stack.pop(), character, `Unbalanced delimiter in ${relative(root, file)}.`);
    }
  }

  assert.equal(stack.length, 0, `Unclosed delimiter in ${relative(root, file)}.`);
}

function assertNoDuplicateCSharpFields(source, file, root) {
  const stripped = removeCSharpStringsAndComments(source);
  const classPattern = /\bclass\s+([A-Za-z_][A-Za-z0-9_]*)[^\{]*\{/g;
  for (const match of stripped.matchAll(classPattern)) {
    const className = match[1];
    const openingBrace = match.index + match[0].lastIndexOf("{");
    let depth = 1;
    let cursor = openingBrace + 1;
    while (cursor < stripped.length && depth > 0) {
      if (stripped[cursor] === "{") depth += 1;
      if (stripped[cursor] === "}") depth -= 1;
      cursor += 1;
    }
    assert.equal(depth, 0, `Could not bound class ${className} in ${relative(root, file)}.`);
    const body = stripped.slice(openingBrace + 1, cursor - 1);
    let memberDepth = 0;
    let directMembers = "";
    for (const character of body) {
      if (character === "{") {
        memberDepth += 1;
        directMembers += " ";
      } else if (character === "}") {
        memberDepth -= 1;
        directMembers += " ";
      } else {
        directMembers += memberDepth === 0 ? character : " ";
      }
    }
    const fields = new Set();
    const fieldPattern = /\bpublic\s+(?:static\s+)?(?:readonly\s+)?[A-Za-z_][A-Za-z0-9_<>.,\[\]?]*\s+([A-Za-z_][A-Za-z0-9_]*)\s*(?:=[^;]*)?;/g;
    for (const field of directMembers.matchAll(fieldPattern)) {
      assert(!fields.has(field[1]), `Duplicate public field ${className}.${field[1]} in ${relative(root, file)}.`);
      fields.add(field[1]);
    }
  }
}

export function validateCSharpSource(source, file, root) {
  assertBalancedCSharp(source, file, root);
  assertNoDuplicateCSharpFields(source, file, root);
  assert(!source.includes("UnityEngine.Object.GetInstanceID"), `Cross-editor ID must not use Instance ID: ${file}`);
  const executableSource = removeCSharpStringsAndComments(source);
  assert(
    !/\b(?:UnityEditor\.)?Progress\s*\.(?:Start|Report|Finish|Remove|GetStatus)\s*\(/u.test(executableSource),
    `Unexpected Unity Progress API lifecycle was introduced in ${relative(root, file)}.`,
  );
}


// Kept in the source-testable contract so packaging does not discover drift
// only after building the Windows binaries. Scope this to the online Active
// launch, not the separate offline-open operation.
export function assertVerifiedActiveLaunchFailureContract(source) {
  const start = source.indexOf("private async Task TryOpenUnityAsync()");
  const end = source.indexOf("private void ShowMissingUnityEditor(", start);
  assert(start >= 0 && end > start, "Verified Active Unity launch method must exist.");
  const body = source.slice(start, end);
  const stripped = removeCSharpStringsAndComments(body);
  const gate = /catch\s*\(Exception exception\)\s*when\s*\(exception is IOException[^\r\n]*\)\s*\{\s*if\s*\(!IsCurrentUnityOperation\(operation\)\)\s*return;\s*try\s*\{\s*var safeDetail = DiagnosticHistory\.Redact\(exception\.Message, _pendingAccessCode, AccessCodeBox\.Password\);\s*ClearPendingAccessCode\(\);\s*InvalidateReadyProject\(\);\s*var status = exception is ExecutionAliasUnavailableException\s*\? safeDetail\s*:\s*;\s*ShowFailure\(status,\s*,\s*safeDetail\);\s*\}\s*finally\s*\{\s*ClearPendingAccessCode\(\);\s*InvalidateReadyProject\(\);\s*\}\s*\}/u;
  const matched = gate.exec(stripped);
  assert(matched, "WP4 Active launch failure must redact before clearing, retire Ready, present only safe detail, and always clean up.");
  const original = body.slice(matched.index, matched.index + matched[0].length);
  assert.match(original,
    /var status = exception is ExecutionAliasUnavailableException\s*\? safeDetail\s*:\s*"[^"\\\r\n]+";\s*ShowFailure\(status, "unity_open_failed", safeDetail\);/u,
    "WP4 Active launch failure status must be redacted detail or the fixed safe message, under the stable code.");
}


// Keep the stronger diagnostic contract shared by source CI and packaged validation.
// Match the actual executable call rather than a historical Bearer-only string.
export function assertUnityDiagnosticRedactionContract(source) {
  const start = source.indexOf("private static string RedactCredentials(string value)");
  const end = source.indexOf("private static string Safe(string value)", start);
  assert(start >= 0 && end > start, "WP5 Unity diagnostic redaction method must exist.");
  const body = source.slice(start, end);
  const masked = removeCSharpStringsAndComments(body);
  const expected = [
    String.raw`result = Regex.Replace(result, @"(?i)(?<![A-Za-z0-9])(authorization[ \t]*:[ \t]*)[^\r\n]*(?:\r?\n[ \t]+[^\r\n]*)*", "$1[redacted]");`,
    String.raw`result = Regex.Replace(result, @"(?i)(?<![A-Za-z0-9])((?:set-cookie|cookie)[ \t]*:[ \t]*)[^\r\n]*(?:\r?\n[ \t]+[^\r\n]*)*", "$1[redacted]");`,
    String.raw`result = Regex.Replace(result, "(?i)(access(?:[-_ ]?code)?|password|token|secret|private[-_ ]?key|api[-_ ]?key)\\s*[=:]\\s*[^\\s;,]+", "$1=[redacted]");`,
  ];
  assert.match(masked, /var token = TeamForgeConnectionService\.Settings\?\.EffectiveAuthenticationToken \?\? string\.Empty;\s*if \(!string\.IsNullOrEmpty\(token\)\) result = result\.Replace\(token,\s*\);/u,
    "WP5 Unity diagnostics must redact the live token.");
  assert(body.includes('if (!string.IsNullOrEmpty(token)) result = result.Replace(token, "[redacted]");'),
    "WP5 Unity diagnostics must replace the live token with the redaction marker.");
  for (const call of expected) {
    const index = body.indexOf(call);
    assert(index >= 0 && masked.slice(index).startsWith("result = Regex.Replace(result,"),
      "WP5 Unity diagnostics must redact all Authorization schemes, folded headers, cookies and named secrets through executable calls.");
  }
  assert.match(masked, /return result;\s*\}/u);
  assert.match(removeCSharpStringsAndComments(source), /private static string Safe\(string value\) => Bound\(RedactCredentials\(value\)\);[\s\S]*private static string SafeForShare\(string value, string endpoint\)[\s\S]*result = RedactCredentials\(result\);[\s\S]*return Bound\(result\);/u,
    "WP5 Unity diagnostics must redact and bound both local and shared output.");
}
