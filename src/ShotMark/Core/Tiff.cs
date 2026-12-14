using System;
using System.Collections.Generic;
using System.IO;

namespace ShotMark.Core
{
    /// <summary>
    /// Minimal TIFF support (the graphics library has no TIFF codec). Writes uncompressed baseline RGB/RGBA;
    /// reads 8-bit strips that are uncompressed, LZW or PackBits compressed (grey, palette, RGB, RGBA),
    /// which covers files written by this app, by its Windows-only predecessor and by most scanners/editors.
    /// </summary>
    internal static class Tiff
    {
        public static bool IsTiff(MemoryStream ms)
        {
            if (ms.Length < 8) return false;
            var b = ms.GetBuffer();
            return (b[0] == 'I' && b[1] == 'I' && b[2] == 42 && b[3] == 0) || (b[0] == 'M' && b[1] == 'M' && b[2] == 0 && b[3] == 42);
        }

        // ---- writer -------------------------------------------------------------------

        public static byte[] Encode(byte[] bgra, int w, int h)
        {
            bool alpha = false;
            for (int i = 3; i < bgra.Length; i += 4)
            {
                if (bgra[i] != 255) { alpha = true; break; }
            }
            int spp = alpha ? 4 : 3;
            int dataSize = w * h * spp;

            var entries = new List<(ushort Tag, ushort Type, uint Count, uint Value)>();
            const uint headerSize = 8;
            uint dataOffset = headerSize;
            uint extra = dataOffset + (uint)dataSize;
            if ((extra & 1) != 0) extra++;
            uint bitsOffset = extra;            // 4 shorts
            uint xresOffset = bitsOffset + 8;   // rational
            uint yresOffset = xresOffset + 8;
            uint ifdOffset = yresOffset + 8;

            entries.Add((256, 4, 1, (uint)w));                 // ImageWidth
            entries.Add((257, 4, 1, (uint)h));                 // ImageLength
            entries.Add((258, 3, (uint)spp, bitsOffset));      // BitsPerSample
            entries.Add((259, 3, 1, 1));                       // Compression: none
            entries.Add((262, 3, 1, 2));                       // Photometric: RGB
            entries.Add((273, 4, 1, dataOffset));              // StripOffsets
            entries.Add((277, 3, 1, (uint)spp));               // SamplesPerPixel
            entries.Add((278, 4, 1, (uint)h));                 // RowsPerStrip
            entries.Add((279, 4, 1, (uint)dataSize));          // StripByteCounts
            entries.Add((282, 5, 1, xresOffset));              // XResolution
            entries.Add((283, 5, 1, yresOffset));              // YResolution
            entries.Add((284, 3, 1, 1));                       // PlanarConfiguration: chunky
            entries.Add((296, 3, 1, 2));                       // ResolutionUnit: inch
            if (alpha) entries.Add((338, 3, 1, 2));            // ExtraSamples: unassociated alpha

            using var ms = new MemoryStream((int)ifdOffset + 2 + entries.Count * 12 + 4);
            using var bw = new BinaryWriter(ms);
            bw.Write((byte)'I'); bw.Write((byte)'I'); bw.Write((ushort)42); bw.Write(ifdOffset);

            var row = new byte[w * spp];
            for (int y = 0; y < h; y++)
            {
                int so = y * w * 4;
                for (int x = 0, d = 0; x < w; x++, so += 4)
                {
                    row[d++] = bgra[so + 2]; row[d++] = bgra[so + 1]; row[d++] = bgra[so];
                    if (alpha) row[d++] = bgra[so + 3];
                }
                bw.Write(row);
            }
            while (ms.Position < bitsOffset) bw.Write((byte)0);
            for (int i = 0; i < 4; i++) bw.Write((ushort)8);
            bw.Write(96u); bw.Write(1u);
            bw.Write(96u); bw.Write(1u);

            bw.Write((ushort)entries.Count);
            foreach (var e in entries)
            {
                bw.Write(e.Tag); bw.Write(e.Type); bw.Write(e.Count);
                if (e.Type == 3 && e.Count == 1) { bw.Write((ushort)e.Value); bw.Write((ushort)0); }
                else bw.Write(e.Value);
            }
            bw.Write(0u);
            bw.Flush();
            return ms.ToArray();
        }

        // ---- reader -------------------------------------------------------------------

        public static byte[] Decode(byte[] file, out int width, out int height)
        {
            try
            {
                return DecodeCore(file, out width, out height);
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException || ex is ArgumentException || ex is OverflowException)
            {
                throw new InvalidDataException("Arquivo TIFF danificado.", ex);
            }
        }

        private static byte[] DecodeCore(byte[] f, out int width, out int height)
        {
            bool le = f[0] == 'I';
            ushort U16(long o) => le ? (ushort)(f[o] | f[o + 1] << 8) : (ushort)(f[o] << 8 | f[o + 1]);
            uint U32(long o) => le
                ? (uint)(f[o] | f[o + 1] << 8 | f[o + 2] << 16 | f[o + 3] << 24)
                : (uint)(f[o] << 24 | f[o + 1] << 16 | f[o + 2] << 8 | f[o + 3]);

            long ifd = U32(4);
            int count = U16(ifd);
            var tags = new Dictionary<int, uint[]>();
            for (int i = 0; i < count; i++)
            {
                long e = ifd + 2 + i * 12;
                int tag = U16(e), type = U16(e + 2);
                uint n = U32(e + 4);
                int size = type switch { 1 or 2 or 6 or 7 => 1, 3 or 8 => 2, 4 or 9 => 4, _ => 8 };
                if (size == 8 || n > 1_000_000) continue; // rationals etc. are not needed
                long pos = (long)n * size <= 4 ? e + 8 : U32(e + 8);
                var values = new uint[n];
                for (int k = 0; k < n; k++)
                {
                    values[k] = size == 1 ? f[pos + k] : size == 2 ? U16(pos + k * 2) : U32(pos + k * 4);
                }
                tags[tag] = values;
            }

            uint One(int tag, uint fallback) => tags.TryGetValue(tag, out var v) && v.Length > 0 ? v[0] : fallback;

            width = (int)One(256, 0);
            height = (int)One(257, 0);
            if (width < 1 || height < 1 || (long)width * height > 400_000_000) throw new InvalidDataException("Arquivo TIFF inválido.");
            int compression = (int)One(259, 1);
            int photometric = (int)One(262, 2);
            int spp = (int)One(277, 1);
            int rowsPerStrip = (int)Math.Min(One(278, (uint)height), (uint)height);
            int predictor = (int)One(317, 1);
            int planar = (int)One(284, 1);
            if (tags.TryGetValue(258, out var bits))
            {
                foreach (var b in bits)
                {
                    if (b != 8) throw new NotSupportedException("Este tipo de TIFF não é suportado (apenas 8 bits por canal).");
                }
            }
            else if (photometric <= 1)
            {
                throw new NotSupportedException("Este tipo de TIFF não é suportado (apenas 8 bits por canal).");
            }
            if (planar != 1 && spp > 1) throw new NotSupportedException("Este tipo de TIFF não é suportado (canais separados).");
            if (tags.ContainsKey(322) || !tags.TryGetValue(273, out var offsets) || !tags.TryGetValue(279, out var counts))
                throw new NotSupportedException("Este tipo de TIFF não é suportado (imagem em blocos).");
            if (compression != 1 && compression != 5 && compression != 32773)
                throw new NotSupportedException("Este tipo de TIFF não é suportado (compressão).");
            if (photometric > 3) throw new NotSupportedException("Este tipo de TIFF não é suportado (espaço de cor).");
            tags.TryGetValue(320, out var palette);
            bool premultiplied = spp >= 4 && One(338, 0) == 1;

            int rowBytes = width * spp;
            var result = new byte[width * height * 4];
            int y = 0;
            for (int s = 0; s < offsets.Length && y < height; s++)
            {
                int rows = Math.Min(rowsPerStrip, height - y);
                int expected = rows * rowBytes;
                var raw = new ArraySegment<byte>(f, (int)offsets[s], (int)Math.Min(counts[s], (uint)(f.Length - offsets[s])));
                byte[] strip = compression switch
                {
                    5 => Lzw(raw, expected),
                    32773 => PackBits(raw, expected),
                    _ => raw.ToArray(),
                };
                if (strip.Length < expected) Array.Resize(ref strip, expected);

                for (int r = 0; r < rows; r++, y++)
                {
                    int o = r * rowBytes;
                    if (predictor == 2)
                    {
                        for (int i = spp; i < rowBytes; i++) strip[o + i] = (byte)(strip[o + i] + strip[o + i - spp]);
                    }
                    int d = y * width * 4;
                    for (int x = 0; x < width; x++, d += 4)
                    {
                        int p = o + x * spp;
                        byte rr, gg, bb, aa = 255;
                        if (photometric == 2 && spp >= 3)
                        {
                            rr = strip[p]; gg = strip[p + 1]; bb = strip[p + 2];
                            if (spp >= 4) aa = strip[p + 3];
                        }
                        else if (photometric == 3 && palette != null)
                        {
                            int idx = strip[p], n = palette.Length / 3;
                            rr = (byte)(palette[idx] >> 8); gg = (byte)(palette[n + idx] >> 8); bb = (byte)(palette[2 * n + idx] >> 8);
                        }
                        else
                        {
                            byte v = strip[p];
                            if (photometric == 0) v = (byte)(255 - v);
                            rr = gg = bb = v;
                            if (spp >= 2) aa = strip[p + 1];
                        }
                        if (premultiplied && aa > 0 && aa < 255)
                        {
                            rr = (byte)Math.Min(255, rr * 255 / aa); gg = (byte)Math.Min(255, gg * 255 / aa); bb = (byte)Math.Min(255, bb * 255 / aa);
                        }
                        result[d] = bb; result[d + 1] = gg; result[d + 2] = rr; result[d + 3] = aa;
                    }
                }
            }
            return result;
        }

        private static byte[] PackBits(ArraySegment<byte> src, int expected)
        {
            var dst = new byte[expected];
            int i = 0, o = 0, end = src.Count;
            var a = src.Array!;
            int b0 = src.Offset;
            while (i < end && o < expected)
            {
                sbyte n = (sbyte)a[b0 + i++];
                if (n >= 0)
                {
                    int len = Math.Min(n + 1, Math.Min(end - i, expected - o));
                    Buffer.BlockCopy(a, b0 + i, dst, o, len);
                    i += n + 1; o += len;
                }
                else if (n != -128)
                {
                    int len = Math.Min(1 - n, expected - o);
                    if (i >= end) break;
                    byte v = a[b0 + i++];
                    for (int k = 0; k < len; k++) dst[o++] = v;
                }
            }
            return dst;
        }

        /// <summary>TIFF flavour of LZW: MSB-first codes, 9 to 12 bits, the width grows one code early.</summary>
        private static byte[] Lzw(ArraySegment<byte> src, int expected)
        {
            var dst = new byte[expected];
            var a = src.Array!;
            int pos = src.Offset, end = src.Offset + src.Count;
            var prefix = new int[4096];
            var suffix = new byte[4096];
            var length = new int[4096];
            for (int i = 0; i < 256; i++) { suffix[i] = (byte)i; length[i] = 1; prefix[i] = -1; }

            int next = 258, bits = 9, o = 0, old = -1;
            uint acc = 0; int have = 0;
            while (o < expected)
            {
                while (have < bits && pos < end) { acc = (acc << 8) | a[pos++]; have += 8; }
                if (have < bits) break;
                int code = (int)((acc >> (have - bits)) & ((1u << bits) - 1));
                have -= bits;

                if (code == 257) break;
                if (code == 256)
                {
                    next = 258; bits = 9; old = -1;
                    continue;
                }

                int entry;
                if (old == -1)
                {
                    entry = code;
                }
                else if (code < next)
                {
                    entry = code;
                    if (next < 4096)
                    {
                        prefix[next] = old; suffix[next] = First(prefix, suffix, code); length[next] = length[old] + 1; next++;
                    }
                }
                else
                {
                    if (next >= 4096) break;
                    prefix[next] = old; suffix[next] = First(prefix, suffix, old); length[next] = length[old] + 1;
                    entry = next++;
                }

                int len = length[entry], at = o + len - 1;
                for (int c = entry; c >= 0; c = prefix[c], at--)
                {
                    if (at < expected) dst[at] = suffix[c];
                }
                o += len;
                old = code;

                if (next >= 4095) bits = 12;
                else if (next >= 2047) bits = 12;
                else if (next >= 1023) bits = 11;
                else if (next >= 511) bits = 10;
            }
            return dst;
        }

        private static byte First(int[] prefix, byte[] suffix, int code)
        {
            while (prefix[code] >= 0) code = prefix[code];
            return suffix[code];
        }
    }
}
