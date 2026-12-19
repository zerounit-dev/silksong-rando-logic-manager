using System.Globalization;
using Microsoft.Net.Http.Headers;
using Silksong_Rando_Logic_Manager.Authentication;
using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Services;

public static partial class V3CatalogueHttp
{
    internal sealed record MapGeometryResponse;

    private static async Task GetMapGeometryAsync(HttpContext context, MapGeometryPreparation geometry,
        SharedPublicationCoordinator publications, LiveAccess access)
    {
        var response = context.Response;
        var token = context.RequestAborted;
        var run = context.Request.Query["run"];
        var started = context.Request.Query["started"];
        if (run.Count != 1 || !Guid.TryParseExact(run[0], "D", out var runId) || runId == Guid.Empty ||
            started.Count != 1 || !long.TryParse(started[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks <= 0 || ticks > DateTime.MaxValue.Ticks)
        {
            await ErrorAsync(context, 400, "map_geometry_version_invalid", "The map geometry version is invalid.");
            return;
        }
        var requested = new MapGeometryVersion(runId, new DateTime(ticks, DateTimeKind.Utc));
        Task? wait = null;
        using (await publications.AcquireAsync(token))
        {
            await access.RequireAsync(token: token);
            if (geometry.Current is { } current && current.Version == requested && current.Json is null)
                wait = current.Settled.Task;
        }
        if (wait is { IsCompleted: false })
        {
            try { await wait.WaitAsync(TimeSpan.FromSeconds(5), token); }
            catch (TimeoutException) { /* Only the wait expired. Re-admit below. */ }
        }

        byte[]? body = null;
        var status = 0;
        using (await publications.AcquireAsync(token))
        {
            await access.RequireAsync(token: token);
            if (geometry.Current is not { } current || current.Version != requested)
                status = StatusCodes.Status409Conflict;
            else if (current.Json is not { } json)
                status = StatusCodes.Status503ServiceUnavailable;
            else
            {
                // Weak across negotiated encodings: the JSON meaning is the
                // same; Vary keeps encoded representations distinct in HTTP.
                var validator = new EntityTagHeaderValue($"\"map-{runId:N}-{ticks.ToString(CultureInfo.InvariantCulture)}\"", isWeak: true);
                response.GetTypedHeaders().ETag = validator;
                response.Headers.CacheControl = "private, no-cache, must-revalidate";
                response.Headers.Vary = HeaderNames.AcceptEncoding;
                if (context.Request.GetTypedHeaders().IfNoneMatch.Any(x => x == EntityTagHeaderValue.Any ||
                    x.Compare(validator, useStrongComparison: false)))
                {
                    response.StatusCode = StatusCodes.Status304NotModified;
                    return;
                }
                response.StatusCode = StatusCodes.Status200OK;
                response.ContentType = "application/json; charset=utf-8";
                body = json;
            }
        }
        if (body is not null)
        {
            try { await response.Body.WriteAsync(body, token); }
            catch
            {
                if (response.HasStarted) context.Abort();
                else
                {
                    response.Headers.Remove(HeaderNames.ETag);
                    response.Headers.CacheControl = "no-store";
                    response.ContentType = null;
                }
                throw;
            }
        }
        else if (status == StatusCodes.Status409Conflict)
            await ErrorAsync(context, status, "map_geometry_version_mismatch", "This map geometry is no longer current.");
        else
            await ErrorAsync(context, status, "map_geometry_unavailable", "The current map geometry is unavailable.");
    }
}
