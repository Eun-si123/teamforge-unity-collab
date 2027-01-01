using System.Text.Json;
using TeamForge.Launcher.Core;

internal static class SavedProjectCopyResultTests
{
    internal static Task DecodeAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-copy-result-" + Guid.NewGuid().ToString("N"));
        var output = Path.Combine(root, "TeamForge-SavedCopy-test");
        var candidate = Path.Combine(output, "candidate");
        var settings = Path.Combine(candidate, "ProjectSettings");
        var reportFile = Path.Combine(output, "saved-copy.json");
        var source = Path.Combine(root, "other", "active", "2-aaaaaaaaaaaa");
        var hash = new string('b', 64);
        Directory.CreateDirectory(settings);
        Directory.CreateDirectory(Path.Combine(candidate, "Assets"));
        var wire = new Dictionary<string, object?> { ["state"] = "unvalidated_saved_copy", ["output"] = output,
            ["sourceRevision"] = 2, ["sourceDescriptorHash"] = hash, ["files"] = 12, ["bytes"] = 500,
            ["omittedImportedAssets"] = 1, ["requiresUnityReview"] = true };
        var report = new Dictionary<string, object?> { ["schemaVersion"] = 1, ["state"] = "unvalidated_saved_copy",
            ["sourceRevision"] = 2, ["sourceDescriptorHash"] = hash, ["sourceManifestHash"] = new string('a', 64),
            ["snapshotManifestHash"] = new string('c', 64), ["files"] = 12, ["bytes"] = 500, ["omittedImportedAssets"] = 1,
            ["savedUnityContentOnly"] = true, ["includesUnsavedChanges"] = false, ["requiresUnityReview"] = true };
        void Save() => File.WriteAllText(reportFile, JsonSerializer.Serialize(report));
        SavedProjectCopyResult Decode() => SavedProjectCopyResult.FromBridgeResult(JsonSerializer.SerializeToElement(wire), root, source);
        void Reject(Action test)
        {
            try { test(); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException) { return; }
            throw new Exception("An invalid saved copy was accepted.");
        }
        try
        {
            Save(); var decoded = Decode();
            if (decoded.GetCandidateFolder() != candidate || decoded.SourceRevision != 2 || decoded.Files != 12 || decoded.Bytes != 500 || decoded.OmittedImportedAssets != 1)
                throw new Exception("The exact detached saved copy did not survive decoding.");
            foreach (var (key, value) in new (string, object?)[] { ("state", "unvalidated_recovery_candidate"), ("output", root),
                ("output", Path.Combine(output, "TeamForge-SavedCopy-nested")), ("output", Path.Combine(root, "..", "TeamForge-SavedCopy-other")),
                ("output", Path.Combine(root, "TeamForge-SavedCopy-")), ("sourceRevision", 0), ("sourceDescriptorHash", "bad"),
                ("files", 0), ("bytes", -1), ("omittedImportedAssets", "1"), ("requiresUnityReview", false) })
            { var before = wire[key]; wire[key] = value; Reject(() => Decode()); wire[key] = before; }
            wire["unexpectedAuthority"] = true; Reject(() => Decode()); wire.Remove("unexpectedAuthority");
            foreach (var (key, value) in new (string, object?)[] { ("schemaVersion", 2), ("state", "complete"), ("sourceRevision", 3),
                ("sourceDescriptorHash", new string('c',64)), ("sourceManifestHash", new string('d',64)), ("snapshotManifestHash", "bad"),
                ("files", 11), ("bytes", 501), ("omittedImportedAssets", 2), ("savedUnityContentOnly", false), ("includesUnsavedChanges", true),
                ("requiresUnityReview", false) })
            { var before = report[key]; report[key] = value; Save(); Reject(() => Decode()); report[key] = before; }
            Save();
            foreach (var marker in new[] { "TeamForgeProject.json", "TEAMFORGEPROJECT.JSON.lock" })
            { var path = Path.Combine(settings, marker); File.WriteAllText(path, "{}"); Reject(() => decoded.GetCandidateFolder()); File.Delete(path); }
            File.WriteAllText(reportFile, new string('x', 65_537)); Reject(() => Decode());
            File.WriteAllText(reportFile, "invalid json"); Reject(() => Decode());
            File.Delete(reportFile); Reject(() => Decode()); Save();
            if (!OperatingSystem.IsWindows())
            {
                Directory.Move(settings, settings + "-original");
                Directory.CreateSymbolicLink(settings, settings + "-original"); Reject(() => Decode());
                Directory.Delete(settings); Directory.Move(settings + "-original", settings);
            }
            if (Decode().GetCandidateFolder() != candidate) throw new Exception("Valid copy was not restored.");
        }
        finally { Directory.Delete(root, true); }
        return Task.CompletedTask;
    }
}
