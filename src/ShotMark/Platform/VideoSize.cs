using System;
using Avalonia;

namespace ShotMark.Platform
{
    /// <summary>The largest H.264 video that the usual encoders accept and the usual players show.</summary>
    internal static class VideoSize
    {
        private const int Long = 4096, Short = 2304;

        /// <summary>Same proportions, even sides, at most 4096 × 2304 (or 2304 × 4096 for a tall area).</summary>
        public static PixelSize Fit(int width, int height)
        {
            int maxW = width >= height ? Long : Short, maxH = width >= height ? Short : Long;
            if (width <= maxW && height <= maxH) return new PixelSize(width, height);
            double scale = Math.Min((double)maxW / width, (double)maxH / height);
            return new PixelSize(Even(width * scale, maxW), Even(height * scale, maxH));
        }

        private static int Even(double side, int max) => Math.Clamp((int)Math.Round(side / 2) * 2, 2, max);
    }
}
