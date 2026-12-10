using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using VmManager.Agent.Tests.Infrastructure;
using VmManager.Client;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Integration;

public sealed class GuestExecTests : IntegrationTestBase
{
    private const string Vm = "Dev-Win11";

    public GuestExecTests(AgentFixture fixture)
        : base(fixture) { }

    [PowerShellFact]
    public async Task Script_output_and_exit_code_are_returned()
    {
        GuestExecResult result = await Admin.Guest.RunScriptAsync(
            Vm,
            "Write-Output 'hello'; exit 3"
        );

        result.Status.Should().Be(GuestExecStatus.Failed);
        result.ExitCode.Should().Be(3);
        result.Output.Should().Contain("hello");
        result.Succeeded.Should().BeFalse();
    }

    [PowerShellFact]
    public async Task Successful_script_is_completed_with_exit_code_zero()
    {
        GuestExecResult result = await Admin.Guest.RunScriptAsync(Vm, "Write-Output 'fine'");

        result.Succeeded.Should().BeTrue();
        result.Output.Trim().Should().Be("fine");
    }

    [PowerShellFact]
    public async Task Wait_flag_blocks_and_returns_the_output()
    {
        HttpClient http = Http();

        HttpResponseMessage response = await SendJsonAsync(
            http,
            HttpMethod.Post,
            $"/api/vms/{Vm}/exec",
            new GuestExecRequest
            {
                Script = "Write-Output 'sync'",
                Wait = true,
                WaitSeconds = 30,
            }
        );
        GuestExecInfo info = await ReadAsync<GuestExecInfo>(response);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        info.Status.Should().Be(GuestExecStatus.Completed);
        info.Output!.Text.Should().Contain("sync");
        info.Output.Complete.Should().BeTrue();
    }

    [PowerShellFact]
    public async Task Wait_flag_returns_202_when_the_job_is_still_running()
    {
        HttpClient http = Http();

        HttpResponseMessage response = await SendJsonAsync(
            http,
            HttpMethod.Post,
            $"/api/vms/{Vm}/exec",
            new GuestExecRequest
            {
                Script = "Start-Sleep -Seconds 20",
                Wait = true,
                WaitSeconds = 1,
            }
        );
        GuestExecInfo info = await ReadAsync<GuestExecInfo>(response);
        await Admin.Guest.CancelAsync(Vm, info.Id);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        info.Status.Should().Be(GuestExecStatus.Running);
    }

    [PowerShellFact]
    public async Task Environment_variables_and_working_directory_are_applied()
    {
        string dir = Path.GetTempPath();

        GuestExecResult result = await Admin.Guest.RunAsync(
            Vm,
            new GuestExecRequest
            {
                Script = "Write-Output \"$env:VMM_TEST|$((Get-Location).Path)\"",
                Environment = new Dictionary<string, string> { ["VMM_TEST"] = "va'lue" },
                WorkingDirectory = dir,
            }
        );

        result.Output.Trim().Should().StartWith("va'lue|");
        result
            .Output.Trim()
            .TrimEnd('\\')
            .Should()
            .EndWith(dir.TrimEnd('\\'), because: "the working directory is set");
    }

    [PowerShellFact]
    public async Task Stderr_can_be_read_separately()
    {
        GuestExecInfo started = await Admin.Guest.StartAsync(
            Vm,
            new GuestExecRequest
            {
                Script = "[Console]::Out.Write('to-out'); [Console]::Error.Write('to-err')",
            }
        );
        await AgentFixture.UntilAsync(async () =>
            (await Admin.Guest.GetInfoAsync(Vm, started.Id)).Status != GuestExecStatus.Running
        );

        (await Admin.Guest.GetOutputAsync(Vm, started.Id, 0, "stdout")).Text.Should().Be("to-out");
        (await Admin.Guest.GetOutputAsync(Vm, started.Id, 0, "stderr")).Text.Should().Be("to-err");
        (await Admin.Guest.GetOutputAsync(Vm, started.Id, 0, "all"))
            .Text.Should()
            .Contain("to-out")
            .And.Contain("to-err");
    }

    [PowerShellFact]
    public async Task Output_can_be_polled_by_offset()
    {
        GuestExecInfo started = await Admin.Guest.StartAsync(
            Vm,
            new GuestExecRequest
            {
                Script =
                    "[Console]::Out.WriteLine('first'); [Console]::Out.Flush(); Start-Sleep -Seconds 2; [Console]::Out.WriteLine('second')",
            }
        );

        GuestExecOutput partial = null!;
        await AgentFixture.UntilAsync(async () =>
        {
            partial = await Admin.Guest.GetOutputAsync(Vm, started.Id, 0);
            return partial.Text.Contains("first", StringComparison.Ordinal);
        });
        partial.Complete.Should().BeFalse();

        await AgentFixture.UntilAsync(async () =>
            (await Admin.Guest.GetOutputAsync(Vm, started.Id, partial.NextOffset)).Complete
        );
        GuestExecOutput rest = await Admin.Guest.GetOutputAsync(Vm, started.Id, partial.NextOffset);
        rest.Text.Should().Contain("second").And.NotContain("first");
        rest.ExitCode.Should().Be(0);
    }

    [PowerShellFact]
    public async Task Output_can_be_streamed_over_sse()
    {
        GuestExecInfo started = await Admin.Guest.StartAsync(
            Vm,
            new GuestExecRequest { Script = "[Console]::Out.WriteLine('streamed'); exit 2" }
        );
        System.Text.StringBuilder text = new System.Text.StringBuilder();
        GuestExecInfo? done = null;

        await foreach (GuestExecStreamEvent evt in Admin.Guest.StreamAsync(Vm, started.Id))
        {
            text.Append(evt.Text);
            done = evt.Done ?? done;
        }

        text.ToString().Should().Contain("streamed");
        done.Should().NotBeNull();
        done!.ExitCode.Should().Be(2);
        done.Status.Should().Be(GuestExecStatus.Failed);
    }

    [PowerShellFact]
    public async Task Command_mode_runs_a_program_with_arguments()
    {
        GuestExecResult result = await Admin.Guest.RunCommandAsync(Vm, "dotnet", ["--version"]);

        result.Succeeded.Should().BeTrue();
        result.Output.Trim().Should().MatchRegex(@"^\d+\.\d+\.\d+");
    }

    [PowerShellFact]
    public async Task Jobs_time_out()
    {
        GuestExecInfo started = await Admin.Guest.StartAsync(
            Vm,
            new GuestExecRequest { Script = "Start-Sleep -Seconds 30", TimeoutSeconds = 1 }
        );

        await AgentFixture.UntilAsync(async () =>
            (await Admin.Guest.GetInfoAsync(Vm, started.Id)).Status != GuestExecStatus.Running
        );

        GuestExecInfo info = await Admin.Guest.GetInfoAsync(Vm, started.Id);
        info.Status.Should().Be(GuestExecStatus.TimedOut);
        info.Error.Should().Contain("timed out");
    }

    [PowerShellFact]
    public async Task Jobs_can_be_cancelled()
    {
        GuestExecInfo started = await Admin.Guest.StartAsync(
            Vm,
            new GuestExecRequest { Script = "Start-Sleep -Seconds 30" }
        );

        await Admin.Guest.CancelAsync(Vm, started.Id);

        await AgentFixture.UntilAsync(async () =>
            (await Admin.Guest.GetInfoAsync(Vm, started.Id)).Status != GuestExecStatus.Running
        );
        (await Admin.Guest.GetInfoAsync(Vm, started.Id))
            .Status.Should()
            .Be(GuestExecStatus.Cancelled);
    }

    [Fact]
    public async Task Request_needs_exactly_one_of_script_and_command()
    {
        HttpStatusCode status = await StatusOfAsync(() =>
            Admin.Guest.StartAsync(Vm, new GuestExecRequest())
        );

        status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Unknown_vm_is_not_found()
    {
        HttpStatusCode status = await StatusOfAsync(() =>
            Admin.Guest.StartAsync("no-such-vm", new GuestExecRequest { Script = "x" })
        );

        status.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Exec_requires_the_permission()
    {
        string user = NewUser(Permission.VmViewOwn);

        HttpStatusCode status = await StatusOfAsync(() =>
            ClientFor(user).Guest.StartAsync(Vm, new GuestExecRequest { Script = "x" })
        );

        status.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Exec_is_limited_to_vms_the_user_owns()
    {
        string vm = await CreateVmAsync();
        string user = NewUser(Permission.VmExec, Permission.VmViewOwn);

        HttpStatusCode status = await StatusOfAsync(() =>
            ClientFor(user).Guest.StartAsync(vm, new GuestExecRequest { Script = "x" })
        );

        status.Should().Be(HttpStatusCode.Forbidden);
    }

    [PowerShellFact]
    public async Task Owner_with_the_permission_can_run_scripts_and_others_cannot_read_the_job()
    {
        string owner = NewUser(Permission.VmExec, Permission.VmViewOwn);
        string other = NewUser(Permission.VmExec, Permission.VmViewOwn);
        string vm = await CreateVmAsync(owner);
        VmManagerClient asOwner = ClientFor(owner);

        GuestExecResult result = await asOwner.Guest.RunScriptAsync(vm, "Write-Output 'mine'");
        HttpStatusCode otherStatus = await StatusOfAsync(() =>
            ClientFor(other).Guest.GetOutputAsync(vm, result.Id)
        );

        result.Output.Should().Contain("mine");
        otherStatus.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Run_as_system_or_other_user_is_limited_to_owners_and_admins()
    {
        string owner = NewUser(Permission.VmExec, Permission.VmViewOwn);
        string vm = await CreateVmAsync(owner);
        string sharedWith = NewUser(Permission.VmExec, Permission.VmViewOwn);
        Resolve<VmSharingService>().ShareVm(vm, owner, sharedWith, [Permission.VmExec]);

        HttpStatusCode status = await StatusOfAsync(() =>
            ClientFor(sharedWith)
                .Guest.StartAsync(
                    vm,
                    new GuestExecRequest
                    {
                        Script = "x",
                        RunAs = new GuestRunAs { System = true },
                    }
                )
        );

        status.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Listing_returns_the_jobs_of_a_vm()
    {
        string vm = await CreateVmAsync();
        GuestExecInfo job = await Admin.Guest.StartAsync(
            vm,
            new GuestExecRequest { Script = "exit 0" }
        );
        HttpClient http = Http();

        List<GuestExecInfo>? jobs = await http.GetFromJsonAsync<List<GuestExecInfo>>(
            $"/api/vms/{vm}/exec",
            Json
        );

        jobs.Should().Contain(j => j.Id == job.Id);
    }

    [Fact]
    public async Task Ready_reports_running_vms_with_a_channel_as_ready()
    {
        VmReadyInfo info = await Admin.Guest.GetReadyAsync(Vm);

        info.Running.Should().BeTrue();
        info.IpAddress.Should().NotBeNullOrEmpty();
        info.Ready.Should().Be(LocalProcessGuestShell.Executable != null);
    }

    [Fact]
    public async Task Ready_reports_stopped_vms_as_not_ready()
    {
        VmReadyInfo info = await Admin.Guest.GetReadyAsync("Test-Server");

        info.Running.Should().BeFalse();
        info.Ready.Should().BeFalse();
        info.Message.Should().Contain("not running");
    }

    [Fact]
    public async Task Ready_for_unknown_vm_is_not_found()
    {
        (await StatusOfAsync(() => Admin.Guest.GetReadyAsync("no-such-vm")))
            .Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task WaitUntilReady_returns_once_the_vm_has_a_channel()
    {
        if (LocalProcessGuestShell.Executable == null)
            return;

        VmReadyInfo info = await Admin.Vms.WaitUntilReadyAsync(
            Vm,
            TimeSpan.FromSeconds(10),
            TimeSpan.FromMilliseconds(100)
        );

        info.Ready.Should().BeTrue();
    }

    [Fact]
    public async Task WaitUntilReady_times_out_for_stopped_vms()
    {
        Func<Task> act = () =>
            Admin.Vms.WaitUntilReadyAsync(
                "Test-Server",
                TimeSpan.FromMilliseconds(400),
                TimeSpan.FromMilliseconds(100)
            );

        await act.Should().ThrowAsync<TimeoutException>();
    }
}

public sealed class GuestFileTests : IntegrationTestBase, IDisposable
{
    private const string Vm = "Dev-Win11";
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(),
        "vmm-files-" + Guid.NewGuid().ToString("N")
    );

    public GuestFileTests(AgentFixture fixture)
        : base(fixture)
    {
        Directory.CreateDirectory(_dir);
    }

    public new void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
        base.Dispose();
    }

    private string Guest(string name) => Path.Combine(_dir, name);

    private static byte[] Random(int length, int seed = 1)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    [PowerShellFact]
    public async Task Binary_content_survives_a_chunked_round_trip()
    {
        byte[] data = Random(300_000);
        string path = Guest("big.bin");

        GuestFileInfo info = await Admin.Guest.UploadAsync(
            Vm,
            path,
            new MemoryStream(data),
            chunkBytes: 100_000
        );
        byte[] downloaded = await Admin.Guest.DownloadAsync(Vm, path);

        info.Size.Should().Be(data.Length);
        downloaded.Should().Equal(data);
        File.ReadAllBytes(path).Should().Equal(data);
    }

    [PowerShellFact]
    public async Task Upload_reports_progress_per_chunk()
    {
        List<long> reported = [];
        Progress<long> progress = new Progress<long>(reported.Add);

        await Admin.Guest.UploadAsync(
            Vm,
            Guest("p.bin"),
            new MemoryStream(Random(250_000)),
            100_000,
            false,
            progress
        );
        await Task.Delay(100);

        reported.Should().Equal(100_000, 200_000, 250_000);
    }

    [PowerShellFact]
    public async Task Empty_files_can_be_uploaded()
    {
        GuestFileInfo info = await Admin.Guest.UploadAsync(Vm, Guest("empty.txt"), []);

        info.Exists.Should().BeTrue();
        info.Size.Should().Be(0);
    }

    [PowerShellFact]
    public async Task Upload_truncates_an_existing_file()
    {
        string path = Guest("t.bin");
        await Admin.Guest.UploadAsync(Vm, path, Random(1000));

        GuestFileInfo info = await Admin.Guest.UploadAsync(Vm, path, Random(10, 2));

        info.Size.Should().Be(10);
    }

    [PowerShellFact]
    public async Task Interrupted_uploads_can_be_resumed()
    {
        byte[] data = Random(200_000);
        string path = Guest("resume.bin");
        await Admin.Guest.UploadAsync(Vm, path, data.AsSpan(0, 90_000).ToArray());

        GuestFileInfo info = await Admin.Guest.UploadAsync(
            Vm,
            path,
            new MemoryStream(data),
            64_000,
            resume: true
        );

        info.Size.Should().Be(data.Length);
        File.ReadAllBytes(path).Should().Equal(data);
    }

    [PowerShellFact]
    public async Task A_chunk_at_the_wrong_offset_is_a_conflict()
    {
        HttpClient http = Http();
        using ByteArrayContent body = new ByteArrayContent([1, 2, 3]);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        HttpResponseMessage response = await http.PutAsync(
            $"/api/vms/{Vm}/files?path={Uri.EscapeDataString(Guest("never.bin"))}&offset=5",
            body
        );

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [PowerShellFact]
    public async Task Byte_ranges_can_be_downloaded()
    {
        byte[] data = Random(5000);
        string path = Guest("range.bin");
        await Admin.Guest.UploadAsync(Vm, path, data);
        HttpClient http = Http();

        byte[] slice = await http.GetByteArrayAsync(
            $"/api/vms/{Vm}/files?path={Uri.EscapeDataString(path)}&offset=100&length=50"
        );

        slice.Should().Equal(data.AsSpan(100, 50).ToArray());
    }

    [PowerShellFact]
    public async Task Stat_list_and_delete_work()
    {
        string path = Guest("a.txt");
        await Admin.Guest.UploadAsync(Vm, path, "hi"u8.ToArray());
        await Admin.Guest.UploadAsync(Vm, Guest("sub") + "\\b.txt", "x"u8.ToArray());

        GuestFileInfo stat = await Admin.Guest.StatAsync(Vm, path);
        List<GuestFileInfo> listing = await Admin.Guest.ListAsync(Vm, _dir);
        await Admin.Guest.DeleteAsync(Vm, path);
        GuestFileInfo after = await Admin.Guest.StatAsync(Vm, path);

        stat.Exists.Should().BeTrue();
        stat.Size.Should().Be(2);
        stat.IsDirectory.Should().BeFalse();
        listing.Should().Contain(e => e.Path == path && !e.IsDirectory);
        listing.Should().Contain(e => e.Path == Guest("sub") && e.IsDirectory);
        after.Exists.Should().BeFalse();
    }

    [PowerShellFact]
    public async Task Missing_files_are_404_and_directories_cannot_be_downloaded()
    {
        (await StatusOfAsync(() => Admin.Guest.DownloadAsync(Vm, Guest("missing.bin"))))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await StatusOfAsync(() => Admin.Guest.DeleteAsync(Vm, Guest("missing.bin"))))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await StatusOfAsync(() => Admin.Guest.ListAsync(Vm, Guest("missing-dir"))))
            .Should()
            .Be(HttpStatusCode.NotFound);
        (await StatusOfAsync(() => Admin.Guest.DownloadAsync(Vm, _dir)))
            .Should()
            .Be(HttpStatusCode.BadRequest);
    }

    [PowerShellFact]
    public async Task Paths_with_quotes_and_spaces_are_handled()
    {
        string path = Guest("it's a file.txt");

        await Admin.Guest.UploadAsync(Vm, path, "ok"u8.ToArray());

        File.ReadAllText(path).Should().Be("ok");
    }

    [Fact]
    public async Task Files_require_the_permission_and_ownership()
    {
        string noPermission = NewUser(Permission.VmViewOwn);
        string vm = await CreateVmAsync();
        string withPermission = NewUser(Permission.VmFiles, Permission.VmViewOwn);

        (await StatusOfAsync(() => ClientFor(noPermission).Guest.StatAsync(Vm, "C:\\x")))
            .Should()
            .Be(HttpStatusCode.Forbidden);
        (await StatusOfAsync(() => ClientFor(withPermission).Guest.StatAsync(vm, "C:\\x")))
            .Should()
            .Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Unknown_vm_has_no_files()
    {
        (await StatusOfAsync(() => Admin.Guest.StatAsync("no-such-vm", "C:\\x")))
            .Should()
            .Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Path_is_required_for_uploads()
    {
        HttpClient http = Http();

        HttpResponseMessage response = await http.PutAsync(
            $"/api/vms/{Vm}/files",
            new ByteArrayContent([1])
        );

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
