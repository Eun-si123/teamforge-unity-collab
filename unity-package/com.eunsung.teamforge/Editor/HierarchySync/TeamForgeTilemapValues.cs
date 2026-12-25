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

        internal static bool IsCells(string path) => path.StartsWith(Prefix, StringComparison.Ordinal);

        internal static bool IsDerived(string root) => Derived.Contains(root);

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
            internal readonly int[] Cells = new int[Side * Side];
            internal readonly List<string> Tiles = new List<string>();
            internal readonly Dictionary<string, int> Numbers = new Dictionary<string, int>(StringComparer.Ordinal);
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
            for (var index = 0; index < count; index++)
            {
                var position = positions[index];
                // Arithmetic, so that -1 is in the square before 0.
                var at = new Vector3Int(position.x >> 4, position.y >> 4, position.z);
                if (!squares.TryGetValue(at, out var square)) squares[at] = square = new Square();
                if (tiles[index] == null || !(TeamForgeAssetReference.Of(tiles[index]) is { } reference))
                {
                    square.HasLocal = true;
                    continue;
                }
                var tile = Describe(map, position, reference);
                if (!square.Numbers.TryGetValue(tile, out var number))
                {
                    square.Tiles.Add(tile);
                    square.Numbers[tile] = number = square.Tiles.Count;
                }
                square.Cells[(position.y & (Side - 1)) * Side + (position.x & (Side - 1))] = number;
            }
            foreach (var pair in squares)
            {
                var text = Join(pair.Value);
                // Too long a text is only compared, as any other value is.
                var isLocal = pair.Value.HasLocal || text.Length > TeamForgeComponentEdits.MaximumValueLength;
                values[FormattableString.Invariant($"{Prefix}{pair.Key.x},{pair.Key.y},{pair.Key.z}]")] = isLocal
                    ? new TeamForgePropertyValue(TeamForgePropertyValue.Local, text.Length + " characters " + Hash128.Compute(text))
                    : new TeamForgePropertyValue(TeamForgeComponentEdits.Text, text);
            }
            return true;
        }

        private static string Describe(Tilemap map, Vector3Int position, string reference)
        {
            var tile = new StringBuilder(NameOf(reference));
            var color = map.GetColor(position);
            if (!color.Equals(Color.white)) Append(tile, ",c", color.r, color.g, color.b, color.a);
            var pose = map.GetTransformMatrix(position);
            if (!pose.Equals(Matrix4x4.identity))
                Append(tile, ",m", pose.m00, pose.m01, pose.m02, pose.m03, pose.m10, pose.m11, pose.m12, pose.m13, pose.m20, pose.m21, pose.m22, pose.m23);
            var flags = map.GetTileFlags(position);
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

        private static string Join(Square square)
        {
            var text = new StringBuilder(string.Join(";", square.Tiles)).Append('|');
            for (var index = 0; index < square.Cells.Length;)
            {
                var start = index;
                while (index < square.Cells.Length && square.Cells[index] == square.Cells[start]) index++;
                if (start != 0) text.Append(',');
                text.Append(square.Cells[start].ToString(CultureInfo.InvariantCulture));
                if (index - start > 1) text.Append('*').Append((index - start).ToString(CultureInfo.InvariantCulture));
            }
            return text.ToString();
        }

        private struct CellTile
        {
            internal TileBase Asset;
            internal Color Color;
            internal Matrix4x4 Pose;
            internal TileFlags Flags;
        }

        // Writes nothing when a part of it cannot be.
        internal static bool TryWrite(Object component, TeamForgeComponentValueDto value, out string reason)
        {
            reason = "is not a value this Tilemap has here";
            if (value.kind != TeamForgeComponentEdits.Text || !TryPlace(value.path, out var origin)) return false;
            var tiles = new List<CellTile>();
            var cells = new int[Side * Side];
            if (value.value.Length != 0)
            {
                var parts = value.value.Split('|');
                if (parts.Length != 2) return false;
                if (parts[0].Length != 0)
                    foreach (var text in parts[0].Split(';'))
                    {
                        if (!TryParse(text, out var tile, out var reference)) return false;
                        if (!TeamForgeAssetReference.TryLoad(reference, out tile.Asset))
                        {
                            reason = "uses a tile that is not in your Project";
                            return false;
                        }
                        tiles.Add(tile);
                    }
                if (!TryNumbers(parts[1], tiles.Count, cells)) return false;
            }
            var map = (Tilemap)component;
            Vector3Int At(int index) => origin + new Vector3Int(index % Side, index / Side, 0);
            for (var index = 0; index < cells.Length; index++)
            {
                var asset = cells[index] == 0 ? null : tiles[cells[index] - 1].Asset;
                if (map.GetTile(At(index)) != asset || (asset == null && map.HasTile(At(index)))) map.SetTile(At(index), asset);
            }
            // A tile can change those around it as it comes, so what the cells have besides is last.
            for (var index = 0; index < cells.Length; index++)
            {
                if (cells[index] == 0) continue;
                var (at, tile) = (At(index), tiles[cells[index] - 1]);
                if (map.GetTileFlags(at) == tile.Flags && map.GetColor(at).Equals(tile.Color) && map.GetTransformMatrix(at).Equals(tile.Pose)) continue;
                map.SetTileFlags(at, TileFlags.None);
                map.SetColor(at, tile.Color);
                map.SetTransformMatrix(at, tile.Pose);
                map.SetTileFlags(at, tile.Flags);
            }
            EditorUtility.SetDirty(map);
            PrefabUtility.RecordPrefabInstancePropertyModifications(map);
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

        private static bool TryNumber(string text, out int number) =>
            int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);

        private static bool TryNumbers(string text, int count, int[] cells)
        {
            var filled = 0;
            foreach (var run in text.Split(','))
            {
                var parts = run.Split('*');
                var length = 1;
                if (parts.Length > 2 || !TryNumber(parts[0], out var number) || number < 0 || number > count ||
                    (parts.Length == 2 && !TryNumber(parts[1], out length)) || length < 1 || length > cells.Length - filled) return false;
                for (var end = filled + length; filled < end; filled++) cells[filled] = number;
            }
            return filled == cells.Length;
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
        internal static bool TryWrite(Object component, TeamForgeComponentValueDto value, out string reason)
        {
            reason = "is part of a Tilemap, which this Project has no module for";
            return false;
        }
#endif
    }
}
