import assert from "node:assert/strict";
import {PassThrough,Readable} from "node:stream";
import {runGuestBridge} from "../src/guest-orchestrator-cli.mjs";
import {loadIdentity} from "../src/identity.mjs";
import {PausedGuestRoster} from "../../server/src/project-transition-paused-guest-roster.mjs";
import {prepareGuestParticipantIdentity} from "../src/guest-participant-identity.mjs";
import {createHash,randomBytes,randomUUID} from "node:crypto";
import {DatabaseSync} from "node:sqlite";
import {cp,mkdir,readFile,writeFile,rm,readdir,symlink} from "node:fs/promises";
import path from "node:path";
import {spawn,spawnSync} from "node:child_process";
import {fileURLToPath} from "node:url";
import {once} from "node:events";
import {WebSocket} from "ws";
import {createTeamForgeServer} from "../../server/src/teamforge-server.mjs";
import {descriptorFields} from "../../server/src/project-coordinator.mjs";
import test from "node:test";
import {temporaryRoot,cleanup,createUnityProject} from "./helpers.mjs";
import {prepareGuestDestination} from "../src/guest-destination.mjs";
import {prepareGuestStateRoot} from "../src/guest-state.mjs";
import {writeGuestTrustPin} from "../src/guest-trust.mjs";
import {ProjectPeerEngine} from "../src/project-peer.mjs";
import {ManagedProjectStore} from "../src/managed-project.mjs";
import {ChunkStore} from "../src/content-store.mjs";
import {writePublicationMetadata} from "../src/publication-metadata.mjs";
import {STORED_DESCRIPTOR_MAX_BYTES} from "../src/stored-metadata-reader.mjs";
import {buildManifest} from "../src/manifest.mjs";
import {PRODUCT_VERSION} from "../src/constants.mjs";
import {inspectGuestTransition} from "../src/guest-transition-inspection.mjs";
import {createGuestTransitionRecoveryCopy} from "../src/guest-transition-recovery-copy.mjs";
import {rebindOfflineGuestTransition} from "../src/guest-transition-rebind.mjs";
import {stageOfflineTransitionCandidate} from "../src/offline-transition-candidate.mjs";
import {withProcessBoundLock} from "../src/process-bound-lock.mjs";
import {generateIdentity} from "../src/identity.mjs";
import {signGuestReconciliationReceipt,verifyGuestReconciliationReceipts,
  createGuestReconciliationChallenge} from "../src/guest-transition-proof.mjs";
import {signOfflineFinalization,priorCursorBinding} from "../../server/src/project-transition-guest-evidence.mjs";
import {DurableSessionRuntime} from "../../server/src/durable-session-runtime.mjs";
import {createSessionState,captureRealtimeCheckpoint,createSessionAuthority,makeSessionKey} from "../../server/src/session-authority.mjs";
import {configFromEnv} from "../../server/src/config.mjs";
import {beginOfflineGuestReconciliation,finishOfflineRollbackRelease,finishOfflineCandidateRelease} from "../../server/src/project-transition-guest-reconciliation.mjs";
import {openDurableSessionStore} from "../../server/src/durable-session-store.mjs";
import {rollbackOfflineHostTransition} from "../../server/src/project-transition-host-rollback.mjs";
import {inspectPendingProjectTransitions} from "../../server/src/project-transition-recovery.mjs";

const packagedBackend = process.env.TEAMFORGE_TEST_PACKAGED_BACKEND;
if (packagedBackend !== undefined) {
  assert.ok(path.isAbsolute(packagedBackend), "The packaged backend test path must be absolute.");
}

async function fixture(t){
  const root=await temporaryRoot("teamforge-guest-transition-");
  const handles=[];
  t.after(async()=>{for(const handle of handles) handle.close();await cleanup(root);});
  const managedRoot=path.join(root,"managed"),stateRoot=path.join(root,"state");
  const source=path.join(root,"source");
  await prepareGuestDestination({destinationRoot:managedRoot});
  const state=await prepareGuestStateRoot({stateRoot,destinationRoot:managedRoot});
  await createUnityProject(source,{dependencies:{"com.eunsung.teamforge":PRODUCT_VERSION}});
  const engine=new ProjectPeerEngine({managedRoot:path.join(root,"host-managed")});
  const previous=await engine.preparePublication({projectRoot:source,projectId:"transition-test",baselineRevision:1});
  const projectUuid=previous.project.projectUuid;
  await new ProjectPeerEngine({managedRoot}).ensureProject({projectId:"transition-test",projectUuid});
  const guestChunks=new ChunkStore(path.join(managedRoot,projectUuid,"metadata","chunks"));
  const managed=new ManagedProjectStore({managedRoot,projectUuid,chunkStore:guestChunks});
  const cache=async publication=>{
    await writePublicationMetadata(path.join(managed.metadataRoot,"manifests",
      publication.manifest.manifestHash+".json"),publication.manifest);
    await writePublicationMetadata(path.join(managed.metadataRoot,"descriptors",
      publication.descriptor.descriptorHash+".json"),publication.descriptor,{maximumBytes:STORED_DESCRIPTOR_MAX_BYTES});
    for(const file of publication.manifest.files)
      for(const chunk of file.chunks)
        await guestChunks.put(await publication.store.read(chunk.hash,chunk.size),chunk.hash);
  };
  const activate=async publication=>{
    await cache(publication);
    return managed.activate({...publication,trustApproval:async()=>true});
  };
  await activate(previous);
  await writeGuestTrustPin(state.guestRoot,{projectUuid,ownerKeyId:previous.descriptor.ownerKeyId,
    publisherKeyId:previous.descriptor.publisherKeyId});
  await writeFile(path.join(source,"Assets","Test.txt"),"candidate asset\n");
  const candidate=await engine.preparePublication({projectRoot:source,projectId:"transition-test",baselineRevision:2});
  const request={managedRoot,stateRoot,projectId:"transition-test",projectUuid,transitionId:randomUUID(),
    previousDescriptorHash:previous.descriptor.descriptorHash,candidateDescriptorHash:candidate.descriptor.descriptorHash};
  return {root,managed,previous,candidate,request,state,activate,cache,ownHandle(handle){handles.push(handle);return handle;}};
}
const assertFenced=r=>{
  assert.equal(r.editorResumePermitted,false);
  assert.equal(r.automaticActivationPermitted,false);
  assert.equal(r.automaticRollbackPermitted,false);
  assert.equal(r.unsavedEditorStateVerified,false);
};

test("offline CLI transfers a Host candidate to a Guest with only the prior Baseline", {timeout:30000}, async t=>{
  const f = await fixture(t);
  const { projectId, projectUuid, previousDescriptorHash, candidateDescriptorHash, managedRoot, stateRoot } = f.request;
  const hostRoot = path.join(f.root, "host-managed");
  const hostMetadata = path.join(hostRoot, projectUuid, "metadata");
  const hostPointer = path.join(hostMetadata, "published.json");
  const guestPointer = path.join(f.managed.metadataRoot, "published.json");
  const prior = f.previous.descriptor;
  const publication = JSON.stringify({ schemaVersion: 1, projectUuid, baselineRevision: 1,
    manifestHash: prior.manifestHash, descriptorHash: prior.descriptorHash, ownerKeyId: prior.ownerKeyId,
    approvedAtUnixMs: Date.now() });
  await writeFile(hostPointer, publication);
  await writeFile(guestPointer, publication);
  const active = await f.managed.validatedCurrent();
  const previousPointer = await readFile(f.managed.currentPath);
  const trustPath = path.join(f.state.guestRoot, "trust", `${projectUuid}.json`);
  const trust = await readFile(trustPath);
  const savedAsset = path.join(active.activePath, "Assets", "Test.txt");
  const originalSaved = await readFile(savedAsset);
  await writeFile(savedAsset, "Guest edits before Host transition\n");

  const bundleRoot = path.join(f.root, "offline candidate bundle");
  const cli = packagedBackend
    ? path.join(packagedBackend, "project-peer", "src", "guest-transition-candidate-cli.mjs")
    : fileURLToPath(new URL("../src/guest-transition-candidate-cli.mjs", import.meta.url));
  const run = (...args) => spawnSync(process.execPath, [cli, ...args], {encoding:"utf8", timeout:12000});
  const exportArgs = ["export", hostRoot, bundleRoot, projectId, projectUuid,
    previousDescriptorHash, candidateDescriptorHash, f.candidate.manifest.manifestHash];
  const stageArgs = ["stage", managedRoot, stateRoot, bundleRoot, previousDescriptorHash, candidateDescriptorHash];

  const fence = path.join(hostMetadata, "host-transition-recovery.json");
  await writeFile(fence, "{}");
  assert.match(run(...exportArgs).stderr, /host_transition_recovery_required/u);
  await assert.rejects(readdir(bundleRoot), {code:"ENOENT"});
  await rm(fence);
  const signedPath = path.join(hostMetadata, "descriptors", `${candidateDescriptorHash}.json`);
  const signed = await readFile(signedPath);
  await writeFile(signedPath, JSON.stringify({...f.candidate.descriptor, extraField:"unreviewed metadata"}));
  assert.match(run(...exportArgs).stderr, /offline_candidate_metadata_invalid/u);
  await assert.rejects(readdir(bundleRoot), {code:"ENOENT"});
  await writeFile(signedPath, signed);

  const exported = run(...exportArgs);
  assert.equal(exported.status, 0, exported.stderr);
  assert.equal(JSON.parse(exported.stdout).status, "offline_candidate_exported");
  assert.deepEqual((await readdir(bundleRoot)).sort(), ["chunks", "descriptor.json", "manifest.json"]);
  assert.equal(run(...exportArgs).status, 1, "Retry must preserve an existing bundle folder.");
  assert.equal(await readFile(hostPointer, "utf8"), publication);

  const guestFence = path.join(f.managed.metadataRoot, "host-transition-recovery.json");
  await writeFile(guestFence, "{}");
  assert.match(run(...stageArgs).stderr, /host_transition_recovery_required/u);
  assert.equal(await readFile(guestFence, "utf8"), "{}");
  await rm(guestFence);

  const newChunk = f.candidate.manifest.files.find(file => file.path === "Assets/Test.txt").chunks[0];
  assert.equal(await f.managed.chunkStore.has(newChunk.hash, newChunk.size, true), false);
  const bundleChunk = new ChunkStore(path.join(bundleRoot, "chunks")).pathForHash(newChunk.hash);
  const realBytes = await readFile(bundleChunk);
  await writeFile(bundleChunk, Buffer.alloc(newChunk.size));
  assert.equal(run(...stageArgs).status, 1);
  assert.deepEqual(await readdir(f.managed.activeRoot), [path.basename(active.activePath)]);
  assert.deepEqual(await readFile(f.managed.currentPath), previousPointer);
  await writeFile(bundleChunk, realBytes);
  const wrongHash = run(...stageArgs.slice(0, -1), "f".repeat(64));
  assert.match(wrongHash.stderr, /offline_candidate_conflict/u);
  await writeGuestTrustPin(f.state.guestRoot, { projectUuid, ownerKeyId: prior.ownerKeyId,
    publisherKeyId: generateIdentity("Different test Publisher").keyId });
  assert.match(run(...stageArgs).stderr, /offline_candidate_conflict/u);
  assert.deepEqual(await readdir(f.managed.activeRoot), [path.basename(active.activePath)]);
  await writeFile(trustPath, trust);
  const staged = run(...stageArgs);
  assert.equal(staged.status, 0, staged.stderr);
  const receipt = JSON.parse(staged.stdout);
  assert.equal(receipt.status, "offline_candidate_retained");
  assert.equal(receipt.candidateDescriptorHash, candidateDescriptorHash);
  assert.equal(receipt.editorResumePermitted, false);
  assert.equal(receipt.alreadyRetained, false);
  assert.equal(JSON.parse(run(...stageArgs).stdout).alreadyRetained, true);
  assert.deepEqual(await readFile(f.managed.currentPath), previousPointer);
  assert.equal(await readFile(guestPointer, "utf8"), publication);
  assert.deepEqual(await readFile(trustPath), trust);
  assert.equal(await readFile(savedAsset, "utf8"), "Guest edits before Host transition\n");
  await assert.rejects(f.managed.activate({...f.candidate, trustApproval:async()=>true}), {code:"active_revision_exists"});
  await assert.rejects(rebindOfflineGuestTransition({request:f.request,targetSide:"candidate",approve:async()=>false}),
    {code:"guest_transition_saved_work_review_required"});
  await writeFile(savedAsset, originalSaved);
  const review = await rebindOfflineGuestTransition({request:f.request,targetSide:"candidate",approve:async value=>{
    assert.equal(value.targetDescriptorHash, candidateDescriptorHash);
    return false;
  }});
  assert.equal(review.status, "guest_transition_rebind_declined");
  assert.deepEqual(await readFile(f.managed.currentPath), previousPointer);
  const candidateFile = path.join(f.managed.activeRoot,
    `2-${f.candidate.manifest.manifestHash.slice(0, 12)}`, "Assets", "Test.txt");
  assert.equal(await readFile(candidateFile, "utf8"), "candidate asset\n");
  await writeFile(candidateFile, "saved in the retained candidate\n");
  await assert.rejects(stageOfflineTransitionCandidate({...f.request,bundleRoot}), {code:"offline_candidate_conflict"});
  assert.equal(await readFile(candidateFile, "utf8"), "saved in the retained candidate\n");
  assert.deepEqual(await readFile(f.managed.currentPath), previousPointer);
});

test("offline candidate cancellation before retention keeps the previous Active and allows exact retry", async t=>{
  const f = await fixture(t);
  await f.cache(f.candidate);
  const expectedCurrent = await f.managed.validatedCurrent();
  const pointer = await readFile(f.managed.currentPath);
  const controller = new AbortController();
  let reviews = 0;
  await assert.rejects(f.managed.retainOfflineCandidate({ ...f.candidate, expectedCurrent, signal:controller.signal,
    verifyBeforeRetain:async()=>{ if (++reviews === 2) controller.abort(); } }), {code:"download_cancelled"});
  assert.deepEqual(await readdir(f.managed.activeRoot), [path.basename(expectedCurrent.activePath)]);
  assert.deepEqual(await readFile(f.managed.currentPath), pointer);
  const retained = await f.managed.retainOfflineCandidate({...f.candidate,expectedCurrent,verifyBeforeRetain:async()=>{}});
  assert.equal(retained.alreadyRetained, false);
  assert.deepEqual(await readFile(f.managed.currentPath), pointer);
});

test("exact prior and candidate Active are independently inspected without modifying pointer, trust or chunks",async t=>{
  const f=await fixture(t);
  const pointer=await readFile(f.managed.currentPath);
  const chunks=await readdir(path.join(f.managed.metadataRoot,"chunks"));
  const trustPath=path.join(f.state.guestRoot,"trust",f.request.projectUuid+".json");
  const trust=await readFile(trustPath);
  const previous=await inspectGuestTransition(f.request);
  assert.equal(previous.status,"guest_saved_manifest_matches");
  assert.equal(previous.activeSide,"previous");
  assertFenced(previous);
  assert.deepEqual(await readFile(f.managed.currentPath),pointer);
  assert.deepEqual(await readFile(trustPath),trust);
  assert.deepEqual(await readdir(path.join(f.managed.metadataRoot,"chunks")),chunks);
  await f.activate(f.candidate);
  const candidate=await inspectGuestTransition(f.request);
  assert.equal(candidate.status,"guest_saved_manifest_matches");
  assert.equal(candidate.activeSide,"candidate");
  assertFenced(candidate);
});
test("changed, added and deleted saved assets require review and remain untouched",async t=>{
  const f=await fixture(t),active=await f.managed.validatedCurrent();
  const asset=path.join(active.activePath,"Assets","Test.txt");
  const pointer=await readFile(f.managed.currentPath);
  await writeFile(asset,"local work");
  let r=await inspectGuestTransition(f.request);
  assert.equal(r.status,"guest_saved_manifest_differs");assertFenced(r);
  assert.equal(await readFile(asset,"utf8"),"local work");
  await rm(asset);await writeFile(path.join(active.activePath,"Assets","New.txt"),"new work");
  r=await inspectGuestTransition(f.request);
  assert.equal(r.status,"guest_saved_manifest_differs");assertFenced(r);
  assert.deepEqual(await readFile(f.managed.currentPath),pointer);
});
test("wrong transition pin, missing trust and corrupt current metadata are never accepted",async t=>{
  const f=await fixture(t);
  let r=await inspectGuestTransition({...f.request,previousDescriptorHash:"a".repeat(64)});
  assert.equal(r.status,"guest_active_conflict");assertFenced(r);
  await rm(path.join(f.state.guestRoot,"trust",f.request.projectUuid+".json"));
  r=await inspectGuestTransition(f.request);
  assert.equal(r.status,"guest_trust_review_required");assertFenced(r);
  await writeFile(f.managed.currentPath,"{bad");
  r=await inspectGuestTransition(f.request);
  assert.equal(r.status,"guest_inspection_unavailable");assertFenced(r);
  assert.equal(await readFile(f.managed.currentPath,"utf8"),"{bad");
});
test("Active revision change during saved-source inspection invalidates the observation",async t=>{
  const f=await fixture(t);
  const r=await inspectGuestTransition(f.request,async options=>{
    const scanned=await buildManifest(options);
    await f.activate(f.candidate);
    return scanned;
  });
  assert.equal(r.status,"guest_observation_changed");assertFenced(r);
  assert.equal((await f.managed.validatedCurrent()).baselineRevision,2);
});
test("invalid inputs and cancelled inspection do not create a managed root",async t=>{
  const f=await fixture(t);
  const missing=path.join(f.root,"missing");
  await assert.rejects(inspectGuestTransition({...f.request,managedRoot:missing,transitionId:"invalid"}),TypeError);
  const controller=new AbortController();controller.abort();
  await assert.rejects(inspectGuestTransition({...f.request,managedRoot:missing,signal:controller.signal}));
  assert.ok(!(await readdir(f.root)).includes("missing"));
});
test("offline CLI produces only scoped observation, never local paths or resume permission",async t=>{
  const f=await fixture(t),q=f.request;
  const cli=fileURLToPath(new URL("../src/guest-transition-inspect-cli.mjs",import.meta.url));
  const result=spawnSync(process.execPath,[cli,q.managedRoot,q.stateRoot,q.projectId,q.projectUuid,
    q.transitionId,q.previousDescriptorHash,q.candidateDescriptorHash],{encoding:"utf8",timeout:15000});
  assert.equal(result.status,0,result.stderr);
  assert.ok(!result.stdout.includes(f.root));
  const report=JSON.parse(result.stdout);
  assert.equal(report.status,"guest_saved_manifest_matches");assertFenced(report);
});

test("trust change during inspection invalidates a matching saved-source observation",async t=>{
  const f=await fixture(t);
  const report=await inspectGuestTransition(f.request,async options=>{
    const scanned=await buildManifest(options);
    await writeGuestTrustPin(f.state.guestRoot,{projectUuid:f.request.projectUuid,
      ownerKeyId:f.previous.descriptor.ownerKeyId,publisherKeyId:"a".repeat(64)});
    return scanned;
  });
  assert.equal(report.status,"guest_observation_changed");assertFenced(report);
  const next=await inspectGuestTransition(f.request);
  assert.equal(next.status,"guest_trust_review_required");assertFenced(next);
});

test("a missing Guest and redirected metadata never create or overwrite local data",async t=>{
  const f=await fixture(t),missing=path.join(f.root,"missing");
  const absent=await inspectGuestTransition({...f.request,managedRoot:missing});
  assert.equal(absent.status,"guest_project_missing");assertFenced(absent);
  assert.ok(!(await readdir(f.root)).includes("missing"));
  const descriptorRoot=path.join(f.managed.metadataRoot,"descriptors");
  const target=path.join(f.root,"external");
  // Use a directory junction on Windows; no symlink privilege assumed.
  await rm(descriptorRoot,{recursive:true});
  await mkdir(target);
  await writeFile(path.join(target,"sentinel.txt"),"retain");
  await symlink(target,descriptorRoot,process.platform==="win32"?"junction":"dir");
  const report=await inspectGuestTransition(f.request);
  assert.equal(report.status,"guest_inspection_unavailable");assertFenced(report);
  assert.equal(await readFile(path.join(target,"sentinel.txt"),"utf8"),"retain");
});

test("scan work budget refuses incomplete results instead of reporting a match",async t=>{
  const f=await fixture(t);
  const report=await inspectGuestTransition(f.request,async options=>{
    // Synthetic sink input tests the budget without allocating or writing a
    // 256 MiB fixture. Actual saved-file scans are tested above.
    const chunk=Buffer.alloc(1024*1024);
    for(let i=0;i<257;i++) await options.store.put(chunk);
    throw new Error("budget should have stopped the scan");
  });
  assert.equal(report.status,"guest_scan_resource_limit");assertFenced(report);
});

test("explicit previous-baseline recovery creates a separate verified copy and preserves dirty current and retained files",async t=>{
  const f=await fixture(t);
  const old=await f.managed.validatedCurrent();
  await writeFile(path.join(old.activePath,"Assets","Test.txt"),"older local edit");
  await f.activate(f.candidate);
  const current=await f.managed.validatedCurrent(),pointer=await readFile(f.managed.currentPath);
  await writeFile(path.join(current.activePath,"Assets","Test.txt"),"current local edit");
  const trustPath=path.join(f.state.guestRoot,"trust",f.request.projectUuid+".json");
  const trust=await readFile(trustPath);
  const result=await createGuestTransitionRecoveryCopy({request:f.request,recoveryParent:f.root,
    targetSide:"previous",approve:async summary=>{
      assert.equal(summary.targetRevision,1);
      assert.equal(summary.originalSavedState,"guest_saved_manifest_differs");
      assert.equal(summary.copiesSignedBaselineOnly,true);
      return true;
    }});
  assert.equal(result.status,"guest_recovery_copy_created",JSON.stringify(result));
  assertFenced(result);
  assert.notEqual(result.activePath,old.activePath);
  assert.equal(await readFile(path.join(result.activePath,"Assets","Test.txt"),"utf8"),"hello teamforge\n");
  assert.equal(await readFile(path.join(old.activePath,"Assets","Test.txt"),"utf8"),"older local edit");
  assert.equal(await readFile(path.join(current.activePath,"Assets","Test.txt"),"utf8"),"current local edit");
  assert.deepEqual(await readFile(f.managed.currentPath),pointer);
  assert.deepEqual(await readFile(trustPath),trust);
  const copy=new ManagedProjectStore({managedRoot:result.recoveryRoot,projectUuid:f.request.projectUuid,
    chunkStore:new ChunkStore(path.join(result.recoveryRoot,f.request.projectUuid,"metadata","chunks"))});
  const verified=await copy.validatedCurrent();
  assert.equal(verified.descriptorHash,f.request.previousDescriptorHash);
  const intent=JSON.parse(await readFile(path.join(copy.metadataRoot,"recovery-copy-intent.json"),"utf8"));
  const complete=JSON.parse(await readFile(path.join(copy.metadataRoot,"recovery-copy-complete.json"),"utf8"));
  assert.equal(intent.transitionId,f.request.transitionId);
  assert.equal(intent.observedActiveDescriptorHash,f.request.candidateDescriptorHash);
  assert.equal(complete.verifiedManifestHash,verified.manifestHash);
  assert.equal(complete.editorResumePermitted,false);
  for(const file of verified.manifest.files)
    for(const chunk of file.chunks) await copy.chunkStore.read(chunk.hash,chunk.size);
});

test("candidate recovery from locally cached signed bytes uses a distinct new root on each approved copy",async t=>{
  const f=await fixture(t);
  await f.cache(f.candidate);
  const pointer=await readFile(f.managed.currentPath);
  const opts={request:f.request,recoveryParent:f.root,targetSide:"candidate",approve:async()=>true};
  const first=await createGuestTransitionRecoveryCopy(opts);
  const second=await createGuestTransitionRecoveryCopy(opts);
  assert.equal(first.status,"guest_recovery_copy_created",JSON.stringify(first));
  assert.equal(second.status,"guest_recovery_copy_created",JSON.stringify(second));
  assert.notEqual(first.recoveryRoot,second.recoveryRoot);
  assert.equal(await readFile(path.join(second.activePath,"Assets","Test.txt"),"utf8"),"candidate asset\n");
  assert.deepEqual(await readFile(f.managed.currentPath),pointer);
});

test("declined copy, missing target and overlapping destination leave original untouched",async t=>{
  const f=await fixture(t);
  const original=await readFile(f.managed.currentPath);
  const rootEntries=await readdir(f.root);
  const opts={request:f.request,recoveryParent:f.root,targetSide:"previous"};
  assert.equal((await createGuestTransitionRecoveryCopy({...opts,approve:async()=>false})).status,"guest_recovery_declined");
  await assert.rejects(createGuestTransitionRecoveryCopy({...opts,targetSide:"candidate",approve:async()=>assert.fail("no candidate yet")}));
  await assert.rejects(createGuestTransitionRecoveryCopy({...opts,recoveryParent:f.request.managedRoot,approve:async()=>assert.fail("overlap")}));
  assert.deepEqual(await readdir(f.root),rootEntries);
  assert.deepEqual(await readFile(f.managed.currentPath),original);
});

test("corrupt baseline chunk blocks recovery before approval",async t=>{
  const f=await fixture(t);
  const chunk=f.previous.manifest.files.find(file=>file.path==="Assets/Test.txt").chunks[0];
  await writeFile(f.managed.chunkStore.pathForHash(chunk.hash),Buffer.alloc(chunk.size));
  const rootEntries=await readdir(f.root);
  await assert.rejects(createGuestTransitionRecoveryCopy({request:f.request,recoveryParent:f.root,
    targetSide:"previous",approve:async()=>assert.fail("damaged bytes must not be approved")}));
  assert.deepEqual(await readdir(f.root),rootEntries);
});

test("Active changes during review refuse creating a new recovery copy",async t=>{
  const f=await fixture(t);
  const rootEntries=await readdir(f.root);
  await assert.rejects(createGuestTransitionRecoveryCopy({request:f.request,recoveryParent:f.root,
    targetSide:"previous",approve:async()=>{
      await f.activate(f.candidate);
      return true;
    }}));
  assert.deepEqual(await readdir(f.root),rootEntries);
  assert.equal((await f.managed.validatedCurrent()).baselineRevision,2);
});

test("source chunk loss after approval retains incomplete recovery copy without changing original",async t=>{
  const f=await fixture(t);
  const pointer=await readFile(f.managed.currentPath);
  const chunk=f.previous.manifest.files.find(file=>file.path==="Assets/Test.txt").chunks[0];
  const result=await createGuestTransitionRecoveryCopy({request:f.request,recoveryParent:f.root,
    targetSide:"previous",approve:async()=>{
      await rm(f.managed.chunkStore.pathForHash(chunk.hash));
      return true;
    }});
  assert.equal(result.status,"guest_recovery_copy_incomplete",JSON.stringify(result));
  assert.equal(result.editorResumePermitted,false);
  assert.ok((await readdir(f.root)).includes(path.basename(result.recoveryRoot)));
  const metadata=path.join(result.recoveryRoot,f.request.projectUuid,"metadata");
  const intent=JSON.parse(await readFile(path.join(metadata,"recovery-copy-intent.json"),"utf8"));
  assert.equal(intent.targetDescriptorHash,f.request.previousDescriptorHash);
  await assert.rejects(readFile(path.join(metadata,"recovery-copy-complete.json")),{code:"ENOENT"});
  assert.deepEqual(await readFile(f.managed.currentPath),pointer);
});

test("Publisher trust change or cancellation at approval never creates a copy",async t=>{
  const f=await fixture(t);
  const entries=await readdir(f.root),pointer=await readFile(f.managed.currentPath);
  const controller=new AbortController();
  const opts={request:f.request,recoveryParent:f.root,targetSide:"previous"};
  await assert.rejects(createGuestTransitionRecoveryCopy({...opts,signal:controller.signal,approve:async()=>{
    controller.abort();return true;
  }}));
  await assert.rejects(createGuestTransitionRecoveryCopy({...opts,approve:async()=>{
    await writeGuestTrustPin(f.state.guestRoot,{projectUuid:f.request.projectUuid,
      ownerKeyId:f.previous.descriptor.ownerKeyId,publisherKeyId:"a".repeat(64)});
    return true;
  }}));
  assert.deepEqual(await readdir(f.root),entries);
  assert.deepEqual(await readFile(f.managed.currentPath),pointer);
});

const rebind=(f,targetSide="previous",approve=async()=>true,request=f.request)=>
  rebindOfflineGuestTransition({request,targetSide,approve});
const intentPath=f=>path.join(f.managed.metadataRoot,"guest-transition-"+f.request.transitionId+".json");
const readPointer=async f=>JSON.parse(await readFile(f.managed.currentPath,"utf8"));

test("offline rebind actually selects the retained previous baseline without changing either project tree",async t=>{
  const f=await fixture(t),old=await f.managed.validatedCurrent();
  await f.activate(f.candidate);
  const newest=await f.managed.validatedCurrent();
  const before=await readPointer(f);
  const trustPath=path.join(f.state.guestRoot,"trust",f.request.projectUuid+".json");
  const trust=await readFile(trustPath);
  const result=await rebind(f,"previous",async summary=>{
    assert.equal(summary.fromDescriptorHash,f.request.candidateDescriptorHash);
    assert.equal(summary.targetDescriptorHash,f.request.previousDescriptorHash);
    assert.equal(summary.retainedSavedTreesMatch,true);
    return true;
  });
  assert.equal(result.status,"guest_transition_rebound");
  assert.equal(result.pointerChanged,true);assertFenced(result);
  const after=await readPointer(f);
  assert.equal(after.descriptorHash,f.request.previousDescriptorHash);
  assert.equal((await f.managed.validatedCurrent()).activePath,old.activePath);
  assert.equal(await readFile(path.join(old.activePath,"Assets","Test.txt"),"utf8"),"hello teamforge\n");
  assert.equal(await readFile(path.join(newest.activePath,"Assets","Test.txt"),"utf8"),"candidate asset\n");
  assert.deepEqual(await readFile(trustPath),trust);
  const intent=JSON.parse(await readFile(intentPath(f),"utf8"));
  assert.deepEqual(intent.from,before);assert.deepEqual(intent.to,after);
  const repeated=await rebind(f);
  assert.equal(repeated.replayed,true);assert.equal(repeated.pointerChanged,false);
  assert.deepEqual(await readPointer(f),after);
  await assert.rejects(rebind(f,"candidate"),{code:"guest_transition_rebind_conflict"});
  // A distinct reviewed transition can rebind the other way; an old retry
  // cannot change the new selection.
  const fresh={...f.request,transitionId:randomUUID()};
  assert.equal((await rebind(f,"candidate",async()=>true,fresh)).pointerChanged,true);
  const newer=await readPointer(f);
  await assert.rejects(rebind(f),{code:"guest_transition_rebind_conflict"});
  assert.deepEqual(await readPointer(f),newer);
  await assert.rejects(f.managed.activate({...f.previous,trustApproval:async()=>true}),{code:"project_update_stale"});
});

test("declining rebind or targeting an unmaterialized baseline creates no intent",async t=>{
  const f=await fixture(t);
  await f.cache(f.candidate);
  const original=await readPointer(f);
  await assert.rejects(rebind(f,"candidate",async()=>assert.fail("missing target")));
  assert.deepEqual(await readPointer(f),original);
  await f.activate(f.candidate);
  const before=await readPointer(f);
  assert.equal((await rebind(f,"previous",async()=>false)).status,"guest_transition_rebind_declined");
  assert.deepEqual(await readPointer(f),before);
  await assert.rejects(readFile(intentPath(f)),{code:"ENOENT"});
});

test("dirty current or retained target prevents pointer changes and preserves edited bytes",async t=>{
  const f=await fixture(t),old=await f.managed.validatedCurrent();
  await f.activate(f.candidate);
  const current=await f.managed.validatedCurrent(),before=await readPointer(f);
  const oldFile=path.join(old.activePath,"Assets","Test.txt");
  const currentFile=path.join(current.activePath,"Assets","Test.txt");
  await writeFile(oldFile,"retained local changes");
  await assert.rejects(rebind(f,"previous",async()=>assert.fail("dirty target")),{code:"guest_transition_saved_work_review_required"});
  assert.equal(await readFile(oldFile,"utf8"),"retained local changes");
  await writeFile(oldFile,"hello teamforge\n");
  await writeFile(currentFile,"current local changes");
  await assert.rejects(rebind(f,"previous",async()=>assert.fail("dirty current")),{code:"guest_transition_saved_work_review_required"});
  assert.equal(await readFile(currentFile,"utf8"),"current local changes");
  assert.deepEqual(await readPointer(f),before);
  await assert.rejects(readFile(intentPath(f)),{code:"ENOENT"});
});

test("activation lock contention and approval-time trust changes refuse the rebind",async t=>{
  const f=await fixture(t);await f.activate(f.candidate);
  const before=await readPointer(f);
  await withProcessBoundLock(f.managed.activationLockPath,async()=>{
    await assert.rejects(rebind(f),{code:"activation_busy"});
  },{busyCode:"test_busy",busyMessage:"test"});
  await assert.rejects(rebind(f,"previous",async()=>{
    await writeGuestTrustPin(f.state.guestRoot,{projectUuid:f.request.projectUuid,
      ownerKeyId:f.previous.descriptor.ownerKeyId,publisherKeyId:"a".repeat(64)});
    return true;
  }));
  assert.deepEqual(await readPointer(f),before);
  await assert.rejects(readFile(intentPath(f)),{code:"ENOENT"});
});

test("persisted exact intent simulates interruption before pointer commit and is replayed without losing either tree",async t=>{
  const f=await fixture(t);
  const old=await readPointer(f);
  await f.activate(f.candidate);
  const current=await readPointer(f);
  const {projectId,projectUuid,transitionId,previousDescriptorHash,candidateDescriptorHash}=f.request;
  const intent={schemaVersion:1,kind:"guest_transition_rebind",projectId,projectUuid,transitionId,
    previousDescriptorHash,candidateDescriptorHash,targetSide:"previous",from:current,
    to:{...old,activatedAtUnixMs:Math.max(Date.now(),current.activatedAtUnixMs+1)}};
  await writeFile(intentPath(f),JSON.stringify(intent));
  const result=await rebind(f);
  assert.equal(result.pointerChanged,true);assert.deepEqual(await readPointer(f),intent.to);
  assert.deepEqual(JSON.parse(await readFile(intentPath(f),"utf8")),intent);
  assert.equal((await rebind(f)).replayed,true);
});

test("damaged intent and pointer changes during approval are rejected without overwriting the pointer",async t=>{
  const f=await fixture(t);await f.activate(f.candidate);
  const before=await readPointer(f);
  await writeFile(intentPath(f),"{broken");
  await assert.rejects(rebind(f));
  assert.equal(await readFile(intentPath(f),"utf8"),"{broken");
  await rm(intentPath(f));
  const changed={...before,activatedAtUnixMs:before.activatedAtUnixMs+1};
  await assert.rejects(rebind(f,"previous",async()=>{
    await writeFile(f.managed.currentPath,JSON.stringify(changed));return true;
  }),{code:"guest_transition_rebind_conflict"});
  assert.deepEqual(await readPointer(f),changed);
  await assert.rejects(readFile(intentPath(f)),{code:"ENOENT"});
});

test("SIGKILL around real current.json rename keeps durable intent and recovers exact offline rebind",async t=>{
  if(process.platform!=="linux") return t.skip("Linux process-death lock recovery; native Windows field check separate");
  for(const phase of ["before_rename","after_rename"]) await t.test(phase,async t=>{
    const f=await fixture(t);
    const old=await f.managed.validatedCurrent();
    await f.activate(f.candidate);
    const newer=await f.managed.validatedCurrent(),before=await readPointer(f);
    // The test child alone intercepts the real filesystem rename to pause
    // at the precise pointer commit boundary; no production fault hook.
    const source=`
      import fs from "node:fs";
      import {syncBuiltinESMExports} from "node:module";
      const [request,pointerPath,phase]=JSON.parse(process.argv[1]);
      const rename=fs.promises.rename;
      fs.promises.rename=async (...args)=>{
        if(args[1]!==pointerPath) return rename(...args);
        if(phase==="after_rename") await rename(...args);
        process.send({phase});
        await new Promise(()=>{});
      };
      syncBuiltinESMExports();
      const {rebindOfflineGuestTransition}=await import(${JSON.stringify(new URL("../src/guest-transition-rebind.mjs",import.meta.url).href)});
      await rebindOfflineGuestTransition({request,targetSide:"previous",approve:async()=>true});
      process.send({phase:"unexpected_return"});
    `;
    const child=spawn(process.execPath,["--input-type=module","-e",source,
      JSON.stringify([f.request,f.managed.currentPath,phase])],{stdio:["ignore","ignore","pipe","ipc"]});
    t.after(()=>{if(child.exitCode===null&&child.signalCode===null) child.kill("SIGKILL");});
    let stderr="";
    child.stderr.on("data",bytes=>{stderr+=bytes;});
    let timer;
    const observed=await Promise.race([
      new Promise((resolve,reject)=>{
        child.once("message",resolve);
        child.once("error",reject);
        child.once("exit",(code,signal)=>reject(new Error("Child exited before commit boundary: "+code+"/"+signal+" "+stderr)));
      }),
      new Promise((_,reject)=>{timer=setTimeout(()=>reject(new Error("Child did not reach "+phase+" "+stderr)),10_000);})
    ]).finally(()=>clearTimeout(timer));
    assert.deepEqual(observed,{phase});
    const exit=once(child,"exit");
    assert.equal(child.kill("SIGKILL"),true);
    assert.deepEqual(await exit,[null,"SIGKILL"]);
    const intent=JSON.parse(await readFile(intentPath(f),"utf8"));
    assert.deepEqual(intent.from,before);
    assert.deepEqual(await readPointer(f),phase==="before_rename"?intent.from:intent.to);
    const recovered=await rebind(f);
    assert.equal(recovered.status,"guest_transition_rebound");
    assert.equal(recovered.pointerChanged,phase==="before_rename");
    assert.equal(recovered.replayed,phase==="after_rename");
    assertFenced(recovered);
    assert.deepEqual(await readPointer(f),intent.to);
    assert.equal(await readFile(path.join(old.activePath,"Assets","Test.txt"),"utf8"),"hello teamforge\n");
    assert.equal(await readFile(path.join(newer.activePath,"Assets","Test.txt"),"utf8"),"candidate asset\n");
    assert.deepEqual(JSON.parse(await readFile(intentPath(f),"utf8")),intent);
  });
});

test("already selected and cancelled offline rebind do not create intent or alter current",async t=>{
  const f=await fixture(t);await f.activate(f.candidate);
  const pointer=await readPointer(f);
  const already=await rebind(f,"candidate");
  assert.equal(already.status,"guest_transition_already_selected");
  assert.equal(already.pointerChanged,false);assertFenced(already);
  const controller=new AbortController();
  await assert.rejects(rebindOfflineGuestTransition({request:f.request,targetSide:"previous",
    signal:controller.signal,approve:async()=>{controller.abort();return true;}}));
  assert.deepEqual(await readPointer(f),pointer);
  await assert.rejects(readFile(intentPath(f)),{code:"ENOENT"});
});

test("real offline Host, SQLite and Guest rollback select the same signed baseline without clearing recovery fences",async t=>{
  const f=await fixture(t);
  await f.activate(f.candidate);
  const prior=f.previous.descriptor,candidate=f.candidate.descriptor;
  const hostRoot=path.join(f.root,"host-managed");
  const published=path.join(hostRoot,f.request.projectUuid,"metadata","published.json");
  await writeFile(published,JSON.stringify({schemaVersion:1,projectUuid:prior.projectUuid,
    baselineRevision:candidate.baselineRevision,manifestHash:candidate.manifestHash,
    descriptorHash:candidate.descriptorHash,ownerKeyId:candidate.ownerKeyId,approvedAtUnixMs:Date.now()}));
  const sqlitePath=path.join(f.root,"session.sqlite");
  const store=openDurableSessionStore({filePath:sqlitePath});
  f.ownHandle(store);
  const scope={projectId:prior.projectId,projectUuid:prior.projectUuid,sessionId:"offline-session"};
  const original={version:1,lineageId:randomUUID(),project:prior,
    publication:{publishedByUserId:"host",publishedByConnectionId:"connection",publishedAtUnixMs:1000},
    realtime:{revision:1,hierarchyObjects:[{id:"saved-work",name:"Retained collaboration"}]},components:null};
  const epoch=randomUUID();
  const saved=store.commit({scope,epoch,baseRevision:0,revision:1,checkpoint:original,operation:null});
  const next=structuredClone(original);
  next.project=candidate;next.publication.publishedAtUnixMs=2000;
  store.transitionProjectCheckpoints({projectId:scope.projectId,projectUuid:scope.projectUuid,
    previousDescriptorHash:prior.descriptorHash,candidateDescriptorHash:candidate.descriptorHash,
    sessions:[{scope,previousEpoch:epoch,nextEpoch:randomUUID(),revision:1,
      expectedChecksum:saved.checksum,checkpoint:next}]});
  const journal=store.listProjectTransitionJournals()[0];
  const request={...f.request,transitionId:journal.transitionId};
  const rolled=await rollbackOfflineHostTransition({store,managedRoot:hostRoot,request});
  assert.equal(rolled.status,"host_sqlite_rolled_back");
  assert.equal(rolled.guestReconciliationRequired,true);
  assert.deepEqual(store.load(scope).checkpoint,original);
  const active=await f.managed.validatedCurrent();
  const asset=path.join(active.activePath,"Assets","Test.txt");
  await writeFile(asset,"unpublished Guest work");
  await assert.rejects(rebind(f,"previous",async()=>assert.fail("dirty Guest must refuse"),request),
    {code:"guest_transition_saved_work_review_required"});
  assert.equal((await readPointer(f)).descriptorHash,candidate.descriptorHash);
  assert.equal(await readFile(asset,"utf8"),"unpublished Guest work");
  // Simulate the operator preserving and resolving the local edit; the
  // recovery function itself never clears or overwrites dirty files.
  await writeFile(path.join(f.root,"retained-local-edit.txt"),await readFile(asset));
  await writeFile(asset,"candidate asset\n");
  const rebound=await rebind(f,"previous",async()=>true,request);
  assert.equal(rebound.status,"guest_transition_rebound");assertFenced(rebound);
  assert.equal((await readPointer(f)).descriptorHash,prior.descriptorHash);
  assert.equal(JSON.parse(await readFile(published,"utf8")).descriptorHash,prior.descriptorHash);
  assert.equal(await readFile(path.join(f.root,"retained-local-edit.txt"),"utf8"),"unpublished Guest work");
  const report=(await inspectPendingProjectTransitions({store,managedRoot:hostRoot}))[0];
  assert.equal(report.state,"host_points_previous");
  assert.equal(report.sqliteStage,"sqlite_rolled_back");
  assert.equal(report.editorResumePermitted,false);
  assert.equal(store.listProjectTransitionJournals().length,1);
});

test("wall-clock rollback cannot recreate a prior pointer identity during retained-version rebind",async t=>{
  const f=await fixture(t);
  await f.activate(f.candidate);
  const original=await readPointer(f);
  assert.equal((await rebind(f)).pointerChanged,true);
  const previous=await readPointer(f);
  assert.ok(previous.activatedAtUnixMs>original.activatedAtUnixMs);
  const mock=t.mock.method(Date,"now",()=>original.activatedAtUnixMs);
  try{
    const fresh={...f.request,transitionId:randomUUID()};
    assert.equal((await rebind(f,"candidate",async()=>true,fresh)).pointerChanged,true);
  }finally{mock.mock.restore();}
  const newer=await readPointer(f);
  assert.ok(newer.activatedAtUnixMs>previous.activatedAtUnixMs);
  await assert.rejects(rebind(f),{code:"guest_transition_rebind_conflict"});
  assert.deepEqual(await readPointer(f),newer);
});

async function reconciliationFixture(t,{captureRoster=true,forwardFence=false,runtimeLayout=false}={}){
  const f=await fixture(t);
  await f.activate(f.candidate);
  const prior=f.previous.descriptor,candidate=f.candidate.descriptor;
  const hostRoot=path.join(f.root,"host-managed");
  const published=path.join(hostRoot,f.request.projectUuid,"metadata","published.json");
  const hostPointer={schemaVersion:1,projectUuid:prior.projectUuid,
    baselineRevision:candidate.baselineRevision,manifestHash:candidate.manifestHash,
    descriptorHash:candidate.descriptorHash,ownerKeyId:candidate.ownerKeyId,approvedAtUnixMs:Date.now()};
  await writeFile(published,JSON.stringify(hostPointer));
  const sqlitePath=runtimeLayout?path.join(hostRoot,".teamforge","sessions.sqlite"):path.join(f.root,"reconciliation.sqlite");
  if(runtimeLayout) await mkdir(path.dirname(sqlitePath),{recursive:true});
  const store=openDurableSessionStore({filePath:sqlitePath});
  f.ownHandle(store);
  const scope={projectId:prior.projectId,projectUuid:prior.projectUuid,sessionId:"reconciliation-session"};
  const session=createSessionState();session.revision=1;
  const original={version:1,lineageId:randomUUID(),project:prior,
    publication:{publishedByUserId:"host",publishedByConnectionId:"connection",publishedAtUnixMs:1000},
    realtime:captureRealtimeCheckpoint(session),components:null};
  const epoch=randomUUID();
  const saved=store.commit({scope,epoch,baseRevision:0,revision:1,checkpoint:original,operation:null});
  const next=structuredClone(original);
  next.project=candidate;next.publication.publishedAtUnixMs=2000;
  const a=generateIdentity("Guest A"),b=generateIdentity("Guest B");
  const participants=[{participantId:"guest-a",keyId:a.keyId,publicKey:a.publicKey},
    {participantId:"guest-b",keyId:b.keyId,publicKey:b.publicKey}];
  const migration={projectId:scope.projectId,projectUuid:scope.projectUuid,
    previousDescriptorHash:prior.descriptorHash,candidateDescriptorHash:candidate.descriptorHash,
    sessions:[{scope,previousEpoch:epoch,nextEpoch:randomUUID(),revision:1,expectedChecksum:saved.checksum,checkpoint:next}]};
  let fence;
  if(forwardFence){
    fence={schemaVersion:1,kind:"host_baseline_forward",projectId:prior.projectId,projectUuid:prior.projectUuid,
      transitionId:randomUUID(),previousDescriptorHash:prior.descriptorHash,candidateDescriptorHash:candidate.descriptorHash,
      planHash:"1".repeat(64),priorCursorHash:priorCursorBinding(migration.sessions.map(s=>({sessionId:s.scope.sessionId,previousEpoch:s.previousEpoch,revision:s.revision,previousChecksum:s.expectedChecksum}))),before:{...hostPointer,baselineRevision:prior.baselineRevision,
        manifestHash:prior.manifestHash,descriptorHash:prior.descriptorHash,approvedAtUnixMs:hostPointer.approvedAtUnixMs-1},
      target:hostPointer};
    await writeFile(path.join(path.dirname(published),"host-transition-recovery.json"),JSON.stringify(fence));
  }
  store.transitionProjectCheckpoints({...migration,...(captureRoster?{guestParticipants:participants}:{}),
    ...(fence?{hostForwardFence:fence}:{})});
  const journal=store.listProjectTransitionJournals()[0];
  const request={...f.request,transitionId:journal.transitionId};
  const managedRoot=path.join(f.root,"guest-two"),stateRoot=path.join(f.root,"guest-two-state");
  await prepareGuestDestination({destinationRoot:managedRoot});
  const state=await prepareGuestStateRoot({stateRoot,destinationRoot:managedRoot});
  await new ProjectPeerEngine({managedRoot}).ensureProject({projectId:prior.projectId,projectUuid:prior.projectUuid});
  const metadata=path.join(managedRoot,prior.projectUuid,"metadata");
  const chunks=new ChunkStore(path.join(metadata,"chunks"));
  const guestTwo=new ManagedProjectStore({managedRoot,projectUuid:prior.projectUuid,chunkStore:chunks});
  for(const pub of [f.previous,f.candidate]){
    await writePublicationMetadata(path.join(metadata,"manifests",pub.manifest.manifestHash+".json"),pub.manifest);
    await writePublicationMetadata(path.join(metadata,"descriptors",pub.descriptor.descriptorHash+".json"),
      pub.descriptor,{maximumBytes:STORED_DESCRIPTOR_MAX_BYTES});
    for(const file of pub.manifest.files)for(const chunk of file.chunks)
      await chunks.put(await pub.store.read(chunk.hash,chunk.size),chunk.hash);
    await guestTwo.activate({...pub,trustApproval:async()=>true});
  }
  await writeGuestTrustPin(state.guestRoot,{projectUuid:prior.projectUuid,
    ownerKeyId:prior.ownerKeyId,publisherKeyId:prior.publisherKeyId});
  const options={store,managedRoot:hostRoot,request,participants,ownerIdentity:f.previous.ownerIdentity};
  const receipt=(round,which="a")=>signGuestReconciliationReceipt({challenge:round.challenge,
    request:which==="a"?request:{...request,managedRoot,stateRoot},
    participantId:which==="a"?"guest-a":"guest-b",identity:which==="a"?a:b});
  return {f,store,request,options,receipt,a,b,guestTwo,published,hostPointer,original,scope,sqlitePath,migration,guestTwoRequest:{...request,managedRoot,stateRoot}};
}

test("two independent Guest roots sign actual selected Active observations; all enrolled receipts do not resolve the journal",async t=>{
  const f=await reconciliationFixture(t);
  const round=await beginOfflineGuestReconciliation(f.options);
  const a=await f.receipt(round),b=await f.receipt(round,"b");
  const pending=await round.inspectReceipts([a]);
  assert.equal(pending.status,"guest_receipts_pending");
  assert.deepEqual(pending.missingParticipants,["guest-b"]);
  assert.equal(pending.editorResumePermitted,false);
  const complete=await round.inspectReceipts([b,a]);
  assert.equal(complete.status,"all_enrolled_guests_reported");
  assert.equal(complete.confirmedCount,2);
  assert.equal(complete.expectedCount,2);
  assert.equal(complete.rosterCompletenessVerified,false);
  assert.equal(complete.journalResolutionPermitted,false);
  assert.equal(complete.unsavedEditorStateVerified,false);
  assert.equal(complete.editorResumePermitted,false);
  assert.equal(f.store.listProjectTransitionJournals().length,1);
  assert.equal(f.store.listProjectTransitionJournals()[0].stage,"sqlite_committed");
  assert.equal(f.store.load(f.scope).checkpoint.project.descriptorHash,f.request.candidateDescriptorHash);
  assert.equal(JSON.parse(await readFile(f.published,"utf8")).descriptorHash,f.request.candidateDescriptorHash);
  // Transport retries of the exact bundle in the same fresh round are read-only.
  assert.deepEqual(await round.inspectReceipts([a,b]),complete);
});

test("roster duplication, owner key reuse, missing roster, and wrong signing owner refuse a reconciliation round",async t=>{
  const f=await reconciliationFixture(t),opts=f.options;
  for(const participants of [[],[opts.participants[0],opts.participants[0]],
    [opts.participants[0],{...opts.participants[0],participantId:"different"}],
    [{participantId:"owner",keyId:opts.ownerIdentity.keyId,publicKey:opts.ownerIdentity.publicKey}]]){
    await assert.rejects(beginOfflineGuestReconciliation({...opts,participants}));
  }
  await assert.rejects(beginOfflineGuestReconciliation({...opts,ownerIdentity:generateIdentity()}));
});

test("receipt forgery, duplication, alternate roster, wrong identity and cross-round replay are refused",async t=>{
  const f=await reconciliationFixture(t),round=await beginOfflineGuestReconciliation(f.options);
  const a=await f.receipt(round),b=await f.receipt(round,"b");
  for(const receipts of [[a,a],[a,{...b,signature:a.signature}],
    [{...a,participantId:"guest-b"}],[{...a,activeDescriptorHash:f.request.previousDescriptorHash}],
    [{...a,savedManifestMatches:false}],[{...a,keyId:f.b.keyId}]]){
    await assert.rejects(round.inspectReceipts(receipts));
  }
  const next=await beginOfflineGuestReconciliation(f.options);
  await assert.rejects(next.inspectReceipts([a,b]));
  const forged=structuredClone(round.challenge);
  forged.body.participants.pop();
  await assert.rejects(f.receipt({challenge:forged}));
  await assert.rejects(signGuestReconciliationReceipt({challenge:round.challenge,request:f.request,
    participantId:"guest-a",identity:f.b}));
  // Even an Owner-signed alternate roster is not the one that this round issued.
  const alt=createGuestReconciliationChallenge({context:round.challenge.body,
    participants:[f.options.participants[0]],ownerIdentity:f.options.ownerIdentity});
  await assert.rejects(round.inspectReceipts([await f.receipt({challenge:alt})]));
});

test("dirty or wrong-version Guest refuses to sign; expired or not-yet-issued challenge refuses verification",async t=>{
  const f=await reconciliationFixture(t),round=await beginOfflineGuestReconciliation(f.options);
  const a=await f.receipt(round);
  const active=await f.f.managed.validatedCurrent();
  const file=path.join(active.activePath,"Assets","Test.txt");
  await writeFile(file,"local edit");
  await assert.rejects(f.receipt(round));
  assert.equal(await readFile(file,"utf8"),"local edit");
  await writeFile(file,"candidate asset\n");
  await rebind(f.f,"previous",async()=>true,f.request);
  await assert.rejects(f.receipt(round));
  const {issuedAtUnixMs,expiresAtUnixMs,ownerKeyId}=round.challenge.body;
  for(const nowUnixMs of [issuedAtUnixMs-1,expiresAtUnixMs+1]){
    assert.throws(()=>verifyGuestReconciliationReceipts({challenge:round.challenge,
      trustedOwnerKeyId:ownerKeyId,receipts:[a],nowUnixMs}));
  }
});

test("a Host pointer change or real SQLite rollback invalidates the entire previously issued round",async t=>{
  const f=await reconciliationFixture(t);
  const round=await beginOfflineGuestReconciliation(f.options);
  const a=await f.receipt(round),b=await f.receipt(round,"b");
  await writeFile(f.published,JSON.stringify({...f.hostPointer,approvedAtUnixMs:f.hostPointer.approvedAtUnixMs+1}));
  await assert.rejects(round.inspectReceipts([a,b]),{code:"guest_reconciliation_host_conflict"});
  await writeFile(f.published,JSON.stringify(f.hostPointer));
  await assert.rejects(round.inspectReceipts([a,b]),{code:"guest_reconciliation_host_conflict"});
  const beforeRollback=await beginOfflineGuestReconciliation(f.options);
  const beforeReceipt=await f.receipt(beforeRollback);
  const result=await rollbackOfflineHostTransition({store:f.store,managedRoot:f.options.managedRoot,request:f.request});
  assert.equal(result.status,"host_sqlite_rolled_back");
  await assert.rejects(round.inspectReceipts([a,b]),{code:"guest_reconciliation_host_conflict"});
  await assert.rejects(beforeRollback.inspectReceipts([beforeReceipt]),{code:"guest_reconciliation_host_conflict"});
  const recovery=await beginOfflineGuestReconciliation(f.options);
  assert.equal(recovery.challenge.body.targetDescriptorHash,f.request.previousDescriptorHash);
  assert.equal(recovery.challenge.body.sqliteStage,"sqlite_rolled_back");
  await assert.rejects(f.receipt(recovery));
  await rebind(f.f,"previous",async()=>true,f.request);
  const restored=await f.receipt(recovery);
  assert.equal((await recovery.inspectReceipts([restored])).confirmedCount,1);
  assert.equal(f.store.listProjectTransitionJournals().length,1);
});

test("an expired or explicitly revoked reconciliation round cannot be resurrected by clock rollback",async t=>{
  const f=await reconciliationFixture(t);
  const round=await beginOfflineGuestReconciliation(f.options),a=await f.receipt(round);
  const mock=t.mock.method(Date,"now",()=>round.challenge.body.expiresAtUnixMs+1);
  try {await assert.rejects(round.inspectReceipts([a]),{code:"guest_reconciliation_host_conflict"});}
  finally {mock.mock.restore();}
  await assert.rejects(round.inspectReceipts([a]),{code:"guest_reconciliation_host_conflict"});
  const fresh=await beginOfflineGuestReconciliation(f.options),b=await f.receipt(fresh);
  fresh.revoke();
  await assert.rejects(fresh.inspectReceipts([b]),{code:"guest_reconciliation_host_conflict"});
});

test("captured roster cannot be shrunk or replaced; complete signed evidence survives SQLite reopen and idempotent retry",async t=>{
  const f=await reconciliationFixture(t);
  const initial=f.store.listProjectTransitionJournals()[0];
  assert.deepEqual(initial.guestRoster.participants,f.options.participants);
  assert.equal(initial.guestReconciliationEvidence,undefined);
  await assert.rejects(beginOfflineGuestReconciliation({...f.options,participants:[f.options.participants[0]]}));
  const round=await beginOfflineGuestReconciliation({...f.options,participants:undefined});
  const a=await f.receipt(round),b=await f.receipt(round,"b");
  assert.equal((await round.recordReceipts([a])).status,"guest_receipts_pending");
  assert.deepEqual(f.store.listProjectTransitionJournals()[0],initial);
  const result=await round.recordReceipts([b,a]);
  assert.equal(result.status,"guest_evidence_recorded");
  assert.equal(result.replayed,false);
  assert.equal(result.editorResumePermitted,false);
  assert.equal(result.journalResolutionPermitted,false);
  const repeated=await round.recordReceipts([a,b]);
  assert.equal(repeated.replayed,true);
  const journal=f.store.listProjectTransitionJournals()[0];
  const bundle=journal.guestReconciliationEvidence.sqlite_committed;
  assert.deepEqual(bundle.challenge,round.challenge);
  assert.deepEqual(bundle.receipts,[a,b]);
  assert.equal((await round.inspectReceipts([a,b])).status,"all_enrolled_guests_reported");
  f.store.close();
  const reopened=openDurableSessionStore({filePath:f.sqlitePath});
  f.f.ownHandle(reopened);
  assert.deepEqual(reopened.listProjectTransitionJournals()[0],journal);
  assert.equal(reopened.load(f.scope).checkpoint.project.descriptorHash,f.request.candidateDescriptorHash);
  assert.equal(reopened.recordGuestReconciliationEvidence({projectId:f.request.projectId,
    transitionId:f.request.transitionId,stage:"sqlite_committed",expectedJournalHash:round.challenge.body.journalHash,
    evidence:bundle}).replayed,true);
  // Never convert the historical proof into permission to rotate/accept edits.
  assert.throws(()=>reopened.rotateRecoveredEpochs({sessions:[{scope:f.scope,previousEpoch:journal.sessions[0].nextEpoch,
    nextEpoch:randomUUID(),revision:journal.sessions[0].revision,expectedChecksum:journal.sessions[0].nextChecksum}]}),{code:"TRANSITION_RECOVERY_REQUIRED"});
});

test("legacy journal without captured roster may inspect but cannot persist claimed completion",async t=>{
  const f=await reconciliationFixture(t,{captureRoster:false});
  const round=await beginOfflineGuestReconciliation(f.options);
  const a=await f.receipt(round),b=await f.receipt(round,"b");
  assert.equal((await round.inspectReceipts([a,b])).status,"all_enrolled_guests_reported");
  await assert.rejects(round.recordReceipts([a,b]),{code:"guest_reconciliation_host_conflict"});
  assert.equal(f.store.listProjectTransitionJournals()[0].guestRoster,undefined);
  assert.equal(f.store.listProjectTransitionJournals()[0].guestReconciliationEvidence,undefined);
});

test("invalid signatures, incomplete bundles, wrong journal hash and wrong stage cannot mutate SQLite evidence",async t=>{
  const f=await reconciliationFixture(t),round=await beginOfflineGuestReconciliation(f.options);
  const a=await f.receipt(round),b=await f.receipt(round,"b");
  const before=f.store.listProjectTransitionJournals();
  const valid={projectId:f.request.projectId,transitionId:f.request.transitionId,
    stage:"sqlite_committed",expectedJournalHash:round.challenge.body.journalHash,
    evidence:{verifiedAtUnixMs:Date.now(),challenge:round.challenge,receipts:[a,b]}};
  for(const input of [{...valid,stage:"sqlite_rolled_back"},
    {...valid,expectedJournalHash:"f".repeat(64)},
    {...valid,evidence:{...valid.evidence,receipts:[a]}},
    {...valid,evidence:{...valid.evidence,receipts:[a,{...b,signature:a.signature}]}},
    {...valid,evidence:{...valid.evidence,verifiedAtUnixMs:round.challenge.body.expiresAtUnixMs+1}}]){
    assert.throws(()=>f.store.recordGuestReconciliationEvidence(input));
    assert.deepEqual(f.store.listProjectTransitionJournals(),before);
  }
});

test("rollback retains historical candidate evidence and requires a fresh full previous-version bundle",async t=>{
  const f=await reconciliationFixture(t),round=await beginOfflineGuestReconciliation(f.options);
  const a=await f.receipt(round),b=await f.receipt(round,"b");
  await round.recordReceipts([a,b]);
  const oldBundle=f.store.listProjectTransitionJournals()[0].guestReconciliationEvidence.sqlite_committed;
  await rollbackOfflineHostTransition({store:f.store,managedRoot:f.options.managedRoot,request:f.request});
  const rolled=f.store.listProjectTransitionJournals()[0];
  assert.equal(rolled.stage,"sqlite_rolled_back");
  assert.deepEqual(rolled.guestReconciliationEvidence.sqlite_committed,oldBundle);
  assert.equal(rolled.guestReconciliationEvidence.sqlite_rolled_back,undefined);
  await assert.rejects(round.recordReceipts([a,b]));
  const recovery=await beginOfflineGuestReconciliation({...f.options,participants:undefined});
  await rebind(f.f,"previous",async()=>true,f.request);
  await rebindOfflineGuestTransition({request:f.guestTwoRequest,targetSide:"previous",approve:async()=>true});
  const ra=await f.receipt(recovery),rb=await f.receipt(recovery,"b");
  await assert.rejects(recovery.recordReceipts([a,b]));
  assert.equal((await recovery.recordReceipts([ra])).status,"guest_receipts_pending");
  assert.equal((await recovery.recordReceipts([ra,rb])).status,"guest_evidence_recorded");
  const final=f.store.listProjectTransitionJournals()[0];
  assert.deepEqual(final.guestReconciliationEvidence.sqlite_committed,oldBundle);
  assert.equal(final.guestReconciliationEvidence.sqlite_rolled_back.challenge.body.targetDescriptorHash,f.request.previousDescriptorHash);
  assert.deepEqual(f.store.load(f.scope).checkpoint,f.original);
  f.store.close();
  const reopened=openDurableSessionStore({filePath:f.sqlitePath});
  f.f.ownHandle(reopened);
  assert.deepEqual(reopened.listProjectTransitionJournals()[0],final);
});

test("roster validation fails atomically before any checkpoint repin or journal is persisted",async t=>{
  const f=await reconciliationFixture(t,{captureRoster:false});
  const db=openDurableSessionStore({filePath:path.join(f.f.root,"roster-invalid.sqlite")});
  f.f.ownHandle(db);
  const old=f.original;
  const epoch=randomUUID();
  const saved=db.commit({scope:f.scope,epoch,baseRevision:0,revision:1,checkpoint:old,operation:null});
  const migration={...f.migration,sessions:[{...f.migration.sessions[0],previousEpoch:epoch,
    nextEpoch:randomUUID(),expectedChecksum:saved.checksum}]};
  const expected=db.load(f.scope);
  for(const guestParticipants of [[],[f.options.participants[0],f.options.participants[0]],
    [{participantId:"owner",keyId:f.options.ownerIdentity.keyId,publicKey:f.options.ownerIdentity.publicKey}]]){
    assert.throws(()=>db.transitionProjectCheckpoints({...migration,guestParticipants}),{code:"INVALID_INPUT"});
    assert.deepEqual(db.load(f.scope),expected);
    assert.deepEqual(db.listProjectTransitionJournals(),[]);
  }
  db.transitionProjectCheckpoints({...migration,guestParticipants:f.options.participants});
  assert.deepEqual(db.listProjectTransitionJournals()[0].guestRoster.participants,f.options.participants);
});

test("SQLite evidence commit survives actual process death before and after COMMIT without opening the edit fence",async t=>{
  if(process.platform!=="linux") return t.skip("Linux SIGKILL test; Windows native test separate");
  for(const phase of ["before_commit","after_commit"]) await t.test(phase,async t=>{
    const f=await reconciliationFixture(t),round=await beginOfflineGuestReconciliation(f.options);
    const a=await f.receipt(round),b=await f.receipt(round,"b");
    const before=f.store.listProjectTransitionJournals()[0];
    const input={projectId:f.request.projectId,transitionId:f.request.transitionId,
      stage:"sqlite_committed",expectedJournalHash:round.challenge.body.journalHash,
      evidence:{verifiedAtUnixMs:Date.now(),challenge:round.challenge,receipts:[a,b]}};
    f.store.close();
    const source=`
      import {DatabaseSync} from "node:sqlite";
      import {writeSync} from "node:fs";
      const {openDurableSessionStore}=await import(${JSON.stringify(new URL("../../server/src/durable-session-store.mjs",import.meta.url).href)});
      const [filePath,phase,input]=JSON.parse(process.argv[1]);
      const store=openDurableSessionStore({filePath});
      const original=DatabaseSync.prototype.exec;
      DatabaseSync.prototype.exec=function(sql){
        if(sql!=="COMMIT;") return original.call(this,sql);
        if(phase==="after_commit") original.call(this,sql);
        writeSync(1,"commit-boundary:"+phase);
        process.kill(process.pid,"SIGKILL");
      };
      store.recordGuestReconciliationEvidence(input);
      process.exit(3);
    `;
    const killed=spawnSync(process.execPath,["--input-type=module","-e",source,
      JSON.stringify([f.sqlitePath,phase,input])],{encoding:"utf8",timeout:15000});
    assert.equal(killed.signal,"SIGKILL",killed.stderr);
    assert.equal(killed.stdout.trim(),"commit-boundary:"+phase);
    const reopened=openDurableSessionStore({filePath:f.sqlitePath});
    f.f.ownHandle(reopened);
    const journal=reopened.listProjectTransitionJournals()[0];
    if(phase==="before_commit") assert.deepEqual(journal,before);
    else assert.deepEqual(journal.guestReconciliationEvidence.sqlite_committed,input.evidence);
    const recovered=reopened.recordGuestReconciliationEvidence(input);
    assert.equal(recovered.replayed,phase==="after_commit");
    assert.equal(recovered.editorResumePermitted,false);
    assert.equal(reopened.listProjectTransitionJournals().length,1);
    assert.equal(reopened.load(f.scope).checkpoint.project.descriptorHash,f.request.candidateDescriptorHash);
  });
});

test("expired evidence cannot be newly recorded with a backdated timestamp; a committed bundle stays historical",async t=>{
  const f=await reconciliationFixture(t),round=await beginOfflineGuestReconciliation(f.options);
  const a=await f.receipt(round),b=await f.receipt(round,"b");
  const input={projectId:f.request.projectId,transitionId:f.request.transitionId,
    stage:"sqlite_committed",expectedJournalHash:round.challenge.body.journalHash,
    evidence:{verifiedAtUnixMs:Date.now(),challenge:round.challenge,receipts:[a,b]}};
  let clock=t.mock.method(Date,"now",()=>round.challenge.body.expiresAtUnixMs+1);
  try{
    assert.throws(()=>f.store.recordGuestReconciliationEvidence(input),{code:"TRANSITION_CONFLICT"});
    assert.equal(f.store.listProjectTransitionJournals()[0].guestReconciliationEvidence,undefined);
  }finally{clock.mock.restore();}
  assert.equal(f.store.recordGuestReconciliationEvidence(input).replayed,false);
  clock=t.mock.method(Date,"now",()=>round.challenge.body.expiresAtUnixMs+1);
  try{
    const old=f.store.recordGuestReconciliationEvidence(input);
    assert.equal(old.replayed,true);
    assert.equal(old.editorResumePermitted,false);
  }finally{clock.mock.restore();}
});

test("reopening rejects altered Guest signature even when the ordinary journal checksum was recomputed",async t=>{
  const f=await reconciliationFixture(t),round=await beginOfflineGuestReconciliation(f.options);
  const a=await f.receipt(round),b=await f.receipt(round,"b");
  await round.recordReceipts([a,b]);
  f.store.close();
  const db=new DatabaseSync(f.sqlitePath);
  const row=db.prepare("SELECT project_id,project_uuid,journal_json FROM project_transition_journal").get();
  const journal=JSON.parse(row.journal_json);
  journal.guestReconciliationEvidence.sqlite_committed.receipts[0].signature=b.signature;
  const json=JSON.stringify(journal);
  const checksum=createHash("sha256").update("teamforge-durable-transition-journal-v1\n")
    .update(JSON.stringify({projectId:row.project_id,projectUuid:row.project_uuid})).update("\n").update(json).digest("hex");
  db.prepare("UPDATE project_transition_journal SET journal_json=?,checksum=?").run(json,checksum);
  db.close();
  assert.throws(()=>openDurableSessionStore({filePath:f.sqlitePath}),{code:"INTEGRITY_ERROR"});
  const read=new DatabaseSync(f.sqlitePath,{readOnly:true});
  assert.equal(read.prepare("SELECT journal_json FROM project_transition_journal").get().journal_json,json);
  read.close();
});

test("offline candidate finalization archives exact generations, removes pending fence atomically and restores Coordinator only on the selected Host version",async t=>{
  const f=await reconciliationFixture(t),round=await beginOfflineGuestReconciliation(f.options);
  const a=await f.receipt(round),b=await f.receipt(round,"b");
  const before=f.store.listProjectTransitionJournals()[0];
  const selected=f.store.load(f.scope);
  const prior=f.store.readProjectTransitionBackup({projectId:f.scope.projectId,sessionId:f.scope.sessionId});
  assert.equal((await round.finalizeCandidate([a],{approve:async()=>assert.fail("missing Guest")})).status,"guest_receipts_pending");
  assert.equal((await round.finalizeCandidate([a,b],{approve:async()=>false})).status,"offline_finalization_declined");
  assert.deepEqual(f.store.listProjectTransitionJournals()[0],before);
  const result=await round.finalizeCandidate([a,b],{approve:async summary=>{
    assert.deepEqual(summary.participantIds,["guest-a","guest-b"]);
    assert.equal(summary.requiresCompleteRosterAttestation,true);
    assert.equal(summary.requiresAllWritersStoppedAttestation,true);
    return true;
  }});
  assert.equal(result.status,"offline_transition_finalized");
  assert.equal(result.editorResumePermitted,false);
  assert.deepEqual(f.store.listProjectTransitionJournals(),[]);
  assert.equal(f.store.listFinalizedProjectTransitions().length,1);
  const archive=f.store.readFinalizedProjectTransition(f.request.transitionId);
  assert.deepEqual(archive.journal,before);
  assert.deepEqual(f.store.load(f.scope),selected);
  assert.equal(f.store.finalizeProjectTransition({projectId:f.request.projectId,
    transitionId:f.request.transitionId,finalization:archive.finalization}).replayed,true);
  f.store.close();
  const db=new DatabaseSync(f.sqlitePath,{readOnly:true});
  const rows=db.prepare("SELECT role,checkpoint_json,checksum FROM finalized_transition_checkpoints ORDER BY role").all();
  db.close();
  assert.equal(rows.length,2);
  assert.equal(rows[0].role,"previous");assert.deepEqual(JSON.parse(rows[0].checkpoint_json),prior.checkpoint);
  assert.equal(rows[0].checksum,prior.checksum);
  assert.equal(rows[1].role,"selected");assert.deepEqual(JSON.parse(rows[1].checkpoint_json),selected.checkpoint);
  assert.equal(rows[1].checksum,selected.checksum);
  const authority=createSessionAuthority(configFromEnv({})),coordinator={projects:new Map()};
  const runtime=new DurableSessionRuntime({filePath:f.sqlitePath,managedRoot:f.options.managedRoot,
    authority,coordinator,components:null});
  f.f.ownHandle(runtime);
  await writeFile(f.published,JSON.stringify({...f.hostPointer,descriptorHash:f.request.previousDescriptorHash}));
  await assert.rejects(runtime.restore(),/Finalized Project differs/);
  assert.equal(authority.sessions.size,0);
  await writeFile(f.published,JSON.stringify(f.hostPointer));
  await runtime.restore();
  assert.equal(runtime.ready,true);
  const session=authority.sessions.get(makeSessionKey(f.scope.projectId,f.scope.sessionId));
  assert.equal(session.revision,selected.revision);
  assert.notEqual(session.durableEpoch,selected.epoch);
  assert.equal(session.durableLineageId,selected.checkpoint.lineageId);
  assert.equal(coordinator.projects.get(f.scope.projectId).baseline.descriptorHash,f.request.candidateDescriptorHash);
  assert.deepEqual(runtime.store.readFinalizedProjectTransition(f.request.transitionId),archive);
});

test("finalization refuses legacy or rolled back journal, forged owner approval, and changed Host pointer",async t=>{
  const f=await reconciliationFixture(t),round=await beginOfflineGuestReconciliation(f.options);
  const a=await f.receipt(round),b=await f.receipt(round,"b");
  const original=f.store.listProjectTransitionJournals()[0];
  assert.throws(()=>f.store.finalizeProjectTransition({projectId:f.request.projectId,transitionId:f.request.transitionId,
    finalization:{evidence:{challenge:round.challenge,receipts:[a,b],verifiedAtUnixMs:Date.now()},ownerSignature:a.signature}}),
    {code:"INVALID_INPUT"});
  await assert.rejects(round.finalizeCandidate([a,b],{approve:async()=>{
    await writeFile(f.published,JSON.stringify({...f.hostPointer,approvedAtUnixMs:f.hostPointer.approvedAtUnixMs+1}));
    return true;
  }}));
  assert.deepEqual(f.store.listProjectTransitionJournals()[0],original);
  assert.deepEqual(f.store.listFinalizedProjectTransitions(),[]);
  await writeFile(f.published,JSON.stringify(f.hostPointer));
  await rollbackOfflineHostTransition({store:f.store,managedRoot:f.options.managedRoot,request:f.request});
  const recovery=await beginOfflineGuestReconciliation(f.options);
  await assert.rejects(recovery.finalizeCandidate([],{approve:async()=>assert.fail("rollback remains fenced")}));
  assert.equal(f.store.listProjectTransitionJournals()[0].stage,"sqlite_rolled_back");
  assert.deepEqual(f.store.listFinalizedProjectTransitions(),[]);
});

test("candidate finalization survives actual SQLite COMMIT boundary process death without losing either generation",async t=>{
  if(process.platform!=="linux") return t.skip("Linux SIGKILL fixture; native Windows separate");
  for(const phase of ["before_commit","after_commit"]) await t.test(phase,async t=>{
    const f=await reconciliationFixture(t),round=await beginOfflineGuestReconciliation(f.options);
    const a=await f.receipt(round),b=await f.receipt(round,"b");
    const before=f.store.listProjectTransitionJournals()[0],selected=f.store.load(f.scope);
    const finalization=signOfflineFinalization({challenge:round.challenge,receipts:[a,b],
      verifiedAtUnixMs:Date.now()},f.options.ownerIdentity);
    const input={projectId:f.request.projectId,transitionId:f.request.transitionId,finalization};
    f.store.close();
    const source=`
      import {DatabaseSync} from "node:sqlite";
      import {writeSync} from "node:fs";
      const {openDurableSessionStore}=await import(${JSON.stringify(new URL("../../server/src/durable-session-store.mjs",import.meta.url).href)});
      const [filePath,phase,input]=JSON.parse(process.argv[1]);
      const store=openDurableSessionStore({filePath});
      const original=DatabaseSync.prototype.exec;
      DatabaseSync.prototype.exec=function(sql){
        if(sql!=="COMMIT;") return original.call(this,sql);
        if(phase==="after_commit") original.call(this,sql);
        writeSync(1,"finalization-boundary:"+phase);
        process.kill(process.pid,"SIGKILL");
      };
      store.finalizeProjectTransition(input);
      process.exit(3);
    `;
    const killed=spawnSync(process.execPath,["--input-type=module","-e",source,
      JSON.stringify([f.sqlitePath,phase,input])],{encoding:"utf8",timeout:15000});
    assert.equal(killed.signal,"SIGKILL",killed.stderr);
    assert.equal(killed.stdout,"finalization-boundary:"+phase);
    const reopened=openDurableSessionStore({filePath:f.sqlitePath});
    f.f.ownHandle(reopened);
    if(phase==="before_commit"){
      assert.deepEqual(reopened.listProjectTransitionJournals(),[before]);
      assert.deepEqual(reopened.listFinalizedProjectTransitions(),[]);
    }else{
      assert.deepEqual(reopened.listProjectTransitionJournals(),[]);
      assert.equal(reopened.readFinalizedProjectTransition(f.request.transitionId).journal.transitionId,before.transitionId);
    }
    assert.equal(reopened.finalizeProjectTransition(input).replayed,phase==="after_commit");
    assert.deepEqual(reopened.load(f.scope),selected);
    assert.deepEqual(reopened.listProjectTransitionJournals(),[]);
    assert.deepEqual(reopened.readFinalizedProjectTransition(f.request.transitionId).journal,before);
  });
});

test("v2 pending journal upgrades to v3 without changing any checkpoint or evidence",async t=>{
  const f=await reconciliationFixture(t),round=await beginOfflineGuestReconciliation(f.options);
  await round.recordReceipts([await f.receipt(round),await f.receipt(round,"b")]);
  const before=f.store.listProjectTransitionJournals(),selected=f.store.load(f.scope);
  f.store.close();
  const db=new DatabaseSync(f.sqlitePath);
  db.exec("DROP TABLE finalized_transition_checkpoints; DROP TABLE finalized_project_transitions; PRAGMA user_version=2;");
  db.close();
  const bytes=await readFile(f.sqlitePath);
  assert.throws(()=>openDurableSessionStore({filePath:f.sqlitePath,readOnly:true}),{code:"UPGRADE_REQUIRED"});
  assert.deepEqual(await readFile(f.sqlitePath),bytes);
  const reopened=openDurableSessionStore({filePath:f.sqlitePath});
  f.f.ownHandle(reopened);
  assert.deepEqual(reopened.listProjectTransitionJournals(),before);
  assert.deepEqual(reopened.load(f.scope),selected);
  assert.deepEqual(reopened.listFinalizedProjectTransitions(),[]);
});

test("finalized archive refuses missing previous checkpoint on restart even when current candidate remains valid",async t=>{
  const f=await reconciliationFixture(t),round=await beginOfflineGuestReconciliation(f.options);
  await round.finalizeCandidate([await f.receipt(round),await f.receipt(round,"b")],{approve:async()=>true});
  f.store.close();
  const db=new DatabaseSync(f.sqlitePath);
  db.exec("DELETE FROM finalized_transition_checkpoints WHERE role='previous'");
  db.close();
  assert.throws(()=>openDurableSessionStore({filePath:f.sqlitePath}),{code:"INTEGRITY_ERROR"});
});

async function rollbackFixture(t,options){
  const f=await reconciliationFixture(t,options);
  const candidateRound=await beginOfflineGuestReconciliation(f.options);
  await candidateRound.recordReceipts([await f.receipt(candidateRound),await f.receipt(candidateRound,"b")]);
  await rollbackOfflineHostTransition({store:f.store,managedRoot:f.options.managedRoot,request:f.request});
  await rebind(f.f,"previous",async()=>true,f.request);
  await rebindOfflineGuestTransition({request:f.guestTwoRequest,targetSide:"previous",approve:async()=>true});
  const round=await beginOfflineGuestReconciliation(f.options);
  const receipts=[await f.receipt(round),await f.receipt(round,"b")];
  const fencePath=path.join(path.dirname(f.published),"host-transition-recovery.json");
  return {...f,round,receipts,fencePath,fence:JSON.parse(await readFile(fencePath,"utf8"))};
}
test("offline rollback finalization keeps prior evidence and restored checkpoint, releases exact Host fence and permits verified Coordinator restore",async t=>{
  const f=await rollbackFixture(t);
  const before=f.store.listProjectTransitionJournals()[0],selected=f.store.load(f.scope);
  assert.equal((await f.round.finalizeRollback([f.receipts[0]],{approve:async()=>assert.fail("incomplete roster")})).status,"guest_receipts_pending");
  assert.equal((await f.round.finalizeRollback(f.receipts,{approve:async()=>false})).status,"offline_finalization_declined");
  assert.deepEqual(f.store.listProjectTransitionJournals(),[before]);
  const result=await f.round.finalizeRollback(f.receipts,{approve:async()=>true});
  assert.equal(result.status,"offline_transition_finalized");
  assert.equal(result.editorResumePermitted,false);
  await assert.rejects(readFile(f.fencePath),{code:"ENOENT"});
  assert.deepEqual(f.store.listProjectTransitionJournals(),[]);
  const archive=f.store.readFinalizedProjectTransition(f.request.transitionId);
  assert.deepEqual(archive.journal,before);
  assert.deepEqual(archive.finalization.rollbackFence,f.fence);
  assert.deepEqual(f.store.load(f.scope),selected);
  assert.deepEqual(selected.checkpoint,f.original);
  assert.equal((await finishOfflineRollbackRelease({store:f.store,managedRoot:f.options.managedRoot,request:f.request})).replayed,true);
  f.store.close();
  const authority=createSessionAuthority(configFromEnv({})),coordinator={projects:new Map()};
  const runtime=new DurableSessionRuntime({filePath:f.sqlitePath,managedRoot:f.options.managedRoot,authority,coordinator,components:null});
  f.f.ownHandle(runtime);
  await runtime.restore();
  assert.equal(runtime.ready,true);
  assert.equal(coordinator.projects.get(f.scope.projectId).baseline.descriptorHash,f.request.previousDescriptorHash);
  const session=authority.sessions.get(makeSessionKey(f.scope.projectId,f.scope.sessionId));
  assert.equal(session.revision,selected.revision);
  assert.notEqual(session.durableEpoch,selected.epoch);
  assert.deepEqual(runtime.store.readFinalizedProjectTransition(f.request.transitionId),archive);
});

test("rollback finalization rejects missing or mismatched marker and refuses archive signature alteration",async t=>{
  const f=await rollbackFixture(t),before=f.store.listProjectTransitionJournals();
  await rm(f.fencePath);
  await assert.rejects(f.round.finalizeRollback(f.receipts,{approve:async()=>true}));
  await writeFile(f.fencePath,JSON.stringify({...f.fence,transitionId:randomUUID()}));
  await assert.rejects(f.round.finalizeRollback(f.receipts,{approve:async()=>true}));
  assert.deepEqual(f.store.listProjectTransitionJournals(),before);
  await writeFile(f.fencePath,JSON.stringify(f.fence));
  const approval=signOfflineFinalization({challenge:f.round.challenge,receipts:f.receipts,verifiedAtUnixMs:Date.now()},f.options.ownerIdentity,f.fence);
  approval.rollbackFence.recoveredAtUnixMs++;
  assert.throws(()=>f.store.finalizeProjectTransition({projectId:f.request.projectId,transitionId:f.request.transitionId,finalization:approval}),{code:"INVALID_INPUT"});
  assert.deepEqual(f.store.listProjectTransitionJournals(),before);
  assert.deepEqual(f.store.listFinalizedProjectTransitions(),[]);
});

test("interrupted rollback fence release keeps Coordinator fenced, refuses unrelated marker, then retries safely",async t=>{
  const f=await rollbackFixture(t);
  const approval=signOfflineFinalization({challenge:f.round.challenge,receipts:f.receipts,verifiedAtUnixMs:Date.now()},f.options.ownerIdentity,f.fence);
  const request=f.request;
  f.store.finalizeProjectTransition({projectId:request.projectId,transitionId:request.transitionId,finalization:approval});
  f.store.close();
  const authority=createSessionAuthority(configFromEnv({})),coordinator={projects:new Map()};
  const runtime=new DurableSessionRuntime({filePath:f.sqlitePath,managedRoot:f.options.managedRoot,authority,coordinator,components:null});
  f.f.ownHandle(runtime);
  await assert.rejects(runtime.restore(),{code:"host_transition_recovery_required"});
  assert.equal(authority.sessions.size,0);
  const options={store:runtime.store,managedRoot:f.options.managedRoot,request};
  const changed={...f.fence,transitionId:randomUUID()};
  await writeFile(f.fencePath,JSON.stringify(changed));
  await assert.rejects(finishOfflineRollbackRelease(options));
  assert.deepEqual(JSON.parse(await readFile(f.fencePath,"utf8")),changed);
  await writeFile(f.fencePath,JSON.stringify(f.fence));
  assert.equal((await finishOfflineRollbackRelease(options)).replayed,false);
  await runtime.restore();
  assert.equal(runtime.ready,true);
  // A stale archived approval must not clear a newly present marker after
  // the selected epoch has been rotated by actual runtime startup.
  await writeFile(f.fencePath,JSON.stringify(f.fence));
  await assert.rejects(finishOfflineRollbackRelease(options));
  assert.deepEqual(JSON.parse(await readFile(f.fencePath,"utf8")),f.fence);
});

test("actual process death immediately before and after Host recovery marker unlink is retryable from durable rollback archive",async t=>{
  if(process.platform!=="linux") return t.skip("Linux SIGKILL fixture; native Windows separate");
  for(const phase of ["before_unlink","after_unlink"]) await t.test(phase,async t=>{
    const f=await rollbackFixture(t);
    const selected=f.store.load(f.scope);
    const approval=signOfflineFinalization({challenge:f.round.challenge,receipts:f.receipts,
      verifiedAtUnixMs:Date.now()},f.options.ownerIdentity,f.fence);
    f.store.finalizeProjectTransition({projectId:f.request.projectId,transitionId:f.request.transitionId,finalization:approval});
    const archived=f.store.readFinalizedProjectTransition(f.request.transitionId);
    f.store.close();
    const source=`
      import fs from "node:fs";
      import {syncBuiltinESMExports} from "node:module";
      const [filePath,managedRoot,request,fencePath,phase]=JSON.parse(process.argv[1]);
      const unlink=fs.promises.unlink;
      fs.promises.unlink=async (...args)=>{
        if(args[0]!==fencePath) return unlink(...args);
        if(phase==="after_unlink") await unlink(...args);
        fs.writeSync(1,"rollback-release-boundary:"+phase);
        process.kill(process.pid,"SIGKILL");
      };
      syncBuiltinESMExports();
      const {openDurableSessionStore}=await import(${JSON.stringify(new URL("../../server/src/durable-session-store.mjs",import.meta.url).href)});
      const {finishOfflineRollbackRelease}=await import(${JSON.stringify(new URL("../../server/src/project-transition-guest-reconciliation.mjs",import.meta.url).href)});
      const store=openDurableSessionStore({filePath});
      await finishOfflineRollbackRelease({store,managedRoot,request});
      process.exit(3);
    `;
    const killed=spawnSync(process.execPath,["--input-type=module","-e",source,
      JSON.stringify([f.sqlitePath,f.options.managedRoot,f.request,f.fencePath,phase])],
      {encoding:"utf8",timeout:15000});
    assert.equal(killed.signal,"SIGKILL",killed.stderr);
    assert.equal(killed.stdout,"rollback-release-boundary:"+phase);
    const reopened=openDurableSessionStore({filePath:f.sqlitePath});
    f.f.ownHandle(reopened);
    assert.deepEqual(reopened.listProjectTransitionJournals(),[]);
    assert.deepEqual(reopened.readFinalizedProjectTransition(f.request.transitionId),archived);
    assert.deepEqual(reopened.load(f.scope),selected);
    if(phase==="before_unlink") assert.deepEqual(JSON.parse(await readFile(f.fencePath,"utf8")),f.fence);
    else await assert.rejects(readFile(f.fencePath),{code:"ENOENT"});
    const result=await finishOfflineRollbackRelease({store:reopened,managedRoot:f.options.managedRoot,request:f.request});
    assert.equal(result.replayed,phase==="after_unlink");
    assert.equal(result.editorResumePermitted,false);
    await assert.rejects(readFile(f.fencePath),{code:"ENOENT"});
    assert.deepEqual(reopened.load(f.scope),selected);
    assert.deepEqual(reopened.readFinalizedProjectTransition(f.request.transitionId),archived);
  });
});

test("forward Host fence is retained through candidate finalization and released only after durable signed archive",async t=>{
  const f=await reconciliationFixture(t,{forwardFence:true});
  const round=await beginOfflineGuestReconciliation(f.options);
  const receipts=[await f.receipt(round),await f.receipt(round,"b")];
  const journal=f.store.listProjectTransitionJournals()[0];
  const marker=path.join(path.dirname(f.published),"host-transition-recovery.json");
  const engine=new ProjectPeerEngine({managedRoot:f.options.managedRoot});
  // Real public Peer entry points reject before starting a listener or
  // accepting a publish operation. This is not a live Seed shutdown test.
  await assert.rejects(engine.startSeed({publication:f.f.candidate,sessionId:"test",host:"127.0.0.1",port:0}),
    {code:"host_transition_recovery_required"});
  await assert.rejects(engine.validatePublishBase({projectId:f.request.projectId,
    source:{project:f.f.candidate.project},coordinatorBaseline:f.f.previous.descriptor}),
    {code:"host_transition_recovery_required"});
  await writeFile(marker,JSON.stringify({...journal.hostForwardFence,planHash:"2".repeat(64)}));
  await assert.rejects(round.finalizeCandidate(receipts,{approve:async()=>true}));
  assert.deepEqual(f.store.listProjectTransitionJournals(),[journal]);
  await writeFile(marker,JSON.stringify(journal.hostForwardFence));
  assert.equal((await round.finalizeCandidate(receipts,{approve:async()=>true})).status,"offline_transition_finalized");
  await assert.rejects(readFile(marker),{code:"ENOENT"});
  assert.deepEqual(f.store.readFinalizedProjectTransition(f.request.transitionId).journal,journal);
  assert.equal((await finishOfflineCandidateRelease({store:f.store,managedRoot:f.options.managedRoot,request:f.request})).replayed,true);
});

test("candidate release after durable archive refuses unrelated marker and blocks Coordinator restart until exact release",async t=>{
  const f=await reconciliationFixture(t,{forwardFence:true});
  const round=await beginOfflineGuestReconciliation(f.options);
  const receipts=[await f.receipt(round),await f.receipt(round,"b")];
  const journal=f.store.listProjectTransitionJournals()[0];
  const marker=path.join(path.dirname(f.published),"host-transition-recovery.json");
  const finalization=signOfflineFinalization({challenge:round.challenge,receipts,verifiedAtUnixMs:Date.now()},f.options.ownerIdentity);
  f.store.finalizeProjectTransition({projectId:f.request.projectId,transitionId:f.request.transitionId,finalization});
  f.store.close();
  const authority=createSessionAuthority(configFromEnv({})),coordinator={projects:new Map()};
  const runtime=new DurableSessionRuntime({filePath:f.sqlitePath,managedRoot:f.options.managedRoot,authority,coordinator,components:null});
  f.f.ownHandle(runtime);
  await assert.rejects(runtime.restore(),{code:"host_transition_recovery_required"});
  assert.equal(authority.sessions.size,0);
  const opts={store:runtime.store,managedRoot:f.options.managedRoot,request:f.request};
  const wrong={...journal.hostForwardFence,transitionId:randomUUID()};
  await writeFile(marker,JSON.stringify(wrong));
  await assert.rejects(finishOfflineCandidateRelease(opts));
  assert.deepEqual(JSON.parse(await readFile(marker,"utf8")),wrong);
  await writeFile(marker,JSON.stringify(journal.hostForwardFence));
  assert.equal((await finishOfflineCandidateRelease(opts)).replayed,false);
  await runtime.restore();
  assert.equal(runtime.ready,true);
  await writeFile(marker,JSON.stringify(journal.hostForwardFence));
  await assert.rejects(finishOfflineCandidateRelease(opts));
  assert.deepEqual(JSON.parse(await readFile(marker,"utf8")),journal.hostForwardFence);
});

test("forward fence converts atomically to rollback marker and retained intent stays signed in final archive",async t=>{
  const f=await rollbackFixture(t,{forwardFence:true});
  const journal=f.store.listProjectTransitionJournals()[0];
  assert.equal(journal.hostForwardFence.kind,"host_baseline_forward");
  assert.equal(f.fence.kind,"host_baseline_rollback");
  assert.equal(f.fence.transitionId,journal.hostForwardFence.transitionId);
  assert.equal((await f.round.finalizeRollback(f.receipts,{approve:async()=>true})).status,"offline_transition_finalized");
  await assert.rejects(readFile(f.fencePath),{code:"ENOENT"});
  assert.deepEqual(f.store.readFinalizedProjectTransition(f.request.transitionId).journal,journal);
});

test("Launcher bridge provisions and copies only public Guest enrollment, reusing the same private identity after baseline update",async t=>{
  const f=await fixture(t);
  const {managedRoot,stateRoot,projectUuid}=f.request;
  const request={managedRoot,stateRoot,projectUuid,baselineRevision:f.previous.descriptor.baselineRevision,
    manifestHash:f.previous.descriptor.manifestHash};
  async function bridgeRequest(fields){
    const output=new PassThrough();
    let data="";
    output.on("data",chunk=>data+=chunk.toString("utf8"));
    await runGuestBridge({input:Readable.from([JSON.stringify({id:"enroll",type:"prepare_transition_identity",...fields})+"\n"]),output});
    return JSON.parse(data.trim());
  }
  const first=await bridgeRequest(request);
  assert.equal(first.event,"complete",JSON.stringify(first));
  assert.equal(first.result.hostApprovalRequired,true);
  assert.equal(first.result.participantId,first.result.keyId);
  assert.equal(first.result.projectUuid,projectUuid);
  const dir=path.join(f.state.guestRoot,"participants");
  const entries=await readdir(dir);
  assert.deepEqual(entries,[projectUuid+"-"+f.previous.descriptor.ownerKeyId+".json"]);
  const file=path.join(dir,entries[0]),bytes=await readFile(file);
  const identity=await loadIdentity(file);
  assert.equal(first.result.keyId,identity.keyId);
  assert.equal(first.result.publicKey,identity.publicKey);
  assert.notEqual(first.result.keyId,f.previous.descriptor.ownerKeyId);
  assert.equal(JSON.stringify(first).includes(identity.privateKey),false);
  assert.equal(JSON.stringify(first).includes(file),false);
  assert.deepEqual((await bridgeRequest(request)).result,first.result);
  await f.activate(f.candidate);
  assert.equal((await bridgeRequest(request)).event,"error");
  const updated={...request,baselineRevision:f.candidate.descriptor.baselineRevision,
    manifestHash:f.candidate.descriptor.manifestHash};
  assert.deepEqual((await bridgeRequest(updated)).result,first.result);
  assert.deepEqual(await readFile(file),bytes);
  // Corruption must never generate a replacement that silently changes identity.
  await writeFile(file,"damaged key");
  const failed=await bridgeRequest(updated);
  assert.equal(failed.event,"error");
  assert.equal(failed.error.code,"guest_participant_identity_unavailable");
  assert.equal(JSON.stringify(failed).includes(file),false);
  assert.equal(await readFile(file,"utf8"),"damaged key");
});

test("participant key creation requires matching saved Active/trust and separate managed state",async t=>{
  const f=await fixture(t);
  const {managedRoot,stateRoot,projectUuid}=f.request;
  const options={managedRoot,stateRoot,projectUuid,baselineRevision:f.previous.descriptor.baselineRevision,
    manifestHash:f.previous.descriptor.manifestHash};
  const dir=path.join(f.state.guestRoot,"participants");
  await assert.rejects(prepareGuestParticipantIdentity({...options,manifestHash:"f".repeat(64)}));
  await assert.rejects(prepareGuestParticipantIdentity({...options,stateRoot:managedRoot}));
  await assert.rejects(prepareGuestParticipantIdentity({...options,forbiddenRoots:[stateRoot]}));
  await assert.rejects(readdir(dir),{code:"ENOENT"});
  await writeGuestTrustPin(f.state.guestRoot,{projectUuid,ownerKeyId:f.previous.descriptor.ownerKeyId,
    publisherKeyId:"f".repeat(64)});
  await assert.rejects(prepareGuestParticipantIdentity(options));
  await assert.rejects(readdir(dir),{code:"ENOENT"});
});

test("participant directory redirection does not write an identity into an unrelated folder",async t=>{
  if(process.platform==="win32") return t.skip("POSIX symlink fixture; Windows junction validation separate");
  const f=await fixture(t),outside=path.join(f.root,"unrelated");
  await mkdir(outside);
  await symlink(outside,path.join(f.state.guestRoot,"participants"),"dir");
  await assert.rejects(prepareGuestParticipantIdentity({...f.request,baselineRevision:f.previous.descriptor.baselineRevision,
    manifestHash:f.previous.descriptor.manifestHash}));
  assert.deepEqual(await readdir(outside),[]);
});

test("actual Editor worker signs only the exact paused roster challenge using already provisioned local Guest key",async t=>{
  const f=await fixture(t);
  const current=await f.managed.validatedCurrent(),descriptor=current.descriptor;
  const {managedRoot,stateRoot,projectUuid,projectId}=f.request;
  const local={managedRoot,stateRoot,projectUuid,projectId,activePath:current.activePath,
    baselineRevision:descriptor.baselineRevision,manifestHash:descriptor.manifestHash,descriptorHash:descriptor.descriptorHash,
    ownerKeyId:descriptor.ownerKeyId,publisherKeyId:descriptor.publisherKeyId};
  const context={projectId,projectUuid,descriptorHash:descriptor.descriptorHash,pauseId:randomUUID(),
    connectionId:randomUUID(),sessionId:"session",authorityEpoch:randomUUID(),durableSessionId:randomUUID(),
    serverRevision:5,expiresAtUnixMs:Date.now()+30000};
  const cli=fileURLToPath(new URL("../src/guest-participant-proof-cli.mjs",import.meta.url));
  const invoke=input=>spawnSync(process.execPath,[cli],{input:JSON.stringify(input),encoding:"utf8",timeout:10000});
  const dir=path.join(f.state.guestRoot,"participants");
  const arbitrary={type:"project_guest_transition_challenge",protocolVersion:1,pauseId:context.pauseId,
    challengeId:randomUUID(),payload:"arbitrary data",expiresAtUnixMs:context.expiresAtUnixMs};
  assert.equal(invoke({local,context,challenge:arbitrary}).status,1);
  await assert.rejects(readdir(dir),{code:"ENOENT"});
  const enrollment=await prepareGuestParticipantIdentity(local);
  const file=path.join(dir,(await readdir(dir))[0]),original=await readFile(file),identity=await loadIdentity(file);
  const roster=new PausedGuestRoster(),ticket={projectUuid,descriptorHash:descriptor.descriptorHash};
  const editors=[{connectionId:context.connectionId,sessionId:context.sessionId,authorityEpoch:context.authorityEpoch,
    durableSessionId:context.durableSessionId,serverRevision:context.serverRevision}];
  const round={projectId,pauseId:context.pauseId,ticket,editors,expiresAtUnixMs:context.expiresAtUnixMs};
  const issued=roster.issue({...round,enrollments:[{connectionId:context.connectionId,participantId:enrollment.participantId,
    keyId:enrollment.keyId,publicKey:enrollment.publicKey}]});
  const {connectionId,...message}=issued.messages[0];
  const challenge={type:"project_guest_transition_challenge",protocolVersion:1,pauseId:context.pauseId,...message};
  const input={local,context,challenge};
  const success=invoke(input);
  assert.equal(success.status,0,success.stderr);
  const proof=JSON.parse(success.stdout);
  assert.deepEqual(Object.keys(proof).sort(),["challengeId","pauseId","signature"]);
  assert.equal(success.stdout.includes(identity.privateKey),false);
  assert.equal(success.stdout.includes(file),false);
  assert.equal(roster.consume({...round,connectionId,challengeId:proof.challengeId,signature:proof.signature}).confirmedCount,1);
  assert.equal(roster.capture(round).status,"paused_guest_roster_verified");
  for(const changed of [
    {...input,challenge:arbitrary},
    {...input,context:{...context,connectionId:randomUUID()}},
    {...input,context:{...context,serverRevision:6}},
    {...input,context:{...context,expiresAtUnixMs:Date.now()-1}},
    {...input,local:{...local,ownerKeyId:"f".repeat(64)}},
    {...input,local:{...local,activePath:f.root}},
    {...input,challenge:{...challenge,payload:challenge.payload.replace(enrollment.keyId,"f".repeat(64))}},
  ]){
    const rejected=invoke(changed);
    assert.equal(rejected.status,1,rejected.stderr);
    assert.equal(rejected.stdout,"");
    assert.equal(rejected.stderr.includes(file),false);
  }
  assert.deepEqual(await readFile(file),original);
  await f.activate(f.candidate);
  assert.equal(invoke(input).status,1);
  assert.deepEqual(await readFile(file),original);
});

test("Launcher transition inspection uses local roots, returns only scoped observations, and preserves dirty saved work",async t=>{
  const f=await fixture(t),pointer=await readFile(f.managed.currentPath);
  const active=await f.managed.validatedCurrent();
  const asset=path.join(active.activePath,"Assets","Test.txt");
  await writeFile(asset,"preserve local work");
  async function invoke(extra={},forbiddenRoots=[]){
    const output=new PassThrough();
    let text="";
    output.on("data",chunk=>text+=chunk);
    await runGuestBridge({input:Readable.from([JSON.stringify({
      id:"inspect",type:"inspect_transition",...f.request,...extra})+"\n"]),output,forbiddenRoots});
    assert.equal(text.includes(f.root),false);
    return JSON.parse(text);
  }
  const result=await invoke();
  assert.equal(result.event,"complete");
  assert.equal(result.result.status,"guest_saved_manifest_differs");
  assert.equal(result.result.activeSide,"previous");
  assertFenced(result.result);
  assert.equal((await invoke({accessCode:"must-not-echo"})).event,"error");
  assert.equal((await invoke({transitionId:"invalid"})).event,"error");
  assert.equal((await invoke({},[f.request.managedRoot])).result.status,"guest_inspection_unavailable");
  assert.deepEqual(await readFile(f.managed.currentPath),pointer);
  assert.equal(await readFile(asset,"utf8"),"preserve local work");
});

test("Launcher bridge excludes overlapping receives and participant identity operations during read-only transition scan",async t=>{
  const f=await fixture(t);
  const input=new PassThrough(),output=new PassThrough();
  let text="";
  output.on("data",chunk=>text+=chunk);
  const run=runGuestBridge({input,output});
  const send=frame=>input.write(JSON.stringify(frame)+"\n");
  // Commands arrive in one synchronous write; inspection sets its busy flag
  // before awaiting managed-root IO, so later mutations must not start.
  input.write([
    {id:"inspect",type:"inspect_transition",...f.request},
    {id:"receive",type:"start",invite:"{}",managedRoot:f.request.managedRoot,stateRoot:f.request.stateRoot},
    {id:"identity",type:"prepare_transition_identity",managedRoot:f.request.managedRoot,stateRoot:f.request.stateRoot,
      projectUuid:f.request.projectUuid,baselineRevision:1,manifestHash:f.previous.manifest.manifestHash},
    {id:"duplicate",type:"inspect_transition",...f.request},
  ].map(frame=>JSON.stringify(frame)+"\n").join(""));
  input.end();
  await run;
  const frames=text.trim().split("\n").map(line=>JSON.parse(line));
  assert.equal(frames.find(frame=>frame.id==="inspect").result.status,"guest_saved_manifest_matches");
  for(const id of ["receive","identity","duplicate"])
    assert.equal(frames.find(frame=>frame.id===id).error.code,"guest_operation_busy");
});

test("Launcher recovery copy reviews without writes, refuses stale approval and creates only a separate signed copy",async t=>{
  const f=await fixture(t);
  const active=await f.managed.validatedCurrent();
  const pointer=await readFile(f.managed.currentPath);
  const asset=path.join(active.activePath,"Assets","Test.txt");
  const outputParent=path.join(f.root,"copy-output");
  await mkdir(outputParent);
  const fields={...f.request,recoveryParent:outputParent,targetSide:"previous"};
  async function invoke(type,extra={},forbiddenRoots=[]){
    const output=new PassThrough();let text="";
    output.on("data",chunk=>text+=chunk);
    await runGuestBridge({input:Readable.from([JSON.stringify({id:"copy",type,...fields,...extra})+"\n"]),output,forbiddenRoots});
    return JSON.parse(text);
  }
  const first=await invoke("preview_recovery_copy");
  assert.equal(first.event,"complete",JSON.stringify(first));
  assert.equal(first.result.status,"guest_recovery_copy_review");
  assert.equal(first.result.review.originalSavedState,"guest_saved_manifest_matches");
  assert.deepEqual(await readdir(outputParent),[]);
  assert.equal(JSON.stringify(first).includes(f.root),false);
  assert.equal((await invoke("preview_recovery_copy",{},[outputParent])).event,"error");
  await writeFile(asset,"local work to preserve");
  const stale=await invoke("create_recovery_copy",{review:first.result.review});
  assert.equal(stale.result.status,"guest_recovery_copy_review_changed");
  assert.deepEqual(await readdir(outputParent),[]);
  const reviewed=(await invoke("preview_recovery_copy")).result.review;
  assert.equal(reviewed.originalSavedState,"guest_saved_manifest_differs");
  const tampered=await invoke("create_recovery_copy",{review:{...reviewed,editorResumePermitted:true}});
  assert.equal(tampered.result.status,"guest_recovery_copy_review_changed");
  assert.deepEqual(await readdir(outputParent),[]);
  const created=await invoke("create_recovery_copy",{review:reviewed});
  assert.equal(created.result?.status,"guest_recovery_copy_created",JSON.stringify(created));
  assert.deepEqual(created.result.review,reviewed);
  assert.equal(created.result.editorResumePermitted,false);
  assert.equal(path.dirname(created.result.recoveryRoot),outputParent);
  assert.equal(await readFile(asset,"utf8"),"local work to preserve");
  assert.deepEqual(await readFile(f.managed.currentPath),pointer);
  const copy=new ManagedProjectStore({managedRoot:created.result.recoveryRoot,projectUuid:f.request.projectUuid,
    chunkStore:new ChunkStore(path.join(created.result.recoveryRoot,f.request.projectUuid,"metadata","chunks"))});
  const current=await copy.validatedCurrent();
  assert.equal(current.descriptorHash,f.request.previousDescriptorHash);
  assert.equal(await readFile(path.join(current.activePath,"Assets","Test.txt"),"utf8"),"hello teamforge\n");
});

test("Launcher recovery preview excludes concurrent receives and copy commands",async t=>{
  const f=await fixture(t);
  const input=new PassThrough(),output=new PassThrough();let text="";
  output.on("data",chunk=>text+=chunk);
  const run=runGuestBridge({input,output});
  const fields={...f.request,recoveryParent:f.root,targetSide:"previous"};
  input.end([
    {id:"review",type:"preview_recovery_copy",...fields},
    {id:"duplicate",type:"preview_recovery_copy",...fields},
    {id:"receive",type:"start",invite:"{}",managedRoot:f.request.managedRoot,stateRoot:f.request.stateRoot},
    {id:"create",type:"create_recovery_copy",...fields,review:{}},
  ].map(frame=>JSON.stringify(frame)+"\n").join(""));
  await run;
  const frames=text.trim().split("\n").map(line=>JSON.parse(line));
  assert.equal(frames.find(frame=>frame.id==="review").result.status,"guest_recovery_copy_review");
  for(const id of ["duplicate","receive","create"])
    assert.equal(frames.find(frame=>frame.id===id).error.code,"guest_operation_busy");
});

test("offline retained-version review through bridge and CLI never selects a version or creates intent",async t=>{
  const f=await fixture(t),old=await f.managed.validatedCurrent();
  await f.activate(f.candidate);
  const pointer=await readFile(f.managed.currentPath);
  const entries=await readdir(f.managed.metadataRoot);
  const trustPath=path.join(f.state.guestRoot,"trust",f.request.projectUuid+".json");
  const trust=await readFile(trustPath);
  const fields={...f.request,targetSide:"previous"};
  async function invoke(extra={},forbiddenRoots=[]){
    const output=new PassThrough();let text="";
    output.on("data",chunk=>text+=chunk);
    await runGuestBridge({input:Readable.from([JSON.stringify({id:"review",type:"preview_transition_rebind",...fields,...extra})+"\n"]),output,forbiddenRoots});
    assert.equal(text.includes(f.root),false);
    return JSON.parse(text);
  }
  const response=await invoke();
  assert.equal(response.event,"complete",JSON.stringify(response));
  const result=response.result;
  assert.equal(result.status,"guest_transition_rebind_review");
  assert.equal(result.review.targetDescriptorHash,f.request.previousDescriptorHash);
  assert.equal(result.review.fromDescriptorHash,f.request.candidateDescriptorHash);
  assert.equal(result.review.retainedSavedTreesMatch,true);
  assertFenced(result);
  const {managedRoot,stateRoot,projectId,projectUuid,transitionId,previousDescriptorHash,candidateDescriptorHash}=f.request;
  const cli=fileURLToPath(new URL("../src/guest-transition-rebind-preview-cli.mjs",import.meta.url));
  const args=[managedRoot,stateRoot,projectId,projectUuid,transitionId,previousDescriptorHash,candidateDescriptorHash,"previous"];
  const run=()=>spawnSync(process.execPath,[cli,...args],{encoding:"utf8",timeout:15000});
  const cliResult=run();
  assert.equal(cliResult.status,0,cliResult.stderr);
  assert.deepEqual(JSON.parse(cliResult.stdout),result);
  assert.equal((await invoke({approve:true})).event,"error");
  assert.equal((await invoke({},[managedRoot])).event,"error");
  assert.equal((await invoke({},[stateRoot])).event,"error");
  const dirty=path.join(old.activePath,"Assets","Test.txt");
  await writeFile(dirty,"local changes preserved");
  assert.equal((await invoke()).error.code,"guest_transition_saved_work_review_required");
  const refused=run();
  assert.equal(refused.status,1);assert.equal(refused.stdout,"");
  assert.equal(refused.stderr.includes(f.root),false);
  assert.equal(await readFile(dirty,"utf8"),"local changes preserved");
  assert.deepEqual(await readFile(f.managed.currentPath),pointer);
  assert.deepEqual(await readFile(trustPath),trust);
  assert.deepEqual(await readdir(f.managed.metadataRoot),entries);
  await assert.rejects(readFile(intentPath(f)),{code:"ENOENT"});
});

test("retained rebind preview rejects missing materialized version and excludes overlapping bridge commands",async t=>{
  const f=await fixture(t);
  await f.cache(f.candidate);
  const pointer=await readFile(f.managed.currentPath);
  const input=new PassThrough(),output=new PassThrough();let text="";
  output.on("data",chunk=>text+=chunk);
  const run=runGuestBridge({input,output});
  const fields={...f.request,targetSide:"candidate"};
  input.end([
    {id:"review",type:"preview_transition_rebind",...fields},
    {id:"duplicate",type:"preview_transition_rebind",...fields},
    {id:"receive",type:"start",invite:"{}",managedRoot:f.request.managedRoot,stateRoot:f.request.stateRoot},
    {id:"copy",type:"preview_recovery_copy",...fields,recoveryParent:f.root},
  ].map(frame=>JSON.stringify(frame)+"\n").join(""));
  await run;
  const frames=text.trim().split("\n").map(line=>JSON.parse(line));
  assert.equal(frames.find(frame=>frame.id==="review").error.code,"guest_transition_rebind_review_unavailable");
  for(const id of ["duplicate","receive","copy"])
    assert.equal(frames.find(frame=>frame.id===id).error.code,"guest_operation_busy");
  assert.deepEqual(await readFile(f.managed.currentPath),pointer);
  await assert.rejects(readFile(intentPath(f)),{code:"ENOENT"});
});

async function enrolledReconciliationFixture(t){
  const f=await fixture(t);
  await f.activate(f.candidate);
  const current=await f.managed.validatedCurrent();
  const local={...f.request,baselineRevision:current.baselineRevision,manifestHash:current.manifestHash};
  const enrollment=await prepareGuestParticipantIdentity(local);
  const {participantId,keyId,publicKey}=enrollment;
  const hostRoot=path.join(f.root,"host-managed");
  const d=f.candidate.descriptor,prior=f.previous.descriptor;
  const pointer={schemaVersion:1,projectUuid:d.projectUuid,baselineRevision:d.baselineRevision,
    manifestHash:d.manifestHash,descriptorHash:d.descriptorHash,ownerKeyId:d.ownerKeyId,approvedAtUnixMs:Date.now()};
  await writeFile(path.join(hostRoot,d.projectUuid,"metadata","published.json"),JSON.stringify(pointer));
  const sqlitePath=path.join(f.root,"receipt.sqlite");
  const store=openDurableSessionStore({filePath:sqlitePath}); f.ownHandle(store);
  const scope={projectId:d.projectId,projectUuid:d.projectUuid,sessionId:"receipt-session"};
  const epoch=randomUUID(),session=createSessionState();session.revision=1;
  const checkpoint={version:1,lineageId:randomUUID(),project:prior,
    publication:{publishedByUserId:"host",publishedByConnectionId:"connection",publishedAtUnixMs:1000},
    realtime:captureRealtimeCheckpoint(session),components:null};
  const saved=store.commit({scope,epoch,baseRevision:0,revision:1,checkpoint,operation:null});
  const next=structuredClone(checkpoint);next.project=d;next.publication.publishedAtUnixMs=2000;
  store.transitionProjectCheckpoints({projectId:d.projectId,projectUuid:d.projectUuid,
    previousDescriptorHash:prior.descriptorHash,candidateDescriptorHash:d.descriptorHash,
    guestParticipants:[{participantId,keyId,publicKey}],
    sessions:[{scope,previousEpoch:epoch,nextEpoch:randomUUID(),revision:1,expectedChecksum:saved.checksum,checkpoint:next}]});
  const journal=store.listProjectTransitionJournals()[0];
  const request={...f.request,transitionId:journal.transitionId};
  const opts={store,managedRoot:hostRoot,request,ownerIdentity:f.previous.ownerIdentity};
  return {f,store,request,opts,sqlitePath,current,d,prior,participantId,keyId,publicKey,scope};
}

test("enrolled local Guest reviews and signs the actual Host round through the bridge without changing project or key",async t=>{
  const {f,store,request,opts,current,d,participantId,keyId,publicKey}=await enrolledReconciliationFixture(t);
  const round=await beginOfflineGuestReconciliation(opts);
  const fields={managedRoot:request.managedRoot,stateRoot:request.stateRoot,challenge:round.challenge};
  const identityFile=path.join(f.state.guestRoot,"participants",d.projectUuid+"-"+d.ownerKeyId+".json");
  const keyBytes=await readFile(identityFile);
  const key=await loadIdentity(identityFile);
  const before=await readFile(f.managed.currentPath);
  async function invoke(type,extra={},forbiddenRoots=[]){
    const output=new PassThrough();let text="";
    output.on("data",chunk=>text+=chunk);
    await runGuestBridge({input:Readable.from([JSON.stringify({id:"receipt",type,...fields,...extra})+"\n"]),output,forbiddenRoots});
    assert.equal(text.includes(key.privateKey),false);
    assert.equal(text.includes(f.root),false);
    return JSON.parse(text);
  }
  const preview=(await invoke("preview_transition_receipt"));
  assert.equal(preview.result?.status,"guest_transition_receipt_review",JSON.stringify(preview));
  const review=preview.result.review;
  assert.equal(review.participantId,keyId);
  assert.equal(review.targetDescriptorHash,d.descriptorHash);
  assert.equal(review.editorResumePermitted,false);
  assert.equal(Object.hasOwn(review,"signature"),false);
  for(const extra of [{review:{...review,roundHash:"f".repeat(64)}},{review:null},
    {review:{...review,editorResumePermitted:true}}])
    assert.equal((await invoke("sign_transition_receipt",extra)).event,"error");
  const forged=structuredClone(round.challenge);forged.body.targetBaselineRevision++;
  assert.equal((await invoke("preview_transition_receipt",{challenge:forged})).event,"error");
  const expired=createGuestReconciliationChallenge({context:round.challenge.body,
    participants:[{participantId,keyId,publicKey}],ownerIdentity:f.previous.ownerIdentity,
    nowUnixMs:Date.now()-10000,lifetimeMs:10});
  assert.equal((await invoke("preview_transition_receipt",{challenge:expired})).event,"error");
  const unrelated=generateIdentity("Unrelated participant");
  const wrongRoster=createGuestReconciliationChallenge({context:round.challenge.body,
    participants:[{participantId:unrelated.keyId,keyId:unrelated.keyId,publicKey:unrelated.publicKey}],
    ownerIdentity:f.previous.ownerIdentity});
  assert.equal((await invoke("preview_transition_receipt",{challenge:wrongRoster})).event,"error");
  const falseOwner=generateIdentity("Untrusted owner");
  const wrongOwner=createGuestReconciliationChallenge({context:{...round.challenge.body,ownerKeyId:falseOwner.keyId},
    participants:[{participantId,keyId,publicKey}],ownerIdentity:falseOwner});
  assert.equal((await invoke("preview_transition_receipt",{challenge:wrongOwner})).event,"error");
  const alternate=await beginOfflineGuestReconciliation(opts);
  assert.equal((await invoke("sign_transition_receipt",{challenge:alternate.challenge,review})).event,"error");
  assert.equal((await invoke("preview_transition_receipt",{},[request.stateRoot])).event,"error");
  const file=path.join(current.activePath,"Assets","Test.txt");
  await writeFile(file,"local work");
  assert.equal((await invoke("sign_transition_receipt",{review})).event,"error");
  assert.equal(await readFile(file,"utf8"),"local work");
  await writeFile(file,"candidate asset\n");
  const signed=await invoke("sign_transition_receipt",{review});
  assert.equal(signed.result?.status,"guest_transition_receipt_signed",JSON.stringify(signed));
  assert.equal(signed.result.editorResumePermitted,false);
  const receipt=signed.result.receipt;
  assert.equal((await round.inspectReceipts([receipt])).status,"all_enrolled_guests_reported");
  assert.equal((await round.recordReceipts([receipt])).status,"guest_evidence_recorded");
  assert.equal(store.listProjectTransitionJournals().length,1);
  assert.deepEqual(await readFile(f.managed.currentPath),before);
  assert.deepEqual(await readFile(identityFile),keyBytes);
  const input=new PassThrough(),output=new PassThrough();let text="";
  output.on("data",chunk=>text+=chunk);
  const run=runGuestBridge({input,output});
  input.end([
    {id:"review",type:"preview_transition_receipt",...fields},
    {id:"sign",type:"sign_transition_receipt",...fields,review},
    {id:"receive",type:"start",invite:"{}",managedRoot:fields.managedRoot,stateRoot:fields.stateRoot},
  ].map(frame=>JSON.stringify(frame)+"\n").join(""));
  await run;
  const frames=text.trim().split("\n").map(JSON.parse);
  assert.equal(frames.find(x=>x.id==="review").event,"complete");
  for(const id of ["sign","receive"])assert.equal(frames.find(x=>x.id===id).error.code,"guest_operation_busy");
  // Reconciliation evidence has not cleared the journal; even the valid
  // receipt is not sufficient without the Host's explicit final approval.
  const finalized=await round.finalizeCandidate([receipt],{approve:async()=>false});
  assert.equal(finalized.status,"offline_finalization_declined");
  assert.equal(store.listProjectTransitionJournals().length,1);
  // Actual enrolled-key receipt can complete the existing offline Host
  // finalization in disposable storage; the guest still has no resume token.
  const completed=await round.finalizeCandidate([receipt],{approve:async()=>true});
  assert.equal(completed.status,"offline_transition_finalized");
  assert.equal(store.listProjectTransitionJournals().length,0);
  const archive=store.readFinalizedProjectTransition(request.transitionId);
  assert.deepEqual(archive.finalization.evidence.receipts,[receipt]);
  assert.deepEqual(await readFile(f.managed.currentPath),before);
  assert.deepEqual(await readFile(identityFile),keyBytes);
});

async function startOfflineHostCli(t,f,{runtimeCli}={}){
  const cli=runtimeCli??fileURLToPath(new URL("../../server/scripts/reconcile-transition-guests.mjs",import.meta.url));
  const args=runtimeCli?["reconcile",f.options.managedRoot,f.request.transitionId,"--all-writers-stopped"]:
    [f.sqlitePath,f.options.managedRoot,f.request.transitionId,"--all-writers-stopped"];
  const child=spawn(process.execPath,[cli,...args],{stdio:["pipe","pipe","pipe"]});
  let stdout="",stderr="";
  child.stderr.on("data",b=>stderr+=b);
  const done=once(child,"close");
  const issued=new Promise((resolve,reject)=>{
    child.stdout.on("data",b=>{
      stdout+=b;
      if(stdout.includes("\n")){
        try{resolve(JSON.parse(stdout.split("\n")[0]));}catch(e){reject(e);}
      }
    });
    done.then(([code])=>reject(new Error("Host CLI exited before issue: "+code+" "+stderr)),reject);
  });
  t.after(async()=>{if(child.exitCode===null&&child.signalCode===null)child.kill();await done;});
  const first=await issued;
  assert.equal(first.status,"offline_guest_round_issued");
  assert.equal(first.editorResumePermitted,false);
  const finish=async(value)=>{
    child.stdin.end(value===undefined?undefined:JSON.stringify(value));
    const [code,signal]=await done;
    assert.equal(stdout.includes(f.f.root),false);
    assert.equal(stderr.includes(f.f.root),false);
    assert.equal(stdout.includes(f.options.ownerIdentity.privateKey),false);
    assert.equal(stderr.includes(f.options.ownerIdentity.privateKey),false);
    return {code,signal,frames:stdout.trim().split("\n").map(JSON.parse)};
  };
  return {child,done,challenge:first.challenge,finish};
}
const hostConfirmation=(round,receipts)=>({schemaVersion:1,roundId:round.challenge.body.roundId,
  receipts,completeRosterAttested:true,allWritersStoppedAttested:true});

test("offline Host CLI rejects missing confirmation, incomplete roster, replay and concurrent authority", {timeout:30000},async t=>{
  const f=await reconciliationFixture(t,{forwardFence:true});
  const journal=f.store.listProjectTransitionJournals()[0];
  f.store.close();
  const first=await startOfflineHostCli(t,f);
  const a=await f.receipt(first),b=await f.receipt(first,"b");
  assert.throws(()=>openDurableSessionStore({filePath:f.sqlitePath}));
  const declined=await first.finish();
  assert.equal(declined.code,0);
  assert.equal(declined.frames.at(-1).status,"offline_finalization_declined");
  const second=await startOfflineHostCli(t,f);
  const replay=await second.finish(hostConfirmation(second,[a,b]));
  assert.equal(replay.code,1);
  const third=await startOfflineHostCli(t,f);
  const pending=await third.finish(hostConfirmation(third,[await f.receipt(third)]));
  assert.equal(pending.code,1);
  assert.equal(pending.frames.at(-1).status,"guest_receipts_pending");
  const fourth=await startOfflineHostCli(t,f);
  const denied=await fourth.finish({...hostConfirmation(fourth,[await f.receipt(fourth),await f.receipt(fourth,"b")]),allWritersStoppedAttested:false});
  assert.equal(denied.code,1);
  const fifth=await startOfflineHostCli(t,f);
  fifth.child.kill("SIGTERM");
  const [exit,signal]=await fifth.done;
  assert.ok(exit===1||signal==="SIGTERM");
  const reopened=f.f.ownHandle(openDurableSessionStore({filePath:f.sqlitePath}));
  assert.deepEqual(reopened.listProjectTransitionJournals(),[journal]);
  assert.deepEqual(JSON.parse(await readFile(path.join(path.dirname(f.published),"host-transition-recovery.json"),"utf8")),journal.hostForwardFence);
});

for(const side of ["candidate","previous"]){
  test("offline Host CLI finalizes "+side+" with complete receipts and releases exact recovery fence", {timeout:30000},async t=>{
    const f=await reconciliationFixture(t,{forwardFence:true});
    if(side==="previous"){
      await rollbackOfflineHostTransition({store:f.store,managedRoot:f.options.managedRoot,request:f.request});
      await rebind(f.f,"previous",async()=>true,f.request);
      await rebindOfflineGuestTransition({request:f.guestTwoRequest,targetSide:"previous",approve:async()=>true});
    }
    const journal=f.store.listProjectTransitionJournals()[0];
    const expected=f.store.load(f.scope).checkpoint;
    f.store.close();
    const round=await startOfflineHostCli(t,f);
    const receipts=[await f.receipt(round),await f.receipt(round,"b")];
    const completed=await round.finish(hostConfirmation(round,receipts));
    assert.equal(completed.code,0);
    assert.equal(completed.frames.at(-1).status,"offline_transition_finalized");
    assert.equal(completed.frames.at(-1).editorResumePermitted,false);
    const reopened=f.f.ownHandle(openDurableSessionStore({filePath:f.sqlitePath}));
    assert.deepEqual(reopened.listProjectTransitionJournals(),[]);
    assert.deepEqual(reopened.readFinalizedProjectTransition(f.request.transitionId).journal,journal);
    assert.deepEqual(reopened.load(f.scope).checkpoint,expected);
    await assert.rejects(readFile(path.join(path.dirname(f.published),"host-transition-recovery.json")),{code:"ENOENT"});
    reopened.close();
    const runtime=f.f.ownHandle(new DurableSessionRuntime({filePath:f.sqlitePath,managedRoot:f.options.managedRoot,
      authority:createSessionAuthority(configFromEnv({})),coordinator:{projects:new Map()},components:null}));
    await runtime.restore();
    assert.equal(runtime.ready,true);
  });
}

test("actual Host and Guest operator CLIs reconcile a rollback through reviewed selection, signed receipt, archive and restart", {timeout:30000},async t=>{
  const x=await enrolledReconciliationFixture(t),{f,store,request,opts,sqlitePath,d,prior,scope}=x;
  await rollbackOfflineHostTransition({store,managedRoot:opts.managedRoot,request});
  const expected=store.load(scope).checkpoint;
  const journal=store.listProjectTransitionJournals()[0];
  const before=await readFile(f.managed.currentPath);
  const trustPath=path.join(f.state.guestRoot,"trust",d.projectUuid+".json");
  const keyPath=path.join(f.state.guestRoot,"participants",d.projectUuid+"-"+d.ownerKeyId+".json");
  const trust=await readFile(trustPath),key=await readFile(keyPath);
  store.close();
  const host=await startOfflineHostCli(t,{f,request,sqlitePath,options:opts});
  const challengePath=path.join(f.root,"public-round.json");
  await writeFile(challengePath,JSON.stringify(host.challenge));
  const cli=fileURLToPath(new URL("../src/guest-transition-select-cli.mjs",import.meta.url));
  const args=[cli,request.managedRoot,request.stateRoot,challengePath,"--all-writers-stopped"];
  const execute=async (approve,expectReview=true)=>{
    const child=spawn(process.execPath,args,{stdio:["pipe","pipe","pipe"]});
    let stdout="",stderr="",review;
    child.stderr.on("data",b=>stderr+=b);
    const done=once(child,"close");
    t.after(async()=>{if(child.exitCode===null&&child.signalCode===null)child.kill();await done;});
    const responded=new Promise((resolve,reject)=>{
      child.stdout.on("data",b=>{
        stdout+=b;
        if(!review&&stdout.includes("\n")){
          try{
            const first=JSON.parse(stdout.split("\n")[0]);review=first.review;
            if(!review)throw Error("Missing review");
            Promise.resolve().then(()=>approve(review)).then(value=>{
              child.stdin.end(value===undefined?undefined:JSON.stringify(value));resolve();
            },reject);
          }catch(e){reject(e);}
        }
      });
      done.then(()=>resolve(),reject);
    });
    await responded;
    const [code]=await done;
    assert.equal(Boolean(review),expectReview,stderr);
    assert.equal(stdout.includes(f.root),false);
    assert.equal(stderr.includes(f.root),false);
    return {code,review,frames:stdout.trim()?stdout.trim().split("\n").map(JSON.parse):[]};
  };
  const consent=review=>({review,currentHostDecisionAttested:true,allWritersStoppedAttested:true});
  const declined=await execute(()=>undefined);
  assert.equal(declined.code,0);
  assert.equal(declined.frames.at(-1).status,"guest_transition_rebind_declined");
  assert.deepEqual(await readFile(f.managed.currentPath),before);
  const tampered=await execute(review=>consent({...review,roundId:randomUUID()}));
  assert.equal(tampered.code,1);
  assert.deepEqual(await readFile(f.managed.currentPath),before);
  const active=await f.managed.validatedCurrent();
  const asset=path.join(active.activePath,"Assets","Test.txt");
  const dirty=await execute(async review=>{
    await writeFile(asset,"saved during review");
    return consent(review);
  });
  assert.equal(dirty.code,1);
  assert.equal(await readFile(asset,"utf8"),"saved during review");
  assert.deepEqual(await readFile(f.managed.currentPath),before);
  await writeFile(asset,"candidate asset\n");
  const forged=structuredClone(host.challenge);forged.body.targetBaselineRevision++;
  await writeFile(challengePath,JSON.stringify(forged));
  assert.equal((await execute(()=>assert.fail("forged round reached review"),false)).code,1);
  await writeFile(challengePath,JSON.stringify(host.challenge));
  const selected=await execute(consent);
  assert.equal(selected.code,0);
  assert.equal(selected.frames.at(-1).status,"guest_transition_rebound");
  assert.equal(selected.frames.at(-1).targetDescriptorHash,prior.descriptorHash);
  assertFenced(selected.frames.at(-1));
  const exactPointer=await readFile(f.managed.currentPath);
  assert.equal(JSON.parse(exactPointer).descriptorHash,prior.descriptorHash);
  const retry=await execute(consent);
  assert.equal(retry.code,0);
  assert.equal(retry.frames.at(-1).replayed,true);
  assert.deepEqual(await readFile(f.managed.currentPath),exactPointer);
  assert.deepEqual(await readFile(trustPath),trust);
  assert.deepEqual(await readFile(keyPath),key);
  async function bridge(type,extra={}){
    const output=new PassThrough();let text="";
    output.on("data",b=>text+=b);
    await runGuestBridge({input:Readable.from([JSON.stringify({id:"receipt",type,managedRoot:request.managedRoot,
      stateRoot:request.stateRoot,challenge:host.challenge,...extra})+"\n"]),output});
    const frame=JSON.parse(text);assert.equal(frame.event,"complete",text);return frame.result;
  }
  const review=(await bridge("preview_transition_receipt")).review;
  const receipt=(await bridge("sign_transition_receipt",{review})).receipt;
  const finalized=await host.finish(hostConfirmation(host,[receipt]));
  assert.equal(finalized.code,0);
  assert.equal(finalized.frames.at(-1).status,"offline_transition_finalized");
  const reopened=f.ownHandle(openDurableSessionStore({filePath:sqlitePath}));
  assert.deepEqual(reopened.listProjectTransitionJournals(),[]);
  assert.deepEqual(reopened.readFinalizedProjectTransition(request.transitionId).journal,journal);
  assert.deepEqual(reopened.load(scope).checkpoint,expected);
  await assert.rejects(readFile(path.join(opts.managedRoot,d.projectUuid,"metadata","host-transition-recovery.json")),{code:"ENOENT"});
  reopened.close();
  const runtime=f.ownHandle(new DurableSessionRuntime({filePath:sqlitePath,managedRoot:opts.managedRoot,
    authority:createSessionAuthority(configFromEnv({})),coordinator:{projects:new Map()},components:null}));
  await runtime.restore();
  assert.equal(runtime.ready,true);
  assert.deepEqual(await readFile(f.managed.currentPath),exactPointer);
});

test("signed selection bridge requires fresh exact review and explicit attestations; never emits a launch handoff",async t=>{
  const {f,store,request,opts,d,prior}=await enrolledReconciliationFixture(t);
  await rollbackOfflineHostTransition({store,managedRoot:opts.managedRoot,request});
  const {challenge}=await beginOfflineGuestReconciliation(opts);
  const fields={managedRoot:request.managedRoot,stateRoot:request.stateRoot,challenge};
  const pointer=await readFile(f.managed.currentPath);
  async function invoke(type,extra={}){
    const output=new PassThrough();let text="";
    output.on("data",b=>text+=b);
    await runGuestBridge({input:Readable.from([JSON.stringify({id:"selection",type,...fields,...extra})+"\n"]),output});
    assert.equal(text.includes(f.root),false);
    return JSON.parse(text);
  }
  const preview=await invoke("preview_transition_selection");
  assert.equal(preview.result.status,"guest_transition_selection_review");
  assertFenced(preview.result);
  const review=preview.result.review;
  assert.equal(review.fromDescriptorHash,d.descriptorHash);
  assert.equal(review.targetDescriptorHash,prior.descriptorHash);
  const consent={review,currentHostDecisionAttested:true,allWritersStoppedAttested:true};
  assert.deepEqual(await readFile(f.managed.currentPath),pointer);
  await assert.rejects(readFile(intentPath({...f,request})),{code:"ENOENT"});
  assert.equal((await invoke("select_transition_version",{...consent,currentHostDecisionAttested:false})).event,"error");
  assert.equal((await invoke("select_transition_version",{...consent,review:{...review,roundId:randomUUID()}})).result.status,"guest_transition_selection_review_changed");
  const altered=JSON.parse(pointer);altered.activatedAtUnixMs++;
  await writeFile(f.managed.currentPath,JSON.stringify(altered));
  const stale=await invoke("select_transition_version",consent);
  assert.equal(stale.result.status,"guest_transition_selection_review_changed");
  assert.deepEqual(JSON.parse(await readFile(f.managed.currentPath)),altered);
  await writeFile(f.managed.currentPath,pointer);
  const dirty=path.join((await f.managed.validatedCurrent()).activePath,"Assets","Test.txt");
  await writeFile(dirty,"keep this");
  assert.equal((await invoke("select_transition_version",consent)).event,"error");
  assert.equal(await readFile(dirty,"utf8"),"keep this");
  await writeFile(dirty,"candidate asset\n");
  const selected=await invoke("select_transition_version",consent);
  assert.equal(selected.result.status,"guest_transition_rebound");
  assertFenced(selected.result);
  assert.equal(Object.hasOwn(selected.result,"activePath"),false);
  assert.equal((await f.managed.validatedCurrent()).descriptorHash,prior.descriptorHash);
  assert.equal((await invoke("select_transition_version",consent)).result.status,"guest_transition_selection_review_changed");
  const exact=await invoke("preview_transition_selection");
  const retry=await invoke("select_transition_version",{...consent,review:exact.result.review});
  assert.equal(retry.result.replayed,true);
  assert.equal(store.listProjectTransitionJournals().length,1);
});

// Real loopback clients prove the restored authority accepts only the new
// epoch and the announced selected baseline. This is not Unity execution.
for(const side of ["candidate","previous"]){
  test("finalized "+side+" reconnects over real WebSocket and rejects retired epoch/announced wrong baseline",{timeout:30000},async t=>{
    const f=await reconciliationFixture(t,{forwardFence:true});
    if(side==="previous"){
      await rollbackOfflineHostTransition({store:f.store,managedRoot:f.options.managedRoot,request:f.request});
      await rebind(f.f,"previous",async()=>true,f.request);
      await rebindOfflineGuestTransition({request:f.guestTwoRequest,targetSide:"previous",approve:async()=>true});
    }
    const selected=side==="previous"?f.f.previous.descriptor:f.f.candidate.descriptor;
    const wrong=side==="previous"?f.f.candidate.descriptor:f.f.previous.descriptor;
    const round=await beginOfflineGuestReconciliation(f.options);
    const receipts=[await f.receipt(round),await f.receipt(round,"b")];
    const before=f.store.load(f.scope);
    const config={host:"127.0.0.1",port:0,componentProjectManagedRoot:f.options.managedRoot,
      durableSessionDatabasePath:f.sqlitePath,logger:{info(){},warn(){},error(){}}};
    f.store.close();
    const blocked=createTeamForgeServer(config);
    try{await assert.rejects(blocked.start(),/unresolved/);}
    finally{await blocked.stop();}
    const store=f.f.ownHandle(openDurableSessionStore({filePath:f.sqlitePath}));
    const freshRound=await beginOfflineGuestReconciliation({...f.options,store});
    const currentReceipts=[await f.receipt(freshRound),await f.receipt(freshRound,"b")];
    assert.notEqual(freshRound.challenge.body.roundId,round.challenge.body.roundId);
    const finalize=side==="previous"?freshRound.finalizeRollback:freshRound.finalizeCandidate;
    await assert.rejects(finalize(receipts,{approve:async()=>true}));
    assert.equal((await finalize(currentReceipts,{approve:async()=>true})).status,"offline_transition_finalized");
    store.close();
    const servers=[],sockets=[];
    try {
      async function start(){
        const server=createTeamForgeServer(config);servers.push(server);
        const endpoint=await server.start();return {server,url:"ws://127.0.0.1:"+endpoint.port+endpoint.wsPath};
      }
      async function connect(url,userId){
        const socket=new WebSocket(url,{handshakeTimeout:5000});sockets.push(socket);
        const inbox=[];let error;
        socket.on("error",e=>{error=e;});
        socket.on("message",bytes=>inbox.push(JSON.parse(bytes.toString("utf8"))));
        const next=async predicate=>{
          const end=Date.now()+5000;
          while(Date.now()<end){
            if(error)throw error;
            const index=inbox.findIndex(predicate);
            if(index>=0)return inbox.splice(index,1)[0];
            await new Promise(resolve=>setTimeout(resolve,5));
          }
          assert.fail("Timed out waiting for scoped recovery frame: "+JSON.stringify(inbox.map(x=>[x.type,x.code,x.requestId])));
        };
        await once(socket,"open");
        let sequence=0;
        const send=async(type,fields={})=>{
          const requestId=userId+"-"+(++sequence);
          socket.send(JSON.stringify({type,protocolVersion:1,requestId,userId,...fields}));
          return next(m=>m.requestId===requestId);
        };
        const ack=await send("hello",{projectId:f.scope.projectId,sessionId:f.scope.sessionId,userName:userId,userColor:"#AABBCC",
          supportsPresence:true,supportsTransformSync:true,supportsHierarchySync:true,supportsProjectTransfer:true,
          supportsDurableSessionRecovery:true});
        assert.equal(ack.type,"hello_ack",JSON.stringify(ack));
        const registry=await next(m=>m.type==="project_registry_snapshot");
        const snapshot=await next(m=>m.type==="transform_snapshot");
        return {socket,ack,registry,snapshot,send,next};
      }
      const runtime=await start();
      const guest=await connect(runtime.url,"recovered-guest");
      assert.equal(guest.registry.baseline.descriptorHash,selected.descriptorHash);
      assert.equal(guest.snapshot.serverRevision,before.revision);
      assert.equal(guest.ack.durableSessionId,before.checkpoint.lineageId);
      assert.notEqual(guest.ack.authorityEpoch,before.epoch);
      const announce=async descriptor=>guest.send("project_peer_announce",{
        ...Object.fromEntries(descriptorFields().filter(k=>Object.hasOwn(descriptor,k)).map(k=>[k,descriptor[k]])),
        completeBaseline:false,availableChunkCount:0,totalChunkCount:1,endpoint:"http://127.0.0.1:5091/teamforge-transfer/v1",transferToken:randomBytes(16).toString("hex"),ownerProofSignature:"",
      });
      const stale=await announce(wrong);
      assert.equal(stale.type,"project_peer_joined",JSON.stringify(stale));
      const target={sceneId:"recovered-test-scene",objectId:"recovered-test-object"};
      assert.equal((await guest.send("lock_request",{...target,authorityEpoch:before.epoch})).code,"authority_epoch_mismatch");
      assert.equal((await guest.send("lock_request",{...target,authorityEpoch:guest.ack.authorityEpoch})).code,"project_sync_required");
      const staleEdit=await guest.send("transform_update",{...target,authorityEpoch:guest.ack.authorityEpoch,
        operationId:randomUUID(),baseRevision:before.revision,
        localPosition:{x:99,y:99,z:99},localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1}});
      assert.equal(staleEdit.code,"project_sync_required");
      const updated=await announce(selected);
      assert.equal(updated.type,"project_peer_updated",JSON.stringify(updated));
      assert.equal((await guest.send("lock_request",{...target,authorityEpoch:guest.ack.authorityEpoch})).type,"lock_granted");
      const edit=await guest.send("transform_update",{...target,authorityEpoch:guest.ack.authorityEpoch,
        operationId:randomUUID(),baseRevision:before.revision,
        localPosition:{x:3,y:2,z:1},localRotation:{x:0,y:0,z:0,w:1},localScale:{x:1,y:1,z:1}});
      assert.equal(edit.type,"transform_applied",JSON.stringify(edit));
      assert.equal(edit.serverRevision,before.revision+1);
      guest.socket.terminate();
      await runtime.server.stop();
      const restarted=await start();
      const again=await connect(restarted.url,"recovered-guest");
      assert.equal(again.registry.baseline.descriptorHash,selected.descriptorHash);
      assert.equal(again.snapshot.serverRevision,edit.serverRevision);
      assert.equal(again.snapshot.transforms.length,1);
      assert.deepEqual(again.snapshot.transforms[0].localPosition,{x:3,y:2,z:1});
      assert.notEqual(again.ack.authorityEpoch,guest.ack.authorityEpoch);
      assert.equal(again.ack.durableSessionId,before.checkpoint.lineageId);
      assert.equal(again.snapshot.locks.length,0);
    } finally {for(const socket of sockets)socket.terminate();for(const server of servers)await server.stop();}
  });
}

test("shipped backend layout exposes Host inspection and explicit reconciliation without source scripts",{timeout:30000},async t=>{
  const f=await reconciliationFixture(t,{forwardFence:true,runtimeLayout:true});
  const root=packagedBackend??path.join(f.f.root,"isolated-runtime","backend");
  if (!packagedBackend) {
    const source=fileURLToPath(new URL("../..",import.meta.url));
    for(const relative of ["server/src","server/package.json","server/node_modules/ws",
      "project-peer/src","project-peer/package.json","project-peer/node_modules/ws"]){
      const dest=path.join(root,relative);
      await mkdir(path.dirname(dest),{recursive:true});
      await cp(path.join(source,relative),dest,{recursive:true});
    }
  }
  const runtimeCli=path.join(root,"server","src","host-recovery-cli.mjs");
  const journal=f.store.listProjectTransitionJournals()[0];
  const before=f.store.load(f.scope).checkpoint;
  f.store.close();
  const db=await readFile(f.sqlitePath);
  const pointer=await readFile(f.published);
  const run=(...args)=>spawnSync(process.execPath,[runtimeCli,...args],{encoding:"utf8",cwd:root,timeout:10000});
  const missing=path.join(f.f.root,"absent-managed-root");
  assert.equal(run("inspect",missing).status,1);
  await assert.rejects(readdir(missing),{code:"ENOENT"});
  assert.equal(run("reconcile",f.options.managedRoot,f.request.transitionId).status,2);
  const inspected=run("inspect",f.options.managedRoot);
  assert.equal(inspected.status,0,inspected.stderr);
  const report=JSON.parse(inspected.stdout);
  assert.equal(report.pendingTransitionCount,1);
  assert.equal(report.editorResumePermitted,false);
  assert.equal(report.automaticRepairPermitted,false);
  assert.equal(report.reports[0].transitionId,journal.transitionId);
  const exported=run("inspect",f.options.managedRoot,"--guest-request",journal.transitionId);
  assert.equal(exported.status,0,exported.stderr);
  assert.deepEqual(JSON.parse(exported.stdout),{schemaVersion:1,
    projectId:journal.projectId,projectUuid:journal.projectUuid,transitionId:journal.transitionId,
    previousDescriptorHash:journal.previousDescriptorHash,candidateDescriptorHash:journal.candidateDescriptorHash});
  assert.equal(run("inspect",f.options.managedRoot,"--guest-request",randomUUID()).status,1);
  assert.deepEqual(await readFile(f.sqlitePath),db);
  assert.deepEqual(await readFile(f.published),pointer);
  assert.equal(inspected.stdout.includes(f.f.root),false);
  assert.equal(inspected.stdout.includes(f.options.ownerIdentity.privateKey),false);
  const declined=await startOfflineHostCli(t,f,{runtimeCli});
  assert.equal((await declined.finish()).frames.at(-1).status,"offline_finalization_declined");
  const round=await startOfflineHostCli(t,f,{runtimeCli});
  const receipts=[await f.receipt(round),await f.receipt(round,"b")];
  const done=await round.finish(hostConfirmation(round,receipts));
  assert.equal(done.code,0);
  assert.equal(done.frames.at(-1).status,"offline_transition_finalized");
  assert.equal(done.frames.at(-1).editorResumePermitted,false);
  const after=run("inspect",f.options.managedRoot);
  assert.equal(after.status,0,after.stderr);
  assert.equal(JSON.parse(after.stdout).pendingTransitionCount,0);
  const reopened=f.f.ownHandle(openDurableSessionStore({filePath:f.sqlitePath}));
  assert.deepEqual(reopened.readFinalizedProjectTransition(journal.transitionId).journal,journal);
  assert.deepEqual(reopened.load(f.scope).checkpoint,before);
  await assert.rejects(readdir(path.join(root,"server","scripts")),{code:"ENOENT"});
});

test("packaged Host entry inspects and explicitly releases an archived forward fence without changing checkpoint or archive", {timeout:30000},async t=>{
  const f=await reconciliationFixture(t,{forwardFence:true,runtimeLayout:true});
  const round=await beginOfflineGuestReconciliation(f.options);
  const receipts=[await f.receipt(round),await f.receipt(round,"b")];
  const journal=f.store.listProjectTransitionJournals()[0];
  const marker=path.join(path.dirname(f.published),"host-transition-recovery.json");
  // Simulate interruption after signed SQLite archive commit, before marker unlink.
  f.store.finalizeProjectTransition({projectId:f.request.projectId,transitionId:f.request.transitionId,
    finalization:signOfflineFinalization({challenge:round.challenge,receipts,verifiedAtUnixMs:Date.now()},f.options.ownerIdentity)});
  const archive=f.store.readFinalizedProjectTransition(journal.transitionId);
  const selected=f.store.load(f.scope);
  f.store.close();
  const cli=packagedBackend
    ? path.join(packagedBackend,"server","src","host-recovery-cli.mjs")
    : fileURLToPath(new URL("../../server/src/host-recovery-cli.mjs",import.meta.url));
  const run=(...args)=>spawnSync(process.execPath,[cli,...args],{encoding:"utf8",timeout:10000});
  const root=f.options.managedRoot,uuid=f.request.projectUuid;
  const observe=()=>run("inspect-forward",root,uuid);
  const report=observe();assert.equal(report.status,0,report.stderr);
  assert.equal(JSON.parse(report.stdout).state,"finalized_fence_pending");
  assert.equal(run("recover-forward",root,uuid,"cancel-precommit",journal.transitionId,"--all-writers-stopped").status,1);
  assert.equal(run("recover-forward",root,uuid,"release-finalized",journal.transitionId).status,2);
  await writeFile(marker,JSON.stringify({...journal.hostForwardFence,planHash:"2".repeat(64)}));
  assert.equal(observe().status,1);
  await writeFile(marker,JSON.stringify(journal.hostForwardFence));
  const child=spawn(process.execPath,[cli,"recover-forward",root,uuid,"release-finalized",journal.transitionId,"--all-writers-stopped"],{stdio:["pipe","pipe","pipe"]});
  let stdout="",stderr="",reviewed=false;
  const done=once(child,"close");
  t.after(async()=>{if(child.exitCode===null&&child.signalCode===null)child.kill();await done;});
  child.stderr.on("data",b=>stderr+=b);
  child.stdout.on("data",b=>{
    stdout+=b;
    if(!reviewed&&stdout.includes("\n")){
      reviewed=true;
      const {review}=JSON.parse(stdout.split("\n")[0]);
      child.stdin.end(JSON.stringify({review,allWritersStoppedAttested:true,completeRosterAttested:true}));
    }
  });
  const [code]=await done;assert.equal(code,0,stderr);
  assert.equal(JSON.parse(stdout.trim().split("\n").at(-1)).status,"offline_candidate_fence_released");
  assert.equal(stdout.includes(root),false);
  await assert.rejects(readFile(marker),{code:"ENOENT"});
  assert.equal(JSON.parse(observe().stdout).state,"no_forward_fence");
  const reopened=f.f.ownHandle(openDurableSessionStore({filePath:f.sqlitePath}));
  assert.deepEqual(reopened.load(f.scope),selected);
  assert.deepEqual(reopened.readFinalizedProjectTransition(journal.transitionId),archive);
});
