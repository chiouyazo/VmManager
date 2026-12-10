using System.Text;
using System.Xml;
using System.Xml.Linq;
using VmManager.Contracts.Models;

namespace VmManager.Backends.Shared;

public class WinRmClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _endpoint;

    private static readonly XNamespace Soap = "http://www.w3.org/2003/05/soap-envelope";
    private static readonly XNamespace Wsman = "http://schemas.dmtf.org/wbem/wsman/1/wsman.xsd";
    private static readonly XNamespace Wsa = "http://schemas.xmlsoap.org/ws/2004/08/addressing";
    private static readonly XNamespace Shell =
        "http://schemas.microsoft.com/wbem/wsman/1/windows/shell";

    private static readonly string ShellResourceUri =
        "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/cmd";

    public const int MaxResponseBytes = 16 * 1024 * 1024;

    public WinRmClient(string host, string username, string password)
        : this(host, username, password, GuestNetworkPolicy.Current) { }

    public WinRmClient(string host, string username, string password, SecuritySettings security)
    {
        ArgumentNullException.ThrowIfNull(security);
        if (!GuestNetworkPolicy.IsAllowed(host, security, out string reason))
            throw new GuestAddressRejectedException($"Guest address rejected: {reason}.");

        bool https = security.WinRmUseHttps;
        bool negotiate = string.Equals(
            security.WinRmAuthentication,
            SecuritySettings.AuthenticationNegotiate,
            StringComparison.OrdinalIgnoreCase
        );
        if (negotiate && !https)
            throw new InvalidOperationException(
                "WinRM Negotiate authentication requires Security.WinRmUseHttps."
            );

        string hostPart = host.Contains(':') ? $"[{host}]" : host;
        _endpoint = https
            ? $"https://{hostPart}:{security.WinRmHttpsPort}/wsman"
            : $"http://{hostPart}:5985/wsman";

        HttpClientHandler handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
        };
        if (https && !security.WinRmValidateCertificate)
            handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;

        if (negotiate)
        {
            string domain = "";
            string user = username;
            int slash = username.IndexOf('\\');
            if (slash > 0)
            {
                domain = username[..slash];
                user = username[(slash + 1)..];
            }
            handler.Credentials = new System.Net.NetworkCredential(user, password, domain);
        }

        _http = new HttpClient(handler, true) { Timeout = TimeSpan.FromMinutes(5) };
        if (!negotiate)
        {
            string credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{username}:{password}")
            );
            _http.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);
        }
    }

    public Task<WinRmResult> RunPowerShellAsync(string script) =>
        RunPowerShellAsync(script, null, null, CancellationToken.None);

    /// <summary>
    /// Runs a PowerShell script, reporting output as it arrives. Optional <paramref name="stdin"/>
    /// text is sent to the process input stream before the end-of-input marker.
    /// </summary>
    public async Task<WinRmResult> RunPowerShellAsync(
        string script,
        Action<WinRmStream, string>? onOutput,
        string? stdin,
        CancellationToken cancellationToken
    )
    {
        string shellId = await CreateShellAsync(cancellationToken);
        try
        {
            string encodedCommand = Convert.ToBase64String(
                Encoding.Unicode.GetBytes("$ProgressPreference = 'SilentlyContinue'\n" + script)
            );
            string commandId = await ExecuteCommandAsync(
                shellId,
                "powershell",
                $"-NoProfile -NonInteractive -OutputFormat Text -EncodedCommand {encodedCommand}",
                stdin != null,
                cancellationToken
            );

            if (stdin != null)
                await SendInputAsync(shellId, commandId, stdin, cancellationToken);

            return await ReceiveOutputAsync(shellId, commandId, onOutput, cancellationToken);
        }
        finally
        {
            try
            {
                await DeleteShellAsync(shellId);
            }
            catch { }
        }
    }

    public async Task<WinRmResult> RunCmdAsync(string script)
    {
        string shellId = await CreateShellAsync(CancellationToken.None);
        try
        {
            string commandId = await ExecuteCommandAsync(
                shellId,
                "cmd",
                $"/c {script}",
                false,
                CancellationToken.None
            );

            return await ReceiveOutputAsync(shellId, commandId, null, CancellationToken.None);
        }
        finally
        {
            try
            {
                await DeleteShellAsync(shellId);
            }
            catch { }
        }
    }

    private async Task<string> CreateShellAsync(CancellationToken cancellationToken)
    {
        XElement body = new XElement(
            Shell + "Shell",
            new XElement(Shell + "InputStreams", "stdin"),
            new XElement(Shell + "OutputStreams", "stdout stderr")
        );

        XElement envelope = BuildEnvelope(
            ShellResourceUri,
            "http://schemas.xmlsoap.org/ws/2004/09/transfer/Create",
            body,
            new XElement(
                Wsman + "OptionSet",
                new XElement(Wsman + "Option", new XAttribute("Name", "WINRS_NOPROFILE"), "FALSE"),
                new XElement(Wsman + "Option", new XAttribute("Name", "WINRS_CODEPAGE"), "65001")
            )
        );

        XDocument response = await SendAsync(envelope, cancellationToken);
        XElement? shellIdEl = response.Descendants(Shell + "ShellId").FirstOrDefault();
        return shellIdEl?.Value
            ?? throw new InvalidOperationException("No ShellId in create shell response");
    }

    private async Task<string> ExecuteCommandAsync(
        string shellId,
        string command,
        string arguments,
        bool stdinIsPipe,
        CancellationToken cancellationToken
    )
    {
        XElement body = new XElement(
            Shell + "CommandLine",
            new XElement(Shell + "Command", command),
            new XElement(Shell + "Arguments", arguments)
        );

        XElement envelope = BuildEnvelope(
            ShellResourceUri,
            "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/Command",
            body,
            new XElement(
                Wsman + "OptionSet",
                new XElement(
                    Wsman + "Option",
                    new XAttribute("Name", "WINRS_CONSOLEMODE_STDIN"),
                    stdinIsPipe ? "FALSE" : "TRUE"
                ),
                new XElement(
                    Wsman + "Option",
                    new XAttribute("Name", "WINRS_SKIP_CMD_SHELL"),
                    "FALSE"
                )
            ),
            shellId
        );

        XDocument response = await SendAsync(envelope, cancellationToken);
        XElement? commandIdEl = response.Descendants(Shell + "CommandId").FirstOrDefault();
        return commandIdEl?.Value
            ?? throw new InvalidOperationException("No CommandId in execute response");
    }

    private async Task<WinRmResult> ReceiveOutputAsync(
        string shellId,
        string commandId,
        Action<WinRmStream, string>? onOutput,
        CancellationToken cancellationToken
    )
    {
        StringBuilder stdout = new StringBuilder();
        StringBuilder stderr = new StringBuilder();
        int exitCode = -1;

        while (true)
        {
            XElement body = new XElement(
                Shell + "Receive",
                new XElement(
                    Shell + "DesiredStream",
                    new XAttribute("CommandId", commandId),
                    "stdout stderr"
                )
            );

            XElement envelope = BuildEnvelope(
                ShellResourceUri,
                "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/Receive",
                body,
                selectorShellId: shellId
            );

            XDocument response = await SendAsync(envelope, cancellationToken);

            foreach (XElement stream in response.Descendants(Shell + "Stream"))
            {
                string streamName = stream.Attribute("Name")?.Value ?? "";
                string content = stream.Value;
                if (string.IsNullOrEmpty(content))
                    continue;

                byte[] decoded = Convert.FromBase64String(content);
                string text = Encoding.UTF8.GetString(decoded);

                if (streamName == "stdout")
                {
                    stdout.Append(text);
                    onOutput?.Invoke(WinRmStream.StdOut, text);
                }
                else if (streamName == "stderr")
                {
                    stderr.Append(text);
                    onOutput?.Invoke(WinRmStream.StdErr, text);
                }
            }

            XElement? exitCodeEl = response.Descendants(Shell + "ExitCode").FirstOrDefault();
            if (exitCodeEl != null)
            {
                exitCode = int.Parse(exitCodeEl.Value);
                break;
            }

            XElement? stateEl = response.Descendants(Shell + "CommandState").FirstOrDefault();
            string? state = stateEl?.Attribute("State")?.Value;
            if (state != null && state.EndsWith("Done"))
            {
                exitCodeEl = response.Descendants(Shell + "ExitCode").FirstOrDefault();
                exitCode = exitCodeEl != null ? int.Parse(exitCodeEl.Value) : 0;
                break;
            }
        }

        return new WinRmResult(exitCode, stdout.ToString(), stderr.ToString());
    }

    private async Task SendInputAsync(
        string shellId,
        string commandId,
        string input,
        CancellationToken cancellationToken
    )
    {
        const int chunkSize = 120_000;
        byte[] bytes = Encoding.UTF8.GetBytes(input);
        int offset = 0;
        do
        {
            int count = Math.Min(chunkSize, bytes.Length - offset);
            bool last = offset + count >= bytes.Length;
            XElement stream = new XElement(
                Shell + "Stream",
                new XAttribute("Name", "stdin"),
                new XAttribute("CommandId", commandId),
                Convert.ToBase64String(bytes, offset, count)
            );
            if (last)
                stream.Add(new XAttribute("End", "true"));

            XElement envelope = BuildEnvelope(
                ShellResourceUri,
                "http://schemas.microsoft.com/wbem/wsman/1/windows/shell/Send",
                new XElement(Shell + "Send", stream),
                selectorShellId: shellId
            );
            await SendAsync(envelope, cancellationToken);
            offset += count;
        } while (offset < bytes.Length);
    }

    private async Task DeleteShellAsync(string shellId)
    {
        XElement envelope = BuildEnvelope(
            ShellResourceUri,
            "http://schemas.xmlsoap.org/ws/2004/09/transfer/Delete",
            selectorShellId: shellId
        );

        await SendAsync(envelope);
    }

    private XElement BuildEnvelope(
        string resourceUri,
        string action,
        XElement? body = null,
        XElement? optionSet = null,
        string? selectorShellId = null
    )
    {
        XElement header = new XElement(
            Soap + "Header",
            new XElement(Wsa + "To", _endpoint),
            new XElement(
                Wsman + "ResourceURI",
                new XAttribute(Soap + "mustUnderstand", "true"),
                resourceUri
            ),
            new XElement(
                Wsa + "ReplyTo",
                new XElement(
                    Wsa + "Address",
                    "http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous"
                )
            ),
            new XElement(Wsa + "Action", new XAttribute(Soap + "mustUnderstand", "true"), action),
            new XElement(
                Wsman + "MaxEnvelopeSize",
                new XAttribute(Soap + "mustUnderstand", "true"),
                "512000"
            ),
            new XElement(Wsa + "MessageID", $"uuid:{Guid.NewGuid()}"),
            new XElement(Wsman + "OperationTimeout", "PT300S")
        );

        if (selectorShellId != null)
        {
            header.Add(
                new XElement(
                    Wsman + "SelectorSet",
                    new XElement(
                        Wsman + "Selector",
                        new XAttribute("Name", "ShellId"),
                        selectorShellId
                    )
                )
            );
        }

        if (optionSet != null)
            header.Add(optionSet);

        XElement envelope = new XElement(
            Soap + "Envelope",
            header,
            new XElement(Soap + "Body", body)
        );

        return envelope;
    }

    private async Task<XDocument> SendAsync(
        XElement envelope,
        CancellationToken cancellationToken = default
    )
    {
        StringContent content = new StringContent(
            envelope.ToString(),
            Encoding.UTF8,
            "application/soap+xml"
        );

        using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = content,
        };
        using HttpResponseMessage response = await _http.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken
        );
        string responseBody = await ReadBoundedAsync(response.Content, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            string snippet = responseBody.Length > 2000 ? responseBody[..2000] : responseBody;
            throw new InvalidOperationException(
                $"WinRM request failed ({response.StatusCode}): {snippet}"
            );
        }

        return ParseSecure(responseBody);
    }

    public static XDocument ParseSecure(string xml)
    {
        XmlReaderSettings settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxResponseBytes,
            MaxCharactersFromEntities = 0,
        };
        using StringReader text = new StringReader(xml);
        using XmlReader reader = XmlReader.Create(text, settings);
        return XDocument.Load(reader);
    }

    private static async Task<string> ReadBoundedAsync(
        HttpContent content,
        CancellationToken cancellationToken
    )
    {
        if (content.Headers.ContentLength > MaxResponseBytes)
            throw new InvalidOperationException("WinRM response exceeds the size limit.");

        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken);
        using MemoryStream buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
                throw new InvalidOperationException("WinRM response exceeds the size limit.");
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}

public enum WinRmStream
{
    StdOut,
    StdErr,
}

public record WinRmResult(int ExitCode, string StdOut, string StdErr);
