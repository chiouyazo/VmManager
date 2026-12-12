using System.Net.Sockets;
using System.Text;

namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel.Guacamole;

public sealed class GuacdConnection : IDisposable
{
    private const int ByteBufferSize = 16 * 1024;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly Decoder _decoder;
    private readonly byte[] _byteBuffer = new byte[ByteBufferSize];

    private GuacdConnection(
        TcpClient client,
        NetworkStream stream,
        Decoder decoder,
        string connectionId,
        string leftover
    )
    {
        _client = client;
        _stream = stream;
        _decoder = decoder;
        ConnectionId = connectionId;
        Leftover = leftover;
    }

    public string ConnectionId { get; }

    public string Leftover { get; private set; }

    public static async Task<GuacdConnection> OpenAsync(
        string host,
        int port,
        string select,
        IReadOnlyDictionary<string, string> parameters,
        ScreenSize size,
        IReadOnlyList<string> audioTypes,
        string timezone,
        CancellationToken cancellationToken
    )
    {
        TcpClient client = new TcpClient { NoDelay = true };
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken
            );
            timeout.CancelAfter(HandshakeTimeout);

            await client.ConnectAsync(host, port, timeout.Token);
            NetworkStream stream = client.GetStream();
            Decoder decoder = Encoding.UTF8.GetDecoder();
            GuacInstructionParser parser = new GuacInstructionParser();

            await WriteAsync(stream, GuacInstruction.Create("select", select), timeout.Token);
            GuacInstruction argsInstruction = await ReadInstructionAsync(
                stream,
                decoder,
                parser,
                timeout.Token
            );
            if (argsInstruction.Opcode != "args")
                throw ToException(argsInstruction);

            await WriteAsync(
                stream,
                GuacInstruction.Create(
                    "size",
                    size.Width.ToString(),
                    size.Height.ToString(),
                    size.Dpi.ToString()
                ),
                timeout.Token
            );
            await WriteAsync(
                stream,
                GuacInstruction.Create("audio", audioTypes.ToArray()),
                timeout.Token
            );
            await WriteAsync(stream, GuacInstruction.Create("video"), timeout.Token);
            await WriteAsync(
                stream,
                GuacInstruction.Create("image", "image/png", "image/jpeg", "image/webp"),
                timeout.Token
            );
            await WriteAsync(stream, GuacInstruction.Create("timezone", timezone), timeout.Token);

            string[] values = new string[argsInstruction.Args.Count];
            for (int index = 0; index < values.Length; index++)
            {
                string name = argsInstruction.Args[index];
                if (name.StartsWith("VERSION_", StringComparison.Ordinal))
                    values[index] = name;
                else
                    values[index] = parameters.TryGetValue(name, out string? value) ? value : "";
            }
            await WriteAsync(stream, GuacInstruction.Create("connect", values), timeout.Token);

            GuacInstruction ready = await ReadInstructionAsync(
                stream,
                decoder,
                parser,
                timeout.Token
            );
            if (ready.Opcode != "ready")
                throw ToException(ready);

            string connectionId = ready.Args.Count > 0 ? ready.Args[0] : "";
            return new GuacdConnection(
                client,
                stream,
                decoder,
                connectionId,
                parser.TakeRemaining()
            );
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task<int> ReadCharsAsync(char[] buffer, CancellationToken cancellationToken)
    {
        while (true)
        {
            int read = await _stream.ReadAsync(_byteBuffer, cancellationToken);
            if (read == 0)
                return 0;

            int chars = _decoder.GetChars(_byteBuffer, 0, read, buffer, 0);
            if (chars > 0)
                return chars;
        }
    }

    public Task WriteAsync(GuacInstruction instruction, CancellationToken cancellationToken)
    {
        return WriteAsync(_stream, instruction, cancellationToken);
    }

    public string TakeLeftover()
    {
        string leftover = Leftover;
        Leftover = "";
        return leftover;
    }

    public void Dispose()
    {
        _client.Dispose();
    }

    public static int MaxCharsPerRead => ByteBufferSize + 8;

    private static async Task WriteAsync(
        NetworkStream stream,
        GuacInstruction instruction,
        CancellationToken cancellationToken
    )
    {
        byte[] bytes = Encoding.UTF8.GetBytes(instruction.Encode());
        await stream.WriteAsync(bytes, cancellationToken);
    }

    private static async Task<GuacInstruction> ReadInstructionAsync(
        NetworkStream stream,
        Decoder decoder,
        GuacInstructionParser parser,
        CancellationToken cancellationToken
    )
    {
        byte[] bytes = new byte[ByteBufferSize];
        char[] chars = new char[MaxCharsPerRead];

        while (true)
        {
            GuacInstruction? instruction = parser.TryRead();
            if (instruction != null)
                return instruction;

            int read = await stream.ReadAsync(bytes, cancellationToken);
            if (read == 0)
                throw new IOException("guacd closed the connection during the handshake.");

            int count = decoder.GetChars(bytes, 0, read, chars, 0);
            parser.Feed(chars.AsSpan(0, count));
        }
    }

    private static GuacdException ToException(GuacInstruction instruction)
    {
        if (instruction.Opcode == "error")
        {
            string message = instruction.Args.Count > 0 ? instruction.Args[0] : "guacd error";
            string status = instruction.Args.Count > 1 ? instruction.Args[1] : "";
            return new GuacdException(message, status);
        }

        return new GuacdException($"Unexpected guacd instruction '{instruction.Opcode}'.", "");
    }
}
