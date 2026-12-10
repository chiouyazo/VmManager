using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace VmManager.Backends.Proxmox;

public sealed record QgaExecStatus(
    bool Exited,
    int ExitCode,
    string StdOut,
    string StdErr,
    bool Truncated
);

/// <summary>Thin client for the QEMU guest agent endpoints exposed by the Proxmox API.</summary>
public sealed class ProxmoxGuestAgentClient
{
    private readonly ProxmoxApiClient _api;
    private readonly ProxmoxVmService _vms;
    private readonly ILogger<ProxmoxGuestAgentClient> _logger;

    public ProxmoxGuestAgentClient(
        ProxmoxApiClient api,
        ProxmoxVmService vms,
        ILogger<ProxmoxGuestAgentClient> logger
    )
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(vms);
        ArgumentNullException.ThrowIfNull(logger);
        _api = api;
        _vms = vms;
        _logger = logger;
    }

    public async Task<bool> PingAsync(string vmName)
    {
        try
        {
            int vmid = await _vms.ResolveVmIdAsync(vmName);
            await _api.PostRawAsync($"{_api.VmPath(vmid)}/agent/ping", null);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Guest agent ping failed for {VmName}", vmName);
            return false;
        }
    }

    public async Task<long> ExecAsync(
        string vmName,
        IReadOnlyList<string> command,
        string? inputData
    )
    {
        ArgumentNullException.ThrowIfNull(command);
        int vmid = await _vms.ResolveVmIdAsync(vmName);

        List<KeyValuePair<string, string>> form = [];
        foreach (string part in command)
            form.Add(new KeyValuePair<string, string>("command", part));
        if (!string.IsNullOrEmpty(inputData))
            form.Add(new KeyValuePair<string, string>("input-data", inputData));

        string raw = await _api.PostRawAsync($"{_api.VmPath(vmid)}/agent/exec", form);
        using JsonDocument doc = JsonDocument.Parse(raw);
        return doc.RootElement.GetProperty("data").GetProperty("pid").GetInt64();
    }

    public async Task<QgaExecStatus> GetExecStatusAsync(string vmName, long pid)
    {
        int vmid = await _vms.ResolveVmIdAsync(vmName);
        JsonElement data = await _api.GetAsync<JsonElement>(
            $"{_api.VmPath(vmid)}/agent/exec-status?pid={pid}"
        );

        bool exited = data.TryGetProperty("exited", out JsonElement e) && ToBool(e);
        int exitCode = data.TryGetProperty("exitcode", out JsonElement ec) ? ec.GetInt32() : 0;
        string stdout = data.TryGetProperty("out-data", out JsonElement o)
            ? o.GetString() ?? ""
            : "";
        string stderr = data.TryGetProperty("err-data", out JsonElement er)
            ? er.GetString() ?? ""
            : "";
        bool truncated =
            (data.TryGetProperty("out-truncated", out JsonElement ot) && ToBool(ot))
            || (data.TryGetProperty("err-truncated", out JsonElement et) && ToBool(et));
        return new QgaExecStatus(exited, exitCode, stdout, stderr, truncated);
    }

    private static bool ToBool(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => element.GetInt32() != 0,
            JsonValueKind.String => element.GetString() is "1" or "true",
            _ => false,
        };
}
