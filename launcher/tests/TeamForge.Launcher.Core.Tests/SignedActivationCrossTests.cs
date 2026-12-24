using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using TeamForge.Launcher.Core;

internal static class SignedActivationCrossTests
{
    private const string Child = "TF_SIGNED_CROSS_CHILD";
    private const string Code = "fixture-only-access";
    private const string Private = "TF_SIGNED_CROSS_PRIVATE";
    private static string Marker(bool privateTransition) => privateTransition ? "Host.txt" : "Guest.txt";
    private static string Earlier(bool privateTransition) => privateTransition ? "Guest unpublished A" : "A guest unsent\n";
    private static string Later(bool privateTransition) => privateTransition ? "B saved content\n" : "B host signed\n";
    private static void Require(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); }
    private static async Task<VerifiedActiveProject> ReadReceive(string managedRoot, string stateRoot)
    {
        var line = await Console.In.ReadLineAsync() ?? throw new InvalidOperationException("Missing receive result.");
        using var doc = JsonDocument.Parse(line);
        return await UnityLaunchPolicy.ValidateActiveResultAsync(managedRoot,stateRoot,doc.RootElement);
    }
    internal static async Task RunAsync(string managedRoot,string stateRoot,bool privateTransition = false)
    {
        var a = await ReadReceive(managedRoot,stateRoot);
        Require(a.BaselineRevision==1,"A revision");
        var marker=Path.Combine(a.ActivePath,"Assets",Marker(privateTransition));
        var before=await File.ReadAllBytesAsync(marker);
        Require(System.Text.Encoding.UTF8.GetString(before)==Earlier(privateTransition),"A edit expected");
        await UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(a);
        var refreshA=await UnityLaunchPolicy.RefreshHandoffForUnityLaunchAsync(a);
        await UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(refreshA);
        Console.WriteLine("A_REFRESHED");
        await Console.Out.FlushAsync();
        var b=await ReadReceive(managedRoot,stateRoot);
        Require(b.BaselineRevision==2 && b.ProjectUuid==a.ProjectUuid && b.ActivePath!=a.ActivePath,"B identity");
        try
        {
            await UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(refreshA);
            throw new InvalidOperationException("Superseded A unexpectedly passed");
        }
        catch(SupersededOnlineProjectException) { Console.WriteLine("A_SUPERSEDED"); }
        finally { UnityLaunchPolicy.DeleteRefreshedHandoff(refreshA); }
        Require(!File.Exists(refreshA.HandoffPath),"stale refresh cleanup");
        var afterActivation=await File.ReadAllBytesAsync(marker); Require(before.SequenceEqual(afterActivation),"A edit changed after activation");
        var offline=await UnityLaunchPolicy.ValidateExistingActiveAsync(a.ProjectsRoot,a.ActivePath,a.UnityVersion,a.ProjectUuid,a.BaselineRevision,a.ManifestSha256);
        var editor=new VerifiedUnityEditor(Environment.ProcessPath!,b.UnityVersion);
        var offlineInfo=UnityLaunchPolicy.CreateExistingProjectOpenStartInfo(editor,offline);
        await Launch(offlineInfo,"offline",privateTransition);
        await UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(b);
        var refreshB=await UnityLaunchPolicy.RefreshHandoffForUnityLaunchAsync(b);
        try {
            await UnityLaunchPolicy.RequireCurrentOnlineProjectAsync(refreshB);
            var info=UnityLaunchPolicy.CreateUnityOpenStartInfo(editor,refreshB,Code);
            await Launch(info,"online",privateTransition);
        } finally { UnityLaunchPolicy.DeleteRefreshedHandoff(refreshB); }
        var afterLaunch=await File.ReadAllBytesAsync(marker); Require(before.SequenceEqual(afterLaunch),"A edit changed after B start");
        Console.WriteLine("B_STARTED_ONCE_A_OFFLINE_PRESERVED");
    }
    private static async Task Launch(ProcessStartInfo info,string mode,bool privateTransition)
    {
        info.Environment[Child]=mode;
        info.Environment[Private]=privateTransition ? "1" : "0";
        using var proc=Process.Start(info) ?? throw new InvalidOperationException("Child did not start");
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await proc.WaitForExitAsync(timeout.Token); }
        catch(OperationCanceledException) { if(!proc.HasExited)proc.Kill(true); await proc.WaitForExitAsync();throw; }
        // A child that falls through to the regular test suite can exit 0.
        // Require distinct proof of the exact offline/online child dispatch.
        Require(proc.ExitCode==(mode=="offline"?71:72),"Child failed: "+proc.ExitCode);
    }
    internal static async Task<int> RunChildAsync(string path)
    {
        var mode=Environment.GetEnvironmentVariable(Child);
        var privateTransition=Environment.GetEnvironmentVariable(Private)=="1";
        var marker=await File.ReadAllTextAsync(Path.Combine(path,"Assets",Marker(privateTransition)));
        var handoff=Environment.GetEnvironmentVariable("TEAMFORGE_GUEST_HANDOFF_PATH");
        var hash=Environment.GetEnvironmentVariable("TEAMFORGE_GUEST_HANDOFF_SHA256");
        var token=Environment.GetEnvironmentVariable(UnityLaunchPolicy.GuestAuthenticationEnvironmentVariable);
        if(mode=="offline")return marker==Earlier(privateTransition) && handoff is null && hash is null && token is null ? 71:11;
        if(mode!="online"||marker!=Later(privateTransition)||handoff is null||hash is null||token!=Code)return 12;
        var bytes=await File.ReadAllBytesAsync(handoff);
        if(!string.Equals(hash,Convert.ToHexString(SHA256.HashData(bytes)),StringComparison.OrdinalIgnoreCase))return 13;
        using var doc=JsonDocument.Parse(bytes);
        using var descriptor=JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(path,"ProjectSettings","TeamForgeProject.json")));
        var data=doc.RootElement;
        var local=descriptor.RootElement;
        return data.GetProperty("baselineRevision").GetInt64()==2 && local.GetProperty("baselineRevision").GetInt64()==2 &&
            data.GetProperty("activeProjectPath").GetString()==path &&
            new[]{"projectUuid","descriptorHash","manifestHash"}.All(key=>data.GetProperty(key).GetString()==local.GetProperty(key).GetString())
            ? 72:14;
    }
}
