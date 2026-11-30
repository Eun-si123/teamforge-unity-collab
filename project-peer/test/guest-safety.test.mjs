import assert from "node:assert/strict";
import test from "node:test";
import { mkdir, readFile, readdir, realpath, rename, rm, symlink, writeFile } from "node:fs/promises";
import path from "node:path";
import { randomUUID } from "node:crypto";
import { execFile } from "node:child_process";
import { promisify } from "node:util";
import fs from "node:fs";
import { syncBuiltinESMExports } from "node:module";
import {
  GUEST_MANAGED_ROOT_MARKER,
  inspectGuestDestination,
  prepareGuestDestination,
} from "../src/guest-destination.mjs";
import { PROJECT_IDENTITY_LOCK_NAME } from "../src/project-identity-lock.mjs";
import { inspectGuestStateRoot, prepareGuestStateRoot } from "../src/guest-state.mjs";
import {
  compareGuestTrustPin,
  readGuestTrustPin,
  writeGuestTrustPin,
} from "../src/guest-trust.mjs";
import { generateIdentity } from "../src/identity.mjs";
import { cleanup, temporaryRoot } from "./helpers.mjs";

test("Guest inspect is read-only and prepare claims only an empty absolute destination", async () => {
  const root = await temporaryRoot();
  try {
    const destination = path.join(root, "TeamForge Projects");
    const inspected = await inspectGuestDestination({ destinationRoot: destination });
    assert.equal(inspected.state, "available");
    await assert.rejects(() => readFile(path.join(destination, GUEST_MANAGED_ROOT_MARKER)));

    const prepared = await prepareGuestDestination({ destinationRoot: destination });
    assert.equal(prepared.state, "managed");
    assert.equal(prepared.projects.length, 0);
    assert.equal(JSON.parse(await readFile(path.join(destination, GUEST_MANAGED_ROOT_MARKER), "utf8")).schemaVersion, 1);

    const unrelated = path.join(root, "family-photos");
    await mkdir(unrelated);
    await writeFile(path.join(unrelated, "keep.txt"), "do not overwrite\n");
    await assert.rejects(
      () => prepareGuestDestination({ destinationRoot: unrelated }),
      { code: "destination_contains_unmanaged_content" },
    );
    assert.equal(await readFile(path.join(unrelated, "keep.txt"), "utf8"), "do not overwrite\n");
    await assert.rejects(() => readFile(path.join(unrelated, GUEST_MANAGED_ROOT_MARKER)));

    await assert.rejects(
      () => inspectGuestDestination({ destinationRoot: path.join(destination, "nested"), forbiddenRoots: [destination] }),
      { code: "destination_overlaps_runtime" },
    );
  } finally {
    await cleanup(root);
  }
});

test("Guest destination accepts the exact Windows Project identity fence and rejects modified fence content", async () => {
  const root = await temporaryRoot();
  try {
    const destination = path.join(root, "projects");
    await prepareGuestDestination({ destinationRoot: destination });

    const projectUuid = randomUUID().toLowerCase();
    const metadataRoot = path.join(destination, projectUuid, "metadata");
    await mkdir(metadataRoot, { recursive: true });
    await writeFile(path.join(metadataRoot, "project.json"), `${JSON.stringify({
      schemaVersion: 1,
      productVersion: "0.5.1",
      projectId: "guest-retry-regression",
      projectUuid,
      createdAtUnixMs: Date.now(),
    }, null, 2)}\n`, "utf8");

    const fencePath = path.join(destination, PROJECT_IDENTITY_LOCK_NAME);
    const fence = {
      schemaVersion: 2,
      kind: "teamforge-project-identity-lock-fence",
      mechanism: "windows-named-pipe",
    };
    await writeFile(fencePath, `${JSON.stringify(fence, null, 2)}\n`, "utf8");

    const inspected = await inspectGuestDestination({ destinationRoot: destination });
    assert.equal(inspected.state, "managed");
    assert.deepEqual(inspected.projects, [{ projectId: "guest-retry-regression", projectUuid }]);

    await writeFile(fencePath, `${JSON.stringify({ ...fence, unexpected: true }, null, 2)}\n`, "utf8");
    await assert.rejects(
      () => inspectGuestDestination({ destinationRoot: destination }),
      { code: "destination_contains_unmanaged_content" },
    );
  } finally {
    await cleanup(root);
  }
});

test("Guest destination and state reject redirected roots", async (context) => {
  const root = await temporaryRoot();
  try {
    const target = path.join(root, "target");
    const redirected = path.join(root, "redirected");
    await mkdir(path.join(target, "nested"), { recursive: true });
    try {
      await symlink(target, redirected, process.platform === "win32" ? "junction" : "dir");
    } catch (error) {
      if (["EPERM", "EACCES", "ENOTSUP"].includes(error.code)) {
        context.skip(`Filesystem link creation unavailable: ${error.code}`);
        return;
      }
      throw error;
    }
    await assert.rejects(
      () => inspectGuestDestination({ destinationRoot: redirected }),
      { code: "unsafe_guest_destination" },
    );
    await assert.rejects(
      () => inspectGuestStateRoot({ stateRoot: redirected }),
      { code: "unsafe_guest_state_root" },
    );
    await assert.rejects(
      () => inspectGuestDestination({ destinationRoot: path.join(redirected, "nested") }),
      { code: "unsafe_guest_destination" },
    );
    await assert.rejects(
      () => inspectGuestStateRoot({ stateRoot: path.join(redirected, "nested") }),
      { code: "unsafe_guest_state_root" },
    );
  } finally {
    await cleanup(root);
  }
});

test("Windows Guest roots reject UNC, device namespaces, ambiguous suffixes, and reserved segments", async (context) => {
  if (process.platform !== "win32") {
    context.skip("Windows path namespace regression.");
    return;
  }
  const root = await temporaryRoot();
  try {
    const unsafeDestinations = [
      "\\\\localhost\\C$\\TeamForge Projects",
      "\\\\?\\C:\\TeamForge Projects",
      path.join(root, "Runtime."),
      path.join(root, "Runtime "),
      path.join(root, "CON", "Projects"),
      `${root}\\\\Projects`,
    ];
    for (const destinationRoot of unsafeDestinations) {
      await assert.rejects(
        () => inspectGuestDestination({ destinationRoot }),
        { code: "unsafe_guest_destination" },
      );
    }
    await assert.rejects(
      () => inspectGuestStateRoot({ stateRoot: "\\\\localhost\\C$\\TeamForge\\Launcher" }),
      { code: "unsafe_guest_state_root" },
    );
    await assert.rejects(
      () => inspectGuestStateRoot({ stateRoot: path.join(root, "LPT1", "Launcher") }),
      { code: "unsafe_guest_state_root" },
    );
  } finally {
    await cleanup(root);
  }
});

test("Guest trust with a non-directory store returns invalid instead of leaking an ENOTDIR error", async () => {
  const root = await temporaryRoot();
  try {
    const projectUuid = randomUUID().toLowerCase();
    await writeFile(path.join(root, "trust"), "not a directory");
    const result = await readGuestTrustPin(root, projectUuid);
    assert.equal(result.state, "invalid");
    assert.equal(result.pin, null);
    // The path remains part of the internal read result contract; inspect()
    // only surfaces trustState, not this internal destination.
    assert.equal(result.destination, path.join(root, "trust", projectUuid + ".json"));
  } finally {
    await cleanup(root);
  }
});

test("Guest trust rejects a redirected trust directory for reads and writes", async (context) => {
  const root = await temporaryRoot();
  try {
    const stateRoot = path.join(root, "guest");
    const outside = path.join(root, "outside");
    await mkdir(stateRoot);
    await mkdir(outside);
    const projectUuid = randomUUID().toLowerCase();
    const ownerKeyId = generateIdentity("Owner").keyId;
    const publisherKeyId = generateIdentity("Publisher").keyId;
    await writeGuestTrustPin(outside, { projectUuid, ownerKeyId, publisherKeyId });
    try {
      await symlink(path.join(outside, "trust"), path.join(stateRoot, "trust"),
        process.platform === "win32" ? "junction" : "dir");
    } catch (error) {
      if (["EPERM", "EACCES", "ENOTSUP"].includes(error.code)) {
        context.skip(`Filesystem link creation unavailable: ${error.code}`);
        return;
      }
      throw error;
    }
    assert.equal((await readGuestTrustPin(stateRoot, projectUuid)).state, "invalid");
    const otherProjectUuid = randomUUID().toLowerCase();
    await assert.rejects(
      () => writeGuestTrustPin(stateRoot, { projectUuid: otherProjectUuid, ownerKeyId, publisherKeyId }),
      { code: "unsafe_guest_trust_root" },
    );
    assert.equal((await readGuestTrustPin(outside, otherProjectUuid)).state, "missing");
  } finally {
    await cleanup(root);
  }
});

test("Guest trust never follows a symlink to an otherwise valid saved pin", async (context) => {
  const root = await temporaryRoot();
  try {
    const projectUuid = randomUUID().toLowerCase();
    const owner = generateIdentity("Owner");
    const publisher = generateIdentity("Publisher");
    const { destination } = await writeGuestTrustPin(root, {
      projectUuid, ownerKeyId: owner.keyId, publisherKeyId: publisher.keyId,
    });
    const target = `${destination}.saved`;
    await rename(destination, target);
    try {
      await symlink(target, destination, "file");
    } catch (error) {
      if (["EPERM", "EACCES", "ENOTSUP"].includes(error.code)) {
        context.skip(`Filesystem link creation unavailable: ${error.code}`);
        return;
      }
      throw error;
    }
    assert.equal((await readGuestTrustPin(root, projectUuid)).state, "invalid");
    await rm(destination);
    await rename(target, destination);
    assert.equal((await readGuestTrustPin(root, projectUuid)).state, "valid");
  } finally {
    await cleanup(root);
  }
});

test("Guest trust is state-root scoped, exact-bound, and corrupt data never auto-trusts", async () => {
  const root = await temporaryRoot();
  try {
    const destination = path.join(root, "projects");
    const stateRoot = path.join(root, "launcher-state");
    await prepareGuestDestination({ destinationRoot: destination });
    const state = await prepareGuestStateRoot({ stateRoot, destinationRoot: destination });
    const projectUuid = randomUUID().toLowerCase();
    const owner = generateIdentity("Owner");
    const publisher = generateIdentity("Publisher");
    assert.equal((await readGuestTrustPin(state.guestRoot, projectUuid)).state, "missing");
    const saved = await writeGuestTrustPin(state.guestRoot, {
      projectUuid,
      ownerKeyId: owner.keyId,
      publisherKeyId: publisher.keyId,
    });
    const record = await readGuestTrustPin(state.guestRoot, projectUuid);
    assert.equal(compareGuestTrustPin(record, {
      projectUuid, ownerKeyId: owner.keyId, publisherKeyId: publisher.keyId,
    }), "match");
    assert.equal(compareGuestTrustPin(record, {
      projectUuid, ownerKeyId: owner.keyId, publisherKeyId: generateIdentity("Other").keyId,
    }), "mismatch");
    assert.throws(() => compareGuestTrustPin(record, {
      projectUuid, ownerKeyId: generateIdentity("Wrong Owner").keyId, publisherKeyId: publisher.keyId,
    }), { code: "untrusted_owner" });
    assert.equal(saved.destination.startsWith(`${state.guestRoot}${path.sep}`), true);
    assert.equal(saved.destination.startsWith(`${destination}${path.sep}`), false);
    const replacementPublisher = generateIdentity("Replacement Publisher");
    await writeGuestTrustPin(state.guestRoot, {
      projectUuid,
      ownerKeyId: owner.keyId,
      publisherKeyId: replacementPublisher.keyId,
    });
    assert.equal((await readGuestTrustPin(state.guestRoot, projectUuid)).pin.publisherKeyId,
      replacementPublisher.keyId);
    const wrongProjectPin = JSON.parse(await readFile(saved.destination, "utf8"));
    wrongProjectPin.projectUuid = randomUUID().toLowerCase();
    await writeFile(saved.destination, `${JSON.stringify(wrongProjectPin, null, 2)}\n`, "utf8");
    await assert.rejects(
      () => readGuestTrustPin(state.guestRoot, projectUuid),
      { code: "guest_trust_project_conflict" },
    );
    await writeGuestTrustPin(state.guestRoot, {
      projectUuid,
      ownerKeyId: owner.keyId,
      publisherKeyId: replacementPublisher.keyId,
    });
    await writeFile(saved.destination, "{damaged", "utf8");
    assert.equal((await readGuestTrustPin(state.guestRoot, projectUuid)).state, "invalid");
    await writeFile(saved.destination, `${JSON.stringify(record.pin)}${" ".repeat(16_384)}`, "utf8");
    assert.equal((await readGuestTrustPin(state.guestRoot, projectUuid)).state, "invalid");
  } finally {
    await cleanup(root);
  }
});

test("Guest initialization waits for an in-flight marker and preserves the winning root ID", {timeout:15000}, async t => {
  const root = await temporaryRoot();
  const destination = path.join(await realpath(root),"projects");
  let release, reached;
  const gate = new Promise(resolve => { release = resolve; });
  const atLink = new Promise(resolve => { reached = resolve; });
  const original = fs.promises.link;
  const originalRead = fs.promises.readdir;
  let held = false, observed = 0, first, second, watchdog;
  try {
    t.mock.method(fs.promises,"link",async (source,target) => {
      if (!held && path.basename(target) === GUEST_MANAGED_ROOT_MARKER && path.relative(destination,path.dirname(target)) === "") {
        held = true; reached(); await gate;
      }
      return original(source,target);
    });
    t.mock.method(fs.promises,"readdir",async (candidate,...args) => {
      const entries = await originalRead(candidate,...args);
      if (held && path.relative(destination,candidate) === "" && ++observed === 2) release();
      return entries;
    });
    syncBuiltinESMExports();
    first = prepareGuestDestination({destinationRoot:destination});
    await Promise.race([atLink, first.then(()=>assert.fail("marker was not intercepted"))]);
    second = prepareGuestDestination({destinationRoot:destination});
    const inspection = inspectGuestDestination({destinationRoot:destination});
    const settled = Promise.allSettled([first,second,inspection]);
    // Release only after both competing calls actually enumerate the folder.
    // The watchdog prevents a broken fixture from retaining its own process.
    watchdog = setTimeout(release,1000);
    const results = await settled;
    assert.ok(observed >= 2);
    for (const result of results) assert.equal(result.status,"fulfilled",String(result.reason));
    const ids = results.map(result=>result.value.marker.rootId);
    assert.equal(new Set(ids).size,1);
    assert.deepEqual(await readdir(destination),[GUEST_MANAGED_ROOT_MARKER]);
  } finally {
    clearTimeout(watchdog);
    release(); await Promise.allSettled([first,second]);
    t.mock.restoreAll();syncBuiltinESMExports();await cleanup(root);
  }
});

test("parallel Guest processes share one root identity without leftover staged files", {timeout:60000}, async t=>{
  const root = await temporaryRoot();
  t.after(()=>cleanup(root));
  const destination = path.join(root,"parallel");
  const url=new URL("../src/guest-destination.mjs",import.meta.url).href;
  const script=`import {prepareGuestDestination} from ${JSON.stringify(url)}; const r=await prepareGuestDestination({destinationRoot:process.argv[1]}); console.log(r.marker.rootId);`;
  const run=()=>promisify(execFile)(process.execPath,["--input-type=module","-e",script,destination],{timeout:15000,windowsHide:true,encoding:"utf8"});
  const results=await Promise.allSettled(Array.from({length:8},run));
  for(const result of results) assert.equal(result.status,"fulfilled",String(result.reason));
  const marker=JSON.parse(await readFile(path.join(destination,GUEST_MANAGED_ROOT_MARKER),"utf8"));
  for(const result of results) assert.equal(result.value.stdout.trim(),marker.rootId);
  assert.deepEqual(await readdir(destination),[GUEST_MANAGED_ROOT_MARKER]);
});

test("Guest initialization interruption refuses abandoned staging and preserves all files", {timeout:15000}, async t=>{
  const root=await temporaryRoot();t.after(()=>cleanup(root));
  const destination=path.join(root,"interrupted");
  const url=new URL("../src/guest-destination.mjs",import.meta.url).href;
  const script=`import fs from "node:fs"; import {syncBuiltinESMExports} from "node:module"; fs.promises.link=async()=>process.exit(97); syncBuiltinESMExports(); const {prepareGuestDestination}=await import(${JSON.stringify(url)}); await prepareGuestDestination({destinationRoot:process.argv[1]});`;
  await assert.rejects(promisify(execFile)(process.execPath,["--input-type=module","-e",script,destination],{timeout:10000,windowsHide:true}),{code:97});
  const entries=await readdir(destination);
  assert.equal(entries.length,1);
  assert.notEqual(entries[0],GUEST_MANAGED_ROOT_MARKER);
  const staged=path.join(destination,entries[0]);
  const bytes=await readFile(staged);
  await assert.rejects(prepareGuestDestination({destinationRoot:destination}),{code:"destination_contains_unmanaged_content"});
  assert.deepEqual(await readFile(staged),bytes);
  assert.deepEqual(await readdir(destination),entries);
  // A foreign file must never become admissible just by resembling staging.
  await writeFile(path.join(destination,"keep.txt"),"user content");
  await assert.rejects(inspectGuestDestination({destinationRoot:destination}),{code:"destination_contains_unmanaged_content"});
  assert.equal(await readFile(path.join(destination,"keep.txt"),"utf8"),"user content");
});

test("Guest marker publication failure cleans only its own staging file", async t=>{
  const root=await temporaryRoot();
  const destination=path.join(root,"projects");
  try {
    t.mock.method(fs.promises,"link",async()=>{throw Object.assign(new Error("fixture denied"),{code:"EPERM"});});
    syncBuiltinESMExports();
    await assert.rejects(prepareGuestDestination({destinationRoot:destination}),{code:"EPERM"});
    assert.deepEqual(await readdir(destination),[]);
  } finally {
    t.mock.restoreAll();syncBuiltinESMExports();await cleanup(root);
  }
});

test("Guest late foreign content remains rejected without rolling back published identity", async t=>{
  const root=await temporaryRoot();
  const destination=path.join(await realpath(root),"projects");
  const foreign=path.join(destination,"keep.txt");
  const markerPath=path.join(destination,GUEST_MANAGED_ROOT_MARKER);
  const original=fs.promises.link;
  let injected=false;
  try {
    t.mock.method(fs.promises,"link",async (source,target)=>{
      if(path.basename(target)===GUEST_MANAGED_ROOT_MARKER && path.relative(destination,path.dirname(target))==="" && !injected){
        injected=true;
        await writeFile(foreign,"user content");
      }
      return original(source,target);
    });
    syncBuiltinESMExports();
    await assert.rejects(prepareGuestDestination({destinationRoot:destination}),{code:"destination_contains_unmanaged_content"});
    assert.equal(injected,true);
    const published=await readFile(markerPath,"utf8");
    await assert.rejects(inspectGuestDestination({destinationRoot:destination}),{code:"destination_contains_unmanaged_content"});
    assert.equal(await readFile(foreign,"utf8"),"user content");
    assert.equal(await readFile(markerPath,"utf8"),published);
    assert.deepEqual((await readdir(destination)).sort(),[GUEST_MANAGED_ROOT_MARKER,"keep.txt"].sort());
    // Explicitly remove only the synthetic test file to simulate user review.
    await rm(foreign);
    assert.equal((await prepareGuestDestination({destinationRoot:destination})).marker.rootId,JSON.parse(published).rootId);
  } finally {
    t.mock.restoreAll();syncBuiltinESMExports();await cleanup(root);
  }
});
