using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using ShotMark.Core;
using ShotMark.Services;
using Windows.Media.Ocr;
using Windows.Security.Cryptography;
using WinImaging = Windows.Graphics.Imaging;

namespace ShotMark.Platform.Windows
{
    /// <summary>Text recognition using the OCR engine built into Windows 10/11 (no extra download).</summary>
    internal static class WindowsOcr
    {
        private static OcrEngine? CreateEngine()
        {
            return OcrEngine.TryCreateFromUserProfileLanguages()
                   ?? OcrEngine.TryCreateFromLanguage(new global::Windows.Globalization.Language("en-US"));
        }

        private static bool _available;

        public static bool Available
        {
            get
            {
                // Asked after every capture. Only a yes is remembered: a language can be installed meanwhile.
                if (_available) return true;
                try { return _available = CreateEngine() != null; }
                catch (Exception) { return false; }
            }
        }

        public static async Task<string> RecognizeAsync(Bitmap image)
        {
            var engine = CreateEngine();
            if (engine == null)
                throw new InvalidOperationException(
                    "Nenhum idioma de OCR está instalado no Windows. Instale um pacote de idioma em Configurações > Hora e idioma.");

            int limit = (int)OcrEngine.MaxImageDimension;
            var tiles = OcrTiles.Split(image.PixelSize, limit);
            if (tiles.Count > 1)
            {
                // One at a time: a long scrolling capture takes hundreds of MB.
                var text = new List<string>();
                foreach (var tile in tiles)
                {
                    var found = await RecognizeAsync(engine, ImageUtil.ToBgra(image, tile.Area), tile.Area.Width, tile.Area.Height);
                    foreach (var line in found.Lines)
                    {
                        string kept = OwnText(line, tile);
                        if (kept.Length > 0) text.Add(kept);
                    }
                }
                return string.Join(Environment.NewLine, text);
            }

            // Windows OCR works best on text at least ~20px tall: upscale small captures.
            int maxSide = Math.Max(image.PixelSize.Width, image.PixelSize.Height);
            double scale = maxSide < 1200 ? Math.Min(2.0, limit / (double)maxSide) : 1.0;
            Bitmap? scaled = null;
            if (scale > 1.01)
            {
                scaled = image.CreateScaledBitmap(new PixelSize(
                    Math.Max(1, (int)Math.Round(image.PixelSize.Width * scale)),
                    Math.Max(1, (int)Math.Round(image.PixelSize.Height * scale))), BitmapInterpolationMode.HighQuality);
            }

            try
            {
                var input = scaled ?? image;
                var result = await RecognizeAsync(engine, ImageUtil.ToBgra(input), input.PixelSize.Width, input.PixelSize.Height);
                return string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            }
            finally
            {
                scaled?.Dispose();
            }
        }

        private static async Task<OcrResult> RecognizeAsync(OcrEngine engine, byte[] bgra, int width, int height)
        {
            Premultiply(bgra);
            using var bitmap = WinImaging.SoftwareBitmap.CreateCopyFromBuffer(
                CryptographicBuffer.CreateFromByteArray(bgra),
                WinImaging.BitmapPixelFormat.Bgra8, width, height, WinImaging.BitmapAlphaMode.Premultiplied);
            return await engine.RecognizeAsync(bitmap);
        }

        /// <summary>The words of a line that belong to this tile and not to the next one, which sees them too.</summary>
        private static string OwnText(OcrLine line, OcrTiles.Tile tile)
        {
            if (line.Words.Count == 0) return "";
            // All words share the height of the line, so that a line is never split between two bands.
            double top = line.Words.Min(w => w.BoundingRect.Top), bottom = line.Words.Max(w => w.BoundingRect.Bottom);
            var own = line.Words.Where(w => tile.Owns(w.BoundingRect.X + w.BoundingRect.Width / 2, (top + bottom) / 2)).ToList();
            return own.Count == line.Words.Count ? line.Text : string.Join(" ", own.Select(w => w.Text));
        }

        private static void Premultiply(byte[] bgra)
        {
            for (int i = 0; i < bgra.Length; i += 4)
            {
                int a = bgra[i + 3];
                if (a == 255) continue;
                bgra[i] = (byte)(bgra[i] * a / 255);
                bgra[i + 1] = (byte)(bgra[i + 1] * a / 255);
                bgra[i + 2] = (byte)(bgra[i + 2] * a / 255);
            }
        }
    }
}
