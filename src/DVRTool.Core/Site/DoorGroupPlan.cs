namespace DVRTool.Core.Site;

/// <summary>What a door-group change does to one fob on one panel.</summary>
public enum DoorChangeKind
{
    /// <summary>The fob is not on the panel (or is revoked there) and the groups give it doors.</summary>
    Grant,
    /// <summary>The fob is active on the panel with a different set of doors.</summary>
    ChangeDoors,
    /// <summary>The fob is active on the panel and no group gives it a door there.</summary>
    Revoke,
}

/// <summary>One write the plan would make: one fob, one panel.</summary>
/// <param name="PanelLabel">The panel as the roster read it (<c>ip[:port]</c>) — what the
/// caller connects to.</param>
/// <param name="PanelName">The panel as people know it.</param>
/// <param name="CurrentDoors">Doors the fob opens there now; empty when it is absent or revoked.</param>
/// <param name="WantedDoors">Doors the person's groups give it there; empty for a revoke.</param>
/// <param name="Write">The card to send for a grant or a door change; null for a revoke.</param>
public sealed record DoorChange(
    string PersonId, string PersonName, string Fob,
    string PanelId, string PanelLabel, string PanelName,
    DoorChangeKind Kind,
    IReadOnlyList<int> CurrentDoors,
    IReadOnlyList<int> WantedDoors,
    AccessCard? Write)
{
    /// <summary>Doors this change opens that were closed.</summary>
    public IReadOnlyList<int> Added => WantedDoors.Except(CurrentDoors).Order().ToList();

    /// <summary>Doors this change closes that were open — the half that locks somebody out.</summary>
    public IReadOnlyList<int> Removed => CurrentDoors.Except(WantedDoors).Order().ToList();

    /// <summary>
    /// Whether the panel still holds what this change was planned against — asked on the write
    /// connection, immediately before the write.
    /// </summary>
    /// <remarks>
    /// A confirmation dialog can sit open for minutes. If somebody revoked the fob from
    /// another computer in that time, writing the planned card would switch it back on; if
    /// they changed its doors or its dates, writing would quietly undo them. A card that
    /// moved is therefore not written at all: the caller reports it and the operator compares
    /// again, against the truth.
    /// </remarks>
    /// <param name="onPanel">The card as the panel holds it now; null when it holds none.</param>
    /// <returns>Null when the change still stands; otherwise why it must not be written.</returns>
    public string? MovedSince(AccessCard? onPanel)
    {
        bool active = onPanel is { Valid: true };
        IReadOnlyList<int> doors = active ? onPanel!.Doors.Distinct().Order().ToList() : [];
        if (!doors.SequenceEqual(CurrentDoors))
            return active
                ? $"this fob's doors on the panel changed after the comparison (it opens {onPanel!.DoorSummary} now) — nothing written, compare again"
                : "this fob was turned off on the panel after the comparison — nothing written, compare again";

        // A door change writes the card back as it was read; had its dates moved since, that
        // would put the old ones back.
        if (Kind == DoorChangeKind.ChangeDoors && Write is { } planned && onPanel is { } held &&
            (held.ValidFrom != planned.ValidFrom || held.ValidUntil != planned.ValidUntil))
            return "this fob's dates on the panel changed after the comparison — nothing written, compare again";
        return null;
    }
}

/// <summary>
/// The difference between what the door groups say and what the panels hold, as the list of
/// card writes that would close it. Pure: both front ends describe and apply the same plan.
/// </summary>
/// <remarks>
/// <para>
/// <b>Only people who are in at least one group are managed.</b> Everybody else — every fob
/// the panels hold that nobody has put in a group — is left exactly as it is, which is what
/// makes it safe to start using groups on a site that was provisioned from iVMS: nothing
/// changes for a person until somebody deliberately puts them in a group. For a person who
/// <em>is</em> in a group, the groups are the whole truth: doors they hold that no group of
/// theirs lists are taken away (<see cref="DoorChange.Removed"/>), on every panel that was read.
/// </para>
/// <para>
/// A panel that could not be read contributes nothing — no grant, no revoke — and is named in
/// <see cref="UnreadablePanels"/>; "in step" is never concluded from a failed read. A fob whose
/// validity window has already ended is reported and left alone: renewing access somebody set
/// to end is a decision, not a side effect of fixing a door list.
/// </para>
/// <para>
/// A new card takes its validity window from the same fob's card on another panel, so one
/// person's fob ends on the same day everywhere — or, for a credential new to every panel (a
/// second fob, a door code), the end date of the person's other credentials, starting now;
/// with none to copy, it runs from now for
/// <see cref="AccessProvisioner.DefaultValidity"/>. An existing card is written back as it was
/// read with only its doors changed.
/// </para>
/// </remarks>
public sealed record DoorGroupPlan
{
    public required IReadOnlyList<DoorChange> Changes { get; init; }

    /// <summary>(fob, panel) pairs that already match their groups.</summary>
    public required int InStep { get; init; }

    /// <summary>Panels whose read failed: nothing is known and nothing is written there.</summary>
    public required IReadOnlyList<string> UnreadablePanels { get; init; }

    /// <summary>Panels a group names that were not part of this read at all.</summary>
    public required IReadOnlyList<string> PanelsNotRead { get; init; }

    /// <summary>Group members with no fob on record: there is nothing to write for them.</summary>
    public required IReadOnlyList<string> PeopleWithoutFob { get; init; }

    /// <summary>Things left alone on purpose, in words (an expired fob, …).</summary>
    public required IReadOnlyList<string> Notes { get; init; }

    public bool HasWork => Changes.Count > 0;

    /// <summary>True when something could not be checked, so "in step" is not the whole story.</summary>
    public bool IsPartial => UnreadablePanels.Count > 0 || PanelsNotRead.Count > 0;

    public int Grants => Changes.Count(c => c.Kind == DoorChangeKind.Grant);
    public int DoorChanges => Changes.Count(c => c.Kind == DoorChangeKind.ChangeDoors);
    public int Revokes => Changes.Count(c => c.Kind == DoorChangeKind.Revoke);

    /// <summary>Changes that close at least one door somebody can open today.</summary>
    public int Lockouts => Changes.Count(c => c.Removed.Count > 0);

    public static DoorGroupPlan For(SiteData site, AccessRoster roster, DateTime now) =>
        For(site, roster, now, onlyPersonId: null);

    /// <summary>
    /// The plan for one person: what saving the Person window would write. The same rules as
    /// the whole-site plan, applied to that person alone — plus, for each fob in
    /// <paramref name="fobsToTurnOff"/> (a fob taken off them, or all of them for "take away
    /// all access"), a revoke on every panel where it still works.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Nobody else's card is ever part of it, so saving one person can never quietly fix (or
    /// break) another's doors; that remains the Door groups page's Apply.
    /// </para>
    /// <para>
    /// <paramref name="replaces"/> (new number → old number, the window's Change…) makes a
    /// changed door code a swap rather than an add and a remove. The new number takes the old
    /// one's dates. For somebody in a group the groups still decide its doors — so a group
    /// ticked or unticked in the same save is honoured; for somebody in no group, whom the
    /// groups do not manage, it is issued on exactly the doors the old number opens, panel by
    /// panel. Those grants come before the old number's revokes, so a write that fails part
    /// way leaves the person with a working code rather than none.
    /// </para>
    /// </remarks>
    public static DoorGroupPlan ForPerson(SiteData site, string personId, IEnumerable<string> fobsToTurnOff,
        AccessRoster roster, DateTime now, IReadOnlyDictionary<string, string>? replaces = null)
    {
        ArgumentNullException.ThrowIfNull(site);
        ArgumentNullException.ThrowIfNull(roster);
        var person = site.Person(personId)
                     ?? throw new SiteDataException("That person is not in the site data.");
        var swaps = NormalizeReplaces(replaces);
        var plan = For(site, roster, now, personId, swaps);

        var off = fobsToTurnOff
            .Select(f => f?.Trim() ?? "")
            .Where(f => f.Length > 0)
            .DistinctBy(AccessRoster.NormalizeCardNo)
            .ToList();

        var changes = plan.Changes.ToList();
        var notes = plan.Notes.ToList();
        if (person.GroupIds.Count == 0 && swaps.Count > 0)
        {
            // A new number that is itself being turned off (take away all access) gets nothing.
            var offKeys = off.Select(AccessRoster.NormalizeCardNo).ToHashSet(StringComparer.Ordinal);
            foreach (string key in swaps.Keys.Where(offKeys.Contains).ToList())
                swaps.Remove(key);
            CopyReplacedDoors(site, person, swaps, roster, now, changes, notes);
        }
        if (off.Count == 0)
            return plan with { Changes = changes, Notes = notes };

        foreach (string fob in off)
        {
            string key = AccessRoster.NormalizeCardNo(fob);
            // A fob still on the person and in a group is the group plan's to decide.
            if (changes.Any(c => AccessRoster.NormalizeCardNo(c.Fob) == key))
                continue;
            foreach (var result in roster.Panels.Where(r => r.Ok))
            {
                var card = result.Cards.FirstOrDefault(c => AccessRoster.NormalizeCardNo(c.CardNo) == key);
                if (card is not { Valid: true })
                    continue;
                var panel = site.FindPanel(result.Serial, result.PanelHost);
                changes.Add(new DoorChange(person.Id, person.Name, fob,
                    panel?.Id ?? result.PanelHost, result.PanelHost, panel?.DisplayName ?? result.PanelHost,
                    DoorChangeKind.Revoke, card.Doors.Distinct().Order().ToList(), [], Write: null));
            }
        }
        return plan with { Changes = changes, Notes = notes };
    }

    /// <summary>new key → old key, both normalized; a number "replacing" itself is dropped.</summary>
    private static Dictionary<string, string> NormalizeReplaces(IReadOnlyDictionary<string, string>? replaces)
    {
        var swaps = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (newFob, oldFob) in replaces ?? new Dictionary<string, string>())
        {
            string n = AccessRoster.NormalizeCardNo(newFob?.Trim() ?? "");
            string o = AccessRoster.NormalizeCardNo(oldFob?.Trim() ?? "");
            if (n.Length > 0 && o.Length > 0 && n != o)
                swaps[n] = o;
        }
        return swaps;
    }

    /// <summary>
    /// For somebody in no group: each new number gets exactly what the number it replaces
    /// opens, panel by panel, with its dates — nothing more, nothing less.
    /// </summary>
    private static void CopyReplacedDoors(SiteData site, SitePerson person, Dictionary<string, string> swaps,
        AccessRoster roster, DateTime now, List<DoorChange> changes, List<string> notes)
    {
        foreach (string fob in person.Fobs)
        {
            string key = AccessRoster.NormalizeCardNo(fob);
            if (!swaps.TryGetValue(key, out string? oldKey))
                continue;
            foreach (var result in roster.Panels.Where(r => r.Ok))
            {
                var old = result.Cards.FirstOrDefault(c => AccessRoster.NormalizeCardNo(c.CardNo) == oldKey);
                if (old is not { Valid: true })
                    continue;
                var panel = site.FindPanel(result.Serial, result.PanelHost);
                string panelId = panel?.Id ?? result.PanelHost;
                string panelName = panel?.DisplayName ?? result.PanelHost;
                if (old.ValidUntil is { } until && until <= now)
                {
                    notes.Add($"{person.Name}'s old number {old.CardNo} on {panelName} ended on {until:yyyy-MM-dd}, " +
                              $"so {fob} was not issued there — change its end date on the panel if it should work.");
                    continue;
                }

                var wanted = old.Doors.Distinct().Order().ToList();
                var card = result.Cards.FirstOrDefault(c => AccessRoster.NormalizeCardNo(c.CardNo) == key);
                bool active = card is { Valid: true };
                IReadOnlyList<int> current = active ? card!.Doors.Distinct().Order().ToList() : [];
                if (active && current.SequenceEqual(wanted))
                    continue;
                var write = (card ?? new AccessCard { CardNo = fob, Type = AccessCardType.Normal, PanelHost = result.PanelHost })
                    with
                    {
                        Valid = true,
                        Doors = wanted,
                        ValidFrom = old.ValidFrom,
                        ValidUntil = old.ValidUntil,
                    };
                changes.Add(new DoorChange(person.Id, person.Name, fob, panelId, result.PanelHost, panelName,
                    active ? DoorChangeKind.ChangeDoors : DoorChangeKind.Grant, current, wanted, write));
            }
        }
    }

    private static DoorGroupPlan For(SiteData site, AccessRoster roster, DateTime now, string? onlyPersonId,
        IReadOnlyDictionary<string, string>? swaps = null)
    {
        ArgumentNullException.ThrowIfNull(site);
        ArgumentNullException.ThrowIfNull(roster);

        // Which site panel each roster result is.
        var read = new Dictionary<string, AccessPanelResult>(StringComparer.Ordinal);
        var unreadable = new List<string>();
        foreach (var result in roster.Panels)
        {
            var panel = site.FindPanel(result.Serial, result.PanelHost);
            if (!result.Ok)
            {
                unreadable.Add(panel?.DisplayName ?? result.PanelHost);
                continue;
            }
            if (panel is not null)
                read[panel.Id] = result;
        }

        IEnumerable<string> groupedPanels = onlyPersonId is null
            ? site.Groups.SelectMany(g => g.Doors).Select(d => d.PanelId)
            : site.Person(onlyPersonId) is { } only
                ? site.DoorsFor(only).Keys
                : Enumerable.Empty<string>();
        var grouped = groupedPanels.Distinct().ToList();
        var notRead = grouped
            .Where(id => !read.ContainsKey(id))
            .Select(id => site.Panel(id)?.DisplayName ?? id)
            .Except(unreadable, StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var changes = new List<DoorChange>();
        var noFob = new List<string>();
        var notes = new List<string>();
        int inStep = 0;

        foreach (var person in site.People.Where(p => p.GroupIds.Count > 0 &&
                                                       (onlyPersonId is null || p.Id == onlyPersonId))
                     .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (person.Fobs.Count == 0)
            {
                noFob.Add(person.Name);
                continue;
            }

            var wantedByPanel = site.DoorsFor(person);
            var personKeys = person.Fobs.Select(AccessRoster.NormalizeCardNo).ToHashSet(StringComparer.Ordinal);
            // A brand-new credential (a second fob, a door code) ends when the person's other
            // credentials do: one person's access has one end date.
            var personWindow = read.Values
                .SelectMany(r => r.Cards)
                .Where(c => c.Valid && personKeys.Contains(AccessRoster.NormalizeCardNo(c.CardNo)) &&
                            c.ValidUntil is { } end && end > now)
                .OrderByDescending(c => c.ValidUntil)
                .FirstOrDefault();
            foreach (string fob in person.Fobs)
            {
                string key = AccessRoster.NormalizeCardNo(fob);
                // A changed number (Change… in the Person window) stands in for the old one: its
                // window is the old number's, and an old number that has ended is not renewed by
                // changing its digits.
                string? oldKey = swaps is not null && swaps.TryGetValue(key, out string? o) ? o : null;
                // The window a brand-new card on another panel should share.
                var sibling = read.Values
                    .SelectMany(r => r.Cards)
                    .FirstOrDefault(c => c.Valid && AccessRoster.NormalizeCardNo(c.CardNo) == key &&
                                         c.ValidUntil is { } end && end > now)
                    ?? (oldKey is null
                        ? null
                        : read.Values
                            .SelectMany(r => r.Cards)
                            .FirstOrDefault(c => c.Valid && AccessRoster.NormalizeCardNo(c.CardNo) == oldKey &&
                                                 c.ValidUntil is { } end && end > now));
                // The same fob, live nowhere, with a window that has already ended somewhere:
                // somebody set this fob to end. Issuing it afresh on a panel that does not
                // hold it would renew, as a side effect, access that was deliberately bounded
                // — and leave it opening one building and not the other.
                var ended = sibling is not null
                    ? null
                    : read.Values
                        .SelectMany(r => r.Cards)
                        .Where(c => c.Valid && (AccessRoster.NormalizeCardNo(c.CardNo) == key ||
                                                AccessRoster.NormalizeCardNo(c.CardNo) == oldKey) &&
                                    c.ValidUntil is { } end && end <= now)
                        .OrderByDescending(c => c.ValidUntil)
                        .FirstOrDefault();

                foreach (var (panelId, result) in read.OrderBy(r => site.Panel(r.Key)?.DisplayName,
                             StringComparer.OrdinalIgnoreCase))
                {
                    var panel = site.Panel(panelId)!;
                    var wanted = wantedByPanel.TryGetValue(panelId, out var doors) ? doors : [];
                    var card = result.Cards.FirstOrDefault(c => AccessRoster.NormalizeCardNo(c.CardNo) == key);
                    bool active = card is { Valid: true };
                    IReadOnlyList<int> current = active ? card!.Doors.Distinct().Order().ToList() : [];

                    if (active && card!.ValidUntil is { } until && until <= now)
                    {
                        if (wanted.Count > 0 || current.Count > 0)
                            notes.Add($"{person.Name}'s fob {fob} on {panel.DisplayName} ended on " +
                                      $"{until:yyyy-MM-dd} and was left alone — it opens nothing until " +
                                      "its end date is changed on the panel.");
                        continue;
                    }

                    if (wanted.Count == 0)
                    {
                        if (current.Count == 0)
                            continue; // not there, not wanted there: nothing to say
                        changes.Add(new DoorChange(person.Id, person.Name, fob, panelId, result.PanelHost,
                            panel.DisplayName, DoorChangeKind.Revoke, current, [], Write: null));
                        continue;
                    }

                    if (active && current.SequenceEqual(wanted))
                    {
                        inStep++;
                        continue;
                    }

                    if (active)
                    {
                        changes.Add(new DoorChange(person.Id, person.Name, fob, panelId, result.PanelHost,
                            panel.DisplayName, DoorChangeKind.ChangeDoors, current, wanted,
                            card! with { Doors = wanted, Valid = true }));
                        continue;
                    }

                    if (ended is not null)
                    {
                        notes.Add($"{person.Name}'s fob {fob} was not issued on {panel.DisplayName}: it " +
                                  $"ended on {ended.ValidUntil:yyyy-MM-dd} on another panel and was left " +
                                  "alone — change its end date on that panel first.");
                        continue;
                    }

                    // Absent, or present but revoked: (re)issue it with a bounded window.
                    var template = sibling ?? personWindow;
                    DateTime from = sibling?.ValidFrom ?? now;
                    DateTime end = template?.ValidUntil ?? now + AccessProvisioner.DefaultValidity;
                    var write = card is null
                        ? new AccessCard
                        {
                            CardNo = fob,
                            Valid = true,
                            Type = AccessCardType.Normal,
                            Doors = wanted,
                            ValidFrom = from,
                            ValidUntil = end,
                            PanelHost = result.PanelHost,
                        }
                        : card with { Valid = true, Doors = wanted, ValidFrom = from, ValidUntil = end };
                    changes.Add(new DoorChange(person.Id, person.Name, fob, panelId, result.PanelHost,
                        panel.DisplayName, DoorChangeKind.Grant, current, wanted, write));
                }
            }
        }

        return new DoorGroupPlan
        {
            Changes = changes,
            InStep = inStep,
            UnreadablePanels = unreadable,
            PanelsNotRead = notRead,
            PeopleWithoutFob = noFob,
            Notes = notes,
        };
    }

    /// <summary>
    /// The groups each fob's doors would amount to if the panels were taken as the truth —
    /// what "Suggest groups from the panels" offers on a site that has never had groups here.
    /// One group per distinct set of doors, largest first, each holding the people (named
    /// fobs only) whose doors are exactly that set.
    /// </summary>
    public static IReadOnlyList<(IReadOnlyList<SiteDoorRef> Doors, IReadOnlyList<string> Fobs)> DoorSetsOnPanels(
        SiteData site, AccessRoster roster, DateTime now)
    {
        var byFob = new Dictionary<string, SortedSet<(string Panel, int Door)>>(StringComparer.Ordinal);
        foreach (var result in roster.Panels.Where(p => p.Ok))
        {
            if (site.FindPanel(result.Serial, result.PanelHost) is not { } panel)
                continue;
            foreach (var card in result.Cards.Where(c => c.Valid && !(c.ValidUntil is { } end && end <= now)))
            {
                string key = AccessRoster.NormalizeCardNo(card.CardNo);
                if (!byFob.TryGetValue(key, out var set))
                    byFob[key] = set = [];
                foreach (int door in card.Doors)
                    set.Add((panel.Id, door));
            }
        }

        return byFob
            .Where(kv => kv.Value.Count > 0)
            .GroupBy(kv => string.Join("|", kv.Value.Select(d => $"{d.Panel}#{d.Door}")), StringComparer.Ordinal)
            .Select(g => (
                Doors: (IReadOnlyList<SiteDoorRef>)g.First().Value.Select(d => new SiteDoorRef(d.Panel, d.Door)).ToList(),
                Fobs: (IReadOnlyList<string>)g.Select(kv => kv.Key).ToList()))
            .OrderByDescending(s => s.Fobs.Count)
            .ToList();
    }
}
