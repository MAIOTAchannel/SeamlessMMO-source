using Microsoft.AspNetCore.Http;

namespace Seamless.Progress;

internal static class ProgressReadiness
{
    internal static async Task<IResult> CheckAsync(ProgressDatabase database, CancellationToken cancellationToken)
        => await database.IsRuntimeReadyAsync(cancellationToken)
            ? Results.Ok(new { Status = "ready", Generation = database.Generation })
            : Results.Json(new { Status = "unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
}
