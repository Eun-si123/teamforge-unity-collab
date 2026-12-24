// Dedicated input for the Windows UI tests. Only the owning test receives the
// project paths and handoff. Keep invitations and signer material out of logs.
import assert from "node:assert/strict";
import { createHash, randomUUID } from "node:crypto";
import { cp, mkdir, readFile, writeFile } from "node:fs/promises";
import path from "node:path";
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

async function run(root) {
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

  const engine = new ProjectPeerEngine({ managedRoot: path.join(root, "published") });
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  const seeds = [];
  try {
    const endpoint = await server.start();
    const target = { projectId: "guest-launch", sessionId: "reviewed-guest",
      serverAddress: "http://127.0.0.1:" + endpoint.port, realtimePath: endpoint.wsPath };
    let earlier;
    for (const revision of [1, 2]) {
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

      const guest = new TeamForgeGuestOrchestrator();
      let reviews = 0;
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
          assert.equal(event.savedWork.differentOnBoth, 1);
          guest.reviewProjectUpdate({ challengeId: event.challengeId, approved: true });
        }
      });
      const result = await guest.start({ invite: JSON.stringify(invite), managedRoot, stateRoot, reviewProjectUpdate: true });
      assert.equal(reviews, revision - 1);
      assert.equal(result.baselineRevision, revision);
      assert.equal(sha(await readFile(path.join(result.activePath, scenePath))), sceneHash);
      if (revision === 1) {
        const saved = path.join(result.activePath, scenePath);
        const edit = scene("A local unsent rename");
        await writeFile(saved, edit);
        earlier = { activePath: result.activePath, saved, editHash: sha(edit), metaHash: fileHash(scenePath + ".meta"),
          descriptorHash, manifestHash, projectUuid, ownerKeyId, result };
        console.log("Guest received signed revision 1 and saved a local Scene change.");
        continue;
      }
      assert.equal(projectUuid, earlier.projectUuid);
      assert.equal(ownerKeyId, earlier.ownerKeyId);
      assert.notEqual(manifestHash, earlier.manifestHash);
      assert.equal(sha(await readFile(earlier.saved)), earlier.editHash);
      await writeFile(path.join(root, "receipt.json"), JSON.stringify({
        result, earlier, approved: { activePath: result.activePath, projectUuid, manifestHash, descriptorHash, ownerKeyId, publisherKeyId, sceneHash,
          metaHash: fileHash(scenePath + ".meta"), joinHash: sha(sessionJoinCode) },
      }), { flag: "wx", mode: 0o600 });
      console.log("Guest reviewed one Scene changed on both sides and received signed revision 2. Revision 1 is intact.");
    }
  } finally {
    for (const seed of seeds.reverse()) await seed.stop();
    await server.stop();
  }
}

await run(process.argv[2]);
