using System.Net;
using System.Net.Sockets;
using DVRTool.Core.Site;
using DVRTool.Server;

namespace DVRTool.Cli;

/// <summary>
/// <c>dvrtool server …</c> — set up and look after the on-site server that shares door names,
/// people and door groups between workstations (<c>docs/site-server.md</c>).
/// </summary>
/// <remarks>
/// One machine per site runs it. Nothing here talks to a recorder or a door controller: the
/// server only stores what the controllers cannot, and every workstation still reads and
/// writes the controllers itself with its own saved credentials.
/// </remarks>
internal static class ServerCommands
{
    private const string Usage = """
        dvrtool server — the on-site server that shares door names, people and door groups
                         between DVRTool workstations

        Usage:
          dvrtool server install [--port 47601] [--site-name "Main office"] [--data-dir <path>]
          dvrtool server pair --name "Front desk" [--read-only] [--host <name-or-ip>]
          dvrtool server keys
          dvrtool server revoke --name "Front desk" | --id <id>
          dvrtool server status
          dvrtool server uninstall
          dvrtool server run [--port N] [--data-dir <path>]

        Subcommands:
          install     Run once, from an elevated prompt, on the one PC that will hold the
                      site's data. Creates the Windows service (LocalService), its data
                      folder (administrators only) and a firewall rule for the port, and
                      starts it. Safe to run again to change the port.
          pair        Makes a pairing code for ONE workstation. Paste it into DVRTool on
                      that workstation (Home → Site server → Connect…) or pass it to
                      `dvrtool site connect`. The code carries that workstation's key and
                      the server's certificate fingerprint: treat it like a password, and
                      make one per computer so a lost laptop can be revoked alone.
                      --read-only makes a key that can see names and groups, not change them.
          keys        Lists the paired workstations.
          revoke      Cuts one workstation off. The others are untouched.
          status      Is the service running, where is the data, what is in it.
          uninstall   Removes the service and the firewall rule. The data folder is kept.
          run         Runs the server in this console instead of as a service (testing).

        The data folder (default C:\ProgramData\DVRTool\site-server) is plain files: the
        site data, its last 200 revisions under history\, the paired keys and the server's
        certificate. Back it up by copying it.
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
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("error: the site server runs on Windows.");
            return 1;
        }

        try
        {
            string dataDir = Value(opts, "data-dir") ?? SiteServerDefaults.DataDir;
            switch (subcommand)
            {
                case "run":
                    return await RunServerAsync(dataDir, opts, ct);
                case "install":
                    return Install(dataDir, opts);
                case "uninstall":
                    if (!RequireElevation("uninstall"))
                        return 2;
                    SiteServerSetup.Uninstall(Console.WriteLine);
                    Console.WriteLine($"The site data was kept in {dataDir}.");
                    return 0;
                case "status":
                    return Status(dataDir);
                case "pair":
                    return Pair(dataDir, opts);
                case "keys":
                    return Keys(dataDir);
                case "revoke":
                    return Revoke(dataDir, opts);
                default:
                    Console.Error.WriteLine($"error: unknown server subcommand '{subcommand}'\n");
                    Console.WriteLine(Usage);
                    return 2;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                                       or SiteStoreException or SiteDataException
                                       or UnauthorizedAccessException or IOException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            if (ex is UnauthorizedAccessException)
                Console.Error.WriteLine("       (the server's data folder is readable by administrators only — " +
                                        "use an elevated prompt)");
            return 1;
        }
    }

    private static async Task<int> RunServerAsync(string dataDir, Dictionary<string, string> opts,
        CancellationToken ct)
    {
        int? port = Value(opts, "port") is { } text ? ParsePort(text) : null;
        var storage = SiteServerStorage.Open(dataDir, port);
        if (Environment.UserInteractive)
        {
            Console.WriteLine($"DVRTool Site Server listening on port {storage.Port} (https). Data: {storage.DataDir}");
            Console.WriteLine($"Certificate fingerprint: {storage.CertificateFingerprint()}");
            Console.WriteLine("Ctrl+C to stop.");
        }
        await SiteServerHost.RunAsync(storage, storage.Port, ct);
        return 0;
    }

    private static int Install(string dataDir, Dictionary<string, string> opts)
    {
        if (!RequireElevation("install"))
            return 2;
        int port = Value(opts, "port") is { } text ? ParsePort(text) : SiteServerDefaults.Port;
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("cannot locate dvrtool.exe");

        SiteServerSetup.PrepareDataDir(dataDir);
        var storage = SiteServerStorage.Open(dataDir, port);
        if (Value(opts, "site-name") is { Length: > 0 } siteName)
        {
            var data = storage.Read();
            if (data.SiteName != siteName.Trim())
                storage.TryWrite(data with { SiteName = siteName.Trim() }, data.Revision, "install", out _);
        }
        Console.WriteLine($"Data folder: {storage.DataDir} (administrators and the service only)");
        SiteServerSetup.Install(exe, storage.DataDir, port, Console.WriteLine);

        Console.WriteLine();
        Console.WriteLine("The site server is running. Next, for each workstation (this one included):");
        Console.WriteLine("  dvrtool server pair --name \"<that computer>\"");
        Console.WriteLine("and paste the code it prints into DVRTool there: Home → Site server → Connect…");
        return 0;
    }

    private static int Status(string dataDir)
    {
        var service = SiteServerSetup.Query();
        Console.WriteLine($"Service:     {service.StatusText}" +
                          (service.ProcessId is int pid ? $" (pid {pid})" : ""));
        if (!SiteServerStorage.Exists(dataDir))
        {
            Console.WriteLine($"Data folder: {dataDir} — no server has been set up here.");
            return service.Installed ? 1 : 3;
        }

        var storage = SiteServerStorage.Open(dataDir, create: false);
        var data = storage.Read();
        Console.WriteLine($"Data folder: {storage.DataDir}");
        Console.WriteLine($"Port:        {storage.Port} (https)");
        Console.WriteLine($"Certificate: {storage.CertificateFingerprint()}");
        Console.WriteLine($"Site:        {(data.SiteName.Length > 0 ? data.SiteName : "(unnamed)")}, revision {data.Revision}" +
                          (data.UpdatedAtUtc is { } at ? $", last saved {at.ToLocalTime():yyyy-MM-dd HH:mm} by {data.UpdatedBy}" : ""));
        Console.WriteLine($"Holds:       {data.People.Count} people, {data.Groups.Count} groups, " +
                          $"{data.Panels.Count} panels, {data.Doors.Count} named doors");
        Console.WriteLine($"Paired:      {storage.Keys().Count} workstation(s) — `dvrtool server keys`");
        return service.Running ? 0 : 1;
    }

    private static int Pair(string dataDir, Dictionary<string, string> opts)
    {
        string name = Value(opts, "name")
            ?? throw new ArgumentException("pair needs --name \"<the computer this code is for>\"");
        var storage = SiteServerStorage.Open(dataDir, create: false);
        string role = opts.ContainsKey("read-only") ? SiteRoles.Read : SiteRoles.Edit;
        var (key, token) = storage.CreateKey(name, role);

        string host = Value(opts, "host") ?? Dns.GetHostName();
        var connection = new SiteConnection($"https://{host}:{storage.Port}",
            storage.CertificateFingerprint(), token, Blank(storage.Read().SiteName));

        Console.WriteLine($"Pairing code for \"{key.Name}\" ({(role == SiteRoles.Edit ? "can edit" : "read-only")}):");
        Console.WriteLine();
        Console.WriteLine($"  {SiteJoinCode.Encode(connection)}");
        Console.WriteLine();
        Console.WriteLine("On that computer: DVRTool → Home → Site server → Connect…, and paste the code.");
        Console.WriteLine("It is that computer's key — send it like a password, and make one per computer.");
        Console.WriteLine($"Server address in this code: {connection.Url}");
        var addresses = LanAddresses();
        if (Value(opts, "host") is null && addresses.Count > 0)
            Console.WriteLine("If workstations cannot find this PC by name, make the code with " +
                              $"--host {addresses[0]} instead" +
                              (addresses.Count > 1 ? $" (this PC also answers on {string.Join(", ", addresses.Skip(1))})" : "") + ".");
        return 0;
    }

    private static int Keys(string dataDir)
    {
        var keys = SiteServerStorage.Open(dataDir, create: false).Keys();
        if (keys.Count == 0)
        {
            Console.WriteLine("No workstation is paired yet. `dvrtool server pair --name \"<computer>\"`.");
            return 0;
        }
        Console.WriteLine($"{"ID",-10}{"ACCESS",-11}{"PAIRED",-18}COMPUTER");
        foreach (var key in keys.OrderBy(k => k.Name, StringComparer.OrdinalIgnoreCase))
            Console.WriteLine($"{key.Id,-10}{(key.Role == SiteRoles.Edit ? "edit" : "read-only"),-11}" +
                              $"{key.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}  {key.Name}");
        return 0;
    }

    private static int Revoke(string dataDir, Dictionary<string, string> opts)
    {
        string which = Value(opts, "id") ?? Value(opts, "name")
            ?? throw new ArgumentException("revoke needs --name \"<computer>\" or --id <id> (see `dvrtool server keys`)");
        int removed = SiteServerStorage.Open(dataDir, create: false).RevokeKeys(which);
        Console.WriteLine(removed == 0
            ? $"No paired workstation matches '{which}'."
            : $"Revoked {removed} key(s) for '{which}'. That computer can no longer read or change the site data.");
        return removed == 0 ? 1 : 0;
    }

    private static bool RequireElevation(string verb)
    {
        if (SiteServerSetup.IsElevated())
            return true;
        Console.Error.WriteLine($"error: `dvrtool server {verb}` changes a Windows service and the firewall — " +
                                "run it from an elevated (Run as administrator) prompt.");
        return false;
    }

    private static int ParsePort(string text) =>
        int.TryParse(text, out int port) && port is >= 1024 and <= 65535
            ? port
            : throw new ArgumentException($"'{text}' is not a usable port (1024–65535)");

    private static List<string> LanAddresses()
    {
        try
        {
            return Dns.GetHostAddresses(Dns.GetHostName())
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                .Select(a => a.ToString())
                .ToList();
        }
        catch (SocketException)
        {
            return [];
        }
    }

    private static string? Value(Dictionary<string, string> opts, string key) =>
        opts.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static string? Blank(string text) => text.Length == 0 ? null : text;
}
