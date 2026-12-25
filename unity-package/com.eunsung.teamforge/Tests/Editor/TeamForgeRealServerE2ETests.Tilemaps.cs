#if TEAMFORGE_TILEMAP
using System;
using System.Collections;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.Tilemaps;

namespace EunSung.TeamForge.Tests
{
    // Painting a level together (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        public IEnumerator RealServer_WhatIsPaintedOnATilemapIsShared()
        {
            Tile grass = null, stone = null;
            Tile Make(string name)
            {
                var tile = ScriptableObject.CreateInstance<Tile>();
                AssetDatabase.CreateAsset(tile, $"{TemporaryFolder}/{name}.asset");
                return tile;
            }
            void Fill(Tilemap map, int from, int side, TileBase tile)
            {
                var tiles = new TileBase[side * side];
                Array.Fill(tiles, tile);
                map.SetTilesBlock(new BoundsInt(from, from, 0, side, side, 1), tiles);
            }
            void Paint(Tilemap map, Vector3Int at, TileBase tile)
            {
                Undo.RegisterCompleteObjectUndo(map, "Paint");
                map.SetTile(at, tile);
            }
            using (var live = new SavedSceneSession(() =>
            {
                (grass, stone) = (Make("Grass"), Make("Stone"));
                var ground = new GameObject("Ground", typeof(Tilemap), typeof(TilemapRenderer));
                ground.transform.SetParent(new GameObject("Grid", typeof(Grid)).transform);
                Fill(ground.GetComponent<Tilemap>(), 0, 100, grass);
                // Collider collaboration leaves such a Scene alone, and the teammate here has none.
                PrefabUtility.InstantiatePrefab(SaveTower());
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-tilemap");
                var ground = GameObject.Find("Ground").GetComponent<Tilemap>();
                yield return Until(() => SharedRow(ground.gameObject) != null && TeamForgeAssetEditService.IsReady, "the Session");
                var id = SharedRow(ground.gameObject).ObjectId;
                teammate.SceneId = SharedRow(ground.gameObject).SceneId;
                TeamForgeComponentValueDto[] Shared(string of) => teammate.Rows[of].componentEdits is { } edits &&
                    Array.Find(edits, edit => edit.type.Contains("Tilemap,")) is { } map ? map.values : Array.Empty<TeamForgeComponentValueDto>();
                string Square(string of, string path) => Array.Find(Shared(of), value => value.path == path)?.value;

                // Nothing is selected: the palette paints on its active Tilemap.
                yield return null;
                yield return null;
                Paint(ground, new Vector3Int(5, 5, 0), stone);
                Paint(ground, new Vector3Int(-1, 0, 0), stone);
                yield return Until(() => Square(id, "tiles[-1,0,0]") != null && Square(id, "tiles[0,0,0]") != null, "what was painted");
                Assert.That(Shared(id), Has.Length.EqualTo(2), "Only what changed is sent.");
                Assert.That(Square(id, "tiles[0,0,0]"), Does.EndWith("|1*85,2,1*170"));
                var first = Square(id, "tiles[0,0,0]");
                Undo.IncrementCurrentGroup();

                // A teammate paints elsewhere, and then takes something away.
                teammate.SetText(id, typeof(Tilemap), "tiles[2,0,0]", first);
                yield return Until(() => ground.GetTile(new Vector3Int(37, 5, 0)) == stone, "what the teammate painted");
                Assert.That(ground.GetTile(new Vector3Int(38, 5, 0)), Is.EqualTo(grass));
                teammate.SetText(id, typeof(Tilemap), "tiles[-1,0,0]", string.Empty);
                yield return Until(() => !ground.HasTile(new Vector3Int(-1, 0, 0)), "what the teammate erased");

                // Both in one square at the same moment.
                Paint(ground, new Vector3Int(6, 6, 0), stone);
                teammate.SetText(id, typeof(Tilemap), "tiles[0,0,0]", first.Replace("1*170", "1*33,2,1*136"));
                yield return Until(() => Square(id, "tiles[0,0,0]").EndsWith("|1*85,2,1*16,2,1*16,2,1*136"), "what both painted");
                Assert.That(ground.GetTile(new Vector3Int(7, 7, 0)), Is.EqualTo(stone));
                Undo.IncrementCurrentGroup();

                // This user erases, too.
                Undo.RegisterCompleteObjectUndo(ground, "Erase");
                Fill(ground, 96, 4, null);
                yield return Until(() => Square(id, "tiles[6,6,0]") == string.Empty, "what was erased");

                // A new one, with a new tile.
                var water = Make("Water");
                var lake = new GameObject("Lake", typeof(Tilemap), typeof(TilemapRenderer));
                lake.transform.SetParent(ground.transform.parent, false);
                lake.GetComponent<Tilemap>().SetTile(Vector3Int.zero, water);
                Undo.RegisterCreatedObjectUndo(lake, "New Tilemap");
                yield return Until(() => SharedRow(lake) != null && Square(SharedRow(lake).ObjectId, "tiles[0,0,0]") != null, "the new Tilemap");
                yield return Until(() => teammate.Files.Exists(file => file.path.EndsWith("Water.asset")), "its tile");

                // Who joins later opens the file from before.
                teammate.SetText(id, typeof(Tilemap), "tiles[1,1,0]", string.Empty);
                yield return Until(() => !ground.HasTile(new Vector3Int(16, 16, 0)), "the last change");
                yield return live.LeaveAndReopen();
                ground = GameObject.Find("Ground").GetComponent<Tilemap>();
                Assert.That(ground.HasTile(new Vector3Int(16, 16, 0)), Is.True);
                yield return live.Connect("ci-tilemap-late");
                yield return Until(() => !ground.HasTile(new Vector3Int(16, 16, 0)) && GameObject.Find("Lake") != null &&
                    GameObject.Find("Lake").TryGetComponent<Tilemap>(out var here) && here.HasTile(Vector3Int.zero), "the Scene as it is now");
                Assert.That(ground.GetTile(new Vector3Int(5, 5, 0)), Is.EqualTo(stone));
                Assert.That(ground.GetTile(new Vector3Int(37, 5, 0)), Is.EqualTo(stone));
                Assert.That(ground.HasTile(new Vector3Int(-1, 0, 0)), Is.False);
                Assert.That(ground.HasTile(new Vector3Int(97, 97, 0)), Is.False);
                Assert.That(ground.GetTile(new Vector3Int(90, 90, 0)), Is.EqualTo(grass));
                var values = Shared(id).Length;
                for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(Shared(id), Has.Length.EqualTo(values), "Nobody sends it again.");
                Assert.That(teammate.Refusals, Is.Empty);
                foreach (var tile in new[] { "Grass", "Stone", "Water" }) AssetDatabase.DeleteAsset($"{TemporaryFolder}/{tile}.asset");
            }
        }
    }
}
#endif
