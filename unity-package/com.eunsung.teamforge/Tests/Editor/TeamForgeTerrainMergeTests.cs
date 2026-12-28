#if TEAMFORGE_TERRAIN
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeTerrainMergeTests
    {
        private readonly List<Object> _made = new List<Object>();
        private TerrainLayer _grass;
        private TerrainLayer _sand;
        private GameObject _tree;

        [SetUp]
        public void SetUp()
        {
            _made.Add(_grass = new TerrainLayer { name = "Grass" });
            _made.Add(_sand = new TerrainLayer { name = "Sand" });
            _made.Add(_tree = GameObject.CreatePrimitive(PrimitiveType.Cylinder));
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var one in _made) Object.DestroyImmediate(one);
            _made.Clear();
        }

        // Three versions of it are the same until someone paints.
        private TerrainData NewTerrain(params TerrainLayer[] layers)
        {
            var terrain = new TerrainData { heightmapResolution = 33, alphamapResolution = 16, size = new Vector3(100f, 50f, 100f) };
            _made.Add(terrain);
            terrain.SetDetailResolution(16, 8);
            terrain.terrainLayers = layers;
            terrain.detailPrototypes = new[] { new DetailPrototype { prototype = _tree, usePrototypeMesh = true, renderMode = DetailRenderMode.VertexLit } };
            terrain.treePrototypes = new[] { new TreePrototype { prefab = _tree } };
            terrain.SetTreeInstances(new[] { TreeAt(0.1f), TreeAt(0.2f), TreeAt(0.3f) }, false);
            return terrain;
        }

        private static TreeInstance TreeAt(float place) => new TreeInstance
            { position = new Vector3(place, 0f, place), widthScale = 1f, heightScale = 1f, color = Color.white, lightmapColor = Color.white };

        private static void Raise(TerrainData terrain, int x, int y, float height) => terrain.SetHeights(x, y, new[,] { { height } });

        [Test]
        [Category("Trial")] public void WhatTwoPeoplePaintedAtOtherPlacesIsAllThere()
        {
            var (before, mine, theirs) = (NewTerrain(_grass, _sand), NewTerrain(_grass, _sand), NewTerrain(_grass, _sand));
            Raise(mine, 3, 4, 0.5f);
            Raise(theirs, 20, 21, 0.25f);
            mine.SetAlphamaps(2, 3, new[,,] { { { 0f, 1f } } });
            theirs.SetAlphamaps(9, 9, new[,,] { { { 0f, 1f } } });
            mine.SetDetailLayer(1, 1, 0, new[,] { { 7 } });
            theirs.SetDetailLayer(12, 12, 0, new[,] { { 5 } });
            mine.SetHoles(5, 5, new[,] { { false } });
            theirs.SetHoles(8, 8, new[,] { { false } });
            mine.SetTreeInstances(new[] { TreeAt(0.1f), TreeAt(0.3f), TreeAt(0.7f) }, false);
            theirs.SetTreeInstances(new[] { TreeAt(0.1f), TreeAt(0.2f), TreeAt(0.3f), TreeAt(0.9f) }, false);
            mine.wavingGrassSpeed = 0.75f;
            var height = theirs.GetHeights(20, 21, 1, 1)[0, 0];

            var work = TeamForgeTerrainMerge.Find(before, mine, theirs);
            Assert.That(work, Is.Not.Null);
            Assert.That(work.HasOverlap, Is.False);
            Assert.That(TeamForgeTerrainMerge.Apply(work, theirs), Is.True);

            Assert.That(theirs.GetHeights(3, 4, 1, 1)[0, 0], Is.EqualTo(mine.GetHeights(3, 4, 1, 1)[0, 0]).And.GreaterThan(0.4f));
            Assert.That(theirs.GetHeights(20, 21, 1, 1)[0, 0], Is.EqualTo(height).And.GreaterThan(0.2f));
            Assert.That(theirs.GetAlphamaps(2, 3, 1, 1)[0, 0, 1], Is.EqualTo(1f));
            Assert.That(theirs.GetAlphamaps(9, 9, 1, 1)[0, 0, 1], Is.EqualTo(1f));
            Assert.That(theirs.GetAlphamaps(0, 0, 1, 1)[0, 0, 0], Is.EqualTo(1f));
            Assert.That(theirs.GetDetailLayer(1, 1, 1, 1, 0)[0, 0], Is.EqualTo(mine.GetDetailLayer(1, 1, 1, 1, 0)[0, 0]).And.GreaterThan(0));
            Assert.That(theirs.GetDetailLayer(12, 12, 1, 1, 0)[0, 0], Is.GreaterThan(0));
            Assert.That(theirs.IsHole(5, 5) && theirs.IsHole(8, 8) && !theirs.IsHole(6, 6), Is.True);
            Assert.That(System.Array.ConvertAll(theirs.treeInstances, tree => Mathf.RoundToInt(tree.position.x * 10f)), Is.EquivalentTo(new[] { 1, 3, 7, 9 }));
            Assert.That(theirs.wavingGrassSpeed, Is.EqualTo(0.75f));
        }

        [Test]
        [Category("Trial")] public void TheSamePointStaysAsItWasSharedFirst()
        {
            var (before, mine, theirs) = (NewTerrain(_grass), NewTerrain(_grass), NewTerrain(_grass));
            Raise(mine, 3, 4, 0.5f);
            Raise(mine, 5, 4, 0.5f);
            Raise(theirs, 3, 4, 0.25f);
            var work = TeamForgeTerrainMerge.Find(before, mine, theirs);
            Assert.That(work.HasOverlap, Is.True, "So mine is kept as a copy too.");
            Assert.That(TeamForgeTerrainMerge.Apply(work, theirs), Is.True);
            Assert.That(theirs.GetHeights(3, 4, 1, 1)[0, 0], Is.EqualTo(0.25f).Within(0.001f));
            Assert.That(theirs.GetHeights(5, 4, 1, 1)[0, 0], Is.EqualTo(0.5f).Within(0.001f));
        }

        [Test]
        [Category("Trial")] public void ALayerThatOnePersonAddedComesWithWhatItIsPaintedOn()
        {
            var (before, mine, theirs) = (NewTerrain(_grass), NewTerrain(_grass, _sand), NewTerrain(_grass));
            mine.SetAlphamaps(2, 3, new[,,] { { { 0f, 1f } } });
            Raise(theirs, 20, 21, 0.25f);
            Assert.That(TeamForgeTerrainMerge.Apply(TeamForgeTerrainMerge.Find(before, mine, theirs), theirs), Is.True);
            Assert.That(theirs.terrainLayers, Is.EqualTo(new[] { _grass, _sand }));
            Assert.That(theirs.GetAlphamaps(2, 3, 1, 1)[0, 0, 1], Is.EqualTo(1f));
            Assert.That(theirs.GetAlphamaps(7, 7, 1, 1)[0, 0, 0], Is.EqualTo(1f));
        }

        [Test]
        [Category("Trial")] public void AnotherResolutionOrOrderCannotBeMerged()
        {
            var (before, mine) = (NewTerrain(_grass), NewTerrain(_grass));
            var finer = NewTerrain(_grass);
            finer.heightmapResolution = 65;
            Assert.That(TeamForgeTerrainMerge.Find(before, mine, finer), Is.Null);
            Assert.That(TeamForgeTerrainMerge.Find(before, NewTerrain(_grass, _sand), NewTerrain(_sand, _grass)), Is.Null);
            Assert.That(TeamForgeTerrainMerge.Apply(TeamForgeTerrainMerge.Find(before, mine, NewTerrain(_grass)), mine), Is.False, "Nothing of mine is to be added.");
        }
    }
}
#endif
