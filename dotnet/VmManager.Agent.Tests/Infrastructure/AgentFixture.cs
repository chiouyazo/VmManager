using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using VmManager.Agent.Features.Guest;
using VmManager.Agent.Services;
using VmManager.Agent.Services.Rdp.WebTunnel;
using VmManager.Client;
using VmManager.Contracts.Interfaces;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Infrastructure;

public sealed class TestIpResolver : IVmIpResolver
{
    private readonly ConcurrentDictionary<string, string> _ips = new ConcurrentDictionary<
        string,
        string
    >(StringComparer.OrdinalIgnoreCase);

    public void Set(string vmName, string ip) => _ips[vmName] = ip;

    public Task<string?> ResolveIpAsync(
        string vmName,
        CancellationToken cancellationToken = default
    ) => Task.FromResult<string?>(_ips.GetValueOrDefault(vmName, "127.0.0.1"));
}

[CollectionDefinition(Name)]
public sealed class AgentCollection : ICollectionFixture<AgentFixture>
{
    public const string Name = "agent";
}

/// <summary>Starts the real agent in-process with the Fake backend and an isolated data directory.</summary>
public sealed class AgentFixture : IAsyncLifetime
{
    public const string AdminUser = "admin";
    public const string AdminPassword = "Adm1n-test-pw!";
    public const string UserPassword = "User-test-pw1!";

    private WebApplicationFactory<Program>? _factory;

    public string DataDir { get; } =
        Path.Combine(Path.GetTempPath(), "vmm_agent_tests_" + Guid.NewGuid().ToString("N"));

    public TestIpResolver Ips { get; } = new TestIpResolver();

    public SwitchableGuacOptions Guac => Get<SwitchableGuacOptions>();

    public WebApplicationFactory<Program> Factory =>
        _factory ?? throw new InvalidOperationException("Fixture not initialised.");

    public IServiceProvider Services => Factory.Services;

    public T Get<T>()
        where T : notnull => Services.GetRequiredService<T>();

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(DataDir);
        string vmPath = Path.Combine(DataDir, "vms");
        Directory.CreateDirectory(Path.Combine(vmPath, "extracted", "test-image"));

        AppSettings settings = new AppSettings
        {
            VmBackend = "Fake",
            HasCompletedSetup = true,
            LocalVmPath = vmPath,
            DefaultVmUsername = "tester",
            DefaultVmPassword = "pw",
            RenameComputerToVmName = false,
            Security = new SecuritySettings
            {
                AllowLoopbackGuests = true,
                AllowPrivateWebhookTargets = true,
                MaxFailedLogins = 0,
            },
        };
        await File.WriteAllTextAsync(
            Path.Combine(DataDir, "settings.json"),
            System.Text.Json.JsonSerializer.Serialize(settings)
        );

        Environment.SetEnvironmentVariable(AppPaths.DataDirEnvironmentVariable, DataDir);
        Environment.SetEnvironmentVariable("VmManager__RdpProxyPort", "0");
        Environment.SetEnvironmentVariable("VmManager__FakeDelayScale", "0");
        Environment.SetEnvironmentVariable("VmManager__PoolPollSeconds", "1");
        Environment.SetEnvironmentVariable("VmManager__EventPollSeconds", "1");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IVmIpResolver>();
                services.AddSingleton<IVmIpResolver>(Ips);
                services.AddSingleton<SwitchableGuacOptions>(provider => new SwitchableGuacOptions(
                    provider
                        .GetRequiredService<IConfiguration>()
                        .GetSection(GuacOptions.SectionName)
                        .Get<GuacOptions>()
                    ?? new GuacOptions()
                ));
                services.RemoveAll<IOptionsMonitor<GuacOptions>>();
                services.AddSingleton<IOptionsMonitor<GuacOptions>>(provider =>
                    provider.GetRequiredService<SwitchableGuacOptions>()
                );
                services.RemoveAll<IGuestShell>();
                services.AddSingleton<IGuestShell>(new LocalProcessGuestShell());
            })
        );

        _ = _factory.CreateClient();
        Get<UserService>().ChangePassword(AdminUser, AdminPassword);
    }

    public Task DisposeAsync()
    {
        _factory?.Dispose();
        try
        {
            Directory.Delete(DataDir, true);
        }
        catch (IOException)
        {
            // Best effort cleanup of the temp directory.
        }
        return Task.CompletedTask;
    }

    public string UniqueName(string prefix) => $"{prefix}-{Guid.NewGuid().ToString("N")[..8]}";

    public string CreateUser(
        string? name = null,
        IEnumerable<string>? permissions = null,
        bool admin = false
    )
    {
        string user = name ?? $"{Guid.NewGuid().ToString("N")[..8]}@example.com";
        UserService users = Get<UserService>();
        users.CreateUser(user, UserPassword, [.. permissions ?? []], admin);
        users.ChangePassword(user, UserPassword);
        return user;
    }

    public HttpClient CreateHttp(
        string? user = null,
        string? password = null,
        string? bearer = null
    )
    {
        HttpClient http = Factory.CreateClient();
        if (bearer != null)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                bearer
            );
        }
        else
        {
            string name = user ?? AdminUser;
            string pw = password ?? (user == null ? AdminPassword : UserPassword);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{name}:{pw}"))
            );
        }
        return http;
    }

    public VmManagerClient CreateClient(string? user = null, string? bearer = null)
    {
        HttpClient http = CreateHttp(user, null, bearer);
        VmManagerClientOptions options = new VmManagerClientOptions
        {
            WebSocketConnector = ConnectWebSocketAsync,
        };
        if (bearer != null)
            options.Token = bearer;
        return new VmManagerClient(http, options);
    }

    public async Task<WebSocket> ConnectWebSocketAsync(
        Uri uri,
        AuthenticationHeaderValue? authorization,
        CancellationToken cancellationToken
    )
    {
        WebSocketClient client = Factory.Server.CreateWebSocketClient();
        if (authorization != null)
            client.ConfigureRequest = request =>
                request.Headers.Authorization = authorization.ToString();
        return await client.ConnectAsync(uri, cancellationToken);
    }

    public static async Task UntilAsync(
        Func<Task<bool>> condition,
        int seconds = 20,
        string? message = null
    )
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
                return;
            await Task.Delay(100);
        }
        throw new TimeoutException(message ?? "Condition was not met in time.");
    }
}
