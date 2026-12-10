using System.Net;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using VmManager.Agent.Features.Network;
using VmManager.Agent.Features.Rdp;
using VmManager.Agent.Services;
using VmManager.Agent.Services.Rdp.Crypto;
using VmManager.Agent.Tests.Infrastructure;
using VmManager.Client;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class RdpTicketTests : IntegrationTestBase
{
    public RdpTicketTests(AgentFixture fixture)
        : base(fixture) { }

    private async Task<RdpTicketResponse> TicketAsync(
        HttpClient http,
        string vm,
        object? body = null
    )
    {
        HttpResponseMessage response = await SendJsonAsync(
            http,
            HttpMethod.Post,
            $"/api/vms/{vm}/rdp-ticket",
            body ?? new { }
        );
        response
            .StatusCode.Should()
            .Be(HttpStatusCode.OK, because: await response.Content.ReadAsStringAsync());
        return await ReadAsync<RdpTicketResponse>(response);
    }

    private async Task<HttpStatusCode> TicketStatusAsync(
        HttpClient http,
        string vm,
        object? body = null
    )
    {
        HttpResponseMessage response = await SendJsonAsync(
            http,
            HttpMethod.Post,
            $"/api/vms/{vm}/rdp-ticket",
            body ?? new { }
        );
        return response.StatusCode;
    }

    private async Task<string> ServiceTokenAsync(params string[] scopes) =>
        await CreateTokenAsync(null, scopes, ApiTokenKind.Service, canSetOwner: true);

    private static string TicketName(string proxyUsername) =>
        proxyUsername[(proxyUsername.LastIndexOfAny([':', '\\']) + 1)..];

    [Fact]
    public async Task Owner_gets_a_ticket_bound_to_the_vm_and_themselves()
    {
        string owner = NewUser(Permission.RdpConnect);
        string vm = await CreateVmAsync(owner);

        RdpTicketResponse ticket = await TicketAsync(Http(owner), vm);

        ticket.Username.Should().StartWith($"{vm}:{RdpTicketStore.UsernamePrefix}");
        ticket.Ticket.Length.Should().BeGreaterThanOrEqualTo(43);
        ticket
            .ExpiresAt.Should()
            .BeCloseTo(DateTimeOffset.UtcNow.AddSeconds(60), TimeSpan.FromSeconds(10));
        Resolve<RdpTicketStore>()
            .TryConsume(TicketName(ticket.Username), vm, out RdpTicketBinding? binding)
            .Should()
            .Be(RdpTicketResult.Accepted);
        binding!.UserName.Should().Be(owner);
        binding.VmName.Should().Be(vm);
    }

    [Fact]
    public async Task Domain_suffix_mode_returns_the_vm_domain_login()
    {
        string owner = NewUser(Permission.RdpConnect);
        string vm = await CreateVmAsync(owner);
        using SettingsServiceScope _ = ChangeSettings(s => s.RdpDomainSuffix = "lab.example.com");

        RdpTicketResponse ticket = await TicketAsync(Http(owner), vm);

        ticket.Username.Should().StartWith("VM\\" + RdpTicketStore.UsernamePrefix);
        Resolve<RdpTicketStore>().GetNtHash(ticket.Username).Should().NotBeNull();
    }

    [Fact]
    public async Task Ticket_secret_is_the_password_behind_the_stored_nt_hash()
    {
        string owner = NewUser(Permission.RdpConnect);
        string vm = await CreateVmAsync(owner);

        RdpTicketResponse ticket = await TicketAsync(Http(owner), vm);

        Resolve<RdpTicketStore>()
            .GetNtHash(TicketName(ticket.Username))
            .Should()
            .Equal(Md4.ComputeNtHash(ticket.Ticket));
    }

    [Fact]
    public async Task Every_ticket_is_different()
    {
        string owner = NewUser(Permission.RdpConnect);
        string vm = await CreateVmAsync(owner);

        RdpTicketResponse first = await TicketAsync(Http(owner), vm);
        RdpTicketResponse second = await TicketAsync(Http(owner), vm);

        first.Ticket.Should().NotBe(second.Ticket);
        first.Username.Should().NotBe(second.Username);
    }

    [Theory]
    [InlineData(9999, 300)]
    [InlineData(120, 120)]
    public async Task Requested_ttl_is_honoured_up_to_the_cap(int requested, int expected)
    {
        string owner = NewUser(Permission.RdpConnect);
        string vm = await CreateVmAsync(owner);

        RdpTicketResponse ticket = await TicketAsync(
            Http(owner),
            vm,
            new { ttlSeconds = requested }
        );

        ticket
            .ExpiresAt.Should()
            .BeCloseTo(DateTimeOffset.UtcNow.AddSeconds(expected), TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Non_positive_ttl_is_rejected(int ttl)
    {
        string owner = NewUser(Permission.RdpConnect);
        string vm = await CreateVmAsync(owner);

        (await TicketStatusAsync(Http(owner), vm, new { ttlSeconds = ttl }))
            .Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Caller_without_rdp_connect_scope_is_refused()
    {
        string owner = NewUser(Permission.VmViewOwn);
        string vm = await CreateVmAsync(owner);

        (await TicketStatusAsync(Http(owner), vm)).Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Service_token_without_rdp_connect_scope_is_refused()
    {
        string vm = await CreateVmAsync();
        string token = await ServiceTokenAsync(Permission.VmViewOwn);

        (await TicketStatusAsync(Http(bearer: token), vm, new { user = AgentFixture.AdminUser }))
            .Should()
            .Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Caller_without_access_to_the_vm_is_refused()
    {
        string owner = NewUser(Permission.RdpConnect);
        string stranger = NewUser(Permission.RdpConnect);
        string vm = await CreateVmAsync(owner);

        (await TicketStatusAsync(Http(stranger), vm)).Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task User_override_needs_a_service_token_with_can_set_owner()
    {
        string owner = NewUser(Permission.RdpConnect);
        string other = NewUser(Permission.RdpConnect);
        string vm = await CreateVmAsync(owner);
        string plainService = await CreateTokenAsync(
            null,
            [Permission.RdpConnect],
            ApiTokenKind.Service,
            canSetOwner: false
        );

        (await TicketStatusAsync(Http(owner), vm, new { user = other }))
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (await TicketStatusAsync(Http(bearer: plainService), vm, new { user = other }))
            .Should()
            .NotBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Service_token_issues_a_ticket_for_the_named_user()
    {
        string owner = NewUser(Permission.RdpConnect);
        string vm = await CreateVmAsync(owner);
        string token = await ServiceTokenAsync(Permission.RdpConnect);

        RdpTicketResponse ticket = await ClientWithToken(token)
            .Profiles.CreateRdpTicketAsync(vm, owner, TimeSpan.FromSeconds(90));

        Resolve<RdpTicketStore>()
            .TryConsume(TicketName(ticket.Username), vm, out RdpTicketBinding? binding)
            .Should()
            .Be(RdpTicketResult.Accepted);
        binding!.UserName.Should().Be(owner);
        ticket
            .ExpiresAt.Should()
            .BeCloseTo(DateTimeOffset.UtcNow.AddSeconds(90), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Service_token_without_user_is_a_bad_request()
    {
        string vm = await CreateVmAsync();
        string token = await ServiceTokenAsync(Permission.RdpConnect);

        (await TicketStatusAsync(Http(bearer: token), vm)).Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Unknown_target_user_is_a_bad_request()
    {
        string vm = await CreateVmAsync();
        string token = await ServiceTokenAsync(Permission.RdpConnect);

        (await TicketStatusAsync(Http(bearer: token), vm, new { user = "ghost@example.com" }))
            .Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Ticket_for_one_vm_cannot_be_consumed_on_another()
    {
        string owner = NewUser(Permission.RdpConnect);
        string vm = await CreateVmAsync(owner);

        RdpTicketResponse ticket = await TicketAsync(Http(owner), vm);

        Resolve<RdpTicketStore>()
            .TryConsume(TicketName(ticket.Username), "some-other-vm", out _)
            .Should()
            .Be(RdpTicketResult.WrongVm);
    }

    [Fact]
    public async Task Issuing_is_limited_per_caller()
    {
        string owner = NewUser(Permission.RdpConnect);
        string vm = await CreateVmAsync(owner);
        HttpClient http = Http(owner);

        for (int i = 0; i < RdpTicketStore.MaxActivePerOwner; i++)
            await TicketAsync(http, vm);

        (await TicketStatusAsync(http, vm)).Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Issue_log_names_the_ticket_but_never_contains_the_secret()
    {
        string owner = NewUser(Permission.RdpConnect);
        string vm = await CreateVmAsync(owner);
        CapturingLogger<RdpFileController> logger = new CapturingLogger<RdpFileController>();
        RdpFileController controller = new RdpFileController(
            Resolve<ShellProfileService>(),
            Resolve<AuthorizationService>(),
            Resolve<VmMetadataStore>(),
            Resolve<RdpTargetResolver>(),
            Resolve<RdpTicketStore>(),
            Resolve<UserService>(),
            logger
        )
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(
                        new ClaimsIdentity(
                            [
                                new Claim(ClaimTypes.Name, owner),
                                new Claim(Permission.PermissionClaimType, Permission.RdpConnect),
                            ],
                            "test"
                        )
                    ),
                },
            },
        };

        IActionResult result = controller.CreateTicket(vm, null);

        RdpTicketResponse ticket = (RdpTicketResponse)((OkObjectResult)result).Value!;
        logger.Messages.Should().ContainSingle();
        logger.Messages[0].Should().Contain(TicketName(ticket.Username)).And.Contain(owner);
        logger.Messages[0].Should().NotContain(ticket.Ticket);
    }

    [Fact]
    public async Task Rdp_file_user_override_needs_a_service_token_with_can_set_owner()
    {
        string owner = NewUser(Permission.RdpConnect);
        string vm = await CreateVmAsync(owner);
        string token = await ServiceTokenAsync(Permission.RdpConnect);

        HttpResponseMessage personal = await Http(owner)
            .GetAsync($"/api/vms/{vm}/rdp-file?user={owner}");
        HttpResponseMessage service = await Http(bearer: token)
            .GetAsync($"/api/vms/{vm}/rdp-file?user={owner}");

        personal.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        service.StatusCode.Should().Be(HttpStatusCode.OK);
        (await service.Content.ReadAsStringAsync()).Should().Contain($"username:s:{vm}:{owner}");
    }

    [Fact]
    public async Task Rdp_file_without_user_keeps_the_callers_own_login()
    {
        string owner = NewUser(Permission.RdpConnect);
        string vm = await CreateVmAsync(owner);

        string file = await Http(owner).GetStringAsync($"/api/vms/{vm}/rdp-file");

        file.Should().Contain($"username:s:{vm}:{owner}");
    }

    [Fact]
    public async Task Regular_password_login_does_not_go_through_the_ticket_path()
    {
        string user = NewUser(Permission.RdpConnect);
        (await Http(user).GetAsync("/api/vms")).StatusCode.Should().Be(HttpStatusCode.OK);

        RdpTicketStore.IsTicketUsername(user).Should().BeFalse();
        Resolve<RdpTicketStore>().GetNtHash(user).Should().BeNull();
        Resolve<UserService>()
            .GetNtHash(user)
            .Should()
            .Equal(Md4.ComputeNtHash(AgentFixture.UserPassword));
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Messages.Add(formatter(state, exception));
    }
}
