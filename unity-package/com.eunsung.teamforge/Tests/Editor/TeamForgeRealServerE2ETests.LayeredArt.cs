using System.Collections;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // With the real 2D packages, which one of the test Editors has (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_ArtDrawnInLayersIsThereWithWhatUsesIt([Values("Hero.aseprite", "Hero.psb")] string name)
        {
            using (var live = new SavedSceneSession(() => new GameObject("Badge", typeof(SpriteRenderer)), delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-layers");
                yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Badge")) != null, "the Session");

                var bytes = name.EndsWith(".psb") ? LargePhotoshopFile() : AsepriteFile();
                var path = NewFile(name, bytes);
                if (AssetImporter.GetAtPath(path) is not UnityEditor.AssetImporters.ScriptedImporter) Assert.Ignore("This Project does not have the package.");
                var guid = AssetDatabase.AssetPathToGUID(path);
                yield return Until(() => teammate.ContentsOf(guid) != null, "the file to be shared: " + TeamForgeMediaFiles.ReadMeta(path));
                Assert.That(teammate.ContentsOf(guid), Is.EqualTo(bytes));

                // One of its Sprites, and the Prefab that the package made of it.
                var sprite = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().First();
                var badge = GameObject.Find("Badge");
                Undo.RecordObject(badge.GetComponent<SpriteRenderer>(), "Sprite");
                badge.GetComponent<SpriteRenderer>().sprite = sprite;
                var spriteName = sprite.name;
                var hasPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(path) != null;
                if (name.EndsWith(".aseprite")) Assert.That(hasPrefab, Is.True);
                if (hasPrefab)
                {
                    var placed = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(path));
                    placed.name = "Mine";
                    Undo.RegisterCreatedObjectUndo(placed, "Place");
                    yield return Until(() => SharedRow(placed)?.PrefabAssetGuid == guid, "the instance");
                }
                yield return Until(() => teammate.Rows[SharedRow(badge).ObjectId].componentEdits?.Any(edit => edit.values.Any(value => value.path == "m_Sprite" && value.value.Contains(guid))) == true,
                    "the Sprite to be used");

                yield return live.LeaveAndReopen();
                AssetDatabase.DeleteAsset(path);
                TeamForgeNewAssets.Clear();
                yield return live.Connect("ci-layers-late");
                yield return Until(() => GameObject.Find("Badge").GetComponent<SpriteRenderer>().sprite is { } seen && seen != null && seen.name == spriteName &&
                    (!hasPrefab || GameObject.Find("Mine") != null), "all of it again");
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
                Assert.That(AssetDatabase.AssetPathToGUID(path), Is.EqualTo(guid));
                yield return live.UntilSameAsServer(GameObject.Find("Badge").scene);
                Assert.That(teammate.Refusals, Is.Empty);
                AssetDatabase.DeleteAsset(path);
            }
        }

        // One frame of one layer, with 8 by 8 red points.
        private static byte[] AsepriteFile()
        {
            const int size = 8;
            using (var stream = new MemoryStream())
            using (var file = new BinaryWriter(stream))
            {
                void Zeros(int count) => file.Write(new byte[count]);
                void Words(params int[] values) { foreach (var value in values) file.Write((ushort)value); }
                file.Write(0);
                Words(0xa5e0, 1, size, size, 32);
                file.Write(1);
                Words(100);
                Zeros(128 - 20);
                var frame = stream.Position;
                file.Write(0);
                Words(0xf1fa, 2, 100, 0);
                file.Write(2);
                file.Write(6 + 16 + 2 + 4);
                Words(0x2004, 1, 0, 0, 0, 0, 0);
                file.Write((byte)255);
                Zeros(3);
                Words(4);
                file.Write(new[] { 'B', 'o', 'd', 'y' });
                file.Write(6 + 20 + size * size * 4);
                Words(0x2005, 0, 0, 0);
                file.Write((byte)255);
                Words(0, 0);
                Zeros(5);
                Words(size, size);
                for (var point = 0; point < size * size; point++) file.Write(0xff0000ffu);
                var end = (int)stream.Position;
                stream.Position = frame;
                file.Write(end - (int)frame);
                stream.Position = 0;
                file.Write(end);
                file.Flush();
                return stream.ToArray();
            }
        }

        // One layer of 8 by 8 points.
        private static byte[] LargePhotoshopFile()
        {
            const int size = 8;
            using (var stream = new MemoryStream())
            {
                void Number(long value, int bytes) { while (bytes-- > 0) stream.WriteByte((byte)(value >> (bytes * 8))); }
                void Text(string value) { foreach (var letter in value) stream.WriteByte((byte)letter); }
                void Plane(int value) { for (var point = 0; point < size * size; point++) stream.WriteByte((byte)value); }
                const int plane = 2 + size * size, extra = 4 + 4 + 8, record = 16 + 2 + 4 * 10 + 12 + 4 + extra;
                const int layers = 2 + record + 4 * plane;
                Text("8BPS");
                Number(2, 2);
                Number(0, 6);
                Number(4, 2);
                Number(size, 4);
                Number(size, 4);
                Number(8, 2);
                Number(3, 2);
                Number(0, 4);
                Number(0, 4);
                Number(8 + layers + layers % 2 + 4, 8);
                Number(layers + layers % 2, 8);
                Number(1, 2);
                foreach (var edge in new[] { 0, 0, size, size }) Number(edge, 4);
                Number(4, 2);
                foreach (var channel in new[] { -1, 0, 1, 2 })
                {
                    Number(channel, 2);
                    Number(plane, 8);
                }
                Text("8BIMnorm");
                Number(0xff000000, 4);
                Number(extra, 4);
                Number(0, 4);
                Number(0, 4);
                Number(4, 1);
                Text("Body");
                Number(0, 3);
                foreach (var value in new[] { 255, 255, 0, 0 })
                {
                    Number(0, 2);
                    Plane(value);
                }
                Number(0, layers % 2);
                Number(0, 4);
                Number(0, 2);
                foreach (var value in new[] { 255, 0, 0, 255 }) Plane(value);
                return stream.ToArray();
            }
        }
    }
}
