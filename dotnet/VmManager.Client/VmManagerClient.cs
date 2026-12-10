using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;

namespace VmManager.Client;

/// <summary>Creates the WebSocket used by tunnels. Replace it to plug in a custom transport.</summary>
public delegate Task<WebSocket> WebSocketConnector(
    Uri uri,
    AuthenticationHeaderValue? authorization,
    CancellationToken cancellationToken
);

public sealed class VmManagerClientOptions
{
    /// <summary>Base address of the agent, for example <c>https://vmmanager.example.com:18275/</c>.</summary>
    public Uri? BaseAddress { get; set; }

    /// <summary>Bearer token (<c>vmm_...</c>). Takes precedence over user name and password.</summary>
    public string? Token { get; set; }

    public string? Username { get; set; }
    public string? Password { get; set; }
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Skips TLS certificate validation (self-signed lab certificates). Only used when the client creates its own HttpClient.</summary>
    public bool AcceptAnyCertificate { get; set; }

    public WebSocketConnector? WebSocketConnector { get; set; }
}

/// <summary>
/// Typed client for the VmManager agent REST API. Use <see cref="Environments"/>, <see cref="Vms"/>,
/// <see cref="Guest"/>, <see cref="Pools"/> and the other sub-clients.
/// </summary>
public sealed class VmManagerClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "S4830",
        Justification = "Opt-in for self-signed lab certificates; off by default."
    )]
    public VmManagerClient(VmManagerClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.BaseAddress == null)
            throw new ArgumentException("BaseAddress is required.", nameof(options));

        HttpClientHandler handler = new HttpClientHandler();
        if (options.AcceptAnyCertificate)
            handler.ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;

        _http = new HttpClient(handler)
        {
            BaseAddress = options.BaseAddress,
            Timeout = options.Timeout,
        };
        _ownsHttpClient = true;
        Authorization = BuildAuthorization(options);
        _http.DefaultRequestHeaders.Authorization = Authorization;

        Transport = new ApiTransport(_http);
        Options = options;
        Initialize();
    }

    /// <summary>Wraps an existing <see cref="HttpClient"/> (its BaseAddress must be set).</summary>
    public VmManagerClient(HttpClient http, VmManagerClientOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (http.BaseAddress == null)
            throw new ArgumentException("The HttpClient needs a BaseAddress.", nameof(http));

        _http = http;
        _ownsHttpClient = false;
        Options = options ?? new VmManagerClientOptions();
        Authorization = BuildAuthorization(Options);
        if (Authorization != null)
            _http.DefaultRequestHeaders.Authorization = Authorization;
        else
            Authorization = _http.DefaultRequestHeaders.Authorization;

        Transport = new ApiTransport(_http);
        Initialize();
    }

    internal ApiTransport Transport { get; }
    internal VmManagerClientOptions Options { get; }
    internal AuthenticationHeaderValue? Authorization { get; }
    internal Uri BaseAddress => _http.BaseAddress!;

    public AuthApi Auth { get; private set; } = null!;
    public TokensApi Tokens { get; private set; } = null!;
    public VmsApi Vms { get; private set; } = null!;
    public SnapshotsApi Snapshots { get; private set; } = null!;
    public TemplatesApi Templates { get; private set; } = null!;
    public TasksApi Tasks { get; private set; } = null!;
    public EnvironmentsApi Environments { get; private set; } = null!;
    public PoolsApi Pools { get; private set; } = null!;
    public GuestApi Guest { get; private set; } = null!;
    public TunnelApi Tunnel { get; private set; } = null!;
    public EventsApi Events { get; private set; } = null!;
    public ProfilesApi Profiles { get; private set; } = null!;
    public WebhooksApi Webhooks { get; private set; } = null!;

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
    }

    private void Initialize()
    {
        Auth = new AuthApi(Transport);
        Tokens = new TokensApi(Transport);
        Tasks = new TasksApi(Transport);
        Vms = new VmsApi(Transport);
        Snapshots = new SnapshotsApi(Transport);
        Templates = new TemplatesApi(Transport);
        Environments = new EnvironmentsApi(Transport);
        Pools = new PoolsApi(Transport);
        Guest = new GuestApi(Transport);
        Tunnel = new TunnelApi(this);
        Events = new EventsApi(Transport);
        Profiles = new ProfilesApi(Transport);
        Webhooks = new WebhooksApi(Transport);
    }

    private static AuthenticationHeaderValue? BuildAuthorization(VmManagerClientOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Token))
            return new AuthenticationHeaderValue("Bearer", options.Token);

        if (!string.IsNullOrEmpty(options.Username))
        {
            string credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{options.Username}:{options.Password}")
            );
            return new AuthenticationHeaderValue("Basic", credentials);
        }

        return null;
    }
}
