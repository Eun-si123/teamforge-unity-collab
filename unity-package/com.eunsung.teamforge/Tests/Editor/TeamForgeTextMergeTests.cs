using System.Text;
using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeTextMergeTests
    {
        private const string Before = "using UnityEngine;\n\nclass Player\n{\n    int speed = 1;\n\n    void Walk()\n    {\n        Move(speed);\n    }\n}\n";

        private static string Merge(string before, string mine, string theirs)
        {
            var merged = TeamForgeTextMerge.Merge(Encoding.UTF8.GetBytes(before), Encoding.UTF8.GetBytes(mine), Encoding.UTF8.GetBytes(theirs));
            return merged == null ? null : Encoding.UTF8.GetString(merged);
        }

        [Test]
        [Category("Trial")] public void WorkInDifferentPlacesIsPutTogether()
        {
            var mine = Before.Replace("speed = 1", "speed = 3 /* 빠르게 */");
            var theirs = Before.Replace("Move(speed);", "Move(speed);\n        Step();").Replace("using UnityEngine;", "using System;\nusing UnityEngine;");
            var both = theirs.Replace("speed = 1", "speed = 3 /* 빠르게 */");
            Assert.That(Merge(Before, mine, theirs), Is.EqualTo(both));
            Assert.That(Merge(Before, theirs, mine), Is.EqualTo(both));
            Assert.That(Merge(Before, Before, theirs), Is.EqualTo(theirs));
            Assert.That(Merge(Before, mine, Before), Is.EqualTo(mine));
            Assert.That(Merge(Before, mine, mine), Is.EqualTo(mine));
        }

        [Test]
        [Category("Trial")] public void ChangesOfTheSameLinesAreLeftToTheUser()
        {
            Assert.That(Merge(Before, Before.Replace("speed = 1", "speed = 2"), Before.Replace("speed = 1", "speed = 3")), Is.Null);
            Assert.That(Merge(Before, Before.Replace("    int speed = 1;\n", string.Empty), Before.Replace("speed = 1", "speed = 3")), Is.Null, "One deleted what the other changed.");
        }

        [Test]
        [Category("Trial")] public void WhatBothAddAtOnePlaceStaysUnlessItMayBeTheSameTwice()
        {
            string With(string usings, string method) => Before.Replace("using UnityEngine;\n", "using UnityEngine;\n" + usings)
                .Replace("    }\n}\n", "    }\n" + method + "}\n");
            string Method(string name, string line) => $"\n    void {name}()\n    {{\n        {line}\n    }}\n";
            Assert.That(Merge(Before, With("using System;\nusing System.IO;\n", Method("Jump", "Up(2);")), With("using System;\nusing System.Linq;\n", Method("Fall", "Down(3);"))),
                Is.EqualTo(With("using System;\nusing System.Linq;\nusing System.IO;\n", Method("Fall", "Down(3);") + Method("Jump", "Up(2);"))));
            Assert.That(Merge(Before, With(string.Empty, Method("Jump", "Up(2);")), With(string.Empty, Method("Jump", "Up(3);"))), Is.Null, "The same method twice would not compile.");
        }

        [Test]
        [Category("Trial")] public void LineEndsAndEncodingsStayAsTheyAre()
        {
            var mine = Before.Replace("speed = 1", "speed = 3");
            var theirs = "\uFEFF" + Before.Replace("Move(speed);", "Run(speed);").Replace("\n", "\r\n");
            Assert.That(Merge(Before, mine, theirs), Is.EqualTo(theirs.Replace("speed = 1", "speed = 3")));
            // Korean as older editors write it, which is no UTF-8.
            var letters = new byte[] { 0xB0, 0xA1, (byte)'\n', (byte)'a', (byte)'\n', (byte)'b', (byte)'\n', (byte)'c', (byte)'\n' };
            byte[] Changed(int at) { var file = (byte[])letters.Clone(); file[at] = (byte)'x'; return file; }
            var both = Changed(3);
            both[7] = (byte)'x';
            Assert.That(TeamForgeTextMerge.Merge(letters, Changed(3), Changed(7)), Is.EqualTo(both));
            Assert.That(TeamForgeTextMerge.Merge(letters, Changed(3), Encoding.UTF8.GetBytes("\uAC00\na\nb\nx\n")), Is.Null, "It would have two encodings.");
            Assert.That(TeamForgeTextMerge.Merge(letters, Changed(3), new byte[] { 0, 1, 2 }), Is.Null);
        }

        [Test]
        [Category("Trial")] public void OnlyTextWithLinesIsTaken()
        {
            foreach (var path in new[] { "Assets/A.cs", "Assets/a.TXT", "Assets/a.json", "Assets/a.shader", "Assets/a.uxml" }) Assert.That(TeamForgeTextMerge.Takes(path), Is.True, path);
            foreach (var path in new[] { "Assets/a.png", "Assets/a.bytes", "Assets/a.shadergraph", "Assets/a.asmdef", "Assets/a" }) Assert.That(TeamForgeTextMerge.Takes(path), Is.False, path);
        }
    }
}
