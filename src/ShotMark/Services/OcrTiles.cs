using System;
using System.Collections.Generic;
using Avalonia;

namespace ShotMark.Services
{
    /// <summary>
    /// Cuts an image that is too big for a text recognition engine into tiles that overlap. Shrinking it as a whole
    /// (a long scrolling capture) would leave the text too small to read.
    /// </summary>
    internal static class OcrTiles
    {
        /// <summary>
        /// <see cref="Area"/> is what the engine sees. <see cref="Own"/> is the part this tile answers for: the "own"
        /// parts cover the image exactly once, so text in an overlap, seen by two tiles, is kept only by the one
        /// whose own part has its centre.
        /// </summary>
        public readonly record struct Tile(PixelRect Area, PixelRect Own)
        {
            /// <param name="x">Relative to the tile.</param>
            /// <param name="y">Relative to the tile.</param>
            public bool Owns(double x, double y) =>
                Area.X + x >= Own.X && Area.X + x < Own.Right && Area.Y + y >= Own.Y && Area.Y + y < Own.Bottom;
        }

        private const int BandHeight = 4000;
        private const int RowOverlap = 100;    // taller than a line of text
        private const int ColumnOverlap = 400; // wider than a word

        /// <summary>One tile with everything when the image fits; otherwise full-width bands, split sideways only when wider than the limit.</summary>
        /// <param name="limit">The longest side the engine accepts.</param>
        public static List<Tile> Split(PixelSize size, int limit)
        {
            var tiles = new List<Tile>();
            if (size.Width <= limit && size.Height <= limit)
            {
                var all = new PixelRect(size);
                tiles.Add(new Tile(all, all));
                return tiles;
            }
            var columns = Cut(size.Width, limit, ColumnOverlap);
            foreach (var (top, bottom, ownTop, ownBottom) in Cut(size.Height, Math.Min(BandHeight, limit), RowOverlap))
            {
                foreach (var (left, right, ownLeft, ownRight) in columns)
                {
                    tiles.Add(new Tile(
                        new PixelRect(left, top, right - left, bottom - top),
                        new PixelRect(ownLeft, ownTop, ownRight - ownLeft, ownBottom - ownTop)));
                }
            }
            return tiles;
        }

        /// <summary>Equal pieces of at most <paramref name="max"/>; the border between two is the middle of their overlap.</summary>
        private static List<(int Start, int End, int OwnStart, int OwnEnd)> Cut(int length, int max, int overlap)
        {
            overlap = Math.Min(overlap, max / 2);
            int count = length <= max ? 1 : (length - overlap + (max - overlap) - 1) / (max - overlap);
            int size = (length + (count - 1) * overlap + count - 1) / count;
            var list = new List<(int, int, int, int)>();
            for (int i = 0; i < count; i++)
            {
                int start = i * (size - overlap), end = Math.Min(length, start + size);
                list.Add((start, end, i == 0 ? 0 : start + overlap / 2, i == count - 1 ? length : end - overlap / 2));
            }
            return list;
        }
    }
}
