using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace VmManager.Agent.Features.Tokens;

public static class BearerTokenReader
{
    public const string QueryParameter = "access_token";

    /// <summary>Reads a bearer token from the Authorization header, or from the query string for WebSocket upgrades.</summary>
    public static bool TryRead(HttpRequest request, out string token)
    {
        ArgumentNullException.ThrowIfNull(request);
        token = "";

        string? header = request.Headers.Authorization.FirstOrDefault();
        if (header != null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = header["Bearer ".Length..].Trim();
            return token.Length > 0;
        }

        if (
            request.HttpContext.WebSockets.IsWebSocketRequest
            && request.Query.TryGetValue(QueryParameter, out StringValues values)
        )
        {
            token = values.ToString();
            return token.Length > 0;
        }

        return false;
    }
}

public sealed class BearerAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly ApiTokenService _tokens;

    public BearerAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        ApiTokenService tokens
    )
        : base(options, logger, encoder)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        _tokens = tokens;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!BearerTokenReader.TryRead(Request, out string token))
            return Task.FromResult(AuthenticateResult.NoResult());

        ClaimsPrincipal? principal = _tokens.Authenticate(token);
        if (principal == null)
            return Task.FromResult(AuthenticateResult.Fail("Invalid, expired or revoked token"));

        return Task.FromResult(
            AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name))
        );
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer realm=\"VmManager\"";
        return Task.CompletedTask;
    }
}
