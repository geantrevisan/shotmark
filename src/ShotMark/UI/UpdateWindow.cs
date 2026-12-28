using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ShotMark.Core;
using ShotMark.Platform;
using ShotMark.Services;

namespace ShotMark.UI
{
    /// <summary>"Nova versão disponível": release notes, download progress and install.</summary>
    public sealed class UpdateWindow : Window
    {
        private readonly UpdateInfo _info;
        private readonly Func<Task<bool>> _canInstall;
        private readonly Action _exitForInstall;
        private readonly Action<string> _notify;
        private readonly TextBlock _status;
        private readonly ProgressBar _progress;
        private readonly Button _install;
        private readonly Button _skip;
        private readonly Button _later;
        private readonly Button _page;
        private CancellationTokenSource? _cts;

        /// <summary>The user chose "Pular esta versão".</summary>
        public bool Skipped { get; private set; }

        /// <param name="canInstall">Completes with false (after telling the user why) when ShotMark cannot close right now, e.g. while recording.</param>
        /// <param name="exitForInstall">Closes ShotMark so that its files can be replaced.</param>
        /// <param name="notify">Shows a problem that comes up after this window was closed.</param>
        public UpdateWindow(UpdateInfo info, Func<Task<bool>> canInstall, Action exitForInstall, Action<string> notify)
        {
            _info = info;
            _canInstall = canInstall;
            _exitForInstall = exitForInstall;
            _notify = notify;

            Title = "Atualização do ShotMark";
            Icon = AppIcon.Window;
            Width = 560;
            Height = 460;
            MinWidth = 420;
            MinHeight = 320;
            ShowInTaskbar = true;
            Topmost = true;
            Background = Res.Brush("WindowBg");
            Foreground = Res.Brush("Fg");
            FontFamily = Fonts.Resolve("Segoe UI Variable Text, Segoe UI");
            FontSize = 13;
            WindowFit.SizeToMonitor(this, 0.6, 0.7, 560, 460);
            Opened += (_, _) => PlatformServices.Current.ApplyTraits(this, WindowTraits.DarkTitleBar);
            // Without a focused control here, the keys (Esc) would go to the window that had the focus before.
            Opened += (_, _) => FocusButton();
            Activated += (_, _) => FocusButton();

            var title = new TextBlock
            {
                Text = $"ShotMark {info.VersionText} está disponível",
                FontSize = 18,
                FontWeight = FontWeight.SemiBold,
            };
            var subtitle = new TextBlock
            {
                Text = $"Você está usando a versão {UpdateService.Format(UpdateService.CurrentVersion)}." +
                       (info.AssetUrl == null ? " Esta versão precisa ser baixada pela página de releases." : ""),
                Foreground = Res.Brush("FgMuted"),
                Margin = new Thickness(0, 4, 0, 12),
                TextWrapping = TextWrapping.Wrap,
            };

            var notes = new Border
            {
                Background = Res.Brush("PanelBg"),
                BorderBrush = Res.Brush("LineBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(16, 12, 8, 4),
                Child = MarkdownView.Create(string.IsNullOrWhiteSpace(info.Notes) ? "(sem notas para esta versão)" : info.Notes),
            };

            _progress = new ProgressBar { Height = 6, MinHeight = 6, Minimum = 0, Maximum = 1, Margin = new Thickness(0, 12, 0, 0), IsVisible = false };
            _status = new TextBlock
            {
                Foreground = Res.Brush("FgMuted"),
                Margin = new Thickness(0, 6, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            };

            _install = new Button { Content = info.AssetUrl != null ? "Atualizar agora" : "Abrir página da versão", Padding = new Thickness(16, 7, 16, 7), IsDefault = true };
            if (Res.Theme("AccentButton") is { } accent) _install.Theme = accent;
            _skip = new Button { Content = "Pular esta versão", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0) };
            _later = new Button { Content = "Depois", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };

            // Only after a problem: the way out that always works.
            _page = new Button { Content = "Abrir página da versão", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0), IsVisible = false };

            _page.Click += (_, _) => Shell.OpenUrl(info.PageUrl);
            _install.Click += (_, _) => Install();
            _skip.Click += (_, _) => { Skipped = true; Close(); };
            _later.Click += (_, _) => Close();
            Closing += (_, _) =>
            {
                if (_cts != null && !_cts.IsCancellationRequested) _cts.Cancel(); // closing cancels a running download
            };

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            buttons.Children.Add(_page);
            buttons.Children.Add(_skip);
            buttons.Children.Add(_later);
            buttons.Children.Add(_install);

            var root = new DockPanel { Margin = new Thickness(20) };
            DockPanel.SetDock(title, Dock.Top);
            DockPanel.SetDock(subtitle, Dock.Top);
            DockPanel.SetDock(buttons, Dock.Bottom);
            DockPanel.SetDock(_status, Dock.Bottom);
            DockPanel.SetDock(_progress, Dock.Bottom);
            root.Children.Add(title);
            root.Children.Add(subtitle);
            root.Children.Add(buttons);
            root.Children.Add(_status);
            root.Children.Add(_progress);
            root.Children.Add(notes);
            Content = root;
        }

        private void FocusButton()
        {
            if (FocusManager?.GetFocusedElement() is Button { IsEffectivelyEnabled: true }) return;
            (_install.IsEnabled ? _install : _later).Focus();
        }

        private async void Install()
        {
            if (_info.AssetUrl == null)
            {
                Shell.OpenUrl(_info.PageUrl);
                Close();
                return;
            }

            // The question may take a while (it can show a message): no second click meanwhile.
            _install.IsEnabled = false;
            _skip.IsEnabled = false;
            try
            {
                if (!await _canInstall())
                {
                    _install.IsEnabled = true;
                    _skip.IsEnabled = true;
                    return;
                }

                _progress.IsVisible = true;
                _progress.IsIndeterminate = _info.AssetSize <= 0;
                _status.Text = "Baixando…";
                _cts = new CancellationTokenSource();
                var progress = new Progress<double>(p =>
                {
                    _progress.IsIndeterminate = false;
                    _progress.Value = p;
                    _status.Text = _info.AssetSize > 0
                        ? $"Baixando… {p * _info.AssetSize / 1048576.0:0.0} de {_info.AssetSize / 1048576.0:0.0} MB"
                        : $"Baixando… {p:P0}";
                });
                string file = await UpdateService.DownloadAsync(_info, progress, _cts.Token);

                if (!await _canInstall()) { ResetButtons("Download concluído. Tente de novo quando terminar."); return; }
                if (UpdateService.SetupRunning) { ResetButtons("O instalador desta atualização ainda está aberto."); return; }
                _status.Text = _info.IsInstaller ? "Abrindo o instalador…" : "Preparando…";
                _progress.IsIndeterminate = true;
                Log.Info($"Atualização para {_info.VersionText} iniciada ({_info.AssetName}).");
                var setup = await UpdateService.StartInstallAsync(_info, file, _cts.Token);
                _cts = null;
                if (setup == null)
                {
                    Close();
                    _exitForInstall();
                    return;
                }
                await WatchSetup(setup);
            }
            catch (OperationCanceledException)
            {
                // Window closed during the download or the preparation: ShotMark stays as it is.
            }
            catch (Exception ex)
            {
                Log.Error("Atualização", ex);
                Fail("Não foi possível atualizar: " + ex.Message);
            }
        }

        /// <summary>
        /// The setup closes ShotMark by itself, so getting to the end of this method means that it gave up before
        /// (administrator password refused, blocked by an antivirus, cancelled) and ShotMark simply goes on.
        /// </summary>
        private async Task WatchSetup(Process setup)
        {
            Topmost = false; // the setup's own window and questions must not open underneath
            _status.Text = "O instalador está em andamento. Ele fecha o ShotMark e o abre de novo ao terminar.";
            await setup.WaitForExitAsync();
            int code = setup.ExitCode;
            Log.Info($"O instalador terminou com o código {code} e o ShotMark continua aberto.");
            if (code == 0)
                Fail($"O ShotMark {_info.VersionText} foi instalado. Feche o ShotMark pela bandeja e abra de novo para usá-lo.");
            else
                Fail($"A atualização não foi concluída (código {code}). O ShotMark continua na versão {UpdateService.Format(UpdateService.CurrentVersion)}.");
        }

        private void Fail(string message)
        {
            if (!IsVisible)
            {
                _notify(message);
                return;
            }
            ResetButtons(message);
            _page.IsVisible = true;
        }

        private void ResetButtons(string message)
        {
            _status.Text = message;
            _progress.IsVisible = false;
            _install.IsEnabled = true;
            _skip.IsEnabled = true;
        }
    }
}
