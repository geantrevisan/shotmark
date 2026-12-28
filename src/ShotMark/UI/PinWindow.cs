using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ShotMark.Platform;

namespace ShotMark.UI
{
    /// <summary>
    /// Floats an image above every window ("pin to screen"). Drag to move, wheel to zoom,
    /// double-click or Esc to close, right-click for options.
    /// </summary>
    public sealed class PinWindow : Window
    {
        private const double ShadowMargin = 14, Edge = 1; // around the image, on each side
        private readonly PixelRect? _source;
        private bool _closeOnRelease;
        private PointerPressedEventArgs? _press;

        private readonly Bitmap _image;
        private readonly Image _view;
        private double _zoom = 1.0;
        private double _dpiScale = 1.0;

        /// <param name="source">Where the image was captured, in screen pixels: it opens exactly on top of it. Without it, at the mouse.</param>
        public PinWindow(Bitmap image, Action? openInEditor = null, PixelRect? source = null)
        {
            _image = image;
            _source = source;
            Title = "ShotMark — fixado na tela";
            Icon = AppIcon.Window;
            SystemDecorations = SystemDecorations.None;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Background = Brushes.Transparent;
            CanResize = false;
            Topmost = true;
            ShowInTaskbar = false;
            SizeToContent = SizeToContent.WidthAndHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Cursor = new Cursor(StandardCursorType.SizeAll);

            _view = new Image { Source = image, Stretch = Stretch.Fill };
            RenderOptions.SetBitmapInterpolationMode(_view, BitmapInterpolationMode.HighQuality);
            Content = new Border
            {
                Margin = new Thickness(ShadowMargin),
                BorderThickness = new Thickness(Edge),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)),
                Background = Brushes.Black,
                Child = _view,
                // WPF's ShadowDepth 3 at the default 315° direction.
                Effect = new DropShadowEffect { BlurRadius = 18, OffsetX = 2.1, OffsetY = 2.1, Opacity = 0.55, Color = Colors.Black },
            };

            var menu = new ContextMenu();
            AddItem(menu, "Copiar imagem", () => PlatformServices.Current.SetClipboardImage(_image));
            if (openInEditor != null) AddItem(menu, "Abrir no editor", openInEditor);
            menu.Items.Add(new Separator());
            AddItem(menu, "Tamanho real (100%)", () => SetZoom(1.0));
            AddItem(menu, "Opacidade 100%", () => Opacity = 1.0);
            AddItem(menu, "Opacidade 75%", () => Opacity = 0.75);
            AddItem(menu, "Opacidade 50%", () => Opacity = 0.5);
            menu.Items.Add(new Separator());
            AddItem(menu, "Fechar", Close, new KeyGesture(Key.Escape));
            ContextMenu = menu;

            // The scale of that monitor is the best guess until the window exists.
            var cursor = PlatformServices.Current.GetCursorPosition();
            _dpiScale = Math.Max(0.5, WindowFit.MonitorAt(source?.Center ?? cursor).Scale);
            SetZoom(1.0);
            Place(cursor);
            // Keys only arrive here when something of this window has the focus.
            Focusable = true;
            Activated += (_, _) => Focus();
            Opened += (_, _) =>
            {
                Focus();
                double real = RenderScaling;
                if (real > 0 && Math.Abs(real - _dpiScale) > 0.001)
                {
                    _dpiScale = real;
                    SetZoom(1.0);
                }
                Place(cursor);
                // The overlay that opened it is gone and the window manager may have chosen another program: Esc must work.
                PlatformServices.Current.ForceForeground(this);
            };
        }

        /// <summary>
        /// Over the place it was captured from, or centred on the mouse. Only the image counts for staying on
        /// the monitor: the shadow around it may fall outside.
        /// </summary>
        private void Place(PixelPoint cursor)
        {
            int w = _image.PixelSize.Width, h = _image.PixelSize.Height;
            PixelPoint at;
            if (_source is PixelRect s)
            {
                at = s.Position;
            }
            else
            {
                var work = WindowFit.MonitorAt(cursor).WorkArea;
                at = new PixelPoint(
                    Math.Max(work.X, Math.Min(cursor.X - w / 2, work.Right - w)),
                    Math.Max(work.Y, Math.Min(cursor.Y - h / 2, work.Bottom - h)));
            }
            // Each part of the frame is rounded to whole pixels by the layout (it matters at 125 % or 150 %).
            int frame = (int)Math.Round(ShadowMargin * _dpiScale) + (int)Math.Round(Edge * _dpiScale);
            Position = new PixelPoint(at.X - frame, at.Y - frame);
        }

        private static void AddItem(ContextMenu menu, string header, Action action, KeyGesture? gesture = null)
        {
            var item = new MenuItem { Header = header, InputGesture = gesture };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        private void SetZoom(double zoom)
        {
            _zoom = Math.Max(0.1, Math.Min(5.0, zoom));
            // 1 image pixel = 1 physical screen pixel at 100%.
            _view.Width = _image.PixelSize.Width / _dpiScale * _zoom;
            _view.Height = _image.PixelSize.Height / _dpiScale * _zoom;
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            _closeOnRelease = false; // the release of an earlier double click may never have come
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            if (e.ClickCount == 2)
            {
                // Closes on the release: on X11, a window that goes away with the button down takes the next click with it.
                _closeOnRelease = true;
                e.Pointer.Capture(this);
                return;
            }
            _press = e;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            if (_press == null) return;
            // Only once the mouse really moves: handing the first click of a double click to the window manager
            // would swallow the second one (X11).
            var d = e.GetPosition(this) - _press.GetPosition(this);
            if (Math.Abs(d.X) < 3 && Math.Abs(d.Y) < 3) return;
            var press = _press;
            _press = null;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            try { BeginMoveDrag(press); } catch (InvalidOperationException) { }
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            _press = null;
            if (!_closeOnRelease || e.InitialPressMouseButton != MouseButton.Left) return;
            e.Pointer.Capture(null);
            Close();
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            if (e.Delta.Y == 0) return;
            SetZoom(_zoom * (e.Delta.Y > 0 ? 1.1 : 1 / 1.1));
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Key == Key.Escape) Close();
            else if (e.Key == Key.C && (e.KeyModifiers == KeyModifiers.Control || e.KeyModifiers == KeyModifiers.Meta))
            {
                PlatformServices.Current.SetClipboardImage(_image);
            }
        }
    }

    /// <summary>Big "3… 2… 1…" before a delayed capture or a recording. A click on it, or Esc, cancels.</summary>
    public static class Countdown
    {
        private const uint VkEscape = 0x1B;

        /// <param name="caption">"Capturando em", "Gravando em"…</param>
        /// <returns>False when it was cancelled, by the user or through <paramref name="cancel"/>.</returns>
        public static async Task<bool> RunAsync(int seconds, string caption, CancellationToken cancel = default)
        {
            if (seconds <= 0) return !cancel.IsCancellationRequested;
            var muted = new SolidColorBrush(Color.FromRgb(0xC8, 0xCB, 0xD0));
            var number = new TextBlock
            {
                Text = seconds.ToString(),
                FontSize = 72,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = caption, FontSize = 13, Foreground = muted, HorizontalAlignment = HorizontalAlignment.Center });
            panel.Children.Add(number);

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            // The window has no keyboard focus (the user is getting another program ready): Esc is a hotkey for these seconds.
            using var keys = PlatformServices.Current.CreateHotkeys();
            // A key press or a click may still be on its way when the countdown is already over.
            void Abort()
            {
                try { stop.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            bool esc = keys.Register(0, VkEscape, Abort);
            panel.Children.Add(new TextBlock
            {
                Text = esc ? "Esc ou clique para cancelar" : "Clique para cancelar",
                FontSize = 11.5,
                Foreground = muted,
                Opacity = 0.8,
                HorizontalAlignment = HorizontalAlignment.Center,
            });

            var win = new Window
            {
                // Empty title: the platform backends recognise our own helper windows by it and leave them out of the snap regions.
                Title = "",
                SystemDecorations = SystemDecorations.None,
                TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
                Background = Brushes.Transparent,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                CanResize = false,
                Focusable = false,
                SizeToContent = SizeToContent.WidthAndHeight,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Cursor = new Cursor(StandardCursorType.Hand),
                Content = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1F, 0x21, 0x25)),
                    CornerRadius = new CornerRadius(22),
                    Padding = new Thickness(44, 16, 44, 18),
                    Child = panel,
                },
            };
            win.PointerReleased += (_, _) => Abort();
            // Alt+F4 and the like also mean "no".
            win.Closed += (_, _) => Abort();
            win.NeverTakeFocus();
            win.Show();
            bool completed = true;
            try
            {
                for (int i = seconds; i > 0; i--)
                {
                    number.Text = i.ToString();
                    await Task.Delay(1000, stop.Token);
                }
            }
            catch (OperationCanceledException)
            {
                completed = false;
            }
            win.Close();
            if (completed) await Task.Delay(220); // let the window disappear before grabbing the screen
            return completed;
        }
    }
}
