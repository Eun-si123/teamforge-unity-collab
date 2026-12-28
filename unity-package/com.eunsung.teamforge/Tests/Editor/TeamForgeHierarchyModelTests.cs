using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeHierarchyModelTests
    {
        [Test]
        public void SiblingGroupsKeepSceneMembershipOrderAndInvalidIndicesForRecovery()
        {
            var registry = new TeamForgeHierarchyRegistry();
            void Add(string scene, string id, string parent, int index) =>
                registry.Upsert(new TeamForgeHierarchyState { SceneId = scene, ObjectId = id, ParentObjectId = parent, SiblingIndex = index });
            Add("A", "right", "P", 1);
            Add("B", "left", "P", 0);
            Add("A", "Q", "", 1);
            Add("A", "duplicate", "Q", 2);
            Add("A", "left", "P", 0);
            Add("A", "gap", "Q", 2);
            Add("A", "P", "", 0);

            var groups = new List<List<TeamForgeHierarchyState>>(registry.SceneSiblingGroups("A"));
            Assert.That(groups, Has.Count.EqualTo(3));
            CollectionAssert.AreEqual(new[] { "P", "Q" }, groups[0].ConvertAll(row => row.ObjectId));
            CollectionAssert.AreEqual(new[] { "left", "right" }, groups[1].ConvertAll(row => row.ObjectId));
            CollectionAssert.AreEqual(new[] { 2, 2 }, groups[2].ConvertAll(row => row.SiblingIndex));
            Assert.That(registry.SceneSiblingGroups("missing"), Is.Empty);
            groups[1][0].SiblingIndex = 99;
            Assert.That(registry.TryGet("A", "left", out var original), Is.True);
            Assert.That(original.SiblingIndex, Is.Zero);
        }

        [Test]
        public void LogicalHierarchyIdsUseStrictLowercaseSessionFormat()
        {
            Assert.That(TeamForgeHierarchyIdentityRegistry.IsLogicalId("tf:0123456789abcdef0123456789abcdef"), Is.True);
            Assert.That(TeamForgeHierarchyIdentityRegistry.IsLogicalId("tf:0123456789ABCDEF0123456789abcdef"), Is.False);
            Assert.That(TeamForgeHierarchyIdentityRegistry.IsLogicalId("tf:0123"), Is.False);
            Assert.That(TeamForgeHierarchyIdentityRegistry.IsLogicalId("GlobalObjectId_V1-2-scene-1-0"), Is.False);
        }

        [Test]
        public void SavedHierarchyAliasesRoundTripAsOneToOneMap()
        {
            WithSavedAliasFile(path =>
            {
                var writer = new TeamForgeHierarchyIdentityRegistry.SavedAliasFile(path);
                Assert.That(writer.TryLoad(), Is.True, "A missing cache is an empty writable starting point.");
                writer.GlobalByLogical[LogicalA] = GlobalA;
                writer.GlobalByLogical[LogicalB] = GlobalB;
                Assert.That(writer.TryPersist(), Is.True);

                var reader = new TeamForgeHierarchyIdentityRegistry.SavedAliasFile(path);
                Assert.That(reader.TryLoad(), Is.True);
                Assert.That(reader.GlobalByLogical, Has.Count.EqualTo(2));
                Assert.That(reader.LogicalByGlobal, Has.Count.EqualTo(2));
                Assert.That(reader.GlobalByLogical[LogicalA], Is.EqualTo(GlobalA));
                Assert.That(reader.GlobalByLogical[LogicalB], Is.EqualTo(GlobalB));
                Assert.That(reader.LogicalByGlobal[GlobalA], Is.EqualTo(LogicalA));
                Assert.That(reader.LogicalByGlobal[GlobalB], Is.EqualTo(LogicalB));
            });
        }

        [Test]
        public void ExplicitEmptyHierarchyAliasArrayStaysValidAndWritable()
        {
            WithSavedAliasFile(path =>
            {
                File.WriteAllText(path, "{ \n  \"entries\" : [ ] }");
                var cache = new TeamForgeHierarchyIdentityRegistry.SavedAliasFile(path);
                Assert.That(cache.TryLoad(), Is.True);
                Assert.That(cache.GlobalByLogical, Is.Empty);
                Assert.That(cache.LogicalByGlobal, Is.Empty);
                Assert.That(cache.TryPersist(), Is.True);
                Assert.That(cache.TryLoad(), Is.True, "The writer must continue to emit a valid empty array.");
            });
        }

        [TestCase("logical")]
        [TestCase("global")]
        [TestCase("missing-entries")]
        [TestCase("null-entries")]
        [TestCase("invalid-json")]
        [TestCase("invalid-logical-id")]
        [TestCase("invalid-global-id")]
        [TestCase("noncanonical-global-id")]
        public void InvalidHierarchyAliasCacheDoesNotReplaceLiveAliasesOrSavedBytes(string defect)
        {
            WithSavedAliasFile(path =>
            {
                var cache = new TeamForgeHierarchyIdentityRegistry.SavedAliasFile(path);
                File.WriteAllText(path, AliasJson(AliasRow(LogicalA, GlobalA)));
                Assert.That(cache.TryLoad(), Is.True);

                var invalid = defect == "logical" ? AliasJson(AliasRow(LogicalB, GlobalA), AliasRow(LogicalB, GlobalB)) :
                    defect == "global" ? AliasJson(AliasRow(LogicalA, GlobalB), AliasRow(LogicalB, GlobalB)) :
                    defect == "missing-entries" ? "{}" :
                    defect == "null-entries" ? "{\"entries\":null}" :
                    defect == "invalid-logical-id" ? AliasJson(AliasRow("not-a-logical-id", GlobalA)) :
                    defect == "invalid-global-id" ? AliasJson(AliasRow(LogicalA, "not-a-global-id")) :
                    defect == "noncanonical-global-id" ? AliasJson(AliasRow(LogicalA, GlobalA),
                        AliasRow(LogicalB, GlobalA.Replace("-41-0", "-041-0"))) : "{";
                File.WriteAllText(path, invalid);
                var original = File.ReadAllBytes(path);

                Assert.That(cache.TryLoad(), Is.False);
                Assert.That(cache.GlobalByLogical, Has.Count.EqualTo(1));
                Assert.That(cache.LogicalByGlobal, Has.Count.EqualTo(1));
                Assert.That(cache.GlobalByLogical[LogicalA], Is.EqualTo(GlobalA));
                Assert.That(cache.LogicalByGlobal[GlobalA], Is.EqualTo(LogicalA));
                Assert.That(cache.CanPersist, Is.False);
                Assert.That(cache.TryPersist(), Is.False);
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
            });
        }

        [TestCase("utf8")]
        [TestCase("utf8-bom")]
        [TestCase("utf16")]
        public void HierarchyAliasByteBoundaryPreservesLiveMapAndOriginalFile(string format)
        {
            WithSavedAliasFile(path =>
            {
                var json = AliasJson(AliasRow(LogicalA, GlobalA));
                Encoding encoding = format == "utf16" ? Encoding.Unicode : new UTF8Encoding(format == "utf8-bom");
                File.WriteAllText(path, json, encoding);
                var length = (int)new FileInfo(path).Length;
                var cache = new TeamForgeHierarchyIdentityRegistry.SavedAliasFile(path, maximumBytes: length);
                Assert.That(cache.TryLoad(), Is.True);
                Assert.That(cache.SizeLimitExceeded, Is.False);
                Assert.That(cache.LogicalByGlobal[GlobalA], Is.EqualTo(LogicalA));

                // Equivalent valid JSON on disk, one encoded space larger than the limit.
                File.WriteAllText(path, AliasJson(AliasRow(LogicalB, GlobalB)) + " ", encoding);
                var original = File.ReadAllBytes(path);
                Assert.That(cache.TryLoad(), Is.False);
                Assert.That(cache.SizeLimitExceeded, Is.True);
                Assert.That(cache.CanPersist, Is.False);
                Assert.That(cache.GlobalByLogical[LogicalA], Is.EqualTo(GlobalA));
                Assert.That(cache.LogicalByGlobal[GlobalA], Is.EqualTo(LogicalA));
                Assert.That(cache.LogicalByGlobal.ContainsKey(GlobalB), Is.False);
                Assert.That(cache.TryPersist(), Is.False);
                Assert.That(cache.SizeLimitExceeded, Is.True);
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
            });
        }

        [Test]
        public void OversizedHierarchyAliasWritePreservesFileAndCanRetryWithSmallerSnapshot()
        {
            WithSavedAliasFile(path =>
            {
                var originalWriter = new TeamForgeHierarchyIdentityRegistry.SavedAliasFile(path);
                originalWriter.GlobalByLogical[LogicalA] = GlobalA;
                Assert.That(originalWriter.TryPersist(), Is.True);
                var original = File.ReadAllBytes(path);

                var cache = new TeamForgeHierarchyIdentityRegistry.SavedAliasFile(path, maximumBytes: original.Length);
                Assert.That(cache.TryLoad(), Is.True);
                Assert.That(cache.SizeLimitExceeded, Is.False);
                cache.GlobalByLogical[LogicalB] = GlobalB;
                Assert.That(cache.TryPersist(), Is.False);
                Assert.That(cache.SizeLimitExceeded, Is.True);
                Assert.That(cache.CanPersist, Is.True);
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
                Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)), Is.EqualTo(new[] { path }));

                cache.GlobalByLogical.Remove(LogicalB);
                Assert.That(cache.TryPersist(), Is.True);
                Assert.That(cache.TryLoad(), Is.True);
                Assert.That(cache.SizeLimitExceeded, Is.False);
                Assert.That(cache.LogicalByGlobal[GlobalA], Is.EqualTo(LogicalA));
            });
        }

        [Test]
        public void FailedHierarchyAliasCommitPreservesOriginalBytesAndCleansStagingFile()
        {
            WithSavedAliasFile(path =>
            {
                File.WriteAllText(path, AliasJson(AliasRow(LogicalA, GlobalA)));
                var original = File.ReadAllBytes(path);
                var stagedPath = string.Empty;
                var stagedBytes = string.Empty;
                byte[] destinationBeforeCommit = null;
                var destinationPath = string.Empty;
                var file = new TeamForgeHierarchyIdentityRegistry.SavedAliasFile(path, (temporary, destination) =>
                {
                    stagedPath = temporary;
                    stagedBytes = File.ReadAllText(temporary);
                    destinationBeforeCommit = File.ReadAllBytes(destination);
                    destinationPath = destination;
                    throw new IOException("synthetic pre-commit failure");
                });
                Assert.That(file.TryLoad(), Is.True);
                file.GlobalByLogical[LogicalB] = GlobalB;
                Assert.That(file.TryPersist(), Is.False);
                Assert.That(destinationPath, Is.EqualTo(path));
                Assert.That(stagedPath, Is.Not.EqualTo(path));
                Assert.That(Path.GetDirectoryName(stagedPath), Is.EqualTo(Path.GetDirectoryName(path)));
                Assert.That(stagedBytes, Does.Contain(GlobalB));
                Assert.That(destinationBeforeCommit, Is.EqualTo(original));
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
                Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)), Is.EqualTo(new[] { path }));

                var retry = new TeamForgeHierarchyIdentityRegistry.SavedAliasFile(path);
                Assert.That(retry.TryLoad(), Is.True);
                retry.GlobalByLogical[LogicalB] = GlobalB;
                Assert.That(retry.TryPersist(), Is.True);
                Assert.That(retry.TryLoad(), Is.True);
                Assert.That(retry.GlobalByLogical[LogicalB], Is.EqualTo(GlobalB));
                Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)), Is.EqualTo(new[] { path }));
            });
        }

        private const string LogicalA = "tf:0123456789abcdef0123456789abcdef";
        private const string LogicalB = "tf:1123456789abcdef0123456789abcdef";
        private const string GlobalA = "GlobalObjectId_V1-2-0123456789abcdef0123456789abcdef-41-0";
        private const string GlobalB = "GlobalObjectId_V1-2-0123456789abcdef0123456789abcdef-42-0";

        private static string AliasRow(string logical, string global) =>
            "{\"logicalId\":\"" + logical + "\",\"globalObjectId\":\"" + global + "\"}";
        private static string AliasJson(params string[] rows) => "{\"entries\":[" + string.Join(",", rows) + "]}";

        private static void WithSavedAliasFile(System.Action<string> run)
        {
            var directory = Path.Combine(Path.GetTempPath(), "teamforge-identity-alias-" + System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try { run(Path.Combine(directory, "hierarchy-ids-v1.json")); }
            finally { Directory.Delete(directory, true); }
        }

        [Test]
        public void HierarchyStateRoundTripsMetadataAndInitialTransform()
        {
            var source = new TeamForgeHierarchyState
            {
                SceneId = "scene-guid",
                ObjectId = "tf:0123456789abcdef0123456789abcdef",
                Name = "New Child",
                ParentObjectId = "GlobalObjectId_V1-2-scene-guid-1-0",
                SiblingIndex = 3,
                Transform = new TeamForgeTransformState
                {
                    LocalPosition = new Vector3(1, 2, 3),
                    LocalRotation = Quaternion.Euler(10, 20, 30),
                    LocalScale = new Vector3(2, 3, 4),
                },
                CreatedRevision = 11,
                HierarchyRevision = 12,
            };

            var success = TeamForgeHierarchyState.TryFromRecord(source.ToRecord(), out var restored, out var error);

            Assert.That(success, Is.True, error);
            Assert.That(restored.SceneId, Is.EqualTo(source.SceneId));
            Assert.That(restored.ObjectId, Is.EqualTo(source.ObjectId));
            Assert.That(restored.Name, Is.EqualTo(source.Name));
            Assert.That(restored.ParentObjectId, Is.EqualTo(source.ParentObjectId));
            Assert.That(restored.SiblingIndex, Is.EqualTo(3));
            Assert.That(restored.CreatedRevision, Is.EqualTo(11));
            Assert.That(restored.HierarchyRevision, Is.EqualTo(12));
            Assert.That(restored.Transform.ApproximatelyEquals(source.Transform), Is.True);
        }

        [Test]
        public void HierarchyActiveStateRoundTripsAndRejectsUnknownValues()
        {
            var source = State("scene-a", "tf:0123456789abcdef0123456789abcdef", "Hidden", string.Empty, 0);
            source.ActiveState = TeamForgeHierarchyState.Inactive;

            Assert.That(TeamForgeHierarchyState.TryFromRecord(source.ToRecord(), out var restored, out var error), Is.True, error);
            Assert.That(restored.ActiveState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
            Assert.That(TeamForgeHierarchyState.TryGetActiveSelf(restored.ActiveState, out var activeSelf), Is.True);
            Assert.That(activeSelf, Is.False);

            var untracked = source.ToRecord();
            untracked.activeState = null;
            Assert.That(TeamForgeHierarchyState.TryFromRecord(untracked, out restored, out error), Is.True, error);
            Assert.That(TeamForgeHierarchyState.TryGetActiveSelf(restored.ActiveState, out _), Is.False,
                "an untracked record must never be applied as active");

            var invalid = source.ToRecord();
            invalid.activeState = "hidden";
            Assert.That(TeamForgeHierarchyState.TryFromRecord(invalid, out _, out _), Is.False);
        }

        [Test]
        public void HierarchyObjectSettingsRoundTripAndRejectInvalidValues()
        {
            var source = State("scene-a", "tf:0123456789abcdef0123456789abcdef", "Tagged", string.Empty, 0);
            source.Tag = "EditorOnly";
            source.Layer = 31;
            source.StaticFlags = (int)(StaticEditorFlags.BatchingStatic | StaticEditorFlags.OccluderStatic);

            Assert.That(TeamForgeHierarchyState.TryFromRecord(source.ToRecord(), out var restored, out var error), Is.True, error);
            Assert.That(restored.TracksObjectSettings, Is.True);
            Assert.That(restored.Tag, Is.EqualTo("EditorOnly"));
            Assert.That(restored.Layer, Is.EqualTo(31));
            Assert.That(restored.StaticFlags, Is.EqualTo(source.StaticFlags));
            Assert.That(restored.Clone().StaticFlags, Is.EqualTo(source.StaticFlags));

            // JsonUtility writes a missing tag as "" and ints as 0: an older
            // record means "not tracked", never "reset to Untagged".
            var untracked = source.ToRecord();
            untracked.tag = string.Empty;
            Assert.That(TeamForgeHierarchyState.TryFromRecord(untracked, out restored, out error), Is.True, error);
            Assert.That(restored.TracksObjectSettings, Is.False);
            Assert.That(restored.Layer, Is.Zero);
            Assert.That(restored.StaticFlags, Is.Zero);

            foreach (var mutate in new Action<TeamForgeHierarchyObjectRecord>[]
                     {
                         record => record.layer = 32,
                         record => record.layer = -1,
                         record => record.staticFlags = -1,
                         record => record.tag = " Player",
                         record => record.tag = new string('t', 129),
                     })
            {
                var invalid = source.ToRecord();
                mutate(invalid);
                Assert.That(TeamForgeHierarchyState.TryFromRecord(invalid, out _, out _), Is.False);
            }
        }

        [Test]
        public void HierarchyWireCarriesNegotiatedValuesAndKeepsTheLegacyShapeOtherwise()
        {
            var operation = new HierarchyOperationMessage
            {
                type = "hierarchy_operation", protocolVersion = 1, kind = "create_object", name = "Tracked",
                activeState = TeamForgeHierarchyState.Inactive, tag = "EditorOnly", layer = 5, staticFlags = 4,
            };
            var restored = JsonUtility.FromJson<HierarchyOperationMessage>(TeamForgePrimitiveHierarchyWire.SerializeOperation(operation));
            Assert.That(restored.activeState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
            Assert.That(restored.tag, Is.EqualTo("EditorOnly"));
            Assert.That(restored.layer, Is.EqualTo(5));
            Assert.That(restored.staticFlags, Is.EqualTo(4));

            operation.activeState = null;
            operation.tag = null;
            var legacy = TeamForgePrimitiveHierarchyWire.SerializeOperation(operation);
            Assert.That(legacy, Does.Not.Contain("activeState").And.Not.Contain("\"tag\"").And.Not.Contain("staticFlags"));

            var tracked = State("scene-a", "tf:0123456789abcdef0123456789abcdef", "Tracked", string.Empty, 0);
            tracked.ActiveState = TeamForgeHierarchyState.Inactive;
            tracked.Tag = "EditorOnly";
            tracked.Layer = 5;
            var untracked = State("scene-a", "tf:fedcba9876543210fedcba9876543210", "Untracked", string.Empty, 1);
            var seed = new HierarchySeedMessage
            {
                type = "hierarchy_seed", protocolVersion = 1, sceneId = "scene-a",
                objects = new[] { tracked.ToRecord(), untracked.ToRecord() },
            };
            Assert.That(TeamForgePrimitiveHierarchyWire.TrySerializeSeed(seed, out var seedJson), Is.True);
            var rows = JsonUtility.FromJson<HierarchySeedMessage>(seedJson).objects;
            Assert.That(rows[0].activeState, Is.EqualTo(TeamForgeHierarchyState.Inactive));
            Assert.That(rows[0].tag, Is.EqualTo("EditorOnly"));
            Assert.That(rows[0].layer, Is.EqualTo(5));
            Assert.That(rows[1].activeState, Is.Empty, "an untracked row stays untracked");
            Assert.That(rows[1].tag, Is.Empty);

            seed.objects = new[] { untracked.ToRecord() };
            Assert.That(TeamForgePrimitiveHierarchyWire.TrySerializeSeed(seed, out seedJson), Is.True);
            Assert.That(seedJson, Does.Not.Contain("activeState").And.Not.Contain("\"tag\""));
        }

        // The seed is what makes a saved Light or Camera editable for the
        // Session: the Server refuses a value change on a row without values.
        [Test]
        public void HierarchySeedCarriesSavedComponentValues()
        {
            var target = new GameObject("Seeded values");
            try
            {
                var light = target.AddComponent<Light>();
                light.type = LightType.Point;
                light.intensity = 2.5f;
                var camera = target.AddComponent<Camera>();
                camera.fieldOfView = 47f;
                var valued = State("scene-a", "GlobalObjectId_V1-2-a-1-0", "Valued", string.Empty, 0);
                Assert.That(TeamForgeLightSettings.TryCapture(target, out valued.Light), Is.True);
                Assert.That(TeamForgeCameraSettings.TryCapture(target, out valued.Camera), Is.True);
                target.AddComponent<Rigidbody>().mass = 3f;
                valued.Rigidbody = TeamForgeRigidbodyValues.Read(target);
                valued.AudioSource = TeamForgeAudioSourceValues.Read(target);
                Assert.That(valued.AudioSource.Present, Is.False);
                var slots = new[] { new string('a', 32) + ":2100000", string.Empty };
                Assert.That(TeamForgeRendererMaterials.TryFromSlots(slots, out valued.Materials), Is.True);
                var plain = State("scene-a", "GlobalObjectId_V1-2-a-2-0", "Plain", string.Empty, 1);
                foreach (var activeState in new[] { string.Empty, TeamForgeHierarchyState.Active })
                {
                    valued.ActiveState = plain.ActiveState = activeState;
                    var seed = new HierarchySeedMessage
                    {
                        type = "hierarchy_seed", protocolVersion = 1, requestId = "seed", sceneId = "scene-a", baseRevision = 3,
                        objects = new[] { valued.ToRecord(), plain.ToRecord() },
                    };
                    Assert.That(TeamForgePrimitiveHierarchyWire.TrySerializeSeed(seed, out var json), Is.True);
                    var received = JsonUtility.FromJson<HierarchySeedMessage>(json);
                    Assert.That(received.requestId, Is.EqualTo("seed"));
                    Assert.That(received.baseRevision, Is.EqualTo(3));
                    Assert.That(received.objects, Has.Length.EqualTo(2));
                    Assert.That(received.objects[0].hasLight, Is.True);
                    Assert.That(received.objects[0].light.intensity, Is.EqualTo(2.5f));
                    Assert.That(received.objects[0].hasCamera, Is.True);
                    Assert.That(received.objects[0].camera.fieldOfView, Is.EqualTo(47f).Within(1e-4f));
                    Assert.That(received.objects[0].hasMaterials, Is.True);
                    Assert.That(received.objects[0].materials, Is.EqualTo(slots));
                    Assert.That(received.objects[0].hasRigidbody, Is.True);
                    Assert.That(received.objects[0].rigidbody.mass, Is.EqualTo(3f));
                    Assert.That(received.objects[0].rigidbody.collisionDetection, Is.EqualTo("discrete"));
                    Assert.That(json, Does.Not.Contain("audioSource"), "an object without one is the usual case and stays unsaid");
                    Assert.That(received.objects[1].hasLight, Is.False);
                    Assert.That(received.objects[1].hasCamera, Is.False);
                    var plainRow = json.Substring(json.IndexOf("\"Plain\"", StringComparison.Ordinal));
                    Assert.That(plainRow, Does.Not.Contain("light").And.Not.Contain("camera").And.Not.Contain("materials"), "a row without values stays as it was");
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(target);
            }
        }

        [Test]
        public void MaterialSlotsAcceptOnlyAssetReferencesOrAnEmptySlot()
        {
            var guid = new string('a', 32);
            Assert.That(TeamForgeRendererMaterials.TryFromSlots(new[] { guid + ":2100000", guid + ":-5754084590386383431", "" }, out var slots), Is.True);
            Assert.That(slots.ToSlots(), Has.Length.EqualTo(3));
            foreach (var wrong in new[] { "Assets/Red.mat", guid, guid + ":", guid + ":0", guid + ":+5", guid + ": 5", guid + ":05",
                         guid.ToUpperInvariant() + ":2100000" })
                Assert.That(TeamForgeRendererMaterials.TryFromSlots(new[] { wrong }, out _), Is.False, wrong);
            Assert.That(TeamForgeRendererMaterials.TryFromSlots(null, out _), Is.False);
            Assert.That(TeamForgeRendererMaterials.TryFromSlots(new string[129], out _), Is.False);
        }

        [Test]
        public void EveryNameOfAnObjectHasOneThatARowTakes()
        {
            var target = new GameObject("Rock");
            try
            {
                foreach (var (own, shared) in new[]
                {
                    ("Rock", "Rock"), (" Rock ", " Rock "), (string.Empty, "(no name)"), ("  ", "(no name)"), ("\n", "(no name)"), ("Big\nRock", "Big Rock"),
                    (new string('n', 128), new string('n', 128)), (new string('n', 129), new string('n', 128)),
                    (new string('n', 127) + "\ud83d\udc7e", new string('n', 127)),
                })
                {
                    target.name = own;
                    Assert.That(TeamForgeHierarchyState.SharedNameOf(target), Is.EqualTo(shared));
                    Assert.That(TeamForgeHierarchyRenameRecoveryRow.ValidName(shared), Is.True);
                    target.name = shared;
                    Assert.That(TeamForgeHierarchyState.SharedNameOf(target), Is.EqualTo(shared));
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(target);
            }
        }

        [Test]
        public void HierarchyObjectSettingsAddATagOnlyWhereTheListCanChange()
        {
            var target = new GameObject("Settings target");
            try
            {
                var state = State("scene-a", "tf:0123456789abcdef0123456789abcdef", target.name, string.Empty, 0);
                Assert.That(state.ObjectSettingsDiffer(target), Is.False, "an untracked state never differs");

                state.CaptureObjectSettings(target);
                Assert.That(state.Tag, Is.EqualTo(TeamForgeHierarchyState.DefaultTag));
                Assert.That(state.ObjectSettingsDiffer(target, TeamForgeHierarchyState.DefinedTags()), Is.False);

                state.Tag = "EditorOnly";
                state.Layer = 2;
                state.StaticFlags = (int)StaticEditorFlags.BatchingStatic;
                Assert.That(state.ObjectSettingsDiffer(target), Is.True);
                Assert.That(state.CanApplyObjectSettings(out var error), Is.True, error);
                state.ApplyObjectSettings(target);
                Assert.That(target.tag, Is.EqualTo("EditorOnly"));
                Assert.That(target.layer, Is.EqualTo(2));
                Assert.That(GameObjectUtility.GetStaticEditorFlags(target), Is.EqualTo(StaticEditorFlags.BatchingStatic));
                Assert.That(state.ObjectSettingsDiffer(target, TeamForgeHierarchyState.DefinedTags()), Is.False);

                var undefined = "TeamForgeUndefinedTag" + Guid.NewGuid().ToString("N");
                state.Tag = undefined;
                Assert.That(state.ObjectSettingsDiffer(target, TeamForgeHierarchyState.DefinedTags()), Is.True);
                TeamForgeTagManager.FrozenForTests = true;
                try { Assert.That(state.CanApplyObjectSettings(out error), Is.False); }
                finally { TeamForgeTagManager.FrozenForTests = false; }
                Assert.That(error, Does.Contain(undefined));
                Assert.That(TeamForgeTagManager.HasTag(undefined), Is.False);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(target);
            }
        }

        [Test]
        public void HierarchyStatePreservesPrintableLeadingAndTrailingNameSpaces()
        {
            var source = State("scene-a", "tf:0123456789abcdef0123456789abcdef", "  Spaced Name  ", string.Empty, 0);

            var success = TeamForgeHierarchyState.TryFromRecord(source.ToRecord(), out var restored, out var error);

            Assert.That(success, Is.True, error);
            Assert.That(restored.Name, Is.EqualTo("  Spaced Name  "));
        }

        [Test]
        public void HierarchyRegistryKeepsCloneIsolationAndTombstonesDeletedIdentity()
        {
            var registry = new TeamForgeHierarchyRegistry();
            var state = State("scene-a", "tf:0123456789abcdef0123456789abcdef", "Cube", string.Empty, 0);

            registry.Upsert(state);
            state.Name = "Mutated Outside Registry";

            Assert.That(registry.TryGet("scene-a", "tf:0123456789abcdef0123456789abcdef", out var stored), Is.True);
            Assert.That(stored.Name, Is.EqualTo("Cube"));

            registry.Remove("scene-a", stored.ObjectId, true);

            Assert.That(registry.Contains("scene-a", stored.ObjectId), Is.False);
            Assert.That(registry.IsTombstoned("scene-a", stored.ObjectId), Is.True);
            Assert.That(registry.Count, Is.Zero);
            Assert.That(registry.TombstoneCount, Is.EqualTo(1));
        }

        [Test]
        [Category("Trial")] public void HierarchyRegistryKnowsTheChildrenOfEachParent()
        {
            var registry = new TeamForgeHierarchyRegistry();
            string Children(string parent) => string.Join(",", registry.PeekChildren("scene-a", parent).ConvertAll(row => row.ObjectId)) + " " + registry.ChildCount("scene-a", parent);
            registry.Upsert(State("scene-a", "second", "B", "group", 1));
            registry.Upsert(State("scene-a", "first", "A", "group", 0));
            registry.Upsert(State("scene-b", "other", "C", "group", 0));
            Assert.That(Children("group"), Is.EqualTo("first,second 2"));
            registry.Upsert(State("scene-a", "first", "A", string.Empty, 0));
            Assert.That((Children("group"), Children(string.Empty)), Is.EqualTo(("second 1", "first 1")));
            registry.Remove("scene-a", "second", true);
            Assert.That(Children("group"), Is.EqualTo(" 0"));
            registry.ReplaceAll(new[] { State("scene-a", "third", "D", "group", 0) }, null);
            Assert.That((Children("group"), Children(string.Empty)), Is.EqualTo(("third 1", " 0")));
        }

        [Test]
        public void TransformBaselineCanTrackHierarchyCreateReparentAndDelete()
        {
            var baseline = new TeamForgeObjectBaselineRegistry();
            const string sceneId = "scene-guid";
            const string parentA = "parent-a";
            const string parentB = "parent-b";
            const string child = "tf:0123456789abcdef0123456789abcdef";

            baseline.Upsert(sceneId, parentA, string.Empty);
            baseline.Upsert(sceneId, parentB, string.Empty);
            baseline.Upsert(sceneId, child, parentA);
            Assert.That(baseline.Contains(sceneId, child), Is.True);
            Assert.That(baseline.MatchesParent(sceneId, child, parentA), Is.True);

            baseline.Upsert(sceneId, child, parentB);
            Assert.That(baseline.MatchesParent(sceneId, child, parentB), Is.True);

            baseline.Remove(sceneId, child);
            Assert.That(baseline.Contains(sceneId, child), Is.False);
        }

        [Test]
        public void LogicalIdentityBindsWithoutAddingSceneMetadataComponent()
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var target = new GameObject("Logical Object");
            try
            {
                var logicalId = TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(target);

                Assert.That(TeamForgeHierarchyIdentityRegistry.IsLogicalId(logicalId), Is.True);
                Assert.That(TeamForgeHierarchyIdentityRegistry.TryGetLogicalId(target, out var restoredId), Is.True);
                Assert.That(restoredId, Is.EqualTo(logicalId));
                Assert.That(TeamForgeHierarchyIdentityRegistry.TryResolve(logicalId, out var resolved), Is.True);
                Assert.That(resolved, Is.SameAs(target));
                Assert.That(target.GetComponents<Component>(), Has.Length.EqualTo(1));
                Assert.That(target.GetComponent<Transform>(), Is.Not.Null);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(target);
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            }
        }

        [Test]
        public void NewRemoteCubeAndEmptyGameObjectsRemainTransformOnlyWithOneBoundedScopeNotice()
        {
            const string temporaryFolder = "Assets/__TeamForgeHierarchyOnlyNoticeTests";
            if (!AssetDatabase.IsValidFolder(temporaryFolder))
            {
                AssetDatabase.CreateFolder("Assets", "__TeamForgeHierarchyOnlyNoticeTests");
            }

            var scenePath = $"{temporaryFolder}/{System.Guid.NewGuid():N}.unity";
            var serviceType = typeof(TeamForgeHierarchySyncService);
            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            var wasConnected = serviceType.GetField("_wasConnected", flags);
            var warned = serviceType.GetField("_hierarchyOnlyCreationNoticeIssued", flags);
            var previousConnected = (bool)wasConnected.GetValue(null);
            var previousWarned = (bool)warned.GetValue(null);
            var diagnosticsLevel = typeof(TeamForgeDiagnostics).GetField("_minimumLevel", flags);
            var previousLevel = (TeamForgeLogLevel)diagnosticsLevel.GetValue(null);
            GameObject createdCube = null;
            GameObject createdEmpty = null;
            var cubeId = "tf:" + System.Guid.NewGuid().ToString("N");
            var emptyId = "tf:" + System.Guid.NewGuid().ToString("N");
            try
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                var sceneId = AssetDatabase.AssetPathToGUID(scenePath);
                Assert.That(sceneId, Is.Not.Empty);

                wasConnected.SetValue(null, true);
                warned.SetValue(null, false);
                TeamForgeDiagnostics.Configure(TeamForgeLogLevel.Info);
                TeamForgeDiagnostics.Clear();

                var ensure = serviceType.GetMethod("EnsureAndApplyObject", flags);
                Assert.That(ensure, Is.Not.Null);
                var cube = new object[] { State(sceneId, cubeId, "Cube", string.Empty, 0), null, null, true };
                Assert.That((bool)ensure.Invoke(null, cube), Is.True, cube[2] as string);
                createdCube = cube[1] as GameObject;
                Assert.That(createdCube, Is.Not.Null);
                Assert.That(createdCube.GetComponents<Component>(), Has.Length.EqualTo(1));
                Assert.That(createdCube.GetComponent<MeshFilter>(), Is.Null);
                Assert.That(createdCube.GetComponent<MeshRenderer>(), Is.Null);
                Assert.That(createdCube.GetComponent<BoxCollider>(), Is.Null);

                var empty = new object[] { State(sceneId, emptyId, "Empty", string.Empty, 1), null, null, true };
                Assert.That((bool)ensure.Invoke(null, empty), Is.True, empty[2] as string);
                createdEmpty = empty[1] as GameObject;
                Assert.That(createdEmpty, Is.Not.Null);
                Assert.That(createdEmpty.GetComponents<Component>(), Has.Length.EqualTo(1));

                // Reconciliation is idempotent and never guesses geometry from
                // a name. Warn once per live connection, not on every object.
                var repeated = new object[] { State(sceneId, cubeId, "Cube", string.Empty, 0), null, null, true };
                Assert.That((bool)ensure.Invoke(null, repeated), Is.True, repeated[2] as string);
                Assert.That(repeated[1], Is.SameAs(createdCube));
                var log = TeamForgeDiagnostics.Snapshot();
                const string notice = "A newly received live Hierarchy GameObject has Transform only.";
                Assert.That(log.Split(new[] { notice }, System.StringSplitOptions.None).Length - 1, Is.EqualTo(1));
                Assert.That(log, Does.Contain("saved Project baseline"));
                Assert.That(log, Does.Contain("will not guess a Unity primitive"));
            }
            finally
            {
                wasConnected.SetValue(null, previousConnected);
                warned.SetValue(null, previousWarned);
                TeamForgeDiagnostics.Configure(previousLevel);
                TeamForgeDiagnostics.Clear();
                TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(cubeId);
                TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(emptyId);
                if (createdCube != null) UnityEngine.Object.DestroyImmediate(createdCube);
                if (createdEmpty != null) UnityEngine.Object.DestroyImmediate(createdEmpty);
                Selection.activeObject = null;
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(temporaryFolder);
            }
        }

        [Test]
        public void RemoteRenamePreservesLiveTransformWhenHierarchyRecordTransformIsStale()
        {
            const string temporaryFolder = "Assets/__TeamForgePhase4HierarchyTests";
            if (!AssetDatabase.IsValidFolder(temporaryFolder))
            {
                AssetDatabase.CreateFolder("Assets", "__TeamForgePhase4HierarchyTests");
            }

            var scenePath = $"{temporaryFolder}/{System.Guid.NewGuid():N}.unity";
            GameObject target = null;
            var logicalId = string.Empty;
            try
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                target = new GameObject("Before Rename");
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                var sceneId = AssetDatabase.AssetPathToGUID(scenePath);
                Assert.That(sceneId, Is.Not.Empty);

                logicalId = TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(target);
                target.transform.localPosition = new Vector3(4.65f, 5.62f, 4.61f);

                var staleHierarchyState = new TeamForgeHierarchyState
                {
                    SceneId = sceneId,
                    ObjectId = logicalId,
                    Name = "After Rename",
                    ParentObjectId = string.Empty,
                    SiblingIndex = target.transform.GetSiblingIndex(),
                    Transform = new TeamForgeTransformState
                    {
                        LocalPosition = Vector3.zero,
                        LocalRotation = Quaternion.identity,
                        LocalScale = Vector3.one,
                    },
                    CreatedRevision = 1,
                    HierarchyRevision = 2,
                };

                var method = typeof(TeamForgeHierarchySyncService).GetMethod(
                    "EnsureAndApplyObject",
                    BindingFlags.Static | BindingFlags.NonPublic);
                Assert.That(method, Is.Not.Null);
                var arguments = new object[] { staleHierarchyState, null, null, false };

                var applied = (bool)method.Invoke(null, arguments);

                Assert.That(applied, Is.True, arguments[2] as string);
                Assert.That(arguments[1], Is.SameAs(target));
                Assert.That(target.name, Is.EqualTo("After Rename"));
                Assert.That(target.transform.localPosition, Is.EqualTo(new Vector3(4.65f, 5.62f, 4.61f)));
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(logicalId))
                {
                    TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(logicalId);
                }
                Selection.activeObject = null;
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(temporaryFolder);
            }
        }

        // A characterization gate, not a claim that native DestroyImmediate
        // fails to mark a Scene dirty. Exercise the real deletion paths with no
        // unrelated object updates that could mask the affected Scene's state.
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void AuthoritativeDeletionPersistsFromCleanScene(bool tombstone, bool primitives)
        {
            var name = "__TeamForgeDeleteEvidence_" + System.Guid.NewGuid().ToString("N");
            var folder = "Assets/" + name;
            AssetDatabase.CreateFolder("Assets", name);
            var path = folder + "/Affected.unity";
            var otherPath = folder + "/Unaffected.unity";
            var capability = typeof(TeamForgeConnectionService).GetProperty(
                nameof(TeamForgeConnectionService.PrimitiveTemplateSyncAvailable), BindingFlags.Public | BindingFlags.Static);
            var previousCapability = (bool)capability.GetValue(null);
            var previousSetup = EditorSceneManager.GetSceneManagerSetup();
            try
            {
                capability.GetSetMethod(true).Invoke(null, new object[] { primitives });
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var target = new GameObject("Authoritative delete fixture");
                Assert.That(EditorSceneManager.SaveScene(scene, path), Is.True);
                var sceneId = AssetDatabase.AssetPathToGUID(path);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(target, out var objectId), Is.True);
                var other = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                Assert.That(EditorSceneManager.SaveScene(other, otherPath), Is.True);
                Assert.That(scene.isDirty, Is.False);
                Assert.That(other.isDirty, Is.False);
                object[] arguments;
                string methodName;
                if (tombstone)
                {
                    methodName = "TryApplyAuthoritativeTombstones";
                    arguments = new object[] { new[] { new TeamForgeHierarchyTombstoneRecord
                    {
                        sceneId = sceneId, objectId = objectId, deletedRevision = 2, deletedByUserId = "fixture"
                    } }, null };
                }
                else
                {
                    methodName = "ApplyRemoteAppliedMessage";
                    arguments = new object[] { new HierarchyAppliedMessage
                    {
                        sceneId = sceneId, objectId = objectId, kind = "delete_object",
                        deletedObjectIds = new[] { objectId },
                    }, new List<TeamForgeHierarchyState>(), null };
                }
                var method = typeof(TeamForgeHierarchySyncService).GetMethod(methodName, BindingFlags.Static | BindingFlags.NonPublic);
                Assert.That((bool)method.Invoke(null, arguments), Is.True, arguments[arguments.Length - 1] as string);
                Assert.That(target == null, Is.True);
                Assert.That(scene.isDirty, Is.True, "Authoritative deletion must participate in normal Scene save.");
                Assert.That(other.isDirty, Is.False);
                Assert.That(EditorSceneManager.SaveScene(scene), Is.True);
                var reopened = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                Assert.That(reopened.GetRootGameObjects(), Is.Empty, "Deleted object reappeared after reopening saved Scene.");
            }
            finally
            {
                capability.GetSetMethod(true).Invoke(null, new object[] { previousCapability });
                Selection.activeObject = null;
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(folder);
                if (previousSetup.Length > 0 && System.Array.TrueForAll(previousSetup, item => !string.IsNullOrEmpty(item.path)))
                    EditorSceneManager.RestoreSceneManagerSetup(previousSetup);
            }
        }

        [Test]
        public void InitialSnapshotDeletesOfflineEditedTombstoneAndAcceptsMatchingDirtyLiveHierarchy()
        {
            const string temporaryFolder = "Assets/__TeamForgePhase4TombstoneTests";
            if (!AssetDatabase.IsValidFolder(temporaryFolder))
            {
                AssetDatabase.CreateFolder("Assets", "__TeamForgePhase4TombstoneTests");
            }

            var scenePath = $"{temporaryFolder}/{System.Guid.NewGuid():N}.unity";
            GameObject live = null;
            GameObject stale = null;
            var staleLogicalId = string.Empty;
            try
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                live = new GameObject("Live");
                stale = new GameObject("Stale Deleted");
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                var sceneId = AssetDatabase.AssetPathToGUID(scenePath);
                Assert.That(sceneId, Is.Not.Empty);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(live, out var liveId), Is.True);

                staleLogicalId = TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(stale);
                stale.name = "Offline Rename";
                stale.transform.localPosition = new Vector3(9, 8, 7);
                EditorSceneManager.MarkSceneDirty(scene);
                Assert.That(scene.isDirty, Is.True);

                var liveState = new TeamForgeHierarchyState
                {
                    SceneId = sceneId,
                    ObjectId = liveId,
                    Name = live.name,
                    ParentObjectId = string.Empty,
                    SiblingIndex = live.transform.GetSiblingIndex(),
                    Transform = TeamForgeTransformState.Capture(live.transform),
                    CreatedRevision = 1,
                    HierarchyRevision = 3,
                };
                var tombstones = new[]
                {
                    new TeamForgeHierarchyTombstoneRecord
                    {
                        sceneId = sceneId,
                        objectId = staleLogicalId,
                        deletedRevision = 3,
                        deletedByUserId = "editor-a",
                    },
                };

                var accepted = TeamForgeHierarchySyncService.PrepareInitialSnapshot(
                    new List<TeamForgeHierarchyState> { liveState }, tombstones, new[] { sceneId },
                    out var error, out var protectedPlayRow);
                Assert.That(protectedPlayRow, Is.Null, "An ordinary join does not inherit a Private Play witness.");

                Assert.That(accepted, Is.True, error);
                Assert.That(stale == null, Is.True, "Authoritative tombstone must delete the stale offline object.");
                Assert.That(live, Is.Not.Null);
                Assert.That(live.name, Is.EqualTo("Live"));
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(staleLogicalId))
                {
                    TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(staleLogicalId);
                }
                Selection.activeObject = null;
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(temporaryFolder);
            }
        }

        [Test]
        public void InitialSnapshotStillRejectsDirtyLiveHierarchyDivergenceAfterTombstoneCleanup()
        {
            const string temporaryFolder = "Assets/__TeamForgePhase4TombstoneSafetyTests";
            if (!AssetDatabase.IsValidFolder(temporaryFolder))
            {
                AssetDatabase.CreateFolder("Assets", "__TeamForgePhase4TombstoneSafetyTests");
            }

            var scenePath = $"{temporaryFolder}/{System.Guid.NewGuid():N}.unity";
            GameObject live = null;
            GameObject stale = null;
            var staleLogicalId = string.Empty;
            try
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                live = new GameObject("Live Authoritative");
                stale = new GameObject("Stale Deleted");
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                var sceneId = AssetDatabase.AssetPathToGUID(scenePath);
                Assert.That(TeamForgeObjectIdentity.TryGetGlobalObjectId(live, out var liveId), Is.True);
                staleLogicalId = TeamForgeHierarchyIdentityRegistry.GetOrCreateLogicalId(stale);

                var authoritativeLive = new TeamForgeHierarchyState
                {
                    SceneId = sceneId,
                    ObjectId = liveId,
                    Name = live.name,
                    ParentObjectId = string.Empty,
                    SiblingIndex = live.transform.GetSiblingIndex(),
                    Transform = TeamForgeTransformState.Capture(live.transform),
                    CreatedRevision = 1,
                    HierarchyRevision = 4,
                };

                live.name = "Unsaved Local Rename";
                stale.transform.localPosition = new Vector3(1, 2, 3);
                EditorSceneManager.MarkSceneDirty(scene);

                var tombstones = new[]
                {
                    new TeamForgeHierarchyTombstoneRecord
                    {
                        sceneId = sceneId,
                        objectId = staleLogicalId,
                        deletedRevision = 4,
                        deletedByUserId = "editor-a",
                    },
                };
                var accepted = TeamForgeHierarchySyncService.PrepareInitialSnapshot(
                    new List<TeamForgeHierarchyState> { authoritativeLive }, tombstones, new[] { sceneId },
                    out var error, out var protectedPlayRow);
                Assert.That(protectedPlayRow, Is.Null, "An ordinary join does not inherit a Private Play witness.");

                Assert.That(accepted, Is.False);
                Assert.That(stale == null, Is.True, "Tombstone delete must still dominate before live-edit safety rejection.");
                Assert.That(error, Does.Contain("unsaved Hierarchy/Transform changes"));
                Assert.That(live.name, Is.EqualTo("Unsaved Local Rename"), "Unrelated live dirty edit must not be overwritten.");
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(staleLogicalId))
                {
                    TeamForgeHierarchyIdentityRegistry.ForgetLiveObject(staleLogicalId);
                }
                Selection.activeObject = null;
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                AssetDatabase.DeleteAsset(temporaryFolder);
            }
        }

        [Test]
        public void HierarchyProtocolCapabilityAndSnapshotRoundTripRemainProtocolV1()
        {
            var hello = new HelloMessage
            {
                type = "hello",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = "hello-hierarchy",
                userName = "Editor A",
                projectId = "project-a",
                sessionId = "session-a",
                supportsPresence = true,
                supportsTransformSync = true,
                supportsHierarchySync = true,
            };
            var restoredHello = TeamForgeProtocol.Deserialize<HelloMessage>(TeamForgeProtocol.Serialize(hello));
            Assert.That(TeamForgeProtocol.Version, Is.EqualTo(1));
            Assert.That(restoredHello.supportsHierarchySync, Is.True);

            var snapshot = new HierarchySnapshotMessage
            {
                type = "hierarchy_snapshot",
                protocolVersion = TeamForgeProtocol.Version,
                requestId = "snapshot-hierarchy",
                serverRevision = 9,
                sceneIds = new[] { "scene-a", "scene-empty" },
                objects = new[] { State("scene-a", "tf:0123456789abcdef0123456789abcdef", "Child", string.Empty, 0).ToRecord() },
                tombstones = new[]
                {
                    new TeamForgeHierarchyTombstoneRecord
                    {
                        sceneId = "scene-a",
                        objectId = "tf:fedcba9876543210fedcba9876543210",
                        deletedRevision = 8,
                        deletedByUserId = "editor-b",
                    },
                },
            };
            var restoredSnapshot = TeamForgeProtocol.Deserialize<HierarchySnapshotMessage>(TeamForgeProtocol.Serialize(snapshot));
            Assert.That(restoredSnapshot.serverRevision, Is.EqualTo(9));
            Assert.That(restoredSnapshot.sceneIds, Is.EqualTo(new[] { "scene-a", "scene-empty" }));
            Assert.That(restoredSnapshot.objects, Has.Length.EqualTo(1));
            Assert.That(restoredSnapshot.tombstones, Has.Length.EqualTo(1));
            Assert.That(restoredSnapshot.objects[0].name, Is.EqualTo("Child"));
        }

        private static TeamForgeHierarchyState State(
            string sceneId,
            string objectId,
            string name,
            string parentObjectId,
            int siblingIndex)
        {
            return new TeamForgeHierarchyState
            {
                SceneId = sceneId,
                ObjectId = objectId,
                Name = name,
                ParentObjectId = parentObjectId,
                SiblingIndex = siblingIndex,
                Transform = new TeamForgeTransformState
                {
                    LocalPosition = Vector3.zero,
                    LocalRotation = Quaternion.identity,
                    LocalScale = Vector3.one,
                },
                CreatedRevision = 1,
                HierarchyRevision = 1,
            };
        }
    }
}
