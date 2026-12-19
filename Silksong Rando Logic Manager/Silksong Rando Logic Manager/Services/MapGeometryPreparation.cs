using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Silksong_Rando_Logic_Manager.Data;
using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Services;

/// <summary>One process-owned preparation lane. Registration, coherent capture,
/// prepared publication and HTTP admission share the existing publication gate.
/// A request owns only its wait, and a wake represents at most the latest input.</summary>
internal sealed class MapGeometryPreparation(IDbContextFactory<LogicDbContext> contexts,
    SharedPublicationCoordinator publications, ILogger<MapGeometryPreparation> logger) : BackgroundService
{
    internal sealed class Registration(MapGeometryVersion version)
    {
        internal MapGeometryVersion Version { get; } = version;
        internal TaskCompletionSource Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal byte[]? Json { get; set; }
    }
    private sealed record Input(Guid MapId, MapSvgBounds Frame, MapProjectionPiece[] Pieces);
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);
    private readonly Channel<bool> wakes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite, AllowSynchronousContinuations = false
    });
    internal Registration? Current { get; private set; }
    private DateTime? lastAllocatedUtc;
    internal bool CoverageLost { get; private set; }

    internal Registration Reserve(Guid runId)
    {
        var now = DateTime.UtcNow;
        var stamp = lastAllocatedUtc is { } old
            ? new DateTime(Math.Max(now.Ticks, checked(old.Ticks + 1)), DateTimeKind.Utc)
            : now;
        var registration = new Registration(new(runId, stamp));
        lastAllocatedUtc = stamp;
        return registration;
    }

    internal void Register(Registration next)
    {
        RetireCurrent();
        Current = next;
        wakes.Writer.TryWrite(true);
    }

    // The identity log cannot reconstruct coverage lost on a prior commit.
    // New ordinary writes cannot reset this latch or authorize another stamp.
    internal void LoseCoverage()
    {
        CoverageLost = true;
        RetireCurrent();
    }

    private void RetireCurrent()
    {
        if (Current is { } retired)
        {
            Current = null;
            retired.Json = null;
            retired.Settled.TrySetResult();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Registration? attempted = null;
        await foreach (var _ in wakes.Reader.ReadAllAsync(stoppingToken))
        {
            Registration? next = null;
            try
            {
                Input? input;
                var capture = Stopwatch.GetTimestamp();
                using (await publications.AcquireAsync(stoppingToken))
                {
                    next = Current;
                    if (next is null || next.Settled.Task.IsCompleted || ReferenceEquals(next, attempted)) continue;
                    attempted = next;
                    input = await CaptureAsync(stoppingToken);
                }
                var captured = Stopwatch.GetElapsedTime(capture);
                if (input is null) continue;
                var projection = Stopwatch.GetTimestamp();
                var owners = input.Pieces.Length == 0 ? Array.Empty<MapRenderProjectionOwner>()
                    : MapPieceProjection.Project(input.Pieces, input.Frame);
                var projected = Stopwatch.GetElapsedTime(projection);
                stoppingToken.ThrowIfCancellationRequested();
                var serialization = Stopwatch.GetTimestamp();
                var json = JsonSerializer.SerializeToUtf8Bytes(new PreparedMapGeometry(next.Version,
                    new(input.MapId, input.Frame, owners)), WireJson);
                var serialized = Stopwatch.GetElapsedTime(serialization);
                bool published;
                using (await publications.AcquireAsync(stoppingToken))
                {
                    published = ReferenceEquals(next, Current) && !next.Settled.Task.IsCompleted;
                    if (published) next.Json = json;
                }
                logger.LogInformation("Map geometry preparation (published={Published}): admission/capture {CaptureMs:F1} ms, " +
                    "projection {ProjectionMs:F1} ms, JSON {JsonMs:F1} ms, {Bytes} unencoded bytes",
                    published, captured.TotalMilliseconds, projected.TotalMilliseconds, serialized.TotalMilliseconds, json.Length);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogError(error, "Proactive map geometry preparation failed."); }
            finally { next?.Settled.TrySetResult(); }
        }
    }

    private async Task<Input?> CaptureAsync(CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var snapshot = await db.Database.BeginTransactionAsync(token);
        var map = await db.Maps.AsNoTracking().Select(m => new { m.Id, m.MapWidth, m.MapHeight, m.PixelsPerUnit })
            .SingleOrDefaultAsync(token);
        if (map is null || map.Id == Guid.Empty || !double.IsFinite(map.PixelsPerUnit) || map.PixelsPerUnit <= 0
            || MapContextSelection.Bounds(0, 0, map.MapWidth, map.MapHeight) is not { } frame) return null;
        var hash = await db.MapArtwork.AsNoTracking().Where(x => x.Id == map.Id).Select(x => x.ImageSha256)
            .SingleOrDefaultAsync(token);
        if (!MapGeometryChanges.UsableArtworkIdentity(hash)) return null;
        // The identity, not the image file or its availability, admits a frame.
        var pieces = await db.MapPieces.AsNoTracking().Where(p => p.MapZone!.MapId == map.Id
            && p.IsDisplayed && p.DisplayOutline != null)
            .Select(p => new MapProjectionPiece(p.Id,
                p.ResolvedRoom != null && !p.ResolvedRoom.IsArchived ? p.ResolvedRoomId : null,
                p.DisplayZ, p.DisplayOutline!)).ToArrayAsync(token);
        return new(map.Id, frame, pieces);
    }
}
