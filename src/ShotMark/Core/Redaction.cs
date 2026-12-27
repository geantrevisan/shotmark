using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media.Imaging;

namespace ShotMark.Core
{
    /// <summary>
    /// What the user hid in a capture. The original picture stays in the project, so anything that reads text or
    /// pixels for other uses than editing (the search index, OCR) must look at <see cref="VisibleImage"/> instead.
    /// </summary>
    internal static class Redaction
    {
        private static readonly string[] HidingTypes = { "Pixelate", "Blur", "Redact" };

        /// <summary>True for layers made to hide what is below them (recognised by name, so new kinds count too).</summary>
        private static bool Hides(Annotation a)
        {
            string type = a.GetType().Name;
            return Array.Exists(HidingTypes, t => type.Contains(t, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>The visible layers that cover part of the picture: redactions and filled shapes.</summary>
        public static List<Annotation> Covers(IEnumerable<Annotation> annotations) =>
            annotations.Where(a => a.Visible && (Hides(a) || a is RectangleAnnotation { Filled: true } or EllipseAnnotation { Filled: true })).ToList();

        /// <summary>Changes whenever something else is hidden or shown ("" = nothing is hidden).</summary>
        public static string Key(IEnumerable<Annotation> annotations)
        {
            var covers = Covers(annotations);
            return covers.Count == 0 ? "" : AnnotationSerializer.Serialize(covers);
        }

        /// <summary>
        /// The picture without what is hidden: the same bitmap when nothing is, otherwise a new one. The other
        /// layers (arrows, texts…) are left out, they would only disturb the reading. UI thread only.
        /// </summary>
        public static Bitmap VisibleImage(Bitmap image, IEnumerable<Annotation> annotations)
        {
            var covers = Covers(annotations);
            if (covers.Count == 0) return image;
            covers = AnnotationSerializer.Clone(covers);
            foreach (var a in covers)
            {
                if (Hides(a)) a.Opacity = 1; // a see-through redaction still means "do not read this"
            }
            using var flat = ImageUtil.Flatten(image, covers);
            return ImageUtil.Normalize(flat); // a plain bitmap, which any thread may read and scale
        }
    }
}
