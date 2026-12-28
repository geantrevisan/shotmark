using System;
using Avalonia;
using Avalonia.Media;

namespace ShotMark
{
    internal static class Program
    {
        /// <summary>The command line, for the application class (Avalonia only hands it to the desktop lifetime).</summary>
        public static string[] Args { get; private set; } = Array.Empty<string>();

        // Avalonia needs an STA thread on Windows; nothing Avalonia-related may run before AppMain.
        [STAThread]
        public static int Main(string[] args)
        {
            // The file swap of an update: no window, no display needed.
            if (args.Length > 0 && args[0] == Services.UpdateInstaller.Argument) return Services.UpdateInstaller.Run(args);

            Args = args;
#if HAS_LINUX_BACKEND
            if (OperatingSystem.IsLinux()) ShotMark.Platform.Linux.X11Session.CreateClipboardAtoms();
#endif
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
        }

        public static AppBuilder BuildAvaloniaApp()
        {
            var builder = AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .LogToTrace();

            // Windows keeps its system font (Segoe UI) as before; elsewhere the bundled Inter is the default,
            // so the interface looks the same on every Linux distribution and on macOS.
            if (OperatingSystem.IsWindows())
            {
                builder = builder.ConfigureFonts(fonts => fonts.AddFontCollection(new Avalonia.Fonts.Inter.InterFontCollection()));
            }
            else
            {
                builder = builder.WithInterFont();
            }
            return builder;
        }
    }
}
