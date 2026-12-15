using DVRTool.Core.Updates;
using DVRTool.Server;

namespace DVRTool.Cli;

/// <summary>
/// <c>dvrtool setup …</c> — hooks the MSI runs as deferred, non-impersonated (SYSTEM) custom
/// actions. Hidden: not in the main usage text, not meant to be typed.
/// </summary>
/// <remarks>
/// <para>
/// Every verb exits 0 whatever happens. An installer hook that fails the install would roll a
/// working DVRTool back over something optional (and the MSI marks the actions
/// <c>Return="ignore"</c> as well); problems go to stderr, which lands in a verbose MSI log.
/// </para>
/// <para>
/// One concern per method, so later hooks (other per-machine pieces the MSI sets up) are new
/// methods called from the same two verbs rather than edits to these.
/// </para>
/// </remarks>
internal static class SetupCommands
{
    internal static int Run(string[] args)
    {
        try
        {
            string verb = args.Length > 1 ? args[1].ToLowerInvariant() : "";
            var opts = ParseValues(args.Skip(2).ToArray());
            switch (verb)
            {
                case "post-install":
                    PostInstallAutoUpdate(opts.GetValueOrDefault("auto-update"));
                    PostInstallSiteServer();
                    break;
                case "pre-uninstall":
                    PreUninstallAutoUpdate();
                    PreUninstallSiteServer();
                    break;
                default:
                    Console.Error.WriteLine($"setup: unknown verb '{verb}' (post-install | pre-uninstall)");
                    break;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"setup: {ex.GetType().Name}: {ex.Message}");
        }
        return 0;
    }

    /// <summary>
    /// AUTOUPDATE=1 turns automatic updates on, 0 turns them off, and empty/absent (every
    /// ordinary install and every upgrade, including the ones the task itself starts) leaves
    /// the choice alone — re-registering the task when it is on, so an upgrade refreshes its
    /// definition and its path.
    /// </summary>
    private static void PostInstallAutoUpdate(string? value)
    {
        value = value?.Trim().Trim('"');
        int exit = value switch
        {
            "1" => UpdateCommands.AutoOn(Console.Out, Console.Error),
            "0" => UpdateCommands.AutoOff(Console.Out, Console.Error),
            null or "" => UpdateCommands.AutoRefresh(Console.Out, Console.Error),
            _ => Unknown(value),
        };
        if (exit != 0)
            Console.Error.WriteLine($"setup post-install: automatic updates step exited {exit} (ignored).");

        static int Unknown(string v)
        {
            Console.Error.WriteLine($"setup post-install: AUTOUPDATE='{v}' is not 0 or 1; left unchanged.");
            return 0;
        }
    }

    /// <summary>A real uninstall: remove the task and every automatic-update value the MSI
    /// did not author (its own <c>Enabled</c> it removes itself).</summary>
    private static void PreUninstallAutoUpdate()
    {
        try
        {
            AutoUpdateTask.Delete();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"setup pre-uninstall: could not delete the scheduled task: {ex.Message}");
        }
        try
        {
            AutoUpdateState.RemoveAll();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"setup pre-uninstall: could not remove the update state: {ex.Message}");
        }
    }

    /// <summary>
    /// The MSI stops the site-server service before it replaces the files the service runs
    /// from (a <c>ServiceControl</c> row) but cannot start it again: starting a service that
    /// most machines do not have fails an install. So the start is here, and quiet when this
    /// machine is not a site server.
    /// </summary>
    private static void PostInstallSiteServer()
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !SiteServerSetup.Query().Installed)
                return;
            if (!SiteServerSetup.StartIfInstalled())
                Console.Error.WriteLine("setup post-install: the site server service did not start.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"setup post-install: site server: {ex.Message}");
        }
    }

    /// <summary>A real uninstall removes the service and its firewall rule, since both name an
    /// executable that is about to be deleted. The site's data folder is never removed.</summary>
    private static void PreUninstallSiteServer()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                SiteServerSetup.Uninstall(line => Console.Error.WriteLine("setup pre-uninstall: " + line));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"setup pre-uninstall: site server: {ex.Message}");
        }
    }

    /// <summary>
    /// `--name value` pairs. An empty value is legal and kept as "" — msiexec expands an unset
    /// property in <c>--auto-update "[AUTOUPDATE]"</c> to an empty argument.
    /// </summary>
    private static Dictionary<string, string> ParseValues(string[] args)
    {
        var opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
                continue;
            string key = args[i][2..];
            bool hasValue = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal);
            opts[key] = hasValue ? args[++i] : "";
        }
        return opts;
    }
}
