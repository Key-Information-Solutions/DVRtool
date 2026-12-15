using System.Diagnostics;

namespace DVRTool.Core.Updates;

/// <summary>Runs a verified MSI as an in-place major upgrade of the installed DVRTool.</summary>
/// <remarks>
/// The MSI stays the only installer: this hands it to <c>msiexec</c> and gets out of the way.
/// The launch is deliberately <b>not elevated</b> by us — msiexec raises the UAC prompt itself
/// for a per-machine upgrade, so the operator sees the standard Windows prompt naming the MSI,
/// not one for cmd.exe. The command runs under <c>cmd.exe</c>, a system binary that survives
/// our own files being replaced, so it can relaunch the new GUI after msiexec returns
/// success; <c>/passive</c> shows only the progress bar. The caller must exit before the
/// upgrade reaches its files-in-use check, or the installer stalls on a restart prompt.
/// <para>
/// <c>MSIFASTINSTALL=1</c> tells Windows Installer not to ask System Restore for a checkpoint
/// first. That checkpoint is a VSS snapshot of C:, and on 2026-10-05 it deadlocked the
/// release machine mid-update (every click hung until a hard power-off). The MSI authors
/// the same property (installer/Package.wxs) so a hand-run install skips it too; passing it
/// here as well covers an MSI built before the property existed.
/// </para>
/// </remarks>
public static class UpdateInstaller
{
    /// <summary>The exact msiexec arguments, for display and for the CLI's dry run.</summary>
    /// <param name="logPath">When given, a verbose MSI log (<c>/l*v</c>) — the automatic
    /// installer's only witness, since nobody is watching a <c>/qn</c> install.</param>
    public static string MsiexecArguments(string msiPath, bool passive = true, string? logPath = null) =>
        $"/i \"{msiPath}\" {(passive ? "/passive" : "/qn")} /norestart MSIFASTINSTALL=1" +
        (string.IsNullOrWhiteSpace(logPath) ? "" : $" /l*v \"{logPath}\"");

    /// <summary>The cmd.exe command line that installs and, optionally, relaunches the GUI.</summary>
    public static string BuildCommand(string msiPath, string? relaunchExe, bool passive = true,
        string? logPath = null)
    {
        string install = $"msiexec {MsiexecArguments(msiPath, passive, logPath)}";
        if (string.IsNullOrWhiteSpace(relaunchExe))
            return install;
        // `start "" "<exe>"` — the empty first quoted argument is start's window title slot.
        return $"{install} && start \"\" \"{relaunchExe}\"";
    }

    /// <summary>
    /// Starts the upgrade and returns immediately. <paramref name="relaunchExe"/> is the GUI
    /// path from the installer's registry key (<see cref="UpdatePolicy.GuiExe"/>), or null.
    /// </summary>
    public static void Launch(string msiPath, string? relaunchExe, bool passive = true,
        string? logPath = null)
    {
        if (!File.Exists(msiPath))
            throw new FileNotFoundException("Installer not found.", msiPath);
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = "/d /c " + BuildCommand(msiPath, relaunchExe, passive, logPath),
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        using var _ = Process.Start(psi) ?? throw new InvalidOperationException("cmd.exe did not start.");
    }
}
