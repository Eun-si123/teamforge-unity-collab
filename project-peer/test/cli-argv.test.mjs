import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdir, readdir, readFile } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { cleanup, temporaryRoot } from "./helpers.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";

const entrypoint = fileURLToPath(new URL("../src/cli.mjs", import.meta.url));

async function runCli(args, verify, { launchSettings = false } = {}) {
  const root = await temporaryRoot();
  try {
    const managed = path.join(root, "managed");
    await mkdir(managed);
    const managedArgs = launchSettings ? [] : ["--managed-root", managed];
    const result = spawnSync(process.execPath, [entrypoint, ...managedArgs, ...args], {
      cwd: root, encoding: "utf8", timeout: 10_000,
    });
    assert.ifError(result.error);
    verify(result);
    assert.deepEqual(await readdir(managed), []);
    assert.deepEqual(await readdir(root), ["managed"]);
  } finally {
    await cleanup(root);
  }
}

test("unknown commands fail without initializing managed Project Peer state", async () => {
  await runCli(["statsu"], ({ status, stdout, stderr }) => {
    assert.equal(status, 1);
    assert.equal(stdout, "");
    assert.match(stderr, /^invalid_command: Unknown command 'statsu'\./);
  });
});

test("the standard top-level -h shortcut prints help without initializing managed state", async () => {
  await runCli(["-h"], ({ status, stdout, stderr }) => {
    assert.equal(status, 0, stderr);
    assert.match(stdout, /^TeamForge Project Peer /);
    assert.match(stdout, /\nCommands:\n/);
    assert.equal(stderr, "");
  });
});

test("the long --help form stays read-only", async () => {
  await runCli(["--help"], ({ status, stdout, stderr }) => {
    assert.equal(status, 0, stderr);
    assert.match(stdout, /^TeamForge Project Peer /);
    assert.equal(stderr, "");
  });
});

test("extra positional words are rejected before running known Peer commands", async () => {
  for (const args of [
    ["init-owner", "typo", "--output", "unexpected-owner.json"],
    ["owner-key", "backup", "typo", "--project-id", "sample", "--output", "unexpected.json"],
    ["invite", "import", "typo", "--file", "missing.json"],
    ["status", "sample", "--project-id", "sample"],
  ]) {
    await runCli(args, ({ status, stdout, stderr }) => {
      assert.equal(status, 1);
      assert.equal(stdout, "");
      assert.match(stderr, /^invalid_cli_argument: Unexpected positional argument\./u);
    });
  }
});

test("unexpected positional words stop transfer commands before settings and identity writes", async (t) => {
  for (const command of ["publish", "seed", "repair-source-descriptor", "sync"]) {
    await t.test(command, async () => {
      const launchSettings = command !== "sync";
      const options = launchSettings ? ["--launch-settings", "no-such-settings.json"] : [];
      await runCli([command, ...options, "typo"], ({ status, stdout, stderr }) => {
        assert.equal(status, 1);
        assert.equal(stdout, "");
        assert.match(stderr, /^invalid_cli_argument: Unexpected positional argument\./u);
      }, { launchSettings });
    });
  }
});

test("launch settings reject a separate Project UUID before reading settings or writing state", async () => {
  for (const command of ["publish", "seed", "repair-source-descriptor"]) {
    await runCli([command, "--launch-settings", "no-such-settings.json",
      "--project-uuid", "12345678-1234-4123-b123-123456789abc"], ({ status, stdout, stderr }) => {
      assert.equal(status, 1);
      assert.equal(stdout, "");
      assert.match(stderr, /^unsafe_launch_override: --project-uuid cannot override /u);
    }, { launchSettings: true });
  }
});

test("transfer commands report missing required options without creating a Peer identity", async (t) => {
  for (const [args, field] of [
    [["publish"], "project-id"],
    [["publish", "--project-id", "sample"], "session"],
    [["publish", "--project-id", "sample", "--session", "demo"], "project-root"],
    [["seed"], "project-id"],
    [["seed", "--project-id", "sample"], "session"],
    [["sync"], "invite"],
    [["sync", "--invite"], "invite"],
  ]) {
    await t.test(args.join(" "), () => runCli(args, ({ status, stdout, stderr }) => {
      assert.equal(status, 1);
      assert.equal(stdout, "");
      assert.equal(stderr.trim(), `missing_cli_option: --${field} is required.`);
    }));
  }
});

test("repair and sync reject invalid startup arguments before Peer identity writes", async () => {
  for (const [args, error] of [
    [["repair-source-descriptor"], "missing_cli_option: repair-source-descriptor requires --launch-settings FILE."],
    [["sync", "--peer-selection", "invalid"], "invalid_cli_option: --peer-selection must be balanced or verified-throughput."],
  ]) {
    await runCli(args, ({ status, stdout, stderr }) => {
      assert.equal(status, 1);
      assert.equal(stdout, "");
      assert.equal(stderr.trim(), error);
    });
  }
});

test("positional validation preserves nested syntax, help, and unknown command errors", async () => {
  await runCli(["invite", "import"], ({ status, stderr }) => {
    assert.equal(status, 1);
    assert.match(stderr, /^missing_cli_option: /u);
  });
  await runCli(["publish", "typo", "--help"], ({ status, stdout, stderr }) => {
    assert.equal(status, 0, stderr);
    assert.match(stdout, /^TeamForge Project Peer /u);
    assert.equal(stderr, "");
  });
  await runCli(["not-a-command", "extra"], ({ status, stdout, stderr }) => {
    assert.equal(status, 1);
    assert.equal(stdout, "");
    assert.match(stderr, /^invalid_command: Unknown command 'not-a-command'\./u);
  });
});

test("standalone option terminator sends remaining words to positional validation", async () => {
  for (const args of [
    ["status", "--project-id", "sample", "--", "typo"],
    ["publish", "--", "--launch-settings", "no-such-settings.json"],
  ]) {
    await runCli(args, ({ status, stdout, stderr }) => {
      assert.equal(status, 1);
      assert.equal(stdout, "");
      assert.match(stderr, /^invalid_cli_argument: Unexpected positional argument\./u);
    });
  }
});

test("option terminator with no trailing words preserves required option checks", async () => {
  await runCli(["status", "--"], ({ status, stderr }) => {
    assert.equal(status, 1);
    assert.match(stderr, /^missing_cli_option: /u);
  });
});

test("status rejects a value for its bare verbose flag without repeating the value", async () => {
  for (const args of [
    ["--verbose", "stray-label"],
    ["--verbose=stray-label"],
    ["--verbose="],
    ["--verbose=stray-label", "--verbose"],
  ]) {
    await runCli(["status", "--project-id", "sample", ...args], ({ status, stdout, stderr }) => {
      assert.equal(status, 1);
      assert.equal(stdout, "");
      assert.equal(stderr.trim(), "invalid_cli_option: --verbose does not take a value.");
    });
  }
});

test("status accepts absent and bare verbose flags, including before the terminator", async () => {
  for (const args of [[], ["--verbose"], ["--verbose", "--"]]) {
    await runCli(["status", "--project-id", "sample", ...args], ({ status, stdout, stderr }) => {
      assert.equal(status, 0, stderr);
      assert.equal(stderr, "");
      assert.deepEqual(JSON.parse(stdout), { initialized: false, projectId: "sample" });
    });
  }
  await runCli(["status", "--verbose=ignored", "--help"], ({ status, stdout, stderr }) => {
    assert.equal(status, 0, stderr);
    assert.match(stdout, /status --project-id NAME.*\[--verbose\]/u);
  });
});

test("bare verbose output keeps actual initialized Project details read-only", async () => {
  const root = await temporaryRoot();
  try {
    const engine = new ProjectPeerEngine({ managedRoot: root });
    const project = await engine.ensureProject({ projectId: "sample" });
    const record = path.join(engine.metadataRoot(project.projectUuid), "project.json");
    const before = await readFile(record);
    function status(...options) {
      const result = spawnSync(process.execPath, [
        entrypoint, "status", "--project-id", "sample", "--managed-root", root, ...options,
      ], { cwd: root, encoding: "utf8", timeout: 10_000 });
      assert.ifError(result.error);
      assert.equal(result.status, 0, result.stderr);
      assert.equal(result.stderr, "");
      return JSON.parse(result.stdout);
    }
    const quiet = status();
    assert.equal(quiet.initialized, true);
    assert.equal("projectUuid" in quiet, false);
    assert.equal("metadataRoot" in quiet, false);
    const verbose = status("--verbose");
    assert.deepEqual(verbose, {
      ...quiet, projectUuid: project.projectUuid, metadataRoot: engine.metadataRoot(project.projectUuid),
      manifestHash: "", publisherKeyId: "",
    });
    assert.deepEqual(status("--verbose", "--"), verbose);
    assert.deepEqual(await readFile(record), before);
  } finally {
    await cleanup(root);
  }
});
