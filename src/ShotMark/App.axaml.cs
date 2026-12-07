using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ShotMark.Platform;
using ShotMark.Services;
using ShotMark.UI;

namespace ShotMark
{
    // TODO(lead): placeholder. Replace this class with the real application logic (single instance, tray,
    // hotkeys, capture flow, editor window, updates). Keep the --smoke branch: it is the self-test of the
    // core layer (see Services/SmokeTest.cs) and must run before any window, tray icon or hotkey is created.
    public partial class App : Application
    {
        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var args = desktop.Args ?? Array.Empty<string>();
                int smoke = Array.FindIndex(args, a => string.Equals(a, "--smoke", StringComparison.OrdinalIgnoreCase));
                if (smoke >= 0)
                {
                    string outDir = smoke + 1 < args.Length ? args[smoke + 1] : "smoke-out";
                    string? sample = smoke + 2 < args.Length ? args[smoke + 2] : null;
                    Dispatcher.UIThread.Post(async () =>
                    {
                        int code = await SmokeTest.RunAsync(outDir, sample);
                        desktop.Shutdown(code);
                    });
                    base.OnFrameworkInitializationCompleted();
                    return;
                }

                PlatformServices.Current = PlatformFactory.Create();
                var window = new Window
                {
                    Title = "ShotMark",
                    Icon = AppIcon.Window,
                    Width = 900,
                    Height = 600,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                };
                window.Closed += (_, _) => desktop.Shutdown();
                desktop.MainWindow = window;
                window.Show();
            }
            base.OnFrameworkInitializationCompleted();
        }
    }
}
