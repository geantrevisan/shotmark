using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;

namespace ShotMark.Core
{
    /// <summary>
    /// Font lookup with a fallback. Documents name their fonts ("Segoe UI" by default), and those are
    /// not installed everywhere; an unknown family becomes the application's default font (Inter outside Windows).
    /// </summary>
    public static class Fonts
    {
        /// <summary>The family annotations use unless the user picks another one (also what old documents contain).</summary>
        public const string DefaultFamilyName = "Segoe UI";

        private static readonly ConcurrentDictionary<string, FontFamily> Cache = new ConcurrentDictionary<string, FontFamily>(StringComparer.OrdinalIgnoreCase);
        private static readonly object Gate = new object();
        private static HashSet<string>? _installed;
        private static List<string>? _names;

        /// <summary>The application's default font.</summary>
        public static FontFamily Default => FontManager.Current.DefaultFontFamily;

        /// <summary>Families installed on this machine, sorted by name (for the font menu).</summary>
        public static IReadOnlyList<string> InstalledFamilies
        {
            get
            {
                EnsureLoaded();
                return _names!;
            }
        }

        public static bool IsInstalled(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            EnsureLoaded();
            return _installed!.Contains(name.Trim());
        }

        /// <summary>
        /// The named family when it is installed, otherwise the default font. Accepts a comma separated
        /// list ("Segoe UI Variable Text, Segoe UI") and takes the first one that exists.
        /// </summary>
        public static FontFamily Resolve(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return Default;
            return Cache.GetOrAdd(name, static n =>
            {
                foreach (var part in n.Split(','))
                {
                    string candidate = part.Trim();
                    if (candidate.Length > 0 && IsInstalled(candidate)) return new FontFamily(candidate);
                }
                return Default;
            });
        }

        public static Typeface Typeface(string? family, FontWeight weight = FontWeight.Normal, FontStyle style = FontStyle.Normal) =>
            new Typeface(Resolve(family), style, weight, FontStretch.Normal);

        /// <summary>The first monospaced family available (release notes, code).</summary>
        public static FontFamily Monospace => Resolve("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, Liberation Mono, Noto Sans Mono, Courier New");

        private static void EnsureLoaded()
        {
            if (_installed != null) return;
            lock (Gate)
            {
                if (_installed != null) return;
                var names = new List<string>();
                try
                {
                    foreach (var f in FontManager.Current.SystemFonts)
                    {
                        if (!string.IsNullOrWhiteSpace(f.Name)) names.Add(f.Name);
                    }
                }
                catch (Exception)
                {
                    // No font enumeration on this system: everything falls back to the default font.
                }
                _names = names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
                _installed = new HashSet<string>(_names, StringComparer.OrdinalIgnoreCase);
            }
        }
    }
}
