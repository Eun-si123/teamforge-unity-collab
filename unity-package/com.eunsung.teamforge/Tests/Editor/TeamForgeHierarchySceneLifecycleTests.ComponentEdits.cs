using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace EunSung.TeamForge.Tests
{
    // Inspector values of any Component, the user's own scripts included (#1143).
    public sealed partial class TeamForgeHierarchySceneLifecycleTests
    {
        private static readonly string ProbeType =
            typeof(TeamForgeComponentEditProbe).FullName + ", " + typeof(TeamForgeComponentEditProbe).Assembly.GetName().Name;

        private static Type EditState =>
            typeof(TeamForgeHierarchySyncService).GetNestedType("ComponentEdits", System.Reflection.BindingFlags.NonPublic);

        private static TeamForgeComponentEditTracker EditTracker => (TeamForgeComponentEditTracker)Field(EditState, "Tracker").GetValue(null);

        // As Unity's event for an added or removed Component does.
        private static void NoteStructure(GameObject target) =>
            ((HashSet<GameObject>)Field(EditState, "StructureChanged").GetValue(null)).Add(target);

        private static void RecordStructure(GameObject target, SceneLifecycleScenario scenario, string objectId) =>
            ((TeamForgeComponentStructure)Field(EditState, "Structure").GetValue(null)).Record(
                (string)InvokeHierarchy("Key", scenario.FirstSceneId, objectId), target);

        // Component edits as if negotiated, with nothing left from another test.
        private sealed class ComponentEditScope : IDisposable
        {
            private readonly NegotiatedCapability _capability = new NegotiatedCapability("ComponentEditsAvailable");

            internal ComponentEditScope() => Clear();

            private static void Clear()
            {
                EditState.GetMethod("Clear", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).Invoke(null, null);
                TeamForgeDifferences.Clear();
            }

            // The time between two edits has passed.
            internal static void Wait()
            {
                Field(EditState, "NextSend").SetValue(null, 0d);
                ((Dictionary<string, double>)Field(EditState, "NotBefore").GetValue(null)).Clear();
            }

            public void Dispose()
            {
                Clear();
                _capability.Dispose();
            }
        }

        // A scan that is due goes first, and one tick does only so much.
        private static void Settle(SceneLifecycleScenario scenario)
        {
            for (var tick = 0; tick < 5; tick++) scenario.Update();
        }

        private static TeamForgeComponentValueDto Value(string path, string kind, string value) =>
            new TeamForgeComponentValueDto { path = path, kind = kind, value = value };

        private static TeamForgeComponentEditDto[] ProbeEdit(params TeamForgeComponentValueDto[] values) => new[]
            { new TeamForgeComponentEditDto { type = ProbeType, index = 0, count = 1, values = values } };

        private static void ReceiveComponentEdits(SceneLifecycleScenario scenario, params TeamForgeComponentValueDto[] values) =>
            ReceiveComponentEdits(scenario, ProbeEdit(values));

        private static void ReceiveComponentEdits(SceneLifecycleScenario scenario, TeamForgeComponentEditDto[] edits)
        {
            Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var row), Is.True);
            row.ComponentEdits = edits;
            scenario.ReceiveTeammateChange("set_component_edits", scenario.FirstRootId, row);
            Settle(scenario);
        }

        private static string[] Sent(HierarchyOperationMessage message) =>
            message.componentEdits.Single().values.Select(value => value.path + "=" + value.value).ToArray();

        [TestCase(1025, 2, 1, 3)] // Protected list in a removed item.
        [TestCase(1025, 0, 1, 1)] // Protected list remains in the retained prefix.
        [TestCase(1024, 2, 1, 1)] // Exact boundary: the tail is shareable.
        [TestCase(1025, 2, 3, 3)] // A no-op must not be refused.
        public void RemoteShrinkRespectsLocalOnlyListsInRemovedItems(int length, int locatedAt, int keep, int expected)
        {
            var owner = new GameObject("List owner");
            try
            {
                var probe = owner.AddComponent<TeamForgeComponentEditProbe>();
                for (var i = 0; i < 3; i++)
                    probe.items.Add(new TeamForgeComponentEditProbe.Item {
                        name = "item" + i, counts = Enumerable.Range(0, i == locatedAt ? length : 1).ToList()
                    });
                var tracker = new TeamForgeComponentEditTracker(_ => null, _ => null, _ => false);
                tracker.Observe(probe);
                var size = Value("items.Array.size", TeamForgeComponentEdits.Integer, keep.ToString());
                var speed = Value("speed", TeamForgeComponentEdits.Number, "7");
                var refused = tracker.Apply(probe, ProbeEdit(size, speed).Single(), _ => { });
                Assert.That(probe.items.Count, Is.EqualTo(expected));
                Assert.That(probe.speed, Is.EqualTo(7f), "independent Inspector field");
                if (locatedAt < expected) Assert.That(probe.items[locatedAt].counts, Is.EqualTo(Enumerable.Range(0, length)));
                if (expected == keep) Assert.That(refused, Is.Null);
                else Assert.That(refused.Keys, Is.EquivalentTo(new[] {size.path}));
            }
            finally { Object.DestroyImmediate(owner); }
        }

        [Test]
        public void AClassIsFollowedUntilAnotherHasItsEarlierName()
        {
            Dictionary<string, string> Scripts(params string[] pairs)
            {
                var scripts = new Dictionary<string, string>();
                for (var index = 0; index < pairs.Length; index += 2) scripts[pairs[index]] = pairs[index + 1];
                return scripts;
            }
            const string crate = "TeamForgeNoCrate, Assembly-CSharp", box = "TeamForgeNoBox, Assembly-CSharp", chest = "TeamForgeNoChest, Assembly-CSharp";
            TeamForgeScriptClasses.Note(Scripts("a", crate), Scripts("a", box));
            Assert.That(TeamForgeScriptClasses.NowCalled(crate), Is.EqualTo(box));
            TeamForgeScriptClasses.Note(Scripts("a", box), Scripts("a", chest));
            Assert.That(TeamForgeScriptClasses.NowCalled(crate), Is.EqualTo(chest));
            Assert.That(TeamForgeScriptClasses.NowCalled(box), Is.EqualTo(chest));

            // A new script takes the first name.
            TeamForgeScriptClasses.Note(Scripts("a", chest), Scripts("a", chest, "b", crate));
            Assert.That(TeamForgeScriptClasses.NowCalled(crate), Is.EqualTo(crate));
            Assert.That(TeamForgeScriptClasses.NowCalled(box), Is.EqualTo(chest));
            // And back, as when the change of the name is undone.
            TeamForgeScriptClasses.Note(Scripts("a", chest), Scripts("a", box));
            Assert.That(TeamForgeScriptClasses.NowCalled(box), Is.EqualTo(box));
            Assert.That(TeamForgeScriptClasses.NowCalled(chest), Is.EqualTo(box));
            TeamForgeScriptClasses.Note(Scripts(), Scripts("a", box, "c", chest));
        }

        [Test]
        public void AValueOnlyHereIsKnownUntilItIsNoLongerSo()
        {
            var (owner, other) = (new GameObject("Owner"), new GameObject("Not shared"));
            try
            {
                var probe = owner.AddComponent<TeamForgeComponentEditProbe>();
                var tracker = new TeamForgeComponentEditTracker(_ => null, _ => null, _ => false);
                tracker.Observe(probe);
                string Take()
                {
                    tracker.NoteChanged(probe);
                    tracker.Take(probe, out var local, out _);
                    return local;
                }
                probe.target = other;
                Assert.That(Take(), Is.EqualTo("target"));
                Assert.That(tracker.HasLocalDifference(probe), Is.True);
                probe.speed = 3f;
                Assert.That(Take(), Is.Null, "Nothing new of it stays here.");
                Assert.That(tracker.HasLocalDifference(probe), Is.True);
                probe.target = null;
                Assert.That(Take(), Is.Null);
                Assert.That(tracker.HasLocalDifference(probe), Is.False);
            }
            finally
            {
                Object.DestroyImmediate(owner);
                Object.DestroyImmediate(other);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ALocalReferenceCanBecomeSharedAfterScriptReload(bool sharedBeforeRestore)
        {
            var (owner, target) = (new GameObject("Owner"), new GameObject("Late shared target"));
            try
            {
                var probe = owner.AddComponent<TeamForgeComponentEditProbe>();
                var shared = false;
                const string id = "tf:00000000000000000000000000000042";
                string SharedId(GameObject value) => shared && value == target ? id : null;
                GameObject Resolve(string value) => shared && value == id ? target : null;
                var before = new TeamForgeComponentEditTracker(SharedId, Resolve, _ => false);
                before.Observe(probe);
                probe.target = target;
                before.NoteChanged(probe);
                Assert.That(before.Take(probe, out var local, out _), Is.Null);
                Assert.That(local, Is.EqualTo("target"));
                Assert.That(before.HasLocalDifference(probe), Is.True);
                var references = before.LocalRetryReferences(probe);
                Assert.That(references.Keys, Is.EqualTo(new[] { "target" }));
                var refused = before.RefusedValues(probe);
                var differences = before.Differences(probe);
                shared = sharedBeforeRestore;
                var after = new TeamForgeComponentEditTracker(SharedId, Resolve, _ => false);
                after.Restore(probe, false, differences, refused, references);
                if (!sharedBeforeRestore) Assert.That(after.HasLocalDifference(probe), Is.True);
                // The Coordinator still has the old empty target and an
                // independent field edited by a teammate during the reload.
                Assert.That(after.Apply(probe, ProbeEdit(Value("target", TeamForgeComponentEdits.Reference, ""),
                    Value("speed", TeamForgeComponentEdits.Number, "3")).Single(), _ => { }), Is.Null);
                Assert.That(probe.target, Is.SameAs(target));
                Assert.That(probe.speed, Is.EqualTo(3f));
                shared = true;
                after.RetryLocalValues();
                Assert.That(after.IsChanged(probe), Is.True);
                var sent = after.Take(probe, out _, out _);
                Assert.That(sent.Values.values.Select(value => value.path + "=" + value.value),
                    Is.EqualTo(new[] { "target=object:" + id }));
                Assert.That(after.HasLocalDifference(probe), Is.False);
            }
            finally
            {
                Object.DestroyImmediate(owner);
                Object.DestroyImmediate(target);
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void TrimmedReferenceRetryPreservesOnlyThePendingPath(bool reload, bool superseded)
        {
            var (owner, target, replacement) = (new GameObject("Owner"), new GameObject("Late target"), new GameObject("Teammate target"));
            var selection = Selection.objects;
            try
            {
                Selection.activeObject = null;
                var probe = owner.AddComponent<TeamForgeComponentEditProbe>();
                var shared = false;
                const string id = "tf:00000000000000000000000000000042";
                const string otherId = "tf:00000000000000000000000000000043";
                string SharedId(GameObject value) => value == replacement ? otherId : shared && value == target ? id : null;
                GameObject Resolve(string value) => value == otherId ? replacement : shared && value == id ? target : null;
                var tracker = new TeamForgeComponentEditTracker(SharedId, Resolve, _ => false);
                tracker.Observe(probe);
                probe.target = target;
                tracker.NoteChanged(probe);
                Assert.That(tracker.Take(probe, out var local, out _), Is.Null);
                Assert.That(local, Is.EqualTo("target"));

                // The exact eviction routine used when the observation cache fills.
                typeof(TeamForgeComponentEditTracker).GetMethod("Trim", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic).Invoke(tracker, null);
                Assert.That(tracker.IsKnown(probe), Is.False, "The full unselected baseline must still be evicted.");
                var refs = tracker.LocalRetryReferences(probe);
                Assert.That(refs.Keys, Is.EqualTo(new[] { "target" }));
                if (reload)
                {
                    var restored = new TeamForgeComponentEditTracker(SharedId, Resolve, _ => false);
                    restored.Restore(probe, false, tracker.Differences(probe), tracker.RefusedValues(probe), refs);
                    tracker = restored;
                }
                var incoming = ProbeEdit(Value("target", TeamForgeComponentEdits.Reference, superseded ? "object:" + otherId : ""),
                    Value("speed", TeamForgeComponentEdits.Number, "3")).Single();
                Assert.That(tracker.Apply(probe, incoming, _ => { }), Is.Null);
                Assert.That(probe.speed, Is.EqualTo(3f));
                Assert.That(probe.target, Is.SameAs(superseded ? replacement : target));
                shared = true;
                tracker.RetryLocalValues();
                var sent = tracker.Take(probe, out _, out _, shared: incoming);
                if (superseded) Assert.That(sent, Is.Null, "The newer teammate target must not be replayed over.");
                else Assert.That(sent.Values.values.Select(value => value.path + "=" + value.value), Is.EqualTo(new[] { "target=object:" + id }));
                Assert.That(tracker.LocalRetryReferences(probe), Is.Empty);
            }
            finally
            {
                Selection.objects = selection;
                Object.DestroyImmediate(owner);
                Object.DestroyImmediate(target);
                Object.DestroyImmediate(replacement);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TrimmedReferenceCanRetryWithoutAnInterveningSnapshot(bool observeBeforeRetry)
        {
            var (owner, target) = (new GameObject("Owner"), new GameObject("Late target"));
            var selection = Selection.objects;
            try
            {
                Selection.activeObject = null;
                var probe = owner.AddComponent<TeamForgeComponentEditProbe>();
                var shared = false;
                const string id = "tf:00000000000000000000000000000042";
                var tracker = new TeamForgeComponentEditTracker(value => shared && value == target ? id : null, _ => null, _ => false);
                tracker.Observe(probe);
                var incoming = ProbeEdit(TeamForgeComponentProperties.Read(probe, _ => null)
                    .Where(pair => !pair.Value.IsLocal)
                    .Select(pair => Value(pair.Key, pair.Value.Kind, pair.Value.Text)).ToArray()).Single();
                probe.target = target;
                tracker.NoteChanged(probe);
                Assert.That(tracker.Take(probe, out _, out _), Is.Null);
                typeof(TeamForgeComponentEditTracker).GetMethod("Trim", System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic).Invoke(tracker, null);
                Assert.That(tracker.IsKnown(probe), Is.False);
                shared = true;
                if (observeBeforeRetry) tracker.Observe(probe);
                tracker.RetryLocalValues();
                var sent = tracker.Take(probe, out _, out _, shared: incoming);
                Assert.That(sent.Values.values.Select(value => value.path + "=" + value.value), Is.EqualTo(new[] { "target=object:" + id }));
                tracker.PutBack(sent);
                var resent = tracker.Take(probe, out _, out _, shared: incoming);
                Assert.That(resent.Values.values.Select(value => value.path + "=" + value.value), Is.EqualTo(new[] { "target=object:" + id }));
            }
            finally
            {
                Selection.objects = selection;
                Object.DestroyImmediate(owner);
                Object.DestroyImmediate(target);
            }
        }

        // The child exists in the Scene before its shared identity is available.
        // Its identity becoming available is not a second Inspector assignment.
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void ADeferredTargetBecomingSharedDoesNotReplaceANewerSnapshot(bool evict, bool superseded)
        {
            const string saved = "TeamForge.ComponentEdits.Kept";
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var root = scenario.FirstRoot;
                var child = root.transform.GetChild(0).gameObject;
                var probe = root.AddComponent<TeamForgeComponentEditProbe>();
                RecordStructure(root, scenario, scenario.FirstRootId);
                var ownerKey = (string)InvokeHierarchy("Key", scenario.FirstSceneId, scenario.FirstRootId);
                var childKey = (string)InvokeHierarchy("Key", scenario.FirstSceneId, scenario.FirstChildId);
                var objects = (Dictionary<string, GameObject>)Field(typeof(TeamForgeHierarchySyncService), "LocalObjectByKey").GetValue(null);
                Assert.That(objects.Remove(childKey), Is.True);
                Field(EditState, "Session").SetValue(null, "session");
                try
                {
                    EditTracker.Observe(probe);
                    using (var serialized = new SerializedObject(probe))
                    {
                        serialized.FindProperty("target").objectReferenceValue = child;
                        Assert.That(serialized.ApplyModifiedProperties(), Is.True);
                    }
                    EditTracker.NoteChanged(probe);
                    Assert.That(EditTracker.Take(probe, out var local, out _), Is.Null);
                    Assert.That(local, Is.EqualTo("target"));
                    if (evict) EvictObservation(EditTracker, probe);
                    // A creation receipt woke the retry, but the Editor reloads before its next send.
                    objects[childKey] = child;
                    EditTracker.RetryLocalValues();
                    InvokeHierarchy("KeepEditsForReload");
                    var json = SessionState.GetString(saved, string.Empty);
                    Assert.That(json, Does.Contain("retryReferences"));
                    using (new ComponentEditScope())
                    {
                        var kept = Field(EditState, "Kept");
                        kept.SetValue(null, JsonUtility.FromJson(json, kept.FieldType));
                        InvokeHierarchy("RestoreKeptEdits", ownerKey, root);
                        kept.SetValue(null, null);
                        probe.title = "mine";
                        EditTracker.NoteChanged(probe);
                        ReceiveComponentEdits(scenario,
                            Value("target", "reference", superseded ? "object:" + scenario.FirstRootId : ""),
                            Value("speed", "number", "7"));
                        Assert.That(probe.target, Is.SameAs(superseded ? root : child));
                        Assert.That(probe.speed, Is.EqualTo(7f));
                        Assert.That(probe.title, Is.EqualTo("mine"));
                        Assert.That(Sent(scenario.SentOperations.Single()), Is.EquivalentTo(superseded
                            ? new[] { "title=mine" }
                            : new[] { "target=object:" + scenario.FirstChildId, "title=mine" }));
                    }
                }
                finally
                {
                    objects[childKey] = child;
                    SessionState.EraseString(saved);
                    Field(EditState, "Kept").SetValue(null, null);
                }
            }
        }

        private static void EvictObservation(TeamForgeComponentEditTracker tracker, Component component)
        {
            typeof(TeamForgeComponentEditTracker).GetMethod("Trim", System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic).Invoke(tracker, null);
            Assert.That(tracker.IsKnown(component), Is.False, "The unselected baseline must still be evicted.");
        }

        [TestCase("unchanged")]
        [TestCase("superseded")]
        [TestCase("reassigned")]
        public void DeferredRetryAfterARefusalRespectsLaterAssignments(string next)
        {
            var owner = new GameObject("Owner");
            var target = new GameObject("Deferred");
            var teammate = new GameObject("Theirs");
            var mine = new GameObject("New local assignment");
            try
            {
                var probe = owner.AddComponent<TeamForgeComponentEditProbe>();
                const string peerId = "tf:00000000000000000000000000000081";
                const string ownId = "tf:00000000000000000000000000000082";
                const string deferredId = "tf:00000000000000000000000000000083";
                var shared = false;
                string Id(GameObject obj) => obj == teammate ? peerId : obj == mine ? ownId : shared && obj == target ? deferredId : null;
                GameObject Resolve(string id) => id == peerId ? teammate : id == ownId ? mine : shared && id == deferredId ? target : null;
                var tracker = new TeamForgeComponentEditTracker(Id, Resolve, _ => false);
                tracker.Observe(probe);
                probe.target = target;
                tracker.NoteChanged(probe);
                Assert.That(tracker.Take(probe, out var local, out _), Is.Null);
                Assert.That(local, Is.EqualTo("target"));
                EvictObservation(tracker, probe);
                shared = true;
                tracker.RetryLocalValues();
                var earlier = ProbeEdit(Value("target", "reference", "")).Single();
                var sent = tracker.Take(probe, out _, out _, shared: earlier);
                Assert.That(sent.Values.values.Select(v => v.path + "=" + v.value), Is.EqualTo(new[] { "target=object:" + deferredId }));
                EvictObservation(tracker, probe);
                tracker.PutBack(sent);
                Assert.That(tracker.IsChanged(probe), Is.True);
                if (next == "reassigned")
                {
                    probe.target = mine;
                    tracker.NoteChanged(probe);
                }
                var incoming = ProbeEdit(Value("target", "reference", next == "unchanged" ? "" : "object:" + peerId),
                    Value("speed", "number", "7")).Single();
                Assert.That(tracker.Apply(probe, incoming, _ => { }), Is.Null);
                Assert.That(probe.speed, Is.EqualTo(7f));
                Assert.That(probe.target, Is.SameAs(next == "unchanged" ? target : next == "reassigned" ? mine : teammate));
                var retry = tracker.Take(probe, out _, out _, shared: incoming);
                if (next == "superseded") Assert.That(retry, Is.Null);
                else Assert.That(retry.Values.values.Select(v => v.path + "=" + v.value),
                    Is.EqualTo(new[] { next == "unchanged" ? "target=object:" + deferredId : "target=object:" + ownId }));
            }
            finally
            {
                Object.DestroyImmediate(owner);
                Object.DestroyImmediate(target);
                Object.DestroyImmediate(teammate);
                Object.DestroyImmediate(mine);
            }
        }

        [Test]
        public void ASecondLocalTargetAssignedJustBeforeReloadIsStillAnEdit()
        {
            var owner = new GameObject("Owner");
            var earlier = new GameObject("Deferred");
            var later = new GameObject("Latest local choice");
            var theirs = new GameObject("Theirs");
            const string otherId = "tf:00000000000000000000000000000073";
            const string laterId = "tf:00000000000000000000000000000074";
            var shared = false;
            string Id(GameObject obj) => obj == theirs ? otherId : shared && obj == later ? laterId : null;
            GameObject Resolve(string id) => id == otherId ? theirs : shared && id == laterId ? later : null;
            try
            {
                var probe = owner.AddComponent<TeamForgeComponentEditProbe>();
                var before = new TeamForgeComponentEditTracker(Id, Resolve, _ => false);
                before.Observe(probe);
                probe.target = earlier;
                before.NoteChanged(probe);
                Assert.That(before.Take(probe, out var local, out _), Is.Null);
                Assert.That(local, Is.EqualTo("target"));
                probe.target = later;
                before.NoteChanged(probe);
                var after = new TeamForgeComponentEditTracker(Id, Resolve, _ => false);
                after.Restore(probe, before.IsChanged(probe), before.Differences(probe),
                    before.RefusedValues(probe), before.LocalRetryReferences(probe));
                var incoming = ProbeEdit(Value("target", "reference", "object:" + otherId)).Single();
                Assert.That(after.Apply(probe, incoming, _ => { }), Is.Null);
                Assert.That(probe.target, Is.SameAs(later));
                Assert.That(after.Take(probe, out _, out _, shared: incoming), Is.Null);
                shared = true;
                after.RetryLocalValues();
                var sent = after.Take(probe, out _, out _, shared: incoming);
                Assert.That(sent.Values.values.Select(v => v.path + "=" + v.value), Is.EqualTo(new[] { "target=object:" + laterId }));
            }
            finally
            {
                Object.DestroyImmediate(owner);
                Object.DestroyImmediate(earlier);
                Object.DestroyImmediate(later);
                Object.DestroyImmediate(theirs);
            }
        }

        [TestCase(1024, false)]
        [TestCase(1025, true)]
        public void SharedInspectorEditKeepsLocalOnlyNestedListAndStillAppliesSibling(int count, bool local)
        {
            var owner = new GameObject("List owner");
            try
            {
                var probe = owner.AddComponent<TeamForgeComponentEditProbe>();
                var numbers = Enumerable.Range(0, count).ToList();
                probe.items.Add(new TeamForgeComponentEditProbe.Item { name = "item", counts = numbers });
                const string root = "items.Array.data[0].counts";
                var size = Value(root + ".Array.size", TeamForgeComponentEdits.Integer, "2");
                var first = Value(root + ".Array.data[0]", TeamForgeComponentEdits.Integer, "73");
                var speed = Value("speed", TeamForgeComponentEdits.Number, "7");
                var tracker = new TeamForgeComponentEditTracker(_ => null, _ => null, _ => false);
                tracker.Observe(probe);
                var refused = tracker.Apply(probe, ProbeEdit(size, first, speed).Single(), _ => { });
                Assert.That(probe.speed, Is.EqualTo(7f));
                if (local)
                {
                    Assert.That(probe.items[0].counts, Is.EqualTo(Enumerable.Range(0, count)));
                    Assert.That(refused.Keys, Is.EquivalentTo(new[] { size.path, first.path }));
                }
                else
                {
                    Assert.That(probe.items[0].counts, Is.EqualTo(new[] { 73, 1 }));
                    Assert.That(refused, Is.Null);
                }
            }
            finally { Object.DestroyImmediate(owner); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ComponentRemovedDuringSharedWriteIsNotReadAgain(bool mixed)
        {
            var owner = new GameObject("Owner");
            try
            {
                var probe = owner.AddComponent<TeamForgeComponentEditProbe>();
                var tracker = new TeamForgeComponentEditTracker(_ => null, _ => null, _ => false);
                tracker.Observe(probe);
                var valid = Value("speed", "number", "7");
                var row = mixed ? ProbeEdit(valid, Value("removedField", "number", "2")).Single() : ProbeEdit(valid).Single();
                var callbacks = 0;
                var refused = tracker.Apply(probe, row, component =>
                {
                    Assert.That(probe.speed, Is.EqualTo(7f));
                    callbacks++;
                    Object.DestroyImmediate(component);
                });
                Assert.That(callbacks, Is.EqualTo(1));
                Assert.That(probe == null, Is.True);
                if (mixed) Assert.That(refused.Keys, Is.EquivalentTo(new[] { "removedField" }));
                else Assert.That(refused, Is.Null);
            }
            finally { Object.DestroyImmediate(owner); }
        }

        [Test]
        public void EveryKindOfSerializedValueTravelsToAnotherComponent()
        {
            var ids = new Dictionary<string, GameObject>();
            string IdOf(GameObject target) => ids.FirstOrDefault(pair => pair.Value == target).Key;
            GameObject ObjectOf(string id) => ids.TryGetValue(id, out var found) ? found : null;
            var first = ids["tf:1"] = new GameObject("First");
            var second = ids["tf:2"] = new GameObject("Second", typeof(BoxCollider));
            try
            {
                var source = first.AddComponent<TeamForgeComponentEditProbe>();
                Assert.That(source, Is.Not.Null);
                source.speed = float.PositiveInfinity;
                source.precise = Math.PI;
                source.large = ulong.MaxValue;
                source.ready = true;
                source.title = "첫 줄\n\"quoted\" \\ {}";
                source.mood = TeamForgeComponentEditProbe.Mood.Angry;
                source.layers = -1;
                source.tint = new Color(0.1f, 0.25f, 3f, 0.5f);
                source.offset = new Vector3(1.1f, -2.2f, 3.3e-7f);
                source.items.Add(new TeamForgeComponentEditProbe.Item { name = "a", counts = { 1, 2, 3 } });
                source.items.Add(new TeamForgeComponentEditProbe.Item { name = "b", counts = { 9 } });
                source.curve = AnimationCurve.EaseInOut(0f, 1f, 2f, 5f);
                source.gradient.SetKeys(new[] { new GradientColorKey(Color.red, 0f), new GradientColorKey(Color.blue, 1f) },
                    new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(0f, 1f) });
                source.material = AssetDatabase.GetBuiltinExtraResource<Material>("Default-Material.mat");
                source.target = second;
                source.anchor = second.transform;
                source.hidden = 5;
                source.Health = 80;
                source.enabled = false;
                source.shape = new TeamForgeComponentEditProbe.Circle { label = "round", radius = 2.5f };
                source.shapes.Add(new TeamForgeComponentEditProbe.Square { sides = { 4, 5 }, inside = new TeamForgeComponentEditProbe.Circle { label = "small" } });
                source.shapes.Add(source.shape);
                source.shapes.Add(null);
                UnityEventTools.AddPersistentListener(source.onHit, new UnityEngine.Events.UnityAction(source.CancelInvoke));

                var values = TeamForgeComponentProperties.Read(source, IdOf);
                Assert.That(values, Is.Not.Null);
                Assert.That(values.Where(pair => pair.Value.IsLocal).Select(pair => pair.Key), Is.Empty);
                Assert.That(values["shape.@type"].Text, Is.EqualTo(CircleType));
                Assert.That(values["shapes.Array.data[1].@type"].Text, Is.EqualTo("=shape"));
                Assert.That(values.Keys, Has.No.Member("m_Script"));
                Assert.That(values.Keys, Has.No.Member("m_GameObject"));
                Assert.That(values["target"].Text, Is.EqualTo("object:tf:2"));
                Assert.That(values["m_Enabled"].Text, Is.EqualTo("0"));

                var edit = new TeamForgeComponentEditDto
                {
                    type = TeamForgeComponentProperties.TypeNameOf(source), index = 0, count = 1,
                    values = values.Where(pair => !pair.Value.IsLocal).Select(pair => Value(pair.Key, pair.Value.Kind, pair.Value.Text)).ToArray(),
                };
                var received = JsonUtility.FromJson<TeamForgeComponentEditDto>(JsonUtility.ToJson(edit));
                Assert.That(TeamForgeComponentEdits.AreValid(new[] { received }), Is.True);
                var copy = second.AddComponent<TeamForgeComponentEditProbe>();
                // Merged by the Server, a nested list can come before the list it is in.
                Assert.That(TeamForgeComponentProperties.Write(copy, received.values.Reverse().ToArray(), ObjectOf), Is.Empty);
                Assert.That(copy.title, Is.EqualTo(source.title));
                Assert.That(copy.items[0].counts, Is.EqualTo(new[] { 1, 2, 3 }));
                Assert.That(copy.items[1].name, Is.EqualTo("b"));
                Assert.That(copy.curve.Evaluate(1.3f), Is.EqualTo(source.curve.Evaluate(1.3f)));
                Assert.That(copy.material, Is.EqualTo(source.material));
                Assert.That(copy.Health, Is.EqualTo(80));
                Assert.That(copy.anchor, Is.EqualTo(second.transform));
                Assert.That(((TeamForgeComponentEditProbe.Circle)copy.shape).radius, Is.EqualTo(2.5f));
                Assert.That(((TeamForgeComponentEditProbe.Square)copy.shapes[0]).sides, Is.EqualTo(new[] { 4, 5 }));
                Assert.That(((TeamForgeComponentEditProbe.Square)copy.shapes[0]).inside.label, Is.EqualTo("small"));
                Assert.That(copy.shapes[1], Is.SameAs(copy.shape), "one object of two fields is still one");
                Assert.That(copy.shapes[2], Is.Null);
                var after = TeamForgeComponentProperties.Read(copy, IdOf);
                foreach (var pair in values)
                    if (!pair.Value.IsLocal) Assert.That(after[pair.Key], Is.EqualTo(pair.Value), pair.Key);
            }
            finally
            {
                Object.DestroyImmediate(first);
                Object.DestroyImmediate(second);
            }
        }

        private static readonly string CircleType = typeof(TeamForgeComponentEditProbe.Circle).FullName + ", " + typeof(TeamForgeComponentEditProbe).Assembly.GetName().Name;
        private static readonly string SquareType = CircleType.Replace("+Circle", "+Square");

        [TestCase(1025, "type")]
        [TestCase(1024, "type")]
        [TestCase(1025, "clear")]
        [TestCase(1024, "clear")]
        [TestCase(1025, "alias")]
        [TestCase(1024, "alias")]
        public void RemoteManagedReplacementDoesNotDropAnOversizedLocalList(int size, string action)
        {
            var owner = new GameObject("Managed owner");
            try
            {
                var probe = owner.AddComponent<TeamForgeComponentEditProbe>();
                var square = new TeamForgeComponentEditProbe.Square { sides = Enumerable.Range(0, size).ToList() };
                probe.shape = square;
                probe.shapes.Add(new TeamForgeComponentEditProbe.Circle());
                var tracker = new TeamForgeComponentEditTracker(_ => null, _ => null, _ => false);
                tracker.Observe(probe);
                var type = action == "type" ? CircleType : action == "clear" ? string.Empty : "=shapes.Array.data[0]";
                var refused = tracker.Apply(probe, ProbeEdit(Value("shape.@type", "text", type),
                    Value("speed", "number", "7")).Single(), _ => {});
                Assert.That(probe.speed, Is.EqualTo(7f));
                if (size > 1024)
                {
                    Assert.That(refused.ContainsKey("shape.@type"), Is.True);
                    Assert.That(probe.shape, Is.SameAs(square));
                    Assert.That(square.sides, Is.EqualTo(Enumerable.Range(0, size)));
                }
                else if (action == "clear") Assert.That(probe.shape, Is.Null);
                else if (action == "alias") Assert.That(probe.shape, Is.SameAs(probe.shapes[0]));
                else Assert.That(probe.shape, Is.InstanceOf<TeamForgeComponentEditProbe.Circle>());
            }
            finally { Object.DestroyImmediate(owner); }
        }

        [TestCase(1024, true)]
        [TestCase(1025, false)]
        public void RemoteAliasUsesOnlyAShareableSource(int count, bool shareable)
        {
            var owner = new GameObject("Alias owner");
            try
            {
                var probe = owner.AddComponent<TeamForgeComponentEditProbe>();
                var local = new TeamForgeComponentEditProbe.Circle { label = "local" };
                var original = new TeamForgeComponentEditProbe.Circle { label = "original" };
                probe.shape = original;
                probe.shapes.Add(local);
                for (int i = 1; i < count; i++) probe.shapes.Add(null);
                var refused = TeamForgeComponentProperties.Write(probe, new[] {
                    Value("shape.@type", "text", "=shapes.Array.data[0]"),
                    Value("shape.label", "text", "remote"), Value("speed", "number", "7")
                }, _ => null);
                Assert.That(refused.ContainsKey("shape.@type"), Is.EqualTo(!shareable));
                Assert.That(refused.ContainsKey("shape.label"), Is.EqualTo(!shareable));
                Assert.That(ReferenceEquals(probe.shape, probe.shapes[0]), Is.EqualTo(shareable));
                Assert.That(probe.shape.label, Is.EqualTo(shareable ? "remote" : "original"));
                Assert.That(probe.shapes[0].label, Is.EqualTo(shareable ? "remote" : "local"));
                Assert.That(probe.speed, Is.EqualTo(7f));
            }
            finally { Object.DestroyImmediate(owner); }
        }

        // What a [SerializeReference] field holds.
        [Test]
        public void AnotherObjectInAFieldGoesOutWithAllOfItsValues()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                probe.shape = new TeamForgeComponentEditProbe.Circle { label = "same", radius = 3f };
                EditTracker.Observe(probe);
                probe.shape = new TeamForgeComponentEditProbe.Square { label = "same", sides = { 7 } };
                EditTracker.NoteChanged(probe);
                // A teammate put another one there as well; the later one counts.
                ReceiveComponentEdits(scenario, Value("shape.@type", "text", string.Empty));
                Assert.That(probe.shape, Is.InstanceOf<TeamForgeComponentEditProbe.Square>());
                Assert.That(Sent(scenario.SentOperations.Single()), Is.EqualTo(new[]
                    { "shape.@type=" + SquareType, "shape.label=same", "shape.sides.Array.size=1", "shape.sides.Array.data[0]=7", "shape.inside.@type=" }));
            }
        }

        [Test]
        public void ATeammatesOtherObjectTakesThePlaceOfTheOneHereWithNothingOfIt()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                probe.shape = new TeamForgeComponentEditProbe.Circle { label = "same", radius = 3f };
                EditTracker.Observe(probe);
                // Not sent yet, and of an object that is gone for everyone.
                ((TeamForgeComponentEditProbe.Circle)probe.shape).label = "mine";
                EditTracker.NoteChanged(probe);
                ReceiveComponentEdits(scenario, Value("shape.label", "text", "same"), Value("shape.sides.Array.size", "integer", "1"),
                    Value("shape.sides.Array.data[0]", "integer", "8"), Value("shape.@type", "text", SquareType), Value("shape.inside.@type", "text", string.Empty));
                var square = probe.shape as TeamForgeComponentEditProbe.Square;
                Assert.That(square, Is.Not.Null);
                Assert.That(square.label, Is.EqualTo("same"));
                Assert.That(square.sides, Is.EqualTo(new[] { 8 }));
                Assert.That(scenario.SentOperations, Is.Empty);

                square.label = "later";
                EditTracker.NoteChanged(probe);
                Settle(scenario);
                Assert.That(Sent(scenario.SentOperations.Single()), Is.EqualTo(new[] { "shape.label=later" }));
            }
        }

        // The teammate still had the one from the saved Scene, which no row names.
        [Test]
        public void ATeammatesValueOfTheObjectThatWasReplacedHereIsNotForTheNewOne()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                probe.shape = new TeamForgeComponentEditProbe.Circle { label = "same" };
                EditTracker.Observe(probe);
                probe.shape = new TeamForgeComponentEditProbe.Square { label = "same" };
                ReceiveComponentEdits(scenario, Value("shape.label", "text", "theirs"), Value("shape.radius", "number", "4"), Value("speed", "number", "6"));
                Assert.That(probe.shape.label, Is.EqualTo("same"));
                Assert.That(probe.speed, Is.EqualTo(6f));
                EditTracker.NoteChanged(probe);
                Settle(scenario);
                Assert.That(Sent(scenario.SentOperations.Single()), Has.Member("shape.@type=" + SquareType).And.Member("shape.label=same"));
            }
        }

        [Test]
        public void AFieldThatSharesItsObjectGetsTheNewOneAsWell()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                probe.shape = new TeamForgeComponentEditProbe.Circle();
                probe.shapes.Add(probe.shape);
                EditTracker.Observe(probe);
                ReceiveComponentEdits(scenario, Value("shape.@type", "text", SquareType), Value("shape.label", "text", "both"));
                Assert.That(probe.shape, Is.InstanceOf<TeamForgeComponentEditProbe.Square>());
                Assert.That(probe.shapes[0], Is.SameAs(probe.shape));

                // A longer list, with an object of a script that is not here yet at its end.
                ReceiveComponentEdits(scenario, Value("shapes.Array.size", "integer", "2"), Value("shapes.Array.data[1].@type", "text", "Gone.Shape, Gone"));
                Assert.That(probe.shapes, Has.Count.EqualTo(2));
                Assert.That(probe.shapes[1], Is.Null, "not the one before it once more");
                Assert.That(scenario.SentOperations, Is.Empty);
            }
        }

        [Test]
        public void AnObjectOfATypeThatDoesNotFitIsRefusedWithItsValues()
        {
            var target = new GameObject("Target");
            try
            {
                var probe = target.AddComponent<TeamForgeComponentEditProbe>();
                var circle = new TeamForgeComponentEditProbe.Circle { label = "kept" };
                foreach (var type in new[] { "Gone.Shape, Gone", ProbeType, "System.Text.StringBuilder, mscorlib", "System.String, mscorlib", CircleType.Replace("+Circle", "+Shape"), "=speed", "=gone" })
                {
                    probe.shape = circle;
                    var refused = TeamForgeComponentProperties.Write(probe, new[] { Value("shape.label", "text", "new"), Value("shape.@type", "text", type) }, _ => null);
                    Assert.That(refused.Keys, Is.EquivalentTo(new[] { "shape.@type", "shape.label" }), type);
                    Assert.That(probe.shape.label, Is.EqualTo("kept"), type);
                }
            }
            finally { Object.DestroyImmediate(target); }
        }

        [Test]
        public void ValuesThatDoNotFitHereAreRefusedOneByOne()
        {
            var target = new GameObject("Target");
            try
            {
                var probe = target.AddComponent<TeamForgeComponentEditProbe>();
                var refused = TeamForgeComponentProperties.Write(probe, new[]
                {
                    Value("speed", "number", "4"),
                    Value("title", "number", "4"),
                    Value("gone", "number", "4"),
                    Value("large", "integer", "-1"),
                    Value("items.Array.size", "integer", "100000"),
                    Value("m_Script", "reference", string.Empty),
                    Value("m_GameObject", "reference", string.Empty),
                    Value("curve", "curve", "{ not json"),
                    Value("material", "reference", "asset:" + new string('a', 32) + ":2100000"),
                    Value("target", "reference", "object:tf:unknown"),
                }, _ => null);
                Assert.That(probe.speed, Is.EqualTo(4f), "what fits is still written");
                Assert.That(refused.Keys, Is.EquivalentTo(new[]
                    { "title", "gone", "large", "items.Array.size", "m_Script", "m_GameObject", "curve", "material", "target" }));
                Assert.That(probe.items, Is.Empty);
                Assert.That(MonoScript.FromMonoBehaviour(probe), Is.Not.Null);
                Assert.That(TeamForgeComponentEdits.AreValid(ProbeEdit(Value("speed", "code", "1"))), Is.False);
                Assert.That(TeamForgeComponentEdits.AreValid(ProbeEdit(Value("speed", "number", "1"), Value("speed", "number", "2"))), Is.False);
            }
            finally { Object.DestroyImmediate(target); }
        }

        [Test]
        public void AListTooLongToShareStaysHereAndAComponentTooLargeIsNamed()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                EditTracker.Observe(probe);
                for (var index = 0; index < 1025; index++) probe.items.Add(new TeamForgeComponentEditProbe.Item());
                probe.speed = 3f;
                EditTracker.NoteChanged(probe);
                Settle(scenario);
                Assert.That(Sent(scenario.SentOperations.Single()), Is.EqualTo(new[] { "speed=3" }));

                probe.items.RemoveRange(1000, 25);
                foreach (var item in probe.items) item.counts.AddRange(new int[10]);
                probe.speed = 4f;
                ComponentEditScope.Wait();
                InvokeHierarchy("HandleHierarchyConflict", new HierarchyConflictMessage
                    { requestId = scenario.SentOperations[0].requestId, reason = "answered" });
                EditTracker.NoteChanged(probe);
                Settle(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("too many values"));
                Assert.That(probe.speed, Is.EqualTo(4f));
            }
        }

        // From the edit in one Editor to the saved Scene of another.
        [Test]
        public void AnEditedScriptValueIsSentAndReachesAnEditorThatOnlyHasTheSavedScene()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>().title = "saved";
                Assert.That(EditorSceneManager.SaveScene(scenario.FirstRoot.scene), Is.True);
                var probe = scenario.FirstRoot.GetComponent<TeamForgeComponentEditProbe>();
                EditTracker.Observe(probe);

                probe.speed = 6f;
                probe.items.Add(new TeamForgeComponentEditProbe.Item { name = "key" });
                probe.target = scenario.FirstRoot.transform.GetChild(0).gameObject;
                EditTracker.NoteChanged(probe);
                Settle(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                var sent = scenario.SentOperations[0];
                Assert.That(sent.kind, Is.EqualTo("set_component_edits"));
                Assert.That(sent.objectId, Is.EqualTo(scenario.FirstRootId));
                Assert.That(Sent(sent), Is.EquivalentTo(new[]
                    { "speed=6", "items.Array.size=1", "items.Array.data[0].name=key", "items.Array.data[0].counts.Array.size=0",
                      "target=object:" + scenario.FirstChildId }), "only what changed");

                ComponentEditScope.Wait();
                EditTracker.NoteChanged(probe);
                Settle(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "nothing changed since");

                InvokeHierarchy("HandleHierarchyConflict", new HierarchyConflictMessage { requestId = sent.requestId, reason = "answered" });

                // Unsaved here: the file still has the old values.
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var row), Is.True);
                row.ComponentEdits = sent.componentEdits;
                row.HierarchyRevision = TeamForgeAuthorityView.Current.SessionRevision;
                scenario.Registry.Upsert(row);
                probe = scenario.ReopenFirstRoot().GetComponent<TeamForgeComponentEditProbe>();
                Assert.That(probe.speed, Is.EqualTo(1f));
                Settle(scenario);
                Settle(scenario);
                Assert.That(probe.speed, Is.EqualTo(6f));
                Assert.That(probe.items.Single().name, Is.EqualTo("key"));
                Assert.That(probe.target, Is.EqualTo(probe.transform.GetChild(0).gameObject));
                Assert.That(probe.title, Is.EqualTo("saved"));
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "received values are not sent back");
            }
        }

        [Test]
        public void ATeammatesValueKeepsAnUnsentChangeToAnotherAndLosesToOneToTheSame()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                EditTracker.Observe(probe);
                probe.title = "mine";
                probe.speed = 2f;
                ReceiveComponentEdits(scenario, Value("speed", "number", "9"), Value("precise", "number", "0.5"), Value("limited", "integer", "50"));
                Assert.That(probe.precise, Is.EqualTo(0.5));
                Assert.That(probe.title, Is.EqualTo("mine"));
                Assert.That(probe.speed, Is.EqualTo(2f), "an unsent change is newer");
                Assert.That(probe.limited, Is.EqualTo(10), "the script corrected it");
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                Assert.That(Sent(scenario.SentOperations[0]), Is.EquivalentTo(new[] { "speed=2", "title=mine" }));

                ReceiveComponentEdits(scenario, Value("speed", "number", "3"));
                Assert.That(probe.speed, Is.EqualTo(2f), "the answer to it can still change this");
                InvokeHierarchy("HandleHierarchyConflict", new HierarchyConflictMessage { requestId = scenario.SentOperations[0].requestId, reason = "answered" });
                Settle(scenario);
                Assert.That(probe.speed, Is.EqualTo(3f), "a sent change is not");
            }
        }

        [Test]
        public void AChangeMadeWithoutSelectingTheObjectIsShared()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                probe.title = "by a tool";
                EditTracker.NoteChanged(probe);
                Settle(scenario);
                Assert.That(Sent(scenario.SentOperations.Single()), Has.Member("title=by a tool").And.Member("speed=1"));
            }
        }

        [Test]
        public void ALockedObjectDelaysAnEditAndARefusalKeepsItHere()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                EditTracker.Observe(probe);
                probe.speed = 2f;
                EditTracker.NoteChanged(probe);
                Settle(scenario);
                var sent = scenario.SentOperations.Single();
                HierarchyConflictMessage Refusal(string request, string reason) => new HierarchyConflictMessage
                    { requestId = request, operationId = "x", sceneId = sent.sceneId, objectId = sent.objectId, reason = reason };
                InvokeHierarchy("HandleHierarchyConflict", Refusal(sent.requestId, "locked_by_other_user"));
                Assert.That(probe.speed, Is.EqualTo(2f));
                Settle(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(1), "not at once");
                ComponentEditScope.Wait();
                Settle(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2));
                Assert.That(Sent(scenario.SentOperations[1]), Is.EqualTo(new[] { "speed=2" }));

                InvokeHierarchy("HandleHierarchyConflict", Refusal(scenario.SentOperations[1].requestId, "hierarchy_component_edits_peer_unsupported"));
                ComponentEditScope.Wait();
                EditTracker.NoteChanged(probe);
                Settle(scenario);
                Assert.That(probe.speed, Is.EqualTo(2f), "nothing the user typed is undone");
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2), "nor sent again and again");
                Assert.That(TeamForgeHierarchySyncService.SnapshotReady, Is.True, "and nothing pauses");
            }
        }

        private static HierarchyConflictMessage Refused(HierarchyOperationMessage sent) => new HierarchyConflictMessage
            { requestId = sent.requestId, sceneId = sent.sceneId, objectId = sent.objectId, reason = "refused" };

        // Nobody looked at it before a tool changed it, so all of it is sent.
        [Test]
        public void ADelayedEditOfAnUnseenComponentKeepsATeammatesOtherValue()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                probe.speed = 2f;
                EditTracker.NoteChanged(probe);
                Settle(scenario);
                var delayed = Refused(scenario.SentOperations.Single());
                delayed.reason = "locked_by_other_user";
                InvokeHierarchy("HandleHierarchyConflict", delayed);
                ComponentEditScope.Wait();
                ReceiveComponentEdits(scenario, Value("title", "text", "theirs"));
                var again = Sent(scenario.SentOperations.Last());
                Assert.That(again, Has.Member("speed=2"));
                Assert.That(again.Any(value => value.StartsWith("title=")), Is.False);
                InvokeHierarchy("HandleHierarchyConflict", Refused(scenario.SentOperations.Last()));
                ComponentEditScope.Wait();
                Settle(scenario);
                Assert.That(probe.title, Is.EqualTo("theirs"));
                Assert.That(probe.speed, Is.EqualTo(2f));
            }
        }

        [Test]
        public void ARefusedValueStaysHereUntilATeammateChangesTheSameOne()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                ReceiveComponentEdits(scenario, Value("speed", "number", "3"));
                foreach (var typed in new[] { 2f, 5f })
                {
                    probe.speed = typed;
                    EditTracker.NoteChanged(probe);
                    ComponentEditScope.Wait();
                    Settle(scenario);
                    InvokeHierarchy("HandleHierarchyConflict", Refused(scenario.SentOperations.Last()));
                }

                ComponentEditScope.Wait();
                ReceiveComponentEdits(scenario, Value("speed", "number", "3"), Value("title", "text", "theirs"));
                Assert.That(probe.title, Is.EqualTo("theirs"));
                Assert.That(probe.speed, Is.EqualTo(5f), "what the user typed is still here");
                ReceiveComponentEdits(scenario, Value("speed", "number", "4"), Value("title", "text", "theirs"));
                Assert.That(probe.speed, Is.EqualTo(4f));
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(2));
            }
        }

        [Test]
        public void WhenSeveralAddedComponentsAreRefusedEachIsTriedAloneAndAgainOnceItChanges()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                RecordStructure(scenario.FirstRoot, scenario, scenario.FirstRootId);
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                scenario.FirstRoot.AddComponent<TeamForgeComponentEditOther>();
                NoteStructure(scenario.FirstRoot);
                string[] SendAndRefuse()
                {
                    var before = scenario.SentOperations.Count;
                    ComponentEditScope.Wait();
                    InvokeHierarchy("TickComponentEdits");
                    if (scenario.SentOperations.Count == before) return Array.Empty<string>();
                    InvokeHierarchy("HandleHierarchyConflict", Refused(scenario.SentOperations.Last()));
                    return scenario.SentOperations.Last().componentEdits.Select(edit => edit.type).ToArray();
                }
                Assert.That(SendAndRefuse(), Has.Length.EqualTo(2));
                Assert.That(SendAndRefuse().Concat(SendAndRefuse()).Distinct().Count(), Is.EqualTo(2));
                Assert.That(SendAndRefuse(), Is.Empty);
                probe.speed = 2f;
                EditTracker.NoteChanged(probe);
                Assert.That(SendAndRefuse(), Is.EqualTo(new[] { ProbeType }));
                Assert.That(SendAndRefuse(), Is.Empty);

                // What a teammate adds does not make the refused ones shared.
                ReceiveComponentEdits(scenario, new[] { Whole(typeof(TeamForgeComponentEditDependent), 0, 1) });
                probe.speed = 3f;
                EditTracker.NoteChanged(probe);
                Assert.That(SendAndRefuse(), Is.EqualTo(new[] { ProbeType }));
                Assert.That(scenario.SentOperations.Last().componentEdits.Single().whole, Is.True);
            }
        }

        [Test]
        public void AScriptThatIsGoneIsNotARemovalAndAnAdditionIsKnownAfterEveryCompile()
        {
            var target = new GameObject("Target", typeof(TeamForgeComponentEditProbe));
            try
            {
                var structure = new TeamForgeComponentStructure();
                structure.Record("key", target, new Dictionary<string, int> { ["Game.Gone, Assembly-CSharp"] = 1, [ProbeType] = 1 }, false);
                Assert.That(structure.ChangedTypes("key", target), Is.Empty);
                // Others have it already: only its script was missing here.
                structure.Record("key", target, new Dictionary<string, int>(), hasNewScript: false);
                Assert.That(structure.ChangedTypes("key", target), Is.Empty);
                structure.Record("key", target, new Dictionary<string, int>(), hasNewScript: true);
                Assert.That(structure.ChangedTypes("key", target), Is.EqualTo(new[] { ProbeType }));
                structure.Record("key", target, structure.Counts("key"), hasNewScript: false);
                Assert.That(structure.ChangedTypes("key", target), Is.EqualTo(new[] { ProbeType }));
            }
            finally { Object.DestroyImmediate(target); }
        }

        [Test]
        public void WhenSeveralComponentsAreRefusedTogetherEachIsTriedAlone()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                var other = scenario.FirstRoot.AddComponent<TeamForgeComponentEditOther>();
                RecordStructure(scenario.FirstRoot, scenario, scenario.FirstRootId);
                EditTracker.Observe(probe);
                EditTracker.Observe(other);
                probe.speed = 2f;
                other.enabled = false;
                EditTracker.NoteChanged(probe);
                EditTracker.NoteChanged(other);
                Settle(scenario);
                Assert.That(scenario.SentOperations.Single().componentEdits, Has.Length.EqualTo(2));
                InvokeHierarchy("HandleHierarchyConflict", Refused(scenario.SentOperations[0]));
                for (var sent = 1; sent <= 2; sent++)
                {
                    ComponentEditScope.Wait();
                    Settle(scenario);
                    Assert.That(scenario.SentOperations, Has.Count.EqualTo(sent + 1));
                    Assert.That(scenario.SentOperations[sent].componentEdits, Has.Length.EqualTo(1));
                    InvokeHierarchy("HandleHierarchyConflict", Refused(scenario.SentOperations[sent]));
                }
                Assert.That(scenario.SentOperations.Skip(1).SelectMany(sent => sent.componentEdits).Select(edit => edit.type).Distinct().Count(), Is.EqualTo(2));
                ComponentEditScope.Wait();
                Settle(scenario);
                Assert.That(scenario.SentOperations, Has.Count.EqualTo(3), "neither goes a third time");
            }
        }

        [Test]
        public void AListChangedByBothEndsUpTheSameForEveryone()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                foreach (var name in new[] { "a", "b", "c" }) probe.items.Add(new TeamForgeComponentEditProbe.Item { name = name });
                EditTracker.Observe(probe);
                probe.items.Add(new TeamForgeComponentEditProbe.Item { name = "d" });
                EditTracker.NoteChanged(probe);
                // A teammate removed the last two meanwhile.
                ReceiveComponentEdits(scenario, Value("items.Array.size", "integer", "1"));
                Assert.That(probe.items.Select(item => item.name), Is.EqualTo(new[] { "a", "d" }));
                Assert.That(new[] { "items.Array.size=2", "items.Array.data[1].name=d" }, Is.SubsetOf(Sent(scenario.SentOperations.Single())));
            }
        }

        [Test]
        public void WhatBothAddedToOneListStays()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                probe.items.Add(new TeamForgeComponentEditProbe.Item { name = "a" });
                EditTracker.Observe(probe);
                probe.items.Add(new TeamForgeComponentEditProbe.Item { name = "mine" });
                EditTracker.NoteChanged(probe);
                ReceiveComponentEdits(scenario, Value("items.Array.size", "integer", "2"), Value("items.Array.data[1].name", "text", "theirs"),
                    Value("items.Array.data[1].counts.Array.size", "integer", "0"));
                Assert.That(probe.items.Select(item => item.name), Is.EqualTo(new[] { "a", "theirs", "mine" }));
                var sent = Sent(scenario.SentOperations.Single());
                Assert.That(new[] { "items.Array.size=3", "items.Array.data[2].name=mine" }, Is.SubsetOf(sent));
                Assert.That(sent, Has.None.StartsWith("items.Array.data[1]"));
            }
        }

        [Test]
        public void AnUnsentListElementIsSentAfterATeammatesOtherValueArrives()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                EditTracker.Observe(probe);
                probe.items.Add(new TeamForgeComponentEditProbe.Item { name = "mine" });
                EditTracker.NoteChanged(probe);
                ReceiveComponentEdits(scenario, Value("speed", "number", "3"));
                Assert.That(probe.speed, Is.EqualTo(3f));
                Assert.That(new[] { "items.Array.size=1", "items.Array.data[0].name=mine" }, Is.SubsetOf(Sent(scenario.SentOperations.Single())));
            }
        }

        // What an Editor that compiled a script knows is what it wrote down.
        [Test]
        public void ChangesNotSentBeforeScriptsCompiledAreSentAfterwards()
        {
            const string saved = "TeamForge.ComponentEdits.Kept";
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var root = scenario.FirstRoot;
                var key = (string)InvokeHierarchy("Key", scenario.FirstSceneId, scenario.FirstRootId);
                var probe = root.AddComponent<TeamForgeComponentEditProbe>();
                var body = root.AddComponent<Rigidbody>();
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var row), Is.True);
                row.Rigidbody = TeamForgeRigidbodyValues.Read(root);
                scenario.Registry.Upsert(row);
                RecordStructure(root, scenario, scenario.FirstRootId);
                EditTracker.Observe(probe);
                probe.speed = 2f;
                EditTracker.NoteChanged(probe);
                root.AddComponent<TeamForgeComponentEditOther>();
                NoteStructure(root);
                body.mass = 7f;
                Field(EditState, "Session").SetValue(null, "session");
                try
                {
                    // Also while the connection is gone.
                    InvokeHierarchy("KeepEditsForReload");
                    using (new ComponentEditScope())
                    using (new NegotiatedCapability("RigidbodyAvailable"))
                    {
                        var kept = Field(EditState, "Kept");
                        kept.SetValue(null, JsonUtility.FromJson(SessionState.GetString(saved, string.Empty), kept.FieldType));
                        scenario.Registry.Clear();
                        var arrived = row.Clone();
                        InvokeHierarchy("ApplySharedComponentValues", arrived, root, true);
                        Assert.That(body.mass, Is.EqualTo(7f), "an unsent value is not put back");
                        arrived.Rigidbody = TeamForgeRigidbodyValues.Read(root);
                        Assert.That(InvokeHierarchy("ComponentValueEditKind", arrived, root), Is.Null);
                        scenario.Registry.Upsert(arrived);
                        InvokeHierarchy("RestoreKeptEdits", key, root);
                        kept.SetValue(null, null);
                        for (var tick = 0; tick < 2; tick++)
                        {
                            ComponentEditScope.Wait();
                            InvokeHierarchy("TickComponentEdits");
                            if (tick == 0) ((System.Collections.IDictionary)Field(EditState, "InFlight").GetValue(null)).Clear();
                        }
                        Assert.That(scenario.SentOperations.Select(sent => string.Join(" ", sent.componentEdits.Select(edit => edit.type.Split(',')[0].Split('.').Last() + edit.whole))),
                            Is.EqualTo(new[] { "TeamForgeComponentEditOtherTrue", "TeamForgeComponentEditProbeFalse" }));
                        Assert.That(Sent(scenario.SentOperations[1]), Is.EqualTo(new[] { "speed=2" }));
                    }
                }
                finally
                {
                    SessionState.EraseString(saved);
                    Field(EditState, "Kept").SetValue(null, null);
                }
            }
        }

        [Test]
        public void LocalReferenceRetryIntentIsWrittenWithTheReloadState()
        {
            const string saved = "TeamForge.ComponentEdits.Kept";
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var root = scenario.FirstRoot;
                var target = new GameObject("Not shared yet");
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(target, root.scene);
                var key = (string)InvokeHierarchy("Key", scenario.FirstSceneId, scenario.FirstRootId);
                var probe = root.AddComponent<TeamForgeComponentEditProbe>();
                RecordStructure(root, scenario, scenario.FirstRootId);
                EditTracker.Observe(probe);
                probe.target = target;
                EditTracker.NoteChanged(probe);
                Assert.That(EditTracker.Take(probe, out var local, out _), Is.Null);
                Assert.That(local, Is.EqualTo("target"));
                Assert.That(EditTracker.IsChanged(probe), Is.False);
                Field(EditState, "Session").SetValue(null, "session");
                try
                {
                    InvokeHierarchy("KeepEditsForReload");
                    var json = SessionState.GetString(saved, string.Empty);
                    Assert.That(json, Does.Contain("retryReferences"));
                    using (new ComponentEditScope())
                    {
                        var kept = Field(EditState, "Kept");
                        kept.SetValue(null, JsonUtility.FromJson(json, kept.FieldType));
                        InvokeHierarchy("RestoreKeptEdits", key, root);
                        Assert.That(EditTracker.HasLocalDifference(probe), Is.True);
                        Assert.That(EditTracker.IsChanged(probe), Is.False);
                        EditTracker.RetryLocalValues();
                        Assert.That(EditTracker.IsChanged(probe), Is.True);
                        Assert.That(probe.target, Is.SameAs(target));
                    }
                }
                finally
                {
                    SessionState.EraseString(saved);
                    Field(EditState, "Kept").SetValue(null, null);
                    Object.DestroyImmediate(target);
                }
            }
        }

        [Test]
        public void ValuesForAMissingScriptOrAssetWaitUntilItIsHere()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            using (var materials = new SharedMaterialAssets())
            {
                ReceiveComponentEdits(scenario, Value("speed", "number", "4"));
                Assert.That(TeamForgeHierarchySyncService.Status, Does.Contain("TeamForgeComponentEditProbe"));
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                InvokeHierarchy("RetryWaitingComponentEdits");
                Settle(scenario);
                Assert.That(probe.speed, Is.EqualTo(4f));

                var slot = SharedMaterialAssets.Slot(materials.Create("Later"));
                materials.Withdraw("Later");
                ReceiveComponentEdits(scenario, Value("speed", "number", "5"), Value("material", "reference", "asset:" + slot));
                Assert.That(probe.speed, Is.EqualTo(5f));
                Assert.That(probe.material == null, Is.True);
                materials.Restore("Later");
                InvokeHierarchy("RetryWaitingComponentEdits");
                Settle(scenario);
                Assert.That(SharedMaterialAssets.Slot(probe.material), Is.EqualTo(slot));
                Assert.That(scenario.SentOperations, Is.Empty);
            }
        }

        [Test]
        public void ReferencesOnlyThisSceneHasStayHereWithoutHoldingBackTheRest()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                EditTracker.Observe(probe);
                probe.target = new GameObject("Not shared");
                probe.speed = 8f;
                EditTracker.NoteChanged(probe);
                InvokeHierarchy("TickComponentEdits");
                Assert.That(Sent(scenario.SentOperations.Single()), Is.EqualTo(new[] { "speed=8" }));
                Assert.That(probe.target, Is.Not.Null);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category("Trial")] public void RefusedOrUnchangedTeammateValueKeepsSavedSceneAndNativeUndo(bool refused)
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                Undo.IncrementCurrentGroup();
                Undo.RecordObject(probe, "Change local title");
                probe.title = "mine";
                Undo.FlushUndoRecordObjects();
                Undo.IncrementCurrentGroup();
                Assert.That(EditorSceneManager.SaveScene(probe.gameObject.scene), Is.True);
                Assert.That(probe.gameObject.scene.isDirty, Is.False);
                EditTracker.Observe(probe);

                var result = (Dictionary<string, string>)InvokeHierarchy("WriteSharedComponentEdits", probe,
                    ProbeEdit(refused ? Value("removedField", "number", "4") : Value("speed", "number", "1")).Single());
                if (refused) Assert.That(result.Keys, Is.EquivalentTo(new[] { "removedField" }));
                else Assert.That(result, Is.Null);
                Assert.That(probe.gameObject.scene.isDirty, Is.False);
                Undo.PerformUndo();
                Assert.That(probe.title, Is.Empty, "The local edit must still be undoable.");
            }
        }

        [Test]
        public void MixedTeammateValuesApplyValidFieldAndRetryDoesNotDirtySavedScene()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                Assert.That(EditorSceneManager.SaveScene(probe.gameObject.scene), Is.True);
                EditTracker.Observe(probe);
                var batch = ProbeEdit(Value("removedField", "number", "2"), Value("speed", "number", "7")).Single();
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var result = (Dictionary<string, string>)InvokeHierarchy("WriteSharedComponentEdits", probe, batch);
                    Assert.That(result.Keys, Is.EquivalentTo(new[] { "removedField" }));
                    Assert.That(probe.speed, Is.EqualTo(7f));
                    Assert.That(probe.gameObject.scene.isDirty, Is.EqualTo(attempt == 0));
                    if (attempt == 0) Assert.That(EditorSceneManager.SaveScene(probe.gameObject.scene), Is.True);
                }
            }
        }

        [Test]
        [Category("Trial")] public void ACommittedTeammateValueKeepsUnrelatedNativeUndo()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                var other = scenario.FirstRoot.transform.GetChild(0).gameObject.AddComponent<TeamForgeComponentEditProbe>();
                Undo.IncrementCurrentGroup();
                Undo.RecordObject(other, "Unrelated local title");
                other.title = "mine";
                Undo.FlushUndoRecordObjects();
                Undo.IncrementCurrentGroup();
                Assert.That(EditorSceneManager.SaveScene(probe.gameObject.scene), Is.True);
                EditTracker.Observe(probe);
                Assert.That(InvokeHierarchy("WriteSharedComponentEdits", probe,
                    ProbeEdit(Value("speed", "number", "7")).Single()), Is.Null);
                Assert.That(probe.speed, Is.EqualTo(7f));
                Assert.That(probe.gameObject.scene.isDirty, Is.True);
                Undo.PerformUndo();
                Assert.That(other.title, Is.Empty);
                Assert.That(probe.speed, Is.EqualTo(7f));
            }
        }

        // Undo is one more edit, and a teammate's value is never undone by it.
        [Test]
        [Category("Trial")] public void UndoOfAnEditIsSharedAsTheEarlierValue()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var probe = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                EditTracker.Observe(probe);
                Undo.IncrementCurrentGroup();
                Undo.RecordObject(probe, "Speed");
                probe.speed = 5f;
                Undo.FlushUndoRecordObjects();
                EditTracker.NoteChanged(probe);
                InvokeHierarchy("TickComponentEdits");
                Undo.PerformUndo();
                Assert.That(probe.speed, Is.EqualTo(1f));
                InvokeHierarchy("HandleHierarchyConflict", new HierarchyConflictMessage
                    { requestId = scenario.SentOperations[0].requestId, reason = "answered" });
                ComponentEditScope.Wait();
                EditTracker.NoteChanged(probe);
                InvokeHierarchy("TickComponentEdits");
                Assert.That(Sent(scenario.SentOperations[1]), Is.EqualTo(new[] { "speed=1" }));
            }
        }

        [Test]
        public void OnlyOverridesOfAnUnselectedPrefabInstanceAreShared()
        {
            var folder = AssetDatabase.CreateFolder("Assets", "__TeamForgeComponentEdit" + Guid.NewGuid().ToString("N"));
            var path = AssetDatabase.GUIDToAssetPath(folder);
            var template = new GameObject("Template", typeof(TeamForgeComponentEditProbe));
            GameObject instance = null;
            try
            {
                var asset = PrefabUtility.SaveAsPrefabAsset(template, path + "/Probe.prefab");
                instance = (GameObject)PrefabUtility.InstantiatePrefab(asset);
                var tracker = new TeamForgeComponentEditTracker(_ => null, _ => null, _ => false);
                var probe = instance.GetComponent<TeamForgeComponentEditProbe>();
                using (var serialized = new SerializedObject(probe))
                {
                    serialized.FindProperty("title").stringValue = "one of a kind";
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }
                tracker.NoteChanged(probe);
                var edit = tracker.Take(probe, out _, out _);
                Assert.That(edit.Values.values.Select(value => value.path), Is.EqualTo(new[] { "title" }));

                Assert.That(tracker.Apply(probe, ProbeEdit(Value("speed", "number", "7")).Single(), _ => { }), Is.Null);
                Assert.That(PrefabUtility.GetPropertyModifications(instance).Select(change => change.propertyPath), Has.Member("speed"),
                    "a received value is an override too");
                tracker.NoteChanged(probe);
                Assert.That(tracker.Take(probe, out _, out _), Is.Null);
            }
            finally
            {
                Object.DestroyImmediate(template);
                if (instance != null) Object.DestroyImmediate(instance);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void TypedAndBuiltInComponentsAreNotSharedTwice()
        {
            var target = new GameObject("Target", typeof(MeshRenderer), typeof(Light), typeof(BoxCollider), typeof(Rigidbody));
            try
            {
                foreach (var component in target.GetComponents<Component>())
                    Assert.That(TeamForgeComponentProperties.IsShareable(component), Is.EqualTo(!(component is Transform)), component.GetType().Name);
                var values = TeamForgeComponentProperties.Read(target.GetComponent<MeshRenderer>(), _ => null, materials: false);
                Assert.That(values.Keys, Has.None.StartsWith("m_Materials"));
                Assert.That(TeamForgeComponentProperties.Read(target.GetComponent<MeshRenderer>(), _ => null).Keys,
                    Has.Member("m_Materials.Array.data[0]"), "a row without Materials of its own leaves them here");
                Assert.That(values.Keys, Has.Member("m_Enabled").And.Member("m_CastShadows").And.Member("m_SortingOrder"));
            }
            finally { Object.DestroyImmediate(target); }
        }

        private static TeamForgeComponentEditDto Whole(Type type, int index, int count, params TeamForgeComponentValueDto[] values) =>
            new TeamForgeComponentEditDto { type = type.FullName + ", " + type.Assembly.GetName().Name, index = index, count = count, whole = true, values = values };

        [Test]
        public void AnAddedOrRemovedComponentIsSentWithAllOfItsType()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var first = scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>();
                first.speed = 2f;
                RecordStructure(scenario.FirstRoot, scenario, scenario.FirstRootId);
                scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>().title = "second";
                NoteStructure(scenario.FirstRoot);
                InvokeHierarchy("TickComponentEdits");
                var sent = scenario.SentOperations.Single();
                Assert.That(sent.componentEdits.Select(edit => (edit.type, edit.index, edit.count, edit.whole)),
                    Is.EqualTo(new[] { (ProbeType, 0, 2, true), (ProbeType, 1, 2, true) }));
                Assert.That(sent.componentEdits[0].values.Select(value => value.path + "=" + value.value), Has.Member("speed=2"));
                Assert.That(sent.componentEdits[1].values.Select(value => value.path + "=" + value.value), Has.Member("title=second"));
                Assert.That(TeamForgeComponentEdits.AreValid(sent.componentEdits), Is.True);

                InvokeHierarchy("HandleHierarchyConflict", new HierarchyConflictMessage
                    { requestId = sent.requestId, reason = "locked_by_other_user" });
                ComponentEditScope.Wait();
                InvokeHierarchy("TickComponentEdits");
                Assert.That(scenario.SentOperations[1].componentEdits, Has.Length.EqualTo(2), "sent again once the object is free");

                InvokeHierarchy("HandleHierarchyConflict", new HierarchyConflictMessage { requestId = scenario.SentOperations[1].requestId, reason = "answered" });
                RecordStructure(scenario.FirstRoot, scenario, scenario.FirstRootId);
                foreach (var probe in scenario.FirstRoot.GetComponents<TeamForgeComponentEditProbe>()) Object.DestroyImmediate(probe);
                NoteStructure(scenario.FirstRoot);
                ComponentEditScope.Wait();
                InvokeHierarchy("TickComponentEdits");
                var removal = scenario.SentOperations[2].componentEdits.Single();
                Assert.That((removal.type, removal.count, removal.whole, removal.values.Length), Is.EqualTo((ProbeType, 0, true, 0)));
                Assert.That(TeamForgeComponentEdits.AreValid(new[] { removal }), Is.True);
            }
        }

        [Test]
        public void TeammatesAddedAndRemovedComponentsAreBuiltHereAndNotSentBack()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                ReceiveComponentEdits(scenario, new[]
                {
                    Whole(typeof(TeamForgeComponentEditProbe), 0, 2, Value("speed", "number", "3"),
                        Value("anchor", "reference", "component:" + scenario.FirstChildId + "|0|UnityEngine.Transform, UnityEngine.CoreModule")),
                    Whole(typeof(TeamForgeComponentEditProbe), 1, 2, Value("title", "text", "B")),
                    Whole(typeof(TeamForgeComponentEditDependent), 0, 1),
                });
                var probes = scenario.FirstRoot.GetComponents<TeamForgeComponentEditProbe>();
                Assert.That(probes, Has.Length.EqualTo(2));
                Assert.That(probes[0].speed, Is.EqualTo(3f));
                Assert.That(probes[0].anchor, Is.EqualTo(scenario.FirstRoot.transform.GetChild(0)));
                Assert.That(probes[1].title, Is.EqualTo("B"));
                Assert.That(scenario.FirstRoot.scene.isDirty, Is.True);

                // Both go together, though one requires the other.
                ReceiveComponentEdits(scenario, new[] { Whole(typeof(TeamForgeComponentEditProbe), 0, 0), Whole(typeof(TeamForgeComponentEditDependent), 0, 0) });
                Assert.That(scenario.FirstRoot.GetComponents<MonoBehaviour>(), Is.Empty);
                NoteStructure(scenario.FirstRoot);
                InvokeHierarchy("TickComponentEdits");
                Assert.That(scenario.SentOperations, Is.Empty);
            }
        }

        [Test]
        public void AnUnsentAddedComponentWinsOverATeammatesOfTheSameType()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                RecordStructure(scenario.FirstRoot, scenario, scenario.FirstRootId);
                scenario.FirstRoot.AddComponent<TeamForgeComponentEditProbe>().title = "mine";
                NoteStructure(scenario.FirstRoot);
                ReceiveComponentEdits(scenario, new[] { Whole(typeof(TeamForgeComponentEditProbe), 0, 1, Value("title", "text", "theirs")),
                    Whole(typeof(TeamForgeComponentEditOther), 0, 1) });
                Assert.That(scenario.FirstRoot.GetComponent<TeamForgeComponentEditProbe>().title, Is.EqualTo("mine"));
                Assert.That(scenario.FirstRoot.GetComponent<TeamForgeComponentEditOther>(), Is.Not.Null);
                var sent = scenario.SentOperations.Single().componentEdits.Single();
                Assert.That(sent.type, Is.EqualTo(ProbeType));
                Assert.That(sent.values.Select(value => value.path + "=" + value.value), Has.Member("title=mine"));
            }
        }

        [Test]
        public void AScriptThisProjectDoesNotHaveIsNamedAndNothingElseIsHeldBack()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var unknown = Whole(typeof(TeamForgeComponentEditProbe), 0, 1);
                unknown.type = "Game.NotHere, Assembly-CSharp";
                var physics = Whole(typeof(Rigidbody), 0, 1);
                ReceiveComponentEdits(scenario, new[] { unknown, physics, Whole(typeof(TeamForgeComponentEditOther), 0, 1) });
                Assert.That(scenario.FirstRoot.GetComponent<TeamForgeComponentEditOther>(), Is.Not.Null);
                Assert.That(scenario.FirstRoot.GetComponent<Rigidbody>(), Is.Not.Null);
                var notices = (HashSet<string>)Field(EditState, "Notices").GetValue(null);
                Assert.That(notices, Has.Some.Contain("Game.NotHere"));
                Assert.That(TeamForgeDifferences.Items.Single().key, Does.StartWith("theirs ").And.Contain("Game.NotHere"));
                // It is gone for the teammate too.
                ReceiveComponentEdits(scenario, new[] { TeamForgeComponentEdits.RemovalOf(unknown.type), physics });
                Assert.That(TeamForgeDifferences.Items, Is.Empty);
            }
        }

        [Test]
        public void ALightTravelsWithTheOtherComponentsUnlessItsRowHasOneAlready()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                RecordStructure(scenario.FirstRoot, scenario, scenario.FirstRootId);
                var light = scenario.FirstRoot.AddComponent<Light>();
                light.type = LightType.Rectangle;
                NoteStructure(scenario.FirstRoot);
                InvokeHierarchy("TickComponentEdits");
                var sent = scenario.SentOperations.Single().componentEdits.Single();
                Assert.That(sent.type, Does.StartWith("UnityEngine.Light, "));
                Assert.That(sent.values.Select(value => value.path + "=" + value.value), Has.Member("m_Type=" + (int)LightType.Rectangle));

                light.type = LightType.Point;
                Assert.That(TeamForgeLightSettings.TryCapture(scenario.FirstRoot, out var values), Is.True);
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var row), Is.True);
                row.Light = values;
                scenario.Registry.Upsert(row);
                Assert.That(TeamForgeComponentProperties.IsShareable(light), Is.False);
            }
        }

        // The row of each says so in a field of its own.
        private static void ShareLightAndCamera(SceneLifecycleScenario scenario)
        {
            scenario.FirstRoot.AddComponent<Light>();
            scenario.FirstRoot.AddComponent<Camera>();
            scenario.FirstRoot.AddComponent<AudioListener>();
            Assert.That(TeamForgeLightSettings.TryCapture(scenario.FirstRoot, out var light), Is.True);
            Assert.That(TeamForgeCameraSettings.TryCapture(scenario.FirstRoot, out var camera), Is.True);
            Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var row), Is.True);
            row.Light = light;
            row.Camera = camera;
            scenario.Registry.Upsert(row);
            RecordStructure(scenario.FirstRoot, scenario, scenario.FirstRootId);
        }

        [Test]
        public void ARemovedLightOrCameraIsSentAndAReplacedOneIsNot()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                ShareLightAndCamera(scenario);
                Object.DestroyImmediate(scenario.FirstRoot.GetComponent<Light>());
                scenario.FirstRoot.AddComponent<Light>();
                NoteStructure(scenario.FirstRoot);
                InvokeHierarchy("TickComponentEdits");
                Assert.That(scenario.SentOperations, Is.Empty, "the row's own values follow the new one");

                Object.DestroyImmediate(scenario.FirstRoot.GetComponent<Light>());
                Object.DestroyImmediate(scenario.FirstRoot.GetComponent<Camera>());
                NoteStructure(scenario.FirstRoot);
                InvokeHierarchy("TickComponentEdits");
                // The listener that came with the Camera is one of its own now.
                Assert.That(scenario.SentOperations.Single().componentEdits.Select(edit => (edit.type.Split(',')[0], edit.count, edit.whole)),
                    Is.EquivalentTo(new[] { ("UnityEngine.Light", 0, true), ("UnityEngine.Camera", 0, true), ("UnityEngine.AudioListener", 1, true) }));
            }
        }

        [Test]
        public void ALightATeammateRemovedIsRemovedHereAndNotSentBack()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                ShareLightAndCamera(scenario);
                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var row), Is.True);
                row.Light = null;
                row.ComponentEdits = new[] { Whole(typeof(Light), 0, 0) };
                scenario.ReceiveTeammateChange("set_component_edits", scenario.FirstRootId, row);
                Settle(scenario);
                Assert.That(scenario.FirstRoot.GetComponent<Light>() == null, Is.True);
                Assert.That(scenario.FirstRoot.GetComponent<Camera>() != null, Is.True);
                NoteStructure(scenario.FirstRoot);
                InvokeHierarchy("TickComponentEdits");
                Assert.That(scenario.SentOperations, Is.Empty);
            }
        }

        // Two same-type siblings are ordinary Components unless this Scene negotiated
        // the separate Collider catalog. The typed fixture exercises the other writer.
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void NativeBoxSiblingStructureHasOnlyOneWriter(bool typedScene, bool remove)
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            using (new NegotiatedCapability("ComponentPropertySyncAvailable"))
            using (new NegotiatedCapability("RequiredComponentSceneId", typedScene ? scenario.FirstSceneId : string.Empty))
            {
                var owner = scenario.FirstRoot;
                var original = owner.AddComponent<BoxCollider>();
                var sibling = remove ? owner.AddComponent<BoxCollider>() : null;
                RecordStructure(owner, scenario, scenario.FirstRootId);
                if (remove) Object.DestroyImmediate(sibling);
                else owner.AddComponent<BoxCollider>();
                NoteStructure(owner);
                InvokeHierarchy("TickComponentEdits");
                Assert.That(owner.GetComponents<BoxCollider>()[0], Is.SameAs(original));
                if (typedScene)
                {
                    Assert.That(scenario.SentOperations, Is.Empty, "ordinary writer cannot echo a typed Collider change");
                    return;
                }
                int count = remove ? 1 : 2;
                var rows = scenario.SentOperations.Single().componentEdits;
                Assert.That(rows.Select(row => (row.type, row.index, row.count, row.whole)),
                    Is.EqualTo(Enumerable.Range(0, count).Select(i =>
                        (TeamForgeComponentProperties.TypeNameOf(original), i, count, true))));
            }
        }

        // Decided by the row and the Session's Collider Scene, so that two Editors never disagree on it.
        [Test]
        public void OnlyCollidersWithoutASharedIdentityTravelWithTheOtherComponents()
        {
            using (var scenario = new SceneLifecycleScenario())
            using (new ComponentEditScope())
            {
                var box = scenario.FirstRoot.AddComponent<BoxCollider>();
                var mesh = scenario.FirstRoot.AddComponent<MeshCollider>();
                using (new NegotiatedCapability("ComponentPropertySyncAvailable"))
                {
                    Assert.That(TeamForgeComponentProperties.IsShareable(box), Is.True, "no Scene has them apart");
                    Assert.That(TeamForgeComponentProperties.IsShareable(mesh), Is.True);
                    RecordStructure(scenario.FirstRoot, scenario, scenario.FirstRootId);
                    using (new NegotiatedCapability("RequiredComponentSceneId", scenario.FirstSceneId))
                    {
                        Assert.That(TeamForgeComponentProperties.IsShareable(box), Is.False, "the Scene that has them apart");
                        Assert.That(TeamForgeComponentProperties.IsShareable(mesh), Is.True);
                        NoteStructure(scenario.FirstRoot);
                        InvokeHierarchy("TickComponentEdits");
                        Assert.That(scenario.SentOperations, Is.Empty, "It was not removed when that began.");
                    }
                    using (new NegotiatedCapability("RequiredComponentSceneId", scenario.SecondSceneId))
                    {
                        Assert.That(TeamForgeComponentProperties.IsShareable(box), Is.True, "any other Scene");
                        Selection.activeGameObject = scenario.FirstRoot;
                        InvokeHierarchy("ObserveSelectedComponents");
                        InvokeHierarchy("TickComponentEdits");
                        box.size = new Vector3(4f, 1f, 1f);
                        EditTracker.NoteChanged(box);
                        ComponentEditScope.Wait();
                        InvokeHierarchy("TickComponentEdits");
                        Assert.That(scenario.SentOperations, Has.Count.EqualTo(1));
                        var edit = scenario.SentOperations[0].componentEdits.Single();
                        Assert.That((edit.type, edit.whole), Is.EqualTo((TeamForgeComponentProperties.TypeNameOf(box), false)));
                        Assert.That(edit.values.Single().value, Is.EqualTo("4"));
                        Selection.activeObject = null;
                    }
                }
                Assert.That(TeamForgeComponentProperties.IsShareable(box), Is.True, "no Collider collaboration here");

                Assert.That(scenario.Registry.TryGet(scenario.FirstSceneId, scenario.FirstRootId, out var row), Is.True);
                row.PrimitiveTemplate = TeamForgePrimitiveTemplateRuntime.Cube;
                scenario.Registry.Upsert(row);
                Assert.That(TeamForgeComponentProperties.IsShareable(box), Is.False, "the template built it");
                Assert.That(TeamForgeComponentProperties.IsShareable(mesh), Is.False);
            }
        }

        // More values than a row holds, but few differ from a new one's.
        [Test]
        public void AParticleSystemIsSentAsWhatDiffersFromANewOne()
        {
            var source = new GameObject("Source", typeof(ParticleSystem));
            var copy = new GameObject("Copy", typeof(ParticleSystem));
            try
            {
                var system = source.GetComponent<ParticleSystem>();
                var main = system.main;
                main.startLifetime = new ParticleSystem.MinMaxCurve(2f, AnimationCurve.EaseInOut(0f, 0f, 1f, 1f));
                main.startColor = Color.green;
                main.maxParticles = 77;
                var emission = system.emission;
                // The shorter constructor leaves an interval that Unity corrects when it loads one.
                emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 5, 5, 2, 0.5f), new ParticleSystem.Burst(1f, 9, 9, 1, 0.25f) });
                // Not the new one's: a teammate can have changed this before.
                var other = copy.GetComponent<ParticleSystem>().main;
                other.loop = false;

                var tracker = new TeamForgeComponentEditTracker(_ => null, _ => null, _ => false);
                tracker.NoteChanged(system);
                var edit = tracker.Take(system, out _, out var tooLarge, whole: true).Values;
                Assert.That(tooLarge, Is.False);
                Assert.That(JsonUtility.ToJson(edit).Length, Is.LessThan(16000));
                Assert.That(TeamForgeComponentEdits.AreValid(new[] { edit }), Is.True);
                Assert.That(tracker.Apply(copy.GetComponent<ParticleSystem>(), edit, _ => { }), Is.Null);
                var expected = TeamForgeComponentProperties.Read(system, _ => null);
                var actual = TeamForgeComponentProperties.Read(copy.GetComponent<ParticleSystem>(), _ => null);
                foreach (var pair in expected) Assert.That(actual[pair.Key], Is.EqualTo(pair.Value), pair.Key);
                Assert.That(actual.Count, Is.EqualTo(expected.Count));
                Assert.That(copy.GetComponent<ParticleSystem>().emission.burstCount, Is.EqualTo(2));
            }
            finally
            {
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(copy);
            }
        }

        [Test]
        public void AShorterListLeavesOutTheRestOfTheUsualOne()
        {
            var type = typeof(LineRenderer);
            var usual = TeamForgeComponentDefaults.Of(type);
            Assert.That(usual["m_Positions.Array.size"].Text, Is.EqualTo("2"));
            var edit = Whole(type, 0, 1, Value("m_Positions.Array.size", "integer", "1"));
            var paths = TeamForgeComponentDefaults.Complete(type, edit).Select(value => value.path).ToArray();
            Assert.That(paths, Has.Member("m_Positions.Array.data[0].x"));
            Assert.That(paths, Has.No.Member("m_Positions.Array.data[1].x"));
            Assert.That(TeamForgeComponentDefaults.Of(typeof(TeamForgeComponentEditProbe)), Is.Null);
        }
    }
}
