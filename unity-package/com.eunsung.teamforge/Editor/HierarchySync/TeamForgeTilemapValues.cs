using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using Object = UnityEngine.Object;
#if TEAMFORGE_TILEMAP
using UnityEditor;
using UnityEngine.Tilemaps;
#endif

namespace EunSung.TeamForge
{
    // The painted cells of a Tilemap (#1143). Unity numbers the tiles of each
    // Tilemap in the order they were first used, so those numbers differ
    // between two Editors. Here, each square of 16 by 16 cells is one value of
    // the Component that names its tiles by asset:
    //
    //   tiles[<x>,<y>,<z>] = "<tile>;<tile>;…|<number>*<count>,…"
    //
    // The numbers go along x, then y; 0 is no tile, and 1 is the first of this
    // square. An empty square is "". A tile is its GUID in base 64, then what
    // was changed in the cell: its color, its transform and its flags.
    internal static class TeamForgeTilemapValues
    {
        private const string Prefix = "tiles[";
        private const int Side = 16;
        private const string MainAsset = ":11400000";
        private const int MaximumCells = 1000000;

        // Unity's own form of the cells, and what follows from them.
        private static readonly HashSet<string> Derived = new HashSet<string>(StringComparer.Ordinal)
        {
            "m_AnimatedTiles", "m_Tiles", "m_TileAssetArray", "m_TileSpriteArray", "m_TileMatrixArray", "m_TileColorArray",
            "m_TileObjectToInstantiateArray", "m_Origin", "m_Size",
        };

        internal static bool TryWrite(Object component, TeamForgeComponentValueDto value, out string reason) =>
            TryWrite(component, value, out reason, out _);

        internal static bool IsCells(string path) => path.StartsWith(Prefix, StringComparison.Ordinal);

        internal static bool IsDerived(string root) => Derived.Contains(root);

        // What each of two people painted in one square since both had `before`:
        // a cell that changed here stays as it is here.
        internal static string Merge(string before, string mine, string theirs)
        {
            if (!TrySplit(before, out var was) || !TrySplit(mine, out var here) || !TrySplit(theirs, out var there)) return mine;
            for (var index = 0; index < here.Length; index++)
                if (here[index] == was[index]) here[index] = there[index];
            return Join(here);
        }

        // By cell, null for one without a tile.
        private static bool TrySplit(string square, out string[] cells)
        {
            cells = new string[Side * Side];
            if (square.Length == 0) return true;
            var parts = square.Split('|');
            if (parts.Length != 2) return false;
            var tiles = parts[0].Length == 0 ? Array.Empty<string>() : parts[0].Split(';');
            var filled = 0;
            foreach (var run in parts[1].Split(','))
            {
                var pair = run.Split('*');
                var length = 1;
                if (pair.Length > 2 || !TryNumber(pair[0], out var number) || number < 0 || number > tiles.Length ||
                    (pair.Length == 2 && !TryNumber(pair[1], out length)) || length < 1 || length > cells.Length - filled) return false;
                for (var end = filled + length; filled < end; filled++) cells[filled] = number == 0 ? null : tiles[number - 1];
            }
            return filled == cells.Length;
        }

        // Tiles are numbered as they come, so one square is one text.
        private static string Join(string[] cells)
        {
            var (tiles, runs, numbers) = (new StringBuilder(), new StringBuilder(), new Dictionary<string, int>(StringComparer.Ordinal));
            for (var index = 0; index < cells.Length;)
            {
                var start = index;
                while (index < cells.Length && cells[index] == cells[start]) index++;
                var number = 0;
                if (cells[start] != null && !numbers.TryGetValue(cells[start], out number))
                {
                    if (numbers.Count != 0) tiles.Append(';');
                    tiles.Append(cells[start]);
                    numbers[cells[start]] = number = numbers.Count + 1;
                }
                if (start != 0) runs.Append(',');
                runs.Append(number.ToString(CultureInfo.InvariantCulture));
                if (index - start > 1) runs.Append('*').Append((index - start).ToString(CultureInfo.InvariantCulture));
            }
            return numbers.Count == 0 ? string.Empty : tiles.Append('|').Append(runs).ToString();
        }

        private static bool TryNumber(string text, out int number) =>
            int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);

        // A square that has no tile any more is empty, not unknown.
        internal static void AddEmptied(Dictionary<string, TeamForgePropertyValue> values, IEnumerable<string> known)
        {
            foreach (var path in known)
                if (IsCells(path) && !values.ContainsKey(path)) values[path] = new TeamForgePropertyValue(TeamForgeComponentEdits.Text, string.Empty);
        }

#if TEAMFORGE_TILEMAP
        internal static bool Is(Object component) => component is Tilemap;

        internal static void Listen(Action<Component> changed) => Tilemap.tilemapPositionsChanged += (map, _) => changed(map);

        internal static Component On(GameObject target) => target.TryGetComponent<Tilemap>(out var map) ? map : null;

        private sealed class Square
        {
            internal readonly string[] Cells = new string[Side * Side];
            internal bool HasLocal;
        }

        // False when there are more than can be shared.
        internal static bool Read(Object component, Dictionary<string, TeamForgePropertyValue> values)
        {
            var map = (Tilemap)component;
            var bounds = map.cellBounds;
            if (bounds.size.x <= 0 || bounds.size.y <= 0 || bounds.size.z <= 0) return true;
            var (first, last) = (bounds.min, bounds.max - Vector3Int.one);
            var count = map.GetTilesRangeCount(first, last);
            if (count > MaximumCells) return false;
            var (positions, tiles) = (new Vector3Int[count], new TileBase[count]);
            count = map.GetTilesRangeNonAlloc(first, last, positions, tiles);
            var squares = new Dictionary<Vector3Int, Square>();
            var names = new Dictionary<TileBase, string>();
            for (var index = 0; index < count; index++)
            {
                var position = positions[index];
                // Arithmetic, so that -1 is in the square before 0.
                var at = new Vector3Int(position.x >> 4, position.y >> 4, position.z);
                if (!squares.TryGetValue(at, out var square)) squares[at] = square = new Square();
                string name = null;
                if (tiles[index] != null && !names.TryGetValue(tiles[index], out name))
                    names[tiles[index]] = name = TeamForgeAssetReference.Of(tiles[index]) is { } reference ? NameOf(reference) : null;
                if (name == null) square.HasLocal = true;
                else square.Cells[(position.y & (Side - 1)) * Side + (position.x & (Side - 1))] = Describe(map, position, name);
            }
            foreach (var pair in squares)
            {
                var text = Join(pair.Value.Cells);
                // Too long a text is only compared, as any other value is.
                var isLocal = pair.Value.HasLocal || text.Length > TeamForgeComponentEdits.MaximumValueLength;
                values[FormattableString.Invariant($"{Prefix}{pair.Key.x},{pair.Key.y},{pair.Key.z}]")] = isLocal
                    ? new TeamForgePropertyValue(TeamForgePropertyValue.Local, text.Length + " characters " + Hash128.Compute(text))
                    : new TeamForgePropertyValue(TeamForgeComponentEdits.Text, text);
            }
            return true;
        }

        private static string Describe(Tilemap map, Vector3Int position, string name)
        {
            var (color, pose, flags) = (map.GetColor(position), map.GetTransformMatrix(position), map.GetTileFlags(position));
            if (flags == TileFlags.LockColor && color.Equals(Color.white) && pose.Equals(Matrix4x4.identity)) return name;
            var tile = new StringBuilder(name);
            if (!color.Equals(Color.white)) Append(tile, ",c", color.r, color.g, color.b, color.a);
            if (!pose.Equals(Matrix4x4.identity))
                Append(tile, ",m", pose.m00, pose.m01, pose.m02, pose.m03, pose.m10, pose.m11, pose.m12, pose.m13, pose.m20, pose.m21, pose.m22, pose.m23);
            if (flags != TileFlags.LockColor) tile.Append(",f").Append(((int)flags).ToString(CultureInfo.InvariantCulture));
            return tile.ToString();
        }

        private static void Append(StringBuilder text, string name, params float[] numbers)
        {
            for (var index = 0; index < numbers.Length; index++)
                text.Append(index == 0 ? name : "/").Append(TeamForgeComponentEdits.FromNumber(numbers[index]));
        }

        private static string NameOf(string reference)
        {
            var bytes = new byte[16];
            for (var index = 0; index < bytes.Length; index++) bytes[index] = Convert.ToByte(reference.Substring(index * 2, 2), 16);
            var file = reference.Substring(32);
            return Convert.ToBase64String(bytes).TrimEnd('=') + (file == MainAsset ? string.Empty : file);
        }

        private struct CellTile
        {
            internal TileBase Asset;
            internal Color Color;
            internal Matrix4x4 Pose;
            internal TileFlags Flags;
        }

        // Writes nothing when a part of it cannot be.
        internal static bool TryWrite(Object component, TeamForgeComponentValueDto value, out string reason, out bool changed)
        {
            changed = false;
            reason = "is not a value this Tilemap has here";
            if (value.kind != TeamForgeComponentEdits.Text || !TryPlace(value.path, out var origin)) return false;
            if (!TrySplit(value.value, out var cells)) return false;
            var tiles = new Dictionary<string, CellTile>(StringComparer.Ordinal);
            foreach (var text in cells)
            {
                if (text == null || tiles.ContainsKey(text)) continue;
                if (!TryParse(text, out var tile, out var reference)) return false;
                if (!TeamForgeAssetReference.TryLoad(reference, out tile.Asset))
                {
                    reason = "uses a tile that is not in your Project";
                    return false;
                }
                tiles[text] = tile;
            }
            var map = (Tilemap)component;
            Vector3Int At(int index) => origin + new Vector3Int(index % Side, index / Side, 0);
            for (var index = 0; index < cells.Length; index++)
            {
                var asset = cells[index] == null ? null : tiles[cells[index]].Asset;
                if (map.GetTile(At(index)) != asset || (asset == null && map.HasTile(At(index))))
                {
                    map.SetTile(At(index), asset);
                    changed = true;
                }
            }
            // A tile can change those around it as it comes, so what the cells have besides is last.
            for (var index = 0; index < cells.Length; index++)
            {
                if (cells[index] == null) continue;
                var (at, tile) = (At(index), tiles[cells[index]]);
                if (map.GetTileFlags(at) == tile.Flags && map.GetColor(at).Equals(tile.Color) && map.GetTransformMatrix(at).Equals(tile.Pose)) continue;
                changed = true;
                map.SetTileFlags(at, TileFlags.None);
                map.SetColor(at, tile.Color);
                map.SetTransformMatrix(at, tile.Pose);
                map.SetTileFlags(at, tile.Flags);
            }
            if (changed)
            {
                EditorUtility.SetDirty(map);
                PrefabUtility.RecordPrefabInstancePropertyModifications(map);
            }
            return true;
        }

        private static bool TryPlace(string path, out Vector3Int origin)
        {
            origin = default;
            if (!path.EndsWith("]", StringComparison.Ordinal)) return false;
            var numbers = path.Substring(Prefix.Length, path.Length - Prefix.Length - 1).Split(',');
            if (numbers.Length != 3 || !TryNumber(numbers[0], out var x) || !TryNumber(numbers[1], out var y) || !TryNumber(numbers[2], out var z) ||
                Math.Abs((long)x) > int.MaxValue / Side || Math.Abs((long)y) > int.MaxValue / Side) return false;
            origin = new Vector3Int(x * Side, y * Side, z);
            return true;
        }

        private static bool TryParse(string text, out CellTile tile, out string reference)
        {
            tile = new CellTile { Color = Color.white, Pose = Matrix4x4.identity, Flags = TileFlags.LockColor };
            reference = null;
            var parts = text.Split(',');
            var file = parts[0].IndexOf(':');
            var name = file < 0 ? parts[0] : parts[0].Substring(0, file);
            byte[] bytes;
            try { bytes = Convert.FromBase64String(name + "=="); }
            catch (FormatException) { return false; }
            if (bytes.Length != 16) return false;
            reference = BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant() + (file < 0 ? MainAsset : parts[0].Substring(file));
            for (var index = 1; index < parts.Length; index++)
            {
                if (parts[index].Length < 2) return false;
                var rest = parts[index].Substring(1);
                switch (parts[index][0])
                {
                    case 'c':
                        if (!TryFloats(rest, 4, out var c)) return false;
                        tile.Color = new Color(c[0], c[1], c[2], c[3]);
                        break;
                    case 'm':
                        if (!TryFloats(rest, 12, out var m)) return false;
                        for (var at = 0; at < m.Length; at++) tile.Pose[at / 4, at % 4] = m[at];
                        break;
                    case 'f':
                        if (!TryNumber(rest, out var flags)) return false;
                        tile.Flags = (TileFlags)flags;
                        break;
                    default:
                        return false;
                }
            }
            return true;
        }

        private static bool TryFloats(string text, int count, out float[] numbers)
        {
            numbers = new float[count];
            var parts = text.Split('/');
            if (parts.Length != count) return false;
            for (var index = 0; index < count; index++)
            {
                if (!TeamForgeComponentEdits.TryNumber(parts[index], out var number)) return false;
                numbers[index] = (float)number;
            }
            return true;
        }
#else
        // Without Unity's Tilemap module there is none.
        internal static bool Is(Object component) => false;
        internal static void Listen(Action<Component> changed) { }
        internal static Component On(GameObject target) => null;
        internal static bool Read(Object component, Dictionary<string, TeamForgePropertyValue> values) => true;
        internal static bool TryWrite(Object component, TeamForgeComponentValueDto value, out string reason, out bool changed)
        {
            changed = false;
            reason = "is part of a Tilemap, which this Project has no module for";
            return false;
        }
#endif
    }
}
