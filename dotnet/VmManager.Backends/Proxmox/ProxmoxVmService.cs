using System.Text.Json;
using Microsoft.Extensions.Logging;
using VmManager.Contracts.Models;

namespace VmManager.Backends.Proxmox;

public class ProxmoxVmService
{
    private readonly ProxmoxApiClient _api;
    private readonly ILogger<ProxmoxVmService> _logger;

    public ProxmoxVmService(ProxmoxApiClient api, ILogger<ProxmoxVmService> logger)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(logger);
        _api = api;
        _logger = logger;
    }

    public async Task<List<VmInstance>> GetVmsAsync()
    {
        _logger.LogDebug("Loading VMs from pool {Pool}", _api.PoolId);
        List<VmInstance> result = new List<VmInstance>();

        try
        {
            JsonElement pool = await _api.GetAsync<JsonElement>($"/api2/json/pools/{_api.PoolId}");
            HashSet<int> poolVmIds = new HashSet<int>();
            if (pool.TryGetProperty("members", out JsonElement members))
            {
                foreach (JsonElement m in members.EnumerateArray())
                {
                    if (m.TryGetProperty("type", out JsonElement t) && t.GetString() == "qemu")
                        poolVmIds.Add(m.GetProperty("vmid").GetInt32());
                }
            }

            // One bulk call for all VM statuses on the node instead of one /status/current
            // per VM. The per-VM loop made the list scale linearly with VM count, and each
            // Proxmox API round-trip is slow, so many VMs meant minutes to load.
            JsonElement vms = await _api.GetAsync<JsonElement>(
                $"/api2/json/nodes/{_api.Node}/qemu"
            );
            if (vms.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement vm in vms.EnumerateArray())
                {
                    if (!vm.TryGetProperty("vmid", out JsonElement vmidEl))
                        continue;
                    int vmid = vmidEl.GetInt32();
                    if (!poolVmIds.Contains(vmid))
                        continue;

                    result.Add(
                        new VmInstance
                        {
                            Name = vm.TryGetProperty("name", out JsonElement n)
                                ? n.GetString() ?? $"vm-{vmid}"
                                : $"vm-{vmid}",
                            State = MapState(
                                vm.TryGetProperty("status", out JsonElement s)
                                    ? s.GetString() ?? ""
                                    : ""
                            ),
                            MemoryAssigned = vm.TryGetProperty("maxmem", out JsonElement mem)
                                ? mem.GetInt64()
                                : 0,
                            Uptime = vm.TryGetProperty("uptime", out JsonElement up)
                                ? TimeSpan.FromSeconds(up.GetInt64())
                                : TimeSpan.Zero,
                            Backend = "Proxmox",
                        }
                    );
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list VMs from pool");
        }

        return result;
    }

    public async Task StartVmAsync(string name)
    {
        int vmid = await ResolveVmIdAsync(name);
        _logger.LogInformation("Starting VM {Name} (VMID {VmId})", name, vmid);
        string upid = await PostForUpidAsync($"{_api.VmPath(vmid)}/status/start");
        await _api.PollTaskAsync(upid);
    }

    public async Task StopVmAsync(string name)
    {
        int vmid = await ResolveVmIdAsync(name);
        _logger.LogInformation("Stopping VM {Name} (VMID {VmId})", name, vmid);

        try
        {
            string upid = await PostForUpidAsync($"{_api.VmPath(vmid)}/status/shutdown");
            await _api.PollTaskAsync(upid, TimeSpan.FromSeconds(60));
            return;
        }
        catch
        {
            _logger.LogWarning("Graceful shutdown timed out for {Name}, forcing stop", name);
        }

        try
        {
            string stopUpid = await PostForUpidAsync($"{_api.VmPath(vmid)}/status/stop");
            await _api.PollTaskAsync(stopUpid, TimeSpan.FromSeconds(30));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Force stop also failed for {Name}, VM may still be shutting down",
                name
            );
        }
    }

    public async Task DeleteVmAsync(string name)
    {
        int vmid = await ResolveVmIdAsync(name);
        _logger.LogInformation("Deleting VM {Name} (VMID {VmId})", name, vmid);

        string state = await GetVmStateAsync(vmid);
        if (state != "Off")
        {
            string stopUpid = await PostForUpidAsync($"{_api.VmPath(vmid)}/status/stop");
            await _api.PollTaskAsync(stopUpid, TimeSpan.FromSeconds(15));
        }

        await _api.DeleteAsync($"{_api.VmPath(vmid)}?purge=1");
    }

    public async Task RenameVmAsync(string currentName, string newName)
    {
        int vmid = await ResolveVmIdAsync(currentName);
        string state = await GetVmStateAsync(vmid);
        if (state != "Off")
            throw new InvalidOperationException($"VM '{currentName}' must be off to rename.");

        _logger.LogInformation(
            "Renaming VM {Old} to {New} (VMID {VmId})",
            currentName,
            newName,
            vmid
        );
        await _api.PutAsync(
            $"{_api.VmPath(vmid)}/config",
            new Dictionary<string, string> { ["name"] = newName }
        );
    }

    public async Task<bool> ResetVmAsync(string name, ProxmoxSnapshotService snapshots)
    {
        List<VmSnapshot> snaps = await snapshots.GetSnapshotsAsync(name);
        if (snaps.Count == 0)
            return false;
        VmSnapshot oldest = snaps.OrderBy(s => s.CreationTime).First();
        await snapshots.RestoreSnapshotAsync(name, oldest.Id);
        return true;
    }

    public Task ConnectToVmAsync(string vmName, string username, string password)
    {
        _logger.LogWarning("Direct VM console is not supported; use RDP instead");
        return Task.CompletedTask;
    }

    public async Task<int> ResolveVmIdAsync(string name)
    {
        JsonElement pool = await _api.GetAsync<JsonElement>($"/api2/json/pools/{_api.PoolId}");
        if (!pool.TryGetProperty("members", out JsonElement members))
            throw new InvalidOperationException($"Pool '{_api.PoolId}' has no members");

        HashSet<int> poolVmIds = new HashSet<int>();
        foreach (JsonElement m in members.EnumerateArray())
        {
            if (m.TryGetProperty("type", out JsonElement t) && t.GetString() != "qemu")
                continue;
            poolVmIds.Add(m.GetProperty("vmid").GetInt32());
        }

        // Resolve name -> vmid via one bulk qemu list instead of a /config call per VM,
        // which otherwise makes every VM action (start/stop/connect/...) do N slow calls.
        JsonElement vms = await _api.GetAsync<JsonElement>($"/api2/json/nodes/{_api.Node}/qemu");
        if (vms.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement vm in vms.EnumerateArray())
            {
                if (!vm.TryGetProperty("vmid", out JsonElement vmidEl))
                    continue;
                int vmid = vmidEl.GetInt32();
                if (!poolVmIds.Contains(vmid))
                    continue;
                string vmName = vm.TryGetProperty("name", out JsonElement n)
                    ? n.GetString() ?? ""
                    : "";
                if (vmName.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return vmid;
            }
        }

        throw new InvalidOperationException($"VM '{name}' not found in pool '{_api.PoolId}'");
    }

    private async Task<string> GetVmStateAsync(int vmid)
    {
        JsonElement status = await _api.GetAsync<JsonElement>(
            $"{_api.VmPath(vmid)}/status/current"
        );
        return MapState(status.GetProperty("status").GetString() ?? "");
    }

    private async Task<string> PostForUpidAsync(
        string path,
        Dictionary<string, string>? data = null
    )
    {
        string raw = await _api.PostRawAsync(path, data);
        using JsonDocument doc = JsonDocument.Parse(raw);
        return doc.RootElement.GetProperty("data").GetString()
            ?? throw new InvalidOperationException("No UPID in response");
    }

    private static string MapState(string proxmoxState) =>
        proxmoxState switch
        {
            "running" => "Running",
            "stopped" => "Off",
            "paused" => "Paused",
            _ => proxmoxState,
        };
}
