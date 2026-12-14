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
    /// <summary>Small multi-line text prompt (used for layer names, sizes and OCR results).</summary>
    public static class TextInputDialog
    {
        /// <summary>The typed text, or null when the dialog was cancelled.</summary>
        public static Task<string?> ShowAsync(Window? owner, string title, string initial, bool readOnly = false)
        {
            var bg = new SolidColorBrush(Color.FromRgb(0x1F, 0x21, 0x25));
            var fg = new SolidColorBrush(Color.FromRgb(0xE6, 0xE6, 0xE6));

            var box = new TextBox
            {
                Text = initial,
                AcceptsReturn = true,
                AcceptsTab = false,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 15,
                MinHeight = 120,
                IsReadOnly = readOnly,
                Padding = new Thickness(8),
                Background = new SolidColorBrush(Color.FromRgb(0x17, 0x18, 0x1B)),
                Foreground = fg,
                CaretBrush = fg,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x3A, 0x3D, 0x44)),
                BorderThickness = new Thickness(1),
                SelectionBrush = new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6)),
                VerticalContentAlignment = VerticalAlignment.Top,
            };
            ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);

            var ok = new Button { Content = readOnly ? "Fechar" : "OK", MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 6, 12, 6) };
            if (Res.Theme("AccentButton") is { } accent) ok.Theme = accent;
            var cancel = new Button { Content = "Cancelar", MinWidth = 90, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0) };

            var hint = new TextBlock
            {
                Text = readOnly ? "O texto já foi copiado para a área de transferência." : "Ctrl+Enter para confirmar",
                Foreground = fg,
                Opacity = 0.7,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var buttons = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = false };
            DockPanel.SetDock(hint, Dock.Left);
            buttons.Children.Add(hint);
            var right = new StackPanel { Orientation = Orientation.Horizontal };
            right.Children.Add(ok);
            if (!readOnly) right.Children.Add(cancel);
            DockPanel.SetDock(right, Dock.Right);
            buttons.Children.Add(right);

            var root = new DockPanel { Margin = new Thickness(14) };
            DockPanel.SetDock(buttons, Dock.Bottom);
            root.Children.Add(buttons);
            root.Children.Add(box);

            if (owner != null && !owner.IsVisible) owner = null;
            var win = new Window
            {
                Title = title,
                Content = root,
                Width = 520,
                Height = 300,
                MinWidth = 320,
                MinHeight = 220,
                Background = bg,
                Foreground = fg,
                FontSize = 13,
                Icon = AppIcon.Window,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                ShowInTaskbar = false,
                CanResize = true,
            };

            bool accepted = false;
            var done = new TaskCompletionSource<string?>();
            void Accept()
            {
                accepted = true;
                win.Close();
            }

            ok.Click += (_, _) => Accept();
            cancel.Click += (_, _) => win.Close();
            box.AddHandler(InputElement.KeyDownEvent, (_, e) =>
            {
                if (e.Key == Key.Enter && (e.KeyModifiers == KeyModifiers.Control || e.KeyModifiers == KeyModifiers.Meta))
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
