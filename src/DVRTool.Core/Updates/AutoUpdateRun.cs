namespace DVRTool.Core.Updates;

/// <summary>How one <c>update auto-run</c> ended.</summary>
public enum AutoRunOutcome
{
    /// <summary>UPDATES=0, or not an installed copy. Exit 3.</summary>
    PolicyDisabled,
    /// <summary><c>Auto</c> is not 1: nothing to do. Exit 0.</summary>
    AutoOff,
    /// <summary>Not elevated / not SYSTEM: cannot write state or install. Exit 2.</summary>
    NotElevated,
    /// <summary>msiexec was launched less than 30 minutes ago and has not landed. Exit 0.</summary>
    InstallInProgress,
    /// <summary>The 24 h check interval has not passed and nothing is pending. Exit 0.</summary>
    NotDue,
    /// <summary>Checked; nothing newer. Exit 0.</summary>
    UpToDate,
    /// <summary>The check failed (network, signature, malformed). Exit 1.</summary>
    CheckFailed,
    /// <summary>The newest version failed to install <see cref="AutoUpdateState.MaxFailures"/>
    /// times; waiting for a newer one. Exit 0.</summary>
    GivenUp,
    /// <summary>Download or verification failed. Exit 1.</summary>
    DownloadFailed,
    /// <summary>The verified MSI is not in this account's private folder. Exit 1.</summary>
    UnsafeDownloadPath,
    /// <summary>DVRTool is running; the verified MSI stays pending. Exit 0.</summary>
    Deferred,
    /// <summary>msiexec launched. Exit 0.</summary>
    Installing,
    /// <summary>msiexec could not be launched. Exit 1.</summary>
    LaunchFailed,
    /// <summary>The HKLM state could not be written. Exit 1.</summary>
    StateWriteFailed,
}

/// <summary>The result of one run: what happened, the process exit code, one line for the log.</summary>
public sealed record AutoRunResult(AutoRunOutcome Outcome, int ExitCode, string Message);

/// <summary>
/// Everything <see cref="AutoUpdateRun"/> touches outside itself. The real implementation is
/// <see cref="AutoUpdateRunner"/>'s; the tests pass a fake, which is what makes every branch
/// of the decision testable without a network, a registry or a SYSTEM token.
/// </summary>
public interface IAutoUpdateHost
{
    DateTimeOffset Now { get; }
    /// <summary><see cref="UpdatePolicy.DisabledReason"/>.</summary>
    string? PolicyDisabledReason { get; }
    bool IsElevated { get; }
    /// <summary>The running (= installed) build.</summary>
    Version InstalledVersion { get; }
    AutoUpdateState ReadState();
    /// <summary>Persists the state; throws on failure.</summary>
    void WriteState(AutoUpdateState state);
    /// <summary><see cref="UpdateSettings.IsCheckDue"/> for this account's settings file.</summary>
    bool IsCheckDue(DateTimeOffset now);
    /// <summary>Records a completed check in this account's settings file.</summary>
    void RecordCheck(DateTimeOffset now, UpdateCheck result);
    /// <summary><see cref="UpdateClient.CheckAsync"/> with no skipped version.</summary>
    Task<UpdateCheck> CheckAsync(CancellationToken ct);
    /// <summary><see cref="UpdateClient.DownloadAsync"/>: the verified MSI's path; throws on failure.</summary>
    Task<string> DownloadAsync(UpdateCheck.Available update, CancellationToken ct);
    /// <summary>The folder a verified MSI must lie under to be installed (this account's
    /// LocalApplicationData).</summary>
    string PrivateDownloadRoot { get; }
    /// <summary>Descriptions of the processes running from the install folder; empty = free.</summary>
    IReadOnlyList<string> ProcessesUsingInstall();
    Task DelayAsync(TimeSpan delay, CancellationToken ct);
    /// <summary>Starts msiexec silently and returns; throws on failure.</summary>
    void LaunchInstall(string msiPath, string logPath);
    /// <summary>Where msiexec's verbose log for <paramref name="version"/> goes.</summary>
    string MsiLogPath(Version version);
    /// <summary>Deletes what <see cref="StagedDownloads.Spent"/> names in this account's
    /// download folder. Best effort: never throws.</summary>
    void RemoveSpentDownloads(Version installed);
    void Log(string line);
}

/// <summary>
/// The decision of one <c>dvrtool update auto-run</c>: check, download, verify, wait for
/// DVRTool to be closed, launch a silent install — with every outside effect behind
/// <see cref="IAutoUpdateHost"/>.
/// </summary>
/// <remarks>
/// <para>
/// A check runs when the 24 h interval is due, on <c>--now</c>, <b>or whenever a version is
/// pending</b>: the staged MSI is never installed on the strength of an earlier run — the
/// manifest is re-fetched and re-verified, and <see cref="UpdateClient.DownloadAsync"/> re-hashes
/// the file it reuses, so what msiexec gets is what the signed manifest names at that moment.
/// A failed check is not recorded as a check, so a network outage is retried next hour
/// rather than next day.
/// </para>
/// <para>
/// Per-user "Skip this version" does not apply here: a machine an administrator put on
/// automatic updates takes every signed release, and the per-user file is not even the same
/// account's. The brake is the three-strikes rule instead.
/// </para>
/// </remarks>
public static class AutoUpdateRun
{
    /// <summary>How long a run waits for DVRTool to close before deferring.</summary>
    public static readonly TimeSpan InUseWait = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan InUsePoll = TimeSpan.FromSeconds(2);

    public static async Task<AutoRunResult> ExecuteAsync(IAutoUpdateHost host, bool now, CancellationToken ct)
    {
        if (host.PolicyDisabledReason is { } reason)
            return new(AutoRunOutcome.PolicyDisabled, 3, reason);

        var state = host.ReadState();
        if (!state.Auto)
            return new(AutoRunOutcome.AutoOff, 0, "automatic updates are off; nothing to do");
        if (!host.IsElevated)
            return new(AutoRunOutcome.NotElevated, 2,
                "not elevated: auto-run needs SYSTEM (the scheduled task) or an elevated prompt");

        var installed = host.InstalledVersion;
        var startTime = host.Now;

        // 1. Housekeeping: what did the last install do?
        var tidied = state.Housekeep(installed, startTime, out var notes);
        foreach (string note in notes)
            host.Log(note);
        if (tidied != state)
        {
            if (!TryWrite(host, tidied, out var writeFail))
                return writeFail;
            state = tidied;
        }
        if (state.InstallingVersion is { } running)
            return new(AutoRunOutcome.InstallInProgress, 0,
                $"install of {running} started {state.InstallingSinceUtc:yyyy-MM-dd HH:mm}Z is still in progress");

        // Only past that return: nothing is tidied while an install may still be reading it.
        host.RemoveSpentDownloads(installed);

        // 2. Check, when due.
        bool due = now || state.PendingVersion is not null || host.IsCheckDue(startTime);
        if (!due)
            return new(AutoRunOutcome.NotDue, 0, "no check due and nothing pending");

        var check = await host.CheckAsync(ct);
        if (check is not UpdateCheck.Failed)
        {
            host.RecordCheck(host.Now, check);
            state = state with { LastCheckUtc = host.Now.ToUniversalTime() };
            if (!TryWrite(host, state, out var writeFail))
                return writeFail;
        }

        UpdateCheck.Available available;
        switch (check)
        {
            case UpdateCheck.Available a:
                available = a;
                break;
            case UpdateCheck.UpToDate u:
                return new(AutoRunOutcome.UpToDate, 0,
                    $"up to date ({ProductVersion.Format(installed)}; latest {ProductVersion.Format(u.Latest)})");
            case UpdateCheck.Failed f:
                return new(AutoRunOutcome.CheckFailed, 1,
                    (f.SignatureRejected ? "SIGNATURE REJECTED: " : "check failed: ") + f.Reason);
            case UpdateCheck.Disabled d:
                return new(AutoRunOutcome.PolicyDisabled, 3, d.Reason);
            default:
                // Skipped cannot happen (no skipped version is passed); treat as up to date.
                return new(AutoRunOutcome.UpToDate, 0, "nothing to install");
        }

        var target = available.Manifest.Version;
        string targetText = ProductVersion.Format(target);
        if (state.HasGivenUpOn(target))
            return new(AutoRunOutcome.GivenUp, 0,
                $"{targetText} failed to install {state.FailCount} times; waiting for a newer release " +
                "(see the msi-*.log beside this log)");

        // 3. Download + verify (reuses a staged file only if it re-hashes).
        string msi;
        try
        {
            msi = await host.DownloadAsync(available, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(AutoRunOutcome.DownloadFailed, 1,
                (ex is UpdateVerificationException ? "REJECTED: " : "download failed: ") + ex.Message);
        }

        // The verified file must be somewhere a standard user cannot write. Under SYSTEM the
        // download folder is %LOCALAPPDATA% of the system profile, which only SYSTEM and
        // administrators can touch; anywhere else, a user could swap the MSI between the hash
        // check and msiexec opening it — and msiexec runs it as SYSTEM.
        if (!UpdatePolicy.IsUnder(msi, host.PrivateDownloadRoot))
            return new(AutoRunOutcome.UnsafeDownloadPath, 1,
                $"refusing to install {msi}: not under this account's private folder {host.PrivateDownloadRoot}");

        if (state.PendingVersion != targetText)
        {
            state = state with { PendingVersion = targetText };
            if (!TryWrite(host, state, out var writeFail))
                return writeFail;
        }

        // 4. Wait for DVRTool to be closed (the GUI triggers this task while it is exiting).
        var waited = TimeSpan.Zero;
        while (true)
        {
            var users = host.ProcessesUsingInstall();
            if (users.Count == 0)
                break;
            if (waited >= InUseWait)
                return new(AutoRunOutcome.Deferred, 0,
                    $"{targetText} verified and pending; DVRTool is in use ({string.Join(", ", users)}) — " +
                    "will install after it closes");
            await host.DelayAsync(InUsePoll, ct);
            waited += InUsePoll;
        }

        // 5. Install. Mark first: if this process dies right after launching, the next run
        // still knows an install is under way and counts it if it never lands.
        state = state with { InstallingVersion = targetText, InstallingSinceUtc = host.Now.ToUniversalTime() };
        if (!TryWrite(host, state, out var markFail))
            return markFail;
        string log = host.MsiLogPath(target);
        try
        {
            host.LaunchInstall(msi, log);
        }
        catch (Exception ex)
        {
            int count = state.FailedVersion == targetText ? state.FailCount + 1 : 1;
            state = state with
            {
                InstallingVersion = null, InstallingSinceUtc = null,
                FailedVersion = targetText, FailCount = count,
            };
            TryWrite(host, state, out _);
            return new(AutoRunOutcome.LaunchFailed, 1,
                $"could not start msiexec for {targetText} (failure {count} of {AutoUpdateState.MaxFailures}): {ex.Message}");
        }
        return new(AutoRunOutcome.Installing, 0,
            $"installing {targetText} over {ProductVersion.Format(installed)} (msiexec /qn, log {log})");
    }

    private static bool TryWrite(IAutoUpdateHost host, AutoUpdateState state, out AutoRunResult failure)
    {
        try
        {
            host.WriteState(state);
            failure = null!;
            return true;
        }
        catch (Exception ex)
        {
            failure = new(AutoRunOutcome.StateWriteFailed, 1, $"could not write update state: {ex.Message}");
            return false;
        }
    }
}
