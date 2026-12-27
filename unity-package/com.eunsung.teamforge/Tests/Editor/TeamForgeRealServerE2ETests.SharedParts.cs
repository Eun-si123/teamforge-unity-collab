using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace EunSung.TeamForge.Tests
{
    // Objects inside a file that everyone has, such as the overrides of a Volume Profile (#1143).
    public sealed partial class TeamForgeRealServerE2ETests
    {
        [UnityTest]
        public IEnumerator RealServer_WhatIsAddedInsideAnAssetIsAddedForEveryone()
        {
            TeamForgeAssetEditProbe profile = null, bloom = null;
            using (var live = new SavedSceneSession(() =>
            {
                profile = NewAsset(ScriptableObject.CreateInstance<TeamForgeAssetEditProbe>(), "Profile.asset");
                bloom = AddPart(profile, "Bloom");
                AssetDatabase.SaveAssets();
                new GameObject("Rock");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-shared-parts");
                yield return Until(() => TeamForgeAssetEditService.IsReady, "the assets of the Session");
                // The files of the Project are read little by little.
                for (var end = EditorApplication.timeSinceStartup + 1.0; EditorApplication.timeSinceStartup < end;) yield return null;
                var path = AssetDatabase.GetAssetPath(profile);
                var guid = AssetDatabase.AssetPathToGUID(path);
                var profileId = TeamForgeAssetReference.Of(profile);
                var bloomId = TeamForgeAssetReference.Of(bloom);
                var typeName = TeamForgeComponentProperties.TypeNameOf(typeof(TeamForgeAssetEditProbe));

                // As the Inspector of a Volume Profile does: the part, the list, and then it saves.
                yield return Select(profile);
                var fog = AddPart(profile, "Fog", part => part.speed = 7f);
                AssetDatabase.SaveAssets();
                var fogId = TeamForgeAssetReference.Of(fog);
                yield return Until(() => teammate.AssetValue(fogId, TeamForgeSharedParts.Made) == typeName, "the new part to be shared");
                yield return Until(() => teammate.AssetValue(profileId, "parts.Array.data[1]") == "asset:" + fogId, "the list with it to be shared");
                Assert.That(teammate.AssetValue(fogId, "speed"), Is.EqualTo("7"));
                Assert.That(teammate.AssetValue(fogId, "m_Name"), Is.EqualTo("Fog"));
                Assert.That(teammate.Assets.ContainsKey(bloomId), Is.False, "Everyone had this one.");

                // A teammate adds one, while something here is not saved yet.
                Edit(bloom, "speed", property => property.floatValue = 3f);
                var grainId = guid + ":-1234567890123";
                teammate.EditAsset(grainId, typeof(TeamForgeAssetEditProbe), (TeamForgeSharedParts.Made, Text, typeName), ("m_Name", Text, "Grain"),
                    ("m_ObjectHideFlags", Integer, "3"), ("speed", Number, "4.5"), ("title", Text, "theirs"));
                teammate.EditAsset(profileId, typeof(TeamForgeAssetEditProbe), ("parts.Array.size", Integer, "3"),
                    ("parts.Array.data[2]", TeamForgeComponentEdits.Reference, "asset:" + grainId));
                yield return Until(() => profile.parts.Count == 3 && profile.parts[2] != null, "the teammate's part");
                var grain = (TeamForgeAssetEditProbe)profile.parts[2];
                Assert.That(TeamForgeAssetReference.Of(grain), Is.EqualTo(grainId));
                Assert.That((grain.name, grain.speed, grain.title, grain.hideFlags), Is.EqualTo(("Grain", 4.5f, "theirs", HideFlags.HideInHierarchy | HideFlags.HideInInspector)));
                Assert.That(grain.curve, Is.Not.Null, "What was not sent is as in any new one.");
                Assert.That(profile.parts[0] == bloom && profile.parts[1] == fog, Is.True, "The others are still the same objects.");
                Assert.That(bloom.speed, Is.EqualTo(3f));
                yield return Until(() => teammate.AssetValue(bloomId, "speed") == "3" && teammate.IsAnswered, "my change of another part");

                // Both go on with it.
                yield return Select(profile);
                Edit(grain, "speed", property => property.floatValue = 6f);
                yield return Until(() => teammate.AssetValue(grainId, "speed") == "6", "my change of the teammate's part");
                teammate.EditAsset(fogId, typeof(TeamForgeAssetEditProbe), ("title", Text, "thick"));
                yield return Until(() => fog.title == "thick", "the teammate's change of my part");

                // Saving sends nothing back.
                AssetDatabase.SaveAssets();
                yield return UntilAssetsAgree(teammate, profileId, profile);
                Assert.That(teammate.AssetValue(grainId, "title"), Is.EqualTo("theirs"));
                Assert.That(File.ReadAllText(path), Does.Contain("&" + grainId.Substring(33)));

                // A teammate takes one out, and I another.
                teammate.EditAsset(profileId, typeof(TeamForgeAssetEditProbe), ("parts.Array.size", Integer, "2"));
                teammate.EditAsset(grainId, typeof(TeamForgeAssetEditProbe), (TeamForgeSharedParts.Made, TeamForgeAssetEdits.Gone, string.Empty));
                yield return Until(() => profile.parts.Count == 2 && grain == null, "the part to be taken out");
                Assert.That(File.ReadAllText(path), Does.Not.Contain("&" + grainId.Substring(33)));
                yield return Select(profile);
                Edit(profile, "parts", property => property.arraySize = 1);
                UnityEngine.Object.DestroyImmediate(fog, true);
                EditorUtility.SetDirty(profile);
                AssetDatabase.SaveAssets();
                yield return Until(() => teammate.AssetValue(fogId, TeamForgeSharedParts.Made) == null &&
                    teammate.AssetValue(profileId, "parts.Array.size") == "1", "the part that I took out");

                // Who comes back later gets the same.
                for (var end = EditorApplication.timeSinceStartup + 0.5; EditorApplication.timeSinceStartup < end;) yield return null;
                Assert.That(teammate.AssetValue(grainId, TeamForgeSharedParts.Made), Is.Null, "It is not sent again.");
                Assert.That(teammate.AssetValue(bloomId, TeamForgeSharedParts.Made), Is.Null);
                yield return live.Drop();
                teammate.EditAsset(grainId, typeof(TeamForgeAssetEditProbe), (TeamForgeSharedParts.Made, Text, typeName), ("m_Name", Text, "Grain"), ("speed", Number, "8"));
                yield return Until(() => teammate.IsAnswered, "the teammate's new part");
                yield return live.Connect("ci-shared-parts");
                yield return Until(() => PartOf(path, grainId) is { } back && back.speed == 8f, "the part made while I was away");
                Assert.That(PartOf(path, fogId), Is.Null);
                Assert.That(profile.parts, Is.EqualTo(new ScriptableObject[] { bloom }));

                // What I take out while I am away does not come back with the others.
                yield return live.Drop();
                UnityEngine.Object.DestroyImmediate(PartOf(path, grainId), true);
                EditorUtility.SetDirty(profile);
                AssetDatabase.SaveAssets();
                yield return live.Connect("ci-shared-parts");
                yield return Until(() => teammate.AssetValue(grainId, TeamForgeSharedParts.Made) == null, "the part that I took out while I was away");
                Assert.That(PartOf(path, grainId), Is.Null);
                Assert.That(teammate.Refusals, Is.Empty);
                Selection.activeObject = null;
                AssetDatabase.DeleteAsset(path);
            }
        }

        [UnityTest]
        public IEnumerator RealServer_ALongListInAnAssetIsSharedWhenOneIsPutInFront()
        {
            const int count = 900;
            TeamForgeAssetEditProbe items = null;
            using (var live = new SavedSceneSession(() =>
            {
                items = NewAsset(ScriptableObject.CreateInstance<TeamForgeAssetEditProbe>(), "Items.asset");
                for (var index = 0; index < count; index++) items.numbers.Add(100000 + index);
                EditorUtility.SetDirty(items);
                AssetDatabase.SaveAssets();
                new GameObject("Rock");
            }, delayMilliseconds: 60))
            {
                var teammate = live.Teammate;
                yield return live.JoinTeammate();
                yield return live.Connect("ci-long-list");
                yield return Until(() => TeamForgeAssetEditService.IsReady, "the assets of the Session");
                var id = TeamForgeAssetReference.Of(items);
                yield return Select(items);
                Edit(items, "numbers", property =>
                {
                    property.InsertArrayElementAtIndex(0);
                    property.GetArrayElementAtIndex(0).intValue = 7;
                });
                yield return Until(() => teammate.AssetValue(id, "numbers.Array.size") == (count + 1).ToString(), "the longer list");
                Assert.That(teammate.AssetValue(id, "numbers.Array.data[0]"), Is.EqualTo("7"));
                Assert.That(teammate.AssetValue(id, $"numbers.Array.data[{count}]"), Is.EqualTo((100000 + count - 1).ToString()));

                // And back, with all of it changed.
                teammate.EditAsset(id, typeof(TeamForgeAssetEditProbe), items.numbers.Select((number, index) =>
                    ($"numbers.Array.data[{index}]", Integer, (number + 1000000).ToString())).ToArray());
                yield return Until(() => items.numbers[count] == 1100000 + count - 1, "the teammate's numbers");
                Assert.That(items.numbers[0], Is.EqualTo(1000007));
                yield return UntilAssetsAgree(teammate, id, items);
                Assert.That(teammate.Refusals, Is.Empty);
                Selection.activeObject = null;
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(items));
            }
        }

        private static TeamForgeAssetEditProbe AddPart(TeamForgeAssetEditProbe profile, string name, Action<TeamForgeAssetEditProbe> change = null)
        {
            var part = ScriptableObject.CreateInstance<TeamForgeAssetEditProbe>();
            part.name = name;
            part.hideFlags = HideFlags.HideInHierarchy | HideFlags.HideInInspector;
            change?.Invoke(part);
            Undo.RegisterCreatedObjectUndo(part, name);
            AssetDatabase.AddObjectToAsset(part, profile);
            Edit(profile, "parts", property =>
            {
                property.arraySize++;
                property.GetArrayElementAtIndex(property.arraySize - 1).objectReferenceValue = part;
            });
            return part;
        }

        private static TeamForgeAssetEditProbe PartOf(string path, string reference) => (TeamForgeAssetEditProbe)Array.Find(AssetDatabase.LoadAllAssetsAtPath(path),
            found => found is TeamForgeAssetEditProbe && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(found, out string guid, out long id) &&
                guid + ":" + id.ToString(CultureInfo.InvariantCulture) == reference);
    }
}
