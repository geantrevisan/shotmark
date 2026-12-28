using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using ShotMark.Core;
using ShotMark.Services;

namespace ShotMark.Platform.Mac
{
    /// <summary>
    /// macOS backend: CoreGraphics (displays, capture, window list, input), Accessibility (element
    /// picking), Carbon (hotkeys), Vision (OCR), AppKit through the Objective-C runtime (clipboard,
    /// window tweaks) and ffmpeg (video). Coordinates: see the model described in MacScreen.cs.
    /// </summary>
    public sealed class MacPlatform : IPlatform
    {
        private const string StartupLabel = "com.geantrevisan.shotmark";

        public MacPlatform()
        {
        }

        public string Name => "macOS";

        // An NSWindow lives on one display: the capture overlay opens on the monitor under the cursor.
        public bool SingleOverlaySpansMonitors => false;

        // ---- screens & capture ----

        public PixelRect VirtualScreen => MacDisplays.Current.VirtualScreen;

        public IReadOnlyList<MonitorInfo> Monitors => MacDisplays.Current.Monitors();

        public byte[] CaptureScreen(PixelRect area, bool includeCursor) => MacScreen.Capture(area, includeCursor);

        public string? CaptureProblem
        {
            get
            {
                try
                {
                    if (MacScreen.HasCaptureAccess()) return null;
                    MacScreen.RequestCaptureAccessOnce();
                    return "O ShotMark precisa de permissão para gravar a tela. Ative o ShotMark em Ajustes do Sistema › " +
                           "Privacidade e Segurança › Gravação de Tela e abra o aplicativo novamente." + MacAccessibility.StaleEntryHint;
                }
                catch (Exception ex)
                {
                    Log.Error("Verificar permissão de Gravação de Tela", ex);
                    return null;
                }
            }
        }

        /// <summary>Turning the wheel in another program needs the Accessibility permission; without it nothing would move.</summary>
        public string? ScrollCaptureProblem
        {
            get
            {
                if (MacAccessibility.IsTrusted()) return null;
                MacAccessibility.PromptOnce();
                return "Para rolar a página de outro programa, o ShotMark precisa de permissão em Ajustes do Sistema › " +
                       "Privacidade e Segurança › Acessibilidade." + MacAccessibility.StaleEntryHint;
            }
        }

        // ---- windows ----

        public List<SnapRegion> GetWindowRegions(PixelRect virtualScreen)
        {
            var list = new List<SnapRegion>();
            try
            {
                var displays = MacDisplays.Current;
                var monitors = new List<PixelRect>();
                foreach (var d in displays.Displays) monitors.Add(displays.ToPixels(d.Points));
                int self = Environment.ProcessId;

                foreach (var w in MacScreen.OnScreenWindows())
                {
                    // Layer 0 is where ordinary windows live: the menu bar, the Dock, status items and
                    // overlays (including our own capture overlay) sit on other layers.
                    if (w.Layer != 0 || w.Alpha <= 0) continue;
                    if (w.Pid == self && w.Name.Length == 0) continue; // own helper window

                    PixelRect rect = displays.ToPixels(w.Bounds);
                    // Invisible full-screen helper windows would "steal" the hover from the real windows beneath them.
                    if (w.Name.Length == 0 && monitors.Exists(m => rect.Contains(m))) continue;

                    rect = rect.Intersect(virtualScreen);
                    if (rect.Width < 8 || rect.Height < 8) continue;
                    list.Add(new SnapRegion(new PixelRect(rect.X - virtualScreen.X, rect.Y - virtualScreen.Y, rect.Width, rect.Height),
                        new IntPtr(w.Id), "Janela"));
                }
            }
            catch (Exception ex)
            {
                Log.Error("Listar janelas (macOS)", ex);
            }
            return list;
        }

        public IntPtr GetForegroundWindow()
        {
            try
            {
                int front = MacWindows.FrontmostPid();
                var windows = MacScreen.OnScreenWindows();
                if (front > 0)
                {
                    foreach (var w in windows)
                        if (w.Pid == front && MacScreen.IsNormal(w)) return new IntPtr(w.Id);
                }
                foreach (var w in windows)
                    if (MacScreen.IsNormal(w)) return new IntPtr(w.Id);
            }
            catch (Exception ex)
            {
                Log.Error("Janela em primeiro plano (macOS)", ex);
            }
            return IntPtr.Zero;
        }

        /// <summary>
        /// The window the user means by "active window". When ShotMark itself is in front (its menu,
        /// the editor), the topmost ordinary window of another application is returned instead.
        /// </summary>
        public IntPtr ResolveTargetWindow(IntPtr foreground)
        {
            try
            {
                int self = Environment.ProcessId;
                var windows = MacScreen.OnScreenWindows();
                uint id = (uint)foreground.ToInt64();
                if (id != 0)
                {
                    foreach (var w in windows)
                        if (w.Id == id && w.Pid != self && MacScreen.IsNormal(w)) return foreground;
                }

                // Titles of other apps are only visible with the Screen Recording permission.
                bool titles = MacScreen.HasCaptureAccess();
                foreach (var w in windows)
                {
                    if (w.Pid == self || !MacScreen.IsNormal(w)) continue;
                    if (titles && w.Name.Length == 0) continue;
                    return new IntPtr(w.Id);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Resolver janela ativa (macOS)", ex);
            }
            return IntPtr.Zero;
        }

        public PixelRect GetWindowBounds(IntPtr window)
        {
            try
            {
                MacWindow? w = MacScreen.WindowById((uint)window.ToInt64());
                if (w != null) return MacDisplays.Current.ToPixels(w.Value.Bounds);
            }
            catch (Exception ex)
            {
                Log.Error("Limites da janela (macOS)", ex);
            }
            return default;
        }

        public List<SnapRegion> GetElementChain(IntPtr window, int screenX, int screenY, PixelRect virtualScreen, PixelRect windowRect)
        {
            try
            {
                return MacAccessibility.Chain(window, screenX, screenY, virtualScreen, windowRect);
            }
            catch (Exception ex)
            {
                Log.Error("Detectar elemento (macOS)", ex);
                return new List<SnapRegion>();
            }
        }

        // ---- input ----

        public PixelPoint GetCursorPosition()
        {
            try
            {
                if (MacScreen.TryCursorPoints(out CGPoint p)) return MacDisplays.Current.ToPixels(p);
            }
            catch (Exception ex)
            {
                Log.Error("Posição do cursor (macOS)", ex);
            }
            return default;
        }

        public void SetCursorPosition(int x, int y)
        {
            try
            {
                MacScreen.WarpCursor(MacDisplays.Current.ToPoints(x, y));
            }
            catch (Exception ex)
            {
                Log.Error("Mover o cursor (macOS)", ex);
            }
        }

        public void ScrollWheel(int notchesDown)
        {
            try
            {
                // Synthetic input is dropped by macOS without the Accessibility permission.
                if (!MacAccessibility.IsTrusted()) MacAccessibility.PromptOnce();
                MacScreen.Scroll(notchesDown);
            }
            catch (Exception ex)
            {
                Log.Error("Rolar a página (macOS)", ex);
            }
        }

        public IHotkeyBackend CreateHotkeys() => new MacHotkeys();

        /// <summary>There is no Print Screen key to take over: the app registers ordinary hotkeys (F13 stands in for it).</summary>
        public IDisposable? HookCaptureKeys(Action<PrintScreenAction> onPress, bool printScreen, bool winShiftS) => null;

        // ---- services ----

        public bool OcrAvailable => MacOcr.Available;

        public Task<string> RecognizeTextAsync(Bitmap image) => MacOcr.RecognizeAsync(image);

        public IVideoEncoder CreateVideoEncoder(string path, int width, int height, int fps) =>
            new MacVideoEncoder(path, width, height, fps);

        private static string StartupFile => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", StartupLabel + ".plist");

        public bool IsStartupRegistered()
        {
            try
            {
                return File.Exists(StartupFile);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Per-user launch agent: launchd starts ShotMark at login (no admin rights needed).</summary>
        public void ApplyStartup(bool enabled)
        {
            try
            {
                string file = StartupFile;
                if (!enabled)
                {
                    if (File.Exists(file)) File.Delete(file);
                    return;
                }

                string exe = Environment.ProcessPath ?? System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (string.IsNullOrEmpty(exe)) return;

                var sb = new StringBuilder();
                sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
                sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
                sb.Append("<plist version=\"1.0\">\n<dict>\n");
                sb.Append("\t<key>Label</key>\n\t<string>").Append(StartupLabel).Append("</string>\n");
                sb.Append("\t<key>ProgramArguments</key>\n\t<array>\n");
                sb.Append("\t\t<string>").Append(SecurityElement.Escape(exe)).Append("</string>\n");
                sb.Append("\t\t<string>--tray</string>\n\t</array>\n");
                sb.Append("\t<key>RunAtLoad</key>\n\t<true/>\n");
                sb.Append("\t<key>ProcessType</key>\n\t<string>Interactive</string>\n");
                sb.Append("\t<key>LimitLoadToSessionType</key>\n\t<string>Aqua</string>\n");
                sb.Append("</dict>\n</plist>\n");

                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception)
            {
                // A read-only or managed home folder: the setting simply has no effect then.
            }
        }

        public bool SetClipboardImage(Bitmap image) => MacClipboard.SetImage(image);

        public Func<bool> PrepareClipboardImage(Bitmap image)
        {
            byte[] png = ImageUtil.CachedPng(image);
            return () => MacClipboard.SetPng(png);
        }

        public Bitmap? GetClipboardImage() => MacClipboard.GetImage();

        public long ClipboardToken => MacClipboard.ChangeCount();

        public bool SetClipboardFiles(IReadOnlyList<string> paths) => MacClipboard.SetFiles(paths);

        // ---- native window tweaks ----

        public void ApplyTraits(Window window, WindowTraits traits) => MacWindows.ApplyTraits(window, traits);

        public void SetPixelBounds(Window window, PixelRect bounds, bool topmost, bool activate) =>
            MacWindows.SetPixelBounds(window, bounds, topmost, activate);

        public void ForceForeground(Window window) => MacWindows.ForceForeground(window);

        // ---- diagnostics ----

        /// <summary>
        /// Read-only check of the native calls (displays, windows, permissions, tools), for
        /// "--platform-test" on a real Mac. Never prompts and never throws.
        /// </summary>
        internal static string SelfTest()
        {
            var sb = new StringBuilder();
            void Section(string title, Action body)
            {
                sb.AppendLine("== " + title + " ==");
                try { body(); }
                catch (Exception ex) { sb.AppendLine("FALHOU: " + ex.GetType().Name + ": " + ex.Message); }
                sb.AppendLine();
            }

            Section("Sistema", () =>
            {
                sb.AppendLine("OS: " + RuntimeInformation.OSDescription);
                sb.AppendLine("Versão: " + Environment.OSVersion.Version + "  Arquitetura: " + RuntimeInformation.ProcessArchitecture);
                sb.AppendLine("Processo: " + Environment.ProcessId + "  " + Environment.ProcessPath);
                if (!OperatingSystem.IsMacOS()) sb.AppendLine("AVISO: este não é um macOS; as chamadas nativas abaixo vão falhar.");
            });

            Section("Monitores", () =>
            {
                var displays = MacDisplays.Current;
                sb.AppendLine("Escala do espaço de pixels (S): " + displays.Scale + "  altura do principal (pt): " + displays.PrimaryHeight);
                foreach (var d in displays.Displays)
                    sb.AppendLine($"display {d.Id}: pontos {d.Points}  escala nativa {d.NativeScale}  pixels {displays.ToPixels(d.Points)}{(d.Primary ? "  [principal]" : "")}");
                sb.AppendLine("Tela virtual (px): " + displays.VirtualScreen);
                foreach (var m in displays.Monitors())
                    sb.AppendLine($"monitor: {m.Bounds}  área útil {m.WorkArea}  escala {m.Scale}{(m.IsPrimary ? "  [principal]" : "")}");
            });

            Section("Permissões", () =>
            {
                sb.AppendLine("Gravação de Tela (CGPreflightScreenCaptureAccess): " + (MacScreen.HasCaptureAccess() ? "concedida" : "NÃO concedida"));
                sb.AppendLine("Acessibilidade (AXIsProcessTrusted): " + (CF.AXIsProcessTrusted() ? "concedida" : "NÃO concedida"));
            });

            Section("Cursor", () =>
            {
                if (MacScreen.TryCursorPoints(out CGPoint p))
                    sb.AppendLine(FormattableString.Invariant($"pontos {p.X:0.#},{p.Y:0.#}  pixels {MacDisplays.Current.ToPixels(p)}"));
                else sb.AppendLine("CGEventCreate devolveu nulo");
            });

            Section("Janelas", () =>
            {
                var windows = MacScreen.OnScreenWindows();
                sb.AppendLine("Aplicativo em primeiro plano (pid): " + MacWindows.FrontmostPid());
                sb.AppendLine("Janelas na tela: " + windows.Count + " (mostrando até 25, da frente para trás)");
                int shown = 0;
                foreach (var w in windows)
                {
                    if (shown++ >= 25) break;
                    sb.AppendLine($"  id {w.Id} pid {w.Pid} camada {w.Layer} alpha {w.Alpha:0.##} [{w.Bounds}] '{w.Owner}' '{w.Name}'");
                }
                var platform = new MacPlatform();
                IntPtr foreground = platform.GetForegroundWindow();
                sb.AppendLine("GetForegroundWindow: " + foreground + "  limites (px): " + platform.GetWindowBounds(foreground));
                sb.AppendLine("ResolveTargetWindow: " + platform.ResolveTargetWindow(foreground));
                sb.AppendLine("Regiões de janela: " + platform.GetWindowRegions(platform.VirtualScreen).Count);
            });

            Section("Captura", () =>
            {
                // The capture call itself makes macOS show the permission prompt, so it is skipped without access.
                if (!MacScreen.HasCaptureAccess())
                {
                    sb.AppendLine("ignorada: sem permissão de Gravação de Tela");
                    return;
                }
                // 64x64 pixels at the top-left of the primary monitor: enough to prove the pipeline.
                byte[] pixels = MacScreen.Capture(new PixelRect(0, 0, 64, 64), includeCursor: false);
                long sum = 0;
                for (int i = 0; i < pixels.Length; i += 4) sum += pixels[i] + pixels[i + 1] + pixels[i + 2];
                sb.AppendLine("64x64 capturados: " + pixels.Length + " bytes, soma RGB " + sum + (sum == 0 ? "  (tudo preto: sem permissão?)" : ""));
            });

            Section("Objective-C", () =>
            {
                foreach (string cls in new[] { "NSPasteboard", "NSScreen", "NSCursor", "NSWorkspace", "NSBitmapImageRep",
                                               "VNImageRequestHandler", "VNRecognizeTextRequest" })
                    sb.AppendLine(cls + ": " + (ObjC.Class(cls) != IntPtr.Zero ? "ok" : "AUSENTE"));
            });

            Section("Ferramentas", () =>
            {
                sb.AppendLine("ffmpeg: " + (MacTools.Find("ffmpeg") ?? "não encontrado (brew install ffmpeg)"));
                sb.AppendLine("tesseract: " + (MacTools.Find("tesseract") ?? "não encontrado (opcional)"));
                sb.AppendLine("OCR disponível: " + MacOcr.Available);
                sb.AppendLine("Iniciar com o sistema: " + (File.Exists(StartupFile) ? "registrado" : "não registrado") + "  (" + StartupFile + ")");
            });

            return sb.ToString();
        }
    }
}
