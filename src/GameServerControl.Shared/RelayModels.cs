namespace GameServerControl.Shared;

/// <summary>
/// Optional public-port override for a server exposed through a GameServerControl Relay.
/// Target ports are always derived from the server's effective NetworkPorts so game config,
/// collision detection, local firewall metadata and relay routing cannot silently drift apart.
/// </summary>
public record RelayPublicPort(
    string Name,
    NetworkProtocol Protocol,
    int Port,
    int? EndPort = null);

/// <summary>
/// Per-server public relay settings. Agent-level fields remain optional for backwards
/// compatibility with older clients; new clients should use PublicRelayGlobalSettings instead.
/// RelayApiToken is write-only: status responses never expose the stored token.
/// </summary>
public record PublicRelayServerSettings(
    bool Enabled,
    RelayPublicPort[]? PublicPorts = null,
    string? RelayUrl = null,
    string? RelayApiToken = null,
    string? TargetAddress = null,
    string? PublicAddress = null);

/// <summary>
/// Agent-wide Relay connection settings. A null RelayApiToken means "keep the current token";
/// an empty RelayApiToken explicitly clears it. Blank TargetAddress/PublicAddress clear those
/// optional overrides. The token is never returned in PublicRelayGlobalStatus.
/// </summary>
public record PublicRelayGlobalSettings(
    string? RelayUrl = null,
    string? RelayApiToken = null,
    string? TargetAddress = null,
    string? PublicAddress = null);

public record PublicRelayGlobalStatus(
    bool Configured,
    bool Reachable,
    string? RelayUrl,
    bool ApiTokenConfigured,
    string? ConfiguredTargetAddress,
    string? TargetAddress,
    string? PublicAddress,
    string? Error = null);

public record RelayRoutePort(
    string Name,
    NetworkProtocol Protocol,
    int PublicPort,
    int? PublicEndPort,
    int TargetPort,
    int? TargetEndPort);

public record RelayRouteDefinition(
    string ServerId,
    string TargetAddress,
    RelayRoutePort[] Ports);

public record PublicRelayServerStatus(
    bool Configured,
    bool Enabled,
    bool Reachable,
    string? PublicAddress,
    string? TargetAddress,
    RelayRoutePort[] Ports,
    string? Error = null,
    string? RelayUrl = null,
    bool ApiTokenConfigured = false,
    string? ConfiguredTargetAddress = null);

/// <summary>VPS-wide settings. LeaseSeconds=0 preserves legacy Agents.
/// PublicIpv4 is the destination address as received by the VPS (not a DNS name).
/// </summary>
public record RelaySecuritySettings(
    [property: System.Text.Json.Serialization.JsonRequired] bool StrictForwarding = false,
    string? PublicIpv4 = null,
    [property: System.Text.Json.Serialization.JsonRequired] int LeaseSeconds = 0);
