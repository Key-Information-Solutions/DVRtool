namespace DVRTool.Core.Site;

/// <summary>
/// What the Person window asks to be saved: one person's whole record as the operator left
/// it, plus the fobs that should stop working at the doors.
/// </summary>
/// <param name="PersonId">The person being edited, or the id picked for a new one. A new person's id
/// is picked once, when the window opens, so the edit re-applies to a fresher copy of the site
/// data (a save that lost a race) as the same person rather than a second one.</param>
/// <param name="IsNew">True when the person did not exist when the window opened.</param>
/// <param name="Fobs">Every fob and door code they hold after the edit, in the order shown.</param>
/// <param name="GroupIds">Every door group they are in after the edit.</param>
/// <param name="FobsToTurnOff">Fobs to revoke on every panel: ones taken off this person with
/// "turn it off" chosen, or all of them for "take away all access". A fob may be in both this
/// and <paramref name="Fobs"/> — then it stays on their name, switched off.</param>
/// <param name="Replaces">Numbers changed in place (the window's Change…): new number → the
/// number it replaces. The old number belongs in <paramref name="FobsToTurnOff"/>; the new one
/// takes the old one's dates and, for somebody in no group, its doors on every panel
/// (<see cref="DoorGroupPlan.ForPerson"/>).</param>
public sealed record PersonEdit(
    string PersonId,
    bool IsNew,
    string Name,
    IReadOnlyList<string> Fobs,
    IReadOnlyList<string> GroupIds,
    IReadOnlyList<string> FobsToTurnOff,
    IReadOnlyDictionary<string, string>? Replaces = null)
{
    /// <summary>
    /// The site data with this edit in it.
    /// </summary>
    /// <remarks>
    /// Pure, and safe to apply to a copy newer than the one the window was opened on: a group
    /// deleted elsewhere in the meantime simply drops out, while a person deleted elsewhere,
    /// or a fob somebody else has claimed in the meantime, is refused in words rather than
    /// overwritten.
    /// </remarks>
    /// <exception cref="SiteDataException">The edit cannot be saved as it stands.</exception>
    public SiteData ApplyTo(SiteData site)
    {
        ArgumentNullException.ThrowIfNull(site);
        var existing = site.Person(PersonId);
        if (existing is null && !IsNew)
            throw new SiteDataException($"{Name} is no longer in the site data — they were removed on another computer.");

        foreach (string fob in Fobs)
        {
            string trimmed = fob?.Trim() ?? "";
            if (!PersonAccess.IsCredentialNumber(trimmed))
                throw new SiteDataException(
                    $"“{trimmed}” is not a fob number or door code — digits only, at most {PersonAccess.MaxCredentialLength}.");
        }

        var person = (existing ?? new SitePerson { Id = PersonId, Name = Name, Source = "manual" }) with
        {
            Name = Name,
            Fobs = Fobs,
            GroupIds = GroupIds,
        };
        return site.WithPerson(person);
    }
}

/// <summary>One line of the people list: a person, or a fob nobody has put a name to.</summary>
/// <param name="PersonId">Null for a fob with no name.</param>
/// <param name="Fobs">Every fob and code the line covers, as the panels spell them where they hold them.</param>
/// <param name="Doors">What they open now, panel by panel (“Front: Door 1, Back door · Warehouse: Door 1”).</param>
/// <param name="Works">“yes”, “partly”, “no — turned off”, “ended”, “not on a panel”, or blank before a read.</param>
/// <param name="Until">The earliest end date among the fobs that work, or blank.</param>
public sealed record PersonRow(
    string? PersonId,
    string Name,
    IReadOnlyList<string> Fobs,
    string Groups,
    string Doors,
    string Works,
    string Until)
{
    public string FobsText => string.Join(", ", Fobs);

    public bool Matches(string needle) =>
        needle.Length == 0 ||
        new[] { Name, FobsText, Groups, Doors }.Any(t => t.Contains(needle, StringComparison.CurrentCultureIgnoreCase));
}

/// <summary>
/// The person-centric view of a site's door access: one line per person with every fob they
/// carry, rather than one line per fob per panel. Pure, so the GUI list and the tests agree.
/// </summary>
public static class PersonAccess
{
    public const int MaxCredentialLength = 20;

    /// <summary>
    /// Whether text can be a fob number or a door code. The panels hold either as the same
    /// thing — a card number of ASCII digits — so a four-digit keypad code and a ten-digit fob
    /// are both just numbers here; leading zeros are kept as typed.
    /// </summary>
    public static bool IsCredentialNumber(string text) =>
        text.Length is > 0 and <= MaxCredentialLength && text.All(char.IsAsciiDigit);

    /// <summary>
    /// The lines of the people list.
    /// </summary>
    /// <param name="roster">The last panel read, or null before any read: people are then listed from
    /// the site data alone, with nothing said about their doors.</param>
    /// <param name="includeInactive">Also list people with no group and no fob on any panel read —
    /// leavers an iVMS import brought along, mostly.</param>
    public static IReadOnlyList<PersonRow> Rows(SiteData site, AccessRoster? roster, DateTime now,
        bool includeInactive = false)
    {
        ArgumentNullException.ThrowIfNull(site);
        var entries = roster?.Entries.ToDictionary(e => AccessRoster.NormalizeCardNo(e.CardNo), StringComparer.Ordinal)
                      ?? new Dictionary<string, RosterEntry>(StringComparer.Ordinal);
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<PersonRow>();

        foreach (var person in site.People)
        {
            var mine = new List<(string Fob, RosterEntry? Entry)>();
            foreach (string fob in person.Fobs)
            {
                string key = AccessRoster.NormalizeCardNo(fob);
                claimed.Add(key);
                mine.Add((fob, entries.GetValueOrDefault(key)));
            }

            bool onPanels = mine.Any(m => m.Entry is not null);
            if (!includeInactive && roster is not null && !onPanels && person.GroupIds.Count == 0)
                continue;
            if (!includeInactive && roster is null && person.Fobs.Count == 0 && person.GroupIds.Count == 0)
                continue;

            string groups = string.Join(", ", person.GroupIds
                .Select(id => site.Group(id)?.Name)
                .OfType<string>()
                .Order(StringComparer.CurrentCultureIgnoreCase));
            rows.Add(Row(site, roster, now, person.Id, person.Name, mine, groups));
        }

        if (roster is not null)
        {
            foreach (var entry in roster.Entries)
            {
                if (claimed.Contains(AccessRoster.NormalizeCardNo(entry.CardNo)))
                    continue;
                rows.Add(Row(site, roster, now, null, "", [(entry.CardNo, entry)], ""));
            }
        }

        return rows
            .OrderBy(r => r.Name.Length == 0) // people first, unnamed fobs after
            .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(r => r.FobsText, StringComparer.Ordinal)
            .ToList();
    }

    private static PersonRow Row(SiteData site, AccessRoster? roster, DateTime now, string? personId,
        string name, IReadOnlyList<(string Fob, RosterEntry? Entry)> fobs, string groups)
    {
        // The fob as the panel spells it where a panel holds it; as recorded otherwise.
        var shown = fobs.Select(f => f.Entry?.CardNo ?? f.Fob).ToList();
        if (roster is null)
            return new PersonRow(personId, name, shown, groups, "", "", "");

        var presences = fobs.Where(f => f.Entry is not null).SelectMany(f => f.Entry!.Presence).ToList();
        bool Live(PanelPresence p) => p.Valid && !(p.ValidUntil is { } end && end <= now);
        var live = presences.Where(Live).ToList();

        // Union per panel: a person-centric line says what the person can open, whichever of
        // their fobs does it.
        var byPanel = live
            .GroupBy(p => p.PanelHost, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                string? serial = roster.Panels.FirstOrDefault(r =>
                    string.Equals(r.PanelHost, g.Key, StringComparison.OrdinalIgnoreCase))?.Serial;
                var panel = site.FindPanel(serial, g.Key);
                var doors = g.SelectMany(p => p.Doors).Distinct().Order().ToList();
                string label = panel?.DisplayName ?? g.Key;
                string list = doors.Count == 0
                    ? "no doors"
                    : string.Join(", ", doors.Select(d => panel is null ? $"Door {d}" : site.DoorLabel(panel.Id, d)));
                return (label, list);
            })
            .OrderBy(p => p.label, StringComparer.CurrentCultureIgnoreCase)
            .Select(p => $"{p.label}: {p.list}");
        string doorsText = string.Join(" · ", byPanel);

        string works;
        if (presences.Count == 0)
            works = "not on a panel";
        else if (live.Count == 0)
            works = presences.Any(p => p.Valid) ? "ended" : "no — turned off";
        else
        {
            // "partly": one of their fobs works and another, on a panel that holds it, does not —
            // worth a look (a lost fob turned off is fine; a new one never issued is not).
            bool someFobDead = fobs.Any(f => f.Entry is { } e && !e.Presence.Any(Live));
            works = someFobDead ? "partly" : "yes";
        }

        string until = live.Select(p => p.ValidUntil).OfType<DateTime>().DefaultIfEmpty().Min() is { } first &&
                       first != default
            ? first.ToString("yyyy-MM-dd")
            : "";
        return new PersonRow(personId, name, shown, groups, doorsText, works, until);
    }
}
