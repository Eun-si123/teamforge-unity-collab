using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge.Tests
{
    // Compiling scripts forgets all but the Scene, while teammates go on (#1143).
    public sealed partial class TeamForgeHierarchySceneLifecycleTests
    {
        [Test]
        public void WhatBothDidAroundCompilingIsMerged()
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            using (new KnownSession())
            {
                var root = scenario.FirstRoot;
                var child = root.transform.GetChild(0).gameObject;
                var crate = MadeByTeammate(scenario, "Crate", 1, out var crateId);
                var box = MadeByTeammate(scenario, "Box", 2, out var boxId);
                var old = MadeByTeammate(scenario, "Old", 3, out var oldId);
                child.name = "My child";
                Object.DestroyImmediate(box);
                var mine = new GameObject("Mine");
                mine.transform.SetParent(crate.transform, false);
                var rows = scenario.Registry.SceneSnapshot(scenario.FirstSceneId);

                Compile(scenario);
                Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(crate, out var again) && again == crateId, Is.True,
                    "an object that was never saved is found again");
                Rename(rows, scenario.FirstRootId, "Their root");
                Rename(rows, crateId, "Heavy crate");
                rows.RemoveAll(row => row.ObjectId == oldId);
                rows.Add(new TeamForgeHierarchyState
                {
                    SceneId = scenario.FirstSceneId, ObjectId = "tf:" + Guid.NewGuid().ToString("N"), Name = "Theirs", ParentObjectId = scenario.FirstRootId,
                    SiblingIndex = 3, Transform = new TeamForgeTransformState(), ActiveState = TeamForgeHierarchyState.Active, Tag = "Untagged",
                    CreatedRevision = 9, HierarchyRevision = 9,
                });
                Reconnect(scenario, rows, oldId);

                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(root.name, Is.EqualTo("Their root"));
                Assert.That(crate.name, Is.EqualTo("Heavy crate"));
                Assert.That(old == null, Is.True);
                Assert.That(root.transform.Find("Theirs"), Is.Not.Null);
                Assert.That(child.name, Is.EqualTo("My child"));
                Assert.That(root.transform.Find("Box"), Is.Null, "what was deleted here stays deleted");
                Assert.That(mine.transform.parent, Is.EqualTo(crate.transform));
                Assert.That(root.transform.childCount, Is.EqualTo(3));
                scenario.Update();
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), TeamForgeHierarchySyncService.Status);
                Assert.That(scenario.SentOperations[0].kind, Is.EqualTo("delete_object"));
                Assert.That(scenario.SentOperations[0].objectId, Is.EqualTo(boxId));
            }
        }

        // Play Mode ends with other objects in the same places. Where they are
        // not in the same places, nobody can tell which is which.
        [TestCase("Crate")]
        [TestCase("Not the crate")]
        public void AnObjectNeverSavedIsFoundAgainAfterPlayModeByItsPlace(string name)
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            using (new KnownSession())
            {
                var before = MadeByTeammate(scenario, "Crate", 1, out var crateId);
                var rows = scenario.Registry.SceneSnapshot(scenario.FirstSceneId);
                GameObject crate = null;
                Compile(scenario, () =>
                {
                    Object.DestroyImmediate(before);
                    crate = new GameObject(name);
                    crate.transform.SetParent(scenario.FirstRoot.transform, false);
                });
                Rename(rows, crateId, "Heavy crate");
                Reconnect(scenario, rows);

                Assert.That(crate != null, Is.True);
                Assert.That(scenario.FirstRoot.transform.childCount, Is.EqualTo(2), "neither deleted nor made twice");
                if (name == "Crate")
                {
                    Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                    Assert.That(crate.name, Is.EqualTo("Heavy crate"));
                    return;
                }
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("unsaved local object"));
                Assert.That(crate.name, Is.EqualTo(name));
            }
        }

        [Test]
        public void NothingIsMergedIntoASceneThatWasOpenedAgain()
        {
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            using (new KnownSession())
            {
                scenario.FirstRoot.name = "Mine";
                Compile(scenario);
                Assert.That(KnownSession.SceneIds, Is.EquivalentTo(new[] { scenario.FirstSceneId }));
                EditorSceneManager.OpenScene(scenario.FirstRoot.scene.path, OpenSceneMode.Single);
                Assert.That(KnownSession.SceneIds, Is.Empty);
            }
        }

        [Test]
        public void NothingIsMergedWithAnotherSession()
        {
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            using (new KnownSession("another"))
            {
                scenario.FirstRoot.name = "Mine";
                EditorSceneManager.MarkSceneDirty(scenario.FirstRoot.scene);
                var rows = scenario.Registry.SceneSnapshot(scenario.FirstSceneId);
                Compile(scenario);
                Rename(rows, scenario.FirstRootId, "Theirs");
                Reconnect(scenario, rows);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.False);
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("unsaved"));
                Assert.That(scenario.FirstRoot.name, Is.EqualTo("Mine"));
            }
        }

        // The deletion waited for the teammate who had it selected.
        [Test]
        public void WhatATeammateDidToADeletedObjectIsThereWhenItIsUndoneAfterCompiling()
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            using (new KnownSession())
            {
                TeammateSelects(scenario.FirstSceneId, scenario.FirstChildId);
                Undo.IncrementCurrentGroup();
                Undo.DestroyObjectImmediate(scenario.FirstRoot.transform.GetChild(0).gameObject);
                ScanLocalChanges(scenario);
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstChildId, out var renamed), Is.True);
                renamed.Name = "Theirs";
                scenario.ReceiveTeammateChange("rename_object", scenario.FirstChildId, renamed);
                TeammateCreates(scenario, "Nail", scenario.FirstChildId, 0);
                var rows = scenario.Registry.SceneSnapshot(scenario.FirstSceneId);

                Compile(scenario);
                Undo.PerformUndo();
                Reconnect(scenario, rows);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                Assert.That(ChildNames(scenario.FirstRoot.transform), Is.EqualTo("Theirs"));
                Assert.That(ChildNames(scenario.FirstRoot.transform.GetChild(0)), Is.EqualTo("Nail"));
                scenario.Update();
                Assert.That(scenario.SentOperations, Is.Empty, "Nothing is deleted, and no name is put back.");
            }
        }

        // Play Mode ends with another object in its place.
        [TestCase(false)]
        [TestCase(true)]
        public void AnObjectInAnUnsharedSceneIsNotDeletedForTeammatesAfterCompiling(bool replaced)
        {
            using (new NegotiatedCapability("HierarchyActiveStateAvailable"))
            using (new NegotiatedCapability("HierarchyObjectSettingsAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            using (new KnownSession())
            {
                var crate = MadeByTeammate(scenario, "Crate", 1, out _);
                var elsewhere = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                crate.transform.SetParent(null, false);
                SceneManager.MoveGameObjectToScene(crate, elsewhere);
                ScanLocalChanges(scenario);
                Assert.That(scenario.SentOperations, Is.Empty, TeamForgeHierarchySyncService.Status);
                var rows = scenario.Registry.SceneSnapshot(scenario.FirstSceneId);

                Compile(scenario, () =>
                {
                    if (!replaced) return;
                    Object.DestroyImmediate(crate);
                    crate = new GameObject("Crate");
                    if (crate.scene != elsewhere) SceneManager.MoveGameObjectToScene(crate, elsewhere);
                });
                Reconnect(scenario, rows);
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, TeamForgeHierarchySyncService.Status);
                scenario.Update();
                Assert.That(scenario.SentOperations, Is.Empty, "Teammates keep it.");
                Assert.That(crate != null && crate.scene == elsewhere, Is.True);
                Assert.That(scenario.FirstRoot.transform.childCount, Is.EqualTo(1));
            }
        }

        // The Session was never told about this Rigidbody, which is no edit. So it is in one
        // where Components have no edits of their own.
        [Test]
        public void AValueTheSessionDoesNotKnowIsNoEditAfterCompiling()
        {
            using (new NegotiatedCapability("RigidbodyAvailable"))
            using (var scenario = new SceneLifecycleScenario(activeSceneOnly: true))
            using (new KnownSession())
            {
                var root = scenario.FirstRoot;
                root.AddComponent<Rigidbody>();
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var row), Is.True);
                InvokeHierarchy("RememberUnreportedValues", InvokeHierarchy("ComponentValueTypeOf", "set_rigidbody"), row, root);
                Assert.That(InvokeHierarchy("ComponentValueEditKind", row, root), Is.Null);
                Compile(scenario);
                Assert.That(InvokeHierarchy("ComponentValueEditKind", row, root), Is.Null);
                root.GetComponent<Rigidbody>().mass = 9f;
                Assert.That(InvokeHierarchy("ComponentValueEditKind", row, root), Is.EqualTo("set_rigidbody"));
            }
        }

        [Test]
        [Category("Trial")] public void TheIdentityASavedSceneHasForAnObjectIsKnownAfterCompiling()
        {
            const string key = "TeamForge.HierarchyIds.Retired";
            var registry = typeof(TeamForgeHierarchyIdentityRegistry);
            var retired = (Dictionary<string, string>)Field(registry, "RetiredByGlobal").GetValue(null);
            var before = SessionState.GetString(key, string.Empty);
            retired["Rock-in-its-file"] = "tf:rock";
            try
            {
                Invoke(registry, "KeepRetired");
                Assert.That(registry.GetMethod("LoadRetired", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null), Is.EquivalentTo(retired));
            }
            finally
            {
                retired.Remove("Rock-in-its-file");
                SessionState.SetString(key, before);
            }
        }

        private static GameObject MadeByTeammate(SceneLifecycleScenario scenario, string name, int siblingIndex, out string id)
        {
            ReceiveTeammateCreate(scenario, name, siblingIndex);
            var made = scenario.FirstRoot.transform.Find(name).gameObject;
            Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(made, out id), Is.True);
            return made;
        }

        private static void Rename(List<TeamForgeHierarchyState> rows, string id, string name)
        {
            var row = rows.Find(item => item.ObjectId == id);
            row.Name = name;
            row.HierarchyRevision = 9;
        }

        // Leaves what compiling does: the Scene, SessionState and the objects
        // Unity itself keeps references to.
        private static void Compile(SceneLifecycleScenario scenario, Action meanwhile = null)
        {
            var service = typeof(TeamForgeHierarchySyncService);
            InvokeHierarchy("KeepScenesForReload");
            foreach (var row in scenario.Registry.SceneSnapshot(scenario.FirstSceneId))
                if (TeamForgeHierarchyIdentityRegistry.IsLogicalId(row.ObjectId)) TeamForgeHierarchyIdentityRegistry.Forget(row.ObjectId);
            scenario.Registry.Clear();
            foreach (var name in new[] { "LocalObjectByKey", "AuthoritativeSceneIds", "KeptValuesByKey", "UnsafePrefabKeys" })
            {
                var collection = Field(service, name).GetValue(null);
                collection.GetType().GetMethod("Clear").Invoke(collection, null);
            }
            KnownSession.Clear();
            Invoke(service.GetNestedType("Held", BindingFlags.NonPublic), "Clear");
            Field(service, "_pendingOperation").SetValue(null, null);
            Field(service, "_wasConnected").SetValue(null, false);
            Field(service, "_receivedSnapshot").SetValue(null, false);
            meanwhile?.Invoke();
            InvokeHierarchy("LoadKeptScenes");
            InvokeHierarchy("RestoreKeptScenes");
        }

        private static void Reconnect(SceneLifecycleScenario scenario, List<TeamForgeHierarchyState> rows, params string[] deleted)
        {
            Field(typeof(TeamForgeConnectionService), "<ConnectionId>k__BackingField").SetValue(null, "compiled-" + Guid.NewGuid().ToString("N"));
            Invoke(typeof(TeamForgeAuthorityView), "ObserveConnection");
            InvokeHierarchy("OnConnectionChanged");
            InvokeHierarchy("HandleHierarchySnapshot", new HierarchySnapshotMessage
            {
                type = "hierarchy_snapshot", serverRevision = 10, sceneIds = new[] { scenario.FirstSceneId },
                objects = rows.ConvertAll(row => row.ToRecord()).ToArray(),
                tombstones = Array.ConvertAll(deleted, id => new TeamForgeHierarchyTombstoneRecord
                    { sceneId = scenario.FirstSceneId, objectId = id, deletedRevision = 9 }),
            });
        }

        // The Session this Editor was in, with nothing left from another test.
        private sealed class KnownSession : IDisposable
        {
            private static readonly Type Service = typeof(TeamForgeHierarchySyncService);
            private static readonly Type Shared = Service.GetNestedType("LastShared", BindingFlags.NonPublic);
            private readonly object _revision = Field(Service, "_appliedHierarchyRevision").GetValue(null);
            private readonly object _notice = Field(Service, "_hierarchyOnlyCreationNoticeIssued").GetValue(null);

            internal static HashSet<string> SceneIds => (HashSet<string>)Field(Shared, "SceneIds").GetValue(null);

            internal KnownSession(string session = null)
            {
                Clear();
                Field(Shared, "Session").SetValue(null, session ?? InvokeHierarchy("SessionOfSettings"));
            }

            internal static void Clear()
            {
                Invoke(Shared, "Clear");
                Invoke(Service.GetNestedType("PrefabLinks", BindingFlags.NonPublic), "Clear");
                ((HashSet<GameObject>)Field(Shared, "BroughtBack").GetValue(null)).Clear();
                Field(Shared, "Session").SetValue(null, string.Empty);
                Field(Service.GetNestedType("KeptScenes", BindingFlags.NonPublic), "Kept").SetValue(null, null);
            }

            public void Dispose()
            {
                Clear();
                SessionState.EraseString("TeamForge.LastShared.Kept");
                Field(Service, "_appliedHierarchyRevision").SetValue(null, _revision);
                Field(Service, "_hierarchyOnlyCreationNoticeIssued").SetValue(null, _notice);
            }
        }
    }
}
