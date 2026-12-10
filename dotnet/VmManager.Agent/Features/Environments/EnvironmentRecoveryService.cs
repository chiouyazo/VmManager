namespace VmManager.Agent.Features.Environments;

/// <summary>
/// At startup, deals with environments that were still provisioning when the agent stopped,
/// according to the <c>EnvRecoveryMode</c> setting (MarkFailed, Resume or Cleanup).
/// </summary>
public sealed class EnvironmentRecoveryService : IHostedService
{
    private readonly EnvironmentService _environments;
    private readonly ILogger<EnvironmentRecoveryService> _logger;

    public EnvironmentRecoveryService(
        EnvironmentService environments,
        ILogger<EnvironmentRecoveryService> logger
    )
    {
        ArgumentNullException.ThrowIfNull(environments);
        ArgumentNullException.ThrowIfNull(logger);
        _environments = environments;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            int handled = await _environments.RecoverInterruptedAsync();
            if (handled > 0)
                _logger.LogInformation("Recovered {Count} interrupted environment(s)", handled);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Environment recovery failed");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
