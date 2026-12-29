using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeYamlMergeTests
    {
        // A Prefab as Unity writes it: a root with two children, one of which has a Component.
        private const string Before = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &10
GameObject:
  serializedVersion: 6
  m_Component:
  - component: {fileID: 11}
  m_Layer: 0
  m_Name: House
--- !u!4 &11
Transform:
  m_GameObject: {fileID: 10}
  m_LocalPosition: {x: 0, y: 0, z: 0}
  m_Children:
  - {fileID: 21}
  - {fileID: 31}
  m_Father: {fileID: 0}
--- !u!1 &20
GameObject:
  serializedVersion: 6
  m_Component:
  - component: {fileID: 21}
  - component: {fileID: 22}
  m_Layer: 0
  m_Name: Door
--- !u!4 &21
Transform:
  m_GameObject: {fileID: 20}
  m_LocalPosition: {x: 0, y: 0, z: 0}
  m_Children: []
  m_Father: {fileID: 11}
--- !u!65 &22
BoxCollider:
  m_GameObject: {fileID: 20}
  m_IsTrigger: 0
  m_Size: {x: 1, y: 1, z: 1}
  m_LayerOverridePriority: 0
  m_IncludeLayers:
    serializedVersion: 2
    m_Bits: 0
--- !u!1 &30
GameObject:
  serializedVersion: 6
  m_Component:
  - component: {fileID: 31}
  m_Layer: 0
  m_Name: Window
--- !u!4 &31
Transform:
  m_GameObject: {fileID: 30}
  m_LocalPosition: {x: 0, y: 0, z: 0}
  m_Children: []
  m_Father: {fileID: 11}
";

        private static string Text(string text) => text.Replace("\r\n", "\n");

        // A new object below the root, as Unity writes it.
        private static string WithChild(string text, int id, string name) =>
            text.Replace("  - {fileID: 31}\n", $"  - {{fileID: 31}}\n  - {{fileID: {id + 1}}}\n") +
            $"--- !u!1 &{id}\nGameObject:\n  serializedVersion: 6\n  m_Component:\n  - component: {{fileID: {id + 1}}}\n  m_Layer: 0\n  m_Name: {name}\n" +
            $"--- !u!4 &{id + 1}\nTransform:\n  m_GameObject: {{fileID: {id}}}\n  m_LocalPosition: {{x: 0, y: 0, z: 0}}\n  m_Children: []\n  m_Father: {{fileID: 11}}\n";

        private static string WithoutWindow(string text) => text.Substring(0, text.IndexOf("--- !u!1 &30\n", System.StringComparison.Ordinal)).Replace("  - {fileID: 31}\n", string.Empty);

        [Test]
        public void ObjectsAndValuesOfBothAreInTheFile()
        {
            var before = Text(Before);
            var mine = WithChild(before.Replace("m_Name: Door", "m_Name: Gate").Replace("m_IsTrigger: 0", "m_IsTrigger: 1"), 40, "Chimney");
            var theirs = WithChild(before.Replace("m_Size: {x: 1, y: 1, z: 1}", "m_Size: {x: 2, y: 1, z: 1}").Replace("m_Bits: 0", "m_Bits: 8"), 50, "Garden");
            var merged = TeamForgeYamlMerge.Merge(before, mine, theirs);
            Assert.That(merged.HasOverlap, Is.False);
            foreach (var part in new[] { "m_Name: Gate", "m_IsTrigger: 1", "m_Size: {x: 2, y: 1, z: 1}", "m_Bits: 8", "m_Name: Chimney", "m_Name: Garden",
                "  m_Children:\n  - {fileID: 21}\n  - {fileID: 31}\n  - {fileID: 41}\n  - {fileID: 51}\n  m_Father: {fileID: 0}\n" }) Assert.That(merged.Text, Does.Contain(part));
            Assert.That(merged.Text, Does.StartWith("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &10\n"));
        }

        [Test]
        public void ATilemapThatBothPaintedIsNotPutTogether()
        {
            // A cell says which tile of the list it has, and both made that list longer.
            string Painted(string cell, string tile) => Text(Before).Replace("  - component: {fileID: 22}\n", "  - component: {fileID: 22}\n  - component: {fileID: 40}\n") +
                "--- !u!1839735485 &40\nTilemap:\n  m_GameObject: {fileID: 20}\n  m_Tiles:\n" +
                "  - first: {x: 0, y: 0, z: 0}\n    second:\n      m_TileIndex: 0\n" + cell +
                "  m_TileAssetArray:\n  - m_RefCount: 1\n    m_Data: {fileID: 1, guid: aa, type: 2}\n" + tile;
            string Cell(int x) => $"  - first: {{x: {x}, y: 0, z: 0}}\n    second:\n      m_TileIndex: 1\n";
            string Tile(string guid) => $"  - m_RefCount: 1\n    m_Data: {{fileID: 1, guid: {guid}, type: 2}}\n";
            var (before, mine) = (Painted(string.Empty, string.Empty), Painted(Cell(1), Tile("bb")));
            Assert.That(TeamForgeYamlMerge.Merge(before, mine, Painted(Cell(2), Tile("cc"))), Is.Null);
            Assert.That(TeamForgeYamlMerge.Merge(before, mine, before.Replace("m_Name: Window", "m_Name: Skylight"))?.Text, Does.Contain("guid: bb").And.Contain("Skylight"));
        }

        [Test]
        public void TheSameValueStaysAsItWasSharedFirst()
        {
            var before = Text(Before);
            var merged = TeamForgeYamlMerge.Merge(before, before.Replace("m_Name: Door", "m_Name: Gate").Replace("m_IsTrigger: 0", "m_IsTrigger: 1"), before.Replace("m_Name: Door", "m_Name: Portal"));
            Assert.That(merged.HasOverlap, Is.True, "So mine is kept as a copy too.");
            Assert.That(merged.Text, Does.Contain("m_Name: Portal").And.Contain("m_IsTrigger: 1").And.Not.Contain("m_Name: Gate"));
        }

        [Test]
        public void WhatOneDeletedIsGone()
        {
            var before = Text(Before);
            var merged = TeamForgeYamlMerge.Merge(before, WithoutWindow(before), before.Replace("m_Name: Door", "m_Name: Portal"));
            Assert.That(merged.HasOverlap, Is.False);
            Assert.That(merged.Text, Does.Contain("m_Name: Portal").And.Not.Contain("Window").And.Not.Contain("{fileID: 31}"));
        }

        [Test]
        public void HalfOfAChangeIsNeverTaken()
        {
            var before = Text(Before);
            // One deletes what the other changes, or puts something below.
            Assert.That(TeamForgeYamlMerge.Merge(before, WithoutWindow(before), before.Replace("m_Name: Window", "m_Name: Pane")), Is.Null);
            // Each below the other.
            const string Top = "  m_Children:\n  - {fileID: 21}\n  - {fileID: 31}\n";
            string Below(string child, string parent) => before.Replace(Top, $"  m_Children:\n  - {{fileID: {parent}}}\n")
                .Replace($"--- !u!4 &{child}\nTransform:\n  m_GameObject: {{fileID: {int.Parse(child) - 1}}}\n  m_LocalPosition: {{x: 0, y: 0, z: 0}}\n  m_Children: []\n  m_Father: {{fileID: 11}}",
                    $"--- !u!4 &{child}\nTransform:\n  m_GameObject: {{fileID: {int.Parse(child) - 1}}}\n  m_LocalPosition: {{x: 0, y: 0, z: 0}}\n  m_Children: []\n  m_Father: {{fileID: {parent}}}")
                .Replace($"--- !u!4 &{parent}\nTransform:\n  m_GameObject: {{fileID: {int.Parse(parent) - 1}}}\n  m_LocalPosition: {{x: 0, y: 0, z: 0}}\n  m_Children: []",
                    $"--- !u!4 &{parent}\nTransform:\n  m_GameObject: {{fileID: {int.Parse(parent) - 1}}}\n  m_LocalPosition: {{x: 0, y: 0, z: 0}}\n  m_Children:\n  - {{fileID: {child}}}");
            Assert.That(TeamForgeYamlMerge.Merge(before, Below("21", "31"), before).Text, Is.EqualTo(Below("21", "31")));
            Assert.That(TeamForgeYamlMerge.Merge(before, Below("21", "31"), Below("31", "21")), Is.Null);
            // Both gave the window a Rigidbody.
            string WithBody(int id) => before.Replace("  - component: {fileID: 31}\n", $"  - component: {{fileID: 31}}\n  - component: {{fileID: {id}}}\n") +
                $"--- !u!54 &{id}\nRigidbody:\n  m_GameObject: {{fileID: 30}}\n  m_Mass: 1\n";
            Assert.That(TeamForgeYamlMerge.Merge(before, WithBody(60), WithBody(70)), Is.Null);
        }

        // Overrides of a Prefab instance, and states of an Animator Controller.
        [TestCase("    - target: {fileID: 5, guid: 0123456789abcdef0123456789abcdef,\n        type: 3}\n      propertyPath: m_Name\n      value: One\n      objectReference: {fileID: 0}\n",
            "    - target: {fileID: 5, guid: 0123456789abcdef0123456789abcdef,\n        type: 3}\n      propertyPath: m_IsActive\n      value: 0\n      objectReference: {fileID: 0}\n",
            "    - target: {fileID: 7, guid: 0123456789abcdef0123456789abcdef,\n        type: 3}\n      propertyPath: m_IsActive\n      value: 0\n      objectReference: {fileID: 0}\n")]
        [TestCase("    - m_Name: Speed\n      m_Type: 1\n      m_Controller: {fileID: 9100000}\n",
            "    - m_Name: Jump\n      m_Type: 9\n      m_Controller: {fileID: 9100000}\n", "    - m_Name: Grounded\n      m_Type: 4\n      m_Controller: {fileID: 9100000}\n")]
        public void EntriesThatBothAddedToAListAreAllThere(string first, string mine, string theirs)
        {
            string With(string entries) => "%YAML 1.1\n--- !u!1001 &1\nPrefabInstance:\n  m_Modification:\n    m_TransformParent: {fileID: 0}\n    m_List:\n" + entries + "    m_Other: []\n  m_Last: 0\n";
            var merged = TeamForgeYamlMerge.Merge(With(first), With(first + mine), With(first + theirs));
            Assert.That(merged.Text, Is.EqualTo(With(first + mine + theirs)));
            Assert.That(merged.HasOverlap, Is.False);
            merged = TeamForgeYamlMerge.Merge(With(first), With(mine), With(first + theirs));
            Assert.That(merged.Text, Is.EqualTo(With(mine + theirs)));
        }

        // By its place alone, what the teammate changed would go to another entry.
        [TestCase("2 0 1 0 3 0", "1 7 2 0 3 0")]
        [TestCase("2 0 3 0 4 0", "1 0 2 0 3 7")]
        [TestCase("1 0 2 0 3 7", "2 0 3 0 4 0")]
        public void EntriesThatChangedPlacesAreNotMixed(string mine, string theirs)
        {
            string With(string entries)
            {
                var values = entries.Split(' ');
                var text = "%YAML 1.1\n--- !u!114 &1\nMonoBehaviour:\n  m_Name: A\n  waves:\n";
                for (var index = 0; index < values.Length; index += 2) text += $"  - enemy: {values[index]}\n    boss: {values[index + 1]}\n";
                return text + "  speed: 1\n";
            }
            var merged = TeamForgeYamlMerge.Merge(With("1 0 2 0 3 0"), With(mine).Replace("speed: 1", "speed: 5"), With(theirs));
            Assert.That(merged.HasOverlap, Is.True);
            Assert.That(merged.Text, Is.EqualTo(With(theirs).Replace("speed: 1", "speed: 5")));
            // Each another one, where it was.
            merged = TeamForgeYamlMerge.Merge(With("1 0 2 0 3 0"), With("1 5 2 0 3 0"), With("1 0 2 0 3 7"));
            Assert.That(merged.HasOverlap, Is.False);
            Assert.That(merged.Text, Is.EqualTo(With("1 5 2 0 3 7")));
        }

        // Only the place in the list says which one it is.
        [Test]
        public void KeysOfACurveThatBothAddedAreNotMixed()
        {
            string With(params int[] times) => "%YAML 1.1\n--- !u!114 &1\nMonoBehaviour:\n  m_Name: A\n  curve:\n    m_Curve:\n" +
                string.Concat(System.Array.ConvertAll(times, time => $"    - time: {time}\n      value: 1\n")) + "    m_PreInfinity: 2\n  speed: 1\n";
            var merged = TeamForgeYamlMerge.Merge(With(0, 9), With(0, 3, 9).Replace("speed: 1", "speed: 5"), With(0, 6, 9));
            Assert.That(merged.HasOverlap, Is.True);
            Assert.That(merged.Text, Is.EqualTo(With(0, 6, 9).Replace("speed: 1", "speed: 5")));
        }
    }
}
