using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using GameServerControl.Shared;

namespace GameServerControl.Relay;

// Access under RelayStateStore.MutationGate. Leases deliberately do not survive restart.
public sealed class RelaySecurityState
{
    private readonly string _path;
    private readonly Dictionary<string, long> _renewed = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public RelaySecuritySettings Settings { get; set; }
    public bool Configured { get; set; }

    public RelaySecurityState(IConfiguration config, IHostEnvironment env)
    {
        var path = config["Relay:StatePath"] ?? "/var/lib/gameservercontrol-relay/routes.json";
        _path = Path.GetFullPath(path, env.ContentRootPath) + ".security.json";
        Configured = File.Exists(_path);
        Settings = Configured
            ? JsonSerializer.Deserialize<RelaySecuritySettings>(File.ReadAllText(_path), JsonOptions)
                ?? throw new InvalidOperationException("Invalid Relay security settings.")
            : new();
        Validate(Settings);
    }

    public static void Validate(RelaySecuritySettings settings)
    {
        if (settings.LeaseSeconds != 0 && (settings.LeaseSeconds is < 90 or > 3600))
            throw new ArgumentException("Lease must be disabled (0) or between 90 and 3600 seconds.");
        if (settings.PublicIpv4 is not null &&
            (!IPAddress.TryParse(settings.PublicIpv4, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
             address.ToString() != settings.PublicIpv4 || address.Equals(IPAddress.Any)))
            throw new ArgumentException("Public IPv4 must be a canonical IPv4 address.");
        if (settings.LeaseSeconds != 0 && !settings.StrictForwarding)
            throw new ArgumentException("Agent leases require strict forwarding.");
        if (settings.StrictForwarding && string.IsNullOrEmpty(settings.PublicIpv4))
            throw new ArgumentException("Strict forwarding requires the VPS destination IPv4.");
    }

    public long? Renew(string id)
    {
        long? before = _renewed.TryGetValue(id, out var value) ? value : null;
        _renewed[id] = Stopwatch.GetTimestamp();
        return before;
    }
    public void Restore(string id, long? before)
    {
        if (before is { } time) _renewed[id] = time;
        else _renewed.Remove(id);
    }
    public void Forget(string id) => _renewed.Remove(id);
    public RelayRouteDefinition[] Active(IEnumerable<RelayRouteDefinition> routes)
        => routes.Where(r => Settings.LeaseSeconds == 0 ||
            (_renewed.TryGetValue(r.ServerId, out var time) &&
             Stopwatch.GetElapsedTime(time).TotalSeconds < Settings.LeaseSeconds)).ToArray();

    public void Persist()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Settings, JsonOptions));
        File.Move(tmp, _path, overwrite: true);
        Configured = true;
    }
}
