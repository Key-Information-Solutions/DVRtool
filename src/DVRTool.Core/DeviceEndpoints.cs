using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DVRTool.Core;

/// <summary>
/// One more way to reach a saved system — its own host and ports, because a LAN address
/// rarely shares the WAN forward's port numbers (WAN <c>:8081</c> forwards to LAN <c>:80</c>).
/// </summary>
/// <remarks>
/// The motivating case is a site with no hairpin NAT: from inside, the public address either
/// times out or lands on the router's own web page, so a tech on site has to use the LAN IP
/// while everyone else uses the WAN one. A record carries both, and
/// <see cref="EndpointResolver"/> picks whichever answers from where this PC is right now.
/// </remarks>
public sealed record DeviceEndpoint
{
    public string Host { get; init; } = "";
    public int HttpPort { get; init; } = 80;
    public int RtspPort { get; init; } = 554;

    /// <summary>0 on a vendor with no SDK port (Nx), exactly as on <see cref="SavedDevice"/>.</summary>
    public int SdkPort { get; init; } = VendorPorts.HikvisionSdk;

    /// <summary>
    /// Whether <see cref="SdkPort"/> is the Enhanced SDK (TLS) listener. Per endpoint, because
    /// a site can forward only the plain port outside while the LAN reaches both.
    /// </summary>
    public bool SdkTls { get; init; }
}

/// <summary>Which of a record's endpoints a connection went to, for the status bar.</summary>
/// <param name="Endpoint">The endpoint chosen.</param>
/// <param name="IsAlternate">True when it is not the record's primary (WAN) address.</param>
public sealed record EndpointChoice(DeviceEndpoint Endpoint, bool IsAlternate)
{
    /// <summary>"on-site 192.168.1.64" / "" — empty for the ordinary primary route.</summary>
    public string Describe() => IsAlternate ? $"on-site {Endpoint.Host}" : "";
}

/// <summary>
/// Picks, per saved record, the first endpoint that answers: the alternates (on-site LAN
/// addresses) in order, then the primary. The answer is cached until this PC's network
/// changes, so only the first connection after plugging into a site pays for the probe.
/// </summary>
/// <remarks>
/// <para>
/// The probe is a bare TCP connect to the port DVRTool authenticates on — it proves something
/// is listening, not that it is the right box. That second question is the identity guard's,
/// and it is what makes trying a private address safe at all: 192.168.1.64 exists at half
/// the fleet's sites. When a record is bound to a serial, every action still checks it, and a
/// mismatch seen on an alternate is reported here through <see cref="Demote"/> so that
/// address is skipped (falling over to the primary) until the network changes again.
/// </para>
/// <para>
/// A failure is cached too — that is the point off site, where an unreachable private address
/// costs a full connect timeout. The timeout is short because an on-site LAN answers in
/// milliseconds; a LAN that takes longer than <see cref="ProbeTimeout"/> is not one worth
/// preferring over the WAN route.
/// </para>
/// </remarks>
public sealed class EndpointResolver
{
    /// <summary>The process-wide resolver both front ends share.</summary>
    public static EndpointResolver Shared { get; } = new(TcpProbeAsync, subscribeToNetworkChanges: true);

    /// <summary>How long one alternate gets to accept a TCP connection.</summary>
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(900);

    /// <summary>
    /// How long a choice stands without a network-change event. Belt and braces: a VPN that
    /// comes up without changing an adapter address does not raise one.
    /// </summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);

    private readonly Func<string, int, TimeSpan, CancellationToken, Task<bool>> _probe;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ConcurrentDictionary<string, (int Index, DateTimeOffset At)> _choices =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _demoted = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="probe">host, port, timeout, ct → whether a TCP connection was accepted.</param>
    public EndpointResolver(Func<string, int, TimeSpan, CancellationToken, Task<bool>> probe,
        bool subscribeToNetworkChanges = false, Func<DateTimeOffset>? clock = null)
    {
        _probe = probe;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        if (subscribeToNetworkChanges)
        {
            try
            {
                NetworkChange.NetworkAddressChanged += (_, _) => Invalidate();
                NetworkChange.NetworkAvailabilityChanged += (_, _) => Invalidate();
            }
            catch (Exception)
            {
                // No notifications on this platform: CacheLifetime still bounds staleness.
            }
        }
    }

    /// <summary>Forgets every choice and demotion — the PC moved networks.</summary>
    public void Invalidate()
    {
        _choices.Clear();
        _demoted.Clear();
    }

    /// <summary>
    /// Marks an address (<c>host:port</c>, as <see cref="DeviceIdentityGuard.AddressOf(NvrConnection)"/>
    /// formats it) as answering with the wrong hardware, so no record routes to it until the
    /// network changes. Called by the identity guard on every mismatch; harmless for a
    /// primary address, which is never skipped.
    /// </summary>
    public void Demote(string address)
    {
        _demoted[address] = 0;
        // Any record currently routed there must choose again.
        foreach (var key in _choices.Keys)
            _choices.TryRemove(key, out _);
    }

    /// <summary>The cached choice for a record, or null when it has not been resolved.</summary>
    public EndpointChoice? Current(SavedDevice device)
    {
        var all = device.AllEndpoints();
        if (all.Count == 1)
            return new EndpointChoice(all[0], false);
        return _choices.TryGetValue(Key(device), out var hit) && Fresh(hit.At) && hit.Index < all.Count
            ? new EndpointChoice(all[hit.Index], hit.Index < all.Count - 1)
            : null;
    }

    /// <summary>Resolves synchronously — for <see cref="SavedDevice.ToConnection()"/>.</summary>
    /// <remarks>
    /// Runs the probe on the thread pool so a UI caller cannot deadlock on its own context.
    /// After the first call per network it is a dictionary lookup; the GUI resolves
    /// asynchronously on device selection so the first call is normally already cached.
    /// </remarks>
    public EndpointChoice Resolve(SavedDevice device) =>
        Current(device) ?? Task.Run(() => ResolveAsync(device)).GetAwaiter().GetResult();

    /// <summary>Picks the endpoint for a record, probing the alternates when nothing is cached.</summary>
    public async Task<EndpointChoice> ResolveAsync(SavedDevice device, CancellationToken ct = default)
    {
        if (Current(device) is { } cached)
            return cached;

        var all = device.AllEndpoints();
        int primary = all.Count - 1;
        int authPortOf(DeviceEndpoint e) => device.IsPanel ? e.SdkPort : e.HttpPort;

        // All alternates at once; the first in the operator's order that answered wins.
        var candidates = Enumerable.Range(0, primary)
            .Where(i => !_demoted.ContainsKey(DeviceAddress.Format(all[i].Host, authPortOf(all[i]))))
            .ToList();
        var probes = candidates
            .Select(i => SafeProbe(all[i].Host, authPortOf(all[i]), ct))
            .ToList();
        var answers = await Task.WhenAll(probes);
        ct.ThrowIfCancellationRequested();

        int chosen = primary;
        for (int k = 0; k < candidates.Count; k++)
            if (answers[k])
            {
                chosen = candidates[k];
                break;
            }

        _choices[Key(device)] = (chosen, _clock());
        return new EndpointChoice(all[chosen], chosen != primary);
    }

    private async Task<bool> SafeProbe(string host, int port, CancellationToken ct)
    {
        if (host.Length == 0 || port <= 0)
            return false;
        try
        {
            return await _probe(host, port, ProbeTimeout, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool Fresh(DateTimeOffset at) => _clock() - at < CacheLifetime;

    // The primary pin key plus every alternate: an edited record is a different question.
    private static string Key(SavedDevice device) =>
        device.Address + "|" + string.Join(",",
            device.AlternateEndpoints.Select(e => $"{e.Host}:{e.HttpPort}:{e.RtspPort}:{e.SdkPort}:{(e.SdkTls ? "t" : "p")}"));

    /// <summary>The production probe: a TCP connect, nothing sent.</summary>
    public static async Task<bool> TcpProbeAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(host, port, limit.Token);
            return tcp.Connected;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false; // our timeout, not the caller's cancel
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
