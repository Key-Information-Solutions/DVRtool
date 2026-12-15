using System.Runtime.InteropServices;

namespace DVRTool.Core.Site;

/// <summary>What Windows says about the site-server service right now.</summary>
public sealed record SiteServiceState(bool Installed, bool Running, int? ProcessId, string StatusText);

/// <summary>
/// Asks Windows whether this computer runs the site server. Read-only, and needs no elevation —
/// which is why it lives here rather than beside the code that installs the service: the GUI
/// asks the same question to decide what its Site server window offers.
/// </summary>
public static class SiteService
{
    public const string Name = "DVRToolSiteServer";

    /// <summary>The port the service listens on unless it was installed with another.</summary>
    public const int DefaultPort = 47601;

    public static SiteServiceState Query()
    {
        if (!OperatingSystem.IsWindows())
            return new SiteServiceState(false, false, null, "not installed");

        nint manager = OpenSCManager(null, null, ScManagerConnect);
        if (manager == 0)
            return new SiteServiceState(false, false, null, "the service manager could not be opened");
        try
        {
            nint service = OpenService(manager, Name, ServiceQueryStatus);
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
