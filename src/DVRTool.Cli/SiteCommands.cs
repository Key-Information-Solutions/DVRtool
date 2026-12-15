using DVRTool.Core.Site;

namespace DVRTool.Cli;

/// <summary>
/// <c>dvrtool site …</c> — this workstation's side of the site data: where it lives, pairing
/// with a site server, and moving the names this computer already holds up to it.
/// </summary>
internal static class SiteCommands
{
    private const string Usage = """
        dvrtool site — the door names, people and door groups this computer works from

        Usage:
          dvrtool site status
          dvrtool site connect [--code <pairing code>]
          dvrtool site push
          dvrtool site disconnect
          dvrtool site export --out <file>

        Subcommands:
          status      Where the site data lives (this computer, or a site server) and what
                      it holds.
          connect     Pairs this computer with a site server, using a code made there by
                      `dvrtool server pair`. Omit --code to be asked for it (a code on the
                      command line stays in the shell history, and it is a key).
          push        Copies what this computer has been holding locally — the imported
                      names, door names, groups — up to the site server. A merge: nothing
                      already on the server is overwritten.
          disconnect  Forgets the pairing; this computer goes back to its own local data,
                      which starts as a copy of what the server held.
          export      Writes the current site data to a JSON file.

        Without a pairing, site data is a file on this computer and other workstations do
        not see it. See docs/site-server.md.
        """;

    internal static bool TryRunHelp(string subcommand, Dictionary<string, string> opts, out int exitCode)
    {
        exitCode = 0;
        if (subcommand.Length > 0 && subcommand != "help" && !opts.ContainsKey("help"))
            return false;
        Console.WriteLine(Usage);
        exitCode = subcommand.Length == 0 && !opts.ContainsKey("help") ? 2 : 0;
        return true;
    }

    internal static async Task<int> RunAsync(string subcommand, Dictionary<string, string> opts,
        CancellationToken ct)
    {
        try
        {
            switch (subcommand)
            {
                case "status":
                    return await StatusAsync(ct);
                case "connect":
                    return await ConnectAsync(opts, ct);
                case "push":
                    return await PushAsync(ct);
                case "disconnect":
                    if (SiteConnectionStore.Load() is null)
                    {
                        Console.WriteLine("This computer is not paired with a site server.");
                        return 0;
                    }
                    bool kept = await SitePairing.DisconnectAsync(ct);
                    Console.WriteLine("Disconnected. This computer now uses its own local site data " +
                                      $"({LocalSiteStore.DefaultPath})" +
                                      (kept ? ", which starts as a copy of what the server held." : "."));
                    return 0;
                case "export":
                {
                    string path = opts.GetValueOrDefault("out") is { Length: > 0 } o
                        ? o
                        : throw new ArgumentException("export needs --out <file>");
                    var data = await SiteStores.Open().LoadAsync(ct);
                    File.WriteAllText(path, SiteJson.Serialize(data));
                    Console.WriteLine($"Wrote {data.People.Count} people, {data.Groups.Count} groups and " +
                                      $"{data.Doors.Count} door names to {path}.");
                    return 0;
                }
                default:
                    Console.Error.WriteLine($"error: unknown site subcommand '{subcommand}'\n");
                    Console.WriteLine(Usage);
                    return 2;
            }
        }
        catch (Exception ex) when (ex is SiteStoreException or SiteDataException or ArgumentException
                                       or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> StatusAsync(CancellationToken ct)
    {
        var store = SiteStores.Open();
        Console.WriteLine($"Site data:  {store.Description}");
        if (store is RemoteSiteStore remote)
        {
            var info = await remote.GetInfoAsync(ct);
            Console.WriteLine($"Server:     {remote.Connection.Url} — DVRTool {info.Version}");
            Console.WriteLine($"This PC:    paired as \"{info.KeyName}\" ({(info.CanWrite ? "can edit" : "read-only")})");
        }
        var data = await store.LoadAsync(ct);
        Console.WriteLine($"Holds:      {data.People.Count} people, {data.Groups.Count} groups, " +
                          $"{data.Panels.Count} panels, {data.Doors.Count} named doors (revision {data.Revision})");
        if (data.UpdatedAtUtc is { } at)
            Console.WriteLine($"Last saved: {at.ToLocalTime():yyyy-MM-dd HH:mm} by {data.UpdatedBy}");
        return 0;
    }

    private static async Task<int> ConnectAsync(Dictionary<string, string> opts, CancellationToken ct)
    {
        string? code = opts.GetValueOrDefault("code");
        if (string.IsNullOrWhiteSpace(code))
            code = Environment.GetEnvironmentVariable("DVRTOOL_SITE_CODE");
        if (string.IsNullOrWhiteSpace(code))
        {
            Console.Write("Pairing code: ");
            code = Console.ReadLine();
        }
        if (!SiteJoinCode.TryDecode(code, out var connection, out string error))
        {
            Console.Error.WriteLine($"error: {error}");
            return 2;
        }

        // Proven before it is saved: a code for a server that is off, or one that has since
        // been revoked, fails here and leaves the old setup in place (SitePairing).
        var paired = await SitePairing.ConnectAsync(code, ct);
        var (info, data, local) = (paired.Info, paired.Server, paired.Local);

        Console.WriteLine($"Paired with {connection.Url} as \"{info.KeyName}\" " +
                          $"({(info.CanWrite ? "can edit" : "read-only")}).");
        Console.WriteLine($"The server holds {data.People.Count} people, {data.Groups.Count} groups and " +
                          $"{data.Doors.Count} door names.");
        if (paired.HasLocalDataToOffer)
            Console.WriteLine($"This computer was holding {local.People.Count} people and {local.Groups.Count} " +
                              "groups of its own — `dvrtool site push` copies them up to the server.");
        return 0;
    }

    private static async Task<int> PushAsync(CancellationToken ct)
    {
        if (SiteStores.Open() is not RemoteSiteStore remote)
        {
            Console.Error.WriteLine("error: this computer is not paired with a site server (`dvrtool site connect`).");
            return 2;
        }
        var local = await new LocalSiteStore().LoadAsync(ct);
        if (local.IsEmpty)
        {
            Console.WriteLine("This computer holds no local site data to push.");
            return 0;
        }
        var before = await remote.LoadAsync(ct);
        var after = await remote.UpdateAsync(server => server.MergedWith(local), ct);
        SiteStores.MirrorNames(after);
        Console.WriteLine($"Merged this computer's data into {remote.Description}: " +
                          $"people {before.People.Count} → {after.People.Count}, " +
                          $"groups {before.Groups.Count} → {after.Groups.Count}, " +
                          $"door names {before.Doors.Count} → {after.Doors.Count}.");
        return 0;
    }
}
