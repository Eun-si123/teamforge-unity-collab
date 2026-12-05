using System.Text.Json;

namespace TeamForge.Launcher.Core;

// Strict local-only review. No copy result can become a launch handoff,
// participant receipt or authorization to change the original Active.
public sealed record RecoveryCopyReview(string Summary, JsonElement ApprovedSummary)
{
    private static readonly string[] SummaryKeys = ["transitionId", "projectUuid", "targetSide",
        "targetDescriptorHash", "observedActiveDescriptorHash", "targetRevision", "totalFiles", "totalBytes",
        "originalSavedState", "originalPreserved", "unsavedEditorStateVerified",
        "copiesSignedBaselineOnly", "editorResumePermitted"];

    public static RecoveryCopyReview FromResponse(JsonElement value, TransitionInspectionRequest request, string targetSide)
    {
        try
        {
            TransitionInspectionRequest.RequireKeys(value, ["status", "review"]);
            if (TransitionInspectionRequest.Read(value, "status") != "guest_recovery_copy_review")
                throw new InvalidDataException("Unexpected recovery preview status.");
            var review = value.GetProperty("review");
            TransitionInspectionRequest.RequireKeys(review, SummaryKeys);
            string Read(string key) => TransitionInspectionRequest.Read(review, key);
            long Count(string key)
            {
                if (!review.GetProperty(key).TryGetInt64(out var number) || number < 0 ||
                    number > 9_007_199_254_740_991L)
                    throw new InvalidDataException("Invalid recovery count.");
                return number;
            }
            var target = targetSide switch
            {
                "previous" => request.PreviousDescriptorHash,
                "candidate" => request.CandidateDescriptorHash,
                _ => throw new InvalidDataException("Invalid recovery version."),
            };
            var active = Read("observedActiveDescriptorHash");
            var savedState = Read("originalSavedState");
            var revision = Count("targetRevision");
            var files = Count("totalFiles");
            var bytes = Count("totalBytes");
            if (Read("transitionId") != request.TransitionId || Read("projectUuid") != request.ProjectUuid ||
                Read("targetSide") != targetSide || Read("targetDescriptorHash") != target ||
                (active != request.PreviousDescriptorHash && active != request.CandidateDescriptorHash) ||
                revision < 1 || savedState is not ("guest_saved_manifest_matches" or "guest_saved_manifest_differs") ||
                review.GetProperty("originalPreserved").ValueKind != JsonValueKind.True ||
                review.GetProperty("copiesSignedBaselineOnly").ValueKind != JsonValueKind.True ||
                review.GetProperty("unsavedEditorStateVerified").ValueKind != JsonValueKind.False ||
                review.GetProperty("editorResumePermitted").ValueKind != JsonValueKind.False)
                throw new InvalidDataException("Unexpected recovery scope or permission.");
            var saved = savedState == "guest_saved_manifest_differs"
                ? "Original saved files differ from the signed baseline. They will remain in the original folder."
                : "Original saved files match the signed baseline.";
            return new($"Copy {targetSide} signed revision {revision}: {files:N0} files, {bytes:N0} bytes.\n" +
                $"Descriptor: {target}\n{saved}\n\nThis copies only the signed baseline, not local or unsaved edits. " +
                "The original selected version and trust remain unchanged. This does not resume collaboration.", review.Clone());
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new InvalidDataException("Invalid recovery preview.");
        }
    }

    public string DescribeResult(JsonElement value, string selectedParent)
    {
        try
        {
            var status = TransitionInspectionRequest.Read(value, "status");
            if (status == "guest_recovery_copy_review_changed")
            {
                TransitionInspectionRequest.RequireKeys(value, ["status", "editorResumePermitted"]);
                if (value.GetProperty("editorResumePermitted").ValueKind != JsonValueKind.False)
                    throw new InvalidDataException("Invalid recovery permission.");
                return "The reviewed state changed. No copy was created. Inspect again before retrying.";
            }
            TransitionInspectionRequest.RequireKeys(value, ["status", "recoveryRoot", "review", "originalPreserved", "editorResumePermitted"]);
            if (status is not ("guest_recovery_copy_created" or "guest_recovery_copy_incomplete") ||
                !JsonElement.DeepEquals(value.GetProperty("review"), ApprovedSummary) ||
                value.GetProperty("originalPreserved").ValueKind != JsonValueKind.True ||
                value.GetProperty("editorResumePermitted").ValueKind != JsonValueKind.False)
                throw new InvalidDataException("Invalid recovery result.");
            var root = PathSafety.NormalizeAbsolute(TransitionInspectionRequest.Read(value, "recoveryRoot"), "Recovery copy");
            var parent = PathSafety.NormalizeAbsolute(selectedParent, "Recovery destination");
            if (!PathSafety.IsContainedBy(root, parent) ||
                !string.Equals(Path.GetDirectoryName(root), Path.TrimEndingDirectorySeparator(parent), StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(root).StartsWith("teamforge-recovery-", StringComparison.Ordinal) ||
                !Directory.Exists(root))
                throw new InvalidDataException("Recovery location does not match the chosen folder.");
            PathSafety.RequireNoReparsePointsOnExistingPath(root);
            return (status == "guest_recovery_copy_created"
                ? "Separate signed baseline copy created. The original project was not replaced."
                : "Copy is incomplete. Keep the partial folder for inspection; do not treat it as verified.") +
                $"\nLocal folder: {root}\nThis does not authorize collaboration resume, automatic launch or restore.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new InvalidDataException("Invalid recovery result.");
        }
    }
}
