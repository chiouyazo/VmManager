namespace VmManager.Contracts.Models;

public class AppSettings
{
    public List<FeedConfiguration> Feeds { get; set; } = new List<FeedConfiguration>();
    public bool HasCompletedSetup { get; set; }

    public string LocalVmPath { get; set; } =
        OperatingSystem.IsWindows() ? @"C:\VMs" : "/var/lib/vmmanager";
    public int DefaultMemoryMb { get; set; } = 4096;
    public int DefaultCpuCount { get; set; } = 4;

    public string DefaultLocale { get; set; } = "";
    public string DefaultKeyboardLayout { get; set; } = "";
    public string DefaultTimezone { get; set; } = "";
    public bool ApplyLocaleOnCreate { get; set; }

    public string DefaultVmUsername { get; set; } = "Administrator";
    public string DefaultVmPassword { get; set; } = "Admin123!";
    public string RdpDomainSuffix { get; set; } = "";

    public string VmBackend { get; set; } = "HyperV";

    public bool RenameComputerToVmName { get; set; } = true;
    public string PostCreationScript { get; set; } = "";
    public string PostStartupScript { get; set; } = "";

    public bool AutoCleanupUnusedNetworks { get; set; } = true;

    public ProxmoxSettings? Proxmox { get; set; }

    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; } = 587;
    public string SmtpUsername { get; set; } = "";
    public string SmtpPassword { get; set; } = "";
    public string SmtpFromAddress { get; set; } = "";
    public bool SmtpUseTls { get; set; } = true;
    public bool SmtpEnabled { get; set; }

    public int MaxTotalVms { get; set; }
    public int DefaultUserMaxVms { get; set; }

    public int StaleVmReminderDays { get; set; }

    public int DefaultEnvTtlMinutes { get; set; } = 1440;
    public int MaxEnvTtlMinutes { get; set; } = 4320;
    public int EnvExpiryWarnLeadMinutes { get; set; } = 120;
    public int EnvCleanupIntervalMinutes { get; set; } = 15;
    public string DevEphemeralFeed { get; set; } = "";

    public bool TunnelRegisteredEndpointsOnly { get; set; }
    public string EnvRecoveryMode { get; set; } = "MarkFailed";

    public MonitoringSettings? Monitoring { get; set; }

    public SecuritySettings? Security { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public SecuritySettings EffectiveSecurity => Security ?? new SecuritySettings();
}
