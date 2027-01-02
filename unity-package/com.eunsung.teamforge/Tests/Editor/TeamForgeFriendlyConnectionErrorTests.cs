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
        [Category("Trial")] public void RecognizesActualUnauthorizedStatus(string error)
        {
            Assert.That(TeamForgeQuickStartUtility.FriendlyConnectionError(error), Does.StartWith("Authentication failed."));
        }

        [TestCase("Cannot reach Coordinator on port 6401.")]
        [TestCase("Cannot reach Coordinator on port 401.")]
        [TestCase("Could not open Assets/unauthorized.unity.")]
        [TestCase("Could not open Assets/401 Unauthorized.unity.")]
        [Category("Trial")] public void DoesNotTurnUnrelatedDetailsIntoAuthenticationFailures(string error)
        {
            Assert.That(TeamForgeQuickStartUtility.FriendlyConnectionError(error), Is.EqualTo(error));
        }

        [TestCase("session_superseded")]
        [TestCase("Remote close: 4001 session_superseded")]
        [TestCase("Server error session_superseded: A newer connection replaced this editor presence.")]
        [Category("Trial")] public void SupersededSessionExplainsHowToReconnectWithoutReplacingAnotherEditor(string error)
        {
            var guidance = TeamForgeQuickStartUtility.FriendlyConnectionError(error);
            Assert.That(guidance, Does.Contain("same TeamForge User ID"));
            Assert.That(guidance, Does.Contain("Disconnect the other TeamForge connection, then reconnect here"));
        }

        [TestCase("Could not open Assets/session_superseded.unity.")]
        [TestCase("Remote close: 4001 other_reason")]
        [TestCase("Remote close: 1000 session_superseded")]
        [TestCase("Server error unrelated_session_superseded: Project data not available.")]
        [Category("Trial")] public void DoesNotTurnUnrelatedDetailsIntoSupersededSessions(string error)
        {
            Assert.That(TeamForgeQuickStartUtility.FriendlyConnectionError(error), Is.EqualTo(error));
        }

        [TestCase("host_stopped", "The Host ended", "호스트가 협업을 끝냈습니다")]
        [TestCase("Remote close: EndpointUnavailable host_stopped", "The Host ended", "호스트가 협업을 끝냈습니다")]
        [TestCase("Server error session_replaced: The Host started a new Session.", "new invitation", "새 초대")]
        [TestCase("session_superseded", "same TeamForge User ID", "같은 TeamForge 사용자 ID")]
        [TestCase("Server error hierarchy_object_deleted: gone", "kept the deletion", "이미 지워졌습니다")]
        [TestCase("Saved baseline object GlobalObjectId_V1-2-ab-0-0 is missing locally", "same saved Scene baseline", "Project를 다시 받은 뒤")]
        [TestCase("Unable to connect to the remote server", "Unable to connect", "연결하지 못했습니다")]
        [TestCase("Protocol Hello timed out.", "timed out", "답이 오지 않았습니다")]
        [Category("Trial")] public void SaysWhatHappened(string error, string english, string korean)
        {
            Assert.That(TeamForgeQuickStartUtility.FriendlyConnectionError(error), Does.Contain(english));
            Assert.That(TeamForgeQuickStartUtility.FriendlyConnectionError(error, true), Does.Contain(korean));
        }

        [Test]
        [Category("Trial")] public void ARefusalInsideAConnectFailureIsWhatCounts()
        {
            var refused = new System.Net.WebSockets.WebSocketException("Unable to connect to the remote server",
                new System.Exception("The server returned status code '401' when status code '101' was expected."));
            Assert.That(TeamForgeQuickStartUtility.IsUnauthorized(TeamForgeQuickStartUtility.ConnectFailureOf(refused)), Is.True);
            var absent = new System.Net.WebSockets.WebSocketException("Unable to connect to the remote server", new System.Exception("Connection refused"));
            Assert.That(TeamForgeQuickStartUtility.ConnectFailureOf(absent), Is.EqualTo("Unable to connect to the remote server"));
        }

        [TestCase("Could not open Assets/host_stopped.unity.")]
        [TestCase("Remote close: EndpointUnavailable")]
        [Category("Trial")] public void DoesNotTurnOtherDetailsIntoAStoppedHost(string error) =>
            Assert.That(TeamForgeQuickStartUtility.FriendlyConnectionError(error), Is.EqualTo(error));

        [Test]
        [Category("Trial")] public void BaselineErrorStillRecommendsTheHostProjectWhenTheObjectIdContains401()
        {
            var error = "Saved baseline object GlobalObjectId_V1-2-a401bc-0-0 is missing locally";
            Assert.That(TeamForgeQuickStartUtility.FriendlyConnectionError(error), Does.Contain("same saved Scene baseline"));
        }

        [TestCase("Unable to connect to the remote server", false)]
        [TestCase("Remote close: 1001 host_stopped", false)]
        [TestCase("The server returned status code '401' when status code '101' was expected.", true)]
        [TestCase("The server returned status code '503' when status code '101' was expected.", true)]
        [TestCase("Remote close: 1013 session_full", true)]
        [TestCase("Server error session_replaced: The Host started a new Session.", true)]
        [Category("Trial")] public void AHostThatRunsAgainIsHeardAfterItSaidGoodbye(string reason, bool answers)
        {
            Assert.That(TeamForgeQuickStartUtility.IsAnswerOfAHost(reason), Is.EqualTo(answers));
        }
    }
}
