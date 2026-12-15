using System.Diagnostics;
using System.Windows;
using DVRTool.Core.Updates;

namespace DVRTool.App;

public partial class App : Application
{
    /// <summary>
    /// Creates the main window — unless an automatic update is installing right now. The
    /// window is created here rather than through <c>StartupUri</c> so that this check runs
    /// before any of our DLLs beyond Core are loaded.
    /// </summary>
    /// <remarks>
    /// The SYSTEM task runs msiexec <c>/qn</c>; a GUI opened over it holds our files, and a
    /// silent install that meets files in use does not ask — it schedules them for replacement
    /// at the next reboot and leaves a half-updated install until then. So for the first ten
    /// minutes of an install that has not landed yet, the GUI says so in a console window and
    /// exits. Any doubt (unreadable registry, odd values) starts normally.
    /// </remarks>
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (AutoUpdateState.ShouldHoldGuiStartupNow())
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = System.IO.Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    Arguments = "/d /c \"title DVRTool & echo DVRTool is finishing an update. Open it again in a minute. & timeout /t 15\"",
                    UseShellExecute = false,
                })?.Dispose();
            }
            catch (Exception)
            {
                // Nothing to tell the user with; exiting is still right.
            }
            Shutdown();
            return;
        }
        new MainWindow().Show();
    }
}
