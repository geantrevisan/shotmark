using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using ShotMark.Core;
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

            // Windows OCR works best on text at least ~20px tall: upscale small captures,
            // and stay under the engine's size limit.
            double scale = 1.0;
            int maxSide = Math.Max(image.PixelSize.Width, image.PixelSize.Height);
            if (maxSide < 1200) scale = 2.0;
            uint limit = OcrEngine.MaxImageDimension;
            if (maxSide * scale > limit) scale = limit / (double)maxSide;

            Bitmap input = image;
            Bitmap? scaled = null;
            if (Math.Abs(scale - 1.0) > 0.01)
            {
                int sw = Math.Max(1, Math.Min((int)limit, (int)Math.Round(image.PixelSize.Width * scale)));
                int sh = Math.Max(1, Math.Min((int)limit, (int)Math.Round(image.PixelSize.Height * scale)));
                scaled = image.CreateScaledBitmap(new PixelSize(sw, sh), BitmapInterpolationMode.HighQuality);
                input = scaled;
            }

            try
            {
                int w = input.PixelSize.Width, h = input.PixelSize.Height;
                byte[] bgra = ImageUtil.ToBgra(input);
                Premultiply(bgra);

                using var bitmap = WinImaging.SoftwareBitmap.CreateCopyFromBuffer(
                    CryptographicBuffer.CreateFromByteArray(bgra),
                    WinImaging.BitmapPixelFormat.Bgra8, w, h, WinImaging.BitmapAlphaMode.Premultiplied);
                var result = await engine.RecognizeAsync(bitmap);

                return string.Join(Environment.NewLine, result.Lines.Select(l => l.Text));
            }
            finally
            {
                scaled?.Dispose();
            }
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
