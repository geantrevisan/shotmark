using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;

namespace ShotMark.Core
{
    /// <summary>
    /// The base image and its visible layers, bottom to top. The canvas, the export and the previews all draw
    /// through <see cref="DrawAll"/>, so effects that depend on other layers look the same everywhere.
    /// </summary>
    public sealed class RenderContext
    {
        public RenderContext(Bitmap image, IEnumerable<Annotation> layers)
        {
            BaseImage = image;
            Layers = layers.Where(a => a.Visible).ToList();
            Spotlights = Layers.OfType<SpotlightAnnotation>().ToList();
        }

        public Bitmap BaseImage { get; }

        public IReadOnlyList<Annotation> Layers { get; }

        /// <summary>All visible spotlights: they share one dimming layer, drawn by the lowest of them.</summary>
        public IReadOnlyList<SpotlightAnnotation> Spotlights { get; }

        public Rect ImageRect => new Rect(0, 0, BaseImage.PixelSize.Width, BaseImage.PixelSize.Height);

        /// <summary>Draws the base image and every visible layer.</summary>
        public void DrawAll(DrawingContext dc)
        {
            dc.DrawImage(BaseImage, ImageRect);
            foreach (var a in Layers) a.Draw(dc, this);
        }

        /// <summary>
        /// What a lens shows: the image and the layers below it. Layers that hide or blur something are drawn even
        /// when they sit above the lens, which could otherwise show enlarged what they cover. Other lenses are skipped.
        /// </summary>
        /// <param name="shown">The part of the image the lens shows.</param>
        internal void DrawUnderLens(DrawingContext dc, MagnifyAnnotation lens, Rect shown)
        {
            // Enlarging blends neighbouring pixels: what is hidden must be gone from the image before that, or a line
            // of it would show around the layer that hides it. The image itself is then not drawn: it would show
            // through where it is transparent.
            var covers = Layers.Where(a => a.GetCover() is Rect r && r.Intersects(shown)).ToList();
            var area = Geo.ToPixelRect(shown.Inflate(2).Intersect(ImageRect));
            if (covers.Count > 0 && area.Width > 0 && area.Height > 0)
            {
                using var covered = RenderWith(covers, area);
                dc.DrawImage(covered, Geo.ToRect(area));
            }
            else
            {
                dc.DrawImage(BaseImage, ImageRect);
            }
            bool below = true;
            foreach (var a in Layers)
            {
                if (ReferenceEquals(a, lens)) below = false;
                else if (!(a is MagnifyAnnotation) && (below || a is BlurAnnotation || a.GetCover() != null)) a.Draw(dc, this);
            }
        }

        /// <summary>Part of the image, at its real size, with only the given layers.</summary>
        internal RenderTargetBitmap RenderWith(IEnumerable<Annotation> layers, PixelRect area)
        {
            var result = new RenderTargetBitmap(area.Size, ImageUtil.Dpi);
            using (var dc = result.CreateDrawingContext())
            using (dc.PushTransform(Matrix.CreateTranslation(-area.X, -area.Y)))
            {
                dc.DrawImage(BaseImage, ImageRect);
                foreach (var a in layers) a.Draw(dc, this);
            }
            return result;
        }
    }

    /// <summary>A serializable 2D point (Avalonia.Point does not round-trip cleanly through JSON).</summary>
    [JsonConverter(typeof(PtConverter))]
    public sealed class Pt
    {
        public Pt() { }
        public Pt(double x, double y) { X = x; Y = y; }
        public double X { get; set; }
        public double Y { get; set; }
        public Point ToPoint() => new Point(X, Y);
    }

    /// <summary>
    /// Same {"x", "y"} object as always, with 2 decimals: a long pen stroke is thousands of points, and moving it
    /// turned each one into 30 digits in every undo step and in the file.
    /// </summary>
    public sealed class PtConverter : JsonConverter<Pt>
    {
        public override Pt Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
            var p = new Pt();
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                bool x = reader.ValueTextEquals("x"), y = reader.ValueTextEquals("y");
                reader.Read();
                if (x) p.X = reader.GetDouble();
                else if (y) p.Y = reader.GetDouble();
                else reader.Skip();
            }
            return p;
        }

        public override void Write(Utf8JsonWriter writer, Pt value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteNumber("x", Math.Round(value.X, 2));
            writer.WriteNumber("y", Math.Round(value.Y, 2));
            writer.WriteEndObject();
        }
    }

    [JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
    [JsonDerivedType(typeof(ArrowAnnotation), "arrow")]
    [JsonDerivedType(typeof(LineAnnotation), "line")]
    [JsonDerivedType(typeof(RectangleAnnotation), "rect")]
    [JsonDerivedType(typeof(EllipseAnnotation), "ellipse")]
    [JsonDerivedType(typeof(PixelateAnnotation), "pixelate")]
    [JsonDerivedType(typeof(FreehandAnnotation), "freehand")]
    [JsonDerivedType(typeof(TextAnnotation), "text")]
    [JsonDerivedType(typeof(StepAnnotation), "step")]
    [JsonDerivedType(typeof(BlurAnnotation), "blur")]
    [JsonDerivedType(typeof(SpotlightAnnotation), "spotlight")]
    [JsonDerivedType(typeof(MagnifyAnnotation), "magnify")]
    [JsonDerivedType(typeof(StampAnnotation), "stamp")]
    [JsonDerivedType(typeof(RedactAnnotation), "redact")]
    public abstract class Annotation
    {
        public string ColorHex { get; set; } = "#FFE53935";
        public double Thickness { get; set; } = 4;

        /// <summary>Layer visibility (hidden layers are not drawn nor exported).</summary>
        public bool Visible { get; set; } = true;

        /// <summary>Locked layers cannot be picked or moved on the canvas.</summary>
        public bool Locked { get; set; }

        /// <summary>Optional user-given layer name.</summary>
        public string? Name { get; set; }

        /// <summary>Layer opacity, 0.05 – 1.</summary>
        public double Opacity { get; set; } = 1.0;

        /// <summary>Dashed outline (lines, arrows, rectangles, ellipses).</summary>
        public bool Dashed { get; set; }

        /// <summary>Points the user can drag to reshape the layer (empty = move only).</summary>
        public virtual Point[] GetHandles() => Array.Empty<Point>();

        /// <summary>Moves handle <paramref name="index"/> (from <see cref="GetHandles"/>) to <paramref name="p"/>.</summary>
        public virtual void DragHandle(int index, Point p) { }

        /// <summary>Called when a handle drag ends (e.g. to normalise rectangles).</summary>
        public virtual void EndHandleDrag() { }

        private static readonly ImmutableDashStyle DashPattern = new ImmutableDashStyle(new double[] { 2.2, 1.6 }, 0);

        /// <summary>Stroke pen honouring <see cref="Dashed"/>.</summary>
        protected IPen StrokePen(double thickness, PenLineCap cap = PenLineCap.Round, PenLineJoin join = PenLineJoin.Round)
        {
            // Dashes have round ends (a pen has one cap for everything here, so a dashed line ends round too).
            return Dashed
                ? new ImmutablePen(ColorUtil.Brush(StrokeColor), thickness, DashPattern, PenLineCap.Round, join)
                : new ImmutablePen(ColorUtil.Brush(StrokeColor), thickness, null, cap, join);
        }

        /// <summary>
        /// Layers that must hide what is below ignore <see cref="Opacity"/> (whatever a file or a slider says):
        /// a translucent mosaic leaves the data readable.
        /// </summary>
        [JsonIgnore] public virtual bool AlwaysOpaque => false;

        /// <summary>The opacity the layer is drawn with.</summary>
        protected virtual double DrawOpacity => AlwaysOpaque ? 1.0 : Math.Max(0.05, Math.Min(1, Opacity));

        /// <summary>
        /// The area this layer completely hides, or null. The effects never show, nor derive anything from,
        /// the pixels of the image inside it.
        /// </summary>
        public virtual Rect? GetCover() => null;

        /// <summary>Applies the toolbar's thickness, including the sizes that follow from it.</summary>
        public virtual void ApplyThickness(double thickness) => Thickness = thickness;

        /// <summary>Renders the layer applying its opacity. Use this instead of calling Render directly.</summary>
        public void Draw(DrawingContext dc, RenderContext ctx)
        {
            double opacity = DrawOpacity;
            if (opacity < 0.999)
            {
                using (dc.PushOpacity(opacity)) Render(dc, ctx);
            }
            else
            {
                Render(dc, ctx);
            }
        }

        /// <summary>Maps every geometric point (used by rotate / flip / resize / border).</summary>
        public abstract void TransformPoints(Func<Point, Point> map);

        /// <summary>Scales stroke widths, font sizes etc. when the image is resized.</summary>
        public virtual void ScaleSizes(double factor)
        {
            Thickness = Math.Max(1, Thickness * factor);
        }

        [JsonIgnore]
        public Color StrokeColor => ColorUtil.Parse(ColorHex);

        /// <summary>Human readable type, used for default layer names.</summary>
        [JsonIgnore]
        public abstract string TypeName { get; }

        [JsonIgnore]
        public virtual string DefaultName => TypeName;

        [JsonIgnore]
        public string DisplayName => string.IsNullOrWhiteSpace(Name) ? DefaultName : Name!;

        protected static string Shorten(string text, int max = 22)
        {
            var oneLine = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            return oneLine.Length <= max ? oneLine : oneLine.Substring(0, max - 1) + "…";
        }

        /// <summary>Bounding box (a zero-sized rectangle at the origin when there is nothing to bound).</summary>
        public abstract Rect GetBounds();
        public abstract void Offset(double dx, double dy);
        public abstract void Render(DrawingContext dc, RenderContext ctx);

        public virtual bool HitTest(Point p)
        {
            double pad = Thickness / 2 + 5;
            return GetBounds().Inflate(pad).Contains(p);
        }

        protected IPen MakePen(Color color, double thickness, PenLineCap cap = PenLineCap.Round, PenLineJoin join = PenLineJoin.Round) =>
            new ImmutablePen(ColorUtil.Brush(color), thickness, null, cap, join);

        /// <summary>Bilinear sampling, as WPF scales bitmaps by default.</summary>
        protected static readonly RenderOptions Smooth = new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.LowQuality };

        internal static double DistanceToSegment(Point p, Point a, Point b)
        {
            Vector ab = Geo.Diff(b, a);
            double len2 = ab.SquaredLength;
            if (len2 < 1e-9) return Geo.Diff(p, a).Length;
            double t = Math.Max(0, Math.Min(1, Geo.Dot(Geo.Diff(p, a), ab) / len2));
            Point proj = a + ab * t;
            return Geo.Diff(p, proj).Length;
        }

        /// <summary>
        /// Every pixel of the base image that <paramref name="area"/> touches, even partly (null when it lies
        /// outside the image).
        /// </summary>
        protected static PixelRect? CoveredPixels(Rect area, Bitmap img)
        {
            var r = area.Intersect(new Rect(0, 0, img.PixelSize.Width, img.PixelSize.Height));
            if (r.Width <= 0 || r.Height <= 0) return null;
            var covered = ImageUtil.Clamp(Geo.ToPixelRect(r), img);
            return covered.Width < 1 || covered.Height < 1 ? null : covered;
        }

        /// <summary>
        /// Replaces a cached bitmap, freeing the old one now: these can be as large as the capture and a drag makes
        /// one per move, too fast for the garbage collector (drawings already queued keep their own reference).
        /// </summary>
        private protected static void ReplaceCache(ref Bitmap? cache, Bitmap fresh)
        {
            var old = cache;
            cache = fresh;
            old?.Dispose();
        }
    }

    /// <summary>Annotations defined by a start and end point (drag gesture).</summary>
    public abstract class TwoPointAnnotation : Annotation
    {
        public double X1 { get; set; }
        public double Y1 { get; set; }
        public double X2 { get; set; }
        public double Y2 { get; set; }

        [JsonIgnore] public Point P1 => new Point(X1, Y1);
        [JsonIgnore] public Point P2 => new Point(X2, Y2);
        [JsonIgnore] public Rect Area => Geo.RectFrom(P1, P2);

        public void SetStart(Point p) { X1 = p.X; Y1 = p.Y; X2 = p.X; Y2 = p.Y; }
        public void SetEnd(Point p) { X2 = p.X; Y2 = p.Y; }

        public override Rect GetBounds() => Area;

        public override void Offset(double dx, double dy)
        {
            X1 += dx; Y1 += dy; X2 += dx; Y2 += dy;
        }

        public override void TransformPoints(Func<Point, Point> map)
        {
            var a = map(P1);
            var b = map(P2);
            X1 = a.X; Y1 = a.Y; X2 = b.X; Y2 = b.Y;
        }

        /// <summary>Makes (X1,Y1) the top-left and (X2,Y2) the bottom-right corner.</summary>
        public void Normalize()
        {
            var r = Area;
            X1 = r.Left; Y1 = r.Top; X2 = r.Right; Y2 = r.Bottom;
        }

        /// <summary>
        /// To be called before the image is scaled. Layers that hide data cover whole pixels, and scaling spreads each
        /// pixel over its neighbours: without this, a line of what is hidden would show around the scaled layer.
        /// </summary>
        public void GrowForScaling(double factor, PixelSize image)
        {
            if (!AlwaysOpaque || GetCover() == null) return;
            var r = Area;
            double reach = Math.Max(2, 1.5 / factor); // in pixels of the image as it is now
            X1 = Math.Min(r.X, Math.Max(0, Math.Floor(r.X) - reach));
            Y1 = Math.Min(r.Y, Math.Max(0, Math.Floor(r.Y) - reach));
            X2 = Math.Max(r.Right, Math.Min(image.Width, Math.Ceiling(r.Right) + reach));
            Y2 = Math.Max(r.Bottom, Math.Min(image.Height, Math.Ceiling(r.Bottom) + reach));
        }

        public void SetStartOnly(Point p) { X1 = p.X; Y1 = p.Y; }

        /// <summary>Lines and arrows expose their end points; boxes expose their corners (TL, TR, BL, BR).</summary>
        [JsonIgnore] protected virtual bool IsLineLike => false;

        public override Point[] GetHandles()
        {
            if (IsLineLike) return new[] { P1, P2 };
            var r = Area;
            return new[] { r.TopLeft, r.TopRight, r.BottomLeft, r.BottomRight };
        }

        public override void DragHandle(int index, Point p)
        {
            if (IsLineLike)
            {
                if (index == 0) SetStartOnly(p); else if (index == 1) SetEnd(p);
                return;
            }
            switch (index)
            {
                case 0: X1 = p.X; Y1 = p.Y; break;
                case 1: X2 = p.X; Y1 = p.Y; break;
                case 2: X1 = p.X; Y2 = p.Y; break;
                case 3: X2 = p.X; Y2 = p.Y; break;
            }
        }

        public override void EndHandleDrag()
        {
            if (!IsLineLike) Normalize();
        }

        [JsonIgnore]
        public double Length => Geo.Diff(P2, P1).Length;
    }

    public sealed class LineAnnotation : TwoPointAnnotation
    {
        public override string TypeName => "Linha";

        protected override bool IsLineLike => true;

        public override void Render(DrawingContext dc, RenderContext ctx)
        {
            dc.DrawLine(StrokePen(Thickness), P1, P2);
        }

        public override bool HitTest(Point p) => DistanceToSegment(p, P1, P2) <= Thickness / 2 + 6;
    }

    public sealed class ArrowAnnotation : TwoPointAnnotation
    {
        public override string TypeName => DoubleHead ? "Seta dupla" : "Seta";

        protected override bool IsLineLike => true;

        /// <summary>Arrow heads on both ends.</summary>
        public bool DoubleHead { get; set; }

        /// <summary>Bend: distance of the curve's middle from the straight line (0 = straight).</summary>
        public double Curve { get; set; }

        private Vector Normal
        {
            get
            {
                var v = Geo.Diff(P2, P1);
                if (v.Length < 1e-6) return new Vector(0, -1);
                v = Geo.Unit(v);
                return new Vector(-v.Y, v.X);
            }
        }

        private Point Mid => new Point((X1 + X2) / 2, (Y1 + Y2) / 2);

        /// <summary>Quadratic Bézier control point (the curve passes through Mid + Normal*Curve).</summary>
        private Point Control => Mid + Normal * (Curve * 2);

        private bool IsCurved => Math.Abs(Curve) > 0.5;

        public override Point[] GetHandles() => new[] { P1, P2, Mid + Normal * Curve };

        public override void DragHandle(int index, Point p)
        {
            if (index == 2)
            {
                Curve = Geo.Dot(Geo.Diff(p, Mid), Normal);
                return;
            }
            // Keep the bend's absolute position while an end moves.
            var bend = Mid + Normal * Curve;
            base.DragHandle(index, p);
            Curve = Geo.Dot(Geo.Diff(bend, Mid), Normal);
        }

        public override void TransformPoints(Func<Point, Point> map)
        {
            var bend = map(Mid + Normal * Curve);
            base.TransformPoints(map);
            Curve = Geo.Dot(Geo.Diff(bend, Mid), Normal);
        }

        public override Rect GetBounds()
        {
            var r = Area;
            if (IsCurved) r = Geo.Union(r, Mid + Normal * Curve);
            return r;
        }

        private IEnumerable<Point> Samples(int n = 24)
        {
            var c = Control;
            for (int i = 0; i <= n; i++)
            {
                double t = (double)i / n, u = 1 - t;
                yield return new Point(u * u * X1 + 2 * u * t * c.X + t * t * X2, u * u * Y1 + 2 * u * t * c.Y + t * t * Y2);
            }
        }

        public override void Render(DrawingContext dc, RenderContext ctx)
        {
            if (Length < 1) return;
            double head = Math.Max(12, Thickness * 3.6);
            head = Math.Min(head, Length * (DoubleHead ? 0.45 : 0.9));
            var brush = ColorUtil.Brush(StrokeColor);

            // Direction of the line arriving at each end.
            Vector endDir = Geo.Unit(IsCurved ? Geo.Diff(P2, Control) : Geo.Diff(P2, P1));
            Vector startDir = Geo.Unit(IsCurved ? Geo.Diff(P1, Control) : Geo.Diff(P1, P2));

            // Stop the shaft inside the heads so its square end never pokes out.
            Point shaftEnd = P2 - endDir * (head * 0.6);
            Point shaftStart = DoubleHead ? P1 - startDir * (head * 0.6) : P1;

            var shaft = new StreamGeometry();
            using (var gc = shaft.Open())
            {
                gc.BeginFigure(shaftStart, false);
                if (IsCurved) gc.QuadraticBezierTo(Control, shaftEnd);
                else gc.LineTo(shaftEnd);
                gc.EndFigure(false);
            }
            dc.DrawGeometry(null, StrokePen(Thickness), shaft);

            DrawHead(dc, brush, P2, endDir, head);
            if (DoubleHead) DrawHead(dc, brush, P1, startDir, head);
        }

        private static void DrawHead(DrawingContext dc, IBrush brush, Point tip, Vector dir, double head)
        {
            var n = new Vector(-dir.Y, dir.X);
            double half = head * 0.55;
            Point basePt = tip - dir * head;
            var g = new StreamGeometry();
            using (var gc = g.Open())
            {
                gc.BeginFigure(tip, true);
                gc.LineTo(basePt + n * half);
                gc.LineTo(basePt - n * half);
                gc.EndFigure(true);
            }
            dc.DrawGeometry(brush, null, g);
        }

        public override bool HitTest(Point p)
        {
            double tol = Math.Max(Thickness * 2, 8);
            if (!IsCurved) return DistanceToSegment(p, P1, P2) <= tol;
            Point? prev = null;
            foreach (var q in Samples())
            {
                if (prev is Point a && DistanceToSegment(p, a, q) <= tol) return true;
                prev = q;
            }
            return false;
        }
    }

    public sealed class RectangleAnnotation : TwoPointAnnotation
    {
        public override string TypeName => "Retângulo";

        public bool Filled { get; set; }

        public override void Render(DrawingContext dc, RenderContext ctx)
        {
            dc.DrawRectangle(Filled ? ColorUtil.Brush(StrokeColor) : null,
                StrokePen(Thickness, PenLineCap.Square, PenLineJoin.Miter), Area);
        }

        public override bool HitTest(Point p)
        {
            if (Filled) return base.HitTest(p);
            // Hit only near the outline so objects underneath stay selectable.
            double pad = Thickness / 2 + 6;
            if (!Area.Inflate(pad).Contains(p)) return false;
            return !(Geo.Deflate(Area, pad) is Rect inner) || !inner.Contains(p);
        }

        // People hide things under a filled box too.
        public override Rect? GetCover() => Filled && DrawOpacity >= 0.999 ? Area : null;
    }

    public sealed class EllipseAnnotation : TwoPointAnnotation
    {
        public override string TypeName => "Elipse";

        public bool Filled { get; set; }

        public override void Render(DrawingContext dc, RenderContext ctx)
        {
            var r = Area;
            var center = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
            dc.DrawEllipse(Filled ? ColorUtil.Brush(StrokeColor) : null, StrokePen(Thickness), center, r.Width / 2, r.Height / 2);
        }

        public override bool HitTest(Point p)
        {
            var r = Area;
            var d = Geo.Diff(p, new Point(r.X + r.Width / 2, r.Y + r.Height / 2));
            double pad = Thickness / 2 + 6;
            if (!Inside(d, r.Width / 2 + pad, r.Height / 2 + pad)) return false;
            // Hollow: only the outline counts, so what it circles stays selectable (a very thin one is all outline).
            return Filled || !Inside(d, r.Width / 2 - pad, r.Height / 2 - pad);
        }

        private static bool Inside(Vector d, double rx, double ry)
        {
            if (rx <= 0 || ry <= 0) return false;
            double x = d.X / rx, y = d.Y / ry;
            return x * x + y * y <= 1;
        }

        public override Rect? GetCover() => Filled && DrawOpacity >= 0.999 ? Area : null;
    }

    /// <summary>
    /// Solid bar ("tarja"): the way to hide data for good. Nothing of what is below takes part in its pixels.
    /// </summary>
    public sealed class RedactAnnotation : TwoPointAnnotation
    {
        public const string DefaultColorHex = "#FF000000";

        public RedactAnnotation() { ColorHex = DefaultColorHex; }

        public override string TypeName => "Tarja";

        [JsonIgnore] public override bool AlwaysOpaque => true;

        public override Rect? GetCover() => Area;

        public override void Render(DrawingContext dc, RenderContext ctx)
        {
            // Whole pixels, rounded outwards: an antialiased edge would let a line of the data through.
            if (!(CoveredPixels(Area, ctx.BaseImage) is PixelRect r)) return;
            dc.DrawRectangle(ColorUtil.Brush(ColorUtil.WithAlpha(StrokeColor, 255)), null, Geo.ToRect(r));
        }
    }

    /// <summary>
    /// Covers the area with a mosaic that cannot be undone. A real mosaic is an average of the hidden pixels, and
    /// text can be recovered from it by trying candidates. This one is made up: its colours come only from the
    /// pixels just outside the area, plus noise from <see cref="Seed"/>, so it says nothing about what is below.
    /// </summary>
    public sealed class PixelateAnnotation : TwoPointAnnotation
    {
        public override string TypeName => "Pixelização";

        public double BlockSize { get; set; } = 12;

        /// <summary>Seed of the noise, stored so the mosaic is always the same (0 in files of older versions).</summary>
        public int Seed { get; set; }

        public static int NewSeed() => Random.Shared.Next(1, int.MaxValue);

        [JsonIgnore] public override bool AlwaysOpaque => true;

        public override Rect? GetCover() => Area;

        public override void ApplyThickness(double thickness)
        {
            base.ApplyThickness(thickness);
            BlockSize = Math.Max(6, thickness * 3);
        }

        public override void ScaleSizes(double factor)
        {
            base.ScaleSizes(factor);
            BlockSize = Math.Max(2, BlockSize * factor);
        }

        private Bitmap? _cache;
        private string? _cacheKey;
        private Bitmap? _cacheImage;

        public override void Render(DrawingContext dc, RenderContext ctx)
        {
            var img = ctx.BaseImage;
            if (!(CoveredPixels(Area, img) is PixelRect ir)) return;

            // Outside pixels that another layer hides are not visible in the result: they must not be sampled either.
            int block = Math.Max(2, (int)Math.Round(BlockSize));
            int reach = Math.Max(3, Math.Min(10, block / 2));
            var around = Geo.ToRect(ir).Inflate(reach);
            var hidden = ctx.Layers
                .Where(a => !ReferenceEquals(a, this))
                .Select(a => a is BlurAnnotation b ? b.Area : a.GetCover())
                .OfType<Rect>()
                .Where(r => r.Intersects(around))
                .ToList();

            string key = string.Join("|", hidden.Select(r => r.ToString()).Prepend($"{ir},{block},{Seed}"));
            if (_cache == null || _cacheKey != key || !ReferenceEquals(_cacheImage, img))
            {
                ReplaceCache(ref _cache, Synthesize(img, ir, block, reach, hidden));
                _cacheKey = key;
                _cacheImage = img;
            }

            // Drawn at full size: hard blocks whatever interpolation the zoom of the editor asks for.
            dc.DrawImage(_cache!, Geo.ToRect(ir));
        }

        private Bitmap Synthesize(Bitmap img, PixelRect area, int block, int reach, List<Rect> hidden)
        {
            int cols = (area.Width + block - 1) / block, rows = (area.Height + block - 1) / block;
            var top = new Colour[cols]; var bottom = new Colour[cols];
            var left = new Colour[rows]; var right = new Colour[rows];
            SampleStrip(img, new PixelRect(area.X, area.Y - reach, area.Width, reach), area, block, false, hidden, top);
            SampleStrip(img, new PixelRect(area.X, area.Bottom, area.Width, reach), area, block, false, hidden, bottom);
            SampleStrip(img, new PixelRect(area.X - reach, area.Y, reach, area.Height), area, block, true, hidden, left);
            SampleStrip(img, new PixelRect(area.Right, area.Y, reach, area.Height), area, block, true, hidden, right);

            int stride = area.Width * 4;
            var pixels = GC.AllocateUninitializedArray<byte>(stride * area.Height);
            var paint = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
            for (int ty = 0; ty < rows; ty++)
            {
                int y0 = ty * block, y1 = Math.Min(area.Height, y0 + block);
                var line = paint.Slice(y0 * area.Width, area.Width);
                for (int tx = 0; tx < cols; tx++)
                {
                    int x0 = tx * block, x1 = Math.Min(area.Width, x0 + block);
                    line.Slice(x0, x1 - x0).Fill(Block(tx, ty, cols, rows, top[tx], bottom[tx], left[ty], right[ty]));
                }
                for (int y = y0 + 1; y < y1; y++) line.CopyTo(paint.Slice(y * area.Width, area.Width));
            }
            return ImageUtil.FromBgra(pixels, area.Width, area.Height);
        }

        /// <summary>A sum of colours with its weight (0 = nothing to say).</summary>
        private struct Colour
        {
            public double B, G, R, W;

            public void Add(double b, double g, double r, double w) { B += b * w; G += g * w; R += r * w; W += w; }

            public void Add(Colour c, double w)
            {
                if (c.W > 0) Add(c.B / c.W, c.G / c.W, c.R / c.W, w);
            }
        }

        /// <summary>Average colour next to each block along one side (the strip lies outside the area).</summary>
        private static void SampleStrip(Bitmap img, PixelRect strip, PixelRect area, int block, bool vertical, List<Rect> hidden, Colour[] cells)
        {
            strip = ImageUtil.Clamp(strip, img);
            if (strip.Width < 1 || strip.Height < 1) return;
            var px = ImageUtil.ToBgra(img, strip);
            var skip = hidden.Select(Geo.ToPixelRect).ToList();
            var raw = new Colour[cells.Length];
            for (int y = 0, o = 0; y < strip.Height; y++)
            {
                for (int x = 0; x < strip.Width; x++, o += 4)
                {
                    if (px[o + 3] == 0) continue;
                    var p = new PixelPoint(strip.X + x, strip.Y + y);
                    if (skip.Exists(r => r.Contains(p))) continue;
                    raw[(vertical ? p.Y - area.Y : p.X - area.X) / block].Add(px[o], px[o + 1], px[o + 2], px[o + 3] / 255.0);
                }
            }
            // Blend with the neighbours, or each block of the border would leave a visible streak across the mosaic.
            for (int i = 0; i < cells.Length; i++)
            {
                for (int d = -2; d <= 2; d++)
                {
                    if (i + d >= 0 && i + d < cells.Length) cells[i].Add(raw[i + d], 3 - Math.Abs(d));
                }
            }
        }

        /// <summary>One block: the four sides blended by distance, then noise towards a contrasting tone, like text would give.</summary>
        private uint Block(int tx, int ty, int cols, int rows, Colour top, Colour bottom, Colour left, Colour right)
        {
            var c = new Colour();
            c.Add(top, 1.0 / (ty + 1));
            c.Add(bottom, 1.0 / (rows - ty));
            c.Add(left, 1.0 / (tx + 1));
            c.Add(right, 1.0 / (cols - tx));
            if (c.W <= 0) c.Add(0x9C, 0x94, 0x8C, 1); // whole image covered: nothing outside to imitate
            double b = c.B / c.W, g = c.G / c.W, r = c.R / c.W;

            uint n = Noise(tx, ty);
            double ink = 0.114 * b + 0.587 * g + 0.299 * r > 110 ? 28 : 232;
            double amount = 0.04 + 0.42 * Math.Pow((n & 0xFFF) / 4095.0, 1.7);
            double Mix(double v, int shift) => v + (ink - v) * amount + ((n >> shift) & 15) - 7.5;
            return 0xFF000000 | Byte(Mix(r, 12)) << 16 | Byte(Mix(g, 16)) << 8 | Byte(Mix(b, 20));
        }

        private static uint Byte(double v) => (uint)Math.Max(0, Math.Min(255, Math.Round(v)));

        /// <summary>Same value for the same block and seed on every run and system.</summary>
        private uint Noise(int tx, int ty)
        {
            unchecked
            {
                uint h = (uint)Seed * 0x9E3779B1u ^ (uint)tx * 0x85EBCA77u ^ (uint)ty * 0xC2B2AE3Du;
                h ^= h >> 15; h *= 0x2C1B3C6Du;
                h ^= h >> 12; h *= 0x297A2D39u;
                return h ^ h >> 15;
            }
        }
    }

    /// <summary>Freehand pen stroke, or a translucent highlighter stroke.</summary>
    public sealed class FreehandAnnotation : Annotation
    {
        public override string TypeName => Highlighter ? "Marca-texto" : "Caneta";

        public List<Pt> Points { get; set; } = new List<Pt>();
        public bool Highlighter { get; set; }

        private double EffectiveThickness => Highlighter ? Math.Max(10, Thickness * 4) : Thickness;

        // A tenth of a pixel is plenty, and keeps the project file and the undo history small.
        public void AddPoint(Point p) => Points.Add(new Pt(Math.Round(p.X, 1), Math.Round(p.Y, 1)));

        public override Rect GetBounds()
        {
            if (Points.Count == 0) return default;
            double minX = Points.Min(p => p.X), minY = Points.Min(p => p.Y);
            double maxX = Points.Max(p => p.X), maxY = Points.Max(p => p.Y);
            var r = Geo.RectFrom(new Point(minX, minY), new Point(maxX, maxY));
            return r.Inflate(EffectiveThickness / 2);
        }

        public override void Offset(double dx, double dy)
        {
            foreach (var p in Points) { p.X += dx; p.Y += dy; }
        }

        public override void TransformPoints(Func<Point, Point> map)
        {
            foreach (var p in Points)
            {
                var q = map(p.ToPoint());
                p.X = q.X; p.Y = q.Y;
            }
        }

        public override void Render(DrawingContext dc, RenderContext ctx)
        {
            if (Points.Count == 0) return;
            var color = Highlighter ? ColorUtil.WithAlpha(StrokeColor, 0x70) : StrokeColor;
            var pen = Highlighter
                ? MakePen(color, EffectiveThickness, PenLineCap.Square, PenLineJoin.Round)
                : MakePen(color, EffectiveThickness);

            if (Points.Count == 1)
            {
                var p = Points[0].ToPoint();
                dc.DrawLine(pen, p, new Point(p.X + 0.01, p.Y));
                return;
            }

            var g = new StreamGeometry();
            using (var gc = g.Open())
            {
                gc.BeginFigure(Points[0].ToPoint(), false);
                for (int i = 1; i < Points.Count; i++) gc.LineTo(Points[i].ToPoint());
                gc.EndFigure(false);
            }
            dc.DrawGeometry(null, pen, g);
        }

        public override bool HitTest(Point p)
        {
            double tol = EffectiveThickness / 2 + 5;
            if (Points.Count == 1) return Geo.Diff(Points[0].ToPoint(), p).Length <= tol;
            for (int i = 1; i < Points.Count; i++)
            {
                if (DistanceToSegment(p, Points[i - 1].ToPoint(), Points[i].ToPoint()) <= tol) return true;
            }
            return false;
        }
    }

    /// <summary>Plain text, or a "callout" (text on a filled rounded box, optionally with a pointer).</summary>
    public sealed class TextAnnotation : Annotation
    {
        public override string TypeName => Callout ? "Balão" : "Texto";
        public override string DefaultName => $"{TypeName}: {Shorten(Text)}";

        public double X { get; set; }
        public double Y { get; set; }
        public string Text { get; set; } = "";
        public double FontSize { get; set; } = 24;
        public bool Callout { get; set; }
        public string FontFamilyName { get; set; } = Fonts.DefaultFamilyName;
        public bool Bold { get; set; } = true;
        public bool Italic { get; set; }

        /// <summary>Callout pointer tip (null = no pointer).</summary>
        public double? TailX { get; set; }
        public double? TailY { get; set; }

        [JsonIgnore] public double Padding => Math.Round(FontSize * 0.45);

        /// <summary>The font actually used (the default font when the document's family is not installed here).</summary>
        [JsonIgnore]
        public Typeface Typeface => Fonts.Typeface(string.IsNullOrWhiteSpace(FontFamilyName) ? Fonts.DefaultFamilyName : FontFamilyName,
            Bold ? FontWeight.SemiBold : FontWeight.Normal, Italic ? FontStyle.Italic : FontStyle.Normal);

        private FormattedText Build(IBrush brush)
        {
            return new FormattedText(string.IsNullOrEmpty(Text) ? " " : Text, CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, Typeface, Math.Max(1, FontSize), brush);
        }

        /// <summary>Box around the text (without the pointer).</summary>
        public Rect GetBox()
        {
            var ft = Build(Brushes.Black);
            double w = ft.WidthIncludingTrailingWhitespace, h = ft.Height;
            return Callout
                ? new Rect(X, Y, w + Padding * 2, h + Padding * 2)
                : new Rect(X, Y, w, h);
        }

        public override Rect GetBounds()
        {
            var r = GetBox();
            if (Callout && TailX.HasValue && TailY.HasValue) r = Geo.Union(r, new Point(TailX.Value, TailY.Value));
            return r;
        }

        public override Point[] GetHandles() =>
            Callout && TailX.HasValue && TailY.HasValue ? new[] { new Point(TailX.Value, TailY.Value) } : Array.Empty<Point>();

        public override void DragHandle(int index, Point p)
        {
            TailX = p.X;
            TailY = p.Y;
        }

        public override void Offset(double dx, double dy)
        {
            X += dx; Y += dy;
            if (TailX.HasValue) TailX += dx;
            if (TailY.HasValue) TailY += dy;
        }

        public override void TransformPoints(Func<Point, Point> map)
        {
            // Keep the text upright: move it so its centre follows the transform.
            var b = GetBox();
            var c = map(new Point(b.X + b.Width / 2, b.Y + b.Height / 2));
            X = c.X - b.Width / 2;
            Y = c.Y - b.Height / 2;
            if (TailX.HasValue && TailY.HasValue)
            {
                var t = map(new Point(TailX.Value, TailY.Value));
                TailX = t.X; TailY = t.Y;
            }
        }

        public override void ScaleSizes(double factor)
        {
            base.ScaleSizes(factor);
            // The box grows and shrinks around its centre, which TransformPoints puts in the right place. The new
            // box is measured: rounding and the minimum size make it differ from the old one times the factor.
            var before = GetBox();
            FontSize = Math.Max(6, FontSize * factor);
            var after = GetBox();
            X += (before.Width - after.Width) / 2;
            Y += (before.Height - after.Height) / 2;
        }

        /// <summary>Rounded box merged with a triangular pointer towards the tail.</summary>
        private Geometry CalloutGeometry(Rect box)
        {
            Geometry shape = new RectangleGeometry(box, 8, 8);
            if (!TailX.HasValue || !TailY.HasValue) return shape;
            var tail = new Point(TailX.Value, TailY.Value);
            if (box.Contains(tail)) return shape;

            var c = new Point(box.X + box.Width / 2, box.Y + box.Height / 2);
            Vector d = Geo.Diff(tail, c);
            double baseHalf = Math.Max(6, Math.Min(box.Width, box.Height) * 0.22);
            Point a, b;
            // Pick the side of the box facing the tail.
            if (Math.Abs(d.X) * box.Height > Math.Abs(d.Y) * box.Width)
            {
                double x = d.X > 0 ? box.Right - 1 : box.Left + 1;
                double y = Math.Max(box.Top + baseHalf + 4, Math.Min(box.Bottom - baseHalf - 4, tail.Y));
                a = new Point(x, y - baseHalf); b = new Point(x, y + baseHalf);
            }
            else
            {
                double y = d.Y > 0 ? box.Bottom - 1 : box.Top + 1;
                double x = Math.Max(box.Left + baseHalf + 4, Math.Min(box.Right - baseHalf - 4, tail.X));
                a = new Point(x - baseHalf, y); b = new Point(x + baseHalf, y);
            }
            var tri = new StreamGeometry();
            using (var gc = tri.Open())
            {
                gc.BeginFigure(a, true);
                gc.LineTo(tail);
                gc.LineTo(b);
                gc.EndFigure(true);
            }
            return new CombinedGeometry(GeometryCombineMode.Union, shape, tri);
        }

        public override void Render(DrawingContext dc, RenderContext ctx)
        {
            var color = StrokeColor;
            if (Callout)
            {
                var box = GetBox();
                dc.DrawGeometry(ColorUtil.Brush(color), null, CalloutGeometry(box));
                var fg = ColorUtil.IsLight(color) ? Brushes.Black : Brushes.White;
                dc.DrawText(Build(fg), new Point(X + Padding, Y + Padding));
            }
            else
            {
                // A soft halo keeps text legible over busy screenshots.
                var ft = Build(ColorUtil.Brush(color));
                var outline = ft.BuildGeometry(new Point(X, Y));
                var haloColor = ColorUtil.IsLight(color) ? Color.FromArgb(150, 0, 0, 0) : Color.FromArgb(170, 255, 255, 255);
                if (outline != null) dc.DrawGeometry(null, MakePen(haloColor, Math.Max(2, FontSize / 9)), outline);
                dc.DrawText(ft, new Point(X, Y));
            }
        }
    }

    /// <summary>Numbered circle for step-by-step instructions.</summary>
    public sealed class StepAnnotation : Annotation
    {
        public override string TypeName => "Passo";
        public override string DefaultName => $"Passo {Number}";

        public double X { get; set; }
        public double Y { get; set; }
        public int Number { get; set; } = 1;
        public double Radius { get; set; } = 18;

        public override Rect GetBounds() => new Rect(X - Radius, Y - Radius, Radius * 2, Radius * 2);

        public override void Offset(double dx, double dy) { X += dx; Y += dy; }

        public override void TransformPoints(Func<Point, Point> map)
        {
            var c = map(new Point(X, Y));
            X = c.X; Y = c.Y;
        }

        public override void ApplyThickness(double thickness)
        {
            base.ApplyThickness(thickness);
            Radius = 12 + thickness * 1.5;
        }

        public override void ScaleSizes(double factor)
        {
            base.ScaleSizes(factor);
            Radius = Math.Max(6, Radius * factor);
        }

        public override void Render(DrawingContext dc, RenderContext ctx)
        {
            var color = StrokeColor;
            var center = new Point(X, Y);
            dc.DrawEllipse(ColorUtil.Brush(color), MakePen(Colors.White, Math.Max(2, Radius / 8)), center, Radius, Radius);

            var fg = ColorUtil.IsLight(color) ? Brushes.Black : Brushes.White;
            var typeface = Fonts.Typeface(Fonts.DefaultFamilyName, FontWeight.Bold);
            var ft = new FormattedText(Number.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, typeface, Math.Max(1, Radius * 1.1), fg);
            dc.DrawText(ft, new Point(X - ft.Width / 2, Y - ft.Height / 2));
        }
    }

    /// <summary>
    /// Smooth blur of the area underneath (downscale + smooth upscale). Only a visual effect: large text
    /// can still be recognised, so it does not count as hiding anything.
    /// </summary>
    public sealed class BlurAnnotation : TwoPointAnnotation
    {
        public override string TypeName => "Desfoque";

        public double Strength { get; set; } = 10;

        private Bitmap? _cache;
        private string? _cacheKey;
        private Bitmap? _cacheImage;

        [JsonIgnore] public override bool AlwaysOpaque => true;

        public override void ApplyThickness(double thickness)
        {
            base.ApplyThickness(thickness);
            Strength = Math.Max(4, thickness * 2.5);
        }

        public override void ScaleSizes(double factor)
        {
            base.ScaleSizes(factor);
            Strength = Math.Max(2, Strength * factor);
        }

        public override void Render(DrawingContext dc, RenderContext ctx)
        {
            var img = ctx.BaseImage;
            if (!(CoveredPixels(Area, img) is PixelRect ir)) return;
            var dest = Geo.ToRect(ir);

            // Blurring the original where another layer hides it would bring the hidden data back.
            var covers = ctx.Layers.Where(a => a.GetCover() is Rect r && r.Intersects(dest)).Cast<TwoPointAnnotation>().ToList();
            string key = $"{ir},{Strength}";
            if (covers.Count > 0)
            {
                // A mosaic also depends on its surroundings, hence every covering or blurred layer in the key.
                key = string.Join("|", ctx.Layers.OfType<TwoPointAnnotation>()
                    .Where(a => a is BlurAnnotation || a.GetCover() != null)
                    .Select(a => $"{a.TypeName}{a.Area},{a.ColorHex},{a.Thickness},{(a as PixelateAnnotation)?.Seed},{(a as PixelateAnnotation)?.BlockSize}")
                    .Prepend(key));
            }

            if (_cache == null || _cacheKey != key || !ReferenceEquals(_cacheImage, img))
            {
                ReplaceCache(ref _cache, covers.Count == 0 ? Blurred(img, ir) : BlurredWith(covers, ctx, ir));
                _cacheKey = key;
                _cacheImage = img;
            }
            dc.DrawImage(_cache!, dest);
        }

        /// <summary>The result has full size, so it stays smooth when the editor shows hard pixels (large zoom).</summary>
        private Bitmap Blurred(Bitmap source, PixelRect area)
        {
            double k = Math.Max(2, Strength);
            int sw = Math.Max(1, (int)Math.Ceiling(area.Width / k)), sh = Math.Max(1, (int)Math.Ceiling(area.Height / k));
            using var small = ImageUtil.Downsample(source, area, sw, sh);
            // Bilinear: ten times faster than the best quality, which matters while something is dragged over it.
            return small.CreateScaledBitmap(area.Size, BitmapInterpolationMode.MediumQuality);
        }

        private Bitmap BlurredWith(IEnumerable<Annotation> covers, RenderContext ctx, PixelRect area)
        {
            using var source = ctx.RenderWith(covers, area);
            return Blurred(source, new PixelRect(area.Size));
        }
    }

    /// <summary>Darkens everything outside the area to draw attention to it. Several spotlights add up their areas.</summary>
    public sealed class SpotlightAnnotation : TwoPointAnnotation
    {
        public override string TypeName => "Holofote";

        /// <summary>How dark the outside gets, 0–1.</summary>
        public double Dim { get; set; } = 0.6;

        // Render applies it: the group is drawn once, with the strongest dimming of its members.
        protected override double DrawOpacity => 1.0;

        private double LayerOpacity => Math.Max(0.05, Math.Min(1, Opacity));

        public override void Render(DrawingContext dc, RenderContext ctx)
        {
            var group = ctx.Spotlights;
            if (group.Count > 0 && !ReferenceEquals(group[0], this)) return;

            Geometry lit = new RectangleGeometry(Area, 6, 6);
            double dim = Dim * LayerOpacity, frame = LayerOpacity;
            foreach (var s in group.Skip(1))
            {
                lit = new CombinedGeometry(GeometryCombineMode.Union, lit, new RectangleGeometry(s.Area, 6, 6));
                dim = Math.Max(dim, s.Dim * s.LayerOpacity);
                frame = Math.Max(frame, s.LayerOpacity);
            }
            var outside = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(ctx.ImageRect), lit);
            var brush = ColorUtil.Brush(Color.FromArgb((byte)(255 * Math.Max(0, Math.Min(1, dim))), 0, 0, 0));
            dc.DrawGeometry(brush, null, outside);
            dc.DrawGeometry(null, MakePen(Color.FromArgb((byte)(200 * frame), 255, 255, 255), 1.5), lit);
        }

        public override bool HitTest(Point p)
        {
            // Only the frame is grabbable, so whatever is inside stays editable.
            return Area.Inflate(8).Contains(p) && (!(Geo.Deflate(Area, 8) is Rect inner) || !inner.Contains(p));
        }
    }

    /// <summary>Round magnifying glass that enlarges what is below it: the image with its layers, redactions included.</summary>
    public sealed class MagnifyAnnotation : TwoPointAnnotation
    {
        public override string TypeName => "Lupa";

        public double Zoom { get; set; } = 2.0;

        public override void Render(DrawingContext dc, RenderContext ctx)
        {
            var r = Area;
            if (r.Width < 4 || r.Height < 4) return;
            var c = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
            var circle = new EllipseGeometry { Center = c, RadiusX = r.Width / 2, RadiusY = r.Height / 2 };

            double z = Math.Max(1.1, Zoom);
            using (dc.PushGeometryClip(circle))
            using (dc.PushRenderOptions(Smooth))
            using (dc.PushTransform(Matrix.CreateTranslation(-c.X, -c.Y) * Matrix.CreateScale(z, z) * Matrix.CreateTranslation(c.X, c.Y)))
            {
                ctx.DrawUnderLens(dc, this, new Rect(c.X - r.Width / 2 / z, c.Y - r.Height / 2 / z, r.Width / z, r.Height / z));
            }
            dc.DrawGeometry(null, MakePen(StrokeColor, Math.Max(2, Thickness)), circle);
        }

        public override bool HitTest(Point p)
        {
            var r = Area;
            if (r.Width < 1 || r.Height < 1) return false;
            var c = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
            double dx = (p.X - c.X) / (r.Width / 2 + 6), dy = (p.Y - c.Y) / (r.Height / 2 + 6);
            return dx * dx + dy * dy <= 1;
        }
    }

    /// <summary>Ready-made symbols: check, cross, warning, info, question, star.</summary>
    public sealed class StampAnnotation : Annotation
    {
        public static readonly string[] Kinds = { "check", "cross", "warning", "info", "question", "star" };

        public override string TypeName => Kind switch
        {
            "check" => "Carimbo: certo",
            "cross" => "Carimbo: errado",
            "warning" => "Carimbo: atenção",
            "info" => "Carimbo: informação",
            "question" => "Carimbo: dúvida",
            _ => "Carimbo: estrela",
        };

        public double X { get; set; }
        public double Y { get; set; }
        public double Size { get; set; } = 44;
        public string Kind { get; set; } = "check";

        private double R => Size / 2;

        public override Rect GetBounds() => new Rect(X - R, Y - R, Size, Size);
        public override void Offset(double dx, double dy) { X += dx; Y += dy; }

        public override void TransformPoints(Func<Point, Point> map)
        {
            var c = map(new Point(X, Y));
            X = c.X; Y = c.Y;
        }

        public override void ApplyThickness(double thickness)
        {
            base.ApplyThickness(thickness);
            Size = 28 + thickness * 4;
        }

        public override void ScaleSizes(double factor)
        {
            base.ScaleSizes(factor);
            Size = Math.Max(10, Size * factor);
        }

        public override Point[] GetHandles() => new[] { new Point(X + R, Y + R) };

        public override void DragHandle(int index, Point p)
        {
            Size = Math.Max(14, 2 * Math.Max(Math.Abs(p.X - X), Math.Abs(p.Y - Y)));
        }

        private static Color C(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

        public override void Render(DrawingContext dc, RenderContext ctx)
        {
            var center = new Point(X, Y);
            double r = R;
            var white = MakePen(Colors.White, Math.Max(2, Size / 11));
            switch (Kind)
            {
                case "warning":
                {
                    var tri = new StreamGeometry();
                    using (var gc = tri.Open())
                    {
                        gc.BeginFigure(new Point(X, Y - r), true);
                        gc.LineTo(new Point(X + r, Y + r * 0.85));
                        gc.LineTo(new Point(X - r, Y + r * 0.85));
                        gc.EndFigure(true);
                    }
                    dc.DrawGeometry(ColorUtil.Brush(C(0xF5, 0xB0, 0x0B)), MakePen(Colors.White, Math.Max(2, Size / 16), PenLineCap.Round, PenLineJoin.Round), tri);
                    var mark = MakePen(C(0x1F, 0x21, 0x25), Math.Max(2, Size / 10));
                    dc.DrawLine(mark, new Point(X, Y - r * 0.35), new Point(X, Y + r * 0.25));
                    dc.DrawEllipse(ColorUtil.Brush(C(0x1F, 0x21, 0x25)), null, new Point(X, Y + r * 0.55), Size / 16, Size / 16);
                    break;
                }
                case "star":
                {
                    var star = new StreamGeometry();
                    using (var gc = star.Open())
                    {
                        for (int i = 0; i < 10; i++)
                        {
                            double ang = -Math.PI / 2 + i * Math.PI / 5;
                            double rad = i % 2 == 0 ? r : r * 0.45;
                            var pt = new Point(X + Math.Cos(ang) * rad, Y + Math.Sin(ang) * rad);
                            if (i == 0) gc.BeginFigure(pt, true); else gc.LineTo(pt);
                        }
                        gc.EndFigure(true);
                    }
                    dc.DrawGeometry(ColorUtil.Brush(C(0xFA, 0xCC, 0x15)), MakePen(Colors.White, Math.Max(2, Size / 18), PenLineCap.Round, PenLineJoin.Round), star);
                    break;
                }
                default:
                {
                    var fill = Kind switch
                    {
                        "check" => C(0x22, 0xA0, 0x55),
                        "cross" => C(0xE5, 0x39, 0x35),
                        "info" => C(0x3B, 0x82, 0xF6),
                        _ => C(0x8E, 0x24, 0xAA),
                    };
                    dc.DrawEllipse(ColorUtil.Brush(fill), MakePen(Colors.White, Math.Max(2, Size / 16)), center, r, r);
                    double k = r * 0.45;
                    if (Kind == "check")
                    {
                        var g = new StreamGeometry();
                        using (var gc = g.Open())
                        {
                            gc.BeginFigure(new Point(X - k, Y + k * 0.05), false);
                            gc.LineTo(new Point(X - k * 0.25, Y + k * 0.75));
                            gc.LineTo(new Point(X + k, Y - k * 0.65));
                            gc.EndFigure(false);
                        }
                        dc.DrawGeometry(null, white, g);
                    }
                    else if (Kind == "cross")
                    {
                        dc.DrawLine(white, new Point(X - k * 0.8, Y - k * 0.8), new Point(X + k * 0.8, Y + k * 0.8));
                        dc.DrawLine(white, new Point(X + k * 0.8, Y - k * 0.8), new Point(X - k * 0.8, Y + k * 0.8));
                    }
                    else
                    {
                        string glyph = Kind == "info" ? "i" : "?";
                        var tf = Fonts.Typeface(Fonts.DefaultFamilyName, FontWeight.Bold);
                        var ft = new FormattedText(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, Math.Max(1, Size * 0.62), Brushes.White);
                        dc.DrawText(ft, new Point(X - ft.Width / 2, Y - ft.Height / 2));
                    }
                    break;
                }
            }
        }
    }
}
