using Xunit;
using DVRTool.Core;
using DVRTool.Core.Site;

namespace DVRTool.Tests;

public class SiteDataTests
{
    private static SiteData TwoPanels() => SiteData.Empty
        .WithPanelSeen("SER-A", "10.0.0.221", "Front building", "DS-K2604", 4)
        .WithPanelSeen("SER-B", "10.0.0.222", "Warehouse", "DS-K2604", 4);

    private static SiteGroup Group(string name, params (string Panel, int Door)[] doors) => new()
    {
        Id = SiteData.NewId(),
        Name = name,
        Doors = doors.Select(d => new SiteDoorRef(d.Panel, d.Door)).ToList(),
    };

    [Fact]
    public void A_panel_is_keyed_by_serial_when_it_has_one_and_by_address_until_then()
    {
        Assert.Equal("SER-A", SiteData.PanelIdFor(" ser-a ", "10.0.0.221"));
        Assert.Equal("addr:10.0.0.221:8001", SiteData.PanelIdFor(null, "10.0.0.221:8001"));
        Assert.Equal("addr:10.0.0.221", SiteData.PanelIdFor("  ", "10.0.0.221"));
    }

    [Fact]
    public void Seeing_the_same_panel_again_changes_nothing_and_returns_the_same_document()
    {
        var site = TwoPanels();
        Assert.Same(site, site.WithPanelSeen("SER-A", "10.0.0.221", "Other name", "DS-K2604", 4));
        // A second workstation reaching it by another address does not rewrite the record.
        Assert.Same(site, site.WithPanelSeen("SER-A", "203.0.113.9:8001"));
    }

    [Fact]
    public void A_panel_first_listed_by_address_is_rekeyed_to_its_serial_with_everything_filed_under_it()
    {
        var site = SiteData.Empty.WithPanelSeen(null, "10.0.0.221", "Front building");
        string placeholder = site.Panels[0].Id;
        site = site.WithDoorName(placeholder, 2, "Loading dock");
        var group = Group("Staff", (placeholder, 2), (placeholder, 3));
        site = site.WithGroup(group);

        var after = site.WithPanelSeen("SER-A", "10.0.0.221", null, "DS-K2604", 4);

        var panel = Assert.Single(after.Panels);
        Assert.Equal("SER-A", panel.Id);
        Assert.Equal("Front building", panel.Name);
        Assert.Equal("Loading dock", after.DoorName("SER-A", 2));
        Assert.Equal([new SiteDoorRef("SER-A", 2), new SiteDoorRef("SER-A", 3)], after.Group(group.Id)!.Doors);
        after.Validated();
    }

    [Fact]
    public void A_workstation_without_the_serial_finds_the_panel_by_the_address_it_was_first_seen_at()
    {
        var site = TwoPanels();
        Assert.Equal("SER-B", site.FindPanel(null, "10.0.0.222")!.Id);
        // And listing it again by address alone does not create a twin.
        Assert.Same(site, site.WithPanelSeen(null, "10.0.0.222"));
        // With a serial of its own, a different panel at that address is not mistaken for it.
        Assert.Null(site.FindPanel("SER-Z", "10.0.0.222"));
    }

    [Fact]
    public void A_door_reads_as_its_name_or_as_its_number_and_a_blank_name_takes_the_name_away()
    {
        var site = TwoPanels().WithDoorName("SER-A", 1, "  Front door ");
        Assert.Equal("Front door", site.DoorLabel("SER-A", 1));
        Assert.Equal("Door 2", site.DoorLabel("SER-A", 2));
        site = site.WithDoorName("SER-A", 1, "");
        Assert.Null(site.DoorName("SER-A", 1));
        Assert.Empty(site.Doors);
    }

    [Fact]
    public void Naming_a_door_beyond_the_recorded_count_corrects_the_count()
    {
        var site = TwoPanels().WithDoorName("SER-A", 6, "Roof hatch");
        Assert.Equal(6, site.Panel("SER-A")!.DoorCount);
    }

    [Fact]
    public void Two_groups_cannot_share_a_name_and_a_group_cannot_list_a_door_on_an_unknown_panel()
    {
        var site = TwoPanels().WithGroup(Group("Staff", ("SER-A", 1)));
        Assert.Throws<SiteDataException>(() => site.WithGroup(Group("staff", ("SER-A", 2))));
        Assert.Throws<SiteDataException>(() => site.WithGroup(Group("Night", ("SER-Z", 1))));
        Assert.Throws<SiteDataException>(() => site.WithGroup(Group("  ", ("SER-A", 1))));
    }

    [Fact]
    public void Deleting_a_group_takes_everybody_out_of_it()
    {
        var staff = Group("Staff", ("SER-A", 1));
        var site = TwoPanels().WithGroup(staff).WithFobName("1001", "Ada Example");
        site = site.WithPerson(site.People[0] with { GroupIds = [staff.Id] });

        site = site.WithoutGroup(staff.Id);

        Assert.Empty(site.Groups);
        Assert.Empty(site.People[0].GroupIds);
        site.Validated();
    }

    [Fact]
    public void A_fob_belongs_to_one_person_and_leading_zeros_do_not_make_it_a_different_fob()
    {
        var site = SiteData.Empty.WithFobName("0123", "Ada Example");
        Assert.Equal("Ada Example", site.PersonForFob("123")!.Name);

        var other = new SitePerson { Id = SiteData.NewId(), Name = "Grace Sample", Fobs = ["123"] };
        var ex = Assert.Throws<SiteDataException>(() => site.WithPerson(other));
        Assert.Contains("Ada Example", ex.Message);
    }

    [Fact]
    public void Naming_a_fob_renames_its_holder_or_joins_the_one_person_of_that_name()
    {
        var site = SiteData.Empty.WithFobName("1001", "Ada Example");

        // Same fob, new spelling: a rename, not a second person.
        site = site.WithFobName("1001", "Ada B. Example");
        Assert.Equal("Ada B. Example", Assert.Single(site.People).Name);

        // A new fob for the one person already called that: their second fob.
        site = site.WithFobName("1002", "ada b example");
        Assert.Equal(["1001", "1002"], Assert.Single(site.People).Fobs);
    }

    [Fact]
    public void A_new_fob_for_a_name_two_people_share_becomes_its_own_person_rather_than_a_guess()
    {
        var site = SiteData.Empty
            .WithPerson(new SitePerson { Id = "a", Name = "Sam Smith", Fobs = ["1"] })
            .WithPerson(new SitePerson { Id = "b", Name = "Sam Smith", Fobs = ["2"] });

        site = site.WithFobName("3", "Sam Smith");

        Assert.Equal(3, site.People.Count);
    }

    [Fact]
    public void Forgetting_a_fob_removes_a_person_with_nothing_else_but_keeps_a_group_member()
    {
        var staff = Group("Staff", ("SER-A", 1));
        var site = TwoPanels().WithGroup(staff)
            .WithFobName("1001", "Ada Example")
            .WithFobName("2002", "Grace Sample");
        var grace = site.PersonForFob("2002")!;
        site = site.WithPerson(grace with { GroupIds = [staff.Id] });

        site = site.WithoutFob("1001").WithoutFob("2002");

        var left = Assert.Single(site.People);
        Assert.Equal("Grace Sample", left.Name);
        Assert.Empty(left.Fobs);
    }

    [Fact]
    public void A_revoked_fob_comes_off_a_group_member_and_leaves_everybody_else_alone()
    {
        var staff = Group("Staff", ("SER-A", 1));
        var site = TwoPanels().WithGroup(staff)
            .WithFobName("1001", "Ada Example")
            .WithFobName("2002", "Grace Sample");
        var grace = site.PersonForFob("2002")!;
        site = site.WithPerson(grace with { GroupIds = [staff.Id] });

        // In a group: the fob goes, or the next Apply would hand its doors back. She stays a
        // member, ready for a replacement fob.
        var afterGrace = site.WithFobRevoked("0002002", out var holder);
        Assert.Equal("Grace Sample", holder?.Name);
        var member = afterGrace.Person(grace.Id)!;
        Assert.Empty(member.Fobs);
        Assert.Equal([staff.Id], member.GroupIds);

        // In no group: nothing manages this fob, so its name is kept.
        var afterAda = site.WithFobRevoked("1001", out holder);
        Assert.Null(holder);
        Assert.Same(site, afterAda);

        // Nobody's fob at all.
        Assert.Same(site, site.WithFobRevoked("9999", out holder));
        Assert.Null(holder);
    }

    [Fact]
    public void An_imported_name_map_becomes_people_and_round_trips_back_to_the_same_map()
    {
        var map = IdentityMap.Build(
        [
            new CardholderIdentity { Fob = "1001", Name = "Ada Example", Organization = "Office", Source = "ivms-csv" },
            new CardholderIdentity { Fob = "1002", Name = "Grace Sample", Source = "ivms-csv" },
        ], "ivms-csv");

        var site = SiteData.Empty.WithIdentities(map);
        var back = site.ToIdentityMap();

        Assert.Equal(2, site.People.Count);
        Assert.Equal("Ada Example", back.Lookup("1001")!.Name);
        Assert.Equal("Office", back.Lookup("1001")!.Organization);
        Assert.Equal("Grace Sample", back.Lookup("01002")!.Name);
    }

    [Fact]
    public void A_persons_doors_are_the_union_of_their_groups_per_panel()
    {
        var staff = Group("Staff", ("SER-A", 1), ("SER-A", 2));
        var dock = Group("Dock", ("SER-A", 2), ("SER-B", 4));
        var site = TwoPanels().WithGroup(staff).WithGroup(dock).WithFobName("1001", "Ada Example");
        var ada = site.People[0] with { GroupIds = [staff.Id, dock.Id] };
        site = site.WithPerson(ada);

        var doors = site.DoorsFor(site.People[0]);

        Assert.Equal([1, 2], doors["SER-A"]);
        Assert.Equal([4], doors["SER-B"]);
    }

    [Fact]
    public void Removing_a_panel_removes_its_door_names_and_its_doors_from_every_group()
    {
        var staff = Group("Staff", ("SER-A", 1), ("SER-B", 1));
        var site = TwoPanels().WithDoorName("SER-A", 1, "Front").WithGroup(staff);

        site = site.WithoutPanel("SER-A");

        Assert.Empty(site.Doors);
        Assert.Equal([new SiteDoorRef("SER-B", 1)], site.Group(staff.Id)!.Doors);
        site.Validated();
    }

    [Fact]
    public void Merging_adds_what_is_missing_and_never_overwrites_what_this_document_says()
    {
        var staffHere = Group("Staff", ("SER-A", 1));
        var server = TwoPanels()
            .WithDoorName("SER-A", 1, "Front door")
            .WithGroup(staffHere)
            .WithFobName("1001", "Ada Example");

        var staffThere = Group("Staff", ("SER-A", 3));
        var night = Group("Night", ("addr:10.0.0.223", 2));
        var local = SiteData.Empty
            .WithPanelSeen("SER-A", "10.0.0.221", "My name for it")
            .WithPanelSeen(null, "10.0.0.223", "Annex")
            .WithDoorName("SER-A", 1, "Different name")
            .WithDoorName("SER-A", 2, "Side door")
            .WithGroup(staffThere).WithGroup(night)
            .WithFobName("1001", "A. Example")
            .WithFobName("2002", "Grace Sample");
        var grace = local.PersonForFob("2002")!;
        local = local.WithPerson(grace with { GroupIds = [staffThere.Id, night.Id] });

        var merged = server.MergedWith(local).Validated();

        Assert.Equal("Front building", merged.Panel("SER-A")!.Name);         // server's name kept
        Assert.Equal(3, merged.Panels.Count);                                // the annex was added
        Assert.Equal("Front door", merged.DoorName("SER-A", 1));             // not overwritten
        Assert.Equal("Side door", merged.DoorName("SER-A", 2));              // added
        Assert.Equal([new SiteDoorRef("SER-A", 1)], merged.GroupNamed("Staff")!.Doors); // server's doors kept
        Assert.NotNull(merged.GroupNamed("Night"));
        Assert.Equal("Ada Example", merged.PersonForFob("1001")!.Name);      // server's spelling kept
        var mergedGrace = merged.PersonForFob("2002")!;
        // Her local "Staff" membership follows the server's group of that name.
        Assert.Contains(merged.GroupNamed("Staff")!.Id, mergedGrace.GroupIds);
        Assert.Contains(merged.GroupNamed("Night")!.Id, mergedGrace.GroupIds);
    }

    [Fact]
    public void A_document_with_dangling_or_duplicate_entries_is_refused()
    {
        var site = TwoPanels().WithGroup(Group("Staff", ("SER-A", 1)));

        Assert.Throws<SiteDataException>(() =>
            (site with { Doors = [new SiteDoor { PanelId = "SER-Z", DoorNo = 1, Name = "x" }] }).Validated());
        Assert.Throws<SiteDataException>(() =>
            (site with { Groups = [.. site.Groups, site.Groups[0] with { Id = "other" }] }).Validated());
        Assert.Throws<SiteDataException>(() => (site with
        {
            People =
            [
                new SitePerson { Id = "a", Name = "A", Fobs = ["7"] },
                new SitePerson { Id = "b", Name = "B", Fobs = ["007"] },
            ],
        }).Validated());
        Assert.Throws<SiteDataException>(() => (site with
        {
            People = [new SitePerson { Id = "a", Name = "A", GroupIds = ["no-such-group"] }],
        }).Validated());
        Assert.Throws<SiteDataException>(() => (site with { Schema = 99 }).Validated());
    }

    [Fact]
    public void Json_with_nulls_where_lists_belong_reads_as_empty_lists()
    {
        var data = SiteJson.Deserialize(
            """{"schema":1,"revision":3,"panels":null,"people":[{"id":"a","name":"Ada","fobs":null}]}""");
        Assert.Empty(data.Panels);
        Assert.Empty(data.People[0].Fobs);
        data.Validated();
    }

    [Fact]
    public void A_document_survives_a_json_round_trip()
    {
        var staff = Group("Staff", ("SER-A", 1));
        var site = TwoPanels().WithDoorName("SER-B", 3, "Dock").WithGroup(staff).WithFobName("1001", "Ada Example");
        site = site.WithPerson(site.People[0] with { GroupIds = [staff.Id] }) with { Revision = 7, SiteName = "Main office" };

        var back = SiteJson.Deserialize(SiteJson.Serialize(site)).Validated();

        Assert.Equal(7, back.Revision);
        Assert.Equal("Main office", back.SiteName);
        Assert.Equal("Dock", back.DoorName("SER-B", 3));
        Assert.Equal([staff.Id], back.People[0].GroupIds);
        Assert.Equal(site.Group(staff.Id)!.Doors, back.Group(staff.Id)!.Doors);
    }
}
