using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using DVRTool.Core.Updates;

namespace DVRTool.App;

/// <summary>
/// About: version, install folder, last check, release key — plus the manual check and the
/// per-machine "install updates automatically" switch.
/// </summary>
/// <remarks>
/// The switch is per machine (a SYSTEM scheduled task and HKLM values), so the GUI never
/// writes it itself: it runs <c>dvrtool update auto on|off</c> elevated, waits, and then shows
/// whatever <see cref="AutoUpdateState"/> actually says. The checkbox therefore never claims a
/// state the machine is not in — a declined UAC prompt leaves it as it was.
/// </remarks>
public partial class AboutWindow : Window
{
    private readonly UpdatePolicy _policy;
    private bool _busy;
    private bool _settingBox;

    /// <summary>True when the window closed through "Check for updates now".</summary>
    public bool CheckRequested { get; private set; }

    public AboutWindow(UpdatePolicy policy, DateTimeOffset? lastCheck)
    {
        InitializeComponent();
        _policy = policy;
        Headline.Text = $"DVRTool {ProductVersion.Display}";
        InstallText.Text = policy.IsInstalled
            ? policy.InstallDir ?? "?"
            : $"not an installed copy (running from {Environment.ProcessPath})";
        LastCheckText.Text = lastCheck is { } t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "never";
        KeyText.Text = UpdateSigning.KeyId;
        CheckButton.IsEnabled = policy.DisabledReason is null;
        ShowState(note: null);
    }

    private void ShowState(string? note)
    {
        // As the next background run will see it: an update that has since landed is not pending.
        var state = AutoUpdateState.Read().Housekeep(ProductVersion.Current, DateTimeOffset.UtcNow, out _);
        SetBox(state.Auto);
        if (_policy.DisabledReason is { } reason)
        {
            AutoBox.IsEnabled = false;
            UpdatesText.Text = reason;
            note ??= reason;
        }
        else
        {
            AutoBox.IsEnabled = !_busy;
            UpdatesText.Text = state.Auto
                ? "installed automatically in the background while DVRTool is closed"
                : "checked once a day; nothing installs without a click";
            if (state.Auto && AutoUpdateTask.Query() is null)
                note ??= "Automatic updates are on, but the scheduled task is missing. Turn the box off and on again.";
            else if (state.PendingVersion is { } pending)
                note ??= $"DVRTool {pending} is downloaded and verified; it installs the next time DVRTool is closed.";
            else if (state.FailedVersion is { } failed && state.FailCount >= AutoUpdateState.MaxFailures)
                note ??= $"DVRTool {failed} failed to install {state.FailCount} times and is no longer retried.";
        }
        AutoNote.Text = note ?? "";
        AutoNote.Visibility = string.IsNullOrEmpty(note) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Sets the box to what the machine says, without that reading as a request.</summary>
    private void SetBox(bool value)
    {
        _settingBox = true;
        try
        {
            AutoBox.IsChecked = value;
        }
        finally
        {
            _settingBox = false;
        }
    }

    // Checked/Unchecked rather than Click: a screen reader or voice control toggles the box
    // through UI Automation, which raises no Click — the box would change and nothing else.
    private async void OnAutoChanged(object sender, RoutedEventArgs e)
    {
        if (_settingBox)
            return;
        bool want = AutoBox.IsChecked == true;
        // Until the machine says otherwise, the box shows what it was.
        SetBox(!want);
        if (_busy || _policy.DisabledReason is not null || _policy.CliExe is not { Length: > 0 } cli)
            return;

        _busy = true;
        AutoBox.IsEnabled = false;
        AutoNote.Text = "Waiting for administrator approval…";
        AutoNote.Visibility = Visibility.Visible;
        string? note;
        try
        {
            var psi = new ProcessStartInfo(cli, $"update auto {(want ? "on" : "off")}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = System.IO.Path.GetDirectoryName(cli) ?? "",
            };
            using var process = Process.Start(psi);
            if (process is null)
            {
                note = "The change did not start.";
            }
            else
            {
                await process.WaitForExitAsync();
                note = process.ExitCode switch
                {
                    0 => null,
                    3 => "Refused: updates are disabled on this machine.",
                    var code => $"The change failed (dvrtool exited {code}).",
                };
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
        {
            note = "Not changed: administrator approval was declined.";
        }
        catch (Exception ex)
        {
            note = $"Not changed: {ex.Message}";
        }
        finally
        {
            _busy = false;
        }
        ShowState(note);
    }

    private void OnCheckNow(object sender, RoutedEventArgs e)
    {
        CheckRequested = true;
        Close();
    }
}
