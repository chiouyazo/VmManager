using System.Net;
using FluentAssertions;
using VmManager.Agent.Features.Tokens;
using VmManager.Agent.Tests.Infrastructure;
using VmManager.Client;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class TokenTests : IntegrationTestBase
{
    public TokenTests(AgentFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task Bearer_token_authenticates_as_the_creating_user()
    {
        string user = NewUser(Permission.VmViewOwn);
        string token = await CreateTokenAsync(user);

        AuthenticatedUser me = await ClientWithToken(token).Auth.GetCurrentUserAsync();

        me.Username.Should().Be(user);
        me.AuthType.Should().Be("Bearer");
        me.TokenId.Should().NotBeNullOrEmpty();
        me.IsAdmin.Should().BeFalse();
        me.Permissions.Should().Contain(Permission.VmViewOwn);
    }

    [Fact]
    public async Task Admin_personal_token_without_scopes_is_admin()
    {
        string token = await CreateTokenAsync(null);

        AuthenticatedUser me = await ClientWithToken(token).Auth.GetCurrentUserAsync();

        me.IsAdmin.Should().BeTrue();
        me.Username.Should().Be(AgentFixture.AdminUser);
    }

    [Fact]
    public async Task Missing_or_invalid_bearer_token_is_rejected()
    {
        HttpClient http = Http(bearer: "vmm_deadbeef00_nottherealsecret");

        HttpResponseMessage response = await http.GetAsync("/api/auth/me");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Scoped_token_only_grants_its_scopes()
    {
        string user = NewUser(Permission.VmViewOwn, Permission.VmStart, Permission.VmStop);
        string token = await CreateTokenAsync(user, [Permission.VmViewOwn]);
        VmManagerClient scoped = ClientWithToken(token);

        AuthenticatedUser me = await scoped.Auth.GetCurrentUserAsync();
        HttpStatusCode start = await StatusOfAsync(() => scoped.Vms.StartAsync("Test-Server"));

        me.Permissions.Should().BeEquivalentTo([Permission.VmViewOwn]);
        start.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Scope_the_creator_does_not_hold_is_rejected()
    {
        string user = NewUser(Permission.VmViewOwn);
        VmManagerClient client = ClientFor(user);

        HttpStatusCode status = await StatusOfAsync(() =>
            client.Tokens.CreateAsync(
                new CreateApiTokenRequest { Name = "x", Scopes = [Permission.UsersManage] }
            )
        );

        status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Unknown_scope_and_empty_name_are_rejected()
    {
        HttpStatusCode unknown = await StatusOfAsync(() =>
            Admin.Tokens.CreateAsync(
                new CreateApiTokenRequest { Name = "x", Scopes = ["nope.nope"] }
            )
        );
        HttpStatusCode noName = await StatusOfAsync(() =>
            Admin.Tokens.CreateAsync(new CreateApiTokenRequest { Name = " " })
        );

        unknown.Should().Be(HttpStatusCode.BadRequest);
        noName.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Tokens_cannot_create_tokens()
    {
        string token = await CreateTokenAsync(null);
        VmManagerClient viaToken = ClientWithToken(token);

        HttpStatusCode status = await StatusOfAsync(() =>
            viaToken.Tokens.CreateAsync(new CreateApiTokenRequest { Name = "child" })
        );

        status.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Revoked_token_stops_working_and_stays_listed()
    {
        string user = NewUser(Permission.VmViewOwn);
        VmManagerClient owner = ClientFor(user);
        CreateApiTokenResponse created = await owner.Tokens.CreateAsync(
            new CreateApiTokenRequest { Name = "temp" }
        );
        VmManagerClient viaToken = ClientWithToken(created.Token);
        (await viaToken.Auth.GetCurrentUserAsync()).Username.Should().Be(user);

        await owner.Tokens.RevokeAsync(created.Info.Id);

        (await StatusOfAsync(() => viaToken.Auth.GetCurrentUserAsync()))
            .Should()
            .Be(HttpStatusCode.Unauthorized);
        ApiTokenInfo listed = (await owner.Tokens.ListAsync()).Single(t => t.Id == created.Info.Id);
        listed.IsActive.Should().BeFalse();
        listed.RevokedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Expired_token_is_rejected()
    {
        string user = NewUser(Permission.VmViewOwn);
        (string token, _) = Resolve<ApiTokenStore>()
            .Create(
                "old",
                ApiTokenKind.Personal,
                user,
                user,
                [],
                false,
                DateTime.UtcNow.AddMinutes(-1)
            );

        HttpStatusCode status = await StatusOfAsync(() =>
            ClientWithToken(token).Auth.GetCurrentUserAsync()
        );

        status.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Token_of_a_deleted_user_is_rejected()
    {
        string user = NewUser(Permission.VmViewOwn);
        string token = await CreateTokenAsync(user);
        Resolve<UserService>().DeleteUser(user);

        HttpStatusCode status = await StatusOfAsync(() =>
            ClientWithToken(token).Auth.GetCurrentUserAsync()
        );

        status.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Last_used_is_recorded()
    {
        string token = await CreateTokenAsync(null);
        VmManagerClient viaToken = ClientWithToken(token);
        await viaToken.Auth.GetCurrentUserAsync();
        string id = (await viaToken.Auth.GetCurrentUserAsync()).TokenId!;

        ApiTokenInfo info = await Admin.Tokens.GetAsync(id);

        info.LastUsedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Listing_shows_only_own_tokens_unless_admin_asks_for_all()
    {
        string alice = NewUser(Permission.VmViewOwn);
        string bob = NewUser(Permission.VmViewOwn);
        await CreateTokenAsync(alice);
        await CreateTokenAsync(bob);

        List<ApiTokenInfo> aliceOwn = await ClientFor(alice).Tokens.ListAsync();
        List<ApiTokenInfo> aliceAll = await ClientFor(alice).Tokens.ListAsync(all: true);
        List<ApiTokenInfo> adminAll = await Admin.Tokens.ListAsync(all: true);

        aliceOwn.Should().OnlyContain(t => t.Owner == alice);
        aliceAll.Should().OnlyContain(t => t.Owner == alice);
        adminAll.Select(t => t.Owner).Should().Contain([alice, bob]);
    }

    [Fact]
    public async Task Other_users_cannot_see_or_revoke_a_token()
    {
        string alice = NewUser(Permission.VmViewOwn);
        string bob = NewUser(Permission.VmViewOwn);
        CreateApiTokenResponse created = await ClientFor(alice)
            .Tokens.CreateAsync(new CreateApiTokenRequest { Name = "mine" });
        VmManagerClient asBob = ClientFor(bob);

        (await StatusOfAsync(() => asBob.Tokens.GetAsync(created.Info.Id)))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await StatusOfAsync(() => asBob.Tokens.RevokeAsync(created.Info.Id)))
            .Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Personal_token_default_lifetime_is_ninety_days_and_capped()
    {
        CreateApiTokenResponse defaults = await Admin.Tokens.CreateAsync(
            new CreateApiTokenRequest { Name = "d" }
        );
        CreateApiTokenResponse capped = await Admin.Tokens.CreateAsync(
            new CreateApiTokenRequest { Name = "c", ExpiresInDays = 9999 }
        );

        (defaults.Info.ExpiresAt!.Value - DateTime.UtcNow).TotalDays.Should().BeInRange(89, 91);
        (capped.Info.ExpiresAt!.Value - DateTime.UtcNow).TotalDays.Should().BeInRange(364, 366);
    }

    [Fact]
    public async Task Service_tokens_need_users_manage_and_scopes()
    {
        string user = NewUser(Permission.VmViewOwn);

        HttpStatusCode notAdmin = await StatusOfAsync(() =>
            ClientFor(user)
                .Tokens.CreateAsync(
                    new CreateApiTokenRequest
                    {
                        Name = "svc",
                        Kind = ApiTokenKind.Service,
                        Scopes = [Permission.VmViewOwn],
                    }
                )
        );
        HttpStatusCode noScopes = await StatusOfAsync(() =>
            Admin.Tokens.CreateAsync(
                new CreateApiTokenRequest { Name = "svc", Kind = ApiTokenKind.Service }
            )
        );

        notAdmin.Should().Be(HttpStatusCode.BadRequest);
        noScopes.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Service_token_has_its_own_identity_and_never_expires_by_default()
    {
        CreateApiTokenResponse created = await Admin.Tokens.CreateAsync(
            new CreateApiTokenRequest
            {
                Name = "Test Kit Agent",
                Kind = ApiTokenKind.Service,
                Scopes = [Permission.TestEnvManage, Permission.VmViewOwn],
                CanSetOwner = true,
            }
        );

        AuthenticatedUser me = await ClientWithToken(created.Token).Auth.GetCurrentUserAsync();

        created.Info.ExpiresAt.Should().BeNull();
        created.Info.Owner.Should().Be("svc:test-kit-agent");
        me.Username.Should().Be("svc:test-kit-agent");
        me.CanSetOwner.Should().BeTrue();
        me.IsAdmin.Should().BeFalse();
        me.Permissions.Should().BeEquivalentTo([Permission.TestEnvManage, Permission.VmViewOwn]);
    }

    [Fact]
    public async Task Personal_token_cannot_be_created_with_can_set_owner()
    {
        HttpStatusCode status = await StatusOfAsync(() =>
            Admin.Tokens.CreateAsync(new CreateApiTokenRequest { Name = "x", CanSetOwner = true })
        );

        status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Personal_tokens_are_blocked_by_the_password_change_requirement()
    {
        string user = NewUser(Permission.VmViewOwn);
        string token = await CreateTokenAsync(user);
        Resolve<UserService>().SetMustChangePassword(user, true);

        HttpResponseMessage viaBasic = await Http(user).GetAsync("/api/vms");
        HttpResponseMessage viaToken = await Http(bearer: token).GetAsync("/api/vms");
        HttpResponseMessage me = await Http(bearer: token).GetAsync("/api/auth/me");

        viaBasic.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        viaToken.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        me.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Service_tokens_are_not_blocked_by_the_password_change_requirement()
    {
        string token = await CreateTokenAsync(null, [Permission.VmViewOwn], ApiTokenKind.Service);

        HttpResponseMessage response = await Http(bearer: token).GetAsync("/api/vms");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Password_change_revokes_personal_tokens()
    {
        string user = NewUser(Permission.VmViewOwn);
        string token = await CreateTokenAsync(user);
        (await Http(bearer: token).GetAsync("/api/vms")).StatusCode.Should().Be(HttpStatusCode.OK);

        Resolve<UserService>().ChangePassword(user, "Another-pw-123!");

        (await Http(bearer: token).GetAsync("/api/vms"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Deleting_and_recreating_a_user_does_not_resurrect_tokens()
    {
        string user = NewUser(Permission.VmViewOwn);
        string token = await CreateTokenAsync(user);

        Resolve<UserService>().DeleteUser(user);
        Fx.CreateUser(user, [Permission.VmViewOwn]);

        (await Http(bearer: token).GetAsync("/api/vms"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Renaming_a_user_invalidates_tokens()
    {
        string user = NewUser(Permission.VmViewOwn);
        string token = await CreateTokenAsync(user);

        string renamed = $"{Guid.NewGuid().ToString("N")[..8]}@example.com";
        Resolve<UserService>().RenameUser(user, renamed);

        (await Http(bearer: token).GetAsync("/api/vms"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Token_secret_is_not_returned_by_listing()
    {
        string token = await CreateTokenAsync(null);
        string secret = token[(token.LastIndexOf('_') + 1)..];

        HttpResponseMessage response = await Http().GetAsync("/api/tokens?all=true");
        string body = await response.Content.ReadAsStringAsync();

        body.Should().NotContain(secret);
    }

    [Fact]
    public async Task Basic_auth_still_works_next_to_bearer()
    {
        HttpResponseMessage response = await Http().GetAsync("/api/auth/me");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
