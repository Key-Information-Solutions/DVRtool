using DVRTool.Core;
using Xunit;

namespace DVRTool.Tests;

public class ExportBatchTests
{
    private static readonly DateTime S = new(2026, 11, 26, 4, 6, 0);
    private static readonly DateTime E = new(2026, 11, 26, 4, 10, 0);
    private const string Folder = @"C:\Exports\Incident";

    private static ExportRequest Req(string device, int ch, string? cam, DateTime? s = null, DateTime? e = null,
        Vendor vendor = Vendor.Hikvision) => new(device, vendor, ch, cam, s ?? S, e ?? E);

    [Fact]
    public void One_recorder_names_match_the_single_export()
    {
        var plans = ExportBatch.Plan([Req("Site A", 9, "SW Service"), Req("Site A", 10, "SE Service")],
            Folder, RemuxContainer.Mp4, _ => false);

        Assert.All(plans, p => Assert.True(p.Ready));
        Assert.Equal(@"C:\Exports\Incident\SW Service ch9_20261126_040600-041000.mp4", plans[0].Plan!.FinalPath);
        Assert.Equal(@"C:\Exports\Incident\SE Service ch10_20261126_040600-041000.mp4", plans[1].Plan!.FinalPath);
        Assert.Equal(plans[0].Plan!.FinalPath + ".raw", plans[0].Plan!.DownloadPath);
    }

    [Fact]
    public void Several_recorders_put_the_recorder_in_front()
    {
        var plans = ExportBatch.Plan(
            [Req("Site B", 1, "Front Door"), Req("Site C", 1, "Front Door", S.AddHours(-1), E.AddHours(-1))],
            Folder, RemuxContainer.Mp4, _ => false);

        Assert.Equal("Site B - Front Door ch1_20261126_040600-041000.mp4", Path.GetFileName(plans[0].Plan!.FinalPath));
        Assert.Equal("Site C - Front Door ch1_20261126_030600-031000.mp4", Path.GetFileName(plans[1].Plan!.FinalPath));
    }

    [Fact]
    public void The_same_clip_twice_gets_numbered_not_overwritten()
    {
        var plans = ExportBatch.Plan([Req("A", 2, "Gate"), Req("A", 2, "Gate"), Req("A", 2, "Gate")],
            Folder, RemuxContainer.Mp4, _ => false);

        Assert.Equal(
            ["Gate ch2_20261126_040600-041000.mp4", "Gate ch2_20261126_040600-041000 (2).mp4", "Gate ch2_20261126_040600-041000 (3).mp4"],
            plans.Select(p => Path.GetFileName(p.Plan!.FinalPath)));
    }

    [Fact]
    public void An_existing_file_is_refused_and_the_rest_go_ahead()
    {
        string taken = Path.Combine(Folder, "Gate ch2_20261126_040600-041000.mp4");
        var plans = ExportBatch.Plan([Req("A", 2, "Gate"), Req("A", 3, "Lot")], Folder, RemuxContainer.Mp4,
            p => string.Equals(p, taken, StringComparison.OrdinalIgnoreCase));

        Assert.False(plans[0].Ready);
        Assert.Contains("already exists", plans[0].Refusal);
        Assert.True(plans[1].Ready);
    }

    [Fact]
    public void Raw_exports_use_the_vendor_container_and_need_no_remux()
    {
        var plans = ExportBatch.Plan([Req("A", 1, "Cam", vendor: Vendor.Dahua), Req("A", 2, "Cam2")],
            Folder, null, _ => false);

        Assert.EndsWith(".dav", plans[0].Plan!.FinalPath);
        Assert.False(plans[0].Plan!.NeedsRemux);
        Assert.Equal(plans[0].Plan!.FinalPath, plans[0].Plan!.DownloadPath);
        Assert.False(plans[1].Plan!.NeedsRemux);
    }

    [Fact]
    public void Matroska_is_honoured()
    {
        var plan = ExportBatch.Plan([Req("A", 1, "Cam")], Folder, RemuxContainer.Matroska, _ => false)[0];
        Assert.EndsWith(".mkv", plan.Plan!.FinalPath);
        Assert.Equal(RemuxContainer.Matroska, plan.Plan.Container);
    }

    [Fact]
    public void Bad_windows_are_refused_with_a_reason()
    {
        var plans = ExportBatch.Plan(
            [Req("A", 1, "Cam", S, S), Req("A", 1, "Cam", S, S.AddHours(25)), Req("A", 0, "Cam")],
            Folder, RemuxContainer.Mp4, _ => false);

        Assert.All(plans, p => Assert.False(p.Ready));
        Assert.Contains("after its start", plans[0].Refusal);
        Assert.Contains("24 hours", plans[1].Refusal);
        Assert.Equal("No channel.", plans[2].Refusal);
    }

    [Fact]
    public void A_clip_across_midnight_carries_both_dates()
    {
        Assert.Equal("ch4_20261128_234500-20261129_001500",
            ExportBatch.Stamp(4, new DateTime(2026, 11, 28, 23, 45, 0), new DateTime(2026, 11, 29, 0, 15, 0)));
    }

    [Fact]
    public void A_camera_name_with_path_characters_cannot_escape_the_folder()
    {
        var plan = ExportBatch.Plan([Req(@"..\..\Site", 1, @"..\..\Windows\evil")], Folder, RemuxContainer.Mp4, _ => false)[0];
        Assert.Equal(Folder, Path.GetDirectoryName(plan.Plan!.FinalPath));
    }

    [Theory]
    [InlineData("2026-11-28 22:40", 2026, 11, 28, 22, 40, 0)]
    [InlineData("2026-11-28 22:40:15", 2026, 11, 28, 22, 40, 15)]
    [InlineData("7:05", 2026, 11, 26, 7, 5, 0)]     // bare time keeps the row's day
    [InlineData("07:05:30", 2026, 11, 26, 7, 5, 30)]
    public void Row_times_parse(string text, int y, int mo, int d, int h, int mi, int s) =>
        Assert.Equal(new DateTime(y, mo, d, h, mi, s), ExportBatch.ParseTime(text, S));

    [Theory]
    [InlineData("")]
    [InlineData("22:60")]
    [InlineData("tomorrow")]
    [InlineData("2026-13-01 10:00")]
    public void Row_times_that_are_not_times_are_null(string text) =>
        Assert.Null(ExportBatch.ParseTime(text, S));

    [Theory]
    [InlineData("9", new[] { 9 })]
    [InlineData("2,5,9", new[] { 2, 5, 9 })]
    [InlineData("1-4", new[] { 1, 2, 3, 4 })]
    [InlineData("1-3, 7 ,2", new[] { 1, 2, 3, 7 })]
    public void Channel_lists_parse(string text, int[] expected) =>
        Assert.Equal(expected, ExportBatch.ParseChannels(text));

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("2,,5")]
    [InlineData("5-2")]
    [InlineData("a")]
    [InlineData("1-999")]
    public void Bad_channel_lists_are_null(string text) =>
        Assert.Null(ExportBatch.ParseChannels(text));
}
