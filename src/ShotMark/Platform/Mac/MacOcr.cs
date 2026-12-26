using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using ShotMark.Core;
using ShotMark.Services;

namespace ShotMark.Platform.Mac
{
    /// <summary>
    /// Text recognition with the Vision framework built into macOS 10.15+ (no extra download),
    /// falling back to a tesseract executable when Vision is missing or fails.
    /// </summary>
    internal static unsafe class MacOcr
    {
        public static bool VisionSupported => OperatingSystem.IsMacOSVersionAtLeast(10, 15);

        public static bool Available => VisionSupported || MacTools.Find("tesseract") != null;

        public static Task<string> RecognizeAsync(Bitmap image)
        {
            int width = image.PixelSize.Width, height = image.PixelSize.Height;
            byte[] bgra = ImageUtil.ToBgra(image);

            return Task.Run(() =>
            {
                Exception? visionError = null;
                if (VisionSupported)
                {
                    try
                    {
                        return RecognizeWithVision(bgra, width, height);
                    }
                    catch (Exception ex)
                    {
                        visionError = ex;
                        Log.Error("OCR (Vision)", ex);
                    }
                }

                string? tesseract = MacTools.Find("tesseract");
                if (tesseract != null) return RecognizeWithTesseract(tesseract, image);

                if (visionError != null)
                    throw new InvalidOperationException("Não foi possível reconhecer o texto: " + visionError.Message, visionError);
                throw new InvalidOperationException(
                    "O reconhecimento de texto requer o macOS 10.15 ou mais recente, ou o Tesseract instalado (brew install tesseract tesseract-lang).");
            });
        }

        private readonly record struct Line(string Text, double Top, double Bottom, double Left);

        private static string RecognizeWithVision(byte[] bgra, int width, int height)
        {
            using var pool = ObjC.Pool.Create();
            IntPtr handlerClass = ObjC.Class("VNImageRequestHandler");
            IntPtr requestClass = ObjC.Class("VNRecognizeTextRequest");
            if (handlerClass == IntPtr.Zero || requestClass == IntPtr.Zero)
                throw new InvalidOperationException("O framework Vision não está disponível nesta versão do macOS.");

            IntPtr cgImage = CreateImage(bgra, width, height);
            if (cgImage == IntPtr.Zero) throw new InvalidOperationException("Não foi possível preparar a imagem para o OCR.");
            try
            {
                // Portuguese is only known to newer Vision revisions (macOS 11+); when the preferred
                // languages are refused, a second pass uses the framework defaults.
                List<Line>? lines = Perform(handlerClass, requestClass, cgImage, withLanguages: true)
                                    ?? Perform(handlerClass, requestClass, cgImage, withLanguages: false);
                if (lines == null) throw new InvalidOperationException("O Vision não conseguiu analisar a imagem.");
                return Join(lines);
            }
            finally
            {
                CF.CGImageRelease(cgImage);
            }
        }

        /// <summary>Null when the request failed.</summary>
        private static List<Line>? Perform(IntPtr handlerClass, IntPtr requestClass, IntPtr cgImage, bool withLanguages)
        {
            IntPtr handler = IntPtr.Zero, request = IntPtr.Zero;
            IntPtr pt = IntPtr.Zero, en = IntPtr.Zero;
            try
            {
                IntPtr options = ObjC.Send(ObjC.Class("NSDictionary"), ObjC.Sel("dictionary"));
                handler = ObjC.Send(ObjC.Send(handlerClass, ObjC.Sel("alloc")), ObjC.Sel("initWithCGImage:options:"), cgImage, options);
                request = ObjC.New(requestClass);
                if (handler == IntPtr.Zero || request == IntPtr.Zero) return null;

                ObjC.SendInt(request, ObjC.Sel("setRecognitionLevel:"), 0); // VNRequestTextRecognitionLevelAccurate
                ObjC.SendBool(request, ObjC.Sel("setUsesLanguageCorrection:"), 1);
                if (withLanguages)
                {
                    pt = CF.Str("pt-BR");
                    en = CF.Str("en-US");
                    IntPtr languages = ObjC.Send(ObjC.Class("NSMutableArray"), ObjC.Sel("array"));
                    ObjC.Send(languages, ObjC.Sel("addObject:"), pt);
                    ObjC.Send(languages, ObjC.Sel("addObject:"), en);
                    ObjC.Send(request, ObjC.Sel("setRecognitionLanguages:"), languages);
                }

                IntPtr requests = ObjC.Send(ObjC.Class("NSArray"), ObjC.Sel("arrayWithObject:"), request);
                if (ObjC.GetBoolError(handler, ObjC.Sel("performRequests:error:"), requests, out IntPtr error) == 0)
                {
                    string? description = error != IntPtr.Zero ? CF.ToString(ObjC.Send(error, ObjC.Sel("localizedDescription"))) : null;
                    Log.Info("Vision performRequests falhou" + (withLanguages ? " (pt-BR, en-US)" : "") + ": " + (description ?? "sem detalhes"));
                    return null;
                }

                var lines = new List<Line>();
                IntPtr results = ObjC.Send(request, ObjC.Sel("results"));
                nint count = results == IntPtr.Zero ? 0 : ObjC.GetInt(results, ObjC.Sel("count"));
                for (nint i = 0; i < count; i++)
                {
                    IntPtr observation = ObjC.SendInt(results, ObjC.Sel("objectAtIndex:"), i);
                    if (observation == IntPtr.Zero) continue;
                    IntPtr candidates = ObjC.SendInt(observation, ObjC.Sel("topCandidates:"), 1);
                    if (candidates == IntPtr.Zero || ObjC.GetInt(candidates, ObjC.Sel("count")) < 1) continue;
                    IntPtr candidate = ObjC.SendInt(candidates, ObjC.Sel("objectAtIndex:"), 0);
                    string? text = candidate == IntPtr.Zero ? null : CF.ToString(ObjC.Send(candidate, ObjC.Sel("string")));
                    if (string.IsNullOrEmpty(text)) continue;

                    // Corners instead of boundingBox: a CGPoint comes back in registers on both
                    // architectures, a CGRect would need objc_msgSend_stret on x86_64.
                    // Normalised coordinates with the origin at the bottom-left of the image.
                    CGPoint topLeft = ObjC.GetPoint(observation, ObjC.Sel("topLeft"));
                    CGPoint bottomLeft = ObjC.GetPoint(observation, ObjC.Sel("bottomLeft"));
                    lines.Add(new Line(text, 1 - topLeft.Y, 1 - bottomLeft.Y, topLeft.X));
                }
                return lines;
            }
            finally
            {
                ObjC.Release(request);
                ObjC.Release(handler);
                CF.Release(pt);
                CF.Release(en);
            }
        }

        /// <summary>Top to bottom; pieces on the same visual row go left to right on one line.</summary>
        private static string Join(List<Line> lines)
        {
            if (lines.Count == 0) return "";
            var ordered = lines.OrderBy(l => (l.Top + l.Bottom) / 2).ToList();
            var rows = new List<List<Line>>();
            foreach (var line in ordered)
            {
                double centre = (line.Top + line.Bottom) / 2;
                List<Line>? row = rows.Count > 0 ? rows[^1] : null;
                if (row != null)
                {
                    Line first = row[0];
                    double rowCentre = (first.Top + first.Bottom) / 2;
                    double rowHeight = Math.Max(first.Bottom - first.Top, 0.0001);
                    if (Math.Abs(centre - rowCentre) < rowHeight * 0.5)
                    {
                        row.Add(line);
                        continue;
                    }
                }
                rows.Add(new List<Line> { line });
            }
            return string.Join(Environment.NewLine,
                rows.Select(r => string.Join(" ", r.OrderBy(l => l.Left).Select(l => l.Text))));
        }

        /// <summary>CGImage owning a copy of the pixels (BGRA, alpha ignored). Release with CGImageRelease.</summary>
        private static IntPtr CreateImage(byte[] bgra, int width, int height)
        {
            if (width <= 0 || height <= 0 || bgra.Length < width * height * 4) return IntPtr.Zero;
            IntPtr data = IntPtr.Zero, provider = IntPtr.Zero, space = IntPtr.Zero;
            try
            {
                fixed (byte* p = bgra) data = CF.CFDataCreate(IntPtr.Zero, p, width * height * 4);
                if (data == IntPtr.Zero) return IntPtr.Zero;
                provider = CF.CGDataProviderCreateWithCFData(data);
                space = CF.CGColorSpaceCreateDeviceRGB();
                if (provider == IntPtr.Zero || space == IntPtr.Zero) return IntPtr.Zero;
                return CF.CGImageCreate((nuint)width, (nuint)height, 8, 32, (nuint)(width * 4), space, CF.BgraOpaque,
                    provider, IntPtr.Zero, false, 0 /* kCGRenderingIntentDefault */);
            }
            finally
            {
                if (provider != IntPtr.Zero) CF.CGDataProviderRelease(provider);
                if (space != IntPtr.Zero) CF.CGColorSpaceRelease(space);
                CF.Release(data);
            }
        }

        private static string RecognizeWithTesseract(string tesseract, Bitmap image)
        {
            string file = Path.Combine(Path.GetTempPath(), "shotmark-ocr-" + Guid.NewGuid().ToString("N") + ".png");
            try
            {
                File.WriteAllBytes(file, ImageUtil.EncodePngFast(image));
                string? text = RunTesseract(tesseract, file, "por+eng") ?? RunTesseract(tesseract, file, "eng") ?? RunTesseract(tesseract, file, null);
                if (text == null)
                    throw new InvalidOperationException("O Tesseract não conseguiu ler a imagem. Verifique a instalação (brew install tesseract tesseract-lang).");
                return text.Replace("\f", "").TrimEnd();
            }
            finally
            {
                try { File.Delete(file); } catch (Exception) { /* temp file */ }
            }
        }

        private static string? RunTesseract(string tesseract, string file, string? languages)
        {
            var psi = new ProcessStartInfo(tesseract)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            psi.ArgumentList.Add(file);
            psi.ArgumentList.Add("stdout");
            if (languages != null)
            {
                psi.ArgumentList.Add("-l");
                psi.ArgumentList.Add(languages);
            }
            using var process = Process.Start(psi);
            if (process == null) return null;
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            string output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(60000))
            {
                try { process.Kill(); } catch (Exception) { /* already gone */ }
                return null;
            }
            return process.ExitCode == 0 ? output : null;
        }
    }
}
