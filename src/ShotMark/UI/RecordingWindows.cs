using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using ShotMark.Core;
using ShotMark.Platform;

namespace ShotMark.UI
{
    /// <summary>Click-through red frame around the area being recorded (never appears in the recording).</summary>
    public sealed class RecordingFrame : Window
    {
        private const int Pad = 4;
        private readonly PixelRect _area;

        public RecordingFrame(PixelRect area)
        {
            _area = area;
            // Empty title: the platform backends recognise our own helper windows by it and leave them out of the snap regions.
            Title = "";
            SystemDecorations = SystemDecorations.None;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Background = Brushes.Transparent;
            CanResize = false;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            IsHitTestVisible = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Content = new Rectangle
            {
                Stroke = new SolidColorBrush(Color.FromRgb(0xF0, 0x52, 0x52)),
                StrokeThickness = 2,
                StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 2 },
                Margin = new Thickness(1),
            };

            var bounds = new PixelRect(_area.X - Pad, _area.Y - Pad, _area.Width + Pad * 2, _area.Height + Pad * 2);
            double scale = WindowFit.MonitorAt(_area.Center).Scale;
            if (!(scale > 0)) scale = 1;
            Position = bounds.Position;
            Width = bounds.Width / scale;
            Height = bounds.Height / scale;

            Opened += (_, _) =>
            {
                var platform = PlatformServices.Current;
                platform.ApplyTraits(this, WindowTraits.ClickThrough | WindowTraits.ExcludeFromCapture);
                if (ActualTransparencyLevel == WindowTransparencyLevel.None)
                {
                    // No transparent windows here (e.g. X11 without a compositor): one window would hide
                    // the very area being recorded, so the frame is made of four thin opaque windows.
                    UseStrips(bounds);
                    return;
                }
                platform.SetPixelBounds(this, bounds, topmost: true, activate: false);
            };
            Closed += (_, _) =>
            {
                foreach (var w in _strips) w.Close();
                _strips.Clear();
            };
        }

        private readonly System.Collections.Generic.List<Window> _strips = new System.Collections.Generic.List<Window>();

        private void UseStrips(PixelRect b)
        {
            var platform = PlatformServices.Current;
            var red = new SolidColorBrush(Color.FromRgb(0xF0, 0x52, 0x52));
            int t = Math.Max(2, (int)Math.Round(2 * (RenderScaling > 0 ? RenderScaling : 1)));
            var top = new PixelRect(b.X + 1, b.Y + 1, b.Width - 2, t);
            var others = new[]
            {
                new PixelRect(b.X + 1, b.Bottom - 1 - t, b.Width - 2, t),
                new PixelRect(b.X + 1, b.Y + 1, t, b.Height - 2),
                new PixelRect(b.Right - 1 - t, b.Y + 1, t, b.Height - 2),
            };

            Content = null;
            Background = red;
            platform.SetPixelBounds(this, top, topmost: true, activate: false);
            foreach (var r in others)
            {
                var w = new Window
                {
                    Title = "",
                    SystemDecorations = SystemDecorations.None,
                    Background = red,
                    CanResize = false,
                    Topmost = true,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Focusable = false,
                    IsHitTestVisible = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Position = r.Position,
                    Width = Math.Max(1, r.Width / (RenderScaling > 0 ? RenderScaling : 1)),
                    Height = Math.Max(1, r.Height / (RenderScaling > 0 ? RenderScaling : 1)),
                };
                _strips.Add(w);
                w.Show();
                platform.ApplyTraits(w, WindowTraits.ClickThrough | WindowTraits.ExcludeFromCapture);
                platform.SetPixelBounds(w, r, topmost: true, activate: false);
            }
        }
    }

    /// <summary>
    /// Small floating control bar (recording timer, pause/stop, scrolling progress).
    /// Hidden from captures and draggable.
    /// </summary>
    public sealed class FloatingBar : Window
    {
        private readonly StackPanel _buttons;
        private readonly TextBlock _text;
        private readonly Ellipse _dot;
        private readonly PixelRect _anchor;
        private bool _moved;

        public FloatingBar(PixelRect anchor, string text, bool showDot)
        {
            _anchor = anchor;
            Title = ""; // see RecordingFrame
            SystemDecorations = SystemDecorations.None;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Background = Brushes.Transparent;
            CanResize = false;
            Topmost = true;
            ShowInTaskbar = false;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            FontFamily = Fonts.Resolve("Segoe UI Variable Text, Segoe UI");
            FontSize = 13;

            _dot = new Ellipse
            {
                Width = 10,
                Height = 10,
                Fill = new SolidColorBrush(Color.FromRgb(0xF0, 0x52, 0x52)),
                Margin = new Thickness(4, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = showDot,
            };
            _text = new TextBlock
            {
                Text = text,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                MinWidth = 70,
                FontWeight = FontWeight.SemiBold,
            };
            _buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 0, 0) };

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(_dot);
            row.Children.Add(_text);
            row.Children.Add(_buttons);

            Content = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1F, 0x21, 0x25)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3D, 0x44)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12, 7, 8, 7),
                Child = row,
                Cursor = new Cursor(StandardCursorType.SizeAll),
            };

            // Somewhere sensible until the real size is known.
            Position = new PixelPoint(_anchor.X, _anchor.Bottom + 12);

            Opened += (_, _) =>
            {
                PlatformServices.Current.ApplyTraits(this, WindowTraits.ExcludeFromCapture);
                PlaceNearAnchor();
                // The window gets its final size (to the content) a moment after it opens.
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!_moved) PlaceNearAnchor(); }, Avalonia.Threading.DispatcherPriority.Background);
            };
            PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                if (e.Source is Visual v && (v is Button || v.FindAncestorOfType<Button>() != null)) return;
                _moved = true;
                BeginMoveDrag(e);
            };
        }

        public string Text
        {
            get => _text.Text ?? "";
            set => _text.Text = value;
        }

        public void SetDotVisible(bool on) => _dot.Opacity = on ? 1 : 0.25;

        public Button AddButton(string label, Action onClick, bool danger = false)
        {
            var b = new Button
            {
                Content = label,
                Margin = new Thickness(4, 0, 0, 0),
                Padding = new Thickness(12, 5, 12, 5),
                FontSize = 12.5,
            };
            if (danger && Res.Theme("AccentButton") is { } accent) b.Theme = accent;
            if (danger) b.Background = new SolidColorBrush(Color.FromRgb(0xE5, 0x39, 0x35));
            b.Click += (_, _) => onClick();
            _buttons.Children.Add(b);
            return b;
        }

        /// <summary>Below the area if there is room, otherwise above, otherwise inside the top edge.</summary>
        private void PlaceNearAnchor()
        {
            double scale = RenderScaling > 0 ? RenderScaling : 1;
            // The content's own size: the window may not have been resized to it yet.
            var size = Content is Control c && c.DesiredSize.Width > 0 ? c.DesiredSize : Bounds.Size;
            int w = (int)Math.Ceiling(size.Width * scale), h = (int)Math.Ceiling(size.Height * scale);
            var screen = WorkAreaFor(_anchor);
            int x = _anchor.X + (_anchor.Width - w) / 2;
            int y = _anchor.Bottom + 12;
            if (y + h > screen.Bottom) y = _anchor.Y - h - 12;
            if (y < screen.Y) y = _anchor.Y + 12;
            x = Math.Max(screen.X + 4, Math.Min(screen.Right - w - 4, x));
            Position = new PixelPoint(x, y);
            Topmost = true;
        }

        /// <summary>Work area of the monitor that shows most of a rectangle (the nearest one when none does).</summary>
        private static PixelRect WorkAreaFor(PixelRect r)
        {
            MonitorInfo? best = null;
            long bestArea = 0;
            foreach (var m in PlatformServices.Current.Monitors)
            {
                var i = m.Bounds.Intersect(r);
                long area = i.Width > 0 && i.Height > 0 ? (long)i.Width * i.Height : 0;
                if (area > bestArea)
                {
                    bestArea = area;
                    best = m;
                }
            }
            return (best ?? WindowFit.MonitorAt(r.Center)).WorkArea;
        }
    }
}
