using System;
using System.IO;
using NUnit.Framework;
using UnityEngine;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeTransformRecoveryStoreTests
    {
        private string directory;
        private string recoveryPath;

        [SetUp]
        public void SetUp()
        {
            directory = Path.Combine(Directory.GetCurrentDirectory(), "Library", "TeamForgeRecoveryTest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            recoveryPath = Path.Combine(directory, "recovery.json");
        }

        [TearDown]
        public void TearDown() { if (Directory.Exists(directory)) Directory.Delete(directory, true); }

        [Test]
        public void MissingCheckpointIsEmptyButDirectoryAtCheckpointRequiresRepair()
        {
            var empty = new TeamForgeTransformRecoveryStore(recoveryPath);
            Assert.That(empty.Load(out var error), Is.True, error);
            Assert.That(empty.Rows(), Is.Empty);

            Directory.CreateDirectory(recoveryPath);
            var retained = Path.Combine(recoveryPath, "기존 기록.txt");
            var retainedBytes = new byte[] { 0x00, 0x53, 0xC3, 0xA9, 0x0D, 0x0A, 0xFF };
            File.WriteAllBytes(retained, retainedBytes);
            var blocked = new TeamForgeTransformRecoveryStore(recoveryPath);
            Assert.That(blocked.Load(out error), Is.False);
            Assert.That(error, Does.Contain("could not be verified"));

            var row = NewRow();
            Assert.That(blocked.Put(row, out _), Is.False);
            CollectionAssert.AreEqual(retainedBytes, File.ReadAllBytes(retained), "Put must preserve the unrelated file.");
            Assert.That(blocked.Remove(row.Key, out error), Is.False);
            Assert.That(error, Does.Contain("requires repair or export"));
            CollectionAssert.AreEqual(retainedBytes, File.ReadAllBytes(retained), "Remove must preserve exact bytes too.");
            Assert.That(blocked.Rows(), Is.Empty);
            CollectionAssert.AreEquivalent(new[] { retained }, Directory.GetFiles(recoveryPath));
            Assert.That(Directory.GetFiles(directory, "*.tmp"), Is.Empty);
        }

        [Test]
        public void ReloadPreservesDesiredPoseAndRequiresReviewOfRetiredRequest()
        {
            var row = NewRow();
            var first = new TeamForgeTransformRecoveryStore(recoveryPath);
            Assert.That(first.Put(row, out var error), Is.True, error);

            var resumed = new TeamForgeTransformRecoveryStore(recoveryPath);
            Assert.That(resumed.Load(out error), Is.True, error);
            Assert.That(resumed.TryGet(row.Key, out var recovered), Is.True);
            Assert.That(recovered.needsReview, Is.True);
            Assert.That(recovered.authorityEpoch, Is.EqualTo(row.authorityEpoch));
            Assert.That(recovered.operationId, Is.EqualTo(row.operationId));
            Assert.That(recovered.before.LocalPosition, Is.EqualTo(new Vector3(4, 1, -2)));
            Assert.That(recovered.desired.LocalPosition, Is.EqualTo(new Vector3(6, 1, -2)));

            Assert.That(resumed.ConfirmShared(NewRow().scope.Key, row.sceneId, row.objectId, row.desired, out error), Is.True, error);
            Assert.That(resumed.TryGet(row.Key, out _), Is.True, "Another durable lineage cannot confirm this intent.");
            Assert.That(resumed.ConfirmShared(row.scope.Key, row.sceneId, row.objectId, row.before, out error), Is.True, error);
            Assert.That(resumed.TryGet(row.Key, out _), Is.True, "Restoring the confirmed pose keeps the desired pose for review.");
            Assert.That(resumed.ConfirmShared(row.scope.Key, row.sceneId, row.objectId, row.desired, out error), Is.True, error);
            Assert.That(resumed.Rows(), Is.Empty);
        }

        [Test]
        public void ReviewedLayoutSurvivesAPositionOnlyReceiptAndReload()
        {
            var row = NewRow();
            row.needsReview = true;
            var positionOnly = row.desired.Clone();
            row.desired.HasRectLayout = true;
            row.desired.SizeDelta = new Vector2(260, 80);
            var store = new TeamForgeTransformRecoveryStore(recoveryPath);
            Assert.That(store.Put(row, out var error), Is.True, error);
            Assert.That(store.ConfirmShared(row.scope.Key, row.sceneId, row.objectId, positionOnly, out error), Is.True, error);
            var resumed = new TeamForgeTransformRecoveryStore(recoveryPath);
            Assert.That(resumed.Load(out error), Is.True, error);
            Assert.That(resumed.TryGet(row.Key, out var saved), Is.True);
            Assert.That(saved.desired.SizeDelta, Is.EqualTo(row.desired.SizeDelta));
            var invalid = row.desired.Clone();
            invalid.SizeDelta.x = float.NaN;
            Assert.That(TeamForgeTransformRecoveryRow.ValidPose(invalid), Is.False);
            var tiny = row.desired.Clone();
            tiny.SizeDelta.x = 260.00003f;
            Assert.That(tiny.SizeDelta.x, Is.Not.EqualTo(row.desired.SizeDelta.x));
            Assert.That(tiny.ApproximatelyEquals(row.desired), Is.True);
            Assert.That(resumed.ConfirmShared(row.scope.Key, row.sceneId, row.objectId, tiny, out error), Is.True, error);
            Assert.That(resumed.Rows(), Has.Count.EqualTo(1));
            var resizedViewport = row.desired.Clone();
            resizedViewport.LocalPosition = Vector3.up;
            Assert.That(resumed.ConfirmShared(row.scope.Key, row.sceneId, row.objectId, resizedViewport, out error), Is.True, error);
            Assert.That(resumed.Rows(), Is.Empty);
        }

        [Test]
        public void CorruptArchiveRemainsAvailableForRepair()
        {
            const string existing = "{\"payload\":\"unverified\",\"checksum\":\"invalid\"}";
            File.WriteAllText(recoveryPath, existing);
            var store = new TeamForgeTransformRecoveryStore(recoveryPath);
            Assert.That(store.Load(out _), Is.False);
            var row = NewRow();
            Assert.That(store.Put(row, out var putError), Is.False);
            Assert.That(putError, Does.Contain("requires repair or export"));
            Assert.That(store.Remove(row.Key, out var removeError), Is.False);
            Assert.That(removeError, Is.EqualTo(putError));
            Assert.That(store.Rows(), Is.Empty);
            Assert.That(File.ReadAllText(recoveryPath), Is.EqualTo(existing));
        }

        [Test]
        public void FailedCheckpointRetainsNewIntentButReopenKeepsPriorDurableRowUntilRetry()
        {
            var previous = NewRow();
            var store = new TeamForgeTransformRecoveryStore(recoveryPath);
            Assert.That(store.Put(previous, out var error), Is.True, error);
            var priorBytes = File.ReadAllBytes(recoveryPath);
            var retainedPath = Path.Combine(directory, "prior-recovery.json");

            // A directory occupying the final filename makes the atomic
            // replacement fail without timing, permissions, or a real disk fault.
            File.Move(recoveryPath, retainedPath);
            Directory.CreateDirectory(recoveryPath);
            var updated = previous.Copy();
            updated.desired.LocalPosition = new Vector3(9, 1, -2);
            updated.operationId = Guid.NewGuid().ToString("N");
            Assert.That(store.Put(updated, out error), Is.False);
            Assert.That(string.IsNullOrEmpty(error), Is.False);
            Assert.That(store.TryGet(previous.Key, out var volatileRow), Is.True);
            Assert.That(volatileRow.desired.LocalPosition, Is.EqualTo(updated.desired.LocalPosition));
            Assert.That(volatileRow.operationId, Is.EqualTo(updated.operationId));
            Assert.That(File.ReadAllBytes(retainedPath), Is.EqualTo(priorBytes));
            Assert.That(Directory.GetFiles(directory, "*.tmp"), Is.Empty);

            Directory.Delete(recoveryPath);
            File.Move(retainedPath, recoveryPath);
            var beforeRetry = new TeamForgeTransformRecoveryStore(recoveryPath);
            Assert.That(beforeRetry.Load(out error), Is.True, error);
            Assert.That(beforeRetry.TryGet(previous.Key, out var durableRow), Is.True);
            Assert.That(durableRow.desired.LocalPosition, Is.EqualTo(previous.desired.LocalPosition));
            Assert.That(durableRow.operationId, Is.EqualTo(previous.operationId));

            Assert.That(store.Put(volatileRow, out error), Is.True, error);
            var afterRetry = new TeamForgeTransformRecoveryStore(recoveryPath);
            Assert.That(afterRetry.Load(out error), Is.True, error);
            Assert.That(afterRetry.Rows().Count, Is.EqualTo(1));
            Assert.That(afterRetry.TryGet(previous.Key, out var retried), Is.True);
            Assert.That(retried.desired.LocalPosition, Is.EqualTo(updated.desired.LocalPosition));
            Assert.That(retried.operationId, Is.EqualTo(updated.operationId));
            Assert.That(retried.needsReview, Is.True);
        }

        private static TeamForgeTransformRecoveryRow NewRow() => new TeamForgeTransformRecoveryRow
        {
            scope = new TeamForgeTransformRecoveryScope
            {
                projectId = "editor-project", sessionId = "shared-session", projectUuid = Guid.NewGuid().ToString("D"),
                durableSessionId = Guid.NewGuid().ToString("D"), manifestHash = new string('a', 64),
                descriptorHash = new string('b', 64), baselineRevision = 1,
            },
            sceneId = new string('c', 32), scenePath = "Assets/Shared.unity", objectId = "tf:" + new string('d', 32),
            parentObjectId = string.Empty, authorityEpoch = Guid.NewGuid().ToString("D"), operationId = Guid.NewGuid().ToString("N"),
            desired = new TeamForgeTransformState { LocalPosition = new Vector3(6, 1, -2) },
            before = new TeamForgeTransformState { LocalPosition = new Vector3(4, 1, -2) },
        };
    }
}
