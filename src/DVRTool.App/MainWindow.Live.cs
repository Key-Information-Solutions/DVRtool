using System.Windows;
using DVRTool.Core;
using DVRTool.Vendors.HikvisionSdk;
using DVRTool.Vendors.NxWitness;
using LibVLCSharp.Shared;

namespace DVRTool.App;

/// <summary>
/// The Live tab: the same picture over either of two transports.
/// </summary>
/// <remarks>
/// <para>
/// RTSP is the standard route and the one this tab started with. It is also the route most
/// sites do not forward — across our installed base the RTSP port is reachable at a handful
/// of recorders and the SDK port at nearly all of them, because the SDK port is what iVMS-4200
/// needs and so is the one that got opened. Hikvision's private protocol carries the video
/// back over the very session it logged in on, which is why one open port is enough.
/// </para>
/// <para>
/// So this is not a fallback bolted onto the RTSP path — on most of the fleet it is the only
/// transport that works remotely, which is why Auto (<see cref="DefaultLiveTransport"/>) tries
/// it first rather than leaving it to an operator who knows to reach for it. The SDK route is
/// Hikvision-only and needs <c>HCNetSDK.dll</c> present; both facts decide whether Auto offers
/// it, and both are still reported when an explicit choice hits them.
/// </para>
/// <para>
/// Either way the picture goes through the same LibVLC player. The SDK's data callback hands
/// over an MPEG program stream, which LibVLC demuxes from a <see cref="StreamMediaInput"/>
/// exactly as it demuxes an RTSP session — so overlays, snapshots and the existing stop/
/// dispose plumbing all keep working.
/// </para>
/// </remarks>
public partial class MainWindow
{
    /// <summary>Live transports, in the order the combo lists them.</summary>
    private enum LiveTransport
    {
        /// <summary>Try every route this device has, best first (<see cref="LiveRoutePlan"/>).</summary>
        Auto = 0,
        Rtsp = 1,
        Sdk = 2,
    }

    /// <summary>What one attempt at a route came to.</summary>
    private enum LiveAttempt
    {
        /// <summary>The route is carrying the stream.</summary>
        Playing,

        /// <summary>The route did not work; Auto may try the next one.</summary>
        Failed,

        /// <summary>
        /// Stop here, whatever the mode: the operator moved on, a start is already running, or
        /// the route reached the <i>wrong recorder</i> — a different box answering is a reason
        /// to stop, never a reason to try the same address another way.
        /// </summary>
        Abandoned,
    }

    private HikvisionSdkSession? _sdkSession;

    /// <summary>The single view's SDK preview, kept for the footer's dropped-bytes count.</summary>
    private HikvisionLiveStream? _sdkLive;

    /// <summary>Guards the SDK teardown against a Play that is still starting up.</summary>
    private int _sdkGen;

    private Task? _sdkStartTask;

    /// <summary>
    /// The transport a device gets when it is selected: <b>Auto</b>, for every device.
    /// </summary>
    /// <remarks>
    /// The previous default was a guess per device — SDK for Hikvision with HCNetSDK.dll, RTSP
    /// otherwise — right at most sites and a black pane at the rest until an operator who knew
    /// about the dropdown changed it. Auto makes the same guess first
    /// (<see cref="LiveRoutePlan"/>) and then checks it: the ports are probed when the device
    /// is selected, and a route that fails hands over to the next.
    /// </remarks>
    private static LiveTransport DefaultLiveTransport(SavedDevice device) => LiveTransport.Auto;

    /// <summary>The route that last carried a picture, per device <see cref="SavedDevice.Address"/>.</summary>
    private readonly Dictionary<string, LiveRoute> _liveRouteWorked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The selected device's port probe, started on selection so ▶ Play rarely waits for it.</summary>
    private (string Address, DateTimeOffset At, Task<IReadOnlyDictionary<LiveRoute, bool?>> Probe)? _liveProbe;

    /// <summary>How long a port probe stands before Play probes again.</summary>
    private static readonly TimeSpan LiveProbeLifetime = TimeSpan.FromMinutes(5);

    /// <summary>How long Auto waits for an RTSP session before calling the route dead.</summary>
    private static readonly TimeSpan AutoRtspTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Bumped by every Play and Stop, so an Auto attempt in flight knows it was superseded.</summary>
    private int _liveAutoGen;

    /// <summary>
    /// Points the transport row at this device: the default route selected, and both entries
    /// named after the ports this device actually uses. The numbers are per-device and
    /// operators do move them, so a bare "RTSP / SDK" would leave the one question the row
    /// exists to answer — which port has to be open — unanswered.
    /// </summary>
    private void UpdateLiveTransportForDevice(SavedDevice? device)
    {
        LiveTransportAuto.Content = "Auto";
        if (device is null)
        {
            LiveTransportRtsp.Content = "RTSP";
            LiveTransportSdk.Content = "SDK";
            UpdateGetSdkButton(null);
            _liveProbe = null;
            return;
        }
        LiveTransportRtsp.Content = $"RTSP {device.RtspPort}";
        UpdateGetSdkButton(device);
        LiveTransportSdk.Content = device.VendorKind != Vendor.Hikvision
            ? "SDK (Hikvision only)"
            : SdkRuntime.IsInstalled
                ? VendorPorts.DescribeSdk(device.SdkPort, device.SdkTls)
                : $"{VendorPorts.DescribeSdk(device.SdkPort, device.SdkTls)} (not installed)";

        // Deliberately re-derived per device rather than remembered: picking a recorder is
        // also picking which of its ports is open, and an RTSP choice made for one site is
        // not a statement about the next one.
        LiveTransportCombo.SelectedIndex = (int)DefaultLiveTransport(device);

        // Probe now: by the time the operator has picked a channel and pressed Play the
        // answer is in, and Auto goes straight to a route whose port is open.
        StartLiveProbe(device);
    }

    private LiveTransport SelectedLiveTransport => LiveTransportCombo.SelectedIndex switch
    {
        (int)LiveTransport.Sdk => LiveTransport.Sdk,
        (int)LiveTransport.Rtsp => LiveTransport.Rtsp,
        _ => LiveTransport.Auto,
    };

    /// <summary>The routes this device can use from this workstation, best first.</summary>
    private static IReadOnlyList<LiveRoute> LiveRouteCandidates(SavedDevice device) =>
        LiveRoutePlan.Candidates(device.VendorKind, SdkRuntime.IsInstalled,
            // The DW Cloud relay is HTTPS only; there is no RTSP to try.
            rtspAvailable: !(device.VendorKind == Vendor.NxWitness && NxCloudRelay.IsRelayHost(device.Host)));

    private Task<IReadOnlyDictionary<LiveRoute, bool?>> StartLiveProbe(SavedDevice device)
    {
        var probe = ProbeLiveRoutesAsync(device, LiveRouteCandidates(device));
        _liveProbe = (device.Address, DateTimeOffset.UtcNow, probe);
        return probe;
    }

    /// <summary>
    /// TCP-probes each candidate route's port, in parallel, on whichever endpoint the device
    /// resolves to (an on-site address carries its own ports). A probe that throws is "not
    /// probed", never "closed".
    /// </summary>
    private static async Task<IReadOnlyDictionary<LiveRoute, bool?>> ProbeLiveRoutesAsync(
        SavedDevice device, IReadOnlyList<LiveRoute> candidates)
    {
        var result = new Dictionary<LiveRoute, bool?>();
        try
        {
            // ToConnection may resolve alternates (a TCP probe of its own) — off the UI thread.
            var conn = await Task.Run(device.ToConnection);
            var probes = candidates.Select(async route =>
            {
                int port = route == LiveRoute.Sdk ? conn.SdkPort : conn.RtspPort;
                try
                {
                    return (route, (bool?)await EndpointResolver.TcpProbeAsync(conn.Host, port,
                        EndpointResolver.ProbeTimeout, CancellationToken.None));
                }
                catch
                {
                    return (route, (bool?)null);
                }
            }).ToList();
            foreach (var (route, open) in await Task.WhenAll(probes))
                result[route] = open;
        }
        catch
        {
            // No connection to probe from — leave everything unprobed; the attempts will say why.
        }
        return result;
    }

    /// <summary>The order Auto tries this device's routes in, probing first if need be.</summary>
    private async Task<IReadOnlyList<LiveRoute>> AutoRouteOrderAsync(SavedDevice device)
    {
        var candidates = LiveRouteCandidates(device);
        var probe = _liveProbe is { } p && p.Address == device.Address &&
                    DateTimeOffset.UtcNow - p.At < LiveProbeLifetime
            ? p.Probe
            : StartLiveProbe(device);
        var reachable = await probe;
        LiveRoute? lastGood = _liveRouteWorked.TryGetValue(device.Address, out var r) ? r : null;
        return LiveRoutePlan.Order(candidates, reachable, lastGood);
    }

    /// <summary>
    /// What Auto means for the grid and the fisheye, which do not fall over mid-start: the
    /// first route in Auto's order. An explicit choice passes through unchanged.
    /// </summary>
    private async Task<LiveTransport> ResolveLiveTransportAsync(SavedDevice device)
    {
        var selected = SelectedLiveTransport;
        if (selected != LiveTransport.Auto)
            return selected;
        var order = await AutoRouteOrderAsync(device);
        return order.Count > 0 && order[0] == LiveRoute.Sdk ? LiveTransport.Sdk : LiveTransport.Rtsp;
    }

    private static string RouteName(SavedDevice device, LiveRoute route) =>
        route == LiveRoute.Sdk
            ? VendorPorts.DescribeSdk(device.SdkPort, device.SdkTls)
            : $"RTSP {device.RtspPort}";

    /// <summary>Records which route works and shows it in the combo ("Auto: SDK 8000").</summary>
    private void NoteLiveRouteWorked(SavedDevice device, LiveRoute route)
    {
        _liveRouteWorked[device.Address] = route;
        if (ReferenceEquals(device, _currentDevice))
            LiveTransportAuto.Content = $"Auto: {RouteName(device, route)}";
    }

    private async void OnLivePlay(object sender, RoutedEventArgs e)
    {
        if (_client is null || _currentDevice is null || _libVlc is null || _livePlayer is null)
        {
            SetStatus("Select a device and channel first.");
            return;
        }
        if (ChannelList.SelectedItem is not ChannelItem item)
        {
            SetStatus("Select a channel first.");
            return;
        }

        // In grid mode Play means "fill the grid again" — see MainWindow.LiveGrid.cs.
        if (_gridMode)
        {
            await StartLiveGridAsync();
            return;
        }

        // With the dewarp on, Play means the same thing on the other decoder: re-open this
        // channel through the frame source, on whatever the toolbar now says.
        if (_dewarpMode)
        {
            await StartDewarpAsync();
            return;
        }

        var stream = LiveStreamCombo.SelectedIndex == 1 ? StreamType.Sub : StreamType.Main;
        int autoGen = ++_liveAutoGen;
        switch (SelectedLiveTransport)
        {
            case LiveTransport.Sdk:
                await PlayOverSdkAsync(_currentDevice, item.Channel.Id, stream);
                return;
            case LiveTransport.Rtsp:
                PlayOverRtsp(_currentDevice, item.Channel, stream, out var error);
                if (error is not null)
                    SetStatus(error);
                return;
            default:
                await PlayAutoAsync(autoGen, _currentDevice, item.Channel, stream);
                return;
        }
    }

    /// <summary>
    /// Auto: each of the device's routes in <see cref="LiveRoutePlan"/> order until one carries
    /// the stream. Every failure is kept and reported, so a device where nothing worked says
    /// what each route answered rather than only the last.
    /// </summary>
    /// <remarks>
    /// "Carries the stream" is the same bar on both routes: the recorder accepted the preview
    /// (SDK login + start, or the RTSP session reaching Playing). A camera that is offline
    /// behind a working route is not a transport failure, so it never makes Auto fall over —
    /// the SDK's own no-video report and the player say that instead.
    /// </remarks>
    private async Task PlayAutoAsync(int autoGen, SavedDevice device, Channel channel, StreamType stream)
    {
        int selection = _selectionGen;
        bool Superseded() => autoGen != _liveAutoGen || selection != _selectionGen || _cleanupStarted;

        if (!(_liveProbe is { } p && p.Address == device.Address && p.Probe.IsCompleted))
            SetStatus($"Auto: checking which of {device.Name}'s ports answer …");
        var order = await AutoRouteOrderAsync(device);
        if (Superseded())
            return;
        if (order.Count == 0)
        {
            SetStatus($"{device.Name}: no live route from here — the SDK route is Hikvision-only " +
                "and this connection has no RTSP.");
            return;
        }

        var failures = new List<string>();
        foreach (var route in order)
        {
            string name = RouteName(device, route);
            if (failures.Count > 0)
                SetStatus($"Auto: {failures[^1]} — trying {name} …");

            LiveAttempt outcome;
            string? error;
            if (route == LiveRoute.Sdk)
            {
                (outcome, error) = await PlayOverSdkAsync(device, channel.Id, stream);
            }
            else
            {
                outcome = PlayOverRtsp(device, channel, stream, out error);
                if (outcome == LiveAttempt.Playing && _livePlayer is { } player)
                {
                    // RTSP fails in the player, not in a call — wait to hear which.
                    bool? connected = await WaitForRtspSessionAsync(player, AutoRtspTimeout);
                    if (Superseded())
                        return;
                    if (connected == false)
                    {
                        QueuePlayerStop(player);
                        outcome = LiveAttempt.Failed;
                        error = "the recorder did not open the stream";
                    }
                    else if (connected is null)
                    {
                        // Still connecting at the timeout: leave it running — it is the best
                        // evidence there is, and tearing it down would only cost the picture.
                        SetStatus($"Live: channel {channel.Id} ({stream}) over RTSP " +
                            $"{device.RtspPort} — still connecting after " +
                            $"{AutoRtspTimeout.TotalSeconds:0} s.");
                        return;
                    }
                }
            }

            if (Superseded())
                return;
            switch (outcome)
            {
                case LiveAttempt.Playing:
                    NoteLiveRouteWorked(device, route);
                    if (failures.Count > 0)
                        SetStatus($"Live: channel {channel.Id} ({stream}) over {name} — Auto " +
                            $"fell over after {string.Join("; ", failures)}.");
                    return;
                case LiveAttempt.Abandoned:
                    return;
                default:
                    if (_liveRouteWorked.TryGetValue(device.Address, out var worked) && worked == route)
                        _liveRouteWorked.Remove(device.Address);
                    failures.Add($"{name} failed ({Shorten(error ?? "no reason given")})");
                    break;
            }
        }
        if (ReferenceEquals(device, _currentDevice))
            LiveTransportAuto.Content = "Auto";
        SetStatus($"Auto: no route carried the stream — {string.Join("; ", failures)}.");
    }

    /// <summary>
    /// Points the single view's player at the channel's RTSP URL. Returns
    /// <see cref="LiveAttempt.Failed"/> with the reason when the connection has no RTSP at all;
    /// otherwise whether the session opens is the player's to report.
    /// </summary>
    private LiveAttempt PlayOverRtsp(SavedDevice device, Channel channel, StreamType stream, out string? error)
    {
        error = null;
        if (_client is null || _libVlc is null || _livePlayer is null)
        {
            error = "Select a device and channel first.";
            return LiveAttempt.Abandoned;
        }
        Uri uri;
        try
        {
            uri = _client.GetLiveUri(channel.Id, stream);
        }
        catch (NotSupportedException ex)
        {
            // Nx through the DW Cloud relay: HTTPS only, no RTSP — say so instead of handing
            // LibVLC a URL that can only fail to connect.
            error = ex.Message;
            return LiveAttempt.Failed;
        }
        using var media = CreateRtspMedia(uri);
        AddLiveDecodeOptions(media);
        StopSdkLive();
        // A new stream in the same player: the crop is the player's, so it would otherwise
        // carry over onto a different camera.
        ResetLiveZoom();
        _livePlayer.Play(media);
        _liveLabel = LiveLabel(channel, stream);
        UpdateLiveStats();
        SetStatus($"Live: channel {channel.Id} ({stream}) over RTSP {device.RtspPort}.");
        return LiveAttempt.Playing;
    }

    /// <summary>
    /// True once the player reaches Playing (the RTSP session is set up), false on an error or
    /// an end before that, null if neither happens in time.
    /// </summary>
    /// <remarks>
    /// <c>Stopped</c> is deliberately not watched: the previous stream's Stop runs on a worker
    /// (<see cref="QueuePlayerStop"/>) and can land after this Play, which would read as this
    /// session failing.
    /// </remarks>
    private static async Task<bool?> WaitForRtspSessionAsync(MediaPlayer player, TimeSpan timeout)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<EventArgs> playing = (_, _) => done.TrySetResult(true);
        EventHandler<EventArgs> failed = (_, _) => done.TrySetResult(false);
        player.Playing += playing;
        player.EncounteredError += failed;
        player.EndReached += failed;
        try
        {
            if (player.State == VLCState.Playing)
                return true;
            var finished = await Task.WhenAny(done.Task, Task.Delay(timeout));
            return finished == done.Task ? await done.Task : null;
        }
        finally
        {
            player.Playing -= playing;
            player.EncounteredError -= failed;
            player.EndReached -= failed;
        }
    }

    private void OnLiveStop(object sender, RoutedEventArgs e)
    {
        _liveAutoGen++;
        if (_dewarpMode)
        {
            // The dewarp keeps its last picture, which stays aimable — so this is the stream
            // stopping, not the mode ending.
            StopDewarp();
            SetStatus("Fisheye stopped — the recorder's stream slot is released. The last " +
                "picture stays and can still be aimed.");
            return;
        }
        QueuePlayerStop(_livePlayer);
        ResetLiveZoom();
        // The recorder holds a stream slot for as long as the preview runs, so Stop has to
        // release it rather than only blanking the window.
        StopSdkLive();
        StopLiveGrid();
        UpdateGridPageControls();
        if (_gridMode)
            SetStatus("Grid stopped — the recorder's stream slots are released. ▶ Play fills it again.");
    }

    /// <summary>
    /// Logs in over the SDK port, starts a preview, and points the existing player at it.
    /// </summary>
    /// <returns>The outcome, and on failure the reason (also already on the status line).</returns>
    private async Task<(LiveAttempt Outcome, string? Error)> PlayOverSdkAsync(SavedDevice device,
        int channel, StreamType stream)
    {
        if (device.VendorKind != Vendor.Hikvision)
        {
            string reason = device.VendorKind == Vendor.Dahua
                ? "The SDK transport is Hikvision-only. Dahua's private protocol " +
                  "(DHNetSDK on 37777) is not implemented — use RTSP."
                : $"The SDK transport is Hikvision-only. {VendorNames.Display(device.VendorKind)} " +
                  "has no SDK port; its live video is RTSP on the server port — use RTSP.";
            SetStatus(reason);
            return (LiveAttempt.Failed, reason);
        }
        if (_sdkStartTask is { IsCompleted: false })
        {
            SetStatus("Still starting the previous SDK stream …");
            return (LiveAttempt.Abandoned, null);
        }

        // Whatever was playing goes first: the recorder has a finite number of stream slots,
        // and leaving the old preview running to open another is how a site runs out of them.
        QueuePlayerStop(_livePlayer);
        StopSdkLive();
        ResetLiveZoom();

        int gen = ++_sdkGen;
        int selection = _selectionGen;
        SetStatus($"Connecting to {device.Name} on SDK port {device.SdkPort} …");

        var startTask = Task.Run(() =>
        {
            var session = HikvisionSdkSession.Open(device.ToConnection(),
                device.ExpectedSerial.Length > 0 ? device.ExpectedSerial : null, device.Name);
            try
            {
                return (Session: session, Live: session.StartLive(channel, stream));
            }
            catch
            {
                session.Dispose();
                throw;
            }
        });
        _sdkStartTask = startTask;

        try
        {
            var (session, live) = await startTask;

            // The operator moved on while the login was in flight. The session is closed
            // rather than kept: it belongs to a device that is no longer selected, and it is
            // holding one of that recorder's stream slots.
            if (gen != _sdkGen || selection != _selectionGen || _libVlc is null ||
                _livePlayer is null)
            {
                await Task.Run(session.Dispose);
                return (LiveAttempt.Abandoned, null);
            }

            _sdkSession = session;
            _sdkLive = live;

            // Non-seekable and of unknown length, which is what tells LibVLC this is live.
            using var media = new Media(_libVlc, new StreamMediaInput(live.Media));
            AddLiveDecodeOptions(media);
            _livePlayer.Play(media);
            _liveLabel = LiveLabel(ChannelList.Items.OfType<ChannelItem>()
                .FirstOrDefault(c => c.Channel.Id == channel)?.Channel, stream, channel);
            UpdateLiveStats();

            SetStatus($"Live: channel {channel} (device channel {live.SdkChannel}, {stream}) " +
                $"over the SDK port {device.SdkPort}{(device.SdkTls ? " (TLS login)" : "")} — no RTSP involved.");

            // A preview the device accepted and then never fed looks exactly like one that is
            // still connecting. Saying so beats leaving the operator watching a black pane.
            _ = ReportSdkFirstFrameAsync(gen, live, channel);
            return (LiveAttempt.Playing, null);
        }
        catch (DeviceIdentityException ex)
        {
            if (gen != _sdkGen)
                return (LiveAttempt.Abandoned, null);
            SetStatus($"{device.Name}: WRONG DEVICE on the SDK port — not connected.");
            MessageBox.Show(this,
                ex.Message + "\n\nThe SDK port is a separate forward from the web port, so it " +
                "can point at a different recorder than the rest of this record does. Nothing " +
                "was streamed from it.",
                "DVRTool — wrong device", MessageBoxButton.OK, MessageBoxImage.Error);
            return (LiveAttempt.Abandoned, null);
        }
        catch (Exception ex)
        {
            if (gen != _sdkGen)
                return (LiveAttempt.Abandoned, null);
            SetStatus($"SDK live view failed: {Shorten(ex.Message)}");
            return (LiveAttempt.Failed, ex.Message);
        }
        finally
        {
            if (ReferenceEquals(startTask, _sdkStartTask))
                _sdkStartTask = null;
        }
    }

    private async Task ReportSdkFirstFrameAsync(int gen, HikvisionLiveStream live, int channel)
    {
        bool arrived = await live.Media.WaitForDataAsync(TimeSpan.FromSeconds(15));
        if (gen != _sdkGen || arrived)
            return;
        SetStatus($"Channel {channel}: the recorder accepted the request but sent no video. " +
            "The camera is most likely offline.");
    }

    /// <summary>
    /// Ends the SDK preview and logs out, releasing the recorder's stream slot.
    /// </summary>
    /// <remarks>
    /// Both the disposal and the stream slot are the reason this is not left to the garbage
    /// collector: <c>NET_DVR_StopRealPlay</c> blocks until the SDK's receive thread joins, so
    /// it runs off the UI thread, and a preview nobody released keeps consuming a slot on the
    /// recorder until the session times out.
    /// </remarks>
    private void StopSdkLive()
    {
        _sdkGen++;
        var session = _sdkSession;
        _sdkSession = null;
        _sdkLive = null;
        if (session is null)
            return;
        _ = Task.Run(session.Dispose);
    }

    /// <summary>The footer's name for what the single view is playing: "3  Front Door  ·  main".</summary>
    private static string LiveLabel(Channel? channel, StreamType stream, int channelId = 0)
    {
        string name = channel is not null ? $"{channel.Id}  {channel.Name}" : $"{channelId}";
        return $"{name}  ·  {(stream == StreamType.Sub ? "sub" : "main")}";
    }

    /// <summary>Shutdown-time teardown: the same, but waited on.</summary>
    private async Task DisposeSdkLiveAsync()
    {
        _sdkGen++;
        _sdkLive = null;
        if (_sdkStartTask is { } starting)
        {
            // A login still in flight would otherwise complete into a closing window and
            // leak the session it just opened.
            try { await starting; }
            catch { /* already reported by PlayOverSdkAsync */ }
        }
        var session = _sdkSession;
        _sdkSession = null;
        if (session is not null)
            await Task.Run(session.Dispose);
    }
}
