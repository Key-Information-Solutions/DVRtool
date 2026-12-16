using System.Text.Json;
using System.Text.Json.Serialization;

namespace DVRTool.Core.Site;

/// <summary>A site-data document that cannot be accepted, in words an operator can act on.</summary>
public sealed class SiteDataException(string message) : Exception(message);

/// <summary>
/// One door controller as the site knows it — never its credentials, which stay on each
/// workstation.
/// </summary>
/// <remarks>
/// <see cref="Id"/> is the controller's serial once any workstation has read it, and the
/// address-derived <c>addr:host[:port]</c> until then. The serial is the durable key because two
/// workstations can reach one controller by different addresses (LAN on site, a forward from
/// outside), and because several controllers can share one address and differ only by port.
/// </remarks>
public sealed record SitePanel
{
    public required string Id { get; init; }
    public string? Serial { get; init; }

    /// <summary>The address it was first seen at (<c>host[:port]</c>). Informational.</summary>
    public string Address { get; init; } = "";

    public string Name { get; init; } = "";
    public string? Model { get; init; }

    /// <summary>How many doors it drives. A DS-K2604 is 4; unknown models default to 4.</summary>
    public int DoorCount { get; init; } = SiteData.DefaultDoorCount;

    [JsonIgnore]
    public string DisplayName => Name.Length > 0 ? Name : Address.Length > 0 ? Address : Id;
}

/// <summary>A name for one door of one panel. A door with no entry is "Door n".</summary>
public sealed record SiteDoor
{
    public required string PanelId { get; init; }
    public required int DoorNo { get; init; }
    public string Name { get; init; } = "";
}

/// <summary>One door of one panel, as a group lists it.</summary>
public sealed record SiteDoorRef(string PanelId, int DoorNo);

/// <summary>A named set of doors — the unit access is handed out in.</summary>
public sealed record SiteGroup
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public IReadOnlyList<SiteDoorRef> Doors { get; init; } = [];
    public string? Notes { get; init; }
}

/// <summary>
/// One person: a name, the fobs they carry and the groups they belong to.
/// </summary>
/// <remarks>
/// The panels store no names (DS-K2604 V2.0 holds a fob number, its doors and a validity
/// window, nothing else), so this record is the only place a name and a fob meet. A person may
/// exist with no fob yet — a group member imported by name whose fob is not known.
/// </remarks>
public sealed record SitePerson
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Organization { get; init; }
    public IReadOnlyList<string> Fobs { get; init; } = [];
    public IReadOnlyList<string> GroupIds { get; init; } = [];

    /// <summary>Where the record came from (<c>ivms-csv</c>, <c>manual</c>, …).</summary>
    public string? Source { get; init; }
}

/// <summary>
/// Everything about a site's door access that the panels themselves cannot hold: who each fob
/// belongs to, what each door is called, and which doors each group opens.
/// </summary>
/// <remarks>
/// <para>
/// One document, held either in a file on this computer or by the on-site server
/// (<c>docs/site-server.md</c>) so that every workstation sees the same names. It is
/// immutable: every change is a pure function returning a new document, which is what lets the
/// local store, the server and the tests share one set of rules, and what makes a server write
/// a read-modify-write that can simply be re-applied when somebody else saved first.
/// </para>
/// <para>
/// It carries no credentials and no card rights. What a fob actually opens is read from the
/// panels every time; this document only says what it <em>should</em> open.
/// </para>
/// </remarks>
public sealed record SiteData
{
    public const int CurrentSchema = 1;
    public const int DefaultDoorCount = 4;

    public int Schema { get; init; } = CurrentSchema;

    /// <summary>Bumped by the store on every accepted write; the optimistic-concurrency token.</summary>
    public long Revision { get; init; }

    public string SiteName { get; init; } = "";
    public DateTime? UpdatedAtUtc { get; init; }
    public string? UpdatedBy { get; init; }

    public IReadOnlyList<SitePanel> Panels { get; init; } = [];
    public IReadOnlyList<SiteDoor> Doors { get; init; } = [];
    public IReadOnlyList<SiteGroup> Groups { get; init; } = [];
    public IReadOnlyList<SitePerson> People { get; init; } = [];

    public static SiteData Empty { get; } = new();

    [JsonIgnore]
    public bool IsEmpty => Panels.Count == 0 && Doors.Count == 0 && Groups.Count == 0 && People.Count == 0;

    public static string NewId() => Guid.NewGuid().ToString("N");

    // ----- panels -----

    /// <summary>The key a panel is filed under: its serial when known, its address otherwise.</summary>
    public static string PanelIdFor(string? serial, string address) =>
        !string.IsNullOrWhiteSpace(serial)
            ? serial.Trim().ToUpperInvariant()
            : AddressId(address);

    private static string AddressId(string address) => "addr:" + address.Trim().ToLowerInvariant();

    public SitePanel? Panel(string panelId) =>
        Panels.FirstOrDefault(p => string.Equals(p.Id, panelId, StringComparison.Ordinal));

    /// <summary>
    /// The panel a workstation means by this serial and address: by serial first, then by the
    /// address placeholder, then by the address a serial-keyed panel was first seen at.
    /// </summary>
    public SitePanel? FindPanel(string? serial, string address)
    {
        if (!string.IsNullOrWhiteSpace(serial) && Panel(PanelIdFor(serial, address)) is { } bySerial)
            return bySerial;
        if (string.IsNullOrWhiteSpace(address))
            return null;
        return Panel(AddressId(address)) ??
               // Only when the caller has no serial of its own: with one, a different panel that
               // happens to sit at this address must not be mistaken for it.
               (string.IsNullOrWhiteSpace(serial)
                   ? Panels.FirstOrDefault(p =>
                       string.Equals(p.Address, address.Trim(), StringComparison.OrdinalIgnoreCase))
                   : null);
    }

    /// <summary>
    /// Records that a panel exists, as a workstation just saw it. Returns this same instance
    /// when nothing new was learned, so a store can skip the write.
    /// </summary>
    /// <remarks>
    /// A panel first listed by address (nobody had read it yet) is re-keyed to its serial the
    /// first time a read supplies one, carrying its door names and group memberships with it.
    /// The address and name already on record are kept: each workstation may reach the panel
    /// differently, and letting the last reader win would rewrite the document on every read.
    /// </remarks>
    public SiteData WithPanelSeen(string? serial, string address, string? name = null,
        string? model = null, int? doorCount = null)
    {
        address = address?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(serial) && address.Length == 0)
            throw new SiteDataException("A panel needs a serial number or an address.");

        string id = PanelIdFor(serial, address);
        var site = this;

        // Promote an address placeholder to the serial key.
        if (!string.IsNullOrWhiteSpace(serial) && address.Length > 0 &&
            site.Panel(AddressId(address)) is { } placeholder)
        {
            site = site.Rekey(placeholder.Id, id, serial.Trim());
        }

        var existing = site.Panel(id) ??
                       (string.IsNullOrWhiteSpace(serial) ? site.FindPanel(null, address) : null);
        if (existing is null)
        {
            return site with
            {
                Panels = site.Panels.Append(new SitePanel
                {
                    Id = id,
                    Serial = string.IsNullOrWhiteSpace(serial) ? null : serial.Trim(),
                    Address = address,
                    Name = name?.Trim() ?? "",
                    Model = Blank(model),
                    DoorCount = ClampDoors(doorCount ?? DefaultDoorCount),
                }).ToList(),
            };
        }

        var updated = existing with
        {
            Address = existing.Address.Length > 0 ? existing.Address : address,
            Name = existing.Name.Length > 0 ? existing.Name : name?.Trim() ?? "",
            Model = existing.Model ?? Blank(model),
            DoorCount = doorCount is int n ? ClampDoors(n) : existing.DoorCount,
        };
        return updated == existing
            ? site
            : site with { Panels = site.Panels.Select(p => p.Id == existing.Id ? updated : p).ToList() };
    }

    /// <summary>Moves everything filed under one panel key to another.</summary>
    private SiteData Rekey(string fromId, string toId, string serial)
    {
        if (fromId == toId)
            return this;
        var old = Panel(fromId)!;
        var target = Panel(toId);

        var panels = Panels.Where(p => p.Id != fromId).ToList();
        if (target is null)
            panels.Add(old with { Id = toId, Serial = serial });
        else if (target.Name.Length == 0 && old.Name.Length > 0)
            panels = panels.Select(p => p.Id == toId ? p with { Name = old.Name } : p).ToList();

        // The serial-keyed panel's own door names win where both named the same door.
        var named = Doors.Where(d => d.PanelId == toId).Select(d => d.DoorNo).ToHashSet();
        var doors = Doors
            .Where(d => d.PanelId != fromId || !named.Contains(d.DoorNo))
            .Select(d => d.PanelId == fromId ? d with { PanelId = toId } : d)
            .ToList();

        var groups = Groups.Select(g => g with
        {
            Doors = g.Doors
                .Select(d => d.PanelId == fromId ? d with { PanelId = toId } : d)
                .Distinct()
                .ToList(),
        }).ToList();

        return this with { Panels = panels, Doors = doors, Groups = groups };
    }

    /// <summary>
    /// Records every panel a roster read answered from, so the door pages know the site's
    /// panels without anybody typing them in. A name is only filled in where there is none,
    /// and the door count only ever grows here (a fob that opens door 6 proves six doors);
    /// the operator's own figure is never lowered by a read.
    /// </summary>
    /// <param name="nameFor">The saved-device name for a roster label, or null.</param>
    public SiteData WithRoster(AccessRoster roster, Func<string, string?>? nameFor = null)
    {
        var site = this;
        foreach (var result in roster.Panels.Where(p => p.Ok))
        {
            int seen = result.Cards.SelectMany(c => c.Doors).DefaultIfEmpty(0).Max();
            var known = site.FindPanel(result.Serial, result.PanelHost);
            int? doors = known is null
                ? Math.Max(DoorCountHint(result.Serial) ?? DefaultDoorCount, seen)
                : seen > known.DoorCount ? seen : null;
            site = site.WithPanelSeen(result.Serial, result.PanelHost, nameFor?.Invoke(result.PanelHost),
                ModelHint(result.Serial), doors);
        }
        return site;
    }

    /// <summary>
    /// Doors a Hikvision controller drives, read off the model number inside its serial
    /// (<c>DS-K2604…</c> is a 4-door). A hint for a first sight, never a reading.
    /// </summary>
    public static int? DoorCountHint(string? serial)
    {
        var m = System.Text.RegularExpressions.Regex.Match(serial ?? "", @"K\d{2}(\d{2})");
        return m.Success && int.TryParse(m.Groups[1].Value, out int doors) && doors is >= 1 and <= 16
            ? doors
            : null;
    }

    private static string? ModelHint(string? serial)
    {
        var m = System.Text.RegularExpressions.Regex.Match(serial ?? "", @"DS-K\d{4}[A-Z0-9]*");
        return m.Success ? m.Value : null;
    }

    public SiteData WithPanelName(string panelId, string name)
    {
        var panel = Panel(panelId) ?? throw new SiteDataException("That panel is not in the site list.");
        name = CheckName(name, "A panel name", allowBlank: true);
        return this with
        {
            Panels = Panels.Select(p => p.Id == panel.Id ? p with { Name = name } : p).ToList(),
        };
    }

    public SiteData WithPanelDoorCount(string panelId, int doorCount)
    {
        var panel = Panel(panelId) ?? throw new SiteDataException("That panel is not in the site list.");
        if (doorCount is < 1 or > MaxDoorsPerPanel)
            throw new SiteDataException($"A panel has between 1 and {MaxDoorsPerPanel} doors.");
        return this with
        {
            Panels = Panels.Select(p => p.Id == panel.Id ? p with { DoorCount = doorCount } : p).ToList(),
        };
    }

    /// <summary>
    /// Removes a panel from the site list together with its door names and its doors in every
    /// group. Nothing is written to the controller.
    /// </summary>
    public SiteData WithoutPanel(string panelId) => this with
    {
        Panels = Panels.Where(p => p.Id != panelId).ToList(),
        Doors = Doors.Where(d => d.PanelId != panelId).ToList(),
        Groups = Groups.Select(g => g with
        {
            Doors = g.Doors.Where(d => d.PanelId != panelId).ToList(),
        }).ToList(),
    };

    // ----- doors -----

    /// <summary>The name given to a door, or null when it has none.</summary>
    public string? DoorName(string panelId, int doorNo) =>
        Doors.FirstOrDefault(d => d.PanelId == panelId && d.DoorNo == doorNo)?.Name is { Length: > 0 } name
            ? name
            : null;

    /// <summary>How a door reads on screen: its name, or "Door n".</summary>
    public string DoorLabel(string panelId, int doorNo) => DoorName(panelId, doorNo) ?? $"Door {doorNo}";

    /// <summary>Names a door; a blank name takes the name away again.</summary>
    public SiteData WithDoorName(string panelId, int doorNo, string name)
    {
        var panel = Panel(panelId) ?? throw new SiteDataException("That panel is not in the site list.");
        if (doorNo < 1 || doorNo > MaxDoorsPerPanel)
            throw new SiteDataException($"Door {doorNo} is not a door number.");
        name = CheckName(name, "A door name", allowBlank: true);

        var others = Doors.Where(d => !(d.PanelId == panel.Id && d.DoorNo == doorNo));
        return this with
        {
            Doors = (name.Length == 0
                    ? others
                    : others.Append(new SiteDoor { PanelId = panel.Id, DoorNo = doorNo, Name = name }))
                .OrderBy(d => d.PanelId, StringComparer.Ordinal).ThenBy(d => d.DoorNo)
                .ToList(),
            // Naming door 6 of a panel recorded as 4-door means the record was wrong.
            Panels = doorNo > panel.DoorCount
                ? Panels.Select(p => p.Id == panel.Id ? p with { DoorCount = doorNo } : p).ToList()
                : Panels,
        };
    }

    // ----- groups -----

    public SiteGroup? Group(string groupId) => Groups.FirstOrDefault(g => g.Id == groupId);

    public SiteGroup? GroupNamed(string name) =>
        Groups.FirstOrDefault(g => string.Equals(g.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Adds a group, or replaces the one with the same id.</summary>
    public SiteData WithGroup(SiteGroup group)
    {
        if (string.IsNullOrWhiteSpace(group.Id))
            throw new SiteDataException("A group needs an id.");
        string name = CheckName(group.Name, "A group name", allowBlank: false);
        if (Groups.Any(g => g.Id != group.Id &&
                            string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new SiteDataException($"There is already a group called “{name}”.");

        var doors = new List<SiteDoorRef>();
        foreach (var door in group.Doors.Distinct())
        {
            if (Panel(door.PanelId) is null)
                throw new SiteDataException($"Group “{name}” lists a door on a panel that is not in the site list.");
            if (door.DoorNo < 1 || door.DoorNo > MaxDoorsPerPanel)
                throw new SiteDataException($"Group “{name}” lists door {door.DoorNo}, which is not a door number.");
            doors.Add(door);
        }

        var clean = group with
        {
            Name = name,
            Notes = Blank(group.Notes),
            Doors = doors.OrderBy(d => d.PanelId, StringComparer.Ordinal).ThenBy(d => d.DoorNo).ToList(),
        };
        return this with
        {
            Groups = (Group(group.Id) is null
                    ? Groups.Append(clean)
                    : Groups.Select(g => g.Id == group.Id ? clean : g))
                .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                .ToList(),
        };
    }

    /// <summary>Deletes a group and takes everybody out of it.</summary>
    public SiteData WithoutGroup(string groupId) => this with
    {
        Groups = Groups.Where(g => g.Id != groupId).ToList(),
        People = People.Select(p => p.GroupIds.Contains(groupId)
            ? p with { GroupIds = p.GroupIds.Where(id => id != groupId).ToList() }
            : p).ToList(),
    };

    public IReadOnlyList<SitePerson> MembersOf(string groupId) =>
        People.Where(p => p.GroupIds.Contains(groupId)).ToList();

    // ----- people -----

    public SitePerson? Person(string personId) => People.FirstOrDefault(p => p.Id == personId);

    /// <summary>Whoever carries this fob, matching leading-zero variants as the panels do.</summary>
    public SitePerson? PersonForFob(string fob)
    {
        string key = AccessRoster.NormalizeCardNo(fob);
        return key.Length == 0
            ? null
            : People.FirstOrDefault(p => p.Fobs.Any(f => AccessRoster.NormalizeCardNo(f) == key));
    }

    /// <summary>
    /// Everybody whose name is this one once case, spaces and punctuation are set aside
    /// (“Ada.Example” is “Ada Example”) — the comparison every import already makes.
    /// </summary>
    public IReadOnlyList<SitePerson> PeopleNamed(string name, string? exceptId = null)
    {
        string key = IdentityMap.NormalizeName(name);
        return key.Length == 0
            ? []
            : People.Where(p => p.Id != exceptId && IdentityMap.NormalizeName(p.Name) == key).ToList();
    }

    /// <summary>Adds a person, or replaces the one with the same id.</summary>
    /// <exception cref="SiteDataException">
    /// The name is blank, or one of the fobs already belongs to somebody else — a fob opens
    /// doors for whoever holds it, so the document never lets two people claim one.
    /// </exception>
    public SiteData WithPerson(SitePerson person)
    {
        if (string.IsNullOrWhiteSpace(person.Id))
            throw new SiteDataException("A person needs an id.");
        string name = CheckName(person.Name, "A person's name", allowBlank: false);

        var fobs = new List<string>();
        foreach (string raw in person.Fobs)
        {
            string fob = raw?.Trim() ?? "";
            if (fob.Length == 0)
                continue;
            if (fob.Length > 32)
                throw new SiteDataException($"“{fob}” is too long to be a fob number.");
            string key = AccessRoster.NormalizeCardNo(fob);
            if (fobs.Any(f => AccessRoster.NormalizeCardNo(f) == key))
                continue;
            if (PersonForFob(fob) is { } holder && holder.Id != person.Id)
                throw new SiteDataException($"Fob {fob} already belongs to {holder.Name}.");
            fobs.Add(fob);
        }
        if (fobs.Count > MaxFobsPerPerson)
            throw new SiteDataException($"A person can hold at most {MaxFobsPerPerson} fobs.");

        var clean = person with
        {
            Name = name,
            Organization = Blank(person.Organization),
            Source = Blank(person.Source),
            Fobs = fobs,
            GroupIds = person.GroupIds.Distinct().Where(id => Group(id) is not null).ToList(),
        };
        return this with
        {
            People = (Person(person.Id) is null
                    ? People.Append(clean)
                    : People.Select(p => p.Id == person.Id ? clean : p))
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList(),
        };
    }

    public SiteData WithoutPerson(string personId) =>
        this with { People = People.Where(p => p.Id != personId).ToList() };

    /// <summary>
    /// Forgets a fob. Somebody left with no fob and no group has nothing left to say, and goes
    /// too; a group member keeps their place for the replacement fob.
    /// </summary>
    /// <summary>
    /// What the site data must look like once a fob has been revoked at the panels.
    /// </summary>
    /// <remarks>
    /// A fob that belongs to somebody in a door group comes off their name: door groups would
    /// otherwise see a member's fob holding no doors and hand them straight back on the next
    /// Apply. Anybody else's name is left alone — a revoked fob nobody manages is still worth
    /// being able to put a name to.
    /// </remarks>
    /// <param name="holder">The group member the fob was taken off, or null when nothing changed.</param>
    public SiteData WithFobRevoked(string fob, out SitePerson? holder)
    {
        holder = PersonForFob(fob) is { GroupIds.Count: > 0 } member ? member : null;
        return holder is null ? this : WithoutFob(fob);
    }

    public SiteData WithoutFob(string fob)
    {
        var holder = PersonForFob(fob);
        if (holder is null)
            return this;
        string key = AccessRoster.NormalizeCardNo(fob);
        var remaining = holder.Fobs.Where(f => AccessRoster.NormalizeCardNo(f) != key).ToList();
        if (remaining.Count == 0 && holder.GroupIds.Count == 0)
            return WithoutPerson(holder.Id);
        return this with
        {
            People = People.Select(p => p.Id == holder.Id ? p with { Fobs = remaining } : p).ToList(),
        };
    }

    /// <summary>
    /// Gives a fob a name: renames whoever holds it, or hands it to the one person already
    /// called that, or creates the person.
    /// </summary>
    /// <remarks>
    /// This is the import rule, and the one a typed name follows too. Matching an existing
    /// person by name is what lets someone carry a second fob without becoming two people —
    /// and it is only done when exactly one person has that name, since handing a fob to the
    /// wrong one of two namesakes would give it their groups.
    /// </remarks>
    public SiteData WithFobName(string fob, string name, string? organization = null,
        string? source = null)
    {
        fob = fob?.Trim() ?? "";
        if (fob.Length == 0)
            throw new SiteDataException("A fob number is required.");
        name = CheckName(name, "A person's name", allowBlank: false);

        if (PersonForFob(fob) is { } holder)
        {
            // Renaming to a name somebody else already has would not merge them; it leaves two
            // people of one name, which every name lookup treats as ambiguous — the safe result.
            return WithPerson(holder with
            {
                Name = name,
                Organization = Blank(organization) ?? holder.Organization,
                Source = Blank(source) ?? holder.Source,
            });
        }

        string key = IdentityMap.NormalizeName(name);
        var namesakes = People.Where(p => IdentityMap.NormalizeName(p.Name) == key).ToList();
        if (namesakes.Count == 1)
        {
            var person = namesakes[0];
            return WithPerson(person with
            {
                Fobs = person.Fobs.Append(fob).ToList(),
                Organization = person.Organization ?? Blank(organization),
            });
        }

        return WithPerson(new SitePerson
        {
            Id = NewId(),
            Name = name,
            Organization = Blank(organization),
            Fobs = [fob],
            Source = Blank(source) ?? "manual",
        });
    }

    /// <summary>Merges an imported fob → name map in; the import wins on a fob it names.</summary>
    public SiteData WithIdentities(IdentityMap map)
    {
        var site = this;
        foreach (var identity in map.Identities)
        {
            if (string.IsNullOrWhiteSpace(identity.Fob) || string.IsNullOrWhiteSpace(identity.Name))
                continue;
            site = site.WithFobName(identity.Fob, Truncate(identity.Name), identity.Organization,
                identity.Source);
        }
        return site;
    }

    /// <summary>The fob → name view the roster, the revoke plan and the CLI already speak.</summary>
    public IdentityMap ToIdentityMap(string source = "site") => IdentityMap.Build(
        People.SelectMany(p => p.Fobs.Select(fob => new CardholderIdentity
        {
            Fob = fob,
            Name = p.Name,
            Organization = p.Organization,
            Source = p.Source ?? source,
        })),
        source, UpdatedAtUtc);

    /// <summary>
    /// The doors a person's groups add up to, per panel: on each panel, every door any of
    /// their groups opens there.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<int>> DoorsFor(SitePerson person)
    {
        var byPanel = new Dictionary<string, SortedSet<int>>(StringComparer.Ordinal);
        foreach (string groupId in person.GroupIds)
        {
            if (Group(groupId) is not { } group)
                continue;
            foreach (var door in group.Doors)
            {
                if (!byPanel.TryGetValue(door.PanelId, out var doors))
                    byPanel[door.PanelId] = doors = [];
                doors.Add(door.DoorNo);
            }
        }
        return byPanel.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<int>)kv.Value.ToList(),
            StringComparer.Ordinal);
    }

    // ----- merging two documents -----

    /// <summary>
    /// Folds another document into this one without overwriting anything this one already
    /// says: missing panels, door names, groups and people are added, and a person found here
    /// gains the other's fobs and groups.
    /// </summary>
    /// <remarks>
    /// The first-connection case: one workstation has been holding the names, the server is
    /// new, and neither copy should be lost. This document wins every disagreement.
    /// </remarks>
    public SiteData MergedWith(SiteData other)
    {
        var site = this;
        var panelIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var panel in other.Panels)
        {
            bool known = site.FindPanel(panel.Serial, panel.Address) is not null;
            site = site.WithPanelSeen(panel.Serial, panel.Address, panel.Name, panel.Model,
                known ? null : panel.DoorCount);
            panelIds[panel.Id] = site.FindPanel(panel.Serial, panel.Address)!.Id;
        }

        foreach (var door in other.Doors)
        {
            if (panelIds.TryGetValue(door.PanelId, out string? id) && site.DoorName(id, door.DoorNo) is null)
                site = site.WithDoorName(id, door.DoorNo, door.Name);
        }

        var groupIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in other.Groups)
        {
            if (site.GroupNamed(group.Name) is { } mine)
            {
                groupIds[group.Id] = mine.Id;
                continue;
            }
            var added = group with
            {
                Id = site.Group(group.Id) is null ? group.Id : NewId(),
                Doors = group.Doors
                    .Where(d => panelIds.ContainsKey(d.PanelId))
                    .Select(d => d with { PanelId = panelIds[d.PanelId] })
                    .ToList(),
            };
            site = site.WithGroup(added);
            groupIds[group.Id] = added.Id;
        }

        foreach (var person in other.People)
        {
            var groups = person.GroupIds.Where(groupIds.ContainsKey).Select(id => groupIds[id]).ToList();
            var mine = person.Fobs.Select(site.PersonForFob).FirstOrDefault(p => p is not null);
            if (mine is null)
            {
                string key = IdentityMap.NormalizeName(person.Name);
                var namesakes = site.People.Where(p => IdentityMap.NormalizeName(p.Name) == key).ToList();
                mine = namesakes.Count == 1 ? namesakes[0] : null;
            }

            // A fob somebody else already holds here stays with them.
            var freeFobs = person.Fobs
                .Where(f => site.PersonForFob(f) is not { } holder || holder.Id == mine?.Id)
                .ToList();
            site = mine is null
                ? site.WithPerson(person with
                {
                    Id = site.Person(person.Id) is null ? person.Id : NewId(),
                    Fobs = freeFobs,
                    GroupIds = groups,
                })
                : site.WithPerson(mine with
                {
                    Fobs = mine.Fobs.Concat(freeFobs).ToList(),
                    GroupIds = mine.GroupIds.Concat(groups).Distinct().ToList(),
                    Organization = mine.Organization ?? person.Organization,
                });
        }
        return site;
    }

    // ----- validation -----

    public const int MaxNameLength = 120;
    public const int MaxDoorsPerPanel = 64;
    public const int MaxFobsPerPerson = 16;
    public const int MaxPanels = 500;
    public const int MaxGroups = 2000;
    public const int MaxPeople = 50000;

    /// <summary>
    /// Checks a whole document for the things a hand-edited file or a hostile client could get
    /// wrong, and throws on the first. The server runs this on every write.
    /// </summary>
    public SiteData Validated()
    {
        if (Schema != CurrentSchema)
            throw new SiteDataException(
                $"This site data is format {Schema}; this DVRTool understands format {CurrentSchema}. Update DVRTool.");
        if (Panels.Count > MaxPanels || Groups.Count > MaxGroups || People.Count > MaxPeople ||
            Doors.Count > MaxPanels * MaxDoorsPerPanel)
            throw new SiteDataException("The site data is larger than DVRTool accepts.");
        CheckName(SiteName, "The site name", allowBlank: true);

        var panelIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var panel in Panels)
        {
            if (string.IsNullOrWhiteSpace(panel.Id) || panel.Id.Length > 80 || !panelIds.Add(panel.Id))
                throw new SiteDataException("The site data has a panel with a blank or repeated id.");
            CheckName(panel.Name, "A panel name", allowBlank: true);
            if (panel.DoorCount is < 1 or > MaxDoorsPerPanel || panel.Address.Length > 260)
                throw new SiteDataException($"Panel {panel.DisplayName} is not valid.");
        }

        var doorKeys = new HashSet<(string, int)>();
        foreach (var door in Doors)
        {
            if (!panelIds.Contains(door.PanelId) || door.DoorNo < 1 || door.DoorNo > MaxDoorsPerPanel ||
                !doorKeys.Add((door.PanelId, door.DoorNo)))
                throw new SiteDataException("The site data names a door twice, or on a panel it does not list.");
            CheckName(door.Name, "A door name", allowBlank: false);
        }

        var groupIds = new HashSet<string>(StringComparer.Ordinal);
        var groupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in Groups)
        {
            if (string.IsNullOrWhiteSpace(group.Id) || group.Id.Length > 80 || !groupIds.Add(group.Id))
                throw new SiteDataException("The site data has a group with a blank or repeated id.");
            if (!groupNames.Add(CheckName(group.Name, "A group name", allowBlank: false)))
                throw new SiteDataException($"The site data has two groups called “{group.Name}”.");
            if (group.Doors.Any(d => !panelIds.Contains(d.PanelId) || d.DoorNo < 1 || d.DoorNo > MaxDoorsPerPanel))
                throw new SiteDataException($"Group “{group.Name}” lists a door that does not exist.");
            if ((group.Notes?.Length ?? 0) > 2000)
                throw new SiteDataException($"Group “{group.Name}” has notes that are too long.");
        }

        var personIds = new HashSet<string>(StringComparer.Ordinal);
        var fobs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var person in People)
        {
            if (string.IsNullOrWhiteSpace(person.Id) || person.Id.Length > 80 || !personIds.Add(person.Id))
                throw new SiteDataException("The site data has a person with a blank or repeated id.");
            CheckName(person.Name, "A person's name", allowBlank: false);
            if (person.Fobs.Count > MaxFobsPerPerson || (person.Organization?.Length ?? 0) > MaxNameLength)
                throw new SiteDataException($"{person.Name} is not valid.");
            foreach (string fob in person.Fobs)
            {
                if (string.IsNullOrWhiteSpace(fob) || fob.Length > 32 ||
                    !fobs.Add(AccessRoster.NormalizeCardNo(fob)))
                    throw new SiteDataException($"Fob {fob} is blank, too long, or listed for two people.");
            }
            if (person.GroupIds.Any(id => !groupIds.Contains(id)))
                throw new SiteDataException($"{person.Name} is in a group that does not exist.");
        }
        return this;
    }

    private static string CheckName(string? name, string what, bool allowBlank)
    {
        name = name?.Trim() ?? "";
        if (name.Length == 0 && !allowBlank)
            throw new SiteDataException($"{what} cannot be blank.");
        if (name.Length > MaxNameLength)
            throw new SiteDataException($"{what} can be at most {MaxNameLength} characters.");
        if (name.Any(char.IsControl))
            throw new SiteDataException($"{what} contains a character that cannot be shown.");
        return name;
    }

    private static string Truncate(string name)
    {
        name = new string(name.Trim().Where(c => !char.IsControl(c)).ToArray());
        return name.Length <= MaxNameLength ? name : name[..MaxNameLength];
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static int ClampDoors(int n) => Math.Clamp(n, 1, MaxDoorsPerPanel);
}

/// <summary>The one JSON shape site data travels and rests in.</summary>
public static class SiteJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(SiteData data) => JsonSerializer.Serialize(data, Options);

    /// <summary>
    /// A list written as <c>null</c> reads back as null, not empty, and every rule in
    /// <see cref="SiteData"/> assumes lists exist — so a hand-edited or hostile document is
    /// straightened out here, once, before anything walks it.
    /// </summary>
    private static SiteData WithoutNulls(SiteData data) => data with
    {
        SiteName = data.SiteName ?? "",
        Panels = (data.Panels ?? []).Where(p => p is not null)
            .Select(p => p with { Address = p.Address ?? "", Name = p.Name ?? "" }).ToList(),
        Doors = (data.Doors ?? []).Where(d => d is not null)
            .Select(d => d with { Name = d.Name ?? "" }).ToList(),
        Groups = (data.Groups ?? []).Where(g => g is not null)
            .Select(g => g with { Doors = (g.Doors ?? []).Where(d => d is not null).ToList() }).ToList(),
        People = (data.People ?? []).Where(p => p is not null)
            .Select(p => p with
            {
                Fobs = (p.Fobs ?? []).Where(f => f is not null).ToList(),
                GroupIds = (p.GroupIds ?? []).Where(g => g is not null).ToList(),
            }).ToList(),
    };

    /// <exception cref="SiteDataException">The text is not a site-data document.</exception>
    public static SiteData Deserialize(string json)
    {
        try
        {
            var data = JsonSerializer.Deserialize<SiteData>(json, Options)
                       ?? throw new SiteDataException("The site data is empty.");
            return WithoutNulls(data);
        }
        catch (JsonException ex)
        {
            throw new SiteDataException($"The site data is not valid JSON: {ex.Message}");
        }
    }
}
