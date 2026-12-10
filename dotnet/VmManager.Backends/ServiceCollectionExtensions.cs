using Microsoft.Extensions.DependencyInjection;
using VmManager.Backends.HyperV;
using VmManager.Backends.Kvm;
using VmManager.Backends.Proxmox;
using VmManager.Backends.Shared;
using VmManager.Contracts.Interfaces;

namespace VmManager.Backends;

public static class BackendServiceCollectionExtensions
{
    public static IServiceCollection AddBackendServices(
        this IServiceCollection services,
        string? backendOverride = null
    )
    {
        if (string.Equals(backendOverride, "Fake", StringComparison.OrdinalIgnoreCase))
        {
            // No-op: FakeVmBackend registered in Agent project
            services.AddSingleton<IMetricsProvider, NullMetricsProvider>();
        }
        else if (string.Equals(backendOverride, "Proxmox", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<ShellRunner>();
            services.AddSingleton<ProxmoxVmService>();
            services.AddSingleton<ProxmoxSnapshotService>();
            services.AddSingleton<ProxmoxImportService>();
            services.AddSingleton<ProxmoxNetworkService>();
            services.AddSingleton<INetworkService>(sp =>
                sp.GetRequiredService<ProxmoxNetworkService>()
            );
            services.AddSingleton<ProxmoxPreflightService>();
            services.AddSingleton<IPreflightService>(sp =>
                sp.GetRequiredService<ProxmoxPreflightService>()
            );
            services.AddSingleton<ProxmoxService>();
            services.AddSingleton<IVmBackend>(sp => sp.GetRequiredService<ProxmoxService>());
            services.AddSingleton<ProxmoxMetricsProvider>();
            services.AddSingleton<IMetricsProvider>(sp =>
                sp.GetRequiredService<ProxmoxMetricsProvider>()
            );
            services.AddSingleton<ITemplateBackend, ProxmoxTemplateBackend>();
            services.AddSingleton<ProxmoxGuestAgentClient>();
        }
        else if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<PowerShellRunner>();
            services.AddSingleton<HyperVWmiHelper>();
            services.AddSingleton<HyperVVmService>();
            services.AddSingleton<HyperVSnapshotService>();
            services.AddSingleton<HyperVImportService>();
            services.AddSingleton<HyperVNetworkService>();
            services.AddSingleton<INetworkService>(sp =>
                sp.GetRequiredService<HyperVNetworkService>()
            );
            services.AddSingleton<HyperVPreflightService>();
            services.AddSingleton<IPreflightService>(sp =>
                sp.GetRequiredService<HyperVPreflightService>()
            );
            services.AddSingleton<HyperVService>();
            services.AddSingleton<IVmBackend>(sp => sp.GetRequiredService<HyperVService>());
            services.AddSingleton<HyperVMetricsProvider>();
            services.AddSingleton<IMetricsProvider>(sp =>
                sp.GetRequiredService<HyperVMetricsProvider>()
            );
            services.AddSingleton<ITemplateBackend, UnsupportedTemplateBackend>();
        }
        else if (OperatingSystem.IsLinux())
        {
            services.AddSingleton<ShellRunner>();
            services.AddSingleton<KvmVmService>();
            services.AddSingleton<KvmSnapshotService>();
            services.AddSingleton<KvmImportService>();
            services.AddSingleton<KvmNetworkService>();
            services.AddSingleton<INetworkService>(sp =>
                sp.GetRequiredService<KvmNetworkService>()
            );
            services.AddSingleton<KvmPreflightService>();
            services.AddSingleton<IPreflightService>(sp =>
                sp.GetRequiredService<KvmPreflightService>()
            );
            services.AddSingleton<KvmService>();
            services.AddSingleton<IVmBackend>(sp => sp.GetRequiredService<KvmService>());
            services.AddSingleton<KvmMetricsProvider>();
            services.AddSingleton<IMetricsProvider>(sp =>
                sp.GetRequiredService<KvmMetricsProvider>()
            );
            services.AddSingleton<ITemplateBackend, UnsupportedTemplateBackend>();
        }

        return services;
    }
}
