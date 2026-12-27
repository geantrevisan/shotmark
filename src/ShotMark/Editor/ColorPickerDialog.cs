using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using ShotMark.Core;
using ShotMark.Platform;
using ShotMark.UI;

namespace ShotMark.Editor
{
    /// <summary>
    /// "Outra cor…": a small colour chooser (saturation/brightness square, hue strip and a hex field).
    /// Stands in for the system colour dialog, which only exists on Windows.
    /// </summary>
    public static class ColorPickerDialog
    {
        /// <summary>The chosen opaque colour, or null when cancelled.</summary>
        public static Task<Color?> ShowAsync(Window? owner, Color initial)
        {
            ToHsv(initial, out double hue, out double sat, out double val);
            bool syncing = false;
            bool valid = true; // the hex field holds a colour

            var square = new SvSquare { Width = 240, Height = 170, Hue = hue, Saturation = sat, Value = val };
            var strip = new HueStrip { Width = 240, Height = 16, Hue = hue, Margin = new Thickness(0, 10, 0, 0) };
            var preview = new Border { Width = 34, Height = 28, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)) };
            var hex = new TextBox { Width = 96, MaxLength = 7, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };

            Color Current() => FromHsv(square.Hue, square.Saturation, square.Value);
            void SetValid(bool ok)
            {
                valid = ok;
                if (ok) hex.ClearValue(TextBox.ForegroundProperty);
                else hex.Foreground = Res.Brush("Danger");
            }
            void Show(bool updateHex)
            {
                var c = Current();
                preview.Background = new ImmutableSolidColorBrush(c);
                if (updateHex)
                {
                    syncing = true;
                    hex.Text = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                    syncing = false;
                    SetValid(true);
                }
            }

            square.Changed += (_, _) => Show(true);
            strip.Changed += (_, _) =>
            {
                square.Hue = strip.Hue;
                square.InvalidateVisual();
                Show(true);
            };
            hex.TextChanged += (_, _) =>
            {
                if (syncing) return;
                string t = (hex.Text ?? "").Trim().TrimStart('#');
                bool ok = uint.TryParse(t, System.Globalization.NumberStyles.HexNumber, null, out uint v) && t.Length == 6;
                SetValid(ok);
                if (!ok) return;
                ToHsv(Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v), out double h, out double s, out double b);
                square.Hue = h; square.Saturation = s; square.Value = b;
                strip.Hue = h;
                square.InvalidateVisual();
                strip.InvalidateVisual();
                Show(false);
            };
            Show(true);

            var ok = new Button { Content = "OK", MinWidth = 80, Margin = new Thickness(0, 0, 8, 0) };
            if (Res.Theme("AccentButton") is { } accent) ok.Theme = accent;
            var cancel = new Button { Content = "Cancelar", MinWidth = 80, Margin = new Thickness(0) };

            var row = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = false };
            var left = new StackPanel { Orientation = Orientation.Horizontal };
            left.Children.Add(preview);
            left.Children.Add(hex);
            row.Children.Add(left);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);

            var root = new StackPanel { Margin = new Thickness(14) };
            root.Children.Add(square);
            root.Children.Add(strip);
            root.Children.Add(row);
            root.Children.Add(buttons);

            if (owner != null && !owner.IsVisible) owner = null;
            var win = new Window
            {
                Title = "Outra cor…",
                Content = root,
                SizeToContent = SizeToContent.WidthAndHeight,
                CanResize = false,
                ShowInTaskbar = false,
                FontSize = 13,
                Icon = AppIcon.Window,
                Background = Res.Brush("PanelBg"),
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            };

            Color? result = null;
            var done = new TaskCompletionSource<Color?>();
            void Accept()
            {
                if (!valid)
                {
                    // Closing now would hand back a colour other than the one typed.
                    hex.Focus();
                    hex.SelectAll();
                    return;
                }
                result = Current();
                win.Close();
            }
            ok.Click += (_, _) => Accept();
            cancel.Click += (_, _) => win.Close();
            // Tunnelling: a focused text box would otherwise use the first Esc to drop its selection.
            win.AddHandler(InputElement.KeyDownEvent, (_, e) =>
            {
                if (e.Key == Key.Escape) { win.Close(); e.Handled = true; }
                else if (e.Key == Key.Enter && !cancel.IsFocused) { Accept(); e.Handled = true; }
            }, RoutingStrategies.Tunnel);
            win.Opened += (_, _) =>
            {
                PlatformServices.Current.ApplyTraits(win, WindowTraits.DarkTitleBar);
                // Something inside must hold the focus, or Enter/Esc would go to the editor behind.
                win.Activate();
                hex.Focus();
                hex.SelectAll();
            };
            win.Closed += (_, _) => done.TrySetResult(result);

            if (owner != null) _ = win.ShowDialog(owner);
            else win.Show();
            return done.Task;
        }

        internal static Color FromHsv(double h, double s, double v)
        {
            h = ((h % 360) + 360) % 360;
            double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
            double r, g, b;
            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }
            return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
        }

        internal static void ToHsv(Color color, out double h, out double s, out double v)
        {
            double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
            h = 0;
            if (d > 0)
            {
                if (max == r) h = 60 * (((g - b) / d) % 6);
                else if (max == g) h = 60 * ((b - r) / d + 2);
                else h = 60 * ((r - g) / d + 4);
                if (h < 0) h += 360;
            }
            s = max <= 0 ? 0 : d / max;
            v = max;
        }

        /// <summary>Saturation (x) and brightness (y) for the current hue.</summary>
        private sealed class SvSquare : Control
        {
            public double Hue, Saturation, Value;
            public event EventHandler? Changed;

            public SvSquare()
            {
                Cursor = new Cursor(StandardCursorType.Cross);
                ClipToBounds = true;
            }

            public override void Render(DrawingContext dc)
            {
                var r = new Rect(Bounds.Size);
                var across = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                    GradientStops = { new GradientStop(Colors.White, 0), new GradientStop(FromHsv(Hue, 1, 1), 1) },
                };
                var down = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                    GradientStops = { new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Colors.Black, 1) },
                };
                dc.DrawRectangle(across, null, r, 6, 6);
                dc.DrawRectangle(down, null, r, 6, 6);
                var p = new Point(Saturation * r.Width, (1 - Value) * r.Height);
                dc.DrawEllipse(null, new ImmutablePen(Brushes.Black, 1), p, 7, 7);
                dc.DrawEllipse(null, new ImmutablePen(Brushes.White, 2), p, 6, 6);
            }

            private void Pick(PointerEventArgs e)
            {
                var p = e.GetPosition(this);
                Saturation = Math.Clamp(p.X / Math.Max(1, Bounds.Width), 0, 1);
                Value = 1 - Math.Clamp(p.Y / Math.Max(1, Bounds.Height), 0, 1);
                InvalidateVisual();
                Changed?.Invoke(this, EventArgs.Empty);
            }

            protected override void OnPointerPressed(PointerPressedEventArgs e)
            {
                base.OnPointerPressed(e);
                e.Pointer.Capture(this);
                Pick(e);
            }

            protected override void OnPointerMoved(PointerEventArgs e)
            {
                base.OnPointerMoved(e);
                if (ReferenceEquals(e.Pointer.Captured, this) && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) Pick(e);
            }

            protected override void OnPointerReleased(PointerReleasedEventArgs e)
            {
                base.OnPointerReleased(e);
                e.Pointer.Capture(null);
            }
        }

        private sealed class HueStrip : Control
        {
            public double Hue;
            public event EventHandler? Changed;

            public HueStrip()
            {
                Cursor = new Cursor(StandardCursorType.Hand);
            }

            public override void Render(DrawingContext dc)
            {
                var r = new Rect(Bounds.Size);
                var brush = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                };
                for (int i = 0; i <= 6; i++) brush.GradientStops.Add(new GradientStop(FromHsv(i * 60, 1, 1), i / 6.0));
                dc.DrawRectangle(brush, null, r, 5, 5);
                double x = Math.Clamp(Hue / 360.0, 0, 1) * r.Width;
                dc.DrawRectangle(null, new ImmutablePen(Brushes.Black, 1), new Rect(x - 3.5, -0.5, 7, r.Height + 1), 2, 2);
                dc.DrawRectangle(null, new ImmutablePen(Brushes.White, 2), new Rect(x - 2.5, 0.5, 5, r.Height - 1), 2, 2);
            }

            private void Pick(PointerEventArgs e)
            {
                Hue = Math.Clamp(e.GetPosition(this).X / Math.Max(1, Bounds.Width), 0, 1) * 360;
                if (Hue >= 360) Hue = 359.99;
                InvalidateVisual();
                Changed?.Invoke(this, EventArgs.Empty);
            }

            protected override void OnPointerPressed(PointerPressedEventArgs e)
            {
                base.OnPointerPressed(e);
                e.Pointer.Capture(this);
                Pick(e);
            }

            protected override void OnPointerMoved(PointerEventArgs e)
            {
                base.OnPointerMoved(e);
                if (ReferenceEquals(e.Pointer.Captured, this) && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) Pick(e);
            }

            protected override void OnPointerReleased(PointerReleasedEventArgs e)
            {
                base.OnPointerReleased(e);
                e.Pointer.Capture(null);
            }
        }
    }
}
