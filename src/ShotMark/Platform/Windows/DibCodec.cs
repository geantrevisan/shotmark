using System;

namespace ShotMark.Platform.Windows
{
    /// <summary>Packed device-independent bitmaps (the CF_DIB clipboard format) to and from BGRA.</summary>
    internal static class DibCodec
    {
        private const int HeaderSize = 40;
        private const uint BI_RGB = 0;
        private const uint BI_BITFIELDS = 3;

        /// <summary>
        /// A 24-bit bottom-up DIB, the form every program reads the same way. CF_DIB has no alpha:
        /// transparent pixels go over black, as they did when WPF put a bitmap on the clipboard
        /// (programs that understand transparency take the PNG copy instead).
        /// </summary>
        public static byte[] Encode(byte[] bgra, int width, int height)
        {
            int stride = (width * 3 + 3) & ~3;
            var dib = new byte[HeaderSize + stride * height];
            WriteInt(dib, 0, HeaderSize);
            WriteInt(dib, 4, width);
            WriteInt(dib, 8, height);
            dib[12] = 1;   // planes
            dib[14] = 24;  // bits per pixel
            WriteInt(dib, 16, (int)BI_RGB);
            WriteInt(dib, 20, stride * height);
            WriteInt(dib, 24, 3780); // 96 DPI
            WriteInt(dib, 28, 3780);

            for (int y = 0; y < height; y++)
            {
                int src = y * width * 4;
                int dst = HeaderSize + (height - 1 - y) * stride;
                for (int x = 0; x < width; x++, src += 4, dst += 3)
                {
                    int a = bgra[src + 3];
                    if (a == 255)
                    {
                        dib[dst] = bgra[src];
                        dib[dst + 1] = bgra[src + 1];
                        dib[dst + 2] = bgra[src + 2];
                    }
                    else
                    {
                        dib[dst] = (byte)(bgra[src] * a / 255);
                        dib[dst + 1] = (byte)(bgra[src + 1] * a / 255);
                        dib[dst + 2] = (byte)(bgra[src + 2] * a / 255);
                    }
                }
            }
            return dib;
        }

        /// <summary>
        /// Reads an uncompressed DIB (1 to 32 bits per pixel, with or without bit masks) as opaque BGRA,
        /// top-down. Returns null for anything else (RLE, embedded JPEG/PNG, damaged data).
        /// </summary>
        public static byte[]? Decode(byte[] dib, out int width, out int height)
        {
            width = height = 0;
            if (dib.Length < HeaderSize) return null;
            int headerSize = ReadInt(dib, 0);
            if (headerSize < HeaderSize || headerSize > dib.Length) return null;

            int w = ReadInt(dib, 4);
            int rawHeight = ReadInt(dib, 8);
            int bpp = dib[14] | (dib[15] << 8);
            uint compression = (uint)ReadInt(dib, 16);
            uint colorsUsed = (uint)ReadInt(dib, 32);
            bool topDown = rawHeight < 0;
            int h = topDown ? -rawHeight : rawHeight;
            if (w <= 0 || h <= 0 || w > 65535 || h > 65535) return null;
            if (compression != BI_RGB && compression != BI_BITFIELDS) return null;
            if (bpp != 1 && bpp != 4 && bpp != 8 && bpp != 16 && bpp != 24 && bpp != 32) return null;
            if (compression == BI_BITFIELDS && bpp != 16 && bpp != 32) return null;

            int pos = headerSize;
            uint maskR = 0, maskG = 0, maskB = 0;
            if (bpp == 16 || bpp == 32)
            {
                if (compression == BI_BITFIELDS)
                {
                    // The three masks sit right after the 40 basic bytes: following a BITMAPINFOHEADER,
                    // or as the first extra fields of a V4/V5 header.
                    if (HeaderSize + 12 > dib.Length) return null;
                    maskR = (uint)ReadInt(dib, HeaderSize);
                    maskG = (uint)ReadInt(dib, HeaderSize + 4);
                    maskB = (uint)ReadInt(dib, HeaderSize + 8);
                    if (headerSize == HeaderSize) pos += 12;
                }
                else if (bpp == 16)
                {
                    maskR = 0x7C00; maskG = 0x03E0; maskB = 0x001F;
                }
                else
                {
                    maskR = 0x00FF0000; maskG = 0x0000FF00; maskB = 0x000000FF;
                }
                if (maskR == 0 || maskG == 0 || maskB == 0) return null;
            }

            byte[]? palette = null;
            int paletteCount = 0;
            if (bpp <= 8)
            {
                paletteCount = colorsUsed != 0 ? (int)Math.Min(colorsUsed, 256u) : 1 << bpp;
                if ((long)pos + paletteCount * 4 > dib.Length) return null;
                palette = new byte[paletteCount * 4];
                Buffer.BlockCopy(dib, pos, palette, 0, palette.Length);
                pos += paletteCount * 4;
            }
            else if (colorsUsed != 0)
            {
                // Optional colour table of a true-colour bitmap: skip it.
                long skip = (long)colorsUsed * 4;
                if (pos + skip > dib.Length) return null;
                pos += (int)skip;
            }

            long stride = (((long)w * bpp + 31) / 32) * 4;
            if (pos + stride * h > dib.Length) return null;
            long outSize = (long)w * h * 4;
            if (outSize > int.MaxValue) return null;

            var bgra = new byte[outSize];
            bool plain32 = bpp == 32 && maskR == 0x00FF0000 && maskG == 0x0000FF00 && maskB == 0x000000FF;
            for (int y = 0; y < h; y++)
            {
                int src = pos + (int)((topDown ? y : h - 1 - y) * stride);
                int dst = y * w * 4;
                if (plain32)
                {
                    Buffer.BlockCopy(dib, src, bgra, dst, w * 4);
                    for (int x = 0; x < w; x++) bgra[dst + x * 4 + 3] = 255;
                    continue;
                }
                for (int x = 0; x < w; x++, dst += 4)
                {
                    switch (bpp)
                    {
                        case 24:
                            bgra[dst] = dib[src + x * 3];
                            bgra[dst + 1] = dib[src + x * 3 + 1];
                            bgra[dst + 2] = dib[src + x * 3 + 2];
                            break;
                        case 32:
                        case 16:
                            {
                                uint v = bpp == 32
                                    ? (uint)ReadInt(dib, src + x * 4)
                                    : (uint)(dib[src + x * 2] | (dib[src + x * 2 + 1] << 8));
                                bgra[dst] = Channel(v, maskB);
                                bgra[dst + 1] = Channel(v, maskG);
                                bgra[dst + 2] = Channel(v, maskR);
                                break;
                            }
                        default:
                            {
                                int index = bpp == 8 ? dib[src + x]
                                          : bpp == 4 ? (dib[src + x / 2] >> ((x & 1) == 0 ? 4 : 0)) & 0x0F
                                          : (dib[src + x / 8] >> (7 - (x & 7))) & 0x01;
                                if (index < paletteCount)
                                {
                                    bgra[dst] = palette![index * 4];
                                    bgra[dst + 1] = palette[index * 4 + 1];
                                    bgra[dst + 2] = palette[index * 4 + 2];
                                }
                                break;
                            }
                    }
                    bgra[dst + 3] = 255;
                }
            }
            width = w;
            height = h;
            return bgra;
        }

        /// <summary>Extracts one colour channel through its bit mask and widens it to 8 bits.</summary>
        private static byte Channel(uint value, uint mask)
        {
            int shift = 0;
            while (((mask >> shift) & 1) == 0) shift++;
            uint max = mask >> shift;
            uint v = (value & mask) >> shift;
            return max == 255 ? (byte)v : (byte)(v * 255 / max);
        }

        private static int ReadInt(byte[] b, int i) => b[i] | (b[i + 1] << 8) | (b[i + 2] << 16) | (b[i + 3] << 24);

        private static void WriteInt(byte[] b, int i, int v)
        {
            b[i] = (byte)v;
            b[i + 1] = (byte)(v >> 8);
            b[i + 2] = (byte)(v >> 16);
            b[i + 3] = (byte)(v >> 24);
        }
    }
}
