using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VmManager.Agent.Controllers.RequestModels;
using VmManager.Agent.Services;
using VmManager.Contracts.Models;

namespace VmManager.Agent.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class SettingsController : ControllerBase
{
    private const string SecretPlaceholder = "********";

    private readonly SettingsService _settingsService;
    private readonly IEnumerable<ICatalogAdapter> _catalogAdapters;
    private readonly AuthorizationService _authorizationService;
    private readonly EmailService _emailService;
    private readonly QuotaService _quotaService;
    private readonly ILogger<SettingsController> _logger;

    public SettingsController(
        SettingsService settingsService,
        IEnumerable<ICatalogAdapter> catalogAdapters,
        AuthorizationService authorizationService,
        EmailService emailService,
        QuotaService quotaService,
        ILogger<SettingsController> logger
    )
    {
        ArgumentNullException.ThrowIfNull(settingsService);
        ArgumentNullException.ThrowIfNull(catalogAdapters);
        ArgumentNullException.ThrowIfNull(authorizationService);
        ArgumentNullException.ThrowIfNull(emailService);
        ArgumentNullException.ThrowIfNull(quotaService);
        ArgumentNullException.ThrowIfNull(logger);
        _settingsService = settingsService;
        _catalogAdapters = catalogAdapters;
        _authorizationService = authorizationService;
        _emailService = emailService;
        _quotaService = quotaService;
        _logger = logger;
    }

    [HttpGet]
    [Authorize(Policy = Permission.SettingsView)]
    [ProducesResponseType(typeof(AppSettings), 200)]
    public IActionResult GetSettings()
    {
        AppSettings settings = _settingsService.Load();
        settings.DefaultVmPassword = string.IsNullOrEmpty(settings.DefaultVmPassword)
            ? ""
            : "********";
        settings.SmtpPassword = string.IsNullOrEmpty(settings.SmtpPassword) ? "" : "********";
        if (settings.Proxmox != null)
            settings.Proxmox.ApiTokenSecret = string.IsNullOrEmpty(settings.Proxmox.ApiTokenSecret)
                ? ""
                : "********";
        foreach (FeedConfiguration feed in settings.Feeds)
            feed.Password = string.IsNullOrEmpty(feed.Password) ? feed.Password : SecretPlaceholder;
        return Ok(settings);
    }

    [HttpPut]
    [ProducesResponseType(204)]
    [ProducesResponseType(400)]
    [ProducesResponseType(403)]
    public IActionResult SaveSettings([FromBody] AppSettings settings)
    {
        AppSettings current = _settingsService.Load();
        SettingsAccessPolicy.RestoreSecrets(current, settings);
        settings.Security ??= current.Security;

        string? denied = SettingsAccessPolicy.CheckChange(
            User,
            _authorizationService,
            current,
            settings
        );
        if (denied != null)
        {
            _logger.LogWarning(
                "Settings change rejected for {User}: {Reason}",
                User.Identity?.Name,
                denied
            );
            return Forbid();
        }

        string? securityError = SettingsAccessPolicy.ValidateSecurity(settings.Security);
        if (securityError != null)
            return BadRequest(new { error = securityError });

        _logger.LogInformation("Saving settings");
        _settingsService.Save(settings);
        return NoContent();
    }

    private async Task<string?> ValidateFeedTargetAsync(
        FeedConfiguration feed,
        CancellationToken cancellationToken
    )
    {
        if (feed.Type == FeedType.Local)
            return null;
        if (
            !Uri.TryCreate(feed.Url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        )
            return "The feed URL must be an absolute http or https URL.";

        return await OutboundAddressPolicy.ValidateUrlAsync(
            uri,
            _settingsService.Load().EffectiveSecurity.AllowPrivateWebhookTargets,
            cancellationToken
        );
    }

    [HttpPost("feeds/test")]
    [Authorize(Policy = Permission.SettingsManageFeeds)]
    [ProducesResponseType(typeof(object), 200)]
    public async Task<IActionResult> TestFeedConnection(
        [FromBody] FeedConfiguration feed,
        CancellationToken cancellationToken
    )
    {
        ICatalogAdapter? adapter = _catalogAdapters.FirstOrDefault(a =>
            a.SupportedType == feed.Type
        );
        if (adapter == null)
            return BadRequest(new { error = "Unsupported feed type: " + feed.Type });
        string? targetError = await ValidateFeedTargetAsync(feed, cancellationToken);
        if (targetError != null)
            return BadRequest(new { error = targetError });

        bool success = await adapter.TestConnectivityAsync(feed, cancellationToken);
        return Ok(new { success });
    }

    [HttpPost("feeds/discover")]
    [Authorize(Policy = Permission.SettingsManageFeeds)]
    [ProducesResponseType(typeof(List<string>), 200)]
    public async Task<IActionResult> DiscoverRepositories(
        [FromBody] FeedConfiguration feed,
        CancellationToken cancellationToken
    )
    {
        ICatalogAdapter? adapter = _catalogAdapters.FirstOrDefault(a =>
            a.SupportedType == feed.Type
        );
        if (adapter == null)
            return BadRequest(new { error = "Unsupported feed type: " + feed.Type });
        string? targetError = await ValidateFeedTargetAsync(feed, cancellationToken);
        if (targetError != null)
            return BadRequest(new { error = targetError });

        List<string> repos = await adapter.DiscoverRepositoriesAsync(feed, cancellationToken);
        return Ok(repos);
    }

    [HttpPost("test-email")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType(typeof(EmailTestResult), 200)]
    public async Task<IActionResult> TestEmail([FromBody] TestEmailRequest request)
    {
        if (!EmailValidator.IsValid(request.ToAddress))
            return BadRequest(new { error = "ToAddress is not a valid email address." });
        EmailTestResult result = await _emailService.TestAsync(
            request.ToAddress,
            request.SmtpHost,
            request.SmtpPort,
            request.SmtpUsername,
            request.SmtpPassword,
            request.SmtpFromAddress,
            request.SmtpUseTls
        );
        return Ok(result);
    }

    [HttpGet("quota")]
    [ProducesResponseType(typeof(QuotaUsage), 200)]
    public async Task<IActionResult> GetMyQuota()
    {
        string username = User.Identity?.Name ?? "admin";
        QuotaUsage usage = await _quotaService.GetUsageAsync(username);
        return Ok(usage);
    }
}
