using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia.Media.Imaging;
using ShotMark.Core;
using ShotMark.Services;

namespace ShotMark.Platform.Linux
{
    /// <summary>
    /// Images and file lists on the clipboard.
    ///
    /// On X11 (and through XWayland) the selection is handled natively by <see cref="X11Selection"/>,
    /// with nothing to install. On Wayland wl-copy / wl-paste are preferred when present, because
    /// they talk to the compositor directly. xclip is the last resort for data too large for one X
    /// request.
    /// </summary>
    internal sealed class LinuxClipboard
    {
        private const string UriList = "text/uri-list";
        private const string GnomeFiles = "x-special/gnome-copied-files";
        private static readonly string[] ImageFormats = { "image/png", "image/jpeg", "image/bmp", "image/webp" };
        private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp" };

        private readonly bool _wayland;
        private readonly X11Session? _x;
        private X11Selection? _selection;
        private bool _selectionTried;

        public LinuxClipboard(bool wayland, X11Session? x)
        {
            _wayland = wayland;
            _x = x;
        }

        private X11Selection? Selection
        {
            get
            {
                if (!_selectionTried)
                {
                    _selectionTried = true;
                    if (_x != null) _selection = X11Selection.TryCreate();
                }
                return _selection;
            }
        }

        public bool SetImage(Bitmap image) => SetPng(ImageUtil.CachedPng(image));

        public bool SetPng(byte[] png)
        {
            try
            {
                return Set(new Dictionary<string, byte[]> { ["image/png"] = png }, "image/png");
            }
            catch (Exception ex)
            {
                Log.Error("Copiar para a área de transferência", ex);
                return false;
            }
        }

        public bool SetText(string text)
        {
            try
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(text ?? "");
                var formats = new Dictionary<string, byte[]>
                {
                    ["UTF8_STRING"] = utf8,
                    ["text/plain;charset=utf-8"] = utf8,
                    ["text/plain"] = utf8,
                    ["STRING"] = Encoding.Latin1.GetBytes(text ?? ""),
                    ["TEXT"] = utf8,
                };
                return Set(formats, "UTF8_STRING");
            }
            catch (Exception ex)
            {
                Log.Error("Copiar texto para a área de transferência", ex);
                return false;
            }
        }

        public bool SetFiles(IReadOnlyList<string> paths)
        {
            try
            {
                var uris = paths.Where(p => !string.IsNullOrEmpty(p)).Select(p => new Uri(Path.GetFullPath(p)).AbsoluteUri).ToList();
                if (uris.Count == 0) return false;
                var formats = new Dictionary<string, byte[]>
                {
                    [UriList] = Encoding.UTF8.GetBytes(string.Join("\r\n", uris) + "\r\n"),
                    // Nautilus, Nemo, Caja and Thunar read this one ("copy" as opposed to "cut").
                    [GnomeFiles] = Encoding.UTF8.GetBytes("copy\n" + string.Join("\n", uris)),
                };
                return Set(formats, UriList);
            }
            catch (Exception ex)
            {
                Log.Error("Copiar arquivos para a área de transferência", ex);
                return false;
            }
        }

        private bool Set(Dictionary<string, byte[]> formats, string mainFormat)
        {
            if (_wayland && LinuxTools.Which("wl-copy") is string wlCopy
                         && Feed(wlCopy, new[] { "--type", ToolFormat(mainFormat) }, formats[mainFormat]))
                return true;

            if (Selection?.Offer(formats) == true) return true;

            // xclip offers a single format and stays running in the background as the selection owner.
            if (LinuxTools.Which("xclip") is string xclip
                && Feed(xclip, new[] { "-selection", "clipboard", "-t", mainFormat, "-i" }, formats[mainFormat]))
                return true;

            Log.Info("Não foi possível usar a área de transferência (sem servidor X; no Wayland instale o wl-clipboard).");
            return false;
        }

        private static string ToolFormat(string format) => format == "UTF8_STRING" ? "text/plain;charset=utf-8" : format;

        /// <summary>Pipes the data into a copy tool. These tools fork and keep serving the clipboard after we return.</summary>
        private static bool Feed(string tool, string[] args, byte[] data)
        {
            try
            {
                // Only stdin is redirected: a pipe on stdout would be inherited by the background copy and never close.
                var psi = new ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true };
                foreach (string arg in args) psi.ArgumentList.Add(arg);
                using var process = Process.Start(psi);
                if (process == null) return false;
                process.StandardInput.BaseStream.Write(data, 0, data.Length);
                process.StandardInput.Close();
                return process.WaitForExit(5000) && process.ExitCode == 0;
            }
            catch (Exception ex)
            {
                Log.Error("Executar " + Path.GetFileName(tool), ex);
                return false;
            }
        }

        public Bitmap? GetImage()
        {
            try
            {
                if (_wayland && LinuxTools.Which("wl-paste") is string wlPaste)
                {
                    var viaTool = GetWithWlPaste(wlPaste);
                    if (viaTool != null) return viaTool;
                }

                X11Selection? selection = Selection;
                if (selection == null) return null;

                // Content put there by Avalonia in this very process (text from one of our text boxes...) is
                // served by the UI thread, which may be the thread waiting here: it is never an image, skip it.
                nint owner = selection.Owner();
                if (owner == 0) return null;
                if (!selection.OwnedByUs(owner) && _x != null && _x.IsOwnWindow(owner)) return null;

                List<string> types = selection.Targets();
                string? type = ImageFormats.FirstOrDefault(f => types.Contains(f));
                if (type != null)
                    return selection.Read(type, 5000) is { Length: > 0 } bytes ? Decode(bytes) : null;
                // A copied image file counts as an image, as with the file drop list on Windows.
                if (types.Contains(UriList) && selection.Read(UriList) is byte[] list) return FromUriList(list);
            }
            catch (Exception ex)
            {
                Log.Error("Ler a área de transferência", ex);
            }
            return null;
        }

        /// <summary>See <see cref="IPlatform.ClipboardToken"/>.</summary>
        public long Token()
        {
            try
            {
                if (_wayland && LinuxTools.Which("wl-copy") != null && LinuxTools.Which("wl-paste") is string wlPaste)
                {
                    // Wayland has no counter and hides the owner, so the content itself is the token.
                    var list = LinuxTools.Run(wlPaste, new[] { "--list-types" }, timeoutMs: 1500);
                    if (!list.Ok) return 0;
                    bool picture = Encoding.UTF8.GetString(list.Output).Contains("image/png");
                    var data = LinuxTools.Run(wlPaste, picture ? new[] { "--no-newline", "--type", "image/png" } : new[] { "--no-newline" }, timeoutMs: 3000);
                    if (!data.Ok) return 0;
                    return BitConverter.ToInt64(System.Security.Cryptography.SHA256.HashData(data.Output), 0) | 2;
                }
                return Selection?.Token() ?? 0;
            }
            catch (Exception ex)
            {
                Log.Error("Conferir a área de transferência", ex);
                return 0;
            }
        }

        private static Bitmap? GetWithWlPaste(string wlPaste)
        {
            var list = LinuxTools.Run(wlPaste, new[] { "--list-types" }, timeoutMs: 3000);
            if (!list.Ok) return null;
            var types = Encoding.UTF8.GetString(list.Output).Split('\n').Select(t => t.Trim()).ToArray();

            string? type = ImageFormats.FirstOrDefault(f => types.Contains(f));
            if (type != null)
            {
                var data = LinuxTools.Run(wlPaste, new[] { "--type", type }, timeoutMs: 5000);
                return data.Ok && data.Output.Length > 0 ? Decode(data.Output) : null;
            }
            if (types.Contains(UriList))
            {
                var data = LinuxTools.Run(wlPaste, new[] { "--type", UriList }, timeoutMs: 3000);
                return data.Ok ? FromUriList(data.Output) : null;
            }
            return null;
        }

        private static Bitmap? Decode(byte[] bytes)
        {
            try
            {
                using var stream = new MemoryStream(bytes);
                return ImageUtil.Decode(stream);
            }
            catch (Exception)
            {
                return null; // not an image we can read
            }
        }

        private static Bitmap? FromUriList(byte[] data)
        {
            foreach (string line in Encoding.UTF8.GetString(data).Split('\n'))
            {
                string text = line.Trim();
                if (text.Length == 0 || text[0] == '#') continue;
                if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) || !uri.IsFile) return null;
                string path = uri.LocalPath;
                if (!ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()) || !File.Exists(path)) return null;
                try
                {
                    using var stream = File.OpenRead(path);
                    return ImageUtil.Decode(stream);
                }
                catch (Exception)
                {
                    return null;
                }
            }
            return null;
        }
    }
}
