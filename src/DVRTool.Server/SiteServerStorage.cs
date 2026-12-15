using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DVRTool.Core.Site;

namespace DVRTool.Server;

/// <summary>One workstation's key, as the server remembers it — never the key itself.</summary>
public sealed record SiteServerKey
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("role")] public required string Role { get; init; }

    /// <summary>SHA-256 of the key, hex. The key is 256 random bits, so a plain hash is enough.</summary>
    [JsonPropertyName("hash")] public required string Hash { get; init; }

    [JsonPropertyName("createdUtc")] public DateTime CreatedUtc { get; init; }
}

/// <summary>One saved revision of the site data, for the history list.</summary>
public sealed record SiteRevisionInfo(long Revision, DateTime? UpdatedAtUtc, string? UpdatedBy);

/// <summary>
/// The site server's data folder: the site document and its history, the workstation keys, the
/// server's certificate and its log.
/// </summary>
/// <remarks>
/// <para>
/// Plain files, deliberately. A site is a few hundred people and a few dozen doors; the whole
/// document is rewritten atomically on every change and the previous revisions are kept beside
/// it, so a backup is "copy this folder" and a bad edit is undone by copying one file back.
/// </para>
/// <para>
/// Everything is serialized through one lock. The keys file is re-read when its timestamp
/// moves, because <c>dvrtool server pair</c> is a separate process editing it under a running
/// service.
/// </para>
/// </remarks>
public sealed class SiteServerStorage
{
    public const int HistoryKept = 200;
    private const long MaxLogBytes = 1024 * 1024;

    private readonly object _gate = new();
    private IReadOnlyList<SiteServerKey> _keys = [];
    private DateTime _keysStamp = DateTime.MinValue;

    private sealed class ServerFile
    {
        [JsonPropertyName("serverId")] public string ServerId { get; set; } = "";
        [JsonPropertyName("port")] public int Port { get; set; } = SiteServerDefaults.Port;
    }

    private SiteServerStorage(string dataDir) => DataDir = dataDir;

    public string DataDir { get; }
    public string ServerId { get; private set; } = "";

    /// <summary>The port recorded at install time; `dvrtool server pair` reads it for the code.</summary>
    public int Port { get; private set; } = SiteServerDefaults.Port;

    private string DataPath => Path.Combine(DataDir, "site-data.json");
    private string HistoryDir => Path.Combine(DataDir, "history");
    private string KeysPath => Path.Combine(DataDir, "keys.json");
    private string ServerPath => Path.Combine(DataDir, "server.json");
    private string CertPath => Path.Combine(DataDir, "server.pfx");
    public string LogPath => Path.Combine(DataDir, "server.log");

    /// <summary>True when a server has been set up in this folder.</summary>
    public static bool Exists(string dataDir) => File.Exists(Path.Combine(dataDir, "server.json"));

    /// <summary>
    /// False when the folder exists and this account is refused a look inside. The folder is
    /// for administrators and the service only, and a file that may not be looked at reads as
    /// a file that is not there — so "nothing set up" has to be told apart from "not allowed".
    /// </summary>
    public static bool CanRead(string dataDir)
    {
        try
        {
            if (Directory.Exists(dataDir))
                _ = Directory.EnumerateFileSystemEntries(dataDir).Any();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>
    /// Opens the folder, creating the server's identity (id, certificate) on first use.
    /// </summary>
    /// <param name="port">Recorded when given; otherwise the stored port is kept.</param>
    public static SiteServerStorage Open(string dataDir, int? port = null, bool create = true)
    {
        var storage = new SiteServerStorage(Path.GetFullPath(dataDir));
        if (!create && !Exists(storage.DataDir))
            throw new SiteStoreException(CanRead(storage.DataDir)
                ? $"No site server has been set up in {storage.DataDir}. Run `dvrtool server install`."
                : $"Only an administrator can read the site server's folder ({storage.DataDir}). " +
                  "Run this from an administrator prompt.");
        Directory.CreateDirectory(storage.DataDir);
        Directory.CreateDirectory(storage.HistoryDir);

        var file = File.Exists(storage.ServerPath)
            ? JsonSerializer.Deserialize<ServerFile>(File.ReadAllText(storage.ServerPath)) ?? new ServerFile()
            : new ServerFile();
        bool changed = !File.Exists(storage.ServerPath);
        if (file.ServerId.Length == 0)
        {
            file.ServerId = Guid.NewGuid().ToString("N");
            changed = true;
        }
        if (port is int p && p != file.Port)
        {
            file.Port = p;
            changed = true;
        }
        if (changed)
            AtomicFile.WriteAllText(storage.ServerPath,
                JsonSerializer.Serialize(file, new JsonSerializerOptions { WriteIndented = true }));
        storage.ServerId = file.ServerId;
        storage.Port = file.Port;

        if (!File.Exists(storage.CertPath))
            storage.CreateCertificate();
        return storage;
    }

    // ----- certificate -----

    /// <summary>
    /// A self-signed certificate, made once. Workstations pin its fingerprint from the pairing
    /// code, so nothing about it — name, issuer, dates — is ever evaluated by a client; it only
    /// has to be the same one tomorrow. Twenty years, so "tomorrow" outlives the hardware.
    /// </summary>
    private void CreateCertificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=DVRTool Site Server", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Environment.MachineName);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());

        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(20));
        // No password: the folder's ACL is the protection, the same as for the keys beside it.
        File.WriteAllBytes(CertPath, cert.Export(X509ContentType.Pfx));
    }

    public X509Certificate2 LoadCertificate() =>
        X509CertificateLoader.LoadPkcs12FromFile(CertPath, null);

    public string CertificateFingerprint()
    {
        using var cert = LoadCertificate();
        return RemoteSiteStore.Fingerprint(cert);
    }

    // ----- the document -----

    public SiteData Read()
    {
        lock (_gate)
            return ReadUnlocked();
    }

    private SiteData ReadUnlocked() =>
        File.Exists(DataPath) ? SiteJson.Deserialize(File.ReadAllText(DataPath)) : SiteData.Empty;

    /// <summary>
    /// Stores <paramref name="proposed"/> if it was built from the revision the server still
    /// holds. Returns false, and the current document, when somebody else saved first.
    /// </summary>
    public bool TryWrite(SiteData proposed, long expectedRevision, string by, out SiteData stored)
    {
        lock (_gate)
        {
            var current = ReadUnlocked();
            if (current.Revision != expectedRevision)
            {
                stored = current;
                return false;
            }

            stored = (proposed with
            {
                Revision = current.Revision + 1,
                UpdatedAtUtc = DateTime.UtcNow,
                UpdatedBy = by,
            }).Validated();
            string json = SiteJson.Serialize(stored);
            AtomicFile.WriteAllText(DataPath, json);
            AtomicFile.WriteAllText(HistoryPath(stored.Revision), json);
            PruneHistory();
            return true;
        }
    }

    private string HistoryPath(long revision) =>
        Path.Combine(HistoryDir, $"site-data.r{revision:D8}.json");

    private void PruneHistory()
    {
        var files = Directory.GetFiles(HistoryDir, "site-data.r*.json").OrderBy(f => f).ToList();
        foreach (string old in files.Take(Math.Max(0, files.Count - HistoryKept)))
        {
            try { File.Delete(old); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public IReadOnlyList<SiteRevisionInfo> History()
    {
        lock (_gate)
        {
            var list = new List<SiteRevisionInfo>();
            foreach (string file in Directory.GetFiles(HistoryDir, "site-data.r*.json").OrderByDescending(f => f))
            {
                try
                {
                    var data = SiteJson.Deserialize(File.ReadAllText(file));
                    list.Add(new SiteRevisionInfo(data.Revision, data.UpdatedAtUtc, data.UpdatedBy));
                }
                catch (Exception ex) when (ex is IOException or SiteDataException) { }
            }
            return list;
        }
    }

    public SiteData? ReadRevision(long revision)
    {
        lock (_gate)
        {
            string path = HistoryPath(revision);
            return File.Exists(path) ? SiteJson.Deserialize(File.ReadAllText(path)) : null;
        }
    }

    // ----- workstation keys -----

    private static readonly JsonSerializerOptions KeyJson = new() { WriteIndented = true };

    public IReadOnlyList<SiteServerKey> Keys()
    {
        lock (_gate)
            return KeysUnlocked();
    }

    private IReadOnlyList<SiteServerKey> KeysUnlocked()
    {
        if (!File.Exists(KeysPath))
            return _keys = [];
        var stamp = File.GetLastWriteTimeUtc(KeysPath);
        if (stamp != _keysStamp)
        {
            _keys = JsonSerializer.Deserialize<List<SiteServerKey>>(File.ReadAllText(KeysPath), KeyJson) ?? [];
            _keysStamp = stamp;
        }
        return _keys;
    }

    /// <summary>Creates a key for one workstation and returns the secret, once.</summary>
    public (SiteServerKey Key, string Token) CreateKey(string name, string role)
    {
        name = name.Trim();
        if (name.Length is 0 or > 80)
            throw new ArgumentException("the computer's name must be 1–80 characters");
        if (role is not (SiteRoles.Edit or SiteRoles.Read))
            throw new ArgumentException("role must be edit or read");

        string token = SiteJoinCode.Base64Url(RandomNumberGenerator.GetBytes(32));
        var key = new SiteServerKey
        {
            Id = Guid.NewGuid().ToString("N")[..8],
            Name = name,
            Role = role,
            Hash = HashOf(token),
            CreatedUtc = DateTime.UtcNow,
        };
        lock (_gate)
        {
            var keys = KeysUnlocked().Append(key).ToList();
            AtomicFile.WriteAllText(KeysPath, JsonSerializer.Serialize(keys, KeyJson));
            _keysStamp = DateTime.MinValue;
        }
        return (key, token);
    }

    /// <summary>Revokes every key with this id, or this name. Returns how many went.</summary>
    public int RevokeKeys(string idOrName)
    {
        lock (_gate)
        {
            var keys = KeysUnlocked();
            var kept = keys.Where(k => k.Id != idOrName &&
                                       !string.Equals(k.Name, idOrName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (kept.Count == keys.Count)
                return 0;
            AtomicFile.WriteAllText(KeysPath, JsonSerializer.Serialize(kept, KeyJson));
            _keysStamp = DateTime.MinValue;
            return keys.Count - kept.Count;
        }
    }

    /// <summary>The key record a presented token belongs to, or null.</summary>
    public SiteServerKey? Authenticate(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200)
            return null;
        byte[] presented = Encoding.ASCII.GetBytes(HashOf(token));
        SiteServerKey? match = null;
        // Every record is compared, in constant time each, so neither which key matched nor
        // how far a wrong one got can be read off the clock.
        foreach (var key in Keys())
        {
            if (CryptographicOperations.FixedTimeEquals(presented, Encoding.ASCII.GetBytes(key.Hash)))
                match = key;
        }
        return match;
    }

    private static string HashOf(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    // ----- log -----

    /// <summary>One line in <c>server.log</c>: starts, saves and refused keys. Never throws.</summary>
    public void Log(string line)
    {
        try
        {
            lock (_gate)
            {
                var info = new FileInfo(LogPath);
                if (info.Exists && info.Length > MaxLogBytes)
                {
                    string old = LogPath + ".1";
                    File.Move(LogPath, old, overwrite: true);
                }
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

public static class SiteServerDefaults
{
    public const int Port = DVRTool.Core.Site.SiteService.DefaultPort;
    public const string ServiceName = DVRTool.Core.Site.SiteService.Name;

    public static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "DVRTool", "site-server");
}
