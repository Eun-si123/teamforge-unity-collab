using System;
using System.Collections.Generic;
using UnityEditor;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge
{
    // Settings of the Project that decide how what everyone edits works (#1143):
    // which Layers collide, gravity, and the areas and agents of the NavMesh.
    // They are shared like the values of an asset. As with the names of the
    // Layers, no Project has an asset with these references. ":2" is the
    // Environment of a Scene.
    internal static class TeamForgeProjectSettings
    {
        private static readonly Dictionary<string, string> Names = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "7eaf0e9e1a9e4a3e8d10000000001143:3", "PhysicsManager" },
            { "7eaf0e9e1a9e4a3e8d10000000001143:4", "Physics2DSettings" },
            { "7eaf0e9e1a9e4a3e8d10000000001143:5", "NavMeshProjectSettings" },
        };

        internal static IEnumerable<string> References => Names.Keys;

        internal static bool IsReference(string reference) => Names.ContainsKey(reference);

        // Null in a Project without that module.
        internal static Object Of(string reference) => Unsupported.GetSerializedAssetInterfaceSingleton(Names[reference]);
    }
}
