using DVRTool.Core;
using Xunit;

namespace DVRTool.Tests;

/// <summary>The Live tab's Auto transport: which routes exist, and the order they are tried in.</summary>
public class LiveRoutePlanTests
{
    private static readonly LiveRoute[] Both = [LiveRoute.Sdk, LiveRoute.Rtsp];

    [Fact]
    public void HikvisionWithSdkPrefersSdk() =>
        Assert.Equal(Both, LiveRoutePlan.Candidates(Vendor.Hikvision, sdkInstalled: true, rtspAvailable: true));

    [Fact]
    public void NoSdkDllMeansRtspOnly() =>
        Assert.Equal([LiveRoute.Rtsp], LiveRoutePlan.Candidates(Vendor.Hikvision, sdkInstalled: false, rtspAvailable: true));

    [Theory]
    [InlineData(Vendor.Dahua)]
    [InlineData(Vendor.NxWitness)]
    public void SdkIsHikvisionOnly(Vendor vendor) =>
        Assert.Equal([LiveRoute.Rtsp], LiveRoutePlan.Candidates(vendor, sdkInstalled: true, rtspAvailable: true));

    [Fact]
    public void RelayWithNoRtspHasNoRoute() =>
        Assert.Empty(LiveRoutePlan.Candidates(Vendor.NxWitness, sdkInstalled: true, rtspAvailable: false));

    [Fact]
    public void UnprobedKeepsPreferenceOrder() =>
        Assert.Equal(Both, LiveRoutePlan.Order(Both));

    [Fact]
    public void ClosedSdkPortGoesBehindOpenRtsp() =>
        Assert.Equal([LiveRoute.Rtsp, LiveRoute.Sdk], LiveRoutePlan.Order(Both,
            new Dictionary<LiveRoute, bool?> { [LiveRoute.Sdk] = false, [LiveRoute.Rtsp] = true }));

    [Fact]
    public void ClosedSdkPortStillGoesBeforeNothing() =>
        // Both ports silent: still try both, best first — the probe is evidence, not proof.
        Assert.Equal(Both, LiveRoutePlan.Order(Both,
            new Dictionary<LiveRoute, bool?> { [LiveRoute.Sdk] = false, [LiveRoute.Rtsp] = false }));

    [Fact]
    public void AnsweredBeatsUnprobed() =>
        Assert.Equal([LiveRoute.Rtsp, LiveRoute.Sdk], LiveRoutePlan.Order(Both,
            new Dictionary<LiveRoute, bool?> { [LiveRoute.Sdk] = null, [LiveRoute.Rtsp] = true }));

    [Fact]
    public void LastGoodLeads() =>
        Assert.Equal([LiveRoute.Rtsp, LiveRoute.Sdk], LiveRoutePlan.Order(Both,
            new Dictionary<LiveRoute, bool?> { [LiveRoute.Sdk] = true, [LiveRoute.Rtsp] = true },
            lastGood: LiveRoute.Rtsp));

    [Fact]
    public void LastGoodWithClosedPortDoesNotLead() =>
        Assert.Equal(Both, LiveRoutePlan.Order(Both,
            new Dictionary<LiveRoute, bool?> { [LiveRoute.Sdk] = true, [LiveRoute.Rtsp] = false },
            lastGood: LiveRoute.Rtsp));

    [Fact]
    public void LastGoodThatIsNoLongerACandidateIsIgnored() =>
        Assert.Equal([LiveRoute.Rtsp], LiveRoutePlan.Order([LiveRoute.Rtsp], lastGood: LiveRoute.Sdk));
}
