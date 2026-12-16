using DVRTool.Core;
using DVRTool.Core.Site;
using Xunit;

namespace DVRTool.Tests;

/// <summary>
/// The person-centric Door codes &amp; fobs page: one line per person whatever number of fobs and
/// panels they span, a Person-window save that writes only that person's cards, and a fob taken
/// off somebody that really stops opening doors.
/// </summary>
public class PersonAccessTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 9, 0, 0);
    private const string PanelA = "DS-K2604-A";
    private const string PanelB = "DS-K2604-B";
    private const string PanelC = "DS-K2604-C";

    private static AccessCard Card(string fob, params int[] doors) => new()
    {
        CardNo = fob,
        Valid = true,
        Doors = doors,
        ValidFrom = new DateTime(2024, 1, 1),
        ValidUntil = new DateTime(2034, 1, 1),
    };

    private static AccessPanelResult Panel(string serial, string host, params AccessCard[] cards) =>
        new() { PanelHost = host, Serial = serial, Cards = cards };

    private static AccessRoster ThreePanels(params (string Panel, AccessCard Card)[] cards) => AccessRoster.Build(
    [
        Panel(PanelA, "10.0.0.221", cards.Where(c => c.Panel == PanelA).Select(c => c.Card).ToArray()),
        Panel(PanelB, "10.0.0.222", cards.Where(c => c.Panel == PanelB).Select(c => c.Card).ToArray()),
        Panel(PanelC, "10.0.0.223", cards.Where(c => c.Panel == PanelC).Select(c => c.Card).ToArray()),
    ]);

    private static SiteData SiteFor(AccessRoster roster)
    {
        var site = SiteData.Empty.WithRoster(roster, host => host switch
        {
            "10.0.0.221" => "Office",
            "10.0.0.222" => "Warehouse",
            _ => "Shop",
        });
        return site
            .WithGroup(new SiteGroup
            {
                Id = "staff", Name = "Staff",
                Doors = [new SiteDoorRef(PanelA, 1), new SiteDoorRef(PanelB, 1), new SiteDoorRef(PanelC, 1)],
            })
            .WithGroup(new SiteGroup { Id = "it", Name = "IT", Doors = [new SiteDoorRef(PanelA, 2)] })
            .WithDoorName(PanelA, 1, "Front door");
    }

    [Fact]
    public void A_person_on_three_panels_with_a_fob_and_a_code_is_one_line()
    {
        var roster = ThreePanels((PanelA, Card("1234", 1)), (PanelB, Card("1234", 1)), (PanelC, Card("1234", 1)),
            (PanelA, Card("0004417781", 1, 2)), (PanelA, Card("5555", 1)));
        var site = SiteFor(roster)
            .WithFobName("1234", "Ada Example")
            .WithFobName("0004417781", "Ada Example");

        var rows = PersonAccess.Rows(site, roster, Now);

        var ada = Assert.Single(rows, r => r.Name == "Ada Example");
        Assert.Equal(["1234", "0004417781"], ada.Fobs);
        // Union of what either credential opens, panel by panel, with the door's own name.
        Assert.Equal("Office: Front door, Door 2 · Shop: Door 1 · Warehouse: Door 1", ada.Doors);
        Assert.Equal("yes", ada.Works);
        Assert.Equal("2034-01-01", ada.Until);

        // The fob nobody has named is its own line, after the people.
        var unnamed = rows.Last();
        Assert.Null(unnamed.PersonId);
        Assert.Equal(["5555"], unnamed.Fobs);
        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public void A_person_whose_second_fob_is_off_reads_partly_and_leavers_are_hidden_until_asked()
    {
        var roster = ThreePanels((PanelA, Card("1234", 1)), (PanelA, Card("9999", 1) with { Valid = false }));
        var site = SiteFor(roster)
            .WithFobName("1234", "Ada Example")
            .WithFobName("9999", "Ada Example")
            .WithFobName("7777", "Long Gone"); // on no panel, in no group

        var rows = PersonAccess.Rows(site, roster, Now);
        Assert.Equal("partly", Assert.Single(rows).Works);

        var all = PersonAccess.Rows(site, roster, Now, includeInactive: true);
        Assert.Equal("not on a panel", Assert.Single(all, r => r.Name == "Long Gone").Works);
    }

    [Fact]
    public void Before_any_read_people_are_listed_from_the_site_data_with_nothing_said_about_doors()
    {
        var site = SiteFor(ThreePanels()).WithFobName("1234", "Ada Example");
        var row = Assert.Single(PersonAccess.Rows(site, roster: null, Now));
        Assert.Equal("Ada Example", row.Name);
        Assert.Equal("", row.Works);
        Assert.Equal("", row.Doors);
    }

    [Fact]
    public void Adding_a_code_to_a_grouped_person_issues_it_on_every_panel_their_groups_reach()
    {
        var roster = ThreePanels((PanelA, Card("1234", 1)), (PanelB, Card("1234", 1)), (PanelC, Card("1234", 1)));
        var site = SiteFor(roster).WithFobName("1234", "Ada Example");
        var ada = site.PersonForFob("1234")!;
        site = site.WithPerson(ada with { GroupIds = ["staff"] });

        var edit = new PersonEdit(ada.Id, IsNew: false, "Ada Example", ["1234", "0420"], ["staff"], []);
        var after = edit.ApplyTo(site);
        var plan = DoorGroupPlan.ForPerson(after, ada.Id, edit.FobsToTurnOff, roster, Now);

        Assert.Equal(3, plan.Grants);
        Assert.All(plan.Changes, c => Assert.Equal("0420", c.Fob));
        // A new code shares the window the person's existing fob has.
        Assert.All(plan.Changes, c => Assert.Equal(new DateTime(2034, 1, 1), c.Write!.ValidUntil));
    }

    [Fact]
    public void Saving_one_person_never_touches_anybody_else_who_is_out_of_step()
    {
        // Bob is in Staff but is missing the Shop door: the site-wide Apply would fix that, a
        // save of Ada must not.
        var roster = ThreePanels((PanelA, Card("1234", 1)), (PanelA, Card("2222", 1)), (PanelB, Card("2222", 1)));
        var site = SiteFor(roster).WithFobName("1234", "Ada Example").WithFobName("2222", "Bob Example");
        var ada = site.PersonForFob("1234")!;
        var bob = site.PersonForFob("2222")!;
        site = site.WithPerson(bob with { GroupIds = ["staff"] });

        var edit = new PersonEdit(ada.Id, false, "Ada Example", ["1234"], ["it"], []);
        var plan = DoorGroupPlan.ForPerson(edit.ApplyTo(site), ada.Id, [], roster, Now);

        Assert.All(plan.Changes, c => Assert.Equal(ada.Id, c.PersonId));
        Assert.Contains(DoorGroupPlan.For(edit.ApplyTo(site), roster, Now).Changes, c => c.PersonId == bob.Id);
        // IT is door 2 of the Office only, so door 1 there closes: a lockout, said as one.
        var change = Assert.Single(plan.Changes);
        Assert.Equal([1], change.Removed);
        Assert.Equal([2], change.Added);
    }

    [Fact]
    public void A_fob_taken_off_a_person_with_turn_off_chosen_is_revoked_wherever_it_works()
    {
        var roster = ThreePanels((PanelA, Card("1234", 1)), (PanelC, Card("1234", 1)),
            (PanelB, Card("1234", 1) with { Valid = false }), (PanelA, Card("0420", 1)));
        var site = SiteFor(roster).WithFobName("1234", "Ada Example").WithFobName("0420", "Ada Example");
        var ada = site.PersonForFob("1234")!;

        // Ada is in no group: nothing about her other code changes, but the lost fob goes off.
        var edit = new PersonEdit(ada.Id, false, "Ada Example", ["0420"], [], FobsToTurnOff: ["1234"]);
        var after = edit.ApplyTo(site);
        var plan = DoorGroupPlan.ForPerson(after, ada.Id, edit.FobsToTurnOff, roster, Now);

        Assert.Equal(2, plan.Revokes);
        Assert.All(plan.Changes, c => Assert.Equal("1234", c.Fob));
        Assert.DoesNotContain(plan.Changes, c => c.PanelId == PanelB); // already off there
        Assert.Null(after.PersonForFob("1234"));
    }

    [Fact]
    public void Take_away_all_access_revokes_every_fob_and_keeps_them_on_the_name()
    {
        var roster = ThreePanels((PanelA, Card("1234", 1)), (PanelB, Card("1234", 1)), (PanelA, Card("0420", 2)));
        var site = SiteFor(roster).WithFobName("1234", "Ada Example").WithFobName("0420", "Ada Example");
        var ada = site.PersonForFob("1234")!;
        site = site.WithPerson(ada with { GroupIds = ["staff", "it"] });

        var edit = new PersonEdit(ada.Id, false, "Ada Example", ["1234", "0420"], [], ["1234", "0420"]);
        var after = edit.ApplyTo(site);
        var plan = DoorGroupPlan.ForPerson(after, ada.Id, edit.FobsToTurnOff, roster, Now);

        Assert.Equal(3, plan.Revokes);
        Assert.Equal(0, plan.Grants);
        // Out of every group, so the next site-wide Apply has nothing to hand back.
        Assert.Empty(after.Person(ada.Id)!.GroupIds);
        Assert.Equal(ada.Id, after.PersonForFob("0420")!.Id);
        Assert.DoesNotContain(DoorGroupPlan.For(after, roster, Now).Changes, c => c.PersonId == ada.Id);
    }

    [Fact]
    public void A_new_person_keeps_their_id_when_the_save_is_re_applied_to_a_fresher_copy()
    {
        var site = SiteFor(ThreePanels());
        var edit = new PersonEdit(SiteData.NewId(), IsNew: true, "Cy New", ["0007"], ["staff"], []);

        var once = edit.ApplyTo(site);
        var twice = edit.ApplyTo(once); // the store's retry after somebody else saved first

        var cy = Assert.Single(twice.People);
        Assert.Equal(edit.PersonId, cy.Id);
        Assert.Equal(["0007"], cy.Fobs);
    }

    [Fact]
    public void An_edit_is_refused_in_words_for_a_bad_code_a_claimed_fob_or_a_vanished_person()
    {
        var site = SiteFor(ThreePanels()).WithFobName("1234", "Ada Example");
        var ada = site.PersonForFob("1234")!;

        Assert.Throws<SiteDataException>(() =>
            new PersonEdit(SiteData.NewId(), true, "Bob", ["12a4"], [], []).ApplyTo(site));
        var claimed = Assert.Throws<SiteDataException>(() =>
            new PersonEdit(SiteData.NewId(), true, "Bob", ["1234"], [], []).ApplyTo(site));
        Assert.Contains("Ada Example", claimed.Message);
        Assert.Throws<SiteDataException>(() =>
            new PersonEdit(ada.Id, false, "Ada", ["1234"], [], []).ApplyTo(site.WithoutPerson(ada.Id)));
    }
}
