using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using VmManager.Agent.Services.Helper;
using VmManager.Agent.Services.Rdp.Web;
using VmManager.Agent.Services.Rdp.Web.Models;
using VmManager.Agent.Services.Rdp.WebTunnel;
using VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;

namespace VmManager.Agent.Controllers;

[Route("/guac")]
public class GuacController : ControllerBase
{
    private readonly VmAccessResolverService _accessResolverService;
    private readonly ShareStore _shareStore;
    private readonly AuthorizationService _authService;
    private readonly IWebHostEnvironment _environment;
    private readonly TunnelHandler _handler;
    private readonly IOptionsMonitor<GuacOptions> _options;

    public GuacController(
        VmAccessResolverService accessResolverService,
        ShareStore shareStore,
        AuthorizationService authService,
        IWebHostEnvironment environment,
        TunnelHandler handler,
        IOptionsMonitor<GuacOptions> options
    )
    {
        _accessResolverService = accessResolverService;
        _shareStore = shareStore;
        _authService = authService;
        _environment = environment;
        _handler = handler;
        _options = options;
    }

    [HttpGet]
    public IActionResult Get([FromQuery(Name = "join")] string? joinParam)
    {
        if (_options.CurrentValue.Mode == GuacdMode.Disabled)
            return NotFound();

        if (User.Identity?.IsAuthenticated != true)
            return Redirect(ReturnUrl.LoginUrl("/" + Request.QueryString));

        bool joining =
            !string.IsNullOrEmpty(joinParam) && _shareStore.TryGet(joinParam, out ShareGrant _);

        if (!joining)
        {
            string? vmName = _accessResolverService.ResolveVmNameFromHost(Request.Host.Host);
            if (vmName is null)
                return NotFound("Unknown VM.");

            if (!_authService.CanAccessVm(HttpContext.User, vmName, Permission.RdpConnect))
                return Forbid();
        }

        return PhysicalFile(
            Path.Combine(_environment.WebRootPath, "guac", "viewer.html"),
            "text/html; charset=utf-8"
        );
    }

    [HttpGet("tunnel")]
    public async Task Tunnel()
    {
        if (_options.CurrentValue.Mode == GuacdMode.Disabled)
        {
            HttpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!HttpContext.WebSockets.IsWebSocketRequest)
        {
            HttpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        await _handler.HandleAsync(HttpContext);
    }
}
