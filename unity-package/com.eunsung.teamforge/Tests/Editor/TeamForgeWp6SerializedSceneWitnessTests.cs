using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeWp6SerializedSceneWitnessTests
    {
        private const string Folder = "Assets/__TeamForgeWp6SerializedSceneWitnessTests";

        private const string Yaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  m_Component:
  - component: {fileID: 201}
  - component: {fileID: 202}
--- !u!65 &201
BoxCollider:
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  m_GameObject: {fileID: 100}
  m_IsTrigger: 1
  m_Size: {x: 1, y: 2, z: 3}
  m_Center: {x: 0.000001, y: -2, z: 3}
--- !u!65 &202
BoxCollider:
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  m_GameObject: {fileID: 100}
  m_IsTrigger: 0
  m_Size: {x: 4, y: 5, z: 6}
  m_Center: {x: 0, y: 0, z: 0}
--- !u!1 &101
GameObject:
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  m_Component:
  - component: {fileID: 203}
--- !u!135 &203
SphereCollider:
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  m_GameObject: {fileID: 101}
  m_IsTrigger: 0
  m_Radius: 0.5
  m_Center: {x: 0, y: 1, z: 0}
";

        [Test]
        public void InspectorEvidenceRequiresAnExactUnambiguousSavedOwner()
        {
            const string flags = "  serializedVersion: 6\n  m_IsActive: 1\n  m_TagString: Untagged\n" +
                "  m_Layer: 0\n  m_StaticEditorFlags: 0\n";
            var source = Yaml.Replace("  m_Component:", flags + "  m_Component:")
                .Replace("--- !u!1 &100", "--- !u!1 &-9007199254740993");
            Assert.That(TeamForgeWp6YamlColliderWitness.TryReadInspectorFlags(source, out var rows), Is.True);
            Assert.That(rows[unchecked((ulong)-9007199254740993L)], Is.EqualTo((true, "Untagged", 0, 0)));
            foreach (var replacement in new[] { "", "  m_Layer: 00", "  m_Layer: 32", "  m_Layer: *other",
                "  m_Layer: 0\n  m_Layer: 4", "  m_Layer: 0\n  \"m_Layer\": 4" })
            {
                Assert.That(TeamForgeWp6YamlColliderWitness.TryReadInspectorFlags(
                    source.Replace("  m_Layer: 0", replacement), out _), Is.False, replacement);
            }
            Assert.That(TeamForgeWp6YamlColliderWitness.TryReadInspectorFlags(
                source + "--- !u!4 &-9007199254740993\nTransform:\n", out _), Is.False);
            // An old Collider observation does not need any of these optional
            // Inspector fields, nor is it proof of them.
            Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(Yaml, Observed(), out _), Is.True);
            Assert.That(TeamForgeWp6YamlColliderWitness.TryReadInspectorFlags(Yaml, out _), Is.False);
        }

        [Test]
        public void ReopenEvidenceReadsEscapedKoreanNameForTheExactOwner() =>
            AssertLocalizedInspectorOwner("\"\\uD050\\uBE0C (1)\"", "Untagged", "큐브 (1)", "Untagged");

        [Test]
        public void ReopenEvidenceReadsSpaceInPlainTagForTheExactOwner() =>
            AssertLocalizedInspectorOwner("Inspector", "Player Team", "Inspector", "Player Team");

        [Test]
        public void ReopenEvidenceReadsEscapedTagWithSpaceForTheExactOwner() =>
            AssertLocalizedInspectorOwner("플레이어", "\"\\uD300 One\"", "플레이어", "팀 One");

        [Test]
        public void ReopenEvidenceReadsMixedPlainAndEscapedNameForTheExactOwner() =>
            AssertLocalizedInspectorOwner("\"Player \\uD300\"", "플레이어", "Player 팀", "플레이어");

        private static void AssertLocalizedInspectorOwner(string name,
            string tag, string expectedName, string expectedTag)
        {
            var source = LocalizedInspectorSource(name, tag);
            Assert.That(TeamForgeWp6YamlColliderWitness.TryReadInspectorRows(source, out var rows, out var names), Is.True);
            Assert.That(names[100], Is.EqualTo(expectedName));
            Assert.That(rows[100].Tag, Is.EqualTo(expectedTag));
            Assert.That(names[101], Is.EqualTo("A"));
            Assert.That(rows[101].Tag, Is.EqualTo("Untagged"));
            Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(source, Observed(), out _), Is.True);
        }

        [Test]
        public void ReopenEvidenceRejectsUnsupportedScalarsWithoutGuessingTheName()
        {
            foreach (var bad in new[] { "\"\\uD55\"", "\"\\uD55Z\"", "\"\\uD800\"", "\"\\u000A\"",
                "\"\\u002Afoo\"", "\"\\\\uD55C\"", "\"\\uD55C\" # comment", "\"x\\ny\"", "*alias",
                "tail ", "\"\\uD55C", "\"\\uD55C\\\"\"", new string('x', 129) })
            {
                Assert.That(TeamForgeWp6YamlColliderWitness.TryReadInspectorRows(
                    LocalizedInspectorSource(bad, "Untagged"), out _, out var names), Is.True, bad);
                Assert.That(names.ContainsKey(100), Is.False, bad);
                Assert.That(names[101], Is.EqualTo("A"));
                Assert.That(TeamForgeWp6YamlColliderWitness.TryReadInspectorRows(
                    LocalizedInspectorSource("Cube", bad), out _, out _), Is.False, bad);
            }
        }

        private static string LocalizedInspectorSource(string name, string tag)
        {
            const string flags = "  serializedVersion: 6\n  m_IsActive: 1\n  m_Layer: 0\n  m_StaticEditorFlags: 0\n";
            return Yaml.Replace("\r\n", "\n").Replace("  m_Component:", flags + "  m_Component:")
                .Replace("--- !u!1 &100\nGameObject:", "--- !u!1 &100\nGameObject:\n  m_Name: " + name + "\n  m_TagString: " + tag)
                .Replace("--- !u!1 &101\nGameObject:", "--- !u!1 &101\nGameObject:\n  m_Name: A\n  m_TagString: Untagged");
        }

        private static List<TeamForgeWp6YamlColliderWitness.Collider> Observed()
        {
            return new List<TeamForgeWp6YamlColliderWitness.Collider> {
                new TeamForgeWp6YamlColliderWitness.Collider(
                    201, 100, true, true, 0.000001f, -2, 3, 1, 2, 3, 0),
                new TeamForgeWp6YamlColliderWitness.Collider(
                    202, 100, true, false, 0, 0, 0, 4, 5, 6, 0),
                new TeamForgeWp6YamlColliderWitness.Collider(
                    203, 101, false, false, 0, 1, 0, 0, 0, 0, 0.5f),
            };
        }

        [Test]
        public void ExactReadBufferHashAndPartialReadsAreRequiredBeforeDecoding()
        {
            var bytes = Encoding.UTF8.GetBytes(Yaml);
            using (var input = new BoundedReadFixture(bytes, bytes.Length, 7))
            {
                Assert.That(TeamForgeWp6SerializedSceneWitness.TryReadVerifiedText(
                    input, HashBytes(bytes), out var text, out var error), Is.True, error);
                Assert.That(text, Is.EqualTo(Yaml));
                Assert.That(input.BytesRead, Is.EqualTo(bytes.Length));
            }

            // A pre-read and post-read pathname hash can both match while
            // the intervening read sees different bytes. The buffer's own
            // digest must refuse that intermediate generation.
            var substituted = Encoding.UTF8.GetBytes(Yaml.Replace("0.000001", "0.000002"));
            var expectedBefore = HashBytes(bytes);
            using (var input = new MemoryStream(substituted))
            {
                Assert.That(TeamForgeWp6SerializedSceneWitness.TryReadVerifiedText(
                    input, expectedBefore, out var text, out _), Is.False);
                Assert.That(text, Is.Null);
            }
            Assert.That(HashBytes(bytes), Is.EqualTo(expectedBefore),
                "Restoring the original file generation must not validate substituted parsed bytes.");
        }

        [Test]
        public void BoundedReaderRefusesOversizeBeforeReadAndGrowthWithinOneSentinelByte()
        {
            var bytes = Encoding.UTF8.GetBytes(Yaml);
            using (var input = new BoundedReadFixture(bytes,
                (long)TeamForgeWp6YamlColliderWitness.MaximumSerializedBytes + 1))
            {
                Assert.That(TeamForgeWp6SerializedSceneWitness.TryReadVerifiedText(
                    input, HashBytes(bytes), out _, out _), Is.False);
                Assert.That(input.BytesRead, Is.Zero,
                    "Oversized declared lengths must be refused before allocation or reading.");
            }
            using (var input = new BoundedReadFixture(bytes, bytes.Length - 8, 7))
            {
                Assert.That(TeamForgeWp6SerializedSceneWitness.TryReadVerifiedText(
                    input, HashBytes(bytes), out var text, out _), Is.False);
                Assert.That(text, Is.Null);
                Assert.That(input.BytesRead, Is.EqualTo(bytes.Length - 7),
                    "A growing file must cost at most the original bounded length plus one byte.");
            }
            using (var input = new BoundedReadFixture(bytes, bytes.Length + 8))
                Assert.That(TeamForgeWp6SerializedSceneWitness.TryReadVerifiedText(
                    input, HashBytes(bytes), out _, out _), Is.False,
                    "A truncated read cannot return a partial verified text Scene.");
            var malformedUtf8 = new byte[] { 0xc3, 0x28 };
            using (var input = new MemoryStream(malformedUtf8))
                Assert.That(TeamForgeWp6SerializedSceneWitness.TryReadVerifiedText(
                    input, HashBytes(malformedUtf8), out _, out _), Is.False,
                    "Matching a digest does not make malformed UTF-8 valid Scene text.");
        }

        private sealed class BoundedReadFixture : MemoryStream
        {
            private readonly long _reportedLength;
            private readonly int _maximumRead;

            internal BoundedReadFixture(byte[] bytes, long reportedLength,
                int maximumRead = int.MaxValue) : base(bytes)
            {
                _reportedLength = reportedLength;
                _maximumRead = maximumRead;
            }

            public override long Length => _reportedLength;
            internal int BytesRead { get; private set; }

            public override int Read(byte[] buffer, int offset, int count)
            {
                var read = base.Read(buffer, offset, Math.Min(count, _maximumRead));
                BytesRead += read;
                return read;
            }

            public override int ReadByte()
            {
                var value = base.ReadByte();
                if (value >= 0) BytesRead++;
                return value;
            }
        }

        private static string HashBytes(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes))
                    .Replace("-", string.Empty).ToLowerInvariant();
        }

        [Test]
        public void CanonicalUnityYamlAndTwoSameTypeCollidersMatchByExactOwnerAndFileId()
        {
            var entries = Observed();
            entries.Reverse();
            Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(Yaml, entries, out var error),
                Is.True, error);
            var unityEmptyScalar = Yaml.Replace("  m_IsTrigger: 1",
                "  m_EditorClassIdentifier:\n  m_IsTrigger: 1");
            Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(
                unityEmptyScalar, entries, out error), Is.True, error,
                "Unity allows empty unrelated m_ scalar values in actual Scene YAML.");
        }

        [Test]
        public void Unity6SceneRootsUsesLargeClassIdWithValidSignedFileId()
        {
            var text = Yaml +
                "--- !u!1660057539 &9223372036854775807\n" +
                "SceneRoots:\n" +
                "  m_Roots:\n" +
                "  - {fileID: 100}\n" +
                "  - {fileID: 101}\n";
            Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(
                text, Observed(), out var error), Is.True, error);
            Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(
                text.Replace("1660057539", "99999999999"), Observed(), out _), Is.False);
            Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(
                text.Replace("9223372036854775807", "9223372036854775808"),
                Observed(), out _), Is.False);
        }

        [Test]
        public void NegativeSignedUnitySceneFileIdsMatchExactGlobalObjectIdBitPatterns()
        {
            var ids = new[] { ("100", "-100"), ("101", "-101"),
                ("201", "-201"), ("202", "-202"), ("203", "-203") };
            var sample = Yaml;
            // Replace only structured YAML ID occurrences, not property values.
            foreach (var pair in ids)
                sample = sample.Replace("&" + pair.Item1, "&" + pair.Item2)
                    .Replace("fileID: " + pair.Item1 + "}", "fileID: " + pair.Item2 + "}");
            var entries = new System.Collections.Generic.List<TeamForgeWp6YamlColliderWitness.Collider> {
                new TeamForgeWp6YamlColliderWitness.Collider(
                    unchecked((ulong)-201L), unchecked((ulong)-100L),
                    true, true, 0.000001f, -2, 3, 1, 2, 3, 0),
                new TeamForgeWp6YamlColliderWitness.Collider(
                    unchecked((ulong)-202L), unchecked((ulong)-100L),
                    true, false, 0, 0, 0, 4, 5, 6, 0),
                new TeamForgeWp6YamlColliderWitness.Collider(
                    unchecked((ulong)-203L), unchecked((ulong)-101L),
                    false, false, 0, 1, 0, 0, 0, 0, 0.5f),
            };
            Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(sample, entries,
                out var error), Is.True, error);
            Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(
                sample.Replace("fileID: -201}", "fileID: -202}"),
                entries, out _), Is.False);
            Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(
                sample.Replace("&-201", "&-9223372036854775809"),
                entries, out _), Is.False);
        }

        [Test]
        public void TinyFloatChangeMissingColliderDuplicateIdsAndOwnerConflictsFailClosed()
        {
            var entries = Observed();
            foreach (var yaml in new [] {
                Yaml.Replace("0.000001", "0.000002"),
                Yaml.Replace("  m_IsTrigger: 1", "  m_IsTrigger: 0"),
                Yaml.Replace("  m_GameObject: {fileID: 101}", "  m_GameObject: {fileID: 100}"),
                Yaml.Replace("  - component: {fileID: 203}", "  - component: {fileID: 202}"),
                Yaml.Replace("m_Radius: 0.5", "m_Radius: -0.5"),
                Yaml.Replace("  m_Size: {x: 1, y: 2, z: 3}",
                    "  m_Size: {x: 1, y: 2, z: 3}\n  m_Size: {x: 1, y: 2, z: 3}"),
                Yaml.Replace("--- !u!65 &202", "--- !u!65 &201"),
                Yaml.Replace("--- !u!135 &203", "--- !u!135 &204"),
            })
            {
                Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(yaml, entries, out _),
                    Is.False, "Mismatch must not return an accepted partial Scene.");
            }
            entries.RemoveAt(0);
            Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(Yaml, entries, out _),
                Is.False, "All allowlisted serialized Colliders must be represented.");
        }

        [Test]
        public void ColliderListedByItsOwnerAndAnotherGameObjectFailsClosed()
        {
            var ambiguous = Yaml.Replace("  - component: {fileID: 203}",
                "  - component: {fileID: 203}\n  - component: {fileID: 201}");
            Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(
                ambiguous, Observed(), out var error), Is.False);
            Assert.That(error, Does.Contain("owned by another object"));
        }

        [Test]
        public void UnsupportedPrefabBinaryYamlSchemaAndOversizedInputNeverPass()
        {
            var entries = Observed();
            foreach (var yaml in new [] {
                "not Unity yaml",
                Yaml.Replace("%YAML 1.1", "%YAML 1.2"),
                Yaml.Replace("m_PrefabInstance: {fileID: 0}", "m_PrefabInstance: {fileID: 42}"),
                Yaml + "--- !u!1001 &204\nPrefabInstance:\n",
                Yaml + "--- !u!65 &999 stripped\nBoxCollider:\n",
                Yaml.Replace("m_IsTrigger: 1", "m_IsTrigger: true"),
                Yaml.Replace("m_Radius: 0.5", "m_Radius: NaN"),
                Yaml.Replace("m_Radius: 0.5", "m_Radius:"),
                Yaml.Replace("  m_IsTrigger: 1", "  m_IsTrigger:"),
                Yaml.Replace("  m_IsTrigger: 1",
                    "  m_EditorClassIdentifier:\n  m_EditorClassIdentifier:\n  m_IsTrigger: 1"),
                Yaml.Replace("  - component: {fileID: 201}",
                    "  - component: {fileID: 201}\n  - component: {fileID: 201}"),
                Yaml.Replace("  m_GameObject: {fileID: 100}", "  m_GameObject: {fileID: 0}"),
            })
                Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(yaml, entries, out _), Is.False);
            Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(
                new string('x', TeamForgeWp6YamlColliderWitness.MaximumSerializedBytes + 1),
                entries, out _), Is.False);
            Assert.That(TeamForgeWp6YamlColliderWitness.TryVerify(Yaml, null, out _), Is.False);
        }

        [Test]
        public void ActualSavedUnitySceneMatchesExactSerializedColliderValuesWithoutWrites()
        {
            var scenePath = PrepareScenePath();
            Scene scene = default;
            try
            {
                scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var first = new GameObject("two copies");
                SceneManager.MoveGameObjectToScene(first, scene);
                var boxA = first.AddComponent<BoxCollider>();
                boxA.isTrigger = true;
                boxA.center = new Vector3(0.000001f, -2f, 3f);
                boxA.size = new Vector3(1f, 2f, 3f);
                var boxB = first.AddComponent<BoxCollider>();
                boxB.size = new Vector3(4f, 5f, 6f);
                var child = new GameObject("nested sphere");
                child.transform.SetParent(first.transform);
                var sphere = child.AddComponent<SphereCollider>();
                sphere.radius = 0.5f;
                sphere.center = new Vector3(0f, 1f, 0f);

                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                AssetDatabase.ImportAsset(scenePath, ImportAssetOptions.ForceSynchronousImport);
                Assert.That(TeamForgeBaselineFingerprint.TryCaptureActiveScene(
                    out var baseline, out var error), Is.True, error);
                var metaHash = HashMeta(scenePath);
                var undoGroup = Undo.GetCurrentGroup();

                Assert.That(TeamForgeWp6SerializedSceneWitness.TryCapture(
                    baseline, metaHash, out var proof, out error), Is.True, error);
                Assert.That(proof.ColliderCount, Is.EqualTo(3));
                Assert.That(proof.Source.Inventory.Observations.Count, Is.EqualTo(3));
                Assert.That(proof.Source.SceneFileSha256, Is.EqualTo(baseline.sha256));
                Assert.That(scene.isDirty, Is.False);
                Assert.That(Undo.GetCurrentGroup(), Is.EqualTo(undoGroup));

                EditorSceneManager.MarkSceneDirty(scene);
                Assert.That(TeamForgeWp6SerializedSceneWitness.TryCapture(
                    baseline, metaHash, out var refused, out _), Is.False);
                Assert.That(refused, Is.Null);
            }
            finally { Cleanup(scene, scenePath); }
        }

        [Test]
        public void ExternallyEditedSceneByteSourceRefusesToAttestLoadedValues()
        {
            var scenePath = PrepareScenePath();
            Scene scene = default;
            try
            {
                scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var owner = new GameObject("source");
                SceneManager.MoveGameObjectToScene(owner, scene);
                owner.AddComponent<BoxCollider>();
                Assert.That(EditorSceneManager.SaveScene(scene, scenePath), Is.True);
                AssetDatabase.ImportAsset(scenePath, ImportAssetOptions.ForceSynchronousImport);
                Assert.That(TeamForgeBaselineFingerprint.TryCaptureActiveScene(
                    out var baseline, out var error), Is.True, error);
                var metaHash = HashMeta(scenePath);
                File.AppendAllText(scenePath, "\n# source changed outside the Editor\n");
                Assert.That(TeamForgeWp6SerializedSceneWitness.TryCapture(
                    baseline, metaHash, out var proof, out _), Is.False);
                Assert.That(proof, Is.Null);
            }
            finally { Cleanup(scene, scenePath); }
        }

        private static string HashMeta(string path)
        {
            using (var sha = SHA256.Create())
            using (var file = File.OpenRead(path + ".meta"))
                return BitConverter.ToString(sha.ComputeHash(file))
                    .Replace("-", string.Empty).ToLowerInvariant();
        }

        private static string PrepareScenePath()
        {
            if (!AssetDatabase.IsValidFolder(Folder))
                AssetDatabase.CreateFolder("Assets", "__TeamForgeWp6SerializedSceneWitnessTests");
            return Folder + "/" + Guid.NewGuid().ToString("N") + ".unity";
        }

        private static void Cleanup(Scene scene, string path)
        {
            if (scene.IsValid() && scene.isLoaded)
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(path);
            if (AssetDatabase.IsValidFolder(Folder) &&
                AssetDatabase.FindAssets(string.Empty, new[] { Folder }).Length == 0)
                AssetDatabase.DeleteAsset(Folder);
        }
    }
}
