using System;
using NUnit.Framework;
using UnityEditorInternal;

namespace EunSung.TeamForge.Tests
{
    // A Tag a teammate made in this Session and uses (#1143).
    public sealed partial class TeamForgeHierarchySceneLifecycleTests
    {
        [Test]
        public void ATeammatesNewTagIsAddedWithTheirEditAndSaidOnce()
        {
            using (var tag = new NewTag())
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            {
                TeamForgeDiagnostics.Clear();
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var row), Is.True);
                row = row.Clone();
                row.Tag = tag.Name;
                scenario.ReceiveTeammateChange("set_object_settings", scenario.FirstRootId, row);
                Assert.That(scenario.FirstRoot.tag, Is.EqualTo(tag.Name), TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var known) && known.Tag == tag.Name, Is.True);

                var id = "tf:" + Guid.NewGuid().ToString("N");
                scenario.ReceiveTeammateChange("create_object", id, new TeamForgeHierarchyState
                {
                    SceneId = scenario.FirstSceneId, ObjectId = id, Name = "Enemy", ParentObjectId = scenario.FirstRootId, SiblingIndex = 1,
                    Transform = new TeamForgeTransformState(), Tag = tag.Name,
                });
                Assert.That(scenario.FirstRoot.transform.Find("Enemy").CompareTag(tag.Name), Is.True);
                Assert.That(TeamForgeDiagnostics.Snapshot().Split(new[] { tag.Name }, StringSplitOptions.None), Has.Length.EqualTo(2), "one notice");
                scenario.Update();
                Assert.That(scenario.SentOperations, Is.Empty);
                foreach (var target in scenario.FirstRoot.GetComponentsInChildren<UnityEngine.Transform>()) target.tag = "Untagged";
            }
        }

        [Test]
        public void JoiningASessionWithANewTagAddsIt()
        {
            using (var tag = new NewTag())
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario())
            {
                Assert.That(scenario.Registry.TryGet(scenario.SecondSceneId, scenario.SecondRootId, out var row), Is.True);
                row.Tag = tag.Name;
                scenario.Registry.Upsert(row);
                scenario.ReceiveFirstSnapshot();
                Assert.That(scenario.SecondRoot.tag, Is.EqualTo(tag.Name));
                scenario.SecondRoot.tag = "Untagged";
            }
        }

        [TestCase("Enemy", true)]
        [TestCase("적 \ud83d\udc7e", true)]
        [TestCase(" Enemy", false)]
        [TestCase("", false)]
        [TestCase("En\u2028emy", false)]
        public void ATagHasANameTheCoordinatorTakes(string name, bool expected)
        {
            Assert.That(TeamForgeTagManager.IsName(name), Is.EqualTo(expected));
            // Half of a character, which an attribute cannot hold.
            Assert.That(TeamForgeTagManager.IsName("En\ud83demy"), Is.False);
            Assert.That(TeamForgeTagManager.IsName(new string('a', 128)) && !TeamForgeTagManager.IsName(new string('a', 129)), Is.True);
        }

        // Not in this Project, and taken out again.
        private sealed class NewTag : IDisposable
        {
            internal readonly string Name = "TeamForgeNewTag" + Guid.NewGuid().ToString("N");

            public void Dispose()
            {
                if (TeamForgeTagManager.HasTag(Name)) InternalEditorUtility.RemoveTag(Name);
            }
        }

        private sealed class FrozenTags : IDisposable
        {
            internal FrozenTags() => TeamForgeTagManager.FrozenForTests = true;
            public void Dispose() => TeamForgeTagManager.FrozenForTests = false;
        }
    }
}
