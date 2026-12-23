using ImageMagick;
using System.Globalization;
using Silksong_Rando_Logic_Manager.Data;

namespace Silksong_Rando_Logic_Manager.Services.Publishing;

internal sealed class PublishingImageResult
{
    public Dictionary<string, string> Paths { get; } = [];
    public HashSet<Guid> Annotated { get; } = [];
}

internal static partial class PublishingRenderer
{
    internal const string FontHash = "c976e4b1b99edc88775377fcc21692ca4bfa46b6d6ca6522bfda505b28ff9d6a";
    internal const string Version = "native-png-8;Magick.NET-Q8-14.16.0;NotoSans-Bold-" + FontHash;
    private static bool Finite(params double?[] values) => values.All(x => x is { } n && double.IsFinite(n));
    private static bool Same(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && a.Trim().Equals(b?.Trim(), StringComparison.OrdinalIgnoreCase);
    private static bool Endpoint(SubroomConnection a, bool sourceA, SubroomConnection b, bool sourceB)
    {
        var idA = sourceA ? a.ResolvedSourceSubroomId : a.ResolvedDestinationSubroomId;
        var idB = sourceB ? b.ResolvedSourceSubroomId : b.ResolvedDestinationSubroomId;
        return idA is not null && idB is not null ? idA == idB : Same(sourceA ? a.SourceSubroomReferenceText : a.DestinationSubroomReferenceText,
            sourceB ? b.SourceSubroomReferenceText : b.DestinationSubroomReferenceText);
    }
    internal static PublishingImageResult Render(PublishingStorage storage, PublishingDocuments data, Room room, string captures, string destination, string font, PublishingTimingScope timing)
    {
        var result = new PublishingImageResult();
        var capture = Path.Combine(captures, $"{room.Id:D}.webp");
        if (!File.Exists(capture)) { timing.SkipReason = "No eligible frozen capture"; return result; }
        var actualFontHash = timing.Measure(PublishingMetric.Font, () => PublishingStorage.FileHash(font));
        if (actualFontHash != FontHash) throw new PublishingBlock($"Assets/Publishing/NotoSans-Bold.ttf differs from the font pinned by this application.\nExpected raw SHA-256: {FontHash}\nObserved raw SHA-256: {actualFontHash}\nRestore that asset from the matching application distribution before preparing again; do not substitute a host font.");
        // Existing eligible captures must decode. Never downgrade corruption to an unavailable notice.
        using var decode = timing.Segment(PublishingMetric.Decode);
        using var source = new MagickImage(capture);
        source.BackgroundColor = new MagickColor(22, 25, 31);
        source.Alpha(AlphaOption.Remove);
        source.ColorSpace = ColorSpace.sRGB;
        decode.Complete();
        using var geometryTime = timing.Segment(PublishingMetric.Geometry);
        var frames = new Dictionary<Guid, Frame>();
        var subs = data.SubroomsByRoom[room.Id].ToArray();
        foreach (var (s, i) in subs.Select((s, i) => (s, i)))
            if (s.EnableAnnotation && Finite(s.SceneUnitX, s.SceneUnitY, s.SceneUnitWidth, s.SceneUnitHeight) && s.SceneUnitWidth > 0 && s.SceneUnitHeight > 0 &&
                Finite(s.SceneUnitX + s.SceneUnitWidth, s.SceneUnitY + s.SceneUnitHeight))
                frames[s.Id] = new(s.Id, "S" + (i + 1).ToString(CultureInfo.InvariantCulture),
                    new(s.SceneUnitX!.Value, s.SceneUnitY!.Value, (s.SceneUnitX + s.SceneUnitWidth)!.Value, (s.SceneUnitY + s.SceneUnitHeight)!.Value));
        var traversal = new List<Marker>();
        foreach (var t in data.TransitionsByRoom[room.Id].Where(x => x.EnableAnnotation && Finite(x.AnnotationSceneUnitX, x.AnnotationSceneUnitY)))
            traversal.Add(new(Tone.Exit, [t.Id], new(t.AnnotationSceneUnitX!.Value, t.AnnotationSceneUnitY!.Value), t.Alias, [t.ResolvedSourceSubroomId]));
        var checks = new List<Marker>();
        foreach (var (c, i) in data.ChecksByRoom[room.Id].Select((c, i) => (c, i)))
            if (c.EnableAnnotation && Finite(c.AnnotationSceneUnitX, c.AnnotationSceneUnitY))
                checks.Add(new(CheckTone(c.LocationType), [c.Id], new(c.AnnotationSceneUnitX!.Value, c.AnnotationSceneUnitY!.Value),
                    (i + 1).ToString(CultureInfo.InvariantCulture), [c.ResolvedSubroomId]));
        var connections = data.ConnectionsByRoom[room.Id].ToArray();
        if (subs.Length > 0)
            foreach (var grouping in connections.GroupBy(x => x.Alias.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                var group = grouping.OrderBy(x => x.SortOrder).ThenBy(x => x.Id).ToArray(); var first = group[0];
                if (group.Length is < 1 or > 2 || first.Alias.Length is < 1 or > 3 ||
                    group.Any(x => !Same(x.FriendlyName, first.FriendlyName)) ||
                    connections.Where(x => Same(x.FriendlyName, first.FriendlyName)).Select(x => x.Alias.Trim().ToUpperInvariant()).Distinct().Count() != 1 ||
                    !Endpoint(first, true, first, true) || !Endpoint(first, false, first, false) ||
                    (group.Length == 2 && ((Endpoint(first, true, group[1], true) && Endpoint(first, false, group[1], false)) ||
                        !(Endpoint(first, true, group[1], false) && Endpoint(first, false, group[1], true)))) ||
                    !first.EnableAnnotation || !Finite(first.SceneUnitX, first.SceneUnitY)) continue;
                traversal.Add(new(group.Length == 1 ? Tone.OneWay : Tone.Reciprocal, group.Select(x => x.Id).ToArray(),
                    new(first.SceneUnitX!.Value, first.SceneUnitY!.Value), first.Alias,
                    group.SelectMany(x => new[] { x.ResolvedSourceSubroomId, x.ResolvedDestinationSubroomId }).Distinct().ToArray()));
            }
        var scene = new Bounds(room.SceneMinX, room.SceneMinY, room.SceneMaxX!.Value, room.SceneMaxY!.Value);
        var extent = scene;
        foreach (var frame in frames.Values) extent = extent.Include(frame.World);
        foreach (var marker in traversal.Concat(checks)) extent = extent.Include(Bounds.At(marker.At));
        if (!Finite(extent.Width, extent.Height) || extent.Width <= 0 || extent.Height <= 0)
            throw new PublishingBlock($"{PublishingDocuments.Title(room)} (room {room.Id:D}): annotation extent is not finite and positive.\nObserved span X: {extent.Width}; span Y: {extent.Height}\nInspect this room's scene bounds, subroom frames and annotation coordinates in the editor, then prepare again.");
        var grouped = GroupChecks(checks);
        var traversalThreads = ResolveThreads(traversal, frames);
        var checkThreads = ResolveThreads(grouped, frames);
        geometryTime.Complete();

        using var layoutTime = timing.Segment(PublishingMetric.Layout);
        var layout = new LabelLayout(room, font, timing);
        var views = PlanViews();
        var (view, connectionsLayout, checksLayout, split) = views;
        var zoom = split?.Panels;
        layoutTime.Complete();
        using (var canvas = NewCanvas(view.Width, view.Height))
        {
            var ordinarySize = CaptureCappedSize(view, scene, source, canvas);
            DrawCapture(canvas, source, scene, view, timing);
            using (var unmarked = canvas.Clone())
            {
                timing.Measure(PublishingMetric.SceneDraw, () => ConfigureOrdinaryPng(unmarked, ordinarySize));
                WriteVariant(unmarked, "scene", PublishingMetric.SceneEncode);
            }
            if (connectionsLayout.Frames.Length != 0)
            {
                using var frameTime = timing.Segment(PublishingMetric.SharedFrameDraw);
                DrawFrames(canvas, view, connectionsLayout.Frames);
                frameTime.Complete();
            }
            using (var connected = zoom is null ? canvas.Clone() : null)
            {
                var image = connected ?? canvas;
                using var drawing = timing.Segment(PublishingMetric.ConnectionsDraw);
                DrawAnnotations(image, view, connectionsLayout, traversalThreads, [], font, isChecks: false);
                ConfigureOrdinaryPng(image, ordinarySize);
                drawing.Complete();
                WriteVariant(image, "connections", PublishingMetric.ConnectionsEncode);
            }
            if (zoom is null)
            {
                using var drawing = timing.Segment(PublishingMetric.ChecksDraw);
                DrawAnnotations(canvas, view, checksLayout, checkThreads, [], font, isChecks: true);
                ConfigureOrdinaryPng(canvas, ordinarySize);
                drawing.Complete();
                WriteVariant(canvas, "checks", PublishingMetric.ChecksEncode);
            }
        }
        if (split is not null)
        {
            var panels = split.Panels;
            using var composite = NewCanvas(panels.Width, panels.Height);
            DrawPanel(panels.Overview, checksLayout, split.OverviewThreads, split.OverviewCues, 0, 0, panels.Detail.World);
            DrawPanel(panels.Detail, split.DetailLabels, split.DetailThreads, [], panels.DetailX, panels.DetailY, null);
            timing.Measure(PublishingMetric.ChecksDraw, () => ConfigurePng(composite));
            WriteVariant(composite, "checks", PublishingMetric.ChecksEncode);

            void DrawPanel(Panel panel, LabelPlan labels, Thread[] threads, Point[] cues, int x, int y, Bounds? detailBox)
            {
                using var image = NewCanvas(panel.Width, panel.Height);
                DrawCapture(image, source, scene, panel, timing);
                using var drawing = timing.Segment(PublishingMetric.ChecksDraw);
                DrawFrames(image, panel, labels.Frames);
                DrawDetailBox(image, panel, detailBox ?? panel.World, overview: detailBox is not null);
                DrawAnnotations(image, panel, labels, threads, cues, font, isChecks: true);
                composite.Composite(image, x * RasterScale, y * RasterScale, CompositeOperator.Over);
                drawing.Complete();
            }
        }
        var renderedLabels = connectionsLayout.Labels.Concat(checksLayout.Labels);
        if (split is not null) renderedLabels = renderedLabels.Concat(split.DetailLabels.Labels);
        foreach (var id in renderedLabels.SelectMany(l => l.Marker.Ids)) result.Annotated.Add(id);
        // Machine-facing geometry never passes through the decoder/encoder.
        var rawDestination = PublishingStorage.Resolve(destination, $"01-geometry/{room.Id:D}.webp");
        var raw = timing.Measure(PublishingMetric.RawRead, () => File.ReadAllBytes(capture));
        storage.AtomicGeneratedCandidate(rawDestination, raw);
        return result;

        (Panel, LabelPlan, LabelPlan, SplitChecks?) PlanViews()
        {
            var normal = Panel.Fit(extent, 800, 1100, 46);
            var detail = FindDetail(normal, grouped);
            var sampleable = false;
            foreach (var panel in new[] { normal, Panel.Fit(extent, 1200, 1450, 100, 420, 360),
                         Panel.Fit(extent, 1660, 1660, 160, 2048, 2048) })
            {
                if (!CanSample(scene, panel, source)) continue;
                sampleable = true;
                var connectionLabels = layout.TryPlace(panel, frames.Values, traversal);
                if (connectionLabels is null) continue;
                if (detail is not null)
                {
                    // Keep a useful detail if it fits at ordinary size or with a
                    // modest expansion; otherwise use a single-view reflow.
                    foreach (var panels in new[] { detail, detail.Expand() })
                    {
                        if (!CanSample(scene, panels.Overview, source) || !CanSample(scene, panels.Detail, source)) continue;
                        var crop = panels.Detail.World;
                        var zoomed = grouped.Where(m => crop.Contains(m.At));
                        var outside = grouped.Where(m => !crop.Contains(m.At));
                        var overviewThreads = checkThreads.Where(t => !crop.Contains(t.At) || !crop.Contains(t.End)).ToArray();
                        var cues = overviewThreads.Where(t => crop.Contains(t.At)).Select(t => t.At).Distinct().ToArray();
                        var overview = layout.TryPlace(panels.Overview, frames.Values, outside, cues);
                        if (overview is null) continue;
                        var detailLabels = layout.TryPlace(panels.Detail, frames.Values, zoomed, detail: true);
                        if (detailLabels is null) continue;
                        var detailThreads = checkThreads.Where(t => crop.Contains(t.At) && crop.Contains(t.End)).ToArray();
                        return (panel, connectionLabels, overview, new(panels, detailLabels, overviewThreads, detailThreads, cues));
                    }
                    detail = null; // Subsequent regular reflows won't change either detail panel.
                }
                var checkLabels = layout.TryPlace(panel, frames.Values, grouped);
                if (checkLabels is not null) return (panel, connectionLabels, checkLabels, null);
            }
            if (!sampleable)
                throw new PublishingBlock($"{PublishingDocuments.Title(room)} (room {room.Id:D}): the saved scene and annotation extents could not be aligned to the capture within the renderer's sampling range. Inspect the scene bounds and any distant annotations, then prepare again.");
            throw new PublishingBlock($"{PublishingDocuments.Title(room)} (room {room.Id:D}): no legible annotation layout fit within 4096 pixels per axis.\n" +
                $"Eligible labels before grouping: {frames.Count} subrooms, {traversal.Count} exits/connection groups, {checks.Count} checks. " +
                "Inspect this room's crowded or coincident annotations and unusually large extents. If the saved geometry and visibility are intentional, report the room to the application maintainer. No partial annotation layout can be published.");
        }

        static (uint Width, uint Height)? CaptureCappedSize(Panel view, Bounds scene, MagickImage source, IMagickImage<byte> canvas)
        {
            // Cap the projected artwork, not the surrounding canvas/padding.
            var rasterSpan = view.PixelsPerSpan * RasterScale;
            var artWidth = scene.Width / view.World.Span * rasterSpan;
            var artHeight = scene.Height / view.World.Span * rasterSpan;
            var scale = Math.Min(source.Width / artWidth, source.Height / artHeight);
            if (scale >= 1 || artWidth * scale < 1 || artHeight * scale < 1) return null;

            var width = CappedAxis(canvas.Width, artWidth, source.Width, scale);
            var height = CappedAxis(canvas.Height, artHeight, source.Height, scale);
            // If either axis has no valid neighboring raster size,
            // keep the original (including TrySample's existing one-pixel guard).
            return width == 0 || height == 0 ? null : (width, height);

            static uint CappedAxis(uint original, double artwork, uint capture, double scale)
            {
                var ideal = original * scale;
                var pixels = (uint)Math.Max(1, Math.Floor(ideal));
                if (artwork * pixels < original)
                    pixels = (uint)Math.Ceiling(ideal);

                var projected = artwork * pixels;
                return pixels <= original && projected >= original && projected <= (double)capture * original ? pixels : 0;
            }
        }

        static void ConfigureOrdinaryPng(IMagickImage<byte> canvas, (uint Width, uint Height)? size)
        {
            if (size is { } target)
            {
                canvas.FilterType = FilterType.Lanczos;
                // The common scale is already applied; use the exact rounded raster.
                canvas.Resize(new MagickGeometry(target.Width, target.Height) { IgnoreAspectRatio = true });
            }
            ConfigurePng(canvas);
        }

        static void ConfigurePng(IMagickImage<byte> canvas)
        {
            canvas.Strip(); canvas.Depth = 8; canvas.ColorType = ColorType.TrueColor; canvas.Format = MagickFormat.Png24;
            canvas.Settings.SetDefine(MagickFormat.Png, "exclude-chunks", "all");
            canvas.Settings.SetDefine(MagickFormat.Png, "compression-level", "9");
            canvas.Settings.SetDefine(MagickFormat.Png, "compression-filter", "5");
            canvas.Settings.SetDefine(MagickFormat.Png, "compression-strategy", "1");
        }

        void WriteVariant(IMagickImage<byte> canvas, string kind, PublishingMetric encodeMetric)
        {
            var path = "00-annotations/" + data.Paths[room.Id][..^3] + "-" + kind + ".png";
            // Preserve left-to-right evaluation: destination resolution precedes encoding.
            var destinationPath = PublishingStorage.Resolve(destination, path);
            var png = timing.Measure(encodeMetric, () => canvas.ToByteArray());
            storage.AtomicGeneratedCandidate(destinationPath, png);
            result.Paths[kind] = path;
        }
    }
}
