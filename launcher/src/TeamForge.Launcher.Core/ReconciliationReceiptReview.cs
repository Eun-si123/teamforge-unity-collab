using System.Text;
using System.Text.Json;

namespace TeamForge.Launcher.Core;

// The verified Peer worker authenticates the Owner signature against the local
// trust pin and checks actual saved bytes. Launcher validates scope and output
// shape; it does not independently authenticate a pasted Host challenge.
public sealed record ReconciliationReceiptRequest(JsonElement Challenge)
{
    private static readonly string[] BodyKeys = ["schemaVersion", "kind", "projectId", "projectUuid",
        "transitionId", "previousDescriptorHash", "candidateDescriptorHash", "targetDescriptorHash",
        "targetBaselineRevision", "sqliteStage", "journalHash", "hostPointerHash", "ownerKeyId",
        "publisherKeyId", "roundId", "nonce", "issuedAtUnixMs", "expiresAtUnixMs", "participants"];

    public const int MaximumInputCharacters = BridgeClient.MaximumBridgeFrameBytes;

    public static ReconciliationReceiptRequest Parse(string source)
    {
        if (string.IsNullOrWhiteSpace(source) || Encoding.UTF8.GetByteCount(source) > MaximumInputCharacters)
            throw new InvalidDataException("Invalid or oversized signed Host round.");
        try
        {
            using var doc = JsonDocument.Parse(source, new JsonDocumentOptions { MaxDepth = 5 });
            var envelope = doc.RootElement;
            TransitionInspectionRequest.RequireKeys(envelope, ["body", "ownerPublicKey", "signature"]);
            var body = envelope.GetProperty("body");
            TransitionInspectionRequest.RequireKeys(body, BodyKeys);
            if (body.GetProperty("participants").ValueKind != JsonValueKind.Array ||
                !body.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1 ||
                TransitionInspectionRequest.Read(body, "kind") != "teamforge-guest-reconciliation-v1")
                throw new InvalidDataException("Invalid signed Host round.");
            foreach (var participant in body.GetProperty("participants").EnumerateArray())
            {
                TransitionInspectionRequest.RequireKeys(participant, ["participantId", "keyId", "publicKey"]);
                foreach (var key in new[] { "participantId", "keyId", "publicKey" })
                    TransitionInspectionRequest.Read(participant, key);
            }
            TransitionInspectionRequest.Read(envelope, "ownerPublicKey");
            RequireSignature(TransitionInspectionRequest.Read(envelope, "signature"));
            return new(envelope.Clone());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new InvalidDataException("Invalid signed Host round.");
        }
    }

    internal static void RequireSignature(string value)
    {
        if (value.Length != 88) throw new InvalidDataException("Invalid signature encoding.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(value); }
        catch (FormatException) { throw new InvalidDataException("Invalid signature encoding."); }
        if (bytes.Length != 64 || Convert.ToBase64String(bytes) != value)
            throw new InvalidDataException("Invalid signature encoding.");
    }
}

public sealed record ReconciliationReceiptReview(string Summary, JsonElement ApprovedReview)
{
    private static readonly string[] Keys = ["schemaVersion", "kind", "projectId", "projectUuid",
        "transitionId", "roundId", "roundHash", "participantId", "keyId", "ownerKeyId", "publisherKeyId",
        "targetDescriptorHash", "targetBaselineRevision", "sqliteStage", "expiresAtUnixMs",
        "savedManifestMatches", "unsavedEditorStateVerified", "editorResumePermitted"];
    private static readonly string[] Scope = ["projectId", "projectUuid", "transitionId", "roundId",
        "ownerKeyId", "publisherKeyId", "targetDescriptorHash", "sqliteStage"];

    public static ReconciliationReceiptReview FromResponse(JsonElement value, ReconciliationReceiptRequest request)
    {
        try
        {
            TransitionInspectionRequest.RequireKeys(value, ["status", "review", "editorResumePermitted"]);
            if (TransitionInspectionRequest.Read(value, "status") != "guest_transition_receipt_review" ||
                value.GetProperty("editorResumePermitted").ValueKind != JsonValueKind.False)
                throw new InvalidDataException("Invalid receipt review.");
            var review = value.GetProperty("review");
            TransitionInspectionRequest.RequireKeys(review, Keys);
            var body = request.Challenge.GetProperty("body");
            string Read(string key) => TransitionInspectionRequest.Read(review, key);
            if (!review.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1 ||
                Read("kind") != "guest_reconciliation_receipt_review" ||
                Scope.Any(key => Read(key) != TransitionInspectionRequest.Read(body, key)) ||
                !JsonElement.DeepEquals(review.GetProperty("targetBaselineRevision"), body.GetProperty("targetBaselineRevision")) ||
                !JsonElement.DeepEquals(review.GetProperty("expiresAtUnixMs"), body.GetProperty("expiresAtUnixMs")) ||
                !review.GetProperty("targetBaselineRevision").TryGetInt64(out var revision) ||
                revision < 1 || revision > 9_007_199_254_740_991L ||
                !review.GetProperty("expiresAtUnixMs").TryGetInt64(out var expiry) ||
                expiry <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() ||
                review.GetProperty("savedManifestMatches").ValueKind != JsonValueKind.True ||
                review.GetProperty("unsavedEditorStateVerified").ValueKind != JsonValueKind.False ||
                review.GetProperty("editorResumePermitted").ValueKind != JsonValueKind.False)
                throw new InvalidDataException("Receipt review scope differs.");
            var keyId = PathSafety.RequireSha256(Read("keyId"), "Participant fingerprint");
            var hash = PathSafety.RequireSha256(Read("targetDescriptorHash"), "Descriptor");
            PathSafety.RequireSha256(Read("roundHash"), "Round");
            PathSafety.RequireSha256(Read("ownerKeyId"), "Owner fingerprint");
            PathSafety.RequireSha256(Read("publisherKeyId"), "Publisher fingerprint");
            if (Read("participantId") != keyId ||
                !body.GetProperty("participants").EnumerateArray().Any(p =>
                    TransitionInspectionRequest.Read(p, "keyId") == keyId &&
                    TransitionInspectionRequest.Read(p, "participantId") == keyId) ||
                Read("sqliteStage") is not ("sqlite_committed" or "sqlite_rolled_back"))
                throw new InvalidDataException("Receipt participant or stage differs.");
            var side = Read("sqliteStage") == "sqlite_committed" ? "candidate" : "previous";
            if (hash != TransitionInspectionRequest.Read(body, side + "DescriptorHash"))
                throw new InvalidDataException("Receipt target differs.");
            return new($"The locally trusted Owner's signed round was verified by the Guest worker.\n" +
                $"Selected saved version: {side}, revision {revision}.\nDescriptor: {hash}\nParticipant: {keyId}\n\n" +
                "Saved files match. Unsaved Unity edits and remote process state were not verified. " +
                "The Host must verify the current round and every receipt separately. " +
                "Signing does not switch versions, finalize recovery or resume collaboration.", review.Clone());
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new InvalidDataException("Invalid receipt review.");
        }
    }

    public string ValidateAndSerializeReceipt(JsonElement value)
    {
        try
        {
            TransitionInspectionRequest.RequireKeys(value, ["status", "receipt", "editorResumePermitted"]);
            if (TransitionInspectionRequest.Read(value, "status") != "guest_transition_receipt_signed" ||
                value.GetProperty("editorResumePermitted").ValueKind != JsonValueKind.False)
                throw new InvalidDataException("Invalid signed receipt response.");
            var receipt = value.GetProperty("receipt");
            TransitionInspectionRequest.RequireKeys(receipt, ["schemaVersion", "kind", "roundHash",
                "participantId", "keyId", "activeDescriptorHash", "activeBaselineRevision",
                "savedManifestMatches", "signature"]);
            string Read(string key) => TransitionInspectionRequest.Read(receipt, key);
            if (!receipt.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1 ||
                Read("kind") != "teamforge-guest-reconciliation-receipt-v1" ||
                new[] { "roundHash", "participantId", "keyId" }.Any(k =>
                    Read(k) != TransitionInspectionRequest.Read(ApprovedReview, k)) ||
                Read("activeDescriptorHash") != TransitionInspectionRequest.Read(ApprovedReview, "targetDescriptorHash") ||
                !JsonElement.DeepEquals(receipt.GetProperty("activeBaselineRevision"), ApprovedReview.GetProperty("targetBaselineRevision")) ||
                receipt.GetProperty("savedManifestMatches").ValueKind != JsonValueKind.True)
                throw new InvalidDataException("Signed receipt differs from the reviewed observation.");
            ReconciliationReceiptRequest.RequireSignature(Read("signature"));
            // Exact public receipt fields only. Host performs signature verification.
            return JsonSerializer.Serialize(receipt);
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or ArgumentException)
        {
            throw new InvalidDataException("Invalid signed receipt response.");
        }
    }
}
