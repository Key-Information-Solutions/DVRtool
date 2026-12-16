namespace DVRTool.Core.Site;

/// <summary>
/// One line picked for removal on the Door codes &amp; fobs page: a person, or a fob nobody has
/// named.
/// </summary>
/// <param name="PersonId">The person; null for a fob with no name.</param>
/// <param name="Name">The person's name; blank for a fob with no name.</param>
/// <param name="Fobs">Every fob and door code that stops working.</param>
public sealed record RemovalTarget(string? PersonId, string Name, IReadOnlyList<string> Fobs)
{
    /// <summary>How the line is named in the question: the name, or “(no name)”.</summary>
    public string Label => Name.Trim().Length > 0 ? Name.Trim() : "(no name)";

    public string FobsText => Fobs.Count == 0 ? "no fob or code" : string.Join(", ", Fobs);
}

/// <summary>
/// Removing people from every door and panel: what the right-click Delete and the Person
/// window's Delete person… write and say. Pure, so the GUI and the tests agree.
/// </summary>
/// <remarks>
/// <para>
/// A removal turns off every fob and code the people carry on every panel where it still works,
/// then takes the people out of the site data — name, fobs and groups. It is the fob revoke
/// applied to everything a person holds, not a door-group change: whatever groups they were in,
/// nothing of theirs keeps opening a door.
/// </para>
/// <para>
/// A panel that could not be read gets no write and is named (<see cref="DoorGroupPlan.UnreadablePanels"/>);
/// a fob may still work there. A person whose revoke did not take is kept in the site data by
/// the caller (<see cref="Apply"/>), so a fob that still opens a door never loses its name.
/// </para>
/// </remarks>
public static class PersonRemoval
{
    /// <summary>The revokes a removal makes: one per fob per panel where it is still switched on.</summary>
    public static DoorGroupPlan Plan(SiteData site, IReadOnlyList<RemovalTarget> targets, AccessRoster roster)
    {
        ArgumentNullException.ThrowIfNull(site);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(roster);

        var changes = new List<DoorChange>();
        var unreadable = new List<string>();
        var readPanelIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var result in roster.Panels)
        {
            var panel = site.FindPanel(result.Serial, result.PanelHost);
            if (panel is not null)
                readPanelIds.Add(panel.Id);
            if (!result.Ok)
            {
                unreadable.Add(panel?.DisplayName ?? result.PanelHost);
                continue;
            }

            foreach (var target in targets)
            {
                foreach (string fob in target.Fobs.DistinctBy(AccessRoster.NormalizeCardNo))
                {
                    string key = AccessRoster.NormalizeCardNo(fob);
                    var card = result.Cards.FirstOrDefault(c => AccessRoster.NormalizeCardNo(c.CardNo) == key);
                    if (card is not { Valid: true })
                        continue;
                    changes.Add(new DoorChange(target.PersonId ?? "", target.Label, fob,
                        panel?.Id ?? result.PanelHost, result.PanelHost, panel?.DisplayName ?? result.PanelHost,
                        DoorChangeKind.Revoke, card.Doors.Distinct().Order().ToList(), [], Write: null));
                }
            }
        }

        // A panel the site knows about that this read never reached: same caution as a failed one.
        var notRead = site.Panels
            .Where(p => !readPanelIds.Contains(p.Id))
            .Select(p => p.DisplayName)
            .ToList();

        return new DoorGroupPlan
        {
            Changes = changes,
            InStep = 0,
            UnreadablePanels = unreadable,
            PanelsNotRead = notRead,
            PeopleWithoutFob = targets.Where(t => t.Fobs.Count == 0).Select(t => t.Label).ToList(),
            Notes = [],
        };
    }

    /// <summary>
    /// The site data without the removed people. Safe to re-apply to a newer copy: somebody
    /// already removed elsewhere is simply not there.
    /// </summary>
    /// <param name="keep">People to keep after all — those whose revoke did not take.</param>
    public static SiteData Apply(SiteData site, IEnumerable<RemovalTarget> targets, IEnumerable<string>? keep = null)
    {
        ArgumentNullException.ThrowIfNull(site);
        var kept = new HashSet<string>(keep ?? [], StringComparer.Ordinal);
        return targets
            .Select(t => t.PersonId)
            .OfType<string>()
            .Where(id => !kept.Contains(id))
            .Aggregate(site, (s, id) => s.WithoutPerson(id));
    }

    /// <summary>The question's opening, above the list of identities (blank for one person: the opening says it all).</summary>
    public static string Heading(IReadOnlyList<RemovalTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 1)
        {
            var only = targets[0];
            string who = only.PersonId is null ? $"fob {only.FobsText} (no name)" : only.Label;
            return only.Fobs.Count == 0
                ? $"You are about to remove {who}. They hold no fob or code, so no door changes."
                : $"You are about to remove {who} from all doors and panels. This frees up {string.Join(", ", only.Fobs)}.\n\n" +
                  "Access via those codes/fobs will not work anymore unless reassigned.";
        }

        string people = targets.All(t => t.PersonId is not null)
            ? $"{targets.Count} people"
            : $"{targets.Count} people and fobs";
        return $"You are about to remove {people} from all doors and panels. The following identities will be " +
               "removed, and these codes/fobs will no longer open doors unless reassigned:";
    }

    /// <summary>The scrollable list under the heading: “Name - code1, code2”, one line each.</summary>
    public static IReadOnlyList<string> Lines(IReadOnlyList<RemovalTarget> targets) =>
        targets.Select(t => $"{t.Label} - {t.FobsText}").ToList();
}
