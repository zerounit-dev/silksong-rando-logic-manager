using Microsoft.EntityFrameworkCore;
using Silksong_Rando_Logic_Manager.Data;
using System.Text.RegularExpressions;

namespace Silksong_Rando_Logic_Manager.Services;

public sealed record MapLinkDraft(Guid MapPieceId, string? RoomReferenceText);
public sealed class MapLinkTargetMissingException : Exception { }
public sealed record MapLinkWriteOutcome(int? MergedCount, SilksongRandoLogicManager.Contracts.SharedMutationSegment? Shared)
{
    public string? HistoryWarning { get; init; }
}

public sealed class MapLinkService(IDbContextFactory<LogicDbContext> dbContextFactory, SharedPublicationCoordinator publications,
    SharedCatalogueService sharedCatalogue, ILogger<MapLinkService> logger, Authentication.LiveAccess access)
{
    public async Task<MapLinkWriteOutcome> SaveAsync(IReadOnlyCollection<MapLinkDraft> drafts, CancellationToken cancellationToken = default)
    {
        using var publication = await publications.AcquireAsync(cancellationToken);
        var historyActor = HistoryActor.From(await access.RequireAsync(Authentication.AccessPolicies.Author, cancellationToken));
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await LogicWriteScope.BeginAsync(db, publication, historyActor, cancellationToken);
        var ids = drafts.Select(x => x.MapPieceId).ToList();
        var pieces = await db.MapPieces.Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        if (pieces.Count != ids.Distinct().Count()) throw new MapLinkTargetMissingException();
        var changed = new List<MapPiece>();
        foreach (var draft in drafts)
        {
            var piece = pieces[draft.MapPieceId];
            if (piece.RoomReferenceText == draft.RoomReferenceText) continue;
            piece.RoomReferenceText = draft.RoomReferenceText;
            changed.Add(piece);
        }

        await db.SaveChangesAsync(cancellationToken);
        await InitializeExactLinksAsync(db, changed, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await new LogicReferenceResolver(db).ResolveAsync(cancellationToken);
        await transaction.FinalizeAsync(cancellationToken);
        var prepared = publication.PrepareAdvance(transaction.FinalEffects.RoomFactsChanged, false);
        var outcome = new MapLinkWriteOutcome(null, null);
        var plan = await SharedRoomCommitPlan.PrepareAsync(db, transaction, prepared, cancellationToken);
        var history = await transaction.CommitAsync(() => publication.PublishCommitted(prepared), cancellationToken);
        outcome = outcome with { HistoryWarning = history.Warning };
        publication.Dispose();
        return await ProjectCommittedAsync(outcome, plan);
    }

    public async Task<MapLinkWriteOutcome> MergeBlankMapPiecesIntoRoomsAsync(CancellationToken cancellationToken = default)
    {
        using var publication = await publications.AcquireAsync(cancellationToken);
        var historyActor = HistoryActor.From(await access.RequireAsync(Authentication.AccessPolicies.Author, cancellationToken));
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await LogicWriteScope.BeginAsync(db, publication, historyActor, cancellationToken);
        var pieces = await db.MapPieces.Where(piece => string.IsNullOrWhiteSpace(piece.RoomReferenceText)).ToListAsync(cancellationToken);
        var rooms = await db.Rooms.Where(room => !room.IsArchived && !string.IsNullOrWhiteSpace(room.InGameId)).ToListAsync(cancellationToken);
        var merged = 0;
        foreach (var piece in pieces)
        {
            var matches = rooms
                .Where(room => PieceMatchesRoom(piece.PieceName, room.InGameId!))
                .ToList();
            var longestLength = matches.Count == 0 ? 0 : matches.Max(room => room.InGameId!.Trim().Length);
            var longestMatches = matches.Where(room => room.InGameId!.Trim().Length == longestLength).ToList();
            if (longestMatches.Count != 1)
            {
                continue;
            }

            piece.RoomReferenceText = longestMatches[0].ReferenceId;
            merged++;
        }

        if (merged > 0) await db.SaveChangesAsync(cancellationToken);
        await new LogicReferenceResolver(db).ResolveAsync(cancellationToken);
        await transaction.FinalizeAsync(cancellationToken);
        var prepared = publication.PrepareAdvance(transaction.FinalEffects.RoomFactsChanged, false);
        var outcome = new MapLinkWriteOutcome(merged, null);
        var plan = await SharedRoomCommitPlan.PrepareAsync(db, transaction, prepared, cancellationToken);
        var history = await transaction.CommitAsync(() => publication.PublishCommitted(prepared), cancellationToken);
        outcome = outcome with { HistoryWarning = history.Warning };
        publication.Dispose();
        return await ProjectCommittedAsync(outcome, plan);
    }

    private async Task<MapLinkWriteOutcome> ProjectCommittedAsync(MapLinkWriteOutcome receipt, SharedRoomCommitPlan plan)
    {
        try { return receipt with { Shared = await sharedCatalogue.ReadCommittedMutationAsync(plan) }; }
        catch (Exception exception)
        {
            logger.LogError(exception, "Map links committed but affected shared facts could not be projected.");
            return receipt;
        }
    }

    internal static async Task InitializeExactLinksAsync(LogicDbContext db, IEnumerable<MapPiece> candidates, CancellationToken token)
    {
        var blank = candidates.Where(x => string.IsNullOrWhiteSpace(x.RoomReferenceText)).ToArray();
        if (blank.Length == 0) return;
        var rooms = await db.Rooms.AsNoTracking().Where(x => !x.IsArchived && x.InGameId != null && x.InGameId != "")
            .Select(x => new { x.InGameId, x.ReferenceId }).ToListAsync(token);
        var byName = rooms.ToLookup(x => x.InGameId!.Trim(), StringComparer.OrdinalIgnoreCase);
        foreach (var piece in blank)
        {
            var matches = byName[piece.PieceName.Trim()];
            if (matches.Count() == 1) piece.RoomReferenceText = matches.Single().ReferenceId;
        }
    }

    private static bool PieceMatchesRoom(string pieceName, string roomInGameId)
    {
        var roomId = roomInGameId.Trim();
        var key = pieceName.Trim();
        return string.Equals(key, roomId, StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(key, $"^(?i:{Regex.Escape(roomId)})_[a-z1-9]");
    }
}
