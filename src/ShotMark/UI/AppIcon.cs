using System;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;

namespace ShotMark.UI
{
    /// <summary>
    /// The application icon (blue circle with a white viewfinder), drawn in code so it is sharp at any size
    /// and needs no image file on any system. UI thread only.
    /// </summary>
    public static class AppIcon
    {
        private static WindowIcon? _window;

        /// <summary>Icon for windows, the taskbar and the tray.</summary>
        public static WindowIcon Window => _window ??= Create();

        /// <summary>The icon as a square bitmap of <paramref name="size"/> pixels.</summary>
        public static Bitmap Bitmap(int size)
        {
            size = Math.Max(8, size);
            var rtb = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
            using (var dc = rtb.CreateDrawingContext())
            {
                Draw(dc, size);
            }
            return rtb;
        }

        /// <summary>Draws the icon in a square of <paramref name="size"/> units at the origin (the artwork is designed on a 32 × 32 grid).</summary>
        public static void Draw(DrawingContext dc, double size)
        {
            double k = size / 32.0;
            using (dc.PushTransform(Matrix.CreateScale(k, k)))
            {
                dc.DrawEllipse(new ImmutableSolidColorBrush(Color.FromRgb(59, 130, 246)), null, new Point(16, 16), 15, 15);

                var pen = new ImmutablePen(Brushes.White, 2.5, null, PenLineCap.Flat, PenLineJoin.Miter);
                // Viewfinder corners
                Corner(dc, pen, new Point(9, 14), new Point(9, 9), new Point(14, 9));
                Corner(dc, pen, new Point(18, 9), new Point(23, 9), new Point(23, 14));
                Corner(dc, pen, new Point(23, 18), new Point(23, 23), new Point(18, 23));
                Corner(dc, pen, new Point(14, 23), new Point(9, 23), new Point(9, 18));

                dc.DrawEllipse(Brushes.White, null, new Point(16, 16), 2.5, 2.5);
            }
        }

        private static void Corner(DrawingContext dc, IPen pen, Point a, Point b, Point c)
        {
            var g = new StreamGeometry();
            using (var gc = g.Open())
            {
                gc.BeginFigure(a, false);
                gc.LineTo(b);
                gc.LineTo(c);
                gc.EndFigure(false);
            }
            dc.DrawGeometry(null, pen, g);
        }

        private static WindowIcon Create()
        {
            if (OperatingSystem.IsWindows())
            {
                // Windows picks the best size for each place (title bar, taskbar, Alt+Tab) from a multi-size .ico.
                var ms = new MemoryStream();
                WriteIco(ms, 16, 20, 24, 32, 40, 48, 64, 256);
                ms.Position = 0;
                return new WindowIcon(ms);
            }
            return new WindowIcon(Bitmap(256));
        }

        /// <summary>Writes the icon as an .ico file with one PNG-compressed image per size.</summary>
        public static void WriteIco(Stream stream, params int[] sizes)
        {
            var images = new byte[sizes.Length][];
            for (int i = 0; i < sizes.Length; i++)
            {
                using var ms = new MemoryStream();
                Bitmap(sizes[i]).Save(ms);
                images[i] = ms.ToArray();
            }

            var w = new BinaryWriter(stream);
            w.Write((ushort)0);
            w.Write((ushort)1);
            w.Write((ushort)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                w.Write((byte)0);
                w.Write((byte)0);
                w.Write((ushort)1);
                w.Write((ushort)32);
                w.Write(images[i].Length);
                w.Write(offset);
                offset += images[i].Length;
            }
            foreach (var image in images) w.Write(image);
            w.Flush();
        }
    }
}
