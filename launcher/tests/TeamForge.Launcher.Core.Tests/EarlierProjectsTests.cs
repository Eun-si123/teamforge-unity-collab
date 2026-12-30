using TeamForge.Launcher.Core;

/// <summary>Versions of a Project that were received before stay on the disk, and the Launcher says how much they take.</summary>
internal static class EarlierProjectsTests
{
    public static Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "tf-earlier-" + Guid.NewGuid().ToString("N"));
        var active = Path.Combine(root, "active");
        try
        {
            string Make(string name, int bytes)
            {
                var assets = Path.Combine(active, name, "Assets", "Deep");
                Directory.CreateDirectory(assets);
                File.WriteAllBytes(Path.Combine(assets, "File.bin"), new byte[bytes]);
                return Path.Combine(active, name);
            }
            var current = Make("12-0123456789ab", 1000);
            Require(EarlierProjects.Look(current, default, 0) is null, "nothing to say about the only one");
            Make("2-aaaaaaaaaaaa", 30);
            Make("11-bbbbbbbbbbbb", 400);
            // A later one, and what is no version at all.
            Make("13-cccccccccccc", 5000);
            Make("9-mine", 70000);
            Make("3-aaaaaaaaaaaa.copy", 70000);
            File.WriteAllBytes(Path.Combine(active, "1-dddddddddddd"), new byte[9]);

            var found = EarlierProjects.Look(current + Path.DirectorySeparatorChar, default, 0);
            Require(found is { Count: 2, Bytes: 430, CurrentName: "12-0123456789ab" } && found.Folder == active, $"two of them: {found}");
            Require(EarlierProjects.Look(current, default) is null, "too little to be worth a word");
            Require(EarlierProjects.Look(Path.Combine(active, "9-mine"), default, 0) is null, "no version");
            Require(EarlierProjects.Look(Path.Combine(root, "gone", "2-aaaaaaaaaaaa"), default, 0) is null, "no folder");

            var large = found! with { Bytes = 13L << 29 };
            foreach (var korean in new[] { false, true })
            {
                LauncherLanguage.KoreanForTests = korean;
                Require(large.Text.Contains("6.5 GB") && large.Text.Contains("'12-0123456789ab'"), large.Text);
            }
        }
        finally
        {
            LauncherLanguage.KoreanForTests = null;
            Directory.Delete(root, true);
        }
        return Task.CompletedTask;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
