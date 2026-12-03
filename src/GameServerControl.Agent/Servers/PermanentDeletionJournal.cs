using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameServerControl.Shared;

namespace GameServerControl.Agent.Servers;

/// <summary>Non-secret identity receipt, not permission to delete a directory on startup.</summary>
public sealed record PermanentDeletionIntent(
    string ServerId, string Name, string Root, string Executable,
    GameType GameType, string? ProfileKey, bool BackupCreated)
{
    public static PermanentDeletionIntent Create(ServerDef def, string root, bool backupCreated) =>
        new(def.Id, def.Name, Canonical(root), Canonical(def.GuestExePath),
            def.GameType, def.GameProfileKey, backupCreated);

    public bool Matches(ServerDef def, string root)
    {
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return def.HostingMode == HostingMode.BareMetal &&
                string.Equals(ServerId, def.Id, StringComparison.Ordinal) &&
                string.Equals(Name, def.Name, StringComparison.Ordinal) &&
                string.Equals(Root, Canonical(root), comparison) &&
                string.Equals(Root, Canonical(def.GuestWorkingDir), comparison) &&
                string.Equals(Executable, Canonical(def.GuestExePath), comparison) &&
                GameType == def.GameType && string.Equals(ProfileKey, def.GameProfileKey, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static string Canonical(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}

internal sealed class PermanentDeletionJournal(string directory)
{
    private string ReceiptPath(string id) =>
        Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToLowerInvariant()))) + ".json");

    public PermanentDeletionIntent? Read(string id)
    {
        try
        {
            var path = ReceiptPath(id);
            var contents = File.ReadAllText(path);
            var intent = JsonSerializer.Deserialize<PermanentDeletionIntent>(contents)
                ?? throw new InvalidDataException("Invalid permanent deletion receipt.");
            if (!string.Equals(intent.ServerId, id, StringComparison.Ordinal))
                throw new InvalidDataException("Permanent deletion receipt does not match server ID.");
            return intent;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public void Write(PermanentDeletionIntent intent) =>
        SecretFilePermissions.WriteAllTextAtomic(ReceiptPath(intent.ServerId), JsonSerializer.Serialize(intent));

    public void Clear(string id)
    {
        try { File.Delete(ReceiptPath(id)); }
        catch (DirectoryNotFoundException) { }
    }

    // Directory.Exists returns false for access errors and unavailable volumes.
    // Require a readable existing parent; accept only explicit not-found errors
    // for the original directory. Existing files or reparse points are NOT absent.
    public static bool ConfirmedMissing(string root)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));
        if (parent is null) return false;
        try
        {
            var parentAttributes = File.GetAttributes(parent);
            if ((parentAttributes & FileAttributes.Directory) == 0 ||
                (parentAttributes & FileAttributes.ReparsePoint) != 0) return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }

        try { _ = File.GetAttributes(root); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }
}
