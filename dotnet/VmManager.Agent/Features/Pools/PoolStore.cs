using System.Text.Json;

namespace VmManager.Agent.Features.Pools;

/// <summary>Persists pool definitions (pools.json) and the VMs belonging to pools (pool-vms.json).</summary>
public sealed class PoolStore
{
    private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
    };

    private readonly string _poolsPath;
    private readonly string _vmsPath;
    private readonly ILogger<PoolStore> _logger;
    private readonly object _lock = new object();

    public PoolStore(IAppPaths paths, ILogger<PoolStore> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        _poolsPath = Path.Combine(paths.AppDataDir, "pools.json");
        _vmsPath = Path.Combine(paths.AppDataDir, "pool-vms.json");
        _logger = logger;
    }

    public List<PoolDefinition> GetPools()
    {
        lock (_lock)
        {
            return Load<PoolDefinition>(_poolsPath);
        }
    }

    public PoolDefinition? GetPool(string id)
    {
        lock (_lock)
        {
            return Load<PoolDefinition>(_poolsPath)
                .Find(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void UpsertPool(PoolDefinition pool)
    {
        ArgumentNullException.ThrowIfNull(pool);
        lock (_lock)
        {
            List<PoolDefinition> all = Load<PoolDefinition>(_poolsPath);
            all.RemoveAll(p => string.Equals(p.Id, pool.Id, StringComparison.OrdinalIgnoreCase));
            all.Add(pool);
            Save(_poolsPath, all);
        }
    }

    public bool RemovePool(string id)
    {
        lock (_lock)
        {
            List<PoolDefinition> all = Load<PoolDefinition>(_poolsPath);
            int removed = all.RemoveAll(p =>
                string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)
            );
            if (removed > 0)
                Save(_poolsPath, all);
            return removed > 0;
        }
    }

    public List<PoolVmInfo> GetVms(string? poolId = null)
    {
        lock (_lock)
        {
            List<PoolVmInfo> all = Load<PoolVmInfo>(_vmsPath);
            return poolId == null
                ? all
                : all.Where(v =>
                        string.Equals(v.PoolId, poolId, StringComparison.OrdinalIgnoreCase)
                    )
                    .ToList();
        }
    }

    /// <summary>Applies a change to the VM list under the store lock and persists the result.</summary>
    public T MutateVms<T>(Func<List<PoolVmInfo>, T> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_lock)
        {
            List<PoolVmInfo> all = Load<PoolVmInfo>(_vmsPath);
            T result = change(all);
            Save(_vmsPath, all);
            return result;
        }
    }

    private List<T> Load<T>(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path)) ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load {Path}", path);
        }
        return [];
    }

    private void Save<T>(string path, List<T> items)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tempPath = path + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(items, WriteOptions));
            AtomicFile.Replace(tempPath, path);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save {Path}", path);
        }
    }
}
