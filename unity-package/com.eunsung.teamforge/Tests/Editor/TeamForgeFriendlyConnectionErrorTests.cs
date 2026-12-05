using NUnit.Framework;

namespace EunSung.TeamForge.Tests
{
    public sealed class TeamForgeFriendlyConnectionErrorTests
    {
        [TestCase("401")]
        [TestCase("Unauthorized.")]
        [TestCase("401 Unauthorized")]
        [TestCase("HTTP/1.1 401")]
        [TestCase("[HTTP 401]")]
        [TestCase("The server returned status code '401' when status code '101' was expected.")]
        [TestCase("The remote server returned an error: (401) Unauthorized.")]
        public void RecognizesActualUnauthorizedStatus(string error)
        {
            Assert.That(TeamForgeQuickStartUtility.FriendlyConnectionError(error), Does.StartWith("Authentication failed."));
        }

        [TestCase("Cannot reach Coordinator on port 6401.")]
        [TestCase("Cannot reach Coordinator on port 401.")]
        [TestCase("Could not open Assets/unauthorized.unity.")]
        [TestCase("Could not open Assets/401 Unauthorized.unity.")]
        public void DoesNotTurnUnrelatedDetailsIntoAuthenticationFailures(string error)
        {
            Assert.That(TeamForgeQuickStartUtility.FriendlyConnectionError(error), Is.EqualTo(error));
        }

        [Test]
        public void BaselineErrorStillRecommendsTheHostProjectWhenTheObjectIdContains401()
        {
            var error = "Saved baseline object GlobalObjectId_V1-2-a401bc-0-0 is missing locally";
            Assert.That(TeamForgeQuickStartUtility.FriendlyConnectionError(error), Does.Contain("same saved Scene baseline"));
        }
    }
}
