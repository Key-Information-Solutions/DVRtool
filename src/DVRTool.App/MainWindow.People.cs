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
        if (AccessGrid.SelectedItem is PersonRow row)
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
            SiteCanWrite, _siteProblem) { Owner = this };
        window.ShowDialog();
    }

    /// <summary>What the last panel read says about one fob, for the Person window's list.</summary>
    private string FobStatus(string fob)
    {
        if (_accessRoster is not { } roster)
            return "Press Load fobs on the page to see what this opens.";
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
            // Against the copy the read may just have added panels to.
            plan = DoorGroupPlan.ForPerson(edit.ApplyTo(_site), edit.PersonId, edit.FobsToTurnOff, roster, DateTime.Now);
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

    /// <summary>The question before a save that changes doors: every door it opens or closes.</summary>
    private string DescribePersonSave(PersonEdit edit, DoorGroupPlan plan)
    {
        const int shown = 18;
        var lines = plan.Changes
            .OrderByDescending(c => c.Removed.Count > 0)
            .ThenBy(c => c.Fob, StringComparer.Ordinal)
            .Take(shown)
            .Select(c => $"  {c.Fob} on {c.PanelName}: {DescribeChange(c)}");

        string text =
            $"Save {edit.Name} — {Plural(plan.Changes.Count, "change", "changes")} at the doors?\n\n" +
            string.Join("\n", lines) +
            (plan.Changes.Count > shown ? $"\n  …and {plan.Changes.Count - shown} more." : "");
        text += plan.Lockouts > 0
            ? $"\n\n{Plural(plan.Lockouts, "change CLOSES", "changes CLOSE")} a door they can open today (listed first)."
            : "\n\nNo door they can open today is closed by this.";
        text += "\n\nThis changes physical door access. Each change is read back from its panel and reported. " +
                "Nobody else's fob is touched.";
        if (plan.IsPartial)
            text += "\n\nPARTIAL — " + string.Join(", ", plan.UnreadablePanels.Concat(plan.PanelsNotRead)) +
                    " could not be read from this computer; doors there stay as they are" +
                    (edit.FobsToTurnOff.Count > 0 ? ", and a fob being turned off may keep working there." : ".");
        if (plan.Notes.Count > 0)
            text += "\n\n" + string.Join("\n", plan.Notes.Take(4));
        return text;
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

    private void Tell(Window owner, string text, MessageBoxImage image = MessageBoxImage.Information)
    {
        if (!_cleanupStarted)
            MessageBox.Show(owner, text, "DVRTool", MessageBoxButton.OK, image);
    }
}
