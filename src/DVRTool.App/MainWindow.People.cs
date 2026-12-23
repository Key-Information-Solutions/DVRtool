using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DVRTool.Core;
using DVRTool.Core.Site;

namespace DVRTool.App;

/// <summary>
/// The person half of the Door codes &amp; fobs page: Add person…, double-click to open, and the
/// save behind the Person window (<see cref="PersonWindow"/>).
/// </summary>
/// <remarks>
/// <para>
/// A save is the Door groups page's Apply narrowed to one person
/// (<see cref="DoorGroupPlan.ForPerson"/>): the panels are read afresh, a question that defaults
/// to No lists every door that opens or closes, and only then is the site data saved and each
/// card written, re-identified on its own connection, checked against
/// <see cref="DoorChange.MovedSince"/> and read back. Nobody else's card is part of it.
/// </para>
/// <para>
/// A save that cannot change a door — a name, or somebody in no group with nothing to turn off
/// — goes straight to the site data without reading a panel.
/// </para>
/// </remarks>
public partial class MainWindow
{
    private async void OnAddPerson(object sender, RoutedEventArgs e) => await OpenPersonAsync(null);

    private async void OnOpenPerson(object sender, RoutedEventArgs e)
    {
        if (AccessGrid.SelectedItems.Count == 1 && AccessGrid.SelectedItem is PersonRow row)
            await OpenPersonAsync(row);
    }

    private async void OnAccessRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Only a double-click on a line; one on the header or the scroll bar opens nothing.
        if (ItemsControl.ContainerFromElement(AccessGrid, e.OriginalSource as DependencyObject) is not DataGridRow
            { Item: PersonRow row })
            return;
        e.Handled = true;
        await OpenPersonAsync(row);
    }

    /// <summary>Opens the Person window on a line of the list, or empty for Add person….</summary>
    private async Task OpenPersonAsync(PersonRow? row)
    {
        if (!_siteLoaded || _siteProblem is not null)
            await RefreshSiteAsync();

        var person = row?.PersonId is { } id ? _site.Person(id) : null;
        if (row?.PersonId is not null && person is null)
        {
            SetStatus("That person is no longer in the site data — the list has been redrawn.");
            RenderRoster();
            return;
        }
        string? startFob = row is { PersonId: null, Fobs.Count: > 0 } ? row.Fobs[0] : null;

        var window = new PersonWindow(_site, person, startFob, FobStatus, SavePersonAsync,
            RemovePersonFromWindowAsync, SiteCanWrite, _siteProblem) { Owner = this };
        window.ShowDialog();
    }

    /// <summary>What the last panel read says about one fob, for the Person window's list.</summary>
    private string FobStatus(string fob)
    {
        if (_accessRoster is not { } roster)
            return _rosterLoading
                ? "Loading doors…"
                : "Press Load fobs on the page to see what this opens.";
        if (roster.FindCard(fob) is not { } entry)
            return roster.IsPartial
                ? "Not on any panel that answered."
                : "Not on any door panel yet.";

        var now = DateTime.Now;
        var parts = entry.Presence
            .Select(p =>
            {
                string panel = SitePanelFor(roster, p.PanelHost)?.DisplayName ?? p.PanelHost;
                if (!p.Valid)
                    return $"{panel}: turned off";
                if (p.ValidUntil is { } end && end <= now)
                    return $"{panel}: ended {end:yyyy-MM-dd}";
                return $"{panel}: {DoorsText(SitePanelFor(roster, p.PanelHost), p.Doors)}";
            })
            .Order(StringComparer.CurrentCultureIgnoreCase);
        var until = entry.Presence.Where(p => p.Valid).Select(p => p.ValidUntil).OfType<DateTime>()
            .Where(d => d > now).DefaultIfEmpty().Min();
        return string.Join(" · ", parts) + (until != default ? $" — until {until:yyyy-MM-dd}" : "");
    }

    /// <summary>The Person window's Save. True when the edit was saved and the window may close.</summary>
    private async Task<bool> SavePersonAsync(Window owner, PersonEdit edit)
    {
        bool saved = false;
        await RunAccessWorkAsync(async ct => saved = await SavePersonCoreAsync(owner, edit, ct));
        return saved;
    }

    private async Task<bool> SavePersonCoreAsync(Window owner, PersonEdit edit, CancellationToken ct)
    {
        int gen = ++_accessGen;
        if (!_siteLoaded || _siteProblem is not null)
            await RefreshSiteAsync();
        if (!SiteCanWrite)
        {
            Tell(owner, _siteProblem ?? "This computer can look at the site's names but not change them.");
            return false;
        }

        if (ResolveNamesake(owner, edit) is not { } resolved)
            return false;
        edit = resolved;

        // The rules of the data first, before anybody waits for a panel.
        try
        {
            _ = edit.ApplyTo(_site);
        }
        catch (SiteDataException ex)
        {
            Tell(owner, ex.Message);
            return false;
        }

        bool managed = edit.GroupIds.Count > 0;
        if (!managed && edit.FobsToTurnOff.Count == 0)
        {
            // Nothing this save does can open or close a door.
            if (!await ChangeSiteAsync(edit.ApplyTo))
                return false;
            InvalidateGroupPlan();
            SetStatus($"Saved {edit.Name}. They are in no door group, so their doors were not changed.");
            return true;
        }

        if (!TryGetAllPanelSettings(out var settings))
        {
            if (MessageBox.Show(owner,
                    "No door panels are saved on this computer, so their doors cannot be checked or changed from here.\n\n" +
                    "Save the name, fobs and groups anyway? The doors catch up the next time somebody presses " +
                    "Apply to panels on the Door groups page." +
                    (edit.FobsToTurnOff.Count > 0
                        ? $"\n\nCAUTION — {string.Join(", ", edit.FobsToTurnOff)} will NOT be turned off."
                        : ""),
                    "DVRTool", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return false;
            bool ok = await ChangeSiteAsync(edit.ApplyTo);
            if (ok)
            {
                InvalidateGroupPlan();
                SetStatus($"Saved {edit.Name}. No door panels are saved on this computer, so their doors were not checked or changed.");
            }
            return ok;
        }

        DoorGroupPlan plan;
        try
        {
            SetStatus($"Reading {Plural(settings.Panels.Count, "door panel", "door panels")} for {edit.Name} …");
            var roster = await ReadRosterAsync(settings, ct);
            if (gen != _accessGen)
                return false;
            BindPanelSerials(roster, settings.Panels);
            await RegisterRosterAsync(roster, settings.Panels);
            ShowRoster(roster);
            if (RefusedForNoPanel(owner, roster, $"{edit.Name} was not saved"))
                return false;
            // Against the copy the read may just have added panels to.
            plan = DoorGroupPlan.ForPerson(edit.ApplyTo(_site), edit.PersonId, edit.FobsToTurnOff, roster, DateTime.Now,
                edit.Replaces);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (SiteDataException ex)
        {
            Tell(owner, ex.Message);
            return false;
        }
        catch (Exception ex)
        {
            Tell(owner, $"The door panels could not be read, so nothing was saved: {Shorten(ex.Message)}");
            return false;
        }

        if (plan.HasWork)
        {
            if (_cleanupStarted)
                return false;
            if (MessageBox.Show(owner, DescribePersonSave(edit, plan), "DVRTool — save and change doors",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                SetStatus($"{edit.Name} was not saved and no door panel was touched.");
                return false;
            }
        }
        else if (plan.IsPartial)
        {
            // Nothing to write on the panels that answered says nothing about the ones that did
            // not, and those may be the very doors this save is about. Never a quiet save.
            if (_cleanupStarted)
                return false;
            string missed = string.Join(", ", plan.UnreadablePanels.Concat(plan.PanelsNotRead));
            if (MessageBox.Show(owner,
                    $"{missed} could not be read from this computer, so {edit.Name}'s doors there cannot be checked or changed. " +
                    "The panels that answered need no change.\n\n" +
                    $"Save {edit.Name} anyway? Nothing is written to a door panel, and their doors on {missed} stay as they " +
                    "are until somebody presses Apply to panels on the Door groups page." +
                    (edit.FobsToTurnOff.Count > 0
                        ? $"\n\nCAUTION — {string.Join(", ", edit.FobsToTurnOff)} may keep working there."
                        : ""),
                    "DVRTool — not every door panel answered", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                SetStatus($"{edit.Name} was not saved and no door panel was touched.");
                return false;
            }
        }

        if (!await ChangeSiteAsync(edit.ApplyTo))
            return false;
        InvalidateGroupPlan();

        if (!plan.HasWork)
        {
            SetStatus(plan.IsPartial
                ? $"Saved {edit.Name}. The panels that answered already match; " +
                  $"{string.Join(", ", plan.UnreadablePanels.Concat(plan.PanelsNotRead))} could not be checked."
                : $"Saved {edit.Name}. Their doors already match — nothing was written to a panel.");
            return true;
        }

        try
        {
            SetStatus($"Writing {Plural(plan.Changes.Count, "change", "changes")} for {edit.Name} …");
            var outcomes = await ApplyGroupPlanAsync(settings, plan, ct);
            var after = await ReadRosterAsync(settings, ct);
            if (gen == _accessGen)
                ShowRoster(after);
            ReportPersonSave(edit, plan, outcomes);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Tell(this, $"{edit.Name} was saved, but writing to the door panels stopped: {Shorten(ex.Message)}\n\n" +
                       "Press Compare with panels on the Door groups page to see what was and was not changed.");
        }
        return true;
    }

    /// <summary>
    /// A new person typed with the name of somebody already listed is usually that somebody —
    /// a second fob, a door code — so ask before making two people of one name.
    /// </summary>
    /// <returns>The edit to save (possibly redirected to the existing person), or null to stop.</returns>
    private PersonEdit? ResolveNamesake(Window owner, PersonEdit edit)
    {
        var namesakes = _site.PeopleNamed(edit.Name, exceptId: edit.PersonId);
        if (namesakes.Count == 0)
            return edit;

        if (edit.IsNew && namesakes.Count == 1)
        {
            var other = namesakes[0];
            string has = other.Fobs.Count == 0 ? "no fob yet" : $"fobs/codes {string.Join(", ", other.Fobs)}";
            var answer = MessageBox.Show(owner,
                $"There is already somebody called {other.Name} ({has}).\n\n" +
                $"Yes — it is the same person: add these fobs, codes and groups to {other.Name}.\n" +
                "No — a different person with the same name: make a second one.",
                "DVRTool — same person?", MessageBoxButton.YesNoCancel, MessageBoxImage.Question,
                MessageBoxResult.Yes);
            return answer switch
            {
                MessageBoxResult.Yes => edit with
                {
                    PersonId = other.Id,
                    IsNew = false,
                    Name = other.Name,
                    Fobs = other.Fobs.Concat(edit.Fobs)
                        .DistinctBy(AccessRoster.NormalizeCardNo).ToList(),
                    GroupIds = other.GroupIds.Concat(edit.GroupIds).Distinct().ToList(),
                },
                MessageBoxResult.No => edit,
                _ => null,
            };
        }

        return MessageBox.Show(owner,
            $"{namesakes.Count + 1} people would be called {edit.Name}.\n\n" +
            "That is allowed, but an import or a name search cannot tell them apart. Save anyway?",
            "DVRTool", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes
            ? edit
            : null;
    }

    /// <summary>One line of the save question, with what it does to the person's doors.</summary>
    private sealed record SaveLine(string Text, string Fob, int Revoked, int Added, string? Replaced = null);

    /// <summary>
    /// The save question's lines. A changed number (Change… in the Person window) is one line
    /// per panel — the new number on, the old one off — and counts only the doors the person
    /// really gains or loses by it, which for a plain swap is none.
    /// </summary>
    private List<SaveLine> PersonSaveLines(PersonEdit edit, DoorGroupPlan plan)
    {
        var swaps = (edit.Replaces ?? new Dictionary<string, string>())
            .ToDictionary(kv => AccessRoster.NormalizeCardNo(kv.Key), kv => AccessRoster.NormalizeCardNo(kv.Value),
                StringComparer.Ordinal);
        var paired = new HashSet<DoorChange>(ReferenceEqualityComparer.Instance);
        var lines = new List<SaveLine>();

        foreach (var change in plan.Changes.Where(c => c.Kind != DoorChangeKind.Revoke))
        {
            if (!swaps.TryGetValue(AccessRoster.NormalizeCardNo(change.Fob), out string? oldKey))
                continue;
            var off = plan.Changes.FirstOrDefault(c => c.Kind == DoorChangeKind.Revoke && c.PanelId == change.PanelId &&
                                                       AccessRoster.NormalizeCardNo(c.Fob) == oldKey &&
                                                       !paired.Contains(c));
            if (off is null)
                continue;
            paired.Add(change);
            paired.Add(off);

            // What the person can open on this panel before (the old number, plus whatever the
            // new number already opened) and after (the new number).
            var before = off.CurrentDoors.Union(change.CurrentDoors).ToList();
            var lost = before.Except(change.WantedDoors).Order().ToList();
            var gained = change.WantedDoors.Except(before).Order().ToList();
            string text = $"{off.Fob} → {change.Fob} on {change.PanelName}: the new number opens " +
                          $"{QuotedDoors(change.PanelId, change.WantedDoors)}; {off.Fob} is turned off";
            if (lost.Count > 0)
                text += $"\n        REVOKE {QuotedDoors(change.PanelId, lost)}";
            if (gained.Count > 0)
                text += $"\n        Access to {QuotedDoors(change.PanelId, gained)}";
            lines.Add(new SaveLine(text, change.Fob, lost.Count, gained.Count, off.Fob));
        }

        lines.AddRange(plan.Changes
            .Where(c => !paired.Contains(c))
            .Select(c => new SaveLine(DescribePersonChange(c), c.Fob, c.Removed.Count, c.Added.Count)));
        return lines
            .OrderByDescending(l => l.Revoked > 0)
            .ThenBy(l => l.Fob, StringComparer.Ordinal)
            .ToList();
    }

    private string QuotedDoors(string panelId, IEnumerable<int> doors) =>
        string.Join(", ", doors.Order().Select(d => $"\"{_site.DoorLabel(panelId, d)}\""));

    /// <summary>The question before a save that changes doors: every door it opens or closes.</summary>
    private string DescribePersonSave(PersonEdit edit, DoorGroupPlan plan)
    {
        const int shown = 18;
        var all = PersonSaveLines(edit, plan);
        var lines = all.Take(shown).Select(l => l.Text);

        // Only what changes is said: no line for what stays as it is.
        int doors = all.Sum(l => l.Added + l.Revoked);
        var swapped = all.Where(l => l.Replaced is not null)
            .Select(l => $"{l.Replaced} → {l.Fob}")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        string text =
            $"Save {edit.Name} — " +
            (doors > 0
                ? $"{Plural(doors, "door", "doors")} to be modified"
                : swapped.Count > 0
                    ? $"new number{(swapped.Count > 1 ? "s" : "")} {string.Join(", ", swapped)}, same doors"
                    : $"{Plural(plan.Changes.Count, "change", "changes")} at the door panels") + "\n\n" +
            string.Join("\n", lines) +
            (all.Count > shown ? $"\n…and {all.Count - shown} more." : "");
        int lockouts = all.Count(l => l.Revoked > 0);
        if (lockouts > 0)
        {
            text += $"\n\n{Plural(lockouts, "change REVOKES", "changes REVOKE")} a door they can open now.";
            int adding = all.Count(l => l.Added > 0);
            if (adding > 0)
                text += $"\n{Plural(adding, "change adds", "changes add")} a door they are allowed to open.";
        }
        text += "\n\nThis changes physical door access. Are you sure you want to apply?";
        if (plan.IsPartial)
            text += "\n\nPARTIAL — " + string.Join(", ", plan.UnreadablePanels.Concat(plan.PanelsNotRead)) +
                    " could not be read from this computer; doors there stay as they are" +
                    (edit.FobsToTurnOff.Count > 0 ? ", and a fob being turned off may keep working there." : ".");
        if (plan.Notes.Count > 0)
            text += "\n\n" + string.Join("\n", plan.Notes.Take(4));
        return text;
    }

    /// <summary>
    /// One change in the save question. A change that both revokes and adds puts the two on
    /// their own lines under the fob, the revoke first.
    /// </summary>
    private string DescribePersonChange(DoorChange change)
    {
        string Quoted(IReadOnlyList<int> doors) =>
            string.Join(", ", doors.Order().Select(d => $"\"{_site.DoorLabel(change.PanelId, d)}\""));

        string head = $"{change.Fob} on {change.PanelName}:";
        switch (change.Kind)
        {
            case DoorChangeKind.Grant:
                return $"{head} Add the fob to this panel — opens {Quoted(change.WantedDoors)}";
            case DoorChangeKind.Revoke:
                return change.Removed.Count > 0
                    ? $"{head} Turn the fob off on this panel — REVOKES {Quoted(change.Removed)}"
                    : $"{head} Turn the fob off on this panel";
        }

        var parts = new List<string>();
        if (change.Removed.Count > 0)
            parts.Add($"REVOKE {Quoted(change.Removed)}");
        if (change.Added.Count > 0)
            parts.Add($"Access to {Quoted(change.Added)}");
        return parts.Count switch
        {
            0 => $"{head} Rewrite the door list",
            1 => $"{head} {parts[0]}",
            _ => head + string.Concat(parts.Select(part => "\n        " + part)),
        };
    }

    /// <summary>What the panels did, failures first; a failure is a dialog, never only the status bar.</summary>
    private void ReportPersonSave(PersonEdit edit, DoorGroupPlan plan, IReadOnlyList<ApplyOutcome> outcomes)
    {
        var failed = outcomes.Where(o => !o.Ok).ToList();
        if (failed.Count == 0 && !plan.IsPartial)
        {
            SetStatus($"Saved {edit.Name}: {Plural(outcomes.Count, "change", "changes")} written to the door panels, " +
                      "every one read back.");
            return;
        }

        var text = $"{edit.Name} was saved, but the doors are not all as asked.\n\n";
        if (failed.Count > 0)
            text += $"{failed.Count} of {Plural(outcomes.Count, "change", "changes")} did not take:\n" +
                    string.Join("\n", failed.Take(10).Select(o =>
                        $"  {o.Change.Fob} on {o.Change.PanelName}: {Shorten(o.Message)}")) + "\n\n";
        if (plan.IsPartial)
            text += $"Not checked or changed: {string.Join(", ", plan.UnreadablePanels.Concat(plan.PanelsNotRead))}.\n\n";
        text += "Press Compare with panels on the Door groups page to see where things stand.";
        SetStatus($"Saved {edit.Name}; the door panels are not all as asked — see the message.");
        Tell(this, text, MessageBoxImage.Warning);
    }

    // ----- removing people: right-click Delete…, the Delete key, the Person window's Delete person… -----

    private IReadOnlyList<PersonRow> SelectedPersonRows() => AccessGrid.SelectedItems.OfType<PersonRow>().ToList();

    /// <summary>A right-click picks the line under the pointer unless it is already part of the selection.</summary>
    private void OnAccessGridRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(AccessGrid, e.OriginalSource as DependencyObject) is not DataGridRow row)
            return;
        if (!row.IsSelected)
        {
            AccessGrid.SelectedItems.Clear();
            row.IsSelected = true;
        }
        row.Focus();
    }

    private void OnAccessMenuOpening(object sender, ContextMenuEventArgs e)
    {
        int count = SelectedPersonRows().Count;
        if (count == 0)
        {
            e.Handled = true; // nothing under the pointer: no menu
            return;
        }
        // No bulk edit: with several lines picked the only choice is Delete.
        AccessEditMenuItem.Visibility = count == 1 ? Visibility.Visible : Visibility.Collapsed;
        AccessDeleteMenuItem.Header = count == 1 ? "Delete…" : $"Delete {count}…";
    }

    private async void OnAccessMenuEdit(object sender, RoutedEventArgs e)
    {
        if (SelectedPersonRows() is [var row])
            await OpenPersonAsync(row);
    }

    private async void OnAccessMenuDelete(object sender, RoutedEventArgs e) =>
        await RemoveRowsAsync(this, SelectedPersonRows());

    private async void OnAccessGridKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete || SelectedPersonRows() is not { Count: > 0 } rows)
            return;
        e.Handled = true;
        await RemoveRowsAsync(this, rows);
    }

    /// <summary>The Person window's Delete person…: true when they were removed and the window may close.</summary>
    /// <param name="lead">Why the question is being asked when it was not Delete person… that
    /// was pressed (a Save with every group unticked); it opens the question, which then asks Yes/No.</param>
    private async Task<bool> RemovePersonFromWindowAsync(Window owner, string personId, string? lead)
    {
        if (_site.Person(personId) is not { } person)
        {
            Tell(owner, "That person is no longer in the site data.");
            return true;
        }
        return await RemoveRowsAsync(owner,
            [new PersonRow(person.Id, person.Name, person.Fobs, "", "", "", "")], lead);
    }

    private async Task<bool> RemoveRowsAsync(Window owner, IReadOnlyList<PersonRow> rows, string? lead = null)
    {
        if (rows.Count == 0)
            return false;
        bool removed = false;
        await RunAccessWorkAsync(async ct => removed = await RemoveCoreAsync(owner, rows, lead, ct));
        return removed;
    }

    /// <summary>
    /// Removes people (and unnamed fobs) from every door and panel: read every panel afresh,
    /// ask with every identity and number that stops working, revoke each fob wherever it still
    /// works (re-identified, <see cref="DoorChange.MovedSince"/>, read back), and only then take
    /// the people out of the site data — all but those whose revoke did not take, so a fob that
    /// still opens a door keeps its name.
    /// </summary>
    private async Task<bool> RemoveCoreAsync(Window owner, IReadOnlyList<PersonRow> rows, string? lead,
        CancellationToken ct)
    {
        int gen = ++_accessGen;
        if (!_siteLoaded || _siteProblem is not null)
            await RefreshSiteAsync();

        // From the site's current copy: another computer may have changed their fobs since the list was drawn.
        var targets = new List<RemovalTarget>();
        foreach (var row in rows)
        {
            if (row.PersonId is null)
                targets.Add(new RemovalTarget(null, "", row.Fobs));
            else if (_site.Person(row.PersonId) is { } person)
                targets.Add(new RemovalTarget(person.Id, person.Name, person.Fobs));
        }
        if (targets.Count == 0)
        {
            SetStatus("Nobody to remove — the list has been redrawn.");
            RenderRoster();
            return false;
        }
        if (targets.Any(t => t.PersonId is not null) && !SiteCanWrite)
        {
            Tell(owner, _siteProblem ?? "This computer can look at the site's names but not change them.");
            return false;
        }

        bool anyFob = targets.Any(t => t.Fobs.Count > 0);
        if (!anyFob)
        {
            // Names only — nothing a panel holds.
            if (!RemovePeopleWindow.Ask(owner, targets, null, "Nothing is written to a door panel.", lead))
                return CanceledRemoval();
            return await SaveRemovalAsync(targets, keep: []);
        }

        if (!TryGetAllPanelSettings(out var settings))
        {
            if (targets.All(t => t.PersonId is null))
            {
                Tell(owner, "No door panels are saved on this computer, so the fob cannot be turned off from here.");
                return false;
            }
            if (!RemovePeopleWindow.Ask(owner, targets,
                    "No door panels are saved on this computer — these fobs and codes are NOT turned off. " +
                    "Only the names are removed; whatever the numbers open now they keep opening.",
                    "Nothing is written to a door panel.", lead))
                return CanceledRemoval();
            return await SaveRemovalAsync(targets, keep: []);
        }

        DoorGroupPlan plan;
        try
        {
            SetStatus($"Reading {Plural(settings.Panels.Count, "door panel", "door panels")} before removing …");
            var roster = await ReadRosterAsync(settings, ct);
            if (gen != _accessGen)
                return false;
            BindPanelSerials(roster, settings.Panels);
            await RegisterRosterAsync(roster, settings.Panels);
            ShowRoster(roster);
            // Removing the names now would leave every fob working with nobody's name on it.
            if (RefusedForNoPanel(owner, roster, "Nobody was removed"))
                return false;
            plan = PersonRemoval.Plan(_site, targets, roster);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Tell(owner, $"The door panels could not be read, so nobody was removed: {Shorten(ex.Message)}");
            return false;
        }
        if (_cleanupStarted)
            return false;

        string? warning = plan.IsPartial
            ? "PARTIAL — " + string.Join(", ", plan.UnreadablePanels.Concat(plan.PanelsNotRead)) +
              " could not be read; nothing is written there, and a fob may keep working there."
            : null;
        string footer = plan.HasWork
            ? $"Turns off {Plural(plan.Changes.Count, "fob", "fobs")} across " +
              $"{Plural(plan.Changes.Select(c => c.PanelLabel).Distinct(StringComparer.OrdinalIgnoreCase).Count(), "door panel", "door panels")}; " +
              "each is read back from its panel and reported. Nobody else's fob is touched."
            : "None of these numbers is switched on at a panel that answered, so nothing is written to a door panel.";
        if (!RemovePeopleWindow.Ask(owner, targets, warning, footer, lead))
            return CanceledRemoval();

        var keep = new HashSet<string>(StringComparer.Ordinal);
        if (plan.HasWork)
        {
            try
            {
                SetStatus($"Turning off {Plural(plan.Changes.Count, "fob", "fobs")} …");
                var outcomes = await ApplyGroupPlanAsync(settings, plan, ct);
                foreach (var failed in outcomes.Where(o => !o.Ok && o.Change.PersonId.Length > 0))
                    keep.Add(failed.Change.PersonId);

                bool saved = await SaveRemovalAsync(targets, keep);
                var after = await ReadRosterAsync(settings, ct);
                if (gen == _accessGen)
                    ShowRoster(after);
                ReportRemoval(targets, plan, outcomes, keep);
                return saved && keep.Count == 0;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                Tell(this, $"Turning the fobs off stopped part way, so nobody was removed from the list: {Shorten(ex.Message)}\n\n" +
                           "Press Load fobs to see what the panels hold now.", MessageBoxImage.Warning);
                return false;
            }
        }

        bool ok = await SaveRemovalAsync(targets, keep);
        if (ok)
            SetStatus($"Removed {DescribeTargets(targets)}. Nothing needed turning off at a panel." +
                      (plan.IsPartial ? " Some panels could not be checked — see the warning above." : ""));
        return ok;
    }

    private bool CanceledRemoval()
    {
        SetStatus("Nobody was removed and no door panel was touched.");
        return false;
    }

    private async Task<bool> SaveRemovalAsync(IReadOnlyList<RemovalTarget> targets, IReadOnlyCollection<string> keep)
    {
        if (!targets.Any(t => t.PersonId is { } id && !keep.Contains(id)))
            return true; // only unnamed fobs, or nobody whose revoke took
        if (!await ChangeSiteAsync(site => PersonRemoval.Apply(site, targets, keep)))
            return false;
        InvalidateGroupPlan();
        RenderRoster();
        if (targets.All(t => t.PersonId is null || !keep.Contains(t.PersonId)))
            SetStatus($"Removed {DescribeTargets(targets)}.");
        return true;
    }

    private static string DescribeTargets(IReadOnlyList<RemovalTarget> targets) =>
        targets.Count == 1 ? targets[0].Label : $"{targets.Count} people";

    /// <summary>What the panels did; a failure is a dialog, never only the status bar.</summary>
    private void ReportRemoval(IReadOnlyList<RemovalTarget> targets, DoorGroupPlan plan,
        IReadOnlyList<ApplyOutcome> outcomes, IReadOnlyCollection<string> kept)
    {
        var failed = outcomes.Where(o => !o.Ok).ToList();
        if (failed.Count == 0 && !plan.IsPartial)
        {
            SetStatus($"Removed {DescribeTargets(targets)}: {Plural(outcomes.Count, "fob", "fobs")} turned off, every one read back.");
            return;
        }

        var text = "Not everything was turned off.\n\n";
        if (failed.Count > 0)
            text += $"{failed.Count} of {Plural(outcomes.Count, "fob", "fobs")} did not take:\n" +
                    string.Join("\n", failed.Take(10).Select(o =>
                        $"  {o.Change.PersonName} — {o.Change.Fob} on {o.Change.PanelName}: {Shorten(o.Message)}")) + "\n\n";
        if (kept.Count > 0)
            text += $"Kept on the list so their fobs keep their names: " +
                    string.Join(", ", targets.Where(t => t.PersonId is { } id && kept.Contains(id)).Select(t => t.Label)) +
                    ". Delete them again once the panel answers.\n\n";
        if (plan.IsPartial)
            text += $"Not checked or changed: {string.Join(", ", plan.UnreadablePanels.Concat(plan.PanelsNotRead))}.\n\n";
        SetStatus("Removal finished, but not everything was turned off — see the message.");
        Tell(this, text.TrimEnd(), MessageBoxImage.Warning);
    }

    /// <summary>
    /// Stops a change to somebody's doors when no panel answered, and says why. Without this an
    /// empty read looks like "nothing to write" and the site data changes with no door following
    /// it: a new person whose code opens nothing, or a leaver whose code still opens everything.
    /// </summary>
    /// <param name="outcome">What did not happen (“Nobody was removed”).</param>
    private bool RefusedForNoPanel(Window owner, AccessRoster roster, string outcome)
    {
        if (!roster.NoneAnswered)
            return false;
        SetStatus($"{outcome} — no door panel could be read.");
        Tell(owner, $"{outcome}, and no door was changed: this computer could not read any door panel.\n\n" +
                    (SdkMissingForPanels
                        ? "The Hikvision SDK, which DVRTool needs to talk to a door panel, is not on this computer. " +
                          "Close this window, press “Get SDK…” at the top of the Door codes & fobs page, then try again."
                        : string.Join("\n", roster.FailureLines(PanelTitle))),
            MessageBoxImage.Warning);
        return true;
    }

    private void Tell(Window owner, string text, MessageBoxImage image = MessageBoxImage.Information)
    {
        if (!_cleanupStarted)
            MessageBox.Show(owner, text, "DVRTool", MessageBoxButton.OK, image);
    }
}
