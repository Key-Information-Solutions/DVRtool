using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;

namespace DVRTool.Server;

/// <summary>What Windows says about the site-server service right now.</summary>
public sealed record SiteServiceState(bool Installed, bool Running, int? ProcessId, string StatusText);

/// <summary>
/// Installs and removes the site server as a Windows service: the service itself, its data
/// folder's permissions and its firewall rule.
/// </summary>
/// <remarks>
/// <para>
/// The service is <c>dvrtool.exe server run</c> under <c>NT AUTHORITY\LocalService</c> — an
/// account with no rights of its own, given write access to exactly one folder. It is created
/// by this code rather than by the MSI because it is optional (one machine per site runs it)
/// and the executable it runs is the ordinary CLI; the MSI's part is only to stop it before
/// replacing files and start it again afterwards (<c>dvrtool setup post-install</c>).
/// </para>
/// <para>
/// Everything here needs an elevated prompt and says so plainly when it does not have one.
/// </para>
/// </remarks>
public static class SiteServerSetup
{
    // Windows services, ACLs and the firewall: Windows-only, like the product. The CLI checks
    // OperatingSystem.IsWindows() before it comes here (see SavedDevice for the same pattern).
#pragma warning disable CA1416

    public const string ServiceName = SiteServerDefaults.ServiceName;
    public const string DisplayName = "DVRTool Site Server";
    public const string FirewallRuleName = "DVRTool Site Server";

    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    // ----- data folder -----

    /// <summary>
    /// Creates the data folder readable only by administrators, SYSTEM and the service account.
    /// </summary>
    /// <remarks>
    /// It holds the workstation keys and the certificate's private key, so "whoever can log on
    /// to this PC" must not be able to read it — and must not be able to swap it for a folder
    /// of their own either. <c>C:\ProgramData</c> lets any user create a subfolder, so a
    /// <c>DVRTool</c> folder that already exists there and belongs to an ordinary user is
    /// refused: its owner could replace anything created inside it.
    /// </remarks>
    public static void PrepareDataDir(string dataDir)
    {
        var dir = new DirectoryInfo(Path.GetFullPath(dataDir));
        var parent = dir.Parent;
        if (parent is { Exists: true } && IsUnder(parent.FullName,
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)))
        {
            var owner = parent.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner is null || !IsTrustedOwner(owner))
                throw new InvalidOperationException(
                    $"{parent.FullName} already exists and belongs to an ordinary user account, so " +
                    "the server's keys would not be safe inside it. Delete that folder, or choose " +
                    "another with --data-dir.");
        }

        dir.Create();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var (sid, rights) in new[]
                 {
                     (WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl),
                     (WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl),
                     (WellKnownSidType.LocalServiceSid, FileSystemRights.Modify),
                 })
        {
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), rights,
                inherit, PropagationFlags.None, AccessControlType.Allow));
        }
        dir.SetAccessControl(security);
    }

    private static bool IsTrustedOwner(SecurityIdentifier owner) =>
        owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
        owner.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
        owner.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; // TrustedInstaller

    private static bool IsUnder(string path, string root) =>
        (Path.GetFullPath(path).TrimEnd('\\') + "\\").StartsWith(
            Path.GetFullPath(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    // ----- service -----

    /// <summary>Creates (or re-points) the service, opens the firewall port and starts it.</summary>
    public static void Install(string cliExe, string dataDir, int port, Action<string> say)
    {
        string binPath = $"\"{cliExe}\" server run --data-dir \"{dataDir.TrimEnd('\\')}\" --port {port}";
        bool exists = Query().Installed;
        if (exists)
        {
            Stop(say);
            Sc("config", ServiceName, "binPath=", binPath, "start=", "delayed-auto",
                "obj=", @"NT AUTHORITY\LocalService", "password=", "");
            say($"Updated the existing {DisplayName} service.");
        }
        else
        {
            Sc("create", ServiceName, "binPath=", binPath, "start=", "delayed-auto",
                "obj=", @"NT AUTHORITY\LocalService", "DisplayName=", DisplayName);
            say($"Created the {DisplayName} service (runs as LocalService).");
        }
        Sc("description", ServiceName,
            "Shares door names, people and door groups between DVRTool workstations on this site.");
        // Come back by itself after a crash: a minute, a minute, then five.
        Sc("failure", ServiceName, "reset=", "86400", "actions=", "restart/60000/restart/60000/restart/300000");

        // Replace rather than add: a second install on another port must not leave the old hole.
        Run("netsh", ["advfirewall", "firewall", "delete", "rule", $"name={FirewallRuleName}"], tolerateFailure: true);
        Run("netsh", ["advfirewall", "firewall", "add", "rule", $"name={FirewallRuleName}", "dir=in",
            "action=allow", "protocol=TCP", $"localport={port}", $"program={cliExe}", "profile=any"],
            tolerateFailure: false);
        say($"Opened TCP port {port} in Windows Firewall for dvrtool.exe.");

        Sc("start", ServiceName);
        say("Started the service.");
    }

    /// <summary>Stops and deletes the service and its firewall rule. The data folder stays.</summary>
    public static void Uninstall(Action<string> say)
    {
        if (Query().Installed)
        {
            Stop(say);
            Sc("delete", ServiceName);
            say($"Removed the {DisplayName} service.");
        }
        Run("netsh", ["advfirewall", "firewall", "delete", "rule", $"name={FirewallRuleName}"], tolerateFailure: true);
    }

    private static void Stop(Action<string> say)
    {
        try
        {
            using var controller = new ServiceController(ServiceName);
            if (controller.Status is ServiceControllerStatus.Stopped)
                return;
            controller.Stop();
            controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception
                                       or System.ServiceProcess.TimeoutException)
        {
            say($"note: the service did not stop cleanly ({ex.Message}).");
        }
    }

    /// <summary>
    /// Starts the service if this machine has one — the installer's hook after an upgrade
    /// replaced the files it runs from. Quiet when there is no service.
    /// </summary>
    public static bool StartIfInstalled()
    {
        try
        {
            using var controller = new ServiceController(ServiceName);
            if (controller.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending)
                return true;
            controller.Start();
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Whether the service exists and runs, and under which process.</summary>
    public static SiteServiceState Query()
    {
        nint manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager == 0)
            return new SiteServiceState(false, false, null, "the service manager could not be opened");
        try
        {
            nint service = OpenService(manager, ServiceName, ServiceQueryStatus);
            if (service == 0)
                return new SiteServiceState(false, false, null, "not installed");
            try
            {
                var status = new ServiceStatusProcess();
                if (!QueryServiceStatusEx(service, 0, ref status, Marshal.SizeOf<ServiceStatusProcess>(), out _))
                    return new SiteServiceState(true, false, null, "installed (state unreadable)");
                bool running = status.CurrentState == 4; // SERVICE_RUNNING
                string text = status.CurrentState switch
                {
                    1 => "stopped",
                    2 => "starting",
                    3 => "stopping",
                    4 => "running",
                    _ => $"state {status.CurrentState}",
                };
                return new SiteServiceState(true, running,
                    status.ProcessId != 0 ? (int)status.ProcessId : null, text);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    // ----- plumbing -----

    private static void Sc(params string[] args) => Run("sc.exe", args, tolerateFailure: false);

    private static void Run(string exe, string[] args, bool tolerateFailure)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, exe))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"{exe} did not start.");
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 && !tolerateFailure)
            throw new InvalidOperationException(
                $"{exe} {args[0]} failed (exit {process.ExitCode}): {output.Trim()}");
    }

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode,
            CheckPoint, WaitHint, ProcessId, ServiceFlags;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenService(nint manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(nint service, int infoLevel,
        ref ServiceStatusProcess status, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(nint handle);
}
