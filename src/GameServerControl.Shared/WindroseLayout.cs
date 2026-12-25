namespace GameServerControl.Shared;

/// <summary>Vendor paths shared by the Agent and the unprivileged Windows Runner.</summary>
public static class WindroseLayout
{
    public const string AppId = "4129620";
    public const string PersistentSection = "ServerDescription_Persistent";
    public static bool Supports(ServerDef def) => def.GameType == GameType.Windrose || def.SteamAppId == AppId;
    public static bool IsWorldId(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigit);
    public static string ServerDescription(string root)
    {
        var standard = Path.Combine(root, "R5", "ServerDescription.json");
        var legacy = Path.Combine(root, "ServerDescription.json");
        return File.Exists(standard) || !File.Exists(legacy) ? standard : legacy;
    }
    public static string Saved(string root) => Path.Combine(root, "R5", "Saved");
    public static string Profiles(string root) => Path.Combine(Saved(root), "SaveProfiles", "Default");

    // Reject links/reparse points rather than following game-controlled paths with Agent privileges.
    public static bool IsSafeExisting(string root, string path)
    {
        try
        {
            if (!PathContainment.IsWithinRoot(root, path)) return false;
            var full = Path.GetFullPath(path);
            var basePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            for (string? item = full; item is not null; item = Path.GetDirectoryName(item))
            {
                if (File.GetAttributes(item).HasFlag(FileAttributes.ReparsePoint)) return false;
                if (string.Equals(item, basePath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    public static bool IsWorldDescription(string root, string path)
    {
        if (!IsSafeExisting(root, path) || !File.Exists(path)) return false;
        var parts = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Length == 9 && parts[0] == "R5" && parts[1] == "Saved" &&
            parts[2] == "SaveProfiles" && parts[3] == "Default" &&
            (parts[4] is "RocksDB_v2" or "RocksDB") && Version.TryParse(parts[5], out _) &&
            parts[6] == "Worlds" && IsWorldId(parts[7]) && parts[8] == "WorldDescription.json";
    }
}
