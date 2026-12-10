import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import filesystem, { lstat, readFile, rm, writeFile } from "node:fs/promises";
import { syncBuiltinESMExports } from "node:module";
import path from "node:path";
import test from "node:test";
import { createTeamForgeServer } from "../../server/src/teamforge-server.mjs";
import { CoordinatorClient } from "../src/coordinator-client.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { unityProjectDescriptorFromBaseline } from "../src/unity-project-descriptor.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

async function publicationFixture(t) {
  const root = await temporaryRoot("teamforge-publish-recovery-");
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  t.after(async () => { await server.stop(); await cleanup(root); });
  const endpoint = await server.start();
  const projectRoot = path.join(root, "source");
  const managedRoot = path.join(root, "managed");
  const projectId = "recover-publish";
  await createUnityProject(projectRoot, { assetFiles: { "Assets/Work.txt": "local work\n" } });
  const engine = new ProjectPeerEngine({ managedRoot });
  const publication = await engine.preparePublication({ projectRoot, projectId, baselineRevision: 1 });
  const projectUuid = publication.project.projectUuid;
  const source = await engine.resolveSourceProject({ projectRoot, projectId });
  const sourcePath = source.sourceDescriptorState.destination;
  const pointerPath = engine.publishedPointerPath(projectUuid);
  const coordinatorOptions = {
    projectId, sessionId: "editors", userId: "publisher", userName: "Publisher",
    serverAddress: `http://127.0.0.1:${endpoint.port}`, realtimePath: endpoint.wsPath,
  };
  const observer = new CoordinatorClient({ ...coordinatorOptions, userId: "observer" });
  t.after(() => observer.close());
  await observer.connect();
  return { root, projectRoot, projectId, projectUuid, managedRoot, engine, publication, source, sourcePath,
    pointerPath, lockPath: path.join(path.dirname(pointerPath), "published.lock"), coordinatorOptions, observer };
}

test("Publish and repair refuse ambiguous local ownership before changing approval or the source (#660)", async (t) => {
  const f = await publicationFixture(t);
  await writeFile(f.lockPath, "", { flag: "wx" });
  await assert.rejects(f.engine.startSeed({ publication: f.publication, publish: true,
    coordinatorOptions: f.coordinatorOptions }), { code: "published_pointer_busy" });
  f.observer.close();
  assert.equal((await f.observer.connect()).baseline, null);
  assert.equal(await f.engine.publishedBaseline(f.projectUuid), null);
  await assert.rejects(lstat(f.sourcePath), { code: "ENOENT" });

  // Supply exact remote approval independently, then retry local repair.
  await f.observer.publishBaseline(f.publication.descriptor);
  const repair = () => f.engine.repairSourceDescriptor({ projectId: f.projectId,
    source: f.source, coordinatorBaseline: f.observer.snapshot.baseline });
  await assert.rejects(repair, { code: "published_pointer_busy" });
  await assert.rejects(lstat(f.sourcePath), { code: "ENOENT" });
  assert.equal(await readFile(f.lockPath, "utf8"), "");
  await rm(f.lockPath);

  const unrelated = path.join(path.dirname(f.pointerPath), "descriptors", `${"0".repeat(64)}.json`);
  await writeFile(unrelated, '{"partial":', { flag: "wx" });
  await assert.rejects(f.engine.repairSourceDescriptor({ projectId: f.projectId, source: f.source,
    coordinatorBaseline: f.observer.snapshot.baseline, readCoordinatorBaseline: () => null,
  }), { code: "descriptor_repair_mismatch" });
  assert.equal(await f.engine.publishedBaseline(f.projectUuid), null);
  await assert.rejects(lstat(f.sourcePath), { code: "ENOENT" });
  assert.equal((await repair()).baselineRevision, 1);
  assert.equal(await readFile(unrelated, "utf8"), '{"partial":');
  assert.equal((await f.engine.publishedBaseline(f.projectUuid)).descriptorHash, f.publication.descriptor.descriptorHash);
  assert.equal(JSON.parse(await readFile(f.sourcePath, "utf8")).descriptorHash, f.publication.descriptor.descriptorHash);
});

test("Publish refuses incomplete local signed content before Coordinator approval (#660)", async (t) => {
  const f = await publicationFixture(t);
  const { hash } = f.publication.manifest.files.find((file) => file.chunks.length > 0).chunks[0];
  await rm(f.publication.store.pathForHash(hash));
  await assert.rejects(f.engine.startSeed({ publication: f.publication, publish: true,
    coordinatorOptions: f.coordinatorOptions }), { code: "baseline_unavailable" });
  f.observer.close();
  assert.equal((await f.observer.connect()).baseline, null);
  assert.equal(await f.engine.publishedBaseline(f.projectUuid), null);
  await assert.rejects(lstat(f.sourcePath), { code: "ENOENT" });
});

test("repair preserves a source descriptor ahead of the selected Coordinator approval (#660)", async (t) => {
  const f = await publicationFixture(t);
  await f.observer.publishBaseline(f.publication.descriptor);
  const next = await f.engine.preparePublication({ projectId: f.projectId,
    projectRoot: f.projectRoot, baselineRevision: 2 });
  const newer = JSON.stringify(unityProjectDescriptorFromBaseline(next.descriptor));
  await writeFile(f.sourcePath, newer);
  const source = await f.engine.resolveSourceProject({ projectRoot: f.projectRoot, projectId: f.projectId });
  await assert.rejects(f.engine.repairSourceDescriptor({ source, projectId: f.projectId,
    coordinatorBaseline: f.observer.snapshot.baseline }), { code: "descriptor_repair_mismatch" });
  assert.equal(await readFile(f.sourcePath, "utf8"), newer);
  assert.equal(await f.engine.publishedBaseline(f.projectUuid), null);
});

test("an ENOSPC pointer write leaves the source intact and the exact remote approval repairable (#660)", async (t) => {
  const f = await publicationFixture(t);
  const rename = filesystem.rename;
  const mocked = t.mock.method(filesystem, "rename", async (from, to) => {
    if (to === f.pointerPath) throw Object.assign(new Error("Injected pointer commit failure"), { code: "ENOSPC" });
    return rename(from, to);
  });
  syncBuiltinESMExports();
  try {
    await assert.rejects(f.engine.startSeed({ publication: f.publication, publish: true,
      coordinatorOptions: f.coordinatorOptions }), { code: "ENOSPC" });
  } finally {
    mocked.mock.restore();
    syncBuiltinESMExports();
  }
  assert.equal(await f.engine.publishedBaseline(f.projectUuid), null);
  await assert.rejects(lstat(f.sourcePath), { code: "ENOENT" });
  f.observer.close();
  const { baseline, peers } = await f.observer.connect();
  assert.deepEqual(peers, []);
  assert.equal((await f.engine.repairSourceDescriptor({ coordinatorBaseline: baseline,
    source: f.source, projectId: f.projectId })).baselineRevision, 1);
});

test("repair distinguishes a lost connection before Publish from an unobserved approval (#660)", async (t) => {
  for (const approved of [false, true]) {
    await t.test(approved ? "server accepted before client observed the acknowledgement" : "disconnected before send", async (t) => {
      const f = await publicationFixture(t);
      const publish = CoordinatorClient.prototype.publishBaseline;
      const mocked = t.mock.method(CoordinatorClient.prototype, "publishBaseline", function (descriptor) {
        if (approved) {
          // The server has accepted the signed Baseline when its reply arrives.
          // Close before the client's normal acknowledgement listener runs.
          this.socket.prependListener("message", (bytes) => {
            if (JSON.parse(bytes.toString("utf8")).type === "project_baseline_changed") this.close();
          });
        } else {
          this.close();
        }
        return publish.call(this, descriptor);
      });
      try {
        await assert.rejects(f.engine.startSeed({ publication: f.publication, publish: true,
          coordinatorOptions: f.coordinatorOptions }), { code: approved ? "coordinator_closed" : "coordinator_not_connected" });
      } finally {
        mocked.mock.restore();
      }
      assert.equal(await f.engine.publishedBaseline(f.projectUuid), null);
      await assert.rejects(lstat(f.sourcePath), { code: "ENOENT" });
      f.observer.close();
      const { baseline, peers } = await f.observer.connect();
      assert.deepEqual(peers, []);
      if (approved) {
        assert.equal(baseline.descriptorHash, f.publication.descriptor.descriptorHash);
        assert.equal((await f.engine.repairSourceDescriptor({ coordinatorBaseline: baseline,
          source: f.source, projectId: f.projectId })).baselineRevision, 1);
      } else {
        assert.equal(baseline, null);
        await assert.rejects(f.engine.repairSourceDescriptor({ coordinatorBaseline: baseline,
          source: f.source, projectId: f.projectId }), { code: "descriptor_repair_unavailable" });
      }
    });
  }
});

test("a competing signed Publisher cannot overtake an in-flight approval on the same managed Project (#660)", async (t) => {
  const f = await publicationFixture(t);
  const localEdit = path.join(f.projectRoot, "Assets", "Work.txt");
  await writeFile(localEdit, "later local edit\n");
  const competing = await f.engine.preparePublication({ projectId: f.projectId,
    projectRoot: f.projectRoot, baselineRevision: 1 });
  assert.notEqual(competing.descriptor.descriptorHash, f.publication.descriptor.descriptorHash);
  const entered = Promise.withResolvers();
  const resume = Promise.withResolvers();
  const publish = CoordinatorClient.prototype.publishBaseline;
  t.mock.method(CoordinatorClient.prototype, "publishBaseline", async function (descriptor) {
    entered.resolve(descriptor.descriptorHash);
    await resume.promise;
    return publish.call(this, descriptor);
  });
  const first = f.engine.startSeed({ publication: f.publication, publish: true, coordinatorOptions: f.coordinatorOptions });
  try {
    assert.equal(await Promise.race([entered.promise, first.then(() => assert.fail("first Publish skipped approval"))]),
      f.publication.descriptor.descriptorHash);
    await assert.rejects(f.engine.startSeed({ publication: competing, publish: true, coordinatorOptions: {
      ...f.coordinatorOptions, userId: "competing-publisher",
    } }), { code: "published_pointer_busy" });
    f.observer.close();
    assert.equal((await f.observer.connect()).baseline, null);
  } finally {
    resume.resolve();
    await (await first)?.stop();
  }
  assert.equal(f.observer.snapshot.baseline.descriptorHash, f.publication.descriptor.descriptorHash);
  assert.equal((await f.engine.publishedBaseline(f.projectUuid)).descriptorHash, f.publication.descriptor.descriptorHash);
  assert.equal(await readFile(localEdit, "utf8"), "later local edit\n");
});

async function killBeforeRename(f, destination) {
  const input = path.join(f.root, "publish-child.json");
  await writeFile(input, JSON.stringify({ destination, managedRoot: f.managedRoot, projectRoot: f.projectRoot,
    projectId: f.projectId, coordinatorOptions: f.coordinatorOptions }));
  const engineModule = new URL("../src/project-peer.mjs", import.meta.url).href;
  const child = spawn(process.execPath, ["--input-type=module", "-e", `
    import fs from 'node:fs/promises';
    import { syncBuiltinESMExports } from 'node:module';
    const input = JSON.parse(await fs.readFile(process.argv[1], 'utf8'));
    for (const method of ['rename', 'link']) {
      const original = fs[method];
      fs[method] = async (source, destination) => {
        if (destination !== input.destination) return original(source, destination);
        process.send('before_local_commit');
        await new Promise(() => setInterval(() => {}, 1000));
      };
    }
    syncBuiltinESMExports();
    const { ProjectPeerEngine } = await import(${JSON.stringify(engineModule)});
    const engine = new ProjectPeerEngine({ managedRoot: input.managedRoot });
    const publication = await engine.preparePublication({ ...input, baselineRevision: 1 });
    await engine.startSeed({ publication, coordinatorOptions: input.coordinatorOptions, publish: true });
  `, input], { stdio: ["ignore", "ignore", "inherit", "ipc"] });
  const exited = once(child, "exit");
  try {
    const [message] = await Promise.race([
      once(child, "message", { signal: AbortSignal.timeout(12_000) }),
      exited.then(([code, signal]) => assert.fail(`Publisher exited before commit boundary (${code}, ${signal})`)),
    ]);
    assert.equal(message, "before_local_commit");
    assert.equal(child.kill("SIGKILL"), true);
    assert.deepEqual(await exited, [null, "SIGKILL"]);
  } finally {
    if (child.exitCode === null && child.signalCode === null) child.kill("SIGKILL");
    await exited;
  }
}

test("repair reconciles exact remote approval after a real Publisher process kill (#660)", {
  skip: !["linux", "win32"].includes(process.platform) && "no crash-released lock on this platform",
}, async (t) => {
  for (const boundary of ["published pointer", "Unity descriptor"]) {
    await t.test(boundary, async (t) => {
      const f = await publicationFixture(t);
      await killBeforeRename(f, boundary === "published pointer" ? f.pointerPath : f.sourcePath);
      f.observer.close();
      const { baseline, peers } = await f.observer.connect();
      assert.equal(baseline.descriptorHash, f.publication.descriptor.descriptorHash);
      assert.deepEqual(peers, []);
      assert.equal(Boolean(await f.engine.publishedBaseline(f.projectUuid)), boundary === "Unity descriptor");
      await assert.rejects(lstat(f.sourcePath), { code: "ENOENT" });

      if (boundary === "Unity descriptor") {
        assert.equal((await lstat(`${f.sourcePath}.lock`)).isFile(), true);
        const unchangedDraft = await f.engine.preparePublication({ projectId: f.projectId,
          projectRoot: f.projectRoot, baselineRevision: 1 });
        assert.equal(unchangedDraft.manifest.manifestHash, f.publication.manifest.manifestHash);
      }

      const source = await f.engine.resolveSourceProject({ projectRoot: f.projectRoot, projectId: f.projectId });
      await f.engine.repairSourceDescriptor({ projectId: f.projectId, source, coordinatorBaseline: baseline });
      const repaired = await f.engine.resolveSourceProject({ projectRoot: f.projectRoot, projectId: f.projectId });
      const { previousPublication } = await f.engine.validatePublishBase({ projectId: f.projectId,
        source: repaired, coordinatorBaseline: baseline });
      assert.equal(previousPublication.descriptor.descriptorHash, baseline.descriptorHash);
      assert.equal(await readFile(path.join(f.projectRoot, "Assets", "Work.txt"), "utf8"), "local work\n");
      await assert.rejects(lstat(f.lockPath), { code: "ENOENT" });
      await assert.rejects(lstat(`${f.sourcePath}.lock`), { code: "ENOENT" });
    });
  }
});
