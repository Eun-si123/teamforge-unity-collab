import { mkdtemp, mkdir, writeFile, rm, symlink } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { buildHostPackageInventory, hostPackageInventorySha256 } from "./release-host-package-inventory.mjs";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import test from "node:test";
import { assertVerifiedActiveLaunchFailureContract, assertVerifiedActiveLaunchWiringContract, removeCSharpStringsAndComments, validateCSharpSource } from "./release-csharp-contract.mjs";

const root = resolve(".");
const file = resolve(root, "Fixture.cs");
test("release C# contract accepts delimiters in strings, comments, and nested independent fields", () => {
  const source = 'class A { public int x; class B { public int x; } string s = @"{[ "" ]"; /* } */ }';
  assert.doesNotThrow(() => validateCSharpSource(source, file, root));
  assert.equal(removeCSharpStringsAndComments(source).length, source.length);
});
test("release C# contract preserves every diagnostic family", () => {
  for (const [source, expected] of [
    ["class A { ) }", /Unbalanced delimiter in Fixture.cs/],
    ["class A {", /Unclosed delimiter in Fixture.cs/],
    ['class A { string s = "unterminated', /Unterminated C# lexical construct/],
    ["class A { public int x; public int x; }", /Duplicate public field A.x in Fixture.cs/],
    ["// UnityEngine.Object.GetInstanceID\n", /Cross-editor ID must not use Instance ID/],
    ["class A { void F(){ UnityEditor.Progress.Start(); } }", /Unexpected Unity Progress API lifecycle/],
  ]) assert.throws(() => validateCSharpSource(source, file, root), expected);
});


test("the exact source Active-launch failure path satisfies the packaged safety contract", () => {
  const source = readFileSync(resolve(root, "launcher/src/TeamForge.Launcher/MainWindow.UnityLaunch.cs"), "utf8");
  assert.doesNotThrow(() => assertVerifiedActiveLaunchFailureContract(source));
  assert.doesNotThrow(() => assertVerifiedActiveLaunchFailureContract(source.replace("Unity could not open the verified Active project safely. Receive it again before retrying.", "Could not safely open the project.")));
  const changes = [
    ["? safeDetail", "? exception.Message"],
    ['ShowFailure(status, "unity_open_failed", safeDetail);', 'ShowFailure(status, "unity_open_failed", exception.Message);'],
    ['ShowFailure(status, "unity_open_failed", safeDetail);', '// ShowFailure(status, "unity_open_failed", safeDetail);'],
    ["var safeDetail = DiagnosticHistory.Redact(exception.Message, _pendingAccessCode, AccessCodeBox.Password);", "var safeDetail = exception.Message;"],
    ["InvalidateReadyProject();\n                var status", "var status"],
    ["ClearPendingAccessCode();\n                InvalidateReadyProject();\n                var status", "InvalidateReadyProject();\n                var status"],
    ['"Unity could not open the verified Active project safely. Receive it again before retrying."', 'exception.Message'],
    ["// Keep fail-closed cleanup even if failure presentation throws.\n                ClearPendingAccessCode();", "// Keep fail-closed cleanup even if failure presentation throws."],
  ];
  // Modify only the verified Active path: a different offline launch handler
  // may legitimately have the same diagnostic method name.
  const start = source.indexOf("private async Task TryOpenUnityAsync()");
  const end = source.indexOf("private void ShowMissingUnityEditor(", start);
  const body = source.slice(start, end).replace(/\r\n/g,"\n");
  for (const [before, after] of changes) {
    assert(body.includes(before), "negative control must change the real source: " + before);
    const mutated = source.slice(0, start) + body.replace(before, after) + source.slice(end);
    assert.throws(() => assertVerifiedActiveLaunchFailureContract(mutated), /WP4 Active launch failure/);
  }
});

test("online launch contract follows the shared lease and rejects missing invariants", () => {
  const window = readFileSync(resolve(root, "launcher/src/TeamForge.Launcher/MainWindow.UnityLaunch.cs"), "utf8");
  const policy = readFileSync(resolve(root, "launcher/src/TeamForge.Launcher.Core/UnityLaunchPolicy.Remembered.cs"), "utf8");
  const storage = readFileSync(resolve(root, "launcher/src/TeamForge.Launcher.Core/WindowsPrivateStorage.GuestLaunch.cs"), "utf8");
  const sources = [window, policy, storage];
  assert.doesNotThrow(() => assertVerifiedActiveLaunchWiringContract(...sources));
  for (const [index, before, after] of [
    [0, "UnityLaunchPolicy.CommitOnlineWindowsAsync(launchProject", "SkipCommit(launchProject"],
    [0, "Process.Start, InspectLocalAsync, WindowsPrivateStorage.AcquireGuestLaunchLease", "StartFake, InspectLocalAsync, WindowsPrivateStorage.AcquireGuestLaunchLease"],
    [0, "!started && !startupOutcomeUnknown && launchProject is not null", "!started && launchProject is not null"],
    [0, "startupOutcomeUnknown = true;", "startupOutcomeUnknown = false;"],
    [1, "using var lease = acquire(selected, stateRoot);", "var lease = acquire(selected, stateRoot);"],
    [1, "descriptor != expectedDescriptor || (online is not null && !isCurrent)", "descriptor != expectedDescriptor"],
    [1, "online.HandoffSha256", "null"],
    [1, "CreateUnityOpenStartInfo(editor, online, authenticationToken, prepared)", "CreateUnityOpenStartInfo(editor, online, null, prepared)"],
    [1, "lease.ReserveAndStart(selected, descriptor, info, start)", "start(info)"],
    [1, "info.Environment.Remove(GuestAuthenticationEnvironmentVariable);", "/* no cleanup */"],
    [2, "stream.Flush(flushToDisk: true);", "stream.Flush();"],
  ]) {
    assert(sources[index].includes(before), "negative control must match current source: " + before);
    const mutated = sources.slice();
    mutated[index] = mutated[index].replace(before, after);
    assert.throws(() => assertVerifiedActiveLaunchWiringContract(...mutated), /WP4/);
  }
});

test("current Unity diagnostic source contract rejects removed or commented full-header redaction", async () => {
  const { assertUnityDiagnosticRedactionContract } = await import("./release-csharp-contract.mjs");
  const source = readFileSync(resolve(root, "unity-package/com.eunsung.teamforge/Editor/UX/TeamForgeRecoveryUx.cs"), "utf8");
  assert.doesNotThrow(() => assertUnityDiagnosticRedactionContract(source));
  for (const [before,after] of [
    ['result.Replace(token, "[redacted]")','result.Replace(token, token)'],
    ['result = Regex.Replace(result, @"(?i)(?<![A-Za-z0-9])(authorization','// result = Regex.Replace(result, @"(?i)(?<![A-Za-z0-9])(authorization'],
    ['(authorization[ ', '(authorization-bearer[ '],
    ['(?:set-cookie|cookie)', '(?:set-cookie)'],
    ['private[-_ ]?key|api[-_ ]?key', 'private[-_ ]?key'],
    ['=> Bound(RedactCredentials(value));','=> Bound(value);'],
  ]) {
    assert(source.includes(before));
    assert.throws(() => assertUnityDiagnosticRedactionContract(source.replace(before,after)), /WP5 Unity/);
  }
});

test("current Hierarchy Transform admission source contract rejects missing size update and rollback", async () => {
  const { assertHierarchyTransformAdmissionContract } = await import("./release-source-contract.mjs");
  const authority = readFileSync(resolve(root, "server/src/session-authority.mjs"), "utf8");
  const model = readFileSync(resolve(root, "server/src/hierarchy-model.mjs"), "utf8");
  assert.doesNotThrow(() => assertHierarchyTransformAdmissionContract(authority,model));
  for (const [before,after] of [
    ["setHierarchyRecordTransform(session, hierarchyRecord, {","//setHierarchyRecordTransform(session, hierarchyRecord, {"],
    ["hierarchySnapshotBytes > hierarchyBudget","hierarchySnapshotBytes > Infinity"],
    ["setHierarchyRecordTransform(session, hierarchyRecord, previousHierarchyTransform);","/* no rollback */"],
  ]) {
    assert(authority.includes(before));
    assert.throws(() => assertHierarchyTransformAdmissionContract(authority.replace(before,after),model), /Accepted Transform/);
  }
  for (const [before,after] of [
    ["record.localPosition = transform.localPosition;", "record.localPosition = record.localPosition;"],
    ["memo.bytes += recordTransformByteLength(record) - before;", "memo.bytes += 0;"],
    ["else if (memo) hierarchyAdmissionMemo.delete(session);", "/* memo remains stale */"],
  ]) {
    assert(model.includes(before));
    assert.throws(() => assertHierarchyTransformAdmissionContract(authority,model.replace(before,after)), /Hierarchy transform/);
  }
});

test("current Unity test invocation contract rejects stale paths or weakened XML checks", async () => {
  const { assertFreshUnityResultContract } = await import("./release-source-contract.mjs");
  const source = readFileSync(resolve(root, "scripts/teamforge.ps1"), "utf8");
  assert.doesNotThrow(() => assertFreshUnityResultContract(source));
  for (const [before,after] of [
    ["[guid]::NewGuid().ToString('N')","'shared'"],
    ["Assert-UnityEditModeResult $results", "# Assert-UnityEditModeResult $results"],
    ["$summary[$attribute] -ne $observed[$attribute]", "$false"],
    ["$summary.passed -eq 0", "$false"],
    ["$exitCode -ne 0", "$false"],
  ]) {
    assert(source.includes(before));
    assert.throws(() => assertFreshUnityResultContract(source.replace(before,after)), /Unity test/);
  }
});


test("current Unity release source contract controls exercise all audited invariants", async () => {
  const { readdirSync } = await import("node:fs");
  const contracts = await import("./release-source-contract.mjs");
  const read = p => readFileSync(resolve(root, p), "utf8");
  const editor = "unity-package/com.eunsung.teamforge/Editor/";
  // A service is one class in several files.
  const all = (dir, name) => readdirSync(resolve(root, editor + dir)).filter(n => n.startsWith(name + ".") && n.endsWith(".cs")).sort()
    .map(n => read(`${editor}${dir}/${n}`)).join("\n");
  const sources = {
    unityConnectionService: read(editor + "Connection/TeamForgeConnectionService.cs"),
    unityHierarchyService: all("HierarchySync", "TeamForgeHierarchySyncService"),
    unityTransformService: all("TransformSync", "TeamForgeTransformSyncService"),
    unityPresenceService: read(editor + "Presence/TeamForgePresenceService.cs"),
    unityJoinCode: read(editor + "UX/TeamForgeJoinCode.cs"),
    unityHomeWindow: read(editor + "UX/TeamForgeHomeWindow.cs"),
    unityWindow: read(editor + "UI/TeamForgeWindow.cs"),
    unityQuickStartSummary: read(editor + "UX/TeamForgeQuickStartUtility.cs"),
    unityIdentityAuthorityAuditTests: read("unity-package/com.eunsung.teamforge/Tests/Editor/TeamForgeIdentityAuthorityAuditTests.cs"),
  };
  const checks = {
    1227: src => contracts.assertHostReloadWiring(src.unityConnectionService),
    1358: src => contracts.assertHierarchyOutInitialization(src.unityHierarchyService),
    1383: src => contracts.assertCanonicalSelectionRearm(src.unityTransformService),
    1492: src => contracts.assertPresenceIdentityGate(src.unityPresenceService),
    1606: src => contracts.assertJoinCodeNoCredentialSerialization(src.unityJoinCode),
    1647: src => contracts.assertHomeSnapshotReadiness(src.unityHomeWindow),
    1687: src => contracts.assertBootstrapStateSummary(src.unityWindow, src.unityQuickStartSummary),
    1794: src => contracts.assertHierarchyFixtureRestore(src.unityIdentityAuthorityAuditTests),
  };
  for (const check of Object.values(checks)) check(sources);
  const negatives = [
    [1227,"unityConnectionService","AssemblyReloadEvents.beforeAssemblyReload += BeforeAssemblyReload;",""],
    [1227,"unityConnectionService","TeamForgeHostFlow.PrepareOwnedHostAcrossAssemblyReload();",""],
    [1358,"unityHierarchyService","EnsureAndApplyObjectCore(state, out target, out error, applyTransform, false);","EnsureAndApplyObjectCore(state, out target, out error, false, false);"],
    [1358,"unityHierarchyService","bool primePrefabChildScale = false)\n        {\n            target = null;\n            error = string.Empty;","bool primePrefabChildScale = false)\n        {\n            target = null;"],
    [1383,"unityTransformService","MatchesAuthoritativeSelection(candidate.SceneId, candidateObjectId, state))","true)"],
    [1383,"unityTransformService","TrackAcceptedSelection(acceptedSelection);",""],
    [1383,"unityTransformService","using (FocusOn(PrimaryTarget)) BeginTrackingTarget(selected, _wasConnected);",""],
    [1383,"unityTransformService","TrackSecondarySelection(selected, _wasConnected);",""],
    [1492,"unityPresenceService","== cached.SceneId && IsCurrentIdentity(objectId))","== cached.SceneId)"],
    [1492,"unityPresenceService","return IsCurrentIdentity(objectId) && TeamForgeObjectIdentity.TryResolveGameObject","return TeamForgeObjectIdentity.TryResolveGameObject"],
    [1492,"unityPresenceService","!TeamForgeHierarchyIdentityRegistry.IsLogicalId(objectId) ||","true ||"],
    [1606,"unityJoinCode","public string format = TeamForgeJoinCode.Format;","public string privateKey; public string format = TeamForgeJoinCode.Format;"],
    [1606,"unityJoinCode","JsonUtility.ToJson(payload, false)","JsonUtility.ToJson(settings, false)"],
    [1647,"unityHomeWindow","else if (!snapshotReady)","else if (snapshotReady)"],
    [1647,"unityHomeWindow","TeamForgeHierarchySyncService.SnapshotReady, TeamForgeHierarchySyncService.StatusSummary","true, TeamForgeHierarchySyncService.StatusSummary"],
    [1687,"unityWindow","_projectBootstrapValue.text = TeamForgeQuickStartUtility.ProjectBootstrapSummary(","_projectBootstrapValue.text = OtherSummary("],
    [1687,"unityQuickStartSummary","return \"No verified baseline has been published.\";","return \"Ready\";"],
    [1687,"unityQuickStartSummary","no direct Seed is online","a direct Seed is online"],
    [1794,"unityIdentityAuthorityAuditTests","\"_scanScheduled\");","\"_unrelated\");"],
    [1794,"unityIdentityAuthorityAuditTests","RestoreFields(_hierarchyFields);",""],
  ];
  for (const [line,key,before,after] of negatives) {
    assert(sources[key].includes(before), "negative fixture must modify real source: " + key);
    assert.throws(() => checks[line]({...sources, [key]: sources[key].replaceAll(before,after)}), {name:"AssertionError"});
  }
});

test("Presence cross-Scene fixture requires saved source and safe restoration", async () => {
  const { assertPresenceFixtureSceneSafety } = await import("./release-source-contract.mjs");
  const source = readFileSync(resolve(root, "unity-package/com.eunsung.teamforge/Tests/Editor/TeamForgePresenceSafetyTests.cs"), "utf8");
  assert.doesNotThrow(() => assertPresenceFixtureSceneSafety(source));
  for (const [before,after] of [
    ["if (open.isDirty) Assert.Ignore", "if (false) Assert.Ignore"],
    ["previousScene.rootCount == 0", "true"],
    ["replaceEmptyUntitled ? NewSceneMode.Single : NewSceneMode.Additive", "NewSceneMode.Additive"],
    ["Assert.That(EditorSceneManager.SaveScene(source, sourcePath), Is.True);", ""],
    ["if (previousScene.IsValid() && previousScene.isLoaded) SceneManager.SetActiveScene(previousScene);", ""],
  ]) {
    assert(source.includes(before));
    assert.throws(() => assertPresenceFixtureSceneSafety(source.replace(before,after)), { name:"AssertionError" });
  }
});

test("baseline storage isolation permits only existing bounded Session I/O owners", async () => {
  const { readdirSync } = await import("node:fs");
  const { assertServerFilesystemContract, assertBoundedLiveMediaContract } = await import("./release-source-contract.mjs");
  const dir = "server/src/";
  const read = name => readFileSync(resolve(root,dir+name+".mjs"), "utf8");
  for (const f of readdirSync(resolve(root,dir)).filter(n=>n.endsWith(".mjs"))) {
    assertServerFilesystemContract(dir+f, readFileSync(resolve(root,dir+f),"utf8"));
  }
  for (const [name,extra] of [
    ["project-coordinator-core", '\nimport { open } from "node:fs/promises";'],
    ["durable-session-runtime", '\nimport { writeFile } from "node:fs/promises";'],
    ["lifecycle-child", '\nconst fs = await import("node:fs");'],
    ["media-store", '\nwriteFile("unscoped", "fixture");'],
  ]) assert.throws(()=>assertServerFilesystemContract(dir+name+".mjs",read(name)+extra), {name:"AssertionError"});
  const inputs = ["media-store","session-authority","teamforge-server","asset-media"].map(read);
  assert.doesNotThrow(()=>assertBoundedLiveMediaContract(...inputs));
  for(const [index,before,after] of [
    [0,'upload.hash.digest("hex") !== sha256','false'],
    [0,"upload.received + bytes.length > upload.size","false"],
    [1,'if (message.userId !== connection.userId) return refuse("asset_media_identity_mismatch"','if (false) return refuse("asset_media_identity_mismatch"'],
    [2,'chunk.sha256 !== message.sha256','false'],
    [2,"file ? session.mediaStore.read","true ? session.mediaStore.read"],
    [3,"bytes > maxAssetMediaSessionBytes","false"],
  ]) {
    assert(inputs[index].includes(before));
    const mutated=inputs.slice();mutated[index]=mutated[index].replace(before,after);
    assert.throws(()=>assertBoundedLiveMediaContract(...mutated),{name:"AssertionError"},before);
  }
});

test("release source inventory passes the real staging privacy guard before building binaries", async () => {
  const { sourceSpecs, excludedSourceDirectories, assertReleaseTextPrivacy } = await import("./release-stage-source-contract.mjs");
  const { existsSync, lstatSync, readdirSync } = await import("node:fs");
  const { join, relative, sep } = await import("node:path");
  let scanned = 0;
  function inspect(file) {
    const name = relative(root,file).split(sep).join("/");
    // Package-only generated content is verified by the actual staging step.
    if (name === "launcher/win-x64" || name === "unity-package/com.eunsung.teamforge/Runtime~") return;
    const info=lstatSync(file);
    assert(!info.isSymbolicLink(), "Release source must not include symlinks: " + name);
    if (info.isDirectory()) {
      for (const entry of readdirSync(file,{withFileTypes:true})) {
        if (entry.isDirectory() && excludedSourceDirectories.has(entry.name)) continue;
        inspect(join(file,entry.name));
      }
    } else if (info.isFile() && info.size < 5_000_000 && /\.(?:cs|json|md|mjs|js|ps1|cmd|sh|txt|xml|props|targets|csproj|sln|yaml|yml)$/iu.test(name)) {
      assertReleaseTextPrivacy(name,readFileSync(file,"utf8"));
      scanned++;
    }
  }
  for (const spec of sourceSpecs) {
    if (spec === "launcher/win-x64") continue;
    assert(existsSync(resolve(root,spec)), "Missing staged source spec: " + spec);
    inspect(resolve(root,spec));
  }
  assert(scanned > 100, "No meaningful release source scan was performed.");
  for (const sample of [
    ["", "home", "fixture", "project"].join("/"),
    ["", "Users", "fixture", "project"].join("/"),
    ["C:", "Users", "fixture", "project"].join("\\"),
    ["-----BEGIN ", "PRIVATE KEY-----"].join(""),
  ]) assert.throws(()=>assertReleaseTextPrivacy("fixture.txt",sample),{name:"AssertionError"});
});


async function hostPackageFixture(t) {
  const root = await mkdtemp(path.join(os.tmpdir(), "tf-host-package-"));
  t.after(() => rm(root, { recursive: true, force: true }));
  async function put(relative, content) {
    const file = path.join(root, relative);
    await mkdir(path.dirname(file), { recursive: true });
    await writeFile(file, content);
  }
  await put("package.json", JSON.stringify({ name: "com.eunsung.teamforge", version: "0.5.1" }));
  await put("Runtime~/runtime-manifest.json", "{}");
  await put("Editor/Plugin.cs", "public class Plugin {}");
  return { root, put };
}

test("pre-compile inventory ignores the same development files as stage and retains runtime ws", async t => {
  const { root, put } = await hostPackageFixture(t);
  await put("Library/no", "not shipped");
  await put("node_modules/no", "not shipped");
  await put("Runtime~/backend/server/node_modules/ws/index.js", "present");
  await put("Runtime~/backend/server/node_modules/other/index.js", "not shipped");
  const inventory = await buildHostPackageInventory(root, "0.5.1");
  assert.deepEqual(JSON.parse(inventory).files.map(x => x.path), [
    "Editor/Plugin.cs", "Runtime~/backend/server/node_modules/ws/index.js",
    "Runtime~/runtime-manifest.json", "package.json"
  ]);
  assert.equal(hostPackageInventorySha256(inventory), hostPackageInventorySha256(await buildHostPackageInventory(root, "0.5.1")));
  assert.notDeepEqual(inventory, await buildHostPackageInventory(root, "0.5.1", { staged: true }));
});

test("inventory distinguishes changed bytes, added files and package identity", async t => {
  const { root, put } = await hostPackageFixture(t);
  const original = await buildHostPackageInventory(root, "0.5.1");
  await put("Editor/Plugin.cs", "public class RogueX {}");
  assert.notEqual(hostPackageInventorySha256(original), hostPackageInventorySha256(await buildHostPackageInventory(root, "0.5.1")));
  await put("Editor/Extra.cs", "extra");
  assert.equal(JSON.parse(await buildHostPackageInventory(root, "0.5.1")).files.length, 4);
  await assert.rejects(buildHostPackageInventory(root, "0.5.2"), /Wrong Host package version/);
});

test("inventory refuses links and Windows-unsafe paths rather than silently omitting them", async t => {
  const { root, put } = await hostPackageFixture(t);
  if (process.platform !== "win32") {
    await put("Editor/CON.txt", "unsafe");
    await assert.rejects(buildHostPackageInventory(root, "0.5.1"), /Unsafe package path/);
    await rm(path.join(root,"Editor/CON.txt"));
    await put("Editor/plugin.cs", "collision");
    await assert.rejects(buildHostPackageInventory(root, "0.5.1"), /collision/);
    await rm(path.join(root,"Editor/plugin.cs"));
    await symlink(path.join(root,"Editor/Plugin.cs"),path.join(root,"Editor/link.cs"));
    await assert.rejects(buildHostPackageInventory(root, "0.5.1"), /Unsafe package link/);
  } else {
    await assert.rejects(buildHostPackageInventory(path.join(root,"missing"),"0.5.1"));
  }
});
