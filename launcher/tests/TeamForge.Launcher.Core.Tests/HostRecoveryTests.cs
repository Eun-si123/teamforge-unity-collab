using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TeamForge.Launcher.Core;

internal static class HostRecoveryTests
{
    private static void Require(bool ok)
    {
        if(!ok)throw new InvalidOperationException("Host recovery test assertion failed.");
    }
    private static void Refuse(Action action)
    {
        try{action();}
        catch(InvalidDataException){return;}
        throw new InvalidOperationException("Expected refusal.");
    }
    private static async Task RefuseAsync<T>(Func<Task> action) where T:Exception
    {
        try{await action();}
        catch(T){return;}
        throw new InvalidOperationException("Expected refusal.");
    }

    public static Task ReviewAsync()
    {
        string Id()=>Guid.NewGuid().ToString("D");
        var project=Id();var transition=Id();var roundId=Id();
        var previous=new string('a',64);var candidate=new string('b',64);
        var keyA=new string('c',64);var keyB=new string('d',64);
        var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var report=new Dictionary<string,object?>{
            ["projectId"]="복구 프로젝트",["projectUuid"]=project,["transitionId"]=transition,
            ["previousDescriptorHash"]=previous,["candidateDescriptorHash"]=candidate,["sqliteStage"]="sqlite_rolled_back",
            ["currentDescriptorHash"]=previous,["state"]="host_points_previous",["editorResumePermitted"]=false,
            ["automaticPointerRepairPermitted"]=false,["signedMetadataVerified"]=true,["previousContentVerified"]=true,
            ["candidateContentVerified"]=true,
        };
        var inspection=new Dictionary<string,object?>{
            ["schemaVersion"]=1,["mode"]="offline_read_only_snapshot",["pendingTransitionCount"]=1,
            ["editorResumePermitted"]=false,["automaticRepairPermitted"]=false,["reports"]=new[]{report},
        };
        JsonElement Json(object x)=>JsonSerializer.SerializeToElement(x);
        var selected=HostRecoveryReview.ParseInspection(Json(inspection)).Single();
        var fenceReport=new Dictionary<string,object?>{
            ["state"]="precommit_fence",["projectUuid"]=project,["transitionId"]=transition,["editorResumePermitted"]=false,
        };
        var withFence=new Dictionary<string,object?>(inspection){["forwardRecoveryReports"]=new[]{fenceReport}};
        Require(HostRecoveryReview.ParseInspection(Json(withFence)).Count==1);
        Require(HostRecoveryReview.ReadForwardRecoveryNotice(Json(withFence)).Contains("before database commit",StringComparison.Ordinal));
        fenceReport["editorResumePermitted"]=true;
        Refuse(()=>HostRecoveryReview.ParseInspection(Json(withFence)));
        Require(selected.Ready&&selected.Target==previous);
        Require(TransitionInspectionRequest.Parse(HostRecoveryReview.ExportInspectionRequest(selected))==selected.Request);
        Refuse(()=>HostRecoveryReview.ParseInspection(Json(new Dictionary<string,object?>(inspection){["editorResumePermitted"]=true})));
        Refuse(()=>HostRecoveryReview.ParseInspection(Json(new Dictionary<string,object?>(inspection){["pendingTransitionCount"]=2})));
        var blocked=new Dictionary<string,object?>(report){["state"]="host_points_candidate"};
        var unavailable=HostRecoveryReview.ParseInspection(Json(new Dictionary<string,object?>(inspection){["reports"]=new[]{blocked}})).Single();
        Require(!unavailable.Ready);
        Refuse(()=>HostRecoveryReview.ExportInspectionRequest(unavailable));
        var signature=Convert.ToBase64String(new byte[64]);
        var body=new Dictionary<string,object?>{
            ["schemaVersion"]=1,["kind"]="teamforge-guest-reconciliation-v1",["projectId"]=selected.Request.ProjectId,
            ["projectUuid"]=project,["transitionId"]=transition,["previousDescriptorHash"]=previous,["candidateDescriptorHash"]=candidate,
            ["targetDescriptorHash"]=previous,["targetBaselineRevision"]=1,["sqliteStage"]="sqlite_rolled_back",
            ["journalHash"]=new string('1',64),["hostPointerHash"]=new string('2',64),["ownerKeyId"]=new string('3',64),
            ["publisherKeyId"]=new string('4',64),["roundId"]=roundId,["nonce"]=new string('5',64),
            ["issuedAtUnixMs"]=now,["expiresAtUnixMs"]=now+60000,
            ["participants"]=new[]{new{participantId=keyA,keyId=keyA,publicKey="fixture-a"},new{participantId=keyB,keyId=keyB,publicKey="fixture-b"}},
        };
        JsonElement Envelope(Dictionary<string,object?> b)=>Json(new{status="offline_guest_round_issued",
            challenge=new{body=b,ownerPublicKey="fixture-owner",signature},editorResumePermitted=false});
        var round=HostRecoveryReview.ParseRound(Envelope(body),selected);
        Refuse(()=>HostRecoveryReview.ParseRound(Envelope(new(body){["targetDescriptorHash"]=candidate}),selected));
        Refuse(()=>HostRecoveryReview.ParseRound(Envelope(new(body){["expiresAtUnixMs"]=now-1}),selected));
        var hash=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(round.Challenge.GetProperty("body").GetRawText())));
        Dictionary<string,object?> Receipt(string key)=>new(){
            ["schemaVersion"]=1,["kind"]="teamforge-guest-reconciliation-receipt-v1",["roundHash"]=hash,
            ["participantId"]=key,["keyId"]=key,["activeDescriptorHash"]=previous,["activeBaselineRevision"]=1,
            ["savedManifestMatches"]=true,["signature"]=signature,
        };
        var a=Receipt(keyA);var b=Receipt(keyB);
        var parsed=HostRecoveryReview.ParseReceipt(round,Json(a).GetRawText());
        Require(parsed.GetProperty("participantId").GetString()==keyA);
        foreach(var change in new Dictionary<string,object?>{
            ["roundHash"]=new string('9',64),["participantId"]=new string('9',64),["keyId"]=keyB,
            ["activeDescriptorHash"]=candidate,["activeBaselineRevision"]=2,["savedManifestMatches"]=false,
            ["signature"]="bad",["privateKey"]="fixture",["activePath"]="fixture",
        }) Refuse(()=>HostRecoveryReview.ParseReceipt(round,Json(new Dictionary<string,object?>(a){[change.Key]=change.Value}).GetRawText()));
        Refuse(()=>HostRecoveryReview.PrepareConfirmation(round,[Json(a)]));
        Refuse(()=>HostRecoveryReview.PrepareConfirmation(round,[Json(a),Json(a)]));
        using var consent=JsonDocument.Parse(HostRecoveryReview.PrepareConfirmation(round,[Json(a),Json(b)]));
        Require(consent.RootElement.GetProperty("roundId").GetString()==roundId &&
            consent.RootElement.GetProperty("receipts").GetArrayLength()==2);
        var final=new Dictionary<string,object?>{["status"]="offline_transition_finalized",["transitionId"]=transition,
            ["targetDescriptorHash"]=previous,["editorResumePermitted"]=false};
        HostRecoveryReview.ValidateFinalized(Json(final),round);
        Refuse(()=>HostRecoveryReview.ValidateFinalized(Json(new Dictionary<string,object?>(final){["editorResumePermitted"]=true}),round));
        Refuse(()=>HostRecoveryReview.ValidateFinalized(Json(new Dictionary<string,object?>(final){["targetDescriptorHash"]=candidate}),round));
        return Task.CompletedTask;
    }

    public static async Task RuntimeAsync()
    {
        await using var fixture=await RuntimeFixture.CreateAsync(includeHostRecovery:true);
        var runtime=await RuntimeLayoutVerifier.VerifyAsync(fixture.BaseDirectory,fixture.Pins);
        var root=Path.Combine(fixture.BaseDirectory,"Host with spaces");
        var id=Guid.NewGuid().ToString("D");
        var info=HostRecoveryProcess.CreateStartInfo(runtime,root,id);
        Require(!info.UseShellExecute&&info.RedirectStandardInput&&info.RedirectStandardOutput&&info.RedirectStandardError);
        Require(info.FileName==runtime.NodeExecutable&&info.ArgumentList.SequenceEqual(new[]{
            Path.Combine(runtime.RuntimeRoot,"backend","server","src","host-recovery-cli.mjs"),"reconcile",root,id,"--all-writers-stopped"}));
        Require(!info.Environment.Keys.Any(EnvironmentPolicy.IsUnsafeInheritedVariable));
        Refuse(()=>HostRecoveryProcess.CreateStartInfo(runtime,root,"--all-writers-stopped"));
        Refuse(()=>HostRecoveryProcess.CreateStartInfo(runtime,"relative",id));
        await File.AppendAllTextAsync(info.ArgumentList[0],"// changed");
        await RefuseAsync<RuntimeVerificationException>(async()=>{await RuntimeLayoutVerifier.VerifyAsync(fixture.BaseDirectory,fixture.Pins);});
    }

    private static (HostRecoveryProcess Worker,Process Witness) Spawn(string mode)
    {
        var executable=Environment.ProcessPath??throw new InvalidOperationException();
        var info=new ProcessStartInfo(executable){UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,
            RedirectStandardError=true,CreateNoWindow=true};
        if(Path.GetFileNameWithoutExtension(executable).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        info.ArgumentList.Add("--host-recovery-fixture");info.ArgumentList.Add(mode);
        var process=Process.Start(info)??throw new InvalidOperationException();
        return (new HostRecoveryProcess(process),Process.GetProcessById(process.Id));
    }
    public static async Task ProcessAsync()
    {
        foreach(var mode in new[]{"normal","decline","nonzero","oversized","hold"})
        {
            var (worker,witness)=Spawn(mode);
            using(witness)
            {
                await using(worker)
                {
                    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    if(mode=="oversized")
                    {
                        await RefuseAsync<InvalidDataException>(async()=>{await worker.ReadRoundAsync(deadline.Token);});
                    }
                    else if(mode=="hold")
                    {
                        using var cancel=new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                        await RefuseAsync<OperationCanceledException>(async()=>{await worker.ReadRoundAsync(cancel.Token);});
                    }
                    else
                    {
                        Require((await worker.ReadRoundAsync(deadline.Token)).GetProperty("status").GetString()=="issued");
                        if(mode=="normal")
                            Require((await worker.ConfirmAsync("{\"confirm\":true}",deadline.Token)).GetProperty("status").GetString()=="finalized");
                        if(mode=="nonzero")
                            await RefuseAsync<IOException>(async()=>{await worker.ConfirmAsync("{\"confirm\":true}",deadline.Token);});
                    }
                }
                Require(witness.HasExited);
            }
        }
    }

    public static async Task<int> RunChildAsync(string mode)
    {
        if(mode=="hold"){await Task.Delay(TimeSpan.FromSeconds(30));return 0;}
        if(mode=="oversized"){Console.WriteLine(new string('x',1_048_577));return 0;}
        Console.WriteLine("{\"status\":\"issued\"}");
        Console.Error.WriteLine("Synthetic worker diagnostic");
        var consent=await Console.In.ReadToEndAsync();
        if(consent.Length==0)return 0;
        if(consent!="{\"confirm\":true}")return 3;
        Console.WriteLine("{\"status\":\"finalized\"}");
        return mode=="nonzero"?1:0;
    }
}
