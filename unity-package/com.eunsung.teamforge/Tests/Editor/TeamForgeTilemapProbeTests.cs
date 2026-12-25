using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Tilemaps;

namespace EunSung.TeamForge.Tests
{
    // What Unity says about a painted Tilemap, before anything is built on it (#1143).
    public sealed class TeamForgeTilemapProbeTests
    {
        [Test]
        public void WhatAPaintedTilemapSaysAboutItself()
        {
            const string folder = "Assets/__TeamForgeTilemapProbe";
            AssetDatabase.CreateFolder("Assets", "__TeamForgeTilemapProbe");
            try
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var tile = ScriptableObject.CreateInstance<Tile>();
                tile.color = Color.red;
                AssetDatabase.CreateAsset(tile, folder + "/Red.asset");
                Tilemap Make(string name)
                {
                    var made = new GameObject(name, typeof(Tilemap), typeof(TilemapRenderer));
                    made.transform.SetParent(new GameObject(name + " Grid", typeof(Grid)).transform);
                    return made.GetComponent<Tilemap>();
                }
                var first = Make("First");
                var second = Make("Second");
                first.SetTile(new Vector3Int(0, 0, 0), tile);
                first.SetTile(new Vector3Int(-1, 2, 0), tile);
                first.SetColor(new Vector3Int(-1, 2, 0), Color.green);
                var values = TeamForgeComponentProperties.Read(first, _ => "tf:x");
                var text = new StringBuilder("[Measured] ").Append(values?.Count ?? -1).Append(" values\n");
                if (values != null) foreach (var pair in values) text.Append(pair.Key).Append(" = ").Append(pair.Value.Kind).Append(' ').Append(pair.Value.Text).Append('\n');
                Debug.Log(text.ToString());
                if (values == null) return;
                var sent = new List<TeamForgeComponentValueDto>();
                foreach (var pair in values)
                    if (pair.Value.Kind != TeamForgePropertyValue.Local) sent.Add(new TeamForgeComponentValueDto { path = pair.Key, kind = pair.Value.Kind, value = pair.Value.Text });
                var refused = TeamForgeComponentProperties.Write(second, sent, _ => null);
                text.Clear().Append("[Measured] written; refused: ");
                foreach (var pair in refused) text.Append(pair.Key).Append(": ").Append(pair.Value).Append("; ");
                second.RefreshAllTiles();
                text.Append("\nused ").Append(second.GetUsedTilesCount()).Append(", bounds ").Append(second.cellBounds)
                    .Append(", at 0,0 ").Append(second.GetTile(Vector3Int.zero)).Append(", at -1,2 ").Append(second.GetTile(new Vector3Int(-1, 2, 0)))
                    .Append(' ').Append(second.GetColor(new Vector3Int(-1, 2, 0)));
                Debug.Log(text.ToString());
                Assert.That(EditorSceneManager.SaveScene(scene, folder + "/Probe.unity"), Is.True);
                Debug.Log("[Measured] " + System.IO.File.ReadAllText(folder + "/Probe.unity"));
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(folder);
            }
        }
    }
}
