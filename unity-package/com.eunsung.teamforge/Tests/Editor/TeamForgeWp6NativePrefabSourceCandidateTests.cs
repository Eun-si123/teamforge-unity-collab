using System;
using System.Globalization;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeWp6NativePrefabSourceCandidateTests
    {
        [Test]
        public void SavedCopiesKeepDistinctPlacementIdsWithOneImportedSource()
        {
            var name = "__TeamForgeNativePrefabCopies_" + Guid.NewGuid().ToString("N");
            var folder = "Assets/" + name;
            Assert.That(AssetDatabase.CreateFolder("Assets", name), Is.Not.Empty);
            var previousActive = SceneManager.GetActiveScene();
            Scene scene = default;
            var replacedUntitled = false;
            GameObject authoring = null;
            try
            {
                scene = OpenFixtureScene(ref replacedUntitled);
                var path = folder + "/Source.prefab";
                authoring = new GameObject("Source");
                SceneManager.MoveGameObjectToScene(authoring, scene);
                var asset = PrefabUtility.SaveAsPrefabAsset(authoring, path);
                Assert.That(asset, Is.Not.Null);
                Object.DestroyImmediate(authoring);
                authoring = new GameObject("Alternate Source");
                SceneManager.MoveGameObjectToScene(authoring, scene);
                var alternatePath = folder + "/Alternate.prefab";
                var alternate = PrefabUtility.SaveAsPrefabAsset(authoring, alternatePath);
                Assert.That(alternate, Is.Not.Null);
                Object.DestroyImmediate(authoring);
                authoring = null;
                var alternateGuid = AssetDatabase.AssetPathToGUID(alternatePath);
                Assert.That(alternateGuid, Is.Not.Empty);
                var first = (GameObject)PrefabUtility.InstantiatePrefab(asset, scene);
                var second = (GameObject)PrefabUtility.InstantiatePrefab(asset, scene);
                Assert.That(first, Is.Not.Null);
                Assert.That(second, Is.Not.Null);
                first.name = second.name = "Same Name";
                PrefabUtility.RecordPrefabInstancePropertyModifications(first);
                PrefabUtility.RecordPrefabInstancePropertyModifications(second);
                var scenePath = folder + "/Placed.unity";
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                var firstId = GlobalObjectId.GetGlobalObjectIdSlow(first);
                var secondId = GlobalObjectId.GetGlobalObjectIdSlow(second);
                Assert.That(firstId.targetPrefabId, Is.Not.Zero);
                Assert.That(secondId.targetPrefabId, Is.Not.Zero);
                Assert.That(firstId, Is.Not.EqualTo(secondId));
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(first, out var firstAlias), Is.True);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(second, out var secondAlias), Is.True);
                Assert.That(firstAlias, Is.Not.EqualTo(secondAlias));
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryObserve(first, out var original), Is.True);
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryObserve(second, out var sameSource), Is.True);
                Assert.That(sameSource.Guid, Is.EqualTo(original.Guid));
                Assert.That(sameSource.Owner, Is.EqualTo(original.Owner));
                Assert.That(sameSource.Transform, Is.EqualTo(original.Transform));
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryMatchImportedSource(
                    path, original.Guid, original.Owner, original.Transform, out var receiverSource), Is.True);
                Assert.That(receiverSource, Is.SameAs(asset));
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryMatchImportedSource(
                    path, original.Guid, original.Transform, original.Owner, out var mismatched), Is.False);
                Assert.That(mismatched, Is.Null);
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryMatchImportedSource(
                    folder + "/Missing.prefab", original.Guid, original.Owner, original.Transform, out var missing), Is.False);
                Assert.That(missing, Is.Null);
                Assert.That(alternateGuid, Is.Not.EqualTo(original.Guid));
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryMatchImportedSource(
                    path, alternateGuid, original.Owner, original.Transform, out var wrongAsset), Is.False);
                Assert.That(wrongAsset, Is.Null);
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryMatchImportedSource(
                    folder + "/source.prefab", original.Guid, original.Owner, original.Transform, out var wrongSpelling), Is.False);
                Assert.That(wrongSpelling, Is.Null);
                Assert.That(scene.rootCount, Is.EqualTo(2));
                if (replacedUntitled)
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                else
                    Assert.That(EditorSceneManager.CloseScene(scene, removeScene: true), Is.True);
                scene = EditorSceneManager.OpenScene(scenePath,
                    replacedUntitled ? OpenSceneMode.Single : OpenSceneMode.Additive);

                var restoredFirst = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(firstId) as GameObject;
                var restoredSecond = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(secondId) as GameObject;
                Assert.That(restoredFirst, Is.Not.Null);
                Assert.That(restoredSecond, Is.Not.Null.And.Not.SameAs(restoredFirst));
                Assert.That(restoredFirst.scene, Is.EqualTo(scene));
                Assert.That(restoredSecond.scene, Is.EqualTo(scene));
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(restoredFirst, out var restoredFirstAlias), Is.True);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(restoredSecond, out var restoredSecondAlias), Is.True);
                Assert.That(restoredFirstAlias, Is.EqualTo(firstAlias));
                Assert.That(restoredSecondAlias, Is.EqualTo(secondAlias));
                Assert.That(scene.rootCount, Is.EqualTo(2));
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryObserve(restoredFirst, out var loaded), Is.True);
                Assert.That(loaded.Path, Is.EqualTo(path));
                Assert.That(loaded.Guid, Is.EqualTo(original.Guid));
                Assert.That(loaded.Owner, Is.EqualTo(original.Owner));
                Assert.That(loaded.Transform, Is.EqualTo(original.Transform));
                Assert.That(scene.isDirty, Is.False);
            }
            finally
            {
                if (authoring != null) Object.DestroyImmediate(authoring);
                CloseFixtureScene(scene, previousActive, replacedUntitled);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void ChangingPrefabBytesCanPreserveBothImportedFileIds()
        {
            var name = "__TeamForgeNativePrefabRevision_" + Guid.NewGuid().ToString("N");
            var folder = "Assets/" + name;
            Assert.That(AssetDatabase.CreateFolder("Assets", name), Is.Not.Empty);
            var previousMode = EditorSettings.serializationMode;
            var previousActive = SceneManager.GetActiveScene();
            Scene scene = default;
            var replacedUntitled = false;
            GameObject authoring = null;
            try
            {
                EditorSettings.serializationMode = SerializationMode.ForceText;
                scene = OpenFixtureScene(ref replacedUntitled);
                var path = folder + "/Revised.prefab";
                authoring = new GameObject("Source");
                SceneManager.MoveGameObjectToScene(authoring, scene);
                var original = PrefabUtility.SaveAsPrefabAsset(authoring, path);
                Assert.That(original, Is.Not.Null);
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(original, out string guid, out long owner), Is.True);
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(original.transform, out string transformGuid, out long transform), Is.True);
                Assert.That(transformGuid, Is.EqualTo(guid));
                var originalText = File.ReadAllText(path);
                const string originalScale = "m_LocalScale: {x: 1, y: 1, z: 1}";
                var at = originalText.IndexOf(originalScale, StringComparison.Ordinal);
                Assert.That(at, Is.GreaterThanOrEqualTo(0));
                Assert.That(originalText.LastIndexOf(originalScale, StringComparison.Ordinal), Is.EqualTo(at));

                // Test-owned text fixture: the source bytes change, not either
                // serialized document ID. Import only this temporary asset.
                File.WriteAllText(path, originalText.Replace(originalScale, "m_LocalScale: {x: 2, y: 1, z: 1}"));
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryMatchImportedSource(
                    path, guid, owner.ToString(CultureInfo.InvariantCulture),
                    transform.ToString(CultureInfo.InvariantCulture), out var nowImported), Is.True);
                Assert.That(nowImported.transform.localScale, Is.EqualTo(new Vector3(2, 1, 1)));
                Assert.That(File.ReadAllText(path), Is.Not.EqualTo(originalText));
            }
            finally
            {
                if (authoring != null) Object.DestroyImmediate(authoring);
                EditorSettings.serializationMode = previousMode;
                CloseFixtureScene(scene, previousActive, replacedUntitled);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void RootPlacementRetainsImportedIdentityButExtraInstanceEditsStayOut()
        {
            var name = "__TeamForgeNativePrefab_" + Guid.NewGuid().ToString("N");
            var folder = "Assets/" + name;
            var directory = AssetDatabase.CreateFolder("Assets", name);
            Assert.That(directory, Is.Not.Empty);
            var previousActive = SceneManager.GetActiveScene();
            Scene scene = default;
            var replacedUntitled = false;
            GameObject source = null;
            try
            {
                scene = OpenFixtureScene(ref replacedUntitled);
                var path = folder + "/Shape.prefab";
                source = new GameObject("Shape");
                SceneManager.MoveGameObjectToScene(source, scene);
                var asset = PrefabUtility.SaveAsPrefabAsset(source, path);
                Assert.That(asset, Is.Not.Null);
                Object.DestroyImmediate(source);
                source = null;
                var unsaved = (GameObject)PrefabUtility.InstantiatePrefab(asset, scene);
                Assert.That(unsaved, Is.Not.Null);
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryObserve(unsaved, out _), Is.False);
                Object.DestroyImmediate(unsaved);
                Assert.That(EditorSceneManager.SaveScene(scene, folder + "/Placement.unity"), Is.True);
                var plain = new GameObject("Not a Prefab");
                SceneManager.MoveGameObjectToScene(plain, scene);
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryObserve(plain, out _), Is.False);
                Object.DestroyImmediate(plain);
                var instance = (GameObject)PrefabUtility.InstantiatePrefab(asset, scene);
                Assert.That(instance, Is.Not.Null);
                instance.name = "Placed shape";
                instance.transform.localPosition = new Vector3(3, 1, -2);
                instance.transform.localRotation = Quaternion.Euler(0, 47, 0);
                PrefabUtility.RecordPrefabInstancePropertyModifications(instance);
                PrefabUtility.RecordPrefabInstancePropertyModifications(instance.transform);
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryObserve(asset, out _), Is.False);
                var dirtyBefore = scene.isDirty;
                var rootCountBefore = scene.rootCount;
                var rotationBefore = instance.transform.localRotation;
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryObserve(instance, out var observation), Is.True);
                Assert.That(scene.isDirty, Is.EqualTo(dirtyBefore));
                Assert.That(scene.rootCount, Is.EqualTo(rootCountBefore));
                Assert.That(instance.transform.localRotation, Is.EqualTo(rotationBefore));
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long owner), Is.True);
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset.transform, out string transformGuid, out long transform), Is.True);
                Assert.That(observation.Path, Is.EqualTo(path));
                Assert.That(observation.Guid, Is.EqualTo(guid).And.EqualTo(transformGuid));
                Assert.That(observation.Owner, Is.EqualTo(owner.ToString(CultureInfo.InvariantCulture)));
                Assert.That(observation.Transform, Is.EqualTo(transform.ToString(CultureInfo.InvariantCulture)));
                Assert.That(instance.name, Is.EqualTo("Placed shape"));
                Assert.That(instance.transform.localPosition, Is.EqualTo(new Vector3(3, 1, -2)));

                instance.transform.localScale = new Vector3(2, 3, 4);
                PrefabUtility.RecordPrefabInstancePropertyModifications(instance.transform);
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryObserve(instance, out _), Is.False);
                Assert.That(instance.transform.localScale, Is.EqualTo(new Vector3(2, 3, 4)));
                var other = (GameObject)PrefabUtility.InstantiatePrefab(asset, scene);
                other.AddComponent<BoxCollider>();
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryObserve(other, out _), Is.False);
                var nested = (GameObject)PrefabUtility.InstantiatePrefab(asset, scene);
                var parent = new GameObject("Parent");
                SceneManager.MoveGameObjectToScene(parent, scene);
                nested.transform.SetParent(parent.transform, false);
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryObserve(nested, out _), Is.False);

                source = new GameObject("Source with a Component");
                SceneManager.MoveGameObjectToScene(source, scene);
                source.AddComponent<BoxCollider>();
                var richerAsset = PrefabUtility.SaveAsPrefabAsset(source, folder + "/Rich.prefab");
                Assert.That(richerAsset, Is.Not.Null);
                var richer = (GameObject)PrefabUtility.InstantiatePrefab(richerAsset, scene);
                Assert.That(richer, Is.Not.Null);
                Assert.That(TeamForgeWp6NativePrefabSourceCandidate.TryObserve(richer, out _), Is.False);
            }
            finally
            {
                if (source != null) Object.DestroyImmediate(source);
                CloseFixtureScene(scene, previousActive, replacedUntitled);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        private static Scene OpenFixtureScene(ref bool replacedUntitled)
        {
            // Unity rejects additive creation with an untitled Scene loaded.
            // Only the explicitly disposable CI project may replace that Scene.
            for (var i = 0; i < SceneManager.sceneCount; i++)
            {
                var open = SceneManager.GetSceneAt(i);
                if (!open.isLoaded || !string.IsNullOrEmpty(open.path)) continue;
                if (!Application.isBatchMode ||
                    Array.IndexOf(Environment.GetCommandLineArgs(), "-teamforgeCiE2E") < 0)
                    Assert.Ignore("Save untitled Scenes before running this fixture outside disposable TeamForge CI.");
                replacedUntitled = true;
                break;
            }
            return EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,
                replacedUntitled ? NewSceneMode.Single : NewSceneMode.Additive);
        }

        private static void CloseFixtureScene(Scene scene, Scene previousActive, bool replacedUntitled)
        {
            if (replacedUntitled)
            {
                if (scene.IsValid() && scene.isLoaded)
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                return;
            }
            if (previousActive.IsValid() && previousActive.isLoaded && SceneManager.GetActiveScene() != previousActive)
                SceneManager.SetActiveScene(previousActive);
            if (scene.IsValid() && scene.isLoaded)
                EditorSceneManager.CloseScene(scene, removeScene: true);
        }
    }
}
