using System.IO;
using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeLinksTests
    {
        [Test]
        [Category("Trial")] public void AFolderThatASyncAppKeepsIsNoLink()
        {
            foreach (var kept in new[] { 0x9000001Au, 0x9000601Au, 0x9000F01Au }) Assert.That(TeamForgeLinks.IsCloudTag(kept), Is.True);
            // A junction, a symbolic link, a store app alias, nothing.
            foreach (var other in new[] { 0xA0000003u, 0xA000000Cu, 0x8000001Bu, 0u }) Assert.That(TeamForgeLinks.IsCloudTag(other), Is.False);

            var plain = new DirectoryInfo(Path.GetTempPath());
            Assert.That(TeamForgeLinks.IsLink(plain.FullName, FileAttributes.Directory), Is.False);
            Assert.That(TeamForgeLinks.IsLink(plain.FullName, FileAttributes.Directory | FileAttributes.ReparsePoint), Is.True,
                "a flag whose kind can't be told");
        }
    }
}
