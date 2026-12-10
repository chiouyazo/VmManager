using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace VmManager.Client;

/// <summary>Raised when the agent answers with a non-success status code.</summary>
public sealed class VmManagerApiException : Exception
{
    public VmManagerApiException(HttpStatusCode statusCode, string message, string? body = null)
        : base(message)
    {
        StatusCode = statusCode;
        ResponseBody = body;
    }

    public HttpStatusCode StatusCode { get; }
    public string? ResponseBody { get; }
}

/// <summary>One server-sent event.</summary>
public sealed record SseMessage(string Event, string Data, string? Id);

internal sealed class ApiTransport
{
    internal static readonly JsonSerializerOptions Json = new JsonSerializerOptions(
        JsonSerializerDefaults.Web
    );

    private readonly HttpClient _http;

    public ApiTransport(HttpClient http)
    {
        _http = http;
    }

    public HttpClient Http => _http;

    public async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _http.GetAsync(path, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    public async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken
    )
    {
        using HttpRequestMessage request = CreateRequest(method, path, body);
        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await ReadAsync<T>(response, cancellationToken);
    }

    public async Task SendAsync(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken
    )
    {
        using HttpRequestMessage request = CreateRequest(method, path, body);
        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<string> GetStringAsync(string path, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _http.GetAsync(path, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    public async Task<byte[]> GetBytesAsync(string path, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _http.GetAsync(path, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    /// <summary>Sends the request and returns the response with its status unchecked, so callers can map 202/404 themselves.</summary>
    public async Task<(HttpStatusCode Status, T? Body)> TrySendAsync<T>(
        HttpMethod method,
        string path,
        object? body,
        CancellationToken cancellationToken
    )
        where T : class
    {
        using HttpRequestMessage request = CreateRequest(method, path, body);
        using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return (response.StatusCode, null);

        await EnsureSuccessAsync(response, cancellationToken);
        T? value = await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken);
        return (response.StatusCode, value);
    }

    public async IAsyncEnumerable<SseMessage> ReadSseAsync(
        string path,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.Add(new("text/event-stream"));
        using HttpResponseMessage response = await _http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken
        );
        await EnsureSuccessAsync(response, cancellationToken);

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using StreamReader reader = new StreamReader(stream, Encoding.UTF8);

        string eventName = "message";
        StringBuilder data = new StringBuilder();
        string? id = null;

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Length > 0)
                    yield return new SseMessage(eventName, data.ToString(), id);
                eventName = "message";
                data.Clear();
                id = null;
            }
            else if (line.StartsWith(':'))
            {
                continue;
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventName = line["event:".Length..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                    data.Append('\n');
                data.Append(line["data:".Length..].TrimStart());
            }
            else if (line.StartsWith("id:", StringComparison.Ordinal))
            {
                id = line["id:".Length..].Trim();
            }
        }
    }

    public static string Escape(string value) => Uri.EscapeDataString(value);

    private static HttpRequestMessage CreateRequest(HttpMethod method, string path, object? body)
    {
        HttpRequestMessage request = new HttpRequestMessage(method, path);
        if (body != null)
            request.Content = JsonContent.Create(body, body.GetType(), null, Json);
        return request;
    }

    private static async Task<T> ReadAsync<T>(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        T? value = await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken);
        return value
            ?? throw new VmManagerApiException(
                response.StatusCode,
                "The agent returned an empty response."
            );
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        if (response.IsSuccessStatusCode)
            return;

        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        string message =
            ExtractError(body) ?? $"{(int)response.StatusCode} {response.ReasonPhrase}";
        throw new VmManagerApiException(response.StatusCode, message, body);
    }

    private static string? ExtractError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (
                doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out JsonElement error)
                && error.ValueKind == JsonValueKind.String
            )
                return error.GetString();
        }
        catch (JsonException)
        {
            return body.Length > 300 ? body[..300] : body;
        }
        return null;
    }
}
