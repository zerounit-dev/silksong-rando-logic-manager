using SilksongRandoLogicManager.Contracts;
using Silksong_Rando_Logic_Manager.Authentication;

namespace Silksong_Rando_Logic_Manager.Services;

public static partial class V3CatalogueHttp
{
    private static void MapLanding(RouteGroupBuilder api)
    {
        api.MapGet("/map-geometry", GetMapGeometryAsync)
            .WithMetadata(new MapGeometryResponse()).RequireAuthorization(AccessPolicies.Normal);
        api.MapPost("/map-links/merge", async (HttpContext context, MapLinkService links) =>
        {
            var result = await links.MergeBlankMapPiecesIntoRoomsAsync(CancellationToken.None);
            await WriteCacheResultAsync(context, 200, new LandingCommit(true, result.MergedCount, result.Shared) { HistoryWarning = result.HistoryWarning });
        }).RequireAuthorization(AccessPolicies.Author);
        api.MapPost("/map-links/apply", async (HttpContext context, ApplyLandingLinks command, MapLinkService links) =>
        {
            if (command.Drafts is null || command.Drafts.Any(x => x is null) || !ValidIds(command.Drafts.Select(x => x.MapPieceId).ToArray())) throw new RequestBindingException();
            MapLinkWriteOutcome result;
            try { result = await links.SaveAsync(command.Drafts.Select(x => new MapLinkDraft(x.MapPieceId, x.RoomReferenceText)).ToArray(), CancellationToken.None); }
            catch (MapLinkTargetMissingException)
            { await ErrorAsync(context, 404, "missing", "A map piece no longer exists. Close and reopen map links to review current rows."); return; }
            await WriteCacheResultAsync(context, 200, new LandingCommit(true, Shared: result.Shared) { HistoryWarning = result.HistoryWarning });
        }).RequireAuthorization(AccessPolicies.Author);
    }

}
