using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Assets renamed and moved in the Project window during a Session (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        public IEnumerator RealServer_AnAssetThatIsMovedMovesInEveryProject()
        {
            Material paint = null;
            string oldFolder = null, imagePath = null;
            using (var live = new SavedSceneSession(() =>
            {
                oldFolder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(TemporaryFolder, "Old"));
                paint = new Material(Shader.Find("Standard"));
                AssetDatabase.CreateAsset(paint, oldFolder + "/Paint.mat");
                imagePath = oldFolder + "/Image.tga";
                File.WriteAllBytes(imagePath, Image(8, 20));
                AssetDatabase.ImportAsset(imagePath);
                new GameObject("Wall", typeof(MeshRenderer)).GetComponent<MeshRenderer>().sharedMaterial = paint;
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-moves");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Wall")) != null, "the Session");
                var paintGuid = AssetDatabase.AssetPathToGUID(oldFolder + "/Paint.mat");
                var imageGuid = AssetDatabase.AssetPathToGUID(imagePath);
                var newFolder = AssetDatabase.GenerateUniqueAssetPath(live.Folder + "/New");
                var theirFolder = AssetDatabase.GenerateUniqueAssetPath(live.Folder + "/Theirs");
                string PlaceOf(string guid) => AssetDatabase.GUIDToAssetPath(guid);
                string SharedPlaceOf(string guid) => teammate.Moves.TryGetValue(guid, out var place) ? place : null;

                // A folder that everyone had from the start.
                Assert.That(AssetDatabase.MoveAsset(oldFolder, newFolder), Is.Empty);
                yield return Until(() => teammate.Moves.Count == 2, "the assets of the renamed folder");
                Assert.That(SharedPlaceOf(paintGuid), Is.EqualTo(newFolder + "/Paint.mat"));
                Assert.That(SharedPlaceOf(imageGuid), Is.EqualTo(newFolder + "/Image.tga"));

                // One made in the Session is renamed, and changed after that.
                var clip = NewAsset(new AnimationClip { frameRate = 60f }, "Walk.anim");
                var clipId = TeamForgeAssetReference.Of(clip);
                var clipGuid = clipId.Substring(0, 32);
                string TeammatesClip() => teammate.Files.FindLast(file => file.asset == clipId) is { } last ? TeamForgeNewAssets.Unpack(last.data) : string.Empty;
                yield return Until(() => TeammatesClip().Contains("m_SampleRate: 60") && !TeamForgeNewAssets.HasUnsent, "the new clip");
                Assert.That(AssetDatabase.MoveAsset(PlaceOf(clipGuid), newFolder + "/Run.anim"), Is.Empty);
                yield return Until(() => SharedPlaceOf(clipGuid) == newFolder + "/Run.anim" && !TeamForgeNewAssets.HasUnsent, "the clip under its new name");
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Files, Has.Count.EqualTo(1), "The name that Unity writes into the file goes with the move.");
                // What a teammate changed at the same moment is no conflict with that.
                teammate.MakeAsset(clipId, SharedPlaceOf(clipGuid), TeammatesClip().Replace("m_SampleRate: 60", "m_SampleRate: 48"), TeamForgeNewAssets.HashOf(TeammatesClip()));
                yield return Until(() => AssetDatabase.LoadAssetAtPath<AnimationClip>(PlaceOf(clipGuid)).frameRate == 48f, "the teammate's change");
                Assert.That(File.ReadAllText(PlaceOf(clipGuid)).Replace("\r\n", "\n"), Does.Contain("\n  m_Name: Run\n"), "The text was from before the new name.");
                Assert.That(File.Exists(newFolder + "/Run (mine).anim"), Is.False);
                SetRate(clipGuid, 30f);
                yield return Until(() => TeammatesClip().Contains("m_SampleRate: 30") && !TeamForgeNewAssets.HasUnsent, "the changed clip");
                Assert.That(SharedPlaceOf(clipGuid), Is.EqualTo(newFolder + "/Run.anim"));
                Assert.That(teammate.Files.TrueForAll(file => file.asset == clipId), Is.True, "It is still the same asset.");

                // A teammate moves both elsewhere, under other names.
                var (files, heard) = (teammate.Files.Count, teammate.MovesHeard);
                teammate.MoveAssets((clipGuid, theirFolder + "/Jog.anim"), (paintGuid, theirFolder + "/Wall paint.mat"));
                yield return Until(() => PlaceOf(clipGuid) == theirFolder + "/Jog.anim" && PlaceOf(paintGuid) == theirFolder + "/Wall paint.mat", "the teammate's moves");
                Assert.That(File.Exists(newFolder + "/Run.anim") || File.Exists(newFolder + "/Paint.mat"), Is.False);
                Assert.That(AssetDatabase.GetAssetPath(GameObject.Find("Wall").GetComponent<MeshRenderer>().sharedMaterial), Is.EqualTo(PlaceOf(paintGuid)));
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That((teammate.Files.Count, teammate.MovesHeard), Is.EqualTo((files, heard)), "What a teammate moved is not sent back.");
                SetRate(clipGuid, 24f);
                yield return Until(() => TeammatesClip().Contains("m_SampleRate: 24"), "a change after the teammate's move");

                // All that is in a folder goes to a new one, which is that folder with another name.
                var folderGuid = AssetDatabase.AssetPathToGUID(theirFolder);
                var renamedFolder = AssetDatabase.GenerateUniqueAssetPath(live.Folder + "/Renamed");
                teammate.MoveAssets((clipGuid, renamedFolder + "/Jog.anim"), (paintGuid, renamedFolder + "/Wall paint.mat"));
                yield return Until(() => PlaceOf(clipGuid) == renamedFolder + "/Jog.anim" && PlaceOf(paintGuid) == renamedFolder + "/Wall paint.mat", "the renamed folder");
                Assert.That(PlaceOf(folderGuid), Is.EqualTo(renamedFolder));
                Assert.That(AssetDatabase.LoadAssetAtPath<AnimationClip>(PlaceOf(clipGuid)).frameRate, Is.EqualTo(24f));
                theirFolder = renamedFolder;

                // To where this Project has another file.
                var takenPath = NewFile("Taken.tga", Image(8, 21));
                var takenGuid = AssetDatabase.AssetPathToGUID(takenPath);
                yield return Until(() => teammate.ContentsOf(takenGuid) != null, "the other image");
                teammate.MoveAssets((imageGuid, takenPath));
                yield return Until(() => PlaceOf(imageGuid) == takenPath.Insert(takenPath.LastIndexOf('.'), " 1"), "the image beside the other");
                Assert.That(PlaceOf(takenGuid), Is.EqualTo(takenPath));
                Assert.That(File.ReadAllBytes(takenPath), Is.EqualTo(Image(8, 21)));
                Assert.That(AssetDatabase.IsValidFolder(newFolder), Is.True, "The teammate has it still, although it is empty.");

                // The same for a new one, until the file that is there leaves.
                var secondPath = NewFile("Second.txt", new byte[] { 65 });
                var secondGuid = AssetDatabase.AssetPathToGUID(secondPath);
                yield return Until(() => teammate.ContentsOf(secondGuid) != null, "the second file");
                var newGuid = Guid.NewGuid().ToString("N");
                teammate.MakeMedia(newGuid, secondPath, new byte[] { 66 }, TeamForgeMediaFiles.ReadMeta(secondPath).Replace(secondGuid, newGuid));
                yield return Until(() => PlaceOf(newGuid) == secondPath.Insert(secondPath.LastIndexOf('.'), " 1"), "the new file beside the other");
                bool IsListed() => System.Linq.Enumerable.Any(TeamForgeDifferences.Items, item => item.english.Contains(secondPath));
                Assert.That(IsListed(), Is.True);
                heard = teammate.MovesHeard;
                Assert.That(AssetDatabase.MoveAsset(secondPath, live.Folder + "/Second mine.txt"), Is.Empty);
                yield return Until(() => PlaceOf(newGuid) == secondPath, "the new file at its place");
                Assert.That(File.ReadAllBytes(secondPath), Is.EqualTo(new byte[] { 66 }));
                yield return Until(() => SharedPlaceOf(secondGuid) == live.Folder + "/Second mine.txt" && !IsListed(), "the other one's new name");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.MovesHeard, Is.EqualTo(heard + 1), "Teammates have the new one there already.");
                Assert.That(teammate.Moves.ContainsKey(newGuid), Is.False);
                foreach (var guid in new[] { secondGuid, newGuid }) AssetDatabase.DeleteAsset(PlaceOf(guid));

                // Both go on while the connection is gone.
                yield return live.Drop();
                var minePath = live.Folder + "/Mine.anim";
                var meanwhilePath = live.Folder + "/Meanwhile.mat";
                Assert.That(AssetDatabase.MoveAsset(PlaceOf(clipGuid), minePath), Is.Empty);
                teammate.MoveAssets((paintGuid, meanwhilePath));
                yield return Until(() => teammate.IsAnswered, "the teammate's answer");
                yield return live.Connect("ci-moves");
                yield return Until(() => SharedPlaceOf(clipGuid) == minePath && PlaceOf(paintGuid) == meanwhilePath, "both moves");
                yield return Until(() => !TeamForgeNewAssets.HasUnsent, "the clip with its new name");

                // Someone else joins later, with what the Project Baseline has and where it has it.
                AssetDatabase.SaveAssets();
                yield return live.LeaveAndReopen();
                TeamForgeNewAssets.Clear();
                Assert.That(AssetDatabase.MoveAsset(meanwhilePath, live.Folder + "/Paint.mat"), Is.Empty);
                AssetDatabase.DeleteAsset(minePath);
                (files, heard) = (teammate.Files.Count, teammate.MovesHeard);
                yield return live.Connect("ci-moves-late");
                yield return Until(() => PlaceOf(paintGuid) == meanwhilePath && PlaceOf(clipGuid) == minePath && File.Exists(minePath), "everything at its place");
                Assert.That(AssetDatabase.LoadAssetAtPath<AnimationClip>(minePath).frameRate, Is.EqualTo(24f));
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(PlaceOf(imageGuid), Is.EqualTo(takenPath.Insert(takenPath.LastIndexOf('.'), " 1")), "It does not get another number.");
                Assert.That((teammate.Files.Count, teammate.MovesHeard), Is.EqualTo((files, heard)));
                Assert.That(AssetDatabase.DeleteAsset(takenPath), Is.True);
                yield return Until(() => PlaceOf(imageGuid) == takenPath, "the image at its place, which is free now");
                Assert.That(teammate.Refusals, Is.Empty);
                foreach (var guid in new[] { paintGuid, clipGuid, imageGuid, takenGuid }) AssetDatabase.DeleteAsset(PlaceOf(guid));
                foreach (var folder in new[] { newFolder, theirFolder }) AssetDatabase.DeleteAsset(folder);
            }
        }

        // Open or not, and with changes that nobody saved.
        [UnityTest]
        public IEnumerator RealServer_AScenesNewNameAndFolderAreShared()
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-moved-scenes");
                var ground = GameObject.Find("Ground");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(ground) != null, "the Session");
                var home = ground.scene;
                var (homeId, groundId, homePath) = (SharedRow(ground).SceneId, SharedRow(ground).ObjectId, home.path);
                string PlaceOf(string guid) => AssetDatabase.GUIDToAssetPath(guid);
                var levels = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(live.Folder, "Levels"));
                var cave = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                var rock = new GameObject("Rock");
                SceneManager.MoveGameObjectToScene(rock, cave);
                Assert.That(EditorSceneManager.SaveScene(cave, levels + "/Cave.unity"), Is.True);
                var caveId = AssetDatabase.AssetPathToGUID(levels + "/Cave.unity");
                yield return Until(() => SharedRow(rock) != null, "the second Scene to be shared");

                // Its folder, while it is open.
                var stages = live.Folder + "/Stages";
                Assert.That(AssetDatabase.MoveAsset(levels, stages), Is.Empty);
                yield return Until(() => teammate.Moves.TryGetValue(caveId, out var place) && place == stages + "/Cave.unity", "the renamed folder");
                rock.name = "Boulder";
                yield return Until(() => teammate.Rows.Values.Any(row => row.name == "Boulder"), "an edit in it after that");
                Assert.That(EditorSceneManager.SaveScene(cave), Is.True);
                EditorSceneManager.CloseScene(cave, true);

                // A teammate renames both: one is open and not saved, the other is closed.
                Undo.RecordObject(ground, "Rename");
                ground.name = "Soil";
                yield return Until(() => teammate.Rows[groundId].name == "Soil" && home.isDirty, "my name for it");
                var newHome = live.Folder + "/Main " + homeId.Substring(0, 6) + ".unity";
                teammate.MoveAssets((homeId, newHome), (caveId, live.Folder + "/Cavern.unity"));
                yield return Until(() => PlaceOf(homeId) == newHome && PlaceOf(caveId) == live.Folder + "/Cavern.unity", "the teammate's moves");
                Assert.That(ground != null && ground.name == "Soil" && ground.scene.path == newHome, Is.True, "It stays open with what is in it.");
                Assert.That(File.Exists(homePath), Is.False);
                teammate.SceneId = homeId;
                teammate.Rename(groundId, "Sand");
                yield return Until(() => ground.name == "Sand", "the teammate's name for it");
                cave = EditorSceneManager.OpenScene(live.Folder + "/Cavern.unity", OpenSceneMode.Additive);
                yield return live.UntilSameAsServer(cave);
                yield return live.UntilSameAsServer(ground.scene);

                // Who joins later has the first one where the Project Baseline has it.
                Assert.That(EditorSceneManager.SaveOpenScenes(), Is.True);
                EditorSceneManager.CloseScene(cave, true);
                yield return live.Leave();
                Assert.That(AssetDatabase.MoveAsset(newHome, homePath), Is.Empty);
                TeamForgeNewAssets.Clear();
                EditorSceneManager.OpenScene(homePath, OpenSceneMode.Single);
                yield return live.Connect("ci-moved-scenes-late");
                yield return Until(() => PlaceOf(homeId) == newHome && GameObject.Find("Sand") != null, "the Scene at its new place");
                yield return live.UntilSameAsServer(GameObject.Find("Sand").scene);
                Assert.That(teammate.Refusals, Is.Empty);
                Assert.That(AssetDatabase.IsValidFolder(stages), Is.True, "The teammate has it still, although it is empty.");
                AssetDatabase.DeleteAsset(stages);
                Assert.That(AssetDatabase.MoveAsset(newHome, homePath), Is.Empty);
                AssetDatabase.DeleteAsset(live.Folder + "/Cavern.unity");
            }
        }

        // The files of a large Project are read little by little after joining, and nobody waits for that.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_WhatIsSavedRightAfterJoiningReachesEveryone()
        {
            const int Count = 40;
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Ground");
                for (var index = 0; index < Count; index++) AssetDatabase.CreateAsset(new AnimationClip { frameRate = 60f }, $"{TemporaryFolder}/Early {index}.anim");
                AssetDatabase.CreateAsset(new TerrainData { size = new Vector3(10f, 5f, 10f) }, TemporaryFolder + "/Early hills.asset");
            }))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-early");
                yield return Until(() => TeamForgeNewAssets.IsFollowing, "the Session's files");
                Debug.Log($"All files were read before the first change: {TeamForgeNewAssets.HasReadAll}");
                for (var index = 0; index < Count; index++)
                {
                    var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{live.Folder}/Early {index}.anim");
                    clip.frameRate = 24f;
                    EditorUtility.SetDirty(clip);
                }
                var hills = AssetDatabase.LoadAssetAtPath<TerrainData>(live.Folder + "/Early hills.asset");
                hills.size = new Vector3(20f, 5f, 20f);
                EditorUtility.SetDirty(hills);
                AssetDatabase.SaveAssets();
                yield return Until(() => teammate.Files.Where(file => TeamForgeNewAssets.Unpack(file.data).Contains("m_SampleRate: 24")).Select(file => file.asset).Distinct().Count() == Count,
                    "the clips");
                yield return Until(() => teammate.ContentsOf(AssetDatabase.AssetPathToGUID(live.Folder + "/Early hills.asset")) != null, "the Terrain");
                yield return Until(() => !TeamForgeNewAssets.HasUnsent, "nothing left to send");
                for (var index = 0; index < Count; index++) AssetDatabase.DeleteAsset($"{live.Folder}/Early {index}.anim");
                AssetDatabase.DeleteAsset(live.Folder + "/Early hills.asset");
            }
        }

        private static void SetRate(string guid, float rate)
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(AssetDatabase.GUIDToAssetPath(guid));
            clip.frameRate = rate;
            EditorUtility.SetDirty(clip);
            AssetDatabase.SaveAssets();
        }

        [TestCase("Walk", "Run", ExpectedResult = "Run")]
        [TestCase("Walk", "Run (1)", ExpectedResult = "Run (1)")]
        [TestCase("Walk", "\uAC77\uAE30", ExpectedResult = "\"\\uAC77\\uAE30\"")]
        [TestCase("\"\\uAC77\\uAE30\"", "Walk", ExpectedResult = "Walk")]
        [TestCase("'a: b'", "Walk", ExpectedResult = "Walk")]
        [TestCase("\"goes", "Walk", ExpectedResult = "\"goes")]
        public string AFileGetsItsOwnNameInTextFromBeforeIt(string written, string name)
        {
            const string Other = "--- !u!206 &11\nBlendTree:\n  m_Name: Walk\n";
            string TextOf(string main) => $"%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n{Other}--- !u!91 &9100000\nAnimatorController:\n  m_Name: {main}\n  m_SerializedVersion: 5\n";
            var text = TeamForgeNewAssets.Named(TextOf(written), "0123456789abcdef0123456789abcdef:9100000", $"Assets/{name}.controller");
            Assert.That(text, Does.Contain(Other));
            var start = text.LastIndexOf("m_Name: ", StringComparison.Ordinal) + 8;
            var now = text.Substring(start, text.IndexOf('\n', start) - start);
            Assert.That(text, Is.EqualTo(TextOf(now)));
            return now;
        }

        // The Coordinator checks the same.
        [TestCase("Assets/a.mat", ExpectedResult = true)]
        [TestCase("Assets/\uC18C\uB9AC/a.PNG", ExpectedResult = true)]
        [TestCase("Assets/a b/c.txt", ExpectedResult = true)]
        [TestCase("Assets/a.shadergraph", ExpectedResult = true)]
        [TestCase("Assets/a.cs", ExpectedResult = true)]
        [TestCase("Assets/a.asmdef", ExpectedResult = true)]
        [TestCase("Assets/a.dll", ExpectedResult = false)]
        [TestCase("Assets/a.shader", ExpectedResult = true)]
        [TestCase("Assets/a.unity", ExpectedResult = true)]
        [TestCase("Assets/a.mat.meta", ExpectedResult = false)]
        [TestCase("Assets/../a.mat", ExpectedResult = false)]
        [TestCase("Packages/a.mat", ExpectedResult = false)]
        [TestCase("Assets/a\\..\\b.mat", ExpectedResult = false)]
        [TestCase("Assets/con/a.mat", ExpectedResult = false)]
        [TestCase("Assets/a /b.mat", ExpectedResult = false)]
        [TestCase("Assets/secrets/a.mat", ExpectedResult = false)]
        [TestCase("Assets/e\u0301.mat", ExpectedResult = false)]
        public bool AnAssetIsMovedOnlyWhereOneCanBe(string path) => TeamForgeAssetMoves.IsMovedPath(path);

        [Test]
        public void TwoAssetsThatSwapTheirNamesArriveAndAreNotSentBack()
        {
            using (var folder = new MovesFolder())
            {
                var (red, blue) = (folder.Material("Red"), folder.Material("Blue"));
                TeamForgeNewAssets.Start();
                folder.TeammateMoves((red, "Blue.mat"), (blue, "Red.mat"));
                folder.Place(3);
                Assert.That(folder.PlaceOf(red), Is.EqualTo("Blue.mat"));
                Assert.That(folder.PlaceOf(blue), Is.EqualTo("Red.mat"));
                // Only the letters' case.
                folder.TeammateMoves((red, "blue.mat"));
                folder.Place(3);
                Assert.That(folder.PlaceOf(red), Is.EqualTo("blue.mat"));
                Assert.That(MovesField<List<string>>("ToSend"), Is.Empty);
                Assert.That(MovesField<HashSet<string>>("ToPlace"), Is.Empty);
                // What another Editor says is checked again.
                folder.TeammateMoves((red, "../../Red.mat"), (blue, "Red.cs"));
                folder.Place(1);
                Assert.That(folder.PlaceOf(red), Is.EqualTo("blue.mat"));
                Assert.That(folder.PlaceOf(blue), Is.EqualTo("Red.mat"));
            }
        }

        [Test]
        public void AFolderThatATeammateDraggedElsewhereIsStillThatFolder()
        {
            using (var folder = new MovesFolder())
            {
                var walls = AssetDatabase.CreateFolder(folder.Path, "Walls");
                var old = AssetDatabase.CreateFolder(folder.Path + "/Walls", "Old");
                var (red, blue, stays) = (folder.Material("Walls/Red"), folder.Material("Walls/Old/Blue"), folder.Material("Stays"));
                folder.TeammateMoves((red, "Level/Walls/Red.mat"), (blue, "Level/Walls/Old/Blue.mat"));
                folder.Place(2);
                Assert.That((folder.PlaceOf(red), folder.PlaceOf(blue), folder.PlaceOf(stays)),
                    Is.EqualTo(("Level/Walls/Red.mat", "Level/Walls/Old/Blue.mat", "Stays.mat")));
                Assert.That((folder.PlaceOf(walls), folder.PlaceOf(old)), Is.EqualTo(("Level/Walls", "Level/Walls/Old")));

                // A part of it goes on alone, and the rest stays in the folder that it was in.
                folder.TeammateMoves((blue, "Level/Bricks/Blue.mat"));
                folder.Place(2);
                Assert.That((folder.PlaceOf(old), folder.PlaceOf(walls), folder.PlaceOf(red)), Is.EqualTo(("Level/Bricks", "Level/Walls", "Level/Walls/Red.mat")));
            }
        }

        [Test]
        public void MoreOfALargeFolderIsWaitedFor()
        {
            using (var folder = new MovesFolder())
            {
                var next = typeof(TeamForgeAssetMoves).GetField("_nextTry", BindingFlags.Static | BindingFlags.NonPublic);
                (string, string)[] Moves(int count) => Enumerable.Range(1, count).Select(index => (index.ToString("x32"), $"Many/{index}.mat")).ToArray();
                next.SetValue(null, 0.0);
                folder.TeammateMoves(Moves(49));
                Assert.That((double)next.GetValue(null), Is.LessThanOrEqualTo(EditorApplication.timeSinceStartup));
                folder.TeammateMoves(Moves(50));
                Assert.That((double)next.GetValue(null), Is.GreaterThan(EditorApplication.timeSinceStartup));
            }
        }

        [Test]
        public void AFolderWithAnUnknownFileInItIsNotMovedByHalf()
        {
            using (var folder = new MovesFolder())
            {
                var red = folder.Material("Red");
                var path = AssetDatabase.GUIDToAssetPath(red);
                var unknown = folder.Path + "/Run.xyz";
                TeamForgeAssetMoves.Note(new[] { folder.Path, path, unknown }, new[] { "Assets/Before", "Assets/Before/Red.mat", "Assets/Before/Run.xyz" });
                Assert.That(MovesField<List<string>>("ToSend"), Is.Empty);
                Assert.That(MovesField<List<string>>("ToForget"), Is.Empty);
                TeamForgeAssetMoves.Note(new[] { folder.Path, path }, new[] { "Assets/Before", "Assets/Before/Red.mat" });
                Assert.That(MovesField<List<string>>("ToSend"), Is.EqualTo(new[] { red }));

                // A teammate has it elsewhere, but this move comes later. It is still to be sent after scripts compiled.
                folder.TeammateMoves((red, "Theirs.mat"));
                var kept = JsonUtility.FromJson<TeamForgeAssetMoves.Kept>(JsonUtility.ToJson(TeamForgeAssetMoves.Keep()));
                TeamForgeAssetMoves.Clear();
                TeamForgeAssetMoves.Restore(kept);
                folder.Place(1);
                Assert.That(folder.PlaceOf(red), Is.EqualTo("Red.mat"));
                Assert.That(MovesField<List<string>>("ToSend"), Is.EqualTo(new[] { red }));

                // Whoever joins later must not get the shared place back into a folder that is not shared.
                TeamForgeAssetMoves.Note(new[] { folder.Path, path, unknown }, new[] { "Assets/Before", "Assets/Before/Red.mat", "Assets/Before/Run.xyz" });
                Assert.That(MovesField<List<string>>("ToSend"), Is.Empty);
                Assert.That(MovesField<List<string>>("ToForget"), Is.EqualTo(new[] { red }));
            }
        }

        private static T MovesField<T>(string name) =>
            (T)typeof(TeamForgeAssetMoves).GetField(name, BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);

        // A few Materials, and a teammate who moves them.
        private sealed class MovesFolder : IDisposable
        {
            internal string Path { get; }

            internal MovesFolder()
            {
                TeamForgeNewAssets.Clear();
                EnsureTemporaryFolder();
                Path = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(TemporaryFolder, "Moves"));
            }

            internal string Material(string name)
            {
                var path = $"{Path}/{name}.mat";
                AssetDatabase.CreateAsset(new Material(Shader.Find("Standard")), path);
                return AssetDatabase.AssetPathToGUID(path);
            }

            internal string PlaceOf(string guid) => AssetDatabase.GUIDToAssetPath(guid).Substring(Path.Length + 1);

            internal void TeammateMoves(params (string Guid, string Name)[] moves) =>
                TeamForgeAssetMoves.OnMessage("asset_moves_applied", JsonUtility.ToJson(new AssetMovesAppliedMessage
                {
                    type = "asset_moves_applied", protocolVersion = TeamForgeProtocol.Version, connectionId = "teammate",
                    moves = Array.ConvertAll(moves, move => new TeamForgeAssetMoveDto { asset = move.Guid, path = $"{Path}/{move.Name}" }),
                }), "me");

            internal void Place(int times)
            {
                for (; times > 0; times--)
                    typeof(TeamForgeAssetMoves).GetMethod("Place", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
            }

            public void Dispose()
            {
                TeamForgeNewAssets.Clear();
                AssetDatabase.DeleteAsset(Path);
                RemoveTemporaryFolderIfEmpty();
            }
        }
    }
}
