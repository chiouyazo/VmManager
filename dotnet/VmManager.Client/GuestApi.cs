using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace VmManager.Client;

/// <summary>Final result of <see cref="GuestApi.RunAsync"/>.</summary>
public sealed class GuestExecResult
{
    public string Id { get; init; } = "";
    public GuestExecStatus Status { get; init; }
    public int? ExitCode { get; init; }
    public string Output { get; init; } = "";
    public string? Error { get; init; }
    public bool Succeeded => Status == GuestExecStatus.Completed && ExitCode == 0;
}

/// <summary>A server-sent event of an exec stream.</summary>
public sealed class GuestExecStreamEvent
{
    public string Event { get; init; } = "";
    public string Text { get; init; } = "";
    public long NextOffset { get; init; }
    public GuestExecInfo? Done { get; init; }
}

/// <summary>Run commands and move files inside a guest, and check readiness.</summary>
public sealed class GuestApi
{
    public const int DefaultChunkBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    private readonly ApiTransport _t;

    internal GuestApi(ApiTransport transport)
    {
        _t = transport;
    }

    public Task<VmReadyInfo> GetReadyAsync(
        string vmName,
        CancellationToken cancellationToken = default
    ) => _t.GetAsync<VmReadyInfo>($"{Base(vmName)}/ready", cancellationToken);

    /// <summary>Starts a job and returns immediately.</summary>
    public async Task<GuestExecInfo> StartAsync(
        string vmName,
        GuestExecRequest request,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Wait = false;
        return await _t.SendAsync<GuestExecInfo>(
            HttpMethod.Post,
            $"{Base(vmName)}/exec",
            request,
            cancellationToken
        );
    }

    public Task<GuestExecInfo> GetInfoAsync(
        string vmName,
        string execId,
        CancellationToken cancellationToken = default
    ) =>
        _t.GetAsync<GuestExecInfo>(
            $"{Base(vmName)}/exec/{ApiTransport.Escape(execId)}/info",
            cancellationToken
        );

    /// <summary>Reads output from a character offset. Poll with the returned <c>NextOffset</c>.</summary>
    public Task<GuestExecOutput> GetOutputAsync(
        string vmName,
        string execId,
        long offset = 0,
        string stream = "all",
        CancellationToken cancellationToken = default
    ) =>
        _t.GetAsync<GuestExecOutput>(
            $"{Base(vmName)}/exec/{ApiTransport.Escape(execId)}?offset={offset}&stream={ApiTransport.Escape(stream)}",
            cancellationToken
        );

    public Task CancelAsync(
        string vmName,
        string execId,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync(
            HttpMethod.Delete,
            $"{Base(vmName)}/exec/{ApiTransport.Escape(execId)}",
            null,
            cancellationToken
        );

    /// <summary>
    /// Runs a script or command and waits for it. <paramref name="onOutput"/> receives output as it
    /// arrives (polling by offset). The returned result carries the full output.
    /// </summary>
    public async Task<GuestExecResult> RunAsync(
        string vmName,
        GuestExecRequest request,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default
    )
    {
        GuestExecInfo started = await StartAsync(vmName, request, cancellationToken);
        System.Text.StringBuilder all = new System.Text.StringBuilder();
        long offset = 0;

        while (true)
        {
            GuestExecOutput chunk = await GetOutputAsync(
                vmName,
                started.Id,
                offset,
                "all",
                cancellationToken
            );
            if (chunk.Text.Length > 0)
            {
                all.Append(chunk.Text);
                onOutput?.Invoke(chunk.Text);
            }
            offset = chunk.NextOffset;

            if (chunk.Complete && chunk.Text.Length == 0)
            {
                GuestExecInfo info = await GetInfoAsync(vmName, started.Id, cancellationToken);
                return new GuestExecResult
                {
                    Id = started.Id,
                    Status = info.Status,
                    ExitCode = info.ExitCode,
                    Output = all.ToString(),
                    Error = info.Error,
                };
            }

            if (!chunk.Complete)
                await Task.Delay(PollInterval, cancellationToken);
        }
    }

    public Task<GuestExecResult> RunScriptAsync(
        string vmName,
        string script,
        int timeoutSeconds = 600,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default
    ) =>
        RunAsync(
            vmName,
            new GuestExecRequest { Script = script, TimeoutSeconds = timeoutSeconds },
            onOutput,
            cancellationToken
        );

    public Task<GuestExecResult> RunCommandAsync(
        string vmName,
        string command,
        IEnumerable<string>? arguments = null,
        int timeoutSeconds = 600,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default
    ) =>
        RunAsync(
            vmName,
            new GuestExecRequest
            {
                Command = command,
                Arguments = [.. arguments ?? []],
                TimeoutSeconds = timeoutSeconds,
            },
            onOutput,
            cancellationToken
        );

    /// <summary>Streams a running job over server-sent events until it ends.</summary>
    public async IAsyncEnumerable<GuestExecStreamEvent> StreamAsync(
        string vmName,
        string execId,
        long offset = 0,
        [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default
    )
    {
        string path = $"{Base(vmName)}/exec/{ApiTransport.Escape(execId)}/stream?offset={offset}";
        await foreach (SseMessage message in _t.ReadSseAsync(path, cancellationToken))
        {
            using JsonDocument doc = JsonDocument.Parse(message.Data);
            if (message.Event == "output")
            {
                yield return new GuestExecStreamEvent
                {
                    Event = "output",
                    Text = doc.RootElement.GetProperty("text").GetString() ?? "",
                    NextOffset = doc.RootElement.GetProperty("nextOffset").GetInt64(),
                };
            }
            else if (message.Event == "done")
            {
                yield return new GuestExecStreamEvent
                {
                    Event = "done",
                    Done = doc.RootElement.Deserialize<GuestExecInfo>(ApiTransport.Json),
                };
                yield break;
            }
        }
    }

    /// <summary>
    /// Uploads a stream in chunks. When <paramref name="resume"/> is set and the guest already holds
    /// a shorter file, the upload continues at that length.
    /// </summary>
    public async Task<GuestFileInfo> UploadAsync(
        string vmName,
        string guestPath,
        Stream content,
        int chunkBytes = DefaultChunkBytes,
        bool resume = false,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkBytes, 1);

        long offset = 0;
        if (resume && content.CanSeek)
        {
            GuestFileInfo existing = await StatAsync(vmName, guestPath, cancellationToken);
            if (existing.Exists && existing.Size > 0 && existing.Size <= content.Length)
            {
                offset = existing.Size;
                content.Seek(offset, SeekOrigin.Begin);
            }
        }

        byte[] buffer = new byte[chunkBytes];
        GuestFileInfo? last = null;
        bool wroteAny = false;

        while (true)
        {
            int filled = await ReadFullAsync(content, buffer, cancellationToken);
            if (filled == 0 && (wroteAny || offset > 0))
                break;

            last = await PutChunkAsync(
                vmName,
                guestPath,
                offset,
                buffer.AsMemory(0, filled),
                cancellationToken
            );
            wroteAny = true;
            offset += filled;
            progress?.Report(offset);

            if (filled < chunkBytes)
                break;
        }

        return last ?? await StatAsync(vmName, guestPath, cancellationToken);
    }

    public Task<GuestFileInfo> UploadAsync(
        string vmName,
        string guestPath,
        byte[] content,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(content);
        return UploadAsync(
            vmName,
            guestPath,
            new MemoryStream(content, false),
            DefaultChunkBytes,
            false,
            null,
            cancellationToken
        );
    }

    /// <summary>Downloads a guest file into <paramref name="destination"/>.</summary>
    public async Task<long> DownloadAsync(
        string vmName,
        string guestPath,
        Stream destination,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(destination);

        using HttpRequestMessage request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{Base(vmName)}/files?path={ApiTransport.Escape(guestPath)}"
        );
        using HttpResponseMessage response = await _t.Http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken
        );
        await ThrowIfErrorAsync(response, cancellationToken);

        await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await source.CopyToAsync(destination, cancellationToken);
        return response.Content.Headers.ContentLength ?? destination.Length;
    }

    public async Task<byte[]> DownloadAsync(
        string vmName,
        string guestPath,
        CancellationToken cancellationToken = default
    )
    {
        using MemoryStream buffer = new MemoryStream();
        await DownloadAsync(vmName, guestPath, buffer, cancellationToken);
        return buffer.ToArray();
    }

    public Task<GuestFileInfo> StatAsync(
        string vmName,
        string guestPath,
        CancellationToken cancellationToken = default
    ) =>
        _t.GetAsync<GuestFileInfo>(
            $"{Base(vmName)}/files/stat?path={ApiTransport.Escape(guestPath)}",
            cancellationToken
        );

    public Task<List<GuestFileInfo>> ListAsync(
        string vmName,
        string guestPath,
        CancellationToken cancellationToken = default
    ) =>
        _t.GetAsync<List<GuestFileInfo>>(
            $"{Base(vmName)}/files/list?path={ApiTransport.Escape(guestPath)}",
            cancellationToken
        );

    public Task DeleteAsync(
        string vmName,
        string guestPath,
        CancellationToken cancellationToken = default
    ) =>
        _t.SendAsync(
            HttpMethod.Delete,
            $"{Base(vmName)}/files?path={ApiTransport.Escape(guestPath)}",
            null,
            cancellationToken
        );

    private async Task<GuestFileInfo> PutChunkAsync(
        string vmName,
        string guestPath,
        long offset,
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken
    )
    {
        using HttpRequestMessage request = new HttpRequestMessage(
            HttpMethod.Put,
            $"{Base(vmName)}/files?path={ApiTransport.Escape(guestPath)}&offset={offset}"
        )
        {
            Content = new ReadOnlyMemoryContent(data),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using HttpResponseMessage response = await _t.Http.SendAsync(request, cancellationToken);
        await ThrowIfErrorAsync(response, cancellationToken);
        GuestFileInfo? info = await response.Content.ReadFromJsonAsync<GuestFileInfo>(
            ApiTransport.Json,
            cancellationToken
        );
        return info
            ?? throw new VmManagerApiException(response.StatusCode, "Empty upload response.");
    }

    private static async Task ThrowIfErrorAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        if (response.IsSuccessStatusCode)
            return;

        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        string message = $"{(int)response.StatusCode} {response.ReasonPhrase}";
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out JsonElement error))
                message = error.GetString() ?? message;
        }
        catch (JsonException)
        {
            // Not a JSON error body.
        }
        throw new VmManagerApiException(response.StatusCode, message, body);
    }

    private static async Task<int> ReadFullAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken cancellationToken
    )
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    private static string Base(string vmName) => $"api/vms/{ApiTransport.Escape(vmName)}";
}
