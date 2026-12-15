using System.Windows;
using System.Windows.Controls;

namespace DVRTool.App;

/// <summary>
/// The Home page: what the program does, as things to click.
/// </summary>
/// <remarks>
/// <para>
/// It is the first tab, so it is what opens. Every tile does one of two things — select a tab,
/// or open a dialog that is also reachable from somewhere else — so nothing lives only here,
/// and somebody who knows the program can ignore the page and use the tabs.
/// </para>
/// <para>
/// It never touches a device. Selecting a recorder on the left still connects to it exactly as
/// before; this page only decides which tab is in front.
/// </para>
/// </remarks>
public partial class MainWindow
{
    private void GoTo(TabItem tab) => MainTabs.SelectedItem = tab;

    private void OnHomeLive(object sender, RoutedEventArgs e) => GoTo(LiveTab);

    private void OnHomePlayback(object sender, RoutedEventArgs e) => GoTo(PlaybackTab);

    private void OnHomeCameraUsers(object sender, RoutedEventArgs e)
    {
        // The tab has two modes; "Camera users" means the recorders' own login accounts.
        UsersModeCombo.SelectedIndex = 0;
        GoTo(UsersTab);
    }

    private void OnHomeFobs(object sender, RoutedEventArgs e) => GoTo(AccessTab);

    private void OnHomeDoorGroups(object sender, RoutedEventArgs e) => GoTo(DoorGroupsTab);

    private void OnHomeStorage(object sender, RoutedEventArgs e) => GoTo(StorageTab);

    private void OnHomeCameraSettings(object sender, RoutedEventArgs e) => GoTo(CameraTab);

    private void OnHomeRecorderSettings(object sender, RoutedEventArgs e) => GoTo(ConfigTab);

    private void OnHomeIpFilter(object sender, RoutedEventArgs e) => GoTo(IpFilterTab);

    /// <summary>
    /// A device was added, edited or removed: the "start here" note, and the door pages'
    /// pickers and panel list, all follow the saved-device list.
    /// </summary>
    private void OnDevicesChanged()
    {
        RenderHome();
        AccessPanelsPicker.Refresh();
        if (_accessRoster is null)
            RenderRoster(); // its empty-state text depends on whether a panel is saved
        if (ReferenceEquals(MainTabs.SelectedItem, DoorGroupsTab))
            _ = EnsureSitePanelsAsync();
    }

    /// <summary>Shows the "start here" note while nothing has been set up on this computer.</summary>
    private void RenderHome()
    {
        bool empty = _devices.Count == 0;
        HomeStartHere.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        HomeHint.Text = empty
            ? "DVRTool watches and manages camera recorders and door access panels."
            : "Pick a task. Your recorders and door panels are listed on the left; the tabs along " +
              "the top go to the same places as these buttons.";
    }
}
