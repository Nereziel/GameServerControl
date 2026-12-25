using GameServerControl.Agent.Servers;
using GameServerControl.Shared;

namespace GameServerControl.Agent.Config;

public static class WindroseEndpoints
{
    public sealed record WorldRequest(string Id, string? Name = null);
    public static void MapWindrose(this RouteGroupBuilder api)
    {
        api.MapGet("/servers/{id}/windrose/worlds", (string id, ServerRegistry registry) =>
        {
            var def = registry.Get(id);
            if (def is null || !WindroseLayout.Supports(def) || def.HostingMode != HostingMode.BareMetal) return Results.NotFound();
            try { return Results.Ok(WindroseConfig.Worlds(def)); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Text.Json.JsonException)
            { return Results.BadRequest(new { error = "World list unavailable; verify the generated server description." }); }
        });
        api.MapGet("/servers/{id}/windrose/archived-worlds", (string id, ServerRegistry registry) =>
        {
            var def = registry.Get(id);
            if (def is null || !WindroseLayout.Supports(def) || def.HostingMode != HostingMode.BareMetal) return Results.NotFound();
            return Results.Ok(WindroseManagement.ArchivedWorlds(def));
        });
        api.MapPost("/servers/{id}/windrose/worlds/{action}", async (string id, string action, WorldRequest request,
            ServerRegistry registry, WindroseManagement windrose, CancellationToken ct) =>
        {
            var def = registry.Get(id);
            if (def is null || !WindroseLayout.Supports(def)) return Results.NotFound();
            try
            {
                switch (action)
                {
                    case "select": await windrose.SelectAsync(def, request.Id, ct); break;
                    case "rename": await windrose.RenameAsync(def, request.Id, request.Name ?? "", ct); break;
                    case "archive": await windrose.DeleteAsync(def, request.Id, ct); break;
                    case "restore": await windrose.RestoreArchivedAsync(def, request.Id, ct); break;
                    default: return Results.BadRequest(new { error = "Unknown world action." });
                }
                return Results.Ok(new { success = true });
            }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or System.Text.Json.JsonException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireAuthorization("admin").WithServerLifecycleGate();
        api.MapPost("/servers/{id}/windrose/import", async (string id, HttpRequest request,
            ServerRegistry registry, WindroseManagement windrose, CancellationToken ct) =>
        {
            var def = registry.Get(id);
            if (def is null || !WindroseLayout.Supports(def)) return Results.NotFound();
            if (!request.HasFormContentType) return Results.BadRequest(new { error = "Upload a world ZIP." });
            try
            {
                var form = await request.ReadFormAsync(ct);
                var file = form.Files.GetFile("file");
                if (file is null || file.Length is < 1 or > 100 * 1024 * 1024) return Results.BadRequest(new { error = "World ZIP must be at most 100 MiB." });
                await using var stream = file.OpenReadStream();
                await windrose.ImportAsync(def, stream, form["version"].ToString(), ct);
                return Results.Ok(new { success = true });
            }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or System.Text.Json.JsonException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireAuthorization("admin").WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(105 * 1024 * 1024)).WithServerLifecycleGate();
    }
}
