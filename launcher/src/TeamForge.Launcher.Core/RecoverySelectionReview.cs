using System.Text.Json;

namespace TeamForge.Launcher.Core;

// Public observations only. The worker verifies the actual signed Host
// decision, enrolled key, saved trees and exact observation before mutation.
public sealed record RecoverySelectionReview(string Summary, JsonElement ApprovedReview)
{
    private static readonly string[] Envelope = ["status", "transitionId", "targetDescriptorHash",
        "editorResumePermitted", "automaticActivationPermitted", "automaticRollbackPermitted", "unsavedEditorStateVerified"];
    private static readonly string[] Keys = ["schemaVersion", "kind", "projectId", "projectUuid", "transitionId",
        "previousDescriptorHash", "candidateDescriptorHash", "targetSide", "fromDescriptorHash",
        "targetDescriptorHash", "targetRevision", "retainedSavedTreesMatch", "editorResumePermitted",
        "selectionObservationHash", "roundId", "participantId", "expiresAtUnixMs", "challengeHash",
        "requiresCurrentHostDecisionAttestation", "requiresAllWritersStoppedAttestation"];

    private static void CheckFence(JsonElement value)
    {
        if (Envelope.Skip(3).Any(k => value.GetProperty(k).ValueKind != JsonValueKind.False))
            throw new InvalidDataException("Unexpected recovery permission.");
    }

    public static RecoverySelectionReview FromResponse(JsonElement value, ReconciliationReceiptRequest request)
    {
        try
        {
            TransitionInspectionRequest.RequireKeys(value, [.. Envelope, "review"]);
            CheckFence(value);
            var review = value.GetProperty("review");
            var body = request.Challenge.GetProperty("body");
            TransitionInspectionRequest.RequireKeys(review, Keys);
            string Read(string key) => TransitionInspectionRequest.Read(review, key);
            string Host(string key) => TransitionInspectionRequest.Read(body, key);
            var side = Host("sqliteStage") switch
            {
                "sqlite_committed" => "candidate",
                "sqlite_rolled_back" => "previous",
                _ => throw new InvalidDataException("Unexpected Host stage."),
            };
            var target = PathSafety.RequireSha256(Host("targetDescriptorHash"), "Target descriptor");
            var participant = PathSafety.RequireSha256(Read("participantId"), "Participant");
            if (TransitionInspectionRequest.Read(value, "status") != "guest_transition_selection_review" ||
                TransitionInspectionRequest.Read(value, "transitionId") != Host("transitionId") ||
                TransitionInspectionRequest.Read(value, "targetDescriptorHash") != target ||
                !review.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1 ||
                Read("kind") != "guest_transition_rebind" || Read("targetSide") != side ||
                new[] { "projectId", "projectUuid", "transitionId", "previousDescriptorHash",
                    "candidateDescriptorHash", "targetDescriptorHash", "roundId" }.Any(k => Read(k) != Host(k)) ||
                target != Host(side + "DescriptorHash") ||
                (Read("fromDescriptorHash") != Host("previousDescriptorHash") && Read("fromDescriptorHash") != Host("candidateDescriptorHash")) ||
                !JsonElement.DeepEquals(review.GetProperty("targetRevision"), body.GetProperty("targetBaselineRevision")) ||
                !review.GetProperty("targetRevision").TryGetInt64(out var revision) ||
                revision < 1 || revision > 9_007_199_254_740_991L ||
                !JsonElement.DeepEquals(review.GetProperty("expiresAtUnixMs"), body.GetProperty("expiresAtUnixMs")) ||
                !review.GetProperty("expiresAtUnixMs").TryGetInt64(out var expiry) ||
                expiry <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() ||
                !body.GetProperty("participants").EnumerateArray().Any(p =>
                    TransitionInspectionRequest.Read(p, "participantId") == participant &&
                    TransitionInspectionRequest.Read(p, "keyId") == participant) ||
                review.GetProperty("retainedSavedTreesMatch").ValueKind != JsonValueKind.True ||
                review.GetProperty("editorResumePermitted").ValueKind != JsonValueKind.False ||
                review.GetProperty("requiresCurrentHostDecisionAttestation").ValueKind != JsonValueKind.True ||
                review.GetProperty("requiresAllWritersStoppedAttestation").ValueKind != JsonValueKind.True)
                throw new InvalidDataException("Recovery review differs from Host scope.");
            PathSafety.RequireSha256(Read("selectionObservationHash"), "Local observation");
            PathSafety.RequireSha256(Read("challengeHash"), "Signed round");
            var from = Read("fromDescriptorHash") == Host("previousDescriptorHash") ? "previous" : "candidate";
            return new($"Both retained saved versions match their signed baselines.\nCurrently selected: {from}.\n" +
                $"Host recovery target: {side}, revision {revision}.\nDescriptor: {target}\n\n" +
                "Both versions will be retained. Unsaved Unity edits were not verified. " +
                "A signed offline decision may have been revoked. Confirm directly with the stopped Host that this exact round is current. " +
                "Do not resume collaboration yet.", review.Clone());
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new InvalidDataException("Invalid recovery selection review.");
        }
    }

    public string ValidateResult(JsonElement value)
    {
        try
        {
            var status = TransitionInspectionRequest.Read(value, "status");
            TransitionInspectionRequest.RequireKeys(value, status switch
            {
                "guest_transition_rebound" => [.. Envelope, "pointerChanged", "replayed", "selectedBaselineRevision"],
                "guest_transition_already_selected" => [.. Envelope, "pointerChanged"],
                "guest_transition_selection_review_changed" => Envelope,
                _ => throw new InvalidDataException("Unexpected recovery selection result."),
            });
            CheckFence(value);
            foreach (var key in new[] { "transitionId", "targetDescriptorHash" })
                if (TransitionInspectionRequest.Read(value, key) != TransitionInspectionRequest.Read(ApprovedReview, key))
                    throw new InvalidDataException("Recovery selection scope differs.");
            if (status == "guest_transition_selection_review_changed")
                return "Recovery review changed. No selection was authorized by this request. Review again with your Host.";
            if (status == "guest_transition_already_selected")
            {
                if (value.GetProperty("pointerChanged").ValueKind != JsonValueKind.False ||
                    TransitionInspectionRequest.Read(ApprovedReview, "fromDescriptorHash") !=
                    TransitionInspectionRequest.Read(ApprovedReview, "targetDescriptorHash"))
                    throw new InvalidDataException("Unexpected already-selected result.");
            }
            else
            {
                var changed = value.GetProperty("pointerChanged");
                var replayed = value.GetProperty("replayed");
                var expectChange = TransitionInspectionRequest.Read(ApprovedReview, "fromDescriptorHash") !=
                    TransitionInspectionRequest.Read(ApprovedReview, "targetDescriptorHash");
                if (changed.ValueKind != (expectChange ? JsonValueKind.True : JsonValueKind.False) ||
                    replayed.ValueKind != (expectChange ? JsonValueKind.False : JsonValueKind.True) ||
                    !JsonElement.DeepEquals(value.GetProperty("selectedBaselineRevision"), ApprovedReview.GetProperty("targetRevision")))
                    throw new InvalidDataException("Unexpected selection result.");
            }
            return "The requested saved version is selected. Both versions were retained. Keep Unity closed, share a signed receipt and wait for the Host to resolve recovery. Obtain a fresh verified invite before opening Unity.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new InvalidDataException("Invalid recovery selection result.");
        }
    }
}
