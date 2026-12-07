using DVRTool.Core.Updates;
using DVRTool.Vendors.HikvisionSdk;

namespace DVRTool.Cli;

/// <summary>
/// <c>dvrtool sdk …</c> — is Hikvision's HCNetSDK usable on this workstation, and if not,
/// fetch it. Talks to no recorder, so it runs before Program builds a client.
/// </summary>
/// <remarks>
/// <c>install</c> downloads only when no usable copy exists anywhere — a PC with iVMS-4200
/// or HikCentral Lite already has one and gets "already present". It follows the house gate
/// for anything that changes a machine: refused without <c>--yes</c>.
/// </remarks>
internal static class SdkCommands
{
    /// <summary>`status` when no usable SDK was found.</summary>
    public const int ExitMissing = 10;

    private static string UsageText => $"""
        dvrtool sdk — Hikvision's Device Network SDK (HCNetSDK) on this PC

        Usage:
          dvrtool sdk status [--sdk-dir <folder>]
          dvrtool sdk install --yes [--force]
          dvrtool sdk remove --yes

        Subcommands:
          status      Where the SDK would be loaded from, and every folder looked at
                      with the reason it was or was not usable. Exit 0 = usable,
                      10 = none found.
          install     If a usable copy already exists (iVMS-4200, HikCentral Lite, an
                      earlier install, OCB_SDK_DIR), say so and download nothing.
                      Otherwise fetch Hikvision's Device Network SDK (Win64)
                      V{SdkPackage.Current.Version} from hikvision.com
                      ({SdkPackage.Current.Size / 1048576:N0} MB), verify it against the SHA-256 pinned in
                      this build, and unpack its runtime folder (~50 MB) into
                      %LOCALAPPDATA%\DVRTool\HikvisionSdk. No elevation. Refused
                      without --yes. --force downloads even when a copy exists.
          remove      Delete DVRTool's own downloaded copy. Never touches a Hikvision
                      client's files. Refused without --yes.

        The SDK is Hikvision's software, downloaded from Hikvision under Hikvision's
        terms; DVRTool does not redistribute it. See docs/hikvision-sdk-install.md.
        """;

    internal static bool TryRunHelp(string subcommand, Dictionary<string, string> opts, out int exitCode)
    {
        exitCode = 0;
        if (subcommand.Length > 0 && subcommand != "help" && !opts.ContainsKey("help"))
            return false;
        Console.WriteLine(UsageText);
        exitCode = subcommand.Length == 0 && !opts.ContainsKey("help") ? 2 : 0;
        return true;
    }

    internal static async Task<int> RunAsync(string subcommand, Dictionary<string, string> opts,
        CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Console.Error.WriteLine("error: HCNetSDK is Windows x64 only; there is nothing to install here.");
            return 2;
        }
        string? requested = opts.GetValueOrDefault("sdk-dir") is { Length: > 0 } d ? d : null;
        switch (subcommand)
        {
            case "status":
                return Status(requested);
            case "install":
                return await InstallAsync(opts.ContainsKey("yes"), opts.ContainsKey("force"), ct);
            case "remove":
                if (!opts.ContainsKey("yes"))
                {
                    Console.Error.WriteLine($"Would delete {SdkLocator.ManagedRoot}. Re-run with --yes.");
                    return 2;
                }
                Console.WriteLine(SdkInstaller.RemoveManaged()
                    ? $"Deleted {SdkLocator.ManagedRoot}."
                    : "DVRTool has no downloaded SDK on this PC; nothing to delete.");
                return 0;
            default:
                Console.Error.WriteLine($"error: unknown sdk subcommand '{subcommand}'.");
                Console.WriteLine(UsageText);
                return 2;
        }
    }

    private static int Status(string? requested)
    {
        var candidates = SdkLocator.Candidates(requested);
        var chosen = candidates.FirstOrDefault(c => c.Problem is null);
        if (chosen is not null)
        {
            string version = SdkValidator.FileVersion(chosen.Directory) is { } v ? $" (HCNetSDK {v})" : "";
            Console.WriteLine($"SDK: usable — {chosen.Origin}{version}");
            Console.WriteLine($"     {chosen.Directory}");
        }
        else
        {
            Console.WriteLine("SDK: none usable. `dvrtool sdk install --yes` fetches it from hikvision.com.");
        }
        if (candidates.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Looked at, in order:");
            foreach (var c in candidates)
                Console.WriteLine($"  {(c == chosen ? "*" : c.Problem is null ? "+" : "-")} {c.Directory}" +
                                  $"  [{c.Origin}]{(c.Problem is null ? "" : " — " + c.Problem)}");
        }
        if (Environment.GetEnvironmentVariable("OCB_SDK_DIR") is { Length: > 0 } && requested is null)
            Console.WriteLine("\nOCB_SDK_DIR is set, so it is the only folder considered.");
        return chosen is null ? ExitMissing : 0;
    }

    private static async Task<int> InstallAsync(bool yes, bool force, CancellationToken ct)
    {
        // Answer the cheap question first: on most of our PCs iVMS-4200 already carries it.
        if (!force && SdkLocator.Find() is { } existing)
        {
            Console.WriteLine($"A usable SDK is already here — {existing.Origin}" +
                              $"{(existing.Version is { } v ? $" (HCNetSDK {v})" : "")}:");
            Console.WriteLine($"  {existing.Directory}");
            Console.WriteLine("Nothing downloaded. (--force downloads DVRTool's own copy anyway.)");
            return 0;
        }

        var package = SdkPackage.Current;
        if (!yes)
        {
            Console.Error.WriteLine(
                $"Would download Hikvision's Device Network SDK V{package.Version} " +
                $"({package.Size / 1048576:N0} MB) from {package.Url.Host} into {SdkLocator.ManagedRoot}. " +
                "Re-run with --yes.");
            return 2;
        }
        if (Environment.GetEnvironmentVariable("OCB_SDK_DIR") is { Length: > 0 } env)
            Console.Error.WriteLine($"note: OCB_SDK_DIR ('{env}') is set and wins over the copy installed now; unset it to use this one.");

        using var installer = new SdkInstaller(productVersion: ProductVersion.Display);
        int lastPercent = -1;
        var progress = new Progress<SdkInstallProgress>(p =>
        {
            if (p.Total <= 0)
            {
                Console.Error.WriteLine($"{p.Stage}…");
                return;
            }
            int percent = (int)(p.Done * 100 / p.Total);
            if (percent / 5 != lastPercent / 5)
            {
                lastPercent = percent;
                Console.Error.WriteLine($"{p.Stage}: {percent}% ({p.Done / 1048576:N0} of {p.Total / 1048576:N0} MB)");
            }
        });
        try
        {
            var result = await installer.InstallAsync(force, progress, ct);
            var location = result switch
            {
                SdkInstallResult.Installed i => i.Location,
                SdkInstallResult.AlreadyPresent a => a.Location,
                _ => throw new InvalidOperationException(),
            };
            Console.WriteLine($"Installed HCNetSDK {location.Version ?? package.Version} — verified against the pinned SHA-256:");
            Console.WriteLine($"  {location.Directory}");
            return 0;
        }
        catch (SdkVerificationException e)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return 1;
        }
        catch (HttpRequestException e)
        {
            Console.Error.WriteLine($"error: could not download the SDK: {e.Message}");
            return 1;
        }
    }
}
