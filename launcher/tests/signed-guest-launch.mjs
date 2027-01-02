// Dedicated input for the Windows UI tests. Only the owning test receives the
// project paths and handoff. Keep invitations and signer material out of logs.
import assert from "node:assert/strict";
import { createHash, randomUUID } from "node:crypto";
import { access, cp, mkdir, readFile, rename, writeFile } from "node:fs/promises";
import path from "node:path";
import { createInterface } from "node:readline";
import { createBootstrapInvite, SESSION_JOIN_CODE_FORMAT, SESSION_JOIN_CODE_PREFIX } from "../../project-peer/src/bootstrap-invite.mjs";
import { PRODUCT_VERSION } from "../../project-peer/src/constants.mjs";
import { TeamForgeGuestOrchestrator } from "../../project-peer/src/guest-orchestrator.mjs";
import { createInvite } from "../../project-peer/src/invite.mjs";
import { ProjectPeerEngine } from "../../project-peer/src/project-peer.mjs";
import { createUnityProject } from "../../project-peer/test/helpers.mjs";
import { createTeamForgeServer } from "../../server/src/teamforge-server.mjs";

const scenePath = "Assets/Main.unity";
const sceneGuid = randomUUID().replaceAll("-", "");
const scene = name => `%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &1531\nGameObject:\n  m_Name: ${name}\n`;
const sha = value => createHash("sha256").update(value).digest("hex");
const raceCacheFiles = ["SourceAssetDB", "ArtifactDB", "Artifacts/asset"];

async function run(root, race = false) {
  const commands = race ? createInterface({ input: process.stdin }) : null;
  const lines = commands?.[Symbol.asyncIterator]();
  async function expectCommand(command) {
    let timer;
    try {
      const next = await Promise.race([lines.next(), new Promise((_, reject) => {
        timer = setTimeout(() => reject(new Error("Concurrent fixture command timed out")), 120000);
      })]);
      assert.equal(next.value, command);
    } finally { clearTimeout(timer); }
  }
  await mkdir(root);
  const projectRoot = path.join(root, "host");
  const managedRoot = path.join(root, "Guest 작업");
  const stateRoot = path.join(root, "state");
  const pkg = "com.eunsung.teamforge";
  await createUnityProject(projectRoot, {
    assetFiles: { [scenePath + ".meta"]: "fileFormatVersion: 2\nguid: " + sceneGuid + "\n" },
    dependencies: { [pkg]: "file:" + pkg },
  });
  await cp(new URL("../../unity-package/" + pkg, import.meta.url), path.join(projectRoot, "Packages", pkg), { recursive: true });

  const from = "Assets/Courtyard.unity";
  const to = "Assets/광장.unity";
  const movedMeta = "fileFormatVersion: 2\nguid: " + randomUUID().replaceAll("-", "") + "\n";
  const original = scene("Courtyard");
  const local = scene("Guest courtyard edit");
  await writeFile(path.join(projectRoot, from), original);
  await writeFile(path.join(projectRoot, from + ".meta"), movedMeta);

  const engine = new ProjectPeerEngine({ managedRoot: path.join(root, "published") });
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  const seeds = [];
  try {
    const endpoint = await server.start();
    const target = { projectId: "guest-launch", sessionId: "reviewed-guest",
      serverAddress: "http://127.0.0.1:" + endpoint.port, realtimePath: endpoint.wsPath };
    let earlier, review;
    for (const revision of [1, 2]) {
      if (revision === 2) {
        for (const suffix of ["", ".meta"])
          await rename(path.join(projectRoot, from + suffix), path.join(projectRoot, to + suffix));
      }
      await writeFile(path.join(projectRoot, scenePath), scene("Host revision " + revision));
      const publication = await engine.preparePublication({ projectRoot, projectId: target.projectId,
        projectUuid: earlier?.projectUuid, baselineRevision: revision });
      const { ownerIdentity, descriptor, manifest } = publication;
      const { projectUuid, ownerKeyId, publisherKeyId, descriptorHash, manifestHash } = descriptor;
      const fileHash = file => manifest.files.find(entry => entry.path === file).fileHash;
      const sceneHash = fileHash(scenePath);
      const sessionJoinCode = SESSION_JOIN_CODE_PREFIX + Buffer.from(JSON.stringify({
        format: SESSION_JOIN_CODE_FORMAT, productVersion: PRODUCT_VERSION, ...target, projectUuid,
        hostDisplayName: "CI Host", createdUtc: new Date().toISOString(),
        sceneBaseline: { scenePath, sceneGuid, sha256: sceneHash },
      })).toString("base64url");
      const projectInvite = createInvite({ ...target, projectUuid, ownerIdentity });
      const invite = createBootstrapInvite({ projectInvite, sessionJoinCode, ownerIdentity });
      seeds.push(await engine.startSeed({ publication, sessionId: target.sessionId, publish: true,
        coordinatorOptions: { ...target, userId: "host-" + revision, userName: "Host" } }));

      async function receive() {
        const guest = new TeamForgeGuestOrchestrator();
        let reviews = 0, activating = false;
        guest.on("guestEvent", event => {
          if (event.event === "trust") {
            assert.equal(revision, 1);
            assert.equal(event.ownerFingerprint, ownerKeyId);
            assert.equal(event.publisherFingerprint, descriptor.publisherKeyId);
            guest.trust({ challengeId: event.challengeId, approved: true });
          }
          if (event.event === "project_update_review") {
            assert.equal(++reviews, 1);
            assert.equal(event.currentRevision, 1);
            assert.equal(event.proposedRevision, 2);
            assert.equal(event.currentManifestHash, earlier.manifestHash);
            assert.equal(event.proposedManifestHash, manifestHash);
            assert.equal(event.savedWork.differentOnBoth, 2);
            review = event;
            guest.reviewProjectUpdate({ challengeId: event.challengeId, approved: true });
          }
          if (event.event === "progress" && event.state === "Activating") activating = true;
        });
        try {
          const result = await guest.start({ invite: JSON.stringify(invite), managedRoot, stateRoot, reviewProjectUpdate: true });
          assert.equal(reviews, revision - 1);
          return result;
        } catch (error) {
          if (!race || revision !== 2) throw error;
          // A refusal before actual receiver activation is not a race test.
          assert.equal(reviews, 1);
          assert.equal(activating, true);
          throw error;
        }
      }
      if (race && revision === 2) {
        const metadata = path.join(managedRoot, projectUuid, "metadata");
        const pointer = path.join(metadata, "current.json");
        const activeB = path.join(managedRoot, projectUuid, "active", `2-${manifestHash.slice(0, 12)}`);
        const current = await readFile(pointer);
        const localMeta = await readFile(path.join(earlier.activePath, scenePath + ".meta"));
        // An eligible donor is required: an incomplete Library would never
        // be moved even in the buggy unguarded implementation.
        for (const file of raceCacheFiles) {
          const cache = path.join(earlier.activePath, "Library", file);
          await mkdir(path.dirname(cache), { recursive: true });
          await writeFile(cache, "fixture A " + file);
        }
        const retained = async () => {
          assert.equal(sha(await readFile(earlier.saved)), earlier.editHash);
          assert.deepEqual(await readFile(path.join(earlier.activePath, scenePath + ".meta")), localMeta);
          for (const file of raceCacheFiles)
            assert.equal(await readFile(path.join(earlier.activePath, "Library", file), "utf8"), "fixture A " + file);
        };
        await writeFile(path.join(root, "race-before.json"), JSON.stringify({ earlier, activeB }), { flag: "wx", mode: 0o600 });
        console.log("RACE_READY");
        await expectCommand("ATTEMPT");
        await assert.rejects(receive(), error => ["activation_busy", "EACCES", "EPERM", "EBUSY", "EEXIST"].includes(error?.code));
        assert.deepEqual(await readFile(pointer), current);
        await assert.rejects(access(activeB), { code: "ENOENT" });
        await retained();
        console.log("RACE_BLOCKED");
        await expectCommand("RETRY");
      }
      const result = await receive();
      assert.equal(result.baselineRevision, revision);
      assert.equal(sha(await readFile(path.join(result.activePath, scenePath))), sceneHash);
      if (revision === 1) {
        const saved = path.join(result.activePath, scenePath);
        const edit = scene("A local unsent rename");
        await writeFile(saved, edit);
        await writeFile(path.join(result.activePath, from), local);
        earlier = { activePath: result.activePath, saved, editHash: sha(edit), metaHash: fileHash(scenePath + ".meta"),
          descriptorHash, manifestHash, projectUuid, ownerKeyId, result };
        console.log("Guest received signed revision 1 and saved a local Scene change.");
        continue;
      }
      assert.equal(projectUuid, earlier.projectUuid);
      assert.equal(ownerKeyId, earlier.ownerKeyId);
      assert.notEqual(manifestHash, earlier.manifestHash);
      assert.equal(sha(await readFile(earlier.saved)), earlier.editHash);
      // A fresh Guest must reuse B and keep both folders intact. No second
      // approval or trust prompt is expected for the very same signed B.
      const returning = new TeamForgeGuestOrchestrator();
      returning.on("guestEvent", event => {
        if (event.event === "project_update_review") returning.reviewProjectUpdate({ challengeId: event.challengeId, approved: false });
        if (event.event === "trust") returning.trust({ challengeId: event.challengeId, approved: false });
      });
      const rejoined = await returning.start({ invite: JSON.stringify(invite), managedRoot, stateRoot, reviewProjectUpdate: true });
      assert.equal(rejoined.activePath, result.activePath);
      assert.equal(rejoined.baselineRevision, 2);
      assert.equal(sha(await readFile(earlier.saved)), earlier.editHash);
      assert.equal(sha(await readFile(path.join(rejoined.activePath, scenePath))), sceneHash);
      for (const [folder, name, content, missing] of [
        [earlier.activePath, from, local, to], [result.activePath, to, original, from],
      ]) {
        assert.equal(await readFile(path.join(folder, name), "utf8"), content);
        assert.equal(await readFile(path.join(folder, name + ".meta"), "utf8"), movedMeta);
        for (const suffix of ["", ".meta"])
          await assert.rejects(readFile(path.join(folder, missing + suffix)), { code: "ENOENT" });
      }
      assert.equal(review.assetMoves?.count, 1, "Missing Guest move hint for the renamed Scene");
      assert.equal(review.assetMoves.localDifferences, 1);
      assert.equal(review.assetMoves.pairs.length, 1);
      const [pair] = review.assetMoves.pairs;
      assert.deepEqual(review.changes[pair.from], { kind: "removed", path: from });
      assert.deepEqual(review.changes[pair.to], { kind: "added", path: to });
      await writeFile(path.join(root, "receipt.json"), JSON.stringify({
        review,
        result, earlier, approved: { activePath: result.activePath, projectUuid, manifestHash, descriptorHash, ownerKeyId, publisherKeyId, sceneHash,
          metaHash: fileHash(scenePath + ".meta"), joinHash: sha(sessionJoinCode) },
      }), { flag: "wx", mode: 0o600 });
      if (race) {
        // During the retry the real child is still in startup, with no
        // UnityLockfile yet. Neither the receive nor B's reuse may move A's cache.
        for (const file of raceCacheFiles)
          assert.equal(await readFile(path.join(earlier.activePath, "Library", file), "utf8"), "fixture A " + file);
        await assert.rejects(access(path.join(result.activePath, "Library")), { code: "ENOENT" });
        console.log("RACE_COMMITTED");
      }
      console.log("Guest reviewed a moved Scene and a separate Scene edit, then reopened B through a fresh Guest. Both local edits and the moved Scene metadata survived.");
    }
  } finally {
    commands?.close();
    for (const seed of seeds.reverse()) await seed.stop();
    await server.stop();
  }
}

assert.ok(process.argv.length === 3 || (process.argv.length === 4 && process.argv[3] === "--concurrent"));
await run(process.argv[2], process.argv[3] === "--concurrent");
