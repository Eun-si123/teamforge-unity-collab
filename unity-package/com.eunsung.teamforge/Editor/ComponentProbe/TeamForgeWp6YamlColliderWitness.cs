using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace EunSung.TeamForge
{
    // Narrow, pure-C# Unity text Scene verifier for the exact Collider
    // allowlist. NOT a general YAML deserializer or an authority grant.
    // Refuse a serialized form we cannot interpret without ambiguity.
    internal static class TeamForgeWp6YamlColliderWitness
    {
        internal const int MaximumSerializedBytes = 16 * 1024 * 1024;
        internal const int MaximumDocuments = 65536;
        internal const int MaximumColliders = TeamForgeColliderContract.MaximumColliders;

        private static readonly Regex Header = new Regex(
            // Unity 6 SceneRoots is class ID 1660057539 (10 digits).
            // Collider IDs are 65/135/136; other bounded class IDs are
            // preserved for global fileID collision detection.
            @"^--- !u!([0-9]{1,10}) &(-?[1-9][0-9]{0,19})$",
            RegexOptions.CultureInvariant);
        private static readonly Regex ComponentReference = new Regex(
            @"^  - component: \{fileID: (-?[1-9][0-9]{0,19})\}$",
            RegexOptions.CultureInvariant);
        private static readonly Regex Vector = new Regex(
            @"^\{x: ([^,}]{1,32}), y: ([^,}]{1,32}), z: ([^,}]{1,32})\}$",
            RegexOptions.CultureInvariant);
        private static readonly Regex ObjectReference = new Regex(
            @"^\{fileID: (-?[1-9][0-9]{0,19})\}$",
            RegexOptions.CultureInvariant);

        internal sealed class Collider
        {
            internal Collider(ulong componentFileId, ulong ownerFileId, bool box,
                bool trigger, float centerX, float centerY, float centerZ,
                float sizeX, float sizeY, float sizeZ, float radius)
                : this(componentFileId, ownerFileId,
                    box ? TeamForgeColliderContract.Box : TeamForgeColliderContract.Sphere,
                    trigger, centerX, centerY, centerZ, sizeX, sizeY, sizeZ, radius, 0f, 0)
            {
            }

            internal Collider(ulong componentFileId, ulong ownerFileId, string typeName,
                bool trigger, float centerX, float centerY, float centerZ,
                float sizeX, float sizeY, float sizeZ, float radius, float height, int direction)
            {
                ComponentFileId = componentFileId;
                OwnerFileId = ownerFileId;
                TypeName = typeName;
                IsTrigger = trigger;
                CenterX = centerX;
                CenterY = centerY;
                CenterZ = centerZ;
                SizeX = sizeX;
                SizeY = sizeY;
                SizeZ = sizeZ;
                Radius = radius;
                Height = height;
                Direction = direction;
            }

            internal ulong ComponentFileId { get; }
            internal ulong OwnerFileId { get; }
            internal string TypeName { get; }
            internal bool IsBox => TypeName == TeamForgeColliderContract.Box;
            internal bool IsTrigger { get; }
            internal float CenterX { get; }
            internal float CenterY { get; }
            internal float CenterZ { get; }
            internal float SizeX { get; }
            internal float SizeY { get; }
            internal float SizeZ { get; }
            internal float Radius { get; }
            internal float Height { get; }
            internal int Direction { get; }
        }

        private sealed class Document
        {
            internal int ClassId;
            internal ulong FileId;
            internal string Root;
            internal readonly Dictionary<string, string> Fields =
                new Dictionary<string, string>(StringComparer.Ordinal);
            internal readonly HashSet<ulong> ComponentRefs = new HashSet<ulong>();
            internal bool ComponentList;
        }

        internal static bool TryVerify(string yaml, IReadOnlyList<Collider> observations,
            out string error)
        {
            error = string.Empty;
            if (yaml == null || yaml.Length > MaximumSerializedBytes ||
                observations == null || observations.Count > MaximumColliders)
            {
                error = "WP6 serialized Scene observation exceeds its bounded input contract.";
                return false;
            }

            var expected = new Dictionary<ulong, Collider>();
            foreach (var observation in observations)
            {
                if (observation == null || observation.ComponentFileId == 0 ||
                    observation.OwnerFileId == 0 ||
                    observation.ComponentFileId == observation.OwnerFileId ||
                    expected.ContainsKey(observation.ComponentFileId))
                {
                    error = "WP6 serialized Collider expected IDs are ambiguous.";
                    return false;
                }
                expected.Add(observation.ComponentFileId, observation);
            }

            var owners = new Dictionary<ulong, Document>();
            var serialized = new Dictionary<ulong, Document>();
            if (!TryCollectDocuments(yaml, owners, serialized, false, out error)) return false;

            // The entire allowlisted Scene inventory must match the file.
            // A partial "verified" view with a missing Collider is forbidden.
            if (serialized.Count != expected.Count)
            {
                error = "WP6 loaded Collider set differs from the serialized Scene set.";
                return false;
            }
            // A Collider must occur only under its declared GameObject.
            // Checking that the correct owner lists it is insufficient when
            // another GameObject also lists the same Collider fileID.
            foreach (var owner in owners.Values)
            {
                foreach (var reference in owner.ComponentRefs)
                {
                    if (serialized.TryGetValue(reference, out var collider) &&
                        (!TryRef(collider, "m_GameObject", out var declaredOwner) ||
                         declaredOwner != owner.FileId))
                    {
                        error = "WP6 Unity GameObject lists a Collider owned by another object.";
                        return false;
                    }
                }
            }
            foreach (var entry in serialized)
            {
                if (!expected.TryGetValue(entry.Key, out var observed) ||
                    !SameCollider(entry.Value, observed) ||
                    !owners.TryGetValue(observed.OwnerFileId, out var owner) ||
                    !owner.ComponentList || !owner.ComponentRefs.Contains(entry.Key))
                {
                    error = "WP6 Unity serialized Collider identity, owner or property value differs.";
                    return false;
                }
            }
            return true;
        }

        // A reopened Inspector needs proof for an exact saved GameObject,
        // not Collider admission. Never relax the existing Collider witness.
        internal static bool TryReadInspectorFlags(string yaml,
            out Dictionary<ulong, (bool Active, string Tag, int Layer, int Flags)> rows) =>
            TryReadInspectorRows(yaml, out rows, out _);

        internal static bool TryReadInspectorRows(string yaml,
            out Dictionary<ulong, (bool Active, string Tag, int Layer, int Flags)> rows,
            out Dictionary<ulong, string> names)
        {
            rows = null;
            names = null;
            if (yaml == null || yaml.Length > MaximumSerializedBytes) return false;
            var owners = new Dictionary<ulong, Document>();
            if (!TryCollectDocuments(yaml, owners, new Dictionary<ulong, Document>(), true, out _)) return false;
            var result = new Dictionary<ulong, (bool, string, int, int)>();
            var plainNames = new Dictionary<ulong, string>();
            foreach (var doc in owners.Values)
            {
                if (!doc.Fields.ContainsKey("serializedVersion") || !doc.ComponentList || doc.ComponentRefs.Count == 0 ||
                    !doc.Fields.TryGetValue("m_IsActive", out var active) || (active != "0" && active != "1") ||
                    !InspectorText(doc, "m_TagString", PlainTag, out var tag) ||
                    !CanonicalNumber(doc, "m_Layer", out var layer) || layer > 31 ||
                    !CanonicalNumber(doc, "m_StaticEditorFlags", out var flags)) return false;
                result.Add(doc.FileId, (active == "1", tag, layer, flags));
                // A name without exact evidence cannot authorize rename replay.
                if (InspectorText(doc, "m_Name", PlainName, out var name))
                    plainNames.Add(doc.FileId, name);
            }
            rows = result;
            names = plainNames;
            return true;
        }

        // Only the canonical, ordinary Unity class-1 form. Quoted keys, YAML
        // aliases and unknown indentation cannot be treated as absent fields.
        private static readonly Regex PlainName = new Regex(@"^[\p{L}\p{N}_][\p{L}\p{N}_ ().-]{0,127}(?<! )\z", RegexOptions.CultureInvariant);
        private static readonly Regex PlainTag = new Regex(@"^[\p{L}_][\p{L}\p{N}_ -]{0,127}(?<! )\z", RegexOptions.CultureInvariant);
        private static readonly Regex UnicodeEscape = new Regex(@"\\u([0-9A-Fa-f]{4})", RegexOptions.CultureInvariant);

        // A localized Unity scalar may use double quotes with four-hex Unicode
        // escapes. Decode once, bounded by the same 128-character contract.
        // Neither grammar accepts quotes, backslashes, controls or surrogates,
        // so any unsupported escape or extra YAML syntax is still rejected.
        private static bool InspectorText(Document doc, string key, Regex grammar, out string value)
        {
            if (!doc.Fields.TryGetValue(key, out value)) return false;
            if (value.Length >= 8 && value.Length <= 2 + 6 * 128 && value[0] == '"' &&
                value[value.Length - 1] == '"' && UnicodeEscape.IsMatch(value))
                value = UnicodeEscape.Replace(value.Substring(1, value.Length - 2), match =>
                    ((char)int.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());
            return grammar.IsMatch(value);
        }

        private static bool PlainOwnerField(Document doc, string line)
        {
            if (line == "  serializedVersion: 6") return doc.Fields.TryAdd("serializedVersion", "6");
            if (line == "  m_Component:" || (doc.ComponentList && ComponentReference.IsMatch(line)))
                return true;
            var split = line.IndexOf(':');
            if (split < 3 || split > 40 || split + 1 >= line.Length || line[split + 1] != ' ') return false;
            return line.Substring(0, split) is "  m_ObjectHideFlags" or "  m_CorrespondingSourceObject"
                or "  m_PrefabInstance" or "  m_PrefabAsset" or "  m_Layer" or "  m_Name" or "  m_TagString"
                or "  m_Icon" or "  m_NavMeshLayer" or "  m_StaticEditorFlags" or "  m_IsActive";
        }

        private static bool CanonicalNumber(Document doc, string name, out int value)
        {
            value = 0;
            return doc.Fields.TryGetValue(name, out var text) &&
                int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
                text == value.ToString(CultureInfo.InvariantCulture);
        }

        private static bool TryCollectDocuments(string yaml, Dictionary<ulong, Document> owners,
            Dictionary<ulong, Document> serialized, bool strictInspector, out string error)
        {
            error = string.Empty;
            var globalIds = new HashSet<ulong>();
            using (var input = new StringReader(yaml))
            {
                if (!string.Equals(input.ReadLine(), "%YAML 1.1", StringComparison.Ordinal) ||
                    !string.Equals(input.ReadLine(), "%TAG !u! tag:unity3d.com,2011:",
                        StringComparison.Ordinal))
                {
                    error = "WP6 supports only the canonical Unity text Scene YAML header.";
                    return false;
                }
                Document current = null;
                var documentCount = 0;
                string line;
                while ((line = input.ReadLine()) != null)
                {
                    if (line.Length > 16384)
                    {
                        error = "WP6 Unity Scene YAML line exceeds the bounded input contract.";
                        return false;
                    }
                    if (line.StartsWith("---", StringComparison.Ordinal))
                    {
                        if (current != null && !Collect(current, owners, serialized))
                        {
                            error = "WP6 Unity Scene contains an unsupported or duplicate Collider document.";
                            return false;
                        }
                        if (++documentCount > MaximumDocuments ||
                            !TryHeader(line, globalIds, out current) ||
                            current.ClassId == 1001 || (strictInspector && (line.StartsWith("--- !u!0", StringComparison.Ordinal) ||
                                (current.ClassId == 1 && owners.Count >= 8192))))
                        {
                            error = "WP6 Unity Scene YAML document identity or Prefab is unsupported.";
                            return false;
                        }
                        continue;
                    }
                    if (current == null)
                    {
                        if (line.Length > 0)
                        {
                            error = "WP6 Unity Scene YAML contains data outside a document.";
                            return false;
                        }
                        continue;
                    }
                    if (current.ClassId != 1 &&
                        TeamForgeColliderContract.TypeNameForClassId(current.ClassId) == null)
                        continue;
                    if (current.Root == null)
                    {
                        current.Root = line;
                        continue;
                    }
                    if (strictInspector && current.ClassId == 1 && !PlainOwnerField(current, line))
                    {
                        error = "Cannot prove an unambiguous saved Inspector value.";
                        return false;
                    }
                    if (line.StartsWith("  m_Component:", StringComparison.Ordinal))
                    {
                        if (current.ClassId != 1 || current.ComponentList ||
                            !string.Equals(line, "  m_Component:", StringComparison.Ordinal))
                        {
                            error = "WP6 Unity GameObject Component list is ambiguous.";
                            return false;
                        }
                        current.ComponentList = true;
                    }
                    else if (current.ClassId == 1 && current.ComponentList &&
                             line.StartsWith("  - component:", StringComparison.Ordinal))
                    {
                        var match = ComponentReference.Match(line);
                        if (!match.Success ||
                            !TryLocalFileId(match.Groups[1].Value, out var reference) ||
                            !current.ComponentRefs.Add(reference))
                        {
                            error = "WP6 Unity GameObject references duplicate or invalid Components.";
                            return false;
                        }
                    }
                    else if (line.StartsWith("  m_", StringComparison.Ordinal))
                    {
                        // Unity serializes some *unrelated* fields with an
                        // empty scalar (e.g. m_EditorClassIdentifier:). Do
                        // not confuse an empty value with malformed YAML,
                        // while preserving exact-key duplicate rejection.
                        // Missing values on an allowlisted Collider field
                        // are still refused by SameCollider below.
                        var split = line.IndexOf(':', 2);
                        if (split <= 2 ||
                            (split + 1 < line.Length && line[split + 1] != ' '))
                        {
                            error = "WP6 Unity serialized property structure is unsupported.";
                            return false;
                        }
                        var name = line.Substring(2, split - 2);
                        var value = split + 1 == line.Length ? string.Empty :
                            line.Substring(split + 2);
                        if (!current.Fields.TryAdd(name, value))
                        {
                            error = "WP6 Unity Scene contains duplicate serialized property names.";
                            return false;
                        }
                    }
                }
                if (current != null && !Collect(current, owners, serialized))
                {
                    error = "WP6 Unity Scene contains invalid Collider or GameObject documents.";
                    return false;
                }
            }

            return true;
        }

        private static bool TryHeader(string header, HashSet<ulong> globalIds, out Document doc)
        {
            doc = null;
            var match = Header.Match(header);
            if (!match.Success ||
                !int.TryParse(match.Groups[1].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var classId) ||
                classId < 1 ||
                !TryLocalFileId(match.Groups[2].Value, out var fileId) ||
                !globalIds.Add(fileId))
                return false;
            doc = new Document { ClassId = classId, FileId = fileId };
            return true;
        }

        // Unity text Scene document IDs are signed 64-bit decimal numbers,
        // while GlobalObjectId.targetObjectId is exposed as ulong.
        // Preserve their exact two's-complement identity for comparison.
        // Do NOT accept unsigned overflow, -0, a plus sign or whitespace.
        private static bool TryLocalFileId(string text, out ulong value)
        {
            value = 0;
            if (string.IsNullOrEmpty(text) || text == "-0" ||
                !long.TryParse(text, NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out var signed) ||
                signed == 0)
                return false;
            value = unchecked((ulong)signed);
            return true;
        }

        private static bool Collect(Document doc,
            Dictionary<ulong, Document> owners, Dictionary<ulong, Document> colliders)
        {
            if (doc.ClassId == 1)
            {
                if (doc.Root != "GameObject:" || !NoPrefabReferences(doc) ||
                    owners.ContainsKey(doc.FileId))
                    return false;
                owners.Add(doc.FileId, doc);
            }
            else if (TeamForgeColliderContract.TypeNameForClassId(doc.ClassId) != null)
            {
                if (doc.Root != TeamForgeColliderContract.YamlRoot(
                        TeamForgeColliderContract.TypeNameForClassId(doc.ClassId)) ||
                    !NoPrefabReferences(doc) || colliders.Count >= MaximumColliders ||
                    colliders.ContainsKey(doc.FileId))
                    return false;
                colliders.Add(doc.FileId, doc);
            }
            return true;
        }

        private static bool NoPrefabReferences(Document doc)
        {
            return IsZeroReference(doc, "m_CorrespondingSourceObject") &&
                IsZeroReference(doc, "m_PrefabInstance") &&
                IsZeroReference(doc, "m_PrefabAsset");
        }

        private static bool IsZeroReference(Document doc, string property)
        {
            return doc.Fields.TryGetValue(property, out var value) &&
                value == "{fileID: 0}";
        }

        private static bool SameCollider(Document doc, Collider value)
        {
            if (doc.FileId != value.ComponentFileId ||
                TeamForgeColliderContract.TypeNameForClassId(doc.ClassId) != value.TypeName ||
                !TryRef(doc, "m_GameObject", out var ownerId) ||
                ownerId != value.OwnerFileId ||
                !doc.Fields.TryGetValue("m_IsTrigger", out var trigger) ||
                (trigger != "0" && trigger != "1") ||
                (trigger == "1") != value.IsTrigger ||
                !TryVector(doc, "m_Center", out var cx, out var cy, out var cz) ||
                cx != value.CenterX || cy != value.CenterY || cz != value.CenterZ)
                return false;
            if (value.TypeName == TeamForgeColliderContract.Box)
            {
                return TryVector(doc, "m_Size", out var sx, out var sy, out var sz) &&
                    sx == value.SizeX && sy == value.SizeY && sz == value.SizeZ;
            }
            if (!doc.Fields.TryGetValue("m_Radius", out var radiusText) ||
                !TryNumber(radiusText, out var radius) || radius != value.Radius)
                return false;
            if (value.TypeName == TeamForgeColliderContract.Sphere) return true;
            // Capsule: height and the 0/1/2 axis are the remaining saved values.
            return value.TypeName == TeamForgeColliderContract.Capsule &&
                doc.Fields.TryGetValue("m_Height", out var heightText) &&
                TryNumber(heightText, out var height) && height == value.Height &&
                doc.Fields.TryGetValue("m_Direction", out var directionText) &&
                (directionText == "0" || directionText == "1" || directionText == "2") &&
                directionText[0] - '0' == value.Direction;
        }

        private static bool TryRef(Document doc, string name, out ulong value)
        {
            value = 0;
            if (!doc.Fields.TryGetValue(name, out var text))
                return false;
            var match = ObjectReference.Match(text);
            return match.Success && TryLocalFileId(match.Groups[1].Value, out value);
        }

        private static bool TryVector(Document doc, string name,
            out float x, out float y, out float z)
        {
            x = y = z = 0f;
            if (!doc.Fields.TryGetValue(name, out var text))
                return false;
            var match = Vector.Match(text);
            return match.Success &&
                TryNumber(match.Groups[1].Value, out x) &&
                TryNumber(match.Groups[2].Value, out y) &&
                TryNumber(match.Groups[3].Value, out z);
        }

        private static bool TryNumber(string text, out float value)
        {
            return float.TryParse(text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) &&
                TeamForgeColliderProperty.InRange(value, false);
        }
    }
}
