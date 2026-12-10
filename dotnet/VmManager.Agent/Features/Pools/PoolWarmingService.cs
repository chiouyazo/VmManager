namespace VmManager.Agent.Features.Pools;

/// <summary>Keeps every pool at its target size of ready VMs.</summary>
public sealed class PoolWarmingService : BackgroundService
{
    private readonly PoolService _pools;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PoolWarmingService> _logger;

    public PoolWarmingService(
        PoolService pools,
        IConfiguration configuration,
        ILogger<PoolWarmingService> logger
    )
    {
        ArgumentNullException.ThrowIfNull(pools);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(logger);
        _pools = pools;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int seconds = Math.Max(1, _configuration.GetValue("VmManager:PoolPollSeconds", 15));
        TimeSpan interval = TimeSpan.FromSeconds(seconds);

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await _pools.ReplenishAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Pool replenish pass failed");
                }

                await _pools.WaitForWorkAsync(interval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }
}
