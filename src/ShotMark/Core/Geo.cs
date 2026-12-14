using System;
using Avalonia;

namespace ShotMark.Core
{
    /// <summary>
    /// Small geometry helpers. Avalonia's Rect/Vector are immutable and do not normalise themselves,
    /// so the operations the annotations rely on live here.
    /// </summary>
    public static class Geo
    {
        /// <summary>The rectangle spanned by two opposite corners, in any order.</summary>
        public static Rect RectFrom(Point a, Point b) =>
            new Rect(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

        /// <summary>Grows a rectangle so it contains the point.</summary>
        public static Rect Union(Rect r, Point p)
        {
            double l = Math.Min(r.X, p.X), t = Math.Min(r.Y, p.Y);
            double rr = Math.Max(r.Right, p.X), b = Math.Max(r.Bottom, p.Y);
            return new Rect(l, t, rr - l, b - t);
        }

        /// <summary>Shrinks a rectangle on every side; null when nothing is left.</summary>
        public static Rect? Deflate(Rect r, double pad)
        {
            double w = r.Width - pad * 2, h = r.Height - pad * 2;
            if (w < 0 || h < 0) return null;
            return new Rect(r.X + pad, r.Y + pad, w, h);
        }

        /// <summary>The vector from <paramref name="b"/> to <paramref name="a"/> (in Avalonia, Point - Point is a Point).</summary>
        public static Vector Diff(Point a, Point b) => new Vector(a.X - b.X, a.Y - b.Y);

        /// <summary>Unit vector (zero stays zero).</summary>
        public static Vector Unit(Vector v)
        {
            double len = v.Length;
            return len < 1e-12 ? default : v / len;
        }

        public static double Dot(Vector a, Vector b) => a.X * b.X + a.Y * b.Y;

        /// <summary>The whole-pixel rectangle covering <paramref name="r"/>.</summary>
        public static PixelRect ToPixelRect(Rect r)
        {
            int x = (int)Math.Floor(r.X), y = (int)Math.Floor(r.Y);
            return new PixelRect(x, y, Math.Max(0, (int)Math.Ceiling(r.Right) - x), Math.Max(0, (int)Math.Ceiling(r.Bottom) - y));
        }

        public static Rect ToRect(PixelRect r) => new Rect(r.X, r.Y, r.Width, r.Height);
    }
}
