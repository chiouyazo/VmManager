namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel.Guacamole;

public sealed class GuacInstructionParser
{
    private const int MaxElementLength = 4 * 1024 * 1024;

    private char[] _buffer = new char[8192];
    private int _start;
    private int _end;

    public void Feed(ReadOnlySpan<char> chars)
    {
        if (_start == _end)
        {
            _start = 0;
            _end = 0;
        }

        if (_end + chars.Length > _buffer.Length)
        {
            int pending = _end - _start;
            char[] target =
                pending + chars.Length > _buffer.Length
                    ? new char[Math.Max(_buffer.Length * 2, pending + chars.Length)]
                    : _buffer;
            Array.Copy(_buffer, _start, target, 0, pending);
            _buffer = target;
            _start = 0;
            _end = pending;
        }

        chars.CopyTo(_buffer.AsSpan(_end));
        _end += chars.Length;
    }

    public GuacInstruction? TryRead()
    {
        int position = _start;
        List<string> elements = new List<string>();

        while (true)
        {
            int length = 0;
            int lengthEnd = position;
            while (true)
            {
                if (lengthEnd >= _end)
                    return null;

                char character = _buffer[lengthEnd];
                if (character == '.')
                    break;
                if (character < '0' || character > '9')
                    throw new FormatException("Invalid element length in Guacamole instruction.");

                length = (length * 10) + (character - '0');
                if (length > MaxElementLength)
                    throw new FormatException("Guacamole element exceeds the maximum length.");
                lengthEnd++;
            }

            if (lengthEnd == position)
                throw new FormatException("Missing element length in Guacamole instruction.");

            int valueStart = lengthEnd + 1;
            int valueEnd = valueStart;
            for (int remaining = length; remaining > 0; remaining--)
            {
                if (valueEnd >= _end)
                    return null;

                if (char.IsHighSurrogate(_buffer[valueEnd]))
                {
                    if (valueEnd + 1 >= _end)
                        return null;
                    valueEnd += 2;
                }
                else
                {
                    valueEnd++;
                }
            }

            if (valueEnd >= _end)
                return null;

            elements.Add(new string(_buffer, valueStart, valueEnd - valueStart));
            char terminator = _buffer[valueEnd];
            position = valueEnd + 1;

            if (terminator == ';')
            {
                _start = position;
                return new GuacInstruction(elements[0], elements.GetRange(1, elements.Count - 1));
            }

            if (terminator != ',')
                throw new FormatException("Invalid element terminator in Guacamole instruction.");
        }
    }

    public string TakeRemaining()
    {
        string remaining = new string(_buffer, _start, _end - _start);
        _start = 0;
        _end = 0;
        return remaining;
    }
}
