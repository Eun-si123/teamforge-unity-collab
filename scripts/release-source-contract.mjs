import assert from "node:assert/strict";

// These are source-level consistency checks, not a substitute for the server
// integration suite or real PowerShell fixture suite.
export function assertHierarchyTransformAdmissionContract(authority, hierarchyModel) {
  assert.match(authority,
    /session\.transforms\.set\(objectKey, applied\);\s*if \(hierarchyRecord\) \{\s*setHierarchyRecordTransform\(session, hierarchyRecord, \{\s*localPosition: copyVector3\(message\.localPosition\),\s*localRotation: normalizedQuaternion\(message\.localRotation\),\s*localScale: copyVector3\(message\.localScale\),\s*\.\.\.rectLayoutFieldOf\(message\),\s*\}\);\s*\}[\s\S]*const hierarchySnapshotBytes = transformRefused \? 0 : hierarchySnapshotAdmissionByteLength\(session\);\s*if \(transformRefused \|\| hierarchySnapshotBytes > hierarchyBudget\) \{[\s\S]*setHierarchyRecordTransform\(session, hierarchyRecord, previousHierarchyTransform\);[\s\S]*return \{ effects \};\s*\}\s*session\.revision = nextRevision;/u,
    "Accepted Transform must update authoritative Hierarchy, enforce admission and restore it on refusal.");
  assert.match(hierarchyModel,
    /export function setHierarchyRecordTransform\(session, record, transform\) \{[\s\S]*record\.localPosition = transform\.localPosition;\s*record\.localRotation = transform\.localRotation;\s*record\.localScale = transform\.localScale;\s*setRecordRectLayout\(record, transform\);\s*if \(tracked\) memo\.bytes \+= recordTransformByteLength\(record\) - before;\s*else if \(memo\) hierarchyAdmissionMemo\.delete\(session\);/u,
    "Hierarchy transform storage must update admitted byte accounting.");
  assert.match(hierarchyModel,
    /export function hierarchySnapshotAdmissionByteLength\(session\) \{\s*const memo = currentHierarchyAdmissionMemo\(session\);\s*if \(memo\) return memo\.bytes;\s*const bytes = snapshotAdmissionByteLength\(projectHierarchySnapshot\(session, "", 0, false\)\);/u,
    "Hierarchy admission must retain measured full-snapshot fallback.");
}

export function assertFreshUnityResultContract(source) {
  assert.match(source,
    /\$resultsDir = Join-Path \$resultsRoot \('unity-editmode-' \+ \[guid\]::NewGuid\(\)\.ToString\('N'\)\)\s*New-Item -ItemType Directory -Path \$resultsDir \| Out-Null\s*\$results = Join-Path \$resultsDir 'unity-editmode-results\.xml'\s*\$log = Join-Path \$resultsDir 'unity-editmode\.log'/u,
    "Unity test entrypoint must use isolated fresh result and log paths.");
  assert.match(source,
    /if \(\$exitCode -ne 0\) \{ throw "[^"\r\n]+" \}\s*if \(-not \(Test-Path -LiteralPath \$results -PathType Leaf\)\) \{\s*throw "[^"\r\n]+"\s*\}\s*Assert-UnityEditModeResult \$results/u,
    "Unity test entrypoint must reject failed Editor or missing fresh XML.");
  assert.match(source,
    /function Assert-UnityEditModeResult\(\[string\]\$results\) \{[\s\S]*SelectSingleNode\('\/test-run'\)[\s\S]*HasAttribute\('result'\)[\s\S]*'total', 'passed', 'failed', 'skipped', 'inconclusive'[\s\S]*\$summary\.total -ne \(\[long\]\$summary\.passed \+ \$summary\.failed \+ \$summary\.skipped \+ \$summary\.inconclusive\)[\s\S]*SelectNodes\('\.\/\/test-case'\)[\s\S]*\$summary\[\$attribute\] -ne \$observed\[\$attribute\][\s\S]*\$summary\.passed -eq 0 -or \$summary\.failed -ne 0 -or \$summary\.inconclusive -ne 0/u,
    "Unity test result must validate fresh actual NUnit cases, counts and outcomes.");
}

export function assertHostReloadWiring(unityConnectionService) {
  assert.match(unityConnectionService, /AssemblyReloadEvents\.beforeAssemblyReload\s*\+=\s*BeforeAssemblyReload;/u);
  assert.match(unityConnectionService,
    /void BeforeAssemblyReload\(\)\s*\{[^{}]*TeamForgeHostFlow\.PrepareOwnedHostAcrossAssemblyReload\(\);/u,
    "The registered reload callback must hand the owned Host to its retained-runtime flow.");
}

export function assertHierarchyOutInitialization(unityHierarchyService) {
  assert.match(unityHierarchyService,
    /bool EnsureAndApplyObject\([^()]*out string error,\s*bool applyTransform\)\s*=>\s*EnsureAndApplyObjectCore\(state, out target, out error, applyTransform, false\);/u);
  assert.match(unityHierarchyService,
    /bool EnsureAndApplyObjectCore\([^()]*out string error,[^()]*\)\s*\{\s*target = null;\s*error = string\.Empty;/u,
    "Hierarchy apply must assign both out parameters before its first branch.");
}

export function assertCanonicalSelectionRearm(unityTransformService) {
  assert.match(unityTransformService,
    /Baseline\.TryGetCanonicalObjectId\(candidate\.SceneId, candidate\.Target, out var candidateObjectId\)\s*&&\s*MatchesAuthoritativeSelection\(candidate\.SceneId, candidateObjectId, state\)\)\s*\{\s*acceptedSelection\.Add\(/u);
  assert.match(unityTransformService,
    /if \(acceptedSelection\.Count > 0 && Selection\.activeGameObject == activeSelection\)\s*\{\s*TrackAcceptedSelection\(acceptedSelection\);/u,
    "Hierarchy acceptance must re-arm the same selected objects, without restarting unrelated targets.");
  assert.match(unityTransformService, /if \(selected == active\)\s*\{\s*using \(FocusOn\(PrimaryTarget\)\) BeginTrackingTarget\(selected, _wasConnected\);/u);
  assert.match(unityTransformService, /else if \(multiple && !EditorApplication\.isPlayingOrWillChangePlaymode\)\s*\{\s*TrackSecondarySelection\(selected, _wasConnected\);/u);
}

export function assertPresenceIdentityGate(unityPresenceService) {
  assert.match(unityPresenceService,
    /bool IsCurrentIdentity\(string objectId\)\s*=>\s*!TeamForgeHierarchyIdentityRegistry\.IsLogicalId\(objectId\)\s*\|\|\s*TeamForgeHierarchyIdentityRegistry\.IsSessionCanonicalLogicalId\(objectId\);/u);
  assert.match(unityPresenceService, /== cached\.SceneId && IsCurrentIdentity\(objectId\)\)/u);
  assert.match(unityPresenceService,
    /return IsCurrentIdentity\(objectId\) && TeamForgeObjectIdentity\.TryResolveGameObject\(objectId, out gameObject\);/u,
    "Presence must reject persisted-only aliases on both cache hits and fresh resolutions.");
}

export function assertJoinCodeNoCredentialSerialization(unityJoinCode) {
  assert.doesNotMatch(
    unityJoinCode.replace(/^\s*TeamForgeConnectionSettings\.ClearGuestTransientAuthenticationToken\(\);\s*$/gmu, ""),
    /AuthenticationToken|Bearer Token|ownerPrivateKey|privateKey/iu,
    "Join Code may clear a previous Guest token, but cannot read or serialize credentials or private keys.");
  assert.match(unityJoinCode, /var payload = new TeamForgeJoinCodePayload\s*\{[^{}]*\};\s*var json = JsonUtility\.ToJson\(payload, false\);/u);
}

export function assertHomeSnapshotReadiness(unityHomeWindow) {
  assert.match(unityHomeWindow,
    /else if \(!snapshotReady\)\s*headline = [^;\n]*"⚠ Collaboration partially ready";\s*else\s*headline = [^;\n]*"● Collaboration active";/u);
  assert.match(unityHomeWindow,
    /ConnectedGuestStatus\(\s*TeamForgeConnectionService\.HierarchySyncAvailable,\s*TeamForgeConnectionService\.TransformSyncAvailable,\s*TeamForgeHierarchySyncService\.SnapshotReady,[^;]*\);\s*_headline\.text = status\.Headline;/u,
    "Home must render Guest readiness from the actual authoritative Hierarchy snapshot.");
}

export function assertBootstrapStateSummary(unityWindow, unityQuickStartSummary) {
  assert.match(unityWindow, /_projectBootstrapValue\.text = TeamForgeQuickStartUtility\.ProjectBootstrapSummary\(\s*projectState,/u);
  assert.match(unityQuickStartSummary, /case TeamForgeProjectBootstrapState\.BaselineAvailableNoSeed:\s*return "[^"]*no direct Seed is online[^"]*";/u);
  assert.match(unityQuickStartSummary, /case TeamForgeProjectBootstrapState\.BaselineUnavailable:\s*return "No verified baseline has been published\.";/u);
}

export function assertHierarchyFixtureRestore(unityIdentityAuthorityAuditTests) {
  const capturedHierarchyFields = unityIdentityAuthorityAuditTests.match(
    /_hierarchyFields = SnapshotFields\(\s*hierarchyType,([^();]*)\);/u)?.[1] ?? "";
  for (const field of ["_pendingOperation", "_recoveryBlocked", "_scanScheduled"]) {
    assert(capturedHierarchyFields.includes('"' + field + '"'), "Hierarchy audit scope must capture " + field);
  }
  assert.match(unityIdentityAuthorityAuditTests, /RestoreFields\(_hierarchyFields\);/u,
    "Identity/Authority audit scope must restore the captured Hierarchy state.");
}

// The cross-scene presence fixture now intentionally uses two real loaded
// Scenes. Permit only its guarded additive creations, not arbitrary additive
// fixture use that can prompt Unity to discard an untitled Scene.
export function assertPresenceFixtureSceneSafety(source) {
  assert.match(source,
    /if \(open\.isDirty\) Assert\.Ignore\([^;]+\);\s*if \(open\.isLoaded && string\.IsNullOrEmpty\(open\.path\)\) hasUntitled = true;\s*\}\s*var replaceEmptyUntitled = hasUntitled && SceneManager\.sceneCount == 1 &&\s*previousScene\.IsValid\(\) && previousScene\.isLoaded && previousScene\.rootCount == 0;\s*if \(hasUntitled && !replaceEmptyUntitled\)\s*Assert\.Ignore\([^;]+\);/u,
    "Presence additive fixture must preserve dirty and nonempty untitled Scenes.");
  assert.match(source,
    /source = EditorSceneManager\.NewScene\(NewSceneSetup\.EmptyScene,\s*replaceEmptyUntitled \? NewSceneMode\.Single : NewSceneMode\.Additive\);[\s\S]*Assert\.That\(EditorSceneManager\.SaveScene\(source, sourcePath\), Is\.True\);\s*destination = EditorSceneManager\.NewScene\(NewSceneSetup\.EmptyScene, NewSceneMode\.Additive\);/u,
    "Presence additive fixture must save the first Scene before adding a second.");
  assert.equal(source.match(/NewSceneMode\.Additive/g)?.length, 2,
    "Any new Presence additive fixture needs its own safety review.");
  assert.match(source,
    /if \(replaceEmptyUntitled && source\.IsValid\(\) && source\.isLoaded\)\s*EditorSceneManager\.NewScene\(NewSceneSetup\.EmptyScene, NewSceneMode\.Single\);\s*else\s*\{\s*if \(previousScene\.IsValid\(\) && previousScene\.isLoaded\) SceneManager\.SetActiveScene\(previousScene\);\s*if \(destination\.IsValid\(\) && destination\.isLoaded\) EditorSceneManager\.CloseScene\(destination, true\);\s*if \(source\.IsValid\(\) && source\.isLoaded\) EditorSceneManager\.CloseScene\(source, true\);/u,
    "Presence additive fixture must restore the previous Scene safely.");
}

// Baseline Project Transfer never stores Manifest/File/Chunk payloads in the
// Coordinator. Existing opt-in Session persistence and bounded negotiated
// live media sharing are separate features; do not generalize their I/O.
export function assertServerFilesystemContract(name, source) {
  const fsImports = [...source.matchAll(/(?:from\s*|import\s*\(\s*|require\s*\(\s*|import\s*)["'](?:node:)?fs(?:\/promises)?["']/gu)];
  const allowed = {
    "server/src/durable-session-store.mjs": [/^import \{ lstatSync, mkdirSync, openSync, closeSync, readSync, fstatSync, constants \} from ['"]node:fs['"];$/mu],
    "server/src/durable-session-runtime.mjs": [/^import \{ lstat, realpath \} from ["']node:fs\/promises["'];$/mu],
    "server/src/lifecycle-child.mjs": [/^import \{ realpath \} from ["']node:fs\/promises["'];$/mu],
    "server/src/media-store.mjs": [/^import \{ constants, lstatSync, mkdirSync, readdirSync, rmSync, statfsSync \} from ["']node:fs["'];$/mu,
      /^import \{ open, rename \} from ["']node:fs\/promises["'];$/mu],
  }[name] ?? [];
  assert.equal(fsImports.length, allowed.length, name + " must not introduce unscoped filesystem access.");
  for (const declaration of allowed) assert.match(source, declaration, name + " has an unexpected filesystem capability.");
  assert.doesNotMatch(source, /\b(?:writeFile|appendFile|createWriteStream)\s*\(/u,
    name + " must not introduce general Project payload writes.");
  if (name === "server/src/durable-session-store.mjs") {
    assert.match(source, /require\(['"]node:sqlite['"]\)/u);
    assert.match(source, /CREATE TABLE session_checkpoints/u);
    assert.match(source, /CREATE TABLE operation_results/u);
    assert.match(source, /scopeArgs\(scope\)/u);
  }
}

export function assertBoundedLiveMediaContract(store, authority, host, admission) {
  assert.match(store, /if \(upload\.received \+ bytes\.length > upload\.size\) return this\.#fail\(sha256\);[\s\S]*if \(upload\.hash\.digest\("hex"\) !== sha256\) return this\.#fail\(sha256\);\s*if \(this\.#directory\) await rename\(this\.#file\(sha256\) \+ PART, this\.#file\(sha256\)\);/u,
    "Live media must be length-bounded and digest verified before publication.");
  assert.match(store, /if \(!content\.isChecked\) \{[\s\S]*if \(hash\.digest\("hex"\) !== sha256\) \{[\s\S]*return null;/u);
  assert.match(admission, /message\.size > maxAssetMediaFileBytes[\s\S]*session\.mediaStore\.uploadingBytes\(file\.sha256\)[\s\S]*bytes > maxAssetMediaSessionBytes[\s\S]*return "asset_media_limit"/u,
    "Live media admission must bound each file, total Session bytes and pending uploads.");
  assert.match(host, /if \(!session \|\| !message \|\| chunk\.requestId !== message\.requestId \|\| chunk\.sha256 !== message\.sha256[\s\S]*bytes\.length > state\.mediaChunkBytes[\s\S]*assetMediaOutcome\(session, message, config\) !== "wanted"[\s\S]*session\.mediaStore\.append\(message\.sha256, chunk\.offset, bytes,[^\n]*isMediaContent\(message\.path, head\)\)/u,
    "Live media must be requested, bounded, admitted and type-checked before storage.");
  assert.match(host, /const file = Array\.from\(session\.assetMedia\.values\(\)\)\.find\(entry => entry\.sha256 === sha256\);[\s\S]*file \? session\.mediaStore\.read\(sha256, offset, Math\.min\(message\.length, state\.mediaChunkBytes\)\)/u,
    "Only media referenced by the Session may be read.");
  const start = authority.indexOf("#handleAssetMedia(connection, message) {");
  const end = authority.indexOf("#handleAssetMoves(connection, message) {", start);
  assert(start >= 0 && end > start, "Live media handling contract must exist.");
  assert.match(authority.slice(start,end), /if \(!connection\.supportsAssetMedia\)[\s\S]*validateAssetMedia\(message\)[\s\S]*message\.userId !== connection\.userId[\s\S]*assetMediaOutcome\(active\.session, message, this\.config, true\)[\s\S]*asset_media_too_large[\s\S]*asset_media_limit/u);
}
