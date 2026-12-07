using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DVRTool.Core;

/// <summary>A saved device. The password is DPAPI-protected per Windows user.</summary>
public sealed class SavedDevice
{
    public string Name { get; set; } = "";

    /// <summary>
    /// What kind of hardware this record means: <c>"recorder"</c> (NVR/DVR) or
    /// <c>"panel"</c> (door-access controller). Stored as a string so records written by an
    /// older build — which carry no kind at all — deserialize as recorders, which is what
    /// every record was before panels could be saved.
    /// </summary>
    public string Kind { get; set; } = "recorder";

    public string Vendor { get; set; } = "hikvision";
    public string Host { get; set; } = "";
    public int HttpPort { get; set; } = 80;
    public int RtspPort { get; set; } = 554;

    /// <summary>
    /// Vendor SDK port. The default is Hikvision's; Dahua's is
    /// <see cref="VendorPorts.DahuaSdk"/>, and <see cref="DeviceStore.Load"/> corrects saved
    /// Dahua entries that predate this being vendor-aware.
    /// </summary>
    public int SdkPort { get; set; } = VendorPorts.HikvisionSdk;

    /// <summary>
    /// True when <see cref="SdkPort"/> is Hikvision's Enhanced SDK Service (TLS). Absent from
    /// records written by older builds, which reads as the plain listener they all used.
    /// </summary>
    public bool SdkTls { get; set; }

    public bool UseTls { get; set; }

    /// <summary>
    /// Other addresses for this same system, tried <b>before</b> <see cref="Host"/> — in
    /// practice its on-site LAN address, for a site with no hairpin NAT. Empty for most
    /// records, and absent from records written by older builds.
    /// </summary>
    /// <remarks>
    /// <see cref="ToConnection()"/> routes through <see cref="EndpointResolver"/>, which uses
    /// the first of these that accepts a TCP connection and falls over to the primary when
    /// none do. Everything keyed per system — identity binding, channel pins, the fleet audit —
    /// stays keyed on the primary <see cref="Address"/>, so a record does not become a
    /// different system by being reached another way. TLS and credentials are shared: it is
    /// the same box.
    /// </remarks>
    public List<DeviceEndpoint> AlternateEndpoints { get; set; } = [];

    public string Username { get; set; } = "";
    public string ProtectedPassword { get; set; } = "";

    /// <summary>
    /// The serial number this record is bound to, learned on the first successful connection.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The record's name, not its address, is what an export ends up filed under — so the
    /// record is what has to be tied to a specific piece of hardware. Host and port cannot do
    /// that: a site with several systems behind one IP tells them apart by forwarded port
    /// alone, and a fleet on one shared account authenticates just as happily against the
    /// wrong one. Every connection therefore checks the serial against this, and a system
    /// that answers with a different one is refused rather than used.
    /// </para>
    /// <para>
    /// Empty means "not yet bound" — a record added before this existed, or a device that
    /// reports no serial at all. The first verified connection fills it in.
    /// </para>
    /// </remarks>
    public string ExpectedSerial { get; set; } = "";

    /// <summary>
    /// How far this recorder's wall clock is *meant* to sit from the workstation's, in
    /// minutes. Null — the normal case, and the default — means "the same wall clock as me".
    /// </summary>
    /// <remarks>
    /// Only for a fleet that genuinely spans time zones. Clock drift is measured as a
    /// difference of wall-clock digits (see <see cref="ClockDrift"/>), because the offset a
    /// recorder declares is the field that lies — so a recorder deliberately set to another
    /// zone reads as drifted by the zone difference until this says otherwise. It is a
    /// nullable count of minutes rather than a zone picker because "same clock as me" is
    /// right for every site in the current fleet, and because a zone id would need a mapping
    /// from vendor zone strings that provably does not exist.
    /// </remarks>
    public int? ExpectedOffsetMinutes { get; set; }

    /// <summary>
    /// <see cref="DVRTool.Core.Vendor"/> as the enum. The stored form stays a string so an unknown value
    /// in <c>devices.json</c> degrades to Hikvision instead of failing to deserialize.
    /// </summary>
    [JsonIgnore]
    public DVRTool.Core.Vendor VendorKind =>
        VendorNames.TryParse(Vendor, out var vendor) ? vendor : DVRTool.Core.Vendor.Hikvision;

    /// <summary>True when this record is a door-access controller rather than a recorder.</summary>
    [JsonIgnore]
    public bool IsPanel => Kind.Equals("panel", StringComparison.OrdinalIgnoreCase);

    /// <summary>How the record reads in the device list, where both kinds sit together.</summary>
    [JsonIgnore]
    public string DisplayLabel => IsPanel ? $"{DisplayName}  (panel)" : DisplayName;

    [JsonIgnore]
    private string DisplayName => Name.Length > 0 ? Name : Host;

    // DPAPI is Windows-only and so is DVRTool — WPF front end, HCNetSDK, a WiX MSI — but
    // Core carries no platform in its TFM so that the CLI stays a plain net10.0 build. The
    // analyzer cannot see that; the product can.
#pragma warning disable CA1416 // Validate platform compatibility
    public void SetPassword(string plain) =>
        ProtectedPassword = Convert.ToBase64String(ProtectedData.Protect(
            Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser));

    [JsonIgnore]
    public string Password => ProtectedPassword.Length == 0
        ? ""
        : Encoding.UTF8.GetString(ProtectedData.Unprotect(
            Convert.FromBase64String(ProtectedPassword), null, DataProtectionScope.CurrentUser));
#pragma warning restore CA1416

    /// <summary>The primary (WAN) address as an endpoint.</summary>
    [JsonIgnore]
    public DeviceEndpoint PrimaryEndpoint => new()
    {
        Host = Host,
        HttpPort = HttpPort,
        RtspPort = RtspPort,
        SdkPort = SdkPort,
        SdkTls = SdkTls,
    };

    /// <summary>Every endpoint in the order they are tried: alternates, then the primary last.</summary>
    public IReadOnlyList<DeviceEndpoint> AllEndpoints() =>
        AlternateEndpoints.Where(e => !IsPanel && e.Host.Trim().Length > 0)
            .Append(PrimaryEndpoint)
            .ToList();

    /// <summary>True when the record has somewhere to go besides its primary address.</summary>
    [JsonIgnore]
    public bool HasAlternates => !IsPanel && AlternateEndpoints.Any(e => e.Host.Trim().Length > 0);

    /// <summary>
    /// This record as a connection, to whichever of its endpoints answers from here (see
    /// <see cref="AlternateEndpoints"/>). A record with no alternates never probes anything.
    /// </summary>
    public NvrConnection ToConnection() =>
        ToConnection(HasAlternates ? EndpointResolver.Shared.Resolve(this).Endpoint : PrimaryEndpoint);

    /// <summary>This record as a connection to one specific endpoint — Test connection's form.</summary>
    public NvrConnection ToConnection(DeviceEndpoint endpoint) => new()
    {
        Host = endpoint.Host,
        HttpPort = endpoint.HttpPort,
        RtspPort = endpoint.RtspPort,
        SdkPort = endpoint.SdkPort,
        SdkTls = endpoint.SdkTls,
        Username = Username,
        Password = Password,
        UseTls = UseTls,
    };

    /// <summary>This record as the Access engine's connection type. Panels only.</summary>
    /// <remarks>
    /// Always the primary address: a panel's address label is the key its roster, the access
    /// policy and every card are stamped with, so reaching it another way would split one
    /// panel into two. Alternates are a recorder feature.
    /// </remarks>
    public AccessPanelConnection ToPanelConnection() => new()
    {
        Host = Host,
        SdkPort = SdkPort,
        SdkTls = SdkTls,
        Username = Username,
        Password = Password,
    };

    /// <summary>
    /// The identity-pin key for this record: the port it authenticates on. For a recorder
    /// that is the web port; a panel's only port is the SDK one.
    /// </summary>
    [JsonIgnore]
    public string Address => DeviceAddress.Format(Host, AuthPort);

    /// <summary>This record as the fleet audit sees it.</summary>
    public FleetRecord ToFleetRecord() =>
        new(Name.Length > 0 ? Name : Address, Host, AuthPort,
            ExpectedSerial.Length > 0 ? ExpectedSerial : null);

    [JsonIgnore]
    private int AuthPort => IsPanel ? SdkPort : HttpPort;
}

public static class DeviceStore
{
    private static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DVRTool");

    private static string FilePath => Path.Combine(Dir, "devices.json");

    public static List<SavedDevice> Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return [];
            var devices = JsonSerializer.Deserialize<List<SavedDevice>>(File.ReadAllText(FilePath))
                ?? [];
            foreach (var device in devices)
                MigrateDahuaSdkPort(device);
            return devices;
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// Repoints a Dahua entry still carrying Hikvision's SDK port at Dahua's own.
    /// </summary>
    /// <remarks>
    /// The SDK port used to default to 8000 regardless of vendor, so every Dahua unit added
    /// before that was fixed carries a number that means nothing on Dahua hardware — the port
    /// check reports it dead and the operator is sent chasing a firewall rule for a port the
    /// recorder never opened. Rewriting it is safe in a way most silent migrations are not:
    /// nothing dials this port, so a wrong guess costs one misleading line in
    /// <b>Test connection</b> rather than a failed connection, and 8000 is not a port Dahua
    /// firmware puts anything on. A port the operator actually moved is left alone, since only
    /// the exact old default is touched.
    /// </remarks>
    private static void MigrateDahuaSdkPort(SavedDevice device)
    {
        if (device.VendorKind == DVRTool.Core.Vendor.Dahua &&
            device.SdkPort == VendorPorts.HikvisionSdk)
            device.SdkPort = VendorPorts.DahuaSdk;
    }

    public static void Save(IEnumerable<SavedDevice> devices)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(devices.ToList(),
            new JsonSerializerOptions { WriteIndented = true }));
    }
}
