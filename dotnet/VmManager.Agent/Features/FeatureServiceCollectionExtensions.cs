namespace VmManager.Agent.Features;

public static class FeatureServiceCollectionExtensions
{
    public static IServiceCollection AddFeatureServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(TimeProvider.System);
        services
            .AddHttpClient("webhooks", client => client.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                SettingsService settings = sp.GetRequiredService<SettingsService>();
                return new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseProxy = false,
                    ConnectCallback = (context, ct) =>
                        OutboundAddressPolicy.ConnectAsync(
                            context,
                            settings.Load().EffectiveSecurity.AllowPrivateWebhookTargets,
                            ct
                        ),
                };
            });
        services.AddSingleton<SecretProtector>();

        services.AddSingleton<ApiTokenStore>();
        services.AddSingleton<ApiTokenService>();

        services.AddSingleton<EventBus>();
        services.AddSingleton<VmEventPublisher>();
        services.AddSingleton<EventVisibility>();
        services.AddSingleton<WebhookStore>();
        services.AddHostedService<WebhookDispatcher>();
        services.AddHostedService<VmStateWatcherService>();

        services.AddSingleton<VmMetadataStore>();
        services.AddSingleton<VmMetadataService>();
        services.AddSingleton<VmQueryService>();
        services.AddSingleton<VmDeletionService>();
        services.AddHostedService<VmExpiryService>();

        services.AddSingleton<GuestCredentialResolver>();
        services.AddSingleton<GuestShellSelector>();
        services.AddSingleton<GuestExecManager>();
        services.AddSingleton<GuestLimits>();

        services.AddSingleton<TemplateService>();

        services.AddSingleton<ShellProfileStore>();
        services.AddSingleton<ShellProfileService>();
        services.AddSingleton<RdpTargetResolver>();
        services.AddSingleton<RdpTicketStore>();

        services.AddSingleton<PoolStore>();
        services.AddSingleton<PoolService>();
        services.AddHostedService<PoolWarmingService>();

        services.AddSingleton<TunnelService>();

        services.AddSingleton<EnvironmentRequestStore>();
        services.AddHostedService<EnvironmentRecoveryService>();

        return services;
    }
}
