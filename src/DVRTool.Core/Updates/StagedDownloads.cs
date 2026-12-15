namespace DVRTool.Core.Updates;

/// <summary>
/// Which files in the updater's download folder have had their day. Every automatic update
/// leaves a verified installer (well over 100 MB) and msiexec's verbose log (a few MB) in the
/// SYSTEM account's profile, where nobody looks — without this a machine that follows every
/// release keeps every installer it ever ran.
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
