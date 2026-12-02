using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using DVRTool.Core;
using Microsoft.Win32;

namespace DVRTool.App;

/// <summary>
/// One clip in the export list: a camera on a saved recorder, and its window. The times are
/// edited as text so a typo is shown in the row instead of being quietly rejected.
/// </summary>
public sealed class ExportRow : INotifyPropertyChanged
{
    private DateTime _start;
    private DateTime _end;
    private string _status = "";

    public ExportRow(SavedDevice device, int channel, string? cameraName, DateTime start, DateTime end)
    {
        Device = device;
        Channel = channel;
        CameraName = cameraName;
        _start = start;
        _end = end;
    }

    public SavedDevice Device { get; }
    public string DeviceName => Device.Name;
    public int Channel { get; }
    public string? CameraName { get; }

    public DateTime Start
    {
        get => _start;
        set { _start = value; Changed(); Changed(nameof(StartText)); }
    }

    public DateTime End
    {
        get => _end;
        set { _end = value; Changed(); Changed(nameof(EndText)); }
    }

    public string StartText
    {
        get => ExportBatch.FormatTime(_start);
        set => SetTime(value, isStart: true);
    }

    public string EndText
    {
        get => ExportBatch.FormatTime(_end);
        set => SetTime(value, isStart: false);
    }

    public string Status
    {
        get => _status;
        set { _status = value; Changed(); }
    }

    public ExportRequest ToRequest() =>
        new(Device.Name, Device.VendorKind, Channel, CameraName, Start, End);

    private void SetTime(string text, bool isStart)
    {
        var parsed = ExportBatch.ParseTime(text, (isStart ? _start : _end).Date);
        if (parsed is null)
        {
            Status = $"\"{text}\" is not a time. Use yyyy-MM-dd HH:mm:ss, or HH:mm:ss for the same day.";
            Changed(isStart ? nameof(StartText) : nameof(EndText)); // put the old value back in the cell
            return;
        }
        if (isStart) Start = parsed.Value; else End = parsed.Value;
        Status = ExportBatch.Invalid(ToRequest()) ?? "";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Changed([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Several cameras exported with one click: from one recorder or several, sharing a clip
/// window or each with its own. Rows come from here (pick a recorder, check cameras) or from
/// the Playback tab's "Add to list". The list belongs to the main window, so closing this
/// window keeps it.
/// </summary>
/// <remarks>
/// Exports run one at a time, grouped by recorder so each recorder is logged in to and
/// identity-checked once. A recorder that answers as different hardware is skipped
/// whole, as everywhere else in DVRTool: an export filed under one site holding another's
/// footage is the failure the identity pin exists to stop. Names and refusals come from
/// <see cref="ExportBatch.Plan"/>, and nothing on disk is ever replaced.
/// </remarks>
public partial class ExportListWindow : Window
{
    private sealed class CameraCheck(Channel channel)
    {
        public Channel Channel { get; } = channel;
        public bool Checked { get; set; }
        public string Label => Channel.Online == false
            ? $"{Channel.Id}  {Channel.Name}  (offline)"
            : $"{Channel.Id}  {Channel.Name}";
    }

    private readonly ObservableCollection<ExportRow> _rows;
    private readonly Func<IReadOnlyList<SavedDevice>> _recorders;
    private readonly Action _saveDevices;
    private readonly Func<(DateTime Start, DateTime End)?> _playbackClip;
    private CancellationTokenSource? _exportCts;
    private CancellationTokenSource? _channelsCts;
    private int _recorderGen;

    public ExportListWindow(ObservableCollection<ExportRow> rows, Func<IReadOnlyList<SavedDevice>> recorders,
        Action saveDevices, Func<(DateTime Start, DateTime End)?> playbackClip, bool remux)
    {
        InitializeComponent();
        _rows = rows;
        _recorders = recorders;
        _saveDevices = saveDevices;
        _playbackClip = playbackClip;
        RowsGrid.ItemsSource = _rows;
        RemuxCheck.IsChecked = remux;
        RecorderCombo.ItemsSource = _recorders();
        RecorderCombo.DropDownOpened += (_, _) =>
        {
            var current = RecorderCombo.SelectedItem;
            RecorderCombo.ItemsSource = _recorders();
            RecorderCombo.SelectedItem = current;
        };
        ClipDay.SelectedDate = DateTime.Today;
        TakeClip(_playbackClip());
        _rows.CollectionChanged += (_, _) => UpdateSummary();
        UpdateSummary();
        Closing += (_, e) =>
        {
            if (_exportCts is not null)
            {
                var answer = MessageBox.Show(this, "An export is running. Stop it and close?",
                    "Export list", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                _exportCts.Cancel();
            }
            _channelsCts?.Cancel();
        };
    }

    // ----- the shared clip -----

    /// <summary>Puts a clip into the shared clip boxes (the Playback tab's, or one handed in).</summary>
    public void TakeClip((DateTime Start, DateTime End)? clip)
    {
        if (clip is not { } c)
            return;
        ClipDay.SelectedDate = c.Start.Date;
        ClipStart.Text = ClipRange.Format(c.Start.Date, c.Start);
        ClipEnd.Text = ClipRange.Format(c.Start.Date, c.End);
    }

    private (DateTime Start, DateTime End)? SharedClip(bool report = true)
    {
        var day = (ClipDay.SelectedDate ?? DateTime.Today).Date;
        var range = ClipRange.Parse(day, ClipStart.Text, ClipEnd.Text, out var error);
        if (range is null && report)
            Say(error ?? "Type a clip start and end first, or press Take playback clip.");
        return range;
    }

    private void OnTakePlaybackClip(object sender, RoutedEventArgs e)
    {
        var clip = _playbackClip();
        if (clip is null)
        {
            Say("No clip on the Playback tab. Drag across its timeline, or type a start and end.");
            return;
        }
        TakeClip(clip);
        Say("Took the Playback tab's clip.");
    }

    private void OnApplyToSelected(object sender, RoutedEventArgs e) =>
        ApplyClip(RowsGrid.SelectedItems.OfType<ExportRow>().ToList(), "selected");

    private void OnApplyToAll(object sender, RoutedEventArgs e) => ApplyClip(_rows.ToList(), "all");

    private void ApplyClip(IReadOnlyList<ExportRow> rows, string which)
    {
        if (rows.Count == 0)
        {
            Say(which == "selected" ? "Select rows first (Ctrl/Shift-click for several)." : "The list is empty.");
            return;
        }
        if (SharedClip() is not { } clip)
            return;
        foreach (var row in rows)
        {
            row.Start = clip.Start;
            row.End = clip.End;
            row.Status = "";
        }
        Say($"Clip applied to {rows.Count} row(s).");
    }

    // ----- adding cameras -----

    private async void OnRecorderChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        int gen = ++_recorderGen;
        _channelsCts?.Cancel();
        CameraChecks.ItemsSource = null;
        if (RecorderCombo.SelectedItem is not SavedDevice device)
            return;

        var cts = new CancellationTokenSource();
        _channelsCts = cts;
        RecorderHint.Text = $"Reading {device.Name} …";
        try
        {
            var (client, problem) = await ConnectAsync(device, cts.Token);
            using (client)
            {
                if (gen != _recorderGen)
                    return;
                if (client is null)
                {
                    RecorderHint.Text = problem;
                    return;
                }
                var channels = await client.GetChannelsAsync(cts.Token);
                if (gen != _recorderGen)
                    return;
                CameraChecks.ItemsSource = channels.Select(c => new CameraCheck(c)).ToList();
                RecorderHint.Text = $"{channels.Count} camera(s). Check the ones you need, then Add checked.";
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (gen == _recorderGen)
                RecorderHint.Text = $"Could not read {device.Name}: {ex.Message}";
        }
    }

    private void OnCheckAll(object sender, RoutedEventArgs e) => SetChecks(true);

    private void OnCheckNone(object sender, RoutedEventArgs e) => SetChecks(false);

    private void SetChecks(bool value)
    {
        if (CameraChecks.ItemsSource is not IEnumerable<CameraCheck> items)
            return;
        foreach (var item in items)
            item.Checked = value;
        CameraChecks.Items.Refresh();
    }

    private void OnAddChecked(object sender, RoutedEventArgs e)
    {
        if (RecorderCombo.SelectedItem is not SavedDevice device ||
            CameraChecks.ItemsSource is not IEnumerable<CameraCheck> items)
        {
            Say("Pick a recorder and check its cameras first.");
            return;
        }
        var picked = items.Where(i => i.Checked).ToList();
        if (picked.Count == 0)
        {
            Say("Check at least one camera.");
            return;
        }
        if (SharedClip() is not { } clip)
            return;
        foreach (var p in picked)
            _rows.Add(new ExportRow(device, p.Channel.Id, p.Channel.Name, clip.Start, clip.End));
        SetChecks(false);
        Say($"Added {picked.Count} camera(s) from {device.Name}.");
    }

    // ----- the list -----

    private void OnRemoveSelected(object sender, RoutedEventArgs e)
    {
        foreach (var row in RowsGrid.SelectedItems.OfType<ExportRow>().ToList())
            _rows.Remove(row);
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 0)
            return;
        if (MessageBox.Show(this, $"Remove all {_rows.Count} row(s) from the list?", "Export list",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            _rows.Clear();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        _exportCts?.Cancel();
        Say("Canceling …");
    }

    private void UpdateSummary()
    {
        if (_exportCts is not null)
            return;
        int recorders = _rows.Select(r => r.Device).Distinct().Count();
        Title = _rows.Count == 0 ? "Export list" : $"Export list: {_rows.Count} clip(s), {recorders} recorder(s)";
        ExportButton.IsEnabled = _rows.Count > 0;
    }

    private void Say(string text) => StatusText.Text = text;

    // ----- exporting -----

    private async void OnExportAll(object sender, RoutedEventArgs e)
    {
        if (_exportCts is not null || _rows.Count == 0)
            return;
        // A cell still being edited holds a time the row does not have yet.
        RowsGrid.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, true);

        var picker = new OpenFolderDialog { Title = "Folder for the exported clips" };
        if (picker.ShowDialog(this) != true)
            return;
        string folder = picker.FolderName;

        var rows = _rows.ToList();
        RemuxContainer? container = RemuxCheck.IsChecked == true ? RemuxContainer.Mp4 : null;
        var plans = ExportBatch.Plan(rows.Select(r => r.ToRequest()).ToList(), folder, container);
        for (int i = 0; i < rows.Count; i++)
            rows[i].Status = plans[i].Refusal is { } why ? $"Skipped: {why}" : "Waiting";

        var cts = new CancellationTokenSource();
        _exportCts = cts;
        ExportButton.IsEnabled = false;
        CancelButton.IsEnabled = true;
        int saved = 0, failed = 0, skipped = plans.Count(p => !p.Ready);
        try
        {
            // Grouped by recorder, in the order the list first names each one: one login and
            // one identity check per recorder, however many of its cameras are listed.
            var work = Enumerable.Range(0, rows.Count).Where(i => plans[i].Ready).ToList();
            var groups = work.GroupBy(i => rows[i].Device).ToList();
            int done = 0;
            Progress.Maximum = Math.Max(1, work.Count);
            Progress.Value = 0;

            foreach (var group in groups)
            {
                var device = group.Key;
                cts.Token.ThrowIfCancellationRequested();
                Say($"Connecting to {device.Name} …");
                foreach (var i in group)
                    rows[i].Status = "Connecting …";

                INvrClient? client;
                string? problem;
                try
                {
                    (client, problem) = await ConnectAsync(device, cts.Token);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    (client, problem) = (null, $"Could not connect: {ex.Message}");
                }

                if (client is null)
                {
                    foreach (var i in group)
                    {
                        rows[i].Status = problem ?? "Could not connect.";
                        failed++;
                        done++;
                    }
                    Progress.Value = done;
                    continue;
                }

                using (client)
                {
                    foreach (var i in group)
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        var row = rows[i];
                        var plan = plans[i].Plan!;
                        Say($"{device.Name} ch{row.Channel}: downloading → {Path.GetFileName(plan.FinalPath)}");
                        try
                        {
                            row.Status = await ExportOneAsync(client, row, plan, cts.Token);
                            if (row.Status.StartsWith("Saved", StringComparison.Ordinal))
                                saved++;
                            else
                                failed++;
                        }
                        catch (OperationCanceledException)
                        {
                            row.Status = "Canceled.";
                            TryDelete(plan.DownloadPath);
                            throw;
                        }
                        catch (Exception ex)
                        {
                            row.Status = $"Failed: {OneLine(ex.Message)}";
                            failed++;
                        }
                        Progress.Value = ++done;
                    }
                }
            }
            Say($"Done: {saved} saved, {failed} failed, {skipped} skipped. Folder: {folder}");
        }
        catch (OperationCanceledException)
        {
            foreach (var row in rows.Where(r => r.Status is "Waiting" or "Connecting …"))
                row.Status = "Not started (canceled).";
            Say($"Canceled: {saved} saved before the cancel. Folder: {folder}");
        }
        finally
        {
            _exportCts = null;
            cts.Dispose();
            CancelButton.IsEnabled = false;
            UpdateSummary();
        }
    }

    /// <summary>
    /// One clip: download, then remux when asked. A failed remux keeps the raw download, which
    /// is the footage and plays in VLC.
    /// </summary>
    private async Task<string> ExportOneAsync(INvrClient client, ExportRow row, DownloadPlan plan,
        CancellationToken ct)
    {
        row.Status = "Downloading …";
        var progress = new Progress<long>(bytes => row.Status = $"Downloading … {bytes / 1048576.0:F1} MB");
        await client.DownloadAsync(row.Channel, row.Start, row.End, plan.DownloadPath, progress, ct);

        if (!File.Exists(plan.DownloadPath))
            return "No footage: the recorder sent nothing for that window.";

        if (plan.Container is not RemuxContainer target)
        {
            var sniffed = ContainerSniffer.SniffFile(plan.FinalPath);
            string note = ContainerSniffer.ExtensionContradicts(plan.FinalPath, sniffed)
                ? $" (holds {ContainerSniffer.DisplayName(sniffed)} data; tick Remux for a file that plays everywhere)"
                : "";
            return $"Saved {Path.GetFileName(plan.FinalPath)}, {Megabytes(plan.FinalPath)}{note}";
        }

        row.Status = "Remuxing …";
        var result = await Remux.RemuxAsync(plan.DownloadPath, plan.FinalPath, target, force: false, ct);
        if (result.RefusedOverwrite)
            return $"Not saved: {Path.GetFileName(plan.FinalPath)} appeared meanwhile. Raw kept as {Path.GetFileName(plan.DownloadPath)}.";
        if (!result.Success)
            return $"Remux failed (is ffmpeg on PATH?). Raw kept as {Path.GetFileName(plan.DownloadPath)}, plays in VLC.";
        TryDelete(plan.DownloadPath);
        return $"Saved {Path.GetFileName(plan.FinalPath)}, {Megabytes(plan.FinalPath)}" +
            (result.AudioDropped ? " (no sound: the camera's audio could not be copied)" : "");
    }

    /// <summary>
    /// A client for a saved recorder whose identity has been checked, or null and the reason.
    /// The same rules as selecting the device in the main window: on-site address first when
    /// the record has one, the serial pin enforced, a wrong on-site answer falls back to the
    /// primary once, and a first sighting pins the serial.
    /// </summary>
    private async Task<(INvrClient? Client, string? Problem)> ConnectAsync(SavedDevice device, CancellationToken ct)
    {
        if (device.IsPanel)
            return (null, $"{device.Name} is a door panel; it has no cameras.");

        bool onAlternate = false;
        if (device.HasAlternates)
            onAlternate = (await EndpointResolver.Shared.ResolveAsync(device, ct)).IsAlternate;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            var client = device.CreateClient();
            IdentityCheck check;
            try
            {
                check = await DeviceIdentityGuard.CheckAsync(client,
                    device.ExpectedSerial.Length > 0 ? device.ExpectedSerial : null, device.Name, ct: ct);
            }
            catch
            {
                client.Dispose();
                throw;
            }

            if (check.Verdict == IdentityVerdict.Mismatch)
            {
                client.Dispose();
                if (onAlternate && attempt == 0)
                {
                    // The guard has demoted the on-site address; the next client goes to the primary.
                    onAlternate = false;
                    continue;
                }
                return (null, $"WRONG DEVICE, skipped: {check.Message}");
            }

            if (device.ExpectedSerial.Length == 0 && check.Seen.IsUsable)
            {
                device.ExpectedSerial = check.Seen.Serial.Trim();
                _saveDevices();
            }
            return (client, null);
        }
        return (null, "Could not reach the right recorder.");
    }

    /// <summary>
    /// An error for a grid cell: recorders answer with whole XML bodies, so the readable
    /// part (an ISAPI statusString when there is one) on one line, capped.
    /// </summary>
    internal static string OneLine(string message)
    {
        var m = System.Text.RegularExpressions.Regex.Match(message, "<statusString>([^<]*)</statusString>");
        string head = message;
        int xml = message.IndexOf('<');
        if (xml > 0)
            head = message[..xml];
        string text = System.Text.RegularExpressions.Regex.Replace(head, @"\s+", " ").Trim().TrimEnd(':', ' ');
        if (m.Success)
            text = text.Length > 0 ? $"{text}: {m.Groups[1].Value.Trim()}" : m.Groups[1].Value.Trim();
        if (text.Length == 0)
            text = System.Text.RegularExpressions.Regex.Replace(message, @"\s+", " ").Trim();
        return text.Length > 160 ? text[..157] + "…" : text;
    }

    private static string Megabytes(string path)
    {
        try
        {
            return $"{new FileInfo(path).Length / 1048576.0:F1} MB";
        }
        catch
        {
            return "?";
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }
}
