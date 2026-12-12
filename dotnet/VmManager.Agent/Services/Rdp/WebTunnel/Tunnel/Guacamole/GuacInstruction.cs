using System.Text;

namespace VmManager.Agent.Services.Rdp.WebTunnel.Tunnel.Guacamole;

public sealed record GuacInstruction(string Opcode, IReadOnlyList<string> Args)
{
    public const string InternalOpcode = "";

    public static GuacInstruction Create(string opcode, params string[] args)
    {
        return new GuacInstruction(opcode, args);
    }

    public string Encode()
    {
        StringBuilder builder = new StringBuilder();
        AppendElement(builder, Opcode);
        foreach (string arg in Args)
        {
            builder.Append(',');
            AppendElement(builder, arg);
        }
        builder.Append(';');
        return builder.ToString();
    }

    private static void AppendElement(StringBuilder builder, string value)
    {
        builder.Append(CodePointLength(value)).Append('.').Append(value);
    }

    internal static int CodePointLength(string value)
    {
        int length = 0;
        foreach (char character in value)
        {
            if (!char.IsLowSurrogate(character))
                length++;
        }
        return length;
    }
}
