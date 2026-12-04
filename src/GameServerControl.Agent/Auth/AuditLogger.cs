using System.Text.Json;
using GameServerControl.Agent.Servers;

namespace GameServerControl.Agent.Auth;

/// <summary>
/// Append-only JSON-lines audit log of authenticated API mutations.
/// Reads are intentionally skipped; mutations record the authenticated Agent token identity.
/// Cloudflare remote-user headers are trusted only when they arrive through an explicitly
/// configured Agent token id, so an ordinary bearer client cannot spoof the human identity.
/// </summary>
public sealed class AuditLogger
{
    private const string GatewayHeader = "x-gameservercontrol-gateway";
    private const string RemoteUserHeader = "x-gameservercontrol-remote-user";
    private const string CloudflareGateway = "cloudflare-worker";

    private readonly string _logDir;
    private readonly object _writeLock = new();
    private readonly ILogger<AuditLogger> _logger;
    private readonly HashSet<string> _trustedGatewayTokenIds;
    private readonly int _retentionDays;
    private DateTime _lastPruneUtcDate;

    public AuditLogger(IConfiguration cfg, IHostEnvironment env, ILogger<AuditLogger> logger)
    {
        _logger = logger;
        var configured = cfg["Agent:AuditLogPath"];
        _logDir = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(env.ContentRootPath, "Logs", "audit")
            : configured;
        Directory.CreateDirectory(_logDir);

        _trustedGatewayTokenIds = (cfg["Agent:CloudGateway:TrustedTokenIds"] ?? "")
            .Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _retentionDays = int.TryParse(cfg["Agent:AuditRetentionDays"], out var configuredDays)
            ? Math.Clamp(configuredDays, 1, 3650)
            : 90;
        PruneOldLogs();
        _lastPruneUtcDate = DateTime.UtcNow.Date;
    }

    public void Record(HttpContext ctx, int statusCode)
    {
        var method = ctx.Request.Method;
        if (method == HttpMethods.Get || method == HttpMethods.Head || method == HttpMethods.Options)
            return;

        try
        {
            var tokenId = ctx.User?.FindFirst(TokenAuthHandler.TokenIdClaim)?.Value;
            var role = ctx.User?.FindFirst(TokenAuthHandler.RoleClaim)?.Value;
            var requestedGateway = ctx.Request.Headers[GatewayHeader].ToString();
            var trustedGateway = !string.IsNullOrWhiteSpace(tokenId)
                && _trustedGatewayTokenIds.Contains(tokenId)
                && string.Equals(requestedGateway, CloudflareGateway, StringComparison.OrdinalIgnoreCase);
            var remoteUser = trustedGateway
                ? NormalizeRemoteUser(ctx.Request.Headers[RemoteUserHeader].ToString())
                : null;

            var entry = new
            {
                ts = DateTimeOffset.UtcNow.ToString("O"),
                ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?",
                method,
                path = ctx.Request.Path.Value,
                status = statusCode,
                success = ctx.Items.TryGetValue(ApiAuditOutcomeFilter.SuccessKey, out var success) && success is bool succeeded
                    ? (bool?)succeeded : null,
                resultCode = ctx.Items.TryGetValue(ApiAuditOutcomeFilter.CodeKey, out var code) ? code as string : null,
                user = ctx.User?.Identity?.Name ?? "anonymous",
                tokenId,
                role,
                gateway = trustedGateway ? CloudflareGateway : null,
                remoteUser
            };
            var line = JsonSerializer.Serialize(entry);
            var path = Path.Combine(_logDir, $"audit-{DateTime.UtcNow:yyyy-MM-dd}.jsonl");
            lock (_writeLock)
            {
                var today = DateTime.UtcNow.Date;
                if (today != _lastPruneUtcDate)
                {
                    PruneOldLogs();
                    _lastPruneUtcDate = today;
                }
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch (Exception ex)
        {
            // Audit logging must never break the request path.
            _logger.LogDebug(ex, "Audit log write failed");
        }
    }

    private void PruneOldLogs()
    {
        try
        {
            var cutoff = DateTime.UtcNow.Date.AddDays(-_retentionDays);
            foreach (var file in Directory.EnumerateFiles(_logDir, "audit-*.jsonl", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Audit retention could not prune {File}", file);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Audit retention scan failed");
        }
    }

    private static string? NormalizeRemoteUser(string? value)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized)) return null;
        normalized = normalized.Replace("\r", "", StringComparison.Ordinal)
                               .Replace("\n", "", StringComparison.Ordinal);
        return normalized.Length <= 320 ? normalized : normalized[..320];
    }
}

/// <summary>Observe actual routed API mutations, including denied requests and exceptions.</summary>
public sealed class AuditMiddleware
{
    private readonly RequestDelegate _next;
    private readonly AuditLogger _log;
    public AuditMiddleware(RequestDelegate next, AuditLogger log) { _next = next; _log = log; }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var status = StatusCodes.Status500InternalServerError;
        try
        {
            await _next(ctx);
            status = ctx.Response.StatusCode;
        }
        catch
        {
            ctx.Items[ApiAuditOutcomeFilter.SuccessKey] = false;
            throw;
        }
        finally
        {
            if (ctx.Request.Path.StartsWithSegments("/api"))
                _log.Record(ctx, status);
        }
    }
}

/// <summary>Capture known business outcomes without recording bodies, secrets or tool messages.</summary>
public sealed class ApiAuditOutcomeFilter : IEndpointFilter
{
    internal static readonly object SuccessKey = new();
    internal static readonly object CodeKey = new();

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var result = await next(context);
        if (result is IValueHttpResult value)
        {
            switch (value.Value)
            {
                case GameServerControl.Shared.ActionResult action:
                    context.HttpContext.Items[SuccessKey] = action.Success;
                    break;
                case DeleteServerResult deletion:
                    context.HttpContext.Items[SuccessKey] = deletion.Success;
                    context.HttpContext.Items[CodeKey] = deletion.Code;
                    break;
            }
        }
        return result;
    }
}
