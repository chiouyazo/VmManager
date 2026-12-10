using FluentAssertions;
using VmManager.Agent.Features.Guest;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class GuestScriptBuilderTests
{
    [Fact]
    public void BuildExecScript_requires_exactly_one_of_script_and_command()
    {
        Action none = () => GuestScriptBuilder.BuildExecScript(new GuestExecRequest());
        Action both = () =>
            GuestScriptBuilder.BuildExecScript(
                new GuestExecRequest { Script = "x", Command = "y" }
            );

        none.Should().Throw<ArgumentException>();
        both.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void BuildExecScript_quotes_arguments_and_propagates_exit_code()
    {
        string script = GuestScriptBuilder.BuildExecScript(
            new GuestExecRequest { Command = "C:\\tools\\a b.exe", Arguments = ["it's", "x y"] }
        );

        script.Should().Contain("& 'C:\\tools\\a b.exe' 'it''s' 'x y'");
        script.Should().Contain("exit $LASTEXITCODE");
    }

    [Fact]
    public void BuildExecScript_sets_environment_and_working_directory()
    {
        string script = GuestScriptBuilder.BuildExecScript(
            new GuestExecRequest
            {
                Script = "Write-Output $env:FOO",
                Environment = new Dictionary<string, string> { ["FOO"] = "ba'r" },
                WorkingDirectory = "C:\\work",
            }
        );

        script.Should().Contain("SetEnvironmentVariable('FOO', 'ba''r', 'Process')");
        script.Should().Contain("Set-Location -LiteralPath 'C:\\work'");
        script.Should().Contain("Write-Output $env:FOO");
    }

    [Theory]
    [InlineData("1BAD")]
    [InlineData("A=B")]
    [InlineData("a b")]
    [InlineData("")]
    public void BuildExecScript_rejects_invalid_environment_names(string name)
    {
        Action act = () =>
            GuestScriptBuilder.BuildExecScript(
                new GuestExecRequest
                {
                    Script = "x",
                    Environment = new Dictionary<string, string> { [name] = "v" },
                }
            );

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void BuildExecScript_wraps_cmd_scripts_in_a_temporary_file()
    {
        string script = GuestScriptBuilder.BuildExecScript(
            new GuestExecRequest { Script = "echo hi", Shell = "cmd" }
        );

        script.Should().Contain("cmd.exe /c $vmmCmd");
        script.Should().Contain("Remove-Item");
    }

    [Fact]
    public void BuildSystemWrapper_uses_a_scheduled_task_as_system_and_reads_the_script_from_stdin()
    {
        string wrapper = GuestScriptBuilder.SystemWrapperScript;

        wrapper.Should().Contain("[Console]::In.ReadToEnd()");
        wrapper.Should().Contain("Register-ScheduledTask");
        wrapper.Should().Contain("NT AUTHORITY\\SYSTEM");
        wrapper.Should().Contain("Unregister-ScheduledTask");
        wrapper.Should().Contain("exit $vmmExit");
    }

    [Theory]
    [InlineData("plain", "'plain'")]
    [InlineData("it's", "'it''s'")]
    [InlineData("", "''")]
    public void Quote_escapes_single_quotes(string input, string expected)
    {
        GuestScriptBuilder.Quote(input).Should().Be(expected);
    }
}

public sealed class ExecOutputBufferTests
{
    [Fact]
    public void Read_returns_text_from_offset_and_next_offset()
    {
        ExecOutputBuffer buffer = new ExecOutputBuffer();
        buffer.Append(GuestOutputKind.StdOut, "hello ");
        buffer.Append(GuestOutputKind.StdOut, "world");

        (string all, long next) = buffer.Read(0);
        (string rest, long next2) = buffer.Read(6);

        all.Should().Be("hello world");
        next.Should().Be(11);
        rest.Should().Be("world");
        next2.Should().Be(11);
    }

    [Fact]
    public void Read_separates_streams()
    {
        ExecOutputBuffer buffer = new ExecOutputBuffer();
        buffer.Append(GuestOutputKind.StdOut, "out");
        buffer.Append(GuestOutputKind.StdErr, "err");

        buffer.Read(0, "stdout").Text.Should().Be("out");
        buffer.Read(0, "stderr").Text.Should().Be("err");
        buffer.Read(0).Text.Should().Be("outerr");
    }

    [Fact]
    public void Read_beyond_end_returns_empty_text()
    {
        ExecOutputBuffer buffer = new ExecOutputBuffer();
        buffer.Append(GuestOutputKind.StdOut, "abc");

        buffer.Read(99).Text.Should().BeEmpty();
        buffer.Read(-5).Text.Should().Be("abc");
    }

    [Fact]
    public void Append_truncates_at_the_limit()
    {
        ExecOutputBuffer buffer = new ExecOutputBuffer();
        buffer.Append(GuestOutputKind.StdOut, new string('x', ExecOutputBuffer.MaxChars - 2));

        buffer.Append(GuestOutputKind.StdOut, "12345");

        buffer.Truncated.Should().BeTrue();
        buffer.Length.Should().Be(ExecOutputBuffer.MaxChars);
    }
}

public sealed class GuestFileServiceScriptTests
{
    [Fact]
    public void BuildWriteScript_embeds_path_offset_and_expected_length()
    {
        string script = GuestFileService.BuildWriteScript("C:\\a'b\\f.bin", 10, 4, false, "");

        script.Should().Contain("$p = 'C:\\a''b\\f.bin'");
        script.Should().Contain("$off = 10");
        script.Should().Contain("$bytes.Length -ne 4");
        script.Should().Contain("[Console]::In.ReadToEnd()");
    }

    [Fact]
    public void BuildWriteScript_can_embed_the_payload()
    {
        string script = GuestFileService.BuildWriteScript("C:\\f", 0, 3, true, "QUJD");

        script.Should().Contain("$b64 = 'QUJD'");
        script.Should().NotContain("ReadToEnd");
    }
}
