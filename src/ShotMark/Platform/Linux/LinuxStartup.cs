using System;
using System.IO;
using System.Text;
using ShotMark.Services;

namespace ShotMark.Platform.Linux
{
    /// <summary>Starts ShotMark with the session through an XDG autostart entry (~/.config/autostart/shotmark.desktop).</summary>
    internal static class LinuxStartup
    {
        private static string EntryPath
        {
            get
            {
                string? config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
                if (string.IsNullOrEmpty(config) || !Path.IsPathRooted(config))
                    config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
                return Path.Combine(config, "autostart", "shotmark.desktop");
            }
        }

        public static bool IsRegistered()
        {
            try
            {
                return File.Exists(EntryPath);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static void Apply(bool enabled)
        {
            try
            {
                string path = EntryPath;
                if (!enabled)
                {
                    if (File.Exists(path)) File.Delete(path);
                    return;
                }

                // An AppImage runs from a temporary mount: the image file itself is what must be started.
                string? exe = Environment.GetEnvironmentVariable("APPIMAGE");
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                    exe = Environment.ProcessPath ?? System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (string.IsNullOrEmpty(exe)) return;

                var sb = new StringBuilder();
                sb.Append("[Desktop Entry]\n");
                sb.Append("Type=Application\n");
                sb.Append("Name=ShotMark\n");
                sb.Append("Comment=Ferramenta de captura e anotação de tela.\n");
                sb.Append("Exec=").Append(QuoteExec(exe)).Append(" --tray\n");
                sb.Append("Terminal=false\n");
                sb.Append("X-GNOME-Autostart-enabled=true\n");

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                // A read-only home or policy: the setting simply has no effect then.
                Log.Error("Registrar início automático", ex);
            }
        }

        /// <summary>Quoting rules of the Desktop Entry "Exec" key.</summary>
        private static string QuoteExec(string path)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in path)
            {
                if (c == '"' || c == '`' || c == '$' || c == '\\') sb.Append('\\');
                if (c == '%') sb.Append('%');
                sb.Append(c);
            }
            return sb.Append('"').ToString();
        }
    }
}
