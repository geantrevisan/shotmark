using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using ShotMark.Core;
using ShotMark.Services;

namespace ShotMark.Platform.Linux
{
    /// <summary>
    /// Linux backend. X11 is the complete one: XRandR monitors, MIT-SHM screen grabs, EWMH window
    /// list, key grabs for global hotkeys. On Wayland only what the protocol allows is available:
    /// whole-desktop pictures through the portal or the compositor's screenshot tool, no global
    /// hotkeys, and window/pointer information for XWayland clients only.
    ///
    /// Coordinates are X root-window pixels: the origin is the top-left corner of the X screen (the
    /// bounding box of all monitors), which is also what Avalonia uses for window positions here.
    /// </summary>
    public sealed class LinuxPlatform : IPlatform
    {
        private readonly bool _wayland;
        private readonly X11Session? _x;
        private readonly WaylandCapture? _waylandCapture;
        private readonly AtSpi _atSpi = new AtSpi();
        private readonly LinuxClipboard _clipboard;
        private PixelSize _waylandSize;

        public LinuxPlatform()
        {
            _wayland = string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase)
                       || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
            _x = X11Session.TryOpen(); // on Wayland this is XWayland, when it is running
            if (_wayland) _waylandCapture = new WaylandCapture();
            _clipboard = new LinuxClipboard(_wayland, _x);
            Log.Info("Plataforma: " + Name + (_x == null ? " (sem servidor X)" : ""));
        }

        public string Name => _wayland ? "Linux (Wayland)" : "Linux (X11)";

        /// <summary>The X screen is one surface: a single override-redirect window covers every monitor (see X11Session.SetBounds).</summary>
        public bool SingleOverlaySpansMonitors => true;

        // ---- screens & capture ----

        public IReadOnlyList<MonitorInfo> Monitors
        {
            get
            {
                if (_x != null) return _x.GetMonitors();
                var size = FallbackSize();
                var all = new PixelRect(0, 0, size.Width, size.Height);
                return new[] { new MonitorInfo(all, all, 1.0, true) };
            }
        }

        public PixelRect VirtualScreen
        {
            get
            {
                var monitors = Monitors;
                PixelRect box = monitors[0].Bounds;
                for (int i = 1; i < monitors.Count; i++) box = box.Union(monitors[i].Bounds);
                return box;
            }
        }

        /// <summary>Without any X server the only way to learn the desktop size is to look at one capture.</summary>
        private PixelSize FallbackSize()
        {
            if (_waylandSize.Width > 0) return _waylandSize;
            _waylandSize = new PixelSize(1920, 1080); // remembered too: asking may show a permission dialog
            try
            {
                if (_waylandCapture?.CaptureDesktop(false) is WaylandCapture.Frame frame) _waylandSize = new PixelSize(frame.Width, frame.Height);
            }
            catch (Exception ex)
            {
                Log.Error("Descobrir o tamanho da tela", ex);
            }
            return _waylandSize;
        }

        public byte[] CaptureScreen(PixelRect area, bool includeCursor)
        {
            if (area.Width <= 0 || area.Height <= 0) return Array.Empty<byte>();
            // On Wayland the X screen (XWayland) is no substitute: it is black where the native windows are.
            if (_waylandCapture != null) return Crop(_waylandCapture.CaptureDesktop(includeCursor), area, VirtualScreen);
            if (_x == null) throw new ScreenCaptureException(CaptureProblem!);
            try
            {
                return _x.Capture(area, includeCursor);
            }
            catch (Exception ex)
            {
                throw new ScreenCaptureException("O servidor gráfico (X11) não entregou a imagem da tela. Tente de novo.", ex);
            }
        }

        private static byte[] Black(int width, int height)
        {
            var data = new byte[width * height * 4];
            MemoryMarshal.Cast<byte, uint>(data.AsSpan()).Fill(0xFF000000);
            return data;
        }

        /// <summary>
        /// Cuts <paramref name="area"/> out of a whole-desktop picture. The picture is in real pixels
        /// while XWayland may describe a scaled desktop, so the area is mapped proportionally.
        /// </summary>
        private static byte[] Crop(WaylandCapture.Frame frame, PixelRect area, PixelRect desktop)
        {
            byte[] result = Black(area.Width, area.Height);
            if (desktop.Width <= 0 || desktop.Height <= 0) return result;
            double sx = frame.Width / (double)desktop.Width, sy = frame.Height / (double)desktop.Height;
            var src = MemoryMarshal.Cast<byte, uint>(frame.Bgra.AsSpan());
            var dst = MemoryMarshal.Cast<byte, uint>(result.AsSpan());
            for (int y = 0; y < area.Height; y++)
            {
                int fy = (int)((area.Y - desktop.Y + y + 0.5) * sy);
                if (fy < 0 || fy >= frame.Height) continue;
                for (int x = 0; x < area.Width; x++)
                {
                    int fx = (int)((area.X - desktop.X + x + 0.5) * sx);
                    if (fx < 0 || fx >= frame.Width) continue;
                    dst[y * area.Width + x] = src[fy * frame.Width + fx] | 0xFF000000;
                }
            }
            return result;
        }

        public string? CaptureProblem
        {
            get
            {
                if (_wayland)
                {
                    if (_waylandCapture != null && _waylandCapture.AnyMethodPresent()) return null;
                    return "Nesta sessão Wayland o ShotMark não consegue capturar a tela: instale o xdg-desktop-portal do seu ambiente " +
                           "(ou o grim, o gnome-screenshot ou o spectacle).";
                }
                if (_x == null)
                    return "Não foi possível conectar ao servidor gráfico (X11). Verifique se a variável DISPLAY está definida.";
                return null;
            }
        }

        /// <summary>
        /// Recording takes a picture per frame. grim can do that a few times per second; the portal and the
        /// desktop's screenshot tools take their time, flash, play a sound or ask for permission on each one.
        /// </summary>
        public string? RecordingProblem => _waylandCapture == null || _waylandCapture.Method == "grim"
            ? null
            : "Neste ambiente Wayland não dá para gravar a tela: o sistema só entrega fotos, uma de cada vez. " +
              "Para gravar vídeo ou GIF, entre no sistema com uma sessão X11 (Xorg), ou use um ambiente compatível com o grim (Sway, Hyprland e parecidos).";

        public string? ScrollCaptureProblem => !_wayland
            ? null
            : "A captura com rolagem não funciona no Wayland, que não deixa um programa rolar a janela de outro. " +
              "Entre no sistema com uma sessão X11 (Xorg), ou capture a página em partes.";

        public int MaxRecordingFps => _wayland ? 10 : 60;

        // ---- windows ----

        public List<SnapRegion> GetWindowRegions(PixelRect virtualScreen)
        {
            if (_x == null) return new List<SnapRegion>();
            try
            {
                var log = DiagnosticsEnabled ? new StringBuilder() : null;
                var list = _x.GetWindowRegions(virtualScreen, log);
                if (log != null)
                {
                    try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "regions-debug.txt"), log.ToString()); }
                    catch (Exception) { /* diagnostics only */ }
                }
                return list;
            }
            catch (Exception ex)
            {
                Log.Error("Listar janelas", ex);
                return new List<SnapRegion>();
            }
        }

        /// <summary>Create a file named "debug.flag" next to the executable to log window detection.</summary>
        private static bool DiagnosticsEnabled => File.Exists(Path.Combine(AppContext.BaseDirectory, "debug.flag"));

        public IntPtr GetForegroundWindow() => _x?.GetActiveWindow() ?? IntPtr.Zero;

        public IntPtr ResolveTargetWindow(IntPtr foreground) => _x?.ResolveTargetWindow(foreground) ?? IntPtr.Zero;

        public PixelRect GetWindowBounds(IntPtr window) => _x?.GetWindowBounds(window) ?? default;

        public List<SnapRegion> GetElementChain(IntPtr window, int screenX, int screenY, PixelRect virtualScreen, PixelRect windowRect)
        {
            try
            {
                if (_x == null || window == IntPtr.Zero) return new List<SnapRegion>();
                int pid = _x.GetWindowPid(window);
                if (pid == Environment.ProcessId) return new List<SnapRegion>();
                return _atSpi.Chain(pid, window, screenX, screenY, virtualScreen, windowRect);
            }
            catch (Exception)
            {
                return new List<SnapRegion>();
            }
        }

        // ---- input ----

        public PixelPoint GetCursorPosition() => _x?.GetCursor() ?? default;

        public void SetCursorPosition(int x, int y) => _x?.SetCursor(x, y);

        public void ScrollWheel(int notchesDown) => _x?.Scroll(notchesDown);

        /// <summary>A Wayland compositor never delivers keys grabbed through XWayland while a native window has the focus.</summary>
        public bool SupportsGlobalHotkeys => !_wayland && _x != null;

        public IHotkeyBackend CreateHotkeys() => SupportsGlobalHotkeys ? new X11Hotkeys() : new NoHotkeys();

        public IDisposable? HookCaptureKeys(Action<PrintScreenAction> onPress, bool printScreen, bool winShiftS)
        {
            if (!printScreen || !SupportsGlobalHotkeys) return null;
            try
            {
                return X11PrintScreenHook.TryCreate(onPress);
            }
            catch (Exception ex)
            {
                Log.Error("Assumir a tecla Print Screen", ex);
                return null;
            }
        }

        private sealed class NoHotkeys : IHotkeyBackend
        {
            public bool Register(uint modifiers, uint virtualKey, Action action) => false;

            public void UnregisterAll()
            {
            }

            public void Dispose()
            {
            }
        }

        // ---- services ----

        public bool OcrAvailable => TesseractOcr.Available;

        public Task<string> RecognizeTextAsync(Bitmap image) => TesseractOcr.RecognizeAsync(image);

        public IVideoEncoder CreateVideoEncoder(string path, int width, int height, int fps) => new FfmpegEncoder(path, width, height, fps);

        public bool IsStartupRegistered() => LinuxStartup.IsRegistered();

        public void ApplyStartup(bool enabled) => LinuxStartup.Apply(enabled);

        public bool SetClipboardImage(Bitmap image) => _clipboard.SetImage(image);

        public Func<bool> PrepareClipboardImage(Bitmap image)
        {
            byte[] png = ImageUtil.CachedPng(image);
            return () => _clipboard.SetPng(png);
        }

        public Bitmap? GetClipboardImage() => _clipboard.GetImage();

        public long ClipboardToken => _clipboard.Token();

        public bool SetClipboardFiles(IReadOnlyList<string> paths) => _clipboard.SetFiles(paths);

        /// <summary>Text through the native selection: Avalonia's X11 clipboard does not serve other apps reliably.</summary>
        public bool SetClipboardText(string text) => _clipboard.SetText(text);

        // ---- native window tweaks ----

        private static nint Handle(Window window)
        {
            var handle = window.TryGetPlatformHandle();
            return handle != null && handle.HandleDescriptor == "XID" ? handle.Handle : 0;
        }

        /// <summary>X11 and Wayland have no way to leave a window out of the picture.</summary>
        public bool CanExcludeFromCapture => false;

        public void ApplyTraits(Window window, WindowTraits traits)
        {
            try
            {
                nint xid = Handle(window);
                if (_x == null || xid == 0) return;
                _x.SetClickThrough(xid, (traits & WindowTraits.ClickThrough) != 0);
                if ((traits & WindowTraits.DarkTitleBar) != 0) _x.SetDarkVariant(xid);
                if ((traits & WindowTraits.NoFocus) != 0) _x.RefuseFocus(xid);
                // ExcludeFromCapture: X11 has no way to hide a window from XGetImage; callers keep such windows out of the captured area.
            }
            catch (Exception ex)
            {
                Log.Error("Ajustar janela", ex);
            }
        }

        public void SetPixelBounds(Window window, PixelRect bounds, bool topmost, bool activate)
        {
            try
            {
                nint xid = Handle(window);
                if (_x == null || xid == 0)
                {
                    // No native handle to work with: let Avalonia do what it can.
                    double scale = window.DesktopScaling > 0 ? window.DesktopScaling : 1.0;
                    window.Position = bounds.Position;
                    window.Width = bounds.Width / scale;
                    window.Height = bounds.Height / scale;
                    window.Topmost = topmost;
                    if (activate) window.Activate();
                    return;
                }
                _x.SetBounds(xid, bounds, topmost, activate);
            }
            catch (Exception ex)
            {
                Log.Error("Posicionar janela", ex);
            }
        }

        public void ForceForeground(Window window)
        {
            try
            {
                nint xid = Handle(window);
                if (_x == null || xid == 0)
                {
                    window.Activate();
                    return;
                }
                _x.ForceForeground(xid);
            }
            catch (Exception ex)
            {
                Log.Error("Trazer janela para frente", ex);
            }
        }
    }
}
