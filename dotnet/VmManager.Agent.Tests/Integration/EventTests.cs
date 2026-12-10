using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VmManager.Agent.Features.Events;
using VmManager.Agent.Tests.Infrastructure;
using VmManager.Client;
using VmManager.Contracts.Interfaces;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class EventTests : IntegrationTestBase
{
    public EventTests(AgentFixture fixture)
        : base(fixture) { }

    private static async Task<List<VmEvent>> CollectAsync(
        IAsyncEnumerable<VmEvent> stream,
        int count,
        TimeSpan timeout,
        CancellationTokenSource cts
    )
    {
        List<VmEvent> events = [];
        cts.CancelAfter(timeout);
        try
        {
            await foreach (VmEvent evt in stream)
            {
                events.Add(evt);
                if (events.Count >= count)
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // Timeout reached.
        }
        return events;
    }

    [Fact]
    public async Task State_changes_are_streamed_to_authorized_clients()
    {
        string vm = await CreateVmAsync();
        using CancellationTokenSource cts = new CancellationTokenSource();
        Task<List<VmEvent>> collecting = CollectAsync(
            Admin.Events.StreamAsync(
                new EventFilter { VmName = vm, Types = { "vm.state" } },
                cancellationToken: cts.Token
            ),
            2,
            TimeSpan.FromSeconds(20),
            cts
        );
        await Task.Delay(500);

        await Admin.Vms.StopAsync(vm);
        await Admin.Vms.StartAsync(vm);

        List<VmEvent> events = await collecting;
        events.Select(e => e.State).Should().Equal("Off", "Running");
        events[0].PreviousState.Should().Be("Running");
        events.Should().OnlyContain(e => e.VmName == vm && e.Type == VmEventTypes.VmState);
        events[1].Id.Should().BeGreaterThan(events[0].Id);
    }

    [Fact]
    public async Task Events_can_be_replayed_from_a_sequence_number()
    {
        string vm = await CreateVmAsync();
        long since = Resolve<EventBus>().LastId;
        await Admin.Vms.StopAsync(vm);

        List<VmEvent> recent = await Admin.Events.GetRecentAsync(
            since,
            new EventFilter { VmName = vm }
        );
        using CancellationTokenSource cts = new CancellationTokenSource();
        List<VmEvent> streamed = await CollectAsync(
            Admin.Events.StreamAsync(new EventFilter { VmName = vm }, since, cts.Token),
            1,
            TimeSpan.FromSeconds(10),
            cts
        );

        recent.Should().ContainSingle().Which.State.Should().Be("Off");
        streamed.Should().ContainSingle().Which.Id.Should().Be(recent[0].Id);
    }

    [Fact]
    public async Task Last_event_id_header_resumes_the_stream()
    {
        string vm = await CreateVmAsync();
        long since = Resolve<EventBus>().LastId;
        await Admin.Vms.StopAsync(vm);
        HttpClient http = Http();
        using HttpRequestMessage request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/events?vm={vm}"
        );
        request.Headers.Add("Last-Event-ID", since.ToString());
        using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using HttpResponseMessage response = await http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cts.Token
        );
        using StreamReader reader = new StreamReader(
            await response.Content.ReadAsStreamAsync(cts.Token)
        );
        string text = "";
        while (
            !text.Contains("data:", StringComparison.Ordinal)
            && await reader.ReadLineAsync(cts.Token) is { } line
        )
            text += line + "\n";

        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        text.Should().Contain("event: vm.state").And.Contain("\"state\":\"Off\"");
    }

    [Fact]
    public async Task Users_only_receive_events_of_their_own_vms()
    {
        string alice = NewUser(Permission.VmViewOwn, Permission.VmStop);
        string bob = NewUser(Permission.VmViewOwn);
        string vm = await CreateVmAsync(alice);
        long since = Resolve<EventBus>().LastId;
        await Admin.Vms.StopAsync(vm);

        (await ClientFor(alice).Events.GetRecentAsync(since)).Should().Contain(e => e.VmName == vm);
        (await ClientFor(bob).Events.GetRecentAsync(since))
            .Should()
            .NotContain(e => e.VmName == vm);
        (await Admin.Events.GetRecentAsync(since)).Should().Contain(e => e.VmName == vm);
    }

    [Fact]
    public async Task Shared_users_receive_events_of_shared_vms()
    {
        string alice = NewUser(Permission.VmViewOwn);
        string bob = NewUser(Permission.VmViewOwn);
        string vm = await CreateVmAsync(alice);
        Resolve<VmSharingService>().ShareVm(vm, alice, bob, [Permission.VmStart]);
        long since = Resolve<EventBus>().LastId;

        await Admin.Vms.StopAsync(vm);

        (await ClientFor(bob).Events.GetRecentAsync(since)).Should().Contain(e => e.VmName == vm);
    }

    [Fact]
    public async Task Environment_status_events_reach_the_owner_only()
    {
        string alice = NewUser(Permission.TestEnvManage, Permission.VmViewOwn);
        string bob = NewUser(Permission.TestEnvManage, Permission.VmViewOwn);
        long since = Resolve<EventBus>().LastId;

        EnvironmentView env = await ProvisionAsync(ClientFor(alice));

        List<VmEvent> mine = await ClientFor(alice)
            .Events.GetRecentAsync(since, new EventFilter { EnvironmentKey = env.Key });
        List<VmEvent> theirs = await ClientFor(bob)
            .Events.GetRecentAsync(since, new EventFilter { EnvironmentKey = env.Key });
        mine.Select(e => e.State).Should().Contain(["Provisioning", "Ready"]);
        theirs.Should().BeEmpty();
    }

    [Fact]
    public async Task Created_and_deleted_vms_are_announced()
    {
        long since = Resolve<EventBus>().LastId;
        string vm = await CreateVmAsync();
        await Admin.Vms.DeleteAsync(vm);

        List<VmEvent> events = await Admin.Events.GetRecentAsync(
            since,
            new EventFilter { VmName = vm }
        );

        events
            .Select(e => e.Type)
            .Should()
            .Contain([VmEventTypes.VmCreated, VmEventTypes.VmDeleted]);
    }

    [Fact]
    public async Task Label_changes_are_announced()
    {
        string vm = await CreateVmAsync();
        long since = Resolve<EventBus>().LastId;

        await Admin.Vms.UpdateMetadataAsync(
            vm,
            new UpdateVmMetadataRequest
            {
                Labels = new() { ["x"] = "1" },
                MergeLabels = true,
            }
        );

        List<VmEvent> events = await Admin.Events.GetRecentAsync(
            since,
            new EventFilter { VmName = vm, Types = { "vm.labels" } }
        );
        events.Should().ContainSingle().Which.Labels.Should().Contain("x", "1");
    }

    [Fact]
    public async Task WaitFor_returns_the_first_matching_event_or_null()
    {
        string vm = await CreateVmAsync();

        Task<VmEvent?> waiting = Admin.Events.WaitForAsync(
            e => e.State == "Off",
            TimeSpan.FromSeconds(15),
            new EventFilter { VmName = vm }
        );
        await Task.Delay(500);
        await Admin.Vms.StopAsync(vm);

        (await waiting)!.VmName.Should().Be(vm);
        (
            await Admin.Events.WaitForAsync(
                e => e.State == "never",
                TimeSpan.FromMilliseconds(500),
                new EventFilter { VmName = vm }
            )
        )
            .Should()
            .BeNull();
    }

    [Fact]
    public async Task The_watcher_publishes_changes_made_outside_the_api()
    {
        string vm = await CreateVmAsync();
        long since = Resolve<EventBus>().LastId;

        await Resolve<IVmBackend>().StopVmAsync(vm);

        await AgentFixture.UntilAsync(
            async () =>
                (await Admin.Events.GetRecentAsync(since, new EventFilter { VmName = vm })).Any(e =>
                    e.State == "Off"
                ),
            message: "watcher did not publish the external change"
        );
    }

    [Fact]
    public async Task Watch_survives_and_continues_after_the_first_event()
    {
        string vm = await CreateVmAsync();
        using CancellationTokenSource cts = new CancellationTokenSource();
        Task<List<VmEvent>> collecting = CollectAsync(
            Admin.Events.WatchAsync(new EventFilter { VmName = vm }, cancellationToken: cts.Token),
            1,
            TimeSpan.FromSeconds(15),
            cts
        );
        await Task.Delay(500);

        await Admin.Vms.StopAsync(vm);

        (await collecting).Should().ContainSingle();
    }
}

public sealed class WebhookIntegrationTests : IntegrationTestBase
{
    public WebhookIntegrationTests(AgentFixture fixture)
        : base(fixture) { }

    private sealed class Receiver : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public List<(string Event, string Signature, string Body)> Requests { get; } = [];
        public string Url { get; }

        private Receiver(WebApplication app, string url)
        {
            _app = app;
            Url = url;
        }

        public static async Task<Receiver> StartAsync()
        {
            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            WebApplication app = builder.Build();
            Receiver? receiver = null;
            app.MapPost(
                "/hook",
                async (HttpContext context) =>
                {
                    using StreamReader reader = new StreamReader(context.Request.Body);
                    string body = await reader.ReadToEndAsync();
                    lock (receiver!.Requests)
                    {
                        receiver.Requests.Add(
                            (
                                context.Request.Headers["X-VmManager-Event"].ToString(),
                                context.Request.Headers["X-VmManager-Signature"].ToString(),
                                body
                            )
                        );
                    }
                    return Results.Ok();
                }
            );
            await app.StartAsync();
            string address = app.Urls.First();
            receiver = new Receiver(app, address + "/hook");
            return receiver;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Events_are_delivered_with_a_valid_signature()
    {
        await using Receiver receiver = await Receiver.StartAsync();
        WebhookSubscription hook = await Admin.Webhooks.CreateAsync(
            new CreateWebhookRequest
            {
                Url = receiver.Url,
                Secret = "s3cret-s3cret-s3cret",
                Types = ["vm.state"],
            }
        );
        try
        {
            string vm = await CreateVmAsync();
            await Admin.Vms.StopAsync(vm);

            await AgentFixture.UntilAsync(() =>
            {
                lock (receiver.Requests)
                {
                    return Task.FromResult(
                        receiver.Requests.Any(r => r.Body.Contains(vm, StringComparison.Ordinal))
                    );
                }
            });

            (string evt, string signature, string body) = receiver.Requests.First(r =>
                r.Body.Contains(vm, StringComparison.Ordinal)
            );
            evt.Should().Be("vm.state");
            signature.Should().Be(WebhookDispatcher.Sign("s3cret-s3cret-s3cret", body));
            (await Admin.Webhooks.ListAsync())
                .Single(h => h.Id == hook.Id)
                .LastStatusCode.Should()
                .Be(200);
        }
        finally
        {
            await Admin.Webhooks.DeleteAsync(hook.Id);
        }
    }

    [Fact]
    public async Task Type_filters_limit_deliveries()
    {
        await using Receiver receiver = await Receiver.StartAsync();
        WebhookSubscription hook = await Admin.Webhooks.CreateAsync(
            new CreateWebhookRequest
            {
                Url = receiver.Url,
                Types = ["env."],
                Secret = "filter-secret-filter",
            }
        );
        try
        {
            string vm = await CreateVmAsync();
            await Admin.Vms.StopAsync(vm);
            await Task.Delay(1500);

            lock (receiver.Requests)
            {
                receiver.Requests.Should().NotContain(r => r.Event == "vm.state");
            }
        }
        finally
        {
            await Admin.Webhooks.DeleteAsync(hook.Id);
        }
    }

    [Fact]
    public async Task Webhooks_need_the_permission_and_a_valid_url()
    {
        string user = NewUser(Permission.VmViewOwn);

        (await StatusOfAsync(() => ClientFor(user).Webhooks.ListAsync()))
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (
            await StatusOfAsync(() =>
                Admin.Webhooks.CreateAsync(new CreateWebhookRequest { Url = "ftp://x/y" })
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (
            await StatusOfAsync(() =>
                Admin.Webhooks.CreateAsync(new CreateWebhookRequest { Url = "not a url" })
            )
        )
            .Should()
            .Be(HttpStatusCode.BadRequest);
        (await StatusOfAsync(() => Admin.Webhooks.DeleteAsync("missing")))
            .Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Secrets_are_never_returned()
    {
        WebhookSubscription hook = await Admin.Webhooks.CreateAsync(
            new CreateWebhookRequest
            {
                Url = "http://127.0.0.1:1/x",
                Secret = "topsecret-topsecret",
            }
        );
        try
        {
            HttpClient http = Http();
            string body = await (await http.GetAsync("/api/webhooks")).Content.ReadAsStringAsync();

            body.Should().NotContain("topsecret");
        }
        finally
        {
            await Admin.Webhooks.DeleteAsync(hook.Id);
        }
    }
}
