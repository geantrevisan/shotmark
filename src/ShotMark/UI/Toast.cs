using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ShotMark.Core;
using ShotMark.Platform;
using ShotMark.Services;

namespace ShotMark.UI
{
    /// <summary>
    /// The application's notification: a small dark card in the corner of the primary monitor
    /// (bottom-right; top-right on macOS) that goes away by itself. It never takes the focus, is
    /// left out of captures, and a new one replaces the one on screen.
    /// </summary>
    public static class Toast
    {
        private static ToastWindow? _current;

        /// <param name="warning">Stays longer and is marked in orange.</param>
        /// <param name="onClick">Runs once when the user clicks the notification (not its × button).</param>
        public static void Show(string text, bool warning = false, Action? onClick = null, string title = "ShotMark")
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => Show(text, warning, onClick, title));
                return;
            }
            try
            {
                var previous = _current;
                _current = null;
                previous?.Dismiss(fade: false);

                var toast = new ToastWindow(title, text ?? "", warning, onClick);
                toast.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_current, toast)) _current = null;
                };
                _current = toast;
                toast.Show();
            }
            catch (Exception ex)
            {
                Log.Error("Notificação", ex);
            }
        }

        /// <summary>Closes the notification on screen, if any (e.g. before taking a capture).</summary>
        public static void Hide()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(Hide);
                return;
            }
            var previous = _current;
            _current = null;
            previous?.Dismiss(fade: false);
        }

        private sealed class ToastWindow : Window
        {
            private const int EdgeMargin = 16;
            private readonly DispatcherTimer _life;
            private readonly DispatcherTimer _fade;
            private Action? _onClick;
            private double _fadeStep;
            private bool _closing;

            public ToastWindow(string title, string text, bool warning, Action? onClick)
            {
                _onClick = onClick;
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
                SizeToContent = SizeToContent.WidthAndHeight;
                WindowStartupLocation = WindowStartupLocation.Manual;
                FontFamily = Fonts.Resolve("Segoe UI Variable Text, Segoe UI");
                FontSize = 13;
                Opacity = 0;

                var icon = new Image
                {
                    Source = AppIcon.Bitmap(64),
                    Width = 28,
                    Height = 28,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 1, 12, 0),
                };
                var titleText = new TextBlock
                {
                    Text = title,
                    Foreground = Brushes.White,
                    FontWeight = FontWeight.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                var bodyText = new TextBlock
                {
                    Text = text,
                    Foreground = Res.Brush("Fg"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0),
                    FontSize = 12.5,
                    LineHeight = 17,
                    MaxLines = 6,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                var texts = new StackPanel { Width = 250 };
                texts.Children.Add(titleText);
                texts.Children.Add(bodyText);

                var close = new Button
                {
                    Content = new Icon { Data = CloseGlyph, Size = 12, Foreground = Res.Brush("FgMuted") },
                    Width = 24,
                    Height = 24,
                    Padding = new Thickness(0),
                    Margin = new Thickness(8, -2, -4, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                    Focusable = false,
                };
                if (Res.Theme("FlatButton") is { } flat) close.Theme = flat;
                ToolTip.SetTip(close, "Fechar");
                close.Click += (_, _) => Dismiss(fade: false);

                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(icon);
                row.Children.Add(texts);
                row.Children.Add(close);

                var card = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xF7, 0x1F, 0x21, 0x25)),
                    BorderBrush = new SolidColorBrush(warning ? Color.FromRgb(0xFB, 0x8C, 0x00) : Color.FromRgb(0x3A, 0x3D, 0x44)),
                    BorderThickness = warning ? new Thickness(3, 1, 1, 1) : new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(14, 12, 12, 13),
                    Child = row,
                    Cursor = onClick != null ? new Cursor(StandardCursorType.Hand) : null,
                };
                Content = card;

                card.PointerReleased += (_, e) =>
                {
                    if (e.InitialPressMouseButton != MouseButton.Left) return;
                    if (e.Source is Visual v && (v is Button || v.FindAncestorOfType<Button>() != null)) return;
                    var action = _onClick;
                    _onClick = null;
                    Dismiss(fade: false);
                    if (action == null) return;
                    try { action(); }
                    catch (Exception ex) { Log.Error("Notificação (clique)", ex); }
                };

                _life = new DispatcherTimer { Interval = TimeSpan.FromSeconds(warning ? 8 : 4) };
                _life.Tick += (_, _) => Dismiss(fade: true);
                _fade = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _fade.Tick += (_, _) => FadeTick();

                Place(estimate: true);
                Opened += (_, _) =>
                {
                    PlatformServices.Current.ApplyTraits(this, WindowTraits.ExcludeFromCapture);
                    Place(estimate: false);
                    _fadeStep = 0.12;
                    _fade.Start();
                    _life.Start();
                };
                // The text can wrap differently once the real scaling is known.
                SizeChanged += (_, _) => { if (IsVisible) Place(estimate: false); };
                Closed += (_, _) =>
                {
                    _life.Stop();
                    _fade.Stop();
                    _onClick = null;
                };
            }

            private static readonly Geometry CloseGlyph = StreamGeometry.Parse("M6,6 L18,18 M18,6 L6,18");

            /// <summary>Closes the notification without running its click action.</summary>
            public void Dismiss(bool fade)
            {
                if (_closing && fade) return;
                _closing = true;
                _life.Stop();
                if (fade && IsVisible)
                {
                    _fadeStep = -0.1;
                    _fade.Start();
                    return;
                }
                _fade.Stop();
                try { Close(); }
                catch (Exception) { /* already closed */ }
            }

            private void FadeTick()
            {
                double o = Math.Max(0, Math.Min(1, Opacity + _fadeStep));
                Opacity = o;
                if (_fadeStep > 0 && o >= 1) _fade.Stop();
                else if (_fadeStep < 0 && o <= 0)
                {
                    _fade.Stop();
                    try { Close(); }
                    catch (Exception) { /* already closed */ }
                }
            }

            /// <summary>Corner of the primary monitor's work area, in physical pixels.</summary>
            private void Place(bool estimate)
            {
                MonitorInfo monitor = default;
                bool found = false;
                var monitors = PlatformServices.Current.Monitors;
                foreach (var m in monitors)
                {
                    if (!m.IsPrimary) continue;
                    monitor = m;
                    found = true;
                    break;
                }
                if (!found)
                {
                    if (monitors.Count == 0) return;
                    monitor = monitors[0];
                }

                double scale = estimate ? monitor.Scale : RenderScaling;
                if (!(scale > 0)) scale = 1;
                double wDip = estimate ? 340 : Bounds.Width, hDip = estimate ? 80 : Bounds.Height;
                int w = (int)Math.Ceiling(wDip * scale), h = (int)Math.Ceiling(hDip * scale);
                int margin = (int)Math.Round(EdgeMargin * scale);
                var work = monitor.WorkArea;
                int x = work.Right - w - margin;
                int y = OperatingSystem.IsMacOS() ? work.Y + margin : work.Bottom - h - margin;
                var p = new PixelPoint(Math.Max(work.X, x), Math.Max(work.Y, y));
                if (Position != p) Position = p;
            }
        }
    }
}
