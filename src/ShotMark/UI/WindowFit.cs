using System;
using Avalonia;
using Avalonia.Controls;
using ShotMark.Platform;
using ShotMark.Services;

namespace ShotMark.UI
{
    /// <summary>
    /// Sizes a window to the monitor it opens on (the one under the mouse), so it looks right on a
    /// 1366×768 laptop, with 125–175 % display scaling or on a 4K monitor — instead of a fixed size
    /// that can be larger than the screen or tiny on big monitors. A saved position is reused when it
    /// still fits one of the current monitors.
    /// </summary>
    public static class WindowFit
    {
        public static void SizeToMonitor(Window window, double widthFraction, double heightFraction, double maxWidth, double maxHeight,
            int[]? savedBounds = null, bool savedMaximized = false, bool maximizeOnSmallScreens = false)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            try
            {
                // Before the window exists: Avalonia then creates it at the right place and size.
                Place(window, widthFraction, heightFraction, maxWidth, maxHeight, savedBounds, savedMaximized, maximizeOnSmallScreens);
            }
            catch (Exception ex)
            {
                Log.Error("Posicionar janela", ex);
            }
        }

        private static void Place(Window w, double widthFraction, double heightFraction, double maxWidth, double maxHeight,
            int[]? savedBounds, bool savedMaximized, bool maximizeOnSmallScreens)
        {
            var platform = PlatformServices.Current;
            MonitorInfo monitor;
            PixelRect target;
            bool maximize;

            if (Usable(savedBounds, out var savedMonitor) is PixelRect saved)
            {
                target = saved;
                monitor = savedMonitor;
                maximize = savedMaximized;
            }
            else
            {
                monitor = MonitorAt(platform.GetCursorPosition());
                var work = monitor.WorkArea;
                double s = monitor.Scale;
                double workW = work.Width / s, workH = work.Height / s;
                double width = Math.Min(workW, Math.Max(Math.Min(w.MinWidth, workW), Math.Min(maxWidth, workW * widthFraction)));
                double height = Math.Min(workH, Math.Max(Math.Min(w.MinHeight, workH), Math.Min(maxHeight, workH * heightFraction)));
                int pw = (int)Math.Round(width * s), ph = (int)Math.Round(height * s);
                target = new PixelRect(work.X + (work.Width - pw) / 2, work.Y + (work.Height - ph) / 2, pw, ph);
                maximize = maximizeOnSmallScreens && (workW < 1100 || workH < 700);
            }

            double scale = monitor.Scale;
            // Never demand more room than the screen has.
            w.MinWidth = Math.Min(w.MinWidth, monitor.WorkArea.Width / scale);
            w.MinHeight = Math.Min(w.MinHeight, monitor.WorkArea.Height / scale);

            w.Position = new PixelPoint(target.X, target.Y);
            w.Width = target.Width / scale;
            w.Height = target.Height / scale;
            if (maximize) w.WindowState = WindowState.Maximized;
        }

        /// <summary>The monitor containing a screen pixel (the primary one when none does).</summary>
        public static MonitorInfo MonitorAt(PixelPoint p)
        {
            var monitors = PlatformServices.Current.Monitors;
            foreach (var m in monitors)
            {
                // Not PixelRect.Contains: that one also accepts the right and bottom edges, which belong to the next monitor.
                if (m.Bounds.ContainsExclusive(p)) return m;
            }
            foreach (var m in monitors)
            {
                if (m.IsPrimary) return m;
            }
            return monitors.Count > 0 ? monitors[0] : new MonitorInfo(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1080), 1.0, true);
        }

        /// <summary>The saved rectangle, if it is still (mostly) on a monitor and not larger than it.</summary>
        private static PixelRect? Usable(int[]? b, out MonitorInfo monitor)
        {
            monitor = default;
            if (b == null || b.Length != 4 || b[2] < 300 || b[3] < 200) return null;
            var r = new PixelRect(b[0], b[1], b[2], b[3]);
            foreach (var m in PlatformServices.Current.Monitors)
            {
                var wa = m.WorkArea;
                var inter = wa.Intersect(r);
                bool mostlyVisible = (long)inter.Width * inter.Height >= (long)r.Width * r.Height * 6 / 10;
                bool fits = r.Width <= wa.Width + 16 && r.Height <= wa.Height + 16;
                if (mostlyVisible && fits)
                {
                    monitor = m;
                    return r;
                }
            }
            return null;
        }
    }
}
