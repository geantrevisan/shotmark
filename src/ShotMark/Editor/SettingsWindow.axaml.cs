using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using ShotMark.Core;
using ShotMark.Platform;
using ShotMark.Services;
using ShotMark.UI;

namespace ShotMark.Editor
{
    public partial class SettingsWindow : Window
    {
        private static readonly string[] SwatchColors =
        {
            "#FFE53935", "#FFFB8C00", "#FFFFEB3B", "#FF43A047",
            "#FF1E88E5", "#FF8E24AA", "#FF000000", "#FFFFFFFF",
        };

        private readonly List<Border> _colorSwatches = new List<Border>();
        private readonly AppSettings _opened; // what the controls showed when the window opened
        private readonly bool _startupBlocked;
        private string _defaultColor;
        private bool _ready;

        public SettingsWindow()
        {
            InitializeComponent();
            Icon = AppIcon.Window;
            FontFamily = Fonts.Resolve("Segoe UI Variable Text, Segoe UI");
            _defaultColor = AppSettings.Current.DefaultColor;
            _startupBlocked = PlatformServices.Current.StartupBlocked;
            Opened += (_, _) => PlatformServices.Current.ApplyTraits(this, WindowTraits.DarkTitleBar);
            // Designed for 860×620; shrink (never grow) on small screens or high display scaling.
            WindowFit.SizeToMonitor(this, 0.92, 0.9, 860, 620);
            AdaptToSystem();
            ExplainSystemShortcuts();
            BuildColorPicker();
            foreach (var (box, _) in HotkeyBoxes) box.HotkeyChanged += (_, _) => UpdateHotkeyWarning();
            _ready = true;
            Load(AppSettings.Current);
            if (_startupBlocked && StartWithWindows.IsChecked == true)
            {
                // Shown as it is, but not saved like that: only a click on the switch changes the setting.
                StartWithWindows.IsChecked = false;
                StartDesc.Text = "Desativado no Gerenciador de Tarefas do Windows (Aplicativos de inicialização). Ligue aqui para reativar.";
            }
            _opened = Store();
            VersionText.Text = "Versão " + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0");
        }

        /// <summary>The saved settings when the user pressed Salvar, otherwise null.</summary>
        public AppSettings? Result { get; private set; }

        /// <summary>
        /// Shows the window (modal over <paramref name="owner"/> when there is one) and completes when it
        /// closes: the edited settings when the user pressed Salvar, otherwise null.
        /// </summary>
        public async Task<AppSettings?> ShowAsync(Window? owner)
        {
            if (owner != null && owner.IsVisible)
            {
                await ShowDialog(owner);
                return Result;
            }

            var done = new TaskCompletionSource<AppSettings?>();
            Closed += (_, _) => done.TrySetResult(Result);
            ShowInTaskbar = true; // nothing else represents the app while it is open
            Show();
            Activate();
            return await done.Task;
        }

        /// <summary>The texts that are only true on Windows, reworded for the system in use.</summary>
        private void AdaptToSystem()
        {
            if (PlatformServices.Current.PrintScreenNote is { } note)
            {
                PrintScreenNote.Text = note;
                PrintScreenNote.IsVisible = true;
            }
            WinShiftSCard.IsVisible = PlatformServices.Current.CanTakeWinShiftS;
            if (WinShiftSCard.IsVisible) HotkeysDesc.Text += " Print Screen e Win+Shift+S ficam na página Captura.";
            if (OperatingSystem.IsWindows()) return;

            StartTitle.Text = "Iniciar com o sistema";
            StartDesc.Text = "O ShotMark abre na bandeja quando você entra no sistema, pronto para o Print Screen.";
            if (OperatingSystem.IsMacOS())
            {
                PrintScreenDesc.Text += " No Mac, a tecla Print Screen corresponde a F13.";
            }
            if (!PlatformServices.Current.OcrAvailable)
            {
                IndexTextDesc.Text += " Requer o tesseract instalado no sistema.";
                FpsDesc.Text += " A gravação em vídeo (MP4) requer o ffmpeg instalado no sistema.";
            }
        }

        /// <summary>
        /// Where the system does not let programs have global hotkeys (Wayland), the fields would do nothing: the page
        /// shows the commands to put in a shortcut of the system instead.
        /// </summary>
        private void ExplainSystemShortcuts()
        {
            if (PlatformServices.Current.SupportsGlobalHotkeys) return;
            PrintScreenDesc.Text = "Não disponível nesta sessão (Wayland): crie um atalho nas configurações do sistema. Veja a página Atalhos.";
            UsePrintScreen.IsEnabled = false;
            for (int i = 1; i < PageHotkeys.Children.Count; i++) PageHotkeys.Children[i].IsVisible = false; // all but the title
            PageHotkeys.Children.Insert(1, SystemShortcutCard.Create(this));
        }

        /// <summary>Opens a page by the Tag of its button.</summary>
        public void ShowPage(string tag)
        {
            var nav = this.GetLogicalDescendants().OfType<RadioButton>().FirstOrDefault(r => r.Tag as string == tag);
            if (nav != null) nav.IsChecked = true;
        }

        // ---- load / store ----------------------------------------------------------

        private void Load(AppSettings s)
        {
            StartWithWindows.IsChecked = s.StartWithWindows;
            StartInTray.IsChecked = s.StartInTray;
            AfterMenu.IsChecked = s.ShowActionBar;
            AfterEditor.IsChecked = !s.ShowActionBar && s.OpenEditorAfterCapture;
            AfterCopy.IsChecked = !s.ShowActionBar && !s.OpenEditorAfterCapture;
            CopyAfterCapture.IsChecked = s.CopyAfterCapture;
            CopyEditsToClipboard.IsChecked = s.CopyEditsToClipboard;
            ShowNotifications.IsChecked = s.ShowNotifications;

            UsePrintScreen.IsChecked = s.UsePrintScreenKey;
            UseWinShiftS.IsChecked = s.UseWinShiftS;
            Delay3.IsChecked = s.DefaultDelaySeconds <= 3; // 0 = never chosen: the delayed capture waits 3 s
            Delay5.IsChecked = s.DefaultDelaySeconds is > 3 and <= 5;
            Delay10.IsChecked = s.DefaultDelaySeconds > 5;
            IncludeCursor.IsChecked = s.IncludeCursor;
            ShowMagnifier.IsChecked = s.ShowMagnifier;
            SmartDetection.IsChecked = s.SmartDetection;
            IndexText.IsChecked = s.IndexText;
            RecordCursor.IsChecked = s.RecordCursor;
            AutoCheckUpdates.IsChecked = s.AutoCheckUpdates;
            (s.RecordFps <= 10 ? Fps10 : s.RecordFps <= 15 ? Fps15 : s.RecordFps <= 20 ? Fps20 : Fps30).IsChecked = true;

            HkRegion.Hotkey = s.RegionHotkey;
            HkWindow.Hotkey = s.WindowHotkey;
            HkFull.Hotkey = s.FullScreenHotkey;
            HkRepeat.Hotkey = s.RepeatHotkey;
            HkDelayed.Hotkey = s.DelayedHotkey;
            HkOcr.Hotkey = s.OcrHotkey ?? new HotkeySetting();

            LibraryFolder.Text = s.LibraryFolder;
            FileNamePattern.Text = s.FileNamePattern;
            AutoExport.IsChecked = s.AutoExport;
            AutoExportFolder.Text = s.AutoExportFolder;
            FmtPng.IsChecked = s.ExportFormat == "png";
            FmtJpg.IsChecked = s.ExportFormat == "jpg";
            FmtBmp.IsChecked = s.ExportFormat == "bmp";
            JpegQuality.Value = s.JpegQuality;

            _defaultColor = s.DefaultColor;
            HighlightColor();
            DefaultThickness.Value = s.DefaultThickness;
            DefaultFontSize.Value = s.DefaultFontSize;

            UpdateSliderTexts();
            UpdateFileNamePreview();
            UpdateDependentControls();
            UpdateHotkeyWarning();
        }

        /// <summary>The settings as the controls show them.</summary>
        private AppSettings Store()
        {
            var s = AppSettings.Current.Clone();
            s.StartWithWindows = StartWithWindows.IsChecked == true;
            s.StartInTray = StartInTray.IsChecked == true;
            s.ShowActionBar = AfterMenu.IsChecked == true;
            s.OpenEditorAfterCapture = AfterCopy.IsChecked != true;
            s.CopyAfterCapture = CopyAfterCapture.IsChecked == true;
            s.CopyEditsToClipboard = CopyEditsToClipboard.IsChecked == true;
            s.ShowNotifications = ShowNotifications.IsChecked == true;

            s.UsePrintScreenKey = UsePrintScreen.IsChecked == true;
            s.UseWinShiftS = UseWinShiftS.IsChecked == true;
            s.DefaultDelaySeconds = Delay10.IsChecked == true ? 10 : Delay5.IsChecked == true ? 5 : 3;
            s.IncludeCursor = IncludeCursor.IsChecked == true;
            s.ShowMagnifier = ShowMagnifier.IsChecked == true;
            s.SmartDetection = SmartDetection.IsChecked == true;
            s.IndexText = IndexText.IsChecked == true;
            s.RecordCursor = RecordCursor.IsChecked == true;
            s.AutoCheckUpdates = AutoCheckUpdates.IsChecked == true;
            s.RecordFps = Fps10.IsChecked == true ? 10 : Fps15.IsChecked == true ? 15 : Fps30.IsChecked == true ? 30 : 20;

            s.RegionHotkey = HkRegion.Hotkey;
            s.WindowHotkey = HkWindow.Hotkey;
            s.FullScreenHotkey = HkFull.Hotkey;
            s.RepeatHotkey = HkRepeat.Hotkey;
            s.DelayedHotkey = HkDelayed.Hotkey;
            s.OcrHotkey = HkOcr.Hotkey;

            s.LibraryFolder = string.IsNullOrWhiteSpace(LibraryFolder.Text) ? AppSettings.DefaultLibraryFolder : LibraryFolder.Text.Trim();
            s.FileNamePattern = string.IsNullOrWhiteSpace(FileNamePattern.Text) ? "Captura {data} {hora}" : FileNamePattern.Text.Trim();
            s.AutoExport = AutoExport.IsChecked == true;
            s.AutoExportFolder = (AutoExportFolder.Text ?? "").Trim();
            s.ExportFormat = FmtJpg.IsChecked == true ? "jpg" : FmtBmp.IsChecked == true ? "bmp" : "png";
            s.JpegQuality = (int)JpegQuality.Value;

            s.DefaultColor = _defaultColor;
            s.DefaultThickness = DefaultThickness.Value;
            s.DefaultFontSize = DefaultFontSize.Value;
            return s;
        }

        private IEnumerable<(HotkeyBox Box, string Name)> HotkeyBoxes => new[]
        {
            (HkRegion, "Capturar região / elemento"), (HkWindow, "Capturar janela ativa"), (HkFull, "Capturar tela inteira"),
            (HkRepeat, "Repetir última região"), (HkDelayed, "Captura com atraso"), (HkOcr, "Copiar texto da tela"),
        };

        /// <summary>The same combination for two actions: the second could never be registered. Null when there is none.</summary>
        private string? HotkeyConflict()
        {
            var used = new Dictionary<(uint, uint), string>();
            if (UsePrintScreen.IsChecked == true)
            {
                foreach (uint mods in new[] { 0u, HotkeySetting.ModAlt, HotkeySetting.ModShift })
                    used[(mods, KeyMap.ToVirtualKey(Key.Snapshot))] = "Usar a tecla Print Screen";
            }
            if (UseWinShiftS.IsChecked == true && PlatformServices.Current.CanTakeWinShiftS)
                used[(HotkeySetting.ModWin | HotkeySetting.ModShift, KeyMap.ToVirtualKey(Key.S))] = "Usar Win+Shift+S";
            foreach (var (box, name) in HotkeyBoxes)
            {
                var h = box.Hotkey;
                if (h.IsEmpty) continue;
                if (used.TryGetValue((h.Modifiers, h.Key), out var other))
                    return $"O atalho {h} está repetido: \"{other}\" e \"{name}\".";
                used[(h.Modifiers, h.Key)] = name;
            }
            return null;
        }

        private void UpdateHotkeyWarning()
        {
            if (!_ready) return;
            HotkeyWarning.Text = HotkeyConflict();
            HotkeyWarning.IsVisible = HotkeyWarning.Text != null;
        }

        private void CaptureKey_Changed(object? sender, RoutedEventArgs e) => UpdateHotkeyWarning();

        private string? Validate(AppSettings s)
        {
            if (HotkeyConflict() is { } conflict) return conflict;

            foreach (var folder in new[] { s.LibraryFolder, s.AutoExport ? s.AutoExportFolder : null })
            {
                if (folder == null) continue;
                try
                {
                    Directory.CreateDirectory(folder);
                }
                catch (Exception ex)
                {
                    return $"Não foi possível usar a pasta \"{folder}\": {ex.Message}";
                }
            }
            return null;
        }

        // ---- navigation --------------------------------------------------------------

        private void Nav_Checked(object? sender, RoutedEventArgs e)
        {
            if (!_ready || sender is not RadioButton { IsChecked: true } nav) return;
            string tag = nav.Tag as string ?? "General";
            PageGeneral.IsVisible = tag == "General";
            PageCapture.IsVisible = tag == "Capture";
            PageHotkeys.IsVisible = tag == "Hotkeys";
            PageOutput.IsVisible = tag == "Output";
            PageEditor.IsVisible = tag == "Editor";
            PageAbout.IsVisible = tag == "About";
            PageScroller.Offset = default;
        }

        // ---- controls ----------------------------------------------------------------

        private void UpdateDependentControls()
        {
            if (!_ready) return;
            AutoExportPanel.IsEnabled = AutoExport.IsChecked == true;
            AutoExportPanel.Opacity = AutoExport.IsChecked == true ? 1 : 0.45;
            JpegCard.IsVisible = FmtJpg.IsChecked == true;
        }

        private void AutoExport_Changed(object? sender, RoutedEventArgs e) => UpdateDependentControls();
        private void Format_Changed(object? sender, RoutedEventArgs e) => UpdateDependentControls();

        private void UpdateSliderTexts()
        {
            if (!_ready) return;
            JpegQualityText.Text = $"{(int)JpegQuality.Value}%";
            DefaultThicknessText.Text = ((int)DefaultThickness.Value).ToString();
            DefaultFontSizeText.Text = ((int)DefaultFontSize.Value).ToString();
        }

        private void JpegQuality_Changed(object? sender, RangeBaseValueChangedEventArgs e) => UpdateSliderTexts();
        private void DefaultThickness_Changed(object? sender, RangeBaseValueChangedEventArgs e) => UpdateSliderTexts();
        private void DefaultFontSize_Changed(object? sender, RangeBaseValueChangedEventArgs e) => UpdateSliderTexts();

        private void UpdateFileNamePreview()
        {
            if (!_ready) return;
            var tmp = new AppSettings { FileNamePattern = FileNamePattern.Text ?? "" };
            FileNamePreview.Text = "Exemplo: " + tmp.BuildFileName(DateTime.Now) + ".png";
        }

        private void FileNamePattern_TextChanged(object? sender, TextChangedEventArgs e) => UpdateFileNamePreview();

        private void BuildColorPicker()
        {
            foreach (var hex in SwatchColors)
            {
                var swatch = new Border
                {
                    Width = 26,
                    Height = 26,
                    Margin = new Thickness(2, 0, 2, 0),
                    CornerRadius = new CornerRadius(13),
                    BorderThickness = new Thickness(2),
                    BorderBrush = Brushes.Transparent,
                    Background = Brushes.Transparent, // the whole circle takes the click
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Tag = hex,
                    Child = new Border
                    {
                        Width = 18,
                        Height = 18,
                        CornerRadius = new CornerRadius(9),
                        Background = new SolidColorBrush(ColorUtil.Parse(hex)),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
                        BorderThickness = new Thickness(1),
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    },
                };
                swatch.PointerReleased += (_, e) =>
                {
                    if (e.InitialPressMouseButton != MouseButton.Left) return;
                    _defaultColor = hex;
                    HighlightColor();
                };
                _colorSwatches.Add(swatch);
                DefaultColorPanel.Children.Add(swatch);
            }
        }

        private void HighlightColor()
        {
            foreach (var s in _colorSwatches)
            {
                bool on = string.Equals((string?)s.Tag, _defaultColor, StringComparison.OrdinalIgnoreCase);
                s.BorderBrush = on ? Res.Brush("Accent") : Brushes.Transparent;
            }
        }

        private async Task<string?> PickFolder(string? current)
        {
            try
            {
                string start = !string.IsNullOrWhiteSpace(current) && Directory.Exists(current)
                    ? current
                    : Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                IStorageFolder? startFolder = null;
                if (!string.IsNullOrEmpty(start) && Directory.Exists(start))
                    startFolder = await StorageProvider.TryGetFolderFromPathAsync(start);

                var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "Escolha a pasta",
                    AllowMultiple = false,
                    SuggestedStartLocation = startFolder,
                });
                return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
            }
            catch (Exception ex)
            {
                Log.Error("Escolher pasta", ex);
                return null;
            }
        }

        private async void BrowseLibrary_Click(object? sender, RoutedEventArgs e)
        {
            var f = await PickFolder(LibraryFolder.Text);
            if (f != null) LibraryFolder.Text = f;
        }

        private async void BrowseExport_Click(object? sender, RoutedEventArgs e)
        {
            var f = await PickFolder(AutoExportFolder.Text);
            if (f != null) AutoExportFolder.Text = f;
        }

        private void LinkedIn_Click(object? sender, RoutedEventArgs e) => Shell.OpenUrl("https://br.linkedin.com/in/geanfioramonte");

        private void GitHub_Click(object? sender, RoutedEventArgs e) => Shell.OpenUrl("https://github.com/geantrevisan");

        private void WhatsNew_Click(object? sender, RoutedEventArgs e) =>
            (Application.Current as App)?.ShowWhatsNew();

        private void CheckUpdates_Click(object? sender, RoutedEventArgs e) =>
            (Application.Current as App)?.CheckForUpdatesInteractive();

        private void OpenLibrary_Click(object? sender, RoutedEventArgs e) => OpenFolder(Library.Folder);

        private void OpenSettingsFolder_Click(object? sender, RoutedEventArgs e) =>
            OpenFolder(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ShotMark"));

        private static void OpenFolder(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                Shell.OpenPath(dir);
            }
            catch (Exception ex)
            {
                Log.Error($"Abrir {dir}", ex);
            }
        }

        // ---- footer -------------------------------------------------------------------

        private void Defaults_Click(object? sender, RoutedEventArgs e)
        {
            // The folders stay: with another library folder the user's captures would seem to have disappeared.
            // What the app remembers by itself (window position, version seen…) is not in this window and stays too.
            Load(new AppSettings
            {
                LibraryFolder = LibraryFolder.Text ?? "",
                AutoExportFolder = AutoExportFolder.Text ?? "",
            });
        }

        private void Cancel_Click(object? sender, RoutedEventArgs e)
        {
            Result = null;
            Close();
        }

        private async void Save_Click(object? sender, RoutedEventArgs e)
        {
            var s = Store();
            var error = Validate(s);
            if (error != null)
            {
                await UI.MessageBox.ShowAsync(this, error, "Configurações", MessageBoxButtons.Ok, MessageBoxIcon.Warning);
                return;
            }
            if (s.StartWithWindows && !_opened.StartWithWindows) PlatformServices.Current.UnblockStartup();
            // Only what was changed here: a capture or the tray menu may have saved other settings meanwhile.
            Result = AppSettings.Current.WithChanges(_opened, s);
            Close();
        }
    }
}
