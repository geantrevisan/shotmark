using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using ShotMark.Platform;
using ShotMark.UI;

namespace ShotMark.Editor
{
    internal enum SaveFailedChoice
    {
        /// <summary>Esc or the window's close button: nothing is lost and nothing is decided.</summary>
        Later,
        Retry,
        SaveAs,
        Discard,
    }

    /// <summary>Asks what to do with a capture whose changes could not be written.</summary>
    internal static class SaveFailedDialog
    {
        private static Window? _open;

        /// <summary>Closes the question when it no longer matters (a retry in the background worked).</summary>
        public static void Dismiss() => _open?.Close();

        /// <param name="copied">The edits are safe in a copy beside the file: giving up means staying with that copy.</param>
        public static Task<SaveFailedChoice> ShowAsync(Window owner, string name, string reason, bool copied = false)
        {
            var text = new TextBlock
            {
                Text = copied
                    ? $"As alterações de \"{name}\" ainda não entraram no arquivo original.\n\nMotivo: {reason}\n\n" +
                      "Feche o outro programa e tente de novo, ou fique só com a cópia, que está na mesma pasta."
                    : $"As alterações de \"{name}\" ainda não foram salvas.\n\nMotivo: {reason}\n\n" +
                       "O arquivo pode estar aberto em outro programa (sincronização, antivírus) ou o disco pode estar cheio. " +
                       "A captura continua na memória do ShotMark.",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 460,
                LineHeight = 19,
            };

            var win = new Window
            {
                Title = "Captura não salva",
                SizeToContent = SizeToContent.WidthAndHeight,
                CanResize = false,
                ShowInTaskbar = false,
                FontSize = 13,
                Icon = AppIcon.Window,
                Background = Res.Brush("PanelBg"),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };

            var result = SaveFailedChoice.Later;
            Button Make(string caption, SaveFailedChoice choice)
            {
                var b = new Button { Content = caption, Padding = new Thickness(14, 7, 14, 7) };
                b.Click += (_, _) => { result = choice; win.Close(); };
                return b;
            }
            var retry = Make("Tentar de novo", SaveFailedChoice.Retry);
            if (Res.Theme("AccentButton") is { } accent) retry.Theme = accent;
            var discard = Make(copied ? "Manter só a cópia" : "Descartar alterações", SaveFailedChoice.Discard);
            if (!copied) discard.Foreground = Res.Brush("Danger");

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0), Spacing = 4 };
            buttons.Children.Add(retry);
            buttons.Children.Add(Make("Salvar em outro lugar…", SaveFailedChoice.SaveAs));
            buttons.Children.Add(discard);

            var root = new StackPanel { Margin = new Thickness(20) };
            root.Children.Add(text);
            root.Children.Add(buttons);
            win.Content = root;

            win.AddHandler(InputElement.KeyDownEvent, (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                e.Handled = true;
                win.Close();
            }, RoutingStrategies.Tunnel);
            win.Opened += (_, _) =>
            {
                PlatformServices.Current.ApplyTraits(win, WindowTraits.DarkTitleBar);
                win.Activate();
                retry.Focus();
            };

            var done = new TaskCompletionSource<SaveFailedChoice>();
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_open, win)) _open = null;
                done.TrySetResult(result);
            };
            _open = win;
            _ = win.ShowDialog(owner);
            return done.Task;
        }
    }
}
