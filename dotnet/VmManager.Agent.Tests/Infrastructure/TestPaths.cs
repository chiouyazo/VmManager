using VmManager.Contracts.Interfaces;

namespace VmManager.Agent.Tests;

/// <summary>IAppPaths rooted at a throwaway temp directory.</summary>
public sealed class TestPaths : IAppPaths, IDisposable
{
    public TestPaths()
    {
        AppDataDir = Path.Combine(Path.GetTempPath(), "vmm_unit_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(AppDataDir);
    }

    public string AppDataDir { get; }
    public string SettingsPath => Path.Combine(AppDataDir, "settings.json");
    public string ManagedVmsPath => Path.Combine(AppDataDir, "managed-vms.json");
    public string NotesPath => Path.Combine(AppDataDir, "vm-notes.json");
    public string LogDir => Path.Combine(AppDataDir, "Logs");
    public string PendingCleanupPath => Path.Combine(AppDataDir, "pending-cleanup.json");
    public string ManagedNetworksPath => Path.Combine(AppDataDir, "managed-networks.json");
    public string UsersPath => Path.Combine(AppDataDir, "users.json");
    public string VmOwnersPath => Path.Combine(AppDataDir, "vm-owners.json");
    public string VmSharesPath => Path.Combine(AppDataDir, "vm-shares.json");
    public string EnvironmentsPath => Path.Combine(AppDataDir, "environments.json");

    public void Dispose()
    {
        try
        {
            Directory.Delete(AppDataDir, true);
        }
        catch (IOException)
        {
            // Best effort cleanup of the temp directory.
        }
    }
}
