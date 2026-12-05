using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace TeamForge.Launcher.Core;

// One owned offline worker. Keep its stdin open for the exact in-memory round.
// No shell, no inherited TeamForge/Node overrides, no raw diagnostic forwarding.
public sealed class HostRecoveryProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Task _stderr;
    private bool _disposed;
    internal HostRecoveryProcess(Process process)
    {
        _process=process;
        _stderr=DrainAsync(process.StandardError);
    }
    private static async Task DrainAsync(StreamReader reader)
    {
        var buffer=new char[4096];
        while(await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)!=0) { }
    }

    public static ProcessStartInfo CreateStartInfo(VerifiedRuntimeLayout runtime,string managedRoot,string? transitionId)
    {
        if(!Path.IsPathFullyQualified(managedRoot)) throw new InvalidDataException("Select an absolute Host managed folder.");
        var worker=Path.Combine(runtime.RuntimeRoot,"backend","server","src","host-recovery-cli.mjs");
        PathSafety.RequireContainedBy(worker,runtime.RuntimeRoot,"Host recovery worker");
        PathSafety.RequireRegularFile(worker,BridgeClient.MaximumBridgeFrameBytes);
        var info=new ProcessStartInfo {FileName=runtime.NodeExecutable,WorkingDirectory=runtime.BaseDirectory,
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=new UTF8Encoding(false,true)};
        info.ArgumentList.Add(worker);
        info.ArgumentList.Add(transitionId is null?"inspect":"reconcile");
        info.ArgumentList.Add(Path.GetFullPath(managedRoot));
        if(transitionId is not null)
        {
            if(!Guid.TryParseExact(transitionId,"D",out var id)||id==Guid.Empty||id.ToString("D")!=transitionId)
                throw new InvalidDataException("Invalid transition identity.");
            info.ArgumentList.Add(transitionId);
            info.ArgumentList.Add("--all-writers-stopped");
        }
        EnvironmentPolicy.Scrub(info.Environment);
        return info;
    }

    public static async Task<HostRecoveryProcess> StartAsync(string baseDirectory,RuntimeTrustPins pins,
        string root,string? transitionId,CancellationToken token)
    {
        var runtime=await RuntimeLayoutVerifier.VerifyAsync(baseDirectory,pins,token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var process=new Process {StartInfo=CreateStartInfo(runtime,root,transitionId)};
        try
        {
            if(!process.Start()) throw new IOException("Host recovery worker did not start.");
            return new HostRecoveryProcess(process);
        }
        catch {process.Dispose();throw;}
    }

    private async Task<JsonElement> ReadAsync(bool singleLine,CancellationToken token)
    {
        var result=new StringBuilder();
        var buffer=new char[singleLine?1:4096];
        while(true)
        {
            var n=await _process.StandardOutput.ReadAsync(buffer.AsMemory(),token).ConfigureAwait(false);
            if(n==0) break;
            if(singleLine&&buffer[0]=='\n') break;
            if(result.Length+n>BridgeClient.MaximumBridgeFrameBytes) throw new InvalidDataException("Recovery output exceeds the bridge budget.");
            result.Append(buffer,0,n);
        }
        var source=result.ToString();
        if(Encoding.UTF8.GetByteCount(source)>BridgeClient.MaximumBridgeFrameBytes)
            throw new InvalidDataException("Recovery output exceeds the bridge budget.");
        using var doc=JsonDocument.Parse(source,new JsonDocumentOptions{MaxDepth=8});
        return doc.RootElement.Clone();
    }

    public Task<JsonElement> ReadRoundAsync(CancellationToken token)=>ReadAsync(true,token);

    public async Task<JsonElement> InspectAsync(CancellationToken token)
    {
        _process.StandardInput.Close();
        return await ReadCompletionAsync(token).ConfigureAwait(false);
    }

    public async Task<JsonElement> ConfirmAsync(string confirmation,CancellationToken token)
    {
        if(Encoding.UTF8.GetByteCount(confirmation)>BridgeClient.MaximumBridgeFrameBytes)
            throw new InvalidDataException("Receipt bundle exceeds the bridge budget.");
        await _process.StandardInput.WriteAsync(confirmation.AsMemory(),token).ConfigureAwait(false);
        await _process.StandardInput.FlushAsync(token).ConfigureAwait(false);
        _process.StandardInput.Close();
        return await ReadCompletionAsync(token).ConfigureAwait(false);
    }

    private async Task<JsonElement> ReadCompletionAsync(CancellationToken token)
    {
        var result=await ReadAsync(false,token).ConfigureAwait(false);
        await _process.WaitForExitAsync(token).ConfigureAwait(false);
        if(_process.ExitCode!=0) throw new IOException("Host recovery did not complete.");
        await _stderr.WaitAsync(token).ConfigureAwait(false);
        return result;
    }

    public async ValueTask DisposeAsync()
    {
        if(_disposed)return;
        _disposed=true;
        try
        {
            // EOF before confirmation declines; if blocked in a scan, kill only
            // this owned child. An interrupted commit remains uncertain.
            try { _process.StandardInput.Close(); } catch(IOException) { }
            using var grace=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await _process.WaitForExitAsync(grace.Token).ConfigureAwait(false); }
            catch(OperationCanceledException)
            {
                try { if(!_process.HasExited) _process.Kill(entireProcessTree:true); }
                catch(InvalidOperationException) when(_process.HasExited) { }
                using var forced=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _process.WaitForExitAsync(forced.Token).ConfigureAwait(false);
            }
            await _stderr.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        finally {_process.Dispose();}
    }
}
