using System;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeGlobalObjectIdProbeTests
    {
        private const string TemporaryFolder = "Assets/__TeamForgePhase0Tests";

        // Unity gives the number of an instance that is gone to the next one that it is asked about.
        [Test]
        [Category("Trial")] public void APrefabInstanceKeepsItsIdWhileItsPrefabChangesAndTheNextOneDoesNotGetIt([Values] bool isUndone, [Values] bool isOld)
        {
            TeamForgeSavedIdentityOwners.IsOld = isOld;
            EnsureTemporaryFolder();
            var folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder(TemporaryFolder, Guid.NewGuid().ToString("N")));
            try
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var made = new GameObject("Tower");
                new GameObject("Base").transform.SetParent(made.transform);
                var tower = PrefabUtility.SaveAsPrefabAsset(made, folder + "/Tower.prefab");
                Object.DestroyImmediate(made);
                var first = (GameObject)PrefabUtility.InstantiatePrefab(tower);
                Assert.That(EditorSceneManager.SaveScene(scene, folder + "/Home.unity"), Is.True);
                string IdOf(GameObject target) => TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var id) ? id : null;
                var (firstId, baseId) = (IdOf(first), IdOf(first.transform.Find("Base").gameObject));
                Assert.That(firstId, Is.Not.Null);
                Assert.That(baseId, Is.Not.Null);

                using (var edited = new PrefabUtility.EditPrefabContentsScope(folder + "/Tower.prefab"))
                {
                    edited.prefabContentsRoot.transform.Find("Base").localPosition = Vector3.up;
                    new GameObject("Top").transform.SetParent(edited.prefabContentsRoot.transform);
                }
                Assert.That(first.transform.childCount, Is.EqualTo(2));
                Assert.That(IdOf(first), Is.EqualTo(firstId));
                Assert.That(IdOf(first.transform.Find("Base").gameObject), Is.EqualTo(baseId));

                var second = (GameObject)PrefabUtility.InstantiatePrefab(tower);
                Undo.IncrementCurrentGroup();
                if (isUndone) Undo.DestroyObjectImmediate(first);
                else Object.DestroyImmediate(first);
                Debug.Log($"The first was {firstId}, and for Unity the second is {GlobalObjectId.GetGlobalObjectIdSlow(second)}.");
                Assert.That(IdOf(second), Is.Not.EqualTo(firstId));
                Assert.That(IdOf(second.transform.Find("Base").gameObject), Is.Not.EqualTo(baseId));
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(firstId, out _), Is.False);
                if (!isUndone) return;
                Undo.PerformUndo();
                first = scene.GetRootGameObjects().Single(root => root != second);
                Assert.That(IdOf(first), Is.EqualTo(firstId));
                Assert.That(IdOf(first.transform.Find("Base").gameObject), Is.EqualTo(baseId));
                Assert.That(IdOf(second), Is.Not.EqualTo(firstId));
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void SavedSceneObjectIdSurvivesReparentAndReloadWhileDuplicateGetsNewId()
        {
            EnsureTemporaryFolder();
            var scenePath = $"{TemporaryFolder}/{Guid.NewGuid():N}.unity";
            Scene workingScene = default;

            try
            {
                workingScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var root = new GameObject("TeamForge Root");
                SceneManager.MoveGameObjectToScene(root, workingScene);
                var child = new GameObject("Original Child");
                SceneManager.MoveGameObjectToScene(child, workingScene);
                child.transform.SetParent(root.transform);

                Assert.That(EditorSceneManager.SaveScene(workingScene, scenePath), Is.True);
                var originalId = GlobalObjectId.GetGlobalObjectIdSlow(child);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(child, out var sharedId), Is.True);
                Assert.That(sharedId, Is.EqualTo(originalId.ToString()));
                Assert.That(TeamForgeObjectIdentity.TryResolveGameObject(sharedId, out var resolved), Is.True);
                Assert.That(resolved, Is.SameAs(child));

                var duplicate = Object.Instantiate(child, root.transform);
                duplicate.name = "Duplicate Child";
                Assert.That(EditorSceneManager.SaveScene(workingScene), Is.True);
                var duplicateId = GlobalObjectId.GetGlobalObjectIdSlow(duplicate);
                Assert.That(duplicateId, Is.Not.EqualTo(originalId));

                child.transform.SetParent(null);
                Assert.That(EditorSceneManager.SaveScene(workingScene), Is.True);
                Assert.That(GlobalObjectId.GetGlobalObjectIdSlow(child), Is.EqualTo(originalId));

                workingScene = EditorSceneManager.NewScene(
                    NewSceneSetup.EmptyScene,
                    NewSceneMode.Single);
                workingScene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                var reloaded = workingScene.GetRootGameObjects().Single(gameObject => gameObject.name == "Original Child");
                Assert.That(GlobalObjectId.GetGlobalObjectIdSlow(reloaded), Is.EqualTo(originalId));
            }
            finally
            {
                if (workingScene.IsValid() && workingScene.isLoaded)
                {
                    workingScene = EditorSceneManager.NewScene(
                        NewSceneSetup.EmptyScene,
                        NewSceneMode.Single);
                }

                AssetDatabase.DeleteAsset(scenePath);
                if (AssetDatabase.IsValidFolder(TemporaryFolder) &&
                    AssetDatabase.FindAssets(string.Empty, new[] { TemporaryFolder }).Length == 0)
                {
                    AssetDatabase.DeleteAsset(TemporaryFolder);
                }
            }
        }

        [Test]
        public void LookingForManyAtOnceFindsWhatIsThereAndWhatAnUndoBringsBack()
        {
            EnsureTemporaryFolder();
            var scenePath = $"{TemporaryFolder}/{Guid.NewGuid():N}.unity";
            try
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var objects = Enumerable.Range(0, 4).Select(index => new GameObject("Object " + index)).ToArray();
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                objects = scene.GetRootGameObjects();
                var ids = Array.ConvertAll(objects, one => TeamForgeObjectIdentity.TryGetGlobalObjectId(one, out var id) ? id : string.Empty);
                foreach (var one in objects.Take(3)) Undo.DestroyObjectImmediate(one);
                bool IsThere(string id) => TeamForgeObjectIdentity.TryResolveGameObject(id, out _);

                using (TeamForgeObjectIdentity.LookForAll(ids))
                    Assert.That(Array.ConvertAll(ids, IsThere), Is.EqualTo(new[] { false, false, false, true }));
                Undo.PerformUndo();
                Assert.That(IsThere(ids[2]), Is.True, "What was found holds for as long as it was asked for.");
                using (TeamForgeObjectIdentity.LookForAll(ids))
                    Assert.That(IsThere(ids[2]) && IsThere(ids[3]), Is.True);
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(scenePath);
                if (AssetDatabase.IsValidFolder(TemporaryFolder) && AssetDatabase.FindAssets(string.Empty, new[] { TemporaryFolder }).Length == 0)
                    AssetDatabase.DeleteAsset(TemporaryFolder);
            }
        }

        [Test]
        public void SavedSameTypeComponentsKeepDistinctGlobalObjectIdsAcrossSceneReload()
        {
            EnsureTemporaryFolder();
            var scenePath = $"{TemporaryFolder}/{Guid.NewGuid():N}.unity";
            Scene workingScene = default;

            try
            {
                workingScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var host = new GameObject("TeamForge Component Identity Host");
                SceneManager.MoveGameObjectToScene(host, workingScene);

                // Component type and Inspector order cannot distinguish these two.
                var first = host.AddComponent<BoxCollider>();
                var second = host.AddComponent<BoxCollider>();
                first.center = new Vector3(1f, 2f, 3f);
                second.center = new Vector3(-1f, -2f, -3f);
                Assert.That(
                    GlobalObjectId.GetGlobalObjectIdSlow(first).assetGUID.ToString(),
                    Is.EqualTo("00000000000000000000000000000000"),
                    "An unsaved Scene Component must not be treated as a stable saved identity.");
                Assert.That(EditorSceneManager.SaveScene(workingScene, scenePath), Is.True);

                var firstId = GlobalObjectId.GetGlobalObjectIdSlow(first);
                var secondId = GlobalObjectId.GetGlobalObjectIdSlow(second);
                foreach (var savedId in new[] { firstId, secondId })
                {
                    Assert.That(savedId.identifierType, Is.EqualTo(2));
                    Assert.That(savedId.assetGUID.ToString(), Is.EqualTo(AssetDatabase.AssetPathToGUID(scenePath)));
                    Assert.That(savedId.targetObjectId, Is.Not.EqualTo(0UL));
                    Assert.That(GlobalObjectId.TryParse(savedId.ToString(), out var parsed), Is.True);
                    Assert.That(parsed, Is.EqualTo(savedId));
                }
                var firstIdentity = firstId.ToString();
                var secondIdentity = secondId.ToString();
                Assert.That(firstIdentity, Is.Not.EqualTo(secondIdentity));
                Assert.That(firstIdentity,
                    Does.Match("^GlobalObjectId_V1-2-[0-9a-f]{32}-[1-9][0-9]*-0$"));
                Assert.That(secondIdentity,
                    Does.Match("^GlobalObjectId_V1-2-[0-9a-f]{32}-[1-9][0-9]*-0$"));

                workingScene = EditorSceneManager.NewScene(
                    NewSceneSetup.EmptyScene, NewSceneMode.Single);
                workingScene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                var reloaded = workingScene.GetRootGameObjects()
                    .Single(gameObject => gameObject.name == "TeamForge Component Identity Host");
                var reloadedColliders = reloaded.GetComponents<BoxCollider>();
                Assert.That(reloadedColliders.Length, Is.EqualTo(2));
                Assert.That(
                    reloadedColliders.Select(collider =>
                        GlobalObjectId.GetGlobalObjectIdSlow(collider).ToString()).ToArray(),
                    Is.EquivalentTo(new[] { firstIdentity, secondIdentity }));
            }
            finally
            {
                if (workingScene.IsValid() && workingScene.isLoaded)
                {
                    workingScene = EditorSceneManager.NewScene(
                        NewSceneSetup.EmptyScene, NewSceneMode.Single);
                }

                AssetDatabase.DeleteAsset(scenePath);
                if (AssetDatabase.IsValidFolder(TemporaryFolder) &&
                    AssetDatabase.FindAssets(string.Empty, new[] { TemporaryFolder }).Length == 0)
                {
                    AssetDatabase.DeleteAsset(TemporaryFolder);
                }
            }
        }

        [Test]
        public void NullGlobalObjectIdCannotBeParsedAsASavedSceneIdentity()
        {
            var nullId = default(GlobalObjectId);
            Assert.That(nullId.ToString(),
                Is.EqualTo("GlobalObjectId_V1-0-00000000000000000000000000000000-0-0"));
            // Unity 6000.3 refuses the null sentinel even though ToString
            // emits a superficially well-formed GlobalObjectId. A regex-only
            // "saved ID" check must not accept more than this native boundary.
            Assert.That(GlobalObjectId.TryParse(nullId.ToString(), out var parsed), Is.False);
            Assert.That(parsed, Is.EqualTo(nullId));
            Assert.That(parsed.identifierType, Is.EqualTo(0));
            Assert.That(parsed.assetGUID.ToString(),
                Is.EqualTo("00000000000000000000000000000000"));
            Assert.That(parsed.targetObjectId, Is.EqualTo(0UL));
        }

        [TestCase("9007199254740992", "0")]
        [TestCase("9007199254740993", "0")]
        [TestCase("18446744073709551615", "0")]
        [TestCase("1", "18446744073709551615")]
        public void GlobalObjectIdStringRoundTripPreservesUnsigned64BitFileIds(string localId, string prefabId)
        {
            // These are format probes, not assertions that a synthetic ID
            // resolves to an actual Component or grants any Prefab operation.
            var text = $"GlobalObjectId_V1-2-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-{localId}-{prefabId}";
            Assert.That(GlobalObjectId.TryParse(text, out var parsed), Is.True);
            Assert.That(parsed.ToString(), Is.EqualTo(text));
            Assert.That(parsed.targetObjectId.ToString(), Is.EqualTo(localId));
            Assert.That(parsed.targetPrefabId.ToString(), Is.EqualTo(prefabId));
            Assert.That(parsed.identifierType, Is.EqualTo(2));
        }

        [Test]
        public void InitialInspectorPropertyKindsMatchBoundedWp6CandidateShapes()
        {
            // This probes Unity's real SerializedProperty type classification, not
            // a realtime edit or a promise that these properties are synchronized.
            var host = new GameObject("TeamForge Inspector Type Probe");
            try
            {
                var box = host.AddComponent<BoxCollider>();
                var sphere = host.AddComponent<SphereCollider>();
                var boxProperties = new SerializedObject(box);
                var sphereProperties = new SerializedObject(sphere);

                var trigger = boxProperties.FindProperty("m_IsTrigger");
                var center = boxProperties.FindProperty("m_Center");
                var radius = sphereProperties.FindProperty("m_Radius");

                Assert.That(trigger, Is.Not.Null);
                Assert.That(center, Is.Not.Null);
                Assert.That(radius, Is.Not.Null);
                Assert.That(trigger.propertyType, Is.EqualTo(SerializedPropertyType.Boolean));
                Assert.That(center.propertyType, Is.EqualTo(SerializedPropertyType.Vector3));
                Assert.That(radius.propertyType, Is.EqualTo(SerializedPropertyType.Float));
            }
            finally
            {
                Object.DestroyImmediate(host);
            }
        }

        [Test]
        public void RequireComponentAddsImplicitDependencyWhichStructuralSyncMustNotGuess()
        {
            // Editor observation only. No Component network operation is authorized.
            var host = new GameObject("TeamForge Dependency Probe");
            try
            {
                Assert.That(host.GetComponent<BoxCollider>(), Is.Null);
                var component = host.AddComponent<TeamForgeRequiresBoxColliderProbe>();
                Assert.That(component, Is.Not.Null);
                Assert.That(host.GetComponent<BoxCollider>(), Is.Not.Null,
                    "Unity automatically creates required Components when adding a dependent script.");
                Assert.That(Attribute.IsDefined(
                    typeof(TeamForgeRequiresBoxColliderProbe), typeof(RequireComponent)), Is.True);
                Assert.That(Attribute.IsDefined(
                    typeof(TeamForgeSingleComponentProbe), typeof(DisallowMultipleComponent)), Is.True,
                    "Multiplicity metadata is an explicit Unity constraint, not an ordinal-based identity.");
            }
            finally
            {
                Object.DestroyImmediate(host);
            }
        }

        [Test]
        public void UndoRestoresColliderPropertiesWithoutAuthorizingRemoteChanges()
        {
            var host = new GameObject("TeamForge Undo Probe");
            try
            {
                var collider = host.AddComponent<BoxCollider>();
                var original = new Vector3(1f, 2f, 3f);
                var edited = new Vector3(4f, 5f, 6f);
                collider.center = original;

                Undo.IncrementCurrentGroup();
                Undo.RecordObject(collider, "TeamForge Test Local Collider Edit");
                collider.center = edited;
                Undo.FlushUndoRecordObjects();
                Assert.That(collider.center, Is.EqualTo(edited));

                Undo.PerformUndo();
                Assert.That(collider.center, Is.EqualTo(original),
                    "Local Editor Undo must be considered separately from remote authority repair.");
                Undo.PerformRedo();
                Assert.That(collider.center, Is.EqualTo(edited));
            }
            finally
            {
                Object.DestroyImmediate(host);
            }
        }

        [Test]
        public void PrefabAssetAndSceneInstanceHaveDistinctUnityEditingContexts()
        {
            EnsureTemporaryFolder();
            var prefabPath = $"{TemporaryFolder}/{Guid.NewGuid():N}.prefab";
            var source = new GameObject("TeamForge Prefab Context Probe");
            GameObject instance = null;
            try
            {
                source.AddComponent<BoxCollider>();
                var asset = PrefabUtility.SaveAsPrefabAsset(source, prefabPath);
                Assert.That(asset, Is.Not.Null);
                instance = PrefabUtility.InstantiatePrefab(asset) as GameObject;
                Assert.That(instance, Is.Not.Null);
                Assert.That(PrefabUtility.IsPartOfPrefabAsset(asset), Is.True);
                Assert.That(PrefabUtility.IsPartOfPrefabInstance(instance), Is.True);
                Assert.That(PrefabUtility.IsPartOfPrefabAsset(instance), Is.False);
                Assert.That(PrefabUtility.GetCorrespondingObjectFromSource(instance), Is.SameAs(asset));
            }
            finally
            {
                if (instance != null) Object.DestroyImmediate(instance);
                Object.DestroyImmediate(source);
                AssetDatabase.DeleteAsset(prefabPath);
                if (AssetDatabase.IsValidFolder(TemporaryFolder) &&
                    AssetDatabase.FindAssets(string.Empty, new[] { TemporaryFolder }).Length == 0)
                {
                    AssetDatabase.DeleteAsset(TemporaryFolder);
                }
            }
        }

        [Test]
        public void PrefabStageObjectsAreRejectedByExistingTransformSelectionAuthority()
        {
            // WP6 Component mutations are still disabled. This probes the
            // existing Phase 2 safety boundary for actual Prefab Mode objects,
            // not just PrefabUtility's asset/instance flags.
            EnsureTemporaryFolder();
            var prefabPath = $"{TemporaryFolder}/{Guid.NewGuid():N}.prefab";
            var source = new GameObject("TeamForge Prefab Stage Safety Probe");
            var priorSelection = Selection.activeObject;

            try
            {
                source.AddComponent<BoxCollider>();
                var prefab = PrefabUtility.SaveAsPrefabAsset(source, prefabPath);
                Assert.That(prefab, Is.Not.Null);

                var stage = PrefabStageUtility.OpenPrefab(prefabPath);
                Assert.That(stage, Is.Not.Null);
                Assert.That(stage.prefabContentsRoot, Is.Not.Null);
                Assert.That(PrefabStageUtility.GetCurrentPrefabStage(), Is.SameAs(stage));
                Assert.That(PrefabStageUtility.GetPrefabStage(stage.prefabContentsRoot), Is.SameAs(stage));

                Selection.activeGameObject = stage.prefabContentsRoot;
                Assert.That(Selection.gameObjects.Length, Is.EqualTo(1));
                var resolution = TeamForgeTransformSyncService.ResolveTransformSelectionIdentity(
                    stage.prefabContentsRoot);
                Assert.That(resolution.Rejection,
                    Is.EqualTo(TeamForgeTransformSelectionRejection.PrefabStage),
                    "Prefab Mode must be rejected before Scene/baseline tracking.");
            }
            finally
            {
                // Never leave the Test Runner in a Prefab Stage. Restore the
                // previous editor state even if the assertion failed.
                StageUtility.GoToMainStage();
                Selection.activeObject = priorSelection;
                Object.DestroyImmediate(source);
                AssetDatabase.DeleteAsset(prefabPath);
                if (AssetDatabase.IsValidFolder(TemporaryFolder) &&
                    AssetDatabase.FindAssets(string.Empty, new[] { TemporaryFolder }).Length == 0)
                {
                    AssetDatabase.DeleteAsset(TemporaryFolder);
                }
            }
        }

        [Test]
        public void EditorComponentAddAndDeleteUndoRoundTripRestoresOnlyLocalSceneState()
        {
            // This is a local Unity Editor behavior probe only. Future remote
            // Component operations must NOT use local Undo as an authority ledger.
            var host = new GameObject("TeamForge Structural Undo Probe");
            try
            {
                Assert.That(host.GetComponents<BoxCollider>().Length, Is.Zero);
                Undo.IncrementCurrentGroup();
                var added = Undo.AddComponent<BoxCollider>(host);
                Assert.That(added, Is.Not.Null);
                Assert.That(host.GetComponents<BoxCollider>().Length, Is.EqualTo(1));

                Undo.IncrementCurrentGroup();
                Undo.PerformUndo();
                Assert.That(host.GetComponents<BoxCollider>().Length, Is.Zero,
                    "Undo should remove a locally added Component.");

                Undo.PerformRedo();
                Assert.That(host.GetComponents<BoxCollider>().Length, Is.EqualTo(1),
                    "Redo should restore the local Component without inventing a second instance.");

                Undo.IncrementCurrentGroup();
                Undo.DestroyObjectImmediate(host.GetComponent<BoxCollider>());
                Assert.That(host.GetComponents<BoxCollider>().Length, Is.Zero);
                Undo.IncrementCurrentGroup();
                Undo.PerformUndo();
                Assert.That(host.GetComponents<BoxCollider>().Length, Is.EqualTo(1),
                    "Undo should recover a locally deleted Component.");
            }
            finally
            {
                Object.DestroyImmediate(host);
            }
        }

        private static void EnsureTemporaryFolder()
        {
            if (!AssetDatabase.IsValidFolder(TemporaryFolder))
            {
                AssetDatabase.CreateFolder("Assets", "__TeamForgePhase0Tests");
            }
        }
    }

    // Test-only Unity metadata probes, not production Components or a sync allowlist.
    [RequireComponent(typeof(BoxCollider))]
    public sealed class TeamForgeRequiresBoxColliderProbe : MonoBehaviour
    {
    }

    [DisallowMultipleComponent]
    public sealed class TeamForgeSingleComponentProbe : MonoBehaviour
    {
    }
}
