using System;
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
        private const double Frame = 15; // shadow margin + border on each side

        private readonly Bitmap _image;
        private readonly Image _view;
        private double _zoom = 1.0;
        private double _dpiScale = 1.0;

        public PinWindow(Bitmap image, Action<Bitmap>? openInEditor = null)
        {
            _image = image;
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
                Margin = new Thickness(14),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)),
                Background = Brushes.Black,
                Child = _view,
                // WPF's ShadowDepth 3 at the default 315° direction.
                Effect = new DropShadowEffect { BlurRadius = 18, OffsetX = 2.1, OffsetY = 2.1, Opacity = 0.55, Color = Colors.Black },
            };

            var menu = new ContextMenu();
            AddItem(menu, "Copiar imagem", () => PlatformServices.Current.SetClipboardImage(_image));
            if (openInEditor != null) AddItem(menu, "Abrir no editor", () => openInEditor(_image));
            menu.Items.Add(new Separator());
            AddItem(menu, "Tamanho real (100%)", () => SetZoom(1.0));
            AddItem(menu, "Opacidade 100%", () => Opacity = 1.0);
            AddItem(menu, "Opacidade 75%", () => Opacity = 0.75);
            AddItem(menu, "Opacidade 50%", () => Opacity = 0.5);
            menu.Items.Add(new Separator());
            AddItem(menu, "Fechar", Close, new KeyGesture(Key.Escape));
            ContextMenu = menu;

            // Open centred on the mouse. The scale of that monitor is the best guess until the window exists.
            var cursor = PlatformServices.Current.GetCursorPosition();
            _dpiScale = Math.Max(0.5, WindowFit.MonitorAt(cursor).Scale);
            SetZoom(1.0);
            CenterOn(cursor);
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
                    CenterOn(cursor);
                }
            };
        }

        private void CenterOn(PixelPoint p)
        {
            var size = EstimatedSize();
            Position = new PixelPoint(
                (int)Math.Round(p.X - size.Width * _dpiScale / 2),
                (int)Math.Round(p.Y - size.Height * _dpiScale / 2));
        }

        private Size EstimatedSize() =>
            new Size(_image.PixelSize.Width / _dpiScale * _zoom + Frame * 2, _image.PixelSize.Height / _dpiScale * _zoom + Frame * 2);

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
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            if (e.ClickCount == 2)
            {
                Close();
                return;
            }
            try { BeginMoveDrag(e); } catch (InvalidOperationException) { }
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

    /// <summary>Big "3… 2… 1…" before a delayed capture.</summary>
    public static class Countdown
    {
        public static async Task RunAsync(int seconds)
        {
            if (seconds <= 0) return;
            var number = new TextBlock
            {
                FontSize = 72,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            var caption = new TextBlock
            {
                Text = "Capturando em",
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xCB, 0xD0)),
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            var panel = new StackPanel();
            panel.Children.Add(caption);
            panel.Children.Add(number);

            var win = new Window
            {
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
                IsHitTestVisible = false,
                Content = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1F, 0x21, 0x25)),
                    CornerRadius = new CornerRadius(22),
                    Padding = new Thickness(44, 16, 44, 18),
                    Child = panel,
                },
            };
            number.Text = seconds.ToString();
            win.Show();
            for (int i = seconds; i > 0; i--)
            {
                number.Text = i.ToString();
                await Task.Delay(1000);
            }
            win.Close();
            await Task.Delay(220); // let the window disappear before grabbing the screen
        }
    }
}
