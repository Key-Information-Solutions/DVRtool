namespace DVRTool.Core.Site;

/// <summary>
/// The site data could not be read or saved. <see cref="Exception.Message"/> is written for the
/// status bar: one sentence, no stack, nothing a non-technical operator cannot act on.
/// </summary>
public class SiteStoreException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>True when the server simply could not be reached — a cached copy is still usable.</summary>
    public bool Offline { get; init; }

    /// <summary>True when the server answered and refused this computer (revoked or read-only key).</summary>
    public bool Refused { get; init; }
}

/// <summary>
/// Where a site's names, door names and groups live: a file on this computer, or the on-site
/// server every workstation shares.
/// </summary>
/// <remarks>
/// Both implementations are the same two operations so the GUI and the CLI never branch on
/// which one they have. A change is always a function of the current document rather than a
/// document to save: on the server that is what turns "somebody else saved first" from a lost
/// update into a quiet retry.
/// </remarks>
public interface ISiteStore
{
    /// <summary>Where the data lives, for a sentence: "this computer", "the site server at …".</summary>
    string Description { get; }

    /// <summary>True when other workstations see the same data.</summary>
    bool IsShared { get; }

    /// <summary>False when this computer may look but not change (a read-only server key).</summary>
    bool CanWrite { get; }

    Task<SiteData> LoadAsync(CancellationToken ct = default);

    /// <summary>
    /// Applies <paramref name="change"/> to the current document and saves the result,
    /// re-applying it to a fresher copy when somebody else saved in between. A change that
    /// returns the same instance saves nothing.
    /// </summary>
    /// <exception cref="SiteDataException">The change itself was refused (a duplicate name, …).</exception>
    /// <exception cref="SiteStoreException">The store could not be read or written.</exception>
    Task<SiteData> UpdateAsync(Func<SiteData, SiteData> change, CancellationToken ct = default);
}

/// <summary>
/// Site data in a file on this computer — what DVRTool uses until it is pointed at a site
/// server. <c>%LOCALAPPDATA%\DVRTool\site-data.json</c>, beside the name map it grew out of.
/// </summary>
public sealed class LocalSiteStore(string? path = null, string? identityMapPath = null) : ISiteStore
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DVRTool", "site-data.json");

    public string FilePath { get; } = path ?? DefaultPath;

    public string Description => "this computer";
    public bool IsShared => false;
    public bool CanWrite => true;

    public async Task<SiteData> LoadAsync(CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try { return Read(); }
        finally { Gate.Release(); }
    }

    public async Task<SiteData> UpdateAsync(Func<SiteData, SiteData> change, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = Read();
            var next = change(current);
            if (ReferenceEquals(next, current))
                return current;
            next = (next with
            {
                Revision = current.Revision + 1,
                UpdatedAtUtc = DateTime.UtcNow,
                UpdatedBy = Environment.UserName,
            }).Validated();
            Write(next);
            return next;
        }
        finally
        {
            Gate.Release();
        }
    }

    private SiteData Read()
    {
        try
        {
            if (File.Exists(FilePath))
                return SiteJson.Deserialize(File.ReadAllText(FilePath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SiteDataException)
        {
            // Loud, unlike the update settings: a file that will not read must not be taken for
            // "no names", or the next save would replace everybody with nobody.
            throw new SiteStoreException(
                $"The site data on this computer could not be read ({FilePath}): {ex.Message}", ex);
        }

        // First run on a workstation that already imported names from iVMS: start from them
        // rather than from nothing. Nothing is written until something changes.
        try
        {
            var map = IdentityMapStore.Load(identityMapPath);
            return map is null ? SiteData.Empty : SiteData.Empty.WithIdentities(map);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or System.Text.Json.JsonException or SiteDataException)
        {
            return SiteData.Empty;
        }
    }

    private void Write(SiteData data)
    {
        try
        {
            AtomicFile.WriteAllText(FilePath, SiteJson.Serialize(data));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SiteStoreException(
                $"The site data could not be saved on this computer ({FilePath}): {ex.Message}", ex);
        }
    }
}

/// <summary>Writes a file so that a crash mid-write leaves the old contents, never half of the new.</summary>
public static class AtomicFile
{
    public static void WriteAllText(string path, string contents)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.WriteAllText(temp, contents);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}

/// <summary>Opens whichever store this computer is set up for.</summary>
public static class SiteStores
{
    /// <summary>
    /// The site server when this computer has been paired with one, the local file otherwise.
    /// A pairing file that will not read is an error, not a silent fall back to local data —
    /// the operator would be looking at one computer's names believing they were the site's.
    /// </summary>
    public static ISiteStore Open()
    {
        var connection = SiteConnectionStore.Load();
        return connection is null ? new LocalSiteStore() : new RemoteSiteStore(connection);
    }

    /// <summary>
    /// Keeps the classic name map (<see cref="IdentityMapStore"/>) in step with the site data,
    /// so everything that still reads it — `dvrtool access`, the Users matrix — sees the same
    /// names. Quiet on failure: it is a convenience copy.
    /// </summary>
    public static void MirrorNames(SiteData data)
    {
        try
        {
            if (data.People.Count > 0 || File.Exists(IdentityMapStore.DefaultPath))
                IdentityMapStore.Save(data.ToIdentityMap());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
