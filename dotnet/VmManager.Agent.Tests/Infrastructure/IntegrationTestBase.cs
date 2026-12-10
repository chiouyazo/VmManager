using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using VmManager.Agent.Services;
using VmManager.Client;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Infrastructure;

[Collection(AgentCollection.Name)]
public abstract class IntegrationTestBase : IDisposable
{
    private readonly List<IDisposable> _disposables = [];

    protected IntegrationTestBase(AgentFixture fixture)
    {
        Fx = fixture;
        Admin = Track(fixture.CreateClient());
    }

    protected AgentFixture Fx { get; }
    protected VmManagerClient Admin { get; }

    protected static readonly JsonSerializerOptions Json = new JsonSerializerOptions(
        JsonSerializerDefaults.Web
    );

    public void Dispose()
    {
        foreach (IDisposable disposable in _disposables)
            disposable.Dispose();
        GC.SuppressFinalize(this);
    }

    protected T Track<T>(T disposable)
        where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    protected HttpClient Http(string? user = null, string? bearer = null) =>
        Track(Fx.CreateHttp(user, null, bearer));

    protected VmManagerClient ClientFor(string user) => Track(Fx.CreateClient(user));

    protected VmManagerClient ClientWithToken(string token) => Track(Fx.CreateClient(null, token));

    protected string NewUser(params string[] permissions) => Fx.CreateUser(null, permissions);

    protected static async Task<HttpResponseMessage> SendJsonAsync(
        HttpClient http,
        HttpMethod method,
        string url,
        object? body = null
    )
    {
        using HttpRequestMessage request = new HttpRequestMessage(method, url);
        if (body != null)
            request.Content = JsonContent.Create(body, body.GetType(), null, Json);
        return await http.SendAsync(request);
    }

    protected static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>(Json))!;

    protected async Task<string> CreateTokenAsync(
        string? user,
        IEnumerable<string>? scopes = null,
        ApiTokenKind kind = ApiTokenKind.Personal,
        bool canSetOwner = false
    )
    {
        VmManagerClient client = user == null ? Admin : ClientFor(user);
        CreateApiTokenResponse created = await client.Tokens.CreateAsync(
            new CreateApiTokenRequest
            {
                Name = "test-" + Guid.NewGuid().ToString("N")[..6],
                Kind = kind,
                Scopes = [.. scopes ?? []],
                CanSetOwner = canSetOwner,
            }
        );
        return created.Token;
    }

    /// <summary>Creates a VM through the template API so tests get a private, mutable VM.</summary>
    protected async Task<string> CreateVmAsync(
        string? owner = null,
        Dictionary<string, string>? labels = null,
        int? ttlMinutes = null
    )
    {
        string templateName = await EnsureTemplateAsync();
        string name = Fx.UniqueName("vm");
        TaskAccepted accepted = await Admin.Templates.CreateVmAsync(
            templateName,
            new CreateVmFromTemplateRequest
            {
                Name = name,
                Owner = owner,
                Labels = labels ?? [],
                TtlMinutes = ttlMinutes,
                Start = true,
            }
        );
        await Admin.Tasks.WaitAsync(
            accepted.TaskId,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(100)
        );
        return name;
    }

    private static readonly SemaphoreSlim TemplateGate = new SemaphoreSlim(1, 1);
    private static string? _templateName;

    protected async Task<string> EnsureTemplateAsync()
    {
        await TemplateGate.WaitAsync();
        try
        {
            if (_templateName != null)
                return _templateName;

            string name = "base-template";
            TaskAccepted accepted = await Admin.Templates.CreateAsync(
                new CreateTemplateRequest
                {
                    SourceVm = "Dev-Win11",
                    Name = name,
                    Description = "test",
                }
            );
            await Admin.Tasks.WaitAsync(
                accepted.TaskId,
                TimeSpan.FromSeconds(30),
                TimeSpan.FromMilliseconds(100)
            );
            _templateName = name;
            return name;
        }
        finally
        {
            TemplateGate.Release();
        }
    }

    protected async Task<EnvironmentView> ProvisionAsync(
        VmManagerClient client,
        string? key = null,
        Action<EnvironmentProvisionRequest>? configure = null
    )
    {
        EnvironmentProvisionRequest request = new EnvironmentProvisionRequest
        {
            Key = key ?? Fx.UniqueName("env"),
            MemoryMb = 2048,
            CpuCount = 2,
        };
        configure?.Invoke(request);
        return await client.Environments.ProvisionAndWaitAsync(request, TimeSpan.FromSeconds(60));
    }

    protected static async Task<HttpStatusCode> StatusOfAsync(Func<Task> action)
    {
        try
        {
            await action();
            return HttpStatusCode.OK;
        }
        catch (VmManagerApiException ex)
        {
            return ex.StatusCode;
        }
    }

    protected T Resolve<T>()
        where T : notnull => Fx.Get<T>();

    protected SettingsServiceScope ChangeSettings(Action<AppSettings> change) =>
        new SettingsServiceScope(Fx.Get<VmManager.Catalog.Shared.SettingsService>(), change);

    protected sealed class SettingsServiceScope : IDisposable
    {
        private readonly VmManager.Catalog.Shared.SettingsService _service;
        private readonly AppSettings _original;

        public SettingsServiceScope(
            VmManager.Catalog.Shared.SettingsService service,
            Action<AppSettings> change
        )
        {
            _service = service;
            _original = service.Load();
            AppSettings modified = service.Load();
            change(modified);
            service.Save(modified);
        }

        public void Dispose() => _service.Save(_original);
    }
}
