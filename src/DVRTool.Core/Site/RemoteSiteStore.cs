using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace DVRTool.Core.Site;

/// <summary>
/// Site data held by the on-site server (<c>docs/site-server.md</c>), reached over HTTPS with
/// this workstation's key.
/// </summary>
/// <remarks>
/// <para>
/// <b>The certificate is pinned, not validated.</b> The server's certificate is self-signed, so
/// chain validation would fail by design; what is checked is that its SHA-256 is the one the
/// pairing code carried. That is stronger than a public certificate would be here: no
/// certificate authority, and no name on a customer LAN, is trusted at all.
/// </para>
/// <para>
/// A write is <c>GET</c> → apply the change → <c>PUT If-Match: revision</c>. A 409 means another
/// workstation saved first; the change is re-applied to what the server now holds and sent
/// again, so two people editing different groups never overwrite each other.
/// </para>
/// <para>
/// Every document that arrives is also written to <see cref="CachePath"/>. When the server is
/// off, the names are still on screen — read-only, and labelled as a copy — because "who is
/// fob 4471?" should not depend on one PC being awake.
/// </para>
/// </remarks>
public sealed class RemoteSiteStore : ISiteStore, IDisposable
{
    private const int MaxAttempts = 6;

    private readonly SiteConnection _connection;
    private readonly HttpClient _http;
    private readonly string _cachePath;
    private string? _role;

    public static string DefaultCachePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DVRTool", "site-cache.json");

    public RemoteSiteStore(SiteConnection connection, string? cachePath = null,
        HttpMessageHandler? handler = null)
    {
        _connection = connection;
        _cachePath = cachePath ?? DefaultCachePath;
        _http = new HttpClient(handler ?? PinnedHandler(connection.CertSha256))
        {
            BaseAddress = connection.BaseUri,
            Timeout = TimeSpan.FromSeconds(20),
        };
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", connection.Token);
    }

    public string CachePath => _cachePath;
    public SiteConnection Connection => _connection;

    public string Description =>
        $"the site server at {_connection.BaseUri.Host}" +
        (_connection.SiteName is { Length: > 0 } name ? $" ({name})" : "");

    public bool IsShared => true;

    /// <summary>True until the server has said this key is read-only.</summary>
    public bool CanWrite => _role != SiteRoles.Read;

    /// <summary>A handler that accepts exactly one certificate, by fingerprint.</summary>
    public static SocketsHttpHandler PinnedHandler(string certSha256) => new()
    {
        ConnectTimeout = TimeSpan.FromSeconds(6),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        // A LAN service: a proxy configured for the internet has no business in between.
        UseProxy = false,
        SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                certificate is not null && FixedTimeEquals(Fingerprint(certificate), certSha256),
        },
    };

    public static string Fingerprint(X509Certificate certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    private static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(a.ToUpperInvariant()), Encoding.ASCII.GetBytes(b.ToUpperInvariant()));

    /// <summary>Asks the server who it is and what this key may do.</summary>
    public async Task<SiteServerInfo> GetInfoAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "api/v1/info"), ct)
            .ConfigureAwait(false);
        await EnsureOkAsync(response, ct).ConfigureAwait(false);
        var info = JsonSerializer.Deserialize<SiteServerInfo>(
                       await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), SiteJson.Options)
                   ?? throw new SiteStoreException("The site server sent an empty answer.");
        _role = info.Role;
        return info;
    }

    public async Task<SiteData> LoadAsync(CancellationToken ct = default)
    {
        var data = await GetAsync(ct).ConfigureAwait(false);
        SaveCache(data);
        return data;
    }

    public async Task<SiteData> UpdateAsync(Func<SiteData, SiteData> change, CancellationToken ct = default)
    {
        for (int attempt = 1; ; attempt++)
        {
            var current = await GetAsync(ct).ConfigureAwait(false);
            var next = change(current);
            if (ReferenceEquals(next, current))
            {
                SaveCache(current);
                return current;
            }
            next.Validated();

            using var request = new HttpRequestMessage(HttpMethod.Put, "api/v1/site")
            {
                Content = new StringContent(SiteJson.Serialize(next), Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("If-Match", $"\"{current.Revision}\"");
            using var response = await SendAsync(request, ct).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Conflict && attempt < MaxAttempts)
                continue; // somebody else saved first: re-read and re-apply
            await EnsureOkAsync(response, ct).ConfigureAwait(false);

            var stored = SiteJson.Deserialize(
                await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            SaveCache(stored);
            return stored;
        }
    }

    private async Task<SiteData> GetAsync(CancellationToken ct)
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "api/v1/site"), ct)
            .ConfigureAwait(false);
        await EnsureOkAsync(response, ct).ConfigureAwait(false);
        if (response.Headers.TryGetValues("X-DVRTool-Role", out var roles))
            _role = roles.FirstOrDefault() ?? _role;
        try
        {
            return SiteJson.Deserialize(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (SiteDataException ex)
        {
            throw new SiteStoreException($"The site server sent data this DVRTool cannot read: {ex.Message}", ex);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.InnerException is System.Security.Authentication.AuthenticationException)
        {
            // Reached something on that address, and it is not the server this computer was
            // paired with. Never "offline": a cached copy must not paper over an impostor.
            throw new SiteStoreException(
                $"The computer answering at {_connection.BaseUri.Host} is not the site server this " +
                "computer was paired with (its certificate is different). If the server was " +
                "reinstalled, pair this computer again.", ex) { Refused = true };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException ||
                                   (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            throw new SiteStoreException(
                $"The site server at {_connection.BaseUri.Host} cannot be reached. Is that " +
                "computer on, and is this one on the same network?", ex) { Offline = true };
        }
    }

    private async Task EnsureOkAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;
        string detail = "";
        try
        {
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error))
                detail = error.GetString() ?? "";
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException)
        {
        }

        throw response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new SiteStoreException(
                "The site server no longer accepts this computer's key — it may have been " +
                "revoked. Pair this computer again.") { Refused = true },
            HttpStatusCode.Forbidden => new SiteStoreException(
                "This computer is paired read-only: it can see the site's names and groups but " +
                "not change them.") { Refused = true },
            HttpStatusCode.Conflict => new SiteStoreException(
                "Other workstations kept changing the site data at the same time. Try again."),
            HttpStatusCode.UnprocessableEntity => new SiteDataException(
                detail.Length > 0 ? detail : "The site server refused the change."),
            _ => new SiteStoreException(
                $"The site server answered {(int)response.StatusCode}" +
                (detail.Length > 0 ? $": {detail}" : ".")),
        };
    }

    // ----- the offline copy -----

    private void SaveCache(SiteData data)
    {
        try
        {
            AtomicFile.WriteAllText(_cachePath, SiteJson.Serialize(data));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A convenience copy; the server still has the truth.
        }
    }

    /// <summary>
    /// The last document this computer received from the server, and when — for showing names
    /// while the server is unreachable. Null when there is none.
    /// </summary>
    public (SiteData Data, DateTime SavedAt)? TryLoadCached()
    {
        try
        {
            if (!File.Exists(_cachePath))
                return null;
            return (SiteJson.Deserialize(File.ReadAllText(_cachePath)),
                File.GetLastWriteTime(_cachePath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SiteDataException)
        {
            return null;
        }
    }

    public void Dispose() => _http.Dispose();
}
