using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    public class TeamForgeInspectorProjectionTests
    {
        [Test]
        public void ProjectionPreservesEveryFieldEqualityPattern()
        {
            // For each field, three distinct values represent every equality pattern
            // among the baseline, live object and peer receipt.
            var tags = new[] { "Untagged", "Player", "EditorOnly" };
            for (var pattern = 0; pattern < 19683; pattern++)
            {
                var value = pattern;
                var before = Next(ref value, tags);
                var local = Next(ref value, tags);
                var peer = Next(ref value, tags);
                var applied = TeamForgeInspectorProjection.TryProject(before, local, peer, out var projection);

                // Pick only differing local edits; the first incompatible edit
                // preserves the entire peer receipt, not just its conflicting field.
                var tag = Decide(before.Tag, local.Tag, peer.Tag);
                var layer = Decide(before.Layer, local.Layer, peer.Layer);
                var flags = Decide(before.StaticFlags, local.StaticFlags, peer.StaticFlags);
                var accepted = local != before && tag.Allowed && layer.Allowed && flags.Allowed;
                if (applied != accepted || projection != (accepted ? (tag.Value, layer.Value, flags.Value) : peer))
                    Assert.Fail($"Unexpected projection for {before}, {local}, {peer}: {applied}, {projection}");
            }
        }

        private static (string Tag, int Layer, int StaticFlags) Next(ref int value, string[] tags)
        {
            var result = (tags[value % 3], value / 3 % 3, value / 9 % 3);
            value /= 27;
            return result;
        }

        private static (bool Allowed, T Value) Decide<T>(T baseline, T local, T peer)
        {
            var equal = System.Collections.Generic.EqualityComparer<T>.Default;
            if (equal.Equals(local, baseline)) return (true, peer);
            return (equal.Equals(peer, baseline) || equal.Equals(peer, local), local);
        }
    }
}
