using System;
using System.Collections.Generic;
using System.IO;
using Avalonia.Media.Imaging;
using ShotMark.Core;

namespace ShotMark.Capture
{
    /// <summary>
    /// Builds an animated, looping GIF. Each frame gets its own 256-colour palette (median cut) and is
    /// LZW-compressed here; the frames are assembled with per-frame delays and a NETSCAPE loop block.
    /// Thread-safe as long as one thread at a time uses an instance.
    /// </summary>
    public sealed class GifWriter
    {
        private readonly List<(byte[] Palette, int PaletteBits, byte[] ImageData, int Width, int Height, int DelayCs)> _frames = new();
        private int _width;
        private int _height;

        public int FrameCount => _frames.Count;

        /// <param name="delayMs">How long this frame stays on screen.</param>
        public void AddFrame(Bitmap frame, int delayMs) =>
            AddFrame(ImageUtil.ToBgra(frame), frame.PixelSize.Width, frame.PixelSize.Height, delayMs);

        /// <summary>Adds a frame from BGRA pixels (top-down, stride = width * 4; alpha is ignored).</summary>
        public void AddFrame(byte[] bgra, int width, int height, int delayMs)
        {
            if (width < 1 || height < 1 || width > 65535 || height > 65535) throw new ArgumentException("Tamanho de quadro inválido.");
            if (bgra.Length < (long)width * height * 4) throw new ArgumentException("Dados de imagem incompletos.", nameof(bgra));

            var indices = Quantize(bgra, width, height, out var palette);
            var data = LzwEncode(indices, 8);
            _width = Math.Max(_width, width);
            _height = Math.Max(_height, height);
            _frames.Add((palette, 8, data, width, height, Math.Max(2, delayMs / 10)));
        }

        /// <summary>Updates the delay of the last frame (used when the next frame arrives).</summary>
        public void SetLastDelay(int delayMs)
        {
            if (_frames.Count == 0) return;
            var f = _frames[^1];
            _frames[^1] = (f.Palette, f.PaletteBits, f.ImageData, f.Width, f.Height, Math.Max(2, delayMs / 10));
        }

        public void Save(string path)
        {
            using var fs = File.Create(path);
            Save(fs);
        }

        public void Save(Stream stream)
        {
            var w = new BinaryWriter(stream);
            w.Write(new[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a' });
            w.Write((ushort)_width);
            w.Write((ushort)_height);
            w.Write((byte)0x70); // no global colour table, 8-bit colour resolution
            w.Write((byte)0);    // background colour index
            w.Write((byte)0);    // pixel aspect ratio

            // NETSCAPE2.0: loop forever.
            w.Write(new byte[] { 0x21, 0xFF, 0x0B });
            w.Write(System.Text.Encoding.ASCII.GetBytes("NETSCAPE2.0"));
            w.Write(new byte[] { 0x03, 0x01, 0x00, 0x00, 0x00 });

            foreach (var f in _frames)
            {
                // Graphic Control Extension: delay, no transparency, dispose = none.
                w.Write(new byte[] { 0x21, 0xF9, 0x04, 0x04 });
                w.Write((ushort)f.DelayCs);
                w.Write(new byte[] { 0x00, 0x00 });

                // Image descriptor with a local colour table.
                w.Write((byte)0x2C);
                w.Write((ushort)0);
                w.Write((ushort)0);
                w.Write((ushort)f.Width);
                w.Write((ushort)f.Height);
                w.Write((byte)(0x80 | (f.PaletteBits - 1)));
                w.Write(f.Palette);
                w.Write(f.ImageData);
            }
            w.Write((byte)0x3B);
            w.Flush();
        }

        /// <summary>A single, non-animated GIF image (used when exporting a capture as .gif).</summary>
        public static byte[] EncodeStill(byte[] bgra, int width, int height)
        {
            var indices = Quantize(bgra, width, height, out var palette);
            var data = LzwEncode(indices, 8);
            using var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(new[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a' });
            w.Write((ushort)width);
            w.Write((ushort)height);
            w.Write((byte)0xF7); // global colour table with 256 entries
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write(palette);
            w.Write((byte)0x2C);
            w.Write((ushort)0);
            w.Write((ushort)0);
            w.Write((ushort)width);
            w.Write((ushort)height);
            w.Write((byte)0);
            w.Write(data);
            w.Write((byte)0x3B);
            w.Flush();
            return ms.ToArray();
        }

        // ---- colour quantisation (median cut over a 15-bit histogram) ------------------

        private sealed class Box
        {
            public int Start, Count;      // slice of the colour list
            public long Pixels;
            public int Axis, Range;       // longest axis (0 = r, 1 = g, 2 = b) and its extent
        }

        private static byte[] Quantize(byte[] bgra, int width, int height, out byte[] palette)
        {
            const int Bins = 32768;
            var count = new int[Bins];
            var sumR = new long[Bins];
            var sumG = new long[Bins];
            var sumB = new long[Bins];
            int n = width * height;

            for (int i = 0, o = 0; i < n; i++, o += 4)
            {
                int b = bgra[o], g = bgra[o + 1], r = bgra[o + 2];
                int bin = ((r >> 3) << 10) | ((g >> 3) << 5) | (b >> 3);
                count[bin]++;
                sumR[bin] += r; sumG[bin] += g; sumB[bin] += b;
            }

            var colors = new List<int>(4096);
            for (int bin = 0; bin < Bins; bin++)
            {
                if (count[bin] > 0) colors.Add(bin);
            }
            var list = colors.ToArray();

            var boxes = new List<Box> { Measure(new Box { Start = 0, Count = list.Length }, list, count) };
            while (boxes.Count < 256)
            {
                // Split the box that holds the most pixels spread over more than one colour.
                Box? best = null;
                long bestScore = 0;
                foreach (var box in boxes)
                {
                    if (box.Count < 2) continue;
                    long score = box.Pixels * (box.Range + 1);
                    if (score > bestScore) { bestScore = score; best = box; }
                }
                if (best == null) break;

                int shift = best.Axis == 0 ? 10 : best.Axis == 1 ? 5 : 0;
                Array.Sort(list, best.Start, best.Count, Comparer<int>.Create((x, y) => ((x >> shift) & 31) - ((y >> shift) & 31)));

                // Cut where half of the pixels are on each side (keeping both sides non-empty).
                long half = best.Pixels / 2, acc = 0;
                int cut = best.Start;
                for (int i = best.Start; i < best.Start + best.Count - 1; i++)
                {
                    acc += count[list[i]];
                    cut = i + 1;
                    if (acc >= half) break;
                }
                var second = new Box { Start = cut, Count = best.Start + best.Count - cut };
                best.Count = cut - best.Start;
                Measure(best, list, count);
                boxes.Add(Measure(second, list, count));
            }

            palette = new byte[768];
            var lut = new byte[Bins];
            for (int i = 0; i < boxes.Count; i++)
            {
                var box = boxes[i];
                long r = 0, g = 0, b = 0, p = 0;
                for (int k = box.Start; k < box.Start + box.Count; k++)
                {
                    int bin = list[k];
                    r += sumR[bin]; g += sumG[bin]; b += sumB[bin]; p += count[bin];
                    lut[bin] = (byte)i;
                }
                if (p == 0) continue;
                palette[i * 3] = (byte)((r + p / 2) / p);
                palette[i * 3 + 1] = (byte)((g + p / 2) / p);
                palette[i * 3 + 2] = (byte)((b + p / 2) / p);
            }

            var indices = new byte[n];
            for (int i = 0, o = 0; i < n; i++, o += 4)
            {
                indices[i] = lut[((bgra[o + 2] >> 3) << 10) | ((bgra[o + 1] >> 3) << 5) | (bgra[o] >> 3)];
            }
            return indices;
        }

        private static Box Measure(Box box, int[] list, int[] count)
        {
            int minR = 31, minG = 31, minB = 31, maxR = 0, maxG = 0, maxB = 0;
            long pixels = 0;
            for (int i = box.Start; i < box.Start + box.Count; i++)
            {
                int c = list[i];
                int r = (c >> 10) & 31, g = (c >> 5) & 31, b = c & 31;
                if (r < minR) minR = r;
                if (r > maxR) maxR = r;
                if (g < minG) minG = g;
                if (g > maxG) maxG = g;
                if (b < minB) minB = b;
                if (b > maxB) maxB = b;
                pixels += count[c];
            }
            int dr = maxR - minR, dg = maxG - minG, db = maxB - minB;
            box.Pixels = pixels;
            // Green weighs most for the eye, then red, then blue.
            if (dg >= dr && dg >= db) { box.Axis = 1; box.Range = dg; }
            else if (dr >= db) { box.Axis = 0; box.Range = dr; }
            else { box.Axis = 2; box.Range = db; }
            if (box.Count == 0) box.Range = 0;
            return box;
        }

        // ---- LZW ----------------------------------------------------------------------

        /// <summary>GIF image data: the minimum code size, the LZW stream in sub-blocks, and the block terminator.</summary>
        private static byte[] LzwEncode(byte[] indices, int minCodeSize)
        {
            const int TableSize = 1 << 14, Mask = TableSize - 1;
            var keys = new int[TableSize];
            var values = new short[TableSize];
            Array.Fill(keys, -1);

            var output = new MemoryStream(indices.Length / 2 + 64);
            output.WriteByte((byte)minCodeSize);
            var block = new byte[255];
            int blockLen = 0;
            uint acc = 0;
            int accBits = 0;

            int clear = 1 << minCodeSize, end = clear + 1;
            int next = end + 1, codeSize = minCodeSize + 1;

            void Emit(int code)
            {
                acc |= (uint)code << accBits;
                accBits += codeSize;
                while (accBits >= 8)
                {
                    block[blockLen++] = (byte)acc;
                    acc >>= 8;
                    accBits -= 8;
                    if (blockLen == 255)
                    {
                        output.WriteByte(255);
                        output.Write(block, 0, 255);
                        blockLen = 0;
                    }
                }
            }

            Emit(clear);
            if (indices.Length > 0)
            {
                int prefix = indices[0];
                for (int i = 1; i < indices.Length; i++)
                {
                    int c = indices[i];
                    int key = (prefix << 8) | c;
                    int h = ((prefix * 31) ^ (c << 6) ^ c) & Mask;
                    bool found = false;
                    while (keys[h] != -1)
                    {
                        if (keys[h] == key) { prefix = values[h]; found = true; break; }
                        h = (h + 1) & Mask;
                    }
                    if (found) continue;

                    Emit(prefix);
                    if (next < 4096)
                    {
                        keys[h] = key;
                        values[h] = (short)next++;
                        if (next > (1 << codeSize) && codeSize < 12) codeSize++;
                    }
                    else
                    {
                        Emit(clear);
                        Array.Fill(keys, -1);
                        next = end + 1;
                        codeSize = minCodeSize + 1;
                    }
                    prefix = c;
                }
                Emit(prefix);
            }
            Emit(end);
            if (accBits > 0) block[blockLen++] = (byte)acc;
            if (blockLen > 0)
            {
                output.WriteByte((byte)blockLen);
                output.Write(block, 0, blockLen);
            }
            output.WriteByte(0);
            return output.ToArray();
        }
    }
}
