using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Two people who change, make, rename and undo assets at once, over a slow
    // connection that breaks now and then (#1143). As with the random work in a
    // Scene, one seed always does the same, and only a few run here.
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_RandomWorkOnAssetsEndsWithTheSameProject([Values(2, 2, 2, 2, 2, 2)] int seed)
        {
            string folder = null;
            using (var live = new SavedSceneSession(() =>
            {
                folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(TemporaryFolder, "Work"));
                for (var index = 0; index < 2; index++)
                {
                    foreach (var kind in new[] { ".mat", ".asset", ".txt", ".anim" }) NewWorkFile($"{folder}/First {index}{kind}", index);
                }
                AssetDatabase.SaveAssets();
                new GameObject("Wall");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                teammate.KeepsOwn = true;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-random-assets");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Wall")) != null, "the Session");
                for (var end = EditorApplication.timeSinceStartup + 1.5; EditorApplication.timeSinceStartup < end;) yield return null;
                var theirs = new TheirAssets(teammate, folder);

                Undo.ClearAll();
                // Of their own, so that the files go through the same as before.
                var (random, randomFolders) = (new System.Random(seed), new System.Random(seed + 1000));
                var steps = new List<string>();
                var (away, shown) = (0, 0);
                for (var step = 0; step < 40; step++)
                {
                    if (away == 0 && random.Next(15) == 0)
                    {
                        steps.Add("connection lost");
                        yield return live.Drop();
                        away = 1 + random.Next(6);
                    }
                    else if (away > 0 && --away == 0)
                    {
                        steps.Add("connected again");
                        yield return live.Connect("ci-random-assets");
                    }
                    Undo.IncrementCurrentGroup();
                    steps.Add("I " + WorkOnAssetsHere(folder, random, step));
                    Undo.FlushUndoRecordObjects();
                    steps.Add("they " + theirs.Work(random, step));
                    if (randomFolders.Next(2) == 0) steps.Add("I " + WorkOnFoldersHere(folder, randomFolders, step));
                    if (randomFolders.Next(3) == 0) steps.Add("they " + theirs.WorkOnFolders(randomFolders, step));
                    Debug.Log($"{seed}.{step}: {string.Join(", ", steps.Skip(shown))}");
                    shown = steps.Count;
                    // Unity tells of a change at the end of the frame.
                    yield return null;
                    yield return null;
                    for (var end = EditorApplication.timeSinceStartup + random.Next(5) * 0.1; EditorApplication.timeSinceStartup < end;) yield return null;
                }
                if (away > 0) yield return live.Connect("ci-random-assets");
                Debug.Log($"{seed} is done. Refused to the teammate: {string.Join("; ", teammate.Refusals)}");

                var (deadline, since, difference) = (EditorApplication.timeSinceStartup + 30.0, EditorApplication.timeSinceStartup, string.Empty);
                while (EditorApplication.timeSinceStartup < deadline && EditorApplication.timeSinceStartup < since + 1.5)
                {
                    yield return null;
                    difference = theirs.DifferenceFrom(folder);
                    if (difference != null) since = EditorApplication.timeSinceStartup;
                }
                foreach (var line in theirs.Describe()) Debug.Log("= " + line);
                Assert.That(difference, Is.Null);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        private static string[] WorkFiles(string folder) => AssetDatabase.FindAssets(string.Empty, new[] { folder }).Distinct()
            .Select(AssetDatabase.GUIDToAssetPath).Where(path => !AssetDatabase.IsValidFolder(path) && !path.EndsWith(".prefab")).OrderBy(path => path, StringComparer.Ordinal).ToArray();

        private static void NewWorkFile(string path, int number)
        {
            switch (Path.GetExtension(path))
            {
                case ".mat":
                    AssetDatabase.CreateAsset(new Material(Shader.Find("Standard")), path);
                    break;
                case ".asset":
                    AssetDatabase.CreateAsset(ScriptableObject.CreateInstance<TeamForgeAssetEditProbe>(), path);
                    break;
                case ".anim":
                    AssetDatabase.CreateAsset(new AnimationClip { frameRate = 60f }, path);
                    break;
                default:
                    File.WriteAllText(path, string.Concat(Enumerable.Range(0, 8).Select(line => $"line {line} of {number}\n")));
                    AssetDatabase.ImportAsset(path);
                    break;
            }
        }

        private static string WorkOnAssetsHere(string folder, System.Random random, int step)
        {
            var files = WorkFiles(folder);
            var path = files[random.Next(files.Length)];
            var (name, extension) = (path.Substring(folder.Length + 1), Path.GetExtension(path));
            switch (random.Next(14))
            {
                case 0:
                case 1:
                    var place = random.Next(2) == 0 ? folder : folder + "/Sub " + random.Next(2);
                    if (!AssetDatabase.IsValidFolder(place)) AssetDatabase.CreateFolder(folder, Path.GetFileName(place));
                    var problem = AssetDatabase.MoveAsset(path, $"{place}/Moved {step}{extension}");
                    return $"move '{name}' to '{place.Substring(folder.Length)}/Moved {step}' {problem}";
                case 2:
                    Undo.PerformUndo();
                    return "undo";
                case 3:
                    Undo.PerformRedo();
                    return "redo";
                case 4:
                    AssetDatabase.SaveAssets();
                    return "save";
                case 5:
                    var made = $"{folder}/Mine {step}{new[] { ".mat", ".asset", ".txt", ".anim" }[random.Next(4)]}";
                    NewWorkFile(made, step);
                    return $"make '{Path.GetFileName(made)}'";
                case 6 when files.Length > 6:
                    AssetDatabase.DeleteAsset(path);
                    return $"delete '{name}'";
            }
            var isFirst = random.Next(2) == 0;
            switch (extension)
            {
                case ".mat":
                    var material = AssetDatabase.LoadAssetAtPath<Material>(path);
                    var property = isFirst ? "_Metallic" : "_Glossiness";
                    Undo.RecordObject(material, "Change");
                    material.SetFloat(property, (step + 1) / 100f);
                    return $"set {property} of '{name}'";
                case ".asset":
                    var probe = AssetDatabase.LoadAssetAtPath<TeamForgeAssetEditProbe>(path);
                    if (isFirst) Edit(probe, "speed", value => value.floatValue += 100f + step);
                    // The same step of a round before this one can have given it this very title.
                    else Edit(probe, "title", value => value.stringValue = (value.stringValue == "mine " + step ? "again mine " : "mine ") + step);
                    return $"set {(isFirst ? "speed" : "title")} of '{name}'";
                case ".anim":
                    SetRate(AssetDatabase.AssetPathToGUID(path), 10f + step);
                    return $"change and save '{name}'";
                default:
                    // What a teammate writes in another line stays.
                    var lines = File.ReadAllLines(path);
                    var line = step % lines.Length;
                    lines[line] = "mine " + step;
                    File.WriteAllText(path, string.Join("\n", lines) + "\n");
                    AssetDatabase.ImportAsset(path);
                    return $"write line {line} of '{name}'";
            }
        }

        // Files go into those called "Sub", and nothing into the others.
        private static string WorkOnFoldersHere(string folder, System.Random random, int step)
        {
            var folders = AssetDatabase.GetSubFolders(folder);
            var path = folders.Length == 0 ? null : folders[random.Next(folders.Length)];
            var name = Path.GetFileName(path);
            switch (random.Next(4))
            {
                case 0 when path != null:
                    var problem = AssetDatabase.MoveAsset(path, $"{folder}/{name.Substring(0, 3)} mine {step}");
                    return $"rename folder '{name}' to '{name.Substring(0, 3)} mine {step}' {problem}";
                case 1 when path != null && !name.StartsWith("Sub"):
                    AssetDatabase.DeleteAsset(path);
                    return $"delete folder '{name}'";
                default:
                    AssetDatabase.CreateFolder(AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(folder, "Box " + step)), "In it");
                    return $"make folder 'Box {step}'";
            }
        }

        // What the Session has of these files, by what the Coordinator said, and who changes them there.
        private sealed class TheirAssets
        {
            private readonly ProtocolTeammate _teammate;
            private readonly string _folder;
            // Those of the Project Baseline, by GUID.
            private readonly Dictionary<string, (string Id, string Path, string Text, string Meta)> _first =
                new Dictionary<string, (string, string, string, string)>(StringComparer.Ordinal);

            internal TheirAssets(ProtocolTeammate teammate, string folder)
            {
                (_teammate, _folder) = (teammate, folder);
                foreach (var path in WorkFiles(folder))
                    _first[AssetDatabase.AssetPathToGUID(path)] = (TeamForgeAssetReference.Of(AssetDatabase.LoadMainAssetAtPath(path)), path,
                        File.ReadAllText(path), TeamForgeMediaFiles.ReadMeta(path));
            }

            private List<string> Guids() => _first.Keys.Concat(_teammate.Files.Select(file => file.asset.Substring(0, 32))).Concat(_teammate.Media.Keys)
                .Distinct().OrderBy(guid => PathOf(guid), StringComparer.Ordinal).ToList();

            private TeamForgeAssetFileDto FileOf(string guid) => _teammate.Files.FindLast(file => file.asset.StartsWith(guid, StringComparison.Ordinal));

            private string IdOf(string guid) => FileOf(guid)?.asset ?? _first[guid].Id;

            private string PathOf(string guid) => _teammate.Moves.TryGetValue(guid, out var moved) && moved.Length != 0 ? moved
                : FileOf(guid)?.path ?? (_teammate.Media.TryGetValue(guid, out var media) ? media.path : _first[guid].Path);

            // Null while it is still coming.
            private string TextOf(string guid) => _teammate.Media.ContainsKey(guid)
                ? _teammate.ContentsOf(guid) is { } bytes ? Encoding.UTF8.GetString(bytes) : null
                : FileOf(guid) is { } file ? TeamForgeNewAssets.Unpack(file.data) : _first[guid].Text;

            private string MetaOf(string guid) => _teammate.Media.TryGetValue(guid, out var media) ? TeamForgeNewAssets.Unpack(media.meta) : _first[guid].Meta;

            // As it was sent last, or in the file.
            private string ValueOf(string guid, string path) => _teammate.AssetValue(IdOf(guid), path) ??
                Regex.Match(TextOf(guid), $"{path.Substring(path.IndexOf(':') + 1)}: *(.*)").Groups[1].Value.Trim();

            internal string Work(System.Random random, int step)
            {
                if (random.Next(3) == 0) return "nothing";
                var guids = Guids().FindAll(guid => !_teammate.Deletes.ContainsKey(guid) && TextOf(guid) != null);
                var target = guids[random.Next(guids.Count)];
                var (path, extension) = (PathOf(target), Path.GetExtension(PathOf(target)));
                var name = path.Substring(_folder.Length + 1);
                switch (random.Next(10))
                {
                    case 0:
                    case 1:
                        _teammate.MoveAssets((target, $"{_folder}/Theirs {step}{extension}"));
                        return $"move '{name}' to 'Theirs {step}'";
                    case 2:
                        var kind = random.Next(2) == 0 ? ".mat" : ".txt";
                        var (guid, source) = (Guid.NewGuid().ToString("N"), _first.First(file => file.Value.Path.EndsWith(kind)));
                        var made = $"{_folder}/New {step}{kind}";
                        if (kind == ".txt") _teammate.MakeMedia(guid, made, Encoding.UTF8.GetBytes("their new " + step), source.Value.Meta.Replace(source.Key, guid));
                        else _teammate.MakeAsset(guid + source.Value.Id.Substring(32), made, source.Value.Text);
                        return $"make '{Path.GetFileName(made)}'";
                }
                var isFirst = random.Next(2) == 0;
                switch (extension)
                {
                    case ".mat":
                        _teammate.EditAsset(IdOf(target), typeof(Material), (isFirst ? "float:_Metallic" : "float:_Glossiness", Number,
                            ((step + 51) / 100f).ToString(CultureInfo.InvariantCulture)));
                        break;
                    case ".asset":
                        _teammate.EditAsset(IdOf(target), typeof(TeamForgeAssetEditProbe), isFirst ? ("speed", Number, (200 + step).ToString()) : ("title", Text, "theirs " + step));
                        break;
                    case ".anim":
                        var text = TextOf(target);
                        _teammate.MakeAsset(IdOf(target), path, Regex.Replace(text, "m_SampleRate: .*", "m_SampleRate: " + (60 + step)), TeamForgeNewAssets.HashOf(text));
                        break;
                    default:
                        _teammate.MakeMedia(target, path, Encoding.UTF8.GetBytes("theirs " + step), MetaOf(target),
                            TeamForgeMediaFiles.HashOf(TeamForgeMediaFiles.Sha256Of(new MemoryStream(Encoding.UTF8.GetBytes(TextOf(target)))), MetaOf(target)));
                        break;
                }
                return $"change '{name}'";
            }

            // Those that nobody has files in.
            internal string WorkOnFolders(System.Random random, int step)
            {
                var boxes = _teammate.Folders.Where(pair => pair.Value.StartsWith(_folder + "/Box ") && pair.Value.LastIndexOf('/') == _folder.Length)
                    .OrderBy(pair => pair.Value, StringComparer.Ordinal).ToArray();
                if (boxes.Length == 0 || random.Next(3) == 0)
                {
                    _teammate.PlaceFolders((Guid.NewGuid().ToString("N"), $"{_folder}/Box theirs {step}"));
                    return $"make folder 'Box theirs {step}'";
                }
                var box = boxes[random.Next(boxes.Length)];
                var (guid, path) = (box.Key, box.Value);
                var inside = _teammate.Folders.Where(pair => pair.Value.StartsWith(path + "/")).ToArray();
                var place = random.Next(4) == 0 ? null : $"{_folder}/Box renamed {step}";
                _teammate.PlaceFolders(inside.Select(pair => (pair.Key, place == null ? null : place + pair.Value.Substring(path.Length))).Prepend((guid, place)).ToArray());
                return $"{(place == null ? "delete" : "rename")} folder '{Path.GetFileName(path)}' {Path.GetFileName(place)}";
            }

            internal string DifferenceFrom(string folder)
            {
                if (TeamForgeAssetEditService.HasUnsent || TeamForgeNewAssets.HasUnsent || !_teammate.IsAnswered)
                    return $"something is on its way: {TeamForgeAssetEditService.Pending}; {TeamForgeNewAssets.Pending}; the teammate is {(_teammate.IsAnswered ? "answered" : "waiting")}";
                var guids = Guids();
                foreach (var path in WorkFiles(folder))
                    if (AssetDatabase.AssetPathToGUID(path) is var guid && !guids.Contains(guid) && !TeamForgeNewAssets.IsCopy(guid)) return $"'{path}' is only here";
                foreach (var guid in guids)
                {
                    var (here, there) = (AssetDatabase.GUIDToAssetPath(guid), PathOf(guid));
                    var isHere = TeamForgeNewAssets.IsHere(guid);
                    if (isHere == _teammate.Deletes.ContainsKey(guid)) return $"'{there}' is {(isHere ? "here and deleted there" : "not here")}";
                    if (!isHere) continue;
                    if (here != there) return $"'{here}' is '{there}' there";
                    var text = TextOf(guid);
                    if (text == null) return $"'{there}' is still coming";
                    switch (Path.GetExtension(here))
                    {
                        case ".mat":
                        case ".asset":
                            var values = TeamForgeAssetEdits.Read(AssetDatabase.LoadMainAssetAtPath(here));
                            foreach (var path in here.EndsWith(".mat") ? new[] { "float:_Metallic", "float:_Glossiness" } : new[] { "speed", "title" })
                                if (values[path].Text != ValueOf(guid, path)) return $"{path} of '{here}' is {values[path].Text}, not {ValueOf(guid, path)}";
                            break;
                        case ".anim":
                            var rate = AssetDatabase.LoadAssetAtPath<AnimationClip>(here).frameRate.ToString(CultureInfo.InvariantCulture);
                            if (rate != Regex.Match(text, "m_SampleRate: (.*)").Groups[1].Value) return $"'{here}' has {rate}, not {Regex.Match(text, "m_SampleRate: .*")}";
                            break;
                        default:
                            if (File.ReadAllText(here) != text) return $"'{here}' says '{File.ReadAllText(here)}', not '{text}'";
                            break;
                    }
                }
                foreach (var pair in _teammate.Folders)
                    if (pair.Value.StartsWith(folder + "/") && AssetDatabase.GUIDToAssetPath(pair.Key) is var place && (place != pair.Value || !Directory.Exists(place)))
                        return $"the folder '{pair.Value}' is '{place}' here";
                return null;
            }

            internal IEnumerable<string> Describe()
            {
                foreach (var guid in Guids())
                    yield return $"{guid.Substring(0, 6)} '{PathOf(guid).Substring(_folder.Length + 1)}'{(_teammate.Deletes.ContainsKey(guid) ? " deleted" : "")}, " +
                        $"here '{(TeamForgeNewAssets.IsHere(guid) ? AssetDatabase.GUIDToAssetPath(guid).Substring(_folder.Length + 1) : "")}'";
            }
        }
    }
}
