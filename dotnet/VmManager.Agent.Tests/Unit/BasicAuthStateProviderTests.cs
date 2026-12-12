using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using VmManager.Agent.Auth;
using VmManager.Agent.Components.Auth;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class BasicAuthStateProviderTests : IDisposable
{
    private readonly TestPaths _paths = new TestPaths();
    private readonly UserService _users;
    private readonly BasicAuthStateProvider _provider;

    public BasicAuthStateProviderTests()
    {
        _users = new UserService(_paths, NullLogger<UserService>.Instance);
        _users.CreateUser("u@example.com", "Pw-123456!", [Permission.VmCreate], false);
        _provider = new BasicAuthStateProvider(NullLoggerFactory.Instance, _users);
    }

    public void Dispose()
    {
        ((IDisposable)_provider).Dispose();
        _paths.Dispose();
    }

    private async Task<bool> ValidateAsync(ClaimsPrincipal principal)
    {
        MethodInfo method = typeof(BasicAuthStateProvider).GetMethod(
            "ValidateAuthenticationStateAsync",
            BindingFlags.Instance | BindingFlags.NonPublic
        )!;
        Task<bool> task =
            (Task<bool>)
                method.Invoke(
                    _provider,
                    [new AuthenticationState(principal), CancellationToken.None]
                )!;
        return await task;
    }

    [Fact]
    public async Task Unchanged_account_stays_valid()
    {
        ClaimsPrincipal principal = UserPrincipalFactory.Create(
            _users.GetByUsername("u@example.com")!
        );

        (await ValidateAsync(principal)).Should().BeTrue();
    }

    [Fact]
    public async Task Deleted_user_is_no_longer_valid()
    {
        ClaimsPrincipal principal = UserPrincipalFactory.Create(
            _users.GetByUsername("u@example.com")!
        );

        _users.DeleteUser("u@example.com");

        (await ValidateAsync(principal)).Should().BeFalse();
    }

    [Fact]
    public async Task Removed_permission_invalidates_the_circuit()
    {
        ClaimsPrincipal principal = UserPrincipalFactory.Create(
            _users.GetByUsername("u@example.com")!
        );

        _users.UpdatePermissions("u@example.com", []);

        (await ValidateAsync(principal)).Should().BeFalse();
    }

    [Fact]
    public async Task Password_change_invalidates_the_circuit()
    {
        ClaimsPrincipal principal = UserPrincipalFactory.Create(
            _users.GetByUsername("u@example.com")!
        );

        _users.ChangePassword("u@example.com", "Other-pw-123!");

        (await ValidateAsync(principal)).Should().BeFalse();
    }

    [Fact]
    public async Task Email_change_keeps_the_circuit_alive()
    {
        ClaimsPrincipal principal = UserPrincipalFactory.Create(
            _users.GetByUsername("u@example.com")!
        );

        _users.UpdateEmail("u@example.com", "u@example.com");
        _users.UpdateDisplayUsername("u@example.com", "uu");

        (await ValidateAsync(principal)).Should().BeTrue();
    }
}
