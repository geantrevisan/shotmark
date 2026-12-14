using System;
using System.Diagnostics;
using System.IO;

namespace ShotMark.Services
{
    /// <summary>Hands links, files and folders to the desktop (browser, default program, file manager).</summary>
    public static class Shell
    {
        /// <summary>Opens a web address in the default browser. Only http(s) and mailto links are accepted.</summary>
        public static void OpenUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeMailto))
            {
                Log.Info($"Link ignorado: {url}");
                return;
            }
            Open(uri.AbsoluteUri);
        }

        /// <summary>Opens a file with its default program, or a folder in the file manager.</summary>
        public static void OpenPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            Open(Path.GetFullPath(path));
        }

        /// <summary>Shows a file selected in the file manager (or just opens its folder where that is not possible).</summary>
        public static void RevealInFileManager(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            path = Path.GetFullPath(path);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    // Explorer wants the whole "/select,path" as one argument with only the path quoted.
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false })?.Dispose();
                    return;
                }
                if (OperatingSystem.IsMacOS())
                {
                    Start("open", "-R", path);
                    return;
                }

                // Linux: the file managers that implement the FileManager1 interface can select the file.
                if (File.Exists(path) || Directory.Exists(path))
                {
                    var psi = new ProcessStartInfo("dbus-send") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
                    foreach (var a in new[]
                    {
                        "--session", "--print-reply", "--dest=org.freedesktop.FileManager1", "--type=method_call",
                        "/org/freedesktop/FileManager1", "org.freedesktop.FileManager1.ShowItems",
                        "array:string:" + new Uri(path).AbsoluteUri, "string:",
                    }) psi.ArgumentList.Add(a);
                    try
                    {
                        using var p = Process.Start(psi);
                        if (p != null && p.WaitForExit(3000) && p.ExitCode == 0) return;
                    }
                    catch (Exception)
                    {
                        // dbus-send is missing: fall through to opening the folder.
                    }
                }
                string? dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Start("xdg-open", dir);
            }
            catch (Exception ex)
            {
                Log.Error("Mostrar no gerenciador de arquivos", ex);
            }
        }

        private static void Open(string target)
        {
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
                }
                else if (OperatingSystem.IsMacOS())
                {
                    Start("open", target);
                }
                else
                {
                    Start("xdg-open", target);
                }
            }
            catch (Exception ex)
            {
                Log.Error($"Abrir {target}", ex);
            }
        }

        private static void Start(string program, params string[] args)
        {
            var psi = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            Process.Start(psi)?.Dispose();
        }
    }
}
