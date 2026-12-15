namespace DVRTool.Core;

/// <summary>
/// Where DVRTool keeps this user's files: <c>%APPDATA%\DVRTool</c> (saved devices, pins, the
/// site-server pairing) and <c>%LOCALAPPDATA%\DVRTool</c> (name map, site data, caches).
/// </summary>
/// <remarks>
/// <c>DVRTOOL_PROFILE_DIR</c> moves both under one folder (<c>roaming\</c> and <c>local\</c>).
/// It exists for demonstrations, screenshots and testing against a throwaway profile — so that
/// trying something out never opens the real device list, whose selection alone starts
/// connecting to customer recorders. It is deliberately not honoured by the updater (its
/// download folder's privacy is a security property) or by the downloaded Hikvision SDK.
/// </remarks>
public static class AppProfile
{
    public const string OverrideVariable = "DVRTOOL_PROFILE_DIR";

    /// <summary><c>%APPDATA%\DVRTool</c>, or <c>&lt;override&gt;\roaming</c>.</summary>
    public static string Roaming => Resolve(Environment.SpecialFolder.ApplicationData, "roaming");

    /// <summary><c>%LOCALAPPDATA%\DVRTool</c>, or <c>&lt;override&gt;\local</c>.</summary>
    public static string Local => Resolve(Environment.SpecialFolder.LocalApplicationData, "local");

    /// <summary>The override folder when one is in force, for the title bar to say so.</summary>
    public static string? OverrideDirectory =>
        Environment.GetEnvironmentVariable(OverrideVariable) is { } dir && !string.IsNullOrWhiteSpace(dir)
            ? Path.GetFullPath(dir.Trim())
            : null;

    private static string Resolve(Environment.SpecialFolder folder, string leaf) =>
        OverrideDirectory is { } dir
            ? Path.Combine(dir, leaf)
            : Path.Combine(Environment.GetFolderPath(folder), "DVRTool");
}
