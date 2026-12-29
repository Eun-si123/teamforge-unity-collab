using System;
using System.Collections;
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

        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatBothDidAroundAScriptReloadIsMerged() => ReloadBesideATeammate(play: false);

        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatBothDidAroundPlayModeIsMerged() => ReloadBesideATeammate(play: true);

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
                File.WriteAllText(Path.Combine(folder, "teammate.json"), "{\"url\":\"ws://127.0.0.1:" + TeammatePort + "/ws\",\"hello\":" + hello + ",\"edits\":[" + string.Join(",",
                    EditOf("rename_object", shelfId, "Tall shelf", string.Empty),
                    EditOf("create_object", "tf:" + Guid.NewGuid().ToString("N"), "Theirs", shelfId),
                    EditOf("delete_object", SharedRow(GameObject.Find("Old")).ObjectId, string.Empty, string.Empty),
                    scriptMessage.Insert(1, "\"data\":\"" + Convert.ToBase64String(code) + "\","), componentMessage) + "]}");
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
                EditAfterReload();
                yield return null;
                yield return ConnectAsPrepared();
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady, "the Hierarchy to be back");
                yield return Until(() => !TeamForgeHierarchySyncService.HasPendingOperation && UnsharedHere() == null &&
                    SharedRow(GameObject.Find("Mine earlier"))?.Transform.LocalPosition == new Vector3(3f, 0f, 0f), "both to have everything");
                yield return Until(HasEditsAfterReload, "what I changed before I was connected again");
                Assert.That(TeamForgeHierarchySyncService.TrackedObjectCount, Is.EqualTo(5));
                Assert.That(GameObject.Find("Tall shelf/Theirs"), Is.Not.Null);
                Assert.That(GameObject.Find("Crate of mine"), Is.Not.Null);
                Assert.That(GameObject.Find("Mine earlier/Mine late"), Is.Not.Null);
                Assert.That(GameObject.Find("Old") == null && GameObject.Find("Box") == null, Is.True);
                Assert.That(SharedRow(GameObject.Find("Mine earlier")).ObjectId, Is.EqualTo(Kept("earlier")),
                    "It is still the same object, not a new one in its place.");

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
            foreach (var name in new[] { "settings", "scene", "folder", "earlier", "reloading", "descriptor", "script", "taken", "renamed", "cleaned" }) SessionState.EraseString(ReloadKey + name);
        }

        // Joins, waits until the other one has left, makes its edits one after
        // the other and stays, so that the Coordinator keeps the Session.
        private const string ReloadTeammateScript = @"
import fs from 'node:fs';
const { url, hello, edits } = JSON.parse(fs.readFileSync('teammate.json', 'utf8'));
const socket = new WebSocket(url);
const mark = (stage, text = '') => { fs.writeFileSync(stage + '.tmp', text); fs.renameSync(stage + '.tmp', stage); };
const fail = (reason) => { mark('failed', String(reason)); process.exit(1); };
let revision = 0, sent = 0;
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
