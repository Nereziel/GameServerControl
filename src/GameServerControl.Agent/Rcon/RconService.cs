using GameServerControl.Agent.Hyperv;
using GameServerControl.Shared;

namespace GameServerControl.Agent.Rcon;

public sealed class RconService
{
    private readonly IEnumerable<IGameRcon> _handlers;
    private readonly HypervService _hv;
    private readonly ILogger<RconService> _logger;

    public RconService(IEnumerable<IGameRcon> handlers, HypervService hv, ILogger<RconService> logger)
    {
        _handlers = handlers;
        _hv = hv;
        _logger = logger;
    }

    public IGameRcon? GetHandler(ServerDef def) => _handlers.FirstOrDefault(h => h.Supports(def));

    public RconStandardCommand[] GetCapabilities(ServerDef def)
    {
        var handler = GetHandler(def);
        return handler is null
            ? Array.Empty<RconStandardCommand>()
            : handler.SupportedCommands.Where(x => x != RconStandardCommand.Raw).Distinct().ToArray();
    }

    public async Task<(string host, int port, string password)> ResolveAsync(ServerDef def, CancellationToken ct)
    {
        if (ZomboidLayout.Supports(def))
        {
            var ini = GameServerControl.Agent.Config.ZomboidConfig.ReadIni(def);
            if (!int.TryParse(ini.GetValueOrDefault("RCONPort"), out var localPort) || localPort is < 1 or > 65535 ||
                string.IsNullOrEmpty(ini.GetValueOrDefault("RCONPassword")))
                throw new InvalidOperationException("Set RCONPort and RCONPassword in Project Zomboid game settings, then restart.");
            return ("127.0.0.1", localPort, ini["RCONPassword"]);
        }
        if (def.RconPort is null || def.RconPort.Value <= 0)
            throw new InvalidOperationException("RCON port is not set for this server.");
        if (string.IsNullOrEmpty(def.RconPassword))
            throw new InvalidOperationException("RCON password is not set for this server.");

        var host = def.RconHost ?? "auto";
        if (string.Equals(host, "auto", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(host))
        {
            if (def.HostingMode == HostingMode.BareMetal)
            {
                host = "127.0.0.1";
            }
            else
            {
                var ip = await _hv.GetVmIpAsync(def.VmName, ct);
                if (string.IsNullOrEmpty(ip))
                    throw new InvalidOperationException("Could not auto-discover VM IP (no IPv4 reported by Hyper-V Integration Services). Set RconHost explicitly.");
                host = ip;
            }
        }
        return (host, def.RconPort.Value, def.RconPassword);
    }

    public async Task<RconResponse> RunAsync(ServerDef def, RconStandardCommand cmd, string? payload, CancellationToken ct)
    {
        var handler = GetHandler(def);
        if (handler is null)
            return new RconResponse(false, "", $"No RCON handler for game (SteamAppId={def.SteamAppId}).");

        if (cmd != RconStandardCommand.Raw && !handler.SupportedCommands.Contains(cmd))
            return new RconResponse(false, "", $"RCON command {cmd} is not supported by this game handler.");

        try
        {
            var (host, port, pw) = await ResolveAsync(def, ct);
            return await handler.ExecuteAsync(host, port, pw, cmd, payload, ct);
        }
        catch (Exception ex)
        {
            return new RconResponse(false, "", ex.Message);
        }
    }

    public async Task<RconPlayer[]> ListPlayersAsync(ServerDef def, CancellationToken ct)
    {
        var handler = GetHandler(def);
        if (handler is null || !handler.SupportedCommands.Contains(RconStandardCommand.ListPlayers))
            return Array.Empty<RconPlayer>();
        try
        {
            var (host, port, pw) = await ResolveAsync(def, ct);
            return await handler.ListPlayersAsync(host, port, pw, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "RCON ListPlayers failed for {Id}", def.Id);
            return Array.Empty<RconPlayer>();
        }
    }
}
