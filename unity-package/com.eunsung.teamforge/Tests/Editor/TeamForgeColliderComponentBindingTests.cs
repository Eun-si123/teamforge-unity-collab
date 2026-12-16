using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeColliderComponentBindingTests
    {
        private const string Folder = "Assets/__TeamForgeColliderBindingTests";
        private const string CacheKey = "EunSung.TeamForge.ColliderBindings.State.v1.";
        private const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;
        private readonly List<string> ownedContexts = new List<string>();
        private readonly Dictionary<FieldInfo, object> savedFields = new Dictionary<FieldInfo, object>();
        private readonly List<DictionaryEntry> savedBindings = new List<DictionaryEntry>();
        private Scene previousActive;
        private Scene scene;
        private string scenePath, sceneId, projectId, sessionId, projectUuid, epoch;
        private GameObject owner;
        private BoxCollider initial;
        private bool started;
        private bool replacedEmptyUntitledScene;

        [SetUp]
        public void SetUp()
        {
            if (TeamForgeConnectionService.State != TeamForgeConnectionState.Disconnected)
                Assert.Ignore("Binding fixtures require a disconnected Editor; the live collaboration was preserved.");
            for (var index = 0; index < SceneManager.sceneCount; index++)
                if (SceneManager.GetSceneAt(index).isDirty)
                    Assert.Ignore("Binding fixtures require clean open Scenes; unsaved user work was preserved.");
            foreach (var field in typeof(TeamForgeColliderComponentBindings).GetFields(PrivateStatic))
                if (!field.IsInitOnly && !field.IsLiteral) savedFields[field] = field.GetValue(null);
            foreach (DictionaryEntry entry in BindingMap()) savedBindings.Add(entry);
            started = true;
            TeamForgeColliderComponentBindings.ClearContext();
            previousActive = SceneManager.GetActiveScene();
            // Unity cannot open an additive Scene while an untitled Scene is
            // loaded. An automated batch Editor can replace its clean test
            // Scenes; interactive Editors may replace only one empty untitled Scene.
            // In particular, never discard a user's nonempty local Scene.
            var isolatedBatchEditor = Application.isBatchMode;
            var hasUntitled = false;
            for (var index = 0; index < SceneManager.sceneCount; index++)
                if (string.IsNullOrEmpty(SceneManager.GetSceneAt(index).path)) hasUntitled = true;
            replacedEmptyUntitledScene = hasUntitled && (isolatedBatchEditor ||
                (SceneManager.sceneCount == 1 && previousActive.IsValid() &&
                 previousActive.GetRootGameObjects().Length == 0));
            if (hasUntitled && !replacedEmptyUntitledScene)
                Assert.Ignore("Binding fixtures preserve nonempty or multi-Scene untitled Editor state.");
            if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets", "__TeamForgeColliderBindingTests");
            scenePath = Folder + "/" + Guid.NewGuid().ToString("N") + ".unity";
            scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene,
                replacedEmptyUntitledScene ? NewSceneMode.Single : NewSceneMode.Additive);
            SceneManager.SetActiveScene(scene);
            owner = new GameObject("Exact runtime Collider owner");
            initial = owner.AddComponent<BoxCollider>();
            Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
            sceneId = AssetDatabase.AssetPathToGUID(scenePath);
            projectId = "binding-project-" + Guid.NewGuid().ToString("N");
            sessionId = "binding-session-" + Guid.NewGuid().ToString("N");
            projectUuid = Guid.NewGuid().ToString("D"); epoch = Guid.NewGuid().ToString("D");
            SetContext();
        }

        [TearDown]
        public void TearDown()
        {
            if (!started) return;
            try
            {
                TeamForgeColliderComponentBindings.ClearContext();
                if (replacedEmptyUntitledScene)
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                else
                {
                    if (scene.IsValid() && scene.isLoaded) EditorSceneManager.CloseScene(scene, true);
                    if (previousActive.IsValid() && previousActive.isLoaded) SceneManager.SetActiveScene(previousActive);
                }
                if (!string.IsNullOrEmpty(scenePath)) AssetDatabase.DeleteAsset(scenePath);
                if (AssetDatabase.IsValidFolder(Folder) && AssetDatabase.FindAssets(string.Empty, new[] { Folder }).Length == 0)
                    AssetDatabase.DeleteAsset(Folder);
                foreach (var identity in ownedContexts)
                {
                    SessionState.EraseString(CacheKey + identity);
                    var path = CachePath(identity);
                    if (File.Exists(path)) File.Delete(path);
                    else if (Directory.Exists(path)) Directory.Delete(path);
                }
            }
            finally
            {
                BindingMap().Clear();
                foreach (var entry in savedBindings) BindingMap().Add(entry.Key, entry.Value);
                foreach (var pair in savedFields) pair.Key.SetValue(null, pair.Value);
                started = false; ownedContexts.Clear(); savedFields.Clear(); savedBindings.Clear();
            }
        }

        [Test]
        public void TestLabRequiresExactMembershipEvenForZeroOrOneSharedCollider()
        {
            string Compare(params TeamForgeColliderComponentCatalogRow[] rows) =>
                TeamForgeEditComparisonWindow.CatalogColliderFingerprint(owner.GetComponents<Collider>(), rows);
            var row = LogicalRow();
            row.componentId = GlobalObjectId.GetGlobalObjectIdSlow(initial).ToString();
            var value = TeamForgeEditComparisonWindow.ColliderFingerprint(owner);
            Assert.That(value, Is.Not.EqualTo("-"));
            Assert.That(Compare(row), Is.EqualTo(value), "An exact saved target keeps the existing value digest.");
            Assert.That(Compare(), Is.EqualTo("-"), "An unshared local add is not an observed edit.");

            UnityEngine.Object.DestroyImmediate(initial);
            Assert.That(Compare(row), Is.EqualTo("-"), "A missing live component is not a confirmed removal.");
            Assert.That(Compare(), Is.EqualTo(TeamForgeEditComparison.Fingerprint("none")));

            var logical = LogicalRow();
            var shared = owner.AddComponent<BoxCollider>();
            Assert.That(TeamForgeColliderComponentBindings.TryBind(logical, shared, out var error), Is.True, error);
            Assert.That(Compare(logical), Is.EqualTo(value));
            var wrongType = logical.Copy();
            wrongType.typeName = "UnityEngine.SphereCollider";
            Assert.That(Compare(wrongType), Is.EqualTo("-"));
            UnityEngine.Object.DestroyImmediate(shared);
            owner.AddComponent<BoxCollider>();
            Assert.That(TeamForgeEditComparisonWindow.ColliderFingerprint(owner), Is.EqualTo(value));
            Assert.That(Compare(logical), Is.EqualTo("-"), "A same-value replacement is not the bound instance.");
        }

        [Test]
        public void SameTypeLogicalComponentsKeepDistinctCanonicalIdsDuringDirtyPropertyEdits()
        {
            var first = owner.AddComponent<BoxCollider>();
            var second = owner.AddComponent<BoxCollider>();
            var a = LogicalRow(); var b = LogicalRow();
            Assert.That(TeamForgeColliderComponentBindings.TryBind(a, first, out var error), Is.True, error);
            Assert.That(TeamForgeColliderComponentBindings.TryBind(b, second, out error), Is.True, error);
            var center = Property(a);
            Assert.That(TeamForgeColliderProperty.TryRead(center, out var actual, out error), Is.True, error);
            Assert.That(actual.ComponentId, Is.EqualTo(a.componentId));
            Assert.That(TeamForgeColliderProperty.TryApply(actual, actual.WithValue(new Vector3(3f, 4f, 5f)), out error), Is.True, error);
            Assert.That(first.center, Is.EqualTo(new Vector3(3f, 4f, 5f)));
            Assert.That(second.center, Is.EqualTo(Vector3.zero));
            Assert.That(initial.center, Is.EqualTo(Vector3.zero), "An unbound local/saved sibling is never adopted by type or index.");
            Assert.That(TeamForgeColliderComponentBindings.TryBind(LogicalRow(), first, out error), Is.False,
                "One native Component cannot acquire a second canonical runtime identity.");
            Assert.That(TeamForgeColliderComponentBindings.TryBind(a, second, out error), Is.False,
                "An existing canonical identity cannot be rebound to a different live sibling.");
        }

        [Test]
        public void EachBindChecksTheIncomingSavedAliasAgainstEverySibling()
        {
            var sibling = owner.AddComponent<BoxCollider>();
            var fresh = owner.AddComponent<BoxCollider>();
            Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
            var first = LogicalRow(); var second = LogicalRow(); var third = LogicalRow();
            Assert.That(TeamForgeColliderComponentBindings.TryBind(first, initial, out var error), Is.True, error);
            Assert.That(TeamForgeColliderComponentBindings.TryBind(second, sibling, out error), Is.True, error);
            Assert.That(TeamForgeColliderComponentBindings.TryBind(third, sibling, out error), Is.False);
            Assert.That(error, Does.Contain("native Collider"));

            // Simulate a different Editor process: old EntityIds cannot
            // establish a duplicate. Only the saved file ID can reject it.
            typeof(TeamForgeColliderComponentBindings).GetField("processNonce", PrivateStatic)
                .SetValue(null, Guid.NewGuid().ToString("N"));
            foreach (var existing in new[] { initial, sibling })
            {
                Assert.That(TeamForgeColliderComponentBindings.TryBind(third, existing, out error), Is.False);
                Assert.That(error, Does.Contain("saved Collider alias"));
                Assert.That(TeamForgeColliderComponentBindings.HasBinding(third), Is.False);
            }
            Assert.That(TeamForgeColliderComponentBindings.TryBind(third, fresh, out error), Is.True, error);
            Assert.That(Resolve(first, out var a), Is.True);
            Assert.That(Resolve(second, out var b), Is.True);
            Assert.That(Resolve(third, out var c), Is.True);
            Assert.That(a, Is.SameAs(initial));
            Assert.That(b, Is.SameAs(sibling));
            Assert.That(c, Is.SameAs(fresh));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SavedAliasesResolveExactLogicalComponentsAfterSceneReopenAndDiskReload(bool durableRestart)
        {
            var durableSessionId = Guid.NewGuid().ToString("D");
            if (durableRestart) SetDurableContext(durableSessionId);
            var first = owner.AddComponent<BoxCollider>(); first.center = new Vector3(1f, 2f, 3f);
            var second = owner.AddComponent<BoxCollider>(); second.center = new Vector3(7f, 8f, 9f);
            var a = LogicalRow(); var b = LogicalRow();
            Assert.That(TeamForgeColliderComponentBindings.TryBind(a, first, out var error), Is.True, error);
            Assert.That(TeamForgeColliderComponentBindings.TryBind(b, second, out error), Is.True, error);
            Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
            Assert.That(TeamForgeColliderComponentBindings.RefreshSavedBindings(out error), Is.True, error);
            var identity = TeamForgeColliderComponentBindings.ContextIdentity;
            Assert.That(File.Exists(CachePath(identity)), Is.True);
            TeamForgeColliderComponentBindings.ClearContext();
            SessionState.EraseString(CacheKey + identity); // Exercise the bounded on-disk loader, not the session fast path.
            if (replacedEmptyUntitledScene)
            {
                // A replacement fixture Scene is the only loaded Scene.
                // Unity refuses CloseScene(lastScene), so reopen it in
                // Single mode to destroy the original native instances.
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            }
            else
            {
                EditorSceneManager.CloseScene(scene, true);
                scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
            }
            SceneManager.SetActiveScene(scene);
            if (durableRestart)
            {
                epoch = Guid.NewGuid().ToString("D");
                SetDurableContext(durableSessionId);
                Assert.That(TeamForgeColliderComponentBindings.ContextIdentity, Is.EqualTo(identity),
                    "A new authority epoch retains aliases only for the same verified durable Session.");
            }
            else SetContext();
            Assert.That(first == null && second == null, Is.True);
            Assert.That(Resolve(a, out var restoredA), Is.True);
            Assert.That(Resolve(b, out var restoredB), Is.True);
            Assert.That(restoredA, Is.Not.SameAs(restoredB));
            Assert.That(((BoxCollider)restoredA).center, Is.EqualTo(new Vector3(1f, 2f, 3f)));
            Assert.That(((BoxCollider)restoredB).center, Is.EqualTo(new Vector3(7f, 8f, 9f)));
            Assert.That(TeamForgeColliderProperty.TryRead(Property(a), out var actual, out error), Is.True, error);
            Assert.That(actual.ComponentId, Is.EqualTo(a.componentId), "Saving never substitutes a peer-local file ID on the wire.");
        }

        [Test]
        public void DurableAliasesCannotCrossStableSessionOrProjectSessionBoundaries()
        {
            var durableSessionId = Guid.NewGuid().ToString("D");
            SetDurableContext(durableSessionId);
            var native = owner.AddComponent<BoxCollider>(); var row = LogicalRow();
            Assert.That(TeamForgeColliderComponentBindings.TryBind(row, native, out var error), Is.True, error);
            Assert.That(TeamForgeColliderComponentBindings.RefreshSavedBindings(out error), Is.True, error);
            var identity = TeamForgeColliderComponentBindings.ContextIdentity;
            SetDurableContext(Guid.NewGuid().ToString("D"));
            Assert.That(TeamForgeColliderComponentBindings.ContextIdentity, Is.Not.EqualTo(identity));
            Assert.That(Resolve(row, out _), Is.False);
            Assert.That(TeamForgeColliderComponentBindings.SetDurableContext(projectId, sessionId + "-other", projectUuid,
                sceneId, epoch, durableSessionId, out error), Is.True, error);
            RememberContext();
            Assert.That(Resolve(row, out _), Is.False);
            Assert.That(TeamForgeColliderComponentBindings.SetDurableContext(projectId, sessionId, Guid.NewGuid().ToString("D"),
                sceneId, epoch, durableSessionId, out error), Is.True, error);
            RememberContext();
            Assert.That(Resolve(row, out _), Is.False);
            epoch = Guid.NewGuid().ToString("D");
            SetDurableContext(durableSessionId);
            Assert.That(Resolve(row, out var restored), Is.True);
            Assert.That(restored, Is.SameAs(native), "An unsaved accepted target is recovered by its exact validated local alias.");
        }

        [Test]
        public void SessionCheckpointRecoversAnUnsavedNativeBindingAcrossManagedStateReload()
        {
            var native = owner.AddComponent<BoxCollider>();
            var row = LogicalRow();
            Assert.That(TeamForgeColliderComponentBindings.TryBind(row, native, out var error), Is.True, error);
            Assert.That(TeamForgeColliderComponentBindings.RefreshSavedBindings(out error), Is.True, error);
            var entity = native.GetEntityId();
            TeamForgeColliderComponentBindings.ClearContext();
            SetContext();
            Assert.That(Resolve(row, out var restored), Is.True);
            Assert.That(restored.GetEntityId(), Is.EqualTo(entity));
            Assert.That(restored, Is.SameAs(native));
        }

        [Test]
        public void RemovedIdentityCannotBeReadOrRetargetedButExactApprovedRestoreCanReuseItsAlias()
        {
            var native = owner.AddComponent<BoxCollider>();
            var row = LogicalRow();
            Assert.That(TeamForgeColliderComponentBindings.TryBind(row, native, out var error), Is.True, error);
            Assert.That(TeamForgeColliderComponentBindings.Forget(row, out error), Is.True, error);
            Assert.That(Resolve(row, out _), Is.False);
            Assert.That(TeamForgeColliderComponentBindings.TryResolveForRemoval(row, out var removed, out error), Is.True, error);
            Assert.That(removed, Is.SameAs(native));
            var wrongType = row.Copy(); wrongType.typeName = "UnityEngine.SphereCollider";
            Assert.That(TeamForgeColliderComponentBindings.CanCreateMissing(wrongType, out error), Is.False);
            Assert.That(TeamForgeColliderComponentBindings.TryBind(wrongType, owner.AddComponent<SphereCollider>(), out error), Is.False);
            Assert.That(TeamForgeColliderComponentBindings.TryBind(row, native, out error), Is.True, error);
            Assert.That(Resolve(row, out var restored), Is.True);
            Assert.That(restored, Is.SameAs(native));
        }

        [Test]
        public void AnotherSessionOrEpochCannotReuseLogicalAliasesAndM1KeepsItsStrictSavedLookup()
        {
            var row = LogicalRow(); var native = owner.AddComponent<BoxCollider>();
            Assert.That(TeamForgeColliderComponentBindings.TryBind(row, native, out var error), Is.True, error);
            Assert.That(TeamForgeColliderComponentBindings.RefreshSavedBindings(out error), Is.True, error);
            Assert.That(TeamForgeColliderComponentBindings.SetContext(projectId, sessionId + "-other", projectUuid,
                sceneId, epoch, out error), Is.True, error);
            RememberContext();
            Assert.That(Resolve(row, out _), Is.False);
            Assert.That(TeamForgeColliderComponentBindings.SetContext(projectId, sessionId, projectUuid,
                sceneId, Guid.NewGuid().ToString("D"), out error), Is.True, error);
            RememberContext();
            Assert.That(Resolve(row, out _), Is.False);
            TeamForgeColliderComponentBindings.ClearContext();
            Assert.That(Resolve(row, out _), Is.False);
            Assert.That(TeamForgeWp6ComponentIdentity.TryCapture(initial, out var saved, out error), Is.True, error);
            Assert.That(TeamForgeColliderComponentBindings.TryResolve(saved.SceneId, saved.ObjectId, saved.ComponentId,
                saved.TypeName, out var legacy, out error), Is.True, error);
            Assert.That(legacy, Is.SameAs(initial));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CorruptOrOversizedCacheFailsClosedAndExplicitRetryLoadsOnlyTheRepairedExactCache(bool oversized)
        {
            var row = LogicalRow(); var native = owner.AddComponent<BoxCollider>();
            Assert.That(TeamForgeColliderComponentBindings.TryBind(row, native, out var error), Is.True, error);
            Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
            Assert.That(TeamForgeColliderComponentBindings.RefreshSavedBindings(out error), Is.True, error);
            var identity = TeamForgeColliderComponentBindings.ContextIdentity;
            var path = CachePath(identity); var valid = File.ReadAllBytes(path);
            TeamForgeColliderComponentBindings.ClearContext(); SessionState.EraseString(CacheKey + identity);
            if (oversized) { using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write)) stream.SetLength(2 * 1024 * 1024 + 1); }
            else File.WriteAllText(path, "{\"payload\":\"truncated\",\"checksum\":\"invalid\"}");
            Assert.That(TeamForgeColliderComponentBindings.SetContext(projectId, sessionId, projectUuid, sceneId, epoch, out error), Is.False);
            Assert.That(TeamForgeColliderComponentBindings.IsActiveFor(sceneId), Is.False);
            Assert.That(Resolve(row, out _), Is.False);
            Assert.That(TeamForgeColliderComponentBindings.SetContext(projectId, sessionId, projectUuid, sceneId, epoch, out error), Is.False,
                "Repeating Join cannot turn an unreadable cache into accepted empty aliases.");
            Assert.That(native != null, Is.True);
            File.WriteAllBytes(path, valid);
            Assert.That(TeamForgeColliderComponentBindings.SetContext(projectId, sessionId, projectUuid, sceneId, epoch, out error), Is.True, error);
            Assert.That(Resolve(row, out var restored), Is.True);
            Assert.That(restored, Is.SameAs(native));
        }

        [Test]
        public void FailedDiskCheckpointKeepsTheNewestExactAliasForManagedReload()
        {
            var row = LogicalRow(); var native = owner.AddComponent<BoxCollider>();
            Assert.That(TeamForgeColliderComponentBindings.TryBind(row, native, out var error), Is.True, error);
            Assert.That(TeamForgeColliderComponentBindings.RefreshSavedBindings(out error), Is.True, error);
            var identity = TeamForgeColliderComponentBindings.ContextIdentity;
            var path = CachePath(identity);
            File.Delete(path); Directory.CreateDirectory(path); // Deterministic atomic-replace failure on every OS.
            Assert.That(TeamForgeColliderComponentBindings.RefreshSavedBindings(out error), Is.False);
            Assert.That(error, Does.Contain("Editor session"));
            TeamForgeColliderComponentBindings.ClearContext(); SetContext();
            Assert.That(Resolve(row, out var restored), Is.True);
            Assert.That(restored, Is.SameAs(native));
            Directory.Delete(path);
        }

        [Test]
        public void SavedComponentIdCannotMasqueradeAsItsGameObjectOwner()
        {
            Assert.That(TeamForgeWp6ComponentIdentity.TryCapture(initial, out var saved, out var error), Is.True, error);
            Assert.That(TeamForgeColliderComponentBindings.TryResolveOwner(sceneId, saved.ComponentId, out _, out _), Is.False,
                "The general ObjectIdentity convenience resolver accepts Component→owner, but structural authority must not.");
            var extra = owner.AddComponent<BoxCollider>();
            var alias = new TeamForgeColliderComponentCatalogRow { sceneId = sceneId, objectId = saved.ObjectId,
                componentId = saved.ComponentId, typeName = saved.TypeName };
            Assert.That(TeamForgeColliderComponentBindings.TryBind(alias, extra, out _), Is.False,
                "An existing saved identity must not be redirected to an unbound local sibling.");
        }

        private TeamForgeColliderComponentCatalogRow LogicalRow() => new TeamForgeColliderComponentCatalogRow
        {
            sceneId = sceneId, objectId = GlobalObjectId.GetGlobalObjectIdSlow(owner).ToString(),
            componentId = "tf:c:" + Guid.NewGuid().ToString("N"), typeName = "UnityEngine.BoxCollider", serverRevision = 1,
        };
        private static TeamForgeColliderProperty Property(TeamForgeColliderComponentCatalogRow row) =>
            new TeamForgeColliderProperty(row.sceneId, row.objectId, row.componentId, row.typeName,
                "m_Center", "vector3", false, 0f, Vector3.zero);
        private static bool Resolve(TeamForgeColliderComponentCatalogRow row, out Component component) =>
            TeamForgeColliderComponentBindings.TryResolve(row.sceneId, row.objectId, row.componentId, row.typeName, out component, out _);
        private void SetContext()
        {
            Assert.That(TeamForgeColliderComponentBindings.SetContext(projectId, sessionId, projectUuid, sceneId, epoch, out var error), Is.True, error);
            RememberContext();
        }
        private void SetDurableContext(string durableSessionId)
        {
            Assert.That(TeamForgeColliderComponentBindings.SetDurableContext(projectId, sessionId, projectUuid,
                sceneId, epoch, durableSessionId, out var error), Is.True, error);
            RememberContext();
        }
        private void RememberContext()
        {
            var identity = TeamForgeColliderComponentBindings.ContextIdentity;
            if (!ownedContexts.Contains(identity)) ownedContexts.Add(identity);
        }
        private static IDictionary BindingMap() => (IDictionary)typeof(TeamForgeColliderComponentBindings).GetField("Bindings", PrivateStatic).GetValue(null);
        private static string CachePath(string identity) => Path.Combine(Directory.GetParent(Application.dataPath).FullName,
            "Library", "TeamForge", "ColliderBindings", identity + ".json");
    }
}
