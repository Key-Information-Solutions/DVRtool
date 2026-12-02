using System.Text.Json;
using DVRTool.Core;
using Xunit;

namespace DVRTool.Tests;

/// <summary>
/// A record with an on-site (LAN) address for a site with no hairpin NAT: the LAN route is
/// tried first, the WAN route is the fallback, and nothing is probed twice per network.
/// </summary>
public class EndpointResolverTests
{
    private sealed class FakeNetwork
    {
        public HashSet<string> Up { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Probed { get; } = [];

        public Task<bool> Probe(string host, int port, TimeSpan timeout, CancellationToken ct)
        {
            lock (Probed)
                Probed.Add($"{host}:{port}");
            return Task.FromResult(Up.Contains($"{host}:{port}"));
        }
    }

    private static SavedDevice Device(params DeviceEndpoint[] alternates) => new()
    {
        Name = "Site X",
        Host = "203.0.113.10",
        HttpPort = 8081,
        RtspPort = 5541,
        SdkPort = 8001,
        AlternateEndpoints = alternates.ToList(),
    };

    private static DeviceEndpoint Lan(string host = "192.168.1.64") =>
        new() { Host = host, HttpPort = 80, RtspPort = 554, SdkPort = 8000 };

    [Fact]
    public async Task OnSiteAddressAnsweringIsChosen()
    {
        var net = new FakeNetwork();
        net.Up.Add("192.168.1.64:80");
        var resolver = new EndpointResolver(net.Probe);

        var choice = await resolver.ResolveAsync(Device(Lan()));

        Assert.True(choice.IsAlternate);
        Assert.Equal("192.168.1.64", choice.Endpoint.Host);
        Assert.Equal(554, choice.Endpoint.RtspPort);
        Assert.Equal("on-site 192.168.1.64", choice.Describe());
    }

    [Fact]
    public async Task OffSiteFallsOverToPrimaryWithItsOwnPorts()
    {
        var net = new FakeNetwork();
        var resolver = new EndpointResolver(net.Probe);

        var choice = await resolver.ResolveAsync(Device(Lan()));

        Assert.False(choice.IsAlternate);
        Assert.Equal("203.0.113.10", choice.Endpoint.Host);
        Assert.Equal(8081, choice.Endpoint.HttpPort);
        Assert.Equal(5541, choice.Endpoint.RtspPort);
        Assert.Equal("", choice.Describe());
    }

    [Fact]
    public async Task PrimaryIsNeverProbed()
    {
        // The primary is the last resort whatever happens, so dialing it first would only
        // cost time — and from inside a no-hairpin site it may hang or hit the router.
        var net = new FakeNetwork();
        var resolver = new EndpointResolver(net.Probe);

        await resolver.ResolveAsync(Device(Lan()));

        Assert.Equal(["192.168.1.64:80"], net.Probed);
    }

    [Fact]
    public async Task AlternatesAreTriedInTheOperatorsOrder()
    {
        var net = new FakeNetwork();
        net.Up.Add("10.0.0.5:80");
        net.Up.Add("192.168.1.64:80");
        var resolver = new EndpointResolver(net.Probe);

        var choice = await resolver.ResolveAsync(Device(Lan("192.168.1.64"), Lan("10.0.0.5")));

        Assert.Equal("192.168.1.64", choice.Endpoint.Host);
    }

    [Fact]
    public async Task ChoiceIsCachedUntilInvalidated()
    {
        var net = new FakeNetwork();
        var resolver = new EndpointResolver(net.Probe);
        var device = Device(Lan());

        await resolver.ResolveAsync(device);
        await resolver.ResolveAsync(device);
        Assert.Single(net.Probed);

        // Plugging into the site's LAN raises a network change.
        net.Up.Add("192.168.1.64:80");
        resolver.Invalidate();
        var choice = await resolver.ResolveAsync(device);

        Assert.True(choice.IsAlternate);
        Assert.Equal(2, net.Probed.Count);
    }

    [Fact]
    public async Task CacheExpiresWithoutANetworkEvent()
    {
        var now = DateTimeOffset.UtcNow;
        var net = new FakeNetwork();
        var resolver = new EndpointResolver(net.Probe, clock: () => now);
        var device = Device(Lan());

        await resolver.ResolveAsync(device);
        now += EndpointResolver.CacheLifetime + TimeSpan.FromSeconds(1);
        Assert.Null(resolver.Current(device));
        await resolver.ResolveAsync(device);

        Assert.Equal(2, net.Probed.Count);
    }

    [Fact]
    public async Task DemotedAddressIsSkippedSoTheNextConnectionUsesThePrimary()
    {
        // The same private IP at another customer: it answers the TCP probe, then the
        // identity guard finds another serial and demotes it.
        var net = new FakeNetwork();
        net.Up.Add("192.168.1.64:80");
        var resolver = new EndpointResolver(net.Probe);
        var device = Device(Lan());

        Assert.True((await resolver.ResolveAsync(device)).IsAlternate);

        resolver.Demote("192.168.1.64:80");
        var choice = await resolver.ResolveAsync(device);

        Assert.False(choice.IsAlternate);
        Assert.Equal("203.0.113.10", choice.Endpoint.Host);
    }

    [Fact]
    public async Task ProbeFailureIsTreatedAsUnreachable()
    {
        var resolver = new EndpointResolver((_, _, _, _) => throw new InvalidOperationException("boom"));

        var choice = await resolver.ResolveAsync(Device(Lan()));

        Assert.False(choice.IsAlternate);
    }

    [Fact]
    public void RecordWithoutAlternatesNeverProbes()
    {
        var net = new FakeNetwork();
        var resolver = new EndpointResolver(net.Probe);

        var choice = resolver.Resolve(Device());

        Assert.False(choice.IsAlternate);
        Assert.Empty(net.Probed);
    }

    [Fact]
    public void ConnectionToAnEndpointKeepsTheRecordsCredentialsAndTls()
    {
        var device = Device(Lan());
        device.Username = "admin";
        device.UseTls = true;

        var conn = device.ToConnection(Lan());

        Assert.Equal("192.168.1.64", conn.Host);
        Assert.Equal(8000, conn.SdkPort);
        Assert.Equal("admin", conn.Username);
        Assert.True(conn.UseTls);
    }

    [Fact]
    public void IdentityKeysStayOnThePrimaryAddress()
    {
        // Channel pins, the identity binding and the fleet audit are per system, not per route.
        var device = Device(Lan());

        Assert.Equal("203.0.113.10:8081", device.Address);
        Assert.Equal("203.0.113.10", device.ToFleetRecord().Host);
    }

    [Fact]
    public void PanelsIgnoreAlternates()
    {
        // A panel's address label keys its roster and every card stamped from it.
        var panel = Device(Lan());
        panel.Kind = "panel";

        Assert.False(panel.HasAlternates);
        Assert.Single(panel.AllEndpoints());
        Assert.Equal("203.0.113.10", panel.ToPanelConnection().Host);
    }

    [Fact]
    public void BlankAlternateRowsAreIgnored()
    {
        var device = Device(new DeviceEndpoint { Host = "  " });

        Assert.False(device.HasAlternates);
        Assert.Single(device.AllEndpoints());
    }

    [Fact]
    public void OlderRecordsWithoutTheFieldStillLoad()
    {
        const string json = """[{"Name":"Old","Host":"198.51.100.7","HttpPort":80}]""";

        var devices = JsonSerializer.Deserialize<List<SavedDevice>>(json)!;

        Assert.Empty(devices[0].AlternateEndpoints);
        Assert.False(devices[0].HasAlternates);
    }

    [Fact]
    public void AlternatesRoundTripThroughJson()
    {
        var json = JsonSerializer.Serialize(new List<SavedDevice> { Device(Lan()) });

        var back = JsonSerializer.Deserialize<List<SavedDevice>>(json)!;

        Assert.Equal(Lan(), Assert.Single(back[0].AlternateEndpoints));
    }
}
