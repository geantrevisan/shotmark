using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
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
            // Below the control, or above it when there is no room. By default they follow the pointer, and near the
            // bottom of the screen (the card of a capture is always there) they covered it: the click went to the tooltip.
            ToolTip.TipProperty.Changed.AddClassHandler<Control>((control, _) =>
            {
                ToolTip.SetPlacement(control, PlacementMode.Bottom);
                ToolTip.SetVerticalOffset(control, 0);
            });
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

            if (AppSettings.LoadProblem != null) Settings.Save(); // the file may be readable by now, or needs its bad parts replaced
            TextIndexer.Start();
            CleanUpLeftovers();
            ExitCleanlyOnSignals();
            ListenForOpenedFiles();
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
            if (AppSettings.LoadProblem is string settingsProblem) Notify(settingsProblem, warning: true);
            else if (!Platform.SupportsGlobalHotkeys) ExplainSystemShortcuts();

            StartUpdateChecks();
            bool updateFailed = HasArg(args, UpdateInstaller.FailedArgument);
            if (AppSettings.LoadProblem == null && !updateFailed) AnnounceNewVersion(); // it would take the place of the warning
            if (updateFailed)
            {
                Notify($"A atualização não foi concluída. O ShotMark continua na versão {UpdateService.Format(UpdateService.CurrentVersion)}. " +
                       "Clique aqui para baixar a nova pela página de versões.", warning: true, onClick: () => Shell.OpenUrl(UpdateService.ReleasesPage));
            }
            // Not right away: the setup or the helper that opened this copy may still be closing.
            DispatcherTimer.RunOnce(() => Task.Run(UpdateService.CleanUp), TimeSpan.FromMinutes(1));
        }

        /// <summary>Where the system does not allow global hotkeys (Wayland): says once how to get the same result.</summary>
        private void ExplainSystemShortcuts()
        {
            if (Settings.SystemShortcutHintShown) return;
            Settings.SystemShortcutHintShown = true;
            Settings.Save();
            Notify("Nesta sessão (Wayland) os programas não podem ter atalhos globais. Crie um atalho nas configurações do sistema: " +
                   "clique aqui para ver o comando.", onClick: () => ShowSettings("Hotkeys"));
        }

        /// <summary>Files left by a crash and old temporary images, a few seconds after the start.</summary>
        private async void CleanUpLeftovers()
        {
            try
            {
                await Task.Delay(4000);
                var recovered = await Task.Run(() =>
                {
                    TempFolder.DeleteOld();
                    return Library.RecoverLeftovers();
                });
                if (recovered.Count == 0) return;
                Log.Info("Capturas recuperadas: " + string.Join(", ", recovered));
                _editor?.RefreshLibraryPublic();
                Notify(recovered.Count == 1
                    ? $"Uma captura que não tinha terminado de ser salva foi recuperada: {Path.GetFileName(recovered[0])}"
                    : $"{recovered.Count} capturas que não tinham terminado de ser salvas foram recuperadas. Elas estão na biblioteca.", warning: true);
            }
            catch (Exception ex)
            {
                Log.Error("Limpar arquivos antigos", ex);
            }
        }

        private readonly List<IDisposable> _signals = new List<IDisposable>();

        /// <summary>
        /// Logging out, shutting down or closing the terminal ends the app with a signal on Linux and macOS, which
        /// by default kills it on the spot: the last edit and a recording in progress would be lost.
        /// (Windows asks through ShutdownRequested.)
        /// </summary>
        private void ExitCleanlyOnSignals()
        {
            if (OperatingSystem.IsWindows()) return;
            int asked = 0;
            foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP })
            {
                _signals.Add(PosixSignalRegistration.Create(signal, context =>
                {
                    context.Cancel = true;
                    if (Interlocked.Exchange(ref asked, 1) != 0)
                    {
                        // A session that ends may send two different signals; only Ctrl+C again means "right now".
                        if (signal == PosixSignal.SIGINT) Environment.Exit(1);
                        return;
                    }
                    Log.Info($"Encerrando a pedido do sistema ({signal}).");
                    var started = new ManualResetEventSlim();
                    Dispatcher.UIThread.Post(() =>
                    {
                        started.Set();
                        ExitForSystem();
                    }, DispatcherPriority.Send);
                    // A hung interface must not hold the session; once it answers, a recording gets time to be finished.
                    new Thread(() =>
                    {
                        if (started.Wait(5000)) Thread.Sleep(25000);
                        Log.Info("O ShotMark não encerrou a tempo e foi interrompido.");
                        Environment.Exit(1);
                    })
                    { IsBackground = true, Name = "ShotMark exit" }.Start();
                }));
            }
        }

        private string TrayHint()
        {
            if (!Platform.SupportsGlobalHotkeys)
                return "O ShotMark está na bandeja. Clique no ícone para capturar, ou crie um atalho nas configurações do sistema (veja Configurações › Atalhos).";
            string key = _printHookActive ? "Aperte Print Screen para capturar."
                : _winShiftSActive ? "Aperte Win+Shift+S para capturar." : $"Use {Settings.RegionHotkey} para capturar.";
            return "O ShotMark está na bandeja. " + key;
        }

        /// <summary>Runs a capture command given on the command line (also when sent by a second instance).</summary>
        private bool RunCommand(string[] args)
        {
            if (HasArg(args, "--capture")) { StartRegionCapture(); return true; }
            if (HasArg(args, "--window")) { CaptureActiveWindow(); return true; }
            if (HasArg(args, "--fullscreen")) { StartFullScreenCapture(); return true; }
            if (HasArg(args, "--ocr")) { StartOcrCapture(); return true; }
            return OpenFileArgument(args);
        }

        /// <summary>"Open with ShotMark": a project or image given on the command line opens in the editor.</summary>
        private bool OpenFileArgument(string[] args)
        {
            string? file = Array.Find(args, a => a.Length > 0 && a[0] != '-');
            if (file == null) return false;
            var editor = ShowEditor();
            if (File.Exists(file)) editor.OpenFile(Path.GetFullPath(file));
            else Notify("Arquivo não encontrado: " + file, warning: true);
            return true;
        }

        /// <summary>The running copy has another current folder: files go to it with their full path.</summary>
        private static string[] WithFullPaths(string[] args) =>
            args.Select(a => a.Length > 0 && a[0] != '-' && File.Exists(a) ? Path.GetFullPath(a) : a).ToArray();

        /// <summary>macOS does not pass files on the command line, it sends them to the app (also while it is running).</summary>
        private void ListenForOpenedFiles()
        {
            if (TryGetFeature(typeof(IActivatableLifetime)) is not IActivatableLifetime activatable) return;
            activatable.Activated += (_, e) =>
            {
                if (e is not FileActivatedEventArgs opened) return;
                string? file = opened.Files.Select(f => f.TryGetLocalPath()).FirstOrDefault(p => !string.IsNullOrEmpty(p));
                if (file != null) Dispatcher.UIThread.Post(() => OpenFileArgument(new[] { file }));
            };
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
                writer.WriteLine(string.Join("\t", WithFullPaths(args)));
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
        /// --capture / --window / --fullscreen / --ocr it starts that capture instead, so a desktop keyboard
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
                            // The setup gave up but never closed this copy: the update window already says so.
                            if (HasArg(args, UpdateInstaller.FailedArgument)) return;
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
            var failed = ApplyHotkeys();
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

        /// <summary>Registers everything again from the current settings; returns the hotkeys other programs hold.</summary>
        private List<string> ApplyHotkeys()
        {
            _hotkeys?.UnregisterAll();
            if (_hotkeysSuspended) return new List<string>(); // done when they come back
            SetupCaptureKeyHook();
            return RegisterHotkeys();
        }

        private bool _hotkeysSuspended;

        /// <summary>Lets go of every global hotkey while Configurações records a new one.</summary>
        internal void SuspendHotkeys()
        {
            if (_hotkeysSuspended) return;
            _hotkeysSuspended = true;
            _hotkeyRetry?.Stop();
            _fallbackRetry?.Stop();
            _printHook?.Dispose();
            _printHook = null;
            _hotkeys?.UnregisterAll();
        }

        internal void ResumeHotkeys()
        {
            if (!_hotkeysSuspended) return;
            _hotkeysSuspended = false;
            if (!_exiting && !_exitDone) ApplyHotkeys();
        }

        private bool _settingsOpen;
        private SettingsWindow? _settingsWindow;

        private void ShowSettings() => ShowSettings(null);

        /// <param name="page">Page to show first (the Tag of its button), null for the usual one.</param>
        private async void ShowSettings(string? page)
        {
            if (_settingsOpen) return;
            _settingsOpen = true;
            try
            {
                var owner = _editor != null && _editor.IsVisible ? _editor : null;
                var win = _settingsWindow = new SettingsWindow { Icon = AppIcon.Window };
                if (page != null) win.ShowPage(page);
                // Until something in it has the focus, the keys (Esc, Delete…) would go on acting on the editor behind.
                win.Focusable = true;
                win.FocusAdorner = null;
                win.Opened += (_, _) => win.Focus();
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
                _settingsWindow = null;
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
            menu.Add(Item("Copiar texto da tela", () => StartOcrCapture()));

            var delayedMenu = new NativeMenu();
            delayedMenu.Add(Item("3 segundos", () => StartRegionCapture(3)));
            delayedMenu.Add(Item("5 segundos", () => StartRegionCapture(5)));
            delayedMenu.Add(Item("10 segundos", () => StartRegionCapture(10)));
            menu.Add(new NativeMenuItem("Captura com atraso") { Menu = delayedMenu });
            menu.Add(Item("Captura com rolagem", () => StartScrollFlow(fromEditor: false)));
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

        private readonly List<(HotkeySetting Hotkey, Action Action)> _printFallback = new List<(HotkeySetting, Action)>();
        private DispatcherTimer? _fallbackRetry;

        /// <summary>
        /// Windows does not call our Print Screen hook while a program running as administrator is in front (Task
        /// Manager, installers), but it still delivers registered hotkeys there. So the key is registered as well;
        /// normally the hook swallows it first. On Windows 11 the registration fails while Print Screen opens the
        /// Snipping Tool: that is no reason to warn (the hook works), only to look again once in a while.
        /// </summary>
        private void RegisterPrintScreenFallback()
        {
            _printFallback.RemoveAll(t => _hotkeys == null || _hotkeys.Register(t.Hotkey.Modifiers, t.Hotkey.Key, t.Action));
            if (_printFallback.Count == 0)
            {
                _fallbackRetry?.Stop();
                return;
            }
            if (_fallbackRetry == null)
            {
                _fallbackRetry = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
                _fallbackRetry.Tick += (_, _) => RegisterPrintScreenFallback();
            }
            _fallbackRetry.Start();
        }

        private List<string> RegisterHotkeys()
        {
            var failed = new List<string>();
            _takenHotkeys.Clear();
            _hotkeyRetry?.Stop();
            _printFallback.Clear();
            _fallbackRetry?.Stop();
            if (_hotkeys == null || !Platform.SupportsGlobalHotkeys) return failed; // nothing to register nor to try again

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
            Add(Settings.OcrHotkey, () => StartOcrCapture(settle: false));
            Add(Settings.DelayedHotkey, () => StartRegionCapture(Settings.DefaultDelaySeconds > 0 ? Settings.DefaultDelaySeconds : 3));

            if (Settings.UsePrintScreenKey && _printHook != null)
            {
                _printFallback.Add((new HotkeySetting(0, VkSnapshot), () => OnPrintScreen(PrintScreenAction.Region)));
                _printFallback.Add((new HotkeySetting(HotkeySetting.ModAlt, VkSnapshot), () => OnPrintScreen(PrintScreenAction.ActiveWindow)));
                _printFallback.Add((new HotkeySetting(HotkeySetting.ModShift, VkSnapshot), () => OnPrintScreen(PrintScreenAction.FullScreen)));
                RegisterPrintScreenFallback();
            }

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

        private bool _printHookActive, _winShiftSActive;
        private long _lastPrintScreen = long.MinValue / 2;

        private void OnPrintScreen(PrintScreenAction action)
        {
            // Should the hook and the registered hotkey both report the same press, it still counts once.
            long now = Environment.TickCount64;
            if (now - _lastPrintScreen < 300) return;
            _lastPrintScreen = now;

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
            // The screen grab above may have kept this thread busy for longer than the limit, with the second report waiting.
            _lastPrintScreen = Environment.TickCount64;
        }

        /// <summary>Takes over Print Screen and Win+Shift+S in every app (even if the system or another tool registered them).</summary>
        private void SetupCaptureKeyHook()
        {
            _printHook?.Dispose();
            _printHook = null;
            _printHookActive = false;
            _winShiftSActive = false;
            bool winShiftS = Settings.UseWinShiftS && Platform.CanTakeWinShiftS;
            if (!Settings.UsePrintScreenKey && !winShiftS) return;
            try
            {
                _printHook = Platform.HookCaptureKeys(OnPrintScreen, Settings.UsePrintScreenKey, winShiftS);
                _printHookActive = _printHook != null && Settings.UsePrintScreenKey;
                _winShiftSActive = _printHook != null && winShiftS;
            }
            catch (Exception ex)
            {
                Notify("Não foi possível assumir as teclas de captura: " + ex.Message, warning: true);
            }
        }

        /// <summary>Shows a notice. Clicking it runs <paramref name="onClick"/>; without one the click only closes it.</summary>
        /// <param name="optional">The user can do without it: not shown when notices are turned off, even if it can be clicked.</param>
        private void Notify(string text, bool warning = false, Action? onClick = null, bool optional = false)
        {
            if (!Settings.ShowNotifications && !warning && (onClick == null || optional)) return;
            try
            {
                Toast.Show(text, warning, onClick);
            }
            catch (Exception ex)
            {
                Log.Error("Notificação", ex);
            }
        }

        // ---- capture flow ----------------------------------------------------------

        /// <summary>The capture in progress: only one at a time.</summary>
        private sealed class CaptureSession
        {
            /// <summary>The selection screen, while it is open.</summary>
            public CaptureOverlay? Overlay;
            /// <summary>Whatever had to leave the screen has already had the time to.</summary>
            public bool Settled;
            /// <summary>Another step follows (recording, scrolling): the editor stays hidden until that one ends.</summary>
            public bool Continues;
            /// <summary>Ends a scrolling capture early; any capture hotkey does.</summary>
            public Action? Stop;
        }

        /// <summary>Set while a countdown is on the screen (delayed capture or recording).</summary>
        private CancellationTokenSource? _countdown;

        /// <summary>The countdown, which any capture key or command cancels. False = cancelled.</summary>
        private async Task<bool> CountDown(int seconds, string caption)
        {
            using var cancel = _countdown = new CancellationTokenSource();
            try { return await Countdown.RunAsync(seconds, caption, cancel.Token); }
            finally { _countdown = null; }
        }

        private bool _editorHidden;
        private WindowState _editorState;

        /// <summary>
        /// Takes the editor off the screen, so it does not cover what is going to be captured. Not while it has a
        /// dialog open: that would close the dialog too.
        /// </summary>
        private bool HideEditor()
        {
            if (_editor == null || !_editor.IsVisible || _editor.WindowState == WindowState.Minimized || _editor.OwnedWindows.Count > 0) return false;
            _editorState = _editor.WindowState;
            _editor.Hide();
            return _editorHidden = true;
        }

        /// <summary>Brings back an editor hidden by <see cref="HideEditor"/>, once no capture or recording needs it out of the way.</summary>
        private void RestoreEditor()
        {
            if (!_editorHidden || _capture != null || _recorder != null || _recordingStarting) return;
            _editorHidden = false;
            if (_exiting || _exitDone || _editor == null || _editor.IsVisible) return;
            ShowHiddenEditor(_editor);
        }

        /// <summary>On X11 a window that was hidden is no longer maximised.</summary>
        private void ShowHiddenEditor(Window editor)
        {
            editor.Show();
            if (editor.WindowState != _editorState) editor.WindowState = _editorState;
        }

        /// <summary>
        /// Reserves the screen for one capture; null when another one is really under way. A selection screen
        /// left open is no reason to refuse: it may be out of sight (another virtual desktop, a monitor that was
        /// turned off, the session locked meanwhile), and then the hotkeys would look dead. It is replaced.
        /// </summary>
        /// <param name="hideEditor">Started from the editor's own buttons: the user wants what is behind it.</param>
        private async Task<CaptureSession?> BeginCapture(int delaySeconds, bool hideEditor = false)
        {
            if (_recorder != null && _recordBar == null)
            {
                StopRecording(); // recording without a control bar: the capture hotkeys are the way to stop it
                return null;
            }
            if (_countdown != null)
            {
                // Pressing a capture key again during the countdown means "never mind".
                _countdown.Cancel();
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
                _capture = null; // not EndCapture: an editor hidden for it stays hidden for the new one
                try { running.Overlay.Dismiss(); }
                catch (Exception ex) { Log.Error("Fechar a seleção anterior", ex); }
                replaced = true;
            }

            string? problem = Platform.CaptureProblem;
            if (problem != null)
            {
                RestoreEditor();
                await MessageBox.ShowAsync(null, problem, "ShotMark", MessageBoxButtons.Ok, MessageBoxIcon.Warning);
                return null;
            }
            var session = _capture = new CaptureSession();
            try
            {
                if (Toast.Hide()) replaced = true;
                bool hidden = hideEditor && HideEditor();
                if (delaySeconds > 0)
                {
                    if (!await CountDown(delaySeconds, "Capturando em"))
                    {
                        EndCapture(session);
                        return null;
                    }
                }
                else if (hidden) await Task.Delay(250); // windows fade out
                else if (replaced) await Task.Delay(120); // until the closed window is off the screen
                session.Settled = hidden || delaySeconds > 0;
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
            if (ReferenceEquals(_capture, session))
            {
                _capture = null;
                if (!session.Continues) RestoreEditor();
            }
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
                OnCaptured(ImageUtil.Crop(shot, r), source: new PixelRect(r.X + bounds.X, r.Y + bounds.Y, r.Width, r.Height));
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
        /// <param name="prompt">Shown instead of the help line.</param>
        private async void StartRegionCapture(int delaySeconds = 0, bool settle = true, bool fromEditor = false, string? prompt = null)
        {
            var session = await BeginCapture(delaySeconds, hideEditor: fromEditor);
            if (session == null) return;
            try
            {
                if (settle && !session.Settled) await Task.Delay(180);
                using var shot = ScreenCapturer.CaptureVirtualScreen(out var bounds, Settings.IncludeCursor);
                var regions = ScreenCapturer.GetSnapRegions(bounds);

                var overlay = new CaptureOverlay(shot, bounds, regions, actionBar: Settings.ShowActionBar, prompt: prompt);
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
                            OnCaptured(ImageUtil.Crop(shot, r), openEditor: false, forceCopy: true, source: area);
                            break;
                        case CaptureAction.Save:
                        {
                            var doc = new CaptureDocument(ImageUtil.Crop(shot, r));
                            KeepCapture(doc);
                            // The dialog can stay open for as long as the user likes: the capture itself is
                            // over, and the hotkeys must keep working meanwhile.
                            Dispatcher.UIThread.Post(() => SaveCaptureAs(doc));
                            break;
                        }
                        case CaptureAction.Pin:
                        {
                            var doc = new CaptureDocument(ImageUtil.Crop(shot, r));
                            KeepCapture(doc);
                            // After the editor is back, so that the pin ends up with the focus (Esc closes it).
                            Dispatcher.UIThread.Post(() => PinCapture(doc, area));
                            break;
                        }
                        case CaptureAction.CopyText:
                        {
                            var img = ImageUtil.Crop(shot, r);
                            Dispatcher.UIThread.Post(() => CopyTextFrom(img));
                            break;
                        }
                        case CaptureAction.RecordMp4:
                        case CaptureAction.RecordGif:
                        {
                            if (_recorder != null || _recordingStarting)
                            {
                                Notify("Já existe uma gravação em andamento. Pare-a antes de começar outra.", warning: true);
                                break;
                            }
                            bool gif = overlay.Action == CaptureAction.RecordGif;
                            session.Continues = true;
                            Dispatcher.UIThread.Post(() => StartRecording(area, gif, minimizeEditor: false));
                            break;
                        }
                        case CaptureAction.Scroll:
                            session.Continues = true;
                            Dispatcher.UIThread.Post(() => RunScrollCapture(area));
                            break;
                        default:
                            OnCaptured(ImageUtil.Crop(shot, r), source: area);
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

        private async void RepeatLastRegion(bool settle = true, bool fromEditor = false)
        {
            var last = Settings.LastRegion;
            if (last == null || last.Length != 4)
            {
                StartRegionCapture(settle: settle, fromEditor: fromEditor, prompt: "Ainda não há uma região anterior. Selecione uma agora — Esc cancela");
                return;
            }
            var session = await BeginCapture(0, hideEditor: fromEditor);
            if (session == null) return;
            bool gone = false;
            try
            {
                if (settle && !session.Settled) await Task.Delay(150);
                using var shot = ScreenCapturer.CaptureVirtualScreen(out var bounds, Settings.IncludeCursor);
                var r = ImageUtil.Clamp(new PixelRect(last[0] - bounds.X, last[1] - bounds.Y, last[2], last[3]), shot);
                gone = r.Width < 2 || r.Height < 2; // e.g. it was on a monitor that is no longer connected
                if (gone) session.Continues = true;
                else OnCaptured(ImageUtil.Crop(shot, r), source: new PixelRect(r.X + bounds.X, r.Y + bounds.Y, r.Width, r.Height));
            }
            catch (Exception ex)
            {
                ShowError("Falha na captura", ex);
            }
            finally
            {
                EndCapture(session);
            }
            // Only now: one capture at a time.
            if (gone) StartRegionCapture(settle: false, fromEditor: fromEditor, prompt: "A última região não está mais na tela. Selecione outra — Esc cancela");
        }

        private async void StartFullScreenCapture()
        {
            var session = await BeginCapture(0, hideEditor: true);
            if (session == null) return;
            try
            {
                if (!session.Settled) await Task.Delay(250);
                var shot = ScreenCapturer.CaptureVirtualScreen(out _, Settings.IncludeCursor);
                OnCaptured(shot);
            }
            catch (Exception ex)
            {
                ShowError("Falha na captura", ex);
            }
            finally
            {
                EndCapture(session); // OnCaptured only reopens the editor when the settings say so; this never leaves it hidden
            }
        }

        /// <summary>
        /// Copies, saves and shows a new capture. Compressing the image and writing files happens in the
        /// background, so the editor opens right away whatever the size of the screen.
        /// </summary>
        /// <param name="source">Where it was on the screen, when it came from one place (a pinned copy opens there).</param>
        /// <param name="warning">Something the user must know about this capture.</param>
        private async void OnCaptured(Bitmap image, bool? openEditor = null, bool forceCopy = false, PixelRect? source = null, string? warning = null)
        {
            try
            {
                var doc = new CaptureDocument(image);
                bool copy = Settings.CopyAfterCapture || forceCopy;
                bool edit = openEditor ?? Settings.OpenEditorAfterCapture;

                var storing = StoreCapture(doc, copy);
                if (edit) ShowEditor().OpenDocument(doc);
                var (problem, exported) = await storing;

                problem ??= warning;
                if (problem != null)
                {
                    NotifyNotStored(doc, problem, inEditor: edit);
                }
                else if (!edit && Settings.ShowNotifications)
                {
                    Toast.ShowCapture(new CaptureCard(image, copy ? "Captura copiada" : "Captura salva",
                        $"{image.PixelSize.Width} × {image.PixelSize.Height}\n" +
                        (exported != null ? "Arquivo: " + Path.GetFileName(exported) : "Arraste a miniatura para outro programa."),
                        Edit: () => EditCapture(doc),
                        Save: () => SaveCaptureAs(doc),
                        Pin: () => PinCapture(doc, source),
                        CopyText: () => CopyTextFrom(doc.Image),
                        WriteFile: () => TempImages.WritePng(image, doc.DisplayName)));
                }
            }
            catch (Exception ex)
            {
                ShowError("Falha na captura", ex);
            }
        }

        /// <summary>
        /// What every new capture goes through: clipboard, library, automatic export and text index. The first
        /// three have already started when this returns.
        /// </summary>
        /// <returns>What went wrong, if anything, and the exported file.</returns>
        private async Task<(string? Problem, string? Exported)> StoreCapture(CaptureDocument doc, bool copy)
        {
            var image = doc.Image;
            // The order matters: the clipboard first, that is what the user pastes next.
            var copying = copy ? ImageClipboard.SetAsync(image) : Task.FromResult(true);
            var saving = SaveToLibrary(doc); // always keep an editable copy in the library
            var exporting = Settings.AutoExport ? Task.Run(() => AutoExport(image)) : Task.FromResult<string?>(null);

            string? problem = null;
            if (!await copying)
                problem = "Não foi possível copiar para a área de transferência (outro programa está usando).";

            try { await saving; }
            catch (Exception ex)
            {
                Log.Error("Salvar na biblioteca", ex);
                // An edit saves it anew, unless one is already being written.
                if (doc.FilePath != null && !DocumentStore.IsPending(doc.FilePath) && !File.Exists(doc.FilePath)) doc.FilePath = null;
                _editor?.SaveFailed(doc, ex); // the editor tries again and does not let the capture go
                problem = "Não foi possível salvar na biblioteca: " + EditorWindow.Explain(ex);
            }

            string? exported = null;
            try { exported = await exporting; }
            catch (Exception ex)
            {
                Log.Error("Salvar a imagem automaticamente", ex);
                problem = "Não foi possível salvar a imagem: " + ex.Message;
            }

            _editor?.RefreshLibraryPublic();
            return (problem, exported);
        }

        /// <summary>For the actions that show something of their own (save dialog, pin): only a problem is announced.</summary>
        private async void KeepCapture(CaptureDocument doc)
        {
            try
            {
                var (problem, _) = await StoreCapture(doc, Settings.CopyAfterCapture);
                if (problem != null) NotifyNotStored(doc, problem, inEditor: false);
            }
            catch (Exception ex)
            {
                ShowError("Falha na captura", ex);
            }
        }

        /// <summary>Without the editor, this notice is the only way left to a capture that did not reach the library.</summary>
        private void NotifyNotStored(CaptureDocument doc, string problem, bool inEditor)
        {
            if (inEditor) Notify(problem, warning: true);
            else Notify(problem + "\nClique aqui para abrir a captura no editor.", warning: true, onClick: () => EditCapture(doc));
        }

        /// <summary>
        /// Opens a capture made some time ago (a pin can stay for hours). It may have been edited since from the
        /// library: the file counts then, not the picture remembered here, whose next save would undo those edits.
        /// </summary>
        private void EditCapture(CaptureDocument doc)
        {
            var editor = ShowEditor();
            if (doc.FilePath is string path && File.Exists(path)) editor.OpenFile(path);
            else editor.OpenDocument(doc);
        }

        private void PinCapture(CaptureDocument doc, PixelRect? source) =>
            new PinWindow(doc.Image, () => EditCapture(doc), source).Show();

        // ---- text (OCR) ------------------------------------------------------------

        /// <summary>Copies the text of an area of the screen. Nothing goes to the library.</summary>
        private async void StartOcrCapture(bool settle = true)
        {
            if (!Platform.OcrAvailable)
            {
                // Before the user bothers to select anything. The platform knows what is missing and says it.
                CopyTextFrom(ImageUtil.FromBgra(new byte[32 * 32 * 4], 32, 32));
                return;
            }
            var session = await BeginCapture(0);
            if (session == null) return;
            Bitmap? picked = null;
            try
            {
                if (settle) await Task.Delay(180);
                using var shot = ScreenCapturer.CaptureVirtualScreen(out var bounds);
                var overlay = new CaptureOverlay(shot, bounds, ScreenCapturer.GetSnapRegions(bounds),
                    prompt: "Selecione o texto que quer copiar — Esc cancela");
                session.Overlay = overlay;
                await overlay.ShowAsync();
                session.Overlay = null;
                if (overlay.Result is PixelRect r && r.Width > 1 && r.Height > 1)
                    picked = ImageUtil.Crop(shot, ImageUtil.Clamp(r, shot));
            }
            catch (Exception ex)
            {
                ShowError("Falha na captura", ex);
            }
            finally
            {
                EndCapture(session);
            }
            if (picked != null) CopyTextFrom(picked);
        }

        /// <summary>Recognises the text of an image and copies it; the notice shows the first line and opens the rest.</summary>
        private async void CopyTextFrom(Bitmap image)
        {
            string text;
            try
            {
                if (Platform.OcrAvailable) Notify("Reconhecendo o texto…");
                text = await Task.Run(() => Platform.RecognizeTextAsync(image));
            }
            catch (Exception ex)
            {
                Log.Error("Copiar texto da tela (OCR)", ex);
                Toast.Hide();
                await MessageBox.ShowAsync(null, "Não foi possível reconhecer o texto.\n\n" + ex.Message, "ShotMark", MessageBoxButtons.Ok, MessageBoxIcon.Warning);
                return;
            }

            text = text.Trim();
            if (text.Length == 0)
            {
                Notify("Nenhum texto encontrado nesta área.", warning: true);
                return;
            }
            // Avalonia only reaches the clipboard through a window; one that is never shown will do.
            Window? owner = _editor;
            var temporary = owner == null ? new Window() : null;
            bool copied = await TextClipboard.SetAsync(owner ?? temporary, text);
            temporary?.Close();

            string first = text.Split('\n')[0].Trim();
            if (first.Length > 80) first = first.Substring(0, 80).TrimEnd() + "…";
            string more = first.Length < text.Length ? "\nClique aqui para ver o texto completo." : "";
            void ShowText() => _ = TextInputDialog.ShowAsync(null, "Texto reconhecido", text, readOnly: true);
            if (copied) Notify($"Texto copiado: {first}{more}", onClick: ShowText, optional: true);
            else Notify($"O texto foi reconhecido, mas não foi possível copiá-lo: {first}\nClique aqui para abri-lo.", warning: true, onClick: ShowText);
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

        /// <summary>Saves a capture that is already in the library where the user wants it.</summary>
        private async void SaveCaptureAs(CaptureDocument doc)
        {
            try
            {
                string? path = await WithDialogHost(host => SaveDialog.PickImagePathAsync(host, Settings.BuildFileName(DateTime.Now)));
                if (path == null)
                {
                    Notify("Nenhum arquivo foi salvo, mas a captura continua na biblioteca. Clique aqui para abri-la.",
                        onClick: () => EditCapture(doc), optional: true);
                    return;
                }
                var image = doc.Image;
                await Task.Run(() => SaveDialog.WriteImage(image, path));
                Notify($"Imagem salva em {path}\nClique aqui para mostrá-la na pasta.", onClick: () => Shell.RevealInFileManager(path), optional: true);
            }
            catch (Exception ex)
            {
                ShowError("Falha ao salvar", ex);
            }
        }

        // ---- area picking for recording / scrolling ------------------------------------

        private async void PickAreaThen(string prompt, Action<PixelRect> then, bool fromEditor = false)
        {
            var session = await BeginCapture(0, hideEditor: fromEditor);
            if (session == null) return;
            PixelRect? picked = null;
            try
            {
                if (!session.Settled) await Task.Delay(180);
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
                    session.Continues = true;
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

        private void StartScrollFlow(bool fromEditor)
        {
            if (Refused(Platform.ScrollCaptureProblem)) return;
            PickAreaThen("Selecione a área que rola (por exemplo, o conteúdo da página) — Esc cancela", RunScrollCapture, fromEditor);
        }

        /// <summary>Tells the user why something does not work on this system; false when it does.</summary>
        private static bool Refused(string? problem)
        {
            if (problem == null) return false;
            _ = MessageBox.ShowAsync(MessageBox.ActiveWindow, problem, "ShotMark", MessageBoxButtons.Ok, MessageBoxIcon.Information);
            return true;
        }

        private async void RunScrollCapture(PixelRect area)
        {
            string? problem = Platform.ScrollCaptureProblem;
            if (problem != null) RestoreEditor(); // hidden for the selection; before the message, which it could cover
            if (Refused(problem)) return;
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

        private void StartRecordingFlow(bool gif, bool fromEditor = false)
        {
            if (_recorder != null)
            {
                StopRecording();
                return;
            }
            if (Refused(Platform.RecordingProblem)) return;
            PickAreaThen(gif ? "Selecione a área para gravar o GIF — Esc cancela" : "Selecione a área para gravar o vídeo — Esc cancela",
                area => StartRecording(area, gif), fromEditor);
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
            if (_winShiftSActive) return "Win+Shift+S";
            string key = Settings.RegionHotkey.ToString();
            return Settings.RegionHotkey.IsEmpty || _hotkeys == null || _takenHotkeys.Exists(t => t.Hotkey.ToString() == key) ? null : key;
        }

        private async void StartRecording(PixelRect area, bool gif, bool minimizeEditor = true)
        {
            if (_recorder != null || _recordingStarting)
            {
                Notify("Já existe uma gravação em andamento. Pare-a antes de começar outra.", warning: true);
                return;
            }
            string? problem = Platform.RecordingProblem;
            if (problem != null) RestoreEditor(); // hidden for the selection; before the message, which it could cover
            if (Refused(problem)) return;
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
                var preparing = _preparing = ScreenRecorder.PrepareAsync(area, Math.Min(Settings.RecordFps, Platform.MaxRecordingFps), Settings.RecordCursor, gif, path);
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
                bool go = await CountDown(3, "Gravando em");
                if (!showBar && Toast.Hide() && go) await Task.Delay(250);
                if (!go) return;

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
                RestoreEditor(); // cancelled or failed: nobody else would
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
            RestoreEditor();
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
                string name = Path.GetFileName(rec.OutputPath);
                Action watch = () => Shell.OpenPath(rec.OutputPath);
                if (rec.CaptureError != null)
                    Notify($"A gravação parou antes do fim: {rec.CaptureError.Message}\nO que foi gravado até ali está em {name}. Clique aqui para assistir.", warning: true, onClick: watch);
                else
                    Notify($"Gravação salva: {name}" + (rec.ReducedTo is { } size ? $" (reduzida para {size.Width} × {size.Height}, o limite do vídeo)" : "") +
                           ". Clique aqui para assistir.", onClick: watch, optional: true);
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
                _editor.CaptureRequested += (_, _) => StartRegionCapture(fromEditor: true);
                _editor.FullScreenCaptureRequested += (_, _) => StartFullScreenCapture();
                _editor.DelayedCaptureRequested += (_, seconds) => StartRegionCapture(seconds, fromEditor: true);
                _editor.RepeatCaptureRequested += (_, _) => RepeatLastRegion(fromEditor: true);
                _editor.SettingsRequested += (_, _) => ShowSettings();
                _editor.ScrollCaptureRequested += (_, _) => StartScrollFlow(fromEditor: true);
                _editor.RecordRequested += (_, gif) => StartRecordingFlow(gif, fromEditor: true);
                _editor.WhatsNewRequested += (_, _) => ShowWhatsNew();
                _editor.SetNewsBadge(_hasUnseenNews);
                _editor.Closed += (_, _) => _editor = null;
            }

            if (!_editor.IsVisible)
            {
                if (_editorHidden) ShowHiddenEditor(_editor);
                else _editor.Show();
            }
            _editorHidden = false;
            if (_editor.WindowState == WindowState.Minimized) _editor.WindowState = WindowState.Normal;
            // A dialog of the editor (settings…) keeps it disabled: only the dialog can take the keyboard.
            Window front = _editor;
            while (front.OwnedWindows.LastOrDefault(w => w.IsVisible) is { } dialog) front = dialog;
            front.Activate();
            // Bring to front even when the capture was started from another app.
            try { Platform.ForceForeground(front); }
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

        /// <summary>
        /// The session is ending and nobody can answer a question: closing the windows this way makes the editor
        /// leave a copy of what it cannot save instead of asking.
        /// </summary>
        private void ExitForSystem()
        {
            _exiting = true;
            _countdown?.Cancel();
            FinishRecordingBeforeExit();
            _desktop?.Shutdown();
        }

        private async void ExitApp()
        {
            if (_exiting) return;
            _exiting = true;
            _countdown?.Cancel();
            try
            {
                if (_editor != null && !await _editor.TryCloseAsync())
                {
                    _exiting = false; // edits could not be saved and the user went back to them
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Fechar o editor ao sair", ex);
            }
            FinishRecordingBeforeExit();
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
            if (ex is OperationCanceledException)
            {
                Log.Info($"{title}: {ex.Message}"); // the user said no in a dialog of the system
                return;
            }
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
            if (Settings.AnnouncedVersion == currentText) return;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!_hasUnseenNews) return; // opened meanwhile
                Settings.AnnouncedVersion = currentText;
                Settings.Save();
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
            // From Configurações › Sobre it belongs to that window, which could otherwise cover it.
            if (_settingsWindow is { IsVisible: true }) _whatsNewWindow.Show(_settingsWindow);
            else _whatsNewWindow.Show();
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
            var window = new UpdateWindow(info, CanInstallUpdate, ExitApp,
                text => Notify(text, warning: true, onClick: () => Shell.OpenUrl(info.PageUrl))) { Icon = AppIcon.Window };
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
            // The installer may end this process before the editor closes.
            return _editor == null || await _editor.SaveAllAsync();
        }
    }
}
