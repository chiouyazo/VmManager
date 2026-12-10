namespace VmManager.Agent.Services;

public class AppPaths : IAppPaths
{
    public const string DataDirEnvironmentVariable = "VMMANAGER_DATA_DIR";

    public static string DefaultDataDir =>
        Environment.GetEnvironmentVariable(DataDirEnvironmentVariable) is { Length: > 0 } overridden
            ? overridden
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VmManager"
            );

    public string AppDataDir { get; } = DefaultDataDir;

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
}
