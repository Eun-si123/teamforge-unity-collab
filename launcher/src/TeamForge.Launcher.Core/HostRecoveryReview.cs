using System.Text;
using System.Security.Cryptography;
using System.Text.Json;

namespace TeamForge.Launcher.Core;

public sealed record HostRecoveryTransition(TransitionInspectionRequest Request, string Stage, string State,
    bool Ready)
{
    public string Label => $"{Request.ProjectId} — {Stage} / {State} ({Request.TransitionId})";
    public string Target => Stage == "sqlite_rolled_back" ? Request.PreviousDescriptorHash : Request.CandidateDescriptorHash;
}

public static class HostRecoveryReview
{
    private static string Read(JsonElement value, string key) => TransitionInspectionRequest.Read(value,key);
    private static void Require(bool value)
    {
        if (!value) throw new InvalidDataException("Unexpected Host recovery observation.");
    }
    public static IReadOnlyList<HostRecoveryTransition> ParseInspection(JsonElement value)
    {
        try
        {
            TransitionInspectionRequest.RequireKeys(value, value.TryGetProperty("forwardRecoveryReports",out _)
                ? ["schemaVersion","mode","pendingTransitionCount","editorResumePermitted","automaticRepairPermitted","reports","forwardRecoveryReports"]
                : ["schemaVersion","mode","pendingTransitionCount","editorResumePermitted","automaticRepairPermitted","reports"]);
            _ = ReadForwardRecoveryNotice(value);
            Require(value.GetProperty("schemaVersion").GetInt32()==1 &&
                Read(value,"mode")=="offline_read_only_snapshot" &&
                value.GetProperty("editorResumePermitted").ValueKind==JsonValueKind.False &&
                value.GetProperty("automaticRepairPermitted").ValueKind==JsonValueKind.False);
            var reports=value.GetProperty("reports");
            Require(reports.ValueKind==JsonValueKind.Array && reports.GetArrayLength()==value.GetProperty("pendingTransitionCount").GetInt32());
            var result=new List<HostRecoveryTransition>();
            foreach(var report in reports.EnumerateArray())
            {
                var request=TransitionInspectionRequest.Parse(JsonSerializer.Serialize(new {
                    schemaVersion=1, projectId=Read(report,"projectId"), projectUuid=Read(report,"projectUuid"),
                    transitionId=Read(report,"transitionId"), previousDescriptorHash=Read(report,"previousDescriptorHash"),
                    candidateDescriptorHash=Read(report,"candidateDescriptorHash")
                }));
                var stage=Read(report,"sqliteStage");
                var state=Read(report,"state");
                Require(stage is "sqlite_committed" or "sqlite_rolled_back");
                Require(state.Length<=80 && state.All(c=>char.IsAsciiLetterOrDigit(c)||c=='_') &&
                    report.GetProperty("editorResumePermitted").ValueKind==JsonValueKind.False &&
                    report.GetProperty("automaticPointerRepairPermitted").ValueKind==JsonValueKind.False);
                var ready=state==(stage=="sqlite_rolled_back"?"host_points_previous":"host_points_candidate") &&
                    new[]{"signedMetadataVerified","previousContentVerified","candidateContentVerified"}.All(k=>
                        report.TryGetProperty(k,out var flag)&&flag.ValueKind==JsonValueKind.True);
                var item=new HostRecoveryTransition(request,stage,state,ready);
                Require(Read(report,"currentDescriptorHash")==item.Target &&
                    !result.Any(x=>x.Request.TransitionId==request.TransitionId));
                result.Add(item);
            }
            return result;
        }
        catch(Exception e) when(e is InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException)
        { throw new InvalidDataException("Invalid Host inspection response."); }
    }

    public static string ReadForwardRecoveryNotice(JsonElement value)
    {
        if(!value.TryGetProperty("forwardRecoveryReports",out var reports))return "";
        try
        {
            Require(reports.ValueKind==JsonValueKind.Array);
            var messages=new List<string>();
            var seen=new HashSet<string>(StringComparer.Ordinal);
            foreach(var report in reports.EnumerateArray())
            {
                var state=Read(report,"state");
                var project=Read(report,"projectUuid");
                Require(Guid.TryParseExact(project,"D",out _)&&seen.Add(project)&&
                    report.GetProperty("editorResumePermitted").ValueKind==JsonValueKind.False);
                var description=state switch
                {
                    "precommit_fence"=>"Interrupted before database commit; inspect the exact forward marker.",
                    "committed_pointer_pending"=>"Database committed; Host pointer selection is incomplete.",
                    "finalized_fence_pending"=>"Signed archive committed; final marker release is incomplete.",
                    "rollback_fence_present"=>"Rollback marker remains; inspect recovery before starting.",
                    "pending_without_forward_fence"=>"Expected forward marker is missing; preserve the database and both versions.",
                    "forward_fence_unavailable"=>"Forward marker or scope could not be verified; preserve all files.",
                    _=>throw new InvalidDataException("Unexpected forward recovery state."),
                };
                var details="";
                if(report.TryGetProperty("transitionId",out var id))
                {
                    Require(id.ValueKind==JsonValueKind.String&&Guid.TryParseExact(id.GetString(),"D",out _));
                    details=$", transition {id.GetString()}";
                }
                messages.Add($"{description} Project {project}{details}.");
            }
            return string.Join("\n",messages);
        }
        catch(Exception e) when(e is InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException)
        {throw new InvalidDataException("Invalid forward recovery inspection.");}
    }

    public static string ExportInspectionRequest(HostRecoveryTransition selected)
    {
        Require(selected.Ready);
        var request=selected.Request;
        return JsonSerializer.Serialize(new {schemaVersion=1,projectId=request.ProjectId,
            projectUuid=request.ProjectUuid,transitionId=request.TransitionId,
            previousDescriptorHash=request.PreviousDescriptorHash,candidateDescriptorHash=request.CandidateDescriptorHash});
    }

    public static ReconciliationReceiptRequest ParseRound(JsonElement value, HostRecoveryTransition expected)
    {
        try
        {
            TransitionInspectionRequest.RequireKeys(value,["status","challenge","editorResumePermitted"]);
            Require(expected.Ready && Read(value,"status")=="offline_guest_round_issued" &&
                value.GetProperty("editorResumePermitted").ValueKind==JsonValueKind.False);
            var request=ReconciliationReceiptRequest.Parse(value.GetProperty("challenge").GetRawText());
            var b=request.Challenge.GetProperty("body");
            Require(Read(b,"projectId")==expected.Request.ProjectId &&
                Read(b,"projectUuid")==expected.Request.ProjectUuid && Read(b,"transitionId")==expected.Request.TransitionId &&
                Read(b,"previousDescriptorHash")==expected.Request.PreviousDescriptorHash &&
                Read(b,"candidateDescriptorHash")==expected.Request.CandidateDescriptorHash &&
                Read(b,"sqliteStage")==expected.Stage && Read(b,"targetDescriptorHash")==expected.Target &&
                b.GetProperty("targetBaselineRevision").GetInt64()>0 &&
                b.GetProperty("expiresAtUnixMs").GetInt64()>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&
                Guid.TryParseExact(Read(b,"roundId"),"D",out _));
            var ids=new HashSet<string>(StringComparer.Ordinal);
            foreach(var p in b.GetProperty("participants").EnumerateArray())
            {
                var id=PathSafety.RequireSha256(Read(p,"keyId"),"Participant key");
                Require(Read(p,"participantId")==id && ids.Add(id));
            }
            Require(ids.Count>0);
            return request;
        }
        catch(Exception e) when(e is InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException)
        { throw new InvalidDataException("Invalid Host round response."); }
    }

    // Structural review only. The same live worker verifies signatures, current
    // durable scope and complete roster before finalizing.
    public static JsonElement ParseReceipt(ReconciliationReceiptRequest round,string input)
    {
        if(Encoding.UTF8.GetByteCount(input)>BridgeClient.MaximumBridgeFrameBytes)
            throw new InvalidDataException("Receipt exceeds the existing bridge budget.");
        try
        {
            using var doc=JsonDocument.Parse(input,new JsonDocumentOptions{MaxDepth=3});
            ValidateReceipt(round.Challenge.GetProperty("body"),doc.RootElement);
            return doc.RootElement.Clone();
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException)
        { throw new InvalidDataException("Invalid receipt."); }
    }

    private static void ValidateReceipt(JsonElement b,JsonElement r)
    {
        Require(b.GetProperty("expiresAtUnixMs").GetInt64()>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        TransitionInspectionRequest.RequireKeys(r,["schemaVersion","kind","roundHash","participantId","keyId",
            "activeDescriptorHash","activeBaselineRevision","savedManifestMatches","signature"]);
        var id=Read(r,"participantId");
        // The verified worker emits its canonical signed body directly as
        // compact JSON. Hash these exact bytes, not a C# reserialization.
        var expectedRoundHash=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(b.GetRawText())));
        Require(Read(r,"roundHash")==expectedRoundHash);
        Require(r.GetProperty("schemaVersion").GetInt32()==1 && Read(r,"kind")=="teamforge-guest-reconciliation-receipt-v1" &&
            b.GetProperty("participants").EnumerateArray().Any(p=>Read(p,"participantId")==id)&&Read(r,"keyId")==id&&
            Read(r,"activeDescriptorHash")==Read(b,"targetDescriptorHash")&&
            JsonElement.DeepEquals(r.GetProperty("activeBaselineRevision"),b.GetProperty("targetBaselineRevision"))&&
            r.GetProperty("savedManifestMatches").ValueKind==JsonValueKind.True);
        ReconciliationReceiptRequest.RequireSignature(Read(r,"signature"));
    }

    public static string PrepareConfirmation(ReconciliationReceiptRequest round,IReadOnlyCollection<JsonElement> receipts)
    {
        try
        {
            var b=round.Challenge.GetProperty("body");
            Require(b.GetProperty("expiresAtUnixMs").GetInt64()>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var expected=b.GetProperty("participants").EnumerateArray().Select(p=>Read(p,"participantId")).ToHashSet(StringComparer.Ordinal);
            var seen=new HashSet<string>(StringComparer.Ordinal);
            string? roundHash=null;
            foreach(var r in receipts)
            {
                ValidateReceipt(b,r);
                var hash=Read(r,"roundHash");
                roundHash??=hash;
                Require(seen.Add(Read(r,"participantId"))&&roundHash==hash);
            }
            Require(seen.SetEquals(expected));
            var confirmation=JsonSerializer.Serialize(new {schemaVersion=1,roundId=Read(b,"roundId"),
                receipts,completeRosterAttested=true,allWritersStoppedAttested=true});
            Require(Encoding.UTF8.GetByteCount(confirmation)<=BridgeClient.MaximumBridgeFrameBytes);
            return confirmation;
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or FormatException)
        { throw new InvalidDataException("Invalid or incomplete receipt bundle."); }
    }

    public static void ValidateFinalized(JsonElement value,ReconciliationReceiptRequest round)
    {
        TransitionInspectionRequest.RequireKeys(value,["status","transitionId","targetDescriptorHash","editorResumePermitted"]);
        var b=round.Challenge.GetProperty("body");
        Require(Read(value,"status")=="offline_transition_finalized" &&
            Read(value,"transitionId")==Read(b,"transitionId") && Read(value,"targetDescriptorHash")==Read(b,"targetDescriptorHash") &&
            value.GetProperty("editorResumePermitted").ValueKind==JsonValueKind.False);
    }
}
