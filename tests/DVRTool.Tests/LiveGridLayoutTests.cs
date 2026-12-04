using DVRTool.Core;
using Xunit;

namespace DVRTool.Tests;

/// <summary>
/// The grid arithmetic. The page cap is the one number a live measurement decided (16
/// independent LibVLC players is fine, 21 is a CPU cliff), so it is pinned here rather than
/// left to whoever next edits the XAML.
/// </summary>
public class LiveGridLayoutTests
{
    [Fact]
    public void PageCapIsSixteen()
    {
        Assert.Equal(16, LiveGridLayout.MaxTilesPerPage);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(16, 1)]
    [InlineData(17, 2)]
    [InlineData(21, 2)]
    [InlineData(32, 2)]
    [InlineData(33, 3)]
    public void PageCount(int channels, int pages)
    {
        Assert.Equal(pages, LiveGridLayout.PageCount(channels));
    }

    [Fact]
    public void PagesSliceInOrderAndTheLastIsShort()
    {
        var channels = Enumerable.Range(1, 21).ToList();
        Assert.Equal(Enumerable.Range(1, 16), LiveGridLayout.Page(channels, 0));
        Assert.Equal(Enumerable.Range(17, 5), LiveGridLayout.Page(channels, 1));
    }

    [Fact]
    public void PageIndexIsClampedNotRejected()
    {
        // A page index left over from a 32-camera system, applied to an 8-camera one.
        var channels = Enumerable.Range(1, 8).ToList();
        Assert.Equal(channels, LiveGridLayout.Page(channels, 5));
        Assert.Equal(channels, LiveGridLayout.Page(channels, -1));
        Assert.Empty(LiveGridLayout.Page(new List<int>(), 0));
        Assert.Equal(0, LiveGridLayout.ClampPage(4, 8));
        Assert.Equal(1, LiveGridLayout.ClampPage(4, 21));
        Assert.Equal(0, LiveGridLayout.ClampPage(4, 0));
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(1, 1, 1)]
    [InlineData(2, 2, 1)]
    [InlineData(3, 2, 2)]
    [InlineData(4, 2, 2)]
    [InlineData(5, 3, 2)]
    [InlineData(9, 3, 3)]
    [InlineData(10, 4, 3)]
    [InlineData(16, 4, 4)]
    public void ColumnsAndRowsAreSquareish(int tiles, int columns, int rows)
    {
        Assert.Equal(columns, LiveGridLayout.Columns(tiles));
        Assert.Equal(rows, LiveGridLayout.Rows(tiles));
    }

    [Fact]
    public void DescribeNamesThePageAndTheCameraRange()
    {
        Assert.Equal("", LiveGridLayout.Describe(0, 0));
        Assert.Equal("8 camera(s)", LiveGridLayout.Describe(0, 8));
        Assert.Equal("Page 1 / 2 · cameras 1–16 of 21", LiveGridLayout.Describe(0, 21));
        Assert.Equal("Page 2 / 2 · cameras 17–21 of 21", LiveGridLayout.Describe(1, 21));
        Assert.Equal("Page 2 / 2 · cameras 17–21 of 21", LiveGridLayout.Describe(9, 21));
    }

    [Fact]
    public void PageSizesAreTheThreeSquaresAndNeverPastTheCap()
    {
        Assert.Equal([4, 9, 16], LiveGridLayout.PageSizes);
        Assert.All(LiveGridLayout.PageSizes, s =>
        {
            Assert.InRange(s, 1, LiveGridLayout.MaxTilesPerPage);
            Assert.Equal(LiveGridLayout.Columns(s), LiveGridLayout.Rows(s));
        });
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(1, 4)]
    [InlineData(4, 4)]
    [InlineData(5, 9)]
    [InlineData(8, 9)]
    [InlineData(9, 9)]
    [InlineData(10, 16)]
    [InlineData(16, 16)]
    [InlineData(21, 16)]
    [InlineData(64, 16)]
    public void FitPageSizeIsTheSmallestThatShowsEveryCamera(int channels, int size)
    {
        Assert.Equal(size, LiveGridLayout.FitPageSize(channels));
    }

    [Fact]
    public void ASmallerPageSizePagesSooner()
    {
        var channels = Enumerable.Range(1, 10).ToList();
        Assert.Equal(3, LiveGridLayout.PageCount(10, 4));
        Assert.Equal(2, LiveGridLayout.PageCount(10, 9));
        Assert.Equal(Enumerable.Range(5, 4), LiveGridLayout.Page(channels, 1, 4));
        Assert.Equal(Enumerable.Range(9, 2), LiveGridLayout.Page(channels, 2, 4));
        Assert.Equal(2, LiveGridLayout.ClampPage(7, 10, 4));
        Assert.Equal("Page 3 / 3 · cameras 9–10 of 10", LiveGridLayout.Describe(2, 10, 4));
        Assert.Equal("4 camera(s)", LiveGridLayout.Describe(0, 4, 4));
    }

    [Fact]
    public void AZeroPageSizeIsClampedNotADivideByZero()
    {
        Assert.Equal(5, LiveGridLayout.PageCount(5, 0));
        Assert.Equal(16, LiveGridLayout.ClampPageSize(99));
    }

    [Theory]
    // 4×4 page 2 starts at camera 17; on a 2×2 that is page 5, on a 3×3 page 2 (cameras 10–18).
    [InlineData(1, 16, 4, 40, 4)]
    [InlineData(1, 16, 9, 40, 1)]
    // 2×2 page 4 starts at camera 13, which is on 4×4 page 1.
    [InlineData(3, 4, 16, 40, 0)]
    // Clamped to what the channel count allows.
    [InlineData(9, 4, 9, 21, 2)]
    [InlineData(0, 16, 4, 0, 0)]
    public void ResizingKeepsTheFirstCameraOnScreen(int page, int oldSize, int newSize, int channels, int expected)
    {
        Assert.Equal(expected, LiveGridLayout.PageAfterResize(page, oldSize, newSize, channels));
    }

    [Fact]
    public void StartsAreStaggeredButNotVisiblySlow()
    {
        // Sixteen keyframes at once were a 25–34 Mbps burst; a whole page must still be up
        // in well under two seconds.
        Assert.InRange(LiveGridLayout.StartStagger.TotalMilliseconds, 50, 120);
    }
}
