namespace DVRTool.Core.Site;

/// <summary>What connecting to a site server found.</summary>
/// <param name="Info">The server, and the name and rights of this computer's key.</param>
/// <param name="Server">What the server holds.</param>
/// <param name="Local">What this computer was holding on its own before it connected.</param>
public sealed record SitePairingResult(SiteServerInfo Info, SiteData Server, SiteData Local)
{
    /// <summary>True when this computer has names or groups of its own the server could take.</summary>
    public bool HasLocalDataToOffer => !Local.IsEmpty && Info.CanWrite;
}

/// <summary>
/// Connecting this computer to a site server and letting go of one again — the steps both
/// front ends take, in one place so they cannot differ.
/// </summary>
public static class SitePairing
{
    /// <summary>
    /// Pairs with the server a pairing code names. The pairing is proven (the server answers,
    /// its certificate is the one in the code, the key is accepted) <b>before</b> it is saved:
    /// a code for a server that is off, or one that has since been revoked, fails here and
    /// leaves this computer exactly as it was.
    /// </summary>
    /// <exception cref="SiteStoreException">The code is unusable, or the server refused or did not answer.</exception>
    public static async Task<SitePairingResult> ConnectAsync(string? code, CancellationToken ct = default)
    {
        if (!SiteJoinCode.TryDecode(code, out var connection, out string error))
            throw new SiteStoreException(error) { Refused = true };

        // Read what this computer holds on its own first: once the pairing is saved, "local"
        // is no longer what the pages open.
        var local = await new LocalSiteStore().LoadAsync(ct).ConfigureAwait(false);

        using var remote = new RemoteSiteStore(connection);
        var info = await remote.GetInfoAsync(ct).ConfigureAwait(false);
        var data = await remote.LoadAsync(ct).ConfigureAwait(false);

        // A computer whose names live only in the classic name map (it never had a site-data
        // file) must have them written down as local site data before the pairing: the mirror
        // below would otherwise replace that map with the server's copy, and `site push` —
        // which reads the local site data — would find nothing left to push. On 2026-12-16
        // pairing a workstation with a brand-new, empty server wiped its 132 names this way.
        if (!local.IsEmpty && !File.Exists(LocalSiteStore.DefaultPath))
            await new LocalSiteStore().UpdateAsync(_ => local with { }, ct).ConfigureAwait(false);

        SiteConnectionStore.Save(connection with
        {
            SiteName = info.SiteName.Length > 0 ? info.SiteName : connection.SiteName,
        });
        // Never mirror a server with fewer people over the names this computer holds; the map
        // catches up once they are pushed.
        if (data.People.Count >= local.People.Count)
            SiteStores.MirrorNames(data);
        return new SitePairingResult(info, data, local);
    }

    /// <summary>
    /// Adds this computer's own names, door names and groups to the server. What the server
    /// already says wins wherever the two disagree (<see cref="SiteData.MergedWith"/>).
    /// </summary>
    public static async Task<SiteData> PushLocalAsync(CancellationToken ct = default)
    {
        if (SiteStores.Open() is not RemoteSiteStore remote)
            throw new SiteStoreException("This computer is not connected to a site server.") { Refused = true };
        using (remote)
        {
            var local = await new LocalSiteStore().LoadAsync(ct).ConfigureAwait(false);
            if (local.IsEmpty)
                return await remote.LoadAsync(ct).ConfigureAwait(false);
            var after = await remote.UpdateAsync(server => server.MergedWith(local), ct).ConfigureAwait(false);
            SiteStores.MirrorNames(after);
            return after;
        }
    }

    /// <summary>
    /// Stops using the site server. The site's data is first copied into this computer's own
    /// file — a fresh read when the server answers, otherwise the copy saved last — so the
    /// names on screen do not vanish the moment the computer is on its own again.
    /// </summary>
    /// <returns>True when a copy of the server's data was kept.</returns>
    public static async Task<bool> DisconnectAsync(CancellationToken ct = default)
    {
        var connection = SiteConnectionStore.Load();
        if (connection is null)
            return false;

        SiteData? last = null;
        using (var remote = new RemoteSiteStore(connection))
        {
            try
            {
                last = await remote.LoadAsync(ct).ConfigureAwait(false);
            }
            catch (SiteStoreException)
            {
                last = remote.TryLoadCached()?.Data;
            }
        }

        bool kept = false;
        if (last is { IsEmpty: false } server)
        {
            // The server's version wins over whatever stale local file predates the pairing.
            var after = await new LocalSiteStore().UpdateAsync(local => server.MergedWith(local), ct)
                .ConfigureAwait(false);
            SiteStores.MirrorNames(after);
            kept = true;
        }
        SiteConnectionStore.Clear();

        // The offline copy belonged to the pairing. Left behind, it would be shown as "the
        // copy this computer saved" under whatever server this computer joins next.
        try
        {
            File.Delete(RemoteSiteStore.DefaultCachePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return kept;
    }
}
