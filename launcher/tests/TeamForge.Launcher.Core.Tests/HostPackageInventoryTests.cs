using System.Security.Cryptography;
using System.Text.Json;
using TeamForge.Launcher.Core;

internal static class HostPackageInventoryTests
{
    internal static async Task PinnedPackageAsync()
    {
        var fixture = Path.Combine(Path.GetTempPath(), "tf-host-inventory-" + Guid.NewGuid().ToString("N"));
        var package = Path.Combine(fixture, "package");
        var inventory = Path.Combine(fixture, "inventory.json");
        Directory.CreateDirectory(Path.Combine(package, "Runtime~"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(package, "package.json"), "{\"name\":\"com.eunsung.teamforge\",\"version\":\"0.5.1\"}");
            await File.WriteAllTextAsync(Path.Combine(package, "Runtime~", "runtime-manifest.json"), "{}");
            var paths = new[] { "Runtime~/runtime-manifest.json", "package.json" };
            var entries = paths.Select(relative => {
                var file = Path.Combine(package, relative);
                var bytes = File.ReadAllBytes(file);
                return new { path = relative, size = bytes.Length, sha256 = Hash(bytes) };
            }).ToArray();
            var pinned = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, name = "com.eunsung.teamforge", version = "0.5.1", files = entries });
            await File.WriteAllBytesAsync(inventory, pinned);
            var hash = Hash(pinned);
            async Task<VerifiedHostPackage> Verify(string sha = "", int size = 0) =>
                await HostPackageInventory.VerifyAsync(package, inventory, sha == "" ? hash : sha, size == 0 ? pinned.Length : size, "0.5.1");
            if ((await Verify()).Files.Count != entries.Length) throw new InvalidOperationException("The pinned package did not verify.");
            await Reject(() => Verify(new string('a',64)));
            await Reject(() => Verify(size: pinned.Length - 1));
            var extra = Path.Combine(package, "extra.txt");
            await File.WriteAllTextAsync(extra, "unexpected");
            await Reject(() => Verify());
            File.Delete(extra);
            var runtime = Path.Combine(package, paths[0]);
            await File.WriteAllTextAsync(runtime, "[]");
            await Reject(() => Verify());
            await File.WriteAllTextAsync(runtime, "{}");
            var malicious = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, name = "com.eunsung.teamforge", version = "0.5.1",
                files = new[] { new { path = "../escape", size = 0, sha256 = Hash(Array.Empty<byte>()) } } });
            await File.WriteAllBytesAsync(inventory, malicious);
            await Reject(() => HostPackageInventory.VerifyAsync(package, inventory, Hash(malicious), malicious.Length, "0.5.1"));
            await File.WriteAllBytesAsync(inventory, pinned);
            if ((await Verify()).Files.Count != entries.Length) throw new InvalidOperationException("The intact package no longer verifies.");
        }
        finally { Directory.Delete(fixture, recursive: true); }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid Host package was not rejected.");
    }
}
