using DVRTool.Core;
using DVRTool.Core.Site;
using Xunit;

namespace DVRTool.Tests;

/// <summary>
/// Deleting people from the Door codes &amp; fobs page: every fob they carry is turned off on every
/// panel where it still works, an unreadable panel gets no write, and a person whose revoke did
/// not take keeps their name.
/// </summary>
public class PersonRemovalTests
{
    private const string PanelA = "DS-K2604-A";
    private const string PanelB = "DS-K2604-B";

    private static AccessCard Card(string fob, bool valid = true, params int[] doors) => new()
    {
        CardNo = fob,
        Valid = valid,
        Doors = doors,
        ValidFrom = new DateTime(2024, 1, 1),
        ValidUntil = new DateTime(2034, 1, 1),
    };

    private static AccessRoster Roster(AccessCard[] onA, AccessCard[]? onB = null, bool bFails = false) =>
        AccessRoster.Build(
        [
            new AccessPanelResult { PanelHost = "10.0.0.221", Serial = PanelA, Cards = onA },
            bFails
                ? AccessPanelResult.Failed("10.0.0.222", "timed out")
                : new AccessPanelResult { PanelHost = "10.0.0.222", Serial = PanelB, Cards = onB ?? [] },
        ]);

    private static SiteData SiteFor() =>
        SiteData.Empty.WithRoster(Roster([], []), host => host == "10.0.0.221" ? "Office" : "Warehouse")
            .WithGroup(new SiteGroup { Id = "staff", Name = "Staff", Doors = [new SiteDoorRef(PanelA, 1)] });

    [Fact]
    public void Every_live_fob_of_every_target_is_revoked_on_every_panel()
    {
        var roster = Roster(
            [Card("1234", true, 1, 2), Card("0005555", true, 1), Card("9999", false, 1)],
            [Card("1234", true, 1)]);
        var site = SiteFor()
            .WithFobName("1234", "Ada Example")
            .WithFobName("5555", "Ada Example")
            .WithFobName("9999", "Ayushi Leaver");
        var ada = site.PeopleNamed("Ada Example")[0];
        var ayushi = site.PeopleNamed("Ayushi Leaver")[0];
        RemovalTarget[] targets =
        [
            new(ada.Id, ada.Name, ada.Fobs),
            new(ayushi.Id, ayushi.Name, ayushi.Fobs),
        ];

        var plan = PersonRemoval.Plan(site, targets, roster);

        // 1234 on both panels, 5555 (held as 0005555) on Office; 9999 is already off.
        Assert.Equal(3, plan.Changes.Count);
        Assert.All(plan.Changes, c => Assert.Equal(DoorChangeKind.Revoke, c.Kind));
        Assert.Contains(plan.Changes, c => c.Fob == "1234" && c.PanelName == "Warehouse");
        Assert.Contains(plan.Changes, c => c.Fob == "5555" && c.CurrentDoors.SequenceEqual([1]));
        Assert.DoesNotContain(plan.Changes, c => c.PersonId == ayushi.Id);
        Assert.False(plan.IsPartial);
    }

    [Fact]
    public void An_unreadable_panel_gets_no_write_and_is_named()
    {
        var roster = Roster([Card("1234", true, 1)], bFails: true);
        var site = SiteFor().WithFobName("1234", "Ada Example");
        var ada = site.PeopleNamed("Ada Example")[0];

        var plan = PersonRemoval.Plan(site, [new(ada.Id, ada.Name, ada.Fobs)], roster);

        Assert.Single(plan.Changes);
        Assert.Equal(["Warehouse"], plan.UnreadablePanels);
        Assert.True(plan.IsPartial);
    }

    [Fact]
    public void An_unnamed_fob_is_revoked_too()
    {
        var roster = Roster([Card("7777", true, 1)]);
        var plan = PersonRemoval.Plan(SiteFor(), [new(null, "", ["7777"])], roster);

        var change = Assert.Single(plan.Changes);
        Assert.Equal("(no name)", change.PersonName);
    }

    [Fact]
    public void Apply_removes_people_but_keeps_those_whose_revoke_failed()
    {
        var site = SiteFor()
            .WithFobName("1234", "Ada Example")
            .WithFobName("5678", "Bob Example");
        var ada = site.PeopleNamed("Ada Example")[0];
        var bob = site.PeopleNamed("Bob Example")[0];
        RemovalTarget[] targets = [new(ada.Id, ada.Name, ada.Fobs), new(bob.Id, bob.Name, bob.Fobs), new(null, "", ["7777"])];

        var after = PersonRemoval.Apply(site, targets, keep: [bob.Id]);

        Assert.Null(after.Person(ada.Id));
        Assert.NotNull(after.Person(bob.Id));
        // Re-applied to a copy where Ada is already gone: no harm.
        Assert.Equal(after.People.Count, PersonRemoval.Apply(after, targets, keep: [bob.Id]).People.Count);
    }

    [Fact]
    public void The_question_names_people_and_the_codes_they_free_up()
    {
        RemovalTarget one = new("p1", "Ada Example", ["1234", "5555"]);
        Assert.Equal(
            "You are about to remove Ada Example from all doors and panels. This frees up 1234, 5555.\n\n" +
            "Access via those codes/fobs will not work anymore unless reassigned.",
            PersonRemoval.Heading([one]));

        RemovalTarget two = new("p2", "Bob Example", ["5678"]);
        Assert.StartsWith("You are about to remove 2 people from all doors and panels.", PersonRemoval.Heading([one, two]));
        Assert.Equal(["Ada Example - 1234, 5555", "Bob Example - 5678"], PersonRemoval.Lines([one, two]));

        Assert.Contains("no fob or code", PersonRemoval.Heading([new("p3", "Cy Example", [])]));
        Assert.Contains("fob 7777 (no name)", PersonRemoval.Heading([new(null, "", ["7777"])]));
    }
}
