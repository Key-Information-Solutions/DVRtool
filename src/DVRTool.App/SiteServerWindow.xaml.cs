using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using DVRTool.Core;
using DVRTool.Core.Site;
using DVRTool.Core.Updates;

namespace DVRTool.App;

/// <summary>
/// Where the access pages' names, door names and groups are kept: this computer, or the site
/// server — and the two ways to change that (paste a pairing code; make this computer the server).
/// </summary>
/// <remarks>
/// <para>
/// The window itself changes nothing a door panel holds and needs no administrator rights.
/// The two things that do — installing the Windows service, and minting a key for another
/// computer out of the server's admin-only data folder — are done by the ordinary
/// <c>dvrtool server …</c> verbs, started elevated so Windows asks the operator. The window
/// only reads back the pairing code those verbs write, and deletes the file.
/// </para>
/// <para>
/// A pairing is proven before it is saved (<see cref="SitePairing.ConnectAsync"/>), so a
/// mistyped or revoked code leaves this computer exactly as it was.
/// </para>
/// </remarks>
public partial class SiteServerWindow : Window
{
    private readonly string? _cli;
    private bool _busy;

    /// <summary>True when this computer was connected or disconnected while the window was open.</summary>
    public bool Changed { get; private set; }

    public SiteServerWindow()
    {
        InitializeComponent();
        _cli = FindCli();
        PairNameBox.TextChanged += (_, _) => UpdateButtons();
        CodeBox.TextChanged += (_, _) => UpdateButtons();
        ShowState();
    }

    /// <summary>
    /// The installed <c>dvrtool.exe</c>: the one the installer registered, else the one that sits
    /// beside this program in the installed layout. A copy run from a build folder has neither,
    /// and then the two "this computer is the server" actions are switched off with the reason.
    /// </summary>
    private static string? FindCli()
    {
        if (UpdatePolicy.Read().CliExe is { Length: > 0 } registered && File.Exists(registered))
            return registered;
        string sibling = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "cli", "dvrtool.exe"));
        return File.Exists(sibling) ? sibling : null;
    }

    // ----- what the window shows -----

    private void ShowState()
    {
        var connection = SiteConnectionStore.Load();
        var service = SiteService.Query();

        if (connection is not null)
        {
            string host = Uri.TryCreate(connection.Url, UriKind.Absolute, out var uri) ? uri.Host : connection.Url;
            string site = connection.SiteName is { Length: > 0 } name ? $" — {name}" : "";
            StatusLine.Text = $"This computer is connected to the site server at {host}{site}.";
            StatusDetail.Text = "Names, door names and groups on the access pages come from the server, " +
                                "and changes made here are saved to it.";
            DisconnectButton.Visibility = Visibility.Visible;
            ConnectBox.Header = "Connect to a different site server";
        }
        else
        {
            StatusLine.Text = "This computer is not connected to a site server.";
            StatusDetail.Text = "Names, door names and groups are kept on this computer only.";
            DisconnectButton.Visibility = Visibility.Collapsed;
            ConnectBox.Header = "Connect this computer to the site's server";
        }

        if (service.Installed)
        {
            HostText.Text = service.Running
                ? "This computer is the site server (the DVRTool Site Server service is running). " +
                  "Leave it switched on: the other computers read their names from it."
                : $"The DVRTool Site Server service is installed on this computer but is {service.StatusText}. " +
                  "Start it from Windows Services, or restart the computer.";
            HostInstallButton.Visibility = Visibility.Collapsed;
            HostPairPanel.Visibility = Visibility.Visible;
        }
        else
        {
            HostText.Text = _cli is null
                ? "Pick one computer at the site that is always on. This copy of DVRTool was not installed " +
                  "with its installer, so it cannot set the server up from here — install DVRTool, or run " +
                  "“dvrtool server install” from an administrator prompt."
                : "Pick one computer at the site that is always on — a front-desk or office PC is fine. " +
                  "It runs a small Windows service that keeps the names and groups; it never talks to the " +
                  "door panels and holds no passwords. Windows will ask for administrator approval.";
            HostInstallButton.Visibility = Visibility.Visible;
            HostPairPanel.Visibility = Visibility.Collapsed;
        }
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        ConnectButton.IsEnabled = !_busy && CodeBox.Text.Trim().Length > 0;
        DisconnectButton.IsEnabled = !_busy;
        HostInstallButton.IsEnabled = !_busy && _cli is not null;
        PairButton.IsEnabled = !_busy && _cli is not null && PairNameBox.Text.Trim().Length > 0;
    }

    private void Say(string? text)
    {
        Note.Text = text ?? "";
        Note.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task WorkAsync(Func<Task> work)
    {
        if (_busy)
            return;
        _busy = true;
        UpdateButtons();
        try
        {
            await work();
        }
        catch (Exception ex) when (ex is SiteStoreException or SiteDataException or IOException
                                       or UnauthorizedAccessException or InvalidOperationException)
        {
            Say(ex.Message);
        }
        finally
        {
            _busy = false;
            if (IsLoaded || IsVisible)
                ShowState();
        }
    }

    // ----- connect / disconnect -----

    private void OnPasteCode(object sender, RoutedEventArgs e)
    {
        if (Clipboard.ContainsText())
            CodeBox.Text = Clipboard.GetText().Trim();
    }

    private async void OnConnect(object sender, RoutedEventArgs e) =>
        await WorkAsync(() => ConnectAsync(CodeBox.Text));

    private async Task ConnectAsync(string code)
    {
        Say("Connecting…");
        var paired = await SitePairing.ConnectAsync(code);
        Changed = true;
        CodeBox.Clear();

        string said = $"Connected as “{paired.Info.KeyName}”" +
                      (paired.Info.CanWrite ? "." : " — look only: this computer cannot change names or groups.") +
                      $" The server holds {Count(paired.Server)}.";

        // Names typed on this computer before it joined: offer them to the server rather than
        // leave them stranded in a file nothing reads any more. An empty server just takes them.
        if (paired.HasLocalDataToOffer)
        {
            bool send = paired.Server.IsEmpty || MessageBox.Show(this,
                $"This computer already has {Count(paired.Local)} of its own.\n\n" +
                "Add them to the site server, so the other computers get them too?\n\n" +
                "Where the server already has a name for the same fob or door, the server's is kept.",
                "Site server", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes)
                == MessageBoxResult.Yes;
            if (send)
            {
                var after = await SitePairing.PushLocalAsync();
                said += $" This computer's names were added — it now holds {Count(after)}.";
            }
        }
        Say(said);
    }

    private static string Count(SiteData data) =>
        $"{Plural(data.People.Count, "person", "people")}, {Plural(data.Groups.Count, "group", "groups")} and " +
        $"{Plural(data.Doors.Count, "door name", "door names")}";

    private static string Plural(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

    private async void OnDisconnect(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this,
                "Stop using the site server on this computer?\n\n" +
                "This computer keeps a copy of the names and groups as they are now, but from then on " +
                "changes made here stay here, and changes made elsewhere do not arrive.\n\n" +
                "Nothing on the server or the door panels is changed.",
                "Site server", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            != MessageBoxResult.Yes)
            return;

        await WorkAsync(async () =>
        {
            bool kept = await SitePairing.DisconnectAsync();
            Changed = true;
            Say(kept
                ? "Disconnected. This computer kept a copy of the names and groups."
                : "Disconnected.");
        });
    }

    // ----- this computer as the server -----

    private async void OnHostInstall(object sender, RoutedEventArgs e)
    {
        if (_cli is null)
            return;
        string? siteName = Dialogs.AskText(this, "Site server",
            "This sets up the DVRTool Site Server service on this computer and connects this computer to it.\n\n" +
            "• It starts with Windows and uses network port " + SiteService.DefaultPort + " (a firewall rule is added).\n" +
            "• It keeps the names and groups under C:\\ProgramData\\DVRTool.\n" +
            "• It never connects to a door panel or recorder.\n\n" +
            "What is this site called? (Shown on the other computers; you can leave it blank.)",
            okText: "Set up", allowBlank: true);
        if (siteName is null)
            return;

        await WorkAsync(async () =>
        {
            Say("Waiting for administrator approval…");
            var args = new List<string> { "server", "install", "--pair", Environment.MachineName };
            if (siteName.Length > 0)
            {
                args.Add("--site-name");
                args.Add(siteName);
            }
            string? code = await RunElevatedForCodeAsync(args);
            if (code is null)
                return;
            await ConnectAsync(code);
        });
    }

    private async void OnCreateCode(object sender, RoutedEventArgs e)
    {
        if (_cli is null)
            return;
        string name = PairNameBox.Text.Trim();
        bool readOnly = PairReadOnlyBox.IsChecked == true;
        await WorkAsync(async () =>
        {
            Say("Waiting for administrator approval…");
            PairResultPanel.Visibility = Visibility.Collapsed;
            var args = new List<string> { "server", "pair", "--name", name };
            if (readOnly)
                args.Add("--read-only");
            string? code = await RunElevatedForCodeAsync(args);
            if (code is null)
                return;

            PairCodeBox.Text = code;
            PairResultText.Text = $"Pairing code for “{name}”{(readOnly ? " (look only)" : "")}. On that computer open " +
                                  "DVRTool → Home → Site server…, paste it and press Connect. " +
                                  "Treat it like a password: it lets that computer in.";
            PairResultPanel.Visibility = Visibility.Visible;
            PairNameBox.Clear();
            Say(null);
        });
    }

    private void OnCopyCode(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(PairCodeBox.Text);
            Say("Copied.");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Another program is holding the clipboard open; the box is selectable instead.
            PairCodeBox.Focus();
            PairCodeBox.SelectAll();
            Say("Press Ctrl+C to copy the code.");
        }
    }

    /// <summary>
    /// Runs <c>dvrtool &lt;args&gt; --out &lt;file&gt;</c> elevated and returns the pairing code it wrote.
    /// Null (with the reason on screen) when approval was declined or the verb failed.
    /// </summary>
    private async Task<string?> RunElevatedForCodeAsync(List<string> args)
    {
        string stem = Path.Combine(AppProfile.Local, "pairing-" + Guid.NewGuid().ToString("N"));
        string codeFile = stem + ".code", errorFile = stem + ".error";
        Directory.CreateDirectory(AppProfile.Local);
        try
        {
            var psi = new ProcessStartInfo(_cli!)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(_cli) ?? "",
            };
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);
            psi.ArgumentList.Add("--out");
            psi.ArgumentList.Add(codeFile);
            psi.ArgumentList.Add("--error-out");
            psi.ArgumentList.Add(errorFile);

            using var process = Process.Start(psi);
            if (process is null)
            {
                Say("It did not start.");
                return null;
            }
            await process.WaitForExitAsync();

            if (process.ExitCode == 0 && File.Exists(codeFile))
                return (await File.ReadAllTextAsync(codeFile)).Trim();

            string why = File.Exists(errorFile) ? (await File.ReadAllTextAsync(errorFile)).Trim() : "";
            Say(why.Length > 0
                ? $"It did not work: {why}"
                : $"It did not work (dvrtool exited {process.ExitCode}). Running “dvrtool {string.Join(' ', args.Take(2))}” " +
                  "from an administrator prompt shows why.");
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
        {
            Say("Not done: administrator approval was declined.");
            return null;
        }
        finally
        {
            // The code is a key. It has been read (or was never written); it does not stay on disk.
            foreach (string file in new[] { codeFile, errorFile })
            {
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
