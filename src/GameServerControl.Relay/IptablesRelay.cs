using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using GameServerControl.Shared;

namespace GameServerControl.Relay;

public sealed class IptablesRelay
{
    private const string DnatChain = "GSC_RELAY_DNAT";
    private const string SnatChain = "GSC_RELAY_SNAT";
    private const string ForwardChain = "GSC_RELAY_FWD";

    private readonly string _iptables;
    private readonly string _iptablesSave;
    private readonly string? _iptablesRestore;
    private readonly RelaySecurityState? _security;
    private string? _verifiedRulesetFingerprint;
    private RelayRouteDefinition[]? _verifiedRoutes;
    private bool _backendChecked;
    private bool _backendMatches;
    private readonly string _publicInterface;
    private readonly string _tailscaleInterface;
    private readonly bool _allowNonTailscaleTargets;
    private readonly ILogger<IptablesRelay> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private sealed record Rule(string? Table, string Chain, string[] Args);

    public IptablesRelay(IConfiguration configuration, ILogger<IptablesRelay> logger, RelaySecurityState? security = null)
    {
        _iptables = configuration["Relay:IptablesPath"] ?? "iptables";
        _iptablesSave = configuration["Relay:IptablesSavePath"] ??
            (Path.IsPathRooted(_iptables)
                ? Path.Combine(Path.GetDirectoryName(_iptables)!, "iptables-save")
                : "iptables-save");
        _publicInterface = configuration["Relay:PublicInterface"] ?? "";
        _tailscaleInterface = configuration["Relay:TailscaleInterface"] ?? "tailscale0";
        _allowNonTailscaleTargets = bool.TryParse(configuration["Relay:AllowNonTailscaleTargets"], out var allow) && allow;
        _logger = logger;
        _security = security;
        _iptablesRestore = configuration["Relay:IptablesRestorePath"];
    }

    public string PublicInterface => _publicInterface;
    public string TailscaleInterface => _tailscaleInterface;

    private static RelayRouteDefinition[] OrderedRoutes(IEnumerable<RelayRouteDefinition> definitions) =>
        definitions.OrderBy(r => r.ServerId, StringComparer.OrdinalIgnoreCase).ToArray();

    public async Task RebuildAsync(IEnumerable<RelayRouteDefinition> definitions, CancellationToken ct = default)
    {
        var routes = OrderedRoutes(definitions);
        Validate(routes);
        await _gate.WaitAsync(ct);
        try
        {
            var anchor = await ApplyRulesAsync(routes, ct);
            _logger.LogInformation("Applied {Count} public relay route sets using {PublicInterface} -> {TailscaleInterface} (forward anchor {Anchor})",
                routes.Length, _publicInterface, _tailscaleInterface, anchor);
        }
        finally { _gate.Release(); }
    }

    public async Task EnsureAsync(IEnumerable<RelayRouteDefinition> definitions, CancellationToken ct = default)
    {
        var routes = OrderedRoutes(definitions);
        await _gate.WaitAsync(ct);
        try
        {
            // The snapshot is valid only for the exact desired route set.
            // If persistence failed after applying changes, the next check
            // must restore the persisted routes instead of accepting the new
            // firewall as healthy.
            if (_verifiedRulesetFingerprint is not null && _verifiedRoutes is not null &&
                RelayRouteEquality.Same(_verifiedRoutes, routes))
            {
                var current = await CaptureRulesetFingerprintAsync(ct);
                if (current is not null && current == _verifiedRulesetFingerprint) return;
            }

            Validate(routes);
            await ApplyRulesAsync(routes, ct);
        }
        finally { _gate.Release(); }
    }

    private async Task<string> ApplyRulesAsync(RelayRouteDefinition[] routes, CancellationToken ct)
    {
        _verifiedRulesetFingerprint = null;
        _verifiedRoutes = null;
        var anchor = "FORWARD";
        if (_security?.Configured == true)
        {
            await SecurityToolAsync("apply", routes, ct);
        }
        else
        {
        anchor = await EnsureInfrastructureAsync(ct);
        // Rebuild our own chains on drift to remove obsolete DNAT rules
        // left by an interrupted mutation.
        await RunAsync(new[] { "-t", "nat", "-F", DnatChain }, true, ct);
        await RunAsync(new[] { "-t", "nat", "-F", SnatChain }, true, ct);
        await RunAsync(new[] { "-F", ForwardChain }, true, ct);
        foreach (var rule in BuildRules(routes))
            await AppendRuleAsync(rule, ct);
        }

        // Establish the baseline after a successful explicit rebuild, rather
        // than rebuilding again at the next 30-second tick.
        var fingerprint = await CaptureRulesetFingerprintAsync(ct);
        if (fingerprint is not null)
        {
            // Do not share mutable Ports arrays with callers.
            _verifiedRoutes = routes.Select(r => r with { Ports = r.Ports.ToArray() }).ToArray();
            _verifiedRulesetFingerprint = fingerprint;
        }
        return anchor;
    }

    private async Task<string?> CaptureRulesetFingerprintAsync(CancellationToken ct)
    {
        try
        {
            if (!_backendChecked)
            {
                // iptables-legacy and iptables-nft use separate kernel rulesets.
                // Never trust a snapshot from a different backend.
                _backendChecked = true;
                var iptablesVersion = await RunToolAsync(_iptables, ["--version"], false, ct);
                var saveVersion = await RunToolAsync(_iptablesSave, ["--version"], false, ct);
                _backendMatches = iptablesVersion.ExitCode == 0 && saveVersion.ExitCode == 0 &&
                    (iptablesVersion.Output.Contains("(nf_tables)", StringComparison.Ordinal) &&
                     saveVersion.Output.Contains("(nf_tables)", StringComparison.Ordinal) ||
                     iptablesVersion.Output.Contains("(legacy)", StringComparison.Ordinal) &&
                     saveVersion.Output.Contains("(legacy)", StringComparison.Ordinal));
            }
            if (!_backendMatches) return null;

            var result = await RunToolAsync(_iptablesSave, Array.Empty<string>(), false, ct);
            if (result.ExitCode != 0) return null;
            var fingerprint = RelayRulesetFingerprint.Compute(result.Output);
            if (fingerprint is not null && _security?.Settings.StrictForwarding == true)
            {
                var guard = await RunToolAsync("nft", ["list", "table", "inet", "gsc_relay_guard"], false, ct);
                if (guard.ExitCode != 0) return null;
                fingerprint += guard.Output;
            }
            return fingerprint;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException
                                   or InvalidOperationException)
        {
            // iptables-save can be missing on custom installations. Preserve the
            // old reconciliation behavior, not a false cached success.
            return null;
        }
    }


    public async Task<JsonElement> SecurityDiagnosticsAsync(RelayRouteDefinition[] routes, CancellationToken ct)
    {
        try
        {
            var json = await SecurityToolAsync("diagnostics", routes, ct);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return JsonSerializer.SerializeToElement(new { backend = "unknown", guardPresent = false, warnings = new[] { ex.Message } });
        }
    }

    private async Task<string> SecurityToolAsync(string action, RelayRouteDefinition[] routes, CancellationToken ct)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        var data = JsonSerializer.Serialize(new
        {
            iptables = _iptables, iptablesSave = _iptablesSave, iptablesRestore = _iptablesRestore,
            publicInterface = _publicInterface, tailscaleInterface = _tailscaleInterface,
            settings = _security?.Settings ?? new RelaySecuritySettings(), routes
        }, options);
        var helper = Path.Combine(AppContext.BaseDirectory, "firewall-security.py");
        var result = await RunToolAsync("python3", [helper, action], true, ct, data);
        return result.Output;
    }

    public bool IpForwardingEnabled()
    {
        try
        {
            return !OperatingSystem.IsLinux() || File.ReadAllText("/proc/sys/net/ipv4/ip_forward").Trim() == "1";
        }
        catch { return false; }
    }

    public void Validate(RelayRouteDefinition[] routes)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("GameServerControl Relay requires Linux.");
        if (string.IsNullOrWhiteSpace(_publicInterface))
            throw new InvalidOperationException("Relay:PublicInterface is required.");
        if (string.IsNullOrWhiteSpace(_tailscaleInterface))
            throw new InvalidOperationException("Relay:TailscaleInterface is required.");

        foreach (var route in routes)
        {
            if (string.IsNullOrWhiteSpace(route.ServerId)) throw new ArgumentException("ServerId is required.");
            if (!IPAddress.TryParse(route.TargetAddress, out var target) || target.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                throw new ArgumentException($"Invalid IPv4 relay target '{route.TargetAddress}'.");
            if (!_allowNonTailscaleTargets && !IsTailscaleAddress(target))
                throw new ArgumentException($"Relay target {route.TargetAddress} is outside Tailscale CGNAT range 100.64.0.0/10.");

            if (route.Ports is null) throw new ArgumentException("Relay ports are required.");
            foreach (var port in route.Ports)
            {
                if (port.Protocol is not (NetworkProtocol.Tcp or NetworkProtocol.Udp))
                    throw new ArgumentException($"Unsupported relay protocol for {route.ServerId}/{port.Name}.");
                ValidateRange(port.PublicPort, port.PublicEndPort, "public", route.ServerId, port.Name);
                ValidateRange(port.TargetPort, port.TargetEndPort, "target", route.ServerId, port.Name);
                var publicWidth = (port.PublicEndPort ?? port.PublicPort) - port.PublicPort;
                var targetWidth = (port.TargetEndPort ?? port.TargetPort) - port.TargetPort;
                if (publicWidth != targetWidth)
                    throw new ArgumentException($"Relay route {route.ServerId}/{port.Name} must map ranges of equal size.");
            }
        }

        // A sorted sweep detects overlapping ranges in O(n log n), not
        // O(n²). TCP and UDP have independent public port spaces.
        var flattened = routes.SelectMany(r => r.Ports.Select(p => (r.ServerId, Port: p)))
            .OrderBy(x => x.Port.Protocol).ThenBy(x => x.Port.PublicPort);
        (string ServerId, RelayRoutePort Port)? previous = null;
        foreach (var current in flattened)
        {
            if (previous is { } p && p.Port.Protocol == current.Port.Protocol &&
                current.Port.PublicPort <= (p.Port.PublicEndPort ?? p.Port.PublicPort))
                throw new ArgumentException($"Public relay port conflict: {p.ServerId}/{p.Port.Name} overlaps {current.ServerId}/{current.Port.Name}.");
            previous = current;
        }
    }

    private static void ValidateRange(int start, int? endRaw, string kind, string serverId, string name)
    {
        var end = endRaw ?? start;
        if (start is < 1 or > 65535 || end is < 1 or > 65535 || end < start)
            throw new ArgumentException($"Invalid {kind} port range for {serverId}/{name}: {start}-{end}.");
    }

    private static bool IsTailscaleAddress(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 100 && bytes[1] is >= 64 and <= 127;
    }

    private IEnumerable<Rule> BuildRules(IEnumerable<RelayRouteDefinition> routes)
    {
        yield return new Rule(null, ForwardChain,
            new[] { "-i", _tailscaleInterface, "-o", _publicInterface, "-m", "conntrack", "--ctstate", "ESTABLISHED,RELATED", "-j", "ACCEPT" });

        foreach (var route in routes)
        foreach (var port in route.Ports.OrderBy(p => p.Protocol).ThenBy(p => p.PublicPort))
        {
            var protocol = port.Protocol == NetworkProtocol.Tcp ? "tcp" : "udp";
            var publicSpec = PortSpec(port.PublicPort, port.PublicEndPort);
            var targetSpec = PortSpec(port.TargetPort, port.TargetEndPort);
            var targetDestination = port.TargetEndPort is null || port.TargetEndPort == port.TargetPort
                ? $"{route.TargetAddress}:{port.TargetPort}"
                : $"{route.TargetAddress}:{port.TargetPort}-{port.TargetEndPort}";
            var comment = $"gsc:{route.ServerId}:{port.Name}";
            if (comment.Length > 180) comment = comment[..180];

            yield return new Rule("nat", DnatChain,
                new[] { "-i", _publicInterface, "-p", protocol, "--dport", publicSpec, "-m", "comment", "--comment", comment, "-j", "DNAT", "--to-destination", targetDestination });
            yield return new Rule("nat", SnatChain,
                new[] { "-o", _tailscaleInterface, "-p", protocol, "-d", route.TargetAddress, "--dport", targetSpec, "-m", "comment", "--comment", comment, "-j", "MASQUERADE" });
            yield return new Rule(null, ForwardChain,
                new[] { "-i", _publicInterface, "-o", _tailscaleInterface, "-p", protocol, "-d", route.TargetAddress, "--dport", targetSpec, "-m", "conntrack", "--ctstate", "NEW,ESTABLISHED,RELATED", "-m", "comment", "--comment", comment, "-j", "ACCEPT" });
        }
    }

    private static string PortSpec(int start, int? endRaw)
    {
        var end = endRaw ?? start;
        return end == start ? start.ToString() : $"{start}:{end}";
    }

    private async Task<string> EnsureInfrastructureAsync(CancellationToken ct)
    {
        await EnsureChainAsync("nat", DnatChain, ct);
        await EnsureChainAsync("nat", SnatChain, ct);
        await EnsureChainAsync(null, ForwardChain, ct);

        await EnsureJumpAsync("nat", "PREROUTING", DnatChain, ct);
        await EnsureJumpAsync("nat", "POSTROUTING", SnatChain, ct);

        var ufwExists = await CheckAsync(new[] { "-S", "ufw-before-forward" }, ct);
        var forwardAnchor = ufwExists ? "ufw-before-forward" : "FORWARD";
        await EnsureJumpAsync(null, forwardAnchor, ForwardChain, ct);
        return forwardAnchor;
    }

    private async Task EnsureChainAsync(string? table, string chain, CancellationToken ct)
    {
        var args = new List<string>();
        if (table is not null) args.AddRange(new[] { "-t", table });
        args.AddRange(new[] { "-S", chain });
        if (await CheckAsync(args, ct)) return;

        args.Clear();
        if (table is not null) args.AddRange(new[] { "-t", table });
        args.AddRange(new[] { "-N", chain });
        await RunAsync(args, true, ct);
    }

    private async Task EnsureJumpAsync(string? table, string anchor, string target, CancellationToken ct)
    {
        var check = new List<string>();
        if (table is not null) check.AddRange(new[] { "-t", table });
        check.AddRange(new[] { "-C", anchor, "-j", target });
        if (await CheckAsync(check, ct)) return;

        var add = new List<string>();
        if (table is not null) add.AddRange(new[] { "-t", table });
        add.AddRange(new[] { "-I", anchor, "1", "-j", target });
        await RunAsync(add, true, ct);
    }

    private async Task AppendRuleAsync(Rule rule, CancellationToken ct)
    {
        var args = RuleCommand(rule, "-A");
        await RunAsync(args, true, ct);
    }

    private static List<string> RuleCommand(Rule rule, string action)
    {
        var args = new List<string>();
        if (rule.Table is not null) args.AddRange(new[] { "-t", rule.Table });
        args.Add(action);
        args.Add(rule.Chain);
        args.AddRange(rule.Args);
        return args;
    }

    private async Task<bool> CheckAsync(IEnumerable<string> args, CancellationToken ct)
    {
        var result = await RunAsync(args, false, ct);
        return result.ExitCode == 0;
    }

    private Task<(int ExitCode, string Output)> RunAsync(IEnumerable<string> args, bool throwOnError, CancellationToken ct)
        => RunToolAsync(_iptables, args, throwOnError, ct);

    private static async Task<(int ExitCode, string Output)> RunToolAsync(
        string executable, IEnumerable<string> args, bool throwOnError, CancellationToken ct, string? input = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {executable}.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        if (input is not null)
        {
            await process.StandardInput.WriteAsync(input.AsMemory(), ct);
            process.StandardInput.Close();
        }
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        var output = ((await stdout) + (await stderr)).Trim();
        if (throwOnError && process.ExitCode != 0)
            throw new InvalidOperationException($"iptables exited {process.ExitCode}: {output}");
        return (process.ExitCode, output);
    }
}
