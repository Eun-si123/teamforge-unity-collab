import { fail } from "./errors.mjs";

export function integerOption(options, name, fallback, minimum, maximum) {
  if (options[name] === undefined) {
    return fallback;
  }
  // A bare --port becomes true; blank strings coerce to 0 (an ephemeral port).
  if (typeof options[name] !== "string" || options[name].trim() === "") {
    fail("invalid_cli_option", `--${name} requires an explicit numeric value.`);
  }
  const text = options[name].trim();
  const value = Number(text);
  const invalid = () => fail("invalid_cli_option", `--${name} must be an integer between ${minimum} and ${maximum}.`);
  if (!Number.isInteger(value) || value < minimum || value > maximum) invalid();
  // Keep exact whole-number spellings (including existing exponent and radix
  // forms), but do not let Number() round a fractional input to an integer.
  const decimal = /^[+-]?([0-9]*)(?:\.([0-9]*))?(?:e([+-]?[0-9]+))?$/iu.exec(text);
  if (decimal) {
    const digits = decimal[1] + (decimal[2] ?? "");
    let significantLength = digits.length;
    while (significantLength > 0 && digits[significantLength - 1] === "0") significantLength -= 1;
    const integerLength = decimal[1].length + Number(decimal[3] ?? "0");
    if (significantLength > 0 && significantLength > integerLength) invalid();
  }
  return value;
}
