using System;
using System.Collections.Generic;
using Avalonia;

namespace ShotMark.Capture
{
    /// <summary>
    /// The arithmetic behind the selection screen, apart from the control so the self-test can check it.
    /// Everything is in screenshot pixels (<c>w</c> × <c>h</c> is the screenshot); right and bottom edges are exclusive.
    /// </summary>
    internal static class SelectionMath
    {
        /// <summary>The smallest selection that adjusting can leave.</summary>
        public const int MinSize = 2;

        /// <summary>The rectangle between two pixels, both included.</summary>
        public static PixelRect Span(int x1, int y1, int x2, int y2) =>
            new PixelRect(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1) + 1, Math.Abs(y2 - y1) + 1);

        /// <summary>Like <see cref="Span"/>, but square: the longer side wins, as far as the screen allows.</summary>
        public static PixelRect Square(int x1, int y1, int x2, int y2, int w, int h)
        {
            int sx = x2 < x1 ? -1 : 1, sy = y2 < y1 ? -1 : 1;
            int side = Math.Max(Math.Abs(x2 - x1), Math.Abs(y2 - y1));
            side = Math.Min(side, Math.Min(sx < 0 ? x1 : w - 1 - x1, sy < 0 ? y1 : h - 1 - y1));
            return Span(x1, y1, x1 + sx * side, y1 + sy * side);
        }

        /// <summary>Moves a rectangle, stopping at the edges of the screenshot.</summary>
        public static PixelRect Move(PixelRect r, int dx, int dy, int w, int h) =>
            new PixelRect(Limit(r.X + dx, 0, w - r.Width), Limit(r.Y + dy, 0, h - r.Height), r.Width, r.Height);

        /// <summary>Moves the right and bottom edges only (Shift + arrows).</summary>
        public static PixelRect Grow(PixelRect r, int dx, int dy, int w, int h) =>
            new PixelRect(r.X, r.Y, Limit(r.Width + dx, MinSize, w - r.X), Limit(r.Height + dy, MinSize, h - r.Y));

        /// <summary>
        /// Drags one of the eight handles (0 = top left, clockwise). The edge follows the distance the mouse
        /// moved, not its position: a handle can be grabbed a few pixels away and must not jump.
        /// </summary>
        /// <param name="x">Where the mouse is now: pushed against the border of the screen, the edge goes all the way.</param>
        public static PixelRect DragHandle(PixelRect orig, int handle, int dx, int dy, int x, int y, int w, int h)
        {
            int l = orig.X, t = orig.Y, r = orig.X + orig.Width, b = orig.Y + orig.Height;
            if (handle is 0 or 6 or 7) l = Edge(l, dx, x, w);
            if (handle is 2 or 3 or 4) r = Edge(r, dx, x, w);
            if (handle is 0 or 1 or 2) t = Edge(t, dy, y, h);
            if (handle is 4 or 5 or 6) b = Edge(b, dy, y, h);
            Order(ref l, ref r, w);
            Order(ref t, ref b, h);
            return new PixelRect(l, t, r - l, b - t);
        }

        private static int Edge(int edge, int delta, int mouse, int size)
        {
            if (delta > 0 && mouse >= size - 1) return size;
            if (delta < 0 && mouse <= 0) return 0;
            return Limit(edge + delta, 0, size);
        }

        /// <summary>An edge may be dragged past the opposite one; keeps them in order and a minimum apart, inside the screen.</summary>
        private static void Order(ref int a, ref int b, int size)
        {
            if (a > b) (a, b) = (b, a);
            if (b - a >= MinSize) return;
            b = Math.Min(size, a + MinSize);
            a = Math.Max(0, b - MinSize);
        }

        private static int Limit(int value, int min, int max) => Math.Max(min, Math.Min(Math.Max(min, max), value));

        /// <summary>
        /// Where the size label goes: above the selection if it can, otherwise the first place near it that is on
        /// the monitor and clear of <paramref name="avoid"/> (action bar, help). All in the same units.
        /// </summary>
        public static Point PlaceLabel(Rect sel, Rect monitor, Size label, IReadOnlyList<Rect> avoid)
        {
            const double gap = 6;
            double w = label.Width, h = label.Height;
            double Fit(double x) => Math.Max(monitor.Left + 4, Math.Min(x, monitor.Right - w - 4));
            double top = Math.Max(sel.Top, monitor.Top), bottom = Math.Min(sel.Bottom, monitor.Bottom);

            var places = new List<Point> { new Point(Fit(sel.Left), sel.Top - gap - h) };
            // Inside, only when it leaves most of the selection in sight.
            bool roomy = sel.Width >= w * 1.5 && sel.Height >= h * 3;
            if (roomy)
            {
                places.Add(new Point(Fit(sel.Left + gap), top + gap));
                places.Add(new Point(Fit(sel.Right - gap - w), top + gap));
            }
            places.Add(new Point(Fit(sel.Left), sel.Bottom + gap));
            places.Add(new Point(sel.Right + gap, top));
            places.Add(new Point(sel.Left - gap - w, top));
            places.Add(new Point(sel.Right + gap, bottom - h));
            places.Add(new Point(sel.Left - gap - w, bottom - h));
            places.Add(new Point(Fit(sel.Left + gap), top + gap));
            places.Add(new Point(Fit(sel.Left + gap), bottom - gap - h));

            foreach (var p in places)
            {
                var r = new Rect(p, label);
                if (r.Left < monitor.Left || r.Top < monitor.Top || r.Right > monitor.Right || r.Bottom > monitor.Bottom) continue;
                bool free = true;
                foreach (var a in avoid)
                {
                    if (!r.Intersects(a)) continue;
                    free = false;
                    break;
                }
                if (free) return p;
            }
            return new Point(Fit(sel.Left), Math.Max(monitor.Top + 4, Math.Min(sel.Top - gap - h, monitor.Bottom - h - 4)));
        }
    }
}
