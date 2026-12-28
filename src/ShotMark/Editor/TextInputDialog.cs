using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ShotMark.Platform;
using ShotMark.UI;

namespace ShotMark.Editor
{
    /// <summary>Small text prompt: one line (layer names, sizes) or several (OCR results).</summary>
    public static class TextInputDialog
    {
        /// <summary>The typed text, or null when the dialog was cancelled.</summary>
        public static Task<string?> ShowAsync(Window? owner, string title, string initial, bool readOnly = false) =>
            Show(owner, title, initial, readOnly, singleLine: false, check: null);

        /// <summary>
        /// One line, Enter confirms. <paramref name="check"/> returns what is wrong with the text (null = fine);
        /// the dialog then stays open and says so. Null when cancelled.
        /// </summary>
        public static Task<string?> ShowLineAsync(Window? owner, string title, string initial, Func<string, string?>? check = null) =>
            Show(owner, title, initial, readOnly: false, singleLine: true, check);

        private static Task<string?> Show(Window? owner, string title, string initial, bool readOnly, bool singleLine, Func<string, string?>? check)
        {
            var bg = new SolidColorBrush(Color.FromRgb(0x1F, 0x21, 0x25));
            var fg = new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6));

            var box = new TextBox
            {
                Text = initial,
                AcceptsReturn = !singleLine,
                AcceptsTab = false,
                TextWrapping = singleLine ? TextWrapping.NoWrap : TextWrapping.Wrap,
                FontSize = 15,
                MinHeight = singleLine ? 0 : 120,
                IsReadOnly = readOnly,
                Padding = new Thickness(8),
                Background = new SolidColorBrush(Color.FromRgb(0x17, 0x18, 0x1B)),
                Foreground = fg,
                CaretBrush = fg,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3D, 0x44)),
                BorderThickness = new Thickness(1),
                SelectionBrush = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)),
                VerticalContentAlignment = singleLine ? VerticalAlignment.Center : VerticalAlignment.Top,
            };
            ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);

            var ok = new Button { Content = readOnly ? "Fechar" : "OK", MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 6, 12, 6) };
            if (Res.Theme("AccentButton") is { } accent) ok.Theme = accent;
            var cancel = new Button { Content = "Cancelar", MinWidth = 90, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0) };

            var hint = new TextBlock
            {
                Text = readOnly ? "O texto já foi copiado para a área de transferência." : singleLine ? "Enter para confirmar" : "Ctrl+Enter para confirmar",
                TextWrapping = TextWrapping.Wrap,
                Foreground = fg,
                Opacity = 0.7,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var buttons = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            var right = new StackPanel { Orientation = Orientation.Horizontal };
            right.Children.Add(ok);
            if (!readOnly) right.Children.Add(cancel);
            DockPanel.SetDock(right, Dock.Right);
            buttons.Children.Add(right);
            buttons.Children.Add(hint);

            var root = new DockPanel { Margin = new Thickness(14) };
            DockPanel.SetDock(buttons, Dock.Bottom);
            root.Children.Add(buttons);
            root.Children.Add(box);

            if (owner != null && !owner.IsVisible) owner = null;
            var win = new Window
            {
                Title = title,
                Content = root,
                Width = singleLine ? 440 : 520,
                Height = singleLine ? double.NaN : 300,
                SizeToContent = singleLine ? SizeToContent.Height : SizeToContent.Manual,
                MinWidth = 320,
                MinHeight = singleLine ? 0 : 220,
                Background = bg,
                Foreground = fg,
                FontSize = 13,
                Icon = AppIcon.Window,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                ShowInTaskbar = false,
                CanResize = !singleLine,
            };

            bool accepted = false;
            var done = new TaskCompletionSource<string?>();
            void Accept()
            {
                if (check?.Invoke(box.Text ?? "") is string problem)
                {
                    hint.Text = problem;
                    hint.Foreground = Res.Brush("Danger");
                    hint.Opacity = 1;
                    box.Focus();
                    box.SelectAll();
                    return;
                }
                accepted = true;
                win.Close();
            }

            ok.Click += (_, _) => Accept();
            cancel.Click += (_, _) => win.Close();
            box.AddHandler(InputElement.KeyDownEvent, (_, e) =>
            {
                if (e.Key == Key.Enter && ((singleLine && e.KeyModifiers == KeyModifiers.None) || e.KeyModifiers == KeyModifiers.Control || e.KeyModifiers == KeyModifiers.Meta))
                {
                    Accept();
                    e.Handled = true;
                }
            }, RoutingStrategies.Tunnel);
            // Tunnelling: the text box would otherwise use the first Esc to drop its selection.
            win.AddHandler(InputElement.KeyDownEvent, (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    win.Close();
                    e.Handled = true;
                }
            }, RoutingStrategies.Tunnel);
            win.Opened += (_, _) =>
            {
                PlatformServices.Current.ApplyTraits(win, WindowTraits.DarkTitleBar);
                win.Activate();
                box.Focus();
                if (!readOnly) box.SelectAll();
            };
            win.Closed += (_, _) => done.TrySetResult(accepted ? box.Text ?? "" : null);

            if (owner != null) _ = win.ShowDialog(owner);
            else win.Show();
            return done.Task;
        }
    }
}
