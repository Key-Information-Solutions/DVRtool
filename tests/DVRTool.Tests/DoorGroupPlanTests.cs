using DVRTool.Core;
using DVRTool.Core.Site;
using Xunit;

namespace DVRTool.Tests;

/// <summary>
/// The door-group plan: what "Apply to panels" would write. The rules under test are the ones
/// that decide whether somebody keeps a door — only people in a group are touched, a panel that
/// could not be read is never written to, and every removal is visible as a removal.
/// </summary>
public class DoorGroupPlanTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 9, 0, 0);
    private const string PanelA = "DS-K2604-A";
    private const string PanelB = "DS-K2604-B";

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

    /// <summary>Two panels, a "Staff" group opening A:1,2 and B:1, and Ada (fob 1001) in it.</summary>
    private static (SiteData Site, SiteGroup Staff) Site(AccessRoster roster)
    {
        var site = SiteData.Empty.WithRoster(roster,
            host => host == "10.0.0.221" ? "Front building" : "Warehouse");
        var staff = new SiteGroup
        {
            Id = "staff", Name = "Staff",
            Doors = [new SiteDoorRef(PanelA, 1), new SiteDoorRef(PanelA, 2), new SiteDoorRef(PanelB, 1)],
        };
        site = site.WithGroup(staff).WithFobName("1001", "Ada Example");
        site = site.WithPerson(site.PersonForFob("1001")! with { GroupIds = ["staff"] });
        return (site, staff);
    }

    private static AccessRoster Roster(params AccessPanelResult[] panels) => AccessRoster.Build(panels);

    [Fact]
    public void A_roster_read_registers_its_panels_with_the_door_count_the_model_implies()
    {
        var roster = Roster(Panel("DS-K2602-XYZ", "10.0.0.221", Card("1", 1)),
            Panel("ODD-SERIAL", "10.0.0.222:8001", Card("1", 1, 6)));

        var site = SiteData.Empty.WithRoster(roster, host => host == "10.0.0.221" ? "Front" : null);

        Assert.Equal(2, site.Panel("DS-K2602-XYZ")!.DoorCount);
        Assert.Equal("Front", site.Panel("DS-K2602-XYZ")!.Name);
        // No model to read: the default, raised to the highest door a fob there opens.
        Assert.Equal(6, site.Panel("ODD-SERIAL")!.DoorCount);
        // Reading the same panels again learns nothing and changes nothing.
        Assert.Same(site, site.WithRoster(roster));
    }

    [Fact]
    public void A_read_never_lowers_a_door_count_the_operator_set()
    {
        var roster = Roster(Panel(PanelA, "10.0.0.221", Card("1", 1)));
        var site = SiteData.Empty.WithRoster(roster).WithPanelDoorCount(PanelA, 8);
        Assert.Equal(8, site.WithRoster(roster).Panel(PanelA)!.DoorCount);
    }

    [Fact]
    public void A_change_is_not_written_once_the_card_has_moved_on_the_panel()
    {
        // Ada holds A:1 only; her group wants A:1,2 (a door change) and B:1 (a grant).
        var roster = Roster(Panel(PanelA, "10.0.0.221", Card("1001", 1)), Panel(PanelB, "10.0.0.222"));
        var (site, _) = Site(roster);
        var plan = DoorGroupPlan.For(site, roster, Now);
        var change = plan.Changes.Single(c => c.Kind == DoorChangeKind.ChangeDoors);
        var grant = plan.Changes.Single(c => c.Kind == DoorChangeKind.Grant);

        // Still exactly what was compared (door order and duplicates are the panel's business).
        Assert.Null(change.MovedSince(Card("1001", 1)));
        Assert.Null(change.MovedSince(Card("1001", 1, 1)));
        Assert.Null(grant.MovedSince(null));
        Assert.Null(grant.MovedSince(Card("1001", 1) with { Valid = false }));

        // Revoked from another computer while the dialog was open: writing would switch it back on.
        Assert.Contains("turned off", change.MovedSince(Card("1001", 1) with { Valid = false }));
        Assert.Contains("turned off", change.MovedSince(null));
        // Its doors, or its dates, were changed by somebody else.
        Assert.Contains("doors", change.MovedSince(Card("1001", 1, 3)));
        Assert.Contains("dates", change.MovedSince(
            Card("1001", 1) with { ValidUntil = new DateTime(2027, 1, 1) }));
        // Somebody issued the card in the meantime: a grant would overwrite what they chose.
        Assert.Contains("doors", grant.MovedSince(Card("1001", 2)));
    }

    [Fact]
    public void Somebody_already_holding_exactly_their_groups_doors_needs_nothing()
    {
        var roster = Roster(Panel(PanelA, "10.0.0.221", Card("1001", 2, 1)), Panel(PanelB, "10.0.0.222", Card("1001", 1)));
        var (site, _) = Site(roster);

        var plan = DoorGroupPlan.For(site, roster, Now);

        Assert.False(plan.HasWork);
        Assert.Equal(2, plan.InStep);
        Assert.False(plan.IsPartial);
    }

    [Fact]
    public void A_fob_nobody_put_in_a_group_is_never_touched()
    {
        var roster = Roster(
            Panel(PanelA, "10.0.0.221", Card("1001", 1, 2), Card("7777", 1, 2, 3, 4)),
            Panel(PanelB, "10.0.0.222", Card("1001", 1), Card("7777", 1)));
        var (site, _) = Site(roster);
        site = site.WithFobName("7777", "Grace Sample"); // named, but in no group

        var plan = DoorGroupPlan.For(site, roster, Now);

        Assert.DoesNotContain(plan.Changes, c => c.Fob == "7777");
        Assert.False(plan.HasWork);
    }

    [Fact]
    public void A_missing_panel_is_a_grant_that_copies_the_fobs_window_from_the_panel_it_is_on()
    {
        var roster = Roster(Panel(PanelA, "10.0.0.221", Card("1001", 1, 2)), Panel(PanelB, "10.0.0.222"));
        var (site, _) = Site(roster);

        var plan = DoorGroupPlan.For(site, roster, Now);

        var grant = Assert.Single(plan.Changes);
        Assert.Equal(DoorChangeKind.Grant, grant.Kind);
        Assert.Equal("10.0.0.222", grant.PanelLabel);
        Assert.Equal("Warehouse", grant.PanelName);
        Assert.Equal([1], grant.WantedDoors);
        Assert.Equal([1], grant.Added);
        Assert.Empty(grant.Removed);
        Assert.True(grant.Write!.Valid);
        Assert.Equal(new DateTime(2034, 1, 1), grant.Write.ValidUntil);
        Assert.Equal(new DateTime(2024, 1, 1), grant.Write.ValidFrom);
    }

    [Fact]
    public void A_fob_that_is_on_no_panel_at_all_gets_a_bounded_window_from_now()
    {
        var roster = Roster(Panel(PanelA, "10.0.0.221"), Panel(PanelB, "10.0.0.222"));
        var (site, _) = Site(roster);

        var plan = DoorGroupPlan.For(site, roster, Now);

        Assert.Equal(2, plan.Grants);
        Assert.All(plan.Changes, c =>
        {
            Assert.Equal(Now, c.Write!.ValidFrom);
            Assert.Equal(Now + AccessProvisioner.DefaultValidity, c.Write.ValidUntil);
            Assert.Equal(AccessCardType.Normal, c.Write.Type);
        });
    }

    [Fact]
    public void Different_doors_is_a_door_change_that_keeps_the_card_as_it_was_read()
    {
        var existing = Card("1001", 1, 4) with { EmployeeNo = 42, NativeCardType = 9, Type = AccessCardType.Staff };
        var roster = Roster(Panel(PanelA, "10.0.0.221", existing), Panel(PanelB, "10.0.0.222", Card("1001", 1)));
        var (site, _) = Site(roster);

        var plan = DoorGroupPlan.For(site, roster, Now);

        var change = Assert.Single(plan.Changes);
        Assert.Equal(DoorChangeKind.ChangeDoors, change.Kind);
        Assert.Equal([2], change.Added);
        Assert.Equal([4], change.Removed);
        Assert.Equal(1, plan.Lockouts);
        Assert.Equal([1, 2], change.Write!.Doors);
        Assert.Equal(42u, change.Write.EmployeeNo);
        Assert.Equal(AccessCardType.Staff, change.Write.Type);
        Assert.Equal(existing.ValidUntil, change.Write.ValidUntil);
    }

    [Fact]
    public void Doors_on_a_panel_no_group_of_theirs_lists_are_taken_away_and_counted_as_a_lockout()
    {
        var roster = Roster(Panel(PanelA, "10.0.0.221", Card("1001", 1, 2)), Panel(PanelB, "10.0.0.222", Card("1001", 1, 3)));
        var (site, staff) = Site(roster);
        // The group now covers the front building only.
        site = site.WithGroup(staff with { Doors = [new SiteDoorRef(PanelA, 1), new SiteDoorRef(PanelA, 2)] });

        var plan = DoorGroupPlan.For(site, roster, Now);

        var revoke = Assert.Single(plan.Changes);
        Assert.Equal(DoorChangeKind.Revoke, revoke.Kind);
        Assert.Equal("Warehouse", revoke.PanelName);
        Assert.Equal([1, 3], revoke.Removed);
        Assert.Null(revoke.Write);
        Assert.Equal(1, plan.Lockouts);
    }

    [Fact]
    public void A_panel_that_could_not_be_read_gets_no_writes_and_the_plan_says_it_is_partial()
    {
        var roster = Roster(Panel(PanelA, "10.0.0.221", Card("1001", 1, 2)), Panel(PanelB, "10.0.0.222", Card("1001", 1)));
        var (site, _) = Site(roster);
        var later = Roster(Panel(PanelA, "10.0.0.221"), AccessPanelResult.Failed("10.0.0.222", "login failed"));

        var plan = DoorGroupPlan.For(site, later, Now);

        Assert.All(plan.Changes, c => Assert.Equal("10.0.0.221", c.PanelLabel));
        Assert.Equal(["Warehouse"], plan.UnreadablePanels);
        Assert.True(plan.IsPartial);
    }

    [Fact]
    public void A_panel_a_group_names_that_was_not_read_at_all_is_reported()
    {
        var roster = Roster(Panel(PanelA, "10.0.0.221", Card("1001", 1, 2)), Panel(PanelB, "10.0.0.222", Card("1001", 1)));
        var (site, _) = Site(roster);
        var onlyA = Roster(Panel(PanelA, "10.0.0.221", Card("1001", 1, 2)));

        var plan = DoorGroupPlan.For(site, onlyA, Now);

        Assert.False(plan.HasWork);
        Assert.Equal(["Warehouse"], plan.PanelsNotRead);
        Assert.True(plan.IsPartial);
    }

    [Fact]
    public void A_revoked_fob_whose_holder_is_in_a_group_is_issued_again_and_shown_as_opening_nothing_now()
    {
        var roster = Roster(Panel(PanelA, "10.0.0.221", Card("1001", 1, 2) with { Valid = false }),
            Panel(PanelB, "10.0.0.222", Card("1001", 1)));
        var (site, _) = Site(roster);

        var plan = DoorGroupPlan.For(site, roster, Now);

        var grant = Assert.Single(plan.Changes);
        Assert.Equal(DoorChangeKind.Grant, grant.Kind);
        Assert.Empty(grant.CurrentDoors);
        Assert.True(grant.Write!.Valid);
        Assert.Equal([1, 2], grant.Write.Doors);
    }

    [Fact]
    public void A_fob_whose_window_has_ended_is_reported_and_left_alone()
    {
        var expired = Card("1001", 1) with { ValidUntil = Now.AddDays(-1) };
        var roster = Roster(Panel(PanelA, "10.0.0.221", expired), Panel(PanelB, "10.0.0.222", Card("1001", 1)));
        var (site, _) = Site(roster);

        var plan = DoorGroupPlan.For(site, roster, Now);

        Assert.DoesNotContain(plan.Changes, c => c.PanelLabel == "10.0.0.221");
        Assert.Contains(plan.Notes, n => n.Contains("Front building") && n.Contains("left alone"));
    }

    [Fact]
    public void A_fob_that_has_ended_on_one_panel_is_not_issued_afresh_on_another()
    {
        // Ada's fob ended yesterday on the front building; the warehouse does not hold it.
        var expired = Card("1001", 1, 2) with { ValidUntil = Now.AddDays(-1) };
        var roster = Roster(Panel(PanelA, "10.0.0.221", expired), Panel(PanelB, "10.0.0.222"));
        var (site, _) = Site(roster);

        var plan = DoorGroupPlan.For(site, roster, Now);

        // Renewing access somebody set to end is a decision, never a side effect of Apply.
        Assert.Empty(plan.Changes);
        Assert.Contains(plan.Notes, n => n.Contains("Front building") && n.Contains("left alone"));
        Assert.Contains(plan.Notes, n => n.Contains("not issued on Warehouse"));
    }

    [Fact]
    public void A_group_member_with_no_fob_is_listed_rather_than_skipped_in_silence()
    {
        var roster = Roster(Panel(PanelA, "10.0.0.221"), Panel(PanelB, "10.0.0.222"));
        var (site, _) = Site(roster);
        site = site.WithPerson(new SitePerson { Id = "g", Name = "Grace Sample", GroupIds = ["staff"] });

        var plan = DoorGroupPlan.For(site, roster, Now);

        Assert.Equal(["Grace Sample"], plan.PeopleWithoutFob);
    }

    [Fact]
    public void Leading_zeros_on_the_panel_do_not_make_it_a_different_fob()
    {
        var roster = Roster(Panel(PanelA, "10.0.0.221", Card("0001001", 1, 2)), Panel(PanelB, "10.0.0.222", Card("01001", 1)));
        var (site, _) = Site(roster);

        Assert.False(DoorGroupPlan.For(site, roster, Now).HasWork);
    }

    [Fact]
    public void The_panels_own_door_sets_group_fobs_that_open_exactly_the_same_doors()
    {
        var roster = Roster(
            Panel(PanelA, "10.0.0.221", Card("1", 1, 2), Card("2", 1, 2), Card("3", 1), Card("4", 1) with { Valid = false }),
            Panel(PanelB, "10.0.0.222", Card("1", 1), Card("2", 1)));
        var site = SiteData.Empty.WithRoster(roster);

        var sets = DoorGroupPlan.DoorSetsOnPanels(site, roster, Now);

        Assert.Equal(2, sets.Count);
        Assert.Equal(["1", "2"], sets[0].Fobs);
        Assert.Equal(3, sets[0].Doors.Count);
        Assert.Equal(["3"], sets[1].Fobs);
    }
}
