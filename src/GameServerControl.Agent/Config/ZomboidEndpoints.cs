using GameServerControl.Agent.Servers;
using GameServerControl.Shared;

namespace GameServerControl.Agent.Config;

public static class ZomboidEndpoints
{
    public record WorldRequest(string Name,string? NewName=null);
    public static void MapZomboid(this RouteGroupBuilder api)
    {
        api.MapGet("/servers/{id}/zomboid/worlds",(string id,ServerRegistry registry)=>
        {
            var def=registry.Get(id);
            if(def is null||!ZomboidLayout.Supports(def)) return Results.NotFound();
            return Results.Ok(ZomboidManagement.Worlds(def));
        });
        api.MapGet("/servers/{id}/zomboid/archived-worlds",(string id,ServerRegistry registry)=>
        {
            var def=registry.Get(id);
            if(def is null||!ZomboidLayout.Supports(def)) return Results.NotFound();
            return Results.Ok(ZomboidManagement.Archived(def));
        });
        api.MapPost("/servers/{id}/zomboid/worlds/{action}",async (string id,string action,WorldRequest req,ServerRegistry registry,ZomboidManagement management,CancellationToken ct)=>
        {
            var def=registry.Get(id);
            if(def is null||!ZomboidLayout.Supports(def)) return Results.NotFound();
            try
            {
                switch(action)
                {
                    case "select": await management.SelectAsync(def,req.Name,ct); break;
                    case "create": await management.CreateAsync(def,req.Name,ct); break;
                    case "restore": await management.RestoreArchivedAsync(def,req.Name,ct); break;
                    case "rename": await management.RenameAsync(def,req.Name,req.NewName ?? "",ct); break;
                    case "archive": await management.ArchiveAsync(def,req.Name,false,ct); break;
                    case "reset": await management.ArchiveAsync(def,req.Name,true,ct); break;
                    default: return Results.BadRequest(new {error="Unknown world action."});
                }
                return Results.Ok(new {success=true});
            }
            catch(InvalidOperationException ex){return Results.Conflict(new {error=ex.Message});}
            catch(Exception ex) when(ex is ArgumentException or IOException or InvalidDataException){return Results.BadRequest(new {error=ex.Message});}
        }).RequireAuthorization("admin").WithServerLifecycleGate();
        api.MapPost("/servers/{id}/zomboid/import",async (string id,HttpRequest request,ServerRegistry registry,ZomboidManagement management,CancellationToken ct)=>
        {
            var def=registry.Get(id);
            if(def is null||!ZomboidLayout.Supports(def)) return Results.NotFound();
            if(!request.HasFormContentType) return Results.BadRequest(new {error="Upload a world ZIP."});
            try
            {
                var form=await request.ReadFormAsync(ct);
                var file=form.Files.GetFile("file");
                if(file is null||file.Length is <1 or >100*1024*1024) return Results.BadRequest(new {error="ZIP must be at most 100 MiB."});
                await using var input=file.OpenReadStream();
                await management.ImportAsync(def,input,ct);
                return Results.Ok(new {success=true});
            }
            catch(InvalidOperationException ex){return Results.Conflict(new {error=ex.Message});}
            catch(Exception ex) when(ex is ArgumentException or IOException or InvalidDataException){return Results.BadRequest(new {error=ex.Message});}
        }).RequireAuthorization("admin").WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(105*1024*1024)).WithServerLifecycleGate();
        api.MapGet("/servers/{id}/zomboid/spawn",(string id,ServerRegistry registry)=>
        {
            var def=registry.Get(id);
            if(def is null||!ZomboidLayout.Supports(def)) return Results.NotFound();
            return Results.Ok(ZomboidSpawnConfig.Read(def));
        }).RequireAuthorization("admin");
        api.MapPut("/servers/{id}/zomboid/spawn",async (string id,ZomboidSpawnConfig.Files req,ServerRegistry registry,ZomboidManagement management,CancellationToken ct)=>
        {
            var def=registry.Get(id);
            if(def is null||!ZomboidLayout.Supports(def)) return Results.NotFound();
            try { await management.SetSpawnAsync(def,req,ct); return Results.Ok(new {success=true}); }
            catch(InvalidOperationException ex){return Results.Conflict(new {error=ex.Message});}
            catch(Exception ex) when(ex is ArgumentException or IOException){return Results.BadRequest(new {error=ex.Message});}
        }).RequireAuthorization("admin").WithServerLifecycleGate();
        api.MapGet("/servers/{id}/zomboid/workshop",(string id,ServerRegistry registry)=>
        {
            var def=registry.Get(id);
            if(def is null||!ZomboidLayout.Supports(def)) return Results.NotFound();
            return Results.Ok(ZomboidManagement.GetWorkshop(def));
        });
        api.MapPut("/servers/{id}/zomboid/workshop",async (string id,ZomboidManagement.Workshop req,ServerRegistry registry,ZomboidManagement management,CancellationToken ct)=>
        {
            var def=registry.Get(id);
            if(def is null||!ZomboidLayout.Supports(def)) return Results.NotFound();
            try { await management.SetWorkshopAsync(def,req,ct); return Results.Ok(new {success=true}); }
            catch(InvalidOperationException ex){return Results.Conflict(new {error=ex.Message});}
            catch(Exception ex) when(ex is ArgumentException or IOException or InvalidDataException){return Results.BadRequest(new {error=ex.Message});}
        }).RequireAuthorization("admin").WithServerLifecycleGate();
    }
}
