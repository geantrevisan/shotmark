using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ShotMark.Services;
using ShotMark.UI;

namespace ShotMark.Editor
{
    /// <summary>
    /// Settings › Atalhos on Wayland: how to create a shortcut in the system settings, with the commands (full path,
    /// ShotMark is not on the PATH) ready to be copied.
    /// </summary>
    internal static class SystemShortcutCard
    {
        public static Control Create(Window owner)
        {
            var panel = new StackPanel();
            panel.Children.Add(Text("SettingTitle", "Atalhos do sistema"));
            panel.Children.Add(Text("SettingDesc",
                "Nesta sessão (Wayland), só o próprio sistema pode ter atalhos que funcionam em qualquer programa. " +
                "Crie um atalho de teclado personalizado que execute um dos comandos abaixo:"));
            panel.Children.Add(Text("SettingDesc",
                "•  GNOME: Configurações › Teclado › Ver e personalizar atalhos › Atalhos personalizados\n" +
                "•  KDE: Configurações do sistema › Atalhos › Adicionar novo › Comando ou script\n" +
                "•  Sway, Hyprland e outros: uma linha bindsym ou bind no arquivo de configuração"));

            AddCommand(panel, owner, "Capturar região / elemento", "--capture");
            AddCommand(panel, owner, "Capturar janela ativa", "--window");
            AddCommand(panel, owner, "Capturar tela inteira", "--fullscreen");
            panel.Children.Add(Text("SettingDesc",
                "Para usar a tecla Print Screen, remova antes o atalho de captura de tela do próprio sistema.", top: 10));

            return new Border { Theme = Res.Theme("SettingCard"), Child = panel };
        }

        private static void AddCommand(StackPanel panel, Window owner, string title, string option)
        {
            string command = SystemShortcut.Command(option);
            panel.Children.Add(Text("SettingTitle", title, top: 14));

            var copy = new Button { Content = "Copiar comando", VerticalAlignment = VerticalAlignment.Center, Margin = new Avalonia.Thickness(10, 0, 0, 0) };
            copy.Click += async (_, _) =>
            {
                copy.MinWidth = copy.Bounds.Width; // a narrower button would move the command beside it
                copy.Content = await TextClipboard.SetAsync(owner, command) ? "Copiado" : "Não foi possível copiar";
            };
            DockPanel.SetDock(copy, Dock.Right);

            var row = new DockPanel { Margin = new Avalonia.Thickness(0, 4, 0, 0) };
            row.Children.Add(copy);
            row.Children.Add(new SelectableTextBlock
            {
                Text = command,
                FontFamily = ShotMark.Core.Fonts.Resolve("Consolas, DejaVu Sans Mono, Liberation Mono, Noto Sans Mono, monospace"),
                FontSize = 12,
                Foreground = Res.Brush("Fg"),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            });
            panel.Children.Add(row);
        }

        private static TextBlock Text(string theme, string text, double top = 0)
        {
            var block = new TextBlock { Theme = Res.Theme(theme), Text = text, TextWrapping = TextWrapping.Wrap };
            if (top > 0) block.Margin = new Avalonia.Thickness(0, top, 0, 0);
            return block;
        }
    }
}
