using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace VmManager.Agent.Features.Events;

public sealed class WebhookRecord
{
    public WebhookSubscription Subscription { get; set; } = new WebhookSubscription();
    public string Secret { get; set; } = "";
    public bool OwnerSeesAllEvents { get; set; }
}

public sealed class WebhookStore
{
    public const int MaxConsecutiveFailures = 10;

    private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly ILogger<WebhookStore> _logger;
    private readonly object _lock = new object();
    private readonly List<WebhookRecord> _records;

    private readonly SecretProtector _protector;

    public WebhookStore(IAppPaths paths, ILogger<WebhookStore> logger, SecretProtector protector)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(protector);
        _path = Path.Combine(paths.AppDataDir, "webhooks.json");
        _logger = logger;
        _protector = protector;
        _records = Load();
    }

    public List<WebhookRecord> GetAll()
    {
        lock (_lock)
        {
            return [.. _records];
        }
    }

    public WebhookSubscription Add(
        string url,
        string? secret,
        List<string> types,
        string owner,
        bool ownerSeesAllEvents = false
    )
    {
        WebhookRecord record = new WebhookRecord
        {
            Subscription = new WebhookSubscription
            {
                Id = Guid.NewGuid().ToString("N")[..10],
                Url = url,
                Types = types,
                Owner = owner,
                CreatedAt = DateTime.UtcNow,
                Active = true,
            },
            Secret = secret ?? "",
            OwnerSeesAllEvents = ownerSeesAllEvents,
        };
        lock (_lock)
        {
            _records.Add(record);
            Save();
        }
        return record.Subscription;
    }

    public bool Remove(string id)
    {
        lock (_lock)
        {
            int removed = _records.RemoveAll(r => r.Subscription.Id == id);
            if (removed > 0)
                Save();
            return removed > 0;
        }
    }

    public void RecordDelivery(string id, int? statusCode, bool success)
    {
        lock (_lock)
        {
            WebhookRecord? record = _records.Find(r => r.Subscription.Id == id);
            if (record == null)
                return;

            record.Subscription.LastDeliveryAt = DateTime.UtcNow;
            record.Subscription.LastStatusCode = statusCode;
            record.Subscription.ConsecutiveFailures = success
                ? 0
                : record.Subscription.ConsecutiveFailures + 1;
            if (record.Subscription.ConsecutiveFailures >= MaxConsecutiveFailures)
            {
                record.Subscription.Active = false;
                _logger.LogWarning("Webhook {WebhookId} disabled after repeated failures", id);
            }
            Save();
        }
    }

    private List<WebhookRecord> Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                List<WebhookRecord> loaded =
                    JsonSerializer.Deserialize<List<WebhookRecord>>(File.ReadAllText(_path)) ?? [];
                foreach (WebhookRecord record in loaded)
                    record.Secret = _protector.Unprotect(record.Secret);
                return loaded;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load webhooks from {Path}", _path);
        }
        return [];
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            string tempPath = _path + ".tmp";
            List<WebhookRecord> protectedRecords =
            [
                .. _records.Select(r => new WebhookRecord
                {
                    Subscription = r.Subscription,
                    Secret = _protector.Protect(r.Secret),
                    OwnerSeesAllEvents = r.OwnerSeesAllEvents,
                }),
            ];
            File.WriteAllText(tempPath, JsonSerializer.Serialize(protectedRecords, WriteOptions));
            AtomicFile.Replace(tempPath, _path);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save webhooks to {Path}", _path);
        }
    }
}

/// <summary>Delivers events to subscribed webhooks with an HMAC-SHA256 signature and bounded retries.</summary>
public sealed class WebhookDispatcher : BackgroundService
{
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
    ];

    private static readonly JsonSerializerOptions Json = new JsonSerializerOptions(
        JsonSerializerDefaults.Web
    );

    private readonly EventBus _bus;
    private readonly WebhookStore _store;
    private readonly IHttpClientFactory _httpFactory;
    private readonly EventVisibility _visibility;
    private readonly UserService _users;
    private readonly ILogger<WebhookDispatcher> _logger;

    public WebhookDispatcher(
        EventBus bus,
        WebhookStore store,
        IHttpClientFactory httpFactory,
        EventVisibility visibility,
        UserService users,
        ILogger<WebhookDispatcher> logger
    )
    {
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(httpFactory);
        ArgumentNullException.ThrowIfNull(visibility);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(logger);
        _bus = bus;
        _store = store;
        _httpFactory = httpFactory;
        _visibility = visibility;
        _users = users;
        _logger = logger;
    }

    public bool CanReceive(WebhookRecord record, VmEvent evt)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(evt);
        if (record.OwnerSeesAllEvents)
            return true;

        string owner = record.Subscription.Owner;
        UserAccount? account = _users.GetByUsername(owner);
        ClaimsPrincipal principal =
            account != null
                ? UserPrincipalFactory.Create(account)
                : new ClaimsPrincipal(
                    new ClaimsIdentity([new Claim(ClaimTypes.Name, owner)], "webhook")
                );
        return _visibility.CanSee(principal, evt);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (VmEvent evt in _bus.StreamAsync(_bus.LastId, stoppingToken))
            {
                foreach (WebhookRecord record in _store.GetAll())
                {
                    if (
                        record.Subscription.Active
                        && Matches(record.Subscription, evt)
                        && CanReceive(record, evt)
                    )
                        _ = DeliverAsync(record, evt, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    public static bool Matches(WebhookSubscription subscription, VmEvent evt) =>
        subscription.Types.Count == 0
        || subscription.Types.Any(t => evt.Type.StartsWith(t, StringComparison.OrdinalIgnoreCase));

    public static string Sign(string secret, string body)
    {
        using HMACSHA256 hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return "sha256="
            + Convert
                .ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(body)))
                .ToLowerInvariant();
    }

    private async Task DeliverAsync(
        WebhookRecord record,
        VmEvent evt,
        CancellationToken cancellationToken
    )
    {
        string body = JsonSerializer.Serialize(evt, Json);
        string delivery = Guid.NewGuid().ToString("N");
        HttpClient client = _httpFactory.CreateClient("webhooks");

        for (int attempt = 0; attempt <= RetryDelays.Length; attempt++)
        {
            try
            {
                using HttpRequestMessage request = new HttpRequestMessage(
                    HttpMethod.Post,
                    record.Subscription.Url
                )
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                request.Headers.Add("X-VmManager-Event", evt.Type);
                request.Headers.Add("X-VmManager-Delivery", delivery);
                if (!string.IsNullOrEmpty(record.Secret))
                    request.Headers.Add("X-VmManager-Signature", Sign(record.Secret, body));

                using HttpResponseMessage response = await client.SendAsync(
                    request,
                    cancellationToken
                );
                if (response.IsSuccessStatusCode)
                {
                    _store.RecordDelivery(record.Subscription.Id, (int)response.StatusCode, true);
                    return;
                }
                _store.RecordDelivery(record.Subscription.Id, (int)response.StatusCode, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (HttpRequestException ex)
            {
                _logger.LogDebug(ex, "Webhook {WebhookId} delivery failed", record.Subscription.Id);
                _store.RecordDelivery(record.Subscription.Id, null, false);
            }

            if (attempt < RetryDelays.Length)
                await Task.Delay(RetryDelays[attempt], cancellationToken);
        }
    }
}

[ApiController]
[Route("api/webhooks")]
[Authorize(Policy = Permission.WebhookManage)]
public sealed class WebhooksController : ControllerBase
{
    public const int MinSecretLength = 16;

    private readonly WebhookStore _store;
    private readonly AuthorizationService _authorization;
    private readonly SettingsService _settings;

    public WebhooksController(
        WebhookStore store,
        AuthorizationService authorization,
        SettingsService settings
    )
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(settings);
        _store = store;
        _authorization = authorization;
        _settings = settings;
    }

    [HttpGet]
    [ProducesResponseType(typeof(List<WebhookSubscription>), 200)]
    public IActionResult List() =>
        Ok(
            _store
                .GetAll()
                .Where(r => CanManage(r.Subscription))
                .Select(r => r.Subscription)
                .ToList()
        );

    /// <summary>
    /// Subscribes a URL to events. Deliveries are JSON POSTs signed with <c>X-VmManager-Signature</c>
    /// (HMAC-SHA256 of the body). A secret of at least 16 characters is required. A webhook only
    /// receives events its owner may see. Targets resolving to internal addresses are rejected
    /// unless <c>Security.AllowPrivateWebhookTargets</c> is set.
    /// </summary>
    [HttpPost]
    [ProducesResponseType(typeof(WebhookSubscription), 201)]
    [ProducesResponseType(400)]
    public async Task<IActionResult> Create(
        [FromBody] CreateWebhookRequest request,
        CancellationToken cancellationToken
    )
    {
        if (
            !Uri.TryCreate(request.Url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        )
            return BadRequest(new { error = "url must be an absolute http or https URL." });
        if ((request.Secret ?? "").Length < MinSecretLength)
            return BadRequest(
                new
                {
                    error = $"secret is required and must have at least {MinSecretLength} characters.",
                }
            );

        string? targetError = await OutboundAddressPolicy.ValidateUrlAsync(
            uri,
            _settings.Load().EffectiveSecurity.AllowPrivateWebhookTargets,
            cancellationToken
        );
        if (targetError != null)
            return BadRequest(new { error = targetError });

        bool seesAll =
            User.IsInRole("Admin")
            || _authorization.IsTrustedService(User)
            || _authorization.HasPermission(User, Permission.VmViewAll);
        WebhookSubscription created = _store.Add(
            uri.ToString(),
            request.Secret,
            request.Types ?? [],
            User.Identity?.Name ?? "",
            seesAll
        );
        return Created($"/api/webhooks/{created.Id}", created);
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(204)]
    [ProducesResponseType(404)]
    public IActionResult Delete(string id)
    {
        WebhookRecord? record = _store.GetAll().FirstOrDefault(r => r.Subscription.Id == id);
        if (record == null || !CanManage(record.Subscription))
            return NotFound();
        return _store.Remove(id) ? NoContent() : NotFound();
    }

    private bool CanManage(WebhookSubscription subscription) =>
        User.IsInRole("Admin")
        || _authorization.IsTrustedService(User)
        || string.Equals(
            subscription.Owner,
            User.Identity?.Name,
            StringComparison.OrdinalIgnoreCase
        );
}

[ApiController]
[Route("api/tasks")]
[Authorize]
public sealed class TasksController : ControllerBase
{
    private readonly BackgroundTaskManager _tasks;
    private readonly AuthorizationService _authorization;

    public TasksController(BackgroundTaskManager tasks, AuthorizationService authorization)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(authorization);
        _tasks = tasks;
        _authorization = authorization;
    }

    /// <summary>Returns the state and log of a background task started by the caller.</summary>
    [HttpGet("{id}")]
    [ProducesResponseType(typeof(BackgroundTaskInfo), 200)]
    [ProducesResponseType(404)]
    public IActionResult Get(string id)
    {
        IBackgroundTask? task = _tasks.GetAllTasks().FirstOrDefault(t => t.Id == id);
        if (task == null || !CanSee(task))
            return NotFound();

        return Ok(
            new BackgroundTaskInfo
            {
                Id = task.Id,
                Title = task.Title,
                Status = task.Status,
                Progress = task.Progress,
                IsComplete = task.IsComplete,
                IsFailed = task.IsFailed,
                IsCancelled = task.IsCancelled,
                ErrorMessage = task.ErrorMessage,
                Log = [.. task.LogLines],
            }
        );
    }

    private bool CanSee(IBackgroundTask task) =>
        User.IsInRole("Admin")
        || _authorization.IsTrustedService(User)
        || string.Equals(task.Username, User.Identity?.Name, StringComparison.OrdinalIgnoreCase);
}
