using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using DVRTool.Core;
using DVRTool.Core.Site;
using DVRTool.Vendors.HikvisionAccess;
using DVRTool.Vendors.HikvisionIvms;
using Microsoft.Win32;

namespace DVRTool.App;

/// <summary>
/// The Door codes &amp; fobs page: every fob the door panels hold, whose it is and what it opens.
/// </summary>
/// <remarks>
/// <para>
/// Revoking a fob is the one write this page makes to a panel, and it is gated the way the
/// CLI's <c>--force</c> gates it: the fleet is re-read first, a confirmation names every panel
/// and door the write would close and defaults to No, and each write is read back before it is
/// reported. Giving doors is the Door groups page's job (<c>MainWindow.DoorGroups.cs</c>) —
/// a grant needs a door set, a validity window and a right plan, and the group plan is the one
/// place that arithmetic lives (<c>docs/hikvision-access-control-findings.md</c>).
/// </para>
/// <para>
/// The panels store no identity at all — a credential there is a fob number, its doors and a
/// validity window — so every name on this page, of a person, a panel or a door, comes from
/// the site data (<c>MainWindow.Site.cs</c>): this computer's own file, or the site server
/// the workstations share. Names are typed here (Set name…) or imported one-way from iVMS;
/// nothing is written back toward iVMS. See <c>docs/site-server.md</c> and
/// <c>docs/ivms-integration-findings.md</c> §5.
/// </para>
/// </remarks>
public partial class MainWindow
{
    // Same stale-completion guard the Users tab uses: the Access tab talks to devices that
    // have nothing to do with the selected NVR, so it cannot ride on _selectionGen. Its own
    // CTS/task because the panel clients it opens are its own, and OnClosing waits for them.
    private int _accessGen;
    private CancellationTokenSource? _accessCts;
    private Task? _accessTask;

    /// <summary>
    /// One (panel, card) presence, flattened for the grid.
    /// </summary>
    /// <remarks>
    /// Flattened rather than a column per panel: the fleet is whatever the operator typed,
    /// so a per-panel column set would have to be rebuilt at runtime, and a fob's rights
    /// differ per panel anyway — one row per presence is what an offboarding check reads.
    /// </remarks>
    private sealed record AccessRow(
        string Card, string Name, string Panel, string Doors, string Valid, string ValidUntil,
        string Groups);

    /// <summary>
    /// The last roster read, exactly as the panels gave it. Names are added when it is drawn
    /// (<see cref="RenderRoster"/>), so renaming a person or a door redraws without a re-read.
    /// </summary>
    private AccessRoster? _accessRoster;

    /// <summary>
    /// One panel to read: its connection, and — when it came from the saved-device list —
    /// the record behind it, whose pinned serial the read is verified against and whose
    /// first successful read binds it.
    /// </summary>
    private sealed record PanelEntry(AccessPanelConnection Panel, SavedDevice? Record)
    {
        public string? ExpectedSerial =>
            Record is { ExpectedSerial.Length: > 0 } record ? record.ExpectedSerial : null;

        /// <summary>The record's name for headers and prose; the ad-hoc label otherwise.</summary>
        public string DisplayName =>
            Record?.Name is { Length: > 0 } name ? name : Panel.Label;
    }

    /// <summary>
    /// Everything needed to open the panel connections, snapshotted off the controls before
    /// any work starts.
    /// </summary>
    /// <remarks>
    /// The CLI's <c>AccessSettings</c> cannot be reused — it resolves an option dictionary and
    /// falls back to a console password prompt — so the GUI resolves the same inputs itself and
    /// constructs <see cref="AccessPanelConnection"/> directly.
    /// </remarks>
    private sealed record PanelConnectionSettings(
        IReadOnlyList<PanelEntry> Panels, string? SdkDirectory)
    {
        internal IAccessControlClient Connect(PanelEntry entry) =>
            new HikvisionAccessClient(entry.Panel, SdkDirectory);
    }

    /// <summary>The optional HCNetSDK folder box, as the connection settings want it.</summary>
    private string? CurrentSdkDirectory =>
        AccessSdkDirBox.Text.Trim() is { Length: > 0 } dir ? dir : null;

    private void InitializeAccessTab()
    {
        AccessPanelsPicker.ChoicesProvider = () => _devices.Where(d => d.IsPanel).ToList();
        AccessPanelsPicker.Prompt = "All door panels";
        AccessPanelsPicker.EmptyHint =
            "No door panels saved yet — press “Add a door panel…”.";

        // Prefilled from the same OCB_* variables the CLI reads, so an operator who already
        // has the fleet configured for `dvrtool access` does not retype it here.
        if (Environment.GetEnvironmentVariable("OCB_PANELS") is { Length: > 0 } panels)
            AccessPanelsBox.Text = panels;
        if (Environment.GetEnvironmentVariable("OCB_USER") is { Length: > 0 } user)
            AccessUserBox.Text = user;
        if (Environment.GetEnvironmentVariable("OCB_PASS") is { Length: > 0 } pass)
            AccessPassBox.Password = pass;
        if (Environment.GetEnvironmentVariable("OCB_SDK_PORT") is { Length: > 0 } port)
            AccessPortBox.Text = port;
        if (Environment.GetEnvironmentVariable("OCB_SDK_DIR") is { Length: > 0 } sdkDir)
            AccessSdkDirBox.Text = sdkDir;

        RefreshIdentityStatus();
    }

    // ----- roster -----

    private async void OnLoadRoster(object sender, RoutedEventArgs e) =>
        await RunAccessWorkAsync(LoadRosterAsync);

    private async Task LoadRosterAsync(CancellationToken ct)
    {
        int gen = ++_accessGen;
        if (!TryGetPanelSettings(out var settings))
            return;
        if (!_siteLoaded)
            await RefreshSiteAsync();

        SetStatus($"Reading {settings.Panels.Count} panel(s) …");
        try
        {
            var roster = await ReadRosterAsync(settings, ct);
            if (gen != _accessGen)
                return;

            BindPanelSerials(roster, settings.Panels);
            await RegisterRosterAsync(roster, settings.Panels);
            ShowRoster(roster);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (gen != _accessGen)
                return;
            SetStatus($"Panel read failed: {Shorten(ex.Message)}");
        }
    }

    /// <summary>
    /// Reads every panel, keeping per-panel failures instead of dropping them, and folds the
    /// results into a roster.
    /// </summary>
    /// <remarks>
    /// The whole loop runs on a worker thread: only the client's read methods do their own
    /// <see cref="Task.Run(Action)"/>, while <c>HikvisionAccessClient</c>'s constructor logs in
    /// synchronously and its Dispose logs out — both block, and both would freeze the UI here.
    /// </remarks>
    private static Task<AccessRoster> ReadRosterAsync(PanelConnectionSettings settings,
        CancellationToken ct) =>
        Task.Run(async () =>
        {
            var results = new List<AccessPanelResult>();
            foreach (var entry in settings.Panels)
            {
                var panel = entry.Panel;
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var client = settings.Connect(entry);
                    var info = await client.GetDeviceInfoAsync(ct);

                    // Which controller answered, not just that one did. Panels behind a shared
                    // address differ only by port, and the fleet's one account logs into any of
                    // them — so a roster built without this can describe another building
                    // under this panel's name. A saved panel is additionally held to the
                    // serial its record is bound to, exactly like a saved recorder.
                    var identity = DeviceIdentityGuard.Check(
                        DeviceIdentityGuard.AddressOf(panel), info,
                        entry.ExpectedSerial, entry.Record?.Name);
                    if (identity.Verdict == IdentityVerdict.Mismatch)
                    {
                        results.Add(AccessPanelResult.Failed(panel.Label, identity.Message));
                        continue;
                    }

                    results.Add(new AccessPanelResult
                    {
                        PanelHost = panel.Label,
                        Serial = info.SerialNumber,
                        Cards = await client.GetCardsAsync(ct),
                    });
                }
                catch (Exception ex) when (ex is NvrException or ArgumentException)
                {
                    // A panel that could not be read is carried as a failure, never dropped:
                    // omitting it would make every fob on it look revoked, which is the exact
                    // wrong answer for the question this tab exists to answer.
                    results.Add(AccessPanelResult.Failed(panel.Label, ex.Message));
                }
            }
            return AccessRoster.Build(results);
        }, ct);

    /// <summary>
    /// First sight of a saved panel through its record: bind the record to the serial the
    /// read just verified, exactly as a recorder record binds on its first connection. The
    /// dialog's Test button deliberately does not log in (DS-K lockout), so this is where
    /// a new panel record acquires its pin.
    /// </summary>
    private void BindPanelSerials(AccessRoster roster, IReadOnlyList<PanelEntry> entries)
    {
        bool bound = false;
        foreach (var entry in entries)
        {
            if (entry.Record is not { } record || record.ExpectedSerial.Length > 0)
                continue;
            var result = roster.Panels.FirstOrDefault(p => p.Ok &&
                string.Equals(p.PanelHost, entry.Panel.Label, StringComparison.OrdinalIgnoreCase));
            // A blank serial is unverifiable, never a pin.
            if (result?.Serial is { } serial && serial.Trim().Length > 0)
            {
                record.ExpectedSerial = serial.Trim();
                bound = true;
            }
        }
        if (bound)
            DeviceStore.Save(_devices);
    }

    /// <summary>
    /// Tells the site data which panels exist, as a read just saw them, so the Door groups
    /// page can list their doors without anybody typing a panel in. Only saved panels: a
    /// one-off address a technician typed is a look, not part of the site.
    /// </summary>
    /// <remarks>
    /// Quiet on purpose. The panels were read and the roster is good whether or not this
    /// lands; a site server that is away is already on the strip at the top of the page.
    /// </remarks>
    private async Task RegisterRosterAsync(AccessRoster roster, IReadOnlyList<PanelEntry> entries)
    {
        if (!SiteCanWrite)
            return;

        PanelEntry? EntryFor(string label) => entries.FirstOrDefault(e =>
            string.Equals(e.Panel.Label, label, StringComparison.OrdinalIgnoreCase));

        var saved = AccessRoster.Build(roster.Panels.Where(p => EntryFor(p.PanelHost)?.Record is not null));
        if (saved.Panels.Count == 0)
            return;
        try
        {
            var before = _site;
            _site = await SiteStore.UpdateAsync(site => site.WithRoster(saved,
                label => EntryFor(label)?.Record?.Name is { Length: > 0 } name ? name : null));
            if (!ReferenceEquals(before, _site))
            {
                RenderSiteStrips();
                RenderDoorGroups();
            }
        }
        catch (Exception ex) when (ex is SiteStoreException or SiteDataException)
        {
        }
    }

    /// <summary>
    /// Takes a fresh read as the roster on screen, and states plainly when it is partial.
    /// </summary>
    /// <remarks>
    /// "No access" is not a safe conclusion from a partial read — a fob can still be active on
    /// a panel that did not answer — so an unreadable panel gets a visible warning of its own
    /// rather than only a line in the status bar the operator may have scrolled past.
    /// </remarks>
    private void ShowRoster(AccessRoster roster)
    {
        _accessRoster = roster;
        RenderRoster();

        var failed = roster.FailedPanels.ToList();
        int ok = roster.Panels.Count - failed.Count;
        if (failed.Count == 0)
        {
            AccessWarning.Text = "";
            AccessWarning.Visibility = Visibility.Collapsed;
            SetStatus($"{roster.Entries.Count} fob(s) across {ok} door panel(s).");
            return;
        }

        AccessWarning.Text =
            "PARTIAL — " +
            string.Join("; ", failed.Select(p => $"{PanelTitle(p.PanelHost)}: {Shorten(p.Error ?? "unreadable")}")) +
            ". A fob could still be active on a panel that could not be read, so “no access” " +
            "is not a safe conclusion from this view.";
        AccessWarning.Visibility = Visibility.Visible;
        SetStatus($"PARTIAL — {roster.Entries.Count} fob(s) from {ok} of " +
                  $"{roster.Panels.Count} panel(s); see the warning above.");
    }

    /// <summary>
    /// Draws the roster with today's names on it: people, panels, doors and groups all come
    /// from the site data, so this runs again whenever that changes.
    /// </summary>
    private void RenderRoster()
    {
        if (_accessRoster is not { } raw)
        {
            AccessGrid.ItemsSource = null;
            AccessEmptyHint.Text = _devices.Any(d => d.IsPanel)
                ? "Press Load fobs to read the door panels."
                : "No door panels are saved on this computer yet.\nPress “Add a door panel…” to start.";
            AccessEmptyHint.Visibility = Visibility.Visible;
            return;
        }

        string? selectedFob = (AccessGrid.SelectedItem as AccessRow)?.Card;
        string needle = AccessFilterBox.Text.Trim();
        var roster = WithNames(raw);
        var rows = new List<AccessRow>();
        foreach (var entry in roster.Entries)
        {
            var person = _site.PersonForFob(entry.CardNo);
            string groups = person is null
                ? ""
                : string.Join(", ", person.GroupIds
                    .Select(id => _site.Group(id)?.Name)
                    .Where(name => name is not null)
                    .Order(StringComparer.CurrentCultureIgnoreCase));
            foreach (var presence in entry.Presence)
            {
                var panel = SitePanelFor(raw, presence.PanelHost);
                var row = new AccessRow(
                    entry.CardNo,
                    entry.Name ?? "",
                    panel?.DisplayName ?? presence.PanelHost,
                    DoorsText(panel, presence.Doors),
                    presence.Valid ? "yes" : "no — revoked",
                    presence.ValidUntil?.ToString("yyyy-MM-dd HH:mm") ?? "",
                    groups);
                if (needle.Length == 0 || RowMatches(row, needle))
                    rows.Add(row);
            }
        }
        AccessGrid.ItemsSource = rows;
        if (selectedFob is not null && rows.FirstOrDefault(r => r.Card == selectedFob) is { } again)
            AccessGrid.SelectedItem = again;

        AccessEmptyHint.Text = roster.Entries.Count == 0
            ? "The door panels that answered hold no fobs."
            : $"Nothing matches “{needle}”.";
        AccessEmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool RowMatches(AccessRow row, string needle) =>
        new[] { row.Card, row.Name, row.Panel, row.Doors, row.Groups }
            .Any(text => text.Contains(needle, StringComparison.CurrentCultureIgnoreCase));

    private void OnAccessFilterChanged(object sender, TextChangedEventArgs e) => RenderRoster();

    /// <summary>A roster with the site's names on its fobs.</summary>
    private AccessRoster WithNames(AccessRoster roster) =>
        TryLoadIdentityMap() is { } map ? roster.EnrichWith(map) : roster;

    /// <summary>The site's record of the panel a roster label came from, if it has one.</summary>
    private SitePanel? SitePanelFor(AccessRoster? roster, string panelHost)
    {
        string? serial = roster?.Panels.FirstOrDefault(p =>
            string.Equals(p.PanelHost, panelHost, StringComparison.OrdinalIgnoreCase))?.Serial;
        return _site.FindPanel(serial, panelHost);
    }

    /// <summary>A panel as people know it, with its address so it can still be found: “Lobby (192.0.2.221)”.</summary>
    private string PanelTitle(string panelHost) =>
        SitePanelFor(_accessRoster, panelHost) is { Name.Length: > 0 } panel
            ? $"{panel.Name} ({panelHost})"
            : panelHost;

    /// <summary>Door numbers as their names (“Front door, Door 3”).</summary>
    private string DoorsText(SitePanel? panel, IReadOnlyList<int> doors) =>
        doors.Count == 0
            ? "(none)"
            : string.Join(", ", doors.Order().Select(door =>
                panel is null ? $"Door {door}" : _site.DoorLabel(panel.Id, door)));

    // ----- names (kept by DVRTool, never by the panel) -----

    /// <summary>
    /// Says whose fob the selected one is. A site-data change only — nothing goes to a panel.
    /// </summary>
    private async void OnSetFobName(object sender, RoutedEventArgs e)
    {
        string fob = AccessRevokeCardBox.Text.Trim();
        if (fob.Length == 0)
        {
            SetStatus("Click a fob in the list first, or type its number in the Selected fob box.");
            return;
        }
        if (!_siteLoaded)
            await RefreshSiteAsync();
        if (!SiteCanWrite)
        {
            SetStatus(_siteProblem ?? "This computer can look at the site's names but not change them.");
            return;
        }

        var holder = _site.PersonForFob(fob);
        string? name = Dialogs.AskText(this, "Whose fob is this?",
            $"Name of the person who holds fob {fob}." +
            (holder is null ? "" : "\n\nClear the box to take the name off this fob.") +
            "\n\nIf somebody with this exact name is already listed, the fob is added to them — " +
            "that is how a person gets a second or a replacement fob.",
            holder?.Name ?? "", okText: "Save", allowBlank: holder is not null);
        if (name is null)
            return;

        if (name.Length == 0)
        {
            if (holder is { GroupIds.Count: > 0 } &&
                MessageBox.Show(this,
                    $"{holder.Name} is in {holder.GroupIds.Count} door group(s).\n\n" +
                    $"Taking the name off fob {fob} leaves them in their groups with no fob, and " +
                    "Door groups stops managing this fob. It does NOT turn the fob off — use Revoke… for that.\n\n" +
                    "Take the name off?",
                    "DVRTool", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                != MessageBoxResult.Yes)
                return;
            if (await ChangeSiteAsync(site => site.WithoutFob(fob)))
                SetStatus($"Fob {fob} has no name now.");
            return;
        }

        if (!await ChangeSiteAsync(site => site.WithFobName(fob, name, source: "manual")))
            return;
        var now = _site.PersonForFob(fob);
        SetStatus(now is { GroupIds.Count: > 0 } && holder is null
            ? $"Fob {fob} is now {now.Name}'s. They are in {now.GroupIds.Count} door group(s) — " +
              "press Apply to panels on the Door groups page to give this fob their doors."
            : $"Fob {fob} is now {now?.Name ?? name}'s.");
    }

    private void OnAddDoorPanel(object sender, RoutedEventArgs e) => AddDevice(asDoorPanel: true);

    // ----- revoke (the one write this tab makes) -----

    /// <summary>
    /// Keeps the fob box pointed at whatever row the operator is looking at, so "Revoke…" acts
    /// on the line they just clicked rather than on whatever was typed three minutes ago.
    /// </summary>
    private void OnAccessRowSelected(object sender, SelectionChangedEventArgs e)
    {
        if (AccessGrid.SelectedItem is AccessRow row)
            AccessRevokeCardBox.Text = row.Card;
    }

    private async void OnRevokeCard(object sender, RoutedEventArgs e) =>
        await RunAccessWorkAsync(RevokeCardAsync);

    /// <summary>
    /// Revokes one fob everywhere it is currently active: read the fleet, show the operator
    /// exactly which doors are about to close, write only on confirmation, verify every write
    /// by reading the card back, then re-read the fleet so the grid shows the result rather
    /// than the intention.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The fresh read is not a formality. The grid may be minutes old, somebody else may have
    /// re-granted the fob from iVMS since, and a confirmation dialog that names doors has to
    /// name the doors that exist now. It also means a panel that has gone unreachable is
    /// reported as unreachable at the moment of the write.
    /// </para>
    /// <para>
    /// The dialog is the GUI's <c>--force</c>: the CLI refuses a revoke without an explicit
    /// flag because the write closes a physical door, and the equivalent here is a confirmation
    /// that lists every panel and door it will take away and defaults to No.
    /// </para>
    /// </remarks>
    private async Task RevokeCardAsync(CancellationToken ct)
    {
        int gen = ++_accessGen;
        string card = AccessRevokeCardBox.Text.Trim();
        if (card.Length == 0)
        {
            SetStatus("Enter a fob number to revoke, or select a row in the roster.");
            return;
        }
        if (!TryGetPanelSettings(out var settings))
            return;

        CardRevokePlan plan;
        try
        {
            SetStatus($"Reading {settings.Panels.Count} panel(s) to see where fob {card} is active …");
            var roster = await ReadRosterAsync(settings, ct);
            if (gen != _accessGen)
                return;

            BindPanelSerials(roster, settings.Panels);
            ShowRoster(roster);
            plan = CardRevokePlan.For(WithNames(roster), card);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (gen != _accessGen)
                return;
            SetStatus($"Revoke aborted — the panels could not be read: {Shorten(ex.Message)}");
            return;
        }

        if (!plan.HasWork)
        {
            // Deliberately not "this fob has no access": a panel that did not answer could
            // still be letting it through, and that distinction is the whole point of the tab.
            string what = plan.NotFound
                ? $"Fob {plan.CardNo} is not on any panel that answered."
                : $"Fob {plan.CardNo} is already revoked on {Panels(plan.AlreadyRevoked)}.";
            SetStatus(plan.IsPartial
                ? $"{what} Nothing written — but {plan.Unreadable.Count} panel(s) could not be " +
                  "read, so it may still be active there."
                : $"{what} Nothing to write.");
            return;
        }

        if (_cleanupStarted)
            return;

        // Somebody in a door group: revoking only at the panels would be undone by the next
        // "Apply to panels", which would see a group member with no doors and hand them back.
        // So the fob comes off their name as part of the revoke.
        var grouped = _site.PersonForFob(plan.CardNo) is { GroupIds.Count: > 0 } member ? member : null;
        if (MessageBox.Show(this, DescribeRevoke(plan, grouped),
                "DVRTool — revoke fob", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            SetStatus($"Revoke canceled — fob {plan.CardNo} was not touched.");
            return;
        }

        try
        {
            SetStatus($"Revoking fob {plan.CardNo} on {plan.Revokes.Count} panel(s) …");
            var outcomes = await ApplyRevokeAsync(settings, plan, ct);
            // Asked of the store's fresh copy rather than of `grouped`: on a shared site the
            // holder may have been put in a group from another computer since this one last
            // read. A no-op (and no save) when nobody in a group holds the fob.
            if (SiteCanWrite)
                await ChangeSiteAsync(site => site.WithFobRevoked(plan.CardNo, out _));
            if (gen != _accessGen)
                return;

            // The grid still shows the pre-write read; replace it with what the panels hold now
            // rather than leaving a revoked fob displayed as valid.
            var after = await ReadRosterAsync(settings, ct);
            if (gen != _accessGen)
                return;
            ShowRoster(after);

            ReportRevoke(plan, outcomes);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (gen != _accessGen)
                return;
            SetStatus($"Revoke failed: {Shorten(ex.Message)}");
        }
    }

    /// <summary>What one panel did when it was told to revoke.</summary>
    private sealed record RevokeOutcome(string PanelHost, bool Ok, string Message);

    /// <summary>
    /// Performs the writes, one fresh connection per panel, each re-verified and each read back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The identity check is repeated on the write connection rather than trusted from the read
    /// pass: this is a second login, and between the two the address could be answering
    /// somewhere else entirely. A panel that fails it is recorded as a failure and the remaining
    /// panels are still written — each is its own verified address, and refusing them would
    /// leave a departing holder with live access because a *different* controller moved.
    /// </para>
    /// <para>
    /// A write the SDK acknowledged is not proof the door closed, so the card is read back and
    /// the outcome is what the panel now holds, not what we sent. Same worker-thread reason as
    /// the roster read: the client's constructor and Dispose both block.
    /// </para>
    /// </remarks>
    private static Task<IReadOnlyList<RevokeOutcome>> ApplyRevokeAsync(
        PanelConnectionSettings settings, CardRevokePlan plan, CancellationToken ct) =>
        Task.Run<IReadOnlyList<RevokeOutcome>>(async () =>
        {
            var outcomes = new List<RevokeOutcome>();
            foreach (var target in plan.Revokes)
            {
                ct.ThrowIfCancellationRequested();
                var entry = settings.Panels.FirstOrDefault(p =>
                    string.Equals(p.Panel.Label, target.PanelHost, StringComparison.OrdinalIgnoreCase));
                if (entry is null)
                {
                    outcomes.Add(new RevokeOutcome(target.PanelHost, false,
                        "the panel dropped out of the list between the read and the write"));
                    continue;
                }

                try
                {
                    using var client = settings.Connect(entry);
                    var info = await client.GetDeviceInfoAsync(ct);
                    DeviceIdentityGuard.Ensure(DeviceIdentityGuard.Check(
                        DeviceIdentityGuard.AddressOf(entry.Panel), info,
                        entry.ExpectedSerial, entry.Record?.Name));

                    await client.RevokeCardAsync(plan.CardNo, ct);

                    var after = await client.GetCardAsync(plan.CardNo, ct);
                    bool gone = after is null || !after.Valid;
                    outcomes.Add(new RevokeOutcome(target.PanelHost, gone,
                        gone
                            ? $"verified — fob {plan.CardNo} is {(after is null ? "gone" : "revoked")}"
                            : $"NOT VERIFIED — fob {plan.CardNo} still reads valid " +
                              $"(doors {after!.DoorSummary})"));
                }
                catch (Exception ex) when (ex is NvrException or ArgumentException
                                               or DeviceIdentityException)
                {
                    outcomes.Add(new RevokeOutcome(target.PanelHost, false, ex.Message));
                }
            }
            return outcomes;
        }, ct);

    /// <summary>The confirmation text: every door this closes, and everything it cannot promise.</summary>
    private string DescribeRevoke(CardRevokePlan plan, SitePerson? grouped)
    {
        string who = plan.Name is { Length: > 0 } name ? $"fob {plan.CardNo} ({name})" : $"fob {plan.CardNo}";
        var text =
            $"Revoke {who} on {plan.Revokes.Count} panel(s)?\n\n" +
            string.Join("\n", plan.Revokes.Select(r =>
                $"  {PanelTitle(r.PanelHost)} — {DoorsText(SitePanelFor(_accessRoster, r.PanelHost), r.Doors)}")) +
            "\n\nThis removes physical door access. Each write is read back and reported.";

        if (grouped is not null)
        {
            text += SiteCanWrite
                ? $"\n\n{grouped.Name} is in {grouped.GroupIds.Count} door group(s). The fob is also taken off " +
                  "their name, so Door groups does not hand it back; they keep their place in the groups " +
                  "for a replacement fob."
                : $"\n\nCAUTION — {grouped.Name} is in {grouped.GroupIds.Count} door group(s), and the site's " +
                  "names cannot be changed from this computer right now. The fob stays on their name, so " +
                  "“Apply to panels” on the Door groups page would give its doors back. Take them out " +
                  "of their groups as soon as that is possible.";
        }

        if (plan.AlreadyRevoked.Count > 0)
            text += $"\n\nAlready revoked on {Panels(plan.AlreadyRevoked)} — left alone.";
        if (plan.IsPartial)
        {
            text +=
                "\n\nPARTIAL — " +
                string.Join("; ", plan.Unreadable.Select(p =>
                    $"{PanelTitle(p.PanelHost)}: {Shorten(p.Error ?? "unreadable")}")) +
                ". Those panels are not part of this write, and the fob may stay active on them.";
        }
        return text;
    }

    /// <summary>Reports what the panels actually did — failures first, and never as a footnote.</summary>
    private void ReportRevoke(CardRevokePlan plan, IReadOnlyList<RevokeOutcome> outcomes)
    {
        var failed = outcomes.Where(o => !o.Ok).ToList();
        int ok = outcomes.Count - failed.Count;

        if (failed.Count == 0 && !plan.IsPartial)
        {
            AccessWarning.Text = "";
            AccessWarning.Visibility = Visibility.Collapsed;
            SetStatus($"Revoked fob {plan.CardNo} on {ok} panel(s); every write verified.");
            return;
        }

        var parts = new List<string>();
        if (failed.Count > 0)
        {
            parts.Add($"fob {plan.CardNo} was NOT revoked on " +
                      string.Join("; ", failed.Select(f => $"{f.PanelHost}: {Shorten(f.Message)}")));
        }
        if (plan.IsPartial)
        {
            parts.Add($"{plan.Unreadable.Count} panel(s) could not be read (" +
                      string.Join(", ", plan.Unreadable.Select(p => p.PanelHost)) +
                      "), so this fob may still be active there");
        }

        AccessWarning.Text =
            $"REVOKE INCOMPLETE — {string.Join(". ", parts)}. " +
            $"{ok} panel(s) were revoked and verified. Access has not been removed everywhere.";
        AccessWarning.Visibility = Visibility.Visible;
        SetStatus($"Revoke incomplete — {ok} of {plan.Revokes.Count} panel(s) written; " +
                  "see the warning above.");
    }

    private static string Panels(IReadOnlyList<string> hosts) => string.Join(", ", hosts);

    // ----- cardholder names (one-way iVMS → DVRTool) -----

    private async void OnImportIdentityCsv(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Import an iVMS Person export",
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            var imported = IvmsCsvImporter.Import(dialog.FileName);
            if (await ChangeSiteAsync(site => site.WithIdentities(imported)))
                SetStatus($"Imported {imported.Count} name(s) from {Path.GetFileName(dialog.FileName)}; " +
                          $"{NamedPeople} people now have a name.");
        }
        catch (Exception ex)
        {
            SetStatus($"CSV import failed: {Shorten(ex.Message)}");
        }
    }

    private async void OnImportFromIvms(object sender, RoutedEventArgs e) =>
        await RunAccessWorkAsync(ImportFromIvmsAsync);

    /// <summary>
    /// Reads the live iVMS person roster and binds names to fobs by unique expiry.
    /// </summary>
    /// <remarks>
    /// The panels are read as part of this: expiry correlation joins iVMS's per-person expiry
    /// against the panel card's validity window, so it needs both sides at once. Deliberately
    /// partial — the supported CSV export is the complete path — and the operator is told so
    /// every time rather than left to infer it from the counts.
    /// </remarks>
    private async Task ImportFromIvmsAsync(CancellationToken ct)
    {
        int gen = ++_accessGen;
        if (!TryGetPanelSettings(out var settings))
            return;

        IvmsInstall install;
        byte[] key;
        try
        {
            install = ResolveIvmsInstall();
            // A blank box resolves the same way the CLI does: IVMS_DB_KEY, then the key
            // cached for this install. The typed value goes straight to the key store and is
            // never echoed to the status bar, a tooltip, or an exception message.
            string typed = IvmsKeyBox.Password;
            key = IvmsKeyStore.Resolve(typed.Length > 0 ? typed : null, install.Id);
        }
        catch (Exception ex)
        {
            SetStatus($"iVMS import failed: {Shorten(ex.Message)}");
            return;
        }

        try
        {
            SetStatus($"Reading the {install.Product} person roster …");
            var persons = await Task.Run(
                () => IvmsPersonReader.ReadPersons(install.PersonDbPath, key), ct);
            if (gen != _accessGen)
                return;

            SetStatus($"Read {persons.Count} person(s) from {install.Product}; " +
                      $"reading {settings.Panels.Count} panel(s) to correlate …");
            var roster = await ReadRosterAsync(settings, ct);
            if (gen != _accessGen)
                return;

            BindPanelSerials(roster, settings.Panels);
            var result = IvmsExpiryCorrelator.Correlate(persons, roster);
            bool saved = await ChangeSiteAsync(site => site.WithIdentities(result.Map));
            ShowRoster(roster);
            if (!saved)
                return;

            // Modal only while the window is staying open: OnClosing awaits this task, and a
            // dialog raised from inside it would hold the close until somebody clicked OK.
            if (_cleanupStarted)
                return;
            MessageBox.Show(this,
                $"Correlated by unique expiry: {result.Matched} matched, " +
                $"{result.AmbiguousExpiries} ambiguous, {result.UnmatchedPersons} unmatched.\n\n" +
                string.Join("\n", result.Notes) +
                $"\n\n{NamedPeople} people now have a name.\n\n" +
                "This path is PARTIAL: a name is bound only where the expiry is unique on " +
                "both sides, so fobs sharing a timestamp stay unnamed. For complete " +
                "coverage, export the Person list from iVMS and use “Import CSV…”.",
                "Imported from iVMS — partial", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (gen != _accessGen)
                return;
            SetStatus($"iVMS import failed: {Shorten(ex.Message)}");
        }
        finally
        {
            // Raw cardholder-database key material: drop it as soon as the read is done rather
            // than leaving it in a live buffer for the rest of the session.
            Array.Clear(key);
        }
    }

    private void OnBrowseIvmsDb(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select the iVMS person database (PersonalManagement)",
            // iVMS's stores are extensionless, so there is no useful pattern to filter on.
            Filter = "All files (*.*)|*.*",
        };
        if (dialog.ShowDialog(this) == true)
            IvmsDbBox.Text = dialog.FileName;
    }

    private void OnCacheIvmsKey(object sender, RoutedEventArgs e)
    {
        string typed = IvmsKeyBox.Password;
        if (typed.Length == 0)
        {
            SetStatus("Enter the iVMS database key to cache it.");
            return;
        }

        try
        {
            var install = ResolveIvmsInstall();
            // Validate at the point of entry so a mistyped key fails here, plainly, instead of
            // as an opaque SQLCipher rejection on the next import.
            byte[] raw = IvmsKeyStore.Decode(typed);
            Array.Clear(raw);
            IvmsKeyStore.Store(install.Id, typed);
            SetStatus($"Cached the iVMS database key for {install.Product} " +
                      $"(install '{install.Id}').");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not cache the iVMS database key: {Shorten(ex.Message)}");
        }
        RefreshIdentityStatus();
    }

    private async void OnClearIdentityMap(object sender, RoutedEventArgs e)
    {
        if (!_siteLoaded)
            await RefreshSiteAsync();
        if (_siteStore is { IsShared: true })
        {
            MessageBox.Show(this,
                "The names are shared from the site server, so they cannot all be cleared from one computer.\n\n" +
                "To take one name off, select its fob and use Set name… with the box empty.",
                "DVRTool", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int grouped = _site.People.Count(p => p.GroupIds.Count > 0);
        if (MessageBox.Show(this,
                "Forget every name DVRTool holds on this computer?\n\n" +
                "The list goes back to fob numbers only until names are typed or imported again. " +
                "Nothing on a door panel changes." +
                (grouped > 0 ? $"\n\n{grouped} people who are in a door group are kept." : ""),
                "DVRTool", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            != MessageBoxResult.Yes)
            return;

        try
        {
            int kept = await SiteNames.ClearAsync();
            await RefreshSiteAsync();
            SetStatus(kept > 0
                ? $"Names cleared; {kept} people in door groups were kept."
                : "Names cleared.");
        }
        catch (Exception ex) when (ex is SiteStoreException or SiteDataException or IOException
                                       or UnauthorizedAccessException)
        {
            SetStatus($"Could not clear the names: {Shorten(ex.Message)}");
        }
    }

    /// <summary>People who have a fob with a name on it.</summary>
    private int NamedPeople => _site.People.Count(p => p.Fobs.Count > 0);

    /// <summary>Says how many names there are and where they are kept.</summary>
    private void RefreshIdentityStatus()
    {
        if (!_siteLoaded)
        {
            IdentityStatus.Text = "";
            return;
        }
        string where = _siteStore is RemoteSiteStore ? "on the site server" : "on this computer";
        IdentityStatus.Text = NamedPeople == 0
            ? $"No names yet. Names you type or import are kept {where}."
            : $"{NamedPeople} people have a name, kept {where}.";
    }

    /// <summary>
    /// The site's fob → name map, or null when nobody is named yet.
    /// </summary>
    /// <remarks>
    /// The same shape the roster, the revoke plan and the Users tab's cardholder matrix have
    /// always taken; it is now a view of the site data rather than a file of its own.
    /// </remarks>
    private IdentityMap? TryLoadIdentityMap() =>
        NamedPeople == 0 ? null : _site.ToIdentityMap();

    /// <summary>
    /// Resolves which iVMS install to act on: the path in the database box (a person DB file or
    /// a UserData root), otherwise the single auto-discovered install.
    /// </summary>
    private IvmsInstall ResolveIvmsInstall()
    {
        string path = IvmsDbBox.Text.Trim();
        if (path.Length > 0)
        {
            if (Directory.Exists(path))
                return IvmsInstall.FromUserData(path);
            // A file path points at the DB itself; the UserData root is two levels up
            // (…\UserData\PersonalManagement.S\PersonalManagement).
            string? personalMgmtDir = Path.GetDirectoryName(path);
            string? userData = personalMgmtDir is null ? null : Path.GetDirectoryName(personalMgmtDir);
            if (userData is { Length: > 0 })
                return IvmsInstall.FromUserData(userData) with { PersonDbPath = path };
            throw new NvrException($"could not derive an iVMS install from '{path}'.");
        }

        var installs = IvmsInstall.Discover().ToList();
        if (installs.Count == 0)
            throw new NvrException(
                "no iVMS/NVMS install found on this machine — point the iVMS database box at " +
                "the person database or its UserData root.");
        if (installs.Count > 1)
            throw new NvrException(
                $"multiple iVMS installs found ({string.Join(", ", installs.Select(i => i.Product))}) " +
                "— name one in the iVMS database box.");
        return installs[0];
    }

    // ----- shared plumbing -----

    /// <summary>
    /// Runs one piece of Access-tab work, superseding whatever was running before it.
    /// </summary>
    /// <remarks>
    /// Mirrors the Users tab: the task is tracked so shutdown can wait for the panel clients it
    /// holds to be released, and so no continuation of it ever runs against a closed window.
    /// </remarks>
    private async Task RunAccessWorkAsync(Func<CancellationToken, Task> work)
    {
        if (_cleanupStarted)
            return; // window is closing; don't open clients OnClosing will not see

        _accessCts?.Cancel();
        _accessCts?.Dispose();
        _accessCts = new CancellationTokenSource();
        var task = work(_accessCts.Token);
        _accessTask = task;
        try { await task; }
        catch { /* already reported by the work itself */ }
        finally
        {
            if (ReferenceEquals(task, _accessTask))
                _accessTask = null;
        }
    }

    private bool TryGetPanelSettings([NotNullWhen(true)] out PanelConnectionSettings? settings)
    {
        settings = null;

        // Saved panels first, each with its own stored credentials and port; the address
        // box then adds one-off extras on the shared credential boxes.
        var typed = AccessPanelsBox.Text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        // Nothing ticked means "all of them": the ordinary site has two or three panels and
        // wants every one read, and a fob's doors on one panel say nothing about the others.
        IReadOnlyList<SavedDevice> picked = AccessPanelsPicker.Selected;
        if (picked.Count == 0 && typed.Count == 0)
            picked = _devices.Where(d => d.IsPanel).ToList();
        var panels = picked
            .Select(record => new PanelEntry(record.ToPanelConnection(), record))
            .ToList();
        if (panels.Count == 0 && typed.Count == 0)
        {
            SetStatus("No door panels are saved yet — press “Add a door panel…” first.");
            return false;
        }

        if (typed.Count > 0)
        {
            string user = AccessUserBox.Text.Trim();
            if (user.Length == 0)
            {
                SetStatus("Enter the panel username (it applies to the typed addresses).");
                return false;
            }

            // Never attempt a login without one: these panels lock out the calling source IP
            // after a handful of failures, and iVMS-4200 usually shares that IP.
            if (AccessPassBox.Password.Length == 0)
            {
                SetStatus("Enter the panel password (it applies to the typed addresses).");
                return false;
            }

            string portText = AccessPortBox.Text.Trim();
            if (!int.TryParse(portText, out int port) || port is < 1 or > 65535)
            {
                SetStatus($"Invalid SDK port '{portText}'.");
                return false;
            }

            // Each entry may carry its own port ("10.0.0.5:8001"), because a site can forward
            // several controllers through one address — and then the port is the only thing
            // telling them apart, since one account opens all of them.
            foreach (string entry in typed)
            {
                if (!DeviceAddress.TryParse(entry, port, out string? host, out int entryPort,
                        out string? addressError))
                {
                    SetStatus($"Panel list: {addressError}.");
                    return false;
                }
                panels.Add(new PanelEntry(new AccessPanelConnection
                {
                    Host = host,
                    SdkPort = entryPort,
                    Username = user,
                    Password = AccessPassBox.Password,
                }, Record: null));
            }
        }

        // Across both sources: a saved panel retyped in the box is the same double-read.
        if (panels
                .GroupBy(p => DeviceIdentityGuard.AddressOf(p.Panel), StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(g => g.Count() > 1) is { } duplicate)
        {
            SetStatus($"Panel {duplicate.Key} is listed twice — it would be read twice and " +
                "every fob on it counted twice. Give each controller its own port (ip:port), " +
                "and don't retype a panel that is already picked from the saved list.");
            return false;
        }

        settings = new PanelConnectionSettings(panels, CurrentSdkDirectory);
        return true;
    }

    /// <summary>
    /// Every saved door panel — what the Door groups page reads, since a group's doors can be
    /// on any of them and a plan made from some of the panels would be a plan for half a site.
    /// </summary>
    private bool TryGetAllPanelSettings([NotNullWhen(true)] out PanelConnectionSettings? settings)
    {
        var panels = _devices.Where(d => d.IsPanel)
            .Select(record => new PanelEntry(record.ToPanelConnection(), record))
            .ToList();
        if (panels.Count == 0)
        {
            settings = null;
            SetStatus("No door panels are saved yet — add one on the Door codes & fobs page first.");
            return false;
        }
        settings = new PanelConnectionSettings(panels, CurrentSdkDirectory);
        return true;
    }
}
