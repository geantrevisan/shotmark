using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ShotMark.Core;
using ShotMark.Services;
using ShotMark.UI;

namespace ShotMark.Editor
{
    /// <summary>Fitting the window to small screens, moving the view, and what the toolbar shows.</summary>
    public partial class EditorWindow
    {
        private bool _fitting; // the zoom follows the window size until the user picks one

        private void InitView()
        {
            HeaderBar.SizeChanged += (_, _) => FitHeader();
            RailScroller.SizeChanged += (_, _) => LayoutRail();
            SizeChanged += (_, _) => FitPanels();
            Scroller.SizeChanged += (_, _) =>
            {
                if (_fitting) Dispatcher.UIThread.Post(() => { if (_fitting) ZoomToFit(); }, DispatcherPriority.Loaded);
            };
            // Moved to a monitor with another scaling: 100% must stay one image pixel per screen pixel.
            ScalingChanged += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (_fitting) ZoomToFit();
                else SetZoom(_zoom);
            }, DispatcherPriority.Loaded);

            ContextScroller.AddHandler(PointerWheelChangedEvent, ScrollSideways, RoutingStrategies.Tunnel);
            LibraryList.AddHandler(PointerWheelChangedEvent, ScrollSideways, RoutingStrategies.Tunnel);
            FontMenu.Closed += (_, _) => ReleaseInlineEditor();

            Scroller.AddHandler(PointerPressedEvent, Scroller_MiddlePressed, RoutingStrategies.Tunnel);
            PanOverlay.PointerPressed += Pan_Pressed;
            PanOverlay.PointerMoved += Pan_Moved;
            PanOverlay.PointerReleased += (_, e) => e.Pointer.Capture(null);
            PanOverlay.PointerCaptureLost += (_, _) => { _panFrom = null; UpdatePanOverlay(); };
            PanOverlay.PointerWheelChanged += Pan_Wheel;
            AddHandler(KeyUpEvent, (_, e) => { if (e.Key == Key.Space) EndSpacePan(); }, RoutingStrategies.Tunnel);
            Deactivated += (_, _) => EndSpacePan();
            // A few letters of the hint help nobody; the status bar shows it then.
            ToolHint.SizeChanged += (_, _) => ToolHint.Opacity = HintFits ? 1 : 0;
            FitPanels();
        }

        private bool HintFits => ToolHint.Bounds.Width >= 160;

        /// <summary>The status bar shows the hint of the tool when the bar above has no room for all of it, and never the one of another tool.</summary>
        private void ShowHintInStatus()
        {
            if (!_opened) return;
            string? status = StatusText.Text;
            if (status != null && ToolHints.ContainsValue(status)) SetStatus(status = "");
            // The room depends on the controls of the tool, which are laid out first.
            Dispatcher.UIThread.Post(() =>
            {
                if (StatusText.Text != status) return; // something newer to say
                if (!HintFits || ToolHint.TextLayout.TextLines.Any(l => l.HasCollapsed)) SetStatus(ToolHint.Text ?? "");
            }, DispatcherPriority.Background);
        }

        // ---- small windows -----------------------------------------------------------

        /// <summary>Drops button names, the least useful first, until the header fits. The gear is never cut.</summary>
        private void FitHeader()
        {
            double available = HeaderBar.Bounds.Width;
            if (available <= 0) return;
            var names = new Control[][] { new Control[] { OcrLabel, NewsLabel }, new Control[] { FullScreenLabel, ImageLabel }, new Control[] { CaptureLabel } };
            for (int hidden = 0; hidden <= names.Length; hidden++)
            {
                for (int i = 0; i < names.Length; i++)
                    foreach (var name in names[i]) name.IsVisible = i >= hidden;
                HeaderLeft.Measure(Size.Infinity);
                HeaderRight.Measure(Size.Infinity);
                if (HeaderLeft.DesiredSize.Width + HeaderRight.DesiredSize.Width <= available) break;
            }
        }

        private void FitPanels()
        {
            double width = ClientSize.Width, height = ClientSize.Height;
            LayersPanel.Width = width < 1100 ? 232 : 272;
            bool narrow = width < 1250;
            bool tiny = width < 1060; // the text tools, which have the most controls, still fit at the minimum width
            ThicknessSlider.Width = FontSlider.Width = tiny ? 62 : narrow ? 76 : 120;
            OpacitySlider.Width = tiny ? 50 : narrow ? 64 : 90;
            ColorLabel.IsVisible = !tiny;
            _shortWindow = height < 640;
            ZoomHost.Margin = new Thickness(_shortWindow || width < 1100 ? 16 : 36);
            LayoutLibrary();
        }

        private bool _shortWindow;

        /// <summary>The strip of captures hides itself in short windows, unless the user chose otherwise. A search always shows it.</summary>
        private void LayoutLibrary()
        {
            bool collapsed = AppSettings.Current.LibraryCollapsed ?? _shortWindow;
            bool show = !collapsed || !string.IsNullOrWhiteSpace(LibrarySearch.Text);
            LibraryBody.IsVisible = show;
            LibraryToggleIcon.Data = show ? Icons.Down : Icons.Up;
            ToolTip.SetTip(LibraryToggle, show ? "Recolher as capturas recentes" : "Mostrar as capturas recentes");
        }

        private void LibraryToggle_Click(object? sender, RoutedEventArgs e)
        {
            var s = AppSettings.Current;
            bool hide = LibraryBody.IsVisible;
            if (hide) LibrarySearch.Text = ""; // a search would keep the strip open
            s.LibraryCollapsed = hide;
            LayoutLibrary();
            try { s.Save(); } catch (Exception ex) { Log.Error("Salvar configurações", ex); }
        }

        // ---- tool rail ---------------------------------------------------------------

        private bool _railShowsNames;

        /// <summary>With display scaling every child is rounded up to whole screen pixels; the sum must still fit.</summary>
        private const double RoundingSlack = 8;

        /// <summary>Height of the rail with one tool per row.</summary>
        private double RailHeight => ToolPanel.Children.OfType<Control>().Sum(c => c.Height + c.Margin.Top + c.Margin.Bottom);

        private bool RailIsShort => RailScroller.Bounds.Height > 0 && RailHeight + RoundingSlack > RailScroller.Bounds.Height;

        /// <summary>Names beside the icons, icons only, or icons in two columns when the window is too short for one.</summary>
        private void LayoutRail()
        {
            bool isShort = RailIsShort;
            bool names = _railExpanded && (!isShort || AppSettings.Current.ToolRailAlwaysExpanded);
            bool two = isShort && !names;
            _railShowsNames = names;
            double width = names ? RailExpandedWidth : RailCollapsedWidth;
            ToolPanel.Width = two ? 2 * RailCollapsedWidth + 4 : width;
            foreach (var child in ToolPanel.Children)
            {
                if (child is Border line) line.Width = ToolPanel.Width - line.Margin.Left - line.Margin.Right;
                if (child is not RadioButton rb) continue;
                rb.Width = width;
                rb.HorizontalContentAlignment = names ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
                rb.Padding = names ? new Thickness(9, 0, 10, 0) : new Thickness(0);
                if (rb.Content is DockPanel row)
                    foreach (var label in row.Children.OfType<DockPanel>()) label.IsVisible = names;
            }
            // Beside the first tool in two columns, on a row of its own otherwise.
            RailToggleHost.Width = two ? RailCollapsedWidth : ToolPanel.Width;
            RailToggleIcon.Data = names ? Icons.CollapseLeft : Icons.Menu;
            ToolTip.SetTip(RailToggle, names ? "Recolher o menu (só ícones)" : "Expandir o menu (mostrar nomes)");
        }

        // ---- moving the view -----------------------------------------------------------

        /// <summary>The wheel moves a strip that only scrolls sideways.</summary>
        private static void ScrollSideways(object? sender, PointerWheelEventArgs e)
        {
            var scroll = sender as ScrollViewer ?? (sender as ListBox)?.Scroll as ScrollViewer;
            if (scroll == null || HasCommandModifier(e.KeyModifiers) || scroll.Extent.Width <= scroll.Viewport.Width + 0.5) return;
            double delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y;
            scroll.Offset = scroll.Offset.WithX(Math.Clamp(scroll.Offset.X - delta * 90, 0, scroll.Extent.Width - scroll.Viewport.Width));
            e.Handled = true;
        }

        private bool _spaceHeld;
        private (Point Pointer, Vector Offset)? _panFrom;

        /// <summary>Space turns the pointer into a hand while it is over the image. False = the key keeps its usual meaning.</summary>
        private bool BeginSpacePan()
        {
            if (_spaceHeld) return true; // the key repeats while held
            if (_doc == null || _inlineBox != null || Surface.IsDragging || !Scroller.IsPointerOver) return false;
            // Reached with Tab, a button or list is being used from the keyboard: Space presses it.
            if (FocusManager?.GetFocusedElement() is Control c && !ReferenceEquals(c, Surface) && c.Classes.Contains(":focus-visible")) return false;
            _spaceHeld = true;
            UpdatePanOverlay();
            return true;
        }

        private void EndSpacePan()
        {
            _spaceHeld = false;
            UpdatePanOverlay();
        }

        private void UpdatePanOverlay() => PanOverlay.IsVisible = _spaceHeld || _panFrom != null;

        private void Scroller_MiddlePressed(object? sender, PointerPressedEventArgs e)
        {
            if (_doc == null || Surface.IsDragging || e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.MiddleButtonPressed) return;
            StartPan(e);
        }

        private void Pan_Pressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.PointerUpdateKind is PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.MiddleButtonPressed) StartPan(e);
        }

        private void StartPan(PointerPressedEventArgs e)
        {
            _panFrom = (e.GetPosition(this), Scroller.Offset);
            UpdatePanOverlay();
            e.Pointer.Capture(PanOverlay);
            e.Handled = true;
        }

        private void Pan_Moved(object? sender, PointerEventArgs e)
        {
            if (_panFrom is not var (start, offset)) return;
            var moved = e.GetPosition(this) - start;
            Scroller.Offset = new Vector(
                Math.Clamp(offset.X - moved.X, 0, Math.Max(0, Scroller.Extent.Width - Scroller.Viewport.Width)),
                Math.Clamp(offset.Y - moved.Y, 0, Math.Max(0, Scroller.Extent.Height - Scroller.Viewport.Height)));
            e.Handled = true;
        }

        private void Pan_Wheel(object? sender, PointerWheelEventArgs e)
        {
            e.Handled = true;
            if (_panFrom != null) return;
            if (HasCommandModifier(e.KeyModifiers)) Scroller_PreviewMouseWheel(sender, e);
            else Scroller.Offset -= new Vector(e.Delta.X, e.Delta.Y) * 50;
        }

        // ---- keys ----------------------------------------------------------------------

        /// <summary>+1 / -1 for the shortcuts that move a layer up / down, else 0.</summary>
        private static int LayerStep(KeyEventArgs e)
        {
            if (e.Key == Key.PageUp) return 1;
            if (e.Key == Key.PageDown) return -1;
            // By the character: on Brazilian and other keyboards the brackets are not where the key names say.
            char typed = KeyMap.BaseCharacter(e.Key, e.KeySymbol);
            if (typed == ']') return 1;
            if (typed == '[') return -1;
            if (KeyMap.LayoutHasBrackets) return 0;
            return e.Key == Key.OemCloseBrackets ? 1 : e.Key == Key.OemOpenBrackets ? -1 : 0;
        }

        // ---- toolbar contents ------------------------------------------------------------

        private static double Within(RangeBase slider, double value) => Math.Clamp(value, slider.Minimum, slider.Maximum);

        /// <summary>Shows the style of a layer, without changing what the next drawing will use.</summary>
        private void ShowInToolbar(Annotation a)
        {
            bool was = _suppressPropertyEdit;
            _suppressPropertyEdit = true;
            ThicknessSlider.Value = Within(ThicknessSlider, a.Thickness);
            OpacitySlider.Value = Within(OpacitySlider, Math.Round(a.Opacity * 100));
            DashedToggle.IsChecked = a.Dashed;
            switch (a)
            {
                case TextAnnotation t:
                    FontSlider.Value = Within(FontSlider, t.FontSize);
                    FontFamilyText.Text = t.FontFamilyName;
                    BoldToggle.IsChecked = t.Bold;
                    ItalicToggle.IsChecked = t.Italic;
                    break;
                case ArrowAnnotation arrow: DoubleHeadToggle.IsChecked = arrow.DoubleHead; break;
                case RectangleAnnotation r: FillToggle.IsChecked = r.Filled; break;
                case EllipseAnnotation el: FillToggle.IsChecked = el.Filled; break;
                case StampAnnotation st: CheckStamp(st.Kind); break;
            }
            HighlightSwatch(a.ColorHex);
            _suppressPropertyEdit = was;
        }

        /// <summary>Shows what the next drawing will use.</summary>
        private void ShowDefaultsInToolbar()
        {
            bool was = _suppressPropertyEdit;
            _suppressPropertyEdit = true;
            ThicknessSlider.Value = Within(ThicknessSlider, Surface.CurrentThickness);
            OpacitySlider.Value = Within(OpacitySlider, Math.Round(Surface.CurrentOpacity * 100));
            FontSlider.Value = Within(FontSlider, Surface.CurrentFontSize);
            FontFamilyText.Text = Surface.CurrentFontFamily;
            BoldToggle.IsChecked = Surface.CurrentBold;
            ItalicToggle.IsChecked = Surface.CurrentItalic;
            DashedToggle.IsChecked = Surface.CurrentDashed;
            DoubleHeadToggle.IsChecked = Surface.CurrentDoubleHead;
            FillToggle.IsChecked = Surface.CurrentFilled;
            CheckStamp(Surface.CurrentStamp);
            HighlightSwatch(ColorUtil.ToHex(Surface.Tool == EditorTool.Redact ? Surface.RedactColor : Surface.CurrentColor));
            _suppressPropertyEdit = was;
        }

        private void CheckStamp(string kind)
        {
            foreach (var rb in StampPanel.Children.OfType<RadioButton>()) rb.IsChecked = (string?)rb.Tag == kind;
        }
    }
}
