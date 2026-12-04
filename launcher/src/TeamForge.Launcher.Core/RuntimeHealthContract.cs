using System.Text.Json;

namespace TeamForge.Launcher.Core;

public static class RuntimeHealthContract
{
    public static bool IsReady(JsonElement result, string productVersion) =>
        result.ValueKind == JsonValueKind.Object &&
        result.TryGetProperty("ready", out var ready) &&
        ready.ValueKind == JsonValueKind.True &&
        HasExactString(result, "bridge", "teamforge-guest-bridge-v1") &&
        HasExactString(result, "productVersion", productVersion) &&
        HasExactString(result, "backend", "project-peer") &&
        HasExactString(result, "runtimeStrategy", "bundled-verified-only");

    private static bool HasExactString(JsonElement value, string name, string expected) =>
        value.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String &&
        string.Equals(property.GetString(), expected, StringComparison.Ordinal);
}
