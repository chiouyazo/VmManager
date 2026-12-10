using System.Text;
using System.Text.RegularExpressions;
using VmManager.Catalog.Shared;

namespace VmManager.Agent.Services;

public sealed partial class EnvironmentProvisioner
{
    public const string GuestDir = @"C:\provision";

    private readonly ILogger<EnvironmentProvisioner> _logger;
    private readonly GuestShellSelector _selector;

    public EnvironmentProvisioner(
        ILogger<EnvironmentProvisioner> logger,
        GuestShellSelector selector
    )
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(selector);
        _logger = logger;
        _selector = selector;
    }

    public async Task WaitForGuestAsync(
        string vmName,
        string ip,
        AppSettings settings,
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(settings);
        GuestTarget target = new GuestTarget(
            vmName,
            ip,
            settings.DefaultVmUsername,
            settings.DefaultVmPassword
        );
        DateTime deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                IGuestShell shell = await _selector.SelectAsync(target, "auto", ct);
                await shell.RunPowerShellAsync(target, "exit 0", null, null, ct);
                return;
            }
            catch (Exception ex)
                when (ex is GuestUnavailableException or InvalidOperationException
                    && DateTime.UtcNow < deadline
                )
            {
                await Task.Delay(3000, ct);
            }
        }
    }

    public async Task<ProvisionResult> RunAsync(
        string ip,
        string username,
        string password,
        EnvironmentProvisionSpec spec,
        Action<string>? log,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(spec);

        string mainScript = string.IsNullOrEmpty(spec.ScriptBase64)
            ? ""
            : Encoding.UTF8.GetString(Convert.FromBase64String(spec.ScriptBase64));

        GuestTarget target = new GuestTarget("", ip, username, password);
        IGuestShell shell = await _selector.SelectAsync(target, "auto", ct);

        await PrepareGuestAsync(shell, target, spec, log, ct);

        if (string.IsNullOrWhiteSpace(mainScript))
        {
            log?.Invoke("No provisioning script; files transferred");
            return new ProvisionResult
            {
                Success = true,
                ExitCode = 0,
                Output = "",
            };
        }

        log?.Invoke($"Running provisioning script on {ip} (timeout {spec.TimeoutSeconds}s)");

        StringBuilder stdout = new StringBuilder();
        StringBuilder stderr = new StringBuilder();
        TimeSpan timeout = TimeSpan.FromSeconds(Math.Max(60, spec.TimeoutSeconds));
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(
            ct
        );
        timeoutCts.CancelAfter(timeout);

        GuestShellResult result;
        try
        {
            result = await shell.RunPowerShellAsync(
                target,
                "$ErrorActionPreference = 'Stop'\nNew-Item -ItemType Directory -Force -Path '"
                    + GuestDir
                    + "' | Out-Null\n"
                    + mainScript,
                null,
                (kind, text) => (kind == GuestOutputKind.StdErr ? stderr : stdout).Append(text),
                timeoutCts.Token
            );
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Provisioning script did not finish within {timeout.TotalSeconds:0}s"
            );
        }

        string output = Combine(result.StdOut, result.StdErr);

        if (result.ExitCode == 0)
        {
            log?.Invoke("Provisioning script succeeded");
            return new ProvisionResult
            {
                Success = true,
                ExitCode = 0,
                Output = output,
            };
        }

        log?.Invoke($"Provisioning script failed with exit code {result.ExitCode}; gathering logs");
        string logs = await TryGatherStorkDropLogsAsync(shell, target, ct);
        if (!string.IsNullOrWhiteSpace(logs))
            output += "\n\n===== StorkDrop logs =====\n" + logs;

        return new ProvisionResult
        {
            Success = false,
            ExitCode = result.ExitCode,
            Output = output,
        };
    }

    /// <summary>Resolves a guest path: absolute paths stay, relative ones go below the provision directory.</summary>
    public static string ResolveGuestPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (AbsolutePath().IsMatch(path))
            return path;

        string relative = path.Replace('/', '\\').TrimStart('\\');
        if (relative.Split('\\').Any(part => part == ".."))
            throw new ArgumentException($"Invalid guest path '{path}'.");
        return GuestDir + "\\" + relative;
    }

    private async Task PrepareGuestAsync(
        IGuestShell shell,
        GuestTarget target,
        EnvironmentProvisionSpec spec,
        Action<string>? log,
        CancellationToken ct
    )
    {
        foreach ((string relPath, string content) in spec.Files)
        {
            string safeName = Path.GetFileName(relPath);
            if (string.IsNullOrWhiteSpace(safeName))
                continue;
            await UploadAsync(
                shell,
                target,
                GuestDir + "\\" + safeName,
                Encoding.UTF8.GetBytes(content ?? ""),
                ct
            );
        }

        foreach ((string path, string base64) in spec.BinaryFiles)
        {
            byte[] bytes = Convert.FromBase64String(base64);
            string guestPath = ResolveGuestPath(path);
            log?.Invoke($"Uploading {guestPath} ({bytes.Length} bytes)");
            await UploadAsync(shell, target, guestPath, bytes, ct);
        }
    }

    private async Task UploadAsync(
        IGuestShell shell,
        GuestTarget target,
        string guestPath,
        byte[] bytes,
        CancellationToken ct
    )
    {
        int chunk = Math.Min(shell.MaxChunkBytes, GuestFileService.DefaultChunkBytes);
        long position = 0;
        int sent = 0;
        do
        {
            int count = Math.Min(chunk, bytes.Length - sent);
            position = await GuestFileService.WriteChunkAsync(
                shell,
                target,
                guestPath,
                position,
                bytes.AsMemory(sent, count),
                ct
            );
            sent += count;
        } while (sent < bytes.Length);
    }

    private async Task<string> TryGatherStorkDropLogsAsync(
        IGuestShell shell,
        GuestTarget target,
        CancellationToken ct
    )
    {
        const string script =
            @"$out = @()
$report = Join-Path $env:TEMP 'storkdrop-apply-result.json'
if (Test-Path $report) { $out += '--- apply-result.json ---'; $out += (Get-Content $report -Raw) }
$logDir = Join-Path $env:APPDATA 'StorkDrop\Logs'
if (Test-Path $logDir) {
  $latest = Get-ChildItem $logDir -Filter *.log | Sort-Object LastWriteTime | Select-Object -Last 1
  if ($latest) { $out += '--- ' + $latest.Name + ' (tail) ---'; $out += (Get-Content $latest.FullName -Tail 200) }
}
$out -join [Environment]::NewLine";
        try
        {
            GuestShellResult r = await shell.RunPowerShellAsync(target, script, null, null, ct);
            return r.StdOut;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to gather StorkDrop logs from guest");
            return "";
        }
    }

    private static string Combine(string stdout, string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
            return stdout ?? "";
        return (stdout ?? "") + "\n[stderr]\n" + stderr;
    }

    [GeneratedRegex(@"^([A-Za-z]:[\\/]|\\\\)")]
    private static partial Regex AbsolutePath();
}
