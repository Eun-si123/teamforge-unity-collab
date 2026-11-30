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
