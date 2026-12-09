using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    // The ledger only decides whether one unchanged native Cube/Sphere share
    // outcome is attempted or reported again. It never carries authority and
    // never touches a GameObject; these tests pin that bounded behaviour.
    public sealed class TeamForgeNativePrimitiveShareRecoveryTests
    {
        [Test]
        public void ReportedFailureSuspendsTheRepeatNoticeWithoutBlockingARetry()
        {
            var ledger = new TeamForgeNativePrimitiveShareLedger();

            Assert.That(ledger.MarkNoticeIssued("scene", "tf:a", "Connect with shared Cube and Sphere enabled."), Is.True,
                "The first failure must reach the user.");
            Assert.That(ledger.MarkNoticeIssued("scene", "tf:a", "Connect with shared Cube and Sphere enabled."), Is.False,
                "An unchanged failure must not repeat on every Hierarchy scan.");
            Assert.That(ledger.MarkNoticeIssued("scene", "tf:a", "The shared primitive request could not be sent."), Is.True,
                "A different reason is new information.");
            Assert.That(ledger.TryGetRefusal("scene", "tf:a", out _), Is.False,
                "A reported failure alone must not block a later attempt.");
        }

        [Test]
        public void RefusedShareIsRememberedForTheSessionAndReportedOnce()
        {
            var ledger = new TeamForgeNativePrimitiveShareLedger();
            ledger.Refuse("scene", "tf:a", "authority_epoch_stale");

            Assert.That(ledger.TryGetRefusal("scene", "tf:a", out var reason), Is.True);
            Assert.That(reason, Is.EqualTo("authority_epoch_stale"));
            Assert.That(ledger.MarkNoticeIssued("scene", "tf:a", reason), Is.True,
                "A refusal caused by the Coordinator is reported once.");
            Assert.That(ledger.MarkNoticeIssued("scene", "tf:a", reason), Is.False);
            Assert.That(ledger.TryGetRefusal("scene", "tf:a", out _), Is.True,
                "Reporting must not silently clear the refusal.");

            ledger.Forget("scene", "tf:a");
            Assert.That(ledger.TryGetRefusal("scene", "tf:a", out _), Is.False,
                "An explicit retry clears exactly that object.");
            Assert.That(ledger.Count, Is.Zero);
        }

        [Test]
        public void RefusalIsScopedToTheExactSceneAndObject()
        {
            var ledger = new TeamForgeNativePrimitiveShareLedger();
            ledger.Refuse("scene-a", "tf:a", "lock_required");

            Assert.That(ledger.TryGetRefusal("scene-a", "tf:a", out _), Is.True);
            Assert.That(ledger.TryGetRefusal("scene-b", "tf:a", out _), Is.False);
            Assert.That(ledger.TryGetRefusal("scene-a", "tf:b", out _), Is.False);
            Assert.That(ledger.Count, Is.EqualTo(1));
        }

        [Test]
        public void BlankRefusalStillExplainsItselfAndLongReasonsStayBounded()
        {
            var ledger = new TeamForgeNativePrimitiveShareLedger();
            ledger.Refuse("scene", "tf:empty", "  ");
            Assert.That(ledger.TryGetRefusal("scene", "tf:empty", out var fallback), Is.True);
            Assert.That(fallback, Is.Not.Empty);

            ledger.Refuse("scene", "tf:long", new string('x', 500));
            Assert.That(ledger.TryGetRefusal("scene", "tf:long", out var clamped), Is.True);
            Assert.That(clamped.Length, Is.EqualTo(200),
                "A peer-supplied reason must not grow the Editor status without bound.");
        }

        [Test]
        public void NewConnectionForgetsEveryRefusal()
        {
            var ledger = new TeamForgeNativePrimitiveShareLedger();
            ledger.Refuse("scene", "tf:a", "authority_epoch_stale");
            ledger.MarkNoticeIssued("scene", "tf:b", "Connect with shared Cube and Sphere enabled.");
            Assert.That(ledger.Count, Is.EqualTo(2));

            ledger.Clear();

            Assert.That(ledger.Count, Is.Zero);
            Assert.That(ledger.TryGetRefusal("scene", "tf:a", out _), Is.False,
                "Reconnect is a new authority epoch, so the previous refusal is not evidence about it.");
            Assert.That(ledger.MarkNoticeIssued("scene", "tf:b", "Connect with shared Cube and Sphere enabled."), Is.True,
                "A new session must be able to report the current limitation again.");
        }
    }
}
