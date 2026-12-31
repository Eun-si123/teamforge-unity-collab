using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeProjectMarksTests
    {
        private const string Folder = "Assets/TeamForgeProjectMarks";

        [Test]
        [Category("Trial")] public void AFileThatTeammatesHaveOpenIsMarkedAndSoAreItsFolders()
        {
            var before = Selection.activeObject;
            AssetDatabase.CreateFolder("Assets", "TeamForgeProjectMarks");
            AssetDatabase.CreateFolder(Folder, "Rocks");
            try
            {
                var material = new Material(Shader.Find("Hidden/InternalErrorShader"));
                AssetDatabase.CreateAsset(material, Folder + "/Rocks/Grey.mat");
                var guid = AssetDatabase.AssetPathToGUID(Folder + "/Rocks/Grey.mat");

                Selection.activeObject = material;
                Assert.That(TeamForgeProjectMarks.OpenAsset(), Is.EqualTo(guid));
                Selection.activeObject = AssetDatabase.LoadMainAssetAtPath(Folder);
                Assert.That(TeamForgeProjectMarks.OpenAsset(), Is.Empty, "A folder is no file.");
                Selection.activeObject = null;
                Assert.That(TeamForgeProjectMarks.OpenAsset(), Is.Empty);

                PresenceRecord Member(string name, string asset) => new PresenceRecord { userId = name, displayName = name, color = "#FF0000", selectedAsset = asset };
                var marks = TeamForgeProjectMarks.Find(new List<PresenceRecord>
                {
                    Member("Yuna", guid), Member("Bora", guid), Member("Mina", null), Member("Sora", new string('a', 32)),
                });
                Assert.That(marks[guid].Names, Is.EqualTo("Bora, Yuna"));
                Assert.That(marks[guid].IsEdited, Is.True);
                var rocks = marks[AssetDatabase.AssetPathToGUID(Folder + "/Rocks")];
                Assert.That((rocks.Names, rocks.IsEdited), Is.EqualTo(("Bora, Yuna", false)));
                Assert.That(marks.ContainsKey(AssetDatabase.AssetPathToGUID(Folder)), Is.True);
                Assert.That(marks.Count, Is.EqualTo(4), "The file, its two folders and Assets.");
            }
            finally
            {
                Selection.activeObject = before;
                AssetDatabase.DeleteAsset(Folder);
            }
        }
    }
}
