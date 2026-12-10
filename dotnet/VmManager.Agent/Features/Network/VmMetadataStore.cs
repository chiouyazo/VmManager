using System.Text.Json;

namespace VmManager.Agent.Features.Network;

/// <summary>Labels, expiry and named endpoints of every VM, persisted in vm-metadata.json.</summary>
public sealed class VmMetadataStore
{
    private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly ILogger<VmMetadataStore> _logger;
    private readonly object _lock = new object();
    private readonly Dictionary<string, VmMetadata> _entries;

    public VmMetadataStore(IAppPaths paths, ILogger<VmMetadataStore> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        _path = Path.Combine(paths.AppDataDir, "vm-metadata.json");
        _logger = logger;
        _entries = Load();
    }

    public VmMetadata Get(string vmName)
    {
        lock (_lock)
        {
            return _entries.TryGetValue(vmName, out VmMetadata? found)
                ? Clone(found)
                : new VmMetadata();
        }
    }

    public Dictionary<string, VmMetadata> GetAll()
    {
        lock (_lock)
        {
            return _entries.ToDictionary(
                kv => kv.Key,
                kv => Clone(kv.Value),
                StringComparer.OrdinalIgnoreCase
            );
        }
    }

    public VmMetadata Update(string vmName, Action<VmMetadata> change)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vmName);
        ArgumentNullException.ThrowIfNull(change);

        lock (_lock)
        {
            VmMetadata entry = _entries.TryGetValue(vmName, out VmMetadata? found)
                ? found
                : new VmMetadata();
            change(entry);
            if (IsEmpty(entry))
                _entries.Remove(vmName);
            else
                _entries[vmName] = entry;
            Save();
            return Clone(entry);
        }
    }

    public void Remove(string vmName)
    {
        lock (_lock)
        {
            if (_entries.Remove(vmName))
                Save();
        }
    }

    public void Rename(string oldName, string newName)
    {
        lock (_lock)
        {
            if (_entries.Remove(oldName, out VmMetadata? entry))
            {
                _entries[newName] = entry;
                Save();
            }
        }
    }

    public List<string> GetExpired(DateTime nowUtc)
    {
        lock (_lock)
        {
            return _entries
                .Where(kv => kv.Value.ExpiresAt is { } expires && expires <= nowUtc)
                .Select(kv => kv.Key)
                .ToList();
        }
    }

    private static bool IsEmpty(VmMetadata entry) =>
        entry.Labels.Count == 0
        && entry.ExpiresAt == null
        && entry.Endpoints.Count == 0
        && string.IsNullOrEmpty(entry.CreatedBy);

    private static VmMetadata Clone(VmMetadata source) =>
        new VmMetadata
        {
            Labels = new Dictionary<string, string>(
                source.Labels,
                StringComparer.OrdinalIgnoreCase
            ),
            ExpiresAt = source.ExpiresAt,
            CreatedBy = source.CreatedBy,
            Endpoints =
            [
                .. source.Endpoints.Select(e => new VmEndpoint
                {
                    Name = e.Name,
                    Port = e.Port,
                    Protocol = e.Protocol,
                    Description = e.Description,
                }),
            ],
        };

    private Dictionary<string, VmMetadata> Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                Dictionary<string, VmMetadata>? loaded = JsonSerializer.Deserialize<
                    Dictionary<string, VmMetadata>
                >(File.ReadAllText(_path));
                if (loaded != null)
                {
                    foreach (VmMetadata entry in loaded.Values)
                    {
                        entry.Labels = new Dictionary<string, string>(
                            entry.Labels,
                            StringComparer.OrdinalIgnoreCase
                        );
                    }
                    return new Dictionary<string, VmMetadata>(
                        loaded,
                        StringComparer.OrdinalIgnoreCase
                    );
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load VM metadata from {Path}", _path);
        }
        return new Dictionary<string, VmMetadata>(StringComparer.OrdinalIgnoreCase);
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string tempPath = _path + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(_entries, WriteOptions));
            AtomicFile.Replace(tempPath, _path);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save VM metadata to {Path}", _path);
        }
    }
}
