using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // This Editor's scripts are loaded again, by themselves or for Play Mode,
    // while a teammate goes on (#1143). Nothing in this Editor outlives that, so
    // the teammate is a process of its own. It edits once this Editor is gone.
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private const string ReloadKey = "TeamForge.Tests.SceneReload.";
        private static readonly string ReferenceReloadDomain = Guid.NewGuid().ToString("N");
        private static double? ReferenceSendPauseBeforeReload;

        [Serializable]
        private sealed class ReloadReferenceWatch
        {
            public string owner;
            public string stale;
            public string current;
        }

        [UnityTest]
        public IEnumerator RealServer_WhatBothDidAroundAScriptReloadIsMerged() => ReloadBesideATeammate(play: false);

        [UnityTest]
        public IEnumerator RealServer_WhatBothDidAroundPlayModeIsMerged() => ReloadBesideATeammate(play: true);

        private static IEnumerator ReloadBesideATeammate(bool play)
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") < 0)
                Assert.Ignore("Real-server E2E is enabled only by the GitHub Actions Unity workflow.");
            if (Kept("folder").Length == 0)
            {
                var node = Environment.GetEnvironmentVariable("TEAMFORGE_NODE_PATH");
                if (string.IsNullOrWhiteSpace(node) || !File.Exists(node))
                    node = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "test-results", "host-bridge-node", "node"));
                if (!File.Exists(node)) Assert.Ignore("The teammate needs an installed Node.");

                TeamForgeConnectionService.Disconnect();
                Selection.activeObject = null;
                var settings = TeamForgeConnectionService.Settings;
                var folder = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Temp", "TeamForgeReload" + Guid.NewGuid().ToString("N")));
                Directory.CreateDirectory(folder);
                EnsureTemporaryFolder();
                var path = $"{TemporaryFolder}/{Guid.NewGuid():N}.unity";
                Keep("settings", EditorJsonUtility.ToJson(settings));
                SessionState.SetBool(ReloadKey + "playOptions", EditorSettings.enterPlayModeOptionsEnabled);
                Keep("scene", path);
                Keep("folder", folder);
                EditorSettings.enterPlayModeOptionsEnabled = false;
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                foreach (var name in new[] { "Shelf", "Crate", "Old", "Box" }) new GameObject(name);
                GameObject.Find("Crate").AddComponent<TeamForgeComponentEditProbe>();
                Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);

                settings.ServerAddress = "http://127.0.0.1:" + EditorPort;
                settings.RealtimePath = "ws";
                settings.UserName = settings.UserId = "ci-reload";
                settings.ProjectId = "ci-e2e-project";
                settings.SessionId = "ci-reload-" + Guid.NewGuid().ToString("N").Substring(0, 12);
                if (IsPackagedHost)
                {
                    var packaged = new PackagedProject(path, settings.SessionId);
                    Keep("descriptor", "was " + packaged.Previous);
                    settings.ProjectId = packaged.Id;
                    EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                }
                settings.AuthenticationToken = string.Empty;
                settings.ConnectionTimeoutSeconds = 10;
                // The test connects again itself, once the teammate is done.
                settings.AutoReconnect = false;
                settings.ResumeAfterAssemblyReload = false;
                settings.SaveSettings();
                yield return Until(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected, "the last test's connection to end");
                yield return ConnectAsPrepared();
                scene = EditorSceneManager.GetActiveScene();
                var crate = GameObject.Find("Crate");
                yield return Until(() => SharedRow(crate) != null, "the saved Scene to be shared");
                // Made in the Session: no file knows them.
                var earlier = new GameObject("Mine earlier");
                Undo.RegisterCreatedObjectUndo(earlier, "Create");
                yield return Until(() => SharedRow(earlier) != null, "a new object to be shared");
                Keep("earlier", SharedRow(earlier).ObjectId);

                var shelfId = SharedRow(GameObject.Find("Shelf")).ObjectId;
                var sceneId = SharedRow(crate).SceneId;
                string EditOf(string kind, string objectId, string name, string parentId) => TeamForgePrimitiveHierarchyWire.SerializeOperation(new HierarchyOperationMessage
                {
                    type = "hierarchy_operation", protocolVersion = TeamForgeProtocol.Version, operationId = Guid.NewGuid().ToString("N"),
                    userId = "ci-reload-teammate", kind = kind, sceneId = sceneId, objectId = objectId, name = name, parentObjectId = parentId,
                    activeState = kind == "create_object" ? TeamForgeHierarchyState.Active : string.Empty, tag = kind == "create_object" ? "Untagged" : string.Empty,
                    localPosition = new TeamForgeVector3Dto(), localRotation = new TeamForgeQuaternionDto { w = 1f },
                    localScale = new TeamForgeVector3Dto { x = 1f, y = 1f, z = 1f },
                });
                var hello = JsonUtility.ToJson(new HelloMessage
                {
                    type = "hello", protocolVersion = TeamForgeProtocol.Version, requestId = "hello", userName = "ci-reload-teammate", userId = "ci-reload-teammate",
                    userColor = "#64B5F6", projectId = settings.ProjectId, sessionId = settings.SessionId, supportsPresence = true, supportsTransformSync = true,
                    supportsHierarchySync = true, supportsMessageParts = false, supportsRealtimeBatch = false,
                });
                // The teammate also writes a script and puts it on the shelf.
                var script = "TeamForgeTaken" + Guid.NewGuid().ToString("N").Substring(0, 8);
                Keep("script", $"{TemporaryFolder}/{script}.cs");
                var code = System.Text.Encoding.UTF8.GetBytes($"public sealed class {script} : UnityEngine.MonoBehaviour {{ public int height = 7; }}\n");
                var scriptGuid = Guid.NewGuid().ToString("N");
                var scriptMessage = JsonUtility.ToJson(new AssetMediaMessage
                {
                    type = "asset_media", protocolVersion = TeamForgeProtocol.Version, userId = "ci-reload-teammate", asset = scriptGuid, path = Kept("script"),
                    sha256 = TeamForgeMediaFiles.Sha256Of(new MemoryStream(code)), size = code.Length,
                    meta = TeamForgeNewAssets.Pack($"fileFormatVersion: 2\nguid: {scriptGuid}\n"), changedFrom = string.Empty,
                });
                var componentMessage = TeamForgePrimitiveHierarchyWire.SerializeOperation(new HierarchyOperationMessage
                {
                    type = "hierarchy_operation", protocolVersion = TeamForgeProtocol.Version, operationId = Guid.NewGuid().ToString("N"), userId = "ci-reload-teammate",
                    kind = TeamForgeComponentEdits.OperationKind, sceneId = sceneId, objectId = shelfId, name = string.Empty, parentObjectId = string.Empty, hasComponentEdits = true,
                    componentEdits = new[] { new TeamForgeComponentEditDto { type = script + ", Assembly-CSharp", index = 0, count = 1, whole = true,
                        values = Array.Empty<TeamForgeComponentValueDto>() } },
                });
                var teammateEdits = new List<string>
                {
                    EditOf("rename_object", shelfId, "Tall shelf", string.Empty),
                    EditOf("create_object", "tf:" + Guid.NewGuid().ToString("N"), "Theirs", shelfId),
                    EditOf("delete_object", SharedRow(GameObject.Find("Old")).ObjectId, string.Empty, string.Empty),
                    scriptMessage.Insert(1, "\"data\":\"" + Convert.ToBase64String(code) + "\","), componentMessage,
                };
                var referenceWatch = string.Empty;
                if (!play)
                {
                    var watch = new ReloadReferenceWatch { owner = SharedRow(crate).ObjectId, stale = "object:" + shelfId, current = "object:" + Kept("earlier") };
                    referenceWatch = ",\"referenceWatch\":" + JsonUtility.ToJson(watch);
                    var peerReference = TeammateEdit(crate, crate.GetComponent<TeamForgeComponentEditProbe>(), "target", "reference", watch.current);
                    peerReference.userId = "ci-reload-teammate";
                    peerReference.componentEdits[0].values = new[] {
                        new TeamForgeComponentValueDto { path = "target", kind = "reference", value = watch.current },
                        new TeamForgeComponentValueDto { path = "speed", kind = "number", value = "7" },
                    };
                    teammateEdits.Add(TeamForgePrimitiveHierarchyWire.SerializeOperation(peerReference));
                }
                File.WriteAllText(Path.Combine(folder, "teammate.json"), "{\"url\":\"ws://127.0.0.1:" + TeammatePort + "/ws\",\"hello\":" + hello + ",\"edits\":[" +
                    string.Join(",", teammateEdits) + "]" + referenceWatch + "}");
                File.WriteAllText(Path.Combine(folder, "teammate.mjs"), ReloadTeammateScript);
                using (Process.Start(new ProcessStartInfo { FileName = node, Arguments = "teammate.mjs", WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true })) { }
                yield return UntilTeammate("ready");
                Assert.That(TeamForgeHierarchySyncService.HasPendingOperation, Is.False);

                // Not sent yet, or on its way, when everything here is forgotten.
                crate.name = "Crate of mine";
                Undo.DestroyObjectImmediate(GameObject.Find("Box"));
                var late = new GameObject("Mine late");
                Undo.RegisterCreatedObjectUndo(late, "Create");
                late.transform.SetParent(earlier.transform, false);
                earlier.transform.localPosition = new Vector3(3f, 0f, 0f);
                EditorSceneManager.MarkSceneDirty(scene);
                if (!play) StageReferenceBeforeReload(crate, GameObject.Find("Shelf"));
                // What a teammate deleted before.
                TeamForgeTeammateChanges.Add(new TeamForgeTeammateChanges.Change
                {
                    Kind = TeamForgeTeammateChanges.Kind.Deleted, UserId = "someone", At = TeamForgeTeammateChanges.Now, SceneId = sceneId, ObjectId = "tf:deleted before",
                    Name = "Deleted before", Objects = 1, IsActive = true, Copy = TeamForgeTeammateChanges.PutAway(new GameObject("Deleted before")),
                });
            }

            if (play)
            {
                yield return new EnterPlayMode();
                if (Application.isPlaying)
                {
                    GameObject.Find("Mine earlier").name = "Only in Play Mode";
                    UnityEngine.Object.Destroy(GameObject.Find("Crate of mine"));
                    yield return null;
                }
                yield return new ExitPlayMode();
            }
            else
            {
                if (Kept("reloading").Length == 0)
                {
                    Keep("reloading", "yes");
                    EditorUtility.RequestScriptReload();
                }
                yield return new WaitForDomainReload();
            }

            // Locals are gone, and so is the connection.
            if (Kept("taken").Length == 0)
            {
                Assert.That(TeamForgeConnectionService.State, Is.Not.EqualTo(TeamForgeConnectionState.Connected));
                yield return UntilTeammate("done");
                if (!play) CheckRetainedReferenceAfterReload();
                EditAfterReload();
                yield return null;
                yield return ConnectAsPrepared();
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "the Hierarchy to be back");
                yield return Until(() => !TeamForgeHierarchySyncService.HasPendingOperation && UnsharedHere() == null &&
                    SharedRow(GameObject.Find("Mine earlier"))?.Transform.LocalPosition == new Vector3(3f, 0f, 0f), "both to have everything");
                yield return Until(HasEditsAfterReload, "what I changed before I was connected again");
                if (!play)
                {
                    var probe = GameObject.Find("Crate of mine").GetComponent<TeamForgeComponentEditProbe>();
                    yield return Until(() => !TeamForgeHierarchySyncService.HasUnsentComponents &&
                        probe.target == GameObject.Find("Mine earlier") && probe.speed == 7f,
                        "the newer peer reference and unrelated value to arrive without retrying the old target");
                    Assert.That(SharedRow(GameObject.Find("Mine earlier")).ObjectId, Is.EqualTo(Kept("earlier")));
                    Assert.That(probe.title, Is.EqualTo("After"));
                    Assert.That(ReloadReferenceTracker.LocalRetryReferences(probe).ContainsKey("target"), Is.False,
                        "The superseded reference must not remain queued for another lookup.");
                    // Prove the peer sees a later allowed effect on the same ordered path, not mere silence.
                    Edit(probe, "title", property => property.stringValue = "Reference confirmed");
                    yield return UntilTeammate("reference-observed");
                    Assert.That(probe.target, Is.SameAs(GameObject.Find("Mine earlier")));
                }
                Assert.That(TeamForgeHierarchySyncService.TrackedObjectCount, Is.EqualTo(5));
                Assert.That(GameObject.Find("Tall shelf/Theirs"), Is.Not.Null);
                Assert.That(GameObject.Find("Crate of mine"), Is.Not.Null);
                Assert.That(GameObject.Find("Mine earlier/Mine late"), Is.Not.Null);
                Assert.That(GameObject.Find("Old") == null && GameObject.Find("Box") == null, Is.True);
                Assert.That(SharedRow(GameObject.Find("Mine earlier")).ObjectId, Is.EqualTo(Kept("earlier")),
                    "It is still the same object, not a new one in its place.");

                // Both can still be brought back.
                Assert.That(TeamForgeTeammateChanges.Changes.Select(change => (change.Name, change.Copy != null, TeamForgeTeammateChanges.Who(change, false))),
                    Is.SupersetOf(new[] { ("Deleted before", true, "A teammate"), ("Old", true, "While you were away") }));
                Assert.That(GameObject.Find("Deleted before"), Is.Null);

                // Offered, and nothing more.
                yield return Until(() => TeamForgeSharedScripts.Offers.Count == 1, "the teammate's script to be offered");
                Assert.That(TeamForgeSharedScripts.Offers[0].Path, Is.EqualTo(Kept("script")));
                Assert.That(TeamForgeSharedScripts.Offers[0].By, Is.EqualTo("ci-reload-teammate"));
                Assert.That(File.Exists(Kept("script")), Is.False);
                Assert.That(GameObject.Find("Tall shelf").GetComponents<Component>().Length, Is.EqualTo(1));
                if (play) yield break;
                TeamForgeSharedScripts.Take(TeamForgeSharedScripts.Offers);
                yield return Until(() => File.Exists(Kept("script")), "the script that was taken");
                Keep("taken", "yes");
            }

            // Unity compiles it and loads everything here again.
            yield return new RecompileScripts(false);
            if (Type.GetType(Path.GetFileNameWithoutExtension(Kept("script")) + ", Assembly-CSharp") == null && Kept("cleaned").Length == 0) yield return new WaitForDomainReload();
            if (Kept("cleaned").Length == 0 && Kept("renamed").Length == 0) yield return UseTakenScript();
            // Once more, now with another name for the class and for its field.
            yield return new RecompileScripts(false);
            if (Type.GetType(Path.GetFileNameWithoutExtension(Kept("script")) + ", Assembly-CSharp") == null && Kept("cleaned").Length == 0) yield return new WaitForDomainReload();
            if (Kept("cleaned").Length == 0) yield return UseRenamedScript();
            yield return new RecompileScripts(false);
        }

        // Reproduce the local lookup gap at a precise point. The server and scene keep B;
        // only this Editor's view temporarily cannot encode its shared reference. This is
        // controlled scheduling, not a claim that all real object-creation schedules were tested.
        private static Type ReloadComponentState =>
            typeof(TeamForgeHierarchySyncService).GetNestedType("ComponentEdits", System.Reflection.BindingFlags.NonPublic);

        private static void StageReferenceBeforeReload(GameObject owner, GameObject deferred)
        {
            const System.Reflection.BindingFlags Flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var service = typeof(TeamForgeHierarchySyncService);
            var tracker = ReloadReferenceTracker;
            var nextSend = ReloadComponentState.GetField("NextSend", Flags);
            var objects = (Dictionary<string, GameObject>)service.GetField("LocalObjectByKey", Flags).GetValue(null);
            string Key(TeamForgeHierarchyState row) => (string)service.GetMethod("Key", Flags).Invoke(null, new object[] { row.SceneId, row.ObjectId });
            var ownerRow = SharedRow(owner);
            var targetKey = Key(SharedRow(deferred));
            var probe = owner.GetComponent<TeamForgeComponentEditProbe>();
            Assert.That(probe.target, Is.Null);
            tracker.Observe(probe);
            Assert.That(objects.Remove(targetKey), Is.True);
            try
            {
                Assert.That(TeamForgeHierarchySyncService.TryFindSharedRow(deferred, out _), Is.False);
                Edit(probe, "target", property => property.objectReferenceValue = deferred);
                tracker.NoteChanged(probe);
                // Use the live production sender with the controlled identity gap.
                var sent = (bool)service.GetMethod("SendComponentEditsOf", Flags).Invoke(null,
                    new object[] { owner, ownerRow, Key(ownerRow), EditorApplication.timeSinceStartup });
                Assert.That(sent, Is.False, "The deferred-only field must not be sent yet.");
                var pending = tracker.LocalRetryReferences(probe);
                Assert.That(pending.TryGetValue("target", out var local) && local.HasValue && local.Value.IsLocal, Is.True);
                Assert.That(local.Value.Text, Is.EqualTo(deferred.GetEntityId().ToString()));
                Keep("referenceOwnerKey", Key(ownerRow));
                Keep("referenceEntity", local.Value.Text);
                Keep("referenceDomain", ReferenceReloadDomain);
            }
            finally
            {
                // Do not let the controlled lookup fault affect subsequent
                // hierarchy scanning, capture of unrelated pending objects, or teardown.
                objects[targetKey] = deferred;
            }
            Assert.That(TeamForgeHierarchySyncService.TryFindSharedRow(deferred, out _), Is.True);
            // The identity is available now, but the next send is held until
            // actual script reload. The production capture must keep the retry.
            tracker.RetryLocalValues();
            Assert.That(tracker.IsChanged(probe), Is.True);
            ReferenceSendPauseBeforeReload = (double)nextSend.GetValue(null);
            nextSend.SetValue(null, double.PositiveInfinity);
        }

        private static TeamForgeComponentEditTracker ReloadReferenceTracker =>
            (TeamForgeComponentEditTracker)ReloadComponentState.GetField("Tracker",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);

        private static void CheckRetainedReferenceAfterReload()
        {
            Assert.That(Kept("referenceDomain"), Is.Not.Empty);
            Assert.That(ReferenceReloadDomain, Is.Not.EqualTo(Kept("referenceDomain")), "A managed domain reload must actually occur.");
            var oldTarget = GameObject.Find("Shelf");
            Assert.That(oldTarget, Is.Not.Null);
            Assert.That(oldTarget.GetEntityId().ToString(), Is.EqualTo(Kept("referenceEntity")), "This must still be the same native object.");
            var probe = GameObject.Find("Crate of mine").GetComponent<TeamForgeComponentEditProbe>();
            Assert.That(probe.target, Is.SameAs(oldTarget));
            // RestoreKeptScenes runs after the domain reload. GoOnWithoutConnection
            // restores each Component into the live tracker, then Forget(sceneId)
            // consumes the temporary serialized entries. Inspect the actual
            // restored intent, not a staging list which should now be empty.
            Assert.That(SharedRow(probe.gameObject) is { } row &&
                row.SceneId + "\n" + row.ObjectId == Kept("referenceOwnerKey"), Is.True,
                "The original authoritative owner must have been restored before reconnect.");
            var tracker = ReloadReferenceTracker;
            var pending = tracker.LocalRetryReferences(probe);
            Assert.That(pending.TryGetValue("target", out var local) && local.HasValue &&
                local.Value.IsLocal && local.Value.Text == Kept("referenceEntity"), Is.True,
                "Deferred identity must survive actual managed-domain reload in the restored live tracker.");
            var refused = tracker.RefusedValues(probe);
            Assert.That(refused != null && refused.TryGetValue("target", out var shared) &&
                shared.HasValue && shared.Value.Kind == TeamForgeComponentEdits.Reference &&
                string.IsNullOrEmpty(shared.Value.Text), Is.True,
                "The original shared baseline must survive as well, so a newer peer edit can win.");
        }

        // Work goes on while the connection is not back yet.
        private static void EditAfterReload()
        {
            Edit(GameObject.Find("Crate of mine").GetComponent<TeamForgeComponentEditProbe>(), "title", property => property.stringValue = "After");
            Undo.AddComponent<Rigidbody>(GameObject.Find("Mine earlier"));
            Undo.FlushUndoRecordObjects();
        }

        private static bool HasEditsAfterReload() => SharedRow(GameObject.Find("Crate of mine")) is { } crate && HasShared(crate.SceneId, crate.ObjectId, "title", "After") &&
            SharedRow(GameObject.Find("Mine earlier"))?.ComponentEdits is { } edits && Array.Exists(edits, edit => edit.type.StartsWith("UnityEngine.Rigidbody,", StringComparison.Ordinal));

        // Apart, because what a lambda uses is made where its scope begins, and that was before the reload.
        private static IEnumerator UseTakenScript()
        {
            var taken = Type.GetType(Path.GetFileNameWithoutExtension(Kept("script")) + ", Assembly-CSharp");
            Assert.That(taken, Is.Not.Null, "It runs here now.");
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Connected) yield return ConnectAsPrepared();
            yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && GameObject.Find("Tall shelf")?.GetComponent(taken) != null, "the script on the teammate's object");
            Assert.That(TeamForgeSharedScripts.Offers, Is.Empty);
            Edit(GameObject.Find("Tall shelf").GetComponent(taken), "height", property => property.intValue = 12);
            Undo.FlushUndoRecordObjects();
            yield return Until(() => SharedRow(GameObject.Find("Tall shelf")) is { } shelf && HasShared(shelf.SceneId, shelf.ObjectId, "height", "12"), "the value under its first name");

            // As a code editor does it: the class and its file.
            var renamed = taken.Name.Replace("Taken", "Named");
            File.WriteAllText(Kept("script"), $"public sealed class {renamed} : UnityEngine.MonoBehaviour {{ [UnityEngine.Serialization.FormerlySerializedAs(\"height\")] public int tall = 7; }}\n");
            Assert.That(AssetDatabase.RenameAsset(Kept("script"), renamed), Is.Empty);
            Keep("script", $"{TemporaryFolder}/{renamed}.cs");
            Keep("renamed", "yes");
        }

        private static IEnumerator UseRenamedScript()
        {
            var named = Type.GetType(Path.GetFileNameWithoutExtension(Kept("script")) + ", Assembly-CSharp");
            Assert.That(named, Is.Not.Null, "It has its new name here.");
            TeamForgeConnectionService.Disconnect();
            yield return Until(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected, "the connection to end");
            // The file of the Scene has none of it, so all that comes back is from the Session, which has it under the first names.
            EditorSceneManager.OpenScene(Kept("scene"), OpenSceneMode.Single);
            Assert.That(GameObject.Find("Tall shelf"), Is.Null);
            yield return ConnectAsPrepared();
            yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && GameObject.Find("Tall shelf")?.GetComponent(named) != null, "the renamed script on the object");
            int Tall()
            {
                using (var serialized = new SerializedObject(GameObject.Find("Tall shelf").GetComponent(named))) return serialized.FindProperty("tall").intValue;
            }
            yield return Until(() => Tall() == 12, "the value in the renamed field");
            Edit(GameObject.Find("Tall shelf").GetComponent(named), "tall", property => property.intValue = 13);
            Undo.FlushUndoRecordObjects();
            yield return Until(() => SharedRow(GameObject.Find("Tall shelf")) is { } shelf && HasShared(shelf.SceneId, shelf.ObjectId, "tall", "13"), "the next value under the new names");
            Assert.That(Tall(), Is.EqualTo(13));
            Assert.That(GameObject.Find("Tall shelf").GetComponents(named).Length, Is.EqualTo(1));
            Assert.That(string.Join("\n", TeamForgeDifferences.Items.Select(item => item.english)), Is.Empty);
            if (Kept("referenceDomain").Length != 0)
            {
                // A later real scene reopen/reconnect must not revive the old retry.
                yield return Until(() => GameObject.Find("Crate of mine")?.GetComponent<TeamForgeComponentEditProbe>() is { } currentProbe &&
                    currentProbe.target == GameObject.Find("Mine earlier") && currentProbe.speed == 7f,
                    "the peer reference to survive the later real scene reopen");
                var probe = GameObject.Find("Crate of mine").GetComponent<TeamForgeComponentEditProbe>();
                Assert.That(ReloadReferenceTracker.LocalRetryReferences(probe).ContainsKey("target"), Is.False);
                Edit(probe, "title", property => property.stringValue = "Reference after reconnect");
                yield return UntilTeammate("reference-final");
                // New real input, unlike mere resolution, is still a valid edit.
                Edit(probe, "target", property => property.objectReferenceValue = probe.gameObject);
                yield return Until(() => SharedRow(probe.gameObject) is { } row &&
                    HasShared(row.SceneId, row.ObjectId, "target", "object:" + row.ObjectId) &&
                    !TeamForgeHierarchySyncService.HasUnsentComponents, "the new explicit reference to be acknowledged");
                Edit(probe, "title", property => property.stringValue = "Reference assigned again");
                yield return UntilTeammate("reference-new-assignment");
                Assert.That(probe.target, Is.SameAs(probe.gameObject));
            }
            TeamForgeConnectionService.Disconnect();
            yield return Until(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Disconnected, "the connection to end");
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Kept("script"));
            Keep("cleaned", "yes");
        }

        private static IEnumerator ConnectAsPrepared()
        {
            TeamForgeConnectionService.Connect();
            if (!IsPackagedHost) yield break;
            yield return Until(() => TeamForgeConnectionService.State == TeamForgeConnectionState.Connected, "the connection");
            PackagedProject.Confirm();
        }

        // An object that the Session does not know as it is here, or null.
        private static string UnsharedHere()
        {
            var count = 0;
            foreach (var root in EditorSceneManager.GetActiveScene().GetRootGameObjects())
                foreach (var node in root.GetComponentsInChildren<Transform>(true))
                {
                    if (SharedRow(node.gameObject)?.Name != node.name) return node.name;
                    count++;
                }
            return count == TeamForgeHierarchySyncService.TrackedObjectCount ? null : "something deleted";
        }

        private static string Kept(string name) => SessionState.GetString(ReloadKey + name, string.Empty);

        private static void Keep(string name, string value) => SessionState.SetString(ReloadKey + name, value);

        private static IEnumerator UntilTeammate(string stage)
        {
            var file = Path.Combine(Kept("folder"), stage);
            var failed = Path.Combine(Kept("folder"), "failed");
            yield return Until(() => File.Exists(file) || File.Exists(failed), "the teammate to be " + stage);
            Assert.That(File.Exists(failed) ? File.ReadAllText(failed) : string.Empty, Is.Empty);
        }

        [UnityTearDown]
        public IEnumerator EndReloadTest()
        {
            if (ReferenceSendPauseBeforeReload is { } previous)
            {
                var nextSend = ReloadComponentState.GetField("NextSend",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                // If recompilation was interrupted, do not leave the production
                // sender paused in this test domain. A real reload resets the static.
                if (double.IsPositiveInfinity((double)nextSend.GetValue(null))) nextSend.SetValue(null, previous);
                ReferenceSendPauseBeforeReload = null;
            }
            if (Kept("folder").Length == 0) yield break;
            if (EditorApplication.isPlaying) yield return new ExitPlayMode();
            File.WriteAllText(Path.Combine(Kept("folder"), "stop"), string.Empty);
            TeamForgeConnectionService.Disconnect();
            var deadline = EditorApplication.timeSinceStartup + 10.0;
            while (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected && EditorApplication.timeSinceStartup < deadline) yield return null;
            EditorJsonUtility.FromJsonOverwrite(Kept("settings"), TeamForgeConnectionService.Settings);
            TeamForgeConnectionService.Settings.SaveSettings();
            EditorSettings.enterPlayModeOptionsEnabled = SessionState.GetBool(ReloadKey + "playOptions", false);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (Kept("descriptor").Length != 0) PackagedProject.Restore(Kept("descriptor").Substring(4));
            AssetDatabase.DeleteAsset(Kept("scene"));
            if (File.Exists(Kept("script"))) AssetDatabase.DeleteAsset(Kept("script"));
            RemoveTemporaryFolderIfEmpty();
            SessionState.EraseBool(ReloadKey + "playOptions");
            foreach (var name in new[] { "settings", "scene", "folder", "earlier", "reloading", "descriptor", "script", "taken", "renamed", "cleaned", "referenceOwnerKey", "referenceEntity", "referenceDomain" }) SessionState.EraseString(ReloadKey + name);
        }

        // Joins, waits until the other one has left, makes its edits one after
        // the other and stays, so that the Coordinator keeps the Session.
        private const string ReloadTeammateScript = @"
import fs from 'node:fs';
const { url, hello, edits, referenceWatch } = JSON.parse(fs.readFileSync('teammate.json', 'utf8'));
const socket = new WebSocket(url);
const mark = (stage, text = '') => { fs.writeFileSync(stage + '.tmp', text); fs.renameSync(stage + '.tmp', stage); };
const fail = (reason) => { mark('failed', String(reason)); process.exit(1); };
let revision = 0, sent = 0;
const referenceSeen = new Set();
const next = () => {
    if (sent === edits.length) return mark('done');
    const { data, ...edit } = edits[sent];
    socket.send(JSON.stringify({ ...edit, requestId: 'edit-' + sent, baseRevision: revision }));
};
socket.addEventListener('open', () => socket.send(JSON.stringify(hello)));
socket.addEventListener('close', () => fail('The connection ended.'));
socket.addEventListener('error', () => fail('No connection.'));
socket.addEventListener('message', ({ data }) => {
    const message = JSON.parse(data);
    revision = Math.max(revision, message.serverRevision ?? 0);
    if (referenceWatch && message.type === 'hierarchy_applied' && message.userId === 'ci-reload') {
        const row = (message.changedObjects ?? []).find(o => o.objectId === referenceWatch.owner);
        const values = (row?.componentEdits ?? []).flatMap(edit => edit.values ?? []);
        const read = path => values.find(v => v.path === path)?.value;
        if (read('target') === referenceWatch.stale) fail('The deferred target was emitted instead of the authoritative reference.');
        const title = read('title');
        if (!referenceSeen.has(title) && (title === 'Reference confirmed' || title === 'Reference after reconnect')) {
            if (read('target') !== referenceWatch.current || read('speed') !== '7') fail('The later edit lost the peer reference or speed.');
            else {
                referenceSeen.add(title);
                mark(title === 'Reference confirmed' ? 'reference-observed' : 'reference-final');
            }
        }
        if (!referenceSeen.has(title) && title === 'Reference assigned again') {
            if (read('target') !== 'object:' + referenceWatch.owner || read('speed') !== '7') fail('The later explicit assignment did not reach the peer.');
            else {
                referenceSeen.add(title);
                mark('reference-new-assignment');
            }
        }
    }
    if (message.type === 'hierarchy_snapshot') mark('ready');
    else if (message.type === 'user_left') next();
    else if (message.type === 'asset_media_wanted') socket.send(JSON.stringify({ type: 'asset_media_chunk', protocolVersion: 1, requestId: message.requestId,
        sha256: message.sha256, offset: message.offset, data: edits[sent].data }));
    else if (['hierarchy_applied', 'asset_media_applied'].includes(message.type) && message.requestId === 'edit-' + sent) { sent++; next(); }
    else if (message.type === 'error' || message.type === 'hierarchy_conflict') fail(data);
});
setInterval(() => { if (fs.existsSync('stop')) process.exit(0); }, 100);
setTimeout(() => process.exit(0), 400000);
";
    }
}
