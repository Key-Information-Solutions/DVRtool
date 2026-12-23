using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using DVRTool.Core;
using DVRTool.Vendors.HikvisionSdk;
using Xunit;

namespace DVRTool.Tests;

/// <summary>
/// The Hikvision SDK locator and installer, against fake SDK folders and a fake package —
/// never hikvision.com. The download path is exercised with <c>force: true</c>, since the
/// machine running the tests may well have iVMS-4200 (and then nothing is ever downloaded,
/// which is the point of the feature).
/// </summary>
public sealed class SdkInstallTests : IDisposable
{
    private const string Prefix = "PKG_win64/lib/";
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "dvrtool-sdk-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public SdkInstallTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); } catch (IOException) { }
    }

    /// <summary>The smallest file whose PE header says the given machine.</summary>
    private static byte[] FakePe(ushort machine = 0x8664)
    {
        var bytes = new byte[0x80];
        bytes[0] = (byte)'M'; bytes[1] = (byte)'Z';
        BitConverter.GetBytes(0x40).CopyTo(bytes, 0x3C);
        bytes[0x40] = (byte)'P'; bytes[0x41] = (byte)'E';
        BitConverter.GetBytes(machine).CopyTo(bytes, 0x44);
        return bytes;
    }

    private string FakeSdkFolder(string name, ushort machine = 0x8664, bool withCore = true)
    {
        string dir = Path.Combine(_temp, name);
        Directory.CreateDirectory(Path.Combine(dir, "HCNetSDKCom"));
        File.WriteAllBytes(Path.Combine(dir, "HCNetSDK.dll"), FakePe(machine));
        if (withCore)
            File.WriteAllBytes(Path.Combine(dir, "HCCore.dll"), FakePe());
        return dir;
    }

    private byte[] FakePackageZip(bool zipSlip = false)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, byte[] data)
            {
                using var s = zip.CreateEntry(name).Open();
                s.Write(data);
            }
            zip.CreateEntry(Prefix); // the directory entry
            Add(Prefix + "HCNetSDK.dll", FakePe());
            Add(Prefix + "HCCore.dll", FakePe());
            Add(Prefix + "HCNetSDKCom/HCPreview.dll", FakePe());
            Add(Prefix + "ClientDemoEn.exe", FakePe());
            Add(Prefix + "HCNetSDK.lib", [1, 2, 3]);
            Add(Prefix + "ClientDemoDll/libcurl.dll", FakePe());
            Add("PKG_win64/doc/guide.pdf", [4, 5, 6]);
            if (zipSlip)
                Add(Prefix + "../../evil.dll", FakePe());
        }
        return ms.ToArray();
    }

    private static SdkPackage PackageFor(byte[] zip, string? sha = null) => new(
        "9.9.9.9", new Uri("https://assets.example/files/PKG_win64.zip"), new Uri("https://www.example/"),
        zip.Length, sha ?? Convert.ToHexString(SHA256.HashData(zip)), Prefix);

    private static MockHttpHandler Serving(byte[] body) => new((_, _) =>
        new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });

    [Fact]
    public void Validator_accepts_a_64bit_folder_and_names_what_is_wrong_otherwise()
    {
        Assert.Null(SdkValidator.Problem(FakeSdkFolder("good")));
        Assert.Contains("not 64-bit", SdkValidator.Problem(FakeSdkFolder("x86", machine: 0x014C)));
        Assert.Equal("no HCCore.dll", SdkValidator.Problem(FakeSdkFolder("nocore", withCore: false)));
        Assert.Equal("folder does not exist", SdkValidator.Problem(Path.Combine(_temp, "absent")));

        string notPe = FakeSdkFolder("notpe");
        File.WriteAllText(Path.Combine(notPe, "HCNetSDK.dll"), "this is not a DLL at all, just text padding....................................................");
        Assert.Contains("not a Windows DLL", SdkValidator.Problem(notPe));
    }

    [Fact]
    public void A_managed_copy_without_its_manifest_is_an_interrupted_install()
    {
        string dir = FakeSdkFolder("managed-partial");
        Assert.Null(SdkValidator.Problem(dir));
        Assert.Contains("did not finish", SdkValidator.Problem(dir, managed: true));
    }

    [Fact]
    public void A_requested_folder_is_the_only_candidate_even_when_it_is_unusable()
    {
        string root = Path.Combine(_temp, "root");
        var candidates = SdkLocator.Candidates(Path.Combine(_temp, "typo"), root);
        var only = Assert.Single(candidates);
        Assert.Equal(SdkSource.Requested, only.Source);
        Assert.NotNull(only.Problem);
        Assert.Null(SdkLocator.Find(Path.Combine(_temp, "typo"), root));
    }

    [Fact]
    public void Extract_takes_only_the_runtime_folder_and_skips_demo_and_link_files()
    {
        string zipPath = Path.Combine(_temp, "pkg.zip");
        File.WriteAllBytes(zipPath, FakePackageZip());
        string dest = Path.Combine(_temp, "out");

        var files = SdkInstaller.Extract(zipPath, Prefix, dest);

        Assert.Equal(
            new[] { "HCCore.dll", "HCNetSDK.dll", @"HCNetSDKCom\HCPreview.dll" },
            files.Select(f => f.Path).Order(StringComparer.OrdinalIgnoreCase));
        Assert.False(File.Exists(Path.Combine(dest, "ClientDemoEn.exe")));
        Assert.False(Directory.Exists(Path.Combine(dest, "ClientDemoDll")));
        Assert.All(files, f => Assert.Equal(64, f.Sha256.Length));
    }

    [Fact]
    public void Extract_refuses_an_entry_that_climbs_out_of_the_folder()
    {
        string zipPath = Path.Combine(_temp, "slip.zip");
        File.WriteAllBytes(zipPath, FakePackageZip(zipSlip: true));
        Assert.Throws<SdkVerificationException>(() => SdkInstaller.Extract(zipPath, Prefix, Path.Combine(_temp, "slip-out")));
        Assert.False(File.Exists(Path.Combine(_temp, "evil.dll")));
    }

    [Fact]
    public async Task An_existing_usable_copy_means_nothing_is_downloaded()
    {
        string root = Path.Combine(_temp, "managed");
        byte[] zip = FakePackageZip();
        var handler = Serving(zip);
        using (var first = new SdkInstaller(handler, PackageFor(zip), root))
            Assert.IsType<SdkInstallResult.Installed>(await first.InstallAsync(force: true, null, CancellationToken.None));
        int requests = handler.Requests.Count;

        using var second = new SdkInstaller(handler, PackageFor(zip), root);
        var result = await second.InstallAsync(force: false, null, CancellationToken.None);

        Assert.IsType<SdkInstallResult.AlreadyPresent>(result);
        Assert.Equal(requests, handler.Requests.Count);
    }

    [Fact]
    public async Task Install_verifies_the_pin_unpacks_and_is_then_found_first_as_the_managed_copy()
    {
        string root = Path.Combine(_temp, "managed");
        byte[] zip = FakePackageZip();
        var handler = Serving(zip);
        using var installer = new SdkInstaller(handler, PackageFor(zip), root);

        var result = Assert.IsType<SdkInstallResult.Installed>(
            await installer.InstallAsync(force: true, null, CancellationToken.None));

        Assert.True(result.Downloaded);
        Assert.Equal(Path.Combine(root, "9.9.9.9"), result.Location.Directory);
        Assert.True(File.Exists(Path.Combine(result.Location.Directory, SdkValidator.ManifestName)));
        Assert.False(Directory.Exists(Path.Combine(root, ".download")), "the archive is deleted once unpacked");
        Assert.Empty(Directory.GetDirectories(root, ".staging-*"));
        Assert.Equal("https://www.example/", handler.Requests[0].Request.Headers.Referrer?.ToString());

        // An operator-set OCB_SDK_DIR makes the locator exclusive; only assert ordering without one.
        if (Environment.GetEnvironmentVariable("OCB_SDK_DIR") is not { Length: > 0 })
        {
            var found = SdkLocator.Find(managedRoot: root);
            Assert.Equal(SdkSource.Managed, found?.Source);
        }

        // Tampering with an installed file is noticed (size check against the manifest).
        File.AppendAllText(Path.Combine(result.Location.Directory, "HCCore.dll"), "x");
        Assert.Contains("changed size", SdkValidator.Problem(result.Location.Directory, managed: true));
    }

    [Fact]
    public async Task A_package_that_does_not_match_the_pin_is_deleted_and_nothing_is_installed()
    {
        string root = Path.Combine(_temp, "managed");
        byte[] zip = FakePackageZip();
        var pinned = PackageFor(zip, sha: new string('0', 64));
        using var installer = new SdkInstaller(Serving(zip), pinned, root);

        await Assert.ThrowsAsync<SdkVerificationException>(() =>
            installer.InstallAsync(force: true, null, CancellationToken.None));

        Assert.False(Directory.Exists(Path.Combine(root, "9.9.9.9")));
        Assert.False(File.Exists(Path.Combine(root, ".download", pinned.FileName)));
    }

    [Fact]
    public async Task A_folder_a_scanner_holds_open_is_moved_once_it_lets_go()
    {
        string staging = Path.Combine(_temp, ".staging-x"), target = Path.Combine(_temp, "in-place");
        Directory.CreateDirectory(staging);
        string dll = Path.Combine(staging, "HCNetSDK.dll");
        File.WriteAllText(dll, "x");
        var held = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.Read);

        var move = SdkInstaller.MoveIntoPlaceAsync(staging, target, TimeSpan.FromMilliseconds(100), CancellationToken.None);
        await Task.Delay(250);
        Assert.False(move.IsCompleted, "the held folder cannot have moved yet");
        held.Dispose();
        await move;

        Assert.True(File.Exists(Path.Combine(target, "HCNetSDK.dll")));
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public async Task A_folder_that_never_comes_free_is_an_ordinary_error()
    {
        string staging = Path.Combine(_temp, ".staging-y"), target = Path.Combine(_temp, "never");
        Directory.CreateDirectory(staging);
        string dll = Path.Combine(staging, "HCNetSDK.dll");
        File.WriteAllText(dll, "x");
        using var held = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.Read);

        var e = await Assert.ThrowsAsync<NvrException>(() =>
            SdkInstaller.MoveIntoPlaceAsync(staging, target, TimeSpan.FromMilliseconds(1), CancellationToken.None));

        Assert.Contains("antivirus", e.Message);
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void The_shipped_pin_is_a_win64_package_with_a_full_sha256()
    {
        var p = SdkPackage.Current;
        Assert.Equal("https", p.Url.Scheme);
        Assert.EndsWith("win64.zip", p.FileName);
        Assert.StartsWith(Path.GetFileNameWithoutExtension(p.FileName) + "/", p.ArchiveLibPrefix);
        Assert.Matches("^[0-9A-F]{64}$", p.Sha256);
        Assert.Equal("www.hikvision.com", p.Referer.Host);
    }
}
