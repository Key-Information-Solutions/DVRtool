using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using DVRTool.Core;
using Microsoft.Win32;

namespace DVRTool.Vendors.HikvisionSdk;

// The Hikvision Device Network SDK (HCNetSDK) on this workstation: where a usable copy already
// is, and — only when there is none — fetching Hikvision's own Win64 package into a per-user
// folder DVRTool owns. Read docs/hikvision-sdk-install.md before changing any of it.

/// <summary>Where a located SDK came from, in the order <see cref="SdkLocator"/> asks.</summary>
public enum SdkSource
{
    /// <summary><c>--sdk-dir</c> / a caller-supplied folder. Exclusive: never falls through.</summary>
    Requested,
    /// <summary><c>OCB_SDK_DIR</c>. Exclusive when set, like <see cref="Requested"/>.</summary>
    Environment,
    /// <summary>The copy <see cref="SdkInstaller"/> put under <see cref="SdkLocator.ManagedRoot"/>.</summary>
    Managed,
    /// <summary>Bundled with an installed Hikvision client (iVMS-4200, HikCentral).</summary>
    Installed,
}

/// <summary>A folder that passed <see cref="SdkValidator"/>.</summary>
public sealed record SdkLocation(string Directory, SdkSource Source, string Origin, string? Version);

/// <summary>A folder that was looked at; <see cref="Problem"/> null means usable.</summary>
public sealed record SdkCandidate(string Directory, SdkSource Source, string Origin, string? Problem);

/// <summary>
/// One pinned Hikvision release. The pin is the trust root: Hikvision does not sign these
/// DLLs (checked on 6.1.11.40 — only Intel's libmmd.dll carries a signature), so the only
/// thing standing between a tech's PC and whatever the CDN serves is this SHA-256.
/// </summary>
public sealed record SdkPackage(
    string Version, Uri Url, Uri Referer, long Size, string Sha256, string ArchiveLibPrefix)
{
    /// <summary>
    /// Device Network SDK (Windows 64-bit) V6.1.11.40 build 20260922, as listed on
    /// hikvision.com's HiTools page on 2026-12-07. The asset CDN answers 403 without a
    /// hikvision.com Referer; the User-Agent can be our own.
    /// </summary>
    public static SdkPackage Current { get; } = new(
        "6.1.11.40",
        new Uri("https://assets.hikvision.com/prd/normal/all/files/202610/EN-HCNetSDKV6.1.11.40_build20260922_win64.zip"),
        new Uri("https://www.hikvision.com/en/support/tools/hitools/"),
        312_302_044,
        "A2D450B0BCDC24FBEEB5A9EC59D383E8CCD46ECEDA1FEC85C1B07B7E9B26CD4A",
        "EN-HCNetSDKV6.1.11.40_build20260922_win64/lib/");

    public string FileName => Path.GetFileName(Url.AbsolutePath);
}

/// <summary>Is a folder an SDK this process can actually load?</summary>
public static class SdkValidator
{
    /// <summary>What <see cref="SdkRuntime"/> cannot start without.</summary>
    internal static readonly string[] RequiredFiles = ["HCNetSDK.dll", "HCCore.dll"];

    /// <summary>The plugin folder the SDK loads its features from by bare name.</summary>
    internal const string PluginFolder = "HCNetSDKCom";

    /// <summary>The marker <see cref="SdkInstaller"/> writes last; absent = an interrupted install.</summary>
    public const string ManifestName = "dvrtool-sdk.json";

    private const ushort MachineAmd64 = 0x8664;

    /// <summary>Null when usable; otherwise one sentence saying why not.</summary>
    public static string? Problem(string directory, bool managed = false)
    {
        try
        {
            if (!Directory.Exists(directory))
                return "folder does not exist";
            foreach (string file in RequiredFiles)
                if (!File.Exists(Path.Combine(directory, file)))
                    return $"no {file}";
            if (!Directory.Exists(Path.Combine(directory, PluginFolder)))
                return $"no {PluginFolder} plugin folder";
            ushort? machine = PeMachine(Path.Combine(directory, "HCNetSDK.dll"));
            if (machine is null)
                return "HCNetSDK.dll is not a Windows DLL";
            if (machine != MachineAmd64)
                return $"HCNetSDK.dll is not 64-bit (machine 0x{machine:X4})";
            return managed ? ManifestProblem(directory) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"cannot be read ({e.Message})";
        }
    }

    /// <summary>A managed copy also has to match what the installer wrote, file for file (sizes).</summary>
    private static string? ManifestProblem(string directory)
    {
        string path = Path.Combine(directory, ManifestName);
        if (!File.Exists(path))
            return "install did not finish (no manifest)";
        SdkManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<SdkManifest>(File.ReadAllText(path)); }
        catch (JsonException) { return "manifest is unreadable"; }
        if (manifest?.Files is not { Count: > 0 } files)
            return "manifest lists no files";
        foreach (var f in files)
        {
            var info = new FileInfo(Path.Combine(directory, f.Path));
            if (!info.Exists)
                return $"{f.Path} is missing";
            if (info.Length != f.Size)
                return $"{f.Path} has changed size";
        }
        return null;
    }

    /// <summary>The PE header's Machine field, or null when the file is not a PE image.</summary>
    internal static ushort? PeMachine(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 0x40 || reader.ReadUInt16() != 0x5A4D) // "MZ"
            return null;
        stream.Position = 0x3C;
        int peOffset = reader.ReadInt32();
        if (peOffset <= 0 || peOffset > stream.Length - 6)
            return null;
        stream.Position = peOffset;
        if (reader.ReadUInt32() != 0x00004550) // "PE\0\0"
            return null;
        return reader.ReadUInt16();
    }

    /// <summary>HCNetSDK.dll's file version as dotted digits ("6, 1, 11, 10" → "6.1.11.10").</summary>
    public static string? FileVersion(string directory)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(Path.Combine(directory, "HCNetSDK.dll"));
            if (info.FileMajorPart == 0 && info.FileMinorPart == 0 && info.FileBuildPart == 0)
                return null;
            return $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
        }
        catch (FileNotFoundException) { return null; }
    }
}

internal sealed record SdkManifestFile(string Path, long Size, string Sha256);

internal sealed record SdkManifest(
    string Version, string SourceUrl, string ArchiveSha256, DateTimeOffset InstalledUtc,
    List<SdkManifestFile> Files);

/// <summary>Finds a usable SDK without loading anything.</summary>
public static class SdkLocator
{
    /// <summary>Per-user, so installing never needs elevation (DVRTool never elevates itself).</summary>
    public static string ManagedRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DVRTool",
        "HikvisionSdk");

    /// <summary>Client folders relative to an install root, as the Hikvision installers lay them out.</summary>
    internal static readonly string[] ClientSubpaths =
    [
        @"HikCentral Lite\Client",
        @"iVMS-4200 Site\iVMS-4200 Client\Client",
        @"iVMS-4200\iVMS-4200 Client\Client",
        @"iVMS-4200 Client\Client",
        "Client",
    ];

    /// <summary>
    /// Every folder this machine offers, best first, each with its verdict. A requested or
    /// <c>OCB_SDK_DIR</c> folder is the only candidate when given — an operator who names a
    /// folder means that folder, and silently using another copy would hide their typo.
    /// </summary>
    public static IReadOnlyList<SdkCandidate> Candidates(string? requested = null, string? managedRoot = null)
    {
        if (requested is not null)
            return [Check(requested, SdkSource.Requested, "--sdk-dir")];
        if (Environment.GetEnvironmentVariable("OCB_SDK_DIR") is { Length: > 0 } env)
            return [Check(env, SdkSource.Environment, "OCB_SDK_DIR")];

        var list = new List<SdkCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string dir, SdkSource source, string origin)
        {
            string full;
            try { full = Path.GetFullPath(dir); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return; }
            if (seen.Add(full.TrimEnd('\\')))
                list.Add(Check(full, source, origin));
        }

        // The managed copy first: it exists only because somebody chose to fetch it, and its
        // version is the pinned one rather than whatever a client install happened to carry.
        foreach (string dir in ManagedVersions(managedRoot ?? ManagedRoot))
            Add(dir, SdkSource.Managed, "downloaded by DVRTool");

        if (OperatingSystem.IsWindows())
        {
            foreach (var (root, origin) in InstallRoots())
                foreach (string sub in ClientSubpaths)
                    if (Directory.Exists(Path.Combine(root, sub)))
                        Add(Path.Combine(root, sub), SdkSource.Installed,
                            sub == "Client" ? origin : sub.Split('\\')[0]);
        }
        return list;
    }

    /// <summary>The first usable candidate, or null.</summary>
    public static SdkLocation? Find(string? requested = null, string? managedRoot = null)
    {
        foreach (var c in Candidates(requested, managedRoot))
            if (c.Problem is null)
                return new SdkLocation(c.Directory, c.Source, c.Origin, SdkValidator.FileVersion(c.Directory));
        return null;
    }

    private static SdkCandidate Check(string dir, SdkSource source, string origin) =>
        new(dir, source, origin, SdkValidator.Problem(dir, managed: source == SdkSource.Managed));

    /// <summary>Managed version folders, newest first. Staging folders start with '.' and are skipped.</summary>
    internal static IEnumerable<string> ManagedVersions(string root)
    {
        if (!Directory.Exists(root))
            return [];
        return Directory.GetDirectories(root)
            .Where(d => !Path.GetFileName(d).StartsWith('.'))
            .OrderByDescending(d => Version.TryParse(Path.GetFileName(d), out var v) ? v : new Version(0, 0))
            .ToList();
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<(string Root, string Origin)> InstallRoots()
    {
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            if (Environment.GetFolderPath(folder) is { Length: > 0 } pf)
                yield return (pf, "Hikvision client");

        // A client installed somewhere other than Program Files is found through its
        // uninstall entry. iVMS-4200 records only the root it was installed under
        // ("C:\Program Files (x86)"), so the same relative client paths are tried there.
        foreach (string hive in new[]
                 {
                     @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                     @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
                 })
        {
            using var key = Registry.LocalMachine.OpenSubKey(hive);
            if (key is null)
                continue;
            foreach (string name in key.GetSubKeyNames())
            {
                using var entry = key.OpenSubKey(name);
                if (entry?.GetValue("DisplayName") is not string display ||
                    !(display.Contains("iVMS", StringComparison.OrdinalIgnoreCase) ||
                      display.Contains("HikCentral", StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (entry.GetValue("InstallLocation") is string { Length: > 0 } location)
                {
                    yield return (location, display);
                    yield return (Path.GetDirectoryName(location.TrimEnd('\\')) ?? location, display);
                }
            }
        }
    }
}

public sealed record SdkInstallProgress(string Stage, long Done, long Total);

public abstract record SdkInstallResult
{
    /// <summary>A usable copy was already here; nothing was downloaded.</summary>
    public sealed record AlreadyPresent(SdkLocation Location) : SdkInstallResult;

    public sealed record Installed(SdkLocation Location, bool Downloaded) : SdkInstallResult;
}

public sealed class SdkVerificationException(string message) : Exception(message);

/// <summary>
/// Fetches <see cref="SdkPackage.Current"/> from Hikvision, verifies it against the pin and
/// unpacks only its runtime <c>lib</c> folder into <see cref="SdkLocator.ManagedRoot"/>.
/// Refuses to download when <see cref="SdkLocator.Find"/> already succeeds, unless forced.
/// </summary>
public sealed class SdkInstaller : IDisposable
{
    private readonly HttpClient _http;
    private readonly SdkPackage _package;
    private readonly string _root;

    /// <param name="handler">A test handler; null builds a real one.</param>
    /// <param name="package">The pin; null is <see cref="SdkPackage.Current"/>.</param>
    /// <param name="managedRoot">Install root; null is <see cref="SdkLocator.ManagedRoot"/>.</param>
    public SdkInstaller(HttpMessageHandler? handler = null, SdkPackage? package = null,
        string? managedRoot = null, string? productVersion = null)
    {
        _package = package ?? SdkPackage.Current;
        _root = managedRoot ?? SdkLocator.ManagedRoot;
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5 })
            : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromMinutes(30);
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DVRTool", productVersion ?? "1"));
        _http.DefaultRequestHeaders.Referrer = _package.Referer;
    }

    public SdkPackage Package => _package;

    public string TargetDirectory => Path.Combine(_root, _package.Version);

    private string DownloadPath => Path.Combine(_root, ".download", _package.FileName);

    /// <summary>
    /// Ensures a usable SDK. With <paramref name="force"/> false an existing usable copy
    /// anywhere (<see cref="SdkLocator.Find"/>) wins and nothing is fetched.
    /// </summary>
    public async Task<SdkInstallResult> InstallAsync(bool force, IProgress<SdkInstallProgress>? progress,
        CancellationToken ct, string? requested = null)
    {
        if (!force && SdkLocator.Find(requested, _root) is { } existing)
            return new SdkInstallResult.AlreadyPresent(existing);

        Directory.CreateDirectory(Path.GetDirectoryName(DownloadPath)!);
        bool downloaded = false;
        if (!await VerifiesAsync(DownloadPath, ct))
        {
            EnsureFreeSpace();
            using var response = await _http.GetAsync(_package.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                throw new NvrException(
                    $"hikvision.com answered {(int)response.StatusCode} for the SDK package. Hikvision " +
                    "may have replaced this build; a newer DVRTool will carry the new pin.");
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            var bytes = new Progress<long>(n => progress?.Report(new SdkInstallProgress("Downloading", n, _package.Size)));
            long written = await AtomicDownload.WriteAsync(body, DownloadPath, bytes, ct);
            downloaded = true;
            if (written != _package.Size || !await VerifiesAsync(DownloadPath, ct))
            {
                TryDelete(DownloadPath);
                throw new SdkVerificationException(
                    $"The SDK package from hikvision.com does not match the pinned SHA-256 " +
                    $"({written:N0} bytes received, {_package.Size:N0} expected). It was deleted and nothing was installed.");
            }
        }

        progress?.Report(new SdkInstallProgress("Unpacking", 0, 0));
        string staging = Path.Combine(_root, ".staging-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var files = Extract(DownloadPath, _package.ArchiveLibPrefix, staging);
            var manifest = new SdkManifest(_package.Version, _package.Url.ToString(), _package.Sha256,
                DateTimeOffset.UtcNow, files);
            // Written last: its presence is what says the copy is complete.
            await File.WriteAllTextAsync(Path.Combine(staging, SdkValidator.ManifestName),
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), ct);

            if (SdkValidator.Problem(staging, managed: true) is { } problem)
                throw new SdkVerificationException($"The unpacked SDK is not usable: {problem}.");

            if (Directory.Exists(TargetDirectory))
            {
                // A forced reinstall, or a broken earlier copy. Loaded DLLs cannot be deleted.
                try { Directory.Delete(TargetDirectory, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw new NvrException(
                        $"'{TargetDirectory}' is in use ({e.Message}). Close every DVRTool window and " +
                        "command using the SDK, then retry.");
                }
            }
            await MoveIntoPlaceAsync(staging, TargetDirectory, MoveRetryDelay, ct);
        }
        finally
        {
            if (Directory.Exists(staging))
                try { Directory.Delete(staging, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        TryDelete(DownloadPath); // 300 MB we no longer need; kept on failure so a retry skips the download
        try { Directory.Delete(Path.GetDirectoryName(DownloadPath)!); } catch (IOException) { } // only if empty
        var location = new SdkLocation(TargetDirectory, SdkSource.Managed, "downloaded by DVRTool",
            SdkValidator.FileVersion(TargetDirectory));
        return new SdkInstallResult.Installed(location, downloaded);
    }

    private static readonly TimeSpan MoveRetryDelay = TimeSpan.FromSeconds(1);
    internal const int MoveAttempts = 15;

    /// <summary>
    /// Renames the finished staging folder to its real name, waiting out an antivirus scan:
    /// Windows refuses to rename a folder while anything holds a file inside it open, and a
    /// folder of DLLs written a moment ago is exactly what a scanner opens (seen 2026-12-23 on a
    /// PC running Webroot, where the same install went through seconds later).
    /// </summary>
    internal static async Task MoveIntoPlaceAsync(string staging, string target, TimeSpan delay, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(staging, target);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= MoveAttempts)
                    throw new NvrException(
                        $"The SDK was downloaded and verified, but Windows would not put it in place ({e.Message}) — " +
                        "usually antivirus still scanning it. Try again in a minute; the download is kept.");
            }
            await Task.Delay(delay, ct);
        }
    }

    /// <summary>Removes DVRTool's own copy (never a Hikvision client's). True if anything was there.</summary>
    public static bool RemoveManaged(string? managedRoot = null)
    {
        string root = managedRoot ?? SdkLocator.ManagedRoot;
        if (!Directory.Exists(root))
            return false;
        Directory.Delete(root, recursive: true);
        return true;
    }

    /// <summary>
    /// Unpacks the files under <paramref name="prefix"/> — the runtime folder — into
    /// <paramref name="destination"/>, minus Hikvision's demo program and link libraries.
    /// </summary>
    internal static List<SdkManifestFile> Extract(string zipPath, string prefix, string destination)
    {
        Directory.CreateDirectory(destination);
        string root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        var files = new List<SdkManifestFile>();
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal) || entry.FullName.EndsWith('/'))
                continue;
            string relative = entry.FullName[prefix.Length..];
            if (relative.StartsWith("ClientDemoDll/", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith(".lib", StringComparison.OrdinalIgnoreCase))
                continue;
            string target = Path.GetFullPath(Path.Combine(root, relative));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new SdkVerificationException($"archive entry '{entry.FullName}' points outside the SDK folder.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
            using var stream = File.OpenRead(target);
            files.Add(new SdkManifestFile(relative.Replace('/', '\\'), stream.Length,
                Convert.ToHexString(SHA256.HashData(stream))));
        }
        if (files.Count == 0)
            throw new SdkVerificationException($"the archive has nothing under '{prefix}'.");
        return files;
    }

    private async Task<bool> VerifiesAsync(string path, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != _package.Size)
            return false;
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct))
            .Equals(_package.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private void EnsureFreeSpace()
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_root))!);
            long need = _package.Size + 100L * 1024 * 1024;
            if (drive.AvailableFreeSpace < need)
                throw new NvrException(
                    $"Not enough free space on {drive.Name}: the SDK needs about {need / 1048576:N0} MB while installing " +
                    $"(about 50 MB once done), and {drive.AvailableFreeSpace / 1048576:N0} MB is free.");
        }
        catch (ArgumentException) { } // a UNC profile: let the write itself fail if it must
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose() => _http.Dispose();
}
