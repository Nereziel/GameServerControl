using GameServerControl.Shared;

namespace GameServerControl.Agent.Rcon;

public sealed class ZomboidRcon(SourceRconClient client) : IGameRcon
{
    private static readonly RconStandardCommand[] Commands = [RconStandardCommand.ListPlayers,RconStandardCommand.Save,
        RconStandardCommand.BroadcastMessage,RconStandardCommand.KickPlayer,RconStandardCommand.BanPlayer,RconStandardCommand.Shutdown];
    public IReadOnlyCollection<RconStandardCommand> SupportedCommands => Commands;
    public bool Supports(ServerDef def) => ZomboidLayout.Supports(def);
    public static string Quote(string? value)
    {
        if(string.IsNullOrWhiteSpace(value)||value.Length>1024||value.Any(c=>char.IsControl(c)||c=='"'||c=='\\'))
            throw new ArgumentException("Invalid RCON argument.");
        return "\"" + value + "\"";
    }
    public static string Command(RconStandardCommand cmd,string? payload) => cmd switch
    {
        RconStandardCommand.ListPlayers => "players",
        RconStandardCommand.Save => "save",
        RconStandardCommand.BroadcastMessage => "servermsg "+Quote(payload),
        RconStandardCommand.KickPlayer => "kickuser "+Quote(payload),
        RconStandardCommand.BanPlayer => "banuser "+Quote(payload),
        RconStandardCommand.Shutdown => "quit",
        RconStandardCommand.Raw when !string.IsNullOrWhiteSpace(payload) && payload.Length<=4096 && !payload.Any(char.IsControl) => payload,
        _ => throw new ArgumentException("Unsupported or invalid RCON command.")
    };
    public static RconPlayer[] ParsePlayers(string raw) => raw.Replace("\r","").Split('\n',StringSplitOptions.RemoveEmptyEntries)
        .Select(x=>x.Trim()).Where(x=>x.StartsWith("-",StringComparison.Ordinal)).Select(x=>x[1..].Trim())
        .Where(x=>x.Length>0).Select(x=>new RconPlayer("",x,x,null)).ToArray();
    public async Task<RconPlayer[]> ListPlayersAsync(string host,int port,string password,CancellationToken ct)
        => ParsePlayers(await client.ExecuteAsync(host,port,password,"players",ct:ct,singleResponse:true));
    public async Task<RconResponse> ExecuteAsync(string host,int port,string password,RconStandardCommand cmd,string? payload,CancellationToken ct)
    {
        try { return new(true,await client.ExecuteAsync(host,port,password,Command(cmd,payload),ct:ct,singleResponse:true),null); }
        catch(Exception ex) { return new(false,"",ex.Message); }
    }
}
