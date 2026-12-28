using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using ShotMark.Core;

namespace ShotMark.Capture
{
    /// <summary>
    /// Builds an animated, looping GIF. Frames are written as they arrive, each when the next different one
    /// tells how long it stayed on screen. Only the rectangle that changed is stored, with its own palette
    /// (median cut) and the pixels that did not change left transparent: an unchanged screen costs nothing and
    /// never flickers. Thread-safe as long as one thread at a time uses an instance.
    /// </summary>
    public sealed class GifWriter
    {
        private const int MaxDelayCs = 65535; // the field has 16 bits
        private const int MinDelayCs = 2;     // players slow down anything shorter

        private readonly Stream _out;
        private readonly BinaryWriter _w;
        private int _width;
        private int _height;
        private byte[]? _screen;     // source pixels of the picture on screen
        private byte[]? _pending;    // image block waiting for its delay
        private bool _pendingTransparent;
        private long _pendingStart;  // in 1/100 s, like every time in the file
        private double _lastStartMs, _nextStartMs; // for frames added with a duration instead of a time
        private bool _finished;

        /// <param name="output">Where the file goes; not closed here. Without one, the file is built in memory for <see cref="Save(Stream)"/>.</param>
        public GifWriter(Stream? output = null)
        {
            _out = output ?? new MemoryStream();
            _w = new BinaryWriter(_out);
        }

        /// <summary>Different pictures so far.</summary>
        public int FrameCount { get; private set; }

        /// <param name="delayMs">How long this frame stays on screen.</param>
        public void AddFrame(Bitmap frame, int delayMs) =>
            AddFrame(ImageUtil.ToBgra(frame), frame.PixelSize.Width, frame.PixelSize.Height, delayMs);

        /// <summary>Adds a frame from BGRA pixels (top-down, stride = width * 4; alpha is ignored).</summary>
        public void AddFrame(byte[] bgra, int width, int height, int delayMs)
        {
            _lastStartMs = _nextStartMs;
            _nextStartMs += delayMs;
            AddFrame(bgra, width, height, TimeSpan.FromMilliseconds(_lastStartMs));
        }

        /// <summary>Updates the duration of the last frame added with one.</summary>
        public void SetLastDelay(int delayMs) => _nextStartMs = _lastStartMs + delayMs;

        /// <summary>Adds the picture shown from this moment of the recording on. The array is kept until the next frame.</summary>
        public void AddFrame(byte[] bgra, int width, int height, TimeSpan time)
        {
            if (_finished) throw new InvalidOperationException("O GIF já foi concluído.");
            if (width < 1 || height < 1 || width > 65535 || height > 65535) throw new ArgumentException("Tamanho de quadro inválido.");
            if (bgra.Length < (long)width * height * 4) throw new ArgumentException("Dados de imagem incompletos.", nameof(bgra));

            if (_screen == null)
            {
                _width = width;
                _height = height;
                WriteHeader();
            }
            else if (width != _width || height != _height)
            {
                throw new ArgumentException("Todos os quadros do GIF precisam ter o mesmo tamanho.");
            }

            var changed = ChangedArea(_screen, bgra, width, height);
            if (_screen != null && changed.Width == 0) return; // the same picture just stays longer

            // Times are rounded from the start of the recording, so the rounding never adds up.
            long start = Centiseconds(time);
            if (_pending != null)
            {
                start = Math.Max(start, _pendingStart + MinDelayCs);
                WritePending(start);
            }
            _pending = EncodeArea(_screen, bgra, width, changed, out _pendingTransparent);
            _pendingStart = start;
            _screen = bgra;
            FrameCount++;
        }

        /// <summary>Writes the last frame, on screen until <paramref name="end"/>, and the end of the file.</summary>
        public void Finish(TimeSpan end)
        {
            if (_finished) return;
            _finished = true;
            if (_pending != null) WritePending(Math.Max(Centiseconds(end), _pendingStart + MinDelayCs));
            _w.Write((byte)0x3B);
            _w.Flush();
        }

        public void Save(string path)
        {
            using var fs = File.Create(path);
            Save(fs);
        }

        /// <summary>Finishes and copies a GIF built in memory.</summary>
        public void Save(Stream stream)
        {
            if (_out is not MemoryStream memory) throw new InvalidOperationException("Este GIF já está sendo gravado em um arquivo.");
            Finish(TimeSpan.FromMilliseconds(_nextStartMs));
            memory.WriteTo(stream);
            stream.Flush();
        }

        private static long Centiseconds(TimeSpan t) => (long)Math.Round(t.TotalMilliseconds / 10);

        private void WriteHeader()
        {
            _w.Write(new[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a' });
            _w.Write((ushort)_width);
            _w.Write((ushort)_height);
            _w.Write((byte)0x70); // no global colour table, 8-bit colour resolution
            _w.Write((byte)0);    // background colour index
            _w.Write((byte)0);    // pixel aspect ratio

            // NETSCAPE2.0: loop forever.
            _w.Write(new byte[] { 0x21, 0xFF, 0x0B });
            _w.Write(System.Text.Encoding.ASCII.GetBytes("NETSCAPE2.0"));
            _w.Write(new byte[] { 0x03, 0x01, 0x00, 0x00, 0x00 });
        }

        private void WritePending(long until)
        {
            long delay = until - _pendingStart;
            WriteImage(_pending!, (int)Math.Min(delay, MaxDelayCs), _pendingTransparent);
            // More than the field holds (almost 11 minutes without a change): continue with one invisible pixel.
            for (delay -= MaxDelayCs; delay > 0; delay -= MaxDelayCs)
                WriteImage(InvisiblePixel, (int)Math.Min(delay, MaxDelayCs), transparent: true);
            _pending = null;
            _w.Flush();
        }

        /// <param name="transparent">The last entry of the palette is transparent.</param>
        private void WriteImage(byte[] block, int delayCs, bool transparent)
        {
            // Graphic Control Extension: dispose = none, so the picture stays under the next frame.
            _w.Write(new byte[] { 0x21, 0xF9, 0x04, (byte)(transparent ? 0x05 : 0x04) });
            _w.Write((ushort)delayCs);
            int entries = 2 << (block[9] & 7);
            _w.Write((byte)(transparent ? entries - 1 : 0));
            _w.Write((byte)0);
            _w.Write(block);
        }

        /// <summary>Image descriptor, palette of two colours and data of one transparent pixel.</summary>
        private static readonly byte[] InvisiblePixel =
        {
            0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0x80,
            0, 0, 0, 0, 0, 0,
            2, 2, 0x4C, 0x01, 0,
        };

        /// <summary>The smallest rectangle with everything that differs (all of it without a previous picture, empty when nothing does).</summary>
        private static PixelRect ChangedArea(byte[]? before, byte[] now, int width, int height)
        {
            if (before == null) return new PixelRect(0, 0, width, height);
            int stride = width * 4;
            bool RowEqual(int y) => before.AsSpan(y * stride, stride).SequenceEqual(now.AsSpan(y * stride, stride));
            int top = 0, bottom = height;
            while (top < bottom && RowEqual(top)) top++;
            if (top == bottom) return default;
            while (RowEqual(bottom - 1)) bottom--;

            int left = width, right = 0;
            for (int y = top; y < bottom; y++)
            {
                var a = MemoryMarshal.Cast<byte, uint>(before.AsSpan(y * stride, stride));
                var b = MemoryMarshal.Cast<byte, uint>(now.AsSpan(y * stride, stride));
                int x = 0;
                while (x < left && a[x] == b[x]) x++;
                left = Math.Min(left, x);
                x = width;
                while (x > right && a[x - 1] == b[x - 1]) x--;
                right = Math.Max(right, x);
            }
            return new PixelRect(left, top, right - left, bottom - top);
        }

        /// <summary>Image descriptor, local palette and compressed data of one rectangle.</summary>
        private static byte[] EncodeArea(byte[]? before, byte[] now, int width, PixelRect area, out bool transparent)
        {
            int w = area.Width, h = area.Height;
            var pixels = new byte[w * h * 4];
            bool[]? same = null;
            for (int y = 0; y < h; y++)
            {
                int src = ((area.Y + y) * width + area.X) * 4;
                Buffer.BlockCopy(now, src, pixels, y * w * 4, w * 4);
                if (before == null) continue;
                var a = MemoryMarshal.Cast<byte, uint>(before.AsSpan(src, w * 4));
                var b = MemoryMarshal.Cast<byte, uint>(now.AsSpan(src, w * 4));
                for (int x = 0; x < w; x++)
                {
                    if (a[x] == b[x]) (same ??= new bool[w * h])[y * w + x] = true;
                }
            }

            transparent = same != null;
            var indices = Quantize(pixels, w, h, transparent ? 255 : 256, same, out var palette, out int colors);
            // Small palettes for small changes (a blinking caret has two or three colours).
            int bits = 1;
            while (1 << bits < colors + (transparent ? 1 : 0)) bits++;
            if (same != null)
            {
                byte clear = (byte)((1 << bits) - 1);
                for (int i = 0; i < indices.Length; i++) if (same[i]) indices[i] = clear;
            }

            using var ms = new MemoryStream();
            var o = new BinaryWriter(ms);
            o.Write((byte)0x2C);
            o.Write((ushort)area.X);
            o.Write((ushort)area.Y);
            o.Write((ushort)w);
            o.Write((ushort)h);
            o.Write((byte)(0x80 | (bits - 1)));
            o.Write(palette, 0, 3 << bits);
            o.Write(LzwEncode(indices, Math.Max(2, bits)));
            o.Flush();
            return ms.ToArray();
        }

        /// <summary>A single, non-animated GIF image (used when exporting a capture as .gif).</summary>
        public static byte[] EncodeStill(byte[] bgra, int width, int height)
        {
            var indices = Quantize(bgra, width, height, 256, null, out var palette, out _);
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

        /// <param name="skip">Pixels that need no colour (their index is meaningless).</param>
        private static byte[] Quantize(byte[] bgra, int width, int height, int maxColors, bool[]? skip, out byte[] palette, out int colorCount)
        {
            const int Bins = 32768;
            var count = new int[Bins];
            var sumR = new long[Bins];
            var sumG = new long[Bins];
            var sumB = new long[Bins];
            int n = width * height;

            for (int i = 0, o = 0; i < n; i++, o += 4)
            {
                if (skip != null && skip[i]) continue;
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
            while (boxes.Count < maxColors)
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

            colorCount = boxes.Count;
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
