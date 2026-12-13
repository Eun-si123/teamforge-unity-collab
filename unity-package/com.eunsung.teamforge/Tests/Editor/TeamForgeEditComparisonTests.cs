using NUnit.Framework;
using UnityEngine;

namespace EunSung.TeamForge
{
    public sealed class TeamForgeEditComparisonTests
    {
        private static TeamForgeEditComparison.Receipt Receipt(string peer) => new TeamForgeEditComparison.Receipt
        {
            Context = TeamForgeEditComparison.Fingerprint("same candidate and object"),
            Connection = TeamForgeEditComparison.Fingerprint("connection", peer),
            Revision = 9007199254740991,
            Hierarchy = TeamForgeEditComparison.Fingerprint("same hierarchy"),
            Pose = TeamForgeEditComparison.Fingerprint("same pose"),
            Visual = TeamForgeEditComparison.Fingerprint("same visuals"),
            Collider = TeamForgeEditComparison.Fingerprint("same collider"),
        };

        [Test]
        public void ComparisonCodeCarriesOnlyFingerprintsAndRoundTripsLargeRevision()
        {
            var original = Receipt("private peer name");
            var code = TeamForgeEditComparison.Encode(original);
            Assert.That(code.Length, Is.LessThan(TeamForgeEditComparison.MaxCodeLength));
            Assert.That(code, Does.Not.Contain("private peer name").And.Not.Contain("same hierarchy"));
            Assert.That(TeamForgeEditComparison.TryDecode(code, out var decoded), Is.True);
            Assert.That(TeamForgeEditComparison.Encode(decoded), Is.EqualTo(code));
            Assert.That(decoded.Revision, Is.EqualTo(original.Revision));
            Assert.That(TeamForgeEditComparison.Fingerprint("A", "BC"), Is.Not.EqualTo(TeamForgeEditComparison.Fingerprint("AB", "C")));
            Assert.That(TeamForgeEditComparison.TryDecode(new string('x', 513), out _), Is.False);
            Assert.That(TeamForgeEditComparison.TryDecode(code.Replace(".9007199254740991.", ".9223372036854775808."), out _), Is.False);
            Assert.That(TeamForgeEditComparison.TryDecode(code + ".", out _), Is.False);
        }

        [Test]
        public void ComparisonRejectsOwnDisconnectedDifferentTargetAndOldRevisionCodes()
        {
            var local = Receipt("host");
            var peer = Receipt("guest");
            bool Present(string connection) => connection == peer.Connection;
            Assert.That(TeamForgeEditComparison.Compare(local, peer, Present), Does.StartWith("MATCH"));
            Assert.That(TeamForgeEditComparison.Compare(local, local, _ => true), Does.StartWith("NOT COMPARABLE"));
            Assert.That(TeamForgeEditComparison.Compare(local, peer, _ => false), Does.Contain("currently"));
            peer.Context = TeamForgeEditComparison.Fingerprint("different Scene selection");
            Assert.That(TeamForgeEditComparison.Compare(local, peer, Present), Does.Contain("selected object"));
            peer.Context = local.Context;
            peer.Revision--;
            Assert.That(TeamForgeEditComparison.Compare(local, peer, Present), Does.Contain("revision changed"));
        }

        [Test]
        public void ComparisonNamesDifferentObservationsAndDoesNotPassUnsupportedColliders()
        {
            var local = Receipt("host");
            var peer = Receipt("guest");
            peer.Hierarchy = peer.Pose = peer.Visual = peer.Collider = TeamForgeEditComparison.Fingerprint("changed");
            Assert.That(TeamForgeEditComparison.Compare(local, peer, _ => true),
                Does.StartWith("DIFFERENT").And.Contain("Hierarchy").And.Contain("Transform").And.Contain("mesh").And.Contain("Collider"));
            local.Collider = peer.Collider = "-";
            Assert.That(TeamForgeEditComparison.Compare(local, peer, _ => true), Does.Contain("Collider configuration not covered"));
        }

        [Test]
        public void ComparisonColliderProbeReadsActualUnityPropertiesWithoutMutatingObjects()
        {
            var left = new GameObject("Left");
            var right = new GameObject("Right");
            try
            {
                var leftBox = left.AddComponent<BoxCollider>();
                var rightBox = right.AddComponent<BoxCollider>();
                Assert.That(TeamForgeEditComparisonWindow.ColliderFingerprint(left), Is.EqualTo(TeamForgeEditComparisonWindow.ColliderFingerprint(right)));
                rightBox.center = Vector3.right;
                Assert.That(TeamForgeEditComparisonWindow.ColliderFingerprint(left), Is.Not.EqualTo(TeamForgeEditComparisonWindow.ColliderFingerprint(right)));
                Assert.That(leftBox.center, Is.EqualTo(Vector3.zero));
                right.AddComponent<SphereCollider>();
                Assert.That(TeamForgeEditComparisonWindow.ColliderFingerprint(right), Is.EqualTo("-"));
            }
            finally
            {
                Object.DestroyImmediate(left);
                Object.DestroyImmediate(right);
            }
        }
    }
}
