using Microsoft.EntityFrameworkCore;
using Silksong_Rando_Logic_Manager.Authentication;
using Silksong_Rando_Logic_Manager.Data;

namespace Silksong_Rando_Logic_Manager.Services;

internal sealed record MapBundleInstalled(int ZoneCount, int PieceCount, string? Warning);

internal sealed class MapBundleService(IDbContextFactory<LogicDbContext> contexts, MapArtworkFiles files,
    SharedPublicationCoordinator publications, LiveAccess access, ILogger<MapBundleService> logger)
{
    internal async Task<MapBundleInstalled> InstallAsync(Stream upload, CancellationToken token)
    {
        await access.RequireAsync(AccessPolicies.Author, token);
        var bundle = await MapBundleReader.ReadAsync(upload, token);
        var staged = await files.StageAsync(bundle.Artwork, token);
        var receipt = new MapBundleInstalled(bundle.Zones.Count, bundle.Zones.Sum(x => x.Pieces.Count), null);
        try
        {
            using var publication = await publications.AcquireAsync(token);
            var actor = HistoryActor.From(await access.RequireAsync(AccessPolicies.Author, token));
            var confirmed = false;
            var fileAttempted = false;
            var hadFile = false;
            try
            {
                await using var db = await contexts.CreateDbContextAsync(token);
                await using var transaction = await LogicWriteScope.BeginAsync(db, publication, actor, token);
                var pending = await MapCutoverIdentities.ReadAsync(db, token);
                await MapBundleWrite.ReconcileAsync(db, bundle, pending.MapId, pending.Zones, token);
                if (pending.Exists) await MapCutoverIdentities.ConsumeAsync(db, token);
                await transaction.FinalizeAsync(token);
                var prepared = publication.PrepareAdvance(transaction.FinalEffects.RoomFactsChanged, false);
                token.ThrowIfCancellationRequested();

                // Move the staged image before the SQLite commit while both
                // bundle writes and HTTP artwork reads are excluded. The SQLite
                // hash is authoritative until commit; neither step alone admits
                // a reader. Once replacing, finish the commit/recovery protocol
                // even if the uploading browser departs.
                hadFile = File.Exists(files.ActivePath);
                fileAttempted = true;
                files.Replace(staged, hadFile);
                if (await files.ReadVerifiedAsync(bundle.ImageHash, CancellationToken.None) is null)
                    throw new IOException("Could not verify the activated area-map PNG.");
                var history = await transaction.CommitAsync(() =>
                {
                    confirmed = true;
                    publication.PublishCommitted(prepared);
                }, CancellationToken.None);
                files.Discard(MapArtworkFiles.RollbackPath(staged));
                return receipt with { Warning = history.Warning };
            }
            catch (Exception error) when (confirmed)
            {
                logger.LogError(error, "Map bundle committed but post-commit processing failed.");
                files.Discard(MapArtworkFiles.RollbackPath(staged));
                return receipt with { Warning = "The bundle was saved, but post-save processing failed. Refresh before taking further action." };
            }
            catch (Exception) when (fileAttempted)
            {
                // The write scope is disposed before this catch. A fresh SQLite
                // read decides the hash to keep (never assume a commit exception
                // proves rollback). Failed recovery leaves the serving gate closed.
                try
                {
                    await using var recovery = await contexts.CreateDbContextAsync(CancellationToken.None);
                    var durableHash = await recovery.MapArtwork.AsNoTracking().Select(x => x.ImageSha256)
                        .SingleOrDefaultAsync(CancellationToken.None);
                    if (await files.RecoverAsync(durableHash, bundle.ImageHash, staged, hadFile))
                        files.Discard(MapArtworkFiles.RollbackPath(staged));
                    else
                        logger.LogError("Could not prove a matching area-map PNG after the failed installation.");
                }
                catch (Exception recoveryError)
                {
                    logger.LogError(recoveryError, "Area-map recovery could not determine or restore the matching PNG.");
                }
                throw;
            }
        }
        finally { files.Discard(staged); }
    }
}
