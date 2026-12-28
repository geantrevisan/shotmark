using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using ShotMark.Core;

namespace ShotMark.Platform.Linux
{
    /// <summary>Text recognition through the Tesseract command-line program.</summary>
    internal static class TesseractOcr
    {
        private static string[]? s_languages;

        public static bool Available => LinuxTools.Which("tesseract") != null;

        public static Task<string> RecognizeAsync(Bitmap image)
        {
            string? tesseract = LinuxTools.Which("tesseract");
            if (tesseract == null)
                throw new InvalidOperationException(
                    "O Tesseract não está instalado. Para reconhecer texto, instale os pacotes tesseract-ocr e tesseract-ocr-por " +
                    "(por exemplo: sudo apt install tesseract-ocr tesseract-ocr-por).");

            // Like the Windows engine, Tesseract reads small text much better when it is enlarged first.
            Bitmap input = image;
            int maxSide = Math.Max(image.PixelSize.Width, image.PixelSize.Height);
            if (maxSide > 0 && maxSide < 1200)
                input = image.CreateScaledBitmap(new PixelSize(image.PixelSize.Width * 2, image.PixelSize.Height * 2), BitmapInterpolationMode.HighQuality);
            byte[] png = ImageUtil.EncodePngFast(input);
            if (!ReferenceEquals(input, image)) input.Dispose();

            return Task.Run(() => Recognize(tesseract, png));
        }

        private static string Recognize(string tesseract, byte[] png)
        {
            string languages = PickLanguages(tesseract);
            string file = TempFolder.NewFile("ocr", ".png");
            try
            {
                File.WriteAllBytes(file, png);
                // Its four threads wait for each other in a loop: with the processor busy, half a second becomes half a minute.
                var result = LinuxTools.Run(tesseract, new[] { file, "stdout", "-l", languages }, timeoutMs: 60000, variable: ("OMP_THREAD_LIMIT", "1"));
                if (!result.Ok)
                    throw new InvalidOperationException("O Tesseract não conseguiu ler a imagem: " + LastLine(result.Error));

                var lines = Encoding.UTF8.GetString(result.Output).Replace("\f", "").Split('\n')
                    .Select(l => l.TrimEnd()).Where(l => l.Length > 0);
                return string.Join(Environment.NewLine, lines);
            }
            finally
            {
                try { File.Delete(file); } catch (Exception) { }
            }
        }

        /// <summary>Portuguese plus English when installed, otherwise whatever language data exists.</summary>
        private static string PickLanguages(string tesseract)
        {
            if (s_languages == null)
            {
                var result = LinuxTools.Run(tesseract, new[] { "--list-langs" });
                // The first line is a header ("List of available languages in ... (n):").
                s_languages = Encoding.UTF8.GetString(result.Output).Split('\n')
                    .Select(l => l.Trim()).Where(l => l.Length > 0 && !l.Contains(' ') && !l.Contains(':') && l != "osd").ToArray();
            }

            var wanted = new List<string>();
            if (s_languages.Contains("por")) wanted.Add("por");
            if (s_languages.Contains("eng")) wanted.Add("eng");
            if (wanted.Count == 0 && s_languages.Length > 0) wanted.Add(s_languages[0]);
            if (wanted.Count == 0)
            {
                s_languages = null; // look again next time: the user may install one meanwhile
                throw new InvalidOperationException(
                    "Nenhum idioma do Tesseract está instalado. Instale o pacote tesseract-ocr-por (por exemplo: sudo apt install tesseract-ocr-por).");
            }
            return string.Join("+", wanted);
        }

        private static string LastLine(string text)
        {
            string[] lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return lines.Length > 0 ? lines[^1].Trim() : "erro desconhecido";
        }
    }
}
