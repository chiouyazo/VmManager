using System.Text.Json;

namespace VmManager.Agent.Features.Rdp;

/// <summary>Persists admin-defined RDP shell profiles in shell-profiles.json.</summary>
public sealed class ShellProfileStore
{
    private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly ILogger<ShellProfileStore> _logger;
    private readonly object _lock = new object();

    public ShellProfileStore(IAppPaths paths, ILogger<ShellProfileStore> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        _path = Path.Combine(paths.AppDataDir, "shell-profiles.json");
        _logger = logger;
    }

    public List<ShellProfile> GetAll()
    {
        lock (_lock)
        {
            return Load();
        }
    }

    public ShellProfile? Get(string id)
    {
        lock (_lock)
        {
            return Load().Find(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void Upsert(ShellProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock (_lock)
        {
            List<ShellProfile> all = Load();
            all.RemoveAll(p => string.Equals(p.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
            all.Add(profile);
            Save(all);
        }
    }

    public bool Remove(string id)
    {
        lock (_lock)
        {
            List<ShellProfile> all = Load();
            int removed = all.RemoveAll(p =>
                string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)
            );
            if (removed > 0)
                Save(all);
            return removed > 0;
        }
    }

    private List<ShellProfile> Load()
    {
        try
        {
            if (File.Exists(_path))
                return JsonSerializer.Deserialize<List<ShellProfile>>(File.ReadAllText(_path))
                    ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load shell profiles from {Path}", _path);
        }
        return [];
    }

    private void Save(List<ShellProfile> profiles)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string tempPath = _path + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(profiles, WriteOptions));
        AtomicFile.Replace(tempPath, _path);
    }
}
