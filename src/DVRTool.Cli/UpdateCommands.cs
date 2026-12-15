using DVRTool.Core.Updates;

namespace DVRTool.Cli;

/// <summary>
/// <c>dvrtool update …</c> — the fleet path for keeping DVRTool current: check, download the
/// verified installer, or install it. Exit codes are scriptable.
/// </summary>
/// <remarks>
/// <c>install</c> follows the house gate for anything that changes a machine: it refuses
/// without <c>--yes</c>. Nothing here talks to a recorder, so it runs before Program builds a
/// client and never asks for device credentials.
/// </remarks>
internal static class UpdateCommands
{
    /// <summary>`check` when a newer release is available and not skipped.</summary>
    public const int ExitAvailable = 10;

    private const string Usage = """
        dvrtool update — check for, download, or install a newer DVRTool

        Usage:
          dvrtool update check
          dvrtool update download
          dvrtool update install [--yes] [--quiet]
          dvrtool update auto on|off|status [--json]
          dvrtool update auto-run [--now]

        Subcommands:
          check       Ask the release channel for the newest DVRTool, verify its signed
                      manifest, and compare with this install. Exit 0 = up to date,
                      10 = newer available, 1 = could not check.
          download    check, then download the installer into
                      %LOCALAPPDATA%\DVRTool\updates and verify its size and SHA-256
                      against the signed manifest. Prints the verified path.
          install     download, then run the MSI as an in-place upgrade (msiexec
                      /passive — a progress bar, no questions; UAC prompts once).
                      Refused without --yes. --quiet uses /qn instead, for a remote
                      session that has no desktop to show the bar on.
          auto on     Install signed releases by themselves in the background: registers
                      the SYSTEM scheduled task "DVRTool Automatic Update" (hourly and at
                      boot), which installs silently while DVRTool is closed. Needs an
                      elevated prompt. Refused when updates are disabled by policy.
          auto off    Removes the task and the automatic-update state. Elevated prompt.
          auto status Whether automatic updates are on, whether the task exists, the last
                      automatic check and any pending / installing / given-up version.
          auto-run    What the task runs: one automatic pass (check if due, download,
                      verify, install when DVRTool is closed). --now ignores the 24 h check
                      interval. Elevated prompt or SYSTEM. Log:
                      %LOCALAPPDATA%\DVRTool\updates\auto-update.log of the account it ran as.

        Options:
          --yes       actually install (install only)
          --quiet     msiexec /qn instead of /passive (install only)
          --json      `check`, `auto status`: print the result as one JSON object
          --now       `auto-run`: check even if the last check was under 24 h ago

        Every release is accepted only if its manifest is signed by the DVRTool release
        key baked into this build — where it was downloaded from is not what makes it
        trusted. A machine installed with `msiexec … UPDATES=0` reports "disabled by
        policy" and does nothing. See docs/updates.md.
        """;

    internal static bool TryRunHelp(string subcommand, Dictionary<string, string> opts, out int exitCode)
    {
        exitCode = 0;
        if (subcommand.Length > 0 && subcommand != "help" && !opts.ContainsKey("help"))
            return false;
        Console.WriteLine(Usage);
        exitCode = subcommand.Length == 0 && !opts.ContainsKey("help") ? 2 : 0;
        return true;
    }

    internal static async Task<int> RunAsync(string subcommand, Dictionary<string, string> opts,
        CancellationToken ct)
    {
        switch (subcommand)
        {
            case "check":
                return await CheckAsync(opts.ContainsKey("json"), ct) is UpdateCheck.Available
                    ? ExitAvailable
                    : LastExit;
            case "download":
            {
                var check = await CheckAsync(json: false, ct);
                if (check is not UpdateCheck.Available available)
                    return LastExit;
                string path = await DownloadAsync(available, ct);
                return path.Length > 0 ? 0 : 1;
            }
            case "install":
            {
                var check = await CheckAsync(json: false, ct);
                if (check is not UpdateCheck.Available available)
                    return LastExit;
                if (!opts.ContainsKey("yes"))
                {
                    Console.WriteLine();
                    Console.WriteLine("Refusing to install without --yes. Re-run with --yes to download the");
                    Console.WriteLine("installer, verify it, and run it as an in-place upgrade.");
                    return 2;
                }
                string path = await DownloadAsync(available, ct);
                if (path.Length == 0)
                    return 1;
                var policy = UpdatePolicy.Read();
                bool passive = !opts.ContainsKey("quiet");
                Console.WriteLine($"Launching: msiexec {UpdateInstaller.MsiexecArguments(path, passive)}");
                UpdateInstaller.Launch(path, relaunchExe: null, passive);
                Console.WriteLine("Installer started. This dvrtool.exe is about to be replaced; " +
                                  "the new version is in place when msiexec exits.");
                if (policy.InstalledVersionText is { Length: > 0 } was)
                    Console.WriteLine($"  (registry Version was {was})");
                return 0;
            }
            case "auto on":
                return AutoOn(Console.Out, Console.Error);
            case "auto off":
                return AutoOff(Console.Out, Console.Error);
            case "auto status":
                return AutoStatus(opts.ContainsKey("json"));
            case "auto":
                Console.Error.WriteLine("error: `update auto` needs on, off or status\n");
                Console.WriteLine(Usage);
                return 2;
            case "auto-run":
                // The site server runs from the install folder all day; it must not read as
                // "DVRTool is open" or a server PC would never update. The MSI stops it itself
                // and the post-install hook starts it again (SetupCommands).
                AutoUpdateRunner.ExcludedProcessIds = () =>
                    OperatingSystem.IsWindows() && DVRTool.Server.SiteServerSetup.Query().ProcessId is int pid
                        ? [pid]
                        : [];
                return await AutoUpdateRunner.RunAsync(opts.ContainsKey("now"), ct);
            default:
                Console.Error.WriteLine($"error: unknown update subcommand '{subcommand}'\n");
                Console.WriteLine(Usage);
                return 2;
        }
    }

    // Exit code the most recent CheckAsync settled on for the non-Available outcomes.
    private static int LastExit;

    private static async Task<UpdateCheck> CheckAsync(bool json, CancellationToken ct)
    {
        var installed = ProductVersion.Current;
        var policy = UpdatePolicy.Read();
        var settings = UpdateSettings.Load();

        UpdateCheck result;
        if (policy.DisabledReason is { } reason)
        {
            result = new UpdateCheck.Disabled(reason);
        }
        else
        {
            using var client = new UpdateClient(installed);
            result = await client.CheckAsync(settings.SkippedVersion, ct);
            settings.LastCheck = DateTimeOffset.Now;
            if (result is UpdateCheck.Available a)
                settings.LastSeenVersionText = ProductVersion.Format(a.Manifest.Version);
            else if (result is UpdateCheck.UpToDate u)
                settings.LastSeenVersionText = ProductVersion.Format(u.Latest);
            settings.TrySave();
            // Installers from updates that have long since landed (over 100 MB each).
            StagedDownloads.Sweep(UpdateClient.DownloadDirectory, installed);
        }

        if (json)
            Console.WriteLine(ToJson(installed, result));
        else
            Print(installed, result);

        LastExit = result switch
        {
            UpdateCheck.UpToDate or UpdateCheck.Skipped => 0,
            UpdateCheck.Available => ExitAvailable,
            UpdateCheck.Disabled => 3,
            _ => 1,
        };
        return result;
    }

    private static void Print(Version installed, UpdateCheck result)
    {
        Console.WriteLine($"Installed: DVRTool {ProductVersion.Format(installed)}");
        switch (result)
        {
            case UpdateCheck.UpToDate u:
                Console.WriteLine($"Latest:    {ProductVersion.Format(u.Latest)} — up to date.");
                break;
            case UpdateCheck.Available a:
                Console.WriteLine($"Latest:    {ProductVersion.Format(a.Manifest.Version)} — NEWER");
                Console.WriteLine($"  installer: {a.Manifest.FileName} ({a.Manifest.Size / (1024.0 * 1024):F1} MB)");
                if (a.Manifest.PublishedAt is { } when)
                    Console.WriteLine($"  published: {when.ToLocalTime():yyyy-MM-dd HH:mm}");
                Console.WriteLine($"  notes:     {a.Manifest.NotesUrl ?? a.ReleaseUrl.ToString()}");
                Console.WriteLine("  manifest signature: OK (DVRTool release key " +
                                  $"{a.Manifest.KeyId ?? UpdateSigning.KeyId})");
                break;
            case UpdateCheck.Skipped s:
                Console.WriteLine($"Latest:    {ProductVersion.Format(s.Latest)} — newer, but skipped on this " +
                                  "machine (GUI: Skip this version). Delete %APPDATA%\\DVRTool\\updates.json to unskip.");
                break;
            case UpdateCheck.Disabled d:
                Console.WriteLine($"Updates:   disabled — {d.Reason}");
                break;
            case UpdateCheck.Failed f:
                Console.Error.WriteLine((f.SignatureRejected ? "SIGNATURE REJECTED: " : "Could not check: ") + f.Reason);
                break;
        }
    }

    private static string ToJson(Version installed, UpdateCheck result)
    {
        var o = new Dictionary<string, object?>
        {
            ["installed"] = ProductVersion.Format(installed),
            ["status"] = result switch
            {
                UpdateCheck.UpToDate => "up-to-date",
                UpdateCheck.Available => "available",
                UpdateCheck.Skipped => "skipped",
                UpdateCheck.Disabled => "disabled",
                _ => "failed",
            },
        };
        switch (result)
        {
            case UpdateCheck.UpToDate u: o["latest"] = ProductVersion.Format(u.Latest); break;
            case UpdateCheck.Skipped s: o["latest"] = ProductVersion.Format(s.Latest); break;
            case UpdateCheck.Available a:
                o["latest"] = ProductVersion.Format(a.Manifest.Version);
                o["file"] = a.Manifest.FileName;
                o["size"] = a.Manifest.Size;
                o["sha256"] = a.Manifest.Sha256;
                o["notesUrl"] = a.Manifest.NotesUrl ?? a.ReleaseUrl.ToString();
                break;
            case UpdateCheck.Disabled d: o["reason"] = d.Reason; break;
            case UpdateCheck.Failed f: o["reason"] = f.Reason; o["signatureRejected"] = f.SignatureRejected; break;
        }
        return System.Text.Json.JsonSerializer.Serialize(o);
    }

    /// <summary>Downloads with a console progress line; "" on failure (already reported).</summary>
    private static async Task<string> DownloadAsync(UpdateCheck.Available available, CancellationToken ct)
    {
        using var client = new UpdateClient(ProductVersion.Current);
        long total = available.Manifest.Size;
        int lastPercent = -1;
        var progress = new Progress<long>(done =>
        {
            int percent = (int)(done * 100 / Math.Max(total, 1));
            if (percent != lastPercent)
            {
                lastPercent = percent;
                Console.Write($"\rDownloading {available.Manifest.FileName}: {percent,3}%");
            }
        });
        try
        {
            string path = await client.DownloadAsync(available, progress, ct);
            Console.WriteLine();
            Console.WriteLine($"Verified (size + SHA-256): {path}");
            return path;
        }
        catch (UpdateVerificationException ex)
        {
            Console.WriteLine();
            Console.Error.WriteLine($"REJECTED: {ex.Message}");
            return "";
        }
        catch (HttpRequestException ex)
        {
            Console.WriteLine();
            Console.Error.WriteLine($"Download failed: {ex.Message}");
            return "";
        }
    }

    // ----- automatic updates (docs/updates.md, "Automatic updates") -----

    private const string NeedsElevation =
        "error: run this from an elevated prompt (Run as administrator) — it registers a SYSTEM " +
        "scheduled task and writes HKLM\\SOFTWARE\\DVRTool\\Updates.";

    /// <summary>
    /// `update auto on`: register the SYSTEM task against the installed CLI and set Auto=1.
    /// Also what the installer's post-install hook runs for AUTOUPDATE=1.
    /// </summary>
    internal static int AutoOn(TextWriter output, TextWriter error)
    {
        if (!AutoUpdateRunner.IsElevated())
        {
            error.WriteLine(NeedsElevation);
            return 2;
        }
        var policy = UpdatePolicy.Read();
        if (policy.DisabledReason is { } reason)
        {
            error.WriteLine($"error: automatic updates cannot be turned on: {reason}");
            return 3;
        }
        if (policy.CliExe is not { Length: > 0 } cli || !File.Exists(cli))
        {
            error.WriteLine($"error: the installed CLI was not found ({policy.CliExe ?? "no CliExe in HKLM\\SOFTWARE\\DVRTool"}).");
            return 1;
        }
        try
        {
            AutoUpdateTask.RegisterSystemTask(cli);
            (AutoUpdateState.Read() with { Auto = true }).Write();
        }
        catch (Exception ex)
        {
            error.WriteLine($"error: could not turn automatic updates on: {ex.Message}");
            return 1;
        }
        output.WriteLine($"Automatic updates: ON. Task \"{AutoUpdateTask.TaskName}\" runs \"{cli}\" " +
                         $"{AutoUpdateTask.ActionArguments} as SYSTEM hourly and 10 min after boot;");
        output.WriteLine("signed releases install silently while DVRTool is closed.");
        return 0;
    }

    /// <summary>`update auto off`: delete the task, Auto=0, forget pending/installing/failed.</summary>
    internal static int AutoOff(TextWriter output, TextWriter error)
    {
        if (!AutoUpdateRunner.IsElevated())
        {
            error.WriteLine(NeedsElevation);
            return 2;
        }
        try
        {
            AutoUpdateTask.Delete();
            var state = AutoUpdateState.Read();
            new AutoUpdateState(Auto: false, LastCheckUtc: state.LastCheckUtc).Write();
        }
        catch (Exception ex)
        {
            error.WriteLine($"error: could not turn automatic updates off: {ex.Message}");
            return 1;
        }
        output.WriteLine("Automatic updates: OFF. The scheduled task is removed; updates install only " +
                         "when someone clicks Install (GUI) or runs `dvrtool update install --yes`.");
        return 0;
    }

    /// <summary>Re-registers the task when Auto is on (an upgrade refreshes its definition).</summary>
    internal static int AutoRefresh(TextWriter output, TextWriter error)
    {
        if (!AutoUpdateState.Read().Auto)
            return 0;
        return AutoOn(output, error);
    }

    private static int AutoStatus(bool json)
    {
        var policy = UpdatePolicy.Read();
        // Shown as the next run will see it: a mark left by an update that has since landed
        // (or been overtaken by a newer install) is history, not something still pending.
        var state = AutoUpdateState.Read().Housekeep(ProductVersion.Current, DateTimeOffset.UtcNow, out _);
        var task = AutoUpdateTask.Query();
        if (json)
        {
            var o = new Dictionary<string, object?>
            {
                ["auto"] = state.Auto,
                ["policy"] = policy.DisabledReason is null ? "enabled" : "disabled",
                ["policyReason"] = policy.DisabledReason,
                ["taskExists"] = task is not null,
                ["taskEnabled"] = task?.Enabled,
                ["taskLastRun"] = task?.LastRunTime,
                ["taskLastResult"] = task?.LastTaskResult,
                ["taskNextRun"] = task?.NextRunTime,
                ["lastCheckUtc"] = state.LastCheckUtc,
                ["pendingVersion"] = state.PendingVersion,
                ["installingVersion"] = state.InstallingVersion,
                ["installingSinceUtc"] = state.InstallingSinceUtc,
                ["failedVersion"] = state.FailedVersion,
                ["failCount"] = state.FailCount,
                ["installed"] = ProductVersion.Display,
            };
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(o));
            return 0;
        }

        Console.WriteLine($"Installed:          DVRTool {ProductVersion.Display}");
        Console.WriteLine($"Automatic updates:  {(state.Auto ? "ON" : "off")}" +
                          (policy.DisabledReason is { } r ? $" (but updates are disabled: {r})" : ""));
        if (task is null)
            Console.WriteLine($"Scheduled task:     not registered{(state.Auto ? " — PROBLEM: re-run `dvrtool update auto on` elevated" : "")}");
        else
        {
            Console.WriteLine($"Scheduled task:     \"{AutoUpdateTask.TaskName}\" {(task.Enabled ? "enabled" : "DISABLED")}");
            Console.WriteLine(task.LastRunTime is null
                ? "  last run:         never"
                : $"  last run:         {Stamp(task.LastRunTime)} (result 0x{task.LastTaskResult:X})");
            Console.WriteLine($"  next run:         {Stamp(task.NextRunTime)}");
            if (task.Command is { } cmd)
                Console.WriteLine($"  runs:             {cmd}");
        }
        Console.WriteLine($"Last auto check:    {(state.LastCheckUtc is { } c ? c.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "never")}");
        if (state.PendingVersion is { } p)
            Console.WriteLine($"Pending:            {p} (verified; installs once DVRTool is closed)");
        if (state.InstallingVersion is { } i)
            Console.WriteLine($"Installing:         {i} since {state.InstallingSinceUtc?.ToLocalTime():yyyy-MM-dd HH:mm}");
        if (state.FailedVersion is { } f)
            Console.WriteLine($"Failed installs:    {f} x{state.FailCount}" +
                              (state.FailCount >= AutoUpdateState.MaxFailures ? " — given up until a newer release" : ""));
        return 0;

        static string Stamp(DateTime? t) => t is { } v ? v.ToString("yyyy-MM-dd HH:mm") : "never";
    }
}
