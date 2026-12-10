using System.Text.Json;

namespace VmManager.Agent.Features.Environments;

/// <summary>
/// Keeps the provisioning request of an environment on disk until it is ready, so an
/// interrupted provisioning (agent restart) can be resumed.
/// </summary>
public sealed class EnvironmentRequestStore
{
    private readonly string _directory;
    private readonly ILogger<EnvironmentRequestStore> _logger;

    public EnvironmentRequestStore(IAppPaths paths, ILogger<EnvironmentRequestStore> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        _directory = Path.Combine(paths.AppDataDir, "environment-requests");
        _logger = logger;
    }

    public void Save(string key, EnvironmentProvisionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            Directory.CreateDirectory(_directory);
            string path = PathFor(key);
            string tempPath = path + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(request));
            AtomicFile.Replace(tempPath, path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not persist provisioning request for {Key}", key);
        }
    }

    public EnvironmentProvisionRequest? Load(string key)
    {
        try
        {
            string path = PathFor(key);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<EnvironmentProvisionRequest>(File.ReadAllText(path))
                : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read provisioning request for {Key}", key);
            return null;
        }
    }

    public void Remove(string key)
    {
        try
        {
            string path = PathFor(key);
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove provisioning request for {Key}", key);
        }
    }

    private string PathFor(string key) =>
        Path.Combine(_directory, EnvironmentService.SanitizeVmName(key) + ".json");
}
