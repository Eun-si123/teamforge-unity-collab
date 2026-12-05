using System.IO;
using NUnit.Framework;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeBaselineProjectPathTests
    {
        [Test]
        public void ScenePathResolvesUnderTheOpenEditorProject()
        {
            var root = Directory.GetParent(Application.dataPath).FullName;
            Assert.That(TeamForgeBaselineFingerprint.ResolveProjectScenePath("Assets/Scenes/TeamForge 한글.unity"),
                Is.EqualTo(Path.Combine(root, "Assets", "Scenes", "TeamForge 한글.unity")));
        }
    }
}
