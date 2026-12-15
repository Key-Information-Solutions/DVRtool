namespace DVRTool.Core.Updates;

/// <summary>
/// Which files in the updater's download folder have had their day. Every update leaves a
/// verified installer (well over 100 MB) behind — in the SYSTEM account's profile for an
/// automatic one, together with msiexec's verbose log, and in the person's own for one they
/// clicked — where nobody looks. Without this a machine that follows every release keeps
/// every installer it ever ran (eight of them, 1.2 GB, on the first machine checked).
/// </summary>
public static class StagedDownloads
{
    /// <summary>How many installed versions' msiexec logs are kept for diagnosis.</summary>
    public const int LogsKept = 3;

    /// <summary>
    /// The names, out of <paramref name="fileNames"/>, that can go: every
    /// <c>DVRTool-x.y.z.msi</c> no newer than what is installed (it landed, or a newer build
    /// overtook it), and all but the newest <see cref="LogsKept"/> <c>msi-x.y.z.log</c> of
    /// such versions. A file for a version <b>newer</b> than the installed one is the staged
    /// update or its log and is never named, and neither is anything this does not recognise.
    /// Pure.
    /// </summary>
    public static IReadOnlyList<string> Spent(IEnumerable<string> fileNames, Version installed)
    {
        var spent = new List<string>();
        var logs = new List<(Version Version, string Name)>();
        foreach (string name in fileNames)
        {
            if (VersionIn(name, "DVRTool-", ".msi") is { } msi)
            {
                if (msi <= installed)
                    spent.Add(name);
            }
            else if (VersionIn(name, "msi-", ".log") is { } log && log <= installed)
            {
                logs.Add((log, name));
            }
        }
        spent.AddRange(logs.OrderByDescending(l => l.Version).Skip(LogsKept).Select(l => l.Name));
        return spent;
    }

    /// <summary>
    /// Deletes what <see cref="Spent"/> names in <paramref name="directory"/> and returns how
    /// many files went. Best effort: a file still open somewhere waits for the next sweep,
    /// and nothing here ever throws.
    /// </summary>
    public static int Sweep(string directory, Version installed)
    {
        int removed = 0;
        try
        {
            if (!Directory.Exists(directory))
                return 0;
            var names = Directory.EnumerateFiles(directory).Select(f => Path.GetFileName(f)!).ToList();
            foreach (string name in Spent(names, installed))
            {
                try
                {
                    File.Delete(Path.Combine(directory, name));
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Still open somewhere; the next sweep takes it.
                }
            }
        }
        catch (Exception)
        {
            // Tidying must never be the reason an update check fails.
        }
        return removed;
    }

    private static Version? VersionIn(string name, string prefix, string suffix)
    {
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
            name.Length <= prefix.Length + suffix.Length)
            return null;
        string middle = name[prefix.Length..^suffix.Length];
        return ProductVersion.TryParse(middle, out var version) ? version : null;
    }
}
