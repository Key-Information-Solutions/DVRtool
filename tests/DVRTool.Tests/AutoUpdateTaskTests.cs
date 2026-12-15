using System.Xml.Linq;
using DVRTool.Core.Updates;
using Xunit;

namespace DVRTool.Tests;

/// <summary>The scheduled task definition, the in-use filter and the silent msiexec line.</summary>
public class AutoUpdateTaskTests
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private const string Cli = @"C:\Program Files\DVRTool\cli\dvrtool.exe";

    private static XElement Task(TaskPrincipal? principal = null) =>
        XElement.Parse(AutoUpdateTask.BuildXml(Cli, AutoUpdateTask.ActionArguments,
            principal ?? TaskPrincipal.System, new DateTime(2026, 12, 15, 13, 5, 0)));

    private static string V(XElement root, params string[] path)
    {
        var e = root;
        foreach (string p in path)
            e = e.Element(Ns + p) ?? throw new Xunit.Sdk.XunitException($"missing {p}");
        return e.Value;
    }

    [Fact]
    public void Runs_the_installed_cli_auto_run_as_system_highest()
    {
        var t = Task();
        Assert.Equal(Cli, V(t, "Actions", "Exec", "Command"));
        Assert.Equal("update auto-run", V(t, "Actions", "Exec", "Arguments"));
        Assert.Equal("S-1-5-18", V(t, "Principals", "Principal", "UserId"));
        Assert.Equal("HighestAvailable", V(t, "Principals", "Principal", "RunLevel"));
        Assert.Null(t.Element(Ns + "Principals")!.Element(Ns + "Principal")!.Element(Ns + "LogonType"));
    }

    [Fact]
    public void Hourly_forever_plus_ten_minutes_after_boot()
    {
        var t = Task();
        var time = t.Element(Ns + "Triggers")!.Element(Ns + "TimeTrigger")!;
        Assert.Equal("PT1H", time.Element(Ns + "Repetition")!.Element(Ns + "Interval")!.Value);
        Assert.Null(time.Element(Ns + "Repetition")!.Element(Ns + "Duration")); // indefinitely
        Assert.Equal("2026-12-15T13:05:00", time.Element(Ns + "StartBoundary")!.Value);
        Assert.Equal("PT10M", V(t, "Triggers", "BootTrigger", "Delay"));
    }

    [Fact]
    public void Settings_catch_up_run_on_battery_never_overlap_and_stop_after_an_hour()
    {
        var t = Task();
        Assert.Equal("true", V(t, "Settings", "StartWhenAvailable"));
        Assert.Equal("false", V(t, "Settings", "DisallowStartIfOnBatteries"));
        Assert.Equal("false", V(t, "Settings", "StopIfGoingOnBatteries"));
        Assert.Equal("IgnoreNew", V(t, "Settings", "MultipleInstancesPolicy"));
        Assert.Equal("PT1H", V(t, "Settings", "ExecutionTimeLimit"));
        Assert.Equal("true", V(t, "Settings", "AllowStartOnDemand"));
    }

    [Fact]
    public void Interactive_principal_carries_its_logon_type()
    {
        var t = Task(TaskPrincipal.Interactive("S-1-12-1-1-2-3-4"));
        Assert.Equal("InteractiveToken", V(t, "Principals", "Principal", "LogonType"));
        Assert.Equal("LeastPrivilege", V(t, "Principals", "Principal", "RunLevel"));
        Assert.Equal(3, TaskPrincipal.Interactive("S-1-5-21-1").RegisterLogonType);
        Assert.Equal(5, TaskPrincipal.System.RegisterLogonType);
    }

    [Fact]
    public void Paths_are_xml_escaped()
    {
        var t = XElement.Parse(AutoUpdateTask.BuildXml(@"C:\A&B <x>\dvrtool.exe", "a & b",
            TaskPrincipal.System, DateTime.Now));
        Assert.Equal(@"C:\A&B <x>\dvrtool.exe", V(t, "Actions", "Exec", "Command"));
        Assert.Equal("a & b", V(t, "Actions", "Exec", "Arguments"));
    }

    [Fact]
    public void Descriptor_lets_authenticated_users_run_but_not_change_it()
    {
        Assert.Equal("D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;AU)", AutoUpdateTask.SecurityDescriptor);
        Assert.Equal("DVRTool Automatic Update", AutoUpdateTask.TaskName);
    }

    // ----- in-use filter -----

    private const string Dir = @"C:\Program Files\DVRTool";
    private static readonly string[] Shipped = ["DVRTool", "dvrtool", "createdump"];

    [Fact]
    public void A_process_running_from_the_install_folder_is_a_user()
    {
        var users = AutoUpdateRunner.FindInstallUsers(
        [
            new(10, "DVRTool", @"C:\Program Files\DVRTool\app\DVRTool.exe"),
            new(11, "dvrtool", @"C:\Program Files\DVRTool\cli\dvrtool.exe"),
            new(12, "dvrtool", @"E:\dev\bin\Debug\dvrtool.exe"), // a dev copy elsewhere
            new(13, "notepad", @"C:\Windows\notepad.exe"),
        ], Dir, Shipped, ownPid: 99, excluded: []);
        Assert.Equal([10, 11], users.Select(u => u.Pid));
    }

    [Fact]
    public void Own_pid_and_excluded_pids_never_count()
    {
        var users = AutoUpdateRunner.FindInstallUsers(
        [
            new(10, "dvrtool", @"C:\Program Files\DVRTool\cli\dvrtool.exe"),
            new(20, "DVRTool.Service", @"C:\Program Files\DVRTool\server\DVRTool.Service.exe"),
            new(30, "DVRTool", @"C:\Program Files\DVRTool\app\DVRTool.exe"),
        ], Dir, Shipped, ownPid: 10, excluded: [20]);
        Assert.Equal([30], users.Select(u => u.Pid));
    }

    [Fact]
    public void Unreadable_path_counts_only_for_a_name_we_ship()
    {
        var users = AutoUpdateRunner.FindInstallUsers(
        [
            new(10, "DVRTool", null),
            new(11, "csrss", null), // protected system process: must not block every update
        ], Dir, Shipped, ownPid: 99, excluded: []);
        Assert.Equal([10], users.Select(u => u.Pid));
    }

    [Fact]
    public void A_sibling_folder_with_a_shared_prefix_is_not_the_install()
    {
        var users = AutoUpdateRunner.FindInstallUsers(
            [new(10, "DVRTool", @"C:\Program Files\DVRTool2\DVRTool.exe")], Dir, Shipped, 99, []);
        Assert.Empty(users);
    }

    // ----- msiexec -----

    [Fact]
    public void Silent_install_carries_a_verbose_log_and_keeps_the_old_forms()
    {
        Assert.Equal("/i \"C:\\u\\x.msi\" /qn /norestart MSIFASTINSTALL=1 /l*v \"C:\\u\\msi-1.5.0.log\"",
            UpdateInstaller.MsiexecArguments(@"C:\u\x.msi", passive: false, logPath: @"C:\u\msi-1.5.0.log"));
        Assert.Equal("msiexec /i \"C:\\u\\x.msi\" /qn /norestart MSIFASTINSTALL=1 /l*v \"C:\\l.log\"",
            UpdateInstaller.BuildCommand(@"C:\u\x.msi", null, passive: false, logPath: @"C:\l.log"));
        Assert.Equal("/i \"C:\\u\\x.msi\" /passive /norestart MSIFASTINSTALL=1",
            UpdateInstaller.MsiexecArguments(@"C:\u\x.msi"));
        Assert.Equal("/i \"C:\\u\\x.msi\" /qn /norestart MSIFASTINSTALL=1",
            UpdateInstaller.MsiexecArguments(@"C:\u\x.msi", passive: false, logPath: " "));
    }

    // ----- log -----

    [Fact]
    public void Log_is_cut_to_its_newest_half_past_the_limit()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dvrtool-autolog-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "auto-update.log");
        try
        {
            var now = DateTimeOffset.Now;
            string filler = new('x', 1000);
            for (int i = 0; i < 300; i++)
                AutoUpdateRunner.AppendLog(path, $"line {i:D3} {filler}", now);
            Assert.True(new FileInfo(path).Length < AutoUpdateRunner.MaxLogBytes + 2000);
            var lines = File.ReadAllLines(path);
            Assert.Contains("line 299", lines[^1]);
            Assert.DoesNotContain(lines, l => l.Contains("line 000"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
