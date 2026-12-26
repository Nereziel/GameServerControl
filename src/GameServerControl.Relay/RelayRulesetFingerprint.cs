using System.Security.Cryptography;
using System.Text;

namespace GameServerControl.Relay;

internal static class RelayRulesetFingerprint
{
    public static string? Compute(string output)
    {
        var stable = new StringBuilder(output.Length);
        bool nat = false, filter = false, inTable = false;
        foreach (var range in output.AsSpan().Split('\n'))
        {
            var line = output.AsSpan()[range].Trim();
            if (line.IsEmpty || line[0] == '#') continue;
            if (line[0] == '*')
            {
                if (inTable) return null;
                inTable = true;
                nat |= line.SequenceEqual("*nat");
                filter |= line.SequenceEqual("*filter");
            }
            else if (line.SequenceEqual("COMMIT"))
            {
                if (!inTable) return null;
                inTable = false;
            }
            else if (!inTable) return null;

            // iptables-save omits per-rule counters without -c, but built-in
            // chain declarations still contain changing [packets:bytes].
            // Ignore only a syntactically valid counter suffix on a chain
            // declaration; policies, order, comments in rules and all actual
            // rule arguments remain part of the fingerprint.
            if (line[0] == ':' && line[^1] == ']')
            {
                var start = line.LastIndexOf(" [", StringComparison.Ordinal);
                if (start >= 0)
                {
                    var counters = line[(start + 2)..^1];
                    var colon = counters.IndexOf(':');
                    if (colon > 0 && IsDigits(counters[..colon]) && IsDigits(counters[(colon + 1)..]))
                        line = line[..start];
                }
            }
            stable.Append(line).Append('\n');
        }
        if (inTable || !nat || !filter) return null;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stable.ToString())));
    }

    private static bool IsDigits(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty) return false;
        foreach (var c in value) if (c is < '0' or > '9') return false;
        return true;
    }
}
