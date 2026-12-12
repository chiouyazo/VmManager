using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using VmManager.Agent.Services.Rdp.Web;
using VmManager.Agent.Services.Rdp.WebTunnel;
using VmManager.Agent.Services.Rdp.WebTunnel.Models;
using VmManager.Agent.Services.Rdp.WebTunnel.Tunnel;
using VmManager.Agent.Tests.Infrastructure;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class GuacShareApiTests : IntegrationTestBase
{
    public GuacShareApiTests(AgentFixture fixture)
        : base(fixture) { }

    private SessionInfo AddSession(string owner, bool readOnly = false)
    {
        SessionInfo session = new SessionInfo(
            Guid.NewGuid().ToString(),
            "demosystem",
            owner,
            readOnly
        );
        Resolve<SessionRegistry>().TryAdd(session, 0, 0).Should().BeTrue();
        return session;
    }

    private static string TokenOf(ShareResponse response) =>
        response.Url[(response.Url.IndexOf('=') + 1)..];

    [Fact]
    public async Task Owner_gets_at_most_the_configured_number_of_share_links()
    {
        using IDisposable guac = Fx.Guac.Use(o => o.MaxSharesPerSession = 2);
        SessionInfo session = AddSession(AgentFixture.AdminUser);
        HttpClient admin = Http();

        HttpResponseMessage first = await admin.PostAsJsonAsync(
            "/api/guac/share",
            new ShareRequest(session.TunnelId, false)
        );
        HttpResponseMessage second = await admin.PostAsJsonAsync(
            "/api/guac/share",
            new ShareRequest(session.TunnelId, false)
        );
        HttpResponseMessage third = await admin.PostAsJsonAsync(
            "/api/guac/share",
            new ShareRequest(session.TunnelId, false)
        );

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        third.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Share_of_a_read_only_session_is_always_read_only()
    {
        using IDisposable guac = Fx.Guac.Use(_ => { });
        SessionInfo session = AddSession(AgentFixture.AdminUser, readOnly: true);
        HttpClient admin = Http();

        HttpResponseMessage response = await admin.PostAsJsonAsync(
            "/api/guac/share",
            new ShareRequest(session.TunnelId, false)
        );

        ShareResponse share = await ReadAsync<ShareResponse>(response);
        Resolve<ShareStore>().TryGet(TokenOf(share), out var grant).Should().BeTrue();
        grant.ReadOnly.Should().BeTrue();
    }

    [Fact]
    public async Task Owner_can_revoke_all_share_links_and_joiners()
    {
        using IDisposable guac = Fx.Guac.Use(_ => { });
        SessionInfo session = AddSession(AgentFixture.AdminUser);
        HttpClient admin = Http();
        ShareResponse share = await ReadAsync<ShareResponse>(
            await admin.PostAsJsonAsync(
                "/api/guac/share",
                new ShareRequest(session.TunnelId, false)
            )
        );
        CancellationToken joiner = session.JoinersToken;

        HttpResponseMessage response = await SendJsonAsync(
            admin,
            HttpMethod.Delete,
            "/api/guac/share",
            new ShareRevokeRequest(session.TunnelId)
        );

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        Resolve<ShareStore>().TryGet(TokenOf(share), out _).Should().BeFalse();
        joiner.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Only_the_owner_of_a_session_can_share_or_revoke()
    {
        using IDisposable guac = Fx.Guac.Use(_ => { });
        SessionInfo session = AddSession(AgentFixture.AdminUser);
        string other = Fx.CreateUser(
            permissions: [VmManager.Contracts.Models.Permission.RdpConnect]
        );
        HttpClient http = Http(other);

        HttpResponseMessage create = await http.PostAsJsonAsync(
            "/api/guac/share",
            new ShareRequest(session.TunnelId, false)
        );
        HttpResponseMessage revoke = await SendJsonAsync(
            http,
            HttpMethod.Delete,
            "/api/guac/share",
            new ShareRevokeRequest(session.TunnelId)
        );

        create.StatusCode.Should().Be(HttpStatusCode.NotFound);
        revoke.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
