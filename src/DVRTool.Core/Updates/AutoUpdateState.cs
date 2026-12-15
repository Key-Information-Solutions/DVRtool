using System.Globalization;
using Microsoft.Win32;

namespace DVRTool.Core.Updates;

/// <summary>
/// The per-machine state of automatic (background) updating, kept as values under
/// <c>HKLM\SOFTWARE\DVRTool\Updates</c> beside the installer's <c>Enabled</c> policy flag.
/// </summary>
/// <remarks>
/// <para>
/// HKLM, not a file in a profile, because three different identities need it: the SYSTEM task
/// that installs (<c>dvrtool update auto-run</c>), the elevated <c>update auto on|off</c> that an
/// administrator runs, and a standard user's GUI that only reads it (the banner wording, the
/// "is an update half-installed?" startup guard). Everyone can read HKLM; only administrators
/// and SYSTEM can write it, which is exactly the split wanted.
/// </para>
/// <para>
/// None of these values is authored by the MSI, so a major upgrade (which removes and rewrites
/// the MSI's own values) leaves them alone: the switch an administrator turned on survives every
/// update it causes. <c>setup pre-uninstall</c> removes them on a real uninstall.
/// </para>
/// </remarks>
/// <param name="Auto"><c>Auto</c> = 1: the scheduled task should install updates by itself.</param>
/// <param name="PendingVersion">A verified MSI for this version is staged and waiting for
/// DVRTool to be closed.</param>
/// <param name="InstallingVersion">msiexec was launched for this version…</param>
/// <param name="InstallingSinceUtc">…at this time. Cleared once the version lands; counted as
/// a failure if it has not landed after <see cref="InstallTimeout"/>.</param>
/// <param name="FailedVersion">The version whose installs have failed…</param>
/// <param name="FailCount">…this many times. At <see cref="MaxFailures"/> that version is given
/// up on until a newer one is published.</param>
/// <param name="LastCheckUtc">When the task last completed a check against the release channel
/// (the task's own <c>updates.json</c> sits in SYSTEM's profile, which nobody else can read).</param>
public sealed record AutoUpdateState(
    bool Auto = false,
    string? PendingVersion = null,
    string? InstallingVersion = null,
    DateTimeOffset? InstallingSinceUtc = null,
    string? FailedVersion = null,
    int FailCount = 0,
    DateTimeOffset? LastCheckUtc = null)
{
    /// <summary>After this long an install that has not landed is counted as failed.</summary>
    public static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(30);

    /// <summary>How long after launching msiexec the GUI refuses to open over it.</summary>
    public static readonly TimeSpan GuiHoldWindow = TimeSpan.FromMinutes(10);

    /// <summary>Failed installs of one version before it is given up on — never an hourly
    /// reinstall loop.</summary>
    public const int MaxFailures = 3;

    public const string AutoValue = "Auto";
    public const string PendingValue = "PendingVersion";
    public const string InstallingValue = "InstallingVersion";
    public const string InstallingSinceValue = "InstallingSinceUtc";
    public const string FailedValue = "FailedVersion";
    public const string FailCountValue = "FailCount";
    public const string LastCheckValue = "LastCheckUtc";

    /// <summary>Every value this record owns — what <c>pre-uninstall</c> removes. Never
    /// <c>Enabled</c>, which belongs to the MSI.</summary>
    public static IReadOnlyList<string> ValueNames { get; } =
    [
        AutoValue, PendingValue, InstallingValue, InstallingSinceValue, FailedValue,
        FailCountValue, LastCheckValue,
    ];

    /// <summary>True when <paramref name="version"/> has failed to install too often.</summary>
    public bool HasGivenUpOn(Version version) =>
        FailCount >= MaxFailures && ProductVersion.TryParse(FailedVersion, out var failed) &&
        failed == version;

    /// <summary>
    /// Tidies the state against what is actually installed: an update that landed clears its
    /// pending/installing/failed marks, and an install still not landed after
    /// <see cref="InstallTimeout"/> counts one failure against its version. Pure.
    /// </summary>
    public AutoUpdateState Housekeep(Version installed, DateTimeOffset now, out IReadOnlyList<string> notes)
    {
        var said = new List<string>();
        var s = this;

        if (s.PendingVersion is { } pending &&
            (!ProductVersion.TryParse(pending, out var p) || p <= installed))
        {
            said.Add($"pending {pending} cleared (installed {ProductVersion.Format(installed)})");
            s = s with { PendingVersion = null };
        }

        if (s.InstallingVersion is { } installing)
        {
            if (!ProductVersion.TryParse(installing, out var i))
            {
                said.Add($"unreadable installing version '{installing}' cleared");
                s = s with { InstallingVersion = null, InstallingSinceUtc = null };
            }
            else if (i <= installed)
            {
                said.Add($"update to {installing} landed");
                s = s with { InstallingVersion = null, InstallingSinceUtc = null };
            }
            else if (s.InstallingSinceUtc is not { } since || now - since >= InstallTimeout ||
                     since > now + TimeSpan.FromHours(1))
            {
                // A missing or future-stamped start reads as "long ago": the alternative is an
                // install mark nothing can ever clear.
                int count = ProductVersion.TryParse(s.FailedVersion, out var f) && f == i
                    ? s.FailCount + 1
                    : 1;
                said.Add($"install of {installing} did not land (failure {count} of {MaxFailures})");
                s = s with
                {
                    InstallingVersion = null, InstallingSinceUtc = null,
                    FailedVersion = ProductVersion.Format(i), FailCount = count,
                };
            }
        }

        if (s.FailedVersion is { } failedText &&
            (!ProductVersion.TryParse(failedText, out var fv) || fv <= installed))
        {
            s = s with { FailedVersion = null, FailCount = 0 };
        }

        notes = said;
        return s;
    }

    /// <summary>
    /// True when the GUI must not open: msiexec was launched for a newer version within
    /// <see cref="GuiHoldWindow"/> and the installed version is still older, so the install is
    /// most likely running — a GUI that loads our DLLs now makes the silent MSI leave a
    /// half-replaced install waiting for a reboot. A missing installed version (the upgrade
    /// removed the old product's key and has not written the new one yet) counts as older.
    /// </summary>
    public bool ShouldHoldGuiStartup(string? installedVersionText, DateTimeOffset now)
    {
        if (!ProductVersion.TryParse(InstallingVersion, out var installing) ||
            InstallingSinceUtc is not { } since)
            return false;
        if (since > now + TimeSpan.FromMinutes(1) || now - since > GuiHoldWindow)
            return false;
        return !ProductVersion.TryParse(installedVersionText, out var installed) || installed < installing;
    }

    // ----- registry -----

    // Registry access is Windows-only and so is DVRTool; Core carries no platform in its TFM so
    // that the CLI stays a plain net10.0 build (see SavedDevices.cs).
#pragma warning disable CA1416 // Validate platform compatibility

    /// <summary>
    /// Reads the state. Never throws: an unreadable key or value reads as the default, which
    /// is "off" — automatic installs need the value to be readable as 1.
    /// </summary>
    public static AutoUpdateState Read()
    {
        if (!OperatingSystem.IsWindows())
            return new AutoUpdateState();
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(UpdatePolicy.UpdatesRegistryPath);
            if (key is null)
                return new AutoUpdateState();
            return new AutoUpdateState(
                Auto: key.GetValue(AutoValue) is int a && a == 1,
                PendingVersion: Text(key, PendingValue),
                InstallingVersion: Text(key, InstallingValue),
                InstallingSinceUtc: Time(key, InstallingSinceValue),
                FailedVersion: Text(key, FailedValue),
                FailCount: key.GetValue(FailCountValue) is int n && n > 0 ? n : 0,
                LastCheckUtc: Time(key, LastCheckValue));
        }
        catch (Exception)
        {
            // Read is called from the GUI's startup guard; nothing here may stop the app.
            return new AutoUpdateState();
        }
    }

    /// <summary>
    /// Writes every value (a null removes it). Throws on failure — the caller decides whether
    /// a failed write is fatal (it is for <c>auto on</c>, it is a log line for the task).
    /// Needs an administrator or SYSTEM token.
    /// </summary>
    public void Write()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = hklm.CreateSubKey(UpdatePolicy.UpdatesRegistryPath, writable: true)
                        ?? throw new UnauthorizedAccessException(
                            $@"Could not open HKLM\{UpdatePolicy.UpdatesRegistryPath} for writing.");
        key.SetValue(AutoValue, Auto ? 1 : 0, RegistryValueKind.DWord);
        SetOrDelete(key, PendingValue, PendingVersion);
        SetOrDelete(key, InstallingValue, InstallingVersion);
        SetOrDelete(key, InstallingSinceValue, InstallingSinceUtc?.UtcDateTime.ToString("o", CultureInfo.InvariantCulture));
        SetOrDelete(key, FailedValue, FailedVersion);
        if (FailCount > 0)
            key.SetValue(FailCountValue, FailCount, RegistryValueKind.DWord);
        else
            key.DeleteValue(FailCountValue, throwOnMissingValue: false);
        SetOrDelete(key, LastCheckValue, LastCheckUtc?.UtcDateTime.ToString("o", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Removes every value this record owns, then the <c>Updates</c> key and the
    /// <c>DVRTool</c> key if that leaves them empty (an uninstall's last step). Throws on failure.
    /// </summary>
    public static void RemoveAll()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using (var key = hklm.OpenSubKey(UpdatePolicy.UpdatesRegistryPath, writable: true))
        {
            if (key is null)
                return;
            foreach (string name in ValueNames)
                key.DeleteValue(name, throwOnMissingValue: false);
        }
        DeleteIfEmpty(hklm, UpdatePolicy.UpdatesRegistryPath);
        DeleteIfEmpty(hklm, UpdatePolicy.RegistryPath);
    }

    private static void DeleteIfEmpty(RegistryKey hklm, string path)
    {
        using (var key = hklm.OpenSubKey(path))
        {
            if (key is null || key.ValueCount > 0 || key.SubKeyCount > 0)
                return;
        }
        hklm.DeleteSubKey(path, throwOnMissingSubKey: false);
    }

    private static void SetOrDelete(RegistryKey key, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            key.DeleteValue(name, throwOnMissingValue: false);
        else
            key.SetValue(name, value, RegistryValueKind.String);
    }

    private static string? Text(RegistryKey key, string name) =>
        key.GetValue(name) is string s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static DateTimeOffset? Time(RegistryKey key, string name) =>
        Text(key, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t)
            ? t
            : null;

    /// <summary>
    /// The GUI's startup guard in one exception-proof call: reads the state and the installed
    /// <c>Version</c> and answers <see cref="ShouldHoldGuiStartup"/>. Any failure is false
    /// (start normally).
    /// </summary>
    public static bool ShouldHoldGuiStartupNow()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                return false;
            var state = Read();
            if (state.InstallingVersion is null)
                return false;
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(UpdatePolicy.RegistryPath);
            return state.ShouldHoldGuiStartup(key?.GetValue("Version") as string, DateTimeOffset.UtcNow);
        }
        catch (Exception)
        {
            return false;
        }
    }
#pragma warning restore CA1416
}
