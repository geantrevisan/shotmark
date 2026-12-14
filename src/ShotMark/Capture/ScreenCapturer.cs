using System.Collections.Generic;
using Avalonia;
using Avalonia.Media.Imaging;
using ShotMark.Core;
using ShotMark.Platform;

namespace ShotMark.Capture
{
    /// <summary>Grabs the screen and lists the rectangles the user can snap to (through the platform backend).</summary>
    public static class ScreenCapturer
    {
        private static IPlatform Platform => PlatformServices.Current;

        /// <summary>The bounding box of all monitors, in physical pixels.</summary>
        public static PixelRect VirtualScreen => Platform.VirtualScreen;

        public static Bitmap CaptureVirtualScreen(out PixelRect bounds, bool includeCursor = false)
        {
            bounds = VirtualScreen;
            return CaptureRectangle(bounds, includeCursor);
        }

        public static Bitmap CaptureRectangle(PixelRect bounds, bool includeCursor = false) =>
            ImageUtil.FromBgra(Platform.CaptureScreen(bounds, includeCursor), bounds.Width, bounds.Height);

        /// <summary>
        /// Visible top-level windows (top of the z-order first) followed by the monitors,
        /// as rectangles relative to the virtual screen's top-left corner.
        /// </summary>
        public static List<SnapRegion> GetSnapRegions(PixelRect virtualScreen)
        {
            var list = Platform.GetWindowRegions(virtualScreen);
            foreach (var m in Platform.Monitors)
            {
                var b = m.Bounds;
                list.Add(new SnapRegion(new PixelRect(b.X - virtualScreen.X, b.Y - virtualScreen.Y, b.Width, b.Height), System.IntPtr.Zero, "Tela"));
            }
            return list;
        }

        /// <summary>UI elements under a screen point of a window, smallest first (see <see cref="IPlatform.GetElementChain"/>).</summary>
        public static List<SnapRegion> ElementChain(System.IntPtr window, int screenX, int screenY, PixelRect virtualScreen, PixelRect windowRect) =>
            Platform.GetElementChain(window, screenX, screenY, virtualScreen, windowRect);

        public static System.IntPtr ResolveTargetWindow(System.IntPtr foreground) => Platform.ResolveTargetWindow(foreground);

        /// <summary>Visible bounds of a window in physical screen pixels.</summary>
        public static PixelRect GetWindowBounds(System.IntPtr window) => Platform.GetWindowBounds(window);

        /// <summary>Work area (monitor minus taskbar) of the monitor containing a virtual-screen-relative pixel.</summary>
        public static PixelRect WorkAreaAt(PixelRect virtualScreen, int x, int y)
        {
            var b = Monitor(virtualScreen, x, y).WorkArea;
            return new PixelRect(b.X - virtualScreen.X, b.Y - virtualScreen.Y, b.Width, b.Height);
        }

        /// <summary>The monitor containing a virtual-screen-relative pixel.</summary>
        public static PixelRect MonitorAt(PixelRect virtualScreen, int x, int y)
        {
            var b = Monitor(virtualScreen, x, y).Bounds;
            return new PixelRect(b.X - virtualScreen.X, b.Y - virtualScreen.Y, b.Width, b.Height);
        }

        private static MonitorInfo Monitor(PixelRect virtualScreen, int x, int y) =>
            UI.WindowFit.MonitorAt(new PixelPoint(x + virtualScreen.X, y + virtualScreen.Y));
    }
}
