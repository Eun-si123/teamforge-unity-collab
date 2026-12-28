#if TEAMFORGE_TILEMAP
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Tilemaps;

namespace EunSung.TeamForge.Tests
{
    // Painted cells as values of the Component (#1143).
    public sealed class TeamForgeTilemapValuesTests
    {
        private const string Folder = "Assets/__TeamForgeTilemapTests";
        private Tile _red;
        private Tile _plain;
        private Tilemap _mine;
        private Tilemap _theirs;

        [SetUp]
        public void SetUp()
        {
            AssetDatabase.CreateFolder("Assets", Folder.Substring("Assets/".Length));
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Tile Make(string name, Color color)
            {
                var tile = ScriptableObject.CreateInstance<Tile>();
                tile.color = color;
                AssetDatabase.CreateAsset(tile, $"{Folder}/{name}.asset");
                return tile;
            }
            (_red, _plain) = (Make("Red", Color.red), Make("Plain", Color.white));
            (_mine, _theirs) = (NewTilemap("Mine"), NewTilemap("Theirs"));
        }

        [TearDown]
        public void TearDown()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(Folder);
        }

        [Test]
        public void EveryCellArrivesAsItWasPainted()
        {
            // In another order there, so Unity numbers the tiles in another way.
            _theirs.SetTile(new Vector3Int(40, 40, 0), _plain);
            _theirs.SetTile(new Vector3Int(3, 0, 0), _plain);
            _mine.SetTile(new Vector3Int(0, 0, 0), _red);
            _mine.SetTile(new Vector3Int(-1, -17, 0), _plain);
            _mine.SetTile(new Vector3Int(1, 0, 2), _plain);
            Fill(_mine, new BoundsInt(18, 1, 0, 13, 9, 1));
            var turned = new Vector3Int(20, 2, 0);
            _mine.SetTileFlags(turned, TileFlags.None);
            _mine.SetColor(turned, new Color(0.1f, 0.2f, 0.3f, 0.5f));
            _mine.SetTransformMatrix(turned, Matrix4x4.TRS(new Vector3(0.25f, 0f, 0f), Quaternion.Euler(0f, 0f, 90f), new Vector3(-1f, 1f, 1f)));

            var refused = Send(_mine, _theirs);
            Assert.That(refused, Is.Empty);
            Assert.That(Cells(_theirs), Is.EqualTo(Cells(_mine)));
            Assert.That(_theirs.GetTile(new Vector3Int(40, 40, 0)), Is.EqualTo(_plain), "A square that nobody sent stays.");
            Assert.That(_theirs.GetTile(new Vector3Int(3, 0, 0)), Is.Null, "One that came is as it was sent.");
            Assert.That(_theirs.GetTile(new Vector3Int(-1, -17, 0)), Is.EqualTo(_plain));
            Assert.That(_theirs.GetTile(new Vector3Int(1, 0, 2)), Is.EqualTo(_plain));
            Assert.That(_theirs.GetColor(Vector3Int.zero), Is.EqualTo(Color.red));
            Assert.That(_theirs.GetColor(turned), Is.EqualTo(_mine.GetColor(turned)));
            Assert.That(_theirs.GetTransformMatrix(turned), Is.EqualTo(_mine.GetTransformMatrix(turned)));
            Assert.That(_theirs.GetTileFlags(turned), Is.EqualTo(TileFlags.None));
        }

        [Test]
        public void ARefusedOrRepeatedSquareDoesNotDirtyAnUnchangedMap()
        {
            _mine.SetTile(Vector3Int.zero, _red);
            var square = Values(_mine).Find(row => row.path == "tiles[0,0,0]");
            var missing = new TeamForgeComponentValueDto { path = "tiles[1,0,0]", kind = TeamForgeComponentEdits.Text, value = "AAAAAAAAAAAAAAAAAAAAAQ|1*256" };
            var scene = _theirs.gameObject.scene;
            Assert.That(EditorSceneManager.SaveScene(scene, Folder + "/Pair.unity"), Is.True);
            var refused = TeamForgeComponentProperties.Write(_theirs, new[] { square, missing }, _ => null, out var changed);
            Assert.That(changed, Is.True);
            Assert.That(refused.Keys, Is.EquivalentTo(new[] { missing.path }));
            Assert.That(_theirs.GetTile(Vector3Int.zero), Is.EqualTo(_red));
            Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
            var dirt = EditorUtility.GetDirtyCount(_theirs);
            refused = TeamForgeComponentProperties.Write(_theirs, new[] { square, missing }, _ => null, out changed);
            Assert.That(changed, Is.False);
            Assert.That(refused.Keys, Is.EquivalentTo(new[] { missing.path }));
            Assert.That(EditorUtility.GetDirtyCount(_theirs), Is.EqualTo(dirt));
            Assert.That(scene.isDirty, Is.False);

            _mine.SetTileFlags(Vector3Int.zero, TileFlags.None);
            _mine.SetColor(Vector3Int.zero, Color.green);
            square = Values(_mine).Find(row => row.path == "tiles[0,0,0]");
            TeamForgeComponentProperties.Write(_theirs, new[] { square }, _ => null, out changed);
            Assert.That(changed, Is.True, "Cell properties can change without replacing its tile.");
            Assert.That(_theirs.GetColor(Vector3Int.zero), Is.EqualTo(Color.green));
            square.value = string.Empty;
            TeamForgeComponentProperties.Write(_theirs, new[] { square }, _ => null, out changed);
            Assert.That(changed, Is.True);
            Assert.That(_theirs.GetTile(Vector3Int.zero), Is.Null);
            TeamForgeComponentProperties.Write(_theirs, new[] { square }, _ => null, out changed);
            Assert.That(changed, Is.False);
        }

        [Test]
        public void ALargeMapStaysSmallEnoughToSend()
        {
            Fill(_mine, new BoundsInt(0, 0, 0, 256, 256, 1));
            var values = Values(_mine);
            var cells = new List<TeamForgeComponentValueDto>();
            foreach (var value in values) if (TeamForgeTilemapValues.IsCells(value.path)) cells.Add(value);
            Assert.That(cells, Has.Count.EqualTo(256));
            Assert.That(values, Has.None.Matches<TeamForgeComponentValueDto>(value => TeamForgeTilemapValues.IsDerived(value.path.Split('.')[0])));
            Assert.That(TeamForgeComponentEdits.SizeOf(new[] { new TeamForgeComponentEditDto { type = "Map", values = values.ToArray() } }),
                Is.LessThan(TeamForgeComponentEdits.MaximumRowBytes / 4));
        }

        [Test]
        public void ReadingALargeMapIsQuick()
        {
            Fill(_mine, new BoundsInt(0, 0, 0, 320, 320, 1));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (var count = 0; count < 5; count++) TeamForgeComponentProperties.Read(_mine, _ => null);
            Debug.Log($"[Measured] Reading 102,400 cells: {watch.Elapsed.TotalMilliseconds / 5:F1} ms.");
        }

        [Test]
        public void TwoPeopleCanPaintInOneSquare()
        {
            const string before = "a;b|1*10,2,0*245";
            // Here the first cell is another tile and the second is gone; there, the last one is new, and so is the second.
            const string mine = "c;a;b|1,0,2*8,3,0*245";
            const string theirs = "a;d;b;e|1,2,1*8,3,0*244,4";
            Assert.That(TeamForgeTilemapValues.Merge(before, mine, theirs), Is.EqualTo("c;a;b;e|1,0,2*8,3,0*244,4"));
            Assert.That(TeamForgeTilemapValues.Merge(before, before, theirs), Is.EqualTo(theirs));
            Assert.That(TeamForgeTilemapValues.Merge(before, string.Empty, before), Is.Empty);
            Assert.That(TeamForgeTilemapValues.Merge(string.Empty, "a|1,0*255", "b|0*255,1"), Is.EqualTo("a;b|1,0*254,2"));

            _mine.SetTile(Vector3Int.zero, _red);
            _theirs.SetTile(Vector3Int.zero, _red);
            var tracker = new TeamForgeComponentEditTracker(_ => null, _ => null, _ => false);
            tracker.Observe(_mine);
            _mine.SetTile(new Vector3Int(1, 0, 0), _plain);
            tracker.NoteChanged(_mine);
            _theirs.SetTile(new Vector3Int(2, 0, 0), _plain);
            tracker.Apply(_mine, new TeamForgeComponentEditDto { type = "Map", count = 1, values = Values(_theirs).ToArray() }, _ => { });
            Assert.That(_mine.GetTile(new Vector3Int(1, 0, 0)), Is.EqualTo(_plain));
            Assert.That(_mine.GetTile(new Vector3Int(2, 0, 0)), Is.EqualTo(_plain));
            Assert.That(tracker.IsChanged(_mine), Is.True);
            var sent = tracker.Take(_mine, out _, out _);
            Assert.That(sent.Values.values, Has.Length.EqualTo(1));
            Assert.That(sent.Values.values[0].value, Does.EndWith("|1,2*2,0*253"));
        }

        [Test]
        public void WhatIsPaintedWhileASquareIsOnItsWayIsKept()
        {
            var tracker = new TeamForgeComponentEditTracker(_ => null, _ => null, _ => false);
            tracker.Observe(_mine);
            _mine.SetTile(Vector3Int.zero, _red);
            tracker.NoteChanged(_mine);
            var sent = tracker.Take(_mine, out _, out _);
            // Not sent yet, and here before the answer.
            _mine.SetTile(new Vector3Int(1, 0, 0), _plain);
            tracker.NoteChanged(_mine);
            _theirs.SetTile(new Vector3Int(2, 0, 0), _plain);
            tracker.MergeWhileSent(sent, new TeamForgeComponentEditDto { type = "Map", count = 1, values = Values(_theirs).ToArray() }, _ => { });
            Assert.That(_mine.GetTile(new Vector3Int(2, 0, 0)), Is.EqualTo(_plain));

            // The answer: what was sent replaced theirs for everyone.
            tracker.Apply(_mine, sent.Values, _ => { });
            Assert.That(_mine.GetTile(new Vector3Int(2, 0, 0)), Is.EqualTo(_plain));
            Assert.That(tracker.IsChanged(_mine), Is.True);
            var next = tracker.Take(_mine, out _, out _);
            Assert.That(next.Values.values, Has.Length.EqualTo(1));
            Assert.That(next.Values.values[0].value, Does.EndWith("|1,2*2,0*253"));
        }

        [Test]
        public void ATileThatIsNotInTheProjectChangesNothing()
        {
            _theirs.SetTile(Vector3Int.zero, _red);
            string reason = null;
            bool Write(string text) => TeamForgeTilemapValues.TryWrite(_theirs, new TeamForgeComponentValueDto
                { path = "tiles[0,0,0]", kind = TeamForgeComponentEdits.Text, value = text }, out reason);
            Assert.That(Write("AAAAAAAAAAAAAAAAAAAAAQ|1*256"), Is.False);
            Assert.That(reason, Does.Contain("not in your Project"));
            foreach (var wrong in new[] { "1*256", "|1*256", "|0*255", "|0*257", "|0*-1,0*257", "?|1*256", "AAAAAAAAAAAAAAAAAAAAAQ,c1|1*256", "||" })
                Assert.That(Write(wrong), Is.False, wrong);
            Assert.That(_theirs.GetTile(Vector3Int.zero), Is.EqualTo(_red));
            Assert.That(Write(string.Empty), Is.True);
            Assert.That(_theirs.GetUsedTilesCount(), Is.Zero);
        }

        private void Fill(Tilemap map, BoundsInt area)
        {
            var tiles = new TileBase[area.size.x * area.size.y];
            System.Array.Fill(tiles, _plain);
            map.SetTilesBlock(area, tiles);
        }

        private static Tilemap NewTilemap(string name)
        {
            var map = new GameObject(name, typeof(Tilemap), typeof(TilemapRenderer));
            map.transform.SetParent(new GameObject(name + " Grid", typeof(Grid)).transform);
            return map.GetComponent<Tilemap>();
        }

        private static List<TeamForgeComponentValueDto> Values(Tilemap map)
        {
            var values = new List<TeamForgeComponentValueDto>();
            foreach (var pair in TeamForgeComponentProperties.Read(map, _ => null))
                if (!pair.Value.IsLocal) values.Add(new TeamForgeComponentValueDto { path = pair.Key, kind = pair.Value.Kind, value = pair.Value.Text });
            return values;
        }

        private static Dictionary<string, string> Send(Tilemap from, Tilemap to) => TeamForgeComponentProperties.Write(to, Values(from), _ => null);

        // The squares that `mine` has.
        private Dictionary<string, string> Cells(Tilemap map)
        {
            var cells = new Dictionary<string, string>();
            foreach (var mine in Values(_mine))
                if (TeamForgeTilemapValues.IsCells(mine.path)) cells[mine.path] = Values(map).Find(value => value.path == mine.path)?.value;
            return cells;
        }
    }
}
#endif
