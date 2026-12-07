using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DVRTool.Core;

namespace DVRTool.Vendors.HikvisionSdk;

/// <summary>
/// Every P/Invoke into Hikvision's HCNetSDK, plus the process-wide SDK lifetime.
/// Nothing outside this file talks to the native library.
/// </summary>
/// <remarks>
/// <para>
/// Two unrelated features ride this one library — door panels
/// (<c>DVRTool.Vendors.HikvisionAccess</c>) and SDK live video
/// (<see cref="HikvisionSdkSession"/>) — which is why the P/Invoke surface and the
/// reference-counted <see cref="SdkRuntime"/> live in an assembly of their own rather than
/// inside either consumer.
/// </para>
/// Marshalling rules learned the hard way against live DS-K2604 panels:
/// <list type="bullet">
///   <item>64-bit process only — the SDK ships x64 and x86 builds that cannot mix.</item>
///   <item>Strings are ANSI, not Unicode.</item>
///   <item>The remote-config callback fires on an SDK-owned native thread, so the
///     delegate must be rooted for the whole call (a collected delegate = hard crash)
///     and must never let an exception escape into native code.</item>
///   <item><c>HCNetSDK.dll</c> pulls in <c>HCCore.dll</c> and the <c>HCNetSDKCom\</c>
///     plugins (notably <c>HCCoreDevCfg.dll</c>, which is what actually implements the
///     access-control config commands). They resolve only if the SDK directory is on the
///     DLL search path, so <see cref="SdkRuntime"/> pre-loads them by full path.</item>
/// </list>
/// </remarks>
[SupportedOSPlatform("windows")]
public static class HcNetSdk
{
    private const string Dll = "HCNetSDK.dll";

    // ---- access-control config commands (Device Network SDK, access-control volume) ----

    /// <summary>Enumerate/query card parameters. Long-connection command.</summary>
    public const uint NET_DVR_GET_CARD_CFG_V50 = 2178;

    /// <summary>Write card parameters. Long-connection command.</summary>
    public const uint NET_DVR_SET_CARD_CFG_V50 = 2179;

    /// <summary>
    /// Card → cardholder-name association. DS-K2604 V2.0 firmware answers this with
    /// error 23 (NOSUPPORT): those panels store no cardholder identity whatsoever.
    /// </summary>
    public const uint NET_DVR_GET_CARD_USERINFO_CFG = 2163;

    /// <summary><c>ENUM_ACS_SEND_DATA</c> — the data type for access-host payloads.</summary>
    public const uint ENUM_ACS_SEND_DATA = 0x3;

    // ---- remote-config callback contract ----

    public const uint NET_SDK_CALLBACK_TYPE_STATUS = 0;
    public const uint NET_SDK_CALLBACK_TYPE_PROGRESS = 1;
    public const uint NET_SDK_CALLBACK_TYPE_DATA = 2;

    public const int NET_SDK_CALLBACK_STATUS_SUCCESS = 1000;
    public const int NET_SDK_CALLBACK_STATUS_PROCESSING = 1001;
    public const int NET_SDK_CALLBACK_STATUS_FAILED = 1002;
    public const int NET_SDK_CALLBACK_STATUS_EXCEPTION = 1003;

    // ---- live preview (Device Network SDK, preview volume) ----

    /// <summary>
    /// <c>dwLinkMode</c> 0: the media comes back multiplexed over the very TCP session the
    /// login already authenticated on.
    /// </summary>
    /// <remarks>
    /// This is the whole reason SDK live view reaches sites RTSP cannot. The other modes
    /// (1 UDP, 2 multicast, 3 RTP, 4 RTP/RTSP, 5 RTP/HTTP, 6 HRUDP) all want a second port
    /// open; mode 4 is the one that would dial 554 and hit the closed firewall. iVMS-4200
    /// uses 0, which is why it works on sites where only the SDK port is forwarded.
    /// </remarks>
    public const uint LinkModeTcp = 0;

    /// <summary>Stream header — arrives once, before any media, and must be written first.</summary>
    public const uint NET_DVR_SYSHEAD = 1;

    /// <summary>Muxed audio+video payload.</summary>
    public const uint NET_DVR_STREAMDATA = 2;

    /// <summary>
    /// Hikvision's private out-of-band channel (smart-event overlays and the like). Not
    /// media: writing it into the media stream corrupts the mux.
    /// </summary>
    public const uint NET_DVR_PRIVATE_DATA = 112;

    /// <summary><c>NET_DVR_PREVIEW_INFO</c>. 288 bytes on x64 — see the field comments.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NET_DVR_PREVIEW_INFO
    {
        /// <summary>
        /// The device's own channel number, which is not the display channel — an NVR's first
        /// IP camera is channel 33. <see cref="SdkChannelMap"/> does the conversion.
        /// </summary>
        public int lChannel;

        /// <summary>0 main, 1 sub, 2 third.</summary>
        public uint dwStreamType;

        /// <summary>See <see cref="LinkModeTcp"/>.</summary>
        public uint dwLinkMode;

        /// <summary>
        /// Zero means "do not decode or render — hand the bytes to the callback instead",
        /// which is the only mode used here: a non-zero HWND would put Hikvision's renderer
        /// on screen and take the stream away from LibVLC.
        /// </summary>
        /// <remarks>
        /// Naturally aligned to offset 16 on x64, so the four bytes after
        /// <c>dwLinkMode</c> are padding in both the C header and here.
        /// </remarks>
        public IntPtr hPlayWnd;

        /// <summary>Whether the SDK blocks until the stream is set up. 1 = report failure now.</summary>
        public uint bBlocked;

        public uint bPassbackRecord;
        public byte byPreviewMode;

        /// <summary><c>byStreamID[32]</c> — only meaningful for zero-channel encoding.</summary>
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] byStreamID;

        public byte byProtoType;
        public byte byRes1;
        public byte byVideoCodingType;
        public uint dwDisplayBufNum;
        public byte byNPQMode;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 215)]
        public byte[] byRes;

        /// <summary>A preview request for one channel over the private TCP transport.</summary>
        public static NET_DVR_PREVIEW_INFO ForCallback(int sdkChannel, uint streamType) => new()
        {
            lChannel = sdkChannel,
            dwStreamType = streamType,
            dwLinkMode = LinkModeTcp,
            hPlayWnd = IntPtr.Zero,
            // Blocking: a channel that cannot start says so from RealPlay's return value,
            // rather than handing back a live handle that never delivers a byte.
            bBlocked = 1,
            byStreamID = new byte[32],
            byRes = new byte[215],
        };
    }

    /// <summary>
    /// <c>REALDATACALLBACK</c>. Fires on an SDK-owned native thread, so the delegate must be
    /// rooted for the lifetime of the stream and must never let an exception escape.
    /// </summary>
    /// <remarks>
    /// It must also never block: the SDK feeds every stream on this thread, and a slow
    /// callback stalls the socket the whole session shares.
    /// </remarks>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void RealDataCallback(int lRealHandle, uint dwDataType, IntPtr pBuffer,
        uint dwBufSize, IntPtr pUser);

    [DllImport(Dll)]
    public static extern int NET_DVR_RealPlay_V40(int lUserID,
        ref NET_DVR_PREVIEW_INFO lpPreviewInfo, RealDataCallback? fRealDataCallBack_V30,
        IntPtr pUser);

    [DllImport(Dll)]
    public static extern bool NET_DVR_StopRealPlay(int lRealHandle);

    // ---- error codes actually observed on these panels ----

    public const uint NET_DVR_PASSWORD_ERROR = 1;
    public const uint NET_DVR_NOENOUGHPRI = 2;
    public const uint NET_DVR_NETWORK_FAIL_CONNECT = 7;
    public const uint NET_DVR_PARAMETER_ERROR = 17;
    public const uint NET_DVR_NOSUPPORT = 23;
    public const uint NET_DVR_USER_LOCKED = 96;

    /// <summary>
    /// Every stream slot on the device is taken. Live view is the one feature that hits
    /// this: each viewer burns a session, and iVMS-4200 sitting on the same recorder has
    /// usually taken several already.
    /// </summary>
    public const uint NET_DVR_OVER_MAXLINK = 46;

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetDllDirectory(string? lpPathName);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr LoadLibrary(string lpFileName);

    [DllImport("kernel32", SetLastError = true)]
    public static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool SetStdHandle(int nStdHandle, IntPtr hHandle);

    [DllImport(Dll)]
    public static extern bool NET_DVR_Init();

    [DllImport(Dll)]
    public static extern bool NET_DVR_Cleanup();

    [DllImport(Dll)]
    public static extern uint NET_DVR_GetLastError();

    [DllImport(Dll)]
    public static extern bool NET_DVR_SetConnectTime(uint dwWaitTime, uint dwTryTimes);

    /// <summary>
    /// Pass <paramref name="dwEnableRecon"/> = 0. Background reconnect threads keep the
    /// SDK alive after logout and re-dial panels nobody asked about.
    /// </summary>
    [DllImport(Dll)]
    public static extern bool NET_DVR_SetReconnect(uint dwInterval, int dwEnableRecon);

    [DllImport(Dll, CharSet = CharSet.Ansi)]
    public static extern int NET_DVR_Login_V30(string sDVRIP, ushort wDVRPort,
        string sUserName, string sPassword, IntPtr lpDeviceInfo);

    /// <summary>
    /// <c>NET_DVR_Login_V40</c>, taken as raw buffers: <c>NET_DVR_USER_LOGIN_INFO</c> in,
    /// <c>NET_DVR_DEVICEINFO_V40</c> out. Used only for the TLS login — see <see cref="Login"/>.
    /// </summary>
    [DllImport(Dll)]
    private static extern int NET_DVR_Login_V40(IntPtr pLoginInfo, IntPtr lpDeviceInfo);

    // NET_DVR_USER_LOGIN_INFO on x64, natural alignment. Offsets proven by a live TLS login
    // to a DS-7716NI-I4/16P(B) on 8443 (2026-12-07): the serial and channel counts came back
    // identical to the plain login's.
    private const int LoginInfoSize = 416;
    private const int LoginAddressOffset = 0, LoginAddressMax = 129;
    private const int LoginPortOffset = 130;
    private const int LoginUserOffset = 132, LoginUserMax = 64;
    private const int LoginPasswordOffset = 196, LoginPasswordMax = 64;
    private const int LoginModeOffset = 286;   // byLoginMode: 0 private, 1 ISAPI, 2 adaptive
    private const int LoginHttpsOffset = 287;  // byHttps: 0 tcp, 1 tls, 2 adaptive

    /// <summary>
    /// One SDK login, over the plain listener or the Enhanced SDK (TLS) one. Returns the user
    /// id, negative on failure (then <see cref="NET_DVR_GetLastError"/> says why).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <paramref name="deviceInfo"/> must be a zeroed buffer of at least 512 bytes. Either
    /// path leaves a <c>NET_DVR_DEVICEINFO_V30</c> at its start — <c>NET_DVR_DEVICEINFO_V40</c>
    /// begins with one — so the serial and channel offsets every caller reads do not move.
    /// </para>
    /// <para>
    /// The plain path stays on <c>NET_DVR_Login_V30</c>, the call every site has been
    /// verified against. TLS needs <c>NET_DVR_Login_V40</c> with <c>byHttps = 1</c> and
    /// <c>byLoginMode = 0</c> (private protocol, never "adaptive": an adaptive login that
    /// fails retries another way, and a second attempt is how an account gets locked).
    /// </para>
    /// <para>
    /// <c>byVerifyMode</c> stays 0: the SDK does not verify the recorder's certificate, which
    /// is self-signed on every unit. The session is encrypted against anyone listening on the
    /// path; <em>which</em> device answered is still settled the way it is for every other
    /// transport — by the serial pin, checked by the caller straight after this returns.
    /// </para>
    /// </remarks>
    public static int Login(string host, int port, string userName, string password, bool tls,
        IntPtr deviceInfo)
    {
        if (!tls)
            return NET_DVR_Login_V30(host, (ushort)port, userName, password, deviceInfo);

        byte[] address = System.Text.Encoding.UTF8.GetBytes(host);
        byte[] user = System.Text.Encoding.UTF8.GetBytes(userName);
        byte[] pass = System.Text.Encoding.UTF8.GetBytes(password);
        if (address.Length >= LoginAddressMax)
            throw new NvrException($"host name too long for the SDK ({address.Length} bytes; limit {LoginAddressMax - 1}).");
        if (user.Length >= LoginUserMax)
            throw new NvrException($"user name too long for the SDK ({user.Length} bytes; limit {LoginUserMax - 1}).");
        if (pass.Length >= LoginPasswordMax)
            throw new NvrException($"password too long for the SDK ({pass.Length} bytes; limit {LoginPasswordMax - 1}).");

        IntPtr login = Marshal.AllocHGlobal(LoginInfoSize);
        try
        {
            Zero(login, LoginInfoSize);
            Marshal.Copy(address, 0, login + LoginAddressOffset, address.Length);
            Marshal.WriteInt16(login, LoginPortOffset, unchecked((short)(ushort)port));
            Marshal.Copy(user, 0, login + LoginUserOffset, user.Length);
            Marshal.Copy(pass, 0, login + LoginPasswordOffset, pass.Length);
            Marshal.WriteByte(login, LoginModeOffset, 0);
            Marshal.WriteByte(login, LoginHttpsOffset, 1);
            // cbLoginResult / bUseAsynLogin stay zero: a synchronous login, one attempt.
            return NET_DVR_Login_V40(login, deviceInfo);
        }
        finally
        {
            // The password was sitting in this buffer in the clear.
            Zero(login, LoginInfoSize);
            Marshal.FreeHGlobal(login);
            Array.Clear(pass);
        }
    }

    private static void Zero(IntPtr buffer, int length)
    {
        for (int i = 0; i < length; i++)
            Marshal.WriteByte(buffer, i, 0);
    }

    /// <summary>
    /// What to add to a failed-login message when the attempt was over TLS: the likeliest
    /// cause is not the password.
    /// </summary>
    public static string TlsLoginHint(bool tls) => tls
        ? " (Enhanced SDK / TLS login — check that the recorder's Enhanced SDK Service is " +
          "enabled and that this is its port, not the plain SDK port or the HTTPS port)"
        : "";

    [DllImport(Dll)]
    public static extern bool NET_DVR_Logout(int lUserID);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void RemoteConfigCallback(uint dwType, IntPtr lpBuffer, uint dwBufLen,
        IntPtr pUserData);

    [DllImport(Dll)]
    public static extern int NET_DVR_StartRemoteConfig(int lUserID, uint dwCommand,
        IntPtr lpInBuffer, uint dwInBufferLen, RemoteConfigCallback cbStateCallback,
        IntPtr pUserData);

    [DllImport(Dll)]
    public static extern bool NET_DVR_SendRemoteConfig(int lHandle, uint dwDataType,
        IntPtr pSendBuf, uint dwBufSize);

    [DllImport(Dll)]
    public static extern bool NET_DVR_StopRemoteConfig(int lHandle);

    [DllImport(Dll)]
    public static extern bool NET_DVR_GetDeviceConfig(int lUserID, uint dwCommand,
        uint dwCount, IntPtr lpInBuffer, uint dwInBufferSize, IntPtr lpStatusList,
        IntPtr lpOutBuffer, uint dwOutBufferSize);

    /// <summary>Human-readable text for the SDK error codes this driver can actually hit.</summary>
    /// <remarks>
    /// <c>NET_DVR_GetErrorMsg</c> is deliberately not used: the shipped builds have no
    /// string for code 23 and cheerfully report it as "No error", which sends an operator
    /// hunting for the wrong problem.
    /// </remarks>
    public static string DescribeError(uint code) => code switch
    {
        0 => "no error",
        NET_DVR_PASSWORD_ERROR => "wrong user name or password (1)",
        NET_DVR_NOENOUGHPRI => "insufficient privilege for this account (2)",
        4 => "illegal channel (4)",
        NET_DVR_NETWORK_FAIL_CONNECT =>
            "cannot connect — device offline, wrong IP, or the SDK port blocked (7)",
        8 => "the device refused the connection (8)",
        10 => "receive timeout (10)",
        // Documented as "wrong data sent to, or returned by, the device". What it means in
        // practice on a preview start is a channel with nothing behind it: a DS-7716NI
        // answers exactly this for an IP channel whose camera is offline.
        11 =>
            "the device rejected the request (11) — on a live view this is what a channel " +
            "with no camera on it answers",
        12 => "the SDK rejected the call order (12)",
        NET_DVR_PARAMETER_ERROR =>
            "parameter error — the command exists but the struct or its size is wrong (17)",
        NET_DVR_NOSUPPORT => "this device firmware does not implement that command (23)",
        41 => "SDK not initialized (41)",
        NET_DVR_OVER_MAXLINK =>
            "the device is out of stream slots (46) — close a live view in iVMS-4200 or " +
            "another client, or use the sub-stream",
        47 => "the user is not logged in (47)",
        NET_DVR_USER_LOCKED =>
            "account locked out after repeated failed logins (96) — wait for the lockout to expire",
        _ => $"SDK error {code}",
    };

    public static NvrException Fail(string what)
    {
        uint code = NET_DVR_GetLastError();
        return new NvrException($"{what}: {DescribeError(code)}", statusCode: (int)code);
    }
}

/// <summary>
/// Owns the one-per-process <c>NET_DVR_Init</c>/<c>NET_DVR_Cleanup</c> pair.
/// </summary>
/// <remarks>
/// The SDK is global state, not per-connection: initializing twice or cleaning up while
/// another client is still logged in tears down that client's session. Access is therefore
/// reference-counted, so talking to three panels at once works and the last client out
/// turns the lights off.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class SdkRuntime : IDisposable
{
    private static readonly object Gate = new();
    private static int _refCount;
    private static string? _loadedFrom;

    /// <summary>
    /// Whether the preview plugin set has been pulled in. Process-wide, like the modules it
    /// tracks: <c>LoadLibrary</c> is not undone by a logout.
    /// </summary>
    private static bool _previewLoaded;

    private bool _disposed;

    public string SdkDirectory { get; }

    private SdkRuntime(string sdkDirectory) => SdkDirectory = sdkDirectory;

    private static bool? _installed;

    /// <summary>
    /// Whether HCNetSDK can be found on this machine — asked without loading anything.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The SDK ships with iVMS-4200 / HikCentral rather than with DVRTool, so "is it here at
    /// all" is a real question on a fresh workstation, and one the GUI has to answer before it
    /// can offer the SDK transport as a camera's default route rather than as a click.
    /// </para>
    /// <para>
    /// The answer is cached for the process: an install that appears mid-session is not worth
    /// probing the file system for on every device click, and it is picked up on the next run.
    /// A true here is "the DLL is where <see cref="Acquire"/> will look", not "the SDK
    /// initialized" — that can still fail, and says so when it does.
    /// </para>
    /// </remarks>
    public static bool IsInstalled => _installed ??= ProbeInstalled();

    /// <summary>
    /// Forgets the cached <see cref="IsInstalled"/> answer — called after DVRTool itself has
    /// just installed the SDK, which is the one mid-session change worth noticing.
    /// </summary>
    public static void Refresh() => _installed = null;

    private static bool ProbeInstalled()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            return false;
        if (_loadedFrom is not null)
            return true;
        return SdkLocator.Find() is not null;
    }

    /// <summary>
    /// Initializes (or joins) the SDK. <paramref name="sdkDirectory"/> null means: use
    /// <c>OCB_SDK_DIR</c>, else probe the usual install locations.
    /// </summary>
    public static SdkRuntime Acquire(string? sdkDirectory)
    {
        if (!OperatingSystem.IsWindows())
            throw new NvrException(
                "Access-control panels are reached through Hikvision's HCNetSDK, which is " +
                "Windows-only. Run this on the Windows host that has the SDK installed.");

        if (!Environment.Is64BitProcess)
            throw new NvrException(
                "HCNetSDK.dll is 64-bit; this process is 32-bit and cannot load it.");

        string dir = ResolveDirectory(sdkDirectory);

        lock (Gate)
        {
            if (_refCount > 0)
            {
                // Two different SDK copies in one process would load two HCNetSDK images
                // and the second Init would fight the first.
                if (!string.Equals(_loadedFrom, dir, StringComparison.OrdinalIgnoreCase))
                    throw new NvrException(
                        $"the SDK is already loaded from '{_loadedFrom}'; one process cannot " +
                        $"also load it from '{dir}'.");
                _refCount++;
                return new SdkRuntime(dir);
            }

            using (new StdoutToStderr())
            {
                Preload(dir);

                if (!HcNetSdk.NET_DVR_Init())
                    throw HcNetSdk.Fail($"NET_DVR_Init failed (SDK directory '{dir}')");
            }

            // 3s / one attempt: a panel that is not answering should fail fast, and a retry
            // loop against a wrong password is what triggers the device's IP lockout.
            HcNetSdk.NET_DVR_SetConnectTime(3000, 1);
            HcNetSdk.NET_DVR_SetReconnect(5000, 0);

            _loadedFrom = dir;
            _refCount = 1;
            return new SdkRuntime(dir);
        }
    }

    private static string ResolveDirectory(string? requested)
    {
        var candidates = SdkLocator.Candidates(requested);
        if (candidates.FirstOrDefault(c => c.Problem is null) is { } usable)
            return Path.GetFullPath(usable.Directory);

        if (candidates.Count == 1 && candidates[0].Source is SdkSource.Requested or SdkSource.Environment)
            throw new NvrException(
                $"the SDK folder named by {candidates[0].Origin} ('{candidates[0].Directory}') is not " +
                $"usable: {candidates[0].Problem}.");

        string looked = candidates.Count == 0
            ? "no Hikvision client or DVRTool-downloaded copy was found."
            : "Looked at:\n  " + string.Join("\n  ", candidates.Select(c => $"{c.Directory} — {c.Problem}"));
        throw new NvrException(
            "Could not find a usable Hikvision SDK (HCNetSDK.dll, 64-bit). Run `dvrtool sdk install` " +
            "(or \"Get SDK…\" in the GUI) to fetch Hikvision's Device Network SDK, install iVMS-4200 / " +
            "HikCentral Lite, or point --sdk-dir / OCB_SDK_DIR at a folder holding HCNetSDK.dll. " + looked);
    }

    /// <summary>
    /// Loads HCNetSDK and its plugin set by absolute path.
    /// </summary>
    /// <remarks>
    /// The plugins are pre-loaded deliberately. The SDK asks for them later by bare file
    /// name (<c>LoadLibrary("HCCoreDevCfg.dll")</c>); once a module of that name is already
    /// in the process it is reused, which spares us mutating the process-wide current
    /// directory the way Hikvision's own samples do.
    /// </remarks>
    private static void Preload(string dir)
    {
        HcNetSdk.SetDllDirectory(dir);

        if (HcNetSdk.LoadLibrary(Path.Combine(dir, "HCNetSDK.dll")) == IntPtr.Zero)
            throw new NvrException(
                $"LoadLibrary failed for '{Path.Combine(dir, "HCNetSDK.dll")}' " +
                $"(Win32 error {Marshal.GetLastWin32Error()}). A 32-bit SDK in a 64-bit " +
                "process is the usual cause.");

        // Only the modules every session needs. Loading the whole HCNetSDKCom folder also
        // drags in the audio and preview plugins, whose initializers print "Load
        // OpenAL32.dll success!" and friends straight to stdout — which would corrupt this
        // tool's own machine-readable output. The preview plugin is therefore loaded on
        // demand instead, by EnsurePreviewPlugins.
        LoadPlugins(dir,
            "HCCore.dll",
            Path.Combine("HCNetSDKCom", "HCCoreDevCfg.dll"),
            Path.Combine("HCNetSDKCom", "HCGeneralCfgMgr.dll"));
    }

    private static void LoadPlugins(string dir, params string[] relativePaths)
    {
        foreach (string relative in relativePaths)
        {
            string path = Path.Combine(dir, relative);
            // Best effort: a genuinely missing plugin surfaces later as a clear
            // per-command SDK error rather than a confusing failure here.
            if (File.Exists(path))
                HcNetSdk.LoadLibrary(path);
        }
    }

    /// <summary>
    /// Loads the plugins that implement live preview. Idempotent, and only ever called by a
    /// caller that is about to stream.
    /// </summary>
    /// <remarks>
    /// Deliberately not part of <see cref="Preload"/>. <c>HCPreview.dll</c> and its
    /// neighbours announce themselves on stdout as they initialize, and `dvrtool access
    /// find` piping a roster into a script must not have SDK banner text spliced into it.
    /// A command that asks for video has already accepted that noise; one that asks for a
    /// card list has not.
    /// </remarks>
    public void EnsurePreviewPlugins()
    {
        lock (Gate)
        {
            if (_previewLoaded)
                return;
            using var quiet = new StdoutToStderr();
            LoadPlugins(SdkDirectory,
                Path.Combine("HCNetSDKCom", "HCPreview.dll"),
                Path.Combine("HCNetSDKCom", "StreamTransClient.dll"),
                Path.Combine("HCNetSDKCom", "SystemTransform.dll"));
            _previewLoaded = true;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        lock (Gate)
        {
            if (--_refCount > 0)
                return;
            HcNetSdk.NET_DVR_Cleanup();
            _loadedFrom = null;
            // _previewLoaded is deliberately not reset: NET_DVR_Cleanup unwinds the SDK's
            // own state, not the process's loaded modules, so a re-Acquire in the same
            // process must not print the plugin banners a second time.
        }
    }
}

/// <summary>
/// Points the process's standard-output handle at standard error while SDK modules load.
/// </summary>
/// <remarks>
/// HCNetSDK and its plugins link the C runtime statically, and each module's runtime records
/// the process's stdout handle when the module loads. Their diagnostic chatter — "Load
/// OpenAL32.dll success!" from older builds, "skip 127.0.0.1 or 0.0.0.0" on every connection
/// from 6.1.11.40 — therefore lands wherever stdout pointed at that moment. Pointing it at
/// stderr for just that moment keeps it out of `dvrtool`'s machine-readable stdout for the
/// life of the process, while DVRTool's own Console.Out keeps the real handle (it is not
/// opened inside the window). Without a console both handles are null and this does nothing.
/// </remarks>
internal readonly struct StdoutToStderr : IDisposable
{
    private const int StdOutput = -11;
    private const int StdError = -12;
    private readonly IntPtr _saved;

    public StdoutToStderr()
    {
        _saved = HcNetSdk.GetStdHandle(StdOutput);
        IntPtr err = HcNetSdk.GetStdHandle(StdError);
        if (err != IntPtr.Zero && err != new IntPtr(-1))
            HcNetSdk.SetStdHandle(StdOutput, err);
    }

    public void Dispose() => HcNetSdk.SetStdHandle(StdOutput, _saved);
}
