using System.Diagnostics;
using System.IO;
using System.Text;
using LockboxApprover.Models;

namespace LockboxApprover.Services;

public sealed class LocalDmsClient : IDmsClient, IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);

    public string TransportName => @"Local Pipe (\\.\pipe\TorusProdDmsPipe)";

    public static bool IsLocalPipeEnvironment()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string invokeScript = Path.Combine(userProfile, "TorusPipe", "Invoke-ProdDmsPipe.ps1");
        return File.Exists(invokeScript);
    }

    public async Task<PipeHealth> CheckHealthAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string output = await RunPowerShellAsync(DmsScripts.BuildHealthCheckScript(), 30, ct).ConfigureAwait(false);
            return DmsParser.ParseHealth(output, true, true);
        }
        catch (Exception ex)
        {
            return new PipeHealth { TunnelReachable = true, AgentConnected = true, Error = ex.Message };
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<PipeHealth> LaunchPipeAsync(CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string output = await RunPowerShellAsync(DmsScripts.BuildLaunchPipeScript(), 60, ct).ConfigureAwait(false);
            return DmsParser.ParseHealth(output, true, true);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ApproveResult> TriggerPinPromptAsync(QueryOptions options, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string script = DmsScripts.BuildTriggerPinScript(options);
            string output = await RunPowerShellAsync(script, 120, ct).ConfigureAwait(false);
            return DmsParser.ParsePipeAction("PIN", output);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<LockboxItem>> ListPendingAsync(QueryOptions options, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string script = DmsScripts.BuildListPendingScript(options);
            string output = await RunPowerShellAsync(script, 90, ct).ConfigureAwait(false);
            return DmsParser.ParsePendingItems(output);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ApproveResult> ApproveAsync(
        string requestId,
        string environment,
        string comment,
        CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string script = DmsScripts.BuildApproveScript(requestId, environment, comment);
            string output = await RunPowerShellAsync(script, 90, ct).ConfigureAwait(false);
            return DmsParser.ParsePipeAction(requestId, output);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<string> RunPowerShellAsync(string script, int timeoutSeconds, CancellationToken ct)
    {
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var psi = new ProcessStartInfo
        {
            FileName = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -EncodedCommand {encoded}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 powershell.exe。");

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"本地 PowerShell 执行超时（{timeoutSeconds}s）。");
        }

        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        if (proc.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout))
        {
            throw new InvalidOperationException($"PowerShell 退出码 {proc.ExitCode}: {DmsScripts.Truncate(stderr, 300)}");
        }
        return stdout;
    }

    public void Dispose() => gate.Dispose();
}
