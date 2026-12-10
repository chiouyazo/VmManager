using VmManager.Contracts.Models;

namespace VmManager.Agent.Services;

public sealed class FakeVmBackend : IVmBackend
{
    private readonly object _lock = new object();
    private readonly double _delayScale;

    private readonly List<VmInstance> _vms = new List<VmInstance>
    {
        new VmInstance
        {
            Name = "Dev-Win11",
            State = "Running",
            MemoryAssigned = 4L * 1024 * 1024 * 1024,
            IsManaged = true,
            Backend = "Proxmox",
        },
        new VmInstance
        {
            Name = "Test-Server",
            State = "Off",
            MemoryAssigned = 8L * 1024 * 1024 * 1024,
            IsManaged = true,
            Backend = "Proxmox",
        },
        new VmInstance
        {
            Name = "Build-Agent",
            State = "Running",
            MemoryAssigned = 2L * 1024 * 1024 * 1024,
            IsManaged = true,
            Backend = "Proxmox",
        },
        new VmInstance
        {
            Name = "Staging",
            State = "Saved",
            MemoryAssigned = 4L * 1024 * 1024 * 1024,
            IsManaged = true,
            Backend = "Proxmox",
        },
        new VmInstance
        {
            Name = "Legacy-App",
            State = "Off",
            IsManaged = false,
            Backend = "Proxmox",
        },
        new VmInstance
        {
            Name = "Docker-Host",
            State = "Running",
            MemoryAssigned = 16L * 1024 * 1024 * 1024,
            IsManaged = true,
            Backend = "Proxmox",
        },
    };

    private readonly Dictionary<string, List<VmSnapshot>> _snapshots = new Dictionary<
        string,
        List<VmSnapshot>
    >(StringComparer.OrdinalIgnoreCase);

    public FakeVmBackend()
        : this(1.0) { }

    public FakeVmBackend(IConfiguration configuration)
        : this(configuration.GetValue("VmManager:FakeDelayScale", 1.0)) { }

    private FakeVmBackend(double delayScale)
    {
        _delayScale = Math.Max(0, delayScale);
    }

    public Task<List<VmInstance>> GetVmsAsync()
    {
        lock (_lock)
        {
            return Task.FromResult(_vms.Select(Copy).ToList());
        }
    }

    public async Task StartVmAsync(string name)
    {
        await DelayAsync(3000);
        SetState(name, "Running");
    }

    public async Task StopVmAsync(string name)
    {
        await DelayAsync(2000);
        SetState(name, "Off");
    }

    public Task DeleteVmAsync(string name)
    {
        lock (_lock)
        {
            _vms.RemoveAll(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
            _snapshots.Remove(name);
        }
        return Task.CompletedTask;
    }

    public Task RenameVmAsync(string currentName, string newName)
    {
        lock (_lock)
        {
            VmInstance? vm = Find(currentName);
            if (vm != null)
                vm.Name = newName;
            if (_snapshots.Remove(currentName, out List<VmSnapshot>? snaps))
                _snapshots[newName] = snaps;
        }
        return Task.CompletedTask;
    }

    public Task<bool> ResetVmAsync(string name) => Task.FromResult(true);

    public Task<List<VmSnapshot>> GetSnapshotsAsync(string vmName)
    {
        lock (_lock)
        {
            return Task.FromResult(SnapshotsFor(vmName).ToList());
        }
    }

    public Task CreateSnapshotAsync(string vmName, string snapshotName)
    {
        lock (_lock)
        {
            List<VmSnapshot> list = SnapshotsFor(vmName);
            list.RemoveAll(s =>
                string.Equals(s.Name, snapshotName, StringComparison.OrdinalIgnoreCase)
            );
            list.Add(
                new VmSnapshot
                {
                    Id = snapshotName.ToLowerInvariant(),
                    Name = snapshotName,
                    VmName = vmName,
                    CreationTime = DateTime.UtcNow,
                }
            );
        }
        return Task.CompletedTask;
    }

    public Task RestoreSnapshotAsync(string vmName, string snapshotId)
    {
        lock (_lock)
        {
            if (
                !SnapshotsFor(vmName)
                    .Any(s => string.Equals(s.Id, snapshotId, StringComparison.OrdinalIgnoreCase))
            )
                throw new InvalidOperationException($"Snapshot '{snapshotId}' not found.");
            SetState(vmName, "Off");
        }
        return Task.CompletedTask;
    }

    public Task DeleteSnapshotAsync(string vmName, string snapshotId)
    {
        lock (_lock)
        {
            SnapshotsFor(vmName)
                .RemoveAll(s =>
                    string.Equals(s.Id, snapshotId, StringComparison.OrdinalIgnoreCase)
                );
        }
        return Task.CompletedTask;
    }

    public Task ExportSnapshotAsync(string snapshotId, string destDir) => Task.CompletedTask;

    public Task CloneVmFromSnapshotAsync(string vmName, string snapshotName, string newVmName)
    {
        AddVm(newVmName, 4096);
        return Task.CompletedTask;
    }

    public Task ResetDiskAsync(string name) => Task.CompletedTask;

    public Task ConnectToVmAsync(string vmName, string username = "", string password = "") =>
        Task.CompletedTask;

    public Task<string?> TroubleshootAsync() => Task.FromResult<string?>(null);

    public async Task ImportVmAsync(
        string extractedFolder,
        string localVmPath,
        int memoryMb,
        int cpuCount,
        string? vmName = null,
        bool skipDefaultNetwork = false,
        Action<string>? onStatus = null,
        CancellationToken cancellationToken = default
    )
    {
        onStatus?.Invoke("Copying disk image...");
        await DelayAsync(3000, cancellationToken);
        onStatus?.Invoke("Configuring VM...");
        await DelayAsync(2000, cancellationToken);
        onStatus?.Invoke("Creating snapshot...");
        await DelayAsync(1000, cancellationToken);

        if (!string.IsNullOrEmpty(vmName))
            AddVm(vmName, memoryMb);
    }

    public Task ConfigureLocaleAsync(
        string vmName,
        string username,
        string password,
        string locale = "de-DE",
        string keyboardLayout = "00000407",
        string timezone = "",
        Action<string>? onStatus = null
    ) => Task.CompletedTask;

    public Task RunPostCreationAsync(
        string vmName,
        string username,
        string password,
        bool renameComputer,
        string? postCreationScript = null,
        Action<string>? onStatus = null
    ) => Task.CompletedTask;

    /// <summary>Adds a stopped managed VM, replacing one of the same name.</summary>
    public void AddVm(string name, int memoryMb)
    {
        lock (_lock)
        {
            _vms.RemoveAll(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
            _vms.Add(
                new VmInstance
                {
                    Name = name,
                    State = "Off",
                    MemoryAssigned = memoryMb * 1024L * 1024,
                    IsManaged = true,
                    Backend = "Fake",
                }
            );
            _snapshots[name] =
            [
                new VmSnapshot
                {
                    Id = "base",
                    Name = "Base",
                    VmName = name,
                    CreationTime = DateTime.UtcNow,
                },
            ];
        }
    }

    public Task DelayAsync(int milliseconds, CancellationToken cancellationToken = default)
    {
        int scaled = (int)(milliseconds * _delayScale);
        return scaled <= 0 ? Task.CompletedTask : Task.Delay(scaled, cancellationToken);
    }

    private List<VmSnapshot> SnapshotsFor(string vmName)
    {
        if (!_snapshots.TryGetValue(vmName, out List<VmSnapshot>? list))
        {
            list =
            [
                new VmSnapshot
                {
                    Id = "base",
                    Name = "Base",
                    VmName = vmName,
                    CreationTime = DateTime.UtcNow.AddDays(-30),
                },
                new VmSnapshot
                {
                    Id = "pre-update",
                    Name = "Pre-Update",
                    VmName = vmName,
                    CreationTime = DateTime.UtcNow.AddDays(-2),
                },
            ];
            _snapshots[vmName] = list;
        }
        return list;
    }

    private void SetState(string name, string state)
    {
        lock (_lock)
        {
            Find(name)?.State = state;
        }
    }

    private VmInstance? Find(string name) =>
        _vms.Find(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));

    private static VmInstance Copy(VmInstance vm) =>
        new VmInstance
        {
            Name = vm.Name,
            State = vm.State,
            MemoryAssigned = vm.MemoryAssigned,
            Uptime = vm.Uptime,
            Backend = vm.Backend,
            IsManaged = vm.IsManaged,
        };
}

public sealed class FakeNetworkService : INetworkService
{
    public Task<List<SwitchInfo>> GetSwitchesAsync() => Task.FromResult(new List<SwitchInfo>());

    public Task CreateSwitchAsync(string switchName, NetworkDefinition def) => Task.CompletedTask;

    public Task UpdateSwitchAsync(string switchName, NetworkDefinition def) => Task.CompletedTask;

    public Task RemoveSwitchAsync(string switchName) => Task.CompletedTask;

    public Task ConfigureVmAdaptersAsync(
        string vmName,
        List<(string SwitchName, VmNetworkAdapter Config)> adapters
    ) => Task.CompletedTask;

    public Task ConfigureGuestIpAsync(
        string vmName,
        string username,
        string password,
        List<VmNetworkAdapter> adapters
    ) => Task.CompletedTask;
}

public sealed class FakePreflightService : IPreflightService
{
    public Task<string?> CheckRamForVmAsync(string vmName) => Task.FromResult<string?>(null);

    public Task<string?> CheckDiskSpaceAsync(string targetPath, double requiredGb) =>
        Task.FromResult<string?>(null);

    public Task<string?> CheckPoolResourcesAsync(int memoryMb, int cpuCount) =>
        Task.FromResult<string?>(null);
}
