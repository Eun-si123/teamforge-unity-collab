using System;
using System.Collections;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Names that Unity takes and a shared row does not (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        [Category("Trial")] public IEnumerator RealServer_ASceneWithABlankOrVeryLongNameIsShared()
        {
            var longName = new string('n', 200);
            using (var live = new SavedSceneSession(() =>
            {
                new GameObject("Rock");
                new GameObject("Blank").name = string.Empty;
                new GameObject(longName);
            }, delayMilliseconds: 60))
            {
                GameObject Named(string name) => Array.Find(SceneManager.GetActiveScene().GetRootGameObjects(), root => root.name == name);
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-names");
                yield return Until(() => SharedRow(Named("Rock")) != null && teammate.Rows.Count == 3, "the Scene to be shared");
                var (rock, blank, lengthy) = (Named("Rock"), Named(string.Empty), Named(longName));
                var (rockId, blankId, longId) = (SharedRow(rock).ObjectId, SharedRow(blank).ObjectId, SharedRow(lengthy).ObjectId);
                teammate.SceneId = SharedRow(rock).SceneId;
                Assert.That(teammate.Rows[blankId].name, Is.EqualTo("(no name)"));
                Assert.That(teammate.Rows[longId].name, Is.EqualTo(new string('n', 128)));

                // Renamed here to one, and there from one.
                rock.name = " \n";
                yield return Until(() => teammate.Rows[rockId].name == "(no name)", "the new name to be shared");
                teammate.Rename(longId, "Short");
                yield return Until(() => lengthy.name == "Short", "the teammate's name");
                Assert.That(blank.name, Is.Empty, "Nobody changed it.");
                Assert.That(rock.name, Is.EqualTo(" \n"));

                // The file still has the names from before.
                yield return live.LeaveAndReopen();
                yield return live.Connect("ci-names");
                yield return Until(() => TeamForgeHierarchySyncService.SnapshotReady && Named("Short") != null, "the shared names again");
                Assert.That(Named(string.Empty), Is.Not.Null);
                Assert.That(Named("(no name)"), Is.Not.Null, "This one was called Rock in the file.");
                for (var end = EditorApplication.timeSinceStartup + 0.6; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.Rows[longId].name, Is.EqualTo("Short"));
                Assert.That(teammate.Refusals, Is.Empty);
            }
        }
    }
}
