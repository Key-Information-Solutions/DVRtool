using Xunit;
using System.Net;
using System.Net.Sockets;
using DVRTool.Core;
using DVRTool.Core.Site;
using DVRTool.Server;

namespace DVRTool.Tests;

/// <summary>A throwaway folder that cleans up after the test.</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
        "dvrtool-tests-" + Guid.NewGuid().ToString("N")[..10]);

    public TempDir() => Directory.CreateDirectory(Path);
    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

public class LocalSiteStoreTests
{
    [Fact]
    public async Task A_change_is_saved_with_the_next_revision_and_read_back()
    {
        using var dir = new TempDir();
        var store = new LocalSiteStore(dir.File("site-data.json"), dir.File("no-map.json"));

        var saved = await store.UpdateAsync(s => s.WithFobName("1001", "Ada Example"));
        var loaded = await new LocalSiteStore(dir.File("site-data.json"), dir.File("no-map.json")).LoadAsync();

        Assert.Equal(1, saved.Revision);
        Assert.Equal("Ada Example", loaded.PersonForFob("1001")!.Name);
        Assert.NotNull(loaded.UpdatedAtUtc);
    }

    [Fact]
    public async Task A_change_that_changes_nothing_writes_nothing()
    {
        using var dir = new TempDir();
        var store = new LocalSiteStore(dir.File("site-data.json"), dir.File("no-map.json"));

        var result = await store.UpdateAsync(s => s);

        Assert.Equal(0, result.Revision);
        Assert.False(File.Exists(dir.File("site-data.json")));
    }

    [Fact]
    public async Task With_no_site_file_yet_it_starts_from_the_imported_name_map()
    {
        using var dir = new TempDir();
        IdentityMapStore.Save(IdentityMap.Build(
            [new CardholderIdentity { Fob = "1001", Name = "Ada Example", Source = "ivms-csv" }], "ivms-csv"),
            dir.File("identity-map.json"));

        var data = await new LocalSiteStore(dir.File("site-data.json"), dir.File("identity-map.json")).LoadAsync();

        Assert.Equal("Ada Example", data.PersonForFob("1001")!.Name);
        // Reading is not writing: the file appears only when something changes.
        Assert.False(File.Exists(dir.File("site-data.json")));
    }

    [Fact]
    public async Task A_site_file_that_will_not_read_is_an_error_not_an_empty_site()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("site-data.json"), "{ this is not json");
        var store = new LocalSiteStore(dir.File("site-data.json"), dir.File("no-map.json"));

        await Assert.ThrowsAsync<SiteStoreException>(() => store.LoadAsync());
        // And nothing may be saved over it.
        await Assert.ThrowsAsync<SiteStoreException>(() => store.UpdateAsync(s => s.WithFobName("1", "A")));
        Assert.Equal("{ this is not json", File.ReadAllText(dir.File("site-data.json")));
    }

    [Fact]
    public async Task A_refused_change_leaves_the_file_as_it_was()
    {
        using var dir = new TempDir();
        var store = new LocalSiteStore(dir.File("site-data.json"), dir.File("no-map.json"));
        await store.UpdateAsync(s => s.WithFobName("1001", "Ada Example"));

        await Assert.ThrowsAsync<SiteDataException>(() => store.UpdateAsync(s =>
            s.WithPerson(new SitePerson { Id = "x", Name = "Grace", Fobs = ["1001"] })));

        Assert.Equal(1, (await store.LoadAsync()).Revision);
    }
}

public class SiteJoinCodeTests
{
    private static readonly SiteConnection Sample = new(
        "https://frontdesk-pc:47601", new string('A', 64), "k3y-" + new string('x', 40), "Main office");

    [Fact]
    public void A_code_round_trips_and_survives_being_pasted_with_spaces_and_line_breaks()
    {
        string code = SiteJoinCode.Encode(Sample);
        Assert.StartsWith(SiteJoinCode.Prefix, code);

        string mangled = "  \"" + code[..30] + "\r\n   " + code[30..] + "\" ";
        Assert.True(SiteJoinCode.TryDecode(mangled, out var decoded, out string error), error);
        Assert.Equal(Sample, decoded);
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("DVRTOOL-SITE-1.not*base64")]
    [InlineData("DVRTOOL-SITE-1.e30")] // {}
    public void Anything_else_is_refused_with_a_reason(string text)
    {
        Assert.False(SiteJoinCode.TryDecode(text, out _, out string error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void A_code_for_a_plain_http_server_is_refused()
    {
        string code = SiteJoinCode.Encode(Sample with { Url = "http://frontdesk-pc:47601" });
        Assert.False(SiteJoinCode.TryDecode(code, out _, out string error));
        Assert.Contains("https", error);
    }

    [Fact]
    public void A_saved_pairing_reads_back_and_does_not_hold_the_key_in_the_clear()
    {
        using var dir = new TempDir();
        string path = dir.File("site-server.json");

        SiteConnectionStore.Save(Sample, path);

        Assert.DoesNotContain(Sample.Token, File.ReadAllText(path));
        Assert.Equal(Sample, SiteConnectionStore.Load(path));
        SiteConnectionStore.Clear(path);
        Assert.Null(SiteConnectionStore.Load(path));
    }

    [Fact]
    public void A_pairing_file_that_will_not_read_is_an_error_rather_than_a_quiet_return_to_local_data()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("site-server.json"), "{\"url\":\"https://x:1\",\"certSha256\":\"zz\",\"protectedToken\":\"AAAA\"}");
        Assert.Throws<SiteStoreException>(() => SiteConnectionStore.Load(dir.File("site-server.json")));
    }
}

/// <summary>
/// The real server on a loopback port, and the real client against it: pairing, reads, writes,
/// two workstations writing at once, a read-only key, a revoked key and an impostor.
/// </summary>
public class SiteServerTests : IAsyncLifetime
{
    private readonly TempDir _dir = new();
    private SiteServerStorage _storage = null!;
    private Microsoft.AspNetCore.Builder.WebApplication _app = null!;
    private int _port;

    public async Task InitializeAsync()
    {
        _port = FreePort();
        _storage = SiteServerStorage.Open(_dir.File("server"), _port);
        _app = SiteServerHost.Build(_storage, _port, IPAddress.Loopback);
        await _app.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _dir.Dispose();
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private RemoteSiteStore Pair(string name, string role = SiteRoles.Edit, string? fingerprint = null)
    {
        var (_, token) = _storage.CreateKey(name, role);
        var connection = new SiteConnection($"https://127.0.0.1:{_port}",
            fingerprint ?? _storage.CertificateFingerprint(), token);
        return new RemoteSiteStore(connection, _dir.File($"cache-{Guid.NewGuid():N}.json"));
    }

    [Fact]
    public async Task A_paired_workstation_reads_writes_and_is_named_in_the_saved_document()
    {
        using var desk = Pair("Front desk");

        var info = await desk.GetInfoAsync();
        var saved = await desk.UpdateAsync(s => s.WithFobName("1001", "Ada Example"));
        var loaded = await desk.LoadAsync();

        Assert.Equal("Front desk", info.KeyName);
        Assert.True(info.CanWrite);
        Assert.Equal(1, saved.Revision);
        Assert.Equal("Front desk", saved.UpdatedBy);
        Assert.Equal("Ada Example", loaded.PersonForFob("1001")!.Name);
    }

    [Fact]
    public async Task What_one_workstation_saves_another_sees()
    {
        using var desk = Pair("Front desk");
        using var office = Pair("Back office");

        await desk.UpdateAsync(s => s.WithPanelSeen("SER-A", "10.0.0.221").WithDoorName("SER-A", 1, "Front door"));

        Assert.Equal("Front door", (await office.LoadAsync()).DoorName("SER-A", 1));
    }

    [Fact]
    public async Task Two_workstations_saving_at_once_both_keep_their_change()
    {
        using var desk = Pair("Front desk");
        using var office = Pair("Back office");
        await desk.UpdateAsync(s => s.WithPanelSeen("SER-A", "10.0.0.221"));

        // The office's change is computed from a document the desk then overwrites: the first
        // PUT must be refused (409) and the change re-applied to the newer revision.
        int officeAttempts = 0;
        var officeSave = office.UpdateAsync(s =>
        {
            if (officeAttempts++ == 0)
                desk.UpdateAsync(d => d.WithFobName("1001", "Ada Example")).GetAwaiter().GetResult();
            return s.WithDoorName("SER-A", 2, "Side door");
        });
        var final = await officeSave;

        Assert.Equal(2, officeAttempts);
        Assert.Equal("Side door", final.DoorName("SER-A", 2));
        Assert.Equal("Ada Example", final.PersonForFob("1001")!.Name);
        Assert.Equal(3, final.Revision);
    }

    [Fact]
    public async Task A_read_only_key_can_look_but_not_change()
    {
        using var desk = Pair("Front desk");
        using var viewer = Pair("Lobby screen", SiteRoles.Read);
        await desk.UpdateAsync(s => s.WithFobName("1001", "Ada Example"));

        Assert.False((await viewer.GetInfoAsync()).CanWrite);
        Assert.Equal("Ada Example", (await viewer.LoadAsync()).PersonForFob("1001")!.Name);
        Assert.False(viewer.CanWrite);
        var ex = await Assert.ThrowsAsync<SiteStoreException>(() =>
            viewer.UpdateAsync(s => s.WithFobName("2002", "Grace Sample")));
        Assert.True(ex.Refused);
        Assert.Null((await desk.LoadAsync()).PersonForFob("2002"));
    }

    [Fact]
    public async Task A_revoked_key_is_refused_from_the_next_request_on()
    {
        using var desk = Pair("Front desk");
        await desk.LoadAsync();

        Assert.Equal(1, _storage.RevokeKeys("Front desk"));

        var ex = await Assert.ThrowsAsync<SiteStoreException>(() => desk.LoadAsync());
        Assert.True(ex.Refused);
        Assert.False(ex.Offline);
    }

    [Fact]
    public async Task A_server_with_a_different_certificate_is_refused_and_is_not_called_offline()
    {
        using var desk = Pair("Front desk", fingerprint: new string('0', 64));

        var ex = await Assert.ThrowsAsync<SiteStoreException>(() => desk.LoadAsync());

        Assert.True(ex.Refused);
        Assert.False(ex.Offline);
    }

    [Fact]
    public async Task With_the_server_off_the_last_copy_is_still_there_and_the_failure_says_offline()
    {
        using var desk = Pair("Front desk");
        await desk.UpdateAsync(s => s.WithFobName("1001", "Ada Example"));
        await _app.StopAsync();

        var ex = await Assert.ThrowsAsync<SiteStoreException>(() => desk.LoadAsync());
        var cached = desk.TryLoadCached();

        Assert.True(ex.Offline);
        Assert.NotNull(cached);
        Assert.Equal("Ada Example", cached.Value.Data.PersonForFob("1001")!.Name);
    }

    [Fact]
    public async Task The_server_validates_a_write_itself_and_refuses_one_without_a_revision()
    {
        using var desk = Pair("Front desk");
        var (_, token) = _storage.CreateKey("Raw client", SiteRoles.Edit);
        using var http = new HttpClient(RemoteSiteStore.PinnedHandler(_storage.CertificateFingerprint()))
        {
            BaseAddress = new Uri($"https://127.0.0.1:{_port}/"),
        };
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);

        // Two people claiming one fob: a client that skipped the rules does not get it stored.
        var bad = new StringContent(
            """{"schema":1,"people":[{"id":"a","name":"A","fobs":["7"]},{"id":"b","name":"B","fobs":["7"]}]}""",
            System.Text.Encoding.UTF8, "application/json");
        var noRevision = await http.PutAsync("api/v1/site", bad);
        Assert.Equal((HttpStatusCode)428, noRevision.StatusCode);

        var request = new HttpRequestMessage(HttpMethod.Put, "api/v1/site") { Content = bad };
        request.Headers.TryAddWithoutValidation("If-Match", "\"0\"");
        var refused = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);

        Assert.Equal(0, (await desk.LoadAsync()).Revision);
    }

    [Fact]
    public async Task No_key_means_no_data()
    {
        using var http = new HttpClient(RemoteSiteStore.PinnedHandler(_storage.CertificateFingerprint()))
        {
            BaseAddress = new Uri($"https://127.0.0.1:{_port}/"),
        };
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("api/v1/site")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("api/v1/info")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("api/v1/history")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", "not-a-real-key-not-a-real-key-123");
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("api/v1/site")).StatusCode);
    }

    [Fact]
    public async Task Every_saved_revision_is_kept_beside_the_data_and_the_keys_file_never_holds_a_key()
    {
        using var desk = Pair("Front desk");
        await desk.UpdateAsync(s => s.WithFobName("1001", "Ada Example"));
        await desk.UpdateAsync(s => s.WithFobName("1001", "Ada B. Example"));

        var history = _storage.History();
        Assert.Equal([2L, 1L], history.Select(h => h.Revision));
        Assert.Equal("Ada Example", _storage.ReadRevision(1)!.PersonForFob("1001")!.Name);

        string keys = File.ReadAllText(Path.Combine(_storage.DataDir, "keys.json"));
        Assert.DoesNotContain(desk.Connection.Token, keys);
    }
}
