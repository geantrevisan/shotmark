using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace ShotMark.Platform
{
    /// <summary>
    /// Backend used when there is none for this system (and by tools/tests): nothing here touches the
    /// operating system directly. Screens come from Avalonia; capture, hotkeys, OCR, video and the
    /// clipboard report that they are unavailable instead of failing in surprising ways.
    /// </summary>
    public sealed class NullPlatform : IPlatform
    {
        private const string Unavailable = "Este recurso ainda não está disponível neste sistema.";

        public string Name => "Genérico";

        // ---- screens & capture ----

        public IReadOnlyList<MonitorInfo> Monitors
        {
            get
            {
                var screens = FindScreens();
                if (screens != null && screens.All.Count > 0)
                {
                    return screens.All
                        .Select(s => new MonitorInfo(s.Bounds, s.WorkingArea, s.Scaling, s.IsPrimary))
                        .ToList();
                }
                var fallback = new PixelRect(0, 0, 1920, 1080);
                return new[] { new MonitorInfo(fallback, fallback, 1.0, true) };
            }
        }

        public PixelRect VirtualScreen
        {
            get
            {
                var monitors = Monitors;
                var r = monitors[0].Bounds;
                for (int i = 1; i < monitors.Count; i++) r = r.Union(monitors[i].Bounds);
                return r;
            }
        }

        public byte[] CaptureScreen(PixelRect area, bool includeCursor) =>
            throw new PlatformNotSupportedException(CaptureProblem);

        public bool SingleOverlaySpansMonitors => true;

        public string? CaptureProblem => "A captura de tela ainda não está disponível neste sistema.";

        // ---- windows ----

        public List<SnapRegion> GetWindowRegions(PixelRect virtualScreen) => new List<SnapRegion>();
        public IntPtr GetForegroundWindow() => IntPtr.Zero;
        public IntPtr ResolveTargetWindow(IntPtr foreground) => foreground;
        public PixelRect GetWindowBounds(IntPtr window) => default;

        public List<SnapRegion> GetElementChain(IntPtr window, int screenX, int screenY, PixelRect virtualScreen, PixelRect windowRect) =>
            new List<SnapRegion>();

        // ---- input ----

        public PixelPoint GetCursorPosition() => default;
        public void SetCursorPosition(int x, int y) { }
        public void ScrollWheel(int notchesDown) { }

        public bool SupportsGlobalHotkeys => false;
        public IHotkeyBackend CreateHotkeys() => new NoHotkeys();

        public IDisposable? HookCaptureKeys(Action<PrintScreenAction> onPress, bool printScreen, bool winShiftS) => null;

        // ---- services ----

        public bool OcrAvailable => false;

        public Task<string> RecognizeTextAsync(Bitmap image) =>
            Task.FromException<string>(new PlatformNotSupportedException("O reconhecimento de texto (OCR) ainda não está disponível neste sistema."));

        public IVideoEncoder CreateVideoEncoder(string path, int width, int height, int fps) =>
            throw new PlatformNotSupportedException("A gravação em vídeo (MP4) ainda não está disponível neste sistema.");

        public bool IsStartupRegistered() => false;
        public void ApplyStartup(bool enabled) { }

        public bool SetClipboardImage(Bitmap image) => false;
        public Func<bool> PrepareClipboardImage(Bitmap image) => () => false;
        public Bitmap? GetClipboardImage() => null;
        public long ClipboardToken => 0;
        public bool SetClipboardFiles(IReadOnlyList<string> paths) => false;

        // ---- native window tweaks ----

        public void ApplyTraits(Window window, WindowTraits traits) { }

        public void SetPixelBounds(Window window, PixelRect bounds, bool topmost, bool activate)
        {
            // Best effort with what Avalonia offers: position is in pixels, size in units of the window's scale.
            double scale = window.DesktopScaling > 0 ? window.DesktopScaling : 1.0;
            window.Topmost = topmost;
            window.Position = bounds.Position;
            window.Width = bounds.Width / scale;
            window.Height = bounds.Height / scale;
            if (activate) window.Activate();
        }

        public void ForceForeground(Window window)
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
        }

        // ---- helpers ----

        private static Screens? FindScreens()
        {
            if (!Dispatcher.UIThread.CheckAccess()) return null;
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                foreach (var w in desktop.Windows)
                {
                    if (w.Screens != null) return w.Screens;
                }
            }
            return null;
        }

        /// <summary>Remembers nothing and registers nothing: every combination is reported as unavailable.</summary>
        private sealed class NoHotkeys : IHotkeyBackend
        {
            public bool Register(uint modifiers, uint virtualKey, Action action) => false;
            public void UnregisterAll() { }
            public void Dispose() { }
        }
    }
}
