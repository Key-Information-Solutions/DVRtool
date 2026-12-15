using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DVRTool.Core.Site;

/// <summary>What a workstation needs to reach a site server: where, which certificate, which key.</summary>
/// <param name="Url">Base address, e.g. <c>https://frontdesk-pc:47601</c>.</param>
/// <param name="CertSha256">SHA-256 of the server's certificate, hex. The only thing trusted.</param>
/// <param name="Token">This workstation's key. A secret.</param>
/// <param name="SiteName">The site's display name at pairing time.</param>
public sealed record SiteConnection(string Url, string CertSha256, string Token, string? SiteName = null)
{
    public Uri BaseUri => new(Url.TrimEnd('/') + "/");
}

/// <summary>What a server says about itself and about the key that asked.</summary>
public sealed record SiteServerInfo
{
    public string Product { get; init; } = "DVRTool Site Server";
    public string Version { get; init; } = "";
    public string SiteName { get; init; } = "";
    public string ServerId { get; init; } = "";
    public long Revision { get; init; }

    /// <summary>The name the calling key was paired under ("Front desk").</summary>
    public string KeyName { get; init; } = "";

    /// <summary><c>edit</c> or <c>read</c>.</summary>
    public string Role { get; init; } = "";

    [JsonIgnore] public bool CanWrite => Role == SiteRoles.Edit;
}

public static class SiteRoles
{
    public const string Edit = "edit";
    public const string Read = "read";
}

/// <summary>
/// The pairing code a technician carries from the server to a workstation: the address, the
/// certificate fingerprint and that workstation's key in one pasteable line.
/// </summary>
/// <remarks>
/// Carrying the fingerprint in the code is what makes the first connection safe. The server's
/// certificate is self-signed — there is no public name to issue one for on a customer LAN —
/// so a workstation that simply trusted whatever answered first could be paired with an
/// impostor. With the fingerprint delivered out of band, the workstation knows which
/// certificate to expect before it ever opens a socket.
/// </remarks>
public static class SiteJoinCode
{
    public const string Prefix = "DVRTOOL-SITE-1.";

    private sealed record Payload(
        [property: JsonPropertyName("u")] string Url,
        [property: JsonPropertyName("c")] string Cert,
        [property: JsonPropertyName("t")] string Token,
        [property: JsonPropertyName("n")] string? Name);

    public static string Encode(SiteConnection connection)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            new Payload(connection.Url, connection.CertSha256, connection.Token, connection.SiteName));
        return Prefix + Base64Url(json);
    }

    public static bool TryDecode(string? text, out SiteConnection connection, out string error)
    {
        connection = new SiteConnection("", "", "");
        // Codes get pasted out of e-mails and chat: tolerate wrapping, spaces and quotes.
        string code = new string((text ?? "").Where(c => !char.IsWhiteSpace(c) && c != '"').ToArray());
        if (!code.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            error = "That is not a DVRTool pairing code — it should start with " + Prefix;
            return false;
        }

        try
        {
            string body = code[Prefix.Length..].Replace('-', '+').Replace('_', '/');
            body = body.PadRight(body.Length + (4 - body.Length % 4) % 4, '=');
            var payload = JsonSerializer.Deserialize<Payload>(Convert.FromBase64String(body));
            if (payload is null)
            {
                error = "The pairing code is empty.";
                return false;
            }
            if (!IsUsable(payload.Url, payload.Cert, payload.Token, out string why))
            {
                error = "The pairing code is damaged: " + why;
                return false;
            }
            connection = new SiteConnection(payload.Url.TrimEnd('/'), payload.Cert.ToUpperInvariant(),
                payload.Token, payload.Name);
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            error = "The pairing code is damaged — copy the whole line again.";
            return false;
        }
    }

    /// <summary>Checks the three parts a connection cannot work without.</summary>
    public static bool IsUsable(string? url, string? cert, string? token, out string error)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            error = "the server address must be an https:// address.";
            return false;
        }
        if (cert is null || cert.Length != 64 || !cert.All(Uri.IsHexDigit))
        {
            error = "the certificate fingerprint is missing.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(token) || token.Length < 20)
        {
            error = "the key is missing.";
            return false;
        }
        error = "";
        return true;
    }

    public static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// This computer's pairing with a site server: <c>%APPDATA%\DVRTool\site-server.json</c>, the
/// key DPAPI-protected to the Windows user exactly like a saved device's password.
/// </summary>
public static class SiteConnectionStore
{
    private sealed class Stored
    {
        [JsonPropertyName("url")] public string Url { get; set; } = "";
        [JsonPropertyName("certSha256")] public string CertSha256 { get; set; } = "";
        [JsonPropertyName("protectedToken")] public string ProtectedToken { get; set; } = "";
        [JsonPropertyName("siteName")] public string? SiteName { get; set; }
    }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DVRTool",
        "site-server.json");

    /// <summary>The pairing, or null when this computer keeps its site data locally.</summary>
    /// <exception cref="SiteStoreException">A pairing file exists but cannot be used.</exception>
    public static SiteConnection? Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path))
            return null;
        try
        {
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(path))
                         ?? throw new JsonException("empty file");
#pragma warning disable CA1416 // DPAPI: Windows-only, like the product (see SavedDevice).
            string token = Encoding.UTF8.GetString(ProtectedData.Unprotect(
                Convert.FromBase64String(stored.ProtectedToken), null, DataProtectionScope.CurrentUser));
#pragma warning restore CA1416
            if (!SiteJoinCode.IsUsable(stored.Url, stored.CertSha256, token, out string why))
                throw new JsonException(why);
            return new SiteConnection(stored.Url, stored.CertSha256, token, stored.SiteName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or FormatException or CryptographicException)
        {
            throw new SiteStoreException(
                "This computer's site-server pairing could not be read. Pair it again from " +
                $"Site server… ({path}: {ex.Message})", ex);
        }
    }

    public static void Save(SiteConnection connection, string? path = null)
    {
        path ??= DefaultPath;
#pragma warning disable CA1416
        string protectedToken = Convert.ToBase64String(ProtectedData.Protect(
            Encoding.UTF8.GetBytes(connection.Token), null, DataProtectionScope.CurrentUser));
#pragma warning restore CA1416
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(new Stored
        {
            Url = connection.Url,
            CertSha256 = connection.CertSha256,
            ProtectedToken = protectedToken,
            SiteName = connection.SiteName,
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Forgets the pairing; this computer goes back to its own local data.</summary>
    public static void Clear(string? path = null)
    {
        path ??= DefaultPath;
        if (File.Exists(path))
            File.Delete(path);
    }
}
