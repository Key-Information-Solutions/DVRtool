using DVRTool.Core.Updates;
using Xunit;

namespace DVRTool.Tests;

/// <summary>Every branch of one `dvrtool update auto-run`, through a fake host.</summary>
public class AutoUpdateRunTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeHost : IAutoUpdateHost
    {
        public DateTimeOffset Clock = T0;
        public string? Disabled;
        public bool Elevated = true;
        public Version Installed = new(1, 4, 0);
        public AutoUpdateState State = new(Auto: true);
        public List<AutoUpdateState> Writes = [];
        public bool ThrowOnWrite;
        public bool Due = true;
        public UpdateCheck CheckResult = Available("1.5.0");
        public int Checks;
        public int Recorded;
        public Exception? DownloadError;
        public string DownloadedPath = @"C:\Windows\System32\config\systemprofile\AppData\Local\DVRTool\updates\DVRTool-1.5.0.msi";
        public string Root = @"C:\Windows\System32\config\systemprofile\AppData\Local";
        public int Downloads;
        public Queue<IReadOnlyList<string>> InUse = new();
        public TimeSpan Delayed = TimeSpan.Zero;
        public List<(string Msi, string Log)> Launches = [];
        public Exception? LaunchError;
        public List<string> Lines = [];

        public DateTimeOffset Now => Clock;
        public string? PolicyDisabledReason => Disabled;
        public bool IsElevated => Elevated;
        public Version InstalledVersion => Installed;
        public AutoUpdateState ReadState() => State;

        public void WriteState(AutoUpdateState state)
        {
            if (ThrowOnWrite)
                throw new UnauthorizedAccessException("denied");
            State = state;
            Writes.Add(state);
        }

        public bool IsCheckDue(DateTimeOffset now) => Due;
        public void RecordCheck(DateTimeOffset now, UpdateCheck result) => Recorded++;

        public Task<UpdateCheck> CheckAsync(CancellationToken ct)
        {
            Checks++;
            return Task.FromResult(CheckResult);
        }

        public Task<string> DownloadAsync(UpdateCheck.Available update, CancellationToken ct)
        {
            Downloads++;
            return DownloadError is { } e ? Task.FromException<string>(e) : Task.FromResult(DownloadedPath);
        }

        public string PrivateDownloadRoot => Root;
        public IReadOnlyList<string> ProcessesUsingInstall() =>
            InUse.Count > 0 ? InUse.Dequeue() : Array.Empty<string>();

        public Task DelayAsync(TimeSpan delay, CancellationToken ct)
        {
            Delayed += delay;
            Clock += delay;
            return Task.CompletedTask;
        }

        public void LaunchInstall(string msiPath, string logPath)
        {
            if (LaunchError is { } e)
                throw e;
            Launches.Add((msiPath, logPath));
        }

        public string MsiLogPath(Version version) => $@"C:\log\msi-{ProductVersion.Format(version)}.log";
        public Version? Swept;
        public void RemoveSpentDownloads(Version installed) => Swept = installed;
        public void Log(string line) => Lines.Add(line);
    }

    private static UpdateCheck.Available Available(string version) => new(
        new Version(1, 4, 0),
        new UpdateManifest(version, $"DVRTool-{version}.msi", 1000, new string('a', 64), null, null, null, null),
        new Uri($"https://github.com/x/y/releases/download/v{version}/DVRTool-{version}.msi"),
        new Uri($"https://github.com/x/y/releases/tag/v{version}"));

    private static Task<AutoRunResult> Run(FakeHost host, bool now = false) =>
        AutoUpdateRun.ExecuteAsync(host, now, CancellationToken.None);

    [Fact]
    public async Task Policy_disabled_exits_3_before_anything_else()
    {
        var host = new FakeHost { Disabled = "Updates are disabled by policy", Elevated = false };
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.PolicyDisabled, r.Outcome);
        Assert.Equal(3, r.ExitCode);
        Assert.Equal(0, host.Checks);
    }

    [Fact]
    public async Task Auto_off_does_nothing_and_exits_0()
    {
        var host = new FakeHost { State = new AutoUpdateState(Auto: false), Elevated = false };
        var r = await Run(host, now: true);
        Assert.Equal(AutoRunOutcome.AutoOff, r.Outcome);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(0, host.Checks);
        Assert.Empty(host.Writes);
    }

    [Fact]
    public async Task Not_elevated_exits_2()
    {
        var host = new FakeHost { Elevated = false };
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.NotElevated, r.Outcome);
        Assert.Equal(2, r.ExitCode);
        Assert.Equal(0, host.Checks);
    }

    [Fact]
    public async Task Nothing_due_and_nothing_pending_does_not_check()
    {
        var host = new FakeHost { Due = false };
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.NotDue, r.Outcome);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(0, host.Checks);
    }

    [Fact]
    public async Task Now_checks_even_when_not_due()
    {
        var host = new FakeHost { Due = false, CheckResult = new UpdateCheck.UpToDate(new(1, 4, 0), new(1, 4, 0)) };
        var r = await Run(host, now: true);
        Assert.Equal(AutoRunOutcome.UpToDate, r.Outcome);
        Assert.Equal(1, host.Checks);
        Assert.Equal(1, host.Recorded);
        Assert.Equal(T0, host.State.LastCheckUtc);
    }

    [Fact]
    public async Task A_pending_version_forces_a_fresh_check_before_installing()
    {
        // The staged MSI is never installed on the strength of an earlier run.
        var host = new FakeHost { Due = false, State = new AutoUpdateState(Auto: true, PendingVersion: "1.5.0") };
        var r = await Run(host);
        Assert.Equal(1, host.Checks);
        Assert.Equal(1, host.Downloads);
        Assert.Equal(AutoRunOutcome.Installing, r.Outcome);
    }

    [Fact]
    public async Task Failed_check_exits_1_and_is_not_recorded_so_the_next_hour_retries()
    {
        var host = new FakeHost { CheckResult = new UpdateCheck.Failed("Could not reach github.com") };
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.CheckFailed, r.Outcome);
        Assert.Equal(1, r.ExitCode);
        Assert.Equal(0, host.Recorded);
        Assert.Null(host.State.LastCheckUtc);
    }

    [Fact]
    public async Task Signature_rejection_is_loud_in_the_log_line()
    {
        var host = new FakeHost { CheckResult = new UpdateCheck.Failed("not signed", SignatureRejected: true) };
        var r = await Run(host);
        Assert.StartsWith("SIGNATURE REJECTED", r.Message);
        Assert.Equal(0, host.Downloads);
    }

    [Fact]
    public async Task Available_and_free_downloads_marks_installing_and_launches_with_a_log()
    {
        var host = new FakeHost();
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.Installing, r.Outcome);
        Assert.Equal(0, r.ExitCode);
        var launch = Assert.Single(host.Launches);
        Assert.Equal(host.DownloadedPath, launch.Msi);
        Assert.Equal(@"C:\log\msi-1.5.0.log", launch.Log);
        Assert.Equal("1.5.0", host.State.InstallingVersion);
        Assert.Equal(T0, host.State.InstallingSinceUtc);
        Assert.Equal("1.5.0", host.State.PendingVersion);
        // Pending was written before the install mark.
        Assert.Contains(host.Writes, w => w.PendingVersion == "1.5.0" && w.InstallingVersion is null);
    }

    [Fact]
    public async Task Download_failure_exits_1_without_pending()
    {
        var host = new FakeHost { DownloadError = new UpdateVerificationException("SHA-256 mismatch") };
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.DownloadFailed, r.Outcome);
        Assert.Equal(1, r.ExitCode);
        Assert.StartsWith("REJECTED", r.Message);
        Assert.Null(host.State.PendingVersion);
        Assert.Empty(host.Launches);
    }

    [Fact]
    public async Task An_msi_outside_the_accounts_private_folder_is_never_installed()
    {
        var host = new FakeHost { DownloadedPath = @"C:\Users\Public\DVRTool-1.5.0.msi" };
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.UnsafeDownloadPath, r.Outcome);
        Assert.Equal(1, r.ExitCode);
        Assert.Empty(host.Launches);
        Assert.Null(host.State.InstallingVersion);
    }

    [Fact]
    public async Task In_use_for_the_whole_minute_defers_and_leaves_pending()
    {
        var host = new FakeHost();
        for (int i = 0; i < 100; i++)
            host.InUse.Enqueue(["DVRTool pid 42"]);
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.Deferred, r.Outcome);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(AutoUpdateRun.InUseWait, host.Delayed);
        Assert.Equal("1.5.0", host.State.PendingVersion);
        Assert.Null(host.State.InstallingVersion);
        Assert.Empty(host.Launches);
        Assert.Contains("DVRTool pid 42", r.Message);
    }

    [Fact]
    public async Task In_use_briefly_while_the_gui_exits_then_installs()
    {
        var host = new FakeHost();
        host.InUse.Enqueue(["DVRTool pid 42"]);
        host.InUse.Enqueue(["DVRTool pid 42"]);
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.Installing, r.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(4), host.Delayed);
        Assert.Single(host.Launches);
    }

    [Fact]
    public async Task Launch_failure_counts_a_failure_and_clears_installing()
    {
        var host = new FakeHost { LaunchError = new InvalidOperationException("cmd.exe did not start") };
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.LaunchFailed, r.Outcome);
        Assert.Equal(1, r.ExitCode);
        Assert.Null(host.State.InstallingVersion);
        Assert.Equal("1.5.0", host.State.FailedVersion);
        Assert.Equal(1, host.State.FailCount);
    }

    [Fact]
    public async Task Third_strike_gives_up_until_a_newer_release()
    {
        var host = new FakeHost { State = new AutoUpdateState(Auto: true, FailedVersion: "1.5.0", FailCount: 3) };
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.GivenUp, r.Outcome);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(0, host.Downloads);

        host.CheckResult = Available("1.5.1");
        r = await Run(host);
        Assert.Equal(AutoRunOutcome.Installing, r.Outcome);
    }

    [Fact]
    public async Task Two_strikes_still_retries()
    {
        var host = new FakeHost { State = new AutoUpdateState(Auto: true, FailedVersion: "1.5.0", FailCount: 2) };
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.Installing, r.Outcome);
    }

    [Fact]
    public async Task A_recent_install_mark_means_in_progress_and_no_second_installer()
    {
        var host = new FakeHost
        {
            State = new AutoUpdateState(Auto: true, InstallingVersion: "1.5.0", InstallingSinceUtc: T0.AddMinutes(-5)),
        };
        var r = await Run(host, now: true);
        Assert.Equal(AutoRunOutcome.InstallInProgress, r.Outcome);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal(0, host.Checks);
        Assert.Empty(host.Launches);
    }

    [Fact]
    public async Task A_stale_install_mark_counts_a_failure_then_retries()
    {
        var host = new FakeHost
        {
            State = new AutoUpdateState(Auto: true, InstallingVersion: "1.5.0", InstallingSinceUtc: T0.AddMinutes(-31)),
        };
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.Installing, r.Outcome);
        Assert.Equal("1.5.0", host.State.FailedVersion);
        Assert.Equal(1, host.State.FailCount);
        Assert.Contains(host.Lines, l => l.Contains("did not land"));
    }

    [Fact]
    public async Task A_landed_update_clears_its_marks()
    {
        var host = new FakeHost
        {
            Installed = new Version(1, 5, 0),
            Due = false,
            State = new AutoUpdateState(Auto: true, PendingVersion: "1.5.0", InstallingVersion: "1.5.0",
                InstallingSinceUtc: T0.AddMinutes(-3), FailedVersion: "1.5.0", FailCount: 1),
        };
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.NotDue, r.Outcome);
        Assert.Equal(new AutoUpdateState(Auto: true), host.State);
        // ...and only then is the installer it came from cleared away.
        Assert.Equal(new Version(1, 5, 0), host.Swept);
    }

    [Fact]
    public async Task Nothing_is_cleared_away_while_an_install_is_still_in_progress()
    {
        var host = new FakeHost
        {
            State = new AutoUpdateState(Auto: true, InstallingVersion: "1.5.0",
                InstallingSinceUtc: T0.AddMinutes(-3)),
        };
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.InstallInProgress, r.Outcome);
        Assert.Null(host.Swept);
    }

    [Fact]
    public void Installers_that_landed_go_and_the_staged_one_stays()
    {
        string[] folder =
        [
            "DVRTool-1.3.0.msi", "DVRTool-1.4.0.msi",      // landed, or overtaken by hand
            "DVRTool-1.5.0.msi", "msi-1.5.0.log",          // staged: newer than what is installed
            "auto-update.log", "notes.txt", "DVRTool-latest.msi", "msi-.log", "DVRTool-1.4.0.msi.part",
        ];

        var spent = StagedDownloads.Spent(folder, new Version(1, 4, 0));

        Assert.Equal(["DVRTool-1.3.0.msi", "DVRTool-1.4.0.msi"], spent);
    }

    [Fact]
    public void A_sweep_deletes_only_what_is_spent_and_survives_a_missing_folder()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dvrtool-sweep-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            foreach (string name in new[] { "DVRTool-1.3.1.msi", "DVRTool-1.4.0.msi", "DVRTool-1.5.0.msi", "auto-update.log" })
                File.WriteAllText(Path.Combine(dir, name), "x");

            int removed = StagedDownloads.Sweep(dir, new Version(1, 4, 0));

            Assert.Equal(2, removed);
            Assert.Equal(["auto-update.log", "DVRTool-1.5.0.msi"],
                Directory.EnumerateFiles(dir).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase));
            Assert.Equal(0, StagedDownloads.Sweep(Path.Combine(dir, "not-there"), new Version(9, 0, 0)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_newest_three_install_logs_are_kept()
    {
        string[] folder = ["msi-1.1.0.log", "msi-1.4.0.log", "msi-1.2.0.log", "msi-1.3.0.log", "msi-1.2.3.log"];

        var spent = StagedDownloads.Spent(folder, new Version(1, 4, 0));

        Assert.Equal(["msi-1.2.0.log", "msi-1.1.0.log"], spent);
    }

    [Fact]
    public async Task An_unwritable_state_is_a_failure_not_an_install()
    {
        var host = new FakeHost { ThrowOnWrite = true };
        var r = await Run(host);
        Assert.Equal(AutoRunOutcome.StateWriteFailed, r.Outcome);
        Assert.Equal(1, r.ExitCode);
        Assert.Empty(host.Launches);
    }
}
