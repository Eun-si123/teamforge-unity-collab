using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Change = EunSung.TeamForge.TeamForgeTeammateChanges.Change;
using Kind = EunSung.TeamForge.TeamForgeTeammateChanges.Kind;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeTeammateChangesTests
    {
        [SetUp]
        public void Empty() => TeamForgeTeammateChanges.Clear();

        [TearDown]
        public void EmptyAgain() => TeamForgeTeammateChanges.Clear();

        private static Change Values(string id, string before, string after, long at, string user = "minji", string path = "m_Intensity") => new Change
        {
            Kind = Kind.Values, UserId = user, By = user, At = at, SceneId = "scene", ObjectId = id, Name = id, Type = "UnityEngine.Light, UnityEngine.CoreModule", Count = 1,
            Before = new[] { new TeamForgeComponentValueDto { path = path, kind = "number", value = before } },
            After = new[] { new TeamForgeComponentValueDto { path = path, kind = "number", value = after } },
        };

        private static Change Of(Kind kind, string id, long at, string parent = "") => new Change
            { Kind = kind, UserId = "minji", By = "Minji", At = at, SceneId = "scene", ObjectId = id, Name = id.Split('#')[0], ParentId = parent, Objects = kind == Kind.Deleted ? 3 : 0 };

        private static IReadOnlyList<Change> Listed => TeamForgeTeammateChanges.Changes;

        [Test]
        public void ADragOfASliderIsOneChangeFromItsStartToItsEnd()
        {
            TeamForgeTeammateChanges.Add(Values("Lamp", "1", "2", 100));
            TeamForgeTeammateChanges.Add(Values("Lamp", "2", "3", 110));
            Assert.That(Listed.Count, Is.EqualTo(1));
            Assert.That((Listed[0].Before[0].value, Listed[0].After[0].value, Listed[0].At), Is.EqualTo(("1", "3", 110L)));
            Assert.That(TeamForgeTeammateChanges.Describe(Listed[0], true), Is.EqualTo("'Lamp'의 Light 값을 바꿨어요: Intensity 1 → 3"));
            Assert.That(TeamForgeTeammateChanges.Describe(Listed[0], false), Is.EqualTo("Changed Light of 'Lamp': Intensity 1 → 3"));
            // Back to where it was.
            TeamForgeTeammateChanges.Add(Values("Lamp", "3", "1", 120));
            Assert.That(Listed, Is.Empty);
        }

        [Test]
        public void WhatSomeoneElseDidInBetweenKeepsThemApart()
        {
            TeamForgeTeammateChanges.Add(Values("Lamp", "1", "2", 100));
            TeamForgeTeammateChanges.Add(Values("Lamp", "2", "5", 101, "juno"));
            TeamForgeTeammateChanges.Add(Values("Lamp", "5", "3", 102));
            Assert.That(Listed.Select(change => change.UserId), Is.EqualTo(new[] { "minji", "juno", "minji" }));
            // So does a while without a change.
            TeamForgeTeammateChanges.Add(Values("Lamp", "3", "4", 200));
            Assert.That(Listed.Count, Is.EqualTo(4));
        }

        [Test]
        public void WhatIsDoneToSeveralAtOnceIsOneLine()
        {
            for (var index = 0; index < 4; index++) TeamForgeTeammateChanges.Add(Of(Kind.Deleted, "Tree#" + index, 100));
            Assert.That(Listed.Select(change => change.Together).Distinct().Count(), Is.EqualTo(1));
            Assert.That(TeamForgeTeammateChanges.Describe(Listed, true), Is.EqualTo("'Tree' 외 3개를 지웠어요 (안에 있던 8개도 함께)"));
            Assert.That(TeamForgeTeammateChanges.Describe(Listed, false), Is.EqualTo("Deleted 'Tree' and 3 more, with 8 inside"));
            // The same value in two Lamps, and another one in a third.
            TeamForgeTeammateChanges.Add(Values("A", "1", "2", 101));
            TeamForgeTeammateChanges.Add(Values("B", "7", "2", 101));
            TeamForgeTeammateChanges.Add(Values("C", "1", "9", 101));
            Assert.That(Listed[5].Together, Is.EqualTo(Listed[4].Together).And.Not.EqualTo(Listed[0].Together));
            Assert.That(Listed[6].Together, Is.Not.EqualTo(Listed[5].Together));
            TeamForgeTeammateChanges.Add(Of(Kind.Deleted, "Later", 200));
            Assert.That(Listed[7].Together, Is.Not.EqualTo(Listed[0].Together));
        }

        [Test]
        public void WhatIsMadeAnewInItsPlaceIsNotListedAsDeleted()
        {
            TeamForgeTeammateChanges.Add(Of(Kind.Deleted, "Rock#1", 100, "room"));
            TeamForgeTeammateChanges.Add(Of(Kind.Made, "Rock#2", 101, "elsewhere"));
            Assert.That(Listed.Count, Is.EqualTo(2));
            TeamForgeTeammateChanges.Add(Of(Kind.Made, "Rock#3", 102, "room"));
            Assert.That(Listed.Select(change => change.ObjectId), Is.EqualTo(new[] { "Rock#2" }));
            // Made and deleted again.
            TeamForgeTeammateChanges.Add(Values("Rock#2", "1", "2", 103));
            TeamForgeTeammateChanges.Add(Of(Kind.Deleted, "Rock#2", 104, "elsewhere"));
            Assert.That(Listed, Is.Empty);
        }

        [Test]
        public void TheListAndTheCopiesInItHaveAnEnd()
        {
            GameObject Copy()
            {
                var copy = TeamForgeTeammateChanges.PutAway(new GameObject("Copy"));
                Assert.That(copy.scene.IsValid() && copy.scene != UnityEngine.SceneManagement.SceneManager.GetActiveScene(), Is.True);
                return copy;
            }
            var copies = new List<GameObject>();
            for (var index = 0; index < 3; index++)
            {
                var change = Of(Kind.Deleted, "Hall#" + index, 100 + index * 10);
                (change.Objects, change.Copy) = (1999, Copy());
                copies.Add(change.Copy);
                TeamForgeTeammateChanges.Add(change);
            }
            Assert.That(copies.Select(copy => copy != null), Is.EqualTo(new[] { false, true, true }));
            Assert.That(Listed.Select(TeamForgeTeammateChanges.CanTakeBack), Is.EqualTo(new[] { false, true, true }));
            for (var index = 0; index < TeamForgeTeammateChanges.MaximumChanges; index++) TeamForgeTeammateChanges.Add(Of(Kind.Made, "New#" + index, 1000));
            Assert.That(Listed.Count, Is.EqualTo(TeamForgeTeammateChanges.MaximumChanges));
            Assert.That(copies.TrueForAll(copy => copy == null), Is.True);
        }

        [Test]
        public void TheWindowShowsOneLineForEach()
        {
            for (var index = 0; index < 3; index++) TeamForgeTeammateChanges.Add(Of(Kind.Deleted, "Tree#" + index, TeamForgeTeammateChanges.Now));
            TeamForgeTeammateChanges.Add(Values("Lamp", "1", "2", TeamForgeTeammateChanges.Now));
            var window = EditorWindow.GetWindow<TeamForgeTeammateChangesWindow>();
            try
            {
                window.Show();
                if (window.rootVisualElement.Q<ListView>() == null)
                    typeof(TeamForgeTeammateChangesWindow).GetMethod("CreateGUI", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(window, null);
                var list = window.rootVisualElement.Q<ListView>();
                Assert.That(list.itemsSource.Count, Is.EqualTo(2));
                Assert.That(((List<Change>)list.itemsSource[0])[0].Name, Is.EqualTo("Lamp"), "The newest is first.");
                Assert.That(((List<Change>)list.itemsSource[1]).Select(change => change.ObjectId), Is.EqualTo(new[] { "Tree#0", "Tree#1", "Tree#2" }));
                // Nothing is known of them here, so neither button does anything.
                var row = list.makeItem();
                list.bindItem(row, 1);
                Assert.That(row.Query<Button>().ToList().TrueForAll(button => !button.enabledSelf), Is.True);
            }
            finally { window.Close(); }
        }
    }
}
