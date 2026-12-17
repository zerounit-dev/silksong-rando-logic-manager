using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Silksong_Rando_Logic_Manager.Authentication;
using Silksong_Rando_Logic_Manager.Data;

namespace Silksong_Rando_Logic_Manager.Services;

/// <summary>Managed PNG access under the existing publication admission. Neither
/// the storage root nor any staged file is directly served.</summary>
internal sealed class MapArtworkFiles(ApplicationStoragePaths storage, ILogger<MapArtworkFiles> logger)
{
    internal const string Route = "/data/area-map.png";
    internal string ActivePath => Path.Combine(storage.DataRoot, "area-map.png");

    internal async Task<string> StageAsync(byte[] png, CancellationToken token)
    {
        var path = Path.Combine(storage.DataRoot, $".area-map-{Guid.NewGuid():N}.pending");
        try
        {
            await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await stream.WriteAsync(png, token);
            await stream.FlushAsync(token);
            stream.Flush(flushToDisk: true);
            return path;
        }
        catch
        {
            Discard(path);
            throw;
        }
    }

    internal async Task<byte[]?> ReadVerifiedAsync(string hash, CancellationToken token)
        => await ReadVerifiedFileAsync(ActivePath, hash, token);

    private async Task<byte[]?> ReadVerifiedFileAsync(string path, string hash, CancellationToken token)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length is <= 0 or > MapBundleReader.PngLimit) return null;
            var bytes = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes, token);
            if (stream.ReadByte() != -1 || Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash) return null;
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "Installed map artwork could not be read.");
            return null;
        }
    }

    internal static string RollbackPath(string staged) => staged + ".rollback";

    internal void Replace(string staged, bool hadFile)
    {
        var rollback = RollbackPath(staged);
        if (hadFile) File.Replace(staged, ActivePath, rollback);
        else File.Move(staged, ActivePath);
    }

    internal async Task<bool> RecoverAsync(string? durableHash, string incomingHash, string staged, bool hadFile)
    {
        var backup = RollbackPath(staged);
        if (durableHash is null)
        {
            // No installed row. Restore a pre-existing fixed file if one was
            // backed up, but its presence never makes this map available.
            if (File.Exists(backup)) File.Move(backup, ActivePath, overwrite: true);
            else if (!hadFile && await ReadVerifiedAsync(incomingHash, CancellationToken.None) is not null) Discard(ActivePath);
            return true;
        }
        if (await ReadVerifiedAsync(durableHash, CancellationToken.None) is not null) return true;
        if (await ReadVerifiedFileAsync(backup, durableHash, CancellationToken.None) is null) return false;
        File.Move(backup, ActivePath, overwrite: true);
        return await ReadVerifiedAsync(durableHash, CancellationToken.None) is not null;
    }

    internal void Discard(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { logger.LogWarning(error, "Could not remove an area-map staging file."); }
    }

    internal static async Task<IResult> DownloadAsync(string? v, HttpContext http, MapArtworkFiles files,
        SharedPublicationCoordinator publications, LiveAccess access, IDbContextFactory<LogicDbContext> contexts,
        CancellationToken token)
    {
        http.Response.Headers.CacheControl = "private, no-store";
        using var publication = await publications.AcquireAsync(token);
        await access.RequireAsync(token: token);
        if (v is not { Length: 64 } || v.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            return Results.NotFound();
        await using var db = await contexts.CreateDbContextAsync(token);
        var hash = await db.MapArtwork.AsNoTracking().Select(x => x.ImageSha256).SingleOrDefaultAsync(token);
        if (!string.Equals(v, hash, StringComparison.Ordinal)) return Results.NotFound();
        var bytes = await files.ReadVerifiedAsync(v, token);
        return bytes is null ? Results.NotFound() : Results.Bytes(bytes, "image/png");
    }
}
