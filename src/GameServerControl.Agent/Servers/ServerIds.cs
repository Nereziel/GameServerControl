using System.Text.RegularExpressions;
using GameServerControl.Shared;

namespace GameServerControl.Agent.Servers;

/// <summary>Server IDs are canonical lowercase ASCII identifiers, never path aliases.
/// Existing records must obey the same identity contract as API-created records.</summary>
public static class ServerIds
{
    private static readonly Regex Pattern = new(@"\A[a-z0-9][a-z0-9-]{0,63}\z", RegexOptions.Compiled);

    public static bool IsValid(string? id) => id is not null && Pattern.IsMatch(id);

    public static bool Equals(string? left, string? right) => string.Equals(left, right, StringComparison.Ordinal);

    public static void ValidateRegistry(IEnumerable<ServerDef> definitions)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var def in definitions)
        {
            if (def is null || !IsValid(def.Id))
                throw new InvalidDataException("Server definitions contain a non-canonical ID. IDs must be lowercase ASCII letters, digits and hyphens.");
            if (!ids.Add(def.Id))
                throw new InvalidDataException("Server definitions contain a duplicate ID.");
        }
    }
}
