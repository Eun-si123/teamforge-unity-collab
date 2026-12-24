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
        public void NativeCrossSceneRootMoveChangesSavedIdentityAndPreservesLaterEdit()
        {
            // Native Editor observation only. No TeamForge cross-Scene operation is enabled.
            EnsureTemporaryFolder();
            var aPath = $"{TemporaryFolder}/{Guid.NewGuid():N}.unity";
            var bPath = $"{TemporaryFolder}/{Guid.NewGuid():N}.unity";
            var initial = new Vector3(2f, 3f, 5f);
            var rotation = Quaternion.Euler(15f, 30f, 45f);
            var scale = new Vector3(2f, 4f, 8f);
            var twinPosition = new Vector3(-3f, -5f, -7f);
            var later = new Vector3(17f, 29f, 43f);
            try
            {
                var a = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var aAnchor = new GameObject("A anchor");
                var target = new GameObject("Same name");
                target.transform.SetPositionAndRotation(initial, rotation);
                target.transform.localScale = scale;
                Assert.That(EditorSceneManager.SaveScene(a, aPath), Is.True);
                var oldId = GlobalObjectId.GetGlobalObjectIdSlow(target);
                var aAnchorId = GlobalObjectId.GetGlobalObjectIdSlow(aAnchor);
                Assert.That(oldId.assetGUID.ToString(), Is.EqualTo(AssetDatabase.AssetPathToGUID(aPath)));

                var b = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                var bAnchor = new GameObject("B anchor");
                if (bAnchor.scene != b) SceneManager.MoveGameObjectToScene(bAnchor, b);
                var twin = new GameObject("Same name");
                if (twin.scene != b) SceneManager.MoveGameObjectToScene(twin, b);
                twin.transform.position = twinPosition;
                Assert.That(EditorSceneManager.SaveScene(b, bPath), Is.True);
                var bAnchorId = GlobalObjectId.GetGlobalObjectIdSlow(bAnchor);
                var twinId = GlobalObjectId.GetGlobalObjectIdSlow(twin);
                Assert.That(a.GetRootGameObjects(), Is.EqualTo(new[] { aAnchor, target }));
                Assert.That(b.GetRootGameObjects(), Is.EqualTo(new[] { bAnchor, twin }));

                // Establish that all pre-move identities actually round-trip on disk,
                // not merely that the live Editor returned a plausible ID.
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                a = EditorSceneManager.OpenScene(aPath, OpenSceneMode.Single);
                b = EditorSceneManager.OpenScene(bPath, OpenSceneMode.Additive);
                aAnchor = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(aAnchorId) as GameObject;
                target = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(oldId) as GameObject;
                bAnchor = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(bAnchorId) as GameObject;
                twin = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(twinId) as GameObject;
                Assert.That(target, Is.Not.Null);
                Assert.That(twin, Is.Not.Null);
                Assert.That(a.GetRootGameObjects(), Is.EqualTo(new[] { aAnchor, target }));
                Assert.That(b.GetRootGameObjects(), Is.EqualTo(new[] { bAnchor, twin }));
                Assert.That(target.transform.position, Is.EqualTo(initial));
                Assert.That(twin.transform.position, Is.EqualTo(twinPosition));
                TestContext.WriteLine("Native baseline roundtrip A=" + oldId + " B twin=" + twinId);

                var entityId = target.GetEntityId();
                SceneManager.MoveGameObjectToScene(target, b);
                Assert.That(target.GetEntityId(), Is.EqualTo(entityId));
                Assert.That(target.scene, Is.EqualTo(b));
                Assert.That(target.transform.parent, Is.Null);
                Assert.That(a.GetRootGameObjects(), Is.EqualTo(new[] { aAnchor }));
                Assert.That(b.GetRootGameObjects(), Is.EqualTo(new[] { bAnchor, twin, target }));
                Assert.That(target.transform.position, Is.EqualTo(initial));
                Assert.That(Quaternion.Angle(target.transform.rotation, rotation), Is.LessThan(0.01f));
                Assert.That(target.transform.localScale, Is.EqualTo(scale));
                Assert.That(EditorSceneManager.SaveScene(a), Is.True);
                Assert.That(EditorSceneManager.SaveScene(b), Is.True);
                // Unity 6000.3 may still report the original Scene identity for
                // the live object even after both SaveScene calls. Record that
                // observation separately; do not use it to identify the saved object.
                var liveAfterSaveId = GlobalObjectId.GetGlobalObjectIdSlow(target);
                TestContext.WriteLine("Native move live identity still equals A: " + (liveAfterSaveId.Equals(oldId)));
                Assert.That(liveAfterSaveId.Equals(oldId) ||
                    liveAfterSaveId.assetGUID.ToString() == AssetDatabase.AssetPathToGUID(bPath), Is.True);
                GlobalObjectId newId = default;
                GlobalObjectId newTwinId = default;

                void ReopenAndVerify(Vector3 expected, bool firstReopen)
                {
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    a = EditorSceneManager.OpenScene(aPath, OpenSceneMode.Single);
                    b = EditorSceneManager.OpenScene(bPath, OpenSceneMode.Additive);
                    aAnchor = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(aAnchorId) as GameObject;
                    bAnchor = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(bAnchorId) as GameObject;
                    Assert.That(aAnchor, Is.Not.Null);
                    Assert.That(bAnchor, Is.Not.Null);
                    Assert.That(a.GetRootGameObjects(), Is.EqualTo(new[] { aAnchor }));
                    var roots = b.GetRootGameObjects();
                    Assert.That(roots.Length, Is.EqualTo(3));
                    Assert.That(roots[0], Is.SameAs(bAnchor));
                    if (firstReopen)
                    {
                        // Fixture-only ground truth: distinct authored poses and
                        // preserved root order identify these two known objects.
                        // Never use pose/name/order as a production identity heuristic.
                        twin = roots[1];
                        target = roots[2];
                        Assert.That(twin.transform.position, Is.EqualTo(twinPosition));
                        Assert.That(target.transform.position, Is.EqualTo(initial));
                        newTwinId = GlobalObjectId.GetGlobalObjectIdSlow(twin);
                        newId = GlobalObjectId.GetGlobalObjectIdSlow(target);
                        Assert.That(newId, Is.Not.EqualTo(oldId));
                        Assert.That(newId.assetGUID.ToString(), Is.EqualTo(AssetDatabase.AssetPathToGUID(bPath)));
                        Assert.That(newTwinId.assetGUID.ToString(), Is.EqualTo(AssetDatabase.AssetPathToGUID(bPath)));
                        Assert.That(newId, Is.Not.EqualTo(newTwinId));
                        Assert.That(newId, Is.Not.EqualTo(bAnchorId));
                        Assert.That(newTwinId, Is.Not.EqualTo(bAnchorId));
                        var oldTwinResolution = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(twinId);
                        TestContext.WriteLine("Native saved migration oldA=" + oldId + " newB=" + newId +
                            " oldTwin=" + twinId + " newTwin=" + newTwinId +
                            " oldTwinResolvesMoved=" + (oldTwinResolution == target) +
                            " oldTwinResolvesTwin=" + (oldTwinResolution == twin) +
                            " liveMatchesSaved=" + liveAfterSaveId.Equals(newId));
                        // Native Unity may reassign an existing destination ID.
                        // A production migration must account for this, not assume
                        // that any pre-move B identity still names the same object.
                        if (newTwinId.Equals(twinId))
                            Assert.That(oldTwinResolution, Is.SameAs(twin));
                        else
                            Assert.That(oldTwinResolution, Is.Not.SameAs(twin));
                    }
                    else
                    {
                        target = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(newId) as GameObject;
                        twin = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(newTwinId) as GameObject;
                    }
                    Assert.That(target, Is.Not.Null);
                    Assert.That(twin, Is.Not.Null);
                    Assert.That(GlobalObjectId.GlobalObjectIdentifierToObjectSlow(newId), Is.SameAs(target));
                    Assert.That(GlobalObjectId.GlobalObjectIdentifierToObjectSlow(newTwinId), Is.SameAs(twin));
                    Assert.That(GlobalObjectId.GlobalObjectIdentifierToObjectSlow(oldId), Is.Null);
                    Assert.That(roots, Is.EqualTo(new[] { bAnchor, twin, target }));
                    Assert.That(target.name, Is.EqualTo(twin.name));
                    Assert.That(target.transform.position, Is.EqualTo(expected));
                    Assert.That(Quaternion.Angle(target.transform.rotation, rotation), Is.LessThan(0.01f));
                    Assert.That(target.transform.localScale, Is.EqualTo(scale));
                    Assert.That(twin.transform.position, Is.EqualTo(twinPosition));
                    Assert.That(GlobalObjectId.GetGlobalObjectIdSlow(target), Is.EqualTo(newId));
                }

                ReopenAndVerify(initial, true);
                target.transform.position = later;
                EditorSceneManager.MarkSceneDirty(b);
                Assert.That(EditorSceneManager.SaveScene(b), Is.True);
                ReopenAndVerify(later, false);
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(aPath);
                AssetDatabase.DeleteAsset(bPath);
                if (AssetDatabase.IsValidFolder(TemporaryFolder) &&
                    AssetDatabase.FindAssets(string.Empty, new[] { TemporaryFolder }).Length == 0)
                    AssetDatabase.DeleteAsset(TemporaryFolder);
            }
        }

        [Test]
        public void NativeNonCollidingRootMoveKeepsUnchangedRootIdentities()
        {
            // Independent positive control: a root-only, tail-to-tail move
            // whose before-image does not have the destination ID collision.
            // This is a native Editor witness, not a TeamForge live operation.
            EnsureTemporaryFolder();
            var aPath = $"{TemporaryFolder}/{Guid.NewGuid():N}.unity";
            var bPath = $"{TemporaryFolder}/{Guid.NewGuid():N}.unity";
            var moverPosition = new Vector3(11f, 13f, 17f);
            var twinPosition = new Vector3(-11f, -13f, -17f);
            var laterPosition = new Vector3(19f, 23f, 29f);
            try
            {
                var a = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var aFirst = new GameObject("A first");
                var aSecond = new GameObject("A second");
                var mover = new GameObject("A third");
                Assert.That(EditorSceneManager.SaveScene(a, aPath), Is.True);

                var b = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                // SetActiveScene may return false for a fresh unnamed
                // additive Scene in EditMode. Use the already-proven explicit
                // fixture placement path, then assert the actual Scene.
                var bFirst = new GameObject("B first");
                if (bFirst.scene != b) SceneManager.MoveGameObjectToScene(bFirst, b);
                var twin = new GameObject("Same name");
                if (twin.scene != b) SceneManager.MoveGameObjectToScene(twin, b);
                Assert.That(bFirst.scene, Is.EqualTo(b));
                Assert.That(twin.scene, Is.EqualTo(b));
                twin.transform.position = twinPosition;
                Assert.That(EditorSceneManager.SaveScene(b, bPath), Is.True);
                var aIds = new[] { aFirst, aSecond, mover }.Select(obj => GlobalObjectId.GetGlobalObjectIdSlow(obj)).ToArray();
                var bIds = new[] { bFirst, twin }.Select(obj => GlobalObjectId.GetGlobalObjectIdSlow(obj)).ToArray();
                Assert.That(aIds.All(id => id.assetGUID.ToString() == AssetDatabase.AssetPathToGUID(aPath) && id.targetObjectId != 0UL), Is.True);
                Assert.That(bIds.All(id => id.assetGUID.ToString() == AssetDatabase.AssetPathToGUID(bPath) && id.targetObjectId != 0UL), Is.True);
                Assert.That(aIds.Distinct().Count(), Is.EqualTo(3));
                Assert.That(bIds.Distinct().Count(), Is.EqualTo(2));

                void Reopen()
                {
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    a = EditorSceneManager.OpenScene(aPath, OpenSceneMode.Single);
                    b = EditorSceneManager.OpenScene(bPath, OpenSceneMode.Additive);
                }

                GameObject Resolve(GlobalObjectId id)
                {
                    var obj = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id) as GameObject;
                    Assert.That(obj, Is.Not.Null, id.ToString());
                    Assert.That(GlobalObjectId.GetGlobalObjectIdSlow(obj), Is.EqualTo(id));
                    Assert.That(obj.transform.childCount, Is.Zero);
                    Assert.That(obj.GetComponents<Component>(), Has.Length.EqualTo(1));
                    return obj;
                }

                Reopen();
                var source = aIds.Select(Resolve).ToArray();
                var destination = bIds.Select(Resolve).ToArray();
                Assert.That(a.GetRootGameObjects(), Is.EqualTo(source));
                Assert.That(b.GetRootGameObjects(), Is.EqualTo(destination));
                // Choose the positive control only from the fixture's actual
                // saved identities. Three distinct source numbers and two
                // destination numbers guarantee at least one non-colliding
                // candidate. Unity has assigned the last two A numbers to B
                // in both LTS runs; creation order alone is not a proof.
                var candidateIndex = Array.FindIndex(aIds,
                    candidate => bIds.All(id => id.targetObjectId != candidate.targetObjectId));
                Assert.That(candidateIndex, Is.GreaterThanOrEqualTo(0));
                var chosen = aIds[candidateIndex];
                mover = source[candidateIndex];
                mover.name = "Same name";
                mover.transform.position = moverPosition;
                mover.transform.SetAsLastSibling();
                EditorSceneManager.MarkSceneDirty(a);
                Assert.That(EditorSceneManager.SaveScene(a), Is.True);
                aIds = aIds.Where(id => !id.Equals(chosen)).Concat(new[] { chosen }).ToArray();
                Reopen();
                source = aIds.Select(Resolve).ToArray();
                destination = bIds.Select(Resolve).ToArray();
                Assert.That(a.GetRootGameObjects(), Is.EqualTo(source));
                Assert.That(b.GetRootGameObjects(), Is.EqualTo(destination));
                mover = source[2];
                twin = destination[1];
                Assert.That(mover.name, Is.EqualTo(twin.name));
                Assert.That(mover.transform.position, Is.EqualTo(moverPosition));
                Assert.That(twin.transform.position, Is.EqualTo(twinPosition));
                TestContext.WriteLine("Native noncollision initial A=" + string.Join(",", aIds.Select(id => id.ToString())) +
                    " B=" + string.Join(",", bIds.Select(id => id.ToString())));
                Assert.That(bIds.All(id => id.targetObjectId != aIds[2].targetObjectId), Is.True,
                    "This positive fixture must start with distinct destination local IDs.");

                var liveObjects = source.Concat(destination).ToArray();
                var entities = liveObjects.Select(obj => obj.GetEntityId()).ToArray();
                SceneManager.MoveGameObjectToScene(mover, b);
                Assert.That(a.GetRootGameObjects(), Is.EqualTo(source.Take(2).ToArray()));
                Assert.That(b.GetRootGameObjects(), Is.EqualTo(destination.Concat(new[] { mover }).ToArray()));
                Assert.That(EditorSceneManager.SaveScene(a), Is.True);
                Assert.That(EditorSceneManager.SaveScene(b), Is.True);
                Assert.That(liveObjects.Select(obj => obj.GetEntityId()).ToArray(), Is.EqualTo(entities));
                var liveIds = liveObjects.Select(obj => GlobalObjectId.GetGlobalObjectIdSlow(obj)).ToArray();
                TestContext.WriteLine("Native noncollision after save=" + string.Join(",", liveIds.Select(id => id.ToString())));
                Assert.That(liveIds[0], Is.EqualTo(aIds[0]));
                Assert.That(liveIds[1], Is.EqualTo(aIds[1]));
                Assert.That(liveIds[3], Is.EqualTo(bIds[0]));
                Assert.That(liveIds[4], Is.EqualTo(bIds[1]));

                Reopen();
                var aRoots = a.GetRootGameObjects();
                var bRoots = b.GetRootGameObjects();
                Assert.That(aRoots, Is.EqualTo(aIds.Take(2).Select(Resolve).ToArray()));
                Assert.That(bRoots.Length, Is.EqualTo(3));
                Assert.That(bRoots.Take(2).ToArray(), Is.EqualTo(bIds.Select(Resolve).ToArray()));
                // Authored order/pose identify the known fixture root only;
                // product identity resolution must not use either heuristic.
                mover = bRoots[2];
                Assert.That(mover.transform.position, Is.EqualTo(moverPosition));
                var movedId = GlobalObjectId.GetGlobalObjectIdSlow(mover);
                Assert.That(movedId.assetGUID.ToString(), Is.EqualTo(AssetDatabase.AssetPathToGUID(bPath)));
                Assert.That(movedId.targetObjectId, Is.Not.EqualTo(0UL));
                Assert.That(bIds.Contains(movedId), Is.False);
                Assert.That(Resolve(movedId), Is.SameAs(mover));
                Assert.That(GlobalObjectId.GlobalObjectIdentifierToObjectSlow(aIds[2]), Is.Null);
                Assert.That(Resolve(bIds[1]).transform.position, Is.EqualTo(twinPosition));
                TestContext.WriteLine("Native noncollision saved moved=" + movedId +
                    " liveMatchesSaved=" + liveIds[2].Equals(movedId));

                mover.transform.position = laterPosition;
                EditorSceneManager.MarkSceneDirty(b);
                Assert.That(EditorSceneManager.SaveScene(b), Is.True);
                Reopen();
                Assert.That(a.GetRootGameObjects(), Is.EqualTo(aIds.Take(2).Select(Resolve).ToArray()));
                Assert.That(b.GetRootGameObjects(), Is.EqualTo(bIds.Concat(new[] { movedId }).Select(Resolve).ToArray()));
                Assert.That(Resolve(movedId).transform.position, Is.EqualTo(laterPosition));
                Assert.That(Resolve(bIds[1]).transform.position, Is.EqualTo(twinPosition));
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(aPath);
                AssetDatabase.DeleteAsset(bPath);
                if (AssetDatabase.IsValidFolder(TemporaryFolder) &&
                    AssetDatabase.FindAssets(string.Empty, new[] { TemporaryFolder }).Length == 0)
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
