using System.IO;
using System.Windows;
using System.Windows.Media;
using DVRTool.Core;
using DVRTool.Core.Site;

namespace DVRTool.App;

/// <summary>
/// The site data behind the access pages — people's names, door and panel names, door groups —
/// and where it lives: this computer's own file, or the site server every workstation shares.
/// </summary>
/// <remarks>
/// <para>
/// Door panels hold fob numbers and nothing else, so everything a person reads on these pages
/// comes from here. One document, one store (<see cref="ISiteStore"/>): the pages never know
/// which kind they are talking to, only whether it can currently be written.
/// </para>
/// <para>
/// When the server cannot be reached the pages keep working from the copy this computer saved
/// last, <b>read-only</b>: a name typed into a stale copy would be lost, or worse, silently
/// overwrite a newer one, and a door change applied from stale groups would hand out doors
/// somebody has since taken away. The strip at the top of each page says so in words.
/// </para>
/// </remarks>
public partial class MainWindow
{
    private ISiteStore? _siteStore;
    private SiteData _site = SiteData.Empty;

    /// <summary>Why the site data on screen is not a fresh read, or null when it is.</summary>
    private string? _siteProblem;

    /// <summary>True once the first read has been attempted (so a page opens with data, not a flash of nothing).</summary>
    private bool _siteLoaded;

    private static readonly Brush SiteCalm = new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55));

    /// <summary>The store this computer is set up for; opened on first use, reopened after pairing.</summary>
    private ISiteStore SiteStore => _siteStore ??= SiteStores.Open();

    /// <summary>Whether a change can be saved right now — false offline, with a read-only key, or before the first read.</summary>
    private bool SiteCanWrite => _siteLoaded && _siteProblem is null && (_siteStore?.CanWrite ?? false);

    /// <summary>Drops the open store, so the next use re-reads how this computer is paired.</summary>
    private void ResetSiteStore()
    {
        (_siteStore as IDisposable)?.Dispose();
        _siteStore = null;
        _siteLoaded = false;
        _siteProblem = null;
    }

    /// <summary>
    /// Reads the site data, falling back to the last saved copy when the server is away.
    /// Never throws: whatever went wrong is on the strip.
    /// </summary>
    private async Task RefreshSiteAsync()
    {
        try
        {
            var store = SiteStore;
            _site = await store.LoadAsync();
            _siteProblem = null;
            SiteStores.MirrorNames(_site);
        }
        catch (Exception ex) when (ex is SiteStoreException or SiteDataException
                                       or IOException or UnauthorizedAccessException)
        {
            _siteProblem = ex is SiteStoreException or SiteDataException
                ? ex.Message
                : $"The names and groups kept on this computer could not be read: {ex.Message}";
            if (_siteStore is RemoteSiteStore remote && remote.TryLoadCached() is { } cached)
            {
                _site = cached.Data;
                _siteProblem += $" Showing the copy this computer saved on {cached.SavedAt.ToLocalTime():yyyy-MM-dd} at " +
                                $"{cached.SavedAt.ToLocalTime():HH:mm}; changes are switched off until the server is back.";
            }
        }
        _siteLoaded = true;
        RenderSite();
    }

    /// <summary>
    /// Saves one change to the site data and re-renders everything that shows it. Returns false
    /// (having said why) when the change was refused or could not be saved.
    /// </summary>
    private async Task<bool> ChangeSiteAsync(Func<SiteData, SiteData> change)
    {
        // Not loaded yet, or the last attempt found the server away: look again before
        // refusing, so a server that has come back does not need a button pressed first.
        if (!_siteLoaded || _siteProblem is not null)
            await RefreshSiteAsync();
        if (!SiteCanWrite)
        {
            SetStatus(_siteProblem ?? "This computer can look at the site's names and groups but not change them.");
            return false;
        }

        try
        {
            _site = await SiteStore.UpdateAsync(change);
            SiteStores.MirrorNames(_site);
            RenderSite();
            return true;
        }
        catch (SiteDataException ex)
        {
            // A rule of the data itself (two groups with one name, a fob that is already
            // somebody's): the operator needs to read this, not find it in the status bar.
            if (!_cleanupStarted)
                MessageBox.Show(this, ex.Message, "DVRTool", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        catch (Exception ex) when (ex is SiteStoreException or IOException or UnauthorizedAccessException)
        {
            // The server went away, or the key was revoked, between the read and this save.
            // What is on screen is now a copy that cannot be changed, and the strip says so.
            _siteProblem = ex.Message;
            RenderSite();
            SetStatus($"Not saved: {Shorten(ex.Message)}");
            return false;
        }
    }

    /// <summary>Everything on screen that is drawn from the site data.</summary>
    private void RenderSite()
    {
        RenderSiteStrips();
        RenderDoorGroups();
        RenderRoster();
        RefreshIdentityStatus();
    }

    /// <summary>The one-line "where are these names kept" strip on Home and both access pages.</summary>
    private void RenderSiteStrips()
    {
        string text;
        string tile;
        Brush brush = SiteCalm;
        if (_siteStore is RemoteSiteStore remote)
        {
            string host = new Uri(remote.Connection.Url).Host;
            string site = _site.SiteName.Length > 0 ? $" ({_site.SiteName})" : "";
            if (_siteProblem is not null)
            {
                text = "⚠ " + _siteProblem;
                tile = "Not reachable right now";
                brush = Brushes.DarkRed;
            }
            else
            {
                text = $"Names, door names and groups are shared: they are kept on the site server at {host}{site}, " +
                       "so every connected computer sees the same ones." +
                       (remote.CanWrite ? "" : " This computer can look but not change them.");
                tile = $"Connected to {host}";
            }
        }
        else if (_siteProblem is not null)
        {
            text = "⚠ " + _siteProblem;
            tile = "Needs attention";
            brush = Brushes.DarkRed;
        }
        else
        {
            text = "Names, door names and groups are kept on this computer only. To share them with other " +
                   "computers on site, connect to a site server.";
            tile = "Share names between computers";
        }

        foreach (var block in new[] { HomeSiteText, AccessSiteText, GroupsSiteText })
        {
            block.Text = text;
            block.Foreground = brush;
        }
        HomeSiteTileText.Text = tile;
    }

    private async void OnSiteServer(object sender, RoutedEventArgs e)
    {
        var window = new SiteServerWindow { Owner = this };
        window.ShowDialog();
        if (!window.Changed)
            return;

        // Paired, unpaired or re-pointed: forget the old store and everything read through it.
        ResetSiteStore();
        await RefreshSiteAsync();
        SetStatus(_siteStore is RemoteSiteStore
            ? "Connected to the site server — names and groups now come from it."
            : "Names and groups are kept on this computer again.");
    }
}
