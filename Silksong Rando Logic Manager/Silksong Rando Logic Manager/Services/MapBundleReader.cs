using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ImageMagick;
using NetTopologySuite.Geometries;
using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Services;

internal sealed record MapBundle(double Width, double Height, double PixelsPerUnit, string ImageHash,
    byte[] Artwork, IReadOnlyList<MapBundleZone> Zones);
internal sealed record MapBundleZone(string Key, MapBundleBounds? Native, MapBundleBounds? Display,
    IReadOnlyList<MapBundlePiece> Pieces);
internal sealed record MapBundlePiece(string ObjectId, string Name, MapBundleBounds? Native, MapBundleBounds? Display,
    bool IsDisplayed, double? Depth, string? Outline);
internal readonly record struct MapBundleBounds(double MinX, double MinY, double MaxX, double MaxY);
internal sealed class MapBundleValidationException(string message, Exception? inner = null) : Exception(message, inner);

internal static class MapBundleReader
{
    internal const int ArchiveLimit = 36 * 1024 * 1024;
    internal const int PngLimit = 32 * 1024 * 1024;
    private const int JsonLimit = 4 * 1024 * 1024;
    private const int PieceLimit = 2500;
    private const int VertexLimit = 40000;
    private const int PieceVertexLimit = 1024;
    private const int ZoneLimit = 256;
    private const int MaxSide = 16384;
    private const long MaxPixels = 50_000_000;
    private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];

    internal static async Task<MapBundle> ReadAsync(Stream upload, CancellationToken token)
    {
        try
        {
            using var archiveBytes = new MemoryStream();
            await CopyBoundedAsync(upload, archiveBytes, ArchiveLimit, token);
            using var archive = new ZipArchive(archiveBytes, ZipArchiveMode.Read);
            if (archive.Entries.Count != 2) throw Bad("The ZIP must contain exactly one area-map.png and one area-map.json at its root.");
            var png = await ReadEntryAsync(archive, "area-map.png", PngLimit, token);
            var json = await ReadEntryAsync(archive, "area-map.json", JsonLimit, token);
            using var root = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 12 });
            var map = Object(root.RootElement, "Map");
            var format = Field(map, "formatVersion");
            if (format.ValueKind != JsonValueKind.Number || !format.TryGetInt32(out var version) || version != 1)
                throw Bad("Export a version 1 Logic Manager bundle from the Map Utility.");
            var expected = Text(map, "imageSha256");
            var hash = Convert.ToHexStringLower(SHA256.HashData(png));
            if (!hash.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw Bad("The PNG and JSON do not match. Export a new Logic Manager bundle and upload the ZIP unchanged.");
            var width = Positive(map, "mapWidth");
            var height = Positive(map, "mapHeight");
            var scale = Positive(map, "pixelsPerUnit");
            CheckPng(png, width * scale, height * scale);
            var frame = MapPolygonKernel.Frame(width, height);
            var zoneKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pieceIds = new HashSet<string>(StringComparer.Ordinal);
            var zones = new List<MapBundleZone>();
            var totalVertices = 0;
            foreach (var value in Array(Field(map, "zones"), "zones"))
            {
                token.ThrowIfCancellationRequested();
                if (zones.Count >= ZoneLimit) throw Bad("The bundle has more than 256 zones.");
                var zone = Object(value, "Zone");
                var key = Text(zone, "inGameId");
                if (!zoneKeys.Add(key)) throw Bad("The bundle repeats a zone key.");
                var pieces = new List<MapBundlePiece>();
                MapBundleBounds? composed = null;
                foreach (var item in Array(Field(zone, "pieces"), "pieces"))
                {
                    token.ThrowIfCancellationRequested();
                    if (pieceIds.Count >= PieceLimit) throw Bad("The bundle has more than 2,500 pieces.");
                    var piece = Object(item, "Piece");
                    var id = Text(piece, "inGameId");
                    if (!pieceIds.Add(id)) throw Bad("The bundle repeats a piece object ID.");
                    var native = Bounds(piece, "native");
                    var display = Bounds(piece, "display");
                    var shown = Field(piece, "isDisplayed");
                    if (shown.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw Bad("Each piece needs a Boolean isDisplayed value.");
                    var isDisplayed = shown.GetBoolean();
                    var outline = Outline(Field(piece, "displayOutline"), display, isDisplayed ? frame : null, ref totalVertices);
                    if (isDisplayed && display is { } bounds)
                        composed = composed is { } current
                            ? new(Math.Min(current.MinX, bounds.MinX), Math.Min(current.MinY, bounds.MinY),
                                Math.Max(current.MaxX, bounds.MaxX), Math.Max(current.MaxY, bounds.MaxY))
                            : bounds;
                    pieces.Add(new(id, Text(piece, "pieceName"), native, display, isDisplayed,
                        NullableNumber(piece, "displayZ"), outline));
                }
                var zoneDisplay = Bounds(zone, "display");
                if (zoneDisplay != composed)
                    throw Bad($"Zone '{key}' must use the combined display bounds of its displayed pieces, or null when none has display bounds.");
                zones.Add(new(key, Bounds(zone, "native"), zoneDisplay, pieces));
            }
            return new(width, height, scale, hash, png, zones);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or MagickException or TopologyException)
        {
            throw new MapBundleValidationException("The ZIP, JSON, PNG, or outline data is invalid. Export a fresh Logic Manager bundle.", ex);
        }
    }

    private static void CheckPng(byte[] png, double scaledWidth, double scaledHeight)
    {
        if (png.Length < 33 || !png.AsSpan(0, 8).SequenceEqual(Signature)
            || !png.AsSpan(8, 8).SequenceEqual("\0\0\0\rIHDR"u8))
            throw Bad("The bundle must contain a PNG with a valid image header.");
        var width = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20, 4));
        if (width == 0 || height == 0 || width > MaxSide || height > MaxSide || (long)width * height > MaxPixels)
            throw Bad("The PNG exceeds 16,384 pixels on one side or 50 million total pixels.");
        if (!PixelAligned(scaledWidth, width) || !PixelAligned(scaledHeight, height))
            throw Bad("The PNG dimensions disagree with the JSON map dimensions and scale.");
        // Force the existing PNG decoder, not an autodetected alternate codec.
        // A full decode checks image data, after preflighting intrinsic allocation.
        using var image = new MagickImage(png, MagickFormat.Png);
        if (image.Width != width || image.Height != height)
            throw Bad("The PNG could not be decoded at its declared dimensions.");
    }

    private static bool PixelAligned(double calculated, uint actual) =>
        double.IsFinite(calculated) && Math.Abs(calculated - actual) <= actual * 1e-12;

    private static string? Outline(JsonElement outline, MapBundleBounds? bounds, Geometry? visibleFrame, ref int total)
    {
        if (outline.ValueKind == JsonValueKind.Null) return null;
        if (bounds is null) throw Bad("An available outline must have an available display rectangle.");
        var extent = bounds.Value;
        var parsed = new List<IReadOnlyList<MapOutlinePoint>>();
        var vertices = 0;
        foreach (var value in Array(outline, "displayOutline"))
        {
            var ring = new List<MapOutlinePoint>();
            foreach (var point in Array(value, "outline ring"))
            {
                if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2)
                    throw Bad("Each outline vertex must be an [x, y] pair.");
                if (++vertices > PieceVertexLimit || ++total > VertexLimit)
                    throw Bad("The outline exceeds the 1,024 vertices per piece or 40,000 vertices per bundle limit.");
                var x = Number(point[0], "outline X");
                var y = Number(point[1], "outline Y");
                if (x < extent.MinX || x > extent.MaxX || y < extent.MinY || y > extent.MaxY)
                    throw Bad("An outline vertex is outside its piece's display rectangle.");
                ring.Add(new(x, y));
            }
            if (ring.Count < 3 || ring.Distinct().Take(3).Count() != 3)
                throw Bad("Each outline ring needs at least three distinct vertices.");
            var ringArea = MapPolygonKernel.EvenOdd([ring]).Area;
            if (!double.IsFinite(ringArea) || ringArea <= 0)
                throw Bad("Each outline ring must enclose a finite, usable even–odd region.");
            parsed.Add(ring);
        }
        var shape = MapPolygonKernel.EvenOdd(parsed);
        var area = shape.Area;
        if (!double.IsFinite(area) || area <= 0)
            throw Bad("An explicit outline must enclose a usable even–odd region; use an export with unavailable outlines represented as null.");
        if (visibleFrame is not null && !MapPolygonKernel.HasPositiveAreaIntersection(shape, visibleFrame))
            throw Bad("A displayed piece outline must cover part of the PNG frame. Export the map again after correcting the composition.");
        // Store exact double coordinates in a canonical JSON spelling, so
        // whitespace and alternative numeric spellings are not geometry edits.
        return JsonSerializer.Serialize(parsed.Select(ring => ring.Select(p => new[] { p.X + 0d, p.Y + 0d })));
    }

    private static MapBundleBounds? Bounds(JsonElement entity, string prefix)
    {
        var x1 = NullableNumber(entity, prefix + "MinX");
        var y1 = NullableNumber(entity, prefix + "MinY");
        var x2 = NullableNumber(entity, prefix + "MaxX");
        var y2 = NullableNumber(entity, prefix + "MaxY");
        if (x1 is null && y1 is null && x2 is null && y2 is null) return null;
        if (x1 is not { } l || y1 is not { } b || x2 is not { } r || y2 is not { } t
            || l >= r || b >= t || !double.IsFinite(r - l) || !double.IsFinite(t - b))
            throw Bad($"An available {prefix} rectangle needs four ordered finite coordinates.");
        return new(l, b, r, t);
    }

    private static async Task<byte[]> ReadEntryAsync(ZipArchive archive, string name, int limit, CancellationToken token)
    {
        var matches = archive.Entries.Where(x => x.FullName == name).ToArray();
        if (matches.Length != 1) throw Bad($"The ZIP must have one root entry named {name}.");
        var entry = matches[0];
        if (entry.Length <= 0 || entry.Length > limit) throw Bad($"{name} is empty or exceeds {limit / 1024 / 1024} MiB.");
        using var bytes = new MemoryStream();
        await using var source = entry.Open();
        await CopyBoundedAsync(source, bytes, limit, token);
        if (bytes.Length != entry.Length) throw Bad($"{name} is incomplete.");
        return bytes.ToArray();
    }

    private static async Task CopyBoundedAsync(Stream source, Stream target, int limit, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        for (var read = await source.ReadAsync(buffer, token); read != 0; read = await source.ReadAsync(buffer, token))
        {
            if (target.Length + read > limit) throw Bad($"A bundle payload exceeds {limit / 1024 / 1024} MiB.");
            await target.WriteAsync(buffer.AsMemory(0, read), token);
        }
    }

    private static JsonElement Object(JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Bad($"{label} must be a JSON object.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (value.EnumerateObject().Any(p => !names.Add(p.Name))) throw Bad($"{label} has an ambiguous duplicate field.");
        return value;
    }

    private static JsonElement.ArrayEnumerator Array(JsonElement value, string label) => value.ValueKind == JsonValueKind.Array
        ? value.EnumerateArray() : throw Bad($"{label} must be a JSON array.");
    private static JsonElement Field(JsonElement owner, string name) =>
        owner.TryGetProperty(name, out var value) ? value : throw Bad($"{name} is required, even when unavailable.");
    private static string Text(JsonElement owner, string name)
    {
        var value = Field(owner, name);
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: <= 256 } text || string.IsNullOrWhiteSpace(text))
            throw Bad($"{name} must be nonblank text (up to 256 characters).");
        return text;
    }
    private static double Number(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number : throw Bad($"{name} must be finite numeric data.");
    private static double? NullableNumber(JsonElement owner, string name)
    {
        var value = Field(owner, name);
        return value.ValueKind == JsonValueKind.Null ? null : Number(value, name);
    }
    private static double Positive(JsonElement owner, string name)
    {
        var value = Number(Field(owner, name), name);
        return value > 0 ? value : throw Bad($"{name} must be positive.");
    }
    private static MapBundleValidationException Bad(string message) => new(message);
}
