using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using VmManager.Agent.Auth;

namespace VmManager.Agent.Components.Auth;

public sealed class BasicAuthStateProvider
    : AuthenticationStateProvider,
        IHostEnvironmentAuthenticationStateProvider
{
    private Task<AuthenticationState> _state = Task.FromResult(
        new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity()))
    );
    private ClaimsPrincipal _currentUser = new ClaimsPrincipal(new ClaimsIdentity());
    private bool _mustChangeCleared;

    public override Task<AuthenticationState> GetAuthenticationStateAsync()
    {
        return _state;
    }

    public void SetAuthenticationState(Task<AuthenticationState> authenticationStateTask)
    {
        ArgumentNullException.ThrowIfNull(authenticationStateTask);
        _state = authenticationStateTask;
        _ = CaptureUserAsync(authenticationStateTask);
        NotifyAuthenticationStateChanged(authenticationStateTask);
    }

    public void ClearMustChangePassword()
    {
        _mustChangeCleared = true;
    }

    public string CurrentUsername => _currentUser.Identity?.Name ?? "";
    public string CurrentEmail => _currentUser.FindFirst(ClaimTypes.Email)?.Value ?? "";
    public bool MustChangePassword =>
        !_mustChangeCleared && _currentUser.HasClaim(AuthSchemes.MustChangePasswordClaim, "true");

    private async Task CaptureUserAsync(Task<AuthenticationState> authenticationStateTask)
    {
        AuthenticationState state = await authenticationStateTask;
        _currentUser = state.User;
    }
}
