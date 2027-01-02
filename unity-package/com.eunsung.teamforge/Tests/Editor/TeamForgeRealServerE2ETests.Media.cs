using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Images, sounds, models and fonts put into the Project during a Session (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private const string MediaGuid = "0123456789abcdef0123456789abcdef";
        private const string MediaMeta = "fileFormatVersion: 2\nguid: " + MediaGuid + "\nTextureImporter:\n  maxTextureSize: 64\n";

        [UnityTest]
        public IEnumerator RealServer_AnImagePutIntoTheProjectComesToEveryone()
        {
            Material paint = null;
            string oldPath = null;
            using (var live = new SavedSceneSession(() =>
            {
                oldPath = NewFile("Old.tga", Image(8, 10));
                paint = NewAsset(new Material(Shader.Find("Standard")), "Paint.mat");
                new GameObject("Wall", typeof(MeshRenderer)).GetComponent<MeshRenderer>().sharedMaterial = paint;
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-media");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Wall")) != null, "the Session");

                // One made here, and then only its import settings.
                var bytes = Image(300, 50);
                var freshPath = NewFile("Fresh.tga", bytes);
                var freshGuid = AssetDatabase.AssetPathToGUID(freshPath);
                string Settings(string id) => teammate.Media.TryGetValue(id, out var file) ? TeamForgeNewAssets.Unpack(file.meta) : string.Empty;
                yield return Until(() => teammate.ContentsOf(freshGuid) != null, "the new image to be shared");
                Assert.That(teammate.ContentsOf(freshGuid), Is.EqualTo(bytes));
                Assert.That(teammate.Media[freshGuid].path, Is.EqualTo(freshPath));
                Assert.That(Settings(freshGuid), Is.EqualTo(TeamForgeMediaFiles.ReadMeta(freshPath)));
                var importer = (TextureImporter)AssetImporter.GetAtPath(freshPath);
                importer.maxTextureSize = 64;
                importer.SaveAndReimport();
                yield return Until(() => Settings(freshGuid).Contains("maxTextureSize: 64"), "the new import settings");
                Assert.That(teammate.ContentsOf(freshGuid), Is.EqualTo(bytes));

                // A teammate uses one of theirs before it is here.
                var guid = Guid.NewGuid().ToString("N");
                var path = $"{live.Folder}/Team {guid.Substring(0, 6)}/Theirs.tga";
                var theirs = Image(200, 70);
                var paintId = TeamForgeAssetReference.Of(paint);
                var pendingTexture = $"asset:{guid}:2800000";
                teammate.EditAsset(paintId, typeof(Material), ("texture:_MainTex", TeamForgeComponentEdits.Reference, pendingTexture));
                yield return Until(() => teammate.IsAnswered && TeamForgeAssetEditService.Pending.Contains(pendingTexture), "the unresolved texture assignment");
                Assert.That(paint.mainTexture, Is.Null);
                // A normal Inspector edit of another property must not publish
                // the temporarily unresolved texture as an intentional null.
                yield return Select(GameObject.Find("Wall"));
                Undo.RecordObject(paint, "Metallic");
                paint.SetFloat("_Metallic", 0.25f);
                yield return Until(() => teammate.AssetValue(paintId, "float:_Metallic") == "0.25" &&
                    !TeamForgeAssetEditService.HasUnsent, "the unrelated material edit");
                Assert.That(teammate.AssetValue(paintId, "texture:_MainTex"), Is.EqualTo(pendingTexture));
                teammate.MakeMedia(guid, path, theirs, TeamForgeMediaFiles.ReadMeta(freshPath).Replace(freshGuid, guid));
                yield return Until(() => paint.mainTexture != null && TeamForgeAssetReference.Of(paint.mainTexture) == guid + ":2800000" &&
                    AssetDatabase.GetAssetPath(paint.mainTexture) == path, "the exact teammate's image to be used");
                Assert.That(teammate.AssetValue(paintId, "texture:_MainTex"), Is.EqualTo(pendingTexture));
                Assert.That(paint.GetFloat("_Metallic"), Is.EqualTo(0.25f));
                Assert.That(AssetDatabase.AssetPathToGUID(path), Is.EqualTo(guid));
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(theirs));
                Assert.That(((TextureImporter)AssetImporter.GetAtPath(path)).maxTextureSize, Is.EqualTo(64));

                // They replace one that everyone had from the start.
                var oldGuid = AssetDatabase.AssetPathToGUID(oldPath);
                var oldMeta = TeamForgeMediaFiles.ReadMeta(oldPath);
                var first = Image(16, 90);
                teammate.MakeMedia(oldGuid, oldPath, first, oldMeta, TeamForgeMediaFiles.Read(oldPath).Hash);
                yield return Until(() => AssetDatabase.LoadAssetAtPath<Texture2D>(oldPath).width == 16, "the teammate's version");
                var copyPath = oldPath.Insert(oldPath.LastIndexOf('.'), " (mine)");
                Assert.That(File.Exists(copyPath), Is.False);

                // And once more, while it was changed here as well.
                var mine = Image(4, 1);
                var second = Image(32, 91);
                File.WriteAllBytes(oldPath, mine);
                teammate.MakeMedia(oldGuid, oldPath, second, oldMeta, TeamForgeMediaFiles.HashOf(TeamForgeMediaFiles.Sha256Of(new MemoryStream(first)), oldMeta));
                yield return Until(() => AssetDatabase.LoadAssetAtPath<Texture2D>(oldPath).width == 32, "the teammate's next version");
                Assert.That(File.ReadAllBytes(oldPath), Is.EqualTo(second));
                Assert.That(File.ReadAllBytes(copyPath), Is.EqualTo(mine), "Nothing is lost.");
                Assert.That(AssetDatabase.AssetPathToGUID(copyPath), Is.Not.EqualTo(oldGuid));
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Media.Keys, Is.EqualTo(new[] { freshGuid }), "What a teammate made is not sent back, and the copy stays here.");
                AssetDatabase.RenameAsset(copyPath, "Kept");
                copyPath = copyPath.Substring(0, copyPath.LastIndexOf('/')) + "/Kept" + Path.GetExtension(copyPath);
                yield return Until(() => teammate.Media.ContainsKey(AssetDatabase.AssetPathToGUID(copyPath)), "the copy under a name of its own");

                // Someone else joins later, without any of them.
                AssetDatabase.SaveAssets();
                yield return live.LeaveAndReopen();
                foreach (var gone in new[] { freshPath, path, oldPath, copyPath }) AssetDatabase.DeleteAsset(gone);
                TeamForgeNewAssets.Clear();
                yield return live.Connect("ci-media-late");
                yield return Until(() => AssetDatabase.AssetPathToGUID(freshPath) == freshGuid && AssetDatabase.AssetPathToGUID(path) == guid &&
                    AssetDatabase.AssetPathToGUID(oldPath) == oldGuid && File.Exists(freshPath) && File.Exists(path) && File.Exists(oldPath) && File.Exists(copyPath), "all images again");
                Assert.That(File.ReadAllBytes(freshPath), Is.EqualTo(bytes));
                Assert.That(File.ReadAllBytes(oldPath), Is.EqualTo(second));
                Assert.That(((TextureImporter)AssetImporter.GetAtPath(freshPath)).maxTextureSize, Is.EqualTo(64));
                Assert.That(teammate.Refusals, Is.Empty);
                foreach (var made in new[] { Path.GetDirectoryName(path).Replace('\\', '/'), freshPath, oldPath, copyPath, AssetDatabase.GetAssetPath(paint) }) AssetDatabase.DeleteAsset(made);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_LateParticipantGetsTextureStillUsedByATeammatesMaterial()
        {
            Material paint = null;
            string path = null, paintPath = null;
            try
            {
                using (var live = new SavedSceneSession(() =>
                {
                    paint = NewAsset(new Material(Shader.Find("Standard")), "RetainedTexture.mat");
                    paintPath = AssetDatabase.GetAssetPath(paint);
                    new GameObject("Wall", typeof(MeshRenderer)).GetComponent<MeshRenderer>().sharedMaterial = paint;
                }, delayMilliseconds: 60))
                {
                    var peer = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-texture-author");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Wall")) != null, "the Session");
                    var bytes = Image(32, 23);
                    path = NewFile("Retained.tga", bytes);
                    var guid = AssetDatabase.AssetPathToGUID(path);
                    var meta = TeamForgeMediaFiles.ReadMeta(path);
                    yield return Until(() => peer.ContentsOf(guid) != null && TeamForgeMediaAssets.IsShared(guid) &&
                        !TeamForgeMediaAssets.IsOnItsWay(guid), "the image to reach the teammate");

                    var material = TeamForgeAssetReference.Of(paint);
                    var reference = $"asset:{guid}:2800000";
                    peer.EditAsset(material, typeof(Material), ("texture:_MainTex", TeamForgeComponentEdits.Reference, reference));
                    yield return Until(() => peer.IsAnswered && paint.mainTexture != null &&
                        AssetDatabase.GetAssetPath(paint.mainTexture) == path, "the teammate's assignment in the Editor");

                    string outcome = null;
                    void Observe(string type, string json)
                    {
                        if (type != "asset_media_applied") return;
                        var reply = TeamForgeProtocol.Deserialize<AssetMediaAppliedMessage>(json);
                        if (reply.connectionId == TeamForgeConnectionService.ConnectionId && reply.asset == guid) outcome = reply.outcome;
                    }
                    TeamForgeConnectionService.AssetMessageReceived += Observe;
                    try
                    {
                        Assert.That(AssetDatabase.DeleteAsset(path), Is.True);
                        yield return Until(() => outcome != null, "the withdrawal receipt");
                        Assert.That(outcome, Is.EqualTo("kept"));
                    }
                    finally { TeamForgeConnectionService.AssetMessageReceived -= Observe; }

                    // Reconnecting the same Editor must not undo its local
                    // deletion or lose the source needed by a teammate.
                    yield return live.Drop();
                    yield return live.Connect("ci-texture-author");
                    yield return Until(() => TeamForgeAssetEditService.IsReady, "the reconnected asset snapshot");
                    peer.EditAsset(material, typeof(Material), ("float:_Metallic", TeamForgeComponentEdits.Number, "0.75"));
                    yield return Until(() => peer.IsAnswered && paint.GetFloat("_Metallic") == 0.75f,
                        "an independent material edit after reconnect");
                    Assert.That(File.Exists(path), Is.False, "Reconnecting did not undo the local deletion.");

                    using (var late = new ProtocolTeammate("ci-texture-late", readAssetSnapshots: true))
                    {
                        yield return live.Join(late);
                        yield return Until(() => late.ContentsOf(guid) != null, "the texture from the late participant's snapshot");
                        Assert.That(late.ContentsOf(guid), Is.EqualTo(bytes));
                        Assert.That(late.Media[guid].path, Is.EqualTo(path));
                        Assert.That(TeamForgeNewAssets.Unpack(late.Media[guid].meta), Is.EqualTo(meta));
                        Assert.That(peer.AssetValue(material, "texture:_MainTex"), Is.EqualTo(reference));
                        Assert.That(peer.AssetValue(material, "float:_Metallic"), Is.EqualTo("0.75"));
                        Assert.That(File.Exists(path), Is.False, "The local deletion still stands.");
                        Assert.That(late.Refusals, Is.Empty);
                        Assert.That(peer.Refusals, Is.Empty);
                    }
                }
            }
            finally
            {
                if (paintPath != null) AssetDatabase.DeleteAsset(paintPath);
                if (path != null && File.Exists(path)) AssetDatabase.DeleteAsset(path);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_ANewModelIsThereBeforeItsInstances()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-model");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");

                var path = NewFile("Rock.obj", Encoding.ASCII.GetBytes("o Rock\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n"));
                var guid = AssetDatabase.AssetPathToGUID(path);
                var placed = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(path));
                placed.name = "Mine";
                Undo.RegisterCreatedObjectUndo(placed, "Place");
                yield return Until(() => SharedRow(placed)?.PrefabAssetGuid == guid && teammate.Prefabs.Count == 2, "the instance of the new model");
                Assert.That(teammate.Prefabs, Is.EqualTo(new[] { "model " + guid, "instance " + guid }));

                yield return live.LeaveAndReopen();
                AssetDatabase.DeleteAsset(path);
                TeamForgeNewAssets.Clear();
                yield return live.Connect("ci-model-late");
                yield return Until(() => GameObject.Find("Mine") != null, "the instance");
                Assert.That(AssetDatabase.AssetPathToGUID(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(GameObject.Find("Mine"))), Is.EqualTo(guid));
                yield return live.UntilSameAsServer(GameObject.Find("Ground").scene);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        // As downloaded models come: Unity looks for the colors and the picture only when it imports the model.
        [UnityTest]
        public IEnumerator RealServer_AModelHasItsColorsAndPictureHowever([Values] bool isModelFirst)
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-model-colors");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");

                var name = "Rock" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var folder = TemporaryFolder + "/" + name;
                var picture = new Texture2D(4, 4);
                (string Name, byte[] Bytes, string Importer)[] files =
                {
                    (name + ".obj", Encoding.ASCII.GetBytes($"mtllib {name}.mtl\no Rock\nv 0 0 0\nv 1 0 0\nv 0 1 0\nvt 0 0\nvt 1 0\nvt 0 1\nusemtl Stone\nf 1/1 2/2 3/3\n"), "ModelImporter"),
                    (name + ".mtl", Encoding.ASCII.GetBytes($"newmtl Stone\nKd 1 0 0\nmap_Kd {name}.png\n"), "DefaultImporter"),
                    (name + ".png", picture.EncodeToPNG(), "TextureImporter"),
                };
                UnityEngine.Object.DestroyImmediate(picture);
                if (!isModelFirst) Array.Reverse(files);
                foreach (var file in files)
                {
                    var guid = Guid.NewGuid().ToString("N");
                    teammate.MakeMedia(guid, folder + "/" + file.Name, file.Bytes, $"fileFormatVersion: 2\nguid: {guid}\n{file.Importer}:\n" +
                        (file.Importer == "TextureImporter" ? "  serializedVersion: 13\n  textureType: 0\n  textureShape: 1\n"
                        : file.Importer == "ModelImporter" ? "  serializedVersion: 22200\n  materials:\n    materialImportMode: 2\n    materialName: 0\n    materialSearch: 1\n    materialLocation: 1\n"
                        : string.Empty) + "  userData: \n");
                    yield return Until(() => AssetDatabase.GUIDToAssetPath(guid) == folder + "/" + file.Name && File.Exists(folder + "/" + file.Name) && !TeamForgeNewAssets.HasUnsent, file.Name);
                }
                Material Stone() => AssetDatabase.LoadAllAssetsAtPath($"{folder}/{name}.obj").OfType<Material>().FirstOrDefault(material => material.name == "Stone");
                yield return Until(() => Stone() is { } stone && stone != null && stone.mainTexture != null, "the picture on the model");
                Assert.That(teammate.Refusals, Is.Empty);

                // The same from here.
                var (mine, text) = (NewFile("Moss.mtl", Encoding.ASCII.GetBytes("newmtl Moss\nKd 0 1 0\n")), "newmtl Moss\nKd 0 1 0\n");
                yield return Until(() => teammate.ContentsOf(AssetDatabase.AssetPathToGUID(mine)) != null, "my colors");
                Assert.That(Encoding.ASCII.GetString(teammate.ContentsOf(AssetDatabase.AssetPathToGUID(mine))), Is.EqualTo(text));
                AssetDatabase.DeleteAsset(mine);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        // The Coordinator checks the same.
        [TestCase("Assets/A.PNG", ExpectedResult = true)]
        [TestCase("Assets/\uC18C\uB9AC/step 1.wav", ExpectedResult = true)]
        [TestCase("Assets/a.fbx", ExpectedResult = true)]
        [TestCase("Assets/a.otf", ExpectedResult = true)]
        [TestCase("Assets/a.psb", ExpectedResult = true)]
        [TestCase("Assets/a.glb", ExpectedResult = true)]
        [TestCase("Assets/a.gltf", ExpectedResult = false)]
        [TestCase("Assets/a.mtl", ExpectedResult = true)]
        [TestCase("Assets/a.ase", ExpectedResult = true)]
        [TestCase("Assets/a.blend", ExpectedResult = false)]
        [TestCase("Assets/a.png.meta", ExpectedResult = false)]
        [TestCase("Assets/a.cs", ExpectedResult = true)]
        [TestCase("Assets/a.dll", ExpectedResult = false)]
        [TestCase("Packages/a.png", ExpectedResult = false)]
        [TestCase("Assets/../a.png", ExpectedResult = false)]
        [TestCase("Assets/.git/a.png", ExpectedResult = false)]
        [TestCase("Assets/secrets/a.png", ExpectedResult = false)]
        [TestCase("Assets/e\u0301.png", ExpectedResult = false)]
        [TestCase("Assets/con/a.png", ExpectedResult = false)]
        [TestCase("Assets/Data/Items.JSON", ExpectedResult = true)]
        [TestCase("Assets/a.inputactions", ExpectedResult = true)]
        [TestCase("Assets/tokens.json", ExpectedResult = true)]
        [TestCase("Assets/Credentials.json", ExpectedResult = false)]
        [TestCase("Assets/server-token.txt", ExpectedResult = false)]
        [TestCase("Assets/a<|.json", ExpectedResult = false)]
        public bool AMediaFileGoesOnlyWhereOneCanBe(string path) => TeamForgeMediaFiles.IsMediaPath(path);

        [Test]
        public void AMediaFileHasTheSettingsOfItsOwnImporterOnly()
        {
            var sha256 = string.Concat(System.Linq.Enumerable.Repeat("ab", 32));
            var file = new TeamForgeAssetMediaDto { asset = MediaGuid, path = "Assets/a.png", sha256 = sha256, size = 1, meta = TeamForgeNewAssets.Pack(MediaMeta.Replace("\n", "\r\n")) };
            Assert.That(TeamForgeMediaAssets.TryRead(file, out var meta, out var hash), Is.True);
            Assert.That(meta, Is.EqualTo(MediaMeta));
            Assert.That(hash, Is.EqualTo("2ae2ad63a0dca1fcd8af34ce20819c6c"), "As the Coordinator names this version.");
            foreach (var other in new[] { MediaMeta.Replace("TextureImporter", "MonoImporter"), MediaMeta.Replace("TextureImporter", "ModelImporter"), MediaMeta + "MonoImporter:\n",
                MediaMeta.Replace("TextureImporter:", "MonoImporter:\nTextureImporter:"), MediaMeta.Replace("0123", "3210"), MediaMeta + "--- !u!115 &1\n", MediaMeta + "\t", string.Empty })
            {
                file.meta = TeamForgeNewAssets.Pack(other);
                Assert.That(TeamForgeMediaAssets.TryRead(file, out _, out _), Is.False, other);
            }
            file.meta = "?";
            Assert.That(TeamForgeMediaAssets.TryRead(file, out _, out _), Is.False);
        }

        [Test]
        public void TextAndShadersHaveUnitysOwnImporter()
        {
            const string start = "fileFormatVersion: 2\nguid: " + MediaGuid + "\n";
            const string graph = "ScriptedImporter:\n  userData: \n  script: {fileID: 11500000, guid: 625f186215c104763be7675aa2d941aa, type: 3}\n";
            const string input = "ScriptedImporter:\n  script: {fileID: 11500000, guid: 8404be70184654265930450def6a9037, type: 3}\n  generateWrapperCode: ";
            bool IsValid(string path, string settings) => TeamForgeMediaFiles.IsValidMeta(start + settings, MediaGuid, path);
            foreach (var (path, settings) in new[] { ("Assets/a.json", "TextScriptImporter:\n"), ("Assets/a.shader", "ShaderImporter:\n"), ("Assets/a.ShaderGraph", graph),
                ("Assets/a.inputactions", input + "0\n"), ("Assets/StreamingAssets/a.json", "DefaultImporter:\n"),
                ("Assets/a.inputactions", input + "1\n  wrapperCodePath: \n"), ("Assets/a.inputactions", input + "1\n  wrapperCodePath: Assets/Editor/a.cs\n") })
                Assert.That(IsValid(path, settings), Is.True, path);
            foreach (var (path, settings) in new[] { ("Assets/a.json", graph), ("Assets/a.json", "DefaultImporter:\n"), ("Assets/a.shadergraph", "ScriptedImporter:\n"),
                ("Assets/a.shadergraph", input + "0\n"), ("Assets/a.shadergraph", graph + graph), ("Assets/a.inputactions", input + "2\n"),
                ("Assets/a.inputactions", input + "1\n  wrapperCodePath: ../a.cs\n"), ("Assets/a.inputactions", input + "1\n  wrapperCodePath: C:/a.cs\n"),
                // None of these is what Unity itself writes, and it would read another importer or a script to write.
                ("Assets/a.inputactions", "ScriptedImporter:\n generateWrapperCode: 1\n userData:\n" + input.Substring(input.IndexOf('\n') + 1) + "0\n"),
                ("Assets/a.inputactions", "ScriptedImporter:\n    generateWrapperCode: 1\n" + input.Substring(input.IndexOf('\n') + 1) + "0\n"),
                ("Assets/a.inputactions", input + "0\n  \"generateWrapperCode\": 1\n"), ("Assets/a.inputactions", input + "0\u2028  generateWrapperCode: 1\n"),
                ("Assets/StreamingAssets/a.json", "TextScriptImporter:\n") })
                Assert.That(IsValid(path, settings), Is.False, path + " " + settings);
            Assert.That(TeamForgeMediaFiles.IsCode("Assets/a.InputActions", start + input + "1\n"), Is.True, "Unity writes a script from it.");
            Assert.That(TeamForgeMediaFiles.IsCode("Assets/a.inputactions", start + input + "0\n"), Is.False);
        }

        // Unity's own of each kind that this Project can import.
        [TestCase("Data.json", "{ \"speed\": 3 }")]
        [TestCase("Notes.md", "# Notes")]
        [TestCase("Level.bytes", "\0\u0001")]
        [TestCase("Table.csv", "a,b")]
        [TestCase("Tint.shader", TintShader)]
        [TestCase("Tint.hlsl", "#define TINT 1")]
        [TestCase("Intro.mp4", "\0\0\0\u0018ftypmp42\0\0\0\0mp42isom")]
        [TestCase("Rock.mtl", "newmtl Stone\nKd 1 0 0\n")]
        [TestCase("Chair.dae", "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<COLLADA xmlns=\"http://www.collada.org/2005/11/COLLADASchema\" version=\"1.4.1\"/>\n")]
        [TestCase("Tint.compute", "#pragma kernel Main\n[numthreads(1,1,1)] void Main() {}\n")]
        [TestCase("Star.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"32\" height=\"32\"><rect width=\"16\" height=\"16\" fill=\"#ff0000\"/></svg>\n")]
        [TestCase("Theme.tss", "@import url(\"unity-theme://default\");\nVisualElement {}\n")]
        [TestCase("Look.uss", "VisualElement { color: red; }\n")]
        [TestCase("Panel.uxml", "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"><ui:Label text=\"Hi\" /></ui:UXML>\n")]
        public void AFileUnityImportsHasTheSettingsThatTeammatesTake(string name, string text)
        {
            string path = null;
            try
            {
                EnsureTemporaryFolder();
                // There is no picture in this video and nothing in this model, and Unity says so.
                LogAssert.ignoreFailingMessages = name.EndsWith(".mp4") || name.EndsWith(".dae");
                path = NewFile(name, Encoding.ASCII.GetBytes(text));
                var version = TeamForgeMediaFiles.Read(path);
                Assert.That(version.IsKind, Is.True);
                Assert.That(TeamForgeMediaFiles.IsValidMeta(version.Meta, AssetDatabase.AssetPathToGUID(path), path), Is.True, "What Unity writes: " + version.Meta);
            }
            finally
            {
                if (path != null) AssetDatabase.DeleteAsset(path);
                RemoveTemporaryFolderIfEmpty();
            }
        }

        // Unity's own of each kind that only its Editor can make.
        [TestCase(".shadervariants")]
        [TestCase(".fontsettings")]
        [TestCase(".flare")]
        [TestCase(".giparams")]
        [TestCase(".preset")]
        [TestCase(".guiskin")]
        [TestCase(".signal")]
        public void AnAssetUnityWritesIsOneThatTeammatesTake(string extension)
        {
            EnsureTemporaryFolder();
            var path = $"{TemporaryFolder}/{Guid.NewGuid():N}{extension}";
            var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
            try
            {
                AssetDatabase.CreateAsset(extension switch
                {
                    ".shadervariants" => new ShaderVariantCollection(),
                    ".fontsettings" => new Font(),
                    ".flare" => new Flare(),
                    ".giparams" => new LightmapParameters(),
                    ".preset" => new UnityEditor.Presets.Preset(material),
                    ".guiskin" => ScriptableObject.CreateInstance<GUISkin>(),
                    _ => (UnityEngine.Object)ScriptableObject.CreateInstance<TeamForgeAssetEditProbe>(),
                }, path);
                AssetDatabase.SaveAssets();
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(AssetDatabase.LoadMainAssetAtPath(path), out var guid, out long id), Is.True);
                Assert.That(TeamForgeNewAssets.IsValid($"{guid}:{id}", path, TeamForgeNewAssets.Pack(File.ReadAllText(path)), out _), Is.True, File.ReadAllText(path));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(material);
                AssetDatabase.DeleteAsset(path);
                RemoveTemporaryFolderIfEmpty();
            }
        }

        private const string TintShader = "Shader \"Hidden/TeamForge Test Tint\" { Properties { _Color (\"Color\", Color) = (1,1,1,1) } SubShader { Pass { Color [_Color] } } }";

        [UnityTest]
        public IEnumerator RealServer_TextAndShadersGoToEveryoneWhenTheyAreSaved()
        {
            string dataPath = null;
            using (var live = new SavedSceneSession(() =>
            {
                dataPath = NewFile("Data.json", Encoding.ASCII.GetBytes("{ \"speed\": 1 }"));
                new GameObject("Ground");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-text");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var dataGuid = AssetDatabase.AssetPathToGUID(dataPath);
                // The file is read before anyone would start to edit.
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;

                // One that everyone had from the start is edited here, then by the teammate.
                var mine = Encoding.ASCII.GetBytes("{ \"speed\": 2 }");
                File.WriteAllBytes(dataPath, mine);
                // Not Refresh: it would also find the script that a test before this one deleted, and reload in the middle of this one.
                AssetDatabase.ImportAsset(dataPath);
                yield return Until(() => teammate.ContentsOf(dataGuid) != null, "the text to be shared");
                Assert.That(teammate.ContentsOf(dataGuid), Is.EqualTo(mine));
                var meta = TeamForgeMediaFiles.ReadMeta(dataPath);
                teammate.MakeMedia(dataGuid, dataPath, Encoding.ASCII.GetBytes("{ \"speed\": 3 }"), meta, TeamForgeMediaFiles.Read(dataPath).Hash);
                yield return Until(() => AssetDatabase.LoadAssetAtPath<TextAsset>(dataPath).text.Contains("3"), "the teammate's text");

                // A new shader and a Material that uses it.
                var shaderPath = NewFile("Tint.shader", Encoding.ASCII.GetBytes(TintShader));
                var shaderGuid = AssetDatabase.AssetPathToGUID(shaderPath);
                var tint = NewAsset(new Material(AssetDatabase.LoadAssetAtPath<Shader>(shaderPath)), "Tint.mat");
                yield return Until(() => teammate.ContentsOf(shaderGuid) != null, "the shader to be shared");
                Assert.That(Encoding.ASCII.GetString(teammate.ContentsOf(shaderGuid)), Is.EqualTo(TintShader));

                // What cannot go is listed until it can, or is gone.
                var emptyPath = NewFile("Notes.txt", Array.Empty<byte>());
                var otherPath = NewFile("Tool.other", new byte[] { 1, 2, 3 });
                var (emptyGuid, otherGuid) = (AssetDatabase.AssetPathToGUID(emptyPath), AssetDatabase.AssetPathToGUID(otherPath));
                bool IsListed(string guid) => TeamForgeDifferences.Items.Any(item => item.key == guid);
                yield return Until(() => IsListed(emptyGuid) && IsListed(otherGuid), "what teammates did not get to be listed");
                Assert.That(TeamForgeDifferences.Items.Any(item => item.key == dataGuid || item.key == shaderGuid), Is.False);
                File.WriteAllText(emptyPath, "Now it says something.");
                AssetDatabase.ImportAsset(emptyPath);
                yield return Until(() => teammate.ContentsOf(emptyGuid) != null && !IsListed(emptyGuid), "the text to be shared after all");
                Assert.That(IsListed(otherGuid), Is.True);
                AssetDatabase.DeleteAsset(otherPath);
                yield return Until(() => !IsListed(otherGuid), "what is gone to leave the list");
                Assert.That(teammate.Refusals, Is.Empty);
                foreach (var made in new[] { AssetDatabase.GetAssetPath(tint), shaderPath, dataPath, emptyPath }) AssetDatabase.DeleteAsset(made);
            }
        }

        [Test]
        public void ASpriteAtlasHasTheSettingsThatTeammatesTake()
        {
            string path = null;
            try
            {
                EnsureTemporaryFolder();
                path = AssetDatabase.GenerateUniqueAssetPath($"{TemporaryFolder}/Icons.spriteatlasv2");
                UnityEditor.U2D.SpriteAtlasAsset.Save(new UnityEditor.U2D.SpriteAtlasAsset(), path);
                AssetDatabase.ImportAsset(path);
                var version = TeamForgeMediaFiles.Read(path);
                Assert.That(version.IsKind, Is.True, "What Unity writes: " + File.ReadAllText(path));
                Assert.That(TeamForgeMediaFiles.IsValidMeta(version.Meta, AssetDatabase.AssetPathToGUID(path), path), Is.True, "What Unity writes: " + version.Meta);
            }
            finally
            {
                if (path != null) AssetDatabase.DeleteAsset(path);
                RemoveTemporaryFolderIfEmpty();
            }
        }

        [Test]
        public void AFileOfAnotherKindIsNotPassedOverInSilence()
        {
            foreach (var path in new[] { "Assets/a.dll", "Assets/a.blend", "Assets/a.preset" }) Assert.That(TeamForgeMediaFiles.IsMedia(path), Is.False, path);
            Assert.That(TeamForgeNewAssets.OtherKind("Assets/a.dll", true), Does.StartWith("'Assets/a.dll'").And.Contain("팀원"));
            Assert.That(TeamForgeNewAssets.OtherKind("Assets/a.dll", false), Does.Contain("not sent to teammates"));
            Assert.That(TeamForgeNewAssets.OtherPlace("Packages/com.mine/a.mat", true), Does.StartWith("'Packages/com.mine/a.mat'").And.Contain("Packages 폴더"));
            // One from Unity's server, which nobody edits.
            Assert.That(TeamForgeSharedPackages.PackageOf("Packages/com.unity.ugui/package.json", DateTime.MinValue), Is.Null);
        }

        [Test]
        public void TheListOfDifferencesHasTheLastWordOnEach()
        {
            var before = TeamForgeDifferences.Keep();
            TeamForgeDifferences.Clear();
            try
            {
                TeamForgeDifferences.Add("a", "first", "처음");
                TeamForgeDifferences.Add("b", "other", "다른 것");
                var shown = TeamForgeDifferences.Items;
                TeamForgeDifferences.Add("a", "second", "다음");
                Assert.That(TeamForgeDifferences.Items.Select(item => TeamForgeDifferences.Describe(item, false)), Is.EqualTo(new[] { "second", "other" }));
                Assert.That(TeamForgeDifferences.Describe(TeamForgeDifferences.Items[0], true), Is.EqualTo("다음"));
                // The user has not seen the second one yet.
                TeamForgeDifferences.Dismiss(shown);
                Assert.That(TeamForgeDifferences.Items.Select(item => item.key), Is.EqualTo(new[] { "a" }));
                var kept = TeamForgeDifferences.Keep();
                TeamForgeDifferences.Remove("a");
                Assert.That(TeamForgeDifferences.Items, Is.Empty);
                TeamForgeDifferences.Restore(kept);
                Assert.That(TeamForgeDifferences.Items.Single().english, Is.EqualTo("second"));
                TeamForgeDifferences.Add("theirs component 1 Light", "light", "빛");
                TeamForgeDifferences.Add("component 12 Light", "light", "빛");
                TeamForgeDifferences.RemoveOf("component 1 ");
                Assert.That(TeamForgeDifferences.Items.Select(item => item.key), Is.EqualTo(new[] { "a", "component 12 Light" }));
                for (var index = 0; index < TeamForgeDifferences.MaximumItems + 5; index++) TeamForgeDifferences.Add("file " + index, "file", "파일");
                Assert.That(TeamForgeDifferences.Items.Count, Is.EqualTo(TeamForgeDifferences.MaximumItems));
            }
            finally
            {
                TeamForgeDifferences.Clear();
                TeamForgeDifferences.Restore(before);
            }
        }

        [Test]
        public void AScriptIsCodeWhateverItsSettings()
        {
            const string start = "fileFormatVersion: 2\nguid: " + MediaGuid;
            foreach (var (path, settings) in new[] { ("Assets/a.cs", string.Empty), ("Assets/a.CS", "\n"), ("Assets/a.cs", "\nMonoImporter:\n  executionOrder: 0\n"),
                ("Assets/a.asmdef", "\nAssemblyDefinitionImporter:\n"), ("Assets/a.asmref", "\nAssemblyDefinitionReferenceImporter:\n") })
            {
                Assert.That(TeamForgeMediaFiles.IsValidMeta(start + settings, MediaGuid, path), Is.True, path + settings);
                Assert.That(TeamForgeMediaFiles.IsCode(path), Is.True, path);
                Assert.That(TeamForgeAssetMoves.IsMovedPath(path), Is.True, path);
                Assert.That(TeamForgeMediaFiles.IsKind(path, new byte[] { 0x4d, 0x5a, 0 }), Is.False, path);
            }
            foreach (var (path, settings) in new[] { ("Assets/a.cs", "\nTextScriptImporter:\n"), ("Assets/a.cs", "\n  executionOrder: 0\n"), ("Assets/a.txt", "\n"),
                ("Assets/a.asmdef", "\nMonoImporter:\n"), ("Assets/StreamingAssets/a.cs", "\n") })
                Assert.That(TeamForgeMediaFiles.IsValidMeta(start + settings, MediaGuid, path), Is.False, path + settings);
            Assert.That(TeamForgeMediaFiles.IsCode("Assets/a.cs.txt"), Is.False);
        }

        [Test]
        public void AnOfferSaysWhoAndWhat()
        {
            var offers = new[] { new TeamForgeSharedScripts.Offer { Path = "Assets/A.cs", By = "Mina", IsNew = true },
                new TeamForgeSharedScripts.Offer { Path = "Assets/B.cs", By = "Mina", IsChangedHere = true } };
            Assert.That(TeamForgeSharedScripts.Summary(offers, false), Does.StartWith("Mina sent 2 scripts."));
            Assert.That(TeamForgeSharedScripts.Summary(offers, true), Does.StartWith("Mina: 스크립트 2개"));
            Assert.That(TeamForgeSharedScripts.Describe(offers[0], false), Is.EqualTo("Assets/A.cs · Mina · new"));
            Assert.That(TeamForgeSharedScripts.Describe(offers[1], false), Does.Contain("(mine)"));
        }

        [Test]
        public void ALookShowsWhatDoesNotShow()
        {
            var lines = TeamForgeSharedScripts.LinesOf(Encoding.UTF8.GetBytes("\uFEFFint a;\r\n\tint b; //\u202E x\u200B\u2028Evil();\n<b>가</b> 😀\u3164\U000E0041"));
            Assert.That(lines, Is.EqualTo(new[] { "int a;", "    int b; //\\u202E x\\u200B", "Evil();", "<b>가</b> 😀\\u3164\\uE0041" }));
        }

        [Test]
        public void ALookShowsWhatATeammatesVersionChanges()
        {
            string Shown(string own, string theirs) => string.Join("|", TeamForgeSharedScripts
                .ChangesOf(own?.Split(' ').ToList(), theirs.Split(' ').ToList()).Select(line => $"{line.Mark}{line.Number}{line.Text}"));
            Assert.That(Shown("a b c d", "a x c d e"), Is.EqualTo(" 1a|-0b|+2x| 3c| 4d|+5e"));
            Assert.That(Shown("a { b } c", "a { } c"), Is.EqualTo(" 1a| 2{|-0b| 3}| 4c"));
            Assert.That(Shown("a b", "b a"), Has.Length.EqualTo("-0a| 1b|+2a".Length), "A line that moved is one that goes and one that comes.");
            Assert.That(Shown("a b", "a b"), Is.EqualTo(" 1a| 2b"));
            Assert.That(Shown(null, "a b"), Is.EqualTo(" 1a| 2b"), "Nothing to compare with.");
        }

        // Unity does not compile what is in StreamingAssets, so nothing is loaded again in the middle of this.
        [UnityTest]
        public IEnumerator RealServer_NothingOfATeammatesScriptIsHereBeforeItIsTaken()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var hadFolder = AssetDatabase.IsValidFolder("Assets/StreamingAssets");
                var folder = "Assets/StreamingAssets/TeamForgeCi" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-scripts");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");

                var guid = Guid.NewGuid().ToString("N");
                var path = folder + "/Player.cs";
                var meta = $"fileFormatVersion: 2\nguid: {guid}\nDefaultImporter:\n  userData: \n";
                byte[] Version(int number) => Encoding.ASCII.GetBytes($"class Player {{ const int Version = {number}; }}\n");
                string HashOf(byte[] bytes) => TeamForgeMediaFiles.HashOf(TeamForgeMediaFiles.Sha256Of(new MemoryStream(bytes)), meta);
                IEnumerator Wait(double seconds)
                {
                    for (var end = EditorApplication.timeSinceStartup + seconds; EditorApplication.timeSinceStartup < end;) yield return null;
                }
                try
                {
                    teammate.MakeMedia(guid, path, Version(1), meta);
                    yield return Until(() => TeamForgeSharedScripts.Offers.Count == 1, "the script to be offered");
                    var first = TeamForgeSharedScripts.Offers;
                    Assert.That(first[0].IsNew, Is.True);
                    Assert.That(first[0].By, Is.Not.Empty);
                    yield return Wait(1.5);
                    Assert.That(AssetDatabase.IsValidFolder(folder), Is.False);
                    var part = "Library/TeamForge/Media/" + TeamForgeMediaFiles.Sha256Of(new MemoryStream(Version(1)));
                    Assert.That(File.Exists(part), Is.False, "Nor a download.");
                    TeamForgeMediaAssets.Look(first[0].Version);
                    yield return Until(() => TeamForgeMediaAssets.Seen(first[0].Version) != null, "what the script says");
                    Assert.That(TeamForgeMediaAssets.Seen(first[0].Version), Is.EqualTo(Version(1)));
                    Assert.That(File.Exists(part) || AssetDatabase.IsValidFolder(folder), Is.False, "Looking leaves nothing here.");

                    // What the user took is what they saw, and no later one.
                    yield return Until(() => teammate.IsAnswered, "the teammate's answer");
                    teammate.MakeMedia(guid, path, Version(2), meta, HashOf(Version(1)));
                    yield return Until(() => TeamForgeSharedScripts.Offers.Count == 1 && TeamForgeSharedScripts.Offers[0].Version != first[0].Version, "the next version");
                    TeamForgeSharedScripts.Take(first);
                    yield return Wait(1.5);
                    Assert.That(File.Exists(path), Is.False);
                    TeamForgeSharedScripts.Take(TeamForgeSharedScripts.Offers);
                    yield return Until(() => AssetDatabase.AssetPathToGUID(path) == guid && File.Exists(path), "the script");
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(Version(2)));
                    Assert.That(TeamForgeSharedScripts.Offers, Is.Empty);

                    // Changed by both, and renamed by the teammate: mine is kept as text, which does not compile.
                    var renamed = folder + "/Hero.cs";
                    teammate.MakeMedia(guid, renamed, Version(3), meta, HashOf(Version(2)));
                    yield return Until(() => TeamForgeSharedScripts.Offers.Count == 1, "the third version");
                    Assert.That(TeamForgeSharedScripts.Offers[0].IsNew || TeamForgeSharedScripts.Offers[0].IsChangedHere, Is.False);
                    File.WriteAllBytes(path, Version(9));
                    AssetDatabase.ImportAsset(path);
                    yield return Until(() => TeamForgeSharedScripts.Offers.Count == 1 && TeamForgeSharedScripts.Offers[0].IsChangedHere, "my change to be noticed");
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(Version(9)));
                    bool IsSaidToWait() => TeamForgeDifferences.Items.Any(item => item.key == "script " + guid);
                    yield return Until(IsSaidToWait, "the user to be told that it is not sent now");
                    TeamForgeSharedScripts.Take(TeamForgeSharedScripts.Offers);
                    yield return Until(() => AssetDatabase.AssetPathToGUID(renamed) == guid && File.Exists(renamed), "the renamed script");
                    Assert.That(File.ReadAllBytes(renamed), Is.EqualTo(Version(3)));
                    Assert.That(File.Exists(path), Is.False);
                    Assert.That(IsSaidToWait(), Is.False);
                    Assert.That(File.ReadAllBytes(renamed + " (mine).txt"), Is.EqualTo(Version(9)));

                    // Mine go out by themselves.
                    var ownPath = folder + "/Mine.cs";
                    File.WriteAllBytes(ownPath, Version(5));
                    AssetDatabase.ImportAsset(ownPath);
                    yield return Until(() => teammate.ContentsOf(AssetDatabase.AssetPathToGUID(ownPath)) != null, "my script to be shared");
                    Assert.That(teammate.ContentsOf(AssetDatabase.AssetPathToGUID(ownPath)), Is.EqualTo(Version(5)));

                    // Two files with one name would be the same class twice.
                    var other = Guid.NewGuid().ToString("N");
                    teammate.MakeMedia(other, ownPath, Version(6), meta.Replace(guid, other));
                    yield return Until(() => TeamForgeSharedScripts.Offers.Count == 1 && TeamForgeSharedScripts.Offers[0].IsBlocked, "the name to be taken");
                    TeamForgeSharedScripts.Take(TeamForgeSharedScripts.Offers);
                    Assert.That(TeamForgeSharedScripts.Offers.Count, Is.EqualTo(1));
                    AssetDatabase.RenameAsset(ownPath, "Ours");
                    yield return Until(() => TeamForgeSharedScripts.Offers.Count == 1 && !TeamForgeSharedScripts.Offers[0].IsBlocked, "the name to be free");
                    TeamForgeSharedScripts.Take(TeamForgeSharedScripts.Offers);
                    yield return Until(() => AssetDatabase.AssetPathToGUID(ownPath) == other && File.Exists(ownPath), "the other script");

                    // A teammate moves one: it stays here until the user takes that too. Mine go out.
                    var moved = folder + "/Heroes/Hero.cs";
                    teammate.MoveAssets((guid, moved));
                    yield return Until(() => TeamForgeSharedScripts.Offers.Count == 1 && TeamForgeSharedScripts.Offers[0].MovedFrom == renamed, "the move to be offered");
                    yield return Wait(1.5);
                    Assert.That(File.Exists(renamed) && !File.Exists(moved), Is.True);
                    TeamForgeSharedScripts.Take(TeamForgeSharedScripts.Offers);
                    yield return Until(() => AssetDatabase.GUIDToAssetPath(guid) == moved && File.Exists(moved), "the script at its new place");
                    Assert.That(File.ReadAllBytes(moved), Is.EqualTo(Version(3)));
                    Assert.That(TeamForgeSharedScripts.Offers, Is.Empty);
                    Assert.That(AssetDatabase.RenameAsset(folder + "/Heroes", "People"), Is.Empty);
                    yield return Until(() => teammate.Moves.TryGetValue(guid, out var there) && there == folder + "/People/Hero.cs", "my folder with a script in it");
                    Assert.That(teammate.Refusals, Is.Empty);
                }
                finally { AssetDatabase.DeleteAsset(hadFolder ? folder : "Assets/StreamingAssets"); }
            }
        }

        [UnityTest]
        public IEnumerator RealServer_AFileThatTwoPeopleWroteInHasTheWorkOfBoth([Values("Player.cs", "Notes.txt")] string name)
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var hadFolder = AssetDatabase.IsValidFolder("Assets/StreamingAssets");
                var folder = "Assets/StreamingAssets/TeamForgeCi" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-text-of-both");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");

                var guid = Guid.NewGuid().ToString("N");
                var path = folder + "/" + name;
                var meta = $"fileFormatVersion: 2\nguid: {guid}\nDefaultImporter:\n  userData: \n";
                byte[] Player(string jump, string walk) => Encoding.UTF8.GetBytes("class Player\n{\n    // 뛰기\n    float Jump() => " + jump + ";\n\n    // 걷기\n    float Walk() => " + walk + ";\n}\n");
                string HashOf(byte[] bytes) => TeamForgeMediaFiles.HashOf(TeamForgeMediaFiles.Sha256Of(new MemoryStream(bytes)), meta);
                bool Has(byte[] bytes) => File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(bytes);
                // Both begin with `before`. Mine is saved here, and the teammate's is shared first.
                IEnumerator WriteBoth(byte[] before, byte[] mine, byte[] theirs)
                {
                    if (mine != null) File.WriteAllBytes(path, mine);
                    teammate.MakeMedia(guid, path, theirs, meta, before == null ? string.Empty : HashOf(before));
                    if (!name.EndsWith(".cs", StringComparison.Ordinal)) yield break;
                    yield return Until(() => TeamForgeSharedScripts.Offers.Count == 1, "the script to be offered");
                    Assert.That(TeamForgeSharedScripts.Offers[0].IsChangedHere, Is.EqualTo(mine != null));
                    TeamForgeSharedScripts.Take(TeamForgeSharedScripts.Offers);
                }
                try
                {
                    yield return WriteBoth(null, null, Player("1f", "2f"));
                    yield return Until(() => AssetDatabase.AssetPathToGUID(path) == guid && Has(Player("1f", "2f")), "the file");
                    yield return Until(() => teammate.IsAnswered, "the teammate's answer");

                    // Only mine has other settings, and the teammate's still has those of before.
                    var settings = meta.Replace("userData: ", "userData: mine");
                    File.WriteAllText(path + ".meta", settings);
                    yield return WriteBoth(Player("1f", "2f"), Player("5f", "2f"), Player("1f", "7f"));
                    yield return Until(() => teammate.ContentsOf(guid) is { } shared && shared.SequenceEqual(Player("5f", "7f")), "the work of both to be shared");
                    Assert.That(Has(Player("5f", "7f")), Is.True);
                    Assert.That(Directory.GetFiles(folder, "*(mine)*"), Is.Empty, "Nothing of mine is missing.");
                    Assert.That(TeamForgeNewAssets.Unpack(teammate.Media[guid].meta), Is.EqualTo(settings));
                    Assert.That(File.ReadAllText(path + ".meta"), Is.EqualTo(settings));
                    meta = settings;

                    // And again from there. Both change one line now: nobody can tell what is meant.
                    yield return WriteBoth(Player("5f", "7f"), Player("6f", "7f"), Player("8f", "7f"));
                    yield return Until(() => Has(Player("8f", "7f")) && Directory.GetFiles(folder, "*(mine)*.txt").Length == 1, "both versions");
                    Assert.That(File.ReadAllBytes(Directory.GetFiles(folder, "*(mine)*.txt")[0]), Is.EqualTo(Player("6f", "7f")));
                    Assert.That(teammate.Refusals, Is.Empty);
                }
                finally { AssetDatabase.DeleteAsset(hadFolder ? folder : "Assets/StreamingAssets"); }
            }
        }

        [Test]
        public void WhatAFileBeginsWithFitsItsName()
        {
            bool Fits(string path, string head) => TeamForgeMediaFiles.IsKind(path, Array.ConvertAll(head.ToCharArray(), letter => (byte)letter));
            foreach (var (path, head) in new[] { ("a.png", "\u0089PNG\r\n\u001a\n"), ("a.png", "\u00ff\u00d8\u00ff"), ("a.tif", "II*\0"), ("a.wav", "RIFF1234WAVE"),
                ("a.aif", "FORM1234AIFF"), ("a.mp3", "ID3"), ("a.mp3", "\0\u00ff\u00fb"), ("a.fbx", "Kaydara FBX Binary"), ("a.obj", "v 0 0 0"), ("a.ttf", "\0\u0001\0\0"),
                ("a.mp4", "\0\0\0\u0018ftypmp42"), ("a.webm", "\u001a\u0045\u00df\u00a3"), ("a.avi", "RIFF1234AVI "), ("a.dae", "<COLLADA"), ("a.psb", "8BPS\0\u0002"), ("a.glb", "glTF\u0002\0\0\0"), ("a.aseprite", "1234\u00e0\u00a5") })
                Assert.That(Fits(path, head), Is.True, path);
            foreach (var (path, head) in new[] { ("a.png", "MZ"), ("a.wav", "RIFF1234AVI "), ("a.fbx", "BLENDER"), ("a.obj", "MZ\0"), ("a.ttf", "PK"), ("a.tga", "MZ"),
                ("a.mp4", "MZ123456"), ("a.avi", "RIFF1234WAVE"), ("a.spriteatlasv2", "MZ"), ("a.spriteatlas", "MZ"), ("a.psb", "8BPS\0\u0001"), ("a.glb", "glTF\u0001\0\0\0"), ("a.ase", "MZ") })
                Assert.That(Fits(path, head), Is.False, path);
        }

        [Test]
        public void AFileThatIsReadHasItsContentsAndSettings()
        {
            string path = null;
            try
            {
                EnsureTemporaryFolder();
                var bytes = Image(8, 3);
                path = NewFile("Read.tga", bytes);
                var version = TeamForgeMediaFiles.Read(path);
                Assert.That(version.IsKind, Is.True);
                Assert.That(version.Size, Is.EqualTo(bytes.Length));
                Assert.That(TeamForgeMediaFiles.ReadPart(path, 18, 5), Is.EqualTo(new List<byte>(bytes).GetRange(18, 5)));
                Assert.That(TeamForgeMediaFiles.IsValidMeta(version.Meta, AssetDatabase.AssetPathToGUID(path), path), Is.True, "What Unity writes: " + version.Meta);
                Assert.That(TeamForgeMediaFiles.IsComplete(path, version.Sha256, path), Is.True);
                Assert.That(TeamForgeMediaFiles.IsBehindLink(path), Is.False);
                Assert.That(TeamForgeMediaFiles.Read(path + "x"), Is.Null);
            }
            finally
            {
                if (path != null) AssetDatabase.DeleteAsset(path);
                RemoveTemporaryFolderIfEmpty();
            }
        }

        // Someone who could not get a teammate's file must not take it from the others.
        [Test]
        public void AFileThatNeverCameHereWasNotDeletedHere()
        {
            try
            {
                TeamForgeMediaAssets.OnMessage("asset_media_applied", JsonUtility.ToJson(new AssetMediaAppliedMessage { type = "asset_media_applied", asset = MediaGuid,
                    path = "Assets/a.png", sha256 = new string('a', 64), size = 1, meta = TeamForgeNewAssets.Pack(MediaMeta), connectionId = "teammate" }), "me");
                Assert.That(TeamForgeMediaAssets.IsInSession(MediaGuid), Is.True);
                TeamForgeMediaAssets.Lost();
                TeamForgeMediaAssets.NoteDeleted();
                var toTakeBack = typeof(TeamForgeMediaAssets).GetField("ToTakeBack", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                Assert.That(toTakeBack?.GetValue(null), Is.Empty);
            }
            finally
            {
                TeamForgeMediaAssets.Clear();
            }
        }

        private static string NewFile(string name, byte[] bytes)
        {
            var path = AssetDatabase.GenerateUniqueAssetPath($"{TemporaryFolder}/{name}");
            File.WriteAllBytes(path, bytes);
            AssetDatabase.ImportAsset(path);
            return path;
        }

        // An uncompressed TGA, which needs no encoder.
        private static byte[] Image(int size, int seed)
        {
            var bytes = new byte[18 + size * size * 3];
            new System.Random(seed).NextBytes(bytes);
            Array.Clear(bytes, 0, 18);
            bytes[2] = 2;
            bytes[12] = bytes[14] = (byte)size;
            bytes[13] = bytes[15] = (byte)(size >> 8);
            bytes[16] = 24;
            return bytes;
        }
    }
}
