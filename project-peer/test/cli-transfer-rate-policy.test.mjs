import assert from "node:assert/strict";
import test from "node:test";
import { transferRateOption } from "../src/cli-policy.mjs";

const legacy = "max-bytes-per-second";
const explicit = "partial-seed-max-bytes-per-second";
for (const name of [legacy, explicit]) {
  test(`${name} rejects rates rounded to a legal integer`, () => {
    for (const value of ["65536.000000000001", "1073741824.00000001", "1e-400", "65535999999999999e-12"]) {
      assert.throws(() => transferRateOption({ [name]: value }, { sync: true }), {
        code: "invalid_cli_option",
      }, value);
    }
  });

  test(`${name} preserves exact integer spellings and boundaries`, () => {
    for (const [value, expected] of [
      ["0", 0], ["-0", -0], [" 65536 ", 65536], ["65536.000", 65536],
      ["6.5536e4", 65536], ["0x10000", 65536], ["1073741824", 1073741824],
    ]) {
      assert.equal(transferRateOption({ [name]: value }, { sync: true }), expected, value);
    }
    for (const value of [true, "", "65535", "1073741825"]) {
      assert.throws(() => transferRateOption({ [name]: value }, { sync: true }), { code: "invalid_cli_option" });
    }
  });
}

test("sync compares validated rates, not their equivalent spellings", () => {
  assert.equal(transferRateOption({ [legacy]: "65536.0", [explicit]: "0x10000" }, { sync: true }), 65536);
  assert.throws(() => transferRateOption({ [legacy]: "0", [explicit]: "65536" }, { sync: true }), {
    code: "conflicting_cli_options",
  });
});
