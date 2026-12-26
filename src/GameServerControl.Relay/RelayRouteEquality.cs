using GameServerControl.Shared;

namespace GameServerControl.Relay;

internal static class RelayRouteEquality
{
    // Array properties of records use reference equality by default. Compare
    // values, including ordering, without serializing entire route documents.
    public static bool Same(RelayRouteDefinition a, RelayRouteDefinition b) =>
        string.Equals(a.ServerId, b.ServerId, StringComparison.Ordinal) &&
        string.Equals(a.TargetAddress, b.TargetAddress, StringComparison.Ordinal) &&
        a.Ports is not null && b.Ports is not null &&
        a.Ports.AsSpan().SequenceEqual(b.Ports);

    public static bool Same(RelayRouteDefinition[] a, RelayRouteDefinition[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (!Same(a[i], b[i])) return false;
        return true;
    }
}
