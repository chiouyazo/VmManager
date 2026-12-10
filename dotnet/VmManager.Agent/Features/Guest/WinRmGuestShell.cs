using System.Net.Sockets;
using VmManager.Backends.Shared;
using VmManager.Contracts.Models;

namespace VmManager.Agent.Features.Guest;

public sealed class WinRmGuestShell : IGuestShell
{
    public const int WinRmPort = 5985;

    private static int ActivePort(SecuritySettings s) =>
        s.WinRmUseHttps ? s.WinRmHttpsPort : WinRmPort;

    // The WinRM command line is limited (about 8000 characters after base64 and UTF-16), so long
    // scripts travel through stdin instead.
    private const int MaxInlineScriptChars = 2000;

    private const string StdinBootstrap =
        "$vmmAll = [Console]::In.ReadToEnd()\n"
        + "$vmmNl = $vmmAll.IndexOf([char]10)\n"
        + "if ($vmmNl -lt 0) { $vmmHead = $vmmAll.Trim(); $vmmRest = '' } else { $vmmHead = $vmmAll.Substring(0, $vmmNl).Trim(); $vmmRest = $vmmAll.Substring($vmmNl + 1) }\n"
        + "[Console]::SetIn([IO.StringReader]::new($vmmRest))\n"
        + "Invoke-Expression ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($vmmHead)))";

    public string Name => "winrm";

    public int MaxChunkBytes => GuestFileService.DefaultChunkBytes;

    public async Task<bool> IsAvailableAsync(
        GuestTarget target,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(target);
        SecuritySettings security = GuestNetworkPolicy.Current;
        if (!GuestNetworkPolicy.IsAllowed(target.Host, security, out _))
            return false;
        return await PortProbe.IsOpenAsync(
            target.Host,
            ActivePort(security),
            2000,
            cancellationToken
        );
    }

    public async Task<GuestShellResult> RunPowerShellAsync(
        GuestTarget target,
        string script,
        string? stdin,
        Action<GuestOutputKind, string>? onOutput,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(target);
        SecuritySettings security = GuestNetworkPolicy.Current;
        if (!GuestNetworkPolicy.IsAllowed(target.Host, security, out string rejected))
            throw new GuestUnavailableException($"Guest address rejected: {rejected}.");
        using WinRmClient client = new WinRmClient(
            target.Host,
            target.Username,
            target.Password,
            security
        );

        if (script.Length > MaxInlineScriptChars)
        {
            string encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(script));
            stdin = stdin == null ? encoded : encoded + "\n" + stdin;
            script = StdinBootstrap;
        }

        try
        {
            bool clixmlSeen = false;
            WinRmResult result = await client.RunPowerShellAsync(
                script,
                onOutput == null
                    ? null
                    : (stream, text) =>
                    {
                        if (stream == WinRmStream.StdErr)
                        {
                            clixmlSeen |= ClixmlCleaner.ContainsClixml(text);
                            if (clixmlSeen)
                                return;
                        }
                        onOutput(
                            stream == WinRmStream.StdErr
                                ? GuestOutputKind.StdErr
                                : GuestOutputKind.StdOut,
                            text
                        );
                    },
                stdin,
                cancellationToken
            );
            string stdErr = ClixmlCleaner.Clean(result.StdErr);
            if (clixmlSeen && onOutput != null && stdErr.Length > 0)
                onOutput(GuestOutputKind.StdErr, stdErr);
            return new GuestShellResult(
                result.ExitCode,
                ClixmlCleaner.Clean(result.StdOut),
                stdErr
            );
        }
        catch (GuestAddressRejectedException ex)
        {
            throw new GuestUnavailableException(ex.Message);
        }
        catch (HttpRequestException ex)
        {
            throw new GuestUnavailableException(
                $"WinRM on {target.Host}:{ActivePort(security)} is not reachable: {ex.Message}"
            );
        }
        catch (SocketException ex)
        {
            throw new GuestUnavailableException(
                $"WinRM on {target.Host}:{ActivePort(security)} is not reachable: {ex.Message}"
            );
        }
    }
}
