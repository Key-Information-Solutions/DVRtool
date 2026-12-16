using DVRTool.Core;
using DVRTool.Core.Site;
using Xunit;

namespace DVRTool.Tests;

/// <summary>
/// Importing the iVMS policy's groups as door groups. The rule that matters: nobody is put in a
/// group (and so managed by Apply) unless they hold a fob that is live today — the policy keeps
/// people who have left, and making them members would hand their doors back.
/// </summary>
public class IvmsGroupImportTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 9, 0, 0);
    private const string Ocb1 = "OCB-K2604-A";
    private const string Ocb3 = "OCB-K2604-C";

    private static AccessCard Card(string fob, params int[] doors) => new()
    {
        CardNo = fob, Valid = true, Doors = doors,
        ValidFrom = new DateTime(2024, 1, 1), ValidUntil = new DateTime(2034, 1, 1),
    };

    private static AccessRoster Roster(params AccessPanelResult[] panels) => AccessRoster.Build(panels);

    private static AccessPanelResult Panel(string serial, string host, params AccessCard[] cards) =>
        new() { PanelHost = host, Serial = serial, Cards = cards };

    private static AccessDoor Door(string panel, string ip, int no, string name) =>
        new() { PanelName = panel, PanelIp = ip, DoorNo = no, DoorName = name };

    private static AccessPolicy Policy() => new()
    {
        Groups =
        [
            new AccessGroupPolicy
            {
                Group = "Employes",
                Schedule = "(default) = 00:00:00;24:00:00;FFFF;FFFF",
                Doors = [Door("ocb1", "10.0.0.221", 1, "Employee entrance_ocb1")],
                Members = [new() { Name = "Ada Example" }, new() { Name = "Gone Person" }, new() { Name = "Nobody Known" }],
            },
            new AccessGroupPolicy
            {
                Group = "IT",
                Schedule = "(default) = 00:00:00;24:00:00;FFFF;FFFF",
                Doors = [Door("ocb3", "10.0.0.222", 2, " IT Room_ocb3")],
                Members = [new() { Name = "Ada.Example" }],
            },
        ],
    };

    private static (SiteData Site, AccessRoster Roster) Fixture()
    {
        var roster = Roster(
            Panel(Ocb1, "10.0.0.221", Card("1001", 1), Card("2002", 1)),
            Panel(Ocb3, "10.0.0.222", Card("1001", 2)));
        // 3003 was revoked when Gone Person left: on no panel any more.
        var site = SiteData.Empty
            .WithFobName("1001", "Ada Example")
            .WithFobName("2002", "Bob Example")
            .WithFobName("3003", "Gone Person");
        return (site, roster);
    }

    private static IReadOnlyDictionary<string, string> Rename(string spec) =>
        IvmsGroupImport.ParseRenames([spec]);

    [Fact]
    public void Groups_doors_and_live_members_are_imported_and_nothing_would_change_on_the_panels()
    {
        var (site, roster) = Fixture();
        var result = IvmsGroupImport.Apply(site, Policy(), roster, Rename("Employes=Employees"), Now);

        var employees = result.Site.GroupNamed("Employees")!;
        Assert.Null(result.Site.GroupNamed("Employes"));
        Assert.Equal([new SiteDoorRef(Ocb1, 1)], employees.Doors);
        var ada = result.Site.PersonForFob("1001")!;
        Assert.Contains(employees.Id, ada.GroupIds);
        Assert.Contains(result.Site.GroupNamed("IT")!.Id, ada.GroupIds);
        Assert.Equal("Employee entrance", result.Site.DoorName(Ocb1, 1));
        Assert.Equal("IT Room", result.Site.DoorName(Ocb3, 2));
        Assert.Equal("ocb1", result.Site.Panel(Ocb1)!.Name);

        // Ada holds exactly what her two groups give her, so Apply has nothing to do.
        Assert.False(result.Plan.HasWork);
        Assert.Equal(2, result.Plan.InStep);
    }

    [Fact]
    public void A_member_whose_fob_is_live_nowhere_is_left_out_so_Apply_cannot_give_doors_back()
    {
        var (site, roster) = Fixture();
        var result = IvmsGroupImport.Apply(site, Policy(), roster, Rename("Employes=Employees"), Now);

        Assert.Empty(result.Site.PersonForFob("3003")!.GroupIds);
        Assert.Contains(result.Skipped, s => s.Member == "Gone Person" && s.Reason.Contains("live on no panel"));
        Assert.Contains(result.Skipped, s => s.Member == "Nobody Known");
        Assert.DoesNotContain(result.Plan.Changes, c => c.Fob == "3003");
    }

    [Fact]
    public void An_unreadable_panel_stops_the_import()
    {
        var (site, _) = Fixture();
        var roster = Roster(Panel(Ocb1, "10.0.0.221", Card("1001", 1)),
            AccessPanelResult.Failed("10.0.0.222", "login failed"));
        Assert.Throws<SiteDataException>(() =>
            IvmsGroupImport.Apply(site, Policy(), roster, Rename("Employes=Employees"), Now));
    }

    [Fact]
    public void A_policy_door_on_a_panel_that_was_not_read_stops_the_import()
    {
        var (site, _) = Fixture();
        var roster = Roster(Panel(Ocb1, "10.0.0.221", Card("1001", 1)));
        Assert.Throws<SiteDataException>(() =>
            IvmsGroupImport.Apply(site, Policy(), roster, Rename("Employes=Employees"), Now));
    }

    [Fact]
    public void Importing_twice_updates_the_same_groups_and_keeps_the_operators_door_names()
    {
        var (site, roster) = Fixture();
        var once = IvmsGroupImport.Apply(site, Policy(), roster, Rename("Employes=Employees"), Now).Site;
        once = once.WithDoorName(Ocb1, 1, "Front door");
        var twice = IvmsGroupImport.Apply(once, Policy(), roster, Rename("Employes=Employees"), Now);

        Assert.Equal(once.Groups.Select(g => g.Id).Order(), twice.Site.Groups.Select(g => g.Id).Order());
        Assert.All(twice.Groups, g => Assert.True(g.Existed));
        Assert.Equal("Front door", twice.Site.DoorName(Ocb1, 1));
    }

    [Fact]
    public void A_group_imported_under_its_old_name_is_renamed_in_place()
    {
        var (site, roster) = Fixture();
        var old = IvmsGroupImport.Apply(site, Policy(), roster, new Dictionary<string, string>(), Now).Site;
        string id = old.GroupNamed("Employes")!.Id;
        var renamed = IvmsGroupImport.Apply(old, Policy(), roster, Rename("Employes=Employees"), Now).Site;
        Assert.Equal(id, renamed.GroupNamed("Employees")!.Id);
        Assert.Null(renamed.GroupNamed("Employes"));
    }

    [Theory]
    [InlineData("HR  hallway_ocb2", "ocb2", "HR hallway")]
    [InlineData(" IT Room_ocb3", "ocb3", "IT Room")]
    [InlineData("Reception-Aldo_ocb3", "ocb3", "Reception-Aldo")]
    [InlineData("Front", "", "Front")]
    public void Door_names_lose_the_panel_suffix_and_stray_spaces(string raw, string panel, string expected) =>
        Assert.Equal(expected, IvmsGroupImport.CleanDoorName(raw, panel));

    [Fact]
    public void A_rename_without_both_halves_is_refused() =>
        Assert.Throws<ArgumentException>(() => IvmsGroupImport.ParseRenames(["Employes"]));
}
