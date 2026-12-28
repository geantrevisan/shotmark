using System;
using System.Collections.Generic;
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
    /// <summary>
    /// Click-through red frame around the area being recorded. Never appears in the recording: where windows
    /// cannot be left out of the picture, only the sides that fit outside the area are shown.
    /// </summary>
    public sealed class RecordingFrame : Window
    {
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

            double scale = WindowFit.MonitorAt(_area.Center).Scale;
            if (!(scale > 0)) scale = 1;
            int pad = (int)Math.Ceiling(4 * scale);
            var bounds = new PixelRect(_area.X - pad, _area.Y - pad, _area.Width + pad * 2, _area.Height + pad * 2);
            var platform = PlatformServices.Current;
            // A frame that does not fit on the screen would be pushed back into the area by the window manager.
            bool cutOff = !platform.CanExcludeFromCapture && platform.VirtualScreen.Intersect(bounds) != bounds;
            var start = cutOff && Sides(_area, scale) is { Count: > 0 } visible ? visible[0] : bounds;
            Position = start.Position;
            Width = start.Width / scale;
            Height = start.Height / scale;

            Opened += (_, _) =>
            {
                platform.ApplyTraits(this, WindowTraits.ClickThrough | WindowTraits.ExcludeFromCapture);
                if (ActualTransparencyLevel == WindowTransparencyLevel.None || cutOff)
                {
                    // No transparent windows here (e.g. X11 without a compositor): one window would hide
                    // the very area being recorded, so the frame is made of thin opaque windows.
                    UseStrips(Sides(_area, scale));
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

        private readonly List<Window> _strips = new List<Window>();

        internal static bool Overlap(PixelRect a, PixelRect b)
        {
            var i = a.Intersect(b);
            return i.Width > 0 && i.Height > 0;
        }

        /// <summary>False when there is no place for any side of the frame (whole screen, and the system would record it).</summary>
        public static bool CanShow(PixelRect area) =>
            PlatformServices.Current.CanExcludeFromCapture || Sides(area, Math.Max(1, WindowFit.MonitorAt(area.Center).Scale)).Count > 0;

        /// <summary>The frame as thin rectangles just outside the area; only the visible ones when they would be recorded.</summary>
        private static List<PixelRect> Sides(PixelRect area, double scale)
        {
            int gap = (int)Math.Ceiling(scale), t = Math.Max(2, (int)Math.Round(2 * scale)), o = gap + t;
            var sides = new List<PixelRect>
            {
                new PixelRect(area.X - o, area.Y - o, area.Width + 2 * o, t),
                new PixelRect(area.X - o, area.Bottom + gap, area.Width + 2 * o, t),
                new PixelRect(area.X - o, area.Y - o, t, area.Height + 2 * o),
                new PixelRect(area.Right + gap, area.Y - o, t, area.Height + 2 * o),
            };
            var platform = PlatformServices.Current;
            if (!platform.CanExcludeFromCapture)
            {
                var screen = platform.VirtualScreen;
                sides = sides.ConvertAll(r => r.Intersect(screen));
                sides.RemoveAll(r => r.Width < 1 || r.Height < 1 || Overlap(r, area));
            }
            return sides;
        }

        private void UseStrips(List<PixelRect> sides)
        {
            var platform = PlatformServices.Current;
            var red = new SolidColorBrush(Color.FromRgb(0xF0, 0x52, 0x52));
            Content = null;
            if (sides.Count == 0)
            {
                Close();
                return;
            }
            Background = red;
            platform.SetPixelBounds(this, sides[0], topmost: true, activate: false);
            sides.RemoveAt(0);
            foreach (var r in sides)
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

        /// <summary>Beside the area, or inside its top edge when nothing else is left.</summary>
        private void PlaceNearAnchor()
        {
            double scale = RenderScaling > 0 ? RenderScaling : 1;
            // The content's own size: the window may not have been resized to it yet.
            var size = Content is Control c && c.DesiredSize.Width > 0 ? c.DesiredSize : Bounds.Size;
            int w = (int)Math.Ceiling(size.Width * scale), h = (int)Math.Ceiling(size.Height * scale);
            var platform = PlatformServices.Current;
            if (FindSpot(_anchor, new PixelSize(w, h), platform.Monitors, anyMonitor: !platform.CanExcludeFromCapture) is PixelPoint spot)
            {
                Position = spot;
            }
            else
            {
                var screen = WorkAreaFor(_anchor);
                int x = _anchor.X + (_anchor.Width - w) / 2;
                Position = new PixelPoint(Math.Max(screen.X + 4, Math.Min(screen.Right - w - 4, x)), Math.Max(screen.Y, _anchor.Y) + 12);
            }
            Topmost = true;
        }

        /// <summary>
        /// False when a bar over this area would be part of the picture: the system cannot leave it out and
        /// there is no room anywhere else.
        /// </summary>
        public static bool CanShow(PixelRect anchor)
        {
            var platform = PlatformServices.Current;
            if (platform.CanExcludeFromCapture) return true;
            // The size of the recording bar, with some slack for wider fonts.
            double scale = Math.Max(1, WindowFit.MonitorAt(anchor.Center).Scale);
            return FindSpot(anchor, new PixelSize((int)(430 * scale), (int)(60 * scale)), platform.Monitors, anyMonitor: true) != null;
        }

        /// <summary>
        /// Where a window of this size does not cover the area: below it, above it, at its sides, or (when
        /// <paramref name="anyMonitor"/>) on another monitor. Null when there is no such place.
        /// </summary>
        internal static PixelPoint? FindSpot(PixelRect anchor, PixelSize size, IReadOnlyList<MonitorInfo> monitors, bool anyMonitor)
        {
            const int Gap = 12, Edge = 4;
            int w = size.Width, h = size.Height;
            var main = MainMonitor(anchor, monitors);
            var order = new List<PixelRect> { main.WorkArea };
            if (anyMonitor)
            {
                foreach (var m in monitors) if (m.Bounds != main.Bounds) order.Add(m.WorkArea);
            }

            foreach (var screen in order)
            {
                int Clamp(int v, int lo, int hi) => Math.Max(lo, Math.Min(hi, v));
                int x = Clamp(anchor.X + (anchor.Width - w) / 2, screen.X + Edge, screen.Right - w - Edge);
                int y = Clamp(anchor.Y + (anchor.Height - h) / 2, screen.Y + Edge, screen.Bottom - h - Edge);
                foreach (var p in new[]
                {
                    new PixelPoint(x, anchor.Bottom + Gap),
                    new PixelPoint(x, anchor.Y - h - Gap),
                    new PixelPoint(anchor.Right + Gap, y),
                    new PixelPoint(anchor.X - w - Gap, y),
                    // On another monitor: its top centre, wherever the area is.
                    new PixelPoint(screen.X + (screen.Width - w) / 2, screen.Y + Gap),
                })
                {
                    var r = new PixelRect(p, size);
                    if (r.X < screen.X || r.Y < screen.Y || r.Right > screen.Right || r.Bottom > screen.Bottom) continue;
                    if (!RecordingFrame.Overlap(r, anchor)) return p;
                }
            }
            return null;
        }

        /// <summary>Work area of the monitor that shows most of a rectangle (the nearest one when none does).</summary>
        private static PixelRect WorkAreaFor(PixelRect r) => MainMonitor(r, PlatformServices.Current.Monitors).WorkArea;

        private static MonitorInfo MainMonitor(PixelRect r, IReadOnlyList<MonitorInfo> monitors)
        {
            MonitorInfo? best = null;
            long bestArea = 0;
            foreach (var m in monitors)
            {
                var i = m.Bounds.Intersect(r);
                long area = i.Width > 0 && i.Height > 0 ? (long)i.Width * i.Height : 0;
                if (area > bestArea)
                {
                    bestArea = area;
                    best = m;
                }
            }
            return best ?? WindowFit.MonitorAt(r.Center);
        }
    }
}
