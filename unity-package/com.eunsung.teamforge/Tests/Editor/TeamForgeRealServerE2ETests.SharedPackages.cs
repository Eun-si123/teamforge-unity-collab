using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    public sealed partial class TeamForgeRealServerE2ETests
    {
        private static TeamForgeSharedPackages.Installed FromRegistry(string version, bool isDirect = true) =>
            new TeamForgeSharedPackages.Installed { Version = version, IsDirect = isDirect, IsShareable = true };

        // With a list in place of the manifest: nothing is installed in the Project of the tests.
        [UnityTest]
        public IEnumerator RealServer_APackageATeammateInstalledWaitsForTheUser()
        {
            var installed = new Dictionary<string, TeamForgeSharedPackages.Installed>
            {
                ["com.example.both"] = FromRegistry("1.0.0"),
                ["com.example.old"] = FromRegistry("1.0.0"),
                ["com.example.mine"] = new TeamForgeSharedPackages.Installed { Version = "file:../mine", IsDirect = true },
            };
            var asked = new List<string>();
            var (read, apply) = (TeamForgeSharedPackages.Read, TeamForgeSharedPackages.Apply);
            TeamForgeSharedPackages.Read = () => new Dictionary<string, TeamForgeSharedPackages.Installed>(installed);
            TeamForgeSharedPackages.Apply = (added, removed) => asked.Add(string.Join(" ", added) + " | " + string.Join(" ", removed));
            try
            {
                using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
                {
                    var teammate = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-packages");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");

                    // Mine: one that was there before is not news, and one that only another needs is not told of.
                    installed["com.example.new"] = FromRegistry("2.1.0");
                    installed["com.example.needed"] = FromRegistry("3.0.0", isDirect: false);
                    installed["com.example.git"] = new TeamForgeSharedPackages.Installed { Version = "https://example.com/a.git", IsDirect = true };
                    installed.Remove("com.example.old");
                    TeamForgeSharedPackages.NoteChanged();
                    yield return Until(() => teammate.Packages.Count == 2, "the teammate to hear of both");
                    Assert.That(teammate.Packages["com.example.new"], Is.EqualTo("2.1.0"));
                    Assert.That(teammate.Packages["com.example.old"], Is.Empty);
                    Assert.That(TeamForgeSharedPackages.Offers, Is.Empty, "It is so here already.");

                    // Theirs: nothing happens before the user says so.
                    teammate.ChangePackages(("com.example.both", "1.1.0"), ("com.example.camera", "3.1.2"), ("com.example.mine", "9.0.0"), ("com.unity.modules.example", "1.0.0"),
                        ("com.example.unknown", ""));
                    yield return Until(() => TeamForgeSharedPackages.Offers.Count == 3, "the list");
                    Assert.That(TeamForgeSharedPackages.Offers[0].Here, Is.EqualTo("1.0.0"));
                    Assert.That(TeamForgeSharedPackages.Offers[1].Here, Is.Null);
                    foreach (var offer in TeamForgeSharedPackages.Offers) Assert.That(offer.By, Is.Not.Empty);
                    Assert.That(asked, Is.Empty);
                    TeamForgeSharedPackages.KeepHere(new[] { TeamForgeSharedPackages.Offers[0] });
                    Assert.That(TeamForgeSharedPackages.Offers.Count, Is.EqualTo(2));

                    // Exactly those on the list, and Unity then reloads the scripts.
                    TeamForgeSharedPackages.Take(TeamForgeSharedPackages.Offers);
                    Assert.That(asked, Is.EqualTo(new[] { "com.example.camera@3.1.2 com.unity.modules.example | " }));
                    installed["com.example.camera"] = FromRegistry("3.1.2");
                    installed["com.unity.modules.example"] = new TeamForgeSharedPackages.Installed { Version = "1.0.0", IsDirect = true, IsShareable = true, IsBuiltIn = true };
                    var kept = JsonUtility.FromJson<TeamForgeSharedPackages.Kept>(JsonUtility.ToJson(TeamForgeSharedPackages.Keep()));
                    yield return live.Drop();
                    TeamForgeSharedPackages.Clear();
                    TeamForgeSharedPackages.Restore(kept);
                    yield return live.Connect("ci-packages");
                    yield return Until(() => TeamForgeAssetEditService.IsReady, "the Session again");
                    for (var end = EditorApplication.timeSinceStartup + 2.0; EditorApplication.timeSinceStartup < end;) yield return null;
                    Assert.That(TeamForgeSharedPackages.Offers, Is.Empty, "Taken, or kept as it is here.");
                    Assert.That(teammate.Packages["com.example.both"], Is.EqualTo("1.1.0"), "Keeping an older one changes nothing for the others.");

                    // A newer version is asked about again.
                    teammate.ChangePackages(("com.example.both", "1.2.0"));
                    yield return Until(() => TeamForgeSharedPackages.Offers.Count == 1, "the newer version");
                    Assert.That(teammate.Refusals, Is.Empty);
                }
            }
            finally
            {
                (TeamForgeSharedPackages.Read, TeamForgeSharedPackages.Apply) = (read, apply);
                TeamForgeSharedPackages.NoteChanged();
            }
        }

        [UnityTest]
        public IEnumerator RealServer_ATeammatesDirectDependencyIsOfferedEvenWhenIndirectlyInstalledHere()
        {
            const string indirect = "com.example.indirect";
            const string direct = "com.example.direct";
            const string version = "1.0.0";
            var installed = new Dictionary<string, TeamForgeSharedPackages.Installed>
            {
                [indirect] = FromRegistry(version, isDirect: false),
                [direct] = FromRegistry(version),
            };
            var asked = new List<string>();
            var (read, apply) = (TeamForgeSharedPackages.Read, TeamForgeSharedPackages.Apply);
            TeamForgeSharedPackages.Read = () => new Dictionary<string, TeamForgeSharedPackages.Installed>(installed);
            TeamForgeSharedPackages.Apply = (added, removed) => asked.Add(string.Join(" ", added) + " | " + string.Join(" ", removed));
            try
            {
                using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
                {
                    var teammate = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-package-direct-dependency");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                    Assert.That(teammate.Packages, Is.Empty, "Existing and indirect dependencies are not announcements.");
                    teammate.ChangePackages((indirect, version), (direct, version));
                    yield return Until(() => TeamForgeSharedPackages.Offers.Count == 1, "the explicit dependency the Project has only indirectly");
                    var offer = TeamForgeSharedPackages.Offers[0];
                    Assert.That(offer.Name, Is.EqualTo(indirect), "The already-direct dependency needs no action.");
                    Assert.That(offer.Here, Is.EqualTo(version));
                    Assert.That(offer.HereIsIndirect, Is.True);
                    Assert.That(TeamForgeSharedPackages.Describe(offer, false), Does.Contain("another package's dependency"));
                    Assert.That(asked, Is.Empty, "An explicit dependency still needs the user's approval.");
                    TeamForgeSharedPackages.Take(new[] { offer });
                    Assert.That(asked, Is.EqualTo(new[] { indirect + "@" + version + " | " }));
                    installed[indirect] = FromRegistry(version);
                    TeamForgeSharedPackages.NoteChanged();
                    yield return Until(() => TeamForgeSharedPackages.Offers.Count == 0, "the accepted dependency to be direct here");
                    Assert.That(teammate.Packages[indirect], Is.EqualTo(version));
                    Assert.That(teammate.Refusals, Is.Empty);
                }
            }
            finally
            {
                (TeamForgeSharedPackages.Read, TeamForgeSharedPackages.Apply) = (read, apply);
                TeamForgeSharedPackages.NoteChanged();
            }
        }

        [UnityTest]
        public IEnumerator RealServer_PackageConsentIsRefreshedWhenTheProjectOrOfferChanges()
        {
            const string owned = "com.example.owned";
            const string other = "com.example.other";
            var installed = new Dictionary<string, TeamForgeSharedPackages.Installed>
                { [owned] = FromRegistry("1.0.0") };
            var asked = new List<string>();
            var (read, apply) = (TeamForgeSharedPackages.Read, TeamForgeSharedPackages.Apply);
            TeamForgeSharedPackages.Read = () => new Dictionary<string, TeamForgeSharedPackages.Installed>(installed);
            TeamForgeSharedPackages.Apply = (added, removed) => asked.Add(string.Join(" ", added) + " | " + string.Join(" ", removed));
            try
            {
                using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
                {
                    var teammate = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-package-fresh-consent");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                    teammate.ChangePackages((owned, "2.0.0"), (other, "2.0.0"));
                    yield return Until(() => TeamForgeSharedPackages.Offers.Count == 2, "both offers");
                    var shown = new List<TeamForgeSharedPackages.Offer>(TeamForgeSharedPackages.Offers);
                    // The Package Manager changed the source before its notification refreshed the window.
                    installed[owned] = new TeamForgeSharedPackages.Installed { Version = "file:../owned", IsDirect = true };
                    TeamForgeSharedPackages.Take(shown);
                    Assert.That(asked, Is.Empty, "The stale batch must not replace the local package or apply only part of the choice.");
                    yield return Until(() => TeamForgeSharedPackages.Offers.Count == 1 && TeamForgeSharedPackages.Offers[0].Name == other, "the current offer");
                    var previous = TeamForgeSharedPackages.Offers[0];
                    teammate.ChangePackages((other, "3.0.0"));
                    yield return Until(() => TeamForgeSharedPackages.Offers.Count == 1 && TeamForgeSharedPackages.Offers[0].Version == "3.0.0", "the newer offer");
                    TeamForgeSharedPackages.Take(new[] { previous });
                    Assert.That(asked, Is.Empty, "A new version cannot be applied under an old confirmation.");
                    TeamForgeSharedPackages.Take(TeamForgeSharedPackages.Offers);
                    Assert.That(asked, Is.EqualTo(new[] { other + "@3.0.0 | " }));
                    Assert.That(installed[owned].Version, Is.EqualTo("file:../owned"));
                    installed[other] = FromRegistry("3.0.0");
                    TeamForgeSharedPackages.NoteChanged();
                    yield return Until(() => TeamForgeSharedPackages.Offers.Count == 0, "the accepted current offer");
                    Assert.That(teammate.Refusals, Is.Empty);
                }
            }
            finally
            {
                (TeamForgeSharedPackages.Read, TeamForgeSharedPackages.Apply) = (read, apply);
                TeamForgeSharedPackages.NoteChanged();
            }
        }

        [UnityTest]
        public IEnumerator RealServer_AQueuedRegistryPackageSwitchToLocalDoesNotAskOthersToRemoveIt()
        {
            const string package = "com.example.changed";
            const string sentinel = "com.example.another";
            var installed = new Dictionary<string, TeamForgeSharedPackages.Installed>
                { [package] = FromRegistry("1.0.0") };
            var (read, apply) = (TeamForgeSharedPackages.Read, TeamForgeSharedPackages.Apply);
            TeamForgeSharedPackages.Read = () => new Dictionary<string, TeamForgeSharedPackages.Installed>(installed);
            TeamForgeSharedPackages.Apply = (_, _) => Assert.Fail("nothing should install during this test");
            try
            {
                using (var live = new SavedSceneSession(() => new GameObject("Ground"), delayMilliseconds: 60))
                {
                    var teammate = live.Teammate;
                    yield return live.JoinTeammate();
                    yield return live.Connect("ci-package-source-change");
                    yield return Until(() => TeamForgeAssetEditService.IsReady && SharedRow(GameObject.Find("Ground")) != null, "the Session");
                    teammate.ChangePackages((package, "1.0.0"));
                    yield return Until(() => teammate.Packages.TryGetValue(package, out var version) && version == "1.0.0", "previous shared version");

                    // Model a previously queued registry edit preserved through compilation.
                    var kept = TeamForgeSharedPackages.Keep();
                    Assert.That(kept.isKnown, Is.True);
                    kept.toSend.Add(package);
                    var index = kept.known.IndexOf(package);
                    Assert.That(index, Is.GreaterThanOrEqualTo(0));
                    kept.versions[index] = "2.0.0";
                    TeamForgeSharedPackages.Restore(kept);
                    installed[package] = new TeamForgeSharedPackages.Installed { Version = "file:../mine", IsDirect = true };
                    installed[sentinel] = FromRegistry("3.0.0");
                    TeamForgeSharedPackages.NoteChanged();
                    yield return Until(() => teammate.Packages.TryGetValue(sentinel, out var version) && version == "3.0.0", "unrelated registry package delivered");
                    Assert.That(teammate.Packages[package], Is.EqualTo("1.0.0"), "a private dependency is not a removal");
                    Assert.That(teammate.Refusals, Is.Empty);
                }
            }
            finally
            {
                (TeamForgeSharedPackages.Read, TeamForgeSharedPackages.Apply) = (read, apply);
                TeamForgeSharedPackages.NoteChanged();
            }
        }

        // The Coordinator checks the same.
        [TestCase("com.unity.cinemachine", "3.1.2", ExpectedResult = true)]
        [TestCase("com.unity.timeline", "", ExpectedResult = true)]
        [TestCase("com.a_b.c-d", "1.0.0-pre.1", ExpectedResult = true)]
        [TestCase("com.eunsung.teamforge", "9.0.0", ExpectedResult = false)]
        [TestCase("cinemachine", "1.0.0", ExpectedResult = false)]
        [TestCase("com.unity.x@1.0.0", "1.0.0", ExpectedResult = false)]
        [TestCase("com.unity.x", "latest", ExpectedResult = false)]
        [TestCase("com.unity.x", "file:../a", ExpectedResult = false)]
        [TestCase("com.unity.x", "https://example.com/a.git", ExpectedResult = false)]
        [TestCase("com.unity.x\n", "1.0.0", ExpectedResult = false)]
        [TestCase("com.unity.x", null, ExpectedResult = false)]
        public bool APackageIsANameAndARegistryVersion(string name, string version) =>
            TeamForgeSharedPackages.IsValid(new TeamForgeAssetPackageDto { name = name, version = version });

        [Test]
        public void ThePackagesOfThisProjectCanBeRead()
        {
            var installed = TeamForgeSharedPackages.Read();
            Assert.That(installed.ContainsKey("com.eunsung.teamforge"), Is.False);
            Assert.That(installed.ContainsKey("com.unity.test-framework"), Is.True);
            Assert.That(installed["com.unity.test-framework"].Version, Is.Not.Empty);
        }

        [Test]
        public void WhatTeammatesDidWithPackagesIsSaidPlainly()
        {
            var added = new TeamForgeSharedPackages.Offer { Name = "com.a.x", Version = "2.0.0", By = "Mina" };
            var changed = new TeamForgeSharedPackages.Offer { Name = "com.a.y", Version = "2.0.0", Here = "1.0.0", By = "Mina" };
            var removed = new TeamForgeSharedPackages.Offer { Name = "com.a.z", Version = string.Empty, Here = "1.0.0", By = "Jun" };
            Assert.That(TeamForgeSharedPackages.Describe(added, true), Is.EqualTo("com.a.x · 2.0.0 · Mina"));
            Assert.That(TeamForgeSharedPackages.Describe(changed, true), Is.EqualTo("com.a.y · 2.0.0, 지금은 1.0.0 · Mina"));
            Assert.That(TeamForgeSharedPackages.Describe(removed, true), Is.EqualTo("com.a.z · 제거함 · Jun"));
            Assert.That(TeamForgeSharedPackages.Summary(new[] { added, removed }, true), Does.StartWith("Mina, Jun: Unity 패키지 2개"));
        }
    }
}
