using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DVRTool.Core;
using DVRTool.Core.Site;

namespace DVRTool.App;

/// <summary>
/// One person on the Door codes &amp; fobs page: their name, every fob and door code they carry,
/// and the door groups they are in — opened by double-clicking a line, or by Add person….
/// </summary>
/// <remarks>
/// <para>
/// The window edits a <see cref="PersonEdit"/> and nothing else. Saving hands it to the main
/// window (<c>MainWindow.People.cs</c>), which reads the panels, asks with every door that
/// opens or closes, saves the site data and writes the cards — and the window stays open,
/// edits intact, when the operator says No or something is refused.
/// </para>
/// <para>
/// A fob and a keypad code are the same thing to the panels (a card number), so the list does
/// not ask which one a number is.
/// </para>
/// <para>
/// <b>Change…</b> swaps a number in place — the usual reason to open somebody is a new door
/// code. The new number goes into <see cref="PersonEdit.Replaces"/> and the old one into the
/// turn-off list without asking "turn it off at the doors?", because a changed code that kept
/// the old one working would not be a change; the save then gives the new number the old
/// one's doors and dates (<see cref="DoorGroupPlan.ForPerson"/>).
/// </para>
/// </remarks>
public partial class PersonWindow : Window
{
    /// <summary>One fob or code in the list, with what the last panel read says about it.</summary>
    public sealed record FobItem(string Fob, string Status);

    /// <summary>One group's checkbox.</summary>
    public sealed class GroupItem(string id, string name, string doors, bool isChecked) : INotifyPropertyChanged
    {
        private bool _checked = isChecked;
        public string Id { get; } = id;
        public string Name { get; } = name;
        public string Doors { get; } = doors;

        public bool Checked
        {
            get => _checked;
            set
            {
                if (_checked == value)
                    return;
                _checked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Checked)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly SiteData _site;
    private readonly string _personId;
    private readonly bool _isNew;
    private readonly bool _wasManaged;
    private readonly bool _canWrite;
    private readonly Func<string, string> _fobStatus;
    private readonly Func<Window, PersonEdit, Task<bool>> _save;
    private readonly Func<Window, string, string?, Task<bool>> _remove;
    private readonly ObservableCollection<FobItem> _fobs = [];
    private readonly List<GroupItem> _groups = [];
    private bool _ready; // the constructor's own box fills raise TextChanged before the lists exist
    private readonly HashSet<string> _turnOff = new(StringComparer.Ordinal);
    /// <summary>Numbers changed in place: new number → the number the person had when the window opened.</summary>
    private readonly Dictionary<string, string> _replaces = new(StringComparer.Ordinal);
    /// <summary>The number being changed, while the box above the list holds its new digits.</summary>
    private FobItem? _changing;
    private bool _busy;

    /// <param name="person">The person to edit; null for a new one.</param>
    /// <param name="startFob">For a new person: the fob they were opened from (a line with no name).</param>
    /// <param name="fobStatus">What the last panel read says about a fob, in words.</param>
    /// <param name="save">Saves an edit; true when it was saved and the window can close.</param>
    /// <param name="remove">Removes the person from every door and panel (asks first); true when they were removed.</param>
    /// <param name="canWrite">False shows the person read-only, with <paramref name="readOnlyReason"/>.</param>
    public PersonWindow(SiteData site, SitePerson? person, string? startFob,
        Func<string, string> fobStatus, Func<Window, PersonEdit, Task<bool>> save,
        Func<Window, string, string?, Task<bool>> remove, bool canWrite, string? readOnlyReason)
    {
        InitializeComponent();
        _site = site;
        _isNew = person is null;
        _personId = person?.Id ?? SiteData.NewId();
        _wasManaged = person is { GroupIds.Count: > 0 };
        _canWrite = canWrite;
        _fobStatus = fobStatus;
        _save = save;
        _remove = remove;

        Title = person is null ? "Add person" : person.Name;
        NameBox.Text = person?.Name ?? "";
        foreach (string fob in person?.Fobs ?? (startFob is { Length: > 0 } f ? [f] : []))
            _fobs.Add(new FobItem(fob, fobStatus(fob)));
        FobList.ItemsSource = _fobs;

        _groups.AddRange(site.Groups
            .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new GroupItem(g.Id, g.Name, GroupDoors(site, g),
                person?.GroupIds.Contains(g.Id) ?? false)));
        GroupList.ItemsSource = _groups;

        if (!canWrite)
        {
            foreach (var control in new Control[]
                     { NameBox, NewFobBox, AddFobButton, ChangeFobButton, RemoveFobButton, SaveButton, TakeAwayButton, DeleteButton })
                control.IsEnabled = false;
            GroupList.IsEnabled = false;
            CancelButton.Content = "Close";
            ComplaintText.Text = readOnlyReason ?? "This computer can look at the site's names but not change them.";
        }
        TakeAwayButton.Visibility = _isNew ? Visibility.Collapsed : Visibility.Visible;
        DeleteButton.Visibility = _isNew ? Visibility.Collapsed : Visibility.Visible;

        Loaded += (_, _) =>
        {
            if (_isNew)
                NameBox.Focus();
            else
                NewFobBox.Focus();
        };
        _ready = true;
        Refresh();
    }

    private static string GroupDoors(SiteData site, SiteGroup group)
    {
        if (group.Doors.Count == 0)
            return "opens no doors yet";
        return string.Join(" · ", group.Doors
            .GroupBy(d => d.PanelId)
            .Select(g => $"{site.Panel(g.Key)?.DisplayName ?? g.Key}: " +
                         string.Join(", ", g.OrderBy(d => d.DoorNo).Select(d => site.DoorLabel(g.Key, d.DoorNo))))
            .Order(StringComparer.CurrentCultureIgnoreCase));
    }

    private IReadOnlyList<string> CheckedGroups => _groups.Where(g => g.Checked).Select(g => g.Id).ToList();

    /// <summary>Keeps the explanatory line and the Save button true to what is on screen.</summary>
    private void Refresh()
    {
        if (!_ready)
            return;
        int ticked = _groups.Count(g => g.Checked);
        GroupNote.Text = _site.Groups.Count == 0
            ? "There are no door groups yet — make them on the Door groups page. Until then DVRTool does not change this person's doors."
            : ticked > 0
                ? "Their fobs and codes open exactly the doors of the groups ticked. On Save, any other door they can open is revoked."
                : _wasManaged
                    ? "No group ticked: they would lose all door access, so Save asks whether to delete them. " +
                      "To keep their name and turn their fobs off instead, use Take away all access."
                    : _isNew
                        ? "Tick at least one group — a new person in no group cannot be saved."
                        : "In no group, so DVRTool does not change their doors — a fob or code added here opens nothing. " +
                          "Tick a group to give them doors.";

        if (_canWrite && !_busy)
        {
            string name = NameBox.Text.Trim();
            string? complaint = name.Length == 0 ? "A name is needed." : null;
            ComplaintText.Text = complaint ?? "";
            SaveButton.IsEnabled = complaint is null;
            RemoveFobButton.IsEnabled = FobList.SelectedItem is not null && _changing is null;
            ChangeFobButton.IsEnabled = FobList.SelectedItem is not null && _changing is null;
            AddFobButton.IsEnabled = NewFobBox.Text.Trim().Length > 0;
        }
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e) => Refresh();
    private void OnNewFobChanged(object sender, TextChangedEventArgs e) => Refresh();
    private void OnFobSelected(object sender, SelectionChangedEventArgs e) => Refresh();
    private void OnGroupToggled(object sender, RoutedEventArgs e) => Refresh();

    private void OnNewFobKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _changing is not null)
        {
            e.Handled = true; // Esc here stops the change; it must not close the window.
            StopChange();
            return;
        }
        if (e.Key != Key.Enter)
            return;
        e.Handled = true; // Enter here adds (or changes) the number; it must not press Save.
        OnAddFob(sender, e);
    }

    /// <summary>Why <paramref name="fob"/> cannot go on the list, or null when it can.</summary>
    private string? Unusable(string fob, FobItem? except)
    {
        if (!PersonAccess.IsCredentialNumber(fob))
            return $"“{fob}” is not a fob number or door code — digits only, at most " +
                   $"{PersonAccess.MaxCredentialLength}.";
        string key = AccessRoster.NormalizeCardNo(fob);
        if (_fobs.Any(f => f != except && AccessRoster.NormalizeCardNo(f.Fob) == key))
            return $"{fob} is already on the list.";
        if (_site.PersonForFob(fob) is { } holder && holder.Id != _personId)
            return $"{fob} already belongs to {holder.Name}. Open {holder.Name} and remove it there first.";
        return null;
    }

    private void OnAddFob(object sender, RoutedEventArgs e)
    {
        if (_changing is not null)
        {
            ApplyChange();
            return;
        }
        string fob = NewFobBox.Text.Trim();
        if (fob.Length == 0)
            return;
        if (Unusable(fob, except: null) is { } complaint)
        {
            ComplaintText.Text = complaint;
            return;
        }
        string key = AccessRoster.NormalizeCardNo(fob);
        // Re-adding a number taken off a moment ago: it is theirs again, not to be turned off.
        _turnOff.RemoveWhere(f => AccessRoster.NormalizeCardNo(f) == key);
        _fobs.Add(new FobItem(fob, _fobStatus(fob)));
        NewFobBox.Clear();
        Refresh();
    }

    private void OnFobDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(FobList, e.OriginalSource as DependencyObject) is ListBoxItem
            && ChangeFobButton.IsEnabled)
            OnChangeFob(sender, e);
    }

    /// <summary>Puts the selected number in the box above the list to be retyped.</summary>
    private void OnChangeFob(object sender, RoutedEventArgs e)
    {
        if (FobList.SelectedItem is not FobItem item || _busy || !_canWrite)
            return;
        _changing = item;
        NewFobBox.Text = item.Fob;
        NewFobBox.SelectAll();
        NewFobBox.Focus();
        AddFobButton.Content = "Change";
        StopChangeButton.Visibility = Visibility.Visible;
        FobList.IsEnabled = false;
        ComplaintText.Text = "";
        BusyText.Text = $"Type the new number for {item.Fob} and press Enter (Esc leaves it as it was).";
        Refresh();
    }

    private void OnStopChange(object sender, RoutedEventArgs e) => StopChange();

    private void StopChange()
    {
        var item = _changing;
        _changing = null;
        NewFobBox.Clear();
        AddFobButton.Content = "Add";
        StopChangeButton.Visibility = Visibility.Collapsed;
        FobList.IsEnabled = true;
        BusyText.Text = "";
        if (item is not null && _fobs.Contains(item))
            FobList.SelectedItem = item;
        Refresh();
    }

    /// <summary>
    /// Swaps the number being changed for the one typed. A number changed twice still replaces
    /// the one the person had to begin with, and changing it back undoes the swap.
    /// </summary>
    private void ApplyChange()
    {
        if (_changing is not { } item)
            return;
        string fob = NewFobBox.Text.Trim();
        if (fob.Length == 0 || AccessRoster.NormalizeCardNo(fob) == AccessRoster.NormalizeCardNo(item.Fob))
        {
            StopChange();
            return;
        }
        if (Unusable(fob, except: item) is { } complaint)
        {
            ComplaintText.Text = complaint;
            return;
        }

        string original = _replaces.Remove(item.Fob, out string? first) ? first : item.Fob;
        string originalKey = AccessRoster.NormalizeCardNo(original);
        FobItem changed;
        if (AccessRoster.NormalizeCardNo(fob) == originalKey)
        {
            // Back to the number they had: nothing to swap and nothing to turn off.
            _turnOff.RemoveWhere(f => AccessRoster.NormalizeCardNo(f) == originalKey);
            changed = new FobItem(original, _fobStatus(original));
        }
        else
        {
            _replaces[fob] = original;
            _turnOff.Add(original);
            changed = new FobItem(fob,
                $"Replaces {original} — on Save it gets the same doors, and {original} is turned off.");
        }
        int at = _fobs.IndexOf(item);
        _fobs[at] = changed;
        _changing = changed;
        StopChange();
    }

    private void OnRemoveFob(object sender, RoutedEventArgs e)
    {
        if (FobList.SelectedItem is not FobItem item)
            return;
        string who = NameBox.Text.Trim() is { Length: > 0 } n ? n : "this person";
        // A new number typed over an old one: removing it is removing the old one, which is
        // the number the doors know.
        string? original = _replaces.GetValueOrDefault(item.Fob);
        string asked = original ?? item.Fob;
        var answer = MessageBox.Show(this,
            (original is null
                ? $"Take {item.Fob} off {who}.\n\n"
                : $"Take {item.Fob} (the new number for {original}) off {who}.\n\n") +
            $"Turn {asked} off at the doors as well?\n\n" +
            "Yes — it stops opening every door, on every panel (asked again, with the doors, when you press Save).\n" +
            "No — only the name comes off; whatever the number opens now it keeps opening.\n\n" +
            "To give them a different number instead, press Cancel and use Change….",
            "DVRTool — remove fob or code", MessageBoxButton.YesNoCancel, MessageBoxImage.Question,
            MessageBoxResult.Yes);
        if (answer == MessageBoxResult.Cancel)
            return;
        _replaces.Remove(item.Fob);
        if (answer == MessageBoxResult.Yes)
            _turnOff.Add(asked);
        else
            _turnOff.Remove(asked);
        _fobs.Remove(item);
        Refresh();
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (_changing is not null)
        {
            // Save pressed with a new number typed but not yet taken: take it, or stop and say why.
            ApplyChange();
            if (_changing is not null)
                return;
        }
        // A site with no groups at all still keeps names; the rules below need a group to tick.
        if (!_busy && CheckedGroups.Count == 0 && _site.Groups.Count > 0)
        {
            if (_isNew)
            {
                // Nothing would reach a door panel, so say so and stay here with the work intact.
                MessageBox.Show(this,
                    "You are adding someone, but assigned them no door groups.\n\nPlease select at least one group.",
                    "DVRTool", MessageBoxButton.OK, MessageBoxImage.Information);
                ComplaintText.Text = "No groups selected, nothing to save.";
                return;
            }
            if (_wasManaged)
            {
                // Out of every group means no doors at all, which is a delete: ask it as one.
                await DeleteAsync("There are no groups selected, so this person will lose all door access.");
                return;
            }
        }
        await SaveAsync(new PersonEdit(_personId, _isNew, NameBox.Text.Trim(),
            _fobs.Select(f => f.Fob).ToList(), CheckedGroups, _turnOff.ToList(),
            _replaces.Count > 0 ? new Dictionary<string, string>(_replaces, StringComparer.Ordinal) : null));
    }

    private async void OnTakeAway(object sender, RoutedEventArgs e)
    {
        if (_changing is not null)
            StopChange();
        var fobs = _fobs.Select(f => f.Fob).ToList();
        if (fobs.Count == 0 && _turnOff.Count == 0)
        {
            ComplaintText.Text = "This person has no fob or code to turn off.";
            return;
        }
        // Everything they carry goes off; they stay listed with the numbers, in no group.
        await SaveAsync(new PersonEdit(_personId, _isNew, NameBox.Text.Trim(), fobs, [],
            fobs.Concat(_turnOff).Distinct(StringComparer.Ordinal).ToList()));
    }

    /// <summary>
    /// Removes this person as they are saved — not as edited here: the question names the fobs
    /// the site data holds for them, which are the ones the panels may still honour.
    /// </summary>
    private async void OnDelete(object sender, RoutedEventArgs e) => await DeleteAsync(null);

    /// <param name="lead">Why the question is asked when Delete person… was not what was pressed.</param>
    private async Task DeleteAsync(string? lead)
    {
        if (_busy || _isNew)
            return;
        _busy = true;
        SetEnabled(false);
        ComplaintText.Text = "";
        BusyText.Text = "Removing — the door panels are read before anything changes …";
        bool done = false;
        try
        {
            done = await _remove(this, _personId, lead);
        }
        finally
        {
            _busy = false;
            BusyText.Text = "";
            if (!done)
            {
                SetEnabled(true);
                Refresh();
            }
        }
        if (done)
        {
            DialogResult = true;
            Close();
        }
    }

    private async Task SaveAsync(PersonEdit edit)
    {
        if (_busy)
            return;
        if (edit.Name.Length == 0)
        {
            ComplaintText.Text = "A name is needed.";
            return;
        }
        _busy = true;
        SetEnabled(false);
        ComplaintText.Text = "";
        BusyText.Text = "Saving — the door panels are read before anything changes …";
        bool done = false;
        try
        {
            done = await _save(this, edit);
        }
        finally
        {
            _busy = false;
            BusyText.Text = "";
            if (!done)
            {
                SetEnabled(true);
                Refresh();
            }
        }
        if (done)
        {
            DialogResult = true;
            Close();
        }
    }

    private void SetEnabled(bool on)
    {
        foreach (var control in new Control[]
                 { NameBox, NewFobBox, AddFobButton, ChangeFobButton, RemoveFobButton, SaveButton, TakeAwayButton, DeleteButton, CancelButton })
            control.IsEnabled = on;
        GroupList.IsEnabled = on;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;
        DialogResult = false;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // A save in flight owns panel connections; closing under it would orphan its result.
        if (_busy)
            e.Cancel = true;
        base.OnClosing(e);
    }
}
