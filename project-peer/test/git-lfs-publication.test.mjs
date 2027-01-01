import assert from "node:assert/strict";
import test from "node:test";
import { execFileSync } from "node:child_process";
import { randomUUID } from "node:crypto";
import { readFile, writeFile, mkdir } from "node:fs/promises";
import path from "node:path";
import { gitLfsPointerSize } from "../src/git-lfs-source.mjs";
import { publicPublishReview, createPublishReviewFingerprint } from "../src/publication-plan.mjs";
import { ProjectPeerEngine } from "../src/project-peer.mjs";
import { buildManifest } from "../src/manifest.mjs";
import { cleanup, createUnityProject, temporaryRoot } from "./helpers.mjs";

const pointer = Buffer.from("version https://git-lfs.github.com/spec/v1\noid sha256:" + "a".repeat(64) + "\nsize 12345\n");

test("recognize only complete Git LFS pointer content", () => {
  assert.equal(gitLfsPointerSize(pointer), "12345");
  assert.equal(gitLfsPointerSize(Buffer.from(pointer.toString().replace("git-lfs.github.com", "hawser.github.com"))), "12345");
  assert.equal(gitLfsPointerSize(Buffer.from(pointer.toString().replace("oid ", "ext-0-test sha256:" + "b".repeat(64) + "\noid "))), "12345");
  // Match the actual reference client's extension-key recognizer, not
  // merely its subsequent integer parser.
  const extended = priority => Buffer.from(pointer.toString().replace("oid ", "ext-"+priority+"-test sha256:"+"b".repeat(64)+"\noid "));
  assert.equal(gitLfsPointerSize(extended("9")), "12345");
  assert.equal(gitLfsPointerSize(extended("10")), null);
  assert.equal(gitLfsPointerSize(extended("012")), null);
  for (const value of [pointer.subarray(0,-1), Buffer.from(pointer.toString().replaceAll("\n","\r\n")),
    Buffer.from(pointer.toString().replace("12345","012345")), Buffer.from(" "+pointer.toString().trim()+"  "),
    Buffer.from(pointer.toString().replace("12345","+12345")),
    Buffer.from(pointer.toString().replace("https://git-lfs.github.com/spec/v1","http://git-media.io/v/2"))]) {
    assert.equal(gitLfsPointerSize(value),"12345");
  }
  for (const value of [Buffer.alloc(0), Buffer.from("Example:\n" + pointer),
    Buffer.from(pointer.toString().replace("12345","9223372036854775808")),
    Buffer.from(pointer.toString().replace("12345","-1")),
    Buffer.from(pointer.toString()+"size 1\n"),
    Buffer.from(pointer.toString().replace("sha256:", "sha1:")), Buffer.concat([pointer, Buffer.alloc(1024)])]) {
    assert.equal(gitLfsPointerSize(value), null);
  }
});

test("Host publication refuses only confirmed LFS pointers and preserves source/recovery bytes", async t => {
  try { execFileSync("git", ["--version"], { stdio: "ignore" }); }
  catch { t.skip("Git is optional and unavailable"); return; }
  const root = await temporaryRoot("teamforge-lfs-host-");
  t.after(() => cleanup(root));
  const project = path.join(root, "project");
  await createUnityProject(project, { assetFiles: {
    "Assets/ordinary.txt": pointer, "Assets/terrain.png": pointer, "Assets/keep.png": pointer,
  } });
  execFileSync("git", ["init", "--quiet", root]);
  await writeFile(path.join(root, ".gitattributes"), "*.png filter=lfs diff=lfs merge=lfs -text\n");
  await writeFile(path.join(project, "Assets", ".gitattributes"), "keep.png -filter\n");
  const engine = new ProjectPeerEngine({ managedRoot: path.join(root, "managed") });
  const options = { projectRoot: project, projectId: "lfs-fixture", projectUuid: randomUUID(), baselineRevision: 1 };
  await assert.rejects(engine.preparePublication(options), error => error.code === "git_lfs_source_unhydrated" &&
    error.message.includes("Assets/terrain.png") && error.message.includes("12345"));
  assert.deepEqual(await readFile(path.join(project, "Assets", "terrain.png")), pointer);
  assert.equal(await engine.publishedBaseline(options.projectUuid), null);
  const incompleteReview = await engine.preparePublication({...options, allowUnhydratedLfsReview:true});
  assert.equal(incompleteReview.lfsMissing[0].path,"Assets/terrain.png");
  await assert.rejects(readFile(path.join(engine.metadataRoot(options.projectUuid),"descriptors",incompleteReview.descriptor.descriptorHash+".json")),
    {code:"ENOENT"});
  await assert.rejects(engine.startSeed({publication:incompleteReview,publish:true}), {code:"git_lfs_source_unhydrated"});
  // Private/Guest scanning uses the same manifest builder without the Host opt-in.
  const local = await buildManifest({ ...options, store: { put() {} }, checkPublicationBudget: true });
  assert.equal(local.manifest.files.find(f => f.path === "Assets/terrain.png").size, pointer.length);
  const hydrated = Buffer.from([0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10, 0, 1]);
  await writeFile(path.join(project, "Assets", "terrain.png"), hydrated);
  const good = await engine.preparePublication(options);
  assert.equal(typeof good.assertLfsSourceUnchanged,"function");
  await good.assertLfsSourceUnchanged();
  // A refusal from the last review gate cannot start or register a Seed.
  await assert.rejects(engine.startSeed({publication:{...good,assertLfsSourceUnchanged:async()=>{
    throw Object.assign(new Error("review changed"),{code:"source_changed"});
  }},publish:true}),{code:"source_changed"});
  assert.equal(await engine.publishedBaseline(options.projectUuid),null);
  const file = good.manifest.files.find(f => f.path === "Assets/terrain.png");
  const assembled = Buffer.concat(await Promise.all(file.chunks.map(c => good.store.read(c.hash, c.size))));
  assert.deepEqual(assembled, hydrated);
  for (const name of ["Assets/ordinary.txt", "Assets/keep.png"])
    assert.equal(good.manifest.files.find(f => f.path === name).size, pointer.length);
});

test("nested Git repository attributes apply to its assets rather than the surrounding repository", async t => {
  try { execFileSync("git", ["--version"], { stdio: "ignore" }); }
  catch { t.skip("Git is optional and unavailable"); return; }
  const root = await temporaryRoot("teamforge-nested-lfs-");
  t.after(()=>cleanup(root));
  const project=path.join(root,"project"), nested=path.join(project,"Assets","Independent");
  await createUnityProject(project, {assetFiles:{"Assets/Independent/terrain.wav":pointer,"Assets/ordinary.txt":pointer}});
  execFileSync("git",["init","--quiet",project]);
  execFileSync("git",["init","--quiet",nested]);
  await writeFile(path.join(project,".gitattributes"),"*.wav -filter\n");
  await writeFile(path.join(nested,".git","info","attributes"),"*.wav filter=lfs\n");
  const engine = new ProjectPeerEngine({managedRoot:path.join(root,"managed")});
  const options={projectRoot:project,projectId:"nested-lfs",baselineRevision:1};
  await assert.rejects(engine.preparePublication(options), error=>error.code==="git_lfs_source_unhydrated" && error.message.includes("Assets/Independent/terrain.wav"));
  await writeFile(path.join(nested,".git","info","attributes"),"*.wav -filter\n");
  const good=await engine.preparePublication(options);
  assert.equal(good.manifest.files.find(f=>f.path==="Assets/Independent/terrain.wav").size,pointer.length);
  assert.equal(good.lfsUnverifiedPaths,undefined);
});

test("saved Git attribute review is pinned to the inspected working tree", async t => {
  try { execFileSync("git", ["--version"], {stdio:"ignore"}); }
  catch { t.skip("Git is optional and unavailable"); return; }
  const root = await temporaryRoot("teamforge-lfs-review-");
  t.after(()=>cleanup(root));
  const project=path.join(root,"project");
  await createUnityProject(project,{assetFiles:{"Assets/terrain.png":pointer}});
  execFileSync("git",["init","--quiet",root]);
  const attributes=path.join(root,".gitattributes");
  await writeFile(attributes,"*.png filter=lfs\n");
  const options={projectRoot:project,projectUuid:randomUUID(),baselineRevision:1,
    store:{put(){}},checkGitLfsSource:true,retainSourceCheck:true};
  const result=await buildManifest(options);
  assert.deepEqual(result.lfsMissing,[{path:"Assets/terrain.png",expectedSize:"12345"}]);
  await result.assertSourceUnchanged();
  // Legitimate change to tracking settings: a fresh review is required.
  await writeFile(attributes,"*.png -filter\n");
  await assert.rejects(result.assertSourceUnchanged(),{code:"source_changed"});
  const refreshed=await buildManifest(options);
  await refreshed.assertSourceUnchanged();
  assert.equal(refreshed.lfsMissing,undefined);
  assert.deepEqual(await readFile(path.join(project,"Assets/terrain.png")),pointer);
});

test("non-Git project does not reject a literal pointer", async t => {
  const root = await temporaryRoot("teamforge-lfs-no-git-");
  t.after(() => cleanup(root));
  const project = path.join(root, "project");
  await createUnityProject(project, { assetFiles: { "Assets/example.txt": pointer } });
  const engine = new ProjectPeerEngine({ managedRoot: path.join(root, "managed") });
  const good = await engine.preparePublication({ projectRoot:project, projectId:"literal-fixture", baselineRevision:1 });
  assert.equal(good.manifest.files.find(f=>f.path==="Assets/example.txt").size, pointer.length);
  // No Git attributes could be proved, but a literal pointer can still be shared.
  assert.deepEqual(good.lfsUnverifiedPaths, ["Assets/example.txt"]);
  const review = engine.summarizePublicationChanges(good.manifest, null, good.embeddedPackages);
  review.lfsUnverifiedPaths = good.lfsUnverifiedPaths;
  assert.equal(publicPublishReview(review).lfsUnverified, 1);
  assert.deepEqual(publicPublishReview(review).lfsUnverifiedPreview, ["Assets/example.txt"]);
  const inputs = { launchDigest:"a", sourceDescriptorDigest:"b", baselineRevision:1, manifestHash:good.manifestHash, review };
  assert.notEqual(createPublishReviewFingerprint(inputs),
    createPublishReviewFingerprint({...inputs, review:{...review, lfsUnverifiedPaths:[]}}));
});

test("failed LFS successor preserves the published baseline and a later hydrated successor transfers correctly", async t => {
  try { execFileSync("git", ["--version"], { stdio: "ignore" }); }
  catch { t.skip("Git is optional and unavailable"); return; }
  const { createTeamForgeServer } = await import("../../server/src/teamforge-server.mjs");
  const { CoordinatorClient } = await import("../src/coordinator-client.mjs");
  const { ManagedProjectStore } = await import("../src/managed-project.mjs");
  const root = await temporaryRoot("teamforge-lfs-successor-");
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, logger: { info() {}, warn() {}, error() {} } });
  let seed, joined, observer;
  t.after(async () => { await joined?.partialServer.stop(); observer?.close(); await seed?.stop(); await server.stop(); await cleanup(root); });
  const endpoint = await server.start();
  const projectRoot = path.join(root, "source"), projectId = "lfs-successor", sessionId = "editors";
  const original = Buffer.from("first hydrated asset bytes"), updated = Buffer.from("second hydrated asset bytes");
  const asset = "Assets/terrain.png", guid = "6cdf4686d5a744eca41ee82988f77304";
  const meta = "fileFormatVersion: 2\nguid: " + guid + "\n";
  await createUnityProject(projectRoot, { dependencies: { "com.eunsung.teamforge": "0.5.1" }, assetFiles: { [asset]: original, [asset + ".meta"]: meta } });
  execFileSync("git", ["init", "--quiet", projectRoot]);
  await writeFile(path.join(projectRoot, ".gitattributes"), "*.png filter=lfs diff=lfs merge=lfs -text\n");
  const host = new ProjectPeerEngine({ managedRoot: path.join(root, "host") });
  const cfg = { projectId, sessionId, userId: "publisher", userName: "Publisher", serverAddress: "http://127.0.0.1:" + endpoint.port, realtimePath: endpoint.wsPath };
  const first = await host.preparePublication({ projectRoot, projectId, baselineRevision: 1 });
  const projectUuid = first.project.projectUuid;
  // A safe synthetic late refusal from the review gate is still honored
  // after chunk verification, before a new approved baseline is recorded.
  let gates = 0;
  await assert.rejects(host.startSeed({
    publication:{...first,assertLfsSourceUnchanged:async()=>{
      if (++gates === 2) throw Object.assign(new Error("review became stale"),{code:"source_changed"});
    }},publish:true,coordinatorOptions:cfg,host:"127.0.0.1",port:0,
  }),{code:"source_changed"});
  assert.equal(gates,2);
  assert.equal(await host.publishedBaseline(projectUuid),null);
  const reviewObserver = new CoordinatorClient({...cfg,userId:"review-observer"});
  try { assert.equal((await reviewObserver.connect()).baseline,null); }
  finally { reviewObserver.close(); }

  seed = await host.startSeed({ publication: first, publish: true, coordinatorOptions: cfg, host: "127.0.0.1", port: 0 });
  observer = new CoordinatorClient({ ...cfg, userId: "observer" });
  assert.equal((await observer.connect()).baseline.descriptorHash, first.descriptor.descriptorHash);
  const options = { projectRoot, projectId, projectUuid, baselineRevision: 2 };
  await writeFile(path.join(projectRoot, asset), pointer);
  await assert.rejects(host.preparePublication(options), { code: "git_lfs_source_unhydrated" });
  assert.equal((await host.publishedBaseline(projectUuid)).descriptorHash, first.descriptor.descriptorHash);
  assert.deepEqual(await readFile(path.join(projectRoot, asset)), pointer);
  assert.equal(observer.snapshot.baseline.descriptorHash, first.descriptor.descriptorHash);
  const guest = new ProjectPeerEngine({ managedRoot: path.join(root, "guest") });
  async function receive(snapshot, expected) {
    joined = await guest.syncFromSnapshot({ projectId, sessionId, snapshot, trustApproval: async () => true, reviewProjectUpdate: async () => true, host: "127.0.0.1", port: 0 });
    const managed = new ManagedProjectStore({ managedRoot: guest.managedRoot, projectUuid, chunkStore: joined.partialServer.store });
    const current = await managed.validatedCurrent();
    assert.deepEqual(await readFile(path.join(current.activePath, asset)), expected);
    assert.equal(await readFile(path.join(current.activePath, asset + ".meta"), "utf8"), meta);
    await joined.partialServer.stop(); joined = undefined;
  }
  await receive(observer.snapshot, original);
  await seed.stop(); seed = undefined;
  await writeFile(path.join(projectRoot, asset), updated);
  const second = await host.preparePublication(options);
  seed = await host.startSeed({ publication: second, publish: true, coordinatorOptions: cfg, host: "127.0.0.1", port: 0 });
  observer.close();
  const snapshot = await observer.connect();
  assert.equal(snapshot.baseline.descriptorHash, second.descriptor.descriptorHash);
  assert.equal((await host.publishedBaseline(projectUuid)).descriptorHash, second.descriptor.descriptorHash);
  await receive(snapshot, updated);
});


test("real Git LFS clean and checkout keep a skipped-smudge project intact until hydration", async t => {
  try { execFileSync("git", ["lfs", "version"], { stdio: "ignore" }); }
  catch { t.skip("The optional Git LFS client is unavailable"); return; }
  const root = await temporaryRoot("teamforge-real-lfs-");
  t.after(() => cleanup(root));
  const origin = path.join(root, "origin"), project = path.join(root, "clone");
  const asset = "Assets/terrain.wav";
  // A small valid PCM WAV, with silence instead of arbitrary media bytes.
  const body = Buffer.alloc(44 + 16000);
  body.write("RIFF",0); body.writeUInt32LE(body.length-8,4); body.write("WAVEfmt ",8);
  body.writeUInt32LE(16,16); body.writeUInt16LE(1,20); body.writeUInt16LE(1,22);
  body.writeUInt32LE(8000,24); body.writeUInt32LE(16000,28); body.writeUInt16LE(2,32);
  body.writeUInt16LE(16,34); body.write("data",36); body.writeUInt32LE(body.length-44,40);
  const meta = "fileFormatVersion: 2\nguid: 6cdf4686d5a744eca41ee82988f77304\n";
  await createUnityProject(origin, {assetFiles:{[asset]:body,[asset+".meta"]:meta}});
  const env = {...process.env, GIT_CONFIG_GLOBAL:path.join(root,"isolated-gitconfig"),GIT_CONFIG_NOSYSTEM:"1"};
  const git=(cwd,args,extra={})=>execFileSync("git",args,{cwd,env:{...env,...extra},encoding:"utf8",stdio:["ignore","pipe","pipe"]});
  git(origin,["init","--quiet"]);
  git(origin,["lfs","install","--local","--skip-repo"]);
  git(origin,["lfs","track","*.wav"]);
  git(origin,["add","."]);
  git(origin,["-c","user.name=Fixture","-c","user.email=fixture@example.invalid","commit","-qm","LFS asset fixture"]);
  const trackedPointer=Buffer.from(git(origin,["show","HEAD:"+asset]));
  assert.equal(gitLfsPointerSize(trackedPointer),String(body.length));
  // Compare explicitly supported noncanonical worktree spellings with the
  // installed reference Git LFS parser, not an assumed grammar.
  for(const value of [trackedPointer,trackedPointer.subarray(0,-1),
      Buffer.from(trackedPointer.toString().replaceAll("\n","\r\n")),
      Buffer.from(trackedPointer.toString().replace("size ","size 0")),
      Buffer.from(" "+trackedPointer.toString().trim()+" "),
      Buffer.from(trackedPointer.toString().replace("size ","size +")),
      Buffer.from(trackedPointer.toString().replace("oid ","ext-9-example sha256:"+"b".repeat(64)+"\noid "))]) {
    execFileSync("git",["lfs","pointer","--check","--stdin"],{input:value,env,stdio:["pipe","pipe","pipe"]});
    assert.equal(gitLfsPointerSize(value),String(body.length));
  }
  const multiDigit = Buffer.from(trackedPointer.toString().replace("oid ","ext-10-example sha256:"+"b".repeat(64)+"\noid "));
  assert.throws(()=>execFileSync("git",["lfs","pointer","--check","--stdin"],{input:multiDigit,env,stdio:["pipe","pipe","pipe"]}),{status:1});
  assert.equal(gitLfsPointerSize(multiDigit),null);
  git(root,["clone","--quiet","--no-local",origin,project],{GIT_LFS_SKIP_SMUDGE:"1"});
  git(project,["lfs","install","--local","--skip-repo"]);
  assert.deepEqual(await readFile(path.join(project,asset)),trackedPointer);
  const status=git(project,["status","--porcelain"]);
  const engine = new ProjectPeerEngine({managedRoot:path.join(root,"managed")});
  const options = {projectRoot:project,projectId:"actual-lfs",baselineRevision:1};
  await assert.rejects(engine.preparePublication(options), {code:"git_lfs_source_unhydrated"});
  assert.deepEqual(await readFile(path.join(project,asset)),trackedPointer);
  assert.equal(git(project,["status","--porcelain"]),status);
  // Local filesystem origin only: no external download or real user's Git mutation.
  git(project,["lfs","fetch","origin","HEAD"]);
  git(project,["lfs","checkout",asset]);
  assert.deepEqual(await readFile(path.join(project,asset)),body);
  assert.equal(git(project,["status","--porcelain"]),status);
  const good=await engine.preparePublication(options);
  const entry=good.manifest.files.find(file=>file.path===asset);
  assert.deepEqual(Buffer.concat(await Promise.all(entry.chunks.map(c=>good.store.read(c.hash,c.size)))),body);
  assert.equal(await readFile(path.join(project,asset+".meta"),"utf8"),meta);
  assert.equal(good.lfsUnverifiedPaths,undefined);
});
