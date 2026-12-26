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
    /// </summary>
    internal static class ImageClipboard
    {
        private static int _latest;

        /// <summary>UI thread only. Returns false when another program would not let go of the clipboard.</summary>
        public static async Task<bool> SetAsync(Bitmap image)
        {
            int request = ++_latest;
            var platform = PlatformServices.Current;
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
                if (put()) return true;
                await Task.Delay(60);
            }
            return false;
        }
    }
}
