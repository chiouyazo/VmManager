using System.Security.Cryptography;
using System.Text;
using VmManager.Agent.Features.Guest;

namespace VmManager.Agent.Services;

public sealed partial class EnvironmentProvisioner
{
    public const string FlushScript = """
        $ErrorActionPreference = 'SilentlyContinue'
        Get-Volume | Where-Object { $_.DriveType -eq 'Fixed' -and $_.DriveLetter } | ForEach-Object { Write-VolumeCache -DriveLetter $_.DriveLetter }
        Start-Sleep -Seconds 2
        exit 0
        """;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _flushes =
        new System.Collections.Concurrent.ConcurrentDictionary<string, int>(
            StringComparer.OrdinalIgnoreCase
        );

    public int FlushCount(string vmName) => _flushes.GetValueOrDefault(vmName);

    /// <summary>Flushes guest file system caches so a following snapshot contains completed writes.</summary>
    public async Task<bool> FlushFileSystemAsync(
        string vmName,
        string ip,
        AppSettings settings,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(settings);
        try
        {
            GuestTarget target = new GuestTarget(
                vmName,
                ip,
                settings.DefaultVmUsername,
                settings.DefaultVmPassword
            );
            IGuestShell shell = await _selector.SelectAsync(target, "auto", ct);
            GuestShellResult result = await shell.RunPowerShellAsync(
                target,
                FlushScript,
                null,
                null,
                ct
            );
            _flushes.AddOrUpdate(vmName, 1, (_, c) => c + 1);
            return result.ExitCode == 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not flush the guest file system of {VmName}", vmName);
            return false;
        }
    }

    public static string ComputerName(string vmName)
    {
        string cleaned = new string(
            (vmName ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').ToArray()
        )
            .Trim('-')
            .ToUpperInvariant();
        if (cleaned.Length == 0)
            cleaned = "VM";
        if (cleaned.Length <= 15)
            return cleaned;

        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(vmName!)))[..4];
        return cleaned[..11].TrimEnd('-') + hash;
    }

    public static string BuildRenameScript(string computerName) =>
        $$"""
            $ErrorActionPreference = 'Stop'
            $vmmName = {{GuestScriptBuilder.Quote(computerName)}}
            if ($env:COMPUTERNAME -ieq $vmmName) { exit 0 }
            Rename-Computer -NewName $vmmName -Force
            exit 3010
            """;

    /// <summary>Gives a template clone its own computer name. Returns true when the guest was renamed.</summary>
    public async Task<bool> EnsureComputerNameAsync(
        string vmName,
        string ip,
        AppSettings settings,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.RenameComputerToVmName)
            return false;

        GuestTarget target = new GuestTarget(
            vmName,
            ip,
            settings.DefaultVmUsername,
            settings.DefaultVmPassword
        );
        IGuestShell shell = await _selector.SelectAsync(target, "auto", ct);
        GuestShellResult result = await shell.RunPowerShellAsync(
            target,
            BuildRenameScript(ComputerName(vmName)),
            null,
            null,
            ct
        );
        if (result.ExitCode == 0)
            return false;
        if (result.ExitCode != 3010)
            throw new InvalidOperationException(
                "Renaming the computer failed: " + result.StdErr.Trim()
            );

        try
        {
            await shell.RunPowerShellAsync(target, "Restart-Computer -Force", null, null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Restart of {VmName} ended the guest session", vmName);
        }

        await Task.Delay(RebootGracePeriod, ct);
        await WaitForGuestAsync(vmName, ip, settings, TimeSpan.FromMinutes(5), ct);
        _logger.LogInformation(
            "Renamed computer of {VmName} to {Name}",
            vmName,
            ComputerName(vmName)
        );
        return true;
    }

    public static TimeSpan RebootGracePeriod { get; set; } = TimeSpan.FromSeconds(20);
}
