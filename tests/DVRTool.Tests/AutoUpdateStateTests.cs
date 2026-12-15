using DVRTool.Core.Updates;
using Xunit;

namespace DVRTool.Tests;

public class AutoUpdateStateTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly Version V140 = new(1, 4, 0);

    [Fact]
    public void Nothing_to_tidy_returns_an_equal_state_and_no_notes()
    {
        var s = new AutoUpdateState(Auto: true, PendingVersion: "1.5.0");
        Assert.Equal(s, s.Housekeep(V140, T0, out var notes));
        Assert.Empty(notes);
    }

    [Fact]
    public void Pending_at_or_below_installed_is_cleared()
    {
        var s = new AutoUpdateState(Auto: true, PendingVersion: "1.4.0").Housekeep(V140, T0, out var notes);
        Assert.Null(s.PendingVersion);
        Assert.Single(notes);
        Assert.Null(new AutoUpdateState(PendingVersion: "garbage").Housekeep(V140, T0, out _).PendingVersion);
    }

    [Fact]
    public void Landed_install_clears_installing_and_failed()
    {
        var s = new AutoUpdateState(Auto: true, InstallingVersion: "1.4.0", InstallingSinceUtc: T0,
            FailedVersion: "1.4.0", FailCount: 2).Housekeep(V140, T0, out _);
        Assert.Equal(new AutoUpdateState(Auto: true), s);
    }

    [Fact]
    public void Install_younger_than_30_minutes_is_left_alone()
    {
        var s = new AutoUpdateState(InstallingVersion: "1.5.0", InstallingSinceUtc: T0.AddMinutes(-29));
        Assert.Equal(s, s.Housekeep(V140, T0, out _));
    }

    [Fact]
    public void Install_older_than_30_minutes_counts_against_its_version()
    {
        var first = new AutoUpdateState(InstallingVersion: "1.5.0", InstallingSinceUtc: T0.AddMinutes(-30))
            .Housekeep(V140, T0, out _);
        Assert.Null(first.InstallingVersion);
        Assert.Null(first.InstallingSinceUtc);
        Assert.Equal(("1.5.0", 1), (first.FailedVersion, first.FailCount));

        var second = (first with { InstallingVersion = "1.5.0", InstallingSinceUtc = T0.AddHours(-2) })
            .Housekeep(V140, T0, out _);
        Assert.Equal(2, second.FailCount);

        // A different version restarts the count.
        var other = (second with { InstallingVersion = "1.5.1", InstallingSinceUtc = T0.AddHours(-2) })
            .Housekeep(V140, T0, out _);
        Assert.Equal(("1.5.1", 1), (other.FailedVersion, other.FailCount));
    }

    [Fact]
    public void Install_with_no_or_future_start_counts_as_stale()
    {
        Assert.Equal(1, new AutoUpdateState(InstallingVersion: "1.5.0").Housekeep(V140, T0, out _).FailCount);
        Assert.Equal(1, new AutoUpdateState(InstallingVersion: "1.5.0", InstallingSinceUtc: T0.AddDays(3))
            .Housekeep(V140, T0, out _).FailCount);
    }

    [Fact]
    public void Given_up_only_at_three_and_only_for_that_version()
    {
        var s = new AutoUpdateState(FailedVersion: "1.5.0", FailCount: 3);
        Assert.True(s.HasGivenUpOn(new Version(1, 5, 0)));
        Assert.False(s.HasGivenUpOn(new Version(1, 5, 1)));
        Assert.False((s with { FailCount = 2 }).HasGivenUpOn(new Version(1, 5, 0)));
    }

    [Fact]
    public void Gui_is_held_only_during_a_fresh_install_of_a_newer_version()
    {
        var s = new AutoUpdateState(InstallingVersion: "1.5.0", InstallingSinceUtc: T0.AddMinutes(-2));
        Assert.True(s.ShouldHoldGuiStartup("1.4.0", T0));
        Assert.True(s.ShouldHoldGuiStartup(null, T0)); // mid-upgrade: old key gone, new not written
        Assert.False(s.ShouldHoldGuiStartup("1.5.0", T0)); // landed
        Assert.False(s.ShouldHoldGuiStartup("1.4.0", T0.AddMinutes(9))); // > 10 min after the start
        Assert.False((s with { InstallingSinceUtc = T0.AddMinutes(30) }).ShouldHoldGuiStartup("1.4.0", T0));
        Assert.False(new AutoUpdateState().ShouldHoldGuiStartup("1.4.0", T0));
        Assert.False((s with { InstallingSinceUtc = null }).ShouldHoldGuiStartup("1.4.0", T0));
    }

    [Fact]
    public void Value_names_never_include_the_msi_owned_policy_flag()
    {
        Assert.DoesNotContain("Enabled", AutoUpdateState.ValueNames);
        Assert.Contains("Auto", AutoUpdateState.ValueNames);
        Assert.Contains("PendingVersion", AutoUpdateState.ValueNames);
        Assert.Contains("FailCount", AutoUpdateState.ValueNames);
    }
}
