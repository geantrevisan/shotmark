using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace ShotMark.UI
{
    public enum MessageBoxButtons
    {
        Ok,
        OkCancel,
        YesNo,
        YesNoCancel,
    }

    public enum MessageBoxResult
    {
        None,
        Ok,
        Cancel,
        Yes,
        No,
    }

    public enum MessageBoxIcon
    {
        None,
        Information,
        Warning,
        Error,
        Question,
    }

    /// <summary>
    /// Dark themed message dialog. Modal over <c>owner</c> when there is one, otherwise an ordinary
    /// topmost window. Enter chooses the first button, Esc (or closing the window) the last one.
    /// </summary>
    public static class MessageBox
    {
        public static Task<MessageBoxResult> ShowAsync(Window? owner, string text, string title = "ShotMark",
            MessageBoxButtons buttons = MessageBoxButtons.Ok, MessageBoxIcon icon = MessageBoxIcon.None)
        {
            var result = MessageBoxResult.None;
            // What Esc and the window's close button mean.
            var dismiss = buttons switch
            {
                MessageBoxButtons.Ok => MessageBoxResult.Ok,
                MessageBoxButtons.YesNo => MessageBoxResult.No,
                _ => MessageBoxResult.Cancel,
            };

            // A hidden or closed owner cannot host a dialog.
            if (owner != null && !owner.IsVisible) owner = null;

            var window = new Window
            {
                Title = title,
                Icon = AppIcon.Window,
                SizeToContent = SizeToContent.WidthAndHeight,
                CanResize = false,
                ShowInTaskbar = owner == null,
                Topmost = owner == null || owner.Topmost,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                Background = Res.Brush("PanelBg", new ImmutableSolidColorBrush(Color.FromRgb(0x1F, 0x21, 0x25))),
                Foreground = Res.Brush("Fg"),
                FontSize = 13,
                MinWidth = 320,
                MaxWidth = 560,
            };

            var message = new SelectableTextBlock
            {
                Text = text ?? "",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 440,
                LineHeight = 19,
                VerticalAlignment = VerticalAlignment.Center,
                SelectionBrush = Res.Brush("Accent"),
            };

            var body = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(22, 20, 22, 18), Spacing = 14 };
            if (icon != MessageBoxIcon.None) body.Children.Add(new Glyph(icon) { VerticalAlignment = VerticalAlignment.Top });
            body.Children.Add(message);

            var buttonRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(16, 12, 16, 12),
                Spacing = 4,
            };

            Button? first = null;
            void Add(string caption, MessageBoxResult value, bool primary)
            {
                var b = new Button { Content = caption, MinWidth = 86, Padding = new Thickness(16, 7, 16, 7) };
                b.HorizontalContentAlignment = HorizontalAlignment.Center;
                if (primary)
                {
                    if (Res.Theme("AccentButton") is { } accent) b.Theme = accent;
                    b.IsDefault = true;
                    first = b;
                }
                b.Click += (_, _) =>
                {
                    result = value;
                    window.Close();
                };
                buttonRow.Children.Add(b);
            }

            switch (buttons)
            {
                case MessageBoxButtons.OkCancel:
                    Add("OK", MessageBoxResult.Ok, true);
                    Add("Cancelar", MessageBoxResult.Cancel, false);
                    break;
                case MessageBoxButtons.YesNo:
                    Add("Sim", MessageBoxResult.Yes, true);
                    Add("Não", MessageBoxResult.No, false);
                    break;
                case MessageBoxButtons.YesNoCancel:
                    Add("Sim", MessageBoxResult.Yes, true);
                    Add("Não", MessageBoxResult.No, false);
                    Add("Cancelar", MessageBoxResult.Cancel, false);
                    break;
                default:
                    Add("OK", MessageBoxResult.Ok, true);
                    break;
            }

            var footer = new Border
            {
                Background = Res.Brush("WindowBg", new ImmutableSolidColorBrush(Color.FromRgb(0x17, 0x18, 0x1B))),
                BorderBrush = Res.Brush("LineBrush", new ImmutableSolidColorBrush(Color.FromRgb(0x2E, 0x30, 0x36))),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Child = buttonRow,
            };

            var root = new DockPanel();
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);
            root.Children.Add(body);
            window.Content = root;

            window.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    result = dismiss;
                    window.Close();
                }
                else if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control && string.IsNullOrEmpty(message.SelectedText))
                {
                    // Like the system message box: Ctrl+C copies the whole message.
                    e.Handled = true;
                    _ = ShotMark.Services.TextClipboard.SetAsync(window, text ?? "");
                }
            };
            window.Opened += (_, _) =>
            {
                // Some window managers leave the keyboard on the owner of a modal dialog.
                if (owner != null) window.Activate();
                first?.Focus();
            };

            var done = new TaskCompletionSource<MessageBoxResult>();
            window.Closed += (_, _) => done.TrySetResult(result == MessageBoxResult.None ? dismiss : result);

            if (owner != null)
            {
                _ = window.ShowDialog(owner);
            }
            else
            {
                window.Show();
                window.Activate();
            }
            return done.Task;
        }

        /// <summary>Shorthand for an error message with an OK button.</summary>
        public static Task ShowErrorAsync(Window? owner, string text, string title = "ShotMark") =>
            ShowAsync(owner, text, title, MessageBoxButtons.Ok, MessageBoxIcon.Error);

        /// <summary>The application's main window when it is open (a convenient owner).</summary>
        public static Window? ActiveWindow
        {
            get
            {
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                {
                    foreach (var w in desktop.Windows)
                    {
                        if (w.IsActive && w.IsVisible) return w;
                    }
                }
                return null;
            }
        }

        /// <summary>The round symbol on the left of the message.</summary>
        private sealed class Glyph : Control
        {
            private readonly MessageBoxIcon _icon;

            public Glyph(MessageBoxIcon icon)
            {
                _icon = icon;
                Width = 34;
                Height = 34;
            }

            public override void Render(DrawingContext dc)
            {
                var color = _icon switch
                {
                    MessageBoxIcon.Warning => Color.FromRgb(0xF5, 0xB0, 0x0B),
                    MessageBoxIcon.Error => Color.FromRgb(0xF0, 0x52, 0x52),
                    _ => Color.FromRgb(0x3B, 0x82, 0xF6),
                };
                var center = new Point(17, 17);
                dc.DrawEllipse(new ImmutableSolidColorBrush(color), null, center, 16, 16);

                var ink = _icon == MessageBoxIcon.Warning ? Color.FromRgb(0x1F, 0x21, 0x25) : Colors.White;
                var pen = new ImmutablePen(new ImmutableSolidColorBrush(ink), 2.6, null, PenLineCap.Round, PenLineJoin.Round);
                var dot = new ImmutableSolidColorBrush(ink);
                switch (_icon)
                {
                    case MessageBoxIcon.Error:
                        dc.DrawLine(pen, new Point(11.5, 11.5), new Point(22.5, 22.5));
                        dc.DrawLine(pen, new Point(22.5, 11.5), new Point(11.5, 22.5));
                        break;
                    case MessageBoxIcon.Warning:
                        dc.DrawLine(pen, new Point(17, 9.5), new Point(17, 18.5));
                        dc.DrawEllipse(dot, null, new Point(17, 24), 1.7, 1.7);
                        break;
                    case MessageBoxIcon.Question:
                    {
                        var g = StreamGeometry.Parse("M12.8,13 A4.2,4.2 0 1 1 18.6,16.6 C17.4,17.3 17,18 17,19.6");
                        dc.DrawGeometry(null, pen, g);
                        dc.DrawEllipse(dot, null, new Point(17, 24.6), 1.7, 1.7);
                        break;
                    }
                    default:
                        dc.DrawEllipse(dot, null, new Point(17, 10.5), 1.8, 1.8);
                        dc.DrawLine(pen, new Point(17, 15.5), new Point(17, 24.5));
                        break;
                }
            }
        }
    }
}
