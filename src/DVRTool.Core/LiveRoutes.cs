namespace DVRTool.Core;

/// <summary>A way the Live tab can carry a camera's picture.</summary>
public enum LiveRoute
{
    /// <summary>Hikvision's private protocol on the SDK port (HCNetSDK).</summary>
    Sdk,

    /// <summary>Standard RTSP on the recorder's RTSP port.</summary>
    Rtsp,
}

/// <summary>
/// The order the Live tab's <b>Auto</b> transport tries routes in. Pure, so the GUI's choice is
/// the tested one.
/// </summary>
/// <remarks>
/// <para>
/// "Best" here means <i>most likely to show a picture, and the most trustworthy when it does</i>.
/// SDK beats RTSP on both counts wherever it exists: across the fleet its port is forwarded at
/// 14 of 17 Hikvision sites against RTSP's 3, its login is pinned to the recorder's serial
/// (RTSP's is not), and its failures are exact — a login either succeeds or throws — where an
/// RTSP failure can only be inferred from the player. So SDK leads, and RTSP is the fallback.
/// </para>
/// <para>
/// A TCP probe of each route's port reorders that: a route whose port refused or timed out
/// goes to the back rather than costing a login timeout first. It still stays in the list —
/// a 900 ms probe over a slow link is evidence, not proof. And the route that last carried a
/// picture for this device goes first, so a second Play does not re-litigate the first.
/// </para>
/// </remarks>
public static class LiveRoutePlan
{
    /// <summary>The routes this device can use at all, best first.</summary>
    /// <param name="vendor">The recorder's vendor; the SDK route is Hikvision-only.</param>
    /// <param name="sdkInstalled">Whether HCNetSDK.dll is present on this workstation.</param>
    /// <param name="rtspAvailable">
    /// False when the connection cannot carry RTSP at all (Nx through the DW Cloud relay).
    /// </param>
    public static IReadOnlyList<LiveRoute> Candidates(Vendor vendor, bool sdkInstalled, bool rtspAvailable)
    {
        var routes = new List<LiveRoute>(2);
        if (vendor == Vendor.Hikvision && sdkInstalled)
            routes.Add(LiveRoute.Sdk);
        if (rtspAvailable)
            routes.Add(LiveRoute.Rtsp);
        return routes;
    }

    /// <summary>
    /// The candidates in the order to try them: the last route that worked (unless its port
    /// is now known closed), then ports that answered, then unprobed ones, then ports that did
    /// not — each group keeping the candidates' own preference order.
    /// </summary>
    /// <param name="reachable">Probe results per route; absent or null = not probed.</param>
    public static IReadOnlyList<LiveRoute> Order(IReadOnlyList<LiveRoute> candidates,
        IReadOnlyDictionary<LiveRoute, bool?>? reachable = null, LiveRoute? lastGood = null)
    {
        bool? Probe(LiveRoute r) => reachable is not null && reachable.TryGetValue(r, out var v) ? v : null;

        int Rank(LiveRoute r) =>
            r == lastGood && Probe(r) != false ? 0
            : Probe(r) switch { true => 1, null => 2, false => 3 };

        // OrderBy is stable, so ties keep the candidates' preference order.
        return candidates.Select((r, i) => (r, i))
            .OrderBy(x => Rank(x.r)).ThenBy(x => x.i)
            .Select(x => x.r)
            .ToList();
    }
}
