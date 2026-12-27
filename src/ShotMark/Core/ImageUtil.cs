using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;
using Simd = System.Numerics.Vector;

namespace ShotMark.Core
{
    /// <summary>
    /// Image helpers. Images are immutable values at 96 DPI (1 unit == 1 pixel) that are shared freely:
    /// every operation returns a new bitmap and nothing here disposes a bitmap it was given.
    /// Raw pixels are always straight (non-premultiplied) BGRA, top-down, stride = width * 4.
    /// Only <see cref="Flatten"/> needs the UI thread (it draws with Avalonia); the rest is thread-safe.
    /// </summary>
    public static class ImageUtil
    {
        public static readonly Vector Dpi = new Vector(96, 96);

        // ---- raw pixels ---------------------------------------------------------------

        /// <summary>Creates an image from straight BGRA pixels (the array is copied).</summary>
        public static Bitmap FromBgra(byte[] bgra, int width, int height)
        {
            if (width < 1 || height < 1) throw new ArgumentException("Imagem vazia.");
            if (bgra.Length < (long)width * height * 4) throw new ArgumentException("Dados de imagem incompletos.", nameof(bgra));

            // Screenshots are opaque: saying so lets the renderer skip blending and keeps the pixels exact.
            bool opaque = IsOpaque(bgra.AsSpan(0, width * height * 4));

            var handle = GCHandle.Alloc(bgra, GCHandleType.Pinned);
            try
            {
                return new Bitmap(PixelFormat.Bgra8888, opaque ? AlphaFormat.Opaque : AlphaFormat.Unpremul,
                    handle.AddrOfPinnedObject(), new PixelSize(width, height), Dpi, width * 4);
            }
            finally
            {
                handle.Free();
            }
        }

        private const uint AlphaMask = 0xFF000000;

        /// <summary>True when every pixel has alpha 255.</summary>
        public static bool IsOpaque(ReadOnlySpan<byte> bgra)
        {
            var pixels = MemoryMarshal.Cast<byte, uint>(bgra);
            var blocks = MemoryMarshal.Cast<uint, System.Numerics.Vector<uint>>(pixels);
            var mask = new System.Numerics.Vector<uint>(AlphaMask);
            foreach (var v in blocks)
            {
                if (!Simd.EqualsAll(v & mask, mask)) return false;
            }
            foreach (uint p in pixels.Slice(blocks.Length * System.Numerics.Vector<uint>.Count))
            {
                if ((p & AlphaMask) != AlphaMask) return false;
            }
            return true;
        }

        /// <summary>Sets the alpha of every pixel to 255, in place.</summary>
        public static void MakeOpaque(Span<byte> bgra)
        {
            var pixels = MemoryMarshal.Cast<byte, uint>(bgra);
            var blocks = MemoryMarshal.Cast<uint, System.Numerics.Vector<uint>>(pixels);
            var mask = new System.Numerics.Vector<uint>(AlphaMask);
            for (int i = 0; i < blocks.Length; i++) blocks[i] |= mask;
            for (int i = blocks.Length * System.Numerics.Vector<uint>.Count; i < pixels.Length; i++) pixels[i] |= AlphaMask;
        }

        /// <summary>The image's pixels as straight BGRA, top-down, stride = width * 4.</summary>
        public static byte[] ToBgra(Bitmap image) =>
            ToBgra(image, new PixelRect(0, 0, image.PixelSize.Width, image.PixelSize.Height));

        /// <summary>The pixels of one area of the image (clamped to the image) as straight BGRA.</summary>
        public static byte[] ToBgra(Bitmap image, PixelRect area)
        {
            area = Clamp(area, image);
            if (area.Width < 1 || area.Height < 1) return Array.Empty<byte>();
            var result = GC.AllocateUninitializedArray<byte>(area.Width * area.Height * 4);

            if (TryCopyNative(image, area, result)) return result;

            // A bitmap whose memory cannot be read directly (unusual format): go through PNG.
            using var ms = new MemoryStream();
            image.Save(ms);
            ms.Position = 0;
            var all = DecodeToBgra(ms, out int w, out int h);
            for (int y = 0; y < area.Height; y++)
            {
                Buffer.BlockCopy(all, ((area.Y + y) * w + area.X) * 4, result, y * area.Width * 4, area.Width * 4);
            }
            return result;
        }

        private static unsafe bool TryCopyNative(Bitmap image, PixelRect area, byte[] result)
        {
            if (!(image.Format is PixelFormat format) || !(image.AlphaFormat is AlphaFormat alpha)) return false;
            bool bgra = format == PixelFormat.Bgra8888;
            if (!bgra && format != PixelFormat.Rgba8888) return false;

            try
            {
                fixed (byte* p = result)
                {
                    image.CopyPixels(area, (IntPtr)p, result.Length, area.Width * 4);
                    byte* end = p + result.Length;
                    if (!bgra)
                    {
                        for (byte* q = p; q < end; q += 4)
                        {
                            byte t = q[0]; q[0] = q[2]; q[2] = t;
                        }
                    }
                    if (alpha == AlphaFormat.Premul)
                    {
                        for (byte* q = p; q < end; q += 4)
                        {
                            int a = q[3];
                            if (a == 255) continue;
                            if (a == 0) { q[0] = q[1] = q[2] = 0; continue; }
                            q[0] = (byte)Math.Min(255, (q[0] * 255 + a / 2) / a);
                            q[1] = (byte)Math.Min(255, (q[1] * 255 + a / 2) / a);
                            q[2] = (byte)Math.Min(255, (q[2] * 255 + a / 2) / a);
                        }
                    }
                    else if (alpha == AlphaFormat.Opaque)
                    {
                        MakeOpaque(result);
                    }
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>The part of <paramref name="r"/> that lies inside the image (width/height 0 when nothing does).</summary>
        public static PixelRect Clamp(PixelRect r, Bitmap image)
        {
            int x1 = Math.Max(0, r.X), y1 = Math.Max(0, r.Y);
            int x2 = Math.Min(image.PixelSize.Width, r.X + r.Width), y2 = Math.Min(image.PixelSize.Height, r.Y + r.Height);
            return new PixelRect(x1, y1, Math.Max(0, x2 - x1), Math.Max(0, y2 - y1));
        }

        // ---- basics -------------------------------------------------------------------

        /// <summary>
        /// Returns an independent BGRA copy at 96 DPI so that 1 unit == 1 image pixel.
        /// </summary>
        public static Bitmap Normalize(Bitmap source, bool dropAlpha = false)
        {
            var pixels = ToBgra(source);
            if (dropAlpha)
            {
                MakeOpaque(pixels);
            }
            return FromBgra(pixels, source.PixelSize.Width, source.PixelSize.Height);
        }

        public static Bitmap Crop(Bitmap source, PixelRect rect)
        {
            var r = Clamp(rect, source);
            if (r.Width < 1 || r.Height < 1) throw new ArgumentException("A área de recorte está fora da imagem.", nameof(rect));
            return FromBgra(ToBgra(source, r), r.Width, r.Height);
        }

        /// <summary>Draws the image and its annotations into a single bitmap. UI thread only.</summary>
        public static Bitmap Flatten(Bitmap image, IEnumerable<Annotation> annotations)
        {
            int w = image.PixelSize.Width, h = image.PixelSize.Height;
            var ctx = new RenderContext { BaseImage = image };
            var rtb = new RenderTargetBitmap(new PixelSize(w, h), Dpi);
            using (var dc = rtb.CreateDrawingContext())
            {
                dc.DrawImage(image, new Rect(0, 0, w, h));
                foreach (var a in annotations)
                {
                    if (a.Visible) a.Draw(dc, ctx);
                }
            }
            return rtb;
        }

        // ---- image operations (rotate / flip / resize / frame) -----------------------

        /// <summary>Rotates by +90 (clockwise) or -90 degrees (any multiple of 90 works).</summary>
        public static Bitmap Rotate(Bitmap image, int degrees)
        {
            int turns = ((degrees % 360) + 360) % 360;
            if (turns % 90 != 0) throw new ArgumentException("A rotação deve ser múltipla de 90 graus.", nameof(degrees));
            turns /= 90;
            int w = image.PixelSize.Width, h = image.PixelSize.Height;
            var src = ToBgra(image);
            if (turns == 0) return FromBgra(src, w, h);

            int nw = turns == 2 ? w : h, nh = turns == 2 ? h : w;
            var dst = new byte[src.Length];
            unsafe
            {
                fixed (byte* ps = src, pd = dst)
                {
                    uint* s = (uint*)ps, d = (uint*)pd;
                    for (int y = 0; y < h; y++)
                    {
                        for (int x = 0; x < w; x++)
                        {
                            int nx, ny;
                            switch (turns)
                            {
                                case 1: nx = h - 1 - y; ny = x; break;          // clockwise
                                case 2: nx = w - 1 - x; ny = h - 1 - y; break;
                                default: nx = y; ny = w - 1 - x; break;         // counter-clockwise
                            }
                            d[ny * nw + nx] = s[y * w + x];
                        }
                    }
                }
            }
            return FromBgra(dst, nw, nh);
        }

        public static Bitmap Flip(Bitmap image, bool horizontal)
        {
            int w = image.PixelSize.Width, h = image.PixelSize.Height;
            var src = ToBgra(image);
            var dst = new byte[src.Length];
            if (!horizontal)
            {
                for (int y = 0; y < h; y++) Buffer.BlockCopy(src, y * w * 4, dst, (h - 1 - y) * w * 4, w * 4);
            }
            else
            {
                unsafe
                {
                    fixed (byte* ps = src, pd = dst)
                    {
                        uint* s = (uint*)ps, d = (uint*)pd;
                        for (int y = 0; y < h; y++)
                        {
                            uint* row = s + y * w, outRow = d + y * w;
                            for (int x = 0; x < w; x++) outRow[w - 1 - x] = row[x];
                        }
                    }
                }
            }
            return FromBgra(dst, w, h);
        }

        public static Bitmap Resize(Bitmap image, int width, int height)
        {
            width = Math.Max(1, width);
            height = Math.Max(1, height);
            return Scale(image, width, height);
        }

        private static Bitmap Scale(Bitmap image, int width, int height)
        {
            var size = new PixelSize(width, height);
            try
            {
                return image.CreateScaledBitmap(size, BitmapInterpolationMode.HighQuality);
            }
            catch (Exception)
            {
                // Only plain bitmaps can be scaled directly (not the result of Flatten, for instance).
                return Normalize(image).CreateScaledBitmap(size, BitmapInterpolationMode.HighQuality);
            }
        }

        /// <summary>
        /// The annotated image, drawn already reduced to at most <paramref name="maxSize"/> pixels on its longest
        /// side (the library preview: no full-size copy of the capture is made). UI thread only.
        /// </summary>
        public static Bitmap FlattenPreview(Bitmap image, IEnumerable<Annotation> annotations, int maxSize)
        {
            int w = image.PixelSize.Width, h = image.PixelSize.Height;
            double scale = Math.Min(1.0, (double)maxSize / Math.Max(w, h));
            var size = new PixelSize(Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)));
            var ctx = new RenderContext { BaseImage = image };
            var rtb = new RenderTargetBitmap(size, Dpi);
            using (var dc = rtb.CreateDrawingContext())
            using (dc.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality }))
            using (dc.PushTransform(Matrix.CreateScale((double)size.Width / w, (double)size.Height / h)))
            {
                dc.DrawImage(image, new Rect(0, 0, w, h));
                foreach (var a in annotations)
                {
                    if (a.Visible) a.Draw(dc, ctx);
                }
            }
            return rtb;
        }

        /// <summary>Surrounds the image with a solid border.</summary>
        public static Bitmap AddBorder(Bitmap image, int thickness, Color color)
        {
            thickness = Math.Max(0, thickness);
            int iw = image.PixelSize.Width, ih = image.PixelSize.Height;
            int w = iw + thickness * 2, h = ih + thickness * 2;
            var src = ToBgra(image);
            var dst = new byte[w * h * 4];
            for (int i = 0; i < dst.Length; i += 4)
            {
                dst[i] = color.B; dst[i + 1] = color.G; dst[i + 2] = color.R; dst[i + 3] = color.A;
            }
            for (int y = 0; y < ih; y++)
            {
                int so = y * iw * 4, d0 = ((y + thickness) * w + thickness) * 4;
                for (int x = 0; x < iw; x++, so += 4, d0 += 4)
                {
                    int a = src[so + 3];
                    if (a == 255)
                    {
                        dst[d0] = src[so]; dst[d0 + 1] = src[so + 1]; dst[d0 + 2] = src[so + 2]; dst[d0 + 3] = 255;
                    }
                    else if (a > 0)
                    {
                        // Source-over on the border colour (both straight alpha).
                        double sa = a / 255.0, da = dst[d0 + 3] / 255.0;
                        double oa = sa + da * (1 - sa);
                        for (int c = 0; c < 3; c++)
                        {
                            dst[d0 + c] = (byte)Math.Round((src[so + c] * sa + dst[d0 + c] * da * (1 - sa)) / oa);
                        }
                        dst[d0 + 3] = (byte)Math.Round(oa * 255);
                    }
                }
            }
            return FromBgra(dst, w, h);
        }

        /// <summary>Adds a transparent margin with a soft drop shadow (keep PNG to preserve it).</summary>
        public static Bitmap AddShadow(Bitmap image, int margin)
        {
            margin = Math.Max(0, margin);
            int iw = image.PixelSize.Width, ih = image.PixelSize.Height;
            int w = iw + margin * 2, h = ih + margin * 2;

            using var source = ToSkBitmap(ToBgra(image), iw, ih);
            var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info) ?? throw new InvalidOperationException("Não foi possível criar a imagem.");
            var canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);

            // Same shadow as before: blur 0.9 × margin, 0.25 × margin straight down, 45 % black.
            float sigma = Math.Max(0.1f, margin * 0.9f / 3f);
            using (var paint = new SKPaint { IsAntialias = true })
            {
                paint.ImageFilter = SKImageFilter.CreateDropShadow(0, margin * 0.25f, sigma, sigma, new SKColor(0, 0, 0, (byte)Math.Round(255 * 0.45)));
                canvas.DrawBitmap(source, margin, margin, paint);
            }
            canvas.Flush();

            var pixels = new byte[w * h * 4];
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                if (!surface.ReadPixels(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul), handle.AddrOfPinnedObject(), w * 4, 0, 0))
                    throw new InvalidOperationException("Não foi possível ler a imagem.");
            }
            finally
            {
                handle.Free();
            }
            return FromBgra(pixels, w, h);
        }

        public static Bitmap Thumbnail(Bitmap image, int maxSize)
        {
            double scale = Math.Min(1.0, (double)maxSize / Math.Max(image.PixelSize.Width, image.PixelSize.Height));
            if (scale >= 1.0) return image;
            return Scale(image, Math.Max(1, (int)Math.Round(image.PixelSize.Width * scale)), Math.Max(1, (int)Math.Round(image.PixelSize.Height * scale)));
        }

        /// <summary>
        /// One area of the image reduced to <paramref name="width"/> × <paramref name="height"/> pixels, each the
        /// average of the block it replaces (the building block of pixelate and blur).
        /// </summary>
        public static Bitmap Downsample(Bitmap image, PixelRect area, int width, int height)
        {
            area = Clamp(area, image);
            if (area.Width < 1 || area.Height < 1) throw new ArgumentException("A área está fora da imagem.", nameof(area));
            width = Math.Max(1, Math.Min(width, area.Width));
            height = Math.Max(1, Math.Min(height, area.Height));
            var src = ToBgra(image, area);
            var dst = new byte[width * height * 4];
            int sw = area.Width, sh = area.Height;

            for (int ty = 0; ty < height; ty++)
            {
                int y0 = (int)((long)ty * sh / height), y1 = Math.Max(y0 + 1, (int)(((long)ty + 1) * sh / height));
                for (int tx = 0; tx < width; tx++)
                {
                    int x0 = (int)((long)tx * sw / width), x1 = Math.Max(x0 + 1, (int)(((long)tx + 1) * sw / width));
                    long b = 0, g = 0, r = 0, a = 0;
                    for (int y = y0; y < y1; y++)
                    {
                        int o = (y * sw + x0) * 4;
                        for (int x = x0; x < x1; x++, o += 4)
                        {
                            int pa = src[o + 3];
                            b += src[o] * pa; g += src[o + 1] * pa; r += src[o + 2] * pa; a += pa;
                        }
                    }
                    int count = (x1 - x0) * (y1 - y0), d = (ty * width + tx) * 4;
                    if (a > 0)
                    {
                        dst[d] = (byte)((b + a / 2) / a);
                        dst[d + 1] = (byte)((g + a / 2) / a);
                        dst[d + 2] = (byte)((r + a / 2) / a);
                        dst[d + 3] = (byte)((a + count / 2) / count);
                    }
                }
            }
            return FromBgra(dst, width, height);
        }

        // ---- files --------------------------------------------------------------------

        /// <summary>PNG with the best compression, for files the user keeps or shares.</summary>
        public static byte[] EncodePng(Bitmap image)
        {
            using var ms = new MemoryStream();
            image.Save(ms);
            return ms.ToArray();
        }

        /// <summary>
        /// PNG several times faster to make than <see cref="EncodePng"/>, for a slightly larger file: the
        /// same pixels, for the clipboard and the library, where the user is waiting.
        /// </summary>
        public static byte[] EncodePngFast(Bitmap image)
        {
            int w = image.PixelSize.Width, h = image.PixelSize.Height;
            var pixels = ToBgra(image);
            var info = new SKImageInfo(w, h, SKColorType.Bgra8888, IsOpaque(pixels) ? SKAlphaType.Opaque : SKAlphaType.Unpremul);
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                using var pixmap = new SKPixmap(info, handle.AddrOfPinnedObject(), w * 4);
                using var data = pixmap.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Up, 1));
                return data != null ? data.ToArray() : EncodePng(image);
            }
            finally
            {
                handle.Free();
            }
        }

        // Images never change, so the PNG of one is made once: the clipboard and the library share it, and
        // saving again after every edit costs nothing. An entry goes away together with its image.
        private static readonly ConditionalWeakTable<Bitmap, Lazy<byte[]>> PngCache = new ConditionalWeakTable<Bitmap, Lazy<byte[]>>();

        /// <summary><see cref="EncodePngFast"/> remembered for as long as the image lives. Do not change the returned array.</summary>
        public static byte[] CachedPng(Bitmap image)
        {
            // The factory must not capture the image strongly from the cached value once it has run.
            var lazy = PngCache.GetValue(image, static img =>
            {
                var weak = new WeakReference<Bitmap>(img);
                return new Lazy<byte[]>(() => weak.TryGetTarget(out var target) ? EncodePngFast(target) : Array.Empty<byte>());
            });
            try
            {
                byte[] png = lazy.Value;
                GC.KeepAlive(image);
                return png;
            }
            catch (Exception)
            {
                PngCache.Remove(image); // e.g. out of memory: the next save must try again
                throw;
            }
        }

        /// <summary>Remembers the PNG an image was just read from.</summary>
        internal static void RememberPng(Bitmap image, byte[] png) => PngCache.AddOrUpdate(image, new Lazy<byte[]>(png));

        /// <summary>JPEG bytes; transparent areas become white (JPEG has no alpha channel).</summary>
        public static byte[] EncodeJpeg(Bitmap image, int quality)
        {
            int w = image.PixelSize.Width, h = image.PixelSize.Height;
            var pixels = ToBgra(image);
            FlattenOnWhite(pixels);
            using var bmp = ToSkBitmap(pixels, w, h, SKAlphaType.Opaque);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Jpeg, Math.Max(1, Math.Min(100, quality)))
                ?? throw new InvalidOperationException("Não foi possível gerar o JPEG.");
            return data.ToArray();
        }

        public static Bitmap Decode(Stream stream)
        {
            // Copy to memory so the source stream can be closed right away.
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            ms.Position = 0;
            var pixels = DecodeToBgra(ms, out int w, out int h);
            return FromBgra(pixels, w, h);
        }

        public static Bitmap LoadFile(string path)
        {
            using var fs = SafeFile.OpenShared(path);
            return Decode(fs);
        }

        /// <summary>Saves an image; the encoder is chosen from the file extension.</summary>
        public static void SaveImage(Bitmap image, string path)
        {
            byte[] bytes;
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".jpg":
                case ".jpeg":
                    bytes = EncodeJpeg(image, Math.Max(10, Math.Min(100, AppSettings.Current.JpegQuality)));
                    break;
                case ".bmp":
                {
                    // No alpha channel in this format.
                    var pixels = ToBgra(image);
                    FlattenOnWhite(pixels);
                    bytes = EncodeBmp(pixels, image.PixelSize.Width, image.PixelSize.Height);
                    break;
                }
                case ".gif":
                {
                    var pixels = ToBgra(image);
                    FlattenOnWhite(pixels);
                    bytes = Capture.GifWriter.EncodeStill(pixels, image.PixelSize.Width, image.PixelSize.Height);
                    break;
                }
                case ".tif":
                case ".tiff":
                    bytes = Tiff.Encode(ToBgra(image), image.PixelSize.Width, image.PixelSize.Height);
                    break;
                default:
                    bytes = EncodePng(image);
                    break;
            }
            File.WriteAllBytes(path, bytes);
        }

        // ---- internals ----------------------------------------------------------------

        private static byte[] DecodeToBgra(MemoryStream ms, out int width, out int height)
        {
            if (Tiff.IsTiff(ms))
            {
                var tiff = Tiff.Decode(ms.ToArray(), out width, out height);
                return tiff;
            }

            ms.Position = 0;
            using var data = SKData.Create(ms);
            using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Formato de imagem não reconhecido.");
            width = codec.Info.Width;
            height = codec.Info.Height;
            if (width < 1 || height < 1) throw new InvalidDataException("Imagem vazia.");
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            var pixels = new byte[width * height * 4];
            var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            try
            {
                var result = codec.GetPixels(info, handle.AddrOfPinnedObject());
                if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
                    throw new InvalidDataException("Não foi possível ler a imagem.");
            }
            finally
            {
                handle.Free();
            }
            return Orient(pixels, ref width, ref height, codec.EncodedOrigin);
        }

        /// <summary>Phone photos are stored as the sensor saw them, with a note (EXIF) on how to turn them upright.</summary>
        internal static byte[] Orient(byte[] src, ref int width, ref int height, SKEncodedOrigin origin)
        {
            if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default) return src;
            int w = width, h = height;
            // The names tell which side of the scene the first row and the first column of the file hold.
            bool swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
            bool fromRight = origin is SKEncodedOrigin.TopRight or SKEncodedOrigin.BottomRight or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom;
            bool fromBottom = origin is SKEncodedOrigin.BottomRight or SKEncodedOrigin.BottomLeft or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
            int nw = swap ? h : w, nh = swap ? w : h;
            var dst = new byte[src.Length];
            var from = MemoryMarshal.Cast<byte, uint>(src.AsSpan());
            var to = MemoryMarshal.Cast<byte, uint>(dst.AsSpan());
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int nx = swap ? y : x, ny = swap ? x : y;
                    if (fromRight) nx = nw - 1 - nx;
                    if (fromBottom) ny = nh - 1 - ny;
                    to[ny * nw + nx] = from[y * w + x];
                }
            }
            width = nw;
            height = nh;
            return dst;
        }

        private static SKBitmap ToSkBitmap(byte[] bgra, int w, int h, SKAlphaType alpha = SKAlphaType.Unpremul)
        {
            var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, alpha));
            Marshal.Copy(bgra, 0, bmp.GetPixels(), w * h * 4);
            return bmp;
        }

        /// <summary>Blends straight BGRA onto white, in place, leaving every pixel opaque.</summary>
        internal static void FlattenOnWhite(byte[] bgra)
        {
            for (int i = 0; i < bgra.Length; i += 4)
            {
                int a = bgra[i + 3];
                if (a == 255) continue;
                bgra[i] = (byte)((bgra[i] * a + 255 * (255 - a) + 127) / 255);
                bgra[i + 1] = (byte)((bgra[i + 1] * a + 255 * (255 - a) + 127) / 255);
                bgra[i + 2] = (byte)((bgra[i + 2] * a + 255 * (255 - a) + 127) / 255);
                bgra[i + 3] = 255;
            }
        }

        /// <summary>24-bit uncompressed Windows bitmap.</summary>
        private static byte[] EncodeBmp(byte[] bgra, int w, int h)
        {
            int rowSize = (w * 3 + 3) & ~3;
            int dataSize = rowSize * h;
            var file = new byte[54 + dataSize];
            using (var bw = new BinaryWriter(new MemoryStream(file)))
            {
                bw.Write((byte)'B'); bw.Write((byte)'M');
                bw.Write(file.Length);
                bw.Write(0);
                bw.Write(54);
                bw.Write(40);
                bw.Write(w);
                bw.Write(h);            // positive height: rows are stored bottom-up
                bw.Write((short)1);
                bw.Write((short)24);
                bw.Write(0);
                bw.Write(dataSize);
                bw.Write(3780);         // 96 DPI in pixels per metre
                bw.Write(3780);
                bw.Write(0);
                bw.Write(0);
            }
            for (int y = 0; y < h; y++)
            {
                int so = (h - 1 - y) * w * 4, d = 54 + y * rowSize;
                for (int x = 0; x < w; x++, so += 4, d += 3)
                {
                    file[d] = bgra[so]; file[d + 1] = bgra[so + 1]; file[d + 2] = bgra[so + 2];
                }
            }
            return file;
        }
    }
}
