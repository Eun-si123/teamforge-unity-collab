import assert from "node:assert/strict";
import test from "node:test";
import { integerOption } from "../src/cli-numeric.mjs";

test("integer CLI options reject blank and valueless inputs", () => {
  for (const name of ["port", "retry-rounds"]) {
    for (const value of ["", " ", "\t", "\r\n", true]) {
      assert.throws(
        () => integerOption({ [name]: value }, name, 3, 0, 65_535),
        { code: "invalid_cli_option" },
        `${name}=${JSON.stringify(value)}`,
      );
    }
  }
});

test("integer CLI options retain fallback, explicit zero, bounded integers and error handling", () => {
  assert.equal(integerOption({}, "port", 5091, 0, 65_535), 5091);
  assert.equal(integerOption({ port: "0" }, "port", 5091, 0, 65_535), 0);
  assert.equal(integerOption({ port: " 5091 " }, "port", 0, 0, 65_535), 5091);
  assert.equal(integerOption({ concurrency: "4" }, "concurrency", 1, 1, 64), 4);
  for (const value of ["-1", "65536", "1.5", "Infinity", "not-a-number"]) {
    assert.throws(() => integerOption({ port: value }, "port", 5091, 0, 65_535), { code: "invalid_cli_option" });
  }
});

test("integer CLI options reject fractional inputs rounded to integers", () => {
  for (const value of ["1.0000000000000001", "1e-9999", ".00000000000000001e-9999", "5000.00000000000001", "999.99999999999999"]) {
    assert.throws(() => integerOption({ port: value }, "port", 5080, 0, 65_535),
      { code: "invalid_cli_option" }, `port=${value}`);
  }
});

test("integer CLI options retain exact whole-number spellings", () => {
  assert.equal(integerOption({ port: "0".repeat(8192) + "5080" }, "port", 1, 0, 65_535), 5080);
  for (const [text, expected] of [[" 05080 ", 5080], ["5080.0", 5080], ["5e3", 5000], [".5e4", 5000],
    ["5.5e1", 55], ["0x13d9", 5081], ["0b10001", 17], ["0o10", 8], ["+5080", 5080], ["-0", -0],
    ["0", 0], ["0e-9999", 0], ["65535", 65_535]]) {
    assert.equal(integerOption({ port: text }, "port", 1, 0, 65_535), expected, `port=${text}`);
  }
});
