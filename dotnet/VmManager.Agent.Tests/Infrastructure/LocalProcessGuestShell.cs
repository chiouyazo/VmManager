using System.Diagnostics;
using System.Text;
using VmManager.Agent.Features.Guest;
using Xunit;

namespace VmManager.Agent.Tests.Infrastructure;

/// <summary>Runs guest scripts as local PowerShell processes. For tests only.</summary>
public sealed class LocalProcessGuestShell : IGuestShell
{
    public static readonly string? Executable = FindExecutable();

    public string Name => "local";

    public int MaxChunkBytes => 48 * 1024;

    public Task<bool> IsAvailableAsync(GuestTarget target, CancellationToken cancellationToken) =>
        Task.FromResult(Executable != null);

    public async Task<GuestShellResult> RunPowerShellAsync(
        GuestTarget target,
        string script,
        string? stdin,
        Action<GuestOutputKind, string>? onOutput,
        CancellationToken cancellationToken
    )
    {
        if (Executable == null)
            throw new GuestUnavailableException("PowerShell is not installed.");

        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        ProcessStartInfo info = new ProcessStartInfo(Executable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-EncodedCommand");
        info.ArgumentList.Add(encoded);

        using Process process = new Process { StartInfo = info };
        StringBuilder stdout = new StringBuilder();
        StringBuilder stderr = new StringBuilder();
        process.Start();

        Task outTask = PumpAsync(process.StandardOutput, GuestOutputKind.StdOut, stdout, onOutput);
        Task errTask = PumpAsync(process.StandardError, GuestOutputKind.StdErr, stderr, onOutput);

        if (stdin != null)
            await process.StandardInput.WriteAsync(stdin);
        process.StandardInput.Close();

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            throw;
        }

        await Task.WhenAll(outTask, errTask);
        return new GuestShellResult(process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static async Task PumpAsync(
        StreamReader reader,
        GuestOutputKind kind,
        StringBuilder sink,
        Action<GuestOutputKind, string>? onOutput
    )
    {
        char[] buffer = new char[1024];
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
        {
            string text = new string(buffer, 0, read);
            lock (sink)
            {
                sink.Append(text);
            }
            onOutput?.Invoke(kind, text);
        }
    }

    private static string? FindExecutable()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? ["powershell.exe", "pwsh.exe"]
            : ["pwsh"];
        foreach (string candidate in candidates)
        {
            foreach (
                string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(
                    Path.PathSeparator
                )
            )
            {
                if (dir.Length > 0 && File.Exists(Path.Combine(dir, candidate)))
                    return Path.Combine(dir, candidate);
            }
        }
        return null;
    }
}

/// <summary>A fact that is skipped when no PowerShell is installed.</summary>
public sealed class PowerShellFactAttribute : FactAttribute
{
    public PowerShellFactAttribute()
    {
        if (LocalProcessGuestShell.Executable == null)
            Skip = "PowerShell is not available.";
    }
}
