using System;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ShotMark.Platform;

namespace ShotMark.Services
{
    /// <summary>
    /// Copies images without holding up the interface: the slow part (building the clipboard formats) runs
    /// on a worker thread. When several copies overlap, the last one asked for wins.
    /// It also remembers which copy is on the clipboard, so that later edits only replace our own picture
    /// and never something the user copied in the meantime.
    /// </summary>
    internal static class ImageClipboard
    {
        private static int _latest;
        private static long _landedToken = -1; // what the clipboard said right after our last copy got there
        private static int _running;       // the copy still on its way (0 = none)
        private static string? _layers;
        private static bool _layersOnly;

        /// <summary>Number of the last copy asked for (0 = none yet).</summary>
        public static int Latest => _latest;

        /// <summary>A picture is still on its way to the clipboard.</summary>
        public static bool IsCopying => _running != 0;

        /// <summary>
        /// True while the clipboard still holds (or is about to receive) our picture and nothing else was copied
        /// after that request, by us or by another program. When a copy fails, the one before it is still there,
        /// so the answer stays yes. Where the system cannot tell, it is yes too: leaving a picture without its
        /// redactions behind is worse than replacing something.
        /// </summary>
        public static bool Holds(int request)
        {
            if (request == 0 || request != _latest) return false;
            if (_running == request) return true;
            if (_landedToken == -1) return false;
            long now = PlatformServices.Current.ClipboardToken;
            return now == 0 || _landedToken == 0 || now == _landedToken;
        }

        /// <summary>
        /// The layers that go with the picture on the clipboard (Ctrl+C with layers selected). Other programs
        /// paste the picture; ShotMark pastes the layers. They are kept here because only this process reads them.
        /// </summary>
        public static string? Layers => _layers != null && (_layersOnly || Holds(_latest)) ? _layers : null;

        /// <summary>UI thread only. Returns false when another program would not let go of the clipboard.</summary>
        public static async Task<bool> SetAsync(Bitmap image, string? layers = null)
        {
            int request = Begin(layers);
            var platform = PlatformServices.Current;
            try
            {
                Func<bool> put;
                try
                {
                    put = await Task.Run(() => platform.PrepareClipboardImage(image));
                }
                catch (Exception ex)
                {
                    Log.Error("Preparar imagem para a área de transferência", ex);
                    return false;
                }

                // Another program may hold the clipboard for a moment: try again without blocking.
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    if (request != _latest) return true; // replaced by a newer copy
                    Dispatcher.UIThread.VerifyAccess();
                    if (put())
                    {
                        Landed();
                        return true;
                    }
                    await Task.Delay(60);
                }
                return false;
            }
            finally
            {
                if (_running == request) _running = 0;
            }
        }

        /// <summary>Same, but done when it returns: for the moments when the user is about to paste elsewhere or the window closes.</summary>
        public static bool SetNow(Bitmap image, string? layers = null)
        {
            Begin(layers);
            try
            {
                if (!PlatformServices.Current.SetClipboardImage(image)) return false;
                Landed();
                return true;
            }
            catch (Exception ex)
            {
                Log.Error("Copiar para a área de transferência", ex);
                return false;
            }
            finally
            {
                _running = 0;
            }
        }

        /// <summary>Something else (text, files) goes to the clipboard: a picture still on its way must not replace it.</summary>
        public static void Cancel()
        {
            _latest++;
            _running = 0;
            _layers = null;
        }

        /// <summary>Keeps copied layers for pasting inside ShotMark when the system clipboard refused the picture.</summary>
        public static void KeepLayers(string layers)
        {
            _layers = layers;
            _layersOnly = true;
        }

        private static int Begin(string? layers)
        {
            _layers = layers;
            _layersOnly = false;
            return _running = ++_latest;
        }

        private static void Landed() => _landedToken = PlatformServices.Current.ClipboardToken;
    }
}
