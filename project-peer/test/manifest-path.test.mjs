import assert from "node:assert/strict";
import test from "node:test";
import { mkdir, readFile, readdir, rename, rm, symlink, writeFile } from "node:fs/promises";
import path from "node:path";
import { randomUUID } from "node:crypto";
import { ChunkStore } from "../src/content-store.mjs";
import {
  buildManifest,
  assertEmbeddedPackageCoverage,
  calculateManifestHash,
  uniqueManifestChunks,
  validateManifest,
} from "../src/manifest.mjs";
import { assertProjectContentUnchanged, discoverProjectContent, discoverProjectFiles, listedEntryKind, normalizeRelativePath } from "../src/path-policy.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

test("manifest is deterministic, sorted, hash-sensitive, and reassembles 1 MiB chunks", async () => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    const large = Buffer.alloc(2_300_000);
    for (let index = 0; index < large.length; index += 1) large[index] = index % 251;
    await createUnityProject(project, {
      assetFiles: { "Assets/Large.bin": large, "Assets/Empty.txt": "" },
    });
    const projectUuid = randomUUID();
    const firstStore = new ChunkStore(path.join(root, "store-a"));
    const secondStore = new ChunkStore(path.join(root, "store-b"));
    const first = await buildManifest({ projectRoot: project, projectUuid, baselineRevision: 1, store: firstStore });
    const second = await buildManifest({ projectRoot: project, projectUuid, baselineRevision: 1, store: secondStore });
    assert.deepEqual(first.manifest, second.manifest);
    assert.equal(first.manifestHash, second.manifestHash);
    assert.equal(calculateManifestHash(first.manifest), first.manifestHash);
    validateManifest(first.manifest, { expectedManifestHash: first.manifestHash });
    const largeEntry = first.manifest.files.find((file) => file.path === "Assets/Large.bin");
    assert.deepEqual(largeEntry.chunks.map((chunk) => chunk.size), [1_048_576, 1_048_576, 202_848]);
    const assembled = Buffer.concat(await Promise.all(
      largeEntry.chunks.map((chunk) => firstStore.read(chunk.hash, chunk.size)),
    ));
    assert.deepEqual(assembled, large);
    assert.deepEqual(
      first.manifest.files.map((file) => file.path),
      [...first.manifest.files.map((file) => file.path)].sort(),
    );

    await writeFile(path.join(project, "Assets", "Empty.txt"), "changed");
    const changed = await buildManifest({
      projectRoot: project,
      projectUuid,
      baselineRevision: 1,
      store: new ChunkStore(path.join(root, "store-c")),
    });
    assert.notEqual(changed.manifestHash, first.manifestHash);
  } finally {
    await cleanup(root);
  }
});

test("manifest refuses a discovered file swapped to an external symlink before hashing", async (context) => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    await createUnityProject(project, {
      assetFiles: { "Assets/A.txt": "first", "Assets/B.txt": "original" },
    });
    const outside = path.join(root, "outside.txt");
    await writeFile(outside, "synthetic-outside-data");
    const probe = path.join(root, "symlink-probe");
    try {
      await symlink(outside, probe, "file");
    } catch (error) {
      if (["EPERM", "EACCES", "ENOTSUP"].includes(error.code)) {
        context.skip(`Symlink creation unavailable: ${error.code}`);
        return;
      }
      throw error;
    }
    await rm(probe);
    const store = new ChunkStore(path.join(root, "store"));
    const put = store.put.bind(store);
    let swapped = false;
    store.put = async (...args) => {
      if (!swapped) {
        swapped = true;
        await rm(path.join(project, "Assets", "B.txt"));
        await symlink(outside, path.join(project, "Assets", "B.txt"), "file");
      }
      return put(...args);
    };
    await assert.rejects(
      () => buildManifest({ projectRoot: project, projectUuid: randomUUID(), baselineRevision: 1, store }),
      { code: "source_changed" },
    );
    assert(swapped, "The fixture must swap the file after discovery.");
  } finally {
    await cleanup(root);
  }
});

test("manifest refuses a discovered directory replaced by an external junction", async (context) => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    await createUnityProject(project, {
      assetFiles: { "Assets/A.txt": "first", "Assets/Nested/B.txt": "original" },
    });
    const outside = path.join(root, "outside-dir");
    await mkdir(outside);
    await writeFile(path.join(outside, "B.txt"), "synthetic-outside-data");
    const probe = path.join(root, "junction-probe");
    try {
      await symlink(outside, probe, "junction");
    } catch (error) {
      if (["EPERM", "EACCES", "ENOTSUP"].includes(error.code)) {
        context.skip(`Directory link creation unavailable: ${error.code}`);
        return;
      }
      throw error;
    }
    await rm(probe);
    const store = new ChunkStore(path.join(root, "store"));
    const put = store.put.bind(store);
    let swapped = false;
    store.put = async (...args) => {
      if (!swapped) {
        swapped = true;
        await rm(path.join(project, "Assets", "Nested"), { recursive: true });
        await symlink(outside, path.join(project, "Assets", "Nested"), "junction");
      }
      return put(...args);
    };
    await assert.rejects(
      () => buildManifest({ projectRoot: project, projectUuid: randomUUID(), baselineRevision: 1, store }),
      { code: "source_changed" },
    );
    assert(swapped, "The fixture must swap the directory after discovery.");
  } finally {
    await cleanup(root);
  }
});

test("path policy rejects traversal, absolute, control, backslash, and non-NFC paths", () => {
  for (const invalid of [
    "../escape", "/absolute", "C:\\absolute", "//server/share", "Assets//Bad",
    "Assets/./Bad", "Assets/Bad\nName", "Assets\\Backslash", "Assets/e\u0301.txt",
    "Assets/CON", "Assets/nul.txt", "Assets/COM1.asset", "Assets/LPT9",
    "Assets/trailing. ", "Assets/trailing.", "Assets/name:stream", "Assets/bad?.txt",
  ]) {
    assert.throws(() => normalizeRelativePath(invalid));
  }
  assert.equal(normalizeRelativePath("Assets/é.txt"), "Assets/é.txt");
});

test("scanner includes internal local UPM, excludes generated/secrets/self-reference, and rejects external package", async () => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    await createUnityProject(project, {
      dependencies: { "com.test.local": "file:Local/com.test.local" },
    });
    await mkdir(path.join(project, "Packages", "Local", "com.test.local"), { recursive: true });
    await writeFile(
      path.join(project, "Packages", "Local", "com.test.local", "package.json"),
      `${JSON.stringify({ name: "com.test.local", version: "1.0.0" })}\n`,
    );
    await writeFile(path.join(project, "Packages", "Local", "com.test.local", "Runtime.cs"), "class X {}\n");
    await writeFile(path.join(project, "Assets", ".env"), "TOKEN=secret\n");
    await writeFile(path.join(project, "Assets", "secret.key"), "secret\n");
    await writeFile(path.join(project, "Assets", "editor.dmp"), "crash\n");
    await writeFile(path.join(project, "Assets", "signing.pfx"), "secret\n");
    await writeFile(path.join(project, "Assets", "session.token"), "secret\n");
    await writeFile(path.join(project, "ProjectSettings", "TeamForgeProject.json"), "{\"self\":true}\n");
    for (const excludedDirectory of [
      ".git", ".vs", "Library", "Temp", "Logs", "obj", "UserSettings",
      "Build", "Builds", "Crash", "Crashes", "MemoryCaptures", "Recordings", "artifacts",
    ]) {
      await mkdir(path.join(project, "Assets", excludedDirectory), { recursive: true });
      await writeFile(
        path.join(project, "Assets", excludedDirectory, "must-not-transfer.txt"),
        "ignored\n",
      );
    }

    const files = await discoverProjectFiles(project);
    const paths = files.map((file) => file.path);
    assert(paths.includes("Packages/Local/com.test.local/package.json"));
    assert(paths.includes("Packages/Local/com.test.local/Runtime.cs"));
    assert(!paths.some((file) => file.includes(".env") || file.endsWith("secret.key") ||
      file.endsWith("editor.dmp") || file.endsWith("signing.pfx") ||
      file.endsWith("session.token") || file.includes("TeamForgeProject.json") ||
      file.endsWith("must-not-transfer.txt")));

    await writeFile(
      path.join(project, "Packages", "manifest.json"),
      JSON.stringify({ dependencies: { "com.bad.external": "file:../../outside-package" } }),
    );
    await assert.rejects(() => discoverProjectFiles(project), { code: "external_local_package" });
  } finally {
    await cleanup(root);
  }
});

test("scanner keeps imported folders of packages, and says what Guests do not get because of its name", async () => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    await createUnityProject(project);
    const tool = path.join(project, "Packages", "com.example.tool");
    await mkdir(path.join(tool, "Editor", "Build"), { recursive: true });
    await mkdir(path.join(project, "Assets", "Secrets"), { recursive: true });
    await mkdir(path.join(project, "Assets", "Temp"), { recursive: true });
    const write = (name, text = "class X {}\n") => writeFile(path.join(project, name), text);
    await write("Packages/com.example.tool/package.json", `${JSON.stringify({ name: "com.example.tool", version: "1.0.0" })}\n`);
    for (const name of ["Packages/com.example.tool/Editor/Build", "Packages/com.example.tool/Editor/Build/Tool.cs", "Assets/AuthToken.cs",
      "Assets/Credentials.cs", "Assets/Secrets", "Assets/Secrets/Door.cs", "Assets/signing.pfx"]) await write(`${name}.meta`, "guid\n");
    for (const name of ["Packages/com.example.tool/Editor/Build/Tool.cs", "Assets/AuthToken.cs", "Assets/Credentials.cs", "Assets/Secrets/Door.cs",
      "Assets/Temp/left.txt", "Assets/signing.pfx", "Assets/credentials.json"]) await write(name);
    const { files, omitted } = await discoverProjectContent(project);
    const paths = files.map(file => file.path);
    assert(paths.includes("Packages/com.example.tool/Editor/Build/Tool.cs"));
    for (const name of ["Assets/AuthToken.cs", "Assets/Credentials.cs", "Assets/Secrets/Door.cs", "Assets/Temp/left.txt", "Assets/signing.pfx", "Assets/credentials.json"]) assert(!paths.includes(name), name);
    // What Unity has not imported is nobody's loss.
    assert.deepEqual(omitted, { count: 4, paths: ["Assets/AuthToken.cs", "Assets/Credentials.cs", "Assets/Secrets", "Assets/signing.pfx"] });
  } finally {
    await cleanup(root);
  }
});

test("scanner includes unlisted Embedded Packages, package metadata, and companion .meta without secrets", async () => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    await createUnityProject(project);
    const embedded = path.join(project, "Packages", "com.example.embedded");
    await mkdir(path.join(embedded, "Editor"), { recursive: true });
    await mkdir(path.join(embedded, "Runtime"), { recursive: true });
    await writeFile(
      path.join(embedded, "package.json"),
      `${JSON.stringify({ name: "com.example.embedded", version: "2.3.4" })}\n`,
    );
    await writeFile(path.join(embedded, "Editor", "Tool.cs"), "class EmbeddedTool {}\n");
    await writeFile(path.join(embedded, "Editor", "Tool.cs.meta"), "fileFormatVersion: 2\n");
    await writeFile(path.join(embedded, "Runtime", "Runtime.asmdef"), "{}\n");
    await writeFile(path.join(project, "Packages", "com.example.embedded.meta"), "fileFormatVersion: 2\n");
    await writeFile(path.join(embedded, ".env"), "TEAMFORGE_AUTH_TOKEN=must-not-transfer\n");
    await mkdir(path.join(embedded, ".env.local"), { recursive: true });
    await writeFile(path.join(embedded, ".env.local", "hidden.txt"), "must-not-transfer\n");
    await writeFile(path.join(embedded, "owner.key"), "must-not-transfer\n");

    const store = new ChunkStore(path.join(root, "store-a"));
    const first = await buildManifest({
      projectRoot: project,
      projectUuid: randomUUID(),
      baselineRevision: 1,
      store,
    });
    const paths = first.manifest.files.map((file) => file.path);
    for (const expected of [
      "Packages/manifest.json",
      "Packages/packages-lock.json",
      "Packages/com.example.embedded.meta",
      "Packages/com.example.embedded/package.json",
      "Packages/com.example.embedded/Editor/Tool.cs",
      "Packages/com.example.embedded/Editor/Tool.cs.meta",
      "Packages/com.example.embedded/Runtime/Runtime.asmdef",
    ]) {
      assert(paths.includes(expected), `Expected Embedded Package path ${expected}.`);
    }
    assert(!paths.some((candidate) => candidate.includes("/.env") || candidate.endsWith("owner.key")));
    assert.deepEqual(first.embeddedPackages, [{
      name: "com.example.embedded",
      version: "2.3.4",
      path: "Packages/com.example.embedded",
      fileCount: 4,
      totalBytes: first.manifest.files
        .filter((file) => file.path.startsWith("Packages/com.example.embedded/"))
        .reduce((sum, file) => sum + file.size, 0),
      totalChunks: 4,
    }]);
    await assert.rejects(
      () => assertEmbeddedPackageCoverage(project, first.manifest.files.filter((file) =>
        file.path !== "Packages/com.example.embedded/package.json")),
      { code: "embedded_package_missing_from_manifest" },
    );

    const originalEntry = first.manifest.files.find((file) =>
      file.path === "Packages/com.example.embedded/Editor/Tool.cs");
    await writeFile(path.join(embedded, "Editor", "Tool.cs"), "class EmbeddedTool { int Changed; }\n");
    const changed = await buildManifest({
      projectRoot: project,
      projectUuid: first.manifest.projectUuid,
      baselineRevision: 2,
      store: new ChunkStore(path.join(root, "store-b")),
    });
    const changedEntry = changed.manifest.files.find((file) => file.path === originalEntry.path);
    assert.notEqual(changed.manifestHash, first.manifestHash);
    assert.notEqual(changedEntry.fileHash, originalEntry.fileHash);
    assert.notEqual(changedEntry.chunks[0].hash, originalEntry.chunks[0].hash);

    await rm(embedded, { recursive: true });
    await rm(path.join(project, "Packages", "com.example.embedded.meta"));
    const removed = await buildManifest({
      projectRoot: project,
      projectUuid: first.manifest.projectUuid,
      baselineRevision: 3,
      store: new ChunkStore(path.join(root, "store-c")),
    });
    assert.equal(removed.embeddedPackages.length, 0);
    assert(!removed.manifest.files.some((file) => file.path.startsWith("Packages/com.example.embedded")));
  } finally {
    await cleanup(root);
  }
});

test("local Package references use Unity's Packages base and retain fail-closed containment", async () => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    await createUnityProject(project);
    const dependencies = {
      "com.example.internal": "file:../LocalPackages/com.example.internal",
      "com.example.windows": "file:..\\LocalPackages\\com.example.windows",
      "com.example.direct": "file:com.example.direct",
      "com.example.deep": "file:Nested/Safe/../com.example.deep",
    };
    const packages = [
      ["LocalPackages/com.example.internal", "com.example.internal"],
      ["LocalPackages/com.example.windows", "com.example.windows"],
      ["Packages/com.example.direct", "com.example.direct"],
      ["Packages/Nested/com.example.deep", "com.example.deep"],
    ];
    for (const [relative, name] of packages) {
      const packageRoot = path.join(project, ...relative.split("/"));
      await mkdir(packageRoot, { recursive: true });
      await writeFile(
        path.join(packageRoot, "package.json"),
        `${JSON.stringify({ name, version: "1.0.0" })}\n`,
      );
      await writeFile(path.join(packageRoot, "Runtime.cs"), `class ${name.replaceAll(".", "_")} {}\n`);
    }
    await writeFile(
      path.join(project, "Packages", "manifest.json"),
      `${JSON.stringify({ dependencies }, null, 2)}\n`,
    );

    const discovery = await discoverProjectContent(project);
    const paths = discovery.files.map((file) => file.path);
    for (const [relative] of packages) {
      assert(paths.includes(`${relative}/package.json`));
      assert(paths.includes(`${relative}/Runtime.cs`));
      assert(discovery.files
        .filter((file) => file.path.startsWith(`${relative}/`))
        .every((file) => file.kind === "package"));
    }
    assert(paths.every((candidate) => !candidate.includes("\\")));
    assert.equal(new Set(paths).size, paths.length);

    const outside = path.join(root, "outside");
    await mkdir(outside, { recursive: true });
    await writeFile(
      path.join(outside, "package.json"),
      `${JSON.stringify({ name: "com.example.external", version: "1.0.0" })}\n`,
    );
    await mkdir(path.join(project, "Packages", "no-package-json"), { recursive: true });
    await writeFile(path.join(project, "Packages", "not-a-directory"), "not a package directory\n");

    for (const [specification, code] of [
      ["file:../../outside", "external_local_package"],
      ["file:%2e%2e/%2e%2e/outside", "external_local_package"],
      ["file:C:/outside", "external_local_package"],
      ["file:C:\\outside", "external_local_package"],
      ["file:C:relative/package", "external_local_package"],
      ["file://server/share/package", "external_local_package"],
      ["file:\\\\server\\share\\package", "external_local_package"],
      ["file:\\outside", "external_local_package"],
      ["file:https://example.invalid/package", "external_local_package"],
      ["file:..", "external_local_package"],
      ["file:LocalPackages/com.example.internal", "invalid_embedded_package"],
      ["file:Packages/Local/com.example.internal", "invalid_embedded_package"],
      ["file:missing", "invalid_embedded_package"],
      ["file:no-package-json", "invalid_embedded_package"],
      ["file:not-a-directory", "invalid_embedded_package"],
      ["file:%ZZ", "invalid_local_package"],
      ["file:com.example.internal?query", "invalid_local_package"],
    ]) {
      await writeFile(
        path.join(project, "Packages", "manifest.json"),
        JSON.stringify({ dependencies: { "com.example.external": specification } }),
      );
      await assert.rejects(() => discoverProjectFiles(project), { code });
    }
  } finally {
    await cleanup(root);
  }
});

test("a folder that a listing wrongly calls a link is still a folder", async () => {
  const root = await temporaryRoot();
  try {
    await mkdir(path.join(root, "com.example.synced"));
    // As Windows lists what OneDrive keeps.
    const listed = { name: "com.example.synced", isSymbolicLink: () => true, isDirectory: () => false };
    const kind = await listedEntryKind(root, listed);
    assert.equal(kind.isSymbolicLink(), false);
    assert.equal(kind.isDirectory(), true);
  } finally {
    await cleanup(root);
  }
});

test("scanner rejects intermediate package symlink escape, missing lock metadata, and Owner identity JSON", async (context) => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    const outside = path.join(root, "outside");
    await createUnityProject(project);
    await mkdir(path.join(outside, "com.example.escape"), { recursive: true });
    await writeFile(
      path.join(outside, "com.example.escape", "package.json"),
      `${JSON.stringify({ name: "com.example.escape", version: "1.0.0" })}\n`,
    );
    await writeFile(path.join(outside, "com.example.escape", "outside-secret.txt"), "outside\n");
    try {
      await symlink(outside, path.join(project, "LocalAlias"), "junction");
      await writeFile(
        path.join(project, "Packages", "manifest.json"),
        JSON.stringify({ dependencies: { "com.example.escape": "file:../LocalAlias/com.example.escape" } }),
      );
      await assert.rejects(() => discoverProjectFiles(project), { code: "symlink_rejected" });
    } catch (error) {
      if (["EPERM", "EACCES", "ENOSYS"].includes(error.code)) {
        context.diagnostic(`Intermediate symlink creation unavailable: ${error.code}`);
      } else {
        throw error;
      }
    }

    await rm(path.join(project, "LocalAlias"), { force: true, recursive: true });
    await writeFile(path.join(project, "Packages", "manifest.json"), "{\"dependencies\":{}}\n");
    await rm(path.join(project, "Packages", "packages-lock.json"));
    await assert.rejects(() => discoverProjectFiles(project), { code: "required_packages_lock_missing" });
    await writeFile(path.join(project, "Packages", "packages-lock.json"), "{\"dependencies\":{}}\n");

    await writeFile(
      path.join(project, "Assets", "renamed-identity.json"),
      JSON.stringify({
        schemaVersion: 1,
        keyId: "public-fingerprint",
        publicKey: "public-material",
        privateKey: "private-material",
      }),
    );
    await assert.rejects(() => discoverProjectFiles(project), { code: "secret_file_rejected" });
    await rm(path.join(project, "Assets", "renamed-identity.json"));
    await writeFile(path.join(project, "Assets", "server-auth-token.txt"), "never-transfer\n");
    const paths = (await discoverProjectFiles(project)).map((file) => file.path);
    assert(!paths.includes("Assets/server-auth-token.txt"));
  } finally {
    await cleanup(root);
  }
});

test("scanner rejects JSON Owner identity with Unicode-escaped member names", async () => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    await createUnityProject(project);
    const identityPath = path.join(project, "Assets", "renamed-identity.json");
    const encoded = String.raw`{"\u0070rivateKey":"fixture-private","public\u004bey":"fixture-public","\u006beyId":"fixture-id"}`;
    await writeFile(identityPath, encoded);
    const decoded = JSON.parse(await readFile(identityPath, "utf8"));
    assert.equal(Object.hasOwn(decoded, "privateKey"), true);
    assert.equal(Object.hasOwn(decoded, "publicKey"), true);
    assert.equal(Object.hasOwn(decoded, "keyId"), true);
    await assert.rejects(() => discoverProjectFiles(project), { code: "secret_file_rejected" });

    const unicodeKey = (key) => Array.from(key, (character) =>
      `\\u${character.charCodeAt(0).toString(16).padStart(4, "0").toUpperCase()}`).join("");
    await writeFile(identityPath, `{"${unicodeKey("privateKey")}":"fixture-private",` +
      `"${unicodeKey("publicKey")}":"fixture-public","${unicodeKey("keyId")}":"fixture-id"}`);
    await assert.rejects(() => discoverProjectFiles(project), { code: "secret_file_rejected" });

    await writeFile(identityPath, String.raw`{"\u0070rivateKey":"ordinary-fixture"}`);
    assert((await discoverProjectFiles(project)).some((file) =>
      file.path === "Assets/renamed-identity.json"));
  } finally {
    await cleanup(root);
  }
});

test("scanner rejects an Embedded Package symlink instead of following it", async (context) => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    const external = path.join(root, "external-package");
    await createUnityProject(project);
    await mkdir(external, { recursive: true });
    await writeFile(
      path.join(external, "package.json"),
      `${JSON.stringify({ name: "com.example.escape", version: "1.0.0" })}\n`,
    );
    try {
      await symlink(external, path.join(project, "Packages", "com.example.escape"), "junction");
      await assert.rejects(() => discoverProjectFiles(project), { code: "symlink_rejected" });
    } catch (error) {
      if (["EPERM", "EACCES", "ENOSYS"].includes(error.code)) {
        context.diagnostic(`Package symlink creation unavailable: ${error.code}`);
      } else {
        throw error;
      }
    }
  } finally {
    await cleanup(root);
  }
});

test("scanner rejects symbolic links and case-insensitive collisions", async (context) => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    await createUnityProject(project);
    const external = path.join(root, "external.txt");
    await writeFile(external, "outside");
    try {
      await symlink(external, path.join(project, "Assets", "Link.txt"));
      await assert.rejects(() => discoverProjectFiles(project), { code: "symlink_rejected" });
    } catch (error) {
      if (["EPERM", "EACCES", "ENOSYS"].includes(error.code)) {
        context.diagnostic(`Symlink creation unavailable: ${error.code}`);
      } else {
        throw error;
      }
    }
  } finally {
    await cleanup(root);
  }

  const collisionRoot = await temporaryRoot();
  try {
    const project = path.join(collisionRoot, "project");
    await createUnityProject(project);
    await writeFile(path.join(project, "Assets", "Case.txt"), "A");
    await writeFile(path.join(project, "Assets", "case.txt"), "B");
    const actual = await readFile(path.join(project, "Assets", "Case.txt"), "utf8");
    if (actual === "A") {
      await assert.rejects(() => discoverProjectFiles(project), { code: "case_collision" });
    } else {
      context.diagnostic("Filesystem is case-insensitive; distinct collision names could not be created.");
    }
  } finally {
    await cleanup(collisionRoot);
  }
});

test("manifest validator rejects case collision and malformed chunk coverage", async () => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    await createUnityProject(project);
    const { manifest } = await buildManifest({
      projectRoot: project,
      projectUuid: randomUUID(),
      baselineRevision: 1,
      store: new ChunkStore(path.join(root, "store")),
    });
    const malformed = structuredClone(manifest);
    malformed.files[0].chunks[0].offset = 10;
    malformed.manifestHash = calculateManifestHash(malformed);
    assert.throws(() => validateManifest(malformed), { code: "invalid_manifest_chunk" });
    assert(uniqueManifestChunks(manifest).length > 0);
  } finally {
    await cleanup(root);
  }
});

test("portable path rejects console device names without touching the filesystem", async () => {
  const {assertOrdinaryLocalPathSyntax}=await import("../src/filesystem-safety.mjs");
  for (const name of ["CONIN$","conout$","CoNiN$.txt","CONOUT$.meta"]) {
    assert.throws(()=>normalizeRelativePath("Assets/"+name),{code:"windows_reserved_path"});
    assert.throws(()=>normalizeRelativePath("Assets/"+name+"/file.txt"),{code:"windows_reserved_path"});
    if(process.platform==="win32") assert.throws(()=>assertOrdinaryLocalPathSyntax("C:\\fixture\\"+name),{code:"unsafe_filesystem_path"});
  }
  for(const name of ["CONIN","CONOUT","CONIN$-asset.txt","myCONOUT$.txt","한글.txt"]) {
    assert.equal(normalizeRelativePath("Assets/"+name),"Assets/"+name);
    if(process.platform==="win32") assert.equal(assertOrdinaryLocalPathSyntax("C:\\fixture\\"+name),"C:\\fixture\\"+name);
  }
});

test("both release archive verifiers reject reserved console entry names without extraction", {
  skip: process.platform !== "win32", timeout: 60000,
}, async t => {
  const {execFile}=await import("node:child_process");
  const {promisify}=await import("node:util");
  const {fileURLToPath}=await import("node:url");
  const root=await temporaryRoot("teamforge-archive-name-");
  t.after(()=>cleanup(root));
  const scripts=fileURLToPath(new URL("../../scripts/",import.meta.url));
  const fixture=String.raw`
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
foreach ($name in @('CONIN$', 'conout$.meta', 'CoNiN$/file.txt')) {
    $archive=Join-Path $env:TF_NAME_FIXTURE ([Guid]::NewGuid().ToString('N')+'.zip')
    $zip=[System.IO.Compression.ZipFile]::Open($archive,[System.IO.Compression.ZipArchiveMode]::Create)
    try { [void]$zip.CreateEntry('fixture/Assets/'+$name) } finally { $zip.Dispose() }
    foreach ($script in @('verify-current-release-archive.ps1','verify-wp4-archive.ps1')) {
        $reason=''
        try { & (Join-Path $env:TF_NAME_SCRIPTS $script) -ArchivePath $archive } catch { $reason=$_.Exception.Message }
        if ($reason -notmatch '^Windows reserved ZIP entry name:') { throw "Unexpected result from $script : $reason" }
        Write-Output 'PASS reserved ZIP metadata'
    }
}
`;
  const result=await promisify(execFile)("pwsh",["-NoProfile","-NonInteractive","-EncodedCommand",Buffer.from(fixture,"utf16le").toString("base64")],{
    env:{...process.env,TF_NAME_FIXTURE:root,TF_NAME_SCRIPTS:scripts},timeout:45000,windowsHide:true,encoding:"utf8",
  });
  assert.equal((result.stdout.match(/PASS reserved ZIP metadata/g)||[]).length,6);
});
test("stored manifests with legacy folder casing remain readable (#674)", async () => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    await createUnityProject(project, { assetFiles: {
      "Assets/Vendor/Visuals/One.txt": "one",
      "Assets/Vendor/Visuals/Two.txt": "two",
    } });
    const { manifest } = await buildManifest({
      projectRoot: project, projectUuid: randomUUID(), baselineRevision: 1,
      store: { put: async () => {} },
    });
    validateManifest(manifest);
    const inconsistent = structuredClone(manifest);
    inconsistent.files.find(file => file.path.endsWith("/Two.txt")).path = "Assets/Vendor/visuals/Two.txt";
    inconsistent.manifestHash = calculateManifestHash(inconsistent);
    assert.equal(validateManifest(inconsistent).manifestHash, inconsistent.manifestHash);
  } finally { await cleanup(root); }
});

test("publication rejects differently cased Asset folders before storing chunks (#674)", {
  skip: process.platform === "win32",
}, async (t) => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    await createUnityProject(project, { assetFiles: {
      "Assets/Vendor/Visuals/One.txt": "one",
      "Assets/Vendor/visuals/Two.txt": "two",
    } });
    const folders = await readdir(path.join(project, "Assets", "Vendor"));
    if (!folders.includes("Visuals") || !folders.includes("visuals")) {
      return t.skip("This volume folds directory casing.");
    }
    let writes = 0;
    await assert.rejects(() => buildManifest({
      projectRoot: project, projectUuid: randomUUID(), baselineRevision: 1,
      store: { put: async () => { writes += 1; } },
    }), { code: "case_collision" });
    assert.equal(writes, 0);
    await rename(path.join(project, "Assets", "Vendor", "visuals"), path.join(project, "Assets", "Vendor", "Imported"));
    const { manifest } = await buildManifest({
      projectRoot: project, projectUuid: randomUUID(), baselineRevision: 1,
      store: { put: async () => { writes += 1; } },
    });
    validateManifest(manifest);
    assert(writes > 0);
    assert(manifest.files.some(file => file.path === "Assets/Vendor/Visuals/One.txt"));
    assert(manifest.files.some(file => file.path === "Assets/Vendor/Imported/Two.txt"));
  } finally { await cleanup(root); }
});

test("publication rejects a file and directory with the same Windows name (#674)", {
  skip: process.platform === "win32",
}, async (t) => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    await createUnityProject(project, { assetFiles: { "Assets/Vendor/Art": "file" } });
    try {
      await mkdir(path.join(project, "Assets", "Vendor", "art"));
    } catch (error) {
      if (error.code === "EEXIST") return t.skip("This volume folds directory casing.");
      throw error;
    }
    await writeFile(path.join(project, "Assets", "Vendor", "art", "Child.txt"), "child");
    let writes = 0;
    await assert.rejects(() => buildManifest({
      projectRoot: project, projectUuid: randomUUID(), baselineRevision: 1,
      store: { put: async () => { writes += 1; } },
    }), { code: "case_collision" });
    assert.equal(writes, 0);
  } finally { await cleanup(root); }
});

test("embedded package totals isolate siblings with the same name prefix", async () => {
  const root = await temporaryRoot();
  try {
    const project = path.join(root, "project");
    await createUnityProject(project);
    for (const [suffix, data] of [["", "small"], ["-extra", "longer"]]) {
      const name = "com.example.prefix" + suffix;
      const packageRoot = path.join(project, "Packages", name);
      await mkdir(path.join(packageRoot, "nested"), { recursive: true });
      await writeFile(path.join(packageRoot, "package.json"), JSON.stringify({ name, version: "1.0.0" }));
      await writeFile(path.join(packageRoot, "nested", "package.json"), data);
      await writeFile(path.join(project, "Packages", name + ".meta"), "fileFormatVersion: 2\n");
    }
    const result = await buildManifest({
      projectRoot: project,
      projectUuid: "01936cf0-672a-7123-8123-0123456789ab",
      baselineRevision: 1,
      store: new ChunkStore(path.join(root, "store")),
    });
    assert.deepEqual(result.embeddedPackages.map(item => item.name), ["com.example.prefix", "com.example.prefix-extra"]);
    for (const pkg of result.embeddedPackages) {
      const expected = result.manifest.files.filter(file => file.path.startsWith(pkg.path + "/"));
      assert.equal(pkg.fileCount, 2);
      assert.equal(pkg.totalBytes, expected.reduce((sum, file) => sum + file.size, 0));
      assert.equal(pkg.totalChunks, 2);
    }
    assert.equal(calculateManifestHash(result.manifest), result.manifestHash);
  } finally {
    await cleanup(root);
  }
});

test("discovery distinguishes neighboring Asset and local package folders on both scan passes", async t => {
  const root = await temporaryRoot();
  t.after(() => cleanup(root));
  const packageDir = "Assets/Art/Kit";
  const expected = {
    "Assets/Art/A.txt": "asset",
    "Assets/Art/Kit.meta": "asset",
    "Assets/Art/Kit/Textures/A.txt": "package",
    "Assets/Art/Kit/Textures/B.txt": "package",
    "Assets/Art/Kit/Z.txt": "package",
    "Assets/Art/Kit2/A.txt": "asset",
    "Assets/Art/Kit2/B.txt": "asset",
    "Assets/Art/Z.txt": "asset",
  };
  await createUnityProject(root, {
    dependencies: { "com.example.kit": "file:../" + packageDir },
    assetFiles: {
      ...Object.fromEntries(Object.keys(expected).map(key => [key, "fixture"])),
      [packageDir + "/package.json"]: JSON.stringify({ name: "com.example.kit", version: "1.0.0" }),
    },
  });
  const first = await discoverProjectContent(root);
  const observed = new Map(first.files.map(file => [file.path, file.kind]));
  for (const [key, kind] of Object.entries(expected)) assert.equal(observed.get(key), kind, key);
  await assertProjectContentUnchanged(root, first);
  await writeFile(path.join(root, "Packages/manifest.json"), JSON.stringify({ dependencies: {} }));
  const second = await discoverProjectContent(root);
  assert.equal(second.files.find(file => file.path === packageDir + "/Z.txt").kind, "asset");
});
