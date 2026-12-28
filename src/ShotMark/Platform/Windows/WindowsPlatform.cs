using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Microsoft.Win32;
using ShotMark.Core;
using ShotMark.Services;

namespace ShotMark.Platform.Windows
{
    /// <summary>Windows 10/11: GDI screen grabs, Win32 windows and hotkeys, UI Automation, the built-in OCR and Media Foundation.</summary>
    public sealed class WindowsPlatform : IPlatform
    {
        public string Name => "Windows";

        // ---- screens & capture -------------------------------------------------------

        /// <summary>The bounding box of all monitors, in physical pixels.</summary>
        public PixelRect VirtualScreen => new PixelRect(
            NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN),
            NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN),
            NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN),
            NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN));

        public IReadOnlyList<MonitorInfo> Monitors
        {
            get
            {
                var list = new List<MonitorInfo>();
                NativeMethods.MonitorEnumProc callback = (hMonitor, _, _, _) =>
                {
                    var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
                    if (NativeMethods.GetMonitorInfo(hMonitor, ref mi))
                    {
                        list.Add(new MonitorInfo(ToRect(mi.rcMonitor), ToRect(mi.rcWork), ScaleOf(hMonitor),
                            (mi.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0));
                    }
                    return true;
                };
                NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
                GC.KeepAlive(callback);
                return list;
            }
        }

        /// <summary>Display scaling of a monitor (1.0 = 100 %).</summary>
        private static double ScaleOf(IntPtr monitor)
        {
            try
            {
                if (NativeMethods.GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi > 0)
                    return dpi / 96.0;
            }
            catch (Exception)
            {
                // Older systems: assume 100 %.
            }
            return 1.0;
        }

        public bool SingleOverlaySpansMonitors => true;

        public string? CaptureProblem => null;

        public byte[] CaptureScreen(PixelRect area, bool includeCursor)
        {
            int w = area.Width, h = area.Height;
            if (w <= 0 || h <= 0) return Array.Empty<byte>();

            IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
            IntPtr memDc = IntPtr.Zero, dib = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                memDc = NativeMethods.CreateCompatibleDC(screenDc);
                var header = new NativeMethods.BITMAPINFOHEADER
                {
                    biSize = Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h, // top-down
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = NativeMethods.BI_RGB,
                };
                dib = NativeMethods.CreateDIBSection(screenDc, ref header, NativeMethods.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
                if (memDc == IntPtr.Zero || dib == IntPtr.Zero || bits == IntPtr.Zero)
                    throw new InvalidOperationException("Não foi possível criar o bitmap para a captura de tela.");
                old = NativeMethods.SelectObject(memDc, dib);

                if (!NativeMethods.BitBlt(memDc, 0, 0, w, h, screenDc, area.X, area.Y, NativeMethods.SRCCOPY))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if (includeCursor) DrawCursor(memDc, area);
                NativeMethods.GdiFlush();

                var bytes = GC.AllocateUninitializedArray<byte>(w * 4 * h);
                Marshal.Copy(bits, bytes, 0, bytes.Length);
                // Opaque alpha (GDI leaves it undefined).
                ImageUtil.MakeOpaque(bytes);
                return bytes;
            }
            finally
            {
                if (old != IntPtr.Zero) NativeMethods.SelectObject(memDc, old);
                if (dib != IntPtr.Zero) NativeMethods.DeleteObject(dib);
                if (memDc != IntPtr.Zero) NativeMethods.DeleteDC(memDc);
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private static void DrawCursor(IntPtr hdc, PixelRect bounds)
        {
            var ci = new NativeMethods.CURSORINFO { cbSize = Marshal.SizeOf<NativeMethods.CURSORINFO>() };
            if (!NativeMethods.GetCursorInfo(ref ci) || (ci.flags & NativeMethods.CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero) return;

            int hotX = 0, hotY = 0;
            if (NativeMethods.GetIconInfo(ci.hCursor, out var info))
            {
                hotX = info.xHotspot;
                hotY = info.yHotspot;
                if (info.hbmMask != IntPtr.Zero) NativeMethods.DeleteObject(info.hbmMask);
                if (info.hbmColor != IntPtr.Zero) NativeMethods.DeleteObject(info.hbmColor);
            }

            NativeMethods.DrawIconEx(hdc, ci.ptScreenPos.X - hotX - bounds.X, ci.ptScreenPos.Y - hotY - bounds.Y,
                ci.hCursor, 0, 0, 0, IntPtr.Zero, NativeMethods.DI_NORMAL);
        }

        // ---- windows -----------------------------------------------------------------

        /// <summary>
        /// Visible top-level windows (top of the z-order first), as rectangles relative to the
        /// virtual screen's top-left corner.
        /// </summary>
        public List<SnapRegion> GetWindowRegions(PixelRect virtualScreen)
        {
            var list = new List<SnapRegion>();
            var log = DiagnosticsEnabled ? new StringBuilder() : null;
            IntPtr shell = NativeMethods.GetShellWindow();
            var monitors = new List<PixelRect>();
            foreach (var m in Monitors) monitors.Add(m.Bounds);

            NativeMethods.EnumWindowsProc callback = (hWnd, _) =>
            {
                if (hWnd == shell || !NativeMethods.IsWindowVisible(hWnd) || NativeMethods.IsIconic(hWnd)) return true;

                // Skip windows that are hidden by DWM (e.g. suspended UWP apps on other desktops).
                if (NativeMethods.DwmGetWindowAttribute(hWnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;

                // Extended frame bounds exclude the invisible resize borders of Windows 10/11.
                var rect = GetWindowBounds(hWnd);

                long exStyle = NativeMethods.GetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE).ToInt64();
                string cls = ClassName(hWnd);
                string? skip = SkipReason(hWnd, exStyle, cls, rect, monitors);
                log?.AppendLine($"{(skip == null ? "USE " : "skip")} 0x{hWnd.ToInt64():X8} ex=0x{exStyle:X8} {{X={rect.X},Y={rect.Y},Width={rect.Width},Height={rect.Height}}} class='{cls}' title='{Title(hWnd)}' {skip}");
                if (skip != null) return true;

                rect = Intersect(rect, virtualScreen);
                if (rect.Width < 8 || rect.Height < 8) return true;

                list.Add(new SnapRegion(new PixelRect(rect.X - virtualScreen.X, rect.Y - virtualScreen.Y, rect.Width, rect.Height), hWnd, "Janela"));
                return true;
            };
            NativeMethods.EnumWindows(callback, IntPtr.Zero);
            GC.KeepAlive(callback);

            if (log != null)
            {
                try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "regions-debug.txt"), log.ToString()); }
                catch (Exception) { /* diagnostics only */ }
            }
            return list;
        }

        /// <summary>Create a file named "debug.flag" next to ShotMark.exe to log window detection.</summary>
        private static bool DiagnosticsEnabled => File.Exists(Path.Combine(AppContext.BaseDirectory, "debug.flag"));

        /// <summary>
        /// Filters out windows the user cannot actually see or click: click-through overlays,
        /// desktop layers, and invisible full-screen helper windows that would otherwise
        /// "steal" the hover from the real windows beneath them.
        /// </summary>
        private static string? SkipReason(IntPtr hWnd, long exStyle, string cls, PixelRect rect, List<PixelRect> monitors)
        {
            // Our own untitled windows (overlay, recording frame, floating bar, message windows).
            NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == (uint)Environment.ProcessId && NativeMethods.GetWindowTextLength(hWnd) == 0)
                return "own helper window";

            if ((exStyle & NativeMethods.WS_EX_TRANSPARENT) != 0) return "click-through";
            if (cls == "Progman" || cls == "WorkerW") return "desktop";
            if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0 && NativeMethods.GetWindowTextLength(hWnd) == 0) return "untitled tool window";

            bool coversMonitor = monitors.Exists(m => Contains(rect, m));
            bool helperStyle = (exStyle & (NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW)) != 0;
            if (coversMonitor && (helperStyle || NativeMethods.GetWindowTextLength(hWnd) == 0)) return "full-screen overlay";
            return null;
        }

        private static string ClassName(IntPtr hWnd)
        {
            var sb = new StringBuilder(256);
            NativeMethods.GetClassName(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string Title(IntPtr hWnd)
        {
            var sb = new StringBuilder(256);
            NativeMethods.GetWindowText(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static readonly string[] ShellClasses =
        {
            "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow",
            "TopLevelWindowForOverflowXamlIsland", "Progman", "WorkerW", "#32768",
        };

        public IntPtr GetForegroundWindow() => NativeMethods.GetForegroundWindow();

        /// <summary>
        /// The window the user means by "active window". When the command comes from the tray icon or
        /// its menu, the foreground window is the taskbar (or our own menu); in that case the topmost
        /// ordinary application window — the one that was active before — is returned instead.
        /// </summary>
        public IntPtr ResolveTargetWindow(IntPtr foreground)
        {
            if (IsAppWindow(foreground, requireTitle: false)) return foreground;

            IntPtr found = IntPtr.Zero;
            NativeMethods.EnumWindowsProc callback = (hWnd, _) =>
            {
                long ex = NativeMethods.GetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE).ToInt64();
                if ((ex & NativeMethods.WS_EX_TOPMOST) != 0) return true; // pinned images, widgets, overlays
                if (!IsAppWindow(hWnd, requireTitle: true)) return true;
                found = hWnd;
                return false;
            };
            NativeMethods.EnumWindows(callback, IntPtr.Zero);
            GC.KeepAlive(callback);
            return found;
        }

        private bool IsAppWindow(IntPtr hWnd, bool requireTitle)
        {
            if (hWnd == IntPtr.Zero || hWnd == NativeMethods.GetShellWindow()) return false;
            if (!NativeMethods.IsWindowVisible(hWnd) || NativeMethods.IsIconic(hWnd)) return false;
            if (NativeMethods.DwmGetWindowAttribute(hWnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return false;
            long ex = NativeMethods.GetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            if ((ex & (NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_TRANSPARENT)) != 0) return false;
            if (Array.IndexOf(ShellClasses, ClassName(hWnd)) >= 0) return false;
            if (requireTitle && NativeMethods.GetWindowTextLength(hWnd) == 0) return false;
            var r = GetWindowBounds(hWnd);
            return r.Width > 1 && r.Height > 1;
        }

        /// <summary>Visible bounds of a window in physical screen pixels (without the invisible resize border).</summary>
        public PixelRect GetWindowBounds(IntPtr hWnd)
        {
            if (NativeMethods.DwmGetWindowAttribute(hWnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                    out NativeMethods.RECT r, Marshal.SizeOf<NativeMethods.RECT>()) != 0)
            {
                NativeMethods.GetWindowRect(hWnd, out r);
            }
            return ToRect(r);
        }

        public List<SnapRegion> GetElementChain(IntPtr window, int screenX, int screenY, PixelRect virtualScreen, PixelRect windowRect)
            => ElementPicker.Chain(window, screenX, screenY, virtualScreen, windowRect);

        private static PixelRect ToRect(NativeMethods.RECT r) => new PixelRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);

        /// <summary>True when <paramref name="inner"/> lies entirely inside <paramref name="outer"/>.</summary>
        private static bool Contains(PixelRect outer, PixelRect inner)
            => outer.X <= inner.X && inner.X + inner.Width <= outer.X + outer.Width
               && outer.Y <= inner.Y && inner.Y + inner.Height <= outer.Y + outer.Height;

        /// <summary>The common part of two rectangles (empty when they do not overlap).</summary>
        private static PixelRect Intersect(PixelRect a, PixelRect b)
        {
            int x1 = Math.Max(a.X, b.X), y1 = Math.Max(a.Y, b.Y);
            int x2 = Math.Min(a.X + a.Width, b.X + b.Width), y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);
            return x2 >= x1 && y2 >= y1 ? new PixelRect(x1, y1, x2 - x1, y2 - y1) : default;
        }

        // ---- input -------------------------------------------------------------------

        public PixelPoint GetCursorPosition()
        {
            NativeMethods.GetCursorPos(out var p);
            return new PixelPoint(p.X, p.Y);
        }

        public void SetCursorPosition(int x, int y) => NativeMethods.SetCursorPos(x, y);

        public void ScrollWheel(int notchesDown)
            => NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_WHEEL, 0, 0, -120 * notchesDown, IntPtr.Zero);

        public IHotkeyBackend CreateHotkeys() => new WindowsHotkeys();

        public bool CanTakeWinShiftS => true;

        public IDisposable? HookCaptureKeys(Action<PrintScreenAction> onPress, bool printScreen, bool winShiftS)
        {
            if (!printScreen && !winShiftS) return null;
            try
            {
                return new CaptureKeyHook(onPress, printScreen, winShiftS);
            }
            catch (Exception ex)
            {
                Log.Error("Não foi possível assumir as teclas de captura", ex);
                return null;
            }
        }

        // ---- services ----------------------------------------------------------------

        public bool OcrAvailable => WindowsOcr.Available;

        public Task<string> RecognizeTextAsync(Bitmap image) => WindowsOcr.RecognizeAsync(image);

        public IVideoEncoder CreateVideoEncoder(string path, int width, int height, int fps)
            => new MediaFoundationEncoder(path, width, height, fps);

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "ShotMark";

        /// <summary>True when the per-user Run entry exists (set by the installer or by ShotMark itself).</summary>
        public bool IsStartupRegistered()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
                return key?.GetValue(ValueName) != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Registers ShotMark to start with Windows (per-user Run key, no admin rights needed).</summary>
        public void ApplyStartup(bool enabled)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
                if (enabled)
                {
                    string exe = Environment.ProcessPath ?? System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "";
                    if (!string.IsNullOrEmpty(exe)) key.SetValue(ValueName, $"\"{exe}\" --tray");
                }
                else if (key.GetValue(ValueName) != null)
                {
                    key.DeleteValue(ValueName, throwOnMissingValue: false);
                }
            }
            catch (Exception)
            {
                // Policy may block the Run key; the setting simply has no effect then.
            }
        }

        // Task Manager and Windows' own settings leave the Run value alone and mark the entry here:
        // an odd first byte means disabled.
        private const string StartupApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

        public bool StartupBlocked
        {
            get
            {
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(StartupApprovedKey, writable: false);
                    return key?.GetValue(ValueName) is byte[] { Length: > 0 } state && (state[0] & 1) != 0;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        public void UnblockStartup()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(StartupApprovedKey, writable: true);
                key?.DeleteValue(ValueName, throwOnMissingValue: false); // no value = enabled
            }
            catch (Exception ex)
            {
                Log.Error("Reativar a inicialização com o Windows", ex);
            }
        }

        /// <summary>
        /// Windows 11 gives Print Screen to the Snipping Tool unless the user turns that off. ShotMark's hook gets the
        /// key first, except while a program running as administrator is in front.
        /// </summary>
        public string? PrintScreenNote
        {
            get
            {
                if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return null;
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Keyboard", writable: false);
                    if (key?.GetValue("PrintScreenKeyForSnippingEnabled") is 0) return null;
                }
                catch (Exception)
                {
                    return null;
                }
                return "Com um programa aberto como administrador na frente (Gerenciador de Tarefas, instaladores), o Windows 11 entrega a tecla à " +
                       "Ferramenta de Captura. Para o ShotMark recebê-la também ali, desative em Configurações do Windows › Acessibilidade › Teclado: " +
                       "\"Usar a tecla Print Screen para abrir a captura de tela\".";
            }
        }

        public bool SetClipboardImage(Bitmap image) => WindowsClipboard.SetImage(image);

        public Func<bool> PrepareClipboardImage(Bitmap image) => WindowsClipboard.PrepareImage(image);

        public Bitmap? GetClipboardImage() => WindowsClipboard.GetImage();

        public long ClipboardToken => NativeMethods.GetClipboardSequenceNumber();

        public bool SetClipboardFiles(IReadOnlyList<string> paths) => WindowsClipboard.SetFiles(paths);

        // ---- native window tweaks ----------------------------------------------------

        private static IntPtr HandleOf(Window window) => window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

        /// <summary>WDA_EXCLUDEFROMCAPTURE exists since Windows 10 2004; before that the window would be recorded.</summary>
        public bool CanExcludeFromCapture { get; } = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);

        public void ApplyTraits(Window window, WindowTraits traits)
        {
            IntPtr hwnd = HandleOf(window);
            if (hwnd == IntPtr.Zero) return;
            if ((traits & WindowTraits.DarkTitleBar) != 0) NativeMethods.UseDarkTitleBar(hwnd);
            if ((traits & WindowTraits.ClickThrough) != 0) NativeMethods.MakeClickThrough(hwnd);
            if ((traits & WindowTraits.ExcludeFromCapture) != 0) NativeMethods.ExcludeFromCapture(hwnd);
        }

        public void SetPixelBounds(Window window, PixelRect bounds, bool topmost, bool activate)
        {
            IntPtr hwnd = HandleOf(window);
            if (hwnd == IntPtr.Zero) return;

            // Topmost windows (overlay, recording frame, floating bar) are also shown by this call;
            // ordinary ones are only moved, keeping their place in the z-order.
            IntPtr after = topmost ? NativeMethods.HWND_TOPMOST : IntPtr.Zero;
            uint flags = topmost ? NativeMethods.SWP_SHOWWINDOW : NativeMethods.SWP_NOZORDER;
            if (!activate) flags |= NativeMethods.SWP_NOACTIVATE;
            NativeMethods.SetWindowPos(hwnd, after, bounds.X, bounds.Y, bounds.Width, bounds.Height, flags);

            // Moving onto a monitor with another scaling makes Windows rescale the window:
            // apply the exact pixel rectangle again.
            if (NativeMethods.GetWindowRect(hwnd, out var r)
                && (r.Left != bounds.X || r.Top != bounds.Y || r.Right - r.Left != bounds.Width || r.Bottom - r.Top != bounds.Height))
            {
                NativeMethods.SetWindowPos(hwnd, after, bounds.X, bounds.Y, bounds.Width, bounds.Height, flags);
            }
        }

        public void ForceForeground(Window window)
        {
            IntPtr hwnd = HandleOf(window);
            if (hwnd != IntPtr.Zero) NativeMethods.ForceForeground(hwnd);
        }
    }
}
