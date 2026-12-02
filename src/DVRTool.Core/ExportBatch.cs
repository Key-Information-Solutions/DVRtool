using System.Globalization;

namespace DVRTool.Core;

/// <summary>One clip in an export list: a camera on a recorder, and the window to cut from it.</summary>
/// <param name="DeviceName">The saved recorder's name, as the device list shows it.</param>
/// <param name="Vendor">Decides the raw container's extension when the list is not remuxed.</param>
/// <param name="Channel">1-based display channel.</param>
/// <param name="CameraName">The recorder's name for the camera, if it has one.</param>
/// <param name="Start">NVR-local start, like every other export.</param>
/// <param name="End">NVR-local end.</param>
public sealed record ExportRequest(string DeviceName, Vendor Vendor, int Channel, string? CameraName,
    DateTime Start, DateTime End);

/// <summary>
/// Where one request of a list lands, or why it will not be exported. <see cref="Plan"/> is
/// null exactly when <see cref="Refusal"/> is set.
/// </summary>
public sealed record PlannedExport(ExportRequest Request, DownloadPlan? Plan, string? Refusal)
{
    public bool Ready => Plan is not null;
}

/// <summary>
/// Plans an export list, several cameras exported with one click into one folder, whether
/// they share a clip window (two cameras covering the same incident) or not (an incident seen
/// from two recorders at different times).
/// </summary>
/// <remarks>
/// <para>
/// File names are the single-export names (<see cref="ExportNaming.BaseName"/>, camera name in
/// front of the channel/time stamp), so a clip exported from the list reads the same as one
/// exported by hand. When the list spans more than one recorder, the recorder's name goes in
/// front as well. Two sites can each have a "Front Door ch1", and a folder of clips sent to
/// a customer must say which building each came from.
/// </para>
/// <para>
/// Never overwrites. A name already on disk is refused rather than replaced, the same rule as
/// the single export, and the rest of the list goes ahead. Two rows that would produce the
/// same name (the same camera and window added twice) get " (2)", " (3)" … rather than racing
/// each other for one file.
/// </para>
/// </remarks>
public static class ExportBatch
{
    /// <summary>The longest clip a list will cut. Matches the playback day the timeline shows.</summary>
    public static readonly TimeSpan MaxClip = TimeSpan.FromHours(24);

    /// <summary>
    /// The channel/time stamp of a clip's file name. The end is written as a time only, as the
    /// single export does, unless the clip crosses midnight, where a bare time would read as earlier
    /// than the start.
    /// </summary>
    public static string Stamp(int channel, DateTime start, DateTime end) =>
        string.Create(CultureInfo.InvariantCulture,
            $"ch{channel}_{start:yyyyMMdd_HHmmss}-{(end.Date == start.Date ? end.ToString("HHmmss", CultureInfo.InvariantCulture) : end.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture))}");

    /// <summary>
    /// Plans every request into <paramref name="folder"/>. <paramref name="container"/> null
    /// means raw exports named for the vendor's own container.
    /// </summary>
    /// <param name="exists">Whether a path is already taken, so tests need no disk.</param>
    public static IReadOnlyList<PlannedExport> Plan(IReadOnlyList<ExportRequest> requests, string folder,
        RemuxContainer? container, Func<string, bool>? exists = null)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        exists ??= File.Exists;

        bool manyDevices = requests
            .Select(r => r.DeviceName.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Skip(1)
            .Any();

        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var plans = new List<PlannedExport>(requests.Count);
        foreach (var r in requests)
        {
            if (Invalid(r) is { } why)
            {
                plans.Add(new PlannedExport(r, null, why));
                continue;
            }

            string baseName = ExportNaming.BaseName(r.CameraName, Stamp(r.Channel, r.Start, r.End));
            if (manyDevices && ExportNaming.CameraPrefix(r.DeviceName) is { Length: > 0 } site)
                baseName = $"{site} - {baseName}";

            string extension = container switch
            {
                RemuxContainer.Mp4 => ".mp4",
                RemuxContainer.Matroska => ".mkv",
                _ => ContainerSniffer.ExtensionFor(ExportNaming.RawContainerFor(r.Vendor)) ?? ".bin",
            };

            string name = baseName;
            for (int n = 2; taken.Contains(name + extension); n++)
                name = $"{baseName} ({n})";
            taken.Add(name + extension);

            string finalPath = Path.Combine(folder, name + extension);
            var plan = DownloadPaths.Plan(finalPath, Path.Combine(folder, name), container);
            if (exists(plan.FinalPath))
            {
                plans.Add(new PlannedExport(r, null,
                    $"{Path.GetFileName(plan.FinalPath)} already exists in that folder; not replaced."));
                continue;
            }
            plans.Add(new PlannedExport(r, plan, null));
        }
        return plans;
    }

    /// <summary>Why a request cannot be exported as it stands, worded for the operator; null when it can.</summary>
    public static string? Invalid(ExportRequest r)
    {
        if (r.Channel < 1)
            return "No channel.";
        if (r.End <= r.Start)
            return "The end of the clip must be after its start.";
        if (r.End - r.Start > MaxClip)
            return "Clips longer than 24 hours are not exported from a list. Split it.";
        return null;
    }

    /// <summary>
    /// A channel list as typed on the command line: <c>2,5,9</c>, <c>1-4</c>, or a mix
    /// (<c>1-3,7</c>). In the order given, duplicates dropped. Null when it is not one.
    /// </summary>
    public static IReadOnlyList<int>? ParseChannels(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var list = new List<int>();
        foreach (var raw in text.Split(','))
        {
            var part = raw.Trim();
            var dash = part.IndexOf('-');
            if (dash < 0)
            {
                if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int one) || one < 1)
                    return null;
                if (!list.Contains(one))
                    list.Add(one);
                continue;
            }
            if (!int.TryParse(part[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out int from) ||
                !int.TryParse(part[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int to) ||
                from < 1 || to < from || to - from > 255)
                return null;
            for (int c = from; c <= to; c++)
                if (!list.Contains(c))
                    list.Add(c);
        }
        return list.Count == 0 ? null : list;
    }

    /// <summary>The text a list row shows for a clip end: <c>yyyy-MM-dd HH:mm:ss</c>.</summary>
    public static string FormatTime(DateTime t) =>
        t.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads a time typed into a list row: a full <c>yyyy-MM-dd HH:mm[:ss]</c>, or a bare
    /// <c>HH:mm[:ss]</c> that keeps the row's existing day (<paramref name="day"/>). Null when
    /// it is neither.
    /// </summary>
    public static DateTime? ParseTime(string? text, DateTime day)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        text = text.Trim();
        if (DateTime.TryParseExact(text, ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd H:mm:ss", "yyyy-MM-dd H:mm"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var full))
            return full;
        return ClipRange.ParseTime(day, text);
    }
}
