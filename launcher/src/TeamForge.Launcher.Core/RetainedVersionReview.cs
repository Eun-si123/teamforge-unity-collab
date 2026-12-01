using System.Text.Json;

namespace TeamForge.Launcher.Core;

// A read-only observation, never an approval token or launch handoff.
public sealed record RetainedVersionReview(string Summary)
{
    private static readonly string[] ResponseKeys = ["status", "transitionId", "targetDescriptorHash",
        "editorResumePermitted", "automaticActivationPermitted", "automaticRollbackPermitted",
        "unsavedEditorStateVerified", "review"];
    private static readonly string[] ReviewKeys = ["schemaVersion", "kind", "projectId", "projectUuid",
        "transitionId", "previousDescriptorHash", "candidateDescriptorHash", "targetSide",
        "fromDescriptorHash", "targetDescriptorHash", "targetRevision", "retainedSavedTreesMatch",
        "editorResumePermitted"];

    public static RetainedVersionReview FromResponse(JsonElement value, TransitionInspectionRequest request, string side)
    {
        try
        {
            TransitionInspectionRequest.RequireKeys(value, ResponseKeys);
            var target = side switch
            {
                "previous" => request.PreviousDescriptorHash,
                "candidate" => request.CandidateDescriptorHash,
                _ => throw new InvalidDataException("Invalid target version."),
            };
            if (TransitionInspectionRequest.Read(value, "status") != "guest_transition_rebind_review" ||
                TransitionInspectionRequest.Read(value, "transitionId") != request.TransitionId ||
                TransitionInspectionRequest.Read(value, "targetDescriptorHash") != target ||
                ResponseKeys.Skip(3).Take(4).Any(key => value.GetProperty(key).ValueKind != JsonValueKind.False))
                throw new InvalidDataException("Unexpected retained version scope or permission.");
            var review = value.GetProperty("review");
            TransitionInspectionRequest.RequireKeys(review, ReviewKeys);
            string Read(string key) => TransitionInspectionRequest.Read(review, key);
            var from = Read("fromDescriptorHash");
            if (!review.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1 ||
                Read("kind") != "guest_transition_rebind" || Read("projectId") != request.ProjectId ||
                Read("projectUuid") != request.ProjectUuid || Read("transitionId") != request.TransitionId ||
                Read("previousDescriptorHash") != request.PreviousDescriptorHash ||
                Read("candidateDescriptorHash") != request.CandidateDescriptorHash ||
                Read("targetSide") != side || Read("targetDescriptorHash") != target ||
                (from != request.PreviousDescriptorHash && from != request.CandidateDescriptorHash) ||
                !review.GetProperty("targetRevision").TryGetInt64(out var revision) ||
                revision < 1 || revision > 9_007_199_254_740_991L ||
                review.GetProperty("retainedSavedTreesMatch").ValueKind != JsonValueKind.True ||
                review.GetProperty("editorResumePermitted").ValueKind != JsonValueKind.False)
                throw new InvalidDataException("Invalid retained version observation.");
            var selected = from == request.PreviousDescriptorHash ? "previous" : "candidate";
            return new($"Both retained saved versions match their signed baselines.\n" +
                $"Currently selected: {selected}.\nReviewed target: {side}, revision {revision}.\nDescriptor: {target}\n\n" +
                "No version was switched. Unsaved Unity edits were not verified. " +
                "This observation does not authorize activation, rollback or resuming collaboration.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new InvalidDataException("Invalid retained version response.");
        }
    }
}
