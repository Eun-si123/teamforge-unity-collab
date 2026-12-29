using System;
#if TEAMFORGE_TERRAIN
using System.Collections.Generic;
using UnityEditor;
using UnityEditorInternal;
#endif
using UnityEngine;

namespace EunSung.TeamForge
{
    // A Terrain that two people painted before either had the other's (#1143).
    // Its file goes as a whole, so with only the two versions one of them would
    // be lost, or kept beside the Terrain. With the version that both began
    // with, each point says who changed it, and the Terrain gets the work of
    // both. Where both painted the same point, the one that was shared first stays.
    internal static class TeamForgeTerrainMerge
    {
        internal const string TypeName = "TerrainData";

        // Mine, to be put on the teammate's Terrain once it is here.
        internal sealed class Work
        {
            // Not all of mine could be: some is where the teammate changed it too.
            internal bool HasOverlap;
#if TEAMFORGE_TERRAIN
            internal readonly List<Action<TerrainData>> Steps = new List<Action<TerrainData>>();
#endif
        }

        // Null when the versions cannot be compared, such as after another resolution was chosen.
        internal static Work Find(string beforeFile, UnityEngine.Object mine, string theirsFile)
        {
#if TEAMFORGE_TERRAIN
            if (!(mine is TerrainData own)) return null;
            var loaded = new List<UnityEngine.Object>();
            try
            {
                return Load(beforeFile, loaded) is { } before && Load(theirsFile, loaded) is { } theirs ? Find(before, own, theirs) : null;
            }
            finally
            {
                foreach (var part in loaded) if (part != null) UnityEngine.Object.DestroyImmediate(part, true);
            }
#else
            return null;
#endif
        }

        // True when there was something of mine to add.
        internal static bool Apply(Work work, UnityEngine.Object theirs)
        {
#if TEAMFORGE_TERRAIN
            if (work.Steps.Count == 0 || !(theirs is TerrainData terrain)) return false;
            foreach (var step in work.Steps) step(terrain);
            EditorUtility.SetDirty(terrain);
            return true;
#else
            return false;
#endif
        }

#if TEAMFORGE_TERRAIN
        private static TerrainData Load(string file, List<UnityEngine.Object> loaded)
        {
            TerrainData found = null;
            foreach (var part in InternalEditorUtility.LoadSerializedFileAndForget(file))
            {
                loaded.Add(part);
                found ??= part as TerrainData;
            }
            return found;
        }

        internal static Work Find(TerrainData before, TerrainData mine, TerrainData theirs)
        {
            bool IsSame(Func<TerrainData, int> size) => size(before) == size(mine) && size(before) == size(theirs);
            if (!IsSame(data => data.heightmapResolution) || !IsSame(data => data.alphamapResolution) || !IsSame(data => data.detailResolution) ||
                !IsSame(data => data.detailResolutionPerPatch) || !IsSame(data => (int)data.detailScatterMode)) return null;
            var work = new Work();
            // What is painted refers to these by their place in the list.
            if (!AddLists(work, before, mine, theirs, data => data.terrainLayers, (data, list) => data.terrainLayers = list) ||
                !AddLists(work, before, mine, theirs, data => data.detailPrototypes, (data, list) => data.detailPrototypes = list) ||
                !AddLists(work, before, mine, theirs, data => data.treePrototypes, (data, list) => data.treePrototypes = list)) return null;

            Add(work, before, mine, theirs, data => data.size, (data, value) => data.size = value);
            Add(work, before, mine, theirs, data => data.baseMapResolution, (data, value) => data.baseMapResolution = value);
            Add(work, before, mine, theirs, data => data.wavingGrassAmount, (data, value) => data.wavingGrassAmount = value);
            Add(work, before, mine, theirs, data => data.wavingGrassSpeed, (data, value) => data.wavingGrassSpeed = value);
            Add(work, before, mine, theirs, data => data.wavingGrassStrength, (data, value) => data.wavingGrassStrength = value);
            Add(work, before, mine, theirs, data => data.wavingGrassTint, (data, value) => data.wavingGrassTint = value);

            var heights = before.heightmapResolution;
            AddPoints(work, before, mine, theirs, data => data.GetHeights(0, 0, heights, heights), (data, points) => data.SetHeights(0, 0, points));
            var holes = before.holesResolution;
            AddPoints(work, before, mine, theirs, data => data.GetHoles(0, 0, holes, holes), (data, points) => data.SetHoles(0, 0, points));
            AddLayers(work, before, mine, theirs);
            var details = before.detailResolution;
            for (var index = 0; details != 0 && index < mine.detailPrototypes.Length; index++)
            {
                var layer = index;
                AddPoints(work, before, mine, theirs,
                    data => layer < data.detailPrototypes.Length ? data.GetDetailLayer(0, 0, details, details, layer) : new int[details, details],
                    (data, points) => data.SetDetailLayer(0, 0, layer, points));
            }
            AddTrees(work, before, mine, theirs);
            return work;
        }

        private static void Add<T>(Work work, TerrainData before, TerrainData mine, TerrainData theirs, Func<TerrainData, T> get, Action<TerrainData, T> set)
        {
            var same = EqualityComparer<T>.Default;
            var (was, own, other) = (get(before), get(mine), get(theirs));
            if (same.Equals(own, was) || same.Equals(own, other)) return;
            if (same.Equals(other, was)) work.Steps.Add(data => set(data, own));
            else work.HasOverlap = true;
        }

        // False unless at most one of them added some at the end.
        private static bool AddLists<T>(Work work, TerrainData before, TerrainData mine, TerrainData theirs, Func<TerrainData, T[]> get, Action<TerrainData, T[]> set)
        {
            var (was, own, other) = (get(before), get(mine), get(theirs));
            bool StartsWith(T[] list, T[] start)
            {
                if (list.Length < start.Length) return false;
                for (var index = 0; index < start.Length; index++) if (!Equals(list[index], start[index])) return false;
                return true;
            }
            if (!StartsWith(own, was) || !StartsWith(other, was) || !(StartsWith(own, other) || StartsWith(other, own))) return false;
            if (own.Length > other.Length) work.Steps.Add(data => set(data, own));
            return true;
        }

        private static void AddPoints<T>(Work work, TerrainData before, TerrainData mine, TerrainData theirs, Func<TerrainData, T[,]> get, Action<TerrainData, T[,]> set)
        {
            var (was, own, other) = (get(before), get(mine), get(theirs));
            var isMine = MergePoints(was, own, other, out var hasOverlap);
            work.HasOverlap |= hasOverlap;
            if (isMine) work.Steps.Add(data => set(data, other));
        }

        // Puts mine into `theirs`, and says whether there was any.
        internal static bool MergePoints<T>(T[,] before, T[,] mine, T[,] theirs, out bool hasOverlap)
        {
            hasOverlap = false;
            var isMine = false;
            var same = EqualityComparer<T>.Default;
            var (rows, columns) = (before.GetLength(0), before.GetLength(1));
            for (var row = 0; row < rows; row++)
                for (var column = 0; column < columns; column++)
                {
                    var own = mine[row, column];
                    if (same.Equals(own, before[row, column]) || same.Equals(own, theirs[row, column])) continue;
                    if (!same.Equals(theirs[row, column], before[row, column]))
                    {
                        hasOverlap = true;
                        continue;
                    }
                    theirs[row, column] = own;
                    isMine = true;
                }
            return isMine;
        }

        // The Layers of one point belong together: they add up to one.
        private static void AddLayers(Work work, TerrainData before, TerrainData mine, TerrainData theirs)
        {
            var size = before.alphamapResolution;
            var count = Math.Max(mine.alphamapLayers, theirs.alphamapLayers);
            if (count == 0) return;
            var (was, own, other) = (before.GetAlphamaps(0, 0, size, size), mine.GetAlphamaps(0, 0, size, size), theirs.GetAlphamaps(0, 0, size, size));
            float At(float[,,] map, int row, int column, int layer) => layer < map.GetLength(2) ? map[row, column, layer]
                // The first Layer covers everything from the start.
                : map.GetLength(2) == 0 && layer == 0 ? 1f : 0f;
            bool IsSame(float[,,] one, float[,,] two, int row, int column)
            {
                for (var layer = 0; layer < count; layer++) if (At(one, row, column, layer) != At(two, row, column, layer)) return false;
                return true;
            }
            var merged = new float[size, size, count];
            var isMine = false;
            for (var row = 0; row < size; row++)
                for (var column = 0; column < size; column++)
                {
                    var takesMine = !IsSame(own, was, row, column) && !IsSame(own, other, row, column);
                    if (takesMine && !IsSame(other, was, row, column))
                    {
                        work.HasOverlap = true;
                        takesMine = false;
                    }
                    isMine |= takesMine;
                    for (var layer = 0; layer < count; layer++) merged[row, column, layer] = At(takesMine ? own : other, row, column, layer);
                }
            if (isMine) work.Steps.Add(data => data.SetAlphamaps(0, 0, merged));
        }

        private static (Vector3, float, float, float, int, Color32) Of(TreeInstance tree) =>
            (tree.position, tree.widthScale, tree.heightScale, tree.rotation, tree.prototypeIndex, tree.color);

        // Those that I took away go, and those that I planted come.
        private static void AddTrees(Work work, TerrainData before, TerrainData mine, TerrainData theirs)
        {
            var change = new Dictionary<(Vector3, float, float, float, int, Color32), int>();
            void Count(TerrainData data, int by)
            {
                foreach (var tree in data.treeInstances) change[Of(tree)] = (change.TryGetValue(Of(tree), out var count) ? count : 0) + by;
            }
            Count(before, -1);
            Count(mine, 1);
            var merged = new List<TreeInstance>();
            var isMine = false;
            foreach (var tree in theirs.treeInstances)
            {
                if (change.TryGetValue(Of(tree), out var count) && count < 0)
                {
                    change[Of(tree)] = count + 1;
                    isMine = true;
                }
                else merged.Add(tree);
            }
            foreach (var tree in mine.treeInstances)
            {
                if (change[Of(tree)] <= 0) continue;
                change[Of(tree)]--;
                merged.Add(tree);
                isMine = true;
            }
            // Their heights are in what is stored already.
            if (isMine) work.Steps.Add(data => data.SetTreeInstances(merged.ToArray(), false));
        }
#endif
    }
}
