using System.Text;

namespace VmManager.Agent.Features.Rdp;

public sealed class RdpFileOptions
{
    public required RdpMode Mode { get; init; }
    public required string Address { get; init; }
    public required string Username { get; init; }
    public string Program { get; init; } = "";
    public string Arguments { get; init; } = "";
    public string WorkingDirectory { get; init; } = "";
    public string DisplayName { get; init; } = "";
}

/// <summary>Generates <c>.rdp</c> files for the three connection modes.</summary>
public static class RdpFileBuilder
{
    public static string Build(RdpFileOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Guard(options.Address);
        Guard(options.Username);
        Guard(options.Program);
        Guard(options.Arguments);
        Guard(options.WorkingDirectory);
        Guard(options.DisplayName);

        StringBuilder sb = new StringBuilder();
        Line(sb, "full address:s:" + options.Address);
        Line(sb, "username:s:" + options.Username);
        Line(sb, "prompt for credentials:i:0");
        Line(sb, "enablecredsspsupport:i:1");

        switch (options.Mode)
        {
            case RdpMode.Shell:
                if (string.IsNullOrWhiteSpace(options.Program))
                    throw new ArgumentException("Shell mode needs a program.");
                Line(sb, "alternate shell:s:" + Join(options.Program, options.Arguments));
                if (!string.IsNullOrWhiteSpace(options.WorkingDirectory))
                    Line(sb, "shell working directory:s:" + options.WorkingDirectory);
                break;

            case RdpMode.RemoteApp:
                if (string.IsNullOrWhiteSpace(options.Program))
                    throw new ArgumentException("RemoteApp mode needs a program.");
                Line(sb, "remoteapplicationmode:i:1");
                Line(sb, "remoteapplicationprogram:s:" + options.Program);
                Line(
                    sb,
                    "remoteapplicationname:s:"
                        + (
                            string.IsNullOrWhiteSpace(options.DisplayName)
                                ? options.Program
                                : options.DisplayName
                        )
                );
                if (!string.IsNullOrWhiteSpace(options.Arguments))
                    Line(sb, "remoteapplicationcmdline:s:" + options.Arguments);
                if (!string.IsNullOrWhiteSpace(options.WorkingDirectory))
                    Line(sb, "shell working directory:s:" + options.WorkingDirectory);
                Line(sb, "disableremoteappcapscheck:i:1");
                break;
        }

        return sb.ToString();
    }

    private static string Join(string program, string arguments)
    {
        string quoted =
            program.Contains(' ', StringComparison.Ordinal) && !program.StartsWith('"')
                ? "\"" + program + "\""
                : program;
        return string.IsNullOrWhiteSpace(arguments) ? quoted : quoted + " " + arguments;
    }

    private static void Line(StringBuilder sb, string value) => sb.Append(value).Append("\r\n");

    private static void Guard(string value)
    {
        if ((value ?? "").Any(char.IsControl))
            throw new ArgumentException("RDP file values may not contain control characters.");
    }
}
