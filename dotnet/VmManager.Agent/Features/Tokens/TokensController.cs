using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace VmManager.Agent.Features.Tokens;

/// <summary>Manages personal and service API tokens used for Bearer authentication.</summary>
[ApiController]
[Route("api/tokens")]
[Authorize]
public sealed class TokensController : ControllerBase
{
    private readonly ApiTokenService _tokens;

    public TokensController(ApiTokenService tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        _tokens = tokens;
    }

    /// <summary>Lists the caller's tokens. Admins can pass <c>all=true</c> to list every token.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(List<ApiTokenInfo>), 200)]
    public IActionResult List([FromQuery] bool all = false) => Ok(_tokens.List(User, all));

    [HttpGet("{id}")]
    [ProducesResponseType(typeof(ApiTokenInfo), 200)]
    [ProducesResponseType(404)]
    public IActionResult Get(string id)
    {
        ApiTokenInfo? info = _tokens.Get(id, User);
        return info == null ? NotFound() : Ok(info);
    }

    /// <summary>
    /// Creates a token and returns its secret once. Tokens cannot be created while
    /// authenticated with another token.
    /// </summary>
    [HttpPost]
    [ProducesResponseType(typeof(CreateApiTokenResponse), 201)]
    [ProducesResponseType(400)]
    [ProducesResponseType(403)]
    public IActionResult Create([FromBody] CreateApiTokenRequest request)
    {
        if (User.Identity?.AuthenticationType == AuthSchemes.Bearer)
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new { error = "Tokens can only be created with an interactive login." }
            );

        try
        {
            CreateApiTokenResponse response = _tokens.Create(request, User);
            return Created($"/api/tokens/{response.Info.Id}", response);
        }
        catch (TokenValidationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>Revokes a token. Revoked tokens stay listed but can no longer authenticate.</summary>
    [HttpDelete("{id}")]
    [ProducesResponseType(204)]
    [ProducesResponseType(404)]
    public IActionResult Revoke(string id) => _tokens.Revoke(id, User) ? NoContent() : NotFound();
}
