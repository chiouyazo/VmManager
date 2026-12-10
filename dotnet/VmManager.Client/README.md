# VmManager.Client

Typed .NET client for the VmManager agent REST API. It depends only on `VmManager.Contracts` (the DTOs) and the base class library.

```csharp
using VmManager.Client;
using VmManager.Contracts.Models;

using VmManagerClient client = new(new VmManagerClientOptions
{
    BaseAddress = new Uri("https://vmmanager.lab.example.com:18275/"),
    Token = Environment.GetEnvironmentVariable("VMMANAGER_TOKEN"),
});

AuthenticatedUser me = await client.Auth.GetCurrentUserAsync();
```

Authentication: set `Token` (Bearer) or `Username` and `Password` (Basic). To use your own `HttpClient` (for example from `IHttpClientFactory` or a test server) pass it to `new VmManagerClient(httpClient, options)`; its `BaseAddress` must be set.

## Sub-clients

| Property | Covers |
|---|---|
| `Auth` | current user, permissions, token info |
| `Tokens` | personal and service tokens |
| `Vms` | list with label filter, get, start/stop/reset/delete, rename, notes, labels and TTL, endpoints, network info and probes, `WaitUntilReadyAsync` |
| `Snapshots` | list, create, restore, delete, clone |
| `Templates` | list, create from a VM, create a VM from a template, delete |
| `Tasks` | task status, `WaitAsync` (throws when the task failed) |
| `Environments` | provision, `WaitAsync` (long poll), `ProvisionAndWaitAsync`, reset, resume, extend, delete, log |
| `Pools` | pool CRUD, `ClaimAsync`, metrics, VMs |
| `Guest` | `RunAsync`/`RunScriptAsync`/`RunCommandAsync`, `StartAsync`, output by offset, `StreamAsync` (SSE), cancel, chunked `UploadAsync` (with resume and progress), `DownloadAsync`, stat, list, delete, ready |
| `Tunnel` | `OpenAsync` (WebSocket), `OpenEndpointAsync`, `ForwardAsync` (local TCP listener to a VM port) |
| `Events` | `StreamAsync`, `WatchAsync` (reconnects with backoff and resumes), `GetRecentAsync`, `WaitForAsync` |
| `Profiles` | shell profiles, profiles for a VM, RDP file download |
| `Webhooks` | webhook management |

Errors: any non-success status raises `VmManagerApiException` (`StatusCode`, `Message` taken from the `error` field of the response body).

## Examples

Provision, run something, copy a file, tear down:

```csharp
EnvironmentView env = await client.Environments.ProvisionAndWaitAsync(
    new EnvironmentProvisionRequest { Key = "ci-1234", Template = "steps-2025", TtlMinutes = 120 });

GuestExecResult result = await client.Guest.RunScriptAsync(
    env.VmName, "Get-Service steps* | Out-String", onOutput: Console.Write);

await using FileStream stream = File.OpenRead("package.zip");
await client.Guest.UploadAsync(env.VmName, @"C:\drop\package.zip", stream, resume: true);

await client.Environments.DeleteAsync(env.Key);
```

Claim a warm VM and reach SQL Server on it from the local machine:

```csharp
ClaimPoolResponse claim = await client.Pools.ClaimAsync("steps-ci", new ClaimPoolRequest { WaitSeconds = 120, TtlMinutes = 60 });
await using TunnelForwarder tunnel = await client.Tunnel.ForwardAsync(claim.VmName, remotePort: 1433, localPort: 14330);
// connect to 127.0.0.1:14330
```

Watch events:

```csharp
await foreach (VmEvent evt in client.Events.WatchAsync(new EventFilter { EnvironmentKey = "ci-1234" }, cancellationToken: ct))
    Console.WriteLine($"{evt.Type} {evt.State}");
```

## Notes

* `Tunnel` uses `ClientWebSocket` with the `Authorization` header. Set `VmManagerClientOptions.WebSocketConnector` to plug in another transport (the test suite uses the ASP.NET Core test server this way).
* `Guest.UploadAsync` splits the stream into 4 MiB requests; the agent splits them again for the guest channel. Resuming continues at the length of an existing guest file.
* The QEMU guest agent transport returns command output only after the process ended; WinRM streams live.
