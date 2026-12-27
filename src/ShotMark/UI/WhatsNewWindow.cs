using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ShotMark.Core;
using ShotMark.Platform;
using ShotMark.Services;

namespace ShotMark.UI
{
    /// <summary>"Novidades": the release notes embedded in the app (CHANGELOG.md), newest version first.</summary>
    public sealed class WhatsNewWindow : Window
    {
        public WhatsNewWindow(bool justUpdated)
        {
            string version = UpdateService.Format(UpdateService.CurrentVersion);
            Title = "Novidades do ShotMark";
            Icon = AppIcon.Window;
            Width = 640;
            Height = 640;
            MinWidth = 420;
            MinHeight = 360;
            Background = Res.Brush("WindowBg");
            Foreground = Res.Brush("Fg");
            FontFamily = Fonts.Resolve("Segoe UI Variable Text, Segoe UI");
            FontSize = 13;
            WindowFit.SizeToMonitor(this, 0.5, 0.78, 640, 680);
            Opened += (_, _) => PlatformServices.Current.ApplyTraits(this, WindowTraits.DarkTitleBar);

            var title = new TextBlock
            {
                Text = justUpdated ? $"O ShotMark foi atualizado para a versão {version}" : "Novidades",
                FontSize = 20,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            };
            var subtitle = new TextBlock
            {
                Text = justUpdated ? "Veja o que mudou." : $"Você está usando a versão {version}.",
                Foreground = Res.Brush("FgMuted"),
                Margin = new Thickness(0, 4, 0, 14),
            };

            string body = ReleaseNotes.Body;
            var notes = new Border
            {
                Background = Res.Brush("PanelBg"),
                BorderBrush = Res.Brush("LineBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(18, 14, 10, 6),
                Child = MarkdownView.Create(body.Length > 0 ? body : "As notas desta versão não estão disponíveis."),
            };

            var all = new Button { Content = "Todas as versões no GitHub", Padding = new Thickness(12, 7, 12, 7) };
            all.Click += (_, _) => Shell.OpenUrl(UpdateService.ReleasesPage);
            var close = new Button { Content = "Fechar", Padding = new Thickness(18, 7, 18, 7), Margin = new Thickness(8, 0, 0, 0), IsDefault = true, IsCancel = true };
            if (Res.Theme("AccentButton") is { } accent) close.Theme = accent;
            close.Click += (_, _) => Close();
            // Without a focused control here, the keys (Esc) would go to the window that had the focus before.
            Opened += (_, _) => close.Focus();
            Activated += (_, _) =>
            {
                if (FocusManager?.GetFocusedElement() == null) close.Focus();
            };

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            buttons.Children.Add(all);
            buttons.Children.Add(close);

            var root = new DockPanel { Margin = new Thickness(22, 18, 22, 18) };
            DockPanel.SetDock(title, Dock.Top);
            DockPanel.SetDock(subtitle, Dock.Top);
            DockPanel.SetDock(buttons, Dock.Bottom);
            root.Children.Add(title);
            root.Children.Add(subtitle);
            root.Children.Add(buttons);
            root.Children.Add(notes);
            Content = root;
        }
    }
}
