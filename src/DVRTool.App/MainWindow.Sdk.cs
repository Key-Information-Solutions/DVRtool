using System.IO;
using System.Net.Http;
using System.Windows;
using DVRTool.Core;
using DVRTool.Core.Updates;
using DVRTool.Vendors.HikvisionSdk;

namespace DVRTool.App;

/// <summary>
/// "Get SDK…": fetch Hikvision's Device Network SDK on a workstation that has no usable copy.
/// The button exists only when <see cref="SdkRuntime.IsInstalled"/> is false, and the
/// installer itself re-checks before downloading, so a PC with iVMS-4200 or HikCentral never
/// downloads anything. See docs/hikvision-sdk-install.md.
/// </summary>
public partial class MainWindow
{
    private bool _sdkInstalling;

    private void UpdateGetSdkButton(SavedDevice? device)
    {
        bool offer = device is { VendorKind: Vendor.Hikvision } &&
                     OperatingSystem.IsWindows() && Environment.Is64BitProcess &&
                     !SdkRuntime.IsInstalled;
        LiveGetSdkButton.Visibility = offer || _sdkInstalling ? Visibility.Visible : Visibility.Collapsed;
        LiveGetSdkButton.IsEnabled = !_sdkInstalling;
    }

    /// <summary>
    /// Door panels are reached through the SDK and nothing else, so without one no fob can be
    /// read or written from this computer. False when a folder was typed on the page: then the
    /// panel's own error says what is wrong with that folder.
    /// </summary>
    private bool SdkMissingForPanels =>
        OperatingSystem.IsWindows() && Environment.Is64BitProcess &&
        CurrentSdkDirectory is null && !SdkRuntime.IsInstalled;

    /// <summary>The same button on the Door codes &amp; fobs page, where the SDK is not optional.</summary>
    private void UpdateAccessGetSdkButton()
    {
        AccessGetSdkButton.Visibility = _sdkInstalling || (SdkMissingForPanels && _devices.Any(d => d.IsPanel))
            ? Visibility.Visible
            : Visibility.Collapsed;
        AccessGetSdkButton.IsEnabled = !_sdkInstalling;
    }

    private async void OnGetSdk(object sender, RoutedEventArgs e)
    {
        if (_sdkInstalling)
            return;

        // The cheap question first: something may have installed iVMS since this window opened.
        if (SdkLocator.Find() is { } existing)
        {
            SdkRuntime.Refresh();
            UpdateLiveTransportForDevice(DeviceList.SelectedItem as SavedDevice);
            UpdateAccessGetSdkButton();
            SetStatus($"Hikvision SDK found ({existing.Origin}) — nothing to download.");
            if (ReferenceEquals(sender, AccessGetSdkButton))
                await RunAccessWorkAsync(LoadRosterAsync);
            return;
        }

        var package = SdkPackage.Current;
        if (MessageBox.Show(this,
                "No usable Hikvision SDK was found on this PC (no iVMS-4200, HikCentral Lite or earlier download).\n\n" +
                $"Download Hikvision's Device Network SDK (Windows 64-bit) V{package.Version} from {package.Url.Host}?\n\n" +
                $"• About {package.Size / 1048576:N0} MB to download; about 50 MB is kept.\n" +
                $"• Installed for your Windows account only, in {SdkLocator.ManagedRoot} — no administrator prompt.\n" +
                "• Checked against the fingerprint built into this DVRTool before anything is unpacked.\n" +
                "• It is Hikvision's software, used under Hikvision's terms. `dvrtool sdk remove --yes` deletes it.",
                "DVRTool — get the Hikvision SDK", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.Yes) != MessageBoxResult.Yes)
        {
            SetStatus("SDK download canceled; nothing was downloaded.");
            return;
        }

        bool ready = false;
        _sdkInstalling = true;
        LiveGetSdkButton.Content = AccessGetSdkButton.Content = "Getting SDK…";
        UpdateGetSdkButton(DeviceList.SelectedItem as SavedDevice);
        UpdateAccessGetSdkButton();
        try
        {
            using var installer = new SdkInstaller(productVersion: ProductVersion.Display);
            var progress = new Progress<SdkInstallProgress>(p => SetStatus(p.Total > 0
                ? $"Downloading Hikvision SDK: {p.Done * 100 / p.Total}% ({p.Done / 1048576:N0} of {p.Total / 1048576:N0} MB)"
                : $"{p.Stage} Hikvision SDK…"));
            var result = await Task.Run(() => installer.InstallAsync(force: false, progress, CancellationToken.None));
            SdkRuntime.Refresh();
            SetStatus(result switch
            {
                SdkInstallResult.Installed i =>
                    $"Hikvision SDK {i.Location.Version ?? package.Version} installed and verified — the SDK route is now available.",
                SdkInstallResult.AlreadyPresent a => $"Hikvision SDK found ({a.Location.Origin}) — nothing to download.",
                _ => "Hikvision SDK ready.",
            });
            ready = true;
        }
        catch (Exception ex) when (ex is NvrException or SdkVerificationException or HttpRequestException
                                       or IOException or UnauthorizedAccessException)
        {
            SetStatus($"SDK download failed: {ex.Message}");
            MessageBox.Show(this, ex.Message, "DVRTool — SDK download failed", MessageBoxButton.OK,
                ex is SdkVerificationException ? MessageBoxImage.Warning : MessageBoxImage.Error);
        }
        finally
        {
            _sdkInstalling = false;
            LiveGetSdkButton.Content = AccessGetSdkButton.Content = "Get SDK…";
            if (!_closePending)
            {
                UpdateLiveTransportForDevice(DeviceList.SelectedItem as SavedDevice);
                UpdateAccessGetSdkButton();
            }
        }
        // Asked for from the door page: the panels can be read now, so read them.
        if (ready && !_closePending && ReferenceEquals(sender, AccessGetSdkButton))
            await RunAccessWorkAsync(LoadRosterAsync);
    }
}
