using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using DVRTool.Core;
using DVRTool.Core.Site;

namespace DVRTool.App;

/// <summary>
/// The Door groups page: name the doors, group them, put people in the groups, and make the
/// door panels match.
/// </summary>
/// <remarks>
/// <para>
/// This is the part of iVMS the panels cannot hold. A panel stores a fob number and a list of
/// door numbers; "Office staff can open the front door and the stock room" exists only in
/// software. Here it lives in the site data (<c>MainWindow.Site.cs</c>) — this computer's file
/// or the site server — and every edit on this page is a change to that document and nothing
/// else. <b>Nothing reaches a door until "Apply to panels"</b>.
/// </para>
/// <para>
/// Apply is the page's one write to a panel and is gated like the fob revoke: the site data and
/// every saved panel are read again, the plan is rebuilt from that fresh read
/// (<see cref="DoorGroupPlan"/>, pure, in Core), a confirmation that defaults to No lists what
/// opens and what closes, each panel is re-identified on the write connection, and every card
/// is read back before it is reported. It is refused outright while the groups on screen are
/// an offline copy: handing out doors from a stale list is how somebody who was taken out of
/// a group yesterday gets back in.
/// </para>
/// <para>
/// The rule that makes it safe to start using groups on a site provisioned from iVMS:
/// <b>only people who are in at least one group are managed</b>. A fob nobody has put in a
/// group is never touched. The other edge of that rule is that taking somebody out of their
/// last group does <em>not</em> take their doors away — it stops managing them — so the page
/// says so at that moment and points at Revoke.
/// </para>
/// </remarks>
public partial class MainWindow
{
    private string? _selectedGroupId;
    private bool _renderingGroups;

    private sealed record GroupItem(string Id, string Label);

    private sealed record MemberItem(string Id, string Label);

    private sealed record PlanRow(
        string Person, string Fob, string Panel, string Now, string Wanted, string Change);

    /// <summary>What one card write did, as read back from the panel.</summary>
    private sealed record ApplyOutcome(DoorChange Change, bool Ok, string Message);

    private static string Plural(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

    // ----- drawing -----

    /// <summary>Redraws the whole page from the site data, keeping the selected group.</summary>
    private void RenderDoorGroups()
    {
        _renderingGroups = true;
        try
        {
            var items = _site.Groups
                .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(g => new GroupItem(g.Id,
                    $"{g.Name}   ({Plural(_site.MembersOf(g.Id).Count, "person", "people")}, " +
                    $"{Plural(g.Doors.Count, "door", "doors")})"))
                .ToList();
            GroupsList.ItemsSource = items;
            if (_selectedGroupId is not null && _site.Group(_selectedGroupId) is null)
                _selectedGroupId = null;
            _selectedGroupId ??= items.FirstOrDefault()?.Id;
            GroupsList.SelectedItem = items.FirstOrDefault(i => i.Id == _selectedGroupId);
        }
        finally
        {
            _renderingGroups = false;
        }
        RenderGroupDetail();
    }

    private void OnGroupSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_renderingGroups)
            return;
        _selectedGroupId = (GroupsList.SelectedItem as GroupItem)?.Id;
        RenderGroupDetail();
    }

    /// <summary>The doors and the people of the selected group, and which buttons make sense.</summary>
    private void RenderGroupDetail()
    {
        var group = _selectedGroupId is null ? null : _site.Group(_selectedGroupId);
        bool canEdit = SiteCanWrite;

        GroupNewButton.IsEnabled = canEdit;
        GroupRenameButton.IsEnabled = GroupDeleteButton.IsEnabled = canEdit && group is not null;
        GroupAddPeopleButton.IsEnabled = GroupNewPersonButton.IsEnabled =
            GroupRemovePeopleButton.IsEnabled = canEdit && group is not null;
        GroupsApplyButton.IsEnabled = canEdit;
        GroupsSuggestButton.IsEnabled = canEdit;

        GroupDoorsBox.Header = group is null ? "2 · Doors" : $"2 · Doors that “{group.Name}” opens";
        GroupPeopleBox.Header = group is null ? "3 · People" : $"3 · People in “{group.Name}”";

        GroupDoorsHint.Text = _site.Panels.Count == 0
            ? "No door panels are known yet. Save one with “Add a door panel…” on the Door codes & " +
              "fobs page — its doors then appear here."
            : group is null
                ? "Make a group with New… to choose its doors. Doors and panels can be named at any " +
                  "time: the pencil renames a door."
                : "Tick the doors this group opens. The pencil renames a door.";

        GroupDoorsPanel.Children.Clear();
        foreach (var panel in _site.Panels.OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            GroupDoorsPanel.Children.Add(BuildPanelBlock(panel, group, canEdit));

        var members = group is null
            ? []
            : _site.MembersOf(group.Id)
                .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(p => new MemberItem(p.Id, PersonLabel(p)))
                .ToList();
        GroupPeopleList.ItemsSource = members;
        GroupPeopleHint.Text = group is null
            ? "Select a group to see who is in it."
            : members.Count == 0
                ? "Nobody is in this group yet. Add people… picks from the names DVRTool already " +
                  "has; New person… is for somebody with a fob it has not seen."
                : "";
        GroupPeopleHint.Visibility = GroupPeopleHint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string PersonLabel(SitePerson person) =>
        person.Fobs.Count == 0
            ? $"{person.Name} — no fob yet"
            : $"{person.Name} — fob {string.Join(", ", person.Fobs)}";

    /// <summary>One panel: its name and door count, then a tick box and a pencil per door.</summary>
    private UIElement BuildPanelBlock(SitePanel panel, SiteGroup? group, bool canEdit)
    {
        var block = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };

        var header = new DockPanel();
        var tools = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(tools, Dock.Right);
        tools.Children.Add(SmallButton("Rename…",
            "Give this door panel a name people recognise — “Main building”, “Gate”.",
            canEdit, () => RenamePanelAsync(panel)));
        tools.Children.Add(SmallButton("−", "This panel has one door fewer.",
            canEdit && panel.DoorCount > 1, () => SetDoorCountAsync(panel, panel.DoorCount - 1)));
        tools.Children.Add(new TextBlock
        {
            Text = Plural(panel.DoorCount, "door", "doors"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 4, 0),
        });
        tools.Children.Add(SmallButton("+", "This panel has one door more.",
            canEdit && panel.DoorCount < SiteData.MaxDoorsPerPanel,
            () => SetDoorCountAsync(panel, panel.DoorCount + 1)));
        tools.Children.Add(SmallButton("Forget",
            "Takes this panel off the list — for one that has been removed from the building. " +
            "Nothing is written to the panel.",
            canEdit, () => ForgetPanelAsync(panel)));
        header.Children.Add(tools);

        var title = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        title.Inlines.Add(new Run(panel.DisplayName) { FontWeight = FontWeights.SemiBold });
        if (panel.Name.Length > 0 && panel.Address.Length > 0)
            title.Inlines.Add(new Run("   " + panel.Address) { Foreground = Brushes.Gray });
        header.Children.Add(title);
        block.Children.Add(header);

        var doors = new WrapPanel { Margin = new Thickness(8, 4, 0, 0) };
        for (int door = 1; door <= panel.DoorCount; door++)
        {
            int no = door;
            bool ticked = group?.Doors.Any(d => d.PanelId == panel.Id && d.DoorNo == no) == true;
            string label = _site.DoorLabel(panel.Id, no);

            var box = new CheckBox
            {
                Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis },
                IsChecked = ticked,
                IsEnabled = canEdit && group is not null,
                VerticalAlignment = VerticalAlignment.Center,
                Width = 170,
                ToolTip = _site.DoorName(panel.Id, no) is null
                    ? $"Door {no} on {panel.DisplayName}"
                    : $"{label} — door {no} on {panel.DisplayName}",
            };
            System.Windows.Automation.AutomationProperties.SetName(box, $"{label}, {panel.DisplayName}");

            // Checked/Unchecked rather than Click: a screen reader or any other automation
            // toggles the box without a click, and must reach the same code. Subscribed after
            // IsChecked was set above, so drawing the page does not count as a change.
            async void OnToggled(object sender, RoutedEventArgs e)
            {
                if (group is not null)
                    await ToggleDoorAsync(group.Id, panel.Id, no, box.IsChecked == true);
            }
            box.Checked += OnToggled;
            box.Unchecked += OnToggled;

            var pencil = new Button
            {
                Content = "",
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 11,
                Padding = new Thickness(4, 2, 4, 2),
                Margin = new Thickness(2, 0, 0, 0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                IsEnabled = canEdit,
                ToolTip = "Name this door",
            };
            System.Windows.Automation.AutomationProperties.SetName(pencil, $"Name {label}");
            pencil.Click += async (_, _) => await RenameDoorAsync(panel, no);

            var cell = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 2, 12, 2),
            };
            cell.Children.Add(box);
            cell.Children.Add(pencil);
            doors.Children.Add(cell);
        }
        block.Children.Add(doors);
        return block;
    }

    private static Button SmallButton(string text, string tip, bool enabled, Func<Task> click)
    {
        var button = new Button
        {
            Content = text,
            ToolTip = tip,
            IsEnabled = enabled,
            Padding = new Thickness(7, 1, 7, 1),
            Margin = new Thickness(4, 0, 0, 0),
            MinWidth = 22,
        };
        button.Click += async (_, _) => await click();
        return button;
    }

    /// <summary>The comparison on screen describes groups that have since changed.</summary>
    private void InvalidateGroupPlan()
    {
        if (GroupsPlanGrid.ItemsSource is null)
            return;
        GroupsPlanGrid.ItemsSource = null;
        GroupsPlanText.Foreground = SystemColors.ControlTextBrush;
        GroupsPlanText.Text = "The groups changed — press Compare with panels to see what Apply would do now.";
    }

    // ----- the page being shown -----

    /// <summary>
    /// Lists this computer's saved door panels in the site data, so their doors can be named
    /// and grouped before anybody has read a fob. On a shared site it is also the refresh that
    /// brings in what the other computers changed.
    /// </summary>
    private async Task EnsureSitePanelsAsync()
    {
        if (!_siteLoaded)
            await RefreshSiteAsync();
        if (!SiteCanWrite)
        {
            if (_siteStore is RemoteSiteStore)
                await RefreshSiteAsync();
            return;
        }

        var saved = _devices.Where(d => d.IsPanel)
            .Select(d => (
                Serial: d.ExpectedSerial.Length > 0 ? d.ExpectedSerial : null,
                d.ToPanelConnection().Label,
                Name: d.Name.Length > 0 ? d.Name : null))
            .ToList();
        try
        {
            var before = _site;
            _site = await SiteStore.UpdateAsync(site =>
            {
                foreach (var panel in saved)
                    site = site.WithPanelSeen(panel.Serial, panel.Label, panel.Name);
                return site;
            });
            if (!ReferenceEquals(before, _site))
                RenderSite();
        }
        catch (Exception ex) when (ex is SiteStoreException or SiteDataException)
        {
            // The strip already says when the server is away; the page shows what it has.
            await RefreshSiteAsync();
        }
    }

    private async void OnGroupsRefresh(object sender, RoutedEventArgs e)
    {
        await RefreshSiteAsync();
        await EnsureSitePanelsAsync();
        if (_siteProblem is null)
            SetStatus("Groups, names and doors are up to date.");
    }

    // ----- groups -----

    private async void OnGroupNew(object sender, RoutedEventArgs e)
    {
        string? name = Dialogs.AskText(this, "New door group",
            "Name the group after who it is for or where it goes — “Office staff”, “Warehouse”, “Cleaners”.",
            okText: "Create");
        if (name is null)
            return;
        string id = SiteData.NewId();
        string? previous = _selectedGroupId;
        _selectedGroupId = id;
        if (await ChangeSiteAsync(site => site.WithGroup(new SiteGroup { Id = id, Name = name })))
        {
            SetStatus($"Group “{name}” created. Tick its doors, then add people.");
        }
        else
        {
            _selectedGroupId = previous;
            RenderDoorGroups();
        }
    }

    private async void OnGroupRename(object sender, RoutedEventArgs e)
    {
        if (_selectedGroupId is not { } id || _site.Group(id) is not { } group)
            return;
        string? name = Dialogs.AskText(this, "Rename group", "New name for this group.", group.Name, "Rename");
        if (name is null || name == group.Name)
            return;
        await ChangeSiteAsync(site => site.Group(id) is { } current
            ? site.WithGroup(current with { Name = name })
            : throw new SiteDataException("That group no longer exists — it was deleted on another computer."));
    }

    private async void OnGroupDelete(object sender, RoutedEventArgs e)
    {
        if (_selectedGroupId is not { } id || _site.Group(id) is not { } group)
            return;
        var members = _site.MembersOf(id);
        int onlyHere = members.Count(p => p.GroupIds.Count == 1);
        string text = $"Delete the group “{group.Name}”?\n\n" +
                      (members.Count == 0
                          ? "Nobody is in it."
                          : $"{Plural(members.Count, "person is", "people are")} in it.");
        if (onlyHere > 0)
            text += $"\n\n{Plural(onlyHere, "of them is", "of them are")} in no other group. Deleting the group " +
                    "does NOT take their doors away: their fobs keep the doors they have now, and DVRTool " +
                    "stops managing them. To take somebody's access away, revoke their fob on the Door " +
                    "codes & fobs page.";
        text += "\n\nNothing is written to a door panel.";
        if (MessageBox.Show(this, text, "DVRTool", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        if (await ChangeSiteAsync(site => site.WithoutGroup(id)))
            InvalidateGroupPlan();
    }

    // ----- doors and panels -----

    private async Task ToggleDoorAsync(string groupId, string panelId, int door, bool on)
    {
        bool saved = await ChangeSiteAsync(site =>
        {
            var group = site.Group(groupId)
                ?? throw new SiteDataException("That group no longer exists — it was deleted on another computer.");
            var doors = group.Doors.Where(d => !(d.PanelId == panelId && d.DoorNo == door)).ToList();
            if (on)
                doors.Add(new SiteDoorRef(panelId, door));
            return site.WithGroup(group with { Doors = doors });
        });
        if (saved)
            InvalidateGroupPlan();
        else
            RenderDoorGroups(); // put the tick back the way the site data has it
    }

    private async Task RenameDoorAsync(SitePanel panel, int door)
    {
        string? name = Dialogs.AskText(this, "Name this door",
            $"{panel.DisplayName}, door {door}.\n\nWhat do people call it? — “Front door”, “Stock room”.\n" +
            $"Clear the box to go back to “Door {door}”.",
            _site.DoorName(panel.Id, door) ?? "", "Save", allowBlank: true);
        if (name is null)
            return;
        await ChangeSiteAsync(site => site.WithDoorName(panel.Id, door, name));
    }

    private async Task RenamePanelAsync(SitePanel panel)
    {
        string? name = Dialogs.AskText(this, "Name this door panel",
            $"The panel at {(panel.Address.Length > 0 ? panel.Address : panel.Id)}.\n\n" +
            "What do people call it? — “Main building”, “Gate”. Clear the box to show its address instead.",
            panel.Name, "Save", allowBlank: true);
        if (name is null)
            return;
        await ChangeSiteAsync(site => site.WithPanelName(panel.Id, name));
    }

    private async Task SetDoorCountAsync(SitePanel panel, int count)
    {
        // A door that is in a group must not vanish from the page while the group still opens it.
        if (count < panel.DoorCount)
        {
            var inUse = _site.Groups
                .Where(g => g.Doors.Any(d => d.PanelId == panel.Id && d.DoorNo > count))
                .Select(g => g.Name)
                .ToList();
            if (inUse.Count > 0)
            {
                MessageBox.Show(this,
                    $"{_site.DoorLabel(panel.Id, panel.DoorCount)} is still ticked in: {string.Join(", ", inUse)}.\n\n" +
                    "Untick it there first.",
                    "DVRTool", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
        }
        await ChangeSiteAsync(site => site.WithPanelDoorCount(panel.Id, count));
    }

    private async Task ForgetPanelAsync(SitePanel panel)
    {
        bool saved = _devices.Any(d => d.IsPanel && string.Equals(
            d.ToPanelConnection().Label, panel.Address, StringComparison.OrdinalIgnoreCase));
        if (MessageBox.Show(this,
                $"Take “{panel.DisplayName}” off the list?\n\n" +
                "Its door names go, and its doors come out of every group. Nothing is written to the panel itself." +
                (saved
                    ? "\n\nThis panel is still saved on this computer, so it will come back (without its names) " +
                      "the next time this page opens. Remove it from the device list on the left as well if it is gone for good."
                    : ""),
                "DVRTool", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
            != MessageBoxResult.Yes)
            return;
        if (await ChangeSiteAsync(site => site.WithoutPanel(panel.Id)))
            InvalidateGroupPlan();
    }

    // ----- people -----

    private async void OnGroupAddPeople(object sender, RoutedEventArgs e)
    {
        if (_selectedGroupId is not { } id || _site.Group(id) is not { } group)
            return;
        var choices = _site.People
            .Where(p => !p.GroupIds.Contains(id))
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(p => new Dialogs.Pick<string>(PersonLabel(p), p.Id))
            .ToList();
        if (choices.Count == 0)
        {
            MessageBox.Show(this,
                _site.People.Count == 0
                    ? "DVRTool has no names yet.\n\nUse New person… here, or name the fobs on the Door codes & fobs page " +
                      "(Add person…, or double-click a fob with no name)."
                    : "Everybody DVRTool has a name for is already in this group.\n\nUse New person… for somebody new.",
                "DVRTool", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var picked = Dialogs.PickMany(this, $"Add people to “{group.Name}”",
            "Pick the people to put in this group. Their fobs get the group's doors the next time you press Apply to panels.",
            choices);
        if (picked is not { Count: > 0 })
            return;

        bool saved = await ChangeSiteAsync(site =>
        {
            if (site.Group(id) is null)
                throw new SiteDataException("That group no longer exists — it was deleted on another computer.");
            foreach (string personId in picked)
            {
                if (site.Person(personId) is { } person && !person.GroupIds.Contains(id))
                    site = site.WithPerson(person with { GroupIds = person.GroupIds.Append(id).ToList() });
            }
            return site;
        });
        if (saved)
        {
            InvalidateGroupPlan();
            SetStatus($"{Plural(picked.Count, "person", "people")} added to “{group.Name}”. " +
                      "Nothing has changed at the doors yet — press Apply to panels when you are ready.");
        }
    }

    private async void OnGroupNewPerson(object sender, RoutedEventArgs e)
    {
        if (_selectedGroupId is not { } id || _site.Group(id) is not { } group)
            return;
        var answer = Dialogs.AskTwo(this, $"New person in “{group.Name}”",
            "Somebody DVRTool has not seen yet. The fob number is the one printed on the fob or card.",
            "Name", "Fob number", "Add");
        if (answer is not { } typed)
            return;
        string name = typed.First, fob = typed.Second;
        if (fob.Length > 20 || !fob.All(char.IsAsciiDigit))
        {
            MessageBox.Show(this,
                "A fob number is digits only — the number printed on the fob, with no spaces or letters.",
                "DVRTool", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        bool saved = await ChangeSiteAsync(site =>
        {
            if (site.Group(id) is null)
                throw new SiteDataException("That group no longer exists — it was deleted on another computer.");
            // "New person" must never rename somebody: a fob that is already a person's is
            // that person, whatever was typed in the name box.
            if (site.PersonForFob(fob) is { } holder)
            {
                if (!string.Equals(holder.Name.Trim(), name, StringComparison.CurrentCultureIgnoreCase))
                    throw new SiteDataException(
                        $"Fob {fob} already belongs to {holder.Name}.\n\nUse Add people… to put them in this group, " +
                        "or open them on the Door codes & fobs page if the name is wrong.");
                // The same person, typed with different capitals: they join the group and
                // their name stays exactly as it was.
            }
            else
            {
                site = site.WithFobName(fob, name, source: "manual");
            }
            var person = site.PersonForFob(fob)!;
            return person.GroupIds.Contains(id)
                ? site
                : site.WithPerson(person with { GroupIds = person.GroupIds.Append(id).ToList() });
        });
        if (saved)
        {
            InvalidateGroupPlan();
            SetStatus($"{name} added to “{group.Name}” with fob {fob}. " +
                      "Press Apply to panels to make the fob work.");
        }
    }

    private async void OnGroupRemovePeople(object sender, RoutedEventArgs e)
    {
        if (_selectedGroupId is not { } id || _site.Group(id) is not { } group)
            return;
        var selected = GroupPeopleList.SelectedItems.OfType<MemberItem>().ToList();
        if (selected.Count == 0)
        {
            SetStatus("Select the people to take out of the group first.");
            return;
        }

        // Out of their last group = no longer managed = their doors stay exactly as they are.
        // That is the opposite of what "remove" sounds like, so it is said before it happens.
        var unmanaged = selected
            .Select(item => _site.Person(item.Id))
            .Where(p => p is { GroupIds.Count: 1, Fobs.Count: > 0 })
            .Select(p => p!.Name)
            .ToList();
        if (unmanaged.Count > 0 &&
            MessageBox.Show(this,
                $"{string.Join(", ", unmanaged.Take(8))}{(unmanaged.Count > 8 ? $" and {unmanaged.Count - 8} more" : "")} " +
                $"{(unmanaged.Count == 1 ? "is" : "are")} in no other group.\n\n" +
                "Taking them out of this group does NOT take their doors away — DVRTool only manages people who are " +
                "in a group, so their fobs keep the doors they have now.\n\n" +
                "To take somebody's access away, revoke their fob on the Door codes & fobs page.\n\n" +
                "Take them out of the group anyway?",
                "DVRTool", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            != MessageBoxResult.Yes)
            return;

        bool saved = await ChangeSiteAsync(site =>
        {
            foreach (var item in selected)
            {
                if (site.Person(item.Id) is { } person && person.GroupIds.Contains(id))
                    site = site.WithPerson(person with { GroupIds = person.GroupIds.Where(g => g != id).ToList() });
            }
            return site;
        });
        if (saved)
        {
            InvalidateGroupPlan();
            SetStatus($"{Plural(selected.Count, "person", "people")} taken out of “{group.Name}”. " +
                      "Nothing has changed at the doors yet.");
        }
    }

    // ----- compare / apply -----

    private async void OnGroupsCompare(object sender, RoutedEventArgs e) =>
        await RunAccessWorkAsync(ct => CompareGroupsAsync(apply: false, ct));

    private async void OnGroupsApply(object sender, RoutedEventArgs e) =>
        await RunAccessWorkAsync(ct => CompareGroupsAsync(apply: true, ct));

    private void SayPlan(string text, bool alarming = false)
    {
        GroupsPlanText.Text = text;
        GroupsPlanText.Foreground = alarming ? Brushes.DarkRed : SystemColors.ControlTextBrush;
    }

    /// <summary>
    /// Reads the site data and every saved panel afresh, shows where the doors differ from the
    /// groups, and — for Apply — asks, writes, reads back and shows what is left.
    /// </summary>
    private async Task CompareGroupsAsync(bool apply, CancellationToken ct)
    {
        int gen = ++_accessGen;

        // The groups first: a plan is only as current as the list it was made from.
        await RefreshSiteAsync();
        if (apply && !SiteCanWrite)
        {
            SayPlan("Apply is switched off: " +
                    (_siteProblem ?? "this computer can look at the site's groups but not act on them."), true);
            return;
        }
        if (_site.Groups.Count == 0)
        {
            SayPlan("There are no groups yet — make one with New… first, or press “Suggest groups from the panels…”.");
            return;
        }
        if (!TryGetAllPanelSettings(out var settings))
        {
            SayPlan("No door panels are saved on this computer — add one on the Door codes & fobs page first.");
            return;
        }

        DoorGroupPlan plan;
        try
        {
            SayPlan($"Reading {Plural(settings.Panels.Count, "door panel", "door panels")} …");
            var roster = await ReadRosterAsync(settings, ct);
            if (gen != _accessGen)
                return;
            BindPanelSerials(roster, settings.Panels);
            await RegisterRosterAsync(roster, settings.Panels);
            ShowRoster(roster);
            if (roster.NoneAnswered)
            {
                // An empty read has no differences in it; that is not a match.
                GroupsPlanGrid.ItemsSource = null;
                SayPlan("No door panel could be read, so nothing was compared or changed — see the warning on the " +
                        "Door codes & fobs page.", true);
                SetStatus("No door panel could be read.");
                return;
            }
            plan = DoorGroupPlan.For(_site, roster, DateTime.Now);
            ShowPlan(plan, outcomes: null);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (gen == _accessGen)
                SayPlan($"The door panels could not be read: {Shorten(ex.Message)}", true);
            return;
        }

        if (!apply)
            return;
        if (!SiteCanWrite)
        {
            // The site data stopped answering while the panels were being read.
            SayPlan("Apply is switched off: " +
                    (_siteProblem ?? "this computer can look at the site's groups but not act on them."), true);
            return;
        }
        if (!plan.HasWork)
        {
            SetStatus(plan.IsPartial
                ? "Nothing to apply on the panels that answered — see PARTIAL on the Door groups page for the rest."
                : "Nothing to apply — the doors already match the groups.");
            return;
        }
        if (_cleanupStarted)
            return;
        if (MessageBox.Show(this, DescribeApply(plan), "DVRTool — apply door groups",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            SetStatus("Apply canceled — nothing was written to a door panel.");
            return;
        }

        try
        {
            SayPlan($"Writing {Plural(plan.Changes.Count, "change", "changes")} to the door panels …");
            var outcomes = await ApplyGroupPlanAsync(settings, plan, ct);
            if (gen != _accessGen)
                return;

            // What the panels hold now, not what was sent.
            var after = await ReadRosterAsync(settings, ct);
            if (gen != _accessGen)
                return;
            ShowRoster(after);
            ShowPlan(DoorGroupPlan.For(_site, after, DateTime.Now), outcomes);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (gen == _accessGen)
                SayPlan($"Apply stopped: {Shorten(ex.Message)} — press Compare with panels to see what was and was not changed.", true);
        }
    }

    /// <summary>Door numbers on a site panel as their names.</summary>
    private string DoorNames(string panelId, IReadOnlyList<int> doors) =>
        doors.Count == 0 ? "nothing" : string.Join(", ", doors.Order().Select(d => _site.DoorLabel(panelId, d)));

    private string DescribeChange(DoorChange change) => change.Kind switch
    {
        DoorChangeKind.Grant => $"Add the fob to this panel — opens {DoorNames(change.PanelId, change.WantedDoors)}",
        DoorChangeKind.Revoke => $"Turn the fob off on this panel — revokes {DoorNames(change.PanelId, change.Removed)}",
        _ => string.Join("; ", new[]
        {
            // The revoke first: it is the half that locks somebody out.
            change.Removed.Count > 0 ? $"revokes {DoorNames(change.PanelId, change.Removed)}" : null,
            change.Added.Count > 0 ? $"opens {DoorNames(change.PanelId, change.Added)}" : null,
        }.Where(part => part is not null)) is { Length: > 0 } text
            ? char.ToUpper(text[0]) + text[1..]
            : "Rewrite the door list",
    };

    /// <summary>Fills the comparison grid and the sentence above it.</summary>
    private void ShowPlan(DoorGroupPlan plan, IReadOnlyList<ApplyOutcome>? outcomes)
    {
        GroupsPlanGrid.ItemsSource = plan.Changes
            .Select(c => new PlanRow(c.PersonName, c.Fob, c.PanelName,
                DoorNames(c.PanelId, c.CurrentDoors), DoorNames(c.PanelId, c.WantedDoors), DescribeChange(c)))
            .ToList();

        var parts = new List<string>();
        bool alarming = false;

        if (outcomes is not null)
        {
            var failed = outcomes.Where(o => !o.Ok).ToList();
            if (failed.Count == 0)
            {
                parts.Add($"Applied {Plural(outcomes.Count, "change", "changes")}; every one was read back from its panel.");
            }
            else
            {
                alarming = true;
                parts.Add($"APPLY INCOMPLETE — {failed.Count} of {Plural(outcomes.Count, "change", "changes")} did not take: " +
                          string.Join("; ", failed.Take(6).Select(o =>
                              $"{o.Change.PersonName} on {o.Change.PanelName}: {Shorten(o.Message)}")) +
                          (failed.Count > 6 ? $"; and {failed.Count - 6} more" : "") + ".");
            }
        }

        if (plan.HasWork)
        {
            var kinds = new List<string>();
            if (plan.Grants > 0)
                kinds.Add($"{Plural(plan.Grants, "fob", "fobs")} to add to a panel");
            if (plan.DoorChanges > 0)
                kinds.Add($"{Plural(plan.DoorChanges, "door list", "door lists")} to change");
            if (plan.Revokes > 0)
                kinds.Add($"{Plural(plan.Revokes, "fob", "fobs")} to turn off on a panel");
            parts.Add((outcomes is null ? "The doors do not match the groups: " : "Still different: ") +
                      string.Join(", ", kinds) + "." +
                      (plan.Lockouts > 0
                          ? $" {Plural(plan.Lockouts, "change revokes", "changes revoke")} a door somebody can open now."
                          : ""));
        }
        else if (outcomes is null)
        {
            parts.Add(plan.InStep == 0
                ? "Nothing to change — nobody who is in a group has a fob on these panels yet."
                : $"The doors match the groups ({Plural(plan.InStep, "fob/panel pair", "fob/panel pairs")} checked).");
        }

        if (plan.UnreadablePanels.Count > 0)
        {
            alarming = true;
            parts.Add($"PARTIAL — could not read {string.Join(", ", plan.UnreadablePanels)}; nothing is written there, " +
                      "and a fob may still open doors on it.");
        }
        if (plan.PanelsNotRead.Count > 0)
        {
            alarming = true;
            parts.Add($"PARTIAL — {string.Join(", ", plan.PanelsNotRead)} " +
                      $"{(plan.PanelsNotRead.Count == 1 ? "has doors in a group but is" : "have doors in a group but are")} " +
                      "not saved on this computer, so those doors are not checked or changed from here.");
        }
        if (plan.PeopleWithoutFob.Count > 0)
            parts.Add($"No fob yet: {string.Join(", ", plan.PeopleWithoutFob.Take(8))}" +
                      (plan.PeopleWithoutFob.Count > 8 ? $" and {plan.PeopleWithoutFob.Count - 8} more" : "") + ".");
        parts.AddRange(plan.Notes.Take(4));
        if (plan.Notes.Count > 4)
            parts.Add($"…and {plan.Notes.Count - 4} more fobs whose end date has passed.");

        SayPlan(string.Join(" ", parts), alarming);
        SetStatus(outcomes is null
            ? plan.HasWork
                ? $"{Plural(plan.Changes.Count, "difference", "differences")} between the groups and the door panels."
                : plan.IsPartial
                    ? "The panels that answered match the groups; not every panel could be read."
                    : "The door panels match the groups."
            : outcomes.All(o => o.Ok)
                ? $"Applied {Plural(outcomes.Count, "change", "changes")} to the door panels; all verified."
                : "Apply incomplete — see the Door groups page.");
    }

    /// <summary>The confirmation: what opens, what closes, and what this cannot promise.</summary>
    private string DescribeApply(DoorGroupPlan plan)
    {
        const int shown = 18;
        var lines = plan.Changes
            .OrderByDescending(c => c.Removed.Count > 0)
            .Take(shown)
            .Select(c => $"  {c.PersonName} (fob {c.Fob}), {c.PanelName}: {DescribeChange(c)}");

        string text =
            $"Make the door panels match the groups — {Plural(plan.Changes.Count, "change", "changes")}?\n\n" +
            string.Join("\n", lines) +
            (plan.Changes.Count > shown
                ? $"\n  …and {plan.Changes.Count - shown} more, all listed on the page behind this box."
                : "");

        if (plan.Lockouts > 0)
            text += $"\n\n{Plural(plan.Lockouts, "change REVOKES", "changes REVOKE")} a door somebody can open now.";
        text += "\n\nThis changes physical door access. Are you sure you want to apply?";

        if (plan.IsPartial)
            text += "\n\nPARTIAL — " +
                    string.Join(", ", plan.UnreadablePanels.Concat(plan.PanelsNotRead)) +
                    " could not be read from this computer and is not part of this; doors there stay as they are.";
        return text;
    }

    /// <summary>
    /// Performs the plan, one connection per panel, each re-identified and every card read back.
    /// </summary>
    /// <remarks>
    /// Same shape as the fob revoke and for the same reasons: the write connection is a second
    /// login, so the panel's identity is checked on it rather than trusted from the read pass;
    /// one panel failing does not stop the others, since each is its own verified address; and
    /// what is reported is what the panel holds afterwards, not what was sent. Runs on a
    /// worker thread because the client's constructor and Dispose both block.
    /// </remarks>
    private static Task<IReadOnlyList<ApplyOutcome>> ApplyGroupPlanAsync(
        PanelConnectionSettings settings, DoorGroupPlan plan, CancellationToken ct) =>
        Task.Run<IReadOnlyList<ApplyOutcome>>(async () =>
        {
            var outcomes = new List<ApplyOutcome>();
            foreach (var onPanel in plan.Changes.GroupBy(c => c.PanelLabel, StringComparer.OrdinalIgnoreCase))
            {
                var pending = onPanel.ToList();
                var entry = settings.Panels.FirstOrDefault(p =>
                    string.Equals(p.Panel.Label, onPanel.Key, StringComparison.OrdinalIgnoreCase));
                if (entry is null)
                {
                    outcomes.AddRange(pending.Select(c => new ApplyOutcome(c, false,
                        "the panel dropped out of the saved list between the read and the write")));
                    continue;
                }

                try
                {
                    ct.ThrowIfCancellationRequested();
                    using var client = settings.Connect(entry);
                    var info = await client.GetDeviceInfoAsync(ct);
                    DeviceIdentityGuard.Ensure(DeviceIdentityGuard.Check(
                        DeviceIdentityGuard.AddressOf(entry.Panel), info,
                        entry.ExpectedSerial, entry.Record?.Name));

                    foreach (var change in onPanel)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            // The plan is as old as the confirmation dialog was open. Ask the
                            // panel once more, on this connection, and write only a card that
                            // is still what was compared (DoorChange.MovedSince).
                            var before = await client.GetCardAsync(change.Fob, ct);
                            if (change.Kind == DoorChangeKind.Revoke && before is not { Valid: true })
                            {
                                outcomes.Add(new ApplyOutcome(change, true, "already off"));
                            }
                            else if (change.MovedSince(before) is { } moved)
                            {
                                outcomes.Add(new ApplyOutcome(change, false, moved));
                            }
                            else if (change.Kind == DoorChangeKind.Revoke)
                            {
                                // By the number exactly as the panel holds it: the site's
                                // copy may carry leading zeros the panel does not.
                                await client.RevokeCardAsync(before!.CardNo, ct);
                                var after = await client.GetCardAsync(change.Fob, ct);
                                bool gone = after is null || !after.Valid;
                                outcomes.Add(new ApplyOutcome(change, gone, gone
                                    ? "verified"
                                    : $"the fob still reads valid (doors {after!.DoorSummary})"));
                            }
                            else
                            {
                                var card = change.Write
                                    ?? throw new NvrException("the plan carries no card to write for this change");
                                await client.UpsertCardAsync(card, ct);
                                var after = await client.GetCardAsync(card.CardNo, ct);
                                bool match = after is { Valid: true } &&
                                             after.Doors.Distinct().Order().SequenceEqual(change.WantedDoors.Order());
                                outcomes.Add(new ApplyOutcome(change, match, match
                                    ? "verified"
                                    : after is null
                                        ? "the panel does not hold the fob after the write"
                                        : $"the panel now reads doors {after.DoorSummary}" +
                                          (after.Valid ? "" : ", not valid")));
                            }
                        }
                        catch (Exception ex) when (ex is NvrException or ArgumentException)
                        {
                            outcomes.Add(new ApplyOutcome(change, false, ex.Message));
                        }
                        pending.Remove(change);
                    }
                }
                catch (Exception ex) when (ex is NvrException or ArgumentException or DeviceIdentityException)
                {
                    // The panel as a whole: could not log in, or is not the controller it was.
                    outcomes.AddRange(pending.Select(c => new ApplyOutcome(c, false, ex.Message)));
                }
            }
            return outcomes;
        }, ct);

    // ----- starting from a site that already has fobs -----

    private async void OnGroupsSuggest(object sender, RoutedEventArgs e) =>
        await RunAccessWorkAsync(SuggestGroupsAsync);

    /// <summary>
    /// Offers one group per set of doors the fobs already hold, with those fob-holders in it —
    /// groups that start out describing the site exactly as it is, so Apply has nothing to do.
    /// </summary>
    /// <remarks>
    /// Only fobs nobody has put in a group are offered: a person who is already managed has
    /// groups that say what they should open, and guessing a second answer from the panels
    /// would only blur it. A fob with no name gets one made from its number ("Fob 12345"),
    /// because a group member has to be somebody; the Person window fixes it later.
    /// </remarks>
    private async Task SuggestGroupsAsync(CancellationToken ct)
    {
        int gen = ++_accessGen;
        await RefreshSiteAsync();
        if (!SiteCanWrite)
        {
            SayPlan(_siteProblem ?? "This computer can look at the site's groups but not change them.", true);
            return;
        }
        if (!TryGetAllPanelSettings(out var settings))
        {
            SayPlan("No door panels are saved on this computer — add one on the Door codes & fobs page first.");
            return;
        }

        IReadOnlyList<(IReadOnlyList<SiteDoorRef> Doors, IReadOnlyList<string> Fobs)> sets;
        try
        {
            SayPlan($"Reading {Plural(settings.Panels.Count, "door panel", "door panels")} …");
            var roster = await ReadRosterAsync(settings, ct);
            if (gen != _accessGen)
                return;
            BindPanelSerials(roster, settings.Panels);
            await RegisterRosterAsync(roster, settings.Panels);
            ShowRoster(roster);
            if (roster.FailedPanels.Any())
            {
                SayPlan("Not every door panel could be read, so the door sets would be incomplete — a group made " +
                        "from half of somebody's doors would take the other half away. Try again when all the " +
                        "panels answer (see the warning on the Door codes & fobs page).", true);
                return;
            }
            sets = DoorGroupPlan.DoorSetsOnPanels(_site, roster, DateTime.Now)
                .Select(set => (set.Doors, Fobs: (IReadOnlyList<string>)set.Fobs
                    .Where(fob => _site.PersonForFob(fob) is not { GroupIds.Count: > 0 })
                    .ToList()))
                .Where(set => set.Fobs.Count > 0)
                .ToList();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (gen == _accessGen)
                SayPlan($"The door panels could not be read: {Shorten(ex.Message)}", true);
            return;
        }

        if (sets.Count == 0)
        {
            SayPlan("Nothing to suggest — every fob on the panels already belongs to somebody in a group, " +
                    "or the panels hold no working fobs.");
            return;
        }
        if (_cleanupStarted)
            return;

        string DoorSetText(IReadOnlyList<SiteDoorRef> doors) => string.Join(" + ", doors
            .GroupBy(d => d.PanelId)
            .Select(g => (_site.Panels.Count > 1 ? (_site.Panel(g.Key)?.DisplayName ?? g.Key) + ": " : "") +
                         string.Join(", ", g.Select(d => d.DoorNo).Order().Select(n => _site.DoorLabel(g.Key, n)))));

        string Who(IReadOnlyList<string> fobs)
        {
            var names = fobs.Select(f => _site.PersonForFob(f)?.Name ?? $"fob {f}").Take(3).ToList();
            return string.Join(", ", names) + (fobs.Count > 3 ? $" +{fobs.Count - 3}" : "");
        }

        var choices = sets
            .Select((set, index) => new Dialogs.Pick<int>(
                $"{Plural(set.Fobs.Count, "fob", "fobs")} open: {DoorSetText(set.Doors)}   ({Who(set.Fobs)})", index))
            .ToList();
        var picked = Dialogs.PickMany(this, "Suggest groups from the panels",
            "Each line is a set of doors that some fobs open today. Pick the ones to turn into groups — each becomes " +
            "a group holding exactly those doors and those people, so nothing changes at the doors. " +
            "Rename the groups afterwards.",
            choices, okText: "Create");
        if (picked is not { Count: > 0 })
        {
            SayPlan("No groups were made.");
            return;
        }

        var chosen = picked.Order().Select(i => sets[i]).ToList();
        bool saved = await ChangeSiteAsync(site =>
        {
            foreach (var set in chosen)
            {
                string baseName = DoorSetText(set.Doors);
                if (baseName.Length > 80)
                    baseName = baseName[..77] + "…";
                string name = baseName;
                for (int n = 2; site.GroupNamed(name) is not null; n++)
                    name = $"{baseName} ({n})";
                string id = SiteData.NewId();
                site = site.WithGroup(new SiteGroup { Id = id, Name = name, Doors = set.Doors });

                foreach (string fob in set.Fobs)
                {
                    if (site.PersonForFob(fob) is null)
                        site = site.WithPerson(new SitePerson
                        {
                            Id = SiteData.NewId(), Name = $"Fob {fob}", Fobs = [fob], Source = "panel",
                        });
                    var person = site.PersonForFob(fob)!;
                    // Somebody with two fobs that open different doors lands in both sets'
                    // groups. Their fobs then want the union, which Compare will show as doors
                    // to add — never as a door to close.
                    if (!person.GroupIds.Contains(id))
                        site = site.WithPerson(person with { GroupIds = person.GroupIds.Append(id).ToList() });
                }
            }
            return site;
        });
        if (!saved)
            return;

        GroupsPlanGrid.ItemsSource = null;
        SayPlan($"{Plural(chosen.Count, "group", "groups")} made from what the panels hold. Rename them (Rename…), " +
                "then press Compare with panels — it should report that the doors match.");
        SetStatus($"{Plural(chosen.Count, "group", "groups")} created from the door panels.");
    }
}
