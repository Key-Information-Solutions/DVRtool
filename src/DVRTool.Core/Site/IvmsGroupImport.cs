using System.Text.RegularExpressions;

namespace DVRTool.Core.Site;

/// <summary>One policy member the import did not put in a group, and why.</summary>
public sealed record GroupImportSkip(string Group, string Member, string Reason);

/// <summary>What <see cref="IvmsGroupImport.Apply"/> made of an iVMS policy.</summary>
public sealed record GroupImportResult
{
    /// <summary>The site data with the groups, door names and memberships in it.</summary>
    public required SiteData Site { get; init; }

    /// <summary>Per imported group: its name in DVRTool, the doors and the members put in it.</summary>
    public required IReadOnlyList<(string Name, string? RenamedFrom, int Doors, int Members, bool Existed)> Groups { get; init; }

    /// <summary>Policy members left out of their group — nobody is put in a group by guesswork.</summary>
    public required IReadOnlyList<GroupImportSkip> Skipped { get; init; }

    /// <summary>Door names written (only where the site data had none).</summary>
    public required int DoorsNamed { get; init; }

    /// <summary>
    /// What Apply to panels would do with the imported groups, against the same panel read.
    /// A faithful import is one where this is (nearly) empty.
    /// </summary>
    public required DoorGroupPlan Plan { get; init; }
}

/// <summary>
/// Turns the iVMS-extracted access policy (<c>access-control-policy.json</c>, the groups, their
/// doors and their members) into DVRTool door groups in the site data. Pure: the caller reads
/// the panels and saves the result.
/// </summary>
/// <remarks>
/// <para>
/// The policy is a snapshot that people have been editing by hand and by script since, and
/// it is known to keep members who have left (the offboarder never pruned it). A door group
/// member is <em>managed</em> — Apply gives their fob exactly their groups' doors — so a stale
/// member imported blindly would be handed their doors back on the next Apply. The import
/// therefore puts somebody in a group only when the site data knows them by that name, has a
/// fob for them, and that fob is live (valid, not ended) on at least one panel that was read.
/// Everybody else is listed in <see cref="GroupImportResult.Skipped"/>, with the reason.
/// </para>
/// <para>
/// It refuses outright when a panel could not be read or a policy door's panel was not part of
/// the read: "not live anywhere" cannot be concluded from half the panels, and a group with a
/// door on an unknown panel cannot be written.
/// </para>
/// <para>
/// A group that already exists under its (new) name is updated in place: its doors become the
/// policy's and its membership becomes the policy's live members. Groups the policy does not
/// name are left alone, as are memberships in them.
/// </para>
/// </remarks>
public static class IvmsGroupImport
{
    /// <exception cref="SiteDataException">A panel was unreadable or missing, or a rename collides.</exception>
    public static GroupImportResult Apply(SiteData site, AccessPolicy policy, AccessRoster roster,
        IReadOnlyDictionary<string, string> renames, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(site);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(roster);
        renames ??= new Dictionary<string, string>();

        var failed = roster.Panels.Where(p => !p.Ok).Select(p => p.PanelHost).ToList();
        if (failed.Count > 0)
            throw new SiteDataException(
                $"Could not read {string.Join(", ", failed)}. Nothing was imported: who still holds a " +
                "live fob cannot be decided from part of the panels.");

        // Every panel that answered goes on the site list, named as iVMS named it where the
        // site data has no name of its own.
        var policyNames = policy.Groups.SelectMany(g => g.Doors)
            .Where(d => d.PanelName.Trim().Length > 0)
            .GroupBy(d => d.PanelIp.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().PanelName.Trim(), StringComparer.OrdinalIgnoreCase);
        site = site.WithRoster(roster, host => policyNames.GetValueOrDefault(HostOf(host)));

        // Policy panel IP -> the site panel the roster read there.
        var panelByIp = new Dictionary<string, SitePanel>(StringComparer.OrdinalIgnoreCase);
        foreach (var result in roster.Panels)
        {
            if (site.FindPanel(result.Serial, result.PanelHost) is { } panel)
                panelByIp[HostOf(result.PanelHost)] = panel;
        }
        var missing = policy.Groups.SelectMany(g => g.Doors).Select(d => d.PanelIp.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(ip => !panelByIp.ContainsKey(ip))
            .ToList();
        if (missing.Count > 0)
            throw new SiteDataException(
                $"The policy has doors on {string.Join(", ", missing)}, which were not read. Read every " +
                "panel the policy names (--panels / OCB_PANELS) and try again.");

        // Door names, where the site data has none yet.
        int named = 0;
        foreach (var door in policy.Groups.SelectMany(g => g.Doors)
                     .DistinctBy(d => (d.PanelIp.Trim().ToLowerInvariant(), d.DoorNo)))
        {
            var panel = panelByIp[door.PanelIp.Trim()];
            string name = CleanDoorName(door.DoorName, door.PanelName);
            if (name.Length == 0 || site.DoorName(panel.Id, door.DoorNo) is not null)
                continue;
            if (door.DoorNo > panel.DoorCount)
                site = site.WithPanelDoorCount(panel.Id, door.DoorNo);
            site = site.WithDoorName(panel.Id, door.DoorNo, name);
            named++;
        }

        // Fobs that open something today, on any panel.
        var live = roster.Panels.Where(p => p.Ok)
            .SelectMany(p => p.Cards)
            .Where(c => c.Valid && c.Doors.Count > 0 && !(c.ValidUntil is { } end && end <= now))
            .Select(c => AccessRoster.NormalizeCardNo(c.CardNo))
            .ToHashSet(StringComparer.Ordinal);

        var groups = new List<(string, string?, int, int, bool)>();
        var skipped = new List<GroupImportSkip>();
        var targetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var policyGroup in policy.Groups)
        {
            string original = policyGroup.Group.Trim();
            string name = renames.TryGetValue(original, out var renamed) && renamed.Trim().Length > 0
                ? renamed.Trim()
                : original;
            if (!targetNames.Add(name))
                throw new SiteDataException(
                    $"Two policy groups would both become “{name}”. Rename one of them differently.");

            var existing = site.GroupNamed(name) ??
                           (name != original ? site.GroupNamed(original) : null);
            var doors = policyGroup.Doors
                .Select(d => new SiteDoorRef(panelByIp[d.PanelIp.Trim()].Id, d.DoorNo))
                .Distinct()
                .ToList();
            var group = new SiteGroup
            {
                Id = existing?.Id ?? SiteData.NewId(),
                Name = name,
                Doors = doors,
                Notes = existing?.Notes ?? (policyGroup.Is24x7
                    ? $"Imported from iVMS group “{original}”."
                    : $"Imported from iVMS group “{original}”, whose schedule ({policyGroup.Schedule}) " +
                      "was not 24/7. DVRTool grants doors around the clock."),
            };
            site = site.WithGroup(group);

            // Who the policy says is in it, as people the site data knows and who hold a live fob.
            var members = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in policyGroup.Members)
            {
                string key = IdentityMap.NormalizeName(member.Name);
                var hits = key.Length == 0
                    ? []
                    : site.People.Where(p => IdentityMap.NormalizeName(p.Name) == key).ToList();
                if (hits.Count == 0)
                {
                    skipped.Add(new(name, member.Name, "no person by that name in the site data"));
                    continue;
                }
                if (hits.Count > 1)
                {
                    skipped.Add(new(name, member.Name, $"{hits.Count} people share that name — put the right one in by hand"));
                    continue;
                }
                var person = hits[0];
                if (person.Fobs.Count == 0)
                {
                    skipped.Add(new(name, member.Name, "no fob on record"));
                    continue;
                }
                if (!person.Fobs.Any(f => live.Contains(AccessRoster.NormalizeCardNo(f))))
                {
                    skipped.Add(new(name, member.Name,
                        $"fob {string.Join("/", person.Fobs)} is live on no panel (left, or revoked) — " +
                        "putting them in a group would give their doors back"));
                    continue;
                }
                members.Add(person.Id);
            }

            // The group's membership becomes exactly the policy's live members.
            foreach (var person in site.People.ToList())
            {
                bool inGroup = person.GroupIds.Contains(group.Id);
                bool wanted = members.Contains(person.Id);
                if (inGroup == wanted)
                    continue;
                site = site.WithPerson(person with
                {
                    GroupIds = wanted
                        ? person.GroupIds.Append(group.Id).ToList()
                        : person.GroupIds.Where(id => id != group.Id).ToList(),
                });
            }

            groups.Add((name, name != original ? original : null, doors.Count, members.Count, existing is not null));
        }

        return new GroupImportResult
        {
            Site = site,
            Groups = groups,
            Skipped = skipped,
            DoorsNamed = named,
            Plan = DoorGroupPlan.For(site, roster, now),
        };
    }

    /// <summary>
    /// Parses <c>Old=New</c> pairs (comma- or repeat-separated) into a rename table.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseRenames(IEnumerable<string> specs)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string spec in specs.SelectMany(s => s.Split(',', StringSplitOptions.RemoveEmptyEntries)))
        {
            int eq = spec.IndexOf('=');
            if (eq <= 0 || eq == spec.Length - 1)
                throw new ArgumentException($"--rename expects Old=New, got “{spec.Trim()}”.");
            map[spec[..eq].Trim()] = spec[(eq + 1)..].Trim();
        }
        return map;
    }

    /// <summary>
    /// iVMS names doors <c>"&lt;name&gt;_&lt;panel&gt;"</c>, often with stray spaces
    /// (<c>" IT Room_ocb3"</c>, <c>"HR  hallway_ocb2"</c>); the panel suffix and the spacing go.
    /// </summary>
    public static string CleanDoorName(string? doorName, string? panelName)
    {
        string name = doorName ?? "";
        if (panelName is { Length: > 0 } p &&
            name.EndsWith("_" + p.Trim(), StringComparison.OrdinalIgnoreCase))
            name = name[..^(p.Trim().Length + 1)];
        return Regex.Replace(name, @"\s+", " ").Trim();
    }

    /// <summary>The address part of a roster label (<c>ip[:port]</c>).</summary>
    private static string HostOf(string label)
    {
        label = label.Trim();
        int colon = label.LastIndexOf(':');
        return colon > 0 && label.IndexOf(':') == colon ? label[..colon] : label;
    }
}
