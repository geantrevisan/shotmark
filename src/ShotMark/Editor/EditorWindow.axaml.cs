using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ShotMark.Core;
using ShotMark.Platform;
using ShotMark.Services;
using ShotMark.UI;

namespace ShotMark.Editor
{
    public partial class EditorWindow : Window
    {
        private static readonly string[] PaletteColors =
        {
            "#FFE53935", "#FFFB8C00", "#FFFFEB3B", "#FF43A047",
            "#FF1E88E5", "#FF8E24AA", "#FF000000", "#FFFFFFFF",
        };

        private static readonly Dictionary<EditorTool, string> ToolHints = new Dictionary<EditorTool, string>
        {
            [EditorTool.Select] = "Clique ou arraste um retângulo para selecionar (Shift soma). Duplo clique edita textos e passos. Ctrl+C / Ctrl+V copiam camadas.",
            [EditorTool.Arrow] = "Arraste para desenhar uma seta. Shift prende em 45°.",
            [EditorTool.Line] = "Arraste para desenhar uma linha. Shift prende em 45°.",
            [EditorTool.Rectangle] = "Arraste para desenhar um retângulo. Shift: quadrado.",
            [EditorTool.Ellipse] = "Arraste para desenhar uma elipse. Shift: círculo.",
            [EditorTool.Pen] = "Desenhe à mão livre.",
            [EditorTool.Highlighter] = "Passe sobre o texto para destacar.",
            [EditorTool.Text] = "Clique onde o texto deve começar.",
            [EditorTool.Callout] = "Clique para inserir um balão de texto.",
            [EditorTool.Step] = "Clique para inserir o próximo número.",
            [EditorTool.Redact] = "Arraste sobre dados sensíveis: a tarja cobre tudo com uma cor sólida e é a forma mais segura de ocultar.",
            [EditorTool.Pixelate] = "Arraste para cobrir a área com um mosaico (não usa os dados escondidos). A espessura controla os blocos.",
            [EditorTool.Crop] = "Arraste a área que deve permanecer, ajuste pelas alças e aperte Enter para aplicar ou Esc para cancelar.",
            [EditorTool.Blur] = "Só efeito visual: não protege dados, use Tarja (O) ou Pixelizar (B). A espessura controla a intensidade.",
            [EditorTool.Spotlight] = "Arraste a área de destaque: o resto da imagem fica escurecido.",
            [EditorTool.Stamp] = "Escolha o carimbo e clique na imagem. Arraste a alça para mudar o tamanho.",
            [EditorTool.Magnify] = "Arraste sobre um detalhe para ampliá-lo dentro de uma lupa.",
        };

        private readonly EditHistory _history = new EditHistory();
        private readonly DispatcherTimer _autosave;
        private readonly List<Border> _swatches = new List<Border>();
        private CaptureDocument? _doc;
        private bool _dirty;
        private double _zoom = 1.0;
        private int _lastWidth;
        private int _lastHeight;
        private bool _suppressPropertyEdit;
        private Annotation? _lastPropertyEditTarget;
        private DateTime _lastPropertyEditTime;
        private bool _syncingLayers;
        private TextBox? _inlineBox;
        private TextEditRequest? _inlineRequest;
        private bool _closingInline;
        private bool _inlineHold;
        private bool _undoStepTaken;
        private Point _dragStart;
        private bool _dragArmed;
        private bool _dragging;
        private bool _opened;
        private Bitmap? _backgroundThumbSource;

        private static readonly string[] FontChoices =
        {
            "Segoe UI", "Arial", "Calibri", "Verdana", "Tahoma", "Georgia", "Times New Roman",
            "Consolas", "Courier New", "Comic Sans MS", "Impact", "Segoe Print",
        };

        /// <summary>Common families of Linux and macOS, offered when the Windows ones above are not installed.</summary>
        private static readonly string[] OtherFontChoices =
        {
            "Inter", "Helvetica", "Helvetica Neue", "DejaVu Sans", "Liberation Sans", "Noto Sans", "Ubuntu", "Cantarell",
            "DejaVu Serif", "Liberation Serif", "Noto Serif", "Menlo", "Monaco", "DejaVu Sans Mono", "Liberation Mono", "Noto Sans Mono",
        };

        public EditorWindow()
        {
            InitializeComponent();
            Icon = AppIcon.Window;
            if (OperatingSystem.IsWindows()) FontFamily = Fonts.Resolve("Segoe UI Variable Text, Segoe UI");
            ItalicGlyph.FontFamily = Fonts.Resolve("Georgia, Times New Roman, DejaVu Serif, Liberation Serif");
            ToolTip.SetTip(OpenFolderButton, "Abrir a pasta Imagens" + Path.DirectorySeparatorChar + "ShotMark");

            BuildPalette();
            foreach (var rb in ToolPanel.Children.OfType<RadioButton>())
            {
                rb.IsCheckedChanged += Tool_Checked;
            }
            BuildToolLabels();
            SetRailExpanded(AppSettings.Current.ToolRailExpanded);

            Surface.TextEditRequested += Surface_TextEditRequested;
            BuildFontMenu();
            Surface.BeforeChange += (_, _) =>
            {
                if (!_undoStepTaken) _history.Push(TakeSnapshot());
                _lastPropertyEditTarget = null; // a slider move after this is a step of its own
            };
            Surface.ChangeCancelled += (_, _) =>
            {
                _history.CancelPush();
                UpdateUi();
            };
            Surface.StepEditRequested += (_, step) => EditStepNumber(step);
            Surface.ToolRequested += (_, tool) => SelectTool(tool);
            Surface.CropChanged += (_, _) => OnCropChanged();
            Surface.LockedLayersSkipped += (_, _) => SetStatus("Camada travada: clique no cadeado, no painel Camadas, para poder alterá-la.");
            Surface.Changed += (_, _) => OnDocumentChanged();
            Surface.SelectionChanged += (_, _) => OnSelectionChanged();
            Surface.Tool = EditorTool.Arrow;

            _autosave = new DispatcherTimer { Interval = AutosaveDelay };
            _autosave.Tick += (_, _) =>
            {
                _autosave.Stop();
                if (Surface.IsDragging)
                {
                    _autosave.Start(); // not in the middle of a stroke
                    return;
                }
                SaveCurrent(showStatus: false);
            };
            InitSaving();
            InitView();

            // Size to the user's screen (or reuse the last position) instead of a fixed 1360×860.
            WindowFit.SizeToMonitor(this, 0.85, 0.88, 2000, 1300,
                AppSettings.Current.EditorBounds, AppSettings.Current.EditorMaximized, maximizeOnSmallScreens: true);
            PositionChanged += (_, _) => RememberBounds();
            Resized += (_, _) => RememberBounds();
            AddHandler(KeyDownEvent, Window_PreviewKeyDown, RoutingStrategies.Tunnel);
            DragDrop.SetAllowDrop(this, true);
            AddHandler(DragDrop.DragOverEvent, Window_DragOver);
            AddHandler(DragDrop.DropEvent, Window_Drop);
            Scroller.AddHandler(PointerWheelChangedEvent, Scroller_PreviewMouseWheel, RoutingStrategies.Tunnel);
            DragOutButton.AddHandler(PointerPressedEvent, DragOut_MouseDown, RoutingStrategies.Tunnel);
            DragOutButton.AddHandler(PointerMovedEvent, DragOut_MouseMove, RoutingStrategies.Tunnel);
            DragOutButton.AddHandler(PointerReleasedEvent, (_, _) => _dragArmed = false, RoutingStrategies.Tunnel);
            Opened += (_, _) =>
            {
                _opened = true;
                PlatformServices.Current.ApplyTraits(this, WindowTraits.DarkTitleBar);
                int rescued = RescueCopies.Restore();
                if (rescued > 0) SetStatus(rescued == 1
                    ? "Uma captura que não pôde ser salva da última vez foi recuperada para a biblioteca."
                    : $"{rescued} capturas que não puderam ser salvas da última vez foram recuperadas para a biblioteca.");
                RefreshLibrary();
            };
            Closing += Window_Closing;

            UpdateUi();
            ToolHint.Text = ToolHints[EditorTool.Arrow];
            ApplySettings();
        }

        /// <summary>Raised when the user asks for a new region capture.</summary>
        public event EventHandler? CaptureRequested;

        /// <summary>Raised when the user asks for a full-screen capture.</summary>
        public event EventHandler? FullScreenCaptureRequested;

        public event EventHandler<int>? DelayedCaptureRequested;
        public event EventHandler? RepeatCaptureRequested;
        public event EventHandler? SettingsRequested;
        public event EventHandler? ScrollCaptureRequested;
        public event EventHandler<bool>? RecordRequested; // true = GIF, false = MP4
        public event EventHandler? WhatsNewRequested;

        /// <summary>Red dot on the "Novidades" button while the notes of a new version were not opened yet.</summary>
        public void SetNewsBadge(bool on) => NewsBadge.IsVisible = on;

        /// <summary>Applies the default colour / thickness / font from the settings.</summary>
        public void ApplySettings()
        {
            var s = AppSettings.Current;
            ShowHotkeyHints(s);
            Surface.CurrentColor = ColorUtil.Parse(s.DefaultColor);
            Surface.CurrentThickness = Math.Max(ThicknessSlider.Minimum, Math.Min(ThicknessSlider.Maximum, s.DefaultThickness));
            Surface.CurrentFontSize = Math.Max(FontSlider.Minimum, Math.Min(FontSlider.Maximum, s.DefaultFontSize));
            // With a layer selected the toolbar shows that layer; the new defaults appear when it is deselected.
            if (Surface.Selected == null) ShowDefaultsInToolbar();
        }

        /// <summary>The global hotkeys are the user's choice (most start empty): show the ones really in use.</summary>
        private void ShowHotkeyHints(AppSettings s)
        {
            bool system = !PlatformServices.Current.SupportsGlobalHotkeys;
            bool winShiftS = s.UseWinShiftS && PlatformServices.Current.CanTakeWinShiftS;
            bool none = system || (!s.UsePrintScreenKey && !winShiftS && s.RegionHotkey.IsEmpty);
            EmptyHintBefore.Text = none ? "Clique em " : "Aperte ";
            EmptyHintKey.Text = none ? "Nova captura" : s.UsePrintScreenKey ? "Print Screen" : winShiftS ? "Win+Shift+S" : s.RegionHotkey.ToString().Replace(" + ", "+");
            EmptyHintAfter.Text = system ? " ou use um atalho do sistema (veja Configurações › Atalhos)," : none ? "," : " em qualquer programa,";

            string key = !s.FullScreenHotkey.IsEmpty ? s.FullScreenHotkey.ToString().Replace(" + ", "+")
                : s.UsePrintScreenKey ? "Shift+Print Screen" : "";
            ToolTip.SetTip(CaptureFullButton, "Capturar todas as telas" + (key.Length > 0 ? $"  ({key})" : ""));
            var repeat = s.RepeatHotkey;
            RepeatRegionItem.InputGesture = repeat.IsEmpty ? null
                : new KeyGesture(KeyMap.FromVirtualKey(repeat.Key), KeyMap.FromModifiers(repeat.Modifiers));
        }

        public void RefreshLibraryPublic() => RefreshLibrary();

        // ---- documents -----------------------------------------------------------

        public void OpenDocument(CaptureDocument doc)
        {
            _openRequest++;
            if (ReferenceEquals(doc, _doc)) return; // opening it again would only forget the undo steps
            doc.Deleted = false;
            CloseInlineEditor(commit: true);
            FlushClipboard();
            SaveCurrent(showStatus: false);
            bool unsaved = _unsaved.Remove(doc);
            _doc = doc;
            _dirty = doc.FilePath == null || unsaved;   // new captures/imports get saved into the library
            _firstSavePending = doc.FilePath != null && DocumentStore.IsPending(doc.FilePath);
            _saving = _writing.GetValueOrDefault(doc) ?? Task.CompletedTask;
            _saveFailures = 0;
            _autosave.Interval = AutosaveDelay;
            ResetClipboardSync();
            _history.Clear();
            _lastWidth = doc.Image.PixelSize.Width;
            _lastHeight = doc.Image.PixelSize.Height;
            Surface.SetDocument(doc);
            EmptyHint.IsVisible = false;
            Dispatcher.UIThread.Post(ZoomToFit, DispatcherPriority.Loaded);
            if (_dirty) SaveCurrent(showStatus: false);
            RebuildLayers();
            _selectOpenInLibrary = true;
            RefreshLibrary();
            UpdateUi();
            SetStatus($"Aberto: {doc.DisplayName}");
        }

        /// <summary>Opens a project or image file (command line, "Open with").</summary>
        public void OpenFile(string path) => OpenPath(path);

        private int _openRequest;

        private async void OpenPath(string path)
        {
            int request = ++_openRequest;
            try
            {
                CaptureDocument doc;
                if (string.Equals(Path.GetExtension(path), DocumentStore.Extension, StringComparison.OrdinalIgnoreCase))
                {
                    if (SamePath(_doc?.FilePath, path)) return;
                    if (_unsaved.Find(d => SamePath(d.FilePath, path)) is { } kept)
                    {
                        OpenDocument(kept); // newer than the file, which could not be written
                        return;
                    }
                    doc = await Task.Run(() => DocumentStore.Load(path));
                    // Its last save was still running and failed meanwhile: the edits are only in memory.
                    doc = _unsaved.Find(d => SamePath(d.FilePath, path)) ?? doc;
                }
                else
                {
                    doc = new CaptureDocument(await Task.Run(() => ImageUtil.LoadFile(path)));
                }
                if (request != _openRequest) return; // something else was opened meanwhile
                OpenDocument(doc);
            }
            catch (Exception ex)
            {
                await MessageBox.ShowAsync(this, $"Não foi possível abrir o arquivo.\n\n{ex.Message}", "ShotMark", MessageBoxButtons.Ok, MessageBoxIcon.Warning);
            }
        }

        private void OnDocumentChanged()
        {
            if (_doc != null && (_doc.Image.PixelSize.Width != _lastWidth || _doc.Image.PixelSize.Height != _lastHeight))
            {
                // Image size changed (crop): fit the new image to the window.
                _lastWidth = _doc.Image.PixelSize.Width;
                _lastHeight = _doc.Image.PixelSize.Height;
                Dispatcher.UIThread.Post(ZoomToFit, DispatcherPriority.Loaded);
            }
            _dirty = true;
            _autosave.Stop();
            _autosave.Interval = AutosaveDelay;
            _autosave.Start();
            QueueClipboardSync();
            RebuildLayers();
            UpdateUi();
        }

        private EditorSnapshot TakeSnapshot()
        {
            if (_doc == null) throw new InvalidOperationException("Nenhum documento aberto.");
            return new EditorSnapshot(_doc.Image, _doc.Annotations);
        }

        private void Restore(EditorSnapshot s)
        {
            if (_doc == null) return;
            bool sizeChanged = s.Image.PixelSize != _doc.Image.PixelSize;
            _doc.Image = s.Image;
            _doc.Annotations = s.RestoreAnnotations();
            Surface.SetDocument(_doc);
            if (sizeChanged) Dispatcher.UIThread.Post(ZoomToFit, DispatcherPriority.Loaded);
            OnDocumentChanged();
        }

        private void Undo()
        {
            if (_doc == null) return;
            var s = _history.Undo(TakeSnapshot());
            if (s != null) Restore(s);
        }

        private void Redo()
        {
            if (_doc == null) return;
            var s = _history.Redo(TakeSnapshot());
            if (s != null) Restore(s);
        }

        private Bitmap? Flattened() => _doc == null ? null : ImageUtil.Flatten(_doc.Image, _doc.Annotations);

        /// <summary>
        /// The image for something the user asked for (copy, export, print…). A crop still being adjusted is applied
        /// first: what was left out on screen must not go along.
        /// </summary>
        private Bitmap? FinishedImage()
        {
            Surface.ApplyPendingCrop();
            return Flattened();
        }

        /// <summary>Ctrl+C: the annotated image; with layers selected, ShotMark itself pastes the layers.</summary>
        private async void CopySmart()
        {
            var json = Surface.CopySelection();
            if (json == null)
            {
                CopyToClipboard();
                return;
            }
            int count = Surface.SelectedItems.Count;
            using var img = Flattened();
            if (img == null) return;
            if (await CopyImageAsync(img, json))
            {
                SetStatus($"Copiado: a imagem para outros programas e {(count == 1 ? "1 camada" : $"{count} camadas")} para colar (Ctrl+V) no ShotMark.");
            }
            else
            {
                ImageClipboard.KeepLayers(json);
                SetStatus((count == 1 ? "1 camada copiada" : $"{count} camadas copiadas") + " só para o ShotMark: outro programa está usando a área de transferência.");
            }
        }

        /// <summary>Ctrl+V: layers copied from ShotMark, otherwise an image/file as a new capture.</summary>
        private async void PasteSmart()
        {
            if (_doc != null && ImageClipboard.Layers is string json)
            {
                if (Surface.Tool != EditorTool.Select) SelectTool(EditorTool.Select);
                if (Surface.PasteLayers(json)) SetStatus("Camadas coladas.");
                return;
            }
            await PasteFromClipboardAsync();
        }

        private async void CopyToClipboard()
        {
            using var img = FinishedImage();
            if (img == null)
            {
                SetStatus(NoDocumentText);
                return;
            }
            SetStatus(await CopyImageAsync(img, null)
                ? "Imagem copiada para a área de transferência."
                : "Não foi possível copiar: outro programa está usando a área de transferência.");
        }

        private async Task PasteFromClipboardAsync()
        {
            try
            {
                var img = PlatformServices.Current.GetClipboardImage();
                if (img != null)
                {
                    // Transparency is kept: sources without a real alpha channel are already read as opaque.
                    OpenDocument(new CaptureDocument(ImageUtil.Normalize(img)));
                    return;
                }
                var clipboard = Clipboard;
                var files = clipboard == null ? null : await clipboard.TryGetFilesAsync();
                string? file = files?.Select(f => f.TryGetLocalPath()).FirstOrDefault(p => !string.IsNullOrEmpty(p));
                if (file != null) OpenPath(file);
                else SetStatus("Não há imagem na área de transferência para colar.");
            }
            catch (Exception ex)
            {
                SetStatus("Não foi possível colar: " + ex.Message);
            }
        }

        // ---- UI state ------------------------------------------------------------

        private void UpdateUi()
        {
            bool has = _doc != null;
            UndoButton.IsEnabled = has && _history.CanUndo;
            RedoButton.IsEnabled = has && _history.CanRedo;
            bool sel = Surface.Selected != null;
            LayerUpButton.IsEnabled = sel;
            LayerDownButton.IsEnabled = sel;
            LayerDuplicateButton.IsEnabled = sel;
            LayerRenameButton.IsEnabled = Surface.SelectedItems.Count == 1;
            LayerDeleteButton.IsEnabled = sel;
            foreach (var b in new[] { SaveButton, ExportButton, CopyButton, ImageMenuButton, PinButton, PrintButton, DragOutButton, MoreButton, OcrButton })
                b.IsEnabled = has;
            SizeText.Text = has ? $"{_doc!.Image.PixelSize.Width} × {_doc.Image.PixelSize.Height} px" : "";
            Title = has ? $"{_doc!.DisplayName}{(_dirty ? " •" : "")} — ShotMark" : "ShotMark";
            EmptyHint.IsVisible = !has;
            CanvasShadow.IsVisible = has;
            UpdateFontPanel();
        }

        private const string NoDocumentText = "Abra ou capture uma imagem primeiro.";

        private void SetStatus(string text) => StatusText.Text = text;

        private void OnSelectionChanged()
        {
            if (Surface.Selected is Annotation sel) ShowInToolbar(sel);
            else ShowDefaultsInToolbar();
            SyncLayerSelection();
            UpdateUi();
        }

        private void UpdateFontPanel()
        {
            bool text = Surface.Tool == EditorTool.Text || Surface.Tool == EditorTool.Callout || Surface.Selected is TextAnnotation;
            FontPanel.IsVisible = text;
            bool fill = Surface.Tool == EditorTool.Rectangle || Surface.Tool == EditorTool.Ellipse
                        || Surface.Selected is RectangleAnnotation || Surface.Selected is EllipseAnnotation;
            FillPanel.IsVisible = fill;

            var t = Surface.Tool;
            var selected = Surface.Selected;
            bool lineLike = t is EditorTool.Arrow or EditorTool.Line or EditorTool.Rectangle or EditorTool.Ellipse
                            || selected is ArrowAnnotation || selected is LineAnnotation || selected is RectangleAnnotation || selected is EllipseAnnotation;
            StylePanel.IsVisible = lineLike;
            DoubleHeadToggle.IsVisible = t == EditorTool.Arrow || selected is ArrowAnnotation;
            StampPanel.IsVisible = t == EditorTool.Stamp || selected is StampAnnotation;
            RestartStepsButton.IsVisible = t == EditorTool.Step;
            CropPanel.IsVisible = t == EditorTool.Crop;
            // Layers that cover something are always opaque.
            bool opacity = selected != null ? !selected.AlwaysOpaque : !(t is EditorTool.Redact or EditorTool.Pixelate or EditorTool.Blur);
            OpacityLabel.IsVisible = OpacitySlider.IsVisible = OpacityText.IsVisible = opacity;
        }

        // ---- crop --------------------------------------------------------------------

        private void OnCropChanged()
        {
            var r = Surface.PendingCrop;
            CropApplyButton.IsEnabled = CropCancelButton.IsEnabled = r != null;
            SetStatus(r == null ? "" : $"Recorte: {r.Value.Width} × {r.Value.Height} px. Enter aplica · Esc cancela.");
        }

        private void CropApply_Click(object? sender, RoutedEventArgs e) => Surface.ApplyPendingCrop();

        private void CropCancel_Click(object? sender, RoutedEventArgs e) => Surface.CancelPendingCrop();

        // ---- text style, line style, stamps, steps ------------------------------------

        private void BuildFontMenu()
        {
            // The classic list, minus what this system does not have ("Segoe UI" stays: it is the documents'
            // default name and falls back to the interface font), plus common families of the other systems.
            var names = FontChoices.Where(n => n == Fonts.DefaultFamilyName || Fonts.IsInstalled(n)).ToList();
            if (!OperatingSystem.IsWindows())
            {
                foreach (var n in OtherFontChoices)
                {
                    if (names.Count >= 16) break;
                    if (Fonts.IsInstalled(n) && !names.Contains(n, StringComparer.OrdinalIgnoreCase)) names.Add(n);
                }
            }

            foreach (var name in names)
            {
                var item = new MenuItem { Header = name, FontFamily = Fonts.Resolve(name) };
                item.Click += (_, _) =>
                {
                    FontFamilyText.Text = name;
                    Surface.CurrentFontFamily = name;
                    EditSelected(a => { if (a is TextAnnotation ta) ta.FontFamilyName = name; });
                };
                FontMenu.Items.Add(item);
            }
        }

        private void FontFamily_Click(object? sender, RoutedEventArgs e)
        {
            HoldInlineEditor(); // the menu takes the focus; closing it gives it back
            OpenButtonMenu(sender);
        }

        private void Bold_Click(object? sender, RoutedEventArgs e)
        {
            bool on = BoldToggle.IsChecked == true;
            Surface.CurrentBold = on;
            EditSelected(a => { if (a is TextAnnotation ta) ta.Bold = on; });
        }

        private void Italic_Click(object? sender, RoutedEventArgs e)
        {
            bool on = ItalicToggle.IsChecked == true;
            Surface.CurrentItalic = on;
            EditSelected(a => { if (a is TextAnnotation ta) ta.Italic = on; });
        }

        private void Dashed_Changed(object? sender, RoutedEventArgs e)
        {
            if (Surface == null || _suppressPropertyEdit) return;
            bool on = DashedToggle.IsChecked == true;
            Surface.CurrentDashed = on;
            EditSelected(a =>
            {
                if (a is LineAnnotation || a is ArrowAnnotation || a is RectangleAnnotation || a is EllipseAnnotation) a.Dashed = on;
            });
        }

        private void DoubleHead_Changed(object? sender, RoutedEventArgs e)
        {
            if (Surface == null || _suppressPropertyEdit) return;
            bool on = DoubleHeadToggle.IsChecked == true;
            Surface.CurrentDoubleHead = on;
            EditSelected(a => { if (a is ArrowAnnotation ar) ar.DoubleHead = on; });
        }

        private void Stamp_Checked(object? sender, RoutedEventArgs e)
        {
            if (Surface == null || _suppressPropertyEdit || sender is not RadioButton rb || rb.IsChecked != true || rb.Tag is not string kind) return;
            Surface.CurrentStamp = kind;
            EditSelected(a => { if (a is StampAnnotation st) st.Kind = kind; });
        }

        private void RestartSteps_Click(object? sender, RoutedEventArgs e)
        {
            Surface.RestartNumbering();
            SetStatus("O próximo passo será o número 1.");
        }

        private async void EditStepNumber(StepAnnotation step)
        {
            var answer = await TextInputDialog.ShowAsync(this, "Número do passo", step.Number.ToString());
            if (answer == null || _doc == null || !_doc.Annotations.Contains(step)) return;
            if (!int.TryParse(answer.Trim(), out int number) || number < 0 || number > 9999)
            {
                SetStatus("Informe um número entre 0 e 9999.");
                return;
            }
            if (number != step.Number) Surface.ChangeLayer(step, _ => step.Number = number);
        }

        // ---- in-place text editor ------------------------------------------------------

        private void Surface_TextEditRequested(object? sender, TextEditRequest request)
        {
            CloseInlineEditor(commit: true);
            // An existing layer is styled on a copy while typing: Esc must leave it as it was.
            var ta = request.IsNew ? request.Annotation
                : (TextAnnotation)AnnotationSerializer.Clone(new List<Annotation> { request.Annotation })[0];
            var box = new TextBox
            {
                Text = ta.Text,
                AcceptsReturn = true,
                AcceptsTab = false,
                TextWrapping = TextWrapping.NoWrap,
                MinHeight = 0,
                BorderBrush = Res.Brush("Accent"),
                // The box's border sits outside the text: the first glyph stays exactly where the layer draws it.
                BorderThickness = new Thickness(1.5 / Math.Max(0.05, ViewScale)),
                Tag = ta,
            };
            StyleInlineBox(box, ta);
            box.AddHandler(KeyDownEvent, (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    CloseInlineEditor(commit: false);
                    e.Handled = true;
                }
                else if (e.Key == Key.Enter && (e.KeyModifiers == KeyModifiers.Control || e.KeyModifiers == KeyModifiers.Meta))
                {
                    CloseInlineEditor(commit: true);
                    e.Handled = true;
                }
            }, RoutingStrategies.Tunnel);
            box.LostFocus += (_, _) =>
            {
                if (!ReferenceEquals(_inlineBox, box) || _inlineHold) return;
                // The colour, size and style controls act on the text being typed, so it keeps the focus.
                if (ContextBar.IsKeyboardFocusWithin) FocusInlineBox();
                else CloseInlineEditor(commit: true);
            };

            _inlineBox = box;
            _inlineRequest = request;
            if (!request.IsNew) ShowInToolbar(ta);
            EditLayer.Children.Add(box);
            SetStatus("Digite o texto. Enter quebra a linha · Ctrl+Enter ou clique fora para concluir · Esc cancela.");
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(_inlineBox, box)) return;
                box.Focus();
                box.CaretIndex = (box.Text ?? "").Length;
                if (!request.IsNew) box.SelectAll();
            }, DispatcherPriority.Input);
        }

        /// <summary>Makes the in-place editor look like the layer being typed.</summary>
        private void StyleInlineBox(TextBox box, TextAnnotation ta)
        {
            var color = ta.StrokeColor;
            bool darkText = ta.Callout && ColorUtil.IsLight(color);
            box.FontFamily = ta.Typeface.FontFamily;
            box.FontWeight = ta.Bold ? FontWeight.SemiBold : FontWeight.Normal;
            box.FontStyle = ta.Italic ? FontStyle.Italic : FontStyle.Normal;
            box.FontSize = ta.FontSize;
            box.MinWidth = Math.Max(40, ta.FontSize * 2);
            box.Padding = new Thickness(ta.Callout ? ta.Padding : 0);
            box.Background = new SolidColorBrush(ta.Callout ? color : Color.FromArgb(0x55, 0, 0, 0));
            box.Foreground = ta.Callout ? (darkText ? Brushes.Black : Brushes.White) : new SolidColorBrush(color);
            box.CaretBrush = darkText ? Brushes.Black : Brushes.White;
            PlaceInlineBox(box);
        }

        private void FocusInlineBox() => Dispatcher.UIThread.Post(() =>
        {
            if (!_inlineHold) _inlineBox?.Focus();
        }, DispatcherPriority.Input);

        /// <summary>A menu or dialog of the toolbar is about to take the focus; the text stays open behind it.</summary>
        private void HoldInlineEditor() => _inlineHold = _inlineBox != null;

        private void ReleaseInlineEditor()
        {
            if (!_inlineHold) return;
            if (!IsActive)
            {
                // A dialog reports its end before this window has the focus back; the focus changes on the way must not end the edit.
                void Back(object? sender, EventArgs e)
                {
                    Activated -= Back;
                    ReleaseInlineEditor();
                }
                Activated += Back;
                return;
            }
            Dispatcher.UIThread.Post(() =>
            {
                _inlineBox?.Focus();
                _inlineHold = false;
            }, DispatcherPriority.Background);
        }

        /// <summary>Copies what the toolbar can change. Returns false when both already look the same.</summary>
        private static bool CopyTextStyle(TextAnnotation from, TextAnnotation to)
        {
            if (from.ColorHex == to.ColorHex && from.FontSize == to.FontSize && from.FontFamilyName == to.FontFamilyName && from.Bold == to.Bold
                && from.Italic == to.Italic && from.Opacity == to.Opacity && from.Thickness == to.Thickness) return false;
            to.ColorHex = from.ColorHex;
            to.FontSize = from.FontSize;
            to.FontFamilyName = from.FontFamilyName;
            to.Bold = from.Bold;
            to.Italic = from.Italic;
            to.Opacity = from.Opacity;
            to.Thickness = from.Thickness;
            return true;
        }

        /// <summary>Positions the in-place editor so its text overlaps the text of the layer.</summary>
        private void PlaceInlineBox(TextBox box)
        {
            if (box.Tag is not TextAnnotation ta) return;
            double border = box.BorderThickness.Left;
            Canvas.SetLeft(box, ta.X - border);
            Canvas.SetTop(box, ta.Y - border);
        }

        private void CloseInlineEditor(bool commit)
        {
            if (_inlineBox == null || _inlineRequest == null || _closingInline) return;
            _closingInline = true;
            try
            {
                var box = _inlineBox;
                var req = _inlineRequest;
                _inlineBox = null;
                _inlineRequest = null;
                _inlineHold = false;
                string? text = commit ? (box.Text ?? "").TrimEnd() : null;
                EditLayer.Children.Remove(box);
                if (commit && !req.IsNew && box.Tag is TextAnnotation styled)
                {
                    // New style and new text are one step to undo.
                    var before = TakeSnapshot();
                    if (CopyTextStyle(styled, req.Annotation))
                    {
                        _history.Push(before);
                        _undoStepTaken = true;
                    }
                }
                try { Surface.EndEditText(req.Annotation, text, req.IsNew); }
                finally
                {
                    if (_undoStepTaken) OnDocumentChanged();
                    _undoStepTaken = false;
                }
                if (Surface.Selected is Annotation sel) ShowInToolbar(sel);
                else ShowDefaultsInToolbar();
                Surface.Focus();
                SetStatus("");
            }
            finally
            {
                _closingInline = false;
            }
        }

        private void Fill_Changed(object? sender, RoutedEventArgs e)
        {
            if (Surface == null || _suppressPropertyEdit) return;
            bool on = FillToggle.IsChecked == true;
            Surface.CurrentFilled = on;
            EditSelected(a =>
            {
                if (a is RectangleAnnotation r) r.Filled = on;
                else if (a is EllipseAnnotation el) el.Filled = on;
            });
        }

        private void Opacity_Changed(object? sender, RangeBaseValueChangedEventArgs e)
        {
            if (OpacityText == null || Surface == null) return;
            OpacityText.Text = $"{(int)e.NewValue}%";
            if (_suppressPropertyEdit) return; // showing a layer, not choosing
            Surface.CurrentOpacity = e.NewValue / 100.0;
            EditSelected(a => { if (!a.AlwaysOpaque) a.Opacity = e.NewValue / 100.0; }, orLastCreated: true);
        }

        // ---- capture menu, image menu, pin, print, settings --------------------------

        private static void OpenButtonMenu(object? sender)
        {
            if (sender is Button b && b.ContextMenu != null)
            {
                b.ContextMenu.PlacementTarget = b;
                b.ContextMenu.Placement = PlacementMode.Bottom;
                b.ContextMenu.Open(b);
            }
        }

        private void CaptureMore_Click(object? sender, RoutedEventArgs e) => OpenButtonMenu(sender);
        private void ImageMenu_Click(object? sender, RoutedEventArgs e) => OpenButtonMenu(sender);
        private void Delay3_Click(object? sender, RoutedEventArgs e) => DelayedCaptureRequested?.Invoke(this, 3);
        private void Delay5_Click(object? sender, RoutedEventArgs e) => DelayedCaptureRequested?.Invoke(this, 5);
        private void Delay10_Click(object? sender, RoutedEventArgs e) => DelayedCaptureRequested?.Invoke(this, 10);
        private void RepeatRegion_Click(object? sender, RoutedEventArgs e) => RepeatCaptureRequested?.Invoke(this, EventArgs.Empty);
        private void Settings_Click(object? sender, RoutedEventArgs e) => SettingsRequested?.Invoke(this, EventArgs.Empty);
        private void WhatsNew_Click(object? sender, RoutedEventArgs e) => WhatsNewRequested?.Invoke(this, EventArgs.Empty);
        private void ScrollCapture_Click(object? sender, RoutedEventArgs e) => ScrollCaptureRequested?.Invoke(this, EventArgs.Empty);
        private void RecordMp4_Click(object? sender, RoutedEventArgs e) => RecordRequested?.Invoke(this, false);
        private void RecordGif_Click(object? sender, RoutedEventArgs e) => RecordRequested?.Invoke(this, true);
        private void MoreMenu_Click(object? sender, RoutedEventArgs e) => OpenButtonMenu(sender);
        private void CopyImage_Click(object? sender, RoutedEventArgs e) => CopyToClipboard();

        /// <summary>Writes the annotated image to a temp PNG and returns its path.</summary>
        private string? ExportTempPng(Bitmap? img)
        {
            if (img == null || _doc == null) return null;
            string dir = TempFolder.Root;
            string name = string.Concat(_doc.DisplayName.Split(Path.GetInvalidFileNameChars()));
            string path = Path.Combine(dir, (string.IsNullOrWhiteSpace(name) ? "Captura" : name) + ".png");
            ImageUtil.SaveImage(img, path);
            return path;
        }

        private void CopyAsFile_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                var path = ExportTempPng(FinishedImage());
                if (path == null) return;
                if (PutFileOnClipboard(path))
                {
                    SetStatus("Arquivo copiado: cole (Ctrl+V) no e-mail, chat ou numa pasta.");
                }
                else
                {
                    SetStatus("Não foi possível copiar o arquivo: a área de transferência não está disponível.");
                }
            }
            catch (Exception ex)
            {
                Log.Error("Copiar como arquivo", ex);
                SetStatus("Não foi possível copiar o arquivo: " + ex.Message);
            }
        }

        private static string DefaultDocumentFolder(Environment.SpecialFolder folder)
        {
            string path = Environment.GetFolderPath(folder);
            return string.IsNullOrEmpty(path) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : path;
        }

        private async Task<IStorageFolder?> StartFolderAsync(string path)
        {
            try
            {
                return string.IsNullOrEmpty(path) || !Directory.Exists(path) ? null : await StorageProvider.TryGetFolderFromPathAsync(path);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Shows the save dialog; the returned path always carries one of the offered extensions.</summary>
        private Task<string?> PickSavePathAsync(IReadOnlyList<FilePickerFileType> types, int selected, string fileName, string folder) =>
            SaveDialog.PickPathAsync(this, types, selected, fileName, folder);

        private static FilePickerFileType FileType(string name, params string[] extensions) =>
            new FilePickerFileType(name) { Patterns = extensions.Select(x => "*." + x).ToArray() };

        private async void ExportPdf_Click(object? sender, RoutedEventArgs e)
        {
            var img = FinishedImage();
            if (img == null || _doc == null) return;
            string? file = await PickSavePathAsync(new[] { FileType("PDF (*.pdf)", "pdf") }, 0, _doc.DisplayName,
                DefaultDocumentFolder(Environment.SpecialFolder.MyDocuments));
            if (file == null) return;
            try
            {
                PdfWriter.WriteImage(img, file);
                SetStatus($"PDF salvo em {file}");
            }
            catch (Exception ex)
            {
                Log.Error("Exportar PDF", ex);
                await MessageBox.ShowAsync(this, $"Falha ao gerar o PDF.\n\n{ex.Message}", "ShotMark", MessageBoxButtons.Ok, MessageBoxIcon.Warning);
            }
        }

        private void RevealCurrent_Click(object? sender, RoutedEventArgs e)
        {
            if (_doc?.FilePath != null && File.Exists(_doc.FilePath)) Shell.RevealInFileManager(_doc.FilePath);
        }

        private void DragOut_MouseDown(object? sender, PointerPressedEventArgs e)
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _dragStart = e.GetPosition(this);
            _dragArmed = true;
        }

        private async void DragOut_MouseMove(object? sender, PointerEventArgs e)
        {
            if (!_dragArmed || _dragging || _doc == null) return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            var p = e.GetPosition(this);
            if (Math.Abs(p.X - _dragStart.X) < 4 && Math.Abs(p.Y - _dragStart.Y) < 4) return;
            _dragArmed = false;
            _dragging = true;
            e.Handled = true;
            try
            {
                var path = ExportTempPng(FinishedImage());
                if (path == null) return;
                if (await FileDrag.RunAsync(e, this, path)) SetStatus("Imagem arrastada.");
            }
            catch (Exception ex)
            {
                Log.Error("Arrastar imagem", ex);
            }
            finally
            {
                _dragging = false;
            }
        }

        private void RotateRight_Click(object? sender, RoutedEventArgs e)
        {
            if (_doc == null) return;
            int h = _doc.Image.PixelSize.Height;
            Surface.TransformImage(img => ImageUtil.Rotate(img, 90), p => new Point(h - p.Y, p.X));
        }

        private void RotateLeft_Click(object? sender, RoutedEventArgs e)
        {
            if (_doc == null) return;
            int w = _doc.Image.PixelSize.Width;
            Surface.TransformImage(img => ImageUtil.Rotate(img, -90), p => new Point(p.Y, w - p.X));
        }

        private void FlipH_Click(object? sender, RoutedEventArgs e)
        {
            if (_doc == null) return;
            int w = _doc.Image.PixelSize.Width;
            Surface.TransformImage(img => ImageUtil.Flip(img, horizontal: true), p => new Point(w - p.X, p.Y));
        }

        private void FlipV_Click(object? sender, RoutedEventArgs e)
        {
            if (_doc == null) return;
            int h = _doc.Image.PixelSize.Height;
            Surface.TransformImage(img => ImageUtil.Flip(img, horizontal: false), p => new Point(p.X, h - p.Y));
        }

        private async void Resize_Click(object? sender, RoutedEventArgs e)
        {
            if (_doc == null) return;
            var doc = _doc;
            int w = doc.Image.PixelSize.Width, h = doc.Image.PixelSize.Height;
            var answer = await TextInputDialog.ShowLineAsync(this, $"Redimensionar ({w} × {h} px) — novo tamanho em %", "50",
                t => TryNumber(t, "%", 1, 800, out _) ? null : "Informe uma porcentagem entre 1 e 800.");
            if (answer == null || !ReferenceEquals(doc, _doc) || !TryNumber(answer, "%", 1, 800, out double pct)) return;
            double s = pct / 100.0;
            int nw = Math.Max(1, (int)Math.Round(w * s)), nh = Math.Max(1, (int)Math.Round(h * s));
            double sx = (double)nw / w, sy = (double)nh / h;
            Surface.TransformImage(img => ImageUtil.Resize(img, nw, nh), p => new Point(p.X * sx, p.Y * sy), s);
            SetStatus($"Imagem redimensionada para {nw} × {nh} px.");
        }

        private async void Border_Click(object? sender, RoutedEventArgs e)
        {
            if (_doc == null) return;
            var doc = _doc;
            var answer = await TextInputDialog.ShowLineAsync(this, "Espessura da borda em pixels", "12",
                text => TryNumber(text, "px", 1, 500, out _) ? null : "Informe um número de pixels entre 1 e 500.");
            if (answer == null || !ReferenceEquals(doc, _doc) || !TryNumber(answer, "px", 1, 500, out double pixels)) return;
            int t = (int)Math.Round(pixels);
            var color = Surface.CurrentColor;
            Surface.TransformImage(img => ImageUtil.AddBorder(img, t, color), p => new Point(p.X + t, p.Y + t));
        }

        /// <summary>Reads a number typed with or without its unit, with a comma or a point.</summary>
        internal static bool TryNumber(string text, string unit, double min, double max, out double value)
        {
            text = text.Trim();
            if (text.EndsWith(unit, StringComparison.OrdinalIgnoreCase)) text = text[..^unit.Length].TrimEnd();
            return double.TryParse(text.Replace(',', '.'), System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
        }

        // ---- tool rail with labels (retractable) ------------------------------------

        private static readonly Dictionary<string, string> ToolLabels = new()
        {
            ["Select"] = "Selecionar",
            ["Arrow"] = "Seta",
            ["Line"] = "Linha",
            ["Rectangle"] = "Retângulo",
            ["Ellipse"] = "Elipse",
            ["Pen"] = "Caneta",
            ["Highlighter"] = "Marca-texto",
            ["Text"] = "Texto",
            ["Callout"] = "Balão",
            ["Step"] = "Passos",
            ["Stamp"] = "Carimbos",
            ["Magnify"] = "Lupa",
            ["Redact"] = "Tarja",
            ["Pixelate"] = "Pixelizar",
            ["Blur"] = "Desfocar",
            ["Spotlight"] = "Holofote",
            ["Crop"] = "Recortar",
        };

        private const double RailCollapsedWidth = 38;
        private const double RailExpandedWidth = 148;
        private readonly List<TextBlock> _toolLabels = new();
        private bool _railExpanded;

        private void BuildToolLabels()
        {
            foreach (var rb in ToolPanel.Children.OfType<RadioButton>())
            {
                if (rb.Content is not Control icon || rb.Tag is not string tag) continue;
                string shortcut = "";
                if (ToolTip.GetTip(rb) is string tip)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(tip, @"\((\w)\)");
                    if (m.Success) shortcut = m.Groups[1].Value;
                }
                rb.Content = null;
                var label = new TextBlock
                {
                    Text = ToolLabels.TryGetValue(tag, out var t) ? t : tag,
                    Margin = new Thickness(10, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 13,
                };
                var key = new TextBlock
                {
                    Text = shortcut,
                    Opacity = 0.45,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Right,
                };
                var labelRow = new DockPanel { LastChildFill = true, IsVisible = false };
                DockPanel.SetDock(key, Dock.Right);
                labelRow.Children.Add(key);
                labelRow.Children.Add(label);
                labelRow.Tag = "label";

                var row = new DockPanel { LastChildFill = true };
                DockPanel.SetDock(icon, Dock.Left);
                row.Children.Add(icon);
                row.Children.Add(labelRow);
                rb.Content = row;
                _toolLabels.Add(label);
            }
        }

        private void SetRailExpanded(bool expanded)
        {
            _railExpanded = expanded;
            LayoutRail();
        }

        private void RailToggle_Click(object? sender, RoutedEventArgs e)
        {
            var s = AppSettings.Current;
            bool names = !_railShowsNames;
            // Asking for the names where they do not fit means scrolling, and that is remembered as a choice of its own.
            s.ToolRailAlwaysExpanded = names && RailIsShort;
            s.ToolRailExpanded = names;
            SetRailExpanded(names);
            try { s.Save(); } catch (Exception) { }
        }

        private void BlurAll_Click(object? sender, RoutedEventArgs e)
        {
            if (_doc == null) return;
            AddWholeImageLayer(new BlurAnnotation { Name = "Desfoque (imagem inteira)" });
            SetStatus("Imagem desfocada (só efeito visual). Ajuste agora a intensidade pela Espessura; a camada fica travada no painel Camadas.");
        }

        private void PixelateAll_Click(object? sender, RoutedEventArgs e)
        {
            if (_doc == null) return;
            AddWholeImageLayer(new PixelateAnnotation { Name = "Pixelado (imagem inteira)", Seed = PixelateAnnotation.NewSeed() });
            SetStatus("Imagem coberta por um mosaico neutro. Ajuste agora os blocos pela Espessura; a camada fica travada no painel Camadas.");
        }

        /// <summary>Locked, or a drag that starts on the background would move it and uncover the edges.</summary>
        private void AddWholeImageLayer(TwoPointAnnotation layer)
        {
            layer.X2 = _doc!.Image.PixelSize.Width;
            layer.Y2 = _doc.Image.PixelSize.Height;
            layer.ApplyThickness(Surface.CurrentThickness);
            layer.Locked = true;
            Surface.AddLayer(layer, atBottom: true);
        }

        private void Shadow_Click(object? sender, RoutedEventArgs e)
        {
            if (_doc == null) return;
            const int m = 28;
            Surface.TransformImage(img => ImageUtil.AddShadow(img, m), p => new Point(p.X + m, p.Y + m));
            SetStatus("Sombra adicionada. Exporte em PNG para manter a transparência.");
        }

        private void Pin_Click(object? sender, RoutedEventArgs e) => PinToScreen();

        private void PinToScreen()
        {
            var img = FinishedImage();
            if (img == null)
            {
                SetStatus(NoDocumentText);
                return;
            }
            var pin = new PinWindow(img);
            pin.Show();
            SetStatus("Imagem fixada na tela. Arraste para mover, roda do mouse para zoom, duplo clique ou Esc para fechar.");
        }

        private void Print_Click(object? sender, RoutedEventArgs e) => PrintImage();

        private async void PrintImage()
        {
            var img = FinishedImage();
            if (img == null || _doc == null)
            {
                SetStatus(NoDocumentText);
                return;
            }
            var outcome = await PrintService.PrintAsync(this, img, _doc.DisplayName);
            if (outcome == PrintOutcome.Sent) SetStatus("Enviado para a impressora.");
        }

        // ---- layers panel ----------------------------------------------------------

        /// <summary>Rebuilds the layer rows (topmost layer first, like Photoshop).</summary>
        private void RebuildLayers()
        {
            _syncingLayers = true;
            try
            {
                if (_doc == null)
                {
                    LayersList.ItemsSource = null;
                    LayerCountText.Text = "0";
                    BackgroundThumb.Source = null;
                    _backgroundThumbSource = null;
                    LayersEmptyText.IsVisible = true;
                    return;
                }

                // Most edits (moving, resizing) do not change what the rows show; rebuilding hundreds of them is slow.
                if (LayersList.ItemsSource is not List<LayerItem> items || items.Count != _doc.Annotations.Count
                    || !items.Select(i => i.Model).Reverse().SequenceEqual(_doc.Annotations) || !items.All(i => i.IsCurrent(i.Model)))
                {
                    items = Enumerable.Reverse(_doc.Annotations).Select(a => new LayerItem(a)).ToList();
                    LayersList.ItemsSource = items;
                }
                LayerCountText.Text = items.Count.ToString();
                LayersEmptyText.IsVisible = items.Count == 0;
                if (!ReferenceEquals(_backgroundThumbSource, _doc.Image))
                {
                    BackgroundThumb.Source = ImageUtil.Thumbnail(_doc.Image, 96);
                    _backgroundThumbSource = _doc.Image;
                }
                bool anyHidden = _doc.Annotations.Any(a => !a.Visible);
                ToggleAllIcon.Data = anyHidden ? Icons.EyeOff : Icons.Eye;
                SelectLayerRows(items);
            }
            finally
            {
                _syncingLayers = false;
            }
        }

        private void SelectLayerRows(IEnumerable<LayerItem> items)
        {
            var selected = LayersList.SelectedItems;
            if (selected == null) return;
            selected.Clear();
            foreach (var i in items)
            {
                if (Surface.SelectedItems.Contains(i.Model)) selected.Add(i);
            }
        }

        private void SyncLayerSelection()
        {
            if (LayersList.ItemsSource is not IEnumerable<LayerItem> items) return;
            _syncingLayers = true;
            try
            {
                SelectLayerRows(items);
                var match = items.FirstOrDefault(i => ReferenceEquals(i.Model, Surface.Selected));
                if (match != null) LayersList.ScrollIntoView(match);
            }
            finally
            {
                _syncingLayers = false;
            }
        }

        private void Layers_SelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (_syncingLayers) return;
            var picked = (LayersList.SelectedItems?.OfType<LayerItem>() ?? Enumerable.Empty<LayerItem>()).Select(i => i.Model).ToList();
            if (picked.Count == 0) return;
            // Picking a layer switches to the move tool so it can be dragged right away.
            if (Surface.Tool != EditorTool.Select) SelectTool(EditorTool.Select);
            Surface.SetSelection(picked);
        }

        private static LayerItem? ItemOf(object? sender) => (sender as Control)?.DataContext as LayerItem;

        private void LayerVisible_Click(object? sender, RoutedEventArgs e)
        {
            if (ItemOf(sender) is LayerItem item)
            {
                Surface.ChangeLayer(item.Model, a => a.Visible = !a.Visible);
                SetStatus($"Camada \"{item.Model.DisplayName}\" {(item.Model.Visible ? "visível" : "oculta")}.");
            }
        }

        private void LayerLock_Click(object? sender, RoutedEventArgs e)
        {
            if (ItemOf(sender) is LayerItem item)
            {
                Surface.ChangeLayer(item.Model, a => a.Locked = !a.Locked);
                SetStatus($"Camada \"{item.Model.DisplayName}\" {(item.Model.Locked ? "travada" : "destravada")}.");
            }
        }

        private void ToggleAllLayers_Click(object? sender, RoutedEventArgs e)
        {
            if (_doc == null || _doc.Annotations.Count == 0) return;
            bool show = _doc.Annotations.Any(a => !a.Visible);
            _history.Push(TakeSnapshot());
            foreach (var a in _doc.Annotations) a.Visible = show;
            Surface.Refresh();
            OnDocumentChanged();
        }

        private Annotation? CurrentLayer => Surface.Selected;

        private void LayerUp_Click(object? sender, RoutedEventArgs e)
        {
            Surface.MoveSelection(+1);
        }

        private void LayerDown_Click(object? sender, RoutedEventArgs e)
        {
            Surface.MoveSelection(-1);
        }

        private void LayerDuplicate_Click(object? sender, RoutedEventArgs e)
        {
            Surface.DuplicateSelection();
        }

        private void LayerDelete_Click(object? sender, RoutedEventArgs e)
        {
            Surface.DeleteSelected();
        }

        private void LayerRename_Click(object? sender, RoutedEventArgs e) => RenameCurrentLayer();

        private void Layers_DoubleClick(object? sender, TappedEventArgs e)
        {
            // Ignore double-clicks on the eye/lock buttons.
            if (e.Source is Visual v && v.FindAncestorOfType<ToggleButton>(includeSelf: true) != null) return;
            // Only rows count, not the empty area below them.
            if (e.Source is Visual row && row.FindAncestorOfType<ListBoxItem>(includeSelf: true) == null) return;
            RenameCurrentLayer();
        }

        private async void RenameCurrentLayer()
        {
            if (CurrentLayer is not Annotation a) return;
            var name = await TextInputDialog.ShowLineAsync(this, "Renomear camada", a.DisplayName);
            if (name == null || _doc == null || !_doc.Annotations.Contains(a)) return;
            name = name.Trim();
            Surface.ChangeLayer(a, x => x.Name = string.IsNullOrEmpty(name) || name == x.DefaultName ? null : name);
        }

        /// <summary>
        /// Applies a toolbar change to the selected annotations (consecutive slider moves = one undo step).
        /// With nothing selected, <paramref name="orLastCreated"/> lets it reach the one just drawn.
        /// </summary>
        private void EditSelected(Action<Annotation> change, bool orLastCreated = false)
        {
            if (_suppressPropertyEdit) return;
            if (_inlineBox is { Tag: TextAnnotation typing })
            {
                change(typing);
                StyleInlineBox(_inlineBox, typing);
                return;
            }
            var targets = Surface.StyleTargets(orLastCreated);
            if (targets.Count == 0) return;
            var sel = targets[^1];
            bool sameGesture = ReferenceEquals(sel, _lastPropertyEditTarget) && (DateTime.Now - _lastPropertyEditTime).TotalMilliseconds < 800;
            if (!sameGesture) _history.Push(TakeSnapshot());
            _lastPropertyEditTarget = sel;
            _lastPropertyEditTime = DateTime.Now;
            foreach (var a in targets) change(a);
            Surface.Refresh();
            OnDocumentChanged();
        }

        private void BuildPalette()
        {
            foreach (var hex in PaletteColors)
            {
                var color = ColorUtil.Parse(hex);
                var dot = new Border
                {
                    Width = 18,
                    Height = 18,
                    CornerRadius = new CornerRadius(9),
                    Background = new SolidColorBrush(color),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
                    BorderThickness = new Thickness(1),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var swatch = new Border
                {
                    Width = 26,
                    Height = 26,
                    Margin = new Thickness(1, 0, 1, 0),
                    CornerRadius = new CornerRadius(13),
                    Background = Brushes.Transparent,
                    BorderBrush = Brushes.Transparent,
                    BorderThickness = new Thickness(2),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Tag = hex,
                    Child = dot,
                };
                ToolTip.SetTip(swatch, hex);
                swatch.PointerReleased += (_, e) =>
                {
                    if (e.InitialPressMouseButton == MouseButton.Left) PickColor(hex);
                };
                _swatches.Add(swatch);
                PalettePanel.Children.Add(swatch);
            }

            var custom = new Button
            {
                Content = "+",
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                Margin = new Thickness(4, 0, 0, 0),
                FontSize = 15,
            };
            ToolTip.SetTip(custom, "Outra cor…");
            custom.Focusable = false; // or it would take the focus from a text being typed
            custom.Click += async (_, _) =>
            {
                HoldInlineEditor();
                var shown = Surface.Tool == EditorTool.Redact ? Surface.RedactColor
                    : (_inlineBox?.Tag as Annotation ?? Surface.Selected)?.StrokeColor ?? Surface.CurrentColor;
                var c = await ColorPickerDialog.ShowAsync(this, shown);
                ReleaseInlineEditor();
                if (c is Color picked) PickColor(ColorUtil.ToHex(Color.FromArgb(255, picked.R, picked.G, picked.B)));
            };
            PalettePanel.Children.Add(custom);
            HighlightSwatch(PaletteColors[0]);
        }

        private void PickColor(string hex)
        {
            // "Tarja" keeps a colour of its own, so it starts black whatever the other tools use.
            if (Surface.Tool == EditorTool.Redact && !_suppressPropertyEdit) Surface.RedactColor = ColorUtil.Parse(hex);
            else Surface.CurrentColor = ColorUtil.Parse(hex);
            HighlightSwatch(hex);
            EditSelected(a => a.ColorHex = hex, orLastCreated: true);
        }

        private void HighlightSwatch(string hex)
        {
            foreach (var s in _swatches)
            {
                bool on = string.Equals((string?)s.Tag, hex, StringComparison.OrdinalIgnoreCase);
                s.BorderBrush = on ? Res.Brush("Accent") : Brushes.Transparent;
            }
        }

        // ---- zoom ----------------------------------------------------------------

        /// <summary>Interface units per image pixel: a zoom of 100% is one image pixel per screen pixel, whatever the display scaling.</summary>
        private double ViewScale => _zoom / (RenderScaling > 0 ? RenderScaling : 1.0);

        /// <summary>Changes the zoom keeping the image point under <paramref name="anchor"/> in place (in the scroller; null = its centre).</summary>
        private void SetZoom(double zoom, Point? anchor = null)
        {
            var at = anchor ?? new Point(Scroller.Bounds.Width / 2, Scroller.Bounds.Height / 2);
            Scroller.UpdateLayout(); // a step right after another must not measure the old one
            var imagePoint = Scroller.TranslatePoint(at, Surface);

            _fitting = false;
            _zoom = Math.Max(0.05, Math.Min(8.0, zoom));
            double scale = ViewScale;
            ZoomHost.LayoutTransform = new ScaleTransform(scale, scale);
            ZoomText.Text = $"{Math.Round(_zoom * 100)}%";
            Surface.Zoom = scale;
            Surface.Refresh();
            if (_inlineBox != null)
            {
                _inlineBox.BorderThickness = new Thickness(1.5 / scale);
                PlaceInlineBox(_inlineBox);
            }
            // At 100% every image pixel falls on one screen pixel: smoothing could only blur it.
            bool exact = _zoom >= 2 || Math.Abs(_zoom - 1) < 0.0001;
            RenderOptions.SetBitmapInterpolationMode(Surface, exact ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality);

            if (imagePoint is not Point p) return;
            Scroller.UpdateLayout();
            if (Surface.TranslatePoint(p, Scroller) is Point now) Scroller.Offset += now - at;
        }

        /// <summary>One zoom step. Stops at 100% on the way: it is the only size without any resampling.</summary>
        private void ZoomBy(double factor, Point? anchor = null)
        {
            double target = _zoom * factor;
            if ((_zoom < 0.999 && target > 1) || (_zoom > 1.001 && target < 1)) target = 1;
            SetZoom(target, anchor);
        }

        private void ZoomToFit()
        {
            if (_doc == null) return;
            double scaling = RenderScaling > 0 ? RenderScaling : 1.0;
            double availW = Math.Max(50, Scroller.Bounds.Width - 2 * ZoomHost.Margin.Left - 20) * scaling;
            double availH = Math.Max(50, Scroller.Bounds.Height - 2 * ZoomHost.Margin.Top - 20) * scaling;
            double fit = Math.Min(availW / _doc.Image.PixelSize.Width, availH / _doc.Image.PixelSize.Height);
            SetZoom(Math.Min(1.0, fit));
            _fitting = true;
        }

        private static bool HasCommandModifier(KeyModifiers mods) =>
            mods.HasFlag(KeyModifiers.Control) || (OperatingSystem.IsMacOS() && mods.HasFlag(KeyModifiers.Meta));

        private void Scroller_PreviewMouseWheel(object? sender, PointerWheelEventArgs e)
        {
            if (HasCommandModifier(e.KeyModifiers) && e.Delta.Y != 0)
            {
                ZoomBy(e.Delta.Y > 0 ? 1.15 : 1 / 1.15, e.GetPosition(Scroller));
                e.Handled = true;
            }
        }

        // ---- toolbar handlers ----------------------------------------------------

        private void Tool_Checked(object? sender, RoutedEventArgs e)
        {
            if (sender is RadioButton rb && rb.IsChecked == true && rb.Tag is string name && Enum.TryParse(name, out EditorTool tool))
            {
                Surface.Tool = tool;
                HighlightSwatch(ColorUtil.ToHex(tool == EditorTool.Redact ? Surface.RedactColor : Surface.CurrentColor));
                ToolHint.Text = ToolHints.TryGetValue(tool, out var hint) ? hint : "";
                UpdateUi();
                ShowHintInStatus();
            }
        }

        private void SelectTool(EditorTool tool)
        {
            var rb = ToolPanel.Children.OfType<RadioButton>().FirstOrDefault(r => (string?)r.Tag == tool.ToString());
            if (rb == null) return;
            rb.IsChecked = true;
            rb.BringIntoView(); // the rail scrolls on small screens
        }

        private void Thickness_Changed(object? sender, RangeBaseValueChangedEventArgs e)
        {
            if (ThicknessText == null || Surface == null) return; // fired during InitializeComponent
            ThicknessText.Text = ((int)e.NewValue).ToString();
            if (_suppressPropertyEdit) return; // showing a layer, not choosing
            Surface.CurrentThickness = e.NewValue;
            EditSelected(a => a.ApplyThickness(e.NewValue), orLastCreated: true);
        }

        private void Font_Changed(object? sender, RangeBaseValueChangedEventArgs e)
        {
            if (FontText == null || Surface == null) return;
            FontText.Text = ((int)e.NewValue).ToString();
            if (_suppressPropertyEdit) return; // showing a layer, not choosing
            Surface.CurrentFontSize = e.NewValue;
            if (Surface.Selected is TextAnnotation || _inlineBox != null)
                EditSelected(a => { if (a is TextAnnotation ta) ta.FontSize = e.NewValue; });
        }

        private void Capture_Click(object? sender, RoutedEventArgs e) => CaptureRequested?.Invoke(this, EventArgs.Empty);

        private void CaptureFull_Click(object? sender, RoutedEventArgs e) => FullScreenCaptureRequested?.Invoke(this, EventArgs.Empty);

        private async void Open_Click(object? sender, RoutedEventArgs e)
        {
            string[] images = { "png", "jpg", "jpeg", "bmp", "gif", "tif", "tiff" };
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    FileType("Projetos e imagens", new[] { "smk" }.Concat(images).ToArray()),
                    FileType("Projeto ShotMark (*.smk)", "smk"),
                    FileType("Imagens", images),
                },
                SuggestedStartLocation = await StartFolderAsync(Library.Folder),
            });
            string? path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (!string.IsNullOrEmpty(path)) OpenPath(path);
        }

        private void Save_Click(object? sender, RoutedEventArgs e)
        {
            if (_doc == null)
            {
                SetStatus(NoDocumentText);
                return;
            }
            Surface.ApplyPendingCrop();
            FlushClipboard();
            _dirty = true;
            SaveCurrent(showStatus: true);
        }

        private void Export_Click(object? sender, RoutedEventArgs e) => Export();

        private async void Export()
        {
            var img = FinishedImage();
            if (img == null || _doc == null)
            {
                SetStatus(NoDocumentText);
                return;
            }
            string? file = await SaveDialog.PickImagePathAsync(this, _doc.DisplayName);
            if (file == null) return;
            try
            {
                SetStatus("Exportando…");
                await Task.Run(() => SaveDialog.WriteImage(img, file));
                SetStatus($"Exportado para {file}");
            }
            catch (Exception ex)
            {
                await MessageBox.ShowAsync(this, $"Falha ao exportar.\n\n{ex.Message}", "ShotMark", MessageBoxButtons.Ok, MessageBoxIcon.Warning);
            }
        }

        private void Copy_Click(object? sender, RoutedEventArgs e) => CopyToClipboard();

        private void Undo_Click(object? sender, RoutedEventArgs e) => Undo();

        private void Redo_Click(object? sender, RoutedEventArgs e) => Redo();

        private void Delete_Click(object? sender, RoutedEventArgs e) => Surface.DeleteSelected();

        private async void Ocr_Click(object? sender, RoutedEventArgs e)
        {
            if (_doc == null) return;
            var doc = _doc;
            SetStatus("Reconhecendo texto…");
            Cursor = new Cursor(StandardCursorType.Wait);
            try
            {
                var read = (Image: doc.Image, Covers: Redaction.Key(doc.Annotations));
                var image = Redaction.VisibleImage(doc.Image, doc.Annotations); // never what the user has hidden
                string text = await Task.Run(() => PlatformServices.Current.RecognizeTextAsync(image));
                Cursor = Cursor.Default;
                if (string.IsNullOrWhiteSpace(text))
                {
                    SetStatus("Nenhum texto encontrado.");
                    return;
                }
                await TextClipboard.SetAsync(this, text);
                // Only for the capture as it was saved. Otherwise the next save has it read again: what is hidden then
                // must not stay in the index.
                if (doc.FilePath != null && doc.IndexedFrom is { } saved && ReferenceEquals(saved.Image, read.Image) && saved.Covers == read.Covers)
                    LibraryIndex.Set(doc.FilePath, text);
                SetStatus("Texto reconhecido copiado para a área de transferência.");
                await TextInputDialog.ShowAsync(this, "Texto reconhecido", text, readOnly: true);
            }
            catch (Exception ex)
            {
                SetStatus("OCR falhou: " + ex.Message);
                await MessageBox.ShowAsync(this, ex.Message, "OCR", MessageBoxButtons.Ok, MessageBoxIcon.Information);
            }
            finally
            {
                Cursor = Cursor.Default;
            }
        }

        private void ZoomIn_Click(object? sender, RoutedEventArgs e) => ZoomBy(1.25);
        private void ZoomOut_Click(object? sender, RoutedEventArgs e) => ZoomBy(1 / 1.25);
        private void ZoomFit_Click(object? sender, RoutedEventArgs e) => ZoomToFit();
        private void Zoom100_Click(object? sender, RoutedEventArgs e) => SetZoom(1.0);

        // ---- library -------------------------------------------------------------

        /// <summary>The last library reload (the folder is listed on a worker thread).</summary>
        internal Task LibraryRefresh { get; private set; } = Task.CompletedTask;

        /// <summary>Every capture of the folder, last changed first.</summary>
        private List<LibraryItem> _libraryAll = new List<LibraryItem>();
        /// <summary>The ones the search lets through, as shown.</summary>
        private readonly AvaloniaList<LibraryItem> _libraryShown = new AvaloniaList<LibraryItem>();
        private int _libraryGeneration;
        private int _searchGeneration;
        private bool _selectOpenInLibrary;

        internal IReadOnlyList<LibraryItem> LibraryShown => _libraryShown;

        private void RefreshLibrary() => LibraryRefresh = RefreshLibraryAsync();

        private async Task RefreshLibraryAsync()
        {
            int generation = ++_libraryGeneration;
            try
            {
                var files = await Task.Run(Library.Scan);
                if (generation != _libraryGeneration || _closed) return; // a newer reload is on its way
                // Known captures keep their item, and with it the picture that may be on screen.
                var known = new Dictionary<string, LibraryItem>(_libraryAll.Count, StringComparer.Ordinal);
                foreach (var item in _libraryAll) known[item.Path] = item;
                var all = new List<LibraryItem>(files.Count);
                foreach (var (path, modified) in files)
                {
                    if (known.TryGetValue(path, out var item)) item.Update(modified);
                    else item = new LibraryItem(path, modified);
                    all.Add(item);
                }
                _libraryAll = all;
                // Seen on disk: a file missing later was removed by the user and must not be written again.
                if (_firstSavePending && _doc?.FilePath is string open && File.Exists(open)) _firstSavePending = false;
                await ApplyLibraryFilterAsync();
            }
            catch (Exception ex)
            {
                Log.Error("Ler a biblioteca", ex);
                SetStatus("Não foi possível ler a biblioteca: " + ex.Message);
            }
        }

        private LibraryItem? SelectedLibraryItem => LibraryList.SelectedItem as LibraryItem;

        /// <summary>Shows the captures that match the search. The matching runs on a worker: the texts of a big library are long.</summary>
        internal async Task ApplyLibraryFilterAsync()
        {
            int generation = ++_searchGeneration;
            string q = (LibrarySearch.Text ?? "").Trim();
            var all = _libraryAll;
            var items = q.Length == 0 ? all : await Task.Run(() => all.Where(i => i.Matches(q)).ToList());
            if (generation != _searchGeneration || _closed) return; // the text or the library changed meanwhile

            if (!ReferenceEquals(LibraryList.ItemsSource, _libraryShown)) LibraryList.ItemsSource = _libraryShown;
            var chosen = LibraryList.SelectedItems?.OfType<LibraryItem>().ToList() ?? new List<LibraryItem>();
            bool focused = LibraryList.IsKeyboardFocusWithin;
            ReplaceItems(_libraryShown, items);
            KeepLibrarySelection(chosen, focused);
            if (q != _shownSearch)
            {
                _shownSearch = q;
                ShowSearchFromStart();
            }

            LibraryCount.Text = q.Length == 0
                ? (all.Count == 1 ? "1 captura" : $"{Count(all.Count)} capturas")
                : $"{Count(items.Count)} de {Count(all.Count)}";
            LibraryEmpty.IsVisible = items.Count == 0;
            LibraryClearSearch.IsVisible = q.Length > 0;
            if (items.Count == 0)
            {
                LibraryEmptyText.Text = q.Length == 0
                    ? "As suas capturas aparecem aqui."
                    : $"Nenhuma captura encontrada para \"{q}\"." +
                      (PlatformServices.Current.OcrAvailable ? "" : " O reconhecimento de texto não está disponível neste computador: a busca olha só o nome e a data.");
            }

            if (!_selectOpenInLibrary || _doc?.FilePath == null) return;
            if (items.Find(i => SamePath(i.Path, _doc.FilePath)) is not { } open) return; // not on disk yet, or filtered out
            _selectOpenInLibrary = false;
            LibraryList.SelectedItem = open;
            LibraryList.ScrollIntoView(open);
        }

        private string _shownSearch = "";

        /// <summary>Another search shows its first captures, whatever the scroll position was; without one, the chosen or open capture is back in sight.</summary>
        private void ShowSearchFromStart()
        {
            if (_shownSearch.Length == 0)
            {
                if (SelectedLibraryItem is { } chosen)
                {
                    LibraryList.ScrollIntoView(chosen);
                    return;
                }
                _selectOpenInLibrary = true;
            }
            if (LibraryList.Scroll is { } scroll) scroll.Offset = default;
        }

        /// <summary>Moving a card (a save brings it to the front) counts as removing it for the list: choose it again.</summary>
        private void KeepLibrarySelection(List<LibraryItem> chosen, bool focused)
        {
            if (LibraryList.SelectedItems is not { } selected) return;
            var missing = chosen.Where(i => !selected.Contains(i)).ToHashSet();
            if (missing.Count > 0)
            {
                missing.IntersectWith(_libraryShown);
                foreach (var item in missing) selected.Add(item);
            }
            if (!focused || LibraryList.IsKeyboardFocusWithin) return;
            // Its card is gone with the focus; the keys must keep acting on the captures.
            Dispatcher.UIThread.Post(() =>
            {
                if (FocusManager?.GetFocusedElement() is { } other && !ReferenceEquals(other, this)) return;
                (LibraryList.ContainerFromIndex(LibraryList.SelectedIndex) ?? LibraryList).Focus();
            }, DispatcherPriority.Loaded);
        }

        /// <summary>Turns one list into the other with few changes, so selection, focus and scroll position survive a reload.</summary>
        internal static void ReplaceItems(AvaloniaList<LibraryItem> shown, List<LibraryItem> wanted)
        {
            // Usual cases: nothing changed, one capture came or went, or one moved to the front after being saved.
            var keep = new HashSet<LibraryItem>(wanted);
            int gone = shown.Count(i => !keep.Contains(i));
            var had = new HashSet<LibraryItem>(shown);
            int added = wanted.Count(i => !had.Contains(i));
            if (gone + added > 40)
            {
                shown.Clear();
                shown.AddRange(wanted);
                return;
            }
            for (int i = shown.Count - 1; i >= 0; i--)
                if (!keep.Contains(shown[i])) shown.RemoveAt(i);
            int moves = 0;
            for (int i = 0; i < wanted.Count; i++)
            {
                if (i < shown.Count && ReferenceEquals(shown[i], wanted[i])) continue;
                int at = -1;
                if (had.Contains(wanted[i]))
                {
                    if (++moves > 40)
                    {
                        shown.Clear();
                        shown.AddRange(wanted);
                        return;
                    }
                    at = shown.IndexOf(wanted[i]);
                }
                if (at >= 0) shown.Move(at, i);
                else shown.Insert(i, wanted[i]);
            }
        }

        /// <summary>1.501, whatever the language of the system: so is the rest of the text.</summary>
        private static string Count(int n) => n.ToString("#,0", new System.Globalization.NumberFormatInfo { NumberGroupSeparator = "." });

        private DispatcherTimer? _searchTimer;

        private void LibrarySearch_TextChanged(object? sender, TextChangedEventArgs e)
        {
            if (LibraryList == null) return;
            LibrarySearchHint.IsVisible = string.IsNullOrEmpty(LibrarySearch.Text);
            LayoutLibrary();
            // Not at every key of a fast typist.
            _searchTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(150), DispatcherPriority.Background, async (_, _) =>
            {
                _searchTimer!.Stop();
                try { await ApplyLibraryFilterAsync(); }
                catch (Exception ex) { Log.Error("Buscar na biblioteca", ex); }
            });
            _searchTimer.Stop();
            _searchTimer.Start();
        }

        private void LibrarySearch_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (string.IsNullOrEmpty(LibrarySearch.Text)) Surface.Focus();
                else LibrarySearch.Text = "";
                e.Handled = true;
            }
            else if (e.Key is Key.Enter or Key.Down && _libraryShown.Count > 0)
            {
                if (SelectedLibraryItem == null) LibraryList.SelectedIndex = 0;
                LibraryList.ScrollIntoView(LibraryList.SelectedIndex);
                (LibraryList.ContainerFromIndex(LibraryList.SelectedIndex) ?? LibraryList).Focus();
                e.Handled = true;
            }
        }

        private void LibraryClearSearch_Click(object? sender, RoutedEventArgs e)
        {
            LibrarySearch.Text = "";
            LibrarySearch.Focus();
        }

        private void Library_DoubleClick(object? sender, TappedEventArgs e)
        {
            if (e.Source is Visual v && v.FindAncestorOfType<ListBoxItem>(includeSelf: true) == null) return;
            if (SelectedLibraryItem is LibraryItem item) OpenPath(item.Path);
        }

        private void Library_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && SelectedLibraryItem is LibraryItem item)
            {
                OpenPath(item.Path);
                e.Handled = true;
            }
            else if (e.Key == Key.Delete)
            {
                LibraryDelete_Click(sender, e);
                e.Handled = true;
            }
        }

        private void LibraryOpen_Click(object? sender, RoutedEventArgs e)
        {
            if (SelectedLibraryItem is LibraryItem item) OpenPath(item.Path);
        }

        private void LibraryReveal_Click(object? sender, RoutedEventArgs e)
        {
            if (SelectedLibraryItem is LibraryItem item) Shell.RevealInFileManager(item.Path);
        }

        private async void LibraryDelete_Click(object? sender, RoutedEventArgs e)
        {
            var items = (LibraryList.SelectedItems?.OfType<LibraryItem>() ?? Enumerable.Empty<LibraryItem>()).ToList();
            if (items.Count == 0) return;
            string what = items.Count == 1
                ? $"\"{Path.GetFileName(items[0].Path)}\" (capturada em {items[0].Captured:dd/MM/yyyy HH:mm})"
                : $"{items.Count} capturas";
            string openNote = !items.Any(i => SamePath(i.Path, _doc?.FilePath)) ? ""
                : items.Count == 1 ? "\n\nÉ a captura aberta no editor." : "\n\nA captura aberta no editor está entre elas.";
            if (await MessageBox.ShowAsync(this, $"Excluir {what} permanentemente?{openNote}", "ShotMark",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != MessageBoxResult.Yes) return;
            int failed = 0;
            int place = items.Min(i => _libraryShown.IndexOf(i));
            foreach (var item in items)
            {
                try
                {
                    bool isOpen = SamePath(_doc?.FilePath, item.Path);
                    _unsaved.RemoveAll(d => SamePath(d.FilePath, item.Path)); // or a retry would bring it back
                    foreach (var doc in _writing.Keys.Where(d => SamePath(d.FilePath, item.Path))) doc.Deleted = true;
                    if (isOpen)
                    {
                        CloseInlineEditor(commit: false);
                        _autosave.Stop();
                        _dirty = false;
                        _doc!.Deleted = true;
                        _doc = null;
                        _history.Clear();
                        Surface.SetDocument(null);
                    }
                    if (DocumentStore.IsPending(item.Path)) DocumentStore.FlushPending(); // or it would be written again
                    File.Delete(item.Path);
                    LibraryIndex.Remove(item.Path);
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Error("Excluir captura", ex);
                }
            }
            RefreshLibrary();
            RebuildLayers();
            UpdateUi();
            SetStatus(failed == 0 ? (items.Count == 1 ? "1 captura excluída." : $"{items.Count} capturas excluídas.")
                : failed == 1 ? "1 arquivo não pôde ser excluído." : $"{failed} arquivos não puderam ser excluídos.");

            // The next card takes over: without the focus here, the next Delete or Ctrl+A would act on the drawing.
            await LibraryRefresh;
            if (_closed || _libraryShown.Count == 0 || LibraryList.SelectedItem != null) return;
            LibraryList.SelectedIndex = Math.Clamp(place, 0, _libraryShown.Count - 1);
            LibraryList.ScrollIntoView(LibraryList.SelectedIndex);
            if (LibraryBody.IsVisible) (LibraryList.ContainerFromIndex(LibraryList.SelectedIndex) ?? LibraryList).Focus();
        }

        private void OpenFolder_Click(object? sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(Library.Folder);
                Shell.OpenPath(Library.Folder);
            }
            catch (Exception ex)
            {
                SetStatus("Não foi possível abrir a pasta: " + ex.Message);
            }
        }

        // ---- keyboard / drag & drop / closing ------------------------------------

        private void Window_PreviewKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Source is TextBox) return;
            var mods = e.KeyModifiers;
            bool ctrl = HasCommandModifier(mods);
            bool shift = mods.HasFlag(KeyModifiers.Shift);

            if (e.Key == Key.Space && mods == KeyModifiers.None && BeginSpacePan())
            {
                e.Handled = true;
                return;
            }

            // With the focus on the library, these belong to the captures and not to the drawing.
            if (e.Source is Visual source && (ReferenceEquals(source, LibraryList) || LibraryList.IsVisualAncestorOf(source))
                && (e.Key is Key.Delete or Key.Back or Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End
                        or Key.PageUp or Key.PageDown or Key.Enter or Key.Space || (ctrl && e.Key == Key.A)))
                return;

            if (ctrl && LayerStep(e) is int layerStep and not 0)
            {
                Surface.MoveSelection(layerStep);
                e.Handled = true;
                return;
            }

            if (ctrl)
            {
                switch (e.Key)
                {
                    case Key.Z when shift: Redo(); break;
                    case Key.Z: Undo(); break;
                    case Key.Y: Redo(); break;
                    case Key.C when shift: CopyToClipboard(); break;
                    case Key.C: CopySmart(); break;
                    case Key.V: PasteSmart(); break;
                    case Key.A:
                        if (Surface.Tool != EditorTool.Select) SelectTool(EditorTool.Select);
                        Surface.SelectAll();
                        break;
                    case Key.S: Save_Click(this, e); break;
                    case Key.O: Open_Click(this, e); break;
                    case Key.E: Export(); break;
                    case Key.P: PrintImage(); break;
                    case Key.T: PinToScreen(); break;
                    case Key.OemComma: SettingsRequested?.Invoke(this, EventArgs.Empty); break;
                    case Key.D: Surface.DuplicateSelection(); break;
                    case Key.D0: case Key.NumPad0: ZoomToFit(); break;
                    case Key.D1: case Key.NumPad1: SetZoom(1.0); break;
                    case Key.OemPlus: case Key.Add: ZoomBy(1.25); break;
                    case Key.OemMinus: case Key.Subtract: ZoomBy(1 / 1.25); break;
                    default: return;
                }
                e.Handled = true;
                return;
            }

            if (mods != KeyModifiers.None && mods != KeyModifiers.Shift) return;

            if (e.Key == Key.F2 && Surface.SelectedItems.Count == 1)
            {
                RenameCurrentLayer();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape && Surface.CancelGesture())
            {
                e.Handled = true;
                return;
            }

            if (Surface.Tool == EditorTool.Crop && (e.Key == Key.Escape
                || (e.Key == Key.Enter && Surface.PendingCrop != null && !ReferenceEquals(e.Source, CropCancelButton))))
            {
                if (e.Key == Key.Escape) SelectTool(EditorTool.Select);
                else Surface.ApplyPendingCrop();
                e.Handled = true;
                return;
            }

            if (Surface.Selected != null)
            {
                double step = shift ? 10 : 1;
                switch (e.Key)
                {
                    case Key.Delete:
                    case Key.Back: Surface.DeleteSelected(); e.Handled = true; return;
                    case Key.Left: Surface.NudgeSelected(-step, 0); e.Handled = true; return;
                    case Key.Right: Surface.NudgeSelected(step, 0); e.Handled = true; return;
                    case Key.Up: Surface.NudgeSelected(0, -step); e.Handled = true; return;
                    case Key.Down: Surface.NudgeSelected(0, step); e.Handled = true; return;
                    case Key.Escape: Surface.ClearSelection(); e.Handled = true; return;
                }
            }

            if (shift) return;
            EditorTool? tool = e.Key switch
            {
                Key.V => EditorTool.Select,
                Key.A => EditorTool.Arrow,
                Key.L => EditorTool.Line,
                Key.R => EditorTool.Rectangle,
                Key.E => EditorTool.Ellipse,
                Key.P => EditorTool.Pen,
                Key.H => EditorTool.Highlighter,
                Key.T => EditorTool.Text,
                Key.C => EditorTool.Callout,
                Key.N => EditorTool.Step,
                Key.O => EditorTool.Redact,
                Key.B => EditorTool.Pixelate,
                Key.U => EditorTool.Blur,
                Key.S => EditorTool.Stamp,
                Key.M => EditorTool.Magnify,
                Key.G => EditorTool.Spotlight,
                Key.X => EditorTool.Crop,
                _ => null,
            };
            if (tool.HasValue)
            {
                SelectTool(tool.Value);
                e.Handled = true;
            }
        }

        private static string? FirstDroppedFile(DragEventArgs e)
        {
            try
            {
                var files = e.DataTransfer.TryGetFiles();
                return files?.Select(f => f.TryGetLocalPath()).FirstOrDefault(p => !string.IsNullOrEmpty(p));
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void Window_DragOver(object? sender, DragEventArgs e)
        {
            // Our own image dropped back here would only open a flattened copy of the capture being edited.
            e.DragEffects = !_dragging && e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        private void Window_Drop(object? sender, DragEventArgs e)
        {
            if (_dragging)
            {
                e.DragEffects = DragDropEffects.None;
                e.Handled = true;
            }
            else if (FirstDroppedFile(e) is string file)
            {
                OpenPath(file);
                e.Handled = true;
            }
        }

        private void Window_Closing(object? sender, WindowClosingEventArgs e)
        {
            CloseInlineEditor(commit: true);
            FlushClipboard();
            if (!ReadyToClose(e.CloseReason)) // writes everything now: the app may be exiting right after this
            {
                e.Cancel = true;
                return;
            }

            if (!_opened) return; // never shown: nothing to remember
            var s = AppSettings.Current;
            if (_normalBounds != null) s.EditorBounds = _normalBounds;
            s.EditorMaximized = WindowState == WindowState.Maximized;
            try { s.Save(); } catch (Exception ex) { Log.Error("Salvar configurações", ex); }
        }

        private int[]? _normalBounds;
        private bool _boundsQueued;

        /// <summary>Remembers the window rectangle (physical pixels) while it is neither maximized nor minimized.</summary>
        private void RememberBounds()
        {
            if (!_opened || _boundsQueued) return;
            _boundsQueued = true;
            // Read after the event: the size of a window being maximized arrives before its new state.
            Dispatcher.UIThread.Post(() =>
            {
                _boundsQueued = false;
                if (!IsVisible || WindowState != WindowState.Normal) return;
                // Position plus client size, the pair WindowFit puts back (it sets Width/Height, which exclude the frame).
                double scale = RenderScaling > 0 ? RenderScaling : 1.0;
                int w = (int)Math.Round(ClientSize.Width * scale), h = (int)Math.Round(ClientSize.Height * scale);
                if (w < 1 || h < 1) return;
                _normalBounds = new[] { Position.X, Position.Y, w, h };
            }, DispatcherPriority.Background);
        }
    }
}
