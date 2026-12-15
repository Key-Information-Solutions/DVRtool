using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace DVRTool.Core.Updates;

/// <summary>One running process, as the in-use check sees it.</summary>
/// <param name="ImagePath">Full path of its executable, or null when it could not be read.</param>
public sealed record ProcessEntry(int Pid, string Name, string? ImagePath);

/// <summary>
/// The I/O shell around <see cref="AutoUpdateRun"/>: the real registry, release channel,
/// process list and msiexec, plus the run log. Everything that decides lives in
/// <see cref="AutoUpdateRun"/>; everything here only does.
/// </summary>
public static class AutoUpdateRunner
{
    /// <summary>
    /// Processes that run from the install folder but must not hold an update back — the
    /// MSI stops and restarts them itself (a Windows service it installs). Empty by default;
    /// a component that owns such a process plugs its PID in here.
    /// </summary>
    public static Func<IReadOnlyCollection<int>> ExcludedProcessIds { get; set; } = () => Array.Empty<int>();

    /// <summary>The run log, beside the downloaded MSIs.</summary>
    public static string LogPath => Path.Combine(UpdateClient.DownloadDirectory, "auto-update.log");

    /// <summary>Roughly where the log is cut back to its newest half.</summary>
    public const long MaxLogBytes = 256 * 1024;

    /// <summary>
    /// Runs once and returns the exit code. Never throws: every failure is a log line and a
    /// non-zero exit, because nobody is watching a scheduled task's console.
    /// </summary>
    public static async Task<int> RunAsync(bool now, CancellationToken ct)
    {
        try
        {
            var host = new RealHost();
            var result = await AutoUpdateRun.ExecuteAsync(host, now, ct);
            host.Log($"{result.Outcome}: {result.Message}");
            return result.ExitCode;
        }
        catch (Exception ex)
        {
            AppendLog(LogPath, $"Error: {ex.GetType().Name}: {ex.Message}", DateTimeOffset.Now);
            return 1;
        }
    }

    /// <summary>
    /// True for an elevated administrator token or SYSTEM — the two that may write the HKLM
    /// state, register a SYSTEM task, and install a per-machine MSI without a prompt.
    /// </summary>
    public static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
#pragma warning disable CA1416
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.IsSystem)
                return true;
            // Under UAC a filtered admin token does not carry Administrators as an enabled
            // group, so IsInRole is the elevation test.
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
#pragma warning restore CA1416
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Which of <paramref name="processes"/> hold the install: an executable under
    /// <paramref name="installDir"/>, or — conservatively — one that bears the name of an
    /// executable we ship but whose path could not be read. Our own PID and
    /// <paramref name="excluded"/> never count. Pure.
    /// </summary>
    /// <param name="shippedExeNames">File names without extension of the executables under
    /// the install folder (<c>DVRTool</c>, <c>dvrtool</c>, …), compared case-insensitively.
    /// Only those names are considered at all: an unreadable path on some unrelated protected
    /// system process must not hold every update back forever.</param>
    public static IReadOnlyList<ProcessEntry> FindInstallUsers(IEnumerable<ProcessEntry> processes,
        string installDir, IEnumerable<string> shippedExeNames, int ownPid,
        IReadOnlyCollection<int> excluded)
    {
        var names = new HashSet<string>(shippedExeNames, StringComparer.OrdinalIgnoreCase);
        var users = new List<ProcessEntry>();
        foreach (var p in processes)
        {
            if (p.Pid == ownPid || excluded.Contains(p.Pid))
                continue;
            if (p.ImagePath is { } path)
            {
                if (UpdatePolicy.IsUnder(path, installDir))
                    users.Add(p);
            }
            else if (names.Contains(p.Name))
            {
                users.Add(p);
            }
        }
        return users;
    }

    /// <summary>Appends one stamped line, cutting the file back to its newest half once it
    /// passes <see cref="MaxLogBytes"/>. Never throws.</summary>
    public static void AppendLog(string path, string line, DateTimeOffset now)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var info = new FileInfo(path);
            if (info.Exists && info.Length > MaxLogBytes)
            {
                string[] lines = File.ReadAllLines(path);
                File.WriteAllLines(path, lines[(lines.Length / 2)..]);
            }
            File.AppendAllText(path,
                $"{now.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz} [{Environment.ProcessId}] {line}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // A log that cannot be written must not turn a run into a failure.
        }
    }

    private sealed class RealHost : IAutoUpdateHost
    {
        private readonly UpdatePolicy _policy = UpdatePolicy.Read();

        public DateTimeOffset Now => DateTimeOffset.Now;
        public string? PolicyDisabledReason => _policy.DisabledReason;
        public bool IsElevated => AutoUpdateRunner.IsElevated();
        public Version InstalledVersion => ProductVersion.Current;
        public AutoUpdateState ReadState() => AutoUpdateState.Read();
        public void WriteState(AutoUpdateState state) => state.Write();
        public bool IsCheckDue(DateTimeOffset now) => UpdateSettings.Load().IsCheckDue(now);

        public void RecordCheck(DateTimeOffset now, UpdateCheck result)
        {
            var settings = UpdateSettings.Load();
            settings.LastCheck = now;
            if (result is UpdateCheck.Available a)
                settings.LastSeenVersionText = ProductVersion.Format(a.Manifest.Version);
            else if (result is UpdateCheck.UpToDate u)
                settings.LastSeenVersionText = ProductVersion.Format(u.Latest);
            settings.TrySave();
        }

        public async Task<UpdateCheck> CheckAsync(CancellationToken ct)
        {
            using var client = new UpdateClient(ProductVersion.Current);
            return await client.CheckAsync(skipped: null, ct);
        }

        public async Task<string> DownloadAsync(UpdateCheck.Available update, CancellationToken ct)
        {
            using var client = new UpdateClient(ProductVersion.Current);
            return await client.DownloadAsync(update, progress: null, ct);
        }

        public string PrivateDownloadRoot =>
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        public IReadOnlyList<string> ProcessesUsingInstall()
        {
            if (_policy.InstallDir is not { Length: > 0 } dir)
                return Array.Empty<string>();
            var shipped = ShippedExeNames(dir);
            var users = FindInstallUsers(Snapshot(shipped), dir, shipped, Environment.ProcessId,
                SafeExcluded());
            return users.Select(u => $"{u.Name} pid {u.Pid}").ToList();
        }

        public Task DelayAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);

        public void LaunchInstall(string msiPath, string logPath) =>
            UpdateInstaller.Launch(msiPath, relaunchExe: null, passive: false, logPath);

        public string MsiLogPath(Version version) =>
            Path.Combine(UpdateClient.DownloadDirectory, $"msi-{ProductVersion.Format(version)}.log");

        public void RemoveSpentDownloads(Version installed)
        {
            try
            {
                string dir = UpdateClient.DownloadDirectory;
                if (!Directory.Exists(dir))
                    return;
                var names = Directory.EnumerateFiles(dir).Select(f => Path.GetFileName(f)!).ToList();
                int removed = 0;
                foreach (string name in StagedDownloads.Spent(names, installed))
                {
                    try
                    {
                        File.Delete(Path.Combine(dir, name));
                        removed++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Still open somewhere; the next run takes it.
                    }
                }
                if (removed > 0)
                    Log($"removed {removed} installed download(s) and old log(s)");
            }
            catch (Exception)
            {
                // Tidying must never turn a run into a failure.
            }
        }

        public void Log(string line) => AppendLog(LogPath, line, DateTimeOffset.Now);
    }

    private static IReadOnlyCollection<int> SafeExcluded()
    {
        try
        {
            return ExcludedProcessIds() ?? Array.Empty<int>();
        }
        catch (Exception)
        {
            return Array.Empty<int>();
        }
    }

    private static List<string> ShippedExeNames(string installDir)
    {
        try
        {
            return Directory.EnumerateFiles(installDir, "*.exe", SearchOption.AllDirectories)
                .Select(Path.GetFileNameWithoutExtension)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception)
        {
            return ["DVRTool", "dvrtool"];
        }
    }

    /// <summary>Every process whose name is one we ship, with its image path where readable.
    /// Restricting to those names keeps this to a handful of OpenProcess calls.</summary>
    private static IEnumerable<ProcessEntry> Snapshot(IReadOnlyCollection<string> shippedNames)
    {
        var names = new HashSet<string>(shippedNames, StringComparer.OrdinalIgnoreCase);
        var list = new List<ProcessEntry>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                string name;
                try { name = p.ProcessName; }
                catch (Exception) { continue; }
                if (!names.Contains(name))
                    continue;
                list.Add(new ProcessEntry(p.Id, name, ImagePath(p.Id)));
            }
        }
        return list;
    }

    private const uint ProcessQueryLimitedInformation = 0x1000;

    private static string? ImagePath(int pid)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
            return null;
        try
        {
            var buffer = new StringBuilder(1024);
            int size = buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
