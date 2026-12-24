import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdir, readFile, stat, writeFile } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { DOWNLOAD_STATES, PRODUCT_VERSION } from "../src/constants.mjs";
import { prepareGuestDestination } from "../src/guest-destination.mjs";
import { prepareGuestStateRoot } from "../src/guest-state.mjs";
import { writeGuestTrustPin } from "../src/guest-trust.mjs";
import { generateIdentity } from "../src/identity.mjs";
import { ManagedProjectStore } from "../src/managed-project.mjs";
import { inspectPrivateGuestCandidate } from "../src/private-guest-candidate.mjs";
import { createPrivateReadinessRound, signPrivateReadiness, signWindowsPrivateReadiness, verifyPrivateReadinessSet } from "../src/private-readiness.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { writePublicationMetadata } from "../src/publication-metadata.mjs";
import { unityProjectDescriptorFromBaseline } from "../src/unity-project-descriptor.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

test("saved inactive Guest audit signs only exact ordinary materialized bytes and keeps A", {skip:process.platform!=="linux"}, async t=>{
  const root=await temporaryRoot("teamforge-saved-guest-proof-");
  t.after(()=>cleanup(root));
  const source=path.join(root,"Source"),hostRoot=path.join(root,"Host"),guestRoot=path.join(root,"Guest"),stateRoot=path.join(root,"Launcher");
  const projectId="fixture",projectUuid=randomUUID();
  const identity={projectId,projectUuid};
  await createUnityProject(source,{dependencies:{"com.eunsung.teamforge":PRODUCT_VERSION},assetFiles:{
    "Assets/Shape.txt":"A saved content",
    "Assets/Empty.meta":"fileFormatVersion: 2\nguid: 4de54eeac9fc4819a65da2bfc951242c\nfolderAsset: yes\nDefaultImporter:\n",
  }});
  await mkdir(path.join(source,"Assets","Empty"));
  await mkdir(hostRoot);
  const host=new ProjectPeerEngine({managedRoot:hostRoot});
  const a=await host.preparePublication({projectRoot:source,...identity,baselineRevision:1});
  await writeFile(path.join(source,"ProjectSettings","TeamForgeProject.json"),JSON.stringify(unityProjectDescriptorFromBaseline(a.descriptor)));
  await writeFile(path.join(source,"Assets","Shape.txt"),"B saved content");
  const b=await host.preparePublication({projectRoot:source,...identity,baselineRevision:2});
  await prepareGuestDestination({destinationRoot:guestRoot,expectedProject:identity});
  await new ProjectPeerEngine({managedRoot:guestRoot}).ensureProject(identity);
  const state=await prepareGuestStateRoot({stateRoot,destinationRoot:guestRoot});
  const managed=new ManagedProjectStore({managedRoot:guestRoot,projectUuid,chunkStore:a.store});
  const active=await managed.activate({descriptor:a.descriptor,manifest:a.manifest,requireLaunchableProject:true,trustApproval:async()=>true});
  await writePublicationMetadata(path.join(managed.metadataRoot,"descriptors",a.descriptor.descriptorHash+".json"),a.descriptor);
  await writePublicationMetadata(path.join(managed.metadataRoot,"manifests",a.manifest.manifestHash+".json"),a.manifest);
  const edit=path.join(active.activePath,"Assets","Shape.txt");
  await writeFile(edit,"Guest saved edit");
  const before=await managed.validatedCurrent(),pointer=await readFile(managed.currentPath);
  const isolated=new ManagedProjectStore({managedRoot:guestRoot,projectUuid,chunkStore:b.store});
  const staged=await isolated.activate({descriptor:b.descriptor,manifest:b.manifest,expectedCurrent:before,requireLaunchableProject:true,trustApproval:async()=>false});
  assert.equal(staged.state,DOWNLOAD_STATES.AwaitingTrust);
  const stageId=path.basename(staged.stagingPath);
  assert.equal((await stat(path.join(staged.stagingPath,"project","Assets","Empty"))).isDirectory(),true);
  const request={managedRoot:guestRoot,stateRoot,...identity,stageId,previousDescriptorHash:a.descriptor.descriptorHash,
    candidateDescriptorHash:b.descriptor.descriptorHash,candidateManifestHash:b.manifest.manifestHash};
  await assert.rejects(inspectPrivateGuestCandidate(request),{code:"checkpoint_guest_conflict"});
  await writeGuestTrustPin(state.guestRoot,a.descriptor);
  const observed=await inspectPrivateGuestCandidate(request);
  assert.deepEqual([observed.savedCandidateMatches,observed.commitPermitted,observed.editorResumePermitted],[true,false,false]);
  const guest=generateIdentity("Guest");
  const participants=[{participantId:"guest",keyId:guest.keyId,publicKey:guest.publicKey,stageId}];
  const context={...identity,previousDescriptorHash:request.previousDescriptorHash,candidateDescriptorHash:request.candidateDescriptorHash,
    candidateManifestHash:request.candidateManifestHash,revision:2,ownerKeyId:b.descriptor.ownerKeyId,publisherKeyId:b.descriptor.publisherKeyId};
  const challenge=createPrivateReadinessRound({context,participants,ownerIdentity:a.ownerIdentity});
  const args={challenge,request,participantId:"guest",identity:guest};
  await assert.rejects(signWindowsPrivateReadiness(args,{runtimeRoot:root,manifestSha256:"0".repeat(64)}),{code:"checkpoint_platform_unverified"});
  const stagedFile=path.join(staged.stagingPath,"project","Assets","Shape.txt");
  const exact=await readFile(stagedFile),wrong=Buffer.from(exact);wrong[0]^=1;
  await writeFile(stagedFile,wrong);
  await assert.rejects(signPrivateReadiness(args),{code:"active_revision_exists"});
  await writeFile(stagedFile,exact);
  const receipt=await signPrivateReadiness(args);
  const proof=verifyPrivateReadinessSet({challenge,expectedContext:context,expectedRoster:participants,expectedRoundId:challenge.body.roundId,receipts:[receipt]});
  assert.deepEqual([proof.participants,proof.commitPermitted,proof.editorResumePermitted],[1,false,false]);
  assert.deepEqual(await readFile(managed.currentPath),pointer);
  assert.deepEqual(await managed.validatedCurrent(),before);
  assert.equal(await readFile(edit,"utf8"),"Guest saved edit");
  await assert.rejects(stat(path.join(managed.activeRoot,`2-${b.manifest.manifestHash.slice(0,12)}`)),{code:"ENOENT"});
});
