using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace ShotMark.Core
{
    /// <summary>
    /// Reads the previews of the library cards that are on screen, on one worker thread, and keeps only the
    /// ones used last. A library with thousands of captures therefore costs no more than what is visible.
    /// </summary>
    internal static class LibraryThumbnails
    {
        private const int Width = 160;
        private const int MaxKept = 240;
        private const int MaxWaiting = 96;

        private static readonly object Gate = new object();
        private static readonly List<LibraryItem> Waiting = new List<LibraryItem>();
        private static readonly HashSet<LibraryItem> Busy = new HashSet<LibraryItem>();
        private static bool _working;

        // UI thread only: most recently shown first.
        private static readonly LinkedList<LibraryItem> Kept = new LinkedList<LibraryItem>();
        private static readonly Dictionary<LibraryItem, LinkedListNode<LibraryItem>> Nodes = new Dictionary<LibraryItem, LinkedListNode<LibraryItem>>();

        internal static int KeptCount => Kept.Count;

        /// <summary>Asks for the preview of a card. The newest requests go first: they are what the user is looking at.</summary>
        public static void Request(LibraryItem item)
        {
            lock (Gate)
            {
                if (!Busy.Add(item)) return;
                Waiting.Add(item);
                if (Waiting.Count > MaxWaiting)
                {
                    Busy.Remove(Waiting[0]); // scrolled past long ago; it asks again if it comes back
                    Waiting.RemoveAt(0);
                }
                if (_working) return;
                _working = true;
            }
            Task.Run(Work);
        }

        /// <summary>Marks a preview as just used and lets go of the oldest ones.</summary>
        public static void Touch(LibraryItem item)
        {
            if (Nodes.TryGetValue(item, out var node)) Kept.Remove(node);
            else node = Nodes[item] = new LinkedListNode<LibraryItem>(item);
            Kept.AddFirst(node);
            while (Kept.Count > MaxKept)
            {
                var last = Kept.Last!.Value;
                Kept.RemoveLast();
                Nodes.Remove(last);
                last.DropPreview(); // not disposed: a card may still be drawing it
            }
        }

        private static void Work()
        {
            while (true)
            {
                LibraryItem item;
                lock (Gate)
                {
                    if (Waiting.Count == 0)
                    {
                        _working = false;
                        return;
                    }
                    item = Waiting[^1];
                    Waiting.RemoveAt(Waiting.Count - 1);
                }
                var modified = item.Modified;
                Read(item.Path, out var preview, out var captured);
                Dispatcher.UIThread.Post(() =>
                {
                    lock (Gate) Busy.Remove(item);
                    item.SetPreview(modified, preview, captured);
                }, DispatcherPriority.Background);
            }
        }

        /// <summary>The stored preview and capture time of a project file (null for what cannot be read).</summary>
        internal static void Read(string path, out Bitmap? preview, out DateTime? captured)
        {
            preview = null;
            captured = null;
            try
            {
                // Shared for writing and deleting too: reading a card must never keep a save from replacing the file.
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
                if (zip.GetEntry("document.json") is { } manifest) captured = ReadCreated(manifest);
                var entry = zip.GetEntry("preview.png") ?? zip.GetEntry("image.png");
                if (entry == null) return;
                using var ms = new MemoryStream();
                using (var s = entry.Open()) s.CopyTo(ms);
                ms.Position = 0;
                preview = Bitmap.DecodeToWidth(ms, Width, BitmapInterpolationMode.HighQuality);
            }
            catch (Exception)
            {
                // Damaged, or gone meanwhile: the card stays without a picture.
            }
        }

        /// <summary>The date comes before the annotations, so the start of the manifest is enough.</summary>
        private static DateTime? ReadCreated(ZipArchiveEntry manifest)
        {
            var head = new byte[1024];
            int n;
            using (var s = manifest.Open()) n = s.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            var m = Regex.Match(Encoding.UTF8.GetString(head, 0, n), "\"createdUtc\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase);
            if (!m.Success || !DateTime.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc)) return null;
            return utc.Year < 2000 ? null : utc.ToLocalTime();
        }
    }
}
