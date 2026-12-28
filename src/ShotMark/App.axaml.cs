using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ShotMark.Capture;
using ShotMark.Core;
using ShotMark.Editor;
using ShotMark.Platform;
using ShotMark.Services;
using ShotMark.UI;

namespace ShotMark
{
    public partial class App : Application
    {
        private const uint VkSnapshot = 0x2C;

        private IClassicDesktopStyleApplicationLifetime? _desktop;
        private TrayIcon? _tray;
        private IHotkeyBackend? _hotkeys;
        private EditorWindow? _editor;
        private CaptureSession? _capture;
        private IDisposable? _printHook;
        private NativeMenuItem? _printMenuItem;
        private NativeMenuItem? _actionBarItem;
        private CaptureDocument? _lastQuietCapture;
        private string? _lastRecording;
        private ScreenRecorder? _recorder;
        private FloatingBar? _recordBar;
        private RecordingFrame? _recordFrame;
        private DispatcherTimer? _recordTimer;
        private NativeMenuItem? _stopRecordingItem;
        private UpdateWindow? _updateWindow;
        private DispatcherTimer? _updateTimer;
        private WhatsNewWindow? _whatsNewWindow;
        private bool _hasUnseenNews;
        private bool _exiting;

        private static AppSettings Settings => AppSettings.Current;
        private static IPlatform Platform => PlatformServices.Current;

        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                _desktop = desktop;
                var args = desktop.Args ?? Program.Args;

                // Self-test of the core layer: must run before any window, tray icon or hotkey exists.
                int smoke = Array.FindIndex(args, a => string.Equals(a, "--smoke", StringComparison.OrdinalIgnoreCase));
                if (smoke >= 0)
                {
                    string outDir = smoke + 1 < args.Length ? args[smoke + 1] : "smoke-out";
                    string? sample = smoke + 2 < args.Length ? args[smoke + 2] : null;
                    Dispatcher.UIThread.Post(async () =>
                    {
                        int code = await SmokeTest.RunAsync(outDir, sample);
                        desktop.Shutdown(code);
                    });
                    base.OnFrameworkInitializationCompleted();
                    return;
                }

                Start(args);
            }
            base.OnFrameworkInitializationCompleted();
        }

        private static bool HasArg(string[] args, string name) =>
            Array.Exists(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

        private void Start(string[] args)
        {
            // Single instance: the running copy listens on a per-user pipe. If it answers, hand it the
            // command and quit quietly (a named mutex is not reliable across login sessions on Linux/macOS).
            if (SendToRunningInstance(args))
            {
                Dispatcher.UIThread.Post(() => _desktop?.Shutdown());
                return;
            }
            ListenForActivation();

            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                Log.Error("Erro inesperado", e.Exception);
                e.Handled = true;
                ShowError("Erro inesperado", e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                Log.Error("Erro fatal", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()));
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                Log.Error("Tarefa em segundo plano", e.Exception);
                e.SetObserved();
            };

            PlatformServices.Current = PlatformFactory.Create();
            Log.Info($"ShotMark iniciado (versão {typeof(App).Assembly.GetName().Version}, {Platform.Name}).");

            if (HasArg(args, "--platform-test"))
            {
                Console.WriteLine(PlatformSelfTest());
                Dispatcher.UIThread.Post(() => _desktop?.Shutdown());
                return;
            }

            IndexLibraryBacklog();
            _desktop!.ShutdownRequested += (_, _) => OnExit();
            _desktop.Exit += (_, _) => OnExit();

            CreateTray();
            try { _hotkeys = Platform.CreateHotkeys(); }
            catch (Exception ex) { Log.Error("Atalhos globais", ex); }

            // The installer may have created the startup entry ("Iniciar com o Windows"): adopt it
            // instead of deleting it because the setting still has its default value.
            try
            {
                if (!Settings.StartWithWindows && Platform.IsStartupRegistered())
                {
                    Settings.StartWithWindows = true;
                    Settings.Save();
                }
            }
            catch (Exception ex) { Log.Error("Inicialização com o sistema", ex); }
            ApplySettings(showWarnings: true);

            bool trayOnly = HasArg(args, "--tray") || Settings.StartInTray;
            if (!RunCommand(args))
            {
                if (trayOnly) Notify(TrayHint());
                else ShowEditor();
            }

            StartUpdateChecks();
            AnnounceNewVersion();
        }

        private string TrayHint()
        {
            string key = _printHookActive ? "Aperte Print Screen para capturar." : $"Use {Settings.RegionHotkey} para capturar.";
            return "O ShotMark está na bandeja. " + key;
        }

        /// <summary>Runs a capture command given on the command line (also when sent by a second instance).</summary>
        private bool RunCommand(string[] args)
        {
            if (HasArg(args, "--capture")) { StartRegionCapture(); return true; }
            if (HasArg(args, "--window")) { CaptureActiveWindow(); return true; }
            if (HasArg(args, "--fullscreen")) { StartFullScreenCapture(); return true; }
            return false;
        }

        private static string PlatformSelfTest()
        {
#if HAS_MAC_BACKEND
            if (OperatingSystem.IsMacOS()) return ShotMark.Platform.Mac.MacPlatform.SelfTest();
#endif
            var p = Platform;
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Plataforma: {p.Name}");
            sb.AppendLine($"Tela virtual: {p.VirtualScreen}");
            foreach (var m in p.Monitors) sb.AppendLine($"Monitor: {m.Bounds} área útil {m.WorkArea} escala {m.Scale} primário={m.IsPrimary}");
            sb.AppendLine($"Problema de captura: {p.CaptureProblem ?? "nenhum"}");
            sb.AppendLine($"OCR disponível: {p.OcrAvailable}");
            sb.AppendLine($"Janelas: {p.GetWindowRegions(p.VirtualScreen).Count}");
            return sb.ToString();
        }

        private bool _exitDone;

        private void OnExit()
        {
            if (_exitDone) return;
            _exitDone = true;
            FinishRecordingBeforeExit(); // also covers the system shutting down / signing out
            DocumentStore.FlushPending();
            LibraryIndex.Flush();
            _printHook?.Dispose();
            _hotkeys?.Dispose();
            if (_tray != null)
            {
                _tray.IsVisible = false;
                _tray.Dispose();
                _tray = null;
            }
        }

        // ---- single instance --------------------------------------------------------

        private static string PipeName => "ShotMark.Activate." + Environment.UserName;

        private static bool SendToRunningInstance(string[] args)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                pipe.Connect(400);
                using var writer = new StreamWriter(pipe);
                writer.WriteLine(string.Join("\t", args));
                writer.Flush();
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Opening ShotMark again (menu, desktop icon) brings the running editor to the front; with
        /// --capture / --window / --fullscreen it starts that capture instead, so a desktop keyboard
        /// shortcut can drive ShotMark where global hotkeys cannot be registered (Wayland).
        /// </summary>
        private void ListenForActivation()
        {
            var thread = new Thread(() =>
            {
                while (true)
                {
                    try
                    {
                        using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 1,
                            PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly);
                        pipe.WaitForConnection();
                        using var reader = new StreamReader(pipe);
                        string line = reader.ReadLine() ?? "";
                        var args = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (_exiting) return;
                            if (!RunCommand(args)) ShowEditor();
                        });
                    }
                    catch (Exception ex)
                    {
                        Log.Error("Ativação por outra instância", ex);
                        Thread.Sleep(1000);
                    }
                }
            })
            { IsBackground = true, Name = "ShotMark activation" };
            thread.Start();
        }

        // ---- settings ----------------------------------------------------------------

        /// <summary>Re-applies everything that depends on the settings (hotkeys, Print Screen, startup, editor defaults).</summary>
        private void ApplySettings(bool showWarnings)
        {
            _hotkeys?.UnregisterAll();
            SetupPrintScreenHook();
            var failed = RegisterHotkeys();
            try { Platform.ApplyStartup(Settings.StartWithWindows); }
            catch (Exception ex) { Log.Error("Inicialização com o sistema", ex); }
            if (_printMenuItem != null) _printMenuItem.IsChecked = Settings.UsePrintScreenKey;
            _editor?.ApplySettings();

            if (showWarnings && failed.Count > 0)
            {
                Notify($"Atalhos em uso por outro programa: {string.Join(", ", failed)}. " +
                       "Troque-os em Configurações › Atalhos ou feche o outro programa de captura.", warning: true);
            }
        }

        private bool _settingsOpen;

        private async void ShowSettings()
        {
            if (_settingsOpen) return;
            _settingsOpen = true;
            try
            {
                var owner = _editor != null && _editor.IsVisible ? _editor : null;
                var win = new SettingsWindow { Icon = AppIcon.Window };
                var result = await win.ShowAsync(owner);
                if (result != null)
                {
                    result.SaveAsCurrent();
                    ApplySettings(showWarnings: true);
                    _editor?.RefreshLibraryPublic();
                }
            }
            catch (Exception ex)
            {
                ShowError("Configurações", ex);
            }
            finally
            {
                _settingsOpen = false;
            }
        }

        // ---- tray & hotkeys --------------------------------------------------------

        private static NativeMenuItem Item(string header, Action onClick)
        {
            var item = new NativeMenuItem(header);
            item.Click += (_, _) => onClick();
            return item;
        }

        private void CreateTray()
        {
            var menu = new NativeMenu();
            menu.Add(Item("Capturar região / elemento", () => StartRegionCapture()));
            menu.Add(Item("Capturar janela ativa", () => CaptureActiveWindow()));
            menu.Add(Item("Capturar tela inteira", StartFullScreenCapture));
            menu.Add(Item("Repetir última região", () => RepeatLastRegion()));

            var delayedMenu = new NativeMenu();
            delayedMenu.Add(Item("3 segundos", () => StartRegionCapture(3)));
            delayedMenu.Add(Item("5 segundos", () => StartRegionCapture(5)));
            delayedMenu.Add(Item("10 segundos", () => StartRegionCapture(10)));
            menu.Add(new NativeMenuItem("Captura com atraso") { Menu = delayedMenu });
            menu.Add(Item("Captura com rolagem", StartScrollFlow));
            menu.Add(new NativeMenuItemSeparator());
            menu.Add(Item("Gravar vídeo (MP4)", () => StartRecordingFlow(gif: false)));
            menu.Add(Item("Gravar GIF animado", () => StartRecordingFlow(gif: true)));
            _stopRecordingItem = Item("Parar gravação", StopRecording);
            _stopRecordingItem.IsEnabled = false;
            menu.Add(_stopRecordingItem);

            menu.Add(new NativeMenuItemSeparator());
            _printMenuItem = new NativeMenuItem("Usar a tecla Print Screen")
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = Settings.UsePrintScreenKey,
            };
            _printMenuItem.Click += (_, _) =>
            {
                Settings.UsePrintScreenKey = !Settings.UsePrintScreenKey;
                Settings.Save();
                _printMenuItem.IsChecked = Settings.UsePrintScreenKey;
                ApplySettings(showWarnings: true);
            };
            menu.Add(_printMenuItem);
            _actionBarItem = new NativeMenuItem("Mostrar menu após selecionar")
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = Settings.ShowActionBar,
            };
            _actionBarItem.Click += (_, _) =>
            {
                Settings.ShowActionBar = !Settings.ShowActionBar;
                if (!Settings.ShowActionBar) Settings.OpenEditorAfterCapture = true;
                Settings.Save();
                _actionBarItem.IsChecked = Settings.ShowActionBar;
            };
            menu.Opening += (_, _) =>
            {
                _actionBarItem.IsChecked = Settings.ShowActionBar;
                _printMenuItem.IsChecked = Settings.UsePrintScreenKey;
            };
            menu.Add(_actionBarItem);
            menu.Add(new NativeMenuItemSeparator());
            menu.Add(Item("Abrir editor", () => ShowEditor()));
            menu.Add(Item("Abrir pasta de capturas", OpenLibraryFolder));
            menu.Add(Item("Configurações…", ShowSettings));
            menu.Add(Item("Novidades da versão", ShowWhatsNew));
            menu.Add(Item("Verificar atualizações…", CheckForUpdatesInteractive));
            menu.Add(new NativeMenuItemSeparator());
            menu.Add(Item("Sair", ExitApp));

            try
            {
                _tray = new TrayIcon
                {
                    Icon = AppIcon.Window,
                    ToolTipText = "ShotMark — captura de tela",
                    Menu = menu,
                    IsVisible = true,
                };
                // A plain click captures; where the system only offers the menu (some Linux desktops) it is ignored.
                _tray.Clicked += (_, _) => StartRegionCapture();
                TrayIcon.SetIcons(this, new TrayIcons { _tray });
            }
            catch (Exception ex)
            {
                // No system tray (e.g. GNOME without the AppIndicator extension): the editor stays reachable.
                Log.Error("Ícone da bandeja", ex);
                _tray = null;
            }
        }

        /// <summary>Hotkeys another program holds for now; they are tried again until it lets go.</summary>
        private readonly List<(HotkeySetting Hotkey, Action Action)> _takenHotkeys = new List<(HotkeySetting, Action)>();
        private DispatcherTimer? _hotkeyRetry;

        /// <summary>
        /// Another capture tool that starts with the system may own a hotkey when ShotMark starts, and close
        /// later. Without this, the hotkey stayed dead until ShotMark was opened again.
        /// </summary>
        private void RetryTakenHotkeys()
        {
            if (_hotkeys == null) return;
            _takenHotkeys.RemoveAll(t =>
            {
                if (!_hotkeys.Register(t.Hotkey.Modifiers, t.Hotkey.Key, t.Action)) return false;
                Log.Info($"Atalho {t.Hotkey} liberado por outro programa: agora é do ShotMark.");
                if (t.Hotkey.Key == VkSnapshot && t.Hotkey.Modifiers == 0) _printHookActive = true;
                return true;
            });
            if (_takenHotkeys.Count == 0) _hotkeyRetry?.Stop();
        }

        private List<string> RegisterHotkeys()
        {
            var failed = new List<string>();
            _takenHotkeys.Clear();
            _hotkeyRetry?.Stop();
            if (_hotkeys == null) return failed;

            bool TryRegister(HotkeySetting h, Action action)
            {
                if (_hotkeys.Register(h.Modifiers, h.Key, action)) return true;
                _takenHotkeys.Add((h.Clone(), action));
                return false;
            }

            void Add(HotkeySetting h, Action action)
            {
                if (h == null || h.IsEmpty) return;
                if (!TryRegister(h, action)) failed.Add(h.ToString());
            }

            // A hotkey leaves nothing on screen that would have to disappear first: capture at once.
            Add(Settings.RegionHotkey, () => StartRegionCapture(settle: false));
            Add(Settings.WindowHotkey, () => CaptureActiveWindow(settle: false));
            Add(Settings.FullScreenHotkey, StartFullScreenCapture);
            Add(Settings.RepeatHotkey, () => RepeatLastRegion(settle: false));
            Add(Settings.DelayedHotkey, () => StartRegionCapture(Settings.DefaultDelaySeconds > 0 ? Settings.DefaultDelaySeconds : 3));

            // Where the system cannot hand over Print Screen exclusively, it is an ordinary hotkey.
            if (Settings.UsePrintScreenKey && _printHook == null)
            {
                _printHookActive = TryRegister(new HotkeySetting(0, VkSnapshot), () => OnPrintScreen(PrintScreenAction.Region));
                TryRegister(new HotkeySetting(HotkeySetting.ModAlt, VkSnapshot), () => OnPrintScreen(PrintScreenAction.ActiveWindow));
                TryRegister(new HotkeySetting(HotkeySetting.ModShift, VkSnapshot), () => OnPrintScreen(PrintScreenAction.FullScreen));
            }

            if (_takenHotkeys.Count > 0)
            {
                if (_hotkeyRetry == null)
                {
                    _hotkeyRetry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
                    _hotkeyRetry.Tick += (_, _) => RetryTakenHotkeys();
                }
                _hotkeyRetry.Start();
            }
            return failed;
        }

        private bool _printHookActive;

        private void OnPrintScreen(PrintScreenAction action)
        {
            if (_recorder != null)
            {
                StopRecording(); // Print Screen during a recording = stop
                return;
            }
            switch (action)
            {
                case PrintScreenAction.ActiveWindow: CaptureActiveWindow(settle: false); break;
                case PrintScreenAction.FullScreen: StartFullScreenCapture(); break;
                default: StartRegionCapture(settle: false); break;
            }
        }

        /// <summary>Takes over Print Screen in every app (even if the system or another tool registered it).</summary>
        private void SetupPrintScreenHook()
        {
            _printHook?.Dispose();
            _printHook = null;
            _printHookActive = false;
            if (!Settings.UsePrintScreenKey) return;
            try
            {
                _printHook = Platform.HookPrintScreen(OnPrintScreen);
                _printHookActive = _printHook != null;
            }
            catch (Exception ex)
            {
                Notify("Não foi possível usar a tecla Print Screen: " + ex.Message, warning: true);
            }
        }

        /// <summary>
        /// Shows a notice. Clicking it runs <paramref name="onClick"/>; without one it opens the last
        /// recording or the last capture that was taken without opening the editor.
        /// </summary>
        private void Notify(string text, bool warning = false, Action? onClick = null)
        {
            if (!Settings.ShowNotifications && !warning && onClick == null) return;
            try
            {
                Toast.Show(text, warning, onClick ?? OnNoticeClicked);
            }
            catch (Exception ex)
            {
                Log.Error("Notificação", ex);
            }
        }

        private void OnNoticeClicked()
        {
            if (_lastRecording != null && File.Exists(_lastRecording))
            {
                var file = _lastRecording;
                _lastRecording = null;
                try { Shell.OpenPath(file); }
                catch (Exception ex) { Log.Error("Abrir gravação", ex); }
                return;
            }
            if (_lastQuietCapture != null)
            {
                var doc = _lastQuietCapture;
                _lastQuietCapture = null;
                ShowEditor().OpenDocument(doc);
            }
        }

        // ---- capture flow ----------------------------------------------------------

        /// <summary>The capture in progress: only one at a time.</summary>
        private sealed class CaptureSession
        {
            /// <summary>The selection screen, while it is open.</summary>
            public CaptureOverlay? Overlay;
            /// <summary>Ends a scrolling capture early; any capture hotkey does.</summary>
            public Action? Stop;
        }

        /// <summary>
        /// Reserves the screen for one capture; null when another one is really under way. A selection screen
        /// left open is no reason to refuse: it may be out of sight (another virtual desktop, a monitor that was
        /// turned off, the session locked meanwhile), and then the hotkeys would look dead. It is replaced.
        /// </summary>
        private async Task<CaptureSession?> BeginCapture(int delaySeconds)
        {
            if (_recorder != null && _recordBar == null)
            {
                StopRecording(); // recording without a control bar: the capture hotkeys are the way to stop it
                return null;
            }

            bool replaced = false;
            if (_capture is CaptureSession running)
            {
                if (running.Stop != null)
                {
                    running.Stop();
                    return null;
                }
                // Not for a double press of the key, though.
                if (running.Overlay == null || running.Overlay.Age < TimeSpan.FromMilliseconds(600)) return null;
                EndCapture(running);
                try { running.Overlay.Dismiss(); }
                catch (Exception ex) { Log.Error("Fechar a seleção anterior", ex); }
                replaced = true;
            }

            string? problem = Platform.CaptureProblem;
            if (problem != null)
            {
                await MessageBox.ShowAsync(null, problem, "ShotMark", MessageBoxButtons.Ok, MessageBoxIcon.Warning);
                return null;
            }
            var session = _capture = new CaptureSession();
            try
            {
                if (Toast.Hide()) replaced = true;
                if (delaySeconds > 0) await Countdown.RunAsync(delaySeconds);
                else if (replaced) await Task.Delay(120); // until the closed window is off the screen
            }
            catch (Exception)
            {
                EndCapture(session);
                throw;
            }
            return session;
        }

        /// <summary>Lets the next capture start (harmless when this one was already replaced).</summary>
        private void EndCapture(CaptureSession session)
        {
            if (ReferenceEquals(_capture, session)) _capture = null;
            TrimMemorySoon();
        }

        private DispatcherTimer? _trimTimer;

        /// <summary>
        /// A capture of a big desktop leaves hundreds of MB behind, which .NET is in no hurry to give back while
        /// the app sits in the tray. Some time after the last capture, return them to the system.
        /// </summary>
        private void TrimMemorySoon()
        {
            if (_trimTimer == null)
            {
                _trimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
                _trimTimer.Tick += (_, _) =>
                {
                    if (_capture != null || _recorder != null || _finishing.Count > 0) return; // busy: next round
                    _trimTimer.Stop();
                    Task.Run(() =>
                    {
                        GC.Collect(); // finds the images nobody uses any more…
                        GC.WaitForPendingFinalizers(); // …frees their pixels…
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    });
                };
            }
            _trimTimer.Stop();
            _trimTimer.Start();
        }

        /// <summary>Captures the foreground window right away (Alt+Print Screen).</summary>
        private async void CaptureActiveWindow(int delaySeconds = 0, bool settle = true)
        {
            var session = await BeginCapture(delaySeconds);
            if (session == null) return;
            try
            {
                // From the tray icon/menu the foreground window is the taskbar: use the app window behind it.
                IntPtr window = Platform.ResolveTargetWindow(Platform.GetForegroundWindow());
                if (settle) await Task.Delay(120);
                using var shot = ScreenCapturer.CaptureVirtualScreen(out var bounds, Settings.IncludeCursor);
                var win = window == IntPtr.Zero ? default : Platform.GetWindowBounds(window).Intersect(bounds);
                if (window == IntPtr.Zero || win.Width < 2 || win.Height < 2)
                {
                    OnCaptured(ImageUtil.Normalize(shot));
                    return;
                }
                var r = ImageUtil.Clamp(new PixelRect(win.X - bounds.X, win.Y - bounds.Y, win.Width, win.Height), shot);
                OnCaptured(ImageUtil.Crop(shot, r));
            }
            catch (Exception ex)
            {
                ShowError("Falha na captura", ex);
            }
            finally
            {
                EndCapture(session);
            }
        }

        /// <param name="settle">Started from a menu or button: give it a moment to disappear before grabbing the screen.</param>
        private async void StartRegionCapture(int delaySeconds = 0, bool settle = true)
        {
            var session = await BeginCapture(delaySeconds);
            if (session == null) return;
            try
            {
                if (settle && delaySeconds == 0) await Task.Delay(180);
                using var shot = ScreenCapturer.CaptureVirtualScreen(out var bounds, Settings.IncludeCursor);
                var regions = ScreenCapturer.GetSnapRegions(bounds);

                var overlay = new CaptureOverlay(shot, bounds, regions, actionBar: Settings.ShowActionBar);
                session.Overlay = overlay;
                await overlay.ShowAsync();
                session.Overlay = null;

                if (overlay.Result is PixelRect r && r.Width > 1 && r.Height > 1)
                {
                    r = ImageUtil.Clamp(r, shot);
                    Settings.LastRegion = new[] { r.X + bounds.X, r.Y + bounds.Y, r.Width, r.Height };
                    Settings.Save();
                    var area = new PixelRect(r.X + bounds.X, r.Y + bounds.Y, r.Width, r.Height);
                    switch (overlay.Action)
                    {
                        case CaptureAction.Copy:
                            OnCaptured(ImageUtil.Crop(shot, r), openEditor: false, forceCopy: true);
                            break;
                        case CaptureAction.Save:
                            // The dialog can stay open for as long as the user likes: the capture itself is
                            // over, and the hotkeys must keep working meanwhile.
                            SaveCaptureAs(ImageUtil.Crop(shot, r));
                            break;
                        case CaptureAction.Pin:
                        {
                            var img = ImageUtil.Crop(shot, r);
                            new PinWindow(img, i => OnCaptured(i, openEditor: true)).Show();
                            break;
                        }
                        case CaptureAction.RecordMp4:
                        case CaptureAction.RecordGif:
                        {
                            bool gif = overlay.Action == CaptureAction.RecordGif;
                            Dispatcher.UIThread.Post(() => StartRecording(area, gif, minimizeEditor: false));
                            break;
                        }
                        case CaptureAction.Scroll:
                            Dispatcher.UIThread.Post(() => RunScrollCapture(area));
                            break;
                        default:
                            OnCaptured(ImageUtil.Crop(shot, r));
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                ShowError("Falha na captura", ex);
            }
            finally
            {
                EndCapture(session);
            }
        }

        private async void RepeatLastRegion(bool settle = true)
        {
            var last = Settings.LastRegion;
            if (last == null || last.Length != 4)
            {
                Notify("Ainda não há uma região anterior. Selecione uma agora.");
                StartRegionCapture();
                return;
            }
            var session = await BeginCapture(0);
            if (session == null) return;
            try
            {
                if (settle) await Task.Delay(150);
                using var shot = ScreenCapturer.CaptureVirtualScreen(out var bounds, Settings.IncludeCursor);
                var r = ImageUtil.Clamp(new PixelRect(last[0] - bounds.X, last[1] - bounds.Y, last[2], last[3]), shot);
                OnCaptured(ImageUtil.Crop(shot, r));
            }
            catch (Exception ex)
            {
                ShowError("Falha na captura", ex);
            }
            finally
            {
                EndCapture(session);
            }
        }

        private async void StartFullScreenCapture()
        {
            var session = await BeginCapture(0);
            if (session == null) return;
            bool editorWasVisible = _editor?.IsVisible == true && _editor.WindowState != WindowState.Minimized;
            try
            {
                if (editorWasVisible) _editor!.Hide();
                await Task.Delay(250);
                var shot = ScreenCapturer.CaptureVirtualScreen(out _, Settings.IncludeCursor);
                OnCaptured(shot);
            }
            catch (Exception ex)
            {
                ShowError("Falha na captura", ex);
            }
            finally
            {
                EndCapture(session);
                // OnCaptured only reopens the editor when the settings say so; never leave it hidden.
                if (editorWasVisible && _editor != null && !_editor.IsVisible) _editor.Show();
            }
        }

        /// <summary>
        /// Copies, saves and shows a new capture. Compressing the image and writing files happens in the
        /// background, so the editor opens right away whatever the size of the screen.
        /// </summary>
        /// <param name="warning">Something the user must know about this capture.</param>
        private async void OnCaptured(Bitmap image, bool? openEditor = null, bool forceCopy = false, string? warning = null)
        {
            try
            {
                var doc = new CaptureDocument(image);
                bool copy = Settings.CopyAfterCapture || forceCopy;
                bool edit = openEditor ?? Settings.OpenEditorAfterCapture;

                // The order matters: the clipboard first, that is what the user pastes next.
                var copying = copy ? ImageClipboard.SetAsync(image) : Task.FromResult(true);
                var saving = SaveToLibrary(doc); // always keep an editable copy in the library
                var exporting = Settings.AutoExport ? Task.Run(() => AutoExport(image)) : Task.FromResult<string?>(null);
                if (edit) ShowEditor().OpenDocument(doc);

                string? problem = warning;
                if (!await copying)
                    problem = "Não foi possível copiar para a área de transferência (outro programa está usando).";

                try { await saving; }
                catch (Exception ex)
                {
                    Log.Error("Salvar na biblioteca", ex);
                    if (doc.FilePath != null && !File.Exists(doc.FilePath)) doc.FilePath = null; // an edit saves it anew
                    problem = "Não foi possível salvar na biblioteca: " + ex.Message;
                }

                string? exported = null;
                try { exported = await exporting; }
                catch (Exception ex)
                {
                    Log.Error("Salvar a imagem automaticamente", ex);
                    problem = "Não foi possível salvar a imagem: " + ex.Message;
                }

                _editor?.RefreshLibraryPublic();
                if (!edit)
                {
                    _lastQuietCapture = doc;
                    _lastRecording = null;
                }
                if (problem != null)
                {
                    Notify(problem, warning: true);
                }
                else if (!edit)
                {
                    Notify($"{(copy ? "Captura copiada" : "Captura salva")} ({image.PixelSize.Width} × {image.PixelSize.Height}). Clique aqui para editar." +
                           (exported != null ? $"\nArquivo: {Path.GetFileName(exported)}" : ""));
                }
                IndexTextInBackground(doc);
            }
            catch (Exception ex)
            {
                ShowError("Falha na captura", ex);
            }
        }

        /// <summary>Queues the capture for writing; an error in any step ends up in the task.</summary>
        private static async Task SaveToLibrary(CaptureDocument doc) => await DocumentStore.SaveAsync(doc, Library.NewPath());

        /// <summary>A window that can own a file dialog when the editor is not open.</summary>
        private async Task<T> WithDialogHost<T>(Func<Window, Task<T>> action)
        {
            if (_editor != null && _editor.IsVisible && _editor.WindowState != WindowState.Minimized)
                return await action(_editor);

            var host = new Window
            {
                Width = 1,
                Height = 1,
                ShowInTaskbar = false,
                SystemDecorations = SystemDecorations.None,
                Opacity = 0,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Title = "ShotMark",
                Icon = AppIcon.Window,
                Topmost = true, // or the dialog could open unnoticed behind the program being captured
            };
            host.Show();
            try { Platform.ForceForeground(host); }
            catch (Exception ex) { Log.Error("Trazer a janela de salvar para a frente", ex); }
            try { return await action(host); }
            finally { host.Close(); }
        }

        private async void SaveCaptureAs(Bitmap img)
        {
            try
            {
                string? path = await WithDialogHost(async host =>
                {
                    IStorageFolder? start = null;
                    try { start = await host.StorageProvider.TryGetFolderFromPathAsync(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)); }
                    catch (Exception) { /* the dialog opens in its default folder */ }
                    var file = await host.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                    {
                        SuggestedFileName = Settings.BuildFileName(DateTime.Now),
                        DefaultExtension = "png",
                        SuggestedStartLocation = start,
                        ShowOverwritePrompt = true,
                        FileTypeChoices = new[]
                        {
                            new FilePickerFileType("PNG (*.png)") { Patterns = new[] { "*.png" } },
                            new FilePickerFileType("JPEG (*.jpg)") { Patterns = new[] { "*.jpg" } },
                            new FilePickerFileType("Bitmap (*.bmp)") { Patterns = new[] { "*.bmp" } },
                            new FilePickerFileType("PDF (*.pdf)") { Patterns = new[] { "*.pdf" } },
                        },
                    });
                    return file?.TryGetLocalPath();
                });
                if (string.IsNullOrEmpty(path)) return;
                if (string.IsNullOrEmpty(Path.GetExtension(path))) path += ".png";

                await Task.Run(() =>
                {
                    if (string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
                        PdfWriter.WriteImage(img, path);
                    else
                        ImageUtil.SaveImage(img, path);
                });
                Notify("Imagem salva em " + path);
            }
            catch (Exception ex)
            {
                ShowError("Falha ao salvar", ex);
            }
        }

        // ---- area picking for recording / scrolling ------------------------------------

        private async void PickAreaThen(string prompt, Action<PixelRect> then)
        {
            var session = await BeginCapture(0);
            if (session == null) return;
            PixelRect? picked = null;
            try
            {
                await Task.Delay(180);
                using var shot = ScreenCapturer.CaptureVirtualScreen(out var bounds);
                var regions = ScreenCapturer.GetSnapRegions(bounds);
                var overlay = new CaptureOverlay(shot, bounds, regions, actionBar: false, prompt: prompt);
                session.Overlay = overlay;
                await overlay.ShowAsync();
                session.Overlay = null;
                if (overlay.Result is PixelRect r && r.Width > 16 && r.Height > 16)
                {
                    r = ImageUtil.Clamp(r, shot);
                    picked = new PixelRect(r.X + bounds.X, r.Y + bounds.Y, r.Width, r.Height);
                }
            }
            catch (Exception ex)
            {
                ShowError("Falha ao selecionar a área", ex);
            }
            finally
            {
                EndCapture(session);
            }
            if (picked is PixelRect area) then(area);
        }

        // ---- scrolling capture --------------------------------------------------------

        private void StartScrollFlow() =>
            PickAreaThen("Selecione a área que rola (por exemplo, o conteúdo da página) — Esc cancela", RunScrollCapture);

        private async void RunScrollCapture(PixelRect area)
        {
            var session = await BeginCapture(0);
            if (session == null) return;
            using var cts = new CancellationTokenSource();
            session.Stop = cts.Cancel;
            FloatingBar? bar = null;
            try
            {
                IProgress<string>? progress = null;
                if (FloatingBar.CanShow(area))
                {
                    var shown = bar = new FloatingBar(area, "Capturando rolagem…", showDot: false);
                    bar.AddButton("Parar", () => cts.Cancel(), danger: true);
                    bar.Show();
                    progress = new Progress<string>(t => shown.Text = t);
                    await Task.Delay(250);
                }
                else
                {
                    // The bar would be in the image. Say how to stop, and take the notice away before starting.
                    Toast.Show("A captura com rolagem vai começar." + (StopKeys() is string key ? $" Para parar antes do fim, use {key}." : ""));
                    await Task.Delay(2500);
                    if (Toast.Hide()) await Task.Delay(250);
                }
                var result = await ScrollCapture.RunAsync(area, cts.Token, progress);
                session.Stop = null;
                bar?.Close();
                bar = null;
                if (result != null) OnCaptured(result.Image, warning: result.Warning);
                else Notify("A área é pequena demais para a captura com rolagem.", warning: true);
            }
            catch (Exception ex)
            {
                ShowError("Falha na captura com rolagem", ex);
            }
            finally
            {
                session.Stop = null;
                bar?.Close();
                EndCapture(session);
            }
        }

        // ---- screen recording ---------------------------------------------------------

        private void StartRecordingFlow(bool gif)
        {
            if (_recorder != null)
            {
                StopRecording();
                return;
            }
            PickAreaThen(gif ? "Selecione a área para gravar o GIF — Esc cancela" : "Selecione a área para gravar o vídeo — Esc cancela",
                area => StartRecording(area, gif));
        }

        private bool _recordingStarting;
        private Task<ScreenRecorder>? _preparing;

        /// <summary>Recordings already stopped whose files are still being written.</summary>
        private readonly List<Task> _finishing = new List<Task>();

        /// <summary>Keeps the task in <see cref="_finishing"/> until it ends (UI thread).</summary>
        private Task TrackFinishing(Task task)
        {
            _finishing.Add(task);
            task.ContinueWith(_ => Dispatcher.UIThread.Post(() => _finishing.Remove(task)), TaskScheduler.Default);
            return task;
        }

        /// <summary>The key that stops what has no control bar on the screen; null when no hotkey works (Wayland, or all taken).</summary>
        private string? StopKeys()
        {
            if (_printHookActive) return "Print Screen";
            string key = Settings.RegionHotkey.ToString();
            return Settings.RegionHotkey.IsEmpty || _hotkeys == null || _takenHotkeys.Exists(t => t.Hotkey.ToString() == key) ? null : key;
        }

        private async void StartRecording(PixelRect area, bool gif, bool minimizeEditor = true)
        {
            if (_recorder != null || _recordingStarting)
            {
                Notify("Já há uma gravação em andamento. Pare a atual antes de começar outra.", warning: true);
                return;
            }
            _recordingStarting = true;
            string? noVideo = null;
            try
            {
                string folder = Path.Combine(Library.Folder, "Gravações");
                Directory.CreateDirectory(folder);
                string ext = gif ? ".gif" : ".mp4";
                string baseName = Settings.BuildFileName(DateTime.Now).Replace("Captura", "Gravação");
                string path = Path.Combine(folder, baseName + ext);
                int i = 2;
                while (File.Exists(path)) path = Path.Combine(folder, $"{baseName} ({i++}){ext}");

                // The encoder starts during the countdown. If it cannot, it mostly fails at once: then don't even count.
                var preparing = _preparing = ScreenRecorder.PrepareAsync(area, Settings.RecordFps, Settings.RecordCursor, gif, path);
                await Task.WhenAny(preparing, Task.Delay(250));
                if (preparing.IsFaulted) await preparing;

                if (minimizeEditor && _editor?.IsVisible == true) _editor.WindowState = WindowState.Minimized;
                // Without a hotkey, a bar that shows in the recording is better than a recording that cannot be stopped.
                bool showBar = FloatingBar.CanShow(area) || StopKeys() == null;
                if (!showBar)
                {
                    // Where the system cannot leave windows out of the picture (Linux) and there is no room beside the area.
                    Toast.Show("A barra de controle não aparece porque sairia na gravação. " +
                               $"Para parar, use {StopKeys()}" + (_tray != null ? " ou o item \"Parar gravação\" no menu da bandeja." : "."), warning: true);
                }
                await Countdown.RunAsync(3);
                if (!showBar && Toast.Hide()) await Task.Delay(250);

                var recorder = await preparing;
                if (_exiting || _preparing == null) return; // leaving: already discarded

                if (RecordingFrame.CanShow(area))
                {
                    _recordFrame = new RecordingFrame(area);
                    _recordFrame.Show();
                }
                if (showBar) ShowRecordBar(area, gif);

                recorder.Begin();
                _recorder = recorder;
                _preparing = null;
                Log.Info($"Gravação iniciada: {path} ({area.Width}x{area.Height})");

                bool blink = false;
                _recordTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                _recordTimer.Tick += (_, _) =>
                {
                    if (_recorder == null) return;
                    if (_recorder.EndedByItself)
                    {
                        StopRecording();
                        return;
                    }
                    if (_recordBar == null) return;
                    var t = _recorder.Elapsed;
                    _recordBar.Text = (gif ? "GIF  " : "") + $"{(int)t.TotalMinutes:00}:{t.Seconds:00}" +
                                      (_recorder.IsPaused ? "  (pausado)" : _recorder.IsInterrupted ? "  (sem acesso à tela)" : "");
                    blink = !blink;
                    _recordBar.SetDotVisible(_recorder.IsPaused || blink);
                };
                _recordTimer.Start();

                if (_stopRecordingItem != null) _stopRecordingItem.IsEnabled = true;
            }
            catch (VideoUnavailableException ex)
            {
                CloseRecordingUi();
                noVideo = ex.Message;
            }
            catch (Exception ex)
            {
                CloseRecordingUi();
                _recorder = null;
                ShowError("Não foi possível iniciar a gravação", ex);
            }
            finally
            {
                // Given up before it started.
                if (_preparing != null) _ = TrackFinishing(DiscardAsync(_preparing));
                _preparing = null;
                _recordingStarting = false;
            }

            if (noVideo == null || _exiting) return;
            Toast.Hide();
            var answer = await MessageBox.ShowAsync(null, $"Não foi possível gravar em MP4.\n\n{noVideo}\n\nQuer gravar esta área em GIF animado?",
                "ShotMark", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (answer == MessageBoxResult.Yes) StartRecording(area, gif: true, minimizeEditor);
        }

        private void ShowRecordBar(PixelRect area, bool gif)
        {
            _recordBar = new FloatingBar(area, gif ? "GIF  00:00" : "00:00", showDot: true);
            Button? pause = null;
            pause = _recordBar.AddButton("Pausar", () =>
            {
                if (_recorder == null) return;
                _recorder.TogglePause();
                pause!.Content = _recorder.IsPaused ? "Continuar" : "Pausar";
            });
            _recordBar.AddButton("Parar", StopRecording, danger: true);
            _recordBar.AddButton("Cancelar", CancelRecording);
            _recordBar.Show();
        }

        private static async Task DiscardAsync(Task<ScreenRecorder> preparing)
        {
            try { await (await preparing.ConfigureAwait(false)).CancelAsync().ConfigureAwait(false); }
            catch (Exception) { /* it could not start, which was already reported */ }
        }

        private void CloseRecordingUi()
        {
            _recordTimer?.Stop();
            _recordTimer = null;
            _recordBar?.Close();
            _recordBar = null;
            _recordFrame?.Close();
            _recordFrame = null;
            if (_stopRecordingItem != null) _stopRecordingItem.IsEnabled = false;
        }

        private async void StopRecording()
        {
            var rec = _recorder;
            if (rec == null) return;
            _recorder = null;
            CloseRecordingUi();
            bool failed = rec.EndedByItself;
            try
            {
                await TrackFinishing(rec.StopAsync());
                Log.Info($"Gravação concluída: {rec.OutputPath} (quadros descartados: {rec.DroppedFrames})");
                _lastRecording = rec.OutputPath;
                _lastQuietCapture = null;
                string name = Path.GetFileName(rec.OutputPath);
                if (rec.CaptureError != null)
                    Notify($"A gravação parou antes do fim: {rec.CaptureError.Message}\nO que foi gravado até ali está em {name}. Clique aqui para assistir.", warning: true);
                else
                    Notify($"Gravação salva: {name}" + (rec.ReducedTo is { } size ? $" (reduzida para {size.Width} × {size.Height}, o limite do vídeo)" : "") +
                           ". Clique aqui para assistir.");
                _editor?.RefreshLibraryPublic();
            }
            catch (Exception ex)
            {
                ShowError(failed ? "A gravação foi interrompida" : "Falha ao finalizar a gravação", ex);
            }
        }

        private async void CancelRecording()
        {
            var rec = _recorder;
            if (rec == null) return;
            _recorder = null;
            CloseRecordingUi();
            try { await TrackFinishing(rec.CancelAsync()); }
            catch (Exception ex) { Log.Error("Cancelar gravação", ex); }
            Notify("Gravação cancelada.");
        }

        /// <summary>
        /// Indexes (OCR) older captures that have no searchable text yet, one at a time,
        /// a few seconds after startup so it never competes with the user.
        /// </summary>
        private static async void IndexLibraryBacklog()
        {
            try
            {
                await Task.Delay(5000);
                if (!Settings.IndexText || !Platform.OcrAvailable) return;
                var pending = new List<string>();
                foreach (var f in Directory.Exists(Library.Folder)
                             ? Directory.EnumerateFiles(Library.Folder, "*" + DocumentStore.Extension)
                             : Array.Empty<string>())
                {
                    if (!LibraryIndex.Has(f)) pending.Add(f);
                }
                if (pending.Count == 0) return;
                Log.Info($"Indexando texto de {pending.Count} capturas antigas");
                foreach (var path in pending)
                {
                    if (!Settings.IndexText) return;
                    try
                    {
                        string text = await Task.Run(async () =>
                        {
                            using var image = DocumentStore.Load(path).Image;
                            return await Platform.RecognizeTextAsync(image);
                        });
                        LibraryIndex.Set(path, text);
                    }
                    catch (Exception ex)
                    {
                        Log.Error("Indexar captura antiga: " + Path.GetFileName(path), ex);
                        LibraryIndex.Set(path, ""); // don't retry a broken file forever
                    }
                    await Task.Delay(300);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Indexar biblioteca", ex);
            }
        }

        /// <summary>Runs OCR after the capture so the library search finds text inside images.</summary>
        private static async void IndexTextInBackground(CaptureDocument doc)
        {
            if (!Settings.IndexText || doc.FilePath == null || !Platform.OcrAvailable) return;
            try
            {
                await Task.Delay(400); // let the editor open first
                var image = doc.Image;
                string text = await Task.Run(() => Platform.RecognizeTextAsync(image));
                LibraryIndex.Set(doc.FilePath, text);
            }
            catch (Exception ex)
            {
                Log.Error("Indexar texto (OCR)", ex);
            }
        }

        private static readonly object ExportGate = new object();

        private static string? AutoExport(Bitmap image)
        {
            lock (ExportGate) return ExportImage(image); // two captures in the same second must not pick the same name
        }

        private static string ExportImage(Bitmap image)
        {
            string folder = string.IsNullOrWhiteSpace(Settings.AutoExportFolder)
                ? Path.Combine(Library.Folder, "Exportadas")
                : Settings.AutoExportFolder;
            Directory.CreateDirectory(folder);
            string ext = "." + (Settings.ExportFormat is "jpg" or "bmp" ? Settings.ExportFormat : "png");
            string baseName = Settings.BuildFileName(DateTime.Now);
            string path = Path.Combine(folder, baseName + ext);
            int i = 2;
            while (File.Exists(path)) path = Path.Combine(folder, $"{baseName} ({i++}){ext}");
            ImageUtil.SaveImage(image, path);
            return path;
        }

        // ---- windows -------------------------------------------------------------

        private EditorWindow ShowEditor()
        {
            if (_editor == null)
            {
                _editor = new EditorWindow { Icon = AppIcon.Window };
                _editor.CaptureRequested += (_, _) => StartRegionCapture();
                _editor.FullScreenCaptureRequested += (_, _) => StartFullScreenCapture();
                _editor.DelayedCaptureRequested += (_, seconds) => StartRegionCapture(seconds);
                _editor.RepeatCaptureRequested += (_, _) => RepeatLastRegion();
                _editor.SettingsRequested += (_, _) => ShowSettings();
                _editor.ScrollCaptureRequested += (_, _) => StartScrollFlow();
                _editor.RecordRequested += (_, gif) => StartRecordingFlow(gif);
                _editor.WhatsNewRequested += (_, _) => ShowWhatsNew();
                _editor.SetNewsBadge(_hasUnseenNews);
                _editor.Closed += (_, _) => _editor = null;
            }

            if (!_editor.IsVisible) _editor.Show();
            if (_editor.WindowState == WindowState.Minimized) _editor.WindowState = WindowState.Normal;
            _editor.Activate();
            // Bring to front even when the capture was started from another app.
            try { Platform.ForceForeground(_editor); }
            catch (Exception ex) { Log.Error("Trazer o editor para a frente", ex); }
            return _editor;
        }

        private static void OpenLibraryFolder()
        {
            try
            {
                Directory.CreateDirectory(Library.Folder);
                Shell.OpenPath(Library.Folder);
            }
            catch (Exception ex)
            {
                Log.Error("Abrir pasta de capturas", ex);
            }
        }

        private void ExitApp()
        {
            _exiting = true;
            FinishRecordingBeforeExit();
            _editor?.Close();
            _desktop?.Shutdown();
        }

        /// <summary>
        /// Stops an ongoing recording and waits for the file to be finished. The capture and encoder
        /// threads are background threads, so without this they would die with the process and leave
        /// an unplayable MP4 (no index) or no GIF at all.
        /// </summary>
        private void FinishRecordingBeforeExit()
        {
            var rec = _recorder;
            if (rec != null)
            {
                _recorder = null;
                CloseRecordingUi();
                TrackFinishing(rec.StopAsync());
            }
            if (_preparing != null) TrackFinishing(DiscardAsync(_preparing));
            _preparing = null;
            // Also the one stopped a moment ago, whose file may still be missing its last part.
            if (_finishing.Count == 0) return;
            try
            {
                // None of these tasks needs the (blocked) UI thread to go on.
                if (Task.WaitAll(_finishing.ToArray(), TimeSpan.FromSeconds(20)))
                    Log.Info("Gravação finalizada ao sair.");
                else
                    Log.Info("A gravação não terminou a tempo ao sair.");
            }
            catch (Exception ex)
            {
                Log.Error("Finalizar gravação ao sair", ex);
            }
            _finishing.Clear();
        }

        private static async void ShowError(string title, Exception ex)
        {
            Log.Error(title, ex);
            try
            {
                await MessageBox.ShowAsync(MessageBox.ActiveWindow, $"{title}:\n\n{ex.Message}", "ShotMark", MessageBoxButtons.Ok, MessageBoxIcon.Error);
            }
            catch (Exception inner)
            {
                Log.Error("Mostrar erro", inner);
            }
        }

        // ---- what's new -----------------------------------------------------------

        /// <summary>
        /// First start after an update (manual or automatic): a notice opens the release notes,
        /// and the editor's "Novidades" button shows a dot until they are opened.
        /// </summary>
        private void AnnounceNewVersion()
        {
            var current = UpdateService.CurrentVersion;
            string currentText = UpdateService.Format(current);
            var seen = UpdateService.ParseVersion(Settings.LastSeenVersion ?? "");

            if (seen == null && AppSettings.IsFirstRun)
            {
                // Fresh install: nothing "new" to announce.
                Settings.LastSeenVersion = currentText;
                Settings.Save();
                return;
            }
            if (seen != null && seen >= current) return;

            // Updated (or coming from 1.0.0, which did not record the version).
            _hasUnseenNews = true;
            _editor?.SetNewsBadge(true);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Notify($"O ShotMark foi atualizado para a versão {currentText}. Clique aqui para ver as novidades.",
                    onClick: () => ShowWhatsNew(justUpdated: true));
            };
            timer.Start();
        }

        internal void ShowWhatsNew() => ShowWhatsNew(justUpdated: false);

        private void ShowWhatsNew(bool justUpdated)
        {
            if (_whatsNewWindow != null)
            {
                _whatsNewWindow.Activate();
                return;
            }
            _whatsNewWindow = new WhatsNewWindow(justUpdated) { Icon = AppIcon.Window };
            _whatsNewWindow.Closed += (_, _) => _whatsNewWindow = null;
            _whatsNewWindow.Show();
            _whatsNewWindow.Activate();

            Settings.LastSeenVersion = UpdateService.Format(UpdateService.CurrentVersion);
            Settings.Save();
            _hasUnseenNews = false;
            _editor?.SetNewsBadge(false);
        }

        // ---- updates ---------------------------------------------------------------

        /// <summary>Checks GitHub shortly after startup and then every 6 hours (at most once a day each).</summary>
        private void StartUpdateChecks()
        {
            _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            _updateTimer.Tick += (_, _) =>
            {
                _updateTimer.Interval = TimeSpan.FromHours(6);
                CheckForUpdatesInBackground();
            };
            _updateTimer.Start();
        }

        private async void CheckForUpdatesInBackground()
        {
            if (!Settings.AutoCheckUpdates || _updateWindow != null) return;
            if (Settings.LastUpdateCheckUtc is DateTime last && DateTime.UtcNow - last < TimeSpan.FromHours(20)) return;
            try
            {
                var info = await UpdateService.CheckAsync();
                Settings.LastUpdateCheckUtc = DateTime.UtcNow;
                Settings.Save();
                if (info == null || info.VersionText == Settings.SkippedUpdateVersion) return;
                Log.Info($"Nova versão disponível: {info.VersionText}");
                Notify($"ShotMark {info.VersionText} está disponível. Clique aqui para ver as novidades e atualizar.", onClick: () => ShowUpdate(info));
            }
            catch (Exception ex)
            {
                // Offline, proxy, GitHub rate limit…: try again on the next round, silently.
                Log.Info("Verificação de atualização falhou: " + ex.Message);
            }
        }

        /// <summary>Tray menu / Settings › Sobre: always answers, even when there is nothing new.</summary>
        internal async void CheckForUpdatesInteractive()
        {
            if (_updateWindow != null)
            {
                _updateWindow.Activate();
                return;
            }
            try
            {
                var info = await UpdateService.CheckAsync();
                Settings.LastUpdateCheckUtc = DateTime.UtcNow;
                Settings.Save();
                if (info == null)
                {
                    await MessageBox.ShowAsync(MessageBox.ActiveWindow,
                        $"Você já está usando a versão mais recente ({UpdateService.Format(UpdateService.CurrentVersion)}).",
                        "ShotMark", MessageBoxButtons.Ok, MessageBoxIcon.Information);
                    return;
                }
                ShowUpdate(info); // a manual check also offers a version that was skipped before
            }
            catch (Exception ex)
            {
                Log.Error("Verificar atualizações", ex);
                await MessageBox.ShowAsync(MessageBox.ActiveWindow, "Não foi possível verificar atualizações agora.\n\n" + ex.Message,
                    "ShotMark", MessageBoxButtons.Ok, MessageBoxIcon.Warning);
            }
        }

        private void ShowUpdate(UpdateInfo info)
        {
            if (_updateWindow != null)
            {
                _updateWindow.Activate();
                return;
            }
            var window = new UpdateWindow(info, CanInstallUpdate, ExitApp) { Icon = AppIcon.Window };
            _updateWindow = window;
            window.Closed += (_, _) =>
            {
                if (window.Skipped)
                {
                    Settings.SkippedUpdateVersion = info.VersionText;
                    Settings.Save();
                }
                _updateWindow = null;
            };
            window.Show();
            window.Activate();
        }

        private async Task<bool> CanInstallUpdate()
        {
            if (_recorder != null || _recordingStarting || _finishing.Count > 0 || _capture != null)
            {
                await MessageBox.ShowAsync(_updateWindow, "Termine a gravação ou a captura em andamento antes de atualizar.",
                    "ShotMark", MessageBoxButtons.Ok, MessageBoxIcon.Information);
                return false;
            }
            return true;
        }
    }
}
