using ImageMagick;
using ImageMagick.Drawing;
using Silksong_Rando_Logic_Manager.Data;

namespace Silksong_Rando_Logic_Manager.Services.Publishing;

internal static partial class PublishingRenderer
{
    // Layout in page-scale units, rasterize at twice that size for crisp edges.
    private const int RasterScale = 2;
    private const double LineWidth = 1.65;
    private static readonly MagickColor Background = new("#171717");
    private static readonly MagickColor Edge = new("#101014");
    private static readonly MagickColor FrameOutline = new("#bfc5cf");
    private static readonly MagickColor NeutralLeader = new("#d6d9df");
    private static readonly MagickColor Yellow = new("#ffd700");
    private static readonly MagickColor Pink = new("#ff00cc");
    private static readonly MagickColor Amber = new("#ffc46b");

    private enum Tone { Frame, Exit, Reciprocal, OneWay, Item, Environment, Other, Spawner, Enemy }
    private sealed record Marker(Tone Tone, Guid[] Ids, Point At, string Text, Guid?[] Endpoints);
    private sealed record Frame(Guid Id, string Text, Bounds World);
    private readonly record struct Point(double X, double Y);
    private readonly record struct Bounds(double MinX, double MinY, double MaxX, double MaxY)
    {
        public double Width => MaxX - MinX;
        public double Height => MaxY - MinY;
        public double Span => Math.Max(Width, Height);
        public static Bounds At(Point p) => new(p.X, p.Y, p.X, p.Y);
        public static Bounds Around(Point p, double x, double y) => new(p.X - x, p.Y - y, p.X + x, p.Y + y);
        public Bounds Include(Bounds r) => new(Math.Min(MinX, r.MinX), Math.Min(MinY, r.MinY), Math.Max(MaxX, r.MaxX), Math.Max(MaxY, r.MaxY));
        public Bounds Intersect(Bounds r) => new(Math.Max(MinX, r.MinX), Math.Max(MinY, r.MinY), Math.Min(MaxX, r.MaxX), Math.Min(MaxY, r.MaxY));
        public bool Contains(Point p) => p.X >= MinX && p.X <= MaxX && p.Y >= MinY && p.Y <= MaxY;
        public bool Contains(Bounds b) => Contains(new Point(b.MinX, b.MinY)) && Contains(new Point(b.MaxX, b.MaxY));
        public bool Overlaps(Bounds b) => MinX <= b.MaxX && MaxX >= b.MinX && MinY <= b.MaxY && MaxY >= b.MinY;
        public Point Clamp(Point p) => new(Math.Clamp(p.X, MinX, MaxX), Math.Clamp(p.Y, MinY, MaxY));
    }

    private sealed record Panel(Bounds World, int Width, int Height, double PixelsPerSpan, double Left, double Top)
    {
        public static Panel Fit(Bounds world, int maxWidth, int maxHeight, int pad, int minWidth = 160, int minHeight = 112)
        {
            // Use normalized proportions rather than a pixels/world-unit multiplier,
            // which could overflow or underflow for finite but extreme geometry.
            var x = world.Width / world.Span;
            var y = world.Height / world.Span;
            var span = Math.Min(maxWidth / x, maxHeight / y);
            var width = Math.Max(minWidth, (int)Math.Ceiling(x * span) + 2 * pad);
            var height = Math.Max(minHeight, (int)Math.Ceiling(y * span) + 2 * pad);
            return new(world, width, height, span, (width - x * span) / 2, (height - y * span) / 2);
        }

        public Panel Expand(double factor) => this with
        {
            Width = (int)Math.Ceiling(Width * factor),
            Height = (int)Math.Ceiling(Height * factor),
            PixelsPerSpan = PixelsPerSpan * factor,
            Left = Left * factor,
            Top = Top * factor
        };

        public Point Project(Point p) => new(Left + (p.X - World.MinX) / World.Span * PixelsPerSpan,
            Top + (World.MaxY - p.Y) / World.Span * PixelsPerSpan);

        public Bounds Project(Bounds world)
        {
            var a = Project(new Point(world.MinX, world.MaxY));
            var b = Project(new Point(world.MaxX, world.MinY));
            return new(a.X, a.Y, b.X, b.Y);
        }
    }

    private static Tone CheckTone(string? type)
    {
        if (type == CheckLocationTypeCatalogue.Spawner) return Tone.Spawner;
        return CheckLocationTypeCatalogue.Definitions.FirstOrDefault(d => d.OutputValue == type)?.Group switch
        {
            "enemies" => Tone.Enemy,
            "environment" => Tone.Environment,
            "other" => Tone.Other,
            _ => Tone.Item
        };
    }

    // Only exactly equal source coordinates and the same palette category can share
    // one badge. Bound the width of an exceptional pile without dropping any numbers.
    private static Marker[] GroupChecks(List<Marker> checks) => checks.GroupBy(m => (m.At, m.Tone))
        .SelectMany(g => g.Chunk(4).Select(rows => new Marker(g.Key.Tone, rows.SelectMany(m => m.Ids).ToArray(),
            g.Key.At, string.Join("/", rows.Select(m => m.Text)), rows.SelectMany(m => m.Endpoints).Distinct().ToArray())))
        .ToArray();

    private sealed record DetailPlan(Panel Overview, Panel Detail, int DetailX, int DetailY)
    {
        public int Width => Math.Max(Overview.Width, DetailX + Detail.Width);
        public int Height => Math.Max(Overview.Height, DetailY + Detail.Height);
        public DetailPlan Expand()
        {
            var overview = Overview.Expand(1.35);
            return new(overview, Detail.Expand(1.35), DetailX == 0 ? 0 : overview.Width, DetailY == 0 ? 0 : overview.Height);
        }
    }

    private readonly record struct Thread(Point At, Point End, bool IsOneWay);
    private sealed record SplitChecks(DetailPlan Panels, LabelPlan DetailLabels, Thread[] OverviewThreads, Thread[] DetailThreads, Point[] OverviewCues);

    private static Thread[] ResolveThreads(IEnumerable<Marker> markers, Dictionary<Guid, Frame> frames)
    {
        // Work against actual annotation-enabled world frames before splitting
        // the view. Clamping an exterior marker to this rectangle gives its
        // nearest true border point, including corners and collapsed edges.
        return markers.SelectMany(marker => marker.Endpoints.OfType<Guid>()
            .Where(id => frames.TryGetValue(id, out var frame) && !frame.World.Contains(marker.At))
            .Select(id => new Thread(marker.At, frames[id].World.Clamp(marker.At), marker.Tone == Tone.OneWay))).Distinct().ToArray();
    }

    private static DetailPlan? FindDetail(Panel regular, Marker[] checks)
    {
        const int minimum = 48;
        if (checks.Length < minimum) return null;
        var points = checks.Select(m => m.At).Distinct().ToArray();
        if (points.Length < minimum) return null;
        var cells = new HashSet<(int, int)>();
        foreach (var point in points.Select(regular.Project))
            cells.Add(((int)(point.X / 27), (int)(point.Y / 20)));
        if (points.Length - cells.Count < points.Length / 5) return null;

        // Test the full cluster plus one dominant band per axis. Two sorted
        // passes and at most four boxes; no search over arbitrary subsets.
        var xBand = DominantBand(points.Select(p => p.X), regular.World.Width);
        var yBand = DominantBand(points.Select(p => p.Y), regular.World.Height);
        Point[][] candidates = [points,
            points.Where(p => xBand.Low <= p.X && p.X <= xBand.High).ToArray(),
            points.Where(p => yBand.Low <= p.Y && p.Y <= yBand.High).ToArray(),
            points.Where(p => xBand.Low <= p.X && p.X <= xBand.High && yBand.Low <= p.Y && p.Y <= yBand.High).ToArray()];
        DetailPlan? best = null;
        var bestGain = 1.5;
        foreach (var band in candidates)
        {
            if (band.Length < minimum || band.Length < points.Length * .8) continue;
            var box = band.Select(Bounds.At).Aggregate((a, b) => a.Include(b));
            var padX = Math.Max(box.Width * .12, box.Span * .06);
            var padY = Math.Max(box.Height * .12, box.Span * .06);
            var extent = regular.World;
            box = new(box.MinX - Math.Min(padX, (box.MinX - extent.MinX) / 2),
                box.MinY - Math.Min(padY, (box.MinY - extent.MinY) / 2),
                box.MaxX + Math.Min(padX, (extent.MaxX - box.MaxX) / 2),
                box.MaxY + Math.Min(padY, (extent.MaxY - box.MaxY) / 2));
            if (box.Width <= 0 || box.Height <= 0) continue;
            var sideOverview = Panel.Fit(extent, 200, 890, 20);
            var sideDetail = Panel.Fit(box, 620, 920, 36);
            var topOverview = Panel.Fit(extent, 820, 165, 20);
            var bottomDetail = Panel.Fit(box, 820, 730, 36);
            Consider(new(sideOverview, sideDetail, sideOverview.Width, 0));
            Consider(new(topOverview, bottomDetail, 0, topOverview.Height));
        }
        return best;

        void Consider(DetailPlan candidate)
        {
            var gain = candidate.Detail.PixelsPerSpan / regular.PixelsPerSpan * (regular.World.Span / candidate.Detail.World.Span);
            if (gain <= bestGain) return;
            bestGain = gain;
            best = candidate;
        }

        static (double Low, double High) DominantBand(IEnumerable<double> coordinates, double span)
        {
            var sorted = coordinates.Order().ToArray();
            var trim = sorted.Length / 10;
            var start = 0;
            var end = sorted.Length - 1;
            var leftGap = span * .10;
            var rightGap = leftGap;
            for (var i = 1; i <= trim; i++)
            {
                var leading = sorted[i] - sorted[i - 1];
                if (leading > leftGap) { start = i; leftGap = leading; }
                var trailing = sorted[^i] - sorted[^(i + 1)];
                if (trailing > rightGap) { end = sorted.Length - i - 1; rightGap = trailing; }
            }
            return (sorted[start], sorted[end]);
        }
    }

    private sealed record Label(Marker Marker, Point Anchor, Point Center, Bounds Box, double FontSize, Metrics Text);
    private readonly record struct Metrics(double Width, double Ascent, double Descent);
    private sealed record LabelPlan(Frame[] Frames, List<Label> Labels);

    private sealed class LabelLayout(Room room, string font, PublishingTimingScope timing)
    {
        private static readonly Point[] Directions = Enumerable.Range(0, 16)
            .Select(i => new Point(Math.Cos(i * Math.PI / 8), Math.Sin(i * Math.PI / 8))).ToArray();
        private readonly Dictionary<(string, double), Metrics> metrics = [];

        public LabelPlan? TryPlace(Panel panel, IEnumerable<Frame> allFrames, IEnumerable<Marker> markers,
            Point[]? cues = null, bool detail = false)
        {
            var frames = allFrames.Where(f => HasVisibleEdge(f.World, panel.World)).ToArray();
            var entries = markers.ToArray();
            var points = entries.GroupBy(m => m.At).ToDictionary(g => g.Key, g => g.Count());
            foreach (var fontSize in detail ? new[] { 13, 12, 11 } : new[] { 14, 12, 11 })
            {
                timing.Attempts = (timing.Attempts ?? 0) + 1;
                var occupied = new LabelGrid();
                foreach (var at in points.Keys) occupied.Add(Bounds.Around(panel.Project(at), 4, 4), at);
                if (cues is not null)
                    foreach (var at in cues) occupied.Add(Bounds.Around(panel.Project(at), 4, 4), at);
                var labels = new List<Label>(entries.Length + frames.Length);
                var fit = true;
                foreach (var frame in frames)
                {
                    var clipped = panel.Project(frame.World.Intersect(panel.World));
                    if (!Add(new(Tone.Frame, [frame.Id], default, frame.Text, []), clipped)) { fit = false; break; }
                }
                if (!fit) continue;
                foreach (var marker in entries)
                    if (!Add(marker, null)) { fit = false; break; }
                if (fit) return new(frames, labels);

                bool Add(Marker marker, Bounds? frame)
                {
                    timing.Labels = (timing.Labels ?? 0) + 1;
                    var size = (double)(frame is null ? fontSize : Math.Min(12, fontSize));
                    var text = Measure(marker, size);
                    if (text.Width > panel.Width - 24)
                    {
                        size *= (panel.Width - 24) / text.Width * .96;
                        if (size < 11) return false;
                        text = Measure(marker, size);
                    }
                    var halfWidth = Math.Max(10, (text.Width + 10) / 2);
                    var halfHeight = (text.Ascent - text.Descent + 5) / 2;
                    var allowed = new Bounds(halfWidth + 5, halfHeight + 5, panel.Width - halfWidth - 5, panel.Height - halfHeight - 5);
                    if (allowed.Width < 0 || allowed.Height < 0) return false;
                    var anchor = frame is { } r ? new Point(r.MinX + halfWidth + 4, r.MinY + halfHeight + 4) : panel.Project(marker.At);
                    var center = allowed.Clamp(anchor);
                    var bestCost = double.PositiveInfinity;
                    var checkedCandidates = 0;
                    var sharedPoint = frame is null && points[marker.At] > 1;
                    Try(center);
                    if (frame is { } f && bestCost != 0)
                        foreach (var y in new[] { f.MinY + halfHeight + 4, f.MaxY - halfHeight - 4 })
                            foreach (var x in new[] { f.MinX + halfWidth + 4, f.MaxX - halfWidth - 4 })
                                Try(allowed.Clamp(new(x, y)));
                    for (var distance = 12; distance <= 192 && distance <= bestCost; distance += 6)
                        foreach (var direction in Directions)
                            Try(allowed.Clamp(new(anchor.X + distance * direction.X, anchor.Y + distance * direction.Y)));

                    // Escape a jammed neighborhood by reflowing on the remaining
                    // panel. No occupied rectangle is ever a valid fallback.
                    if (double.IsPositiveInfinity(bestCost))
                    {
                        var columns = Math.Max(1, (int)Math.Ceiling(allowed.Width / 8));
                        var rows = Math.Max(1, (int)Math.Ceiling(allowed.Height / 8));
                        for (var row = 0; row <= rows; row++)
                            for (var col = 0; col <= columns; col++)
                                Try(new(allowed.MinX + allowed.Width * col / columns, allowed.MinY + allowed.Height * row / rows),
                                    preferClearLeader: false);
                    }
                    timing.Candidates = (timing.Candidates ?? 0) + checkedCandidates;
                    if (double.IsPositiveInfinity(bestCost)) return false;
                    var box = Bounds.Around(center, halfWidth, halfHeight);
                    occupied.Add(box);
                    // Index local leaders for path preferences only. A long
                    // reflow leader still draws, but doesn't fill spatial cells
                    // across the whole canvas or affect badge admission.
                    if (frame is null && !box.Contains(anchor) && double.Hypot(center.X - anchor.X, center.Y - anchor.Y) <= 192)
                        occupied.AddLeader(anchor, box.Clamp(anchor));
                    labels.Add(new(marker, anchor, center, box, size, text));
                    return true;

                    void Try(Point candidate, bool preferClearLeader = true)
                    {
                        var distance = double.Hypot(candidate.X - anchor.X, candidate.Y - anchor.Y);
                        if (distance >= bestCost) return;
                        // An offset badge must leave enough clear space for its
                        // actual anchor point and the beginning of its leader.
                        if (frame is null && (candidate != anchor || sharedPoint) &&
                            Bounds.Around(candidate, halfWidth + 5, halfHeight + 5).Contains(anchor)) return;
                        checkedCandidates++;
                        var box = Bounds.Around(candidate, halfWidth + 5, halfHeight + 5);
                        if (occupied.Blocked(box, sharedPoint || frame is not null ? null : marker.At)) return;
                        var cost = distance;
                        if (frame is not null)
                        {
                            if (!frame.Value.Contains(box)) cost += 28;
                        }
                        else if (candidate != anchor && preferClearLeader)
                        {
                            cost += occupied.LeaderPenalty(anchor, Bounds.Around(candidate, halfWidth, halfHeight), box);
                        }
                        if (cost < bestCost)
                        {
                            center = candidate; bestCost = cost;
                        }
                    }
                }
            }
            return null;
        }

        private Metrics Measure(Marker marker, double size)
        {
            var text = marker.Text;
            if (text.Length == 0) return new(0, size * .8, -size * .2);
            if (metrics.TryGetValue((text, size), out var measured)) return measured;
            // Measure the exact emitted point size, then return page-unit metrics
            // to the collision layout (including raster-size font hinting).
            var native = timing.Measure(PublishingMetric.FontMetrics, () => new Drawables().Font(font).FontPointSize(Raster(size)).FontTypeMetrics(text))
                ?? throw new PublishingBlock($"{PublishingDocuments.Title(room)} (room {room.Id:D}): the pinned font returned no metrics for record {marker.Ids[0]:D}. Check the matching application's Assets/Publishing/NotoSans-Bold.ttf and native rendering dependencies before preparing again.");
            measured = new(native.TextWidth / RasterScale, native.Ascent / RasterScale, native.Descent / RasterScale);
            metrics.Add((text, size), measured);
            return measured;
        }
    }

    // A sparse spatial index in page units. Enumerate each intersecting entry
    // once, in insertion order within its first shared cell.
    private sealed class LabelGrid
    {
        private readonly record struct Occupant(Bounds Box, Point? Anchor, Point A, Point B, bool Leader);
        private readonly Dictionary<(int, int), List<Occupant>> cells = [];
        private static int Cell(double value) => (int)Math.Floor(value / 32);

        public void Add(Bounds box, Point? anchor = null) => Add(new Occupant(box, anchor, default, default, false));
        public void AddLeader(Point a, Point b) => Add(new Occupant(Bounds.At(a).Include(Bounds.At(b)), null, a, b, true));

        private void Add(Occupant entry)
        {
            var box = entry.Box;
            for (var y = Cell(box.MinY); y <= Cell(box.MaxY); y++)
                for (var x = Cell(box.MinX); x <= Cell(box.MaxX); x++)
                {
                    if (!cells.TryGetValue((x, y), out var cell)) cells[(x, y)] = cell = [];
                    cell.Add(entry);
                }
        }

        public bool Blocked(Bounds box, Point? ownAnchor)
        {
            foreach (var entry in In(box))
                if (!entry.Leader && (entry.Anchor is null || entry.Anchor != ownAnchor)) return true;
            return false;
        }

        public int LeaderPenalty(Point a, Bounds label, Bounds padded)
        {
            var b = label.Clamp(a);
            if (a == b) return 0;
            var penalty = 0;
            foreach (var o in In(padded.Include(Bounds.At(a))))
            {
                if (o.Leader)
                {
                    if (Hits(o.A, o.B, padded)) penalty += 54;
                    else if (Crosses(a, b, o.A, o.B)) penalty += 20;
                }
                else if (o.Anchor is null && Hits(a, b, o.Box)) penalty += 54;
                if (penalty >= 108) break;
            }
            return penalty;
        }

        private IEnumerable<Occupant> In(Bounds box)
        {
            for (var y = Cell(box.MinY); y <= Cell(box.MaxY); y++)
                for (var x = Cell(box.MinX); x <= Cell(box.MaxX); x++)
                    if (cells.TryGetValue((x, y), out var cell))
                        foreach (var entry in cell)
                            if (entry.Box.Overlaps(box) && x == Cell(Math.Max(box.MinX, entry.Box.MinX)) &&
                                y == Cell(Math.Max(box.MinY, entry.Box.MinY))) yield return entry;
        }

        private static bool Hits(Point a, Point b, Bounds box) =>
            box.Contains(a) || box.Contains(b) ||
            Crosses(a, b, new(box.MinX, box.MinY), new(box.MaxX, box.MinY)) ||
            Crosses(a, b, new(box.MinX, box.MaxY), new(box.MaxX, box.MaxY)) ||
            Crosses(a, b, new(box.MinX, box.MinY), new(box.MinX, box.MaxY)) ||
            Crosses(a, b, new(box.MaxX, box.MinY), new(box.MaxX, box.MaxY));

        private static bool Crosses(Point a, Point b, Point c, Point d) =>
            Side(a, b, c) * Side(a, b, d) < 0 && Side(c, d, a) * Side(c, d, b) < 0;

        private static double Side(Point a, Point b, Point p) => (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
    }

    private static MagickImage NewCanvas(int width, int height)
    {
        if (width <= 0 || height <= 0 || Math.Max(width, height) > 4096 / RasterScale)
            throw new PublishingBlock("Published annotation layout exceeded the 4096-pixel per-axis limit. Report the room and renderer version to the application maintainer.");
        return new(Background, (uint)(width * RasterScale), (uint)(height * RasterScale));
    }

    private readonly record struct CaptureSample(int Left, int Top, int Width, int Height, double Sx, double Sy, double Tx, double Ty);

    private static bool CanSample(Bounds scene, Panel panel, MagickImage source) => TrySample(scene, panel, source, out _);

    private static bool TrySample(Bounds scene, Panel panel, MagickImage source, out CaptureSample sample)
    {
        sample = default;
        var world = panel.World.Intersect(scene);
        if (world.Width <= 0 || world.Height <= 0) return true;
        var pixels = panel.Project(world);
        var l = pixels.MinX * RasterScale;
        var t = pixels.MinY * RasterScale;
        var r = pixels.MaxX * RasterScale;
        var b = pixels.MaxY * RasterScale;
        // ImageMagick 7.1.2-29 DistortImage samples at viewport origin +
        // (i + .5, j + .5). Select the destination centers in the half-open
        // intersection; rounding selects pixels, never rescales the artwork.
        var left = FirstCenter(l);
        var top = FirstCenter(t);
        var width = FirstCenter(r) - left;
        var height = FirstCenter(b) - top;

        var rasterSpan = panel.PixelsPerSpan * RasterScale;
        var sx = scene.Width / panel.World.Span * rasterSpan / source.Width;
        var sy = scene.Height / panel.World.Span * rasterSpan / source.Height;
        var sourceX = (world.MinX - scene.MinX) / scene.Width * source.Width;
        var sourceY = (scene.MaxY - world.MaxY) / scene.Height * source.Height;
        // A positive band can fall between two destination centers. Keep a
        // one-pixel strip at its nearest center (ties choose the higher index).
        // On that axis alone, align the chosen center to the source band's
        // midpoint. Leave the affine slope and the other axis unchanged.
        if (width == 0)
        {
            left = Math.Clamp((int)Math.Floor(l + (r - l) / 2), 0, panel.Width * RasterScale - 1);
            width = 1;
            l = left + .5;
            sourceX += world.Width / scene.Width * source.Width / 2;
        }
        if (height == 0)
        {
            top = Math.Clamp((int)Math.Floor(t + (b - t) / 2), 0, panel.Height * RasterScale - 1);
            height = 1;
            t = top + .5;
            sourceY += world.Height / scene.Height * source.Height / 2;
        }
        var tx = Math.FusedMultiplyAdd(-sx, sourceX, l);
        var ty = Math.FusedMultiplyAdd(-sy, sourceY, t);
        // Native AffineProjection pulls with a reciprocal clamped at 1e-12.
        // Also reject wildly magnified transforms before integer pixel precision
        // is lost through cancellation. Such a detail is not useful; try a
        // smaller projection instead of stretching a quantized source crop.
        const double maxProjection = 1L << 36;
        if (!Finite(sx, sy, tx, ty) || sx <= 0 || sy <= 0 || sx * sy < 1e-12 ||
            sx * source.Width > maxProjection || sy * source.Height > maxProjection) return false;
        sample = new(left, top, width, height, sx, sy, tx, ty);
        return true;

        static int FirstCenter(double edge) => (int)Math.Ceiling(edge - .5);
    }

    private static void DrawCapture(IMagickImage<byte> canvas, MagickImage source, Bounds scene, Panel panel, PublishingTimingScope timing)
    {
        if (!TrySample(scene, panel, source, out var viewport))
            throw new InvalidOperationException("A published annotation panel bypassed capture projection validation.");
        if (viewport.Width == 0 || viewport.Height == 0) return;
        using var sample = source.Clone();
        timing.Measure(PublishingMetric.Resize, () =>
        {
            sample.ResetPage();
            sample.FilterType = FilterType.Lanczos;
            sample.VirtualPixelMethod = VirtualPixelMethod.Edge;
            // Source pixel edges 0..W/H map to the actual scene bounds. The
            // destination is a bounded viewport, not a resized full-scene image.
            sample.Distort(new DistortSettings(DistortMethod.AffineProjection)
            {
                Bestfit = false,
                Viewport = new MagickGeometry(viewport.Left, viewport.Top, (uint)viewport.Width, (uint)viewport.Height)
            }, viewport.Sx, 0, 0, viewport.Sy, viewport.Tx, viewport.Ty);
            sample.ResetPage(); // Composite the crop using its explicit offset once.
        });
        timing.Measure(PublishingMetric.SharedBackgroundDraw,
            () => canvas.Composite(sample, viewport.Left, viewport.Top, CompositeOperator.Over));
    }

    private static bool HasVisibleEdge(Bounds frame, Bounds view) => frame.Overlaps(view) &&
        (frame.MinX >= view.MinX || frame.MaxX <= view.MaxX || frame.MinY >= view.MinY || frame.MaxY <= view.MaxY);

    // DrawAffine updates both native drawing state and the MVG command stream.
    // Emit absolute raster lengths on an untransformed wand instead.
    private static double Raster(double pageUnits) => pageUnits * RasterScale;
    private static IDrawables<byte> Drawing() => new Drawables().FillColor(MagickColors.Transparent);

    private static void DrawFrames(IMagickImage<byte> canvas, Panel panel, Frame[] frames)
    {
        if (frames.Length == 0) return;
        var draw = Drawing();
        foreach (var f in frames)
        {
            var view = panel.World;
            var world = f.World;
            var box = panel.Project(world.Intersect(view));
            if (view.Contains(world) && box.Width >= 4 && box.Height >= 4)
                Outline(draw, box, FrameOutline, 2);
            else
            {
                // Clip the original edges, not the rectangle: never draw an
                // invented frame border along the crop boundary.
                if (world.MaxY <= view.MaxY) Line(draw, new(box.MinX, box.MinY), new(box.MaxX, box.MinY), FrameOutline);
                if (world.MinY >= view.MinY) Line(draw, new(box.MinX, box.MaxY), new(box.MaxX, box.MaxY), FrameOutline);
                if (world.MinX >= view.MinX) Line(draw, new(box.MinX, box.MinY), new(box.MinX, box.MaxY), FrameOutline);
                if (world.MaxX <= view.MaxX) Line(draw, new(box.MaxX, box.MinY), new(box.MaxX, box.MaxY), FrameOutline);
            }
        }
        draw.Draw(canvas);
    }

    private static void DrawDetailBox(IMagickImage<byte> canvas, Panel panel, Bounds box, bool overview)
    {
        var draw = Drawing();
        Outline(draw, panel.Project(box), overview ? Yellow : new MagickColor("#666975"), 0);
        draw.Draw(canvas);
    }

    private static void Outline(IDrawables<byte> draw, Bounds b, MagickColor color, double radius)
    {
        draw.FillColor(MagickColors.Transparent).StrokeColor(Edge).StrokeWidth(Raster(LineWidth + 2));
        Rectangle();
        draw.StrokeColor(color).StrokeWidth(Raster(LineWidth));
        Rectangle();
        void Rectangle()
        {
            if (radius == 0) draw.Rectangle(Raster(b.MinX), Raster(b.MinY), Raster(b.MaxX), Raster(b.MaxY));
            else RoundRectangle(draw, b, radius);
        }
    }

    private static void RoundRectangle(IDrawables<byte> draw, Bounds b, double radius) =>
        draw.RoundRectangle(Raster(b.MinX), Raster(b.MinY), Raster(b.MaxX), Raster(b.MaxY), Raster(radius), Raster(radius));

    private static void Circle(IDrawables<byte> draw, Point center, double radius) =>
        draw.Ellipse(Raster(center.X), Raster(center.Y), Raster(radius), Raster(radius), 0, 360);

    private static void Line(IDrawables<byte> draw, Point a, Point b, MagickColor color, bool dashed = false)
    {
        draw.StrokeColor(Edge).StrokeWidth(Raster(LineWidth + 2)).Line(Raster(a.X), Raster(a.Y), Raster(b.X), Raster(b.Y));
        if (dashed) draw.StrokeDashArray([Raster(5), Raster(4)]);
        draw.StrokeColor(color).StrokeWidth(Raster(LineWidth)).Line(Raster(a.X), Raster(a.Y), Raster(b.X), Raster(b.Y));
        if (dashed) draw.StrokeDashArray(Array.Empty<double>());
    }

    private static void DrawAnnotations(IMagickImage<byte> canvas, Panel panel, LabelPlan plan,
        Thread[] threads, Point[] cues, string font, bool isChecks)
    {
        if (plan.Labels.Count == 0 && threads.Length == 0) return;
        var draw = Drawing();
        var displaced = plan.Labels.Where(l => l.Marker.Tone != Tone.Frame && !l.Box.Contains(l.Anchor)).ToArray();
        foreach (var thread in threads)
        {
            var color = isChecks ? Amber : thread.IsOneWay ? Pink : Yellow;
            Line(draw, panel.Project(thread.At), panel.Project(thread.End), color, dashed: true);
        }
        foreach (var cue in cues)
        {
            draw.StrokeWidth(Raster(1.4)).StrokeColor(Edge).FillColor(Amber);
            Circle(draw, panel.Project(cue), 2.5);
        }
        foreach (var label in displaced) Line(draw, label.Anchor, label.Box.Clamp(label.Anchor), NeutralLeader);
        foreach (var group in displaced.GroupBy(l => l.Marker.At))
        {
            var label = group.First();
            var (fill, stroke, _) = Palette(label.Marker.Tone);
            if (group.Any(l => l.Marker.Tone != label.Marker.Tone)) fill = stroke = FrameOutline;
            draw.StrokeWidth(Raster(1)).StrokeColor(Edge).FillColor(Edge);
            Circle(draw, label.Anchor, 4);
            draw.StrokeColor(stroke).FillColor(fill);
            Circle(draw, label.Anchor, 2.5);
        }
        foreach (var label in plan.Labels)
        {
            var b = label.Box;
            var (fill, stroke, ink) = Palette(label.Marker.Tone);
            draw.StrokeColor(Edge).StrokeWidth(Raster(3.6)).FillColor(Edge);
            RoundRectangle(draw, b, 4);
            draw.StrokeColor(stroke).StrokeWidth(Raster(1)).FillColor(fill);
            RoundRectangle(draw, b, 4);
            if (label.Marker.Text.Length != 0)
                draw.StrokeColor(MagickColors.Transparent).FillColor(ink).Font(font).FontPointSize(Raster(label.FontSize))
                    .Text(Raster(label.Center.X - label.Text.Width / 2),
                        Raster(label.Center.Y + (label.Text.Ascent + label.Text.Descent) / 2), label.Marker.Text);
        }
        draw.Draw(canvas);
    }

    // Live Room Scene fills (app.css); badge outlines and ink follow the approved
    // static-image mockups, with dark text on the light fills.
    private static (MagickColor Fill, MagickColor Stroke, MagickColor Ink) Palette(Tone tone) => tone switch
    {
        Tone.Frame => (new("#252830"), FrameOutline, new("#f8f9fa")),
        Tone.Exit => (new("#c54c1a"), new("#ffd8bc"), new("#f8f9fa")),
        Tone.Reciprocal => (new("#7044be"), new("#e2d9f3"), new("#f8f9fa")),
        Tone.OneWay => (new("#aa3276"), new("#ffd0e7"), new("#f8f9fa")),
        Tone.Enemy => (new("#842029"), new("#ffc1c5"), new("#f8f9fa")),
        Tone.Environment => (new("#42bd78"), new("#c7ffde"), new("#14251b")),
        Tone.Other => (new("#b8a9ff"), new("#ece5ff"), new("#251b42")),
        Tone.Spawner => (new("#ef8f36"), new("#ffe0ba"), new("#351e13")),
        _ => (new("#0dcaf0"), new("#d9f7ff"), new("#11212a"))
    };
}
