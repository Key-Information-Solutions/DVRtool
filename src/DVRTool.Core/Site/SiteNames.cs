namespace DVRTool.Core.Site;

/// <summary>
/// Cardholder names, wherever this computer keeps them — the one door every name read and
/// write in the CLI goes through, so that a workstation paired with a site server reads and
/// changes the site's names rather than its own private file.
/// </summary>
/// <remarks>
/// The classic name map (<see cref="IdentityMapStore"/>) stays on disk as a mirror of the site
/// data: it is what an offline read falls back to, and what anything older still reads.
/// </remarks>
public static class SiteNames
{
    /// <summary>
    /// The current names, with a warning when they are a saved copy rather than a fresh read.
    /// Null map = no names anywhere yet.
    /// </summary>
    public static async Task<(IdentityMap? Map, string? Warning)> LoadAsync(CancellationToken ct = default)
    {
        var store = SiteStores.Open();
        try
        {
            var data = await store.LoadAsync(ct).ConfigureAwait(false);
            SiteStores.MirrorNames(data);
            return (data.People.Any(p => p.Fobs.Count > 0) ? data.ToIdentityMap() : null, null);
        }
        catch (SiteStoreException ex) when (store.IsShared)
        {
            // Offline or refused: the mirror is the last thing the server told this computer.
            return (IdentityMapStore.Load(),
                $"{ex.Message} Showing the names this computer last saved from it.");
        }
        finally
        {
            (store as IDisposable)?.Dispose();
        }
    }

    /// <summary>Adds an imported map (the import wins over an existing name for the same fob).</summary>
    public static Task<IdentityMap> MergeAsync(IdentityMap imported, CancellationToken ct = default) =>
        ChangeAsync(site => site.WithIdentities(imported), ct);

    /// <summary>Names one fob.</summary>
    public static Task<IdentityMap> SetAsync(CardholderIdentity identity, CancellationToken ct = default) =>
        ChangeAsync(site => site.WithFobName(identity.Fob, identity.Name, identity.Organization,
            identity.Source), ct);

    /// <summary>Forgets one fob (its holder too, when it was all they had and they are in no group).</summary>
    public static Task<IdentityMap> RemoveFobAsync(string fob, CancellationToken ct = default) =>
        ChangeAsync(site => site.WithoutFob(fob), ct);

    /// <summary>
    /// Call after a fob was revoked at the panels (<see cref="SiteData.WithFobRevoked"/>).
    /// </summary>
    /// <returns>The group member the fob was taken off, or null when nobody in a group held it.</returns>
    public static async Task<string?> ForgetRevokedFobAsync(string fob, CancellationToken ct = default)
    {
        var store = SiteStores.Open();
        try
        {
            string? name = null;
            var after = await store.UpdateAsync(site =>
            {
                // Assigned on every pass: a shared store re-applies this to a fresh copy.
                var next = site.WithFobRevoked(fob, out var holder);
                name = holder?.Name;
                return next;
            }, ct).ConfigureAwait(false);
            if (name is not null)
                SiteStores.MirrorNames(after);
            return name;
        }
        finally
        {
            (store as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Forgets every name that is not holding a door group together. Refused on a shared site:
    /// one workstation does not get to empty everybody's list.
    /// </summary>
    /// <returns>How many people were kept because they are in a group.</returns>
    public static async Task<int> ClearAsync(CancellationToken ct = default)
    {
        var store = SiteStores.Open();
        try
        {
            if (store.IsShared)
                throw new SiteStoreException(
                    "The names are shared from the site server, so they cannot be cleared from one " +
                    "computer. Remove a name by forgetting its fob, or disconnect from the server first.")
                { Refused = true };
            var after = await store.UpdateAsync(site => site with
            {
                People = site.People.Where(p => p.GroupIds.Count > 0).ToList(),
            }, ct).ConfigureAwait(false);
            if (File.Exists(IdentityMapStore.DefaultPath))
                File.Delete(IdentityMapStore.DefaultPath);
            SiteStores.MirrorNames(after);
            return after.People.Count;
        }
        finally
        {
            (store as IDisposable)?.Dispose();
        }
    }

    private static async Task<IdentityMap> ChangeAsync(Func<SiteData, SiteData> change, CancellationToken ct)
    {
        var store = SiteStores.Open();
        try
        {
            var after = await store.UpdateAsync(change, ct).ConfigureAwait(false);
            SiteStores.MirrorNames(after);
            return after.ToIdentityMap();
        }
        finally
        {
            (store as IDisposable)?.Dispose();
        }
    }
}
