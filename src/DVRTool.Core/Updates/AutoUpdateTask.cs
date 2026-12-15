using System.Globalization;
using System.Security;

namespace DVRTool.Core.Updates;

/// <summary>Who a task runs as. <see cref="System"/> is the product; the interactive form
/// exists so the registration path can be exercised without elevation.</summary>
public sealed record TaskPrincipal(string UserId, string? LogonType, string RunLevel, int RegisterLogonType)
{
    /// <summary>LocalSystem, highest run level — what installs a per-machine MSI with nobody
    /// at the keyboard. <c>TASK_LOGON_SERVICE_ACCOUNT</c> (5).</summary>
    public static TaskPrincipal System { get; } = new("S-1-5-18", null, "HighestAvailable", 5);

    /// <summary>A user's own interactive token, least privilege. <c>TASK_LOGON_INTERACTIVE_TOKEN</c> (3).</summary>
    public static TaskPrincipal Interactive(string userSid) =>
        new(userSid, "InteractiveToken", "LeastPrivilege", 3);
}

/// <summary>What Task Scheduler reports about a registered task.</summary>
public sealed record ScheduledTaskInfo(bool Enabled, DateTime? LastRunTime, int LastTaskResult,
    DateTime? NextRunTime, string? Command);

/// <summary>
/// The <c>DVRTool Automatic Update</c> scheduled task: hourly and 10 minutes after boot, as
/// SYSTEM, it runs <c>"&lt;InstallDir&gt;\cli\dvrtool.exe" update auto-run</c>.
/// </summary>
/// <remarks>
/// <para>
/// A scheduled task rather than a service: nothing needs to stay resident between checks, the
/// task survives the MSI replacing <c>dvrtool.exe</c> (it names a path, not a running image),
/// and Task Scheduler already owns "run as SYSTEM on a timer, catch up after sleep, never two
/// at once" (<c>StartWhenAvailable</c>, <c>IgnoreNew</c>).
/// </para>
/// <para>
/// The security descriptor additionally grants Authenticated Users read + execute, so a
/// standard user's GUI can <em>trigger</em> the task when it closes. The action is a fixed
/// command line that takes no input from whoever triggers it, so that grant is worth exactly
/// "check now" and nothing else.
/// </para>
/// <para>
/// Registered through the Task Scheduler COM API by late binding (<c>Schedule.Service</c>):
/// no schtasks.exe child whose quoting and exit codes would need parsing, no temp XML file a
/// standard user could swap between write and import, and no interop assembly.
/// </para>
/// </remarks>
public static class AutoUpdateTask
{
    public const string TaskName = "DVRTool Automatic Update";

    /// <summary>The action's arguments: the task can only ever do this.</summary>
    public const string ActionArguments = "update auto-run";

    /// <summary>SYSTEM and Administrators full access; Authenticated Users read + execute
    /// (enough to run it on demand, not to change what it runs).</summary>
    public const string SecurityDescriptor = "D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;AU)";

    private const int TaskCreateOrUpdate = 6;

    /// <summary>
    /// The task definition, as Task Scheduler 1.2 XML. Pure, so it is unit-tested.
    /// </summary>
    /// <param name="command">Full path of the executable the action runs.</param>
    /// <param name="arguments">The action's arguments.</param>
    /// <param name="principal">Who it runs as.</param>
    /// <param name="startBoundary">When the hourly trigger first fires (local wall clock).
    /// Callers pass "an hour from now": a start boundary in the past makes
    /// <c>StartWhenAvailable</c> fire the moment the task is registered, which inside the MSI's
    /// own post-install step would start a second installer next to the running one.</param>
    public static string BuildXml(string command, string arguments, TaskPrincipal principal,
        DateTime startBoundary)
    {
        string start = startBoundary.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        string logon = principal.LogonType is { } lt
            ? $"\n      <LogonType>{Esc(lt)}</LogonType>"
            : "";
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Author>DVRTool</Author>
                <Description>Installs signed DVRTool releases in the background while DVRTool is closed. Turned on and off with `dvrtool update auto on|off` (docs/updates.md).</Description>
              </RegistrationInfo>
              <Triggers>
                <TimeTrigger>
                  <Repetition>
                    <Interval>PT1H</Interval>
                    <StopAtDurationEnd>false</StopAtDurationEnd>
                  </Repetition>
                  <StartBoundary>{start}</StartBoundary>
                  <Enabled>true</Enabled>
                </TimeTrigger>
                <BootTrigger>
                  <Delay>PT10M</Delay>
                  <Enabled>true</Enabled>
                </BootTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{Esc(principal.UserId)}</UserId>{logon}
                  <RunLevel>{Esc(principal.RunLevel)}</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <ExecutionTimeLimit>PT1H</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{Esc(command)}</Command>
                  <Arguments>{Esc(arguments)}</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static string Esc(string s) => SecurityElement.Escape(s) ?? "";

    // The Task Scheduler COM API is Windows-only and so is DVRTool (see SavedDevices.cs).
#pragma warning disable CA1416 // Validate platform compatibility

    /// <summary>Registers (or replaces) the SYSTEM task that runs <paramref name="cliExe"/>.
    /// Needs an administrator or SYSTEM token. Throws on failure.</summary>
    public static void RegisterSystemTask(string cliExe) =>
        Register(TaskName, BuildXml(cliExe, ActionArguments, TaskPrincipal.System,
            DateTime.Now.AddHours(1)), TaskPrincipal.System, SecurityDescriptor);

    /// <summary>Registers a task from XML text. <paramref name="sddl"/> null keeps the default
    /// descriptor. Throws on failure.</summary>
    public static void Register(string name, string xml, TaskPrincipal principal, string? sddl)
    {
        dynamic folder = RootFolder();
        // RegisterTask(path, xmlText, flags, userId, password, logonType, sddl). The principal
        // is in the XML; userId/password stay empty for both SYSTEM and an interactive token.
        folder.RegisterTask(name, xml, TaskCreateOrUpdate, null, null, principal.RegisterLogonType,
            (object?)sddl);
    }

    /// <summary>The task's state, or null when it is not registered (or cannot be read).</summary>
    public static ScheduledTaskInfo? Query(string name = TaskName)
    {
        try
        {
            dynamic folder = RootFolder();
            dynamic task = folder.GetTask(name);
            string? command = null;
            try
            {
                dynamic actions = task.Definition.Actions;
                if ((int)actions.Count > 0)
                {
                    dynamic action = actions.Item(1);
                    command = $"\"{(string)action.Path}\" {(string)action.Arguments}";
                }
            }
            catch (Exception)
            {
                // A task the caller may run but not read in full still exists.
            }
            return new ScheduledTaskInfo((bool)task.Enabled, Date((DateTime)task.LastRunTime),
                (int)task.LastTaskResult, Date((DateTime)task.NextRunTime), command);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Starts the task now. Throws on failure (not registered, no execute right).</summary>
    public static void Run(string name = TaskName)
    {
        dynamic folder = RootFolder();
        dynamic task = folder.GetTask(name);
        task.Run(null);
    }

    /// <summary>Deletes the task; a task that is not there is not an error. Throws on any
    /// other failure.</summary>
    public static void Delete(string name = TaskName)
    {
        dynamic folder = RootFolder();
        try
        {
            folder.DeleteTask(name, 0);
        }
        catch (Exception ex) when ((uint)ex.HResult is 0x80070002 or 0x80070003)
        {
            // ERROR_FILE_NOT_FOUND / ERROR_PATH_NOT_FOUND: already gone. The runtime maps this
            // HRESULT to FileNotFoundException rather than COMException, so match on the code.
        }
    }

    private static dynamic RootFolder()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service")
                   ?? throw new InvalidOperationException("Task Scheduler (Schedule.Service) is not available.");
        dynamic service = Activator.CreateInstance(type)
                          ?? throw new InvalidOperationException("Could not create Schedule.Service.");
        service.Connect();
        return service.GetFolder("\\");
    }

    // Task Scheduler reports "never" as 1899-12-30 (the OLE zero date).
    // Task Scheduler reports "never" as a date: 1899-12-30 from the COM zero, and
    // 1999-11-30 for a task that has not run yet (seen live, 2026-12-15).
    private static DateTime? Date(DateTime d) => d.Year < 2000 ? null : d;
#pragma warning restore CA1416
}
