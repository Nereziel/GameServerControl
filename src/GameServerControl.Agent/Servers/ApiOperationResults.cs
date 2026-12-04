namespace GameServerControl.Agent.Servers;

/// <summary>Shared response mapping for lifecycle conflicts and permanent deletion.
/// Legacy action endpoints retain HTTP 200 + ActionResult for client compatibility.</summary>
public static class ApiOperationResults
{
    public static IResult LifecycleConflict() =>
        Results.Conflict(new { error = "Another lifecycle operation is running.", code = "busy" });

    public static IResult PermanentDeletion(DeleteServerResult result) =>
        result.Success ? Results.Ok(result) : result.Code switch
        {
            "not_found" => Results.NotFound(result),
            "busy" or "delete_recovery_conflict" => Results.Conflict(result),
            _ => Results.BadRequest(result)
        };
}
