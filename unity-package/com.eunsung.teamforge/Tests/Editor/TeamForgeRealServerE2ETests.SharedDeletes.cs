using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        public IEnumerator RealServer_AFileATeammateDeletedStaysUntilTheUserDecides()
        {
            string folder = null;
            using (var live = new SavedSceneSession(() =>
            {
                folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(TemporaryFolder, "Shared"));
                AssetDatabase.CreateAsset(new Material(Shader.Find("Standard")), folder + "/Paint.mat");
                // Each by itself: a refresh also finds scripts that earlier tests left or deleted, and Unity then waits to compile.
                foreach (var name in new[] { "Notes.txt", "Mine.txt", "Used.txt", "Late.txt" })
                {
                    File.WriteAllText(folder + "/" + name, name);
                    AssetDatabase.ImportAsset(folder + "/" + name);
                }
                new GameObject("Wall");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-deletes");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Wall")) != null, "the Session");
                (string Guid, string Path) FileOf(string name) => (AssetDatabase.AssetPathToGUID(folder + "/" + name), folder + "/" + name);
                var (paint, notes, mine, used) = (FileOf("Paint.mat"), FileOf("Notes.txt"), FileOf("Mine.txt"), FileOf("Used.txt"));

                // Mine: teammates are told, and told again when it is back.
                var (text, meta) = (File.ReadAllText(mine.Path), File.ReadAllText(mine.Path + ".meta"));
                Assert.That(AssetDatabase.DeleteAsset(mine.Path), Is.True);
                yield return Until(() => teammate.Deletes.TryGetValue(mine.Guid, out var path) && path == mine.Path, "the teammate to hear of it");
                Assert.That(TeamForgeSharedDeletes.Offers, Is.Empty, "It is not here any more.");
                File.WriteAllText(mine.Path, text);
                File.WriteAllText(mine.Path + ".meta", meta);
                AssetDatabase.ImportAsset(mine.Path);
                Assert.That(AssetDatabase.AssetPathToGUID(mine.Path), Is.EqualTo(mine.Guid));
                yield return Until(() => !teammate.Deletes.ContainsKey(mine.Guid), "the teammate to hear that it is back");

                // Theirs: nothing happens to the files here.
                teammate.DeleteAssets(paint, notes, used);
                yield return Until(() => TeamForgeSharedDeletes.Offers.Count == 3, "the list");
                foreach (var offer in TeamForgeSharedDeletes.Offers) Assert.That(offer.By, Is.Not.Empty);
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                foreach (var file in new[] { paint, notes, used }) Assert.That(File.Exists(file.Path), Is.True);

                // Material value edits are not a whole-file asset; unsaved changes
                // still must survive a recipient's explicit delete action.
                var material = AssetDatabase.LoadAssetAtPath<Material>(paint.Path);
                var savedPaint = File.ReadAllBytes(paint.Path);
                var savedMeta = File.ReadAllBytes(paint.Path + ".meta");
                var color = material.color == Color.magenta ? Color.cyan : Color.magenta;
                material.color = color;
                EditorUtility.SetDirty(material);
                Assert.That(EditorUtility.IsDirty(material), Is.True);
                Assert.That(TeamForgeNewAssets.IsBeingEdited(paint.Guid, paint.Path), Is.False);
                TeamForgeSharedDeletes.DeleteHere(new List<TeamForgeSharedDeletes.Offer>(TeamForgeSharedDeletes.Offers)
                    .FindAll(offer => offer.Asset == paint.Guid), isToTrash: false);
                Assert.That(File.Exists(paint.Path) && EditorUtility.IsDirty(material), Is.True);
                Assert.That(material.color, Is.EqualTo(color));
                Assert.That(File.ReadAllBytes(paint.Path), Is.EqualTo(savedPaint));
                Assert.That(File.ReadAllBytes(paint.Path + ".meta"), Is.EqualTo(savedMeta));
                Assert.That(AssetDatabase.AssetPathToGUID(paint.Path), Is.EqualTo(paint.Guid));
                Assert.That(TeamForgeSharedDeletes.Offers.Count, Is.EqualTo(3));
                AssetDatabase.SaveAssetIfDirty(material);
                Assert.That(EditorUtility.IsDirty(material), Is.False);

                TeamForgeSharedDeletes.KeepHere(new List<TeamForgeSharedDeletes.Offer>(TeamForgeSharedDeletes.Offers).FindAll(offer => offer.Asset == used.Guid));
                Assert.That(TeamForgeSharedDeletes.Offers.Count, Is.EqualTo(2));

                // The list and the choice come back after a reconnect, and what is deleted meanwhile does not.
                var clip = TeamForgeAssetReference.Of(NewAsset(new AnimationClip { frameRate = 30f }, "Walk.anim"));
                var clipGuid = clip.Substring(0, 32);
                yield return Until(() => teammate.Files.Exists(file => file.asset == clip) && !TeamForgeNewAssets.HasUnsent, "the new clip");
                yield return live.Drop();
                Assert.That(AssetDatabase.DeleteAsset(AssetDatabase.GUIDToAssetPath(clipGuid)), Is.True);
                yield return Until(() => TeamForgeSharedDeletes.Offers.Count == 0, "the list to go with the connection");
                yield return live.Connect("ci-deletes");
                yield return Until(() => TeamForgeSharedDeletes.Offers.Count == 2, "the list to be back");
                yield return Until(() => teammate.Deletes.ContainsKey(clipGuid), "the teammate to hear of the clip");
                Assert.That(TeamForgeNewAssets.IsHere(clipGuid), Is.False);

                // A new one that is still on its way, and one with a change that is.
                int OnTheirWay() => ((IDictionary)typeof(TeamForgeNewAssets).GetField("SentByRequest", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null)).Count;
                var run = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(NewAsset(new AnimationClip { frameRate = 30f }, "Run.anim")));
                foreach (var isNew in new[] { true, false })
                {
                    var clipPath = AssetDatabase.GUIDToAssetPath(run);
                    if (!isNew)
                    {
                        run = AssetDatabase.AssetPathToGUID(clipPath = AssetDatabase.GetAssetPath(NewAsset(new AnimationClip { frameRate = 30f }, "Jump.anim")));
                        yield return Until(() => teammate.Files.Exists(file => file.path == clipPath) && !TeamForgeNewAssets.HasUnsent, "the other clip");
                        SetRate(run, 24f);
                    }
                    yield return Until(() => OnTheirWay() == 1, "it to be on its way");
                    Assert.That(AssetDatabase.DeleteAsset(clipPath), Is.True);
                    yield return Until(() => teammate.Deletes.TryGetValue(run, out var gone) && gone == clipPath && !TeamForgeNewAssets.HasUnsent, "the teammate to hear of it");
                }

                // A teammate changes one that is deleted here at that moment. It is back for everyone.
                var hopPath = AssetDatabase.GetAssetPath(NewAsset(new AnimationClip { frameRate = 30f }, "Hop.anim"));
                yield return Until(() => teammate.Files.Exists(file => file.path == hopPath) && !TeamForgeNewAssets.HasUnsent, "the clip to change");
                var hop = teammate.Files.Find(file => file.path == hopPath);
                var hopText = TeamForgeNewAssets.Unpack(hop.data);
                teammate.MakeAsset(hop.asset, hopPath, hopText.Replace("m_SampleRate: 30", "m_SampleRate: 48"), TeamForgeNewAssets.HashOf(hopText));
                yield return null;
                Assert.That(AssetDatabase.DeleteAsset(hopPath), Is.True);
                yield return Until(() => File.Exists(hopPath) && AssetDatabase.LoadAssetAtPath<AnimationClip>(hopPath)?.frameRate == 48f, "the teammate's version");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Deletes.ContainsKey(hop.asset.Substring(0, 32)), Is.False);
                Assert.That(TeamForgeSharedDeletes.Offers.Count, Is.EqualTo(2));
                AssetDatabase.DeleteAsset(hopPath);

                // One whose newer version is still coming when it is deleted here stays deleted, and the teammate is asked.
                var late = FileOf("Late.txt");
                teammate.MakeMedia(late.Guid, late.Path, System.Text.Encoding.ASCII.GetBytes("newer"), TeamForgeMediaFiles.ReadMeta(late.Path), TeamForgeMediaFiles.Read(late.Path).Hash);
                yield return Until(() => TeamForgeMediaAssets.IsOnItsWay(late.Guid), "the newer version to be on its way");
                Assert.That(AssetDatabase.DeleteAsset(late.Path), Is.True);
                yield return Until(() => teammate.Deletes.ContainsKey(late.Guid), "the teammate to hear of it");
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(File.Exists(late.Path) || !teammate.Deletes.ContainsKey(late.Guid), Is.False);

                TeamForgeSharedDeletes.DeleteHere(TeamForgeSharedDeletes.Offers, isToTrash: false);
                Assert.That(TeamForgeSharedDeletes.Offers, Is.Empty);
                Assert.That(File.Exists(paint.Path) || File.Exists(notes.Path), Is.False);
                Assert.That(File.Exists(used.Path), Is.True);
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        // It is large enough to be still on its way when teammates are told of the deletion.
        [UnityTest]
        public IEnumerator RealServer_ANewerVersionOfWhatWasDeletedWhileAwayStaysForEveryone()
        {
            var path = string.Empty;
            using (var live = new SavedSceneSession(() =>
            {
                path = $"{TemporaryFolder}/{Guid.NewGuid():N}.txt";
                File.WriteAllText(path, "notes");
                AssetDatabase.ImportAsset(path);
                new GameObject("Wall");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-newer-while-away");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Wall")) != null, "the Session");
                var guid = AssetDatabase.AssetPathToGUID(path);
                var newer = System.Text.Encoding.ASCII.GetBytes(new string('n', 1500000));
                yield return live.Drop();
                teammate.MakeMedia(guid, path, newer, TeamForgeMediaFiles.ReadMeta(path), TeamForgeMediaFiles.Read(path).Hash);
                yield return Until(() => teammate.IsAnswered, "their version");
                Assert.That(AssetDatabase.DeleteAsset(path), Is.True);
                yield return live.Connect("ci-newer-while-away");
                yield return Until(() => File.Exists(path) && new FileInfo(path).Length == newer.Length && TeamForgeNewAssets.IsHere(guid), "their version here");
                yield return Until(() => !teammate.Deletes.ContainsKey(guid) && teammate.IsAnswered && !TeamForgeNewAssets.HasUnsent, "nobody to be asked about it");
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Deletes.ContainsKey(guid), Is.False);
                Assert.That(TeamForgeSharedDeletes.Offers, Is.Empty);
                Assert.That(TeamForgeNewAssets.IsHere(guid), Is.True);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        // A teammate changes a file and deletes it, while it is deleted here too: before that, in between, after, or with the connection away.
        [UnityTest]
        public IEnumerator RealServer_AFileThatBothDeletedIsGoneForBoth([Values(".anim", ".txt")] string kind,
            [Values("at once", "teammate later", "teammate first", "away", "taken back")] string order)
        {
            string path = null;
            using (var live = new SavedSceneSession(() =>
            {
                path = $"{TemporaryFolder}/{Guid.NewGuid():N}{kind}";
                if (kind == ".anim") AssetDatabase.CreateAsset(new AnimationClip { frameRate = 30f }, path);
                else
                {
                    File.WriteAllText(path, "notes");
                    AssetDatabase.ImportAsset(path);
                }
                new GameObject("Wall");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-both-delete");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Wall")) != null, "the Session");
                var guid = AssetDatabase.AssetPathToGUID(path);
                void ChangeTheirs()
                {
                    var text = File.ReadAllText(path).Replace("\r\n", "\n");
                    if (kind == ".anim") teammate.MakeAsset(guid + ":7400000", path, text.Replace("m_SampleRate: 30", "m_SampleRate: 48"), TeamForgeNewAssets.HashOf(text));
                    else teammate.MakeMedia(guid, path, System.Text.Encoding.ASCII.GetBytes("newer"), TeamForgeMediaFiles.ReadMeta(path), TeamForgeMediaFiles.Read(path).Hash);
                }
                // The Session has a media file only once all of it arrived.
                bool HasTheirs() => kind == ".anim" || teammate.IsAnswered;
                IEnumerator Wait(double seconds)
                {
                    for (var end = EditorApplication.timeSinceStartup + seconds; EditorApplication.timeSinceStartup < end;) yield return null;
                }

                switch (order)
                {
                    case "at once":
                        ChangeTheirs();
                        if (!HasTheirs()) yield return Until(HasTheirs, "their version");
                        teammate.DeleteAssets((guid, path));
                        yield return null;
                        Assert.That(AssetDatabase.DeleteAsset(path), Is.True);
                        break;
                    case "teammate later":
                        ChangeTheirs();
                        yield return null;
                        Assert.That(AssetDatabase.DeleteAsset(path), Is.True);
                        yield return Wait(0.03);
                        teammate.DeleteAssets((guid, path));
                        break;
                    case "teammate first":
                        ChangeTheirs();
                        if (!HasTheirs()) yield return Until(HasTheirs, "their version");
                        teammate.DeleteAssets((guid, path));
                        yield return Until(() => teammate.Deletes.ContainsKey(guid), "their deletion");
                        Assert.That(!File.Exists(path) || AssetDatabase.DeleteAsset(path), Is.True);
                        break;
                    case "away":
                        yield return live.Drop();
                        ChangeTheirs();
                        yield return Until(() => teammate.IsAnswered, "their version");
                        teammate.DeleteAssets((guid, path));
                        yield return Until(() => teammate.Deletes.ContainsKey(guid), "their deletion");
                        Assert.That(AssetDatabase.DeleteAsset(path), Is.True);
                        yield return live.Connect("ci-both-delete");
                        yield return Until(() => TeamForgeAssetEditService.IsReady, "the Session again");
                        break;
                    case "taken back":
                        // They deleted what they had before a version of mine, so theirs does not hold. Mine does.
                        Assert.That(AssetDatabase.DeleteAsset(path), Is.True);
                        yield return Until(() => teammate.Deletes.ContainsKey(guid), "my deletion");
                        teammate.DeleteAssets((guid, string.Empty));
                        yield return Until(() => !teammate.Deletes.ContainsKey(guid), "it to be taken back");
                        break;
                }
                yield return Until(() => teammate.Deletes.ContainsKey(guid) && !TeamForgeNewAssets.HasUnsent, "both deletions");
                yield return Wait(2.0);
                Assert.That(teammate.Deletes.ContainsKey(guid), Is.True, "Whoever still has it is asked.");
                // Their version can be faster than their deletion of it. It is here then, and I am asked.
                Assert.That(TeamForgeSharedDeletes.Offers.Count, Is.EqualTo(File.Exists(path) ? 1 : 0));
                TeamForgeSharedDeletes.DeleteHere(TeamForgeSharedDeletes.Offers, isToTrash: false);
                Assert.That(TeamForgeNewAssets.IsHere(guid) || File.Exists(path), Is.False);
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }

        // In the file of the Scene, or placed since it was saved.
        [UnityTest]
        public IEnumerator RealServer_TheListOfDeletedFilesSaysWhatTheSceneUses()
        {
            string prefab = null, paint = null, notes = null;
            using (var live = new SavedSceneSession(() =>
            {
                prefab = AssetDatabase.GetAssetPath(SaveTower());
                paint = AssetDatabase.GetAssetPath(NewAsset(new Material(Shader.Find("Standard")), "Paint.mat"));
                notes = $"{TemporaryFolder}/{Guid.NewGuid():N}.txt";
                File.WriteAllText(notes, "notes");
                AssetDatabase.ImportAsset(notes);
                new GameObject("Wall", typeof(MeshRenderer)).GetComponent<MeshRenderer>().sharedMaterial = AssetDatabase.LoadAssetAtPath<Material>(paint);
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-deleted-in-use");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Wall")) != null, "the Session");
                var tower = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(prefab));
                Undo.RegisterCreatedObjectUndo(tower, "Place");
                yield return Until(() => SharedRow(tower) != null, "the instance");
                foreach (var path in new[] { prefab, paint, notes }) teammate.DeleteAssets((AssetDatabase.AssetPathToGUID(path), path));
                yield return Until(() => TeamForgeSharedDeletes.Offers.Count == 3, "the list");
                foreach (var offer in TeamForgeSharedDeletes.Offers)
                {
                    Assert.That(offer.UsedIn, Is.EqualTo(offer.Path == notes ? string.Empty : tower.scene.name), offer.Path);
                    Assert.That(TeamForgeSharedDeletes.Describe(offer, true).EndsWith("쓰고 있어요"), Is.EqualTo(offer.Path != notes));
                }
                Assert.That(teammate.Refusals, Is.Empty);
                foreach (var path in new[] { prefab, paint, notes }) AssetDatabase.DeleteAsset(path);
            }
        }

        // Found by two Editors at work. Nobody else had it yet, and then it was never shared.
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_ANewFileThatIsOutOfTheTrashAgainIsShared([Values(".prefab", ".mat", ".txt")] string kind)
        {
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-new-trash");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var path = $"{TemporaryFolder}/{Guid.NewGuid():N}{kind}";
                if (kind == ".prefab")
                {
                    var tower = new GameObject("Tower");
                    PrefabUtility.SaveAsPrefabAsset(tower, path);
                    UnityEngine.Object.DestroyImmediate(tower);
                }
                else if (kind == ".mat") AssetDatabase.CreateAsset(new Material(Shader.Find("Standard")), path);
                else
                {
                    File.WriteAllText(path, "notes");
                    AssetDatabase.ImportAsset(path);
                }
                var guid = AssetDatabase.AssetPathToGUID(path);
                var restore = PutInTrash(path);
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                bool Has() => teammate.Files.Exists(file => file.asset.StartsWith(guid, StringComparison.Ordinal)) || teammate.ContentsOf(guid) != null;
                Assert.That(Has(), Is.False, "It was deleted before it was sent.");
                restore();
                yield return Until(() => Has() && !TeamForgeNewAssets.HasUnsent, "the file");
                Assert.That(TeamForgeNewAssets.IsOnlyHere(guid), Is.False);
                Assert.That(teammate.Deletes, Is.Empty);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_AFileSomeoneDeletedComesBackOnceItIsUsedOrRestored()
        {
            string prefab = null, paint = null, clip = null, notes = null;
            using (var live = new SavedSceneSession(() =>
            {
                var tower = new GameObject("Tower");
                prefab = $"{TemporaryFolder}/{Guid.NewGuid():N}.prefab";
                PrefabUtility.SaveAsPrefabAsset(tower, prefab);
                UnityEngine.Object.DestroyImmediate(tower);
                paint = AssetDatabase.GetAssetPath(NewAsset(new Material(Shader.Find("Standard")), "Paint.mat"));
                clip = AssetDatabase.GetAssetPath(NewAsset(new AnimationClip { frameRate = 30f }, "Walk.anim"));
                notes = $"{TemporaryFolder}/{Guid.NewGuid():N}.txt";
                File.WriteAllText(notes, "notes");
                AssetDatabase.ImportAsset(notes);
                new GameObject("Wall", typeof(MeshRenderer));
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-deleted-used");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Wall")) != null, "the Session");
                var ids = Array.ConvertAll(new[] { prefab, paint, clip, notes }, AssetDatabase.AssetPathToGUID);
                bool Has(string guid) => !teammate.Deletes.ContainsKey(guid) &&
                    (teammate.Files.Exists(file => file.asset.StartsWith(guid, StringComparison.Ordinal)) || teammate.ContentsOf(guid) != null);

                var paintId = ids[1] + ":2100000";
                teammate.EditAsset(paintId, typeof(Material), ("float:_Metallic", Number, "0.75"));
                yield return Until(() => AssetDatabase.LoadAssetAtPath<Material>(paint).GetFloat("_Metallic") == 0.75f, "the teammate's value");
                teammate.DeleteAssets((ids[0], prefab), (ids[1], paint));
                yield return Until(() => TeamForgeSharedDeletes.Offers.Count == 2, "the list");
                Assert.That(TeamForgeSharedDeletes.Offers.All(offer => offer.UsedIn.Length == 0), Is.True, "Nothing in the Scene uses them.");
                TeamForgeSharedDeletes.KeepHere(TeamForgeSharedDeletes.Offers);
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(Has(ids[0]) || Has(ids[1]), Is.False, "Nobody used them yet.");

                var tower = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(prefab));
                Undo.RegisterCreatedObjectUndo(tower, "Place");
                yield return Until(() => SharedRow(tower)?.PrefabAssetGuid == ids[0] && teammate.Prefabs.Contains("instance " + ids[0]), "the instance");
                Assert.That(Has(ids[0]), Is.True);
                Assert.That(teammate.Prefabs.IndexOf("file " + ids[0]), Is.InRange(0, teammate.Prefabs.IndexOf("instance " + ids[0])), "It was there before its instance.");

                var renderer = GameObject.Find("Wall").GetComponent<MeshRenderer>();
                Undo.RecordObject(renderer, "Paint");
                renderer.sharedMaterial = AssetDatabase.LoadAssetAtPath<Material>(paint);
                yield return Until(() => Has(ids[1]), "the Material that the Wall uses now");
                yield return Until(() => teammate.Assets[paintId].Count > 1 && !TeamForgeAssetEditService.HasUnsent, "what was changed in it since the Session began");
                Assert.That(teammate.AssetValue(paintId, "float:_Metallic"), Is.EqualTo("0.75"));
                Assert.That(TeamForgeSharedDeletes.Offers, Is.Empty);

                // Whoever deleted theirs as well gets it again.
                foreach (var (path, guid) in new[] { (clip, ids[2]), (notes, ids[3]) })
                {
                    var (bytes, meta) = (File.ReadAllBytes(path), File.ReadAllText(path + ".meta"));
                    Assert.That(AssetDatabase.DeleteAsset(path), Is.True);
                    yield return Until(() => teammate.Deletes.ContainsKey(guid), "the teammate to hear of it");
                    File.WriteAllText(path + ".meta", meta);
                    File.WriteAllBytes(path, bytes);
                    AssetDatabase.ImportAsset(path);
                    yield return Until(() => Has(guid) && !TeamForgeNewAssets.HasUnsent, "the restored file");
                }

                // A new one at the place of a deleted one stays as it was made, also when Unity gives it the same GUID.
                Assert.That(AssetDatabase.DeleteAsset(paint), Is.True);
                yield return Until(() => teammate.Deletes.ContainsKey(ids[1]), "the teammate to hear of it");
                var other = new Material(Shader.Find("Standard"));
                other.SetFloat("_Metallic", 0.25f);
                AssetDatabase.CreateAsset(other, paint);
                var otherId = TeamForgeAssetReference.Of(other);
                yield return Until(() => Has(AssetDatabase.AssetPathToGUID(paint)) && !TeamForgeNewAssets.HasUnsent && !TeamForgeAssetEditService.HasUnsent, "the new Material");
                Assert.That(other.GetFloat("_Metallic"), Is.EqualTo(0.25f));
                Assert.That(teammate.AssetValue(otherId, "float:_Metallic"), Is.Null.Or.EqualTo("0.25"));

                yield return live.UntilSameAsServer(tower.scene);
                Assert.That(teammate.Refusals, Is.Empty);
                foreach (var path in new[] { prefab, paint, clip, notes }) AssetDatabase.DeleteAsset(path);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_ManyFilesDeletedAtOnceDoNotEndTheConnection()
        {
            const int Count = 90;
            using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 20))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-many-deletes");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                var folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(TemporaryFolder, "Many"));
                var paths = new List<string>();
                AssetDatabase.StartAssetEditing();
                try
                {
                    for (var index = 0; index < Count; index++)
                    {
                        paths.Add($"{folder}/{index}.anim");
                        AssetDatabase.CreateAsset(new AnimationClip { frameRate = 30f }, paths[index]);
                    }
                }
                finally { AssetDatabase.StopAssetEditing(); }
                for (var part = 30; part <= Count; part += 30) yield return Until(() => teammate.Files.Count >= part, $"{part} clips");
                yield return Until(() => !TeamForgeNewAssets.HasUnsent, "the last answer");
                var connection = TeamForgeConnectionService.ConnectionId;
                Assert.That(AssetDatabase.DeleteAssets(paths.ToArray(), new List<string>()), Is.True);
                var left = (ICollection)typeof(TeamForgeNewAssets).GetField("ToTakeBack", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                Assert.That(left.Count, Is.EqualTo(Count));
                for (var part = Count - 30; part >= 0; part -= 30) yield return Until(() => left.Count <= part, $"only {part} to be left");
                yield return Until(() => teammate.Deletes.Count == Count, "the teammate to hear of all");
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(TeamForgeConnectionService.State, Is.EqualTo(TeamForgeConnectionState.Connected));
                Assert.That(TeamForgeConnectionService.ConnectionId, Is.EqualTo(connection));
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void ADeletedFileIsOneThatEveryComputerCanHave()
        {
            foreach (var path in new[] { "Assets/a.cs", "Assets/a.asmdef", "Assets/a.fbx", "Assets/a.json", "Assets/a.prefab" })
                Assert.That(TeamForgeSharedDeletes.IsDeletedPath(path), Is.True, path);
            foreach (var path in new[] { "Assets/a.unity", "Assets/a.dll", "Assets/../a.cs", "Packages/a.cs", "Assets/a.cs.meta" })
                Assert.That(TeamForgeSharedDeletes.IsDeletedPath(path), Is.False, path);
        }

        [Test]
        public void WhoDeletedWhatIsSaidOnce()
        {
            var offers = new List<TeamForgeSharedDeletes.Offer> { new TeamForgeSharedDeletes.Offer { Asset = "a", Path = "Assets/A.mat", By = "Mina" },
                new TeamForgeSharedDeletes.Offer { Asset = "b", Path = "Assets/B.mat", By = "Mina" } };
            Assert.That(TeamForgeSharedDeletes.Summary(offers, true), Does.StartWith("Mina: 파일 2개"));
            Assert.That(TeamForgeSharedDeletes.Summary(offers, false), Does.StartWith("Mina deleted 2 files."));
            Assert.That(TeamForgeSharedDeletes.Describe(offers[0], false), Is.EqualTo("Assets/A.mat · Mina"));
        }
    }
}
