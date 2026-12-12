using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace VmManager.Agent.Services.Rdp.WebTunnel;

public sealed class GuacdContainerService : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

    private readonly IOptionsMonitor<GuacOptions> _options;
    private readonly ILogger<GuacdContainerService> _logger;

    public GuacdContainerService(
        IOptionsMonitor<GuacOptions> options,
        ILogger<GuacdContainerService> logger
    )
    {
        _options = options;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.CurrentValue.Mode != GuacdMode.Container)
            return;

        using PeriodicTimer timer = new PeriodicTimer(CheckInterval);
        do
        {
            try
            {
                await EnsureRunningAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "guacd container check failed");
            }
        } while (await WaitAsync(timer, stoppingToken));
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        GuacOptions options = _options.CurrentValue;
        if (options.Mode != GuacdMode.Container)
            return;

        try
        {
            await RunAsync(
                options.Container.Runtime,
                GuacdContainerCommand.Stop(options.Container),
                cancellationToken
            );
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Could not stop the guacd container");
        }
    }

    private async Task EnsureRunningAsync(CancellationToken cancellationToken)
    {
        GuacOptions options = _options.CurrentValue;
        GuacdContainerOptions container = options.Container;

        (int exitCode, string output) = await RunAsync(
            container.Runtime,
            GuacdContainerCommand.IsRunning(container),
            cancellationToken
        );
        if (exitCode == 0 && output.Trim() == "true")
            return;

        await RunAsync(
            container.Runtime,
            GuacdContainerCommand.Remove(container),
            cancellationToken
        );
        (int runExitCode, string runOutput) = await RunAsync(
            container.Runtime,
            GuacdContainerCommand.Run(options),
            cancellationToken
        );

        if (runExitCode == 0)
            _logger.LogInformation(
                "Started guacd container {Name} from {Image}",
                container.Name,
                container.Image
            );
        else
            _logger.LogError(
                "Could not start guacd container {Name}: {Output}",
                container.Name,
                runOutput.Trim()
            );
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(
        string runtime,
        List<string> arguments,
        CancellationToken cancellationToken
    )
    {
        ProcessStartInfo startInfo = new ProcessStartInfo(runtime)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using Process process = Process.Start(startInfo)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return (process.ExitCode, await output + await error);
    }

    private static async Task<bool> WaitAsync(
        PeriodicTimer timer,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await timer.WaitForNextTickAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
