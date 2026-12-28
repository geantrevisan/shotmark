using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ShotMark.Core;
using ShotMark.Platform;
using ShotMark.Services;

namespace ShotMark.UI
{
    /// <summary>What the card shown after a capture offers. <see cref="WriteFile"/> runs on a worker thread.</summary>
    public sealed record CaptureCard(Bitmap Image, string Title, string Text, Action Edit, Action Save, Action Pin, Action CopyText, Func<string> WriteFile);

    /// <summary>
    /// The application's notification: a small dark card in the corner of the primary monitor
    /// (bottom-right; top-right on macOS) that goes away by itself. It never takes the focus, is
    /// left out of captures, stays while the mouse is over it, and a new one replaces the one on screen.
    /// </summary>
    public static class Toast
    {
        private static ToastWindow? _current;

        /// <param name="warning">Stays longer and is marked in orange.</param>
        /// <param name="onClick">Runs once when the user clicks the notification (not its × button).</param>
        public static void Show(string text, bool warning = false, Action? onClick = null, string title = "ShotMark") =>
            Show(() => new ToastWindow(title, text ?? "", warning, onClick, null));

        /// <summary>The notification of a new capture: its picture, to drag into another program, and what to do with it.</summary>
        public static void ShowCapture(CaptureCard card) =>
            Show(() => new ToastWindow(card.Title, card.Text, false, card.Edit, card));

        private static void Show(Func<ToastWindow> create)
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(() => Show(create));
                return;
            }
            try
            {
                var previous = _current;
                _current = null;
                previous?.Dismiss(fade: false);

                var toast = create();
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

        /// <summary>Closes the notification on screen (before taking a capture). UI thread only; false when there was none.</summary>
        public static bool Hide()
        {
            var previous = _current;
            _current = null;
            previous?.Dismiss(fade: false);
            return previous != null;
        }

        private sealed class ToastWindow : Window
        {
            private const int EdgeMargin = 16;
            private readonly DispatcherTimer _life;
            private readonly DispatcherTimer _fade;
            private Action? _onClick;
            private double _fadeStep;
            private bool _closing;
            private bool _dragging;

            public ToastWindow(string title, string text, bool warning, Action? onClick, CaptureCard? capture)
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

                Control icon = capture != null ? Thumbnail(capture) : new Image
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
                var texts = new StackPanel { Width = capture != null ? 172 : 250 };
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

                Control body = row;
                if (capture != null)
                {
                    var buttons = new UniformGrid { Rows = 1, Margin = new Thickness(-4, 10, -2, -3) };
                    buttons.Children.Add(CardButton("Editar", Icons.Pen, "Abrir no editor", capture.Edit));
                    buttons.Children.Add(CardButton("Salvar", Icons.Save, "Salvar em um arquivo", capture.Save));
                    buttons.Children.Add(CardButton("Fixar", Icons.Pin, "Fixar na tela, por cima das outras janelas", capture.Pin));
                    buttons.Children.Add(CardButton("Texto", Icons.Ocr, "Reconhecer e copiar o texto da imagem", capture.CopyText));
                    var stack = new StackPanel();
                    stack.Children.Add(row);
                    stack.Children.Add(buttons);
                    body = stack;
                }

                var card = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xF7, 0x1F, 0x21, 0x25)),
                    BorderBrush = new SolidColorBrush(warning ? Color.FromRgb(0xFB, 0x8C, 0x00) : Color.FromRgb(0x3A, 0x3D, 0x44)),
                    BorderThickness = warning ? new Thickness(3, 1, 1, 1) : new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(14, 12, 12, 13),
                    Child = body,
                    Cursor = onClick != null ? new Cursor(StandardCursorType.Hand) : null,
                };
                Content = card;

                card.PointerReleased += (_, e) =>
                {
                    if (e.InitialPressMouseButton != MouseButton.Left) return;
                    if (e.Source is Visual v && (v is Button || v.FindAncestorOfType<Button>() != null)) return;
                    if (_dragging) return;
                    Run(_onClick);
                };

                _life = new DispatcherTimer { Interval = TimeSpan.FromSeconds(warning ? 8 : capture != null ? 7 : 4) };
                _life.Tick += (_, _) => Dismiss(fade: true);
                PointerEntered += (_, _) => Hold();
                PointerExited += (_, _) => Release();
                _fade = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _fade.Tick += (_, _) => FadeTick();

                this.NeverTakeFocus();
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

            /// <summary>Closes the notification and then does what was asked, once.</summary>
            private void Run(Action? action)
            {
                _onClick = null;
                Dismiss(fade: false);
                if (action == null) return;
                // After this event has ended: the action may open windows, and the mouse still belongs to this one.
                Dispatcher.UIThread.Post(() =>
                {
                    try { action(); }
                    catch (Exception ex) { Log.Error("Notificação (clique)", ex); }
                });
            }

            private Button CardButton(string label, Geometry icon, string tip, Action action)
            {
                var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                content.Children.Add(new Icon { Data = icon, Size = 14 });
                content.Children.Add(new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
                var button = new Button { Content = content, Padding = new Thickness(4, 6), Margin = new Thickness(2, 0), Focusable = false };
                ToolTip.SetTip(button, tip);
                button.Click += (_, _) => Run(action);
                return button;
            }

            /// <summary>The picture of the capture. A click opens it like the rest of the card; dragging takes the PNG file along.</summary>
            private Control Thumbnail(CaptureCard capture)
            {
                var picture = new Border
                {
                    Width = 104,
                    Height = 70,
                    Margin = new Thickness(0, 1, 12, 0),
                    CornerRadius = new CornerRadius(5),
                    ClipToBounds = true,
                    Background = new SolidColorBrush(Color.FromRgb(0x11, 0x12, 0x14)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3D, 0x44)),
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Top,
                    Child = new Image
                    {
                        Source = ImageUtil.Thumbnail(capture.Image, 320), // sharp up to 300 % scaling
                        Stretch = Stretch.Uniform,
                        StretchDirection = StretchDirection.DownOnly,
                    },
                };
                ToolTip.SetTip(picture, "Arraste para outro programa, ou clique para editar");
                ToolTip.SetPlacement(picture, PlacementMode.Top); // below, it would hide the buttons

                Point? start = null;
                Task<string>? file = null;
                picture.PointerPressed += (_, e) =>
                {
                    if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
                    start = e.GetPosition(this);
                    file ??= Task.Run(capture.WriteFile); // ready by the time the mouse has moved
                };
                picture.PointerReleased += (_, _) => start = null;
                picture.PointerMoved += async (_, e) =>
                {
                    if (start is not Point from || _dragging || file == null || !file.IsCompleted) return;
                    var p = e.GetPosition(this);
                    if (Math.Abs(p.X - from.X) < 4 && Math.Abs(p.Y - from.Y) < 4) return;
                    start = null;
                    _dragging = true;
                    ToolTip.SetIsOpen(picture, false);
                    var cursor = picture.Cursor;
                    picture.Cursor = new Cursor(StandardCursorType.DragCopy);
                    bool taken = false;
                    try
                    {
                        taken = await FileDrag.RunAsync(e, this, await file);
                    }
                    catch (Exception ex)
                    {
                        file = null; // e.g. disk full: the next attempt writes it again
                        Log.Error("Arrastar captura", ex);
                    }
                    picture.Cursor = cursor;
                    if (taken) Dismiss(fade: true);
                    else if (!IsPointerOver) _life.Start();
                    // The release of the button may still be on its way here: it is not a click.
                    DispatcherTimer.RunOnce(() => _dragging = false, TimeSpan.FromMilliseconds(150));
                };
                return picture;
            }

            /// <summary>The mouse is on the notification: it stays, even if it was already fading away.</summary>
            private void Hold()
            {
                if (_closing && !_fade.IsEnabled) return;
                _closing = false;
                _life.Stop();
                _fadeStep = 0.12;
                _fade.Start();
            }

            /// <summary>The mouse left: the time starts again.</summary>
            private void Release()
            {
                if (_closing || _dragging) return;
                _life.Stop();
                _life.Start();
            }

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
