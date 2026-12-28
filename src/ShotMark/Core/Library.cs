using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace ShotMark.Core
{
    /// <summary>
    /// One capture of the library. Making an item costs nothing but the name and date of the file; the picture
    /// (and the date of the capture) is read when <see cref="Thumbnail"/> is first asked for, that is, when the
    /// card shows up on screen.
    /// </summary>
    public sealed class LibraryItem : INotifyPropertyChanged
    {
        /// <param name="thumbnail">The picture, when it is already known (then nothing is loaded later).</param>
        public LibraryItem(string path, DateTime modified, Bitmap? thumbnail = null)
        {
            Path = path;
            Modified = modified;
            _thumbnail = thumbnail;
            _loaded = thumbnail != null;
        }

        /// <summary>The same file after it was written again: the old picture stays until the new one is read.</summary>
        internal LibraryItem(LibraryItem previous, DateTime modified) : this(previous.Path, modified)
        {
            _thumbnail = previous._thumbnail;
            _created = previous._created;
        }

        public string Path { get; }
        public DateTime Modified { get; }

        private Bitmap? _thumbnail;
        private DateTime? _created;
        private bool _loaded;

        /// <summary>Null at first; <see cref="PropertyChanged"/> tells when it has been read.</summary>
        public Bitmap? Thumbnail
        {
            get
            {
                if (!Volatile.Read(ref _loaded)) ThumbnailLoader.Request(this);
                return _thumbnail;
            }
        }

        /// <summary>When the capture was taken; until the file is read (or when it does not tell), when it was last saved.</summary>
        public DateTime Date => _created ?? Modified;

        public string Title => Date.ToString("dd/MM HH:mm:ss");

        public string FileName => System.IO.Path.GetFileNameWithoutExtension(Path);

        public event PropertyChangedEventHandler? PropertyChanged;

        internal void SetPreview(Bitmap? thumbnail, DateTime? created)
        {
            if (thumbnail != null) _thumbnail = thumbnail;
            bool dated = created != null && created != _created;
            if (dated)
            {
                _created = created;
                _haystack = null;
            }
            Volatile.Write(ref _loaded, true);
            Dispatcher.UIThread.Post(() =>
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
                if (dated) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
            });
        }

        /// <summary>Frees the picture of a card that has not been on screen for long; it is read again if needed.</summary>
        internal void DropPreview()
        {
            _thumbnail = null;
            Volatile.Write(ref _loaded, false);
        }

        private string? _haystack, _haystackText;

        /// <summary>Case- and accent-insensitive match on name, date and recognised text.</summary>
        public bool Matches(string query) => Matches(Terms(query));

        internal static string[] Terms(string query) => Fold(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);

        internal bool Matches(string[] terms)
        {
            if (terms.Length == 0) return true;
            // Folding is slow for long texts and this runs for every item at every key typed in the search box.
            string? text = LibraryIndex.Get(Path);
            string? hay = _haystack;
            if (hay == null || !ReferenceEquals(text, _haystackText))
            {
                const string date = "dd/MM/yyyy HH:mm";
                hay = Fold(FileName + " " + Modified.ToString(date) + " " + _created?.ToString(date) + " " + text);
                _haystack = hay;
                _haystackText = text;
            }
            foreach (var term in terms)
            {
                if (!hay.Contains(term, StringComparison.Ordinal)) return false;
            }
            return true;
        }

        private static string Fold(string s)
        {
            var normalized = (s ?? "").ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD);
            var sb = new System.Text.StringBuilder(normalized.Length);
            foreach (var c in normalized)
            {
                if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark) sb.Append(c);
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// Reads library pictures on one worker, the last ones asked for first: they are the cards on screen now,
    /// while the older requests may have been scrolled past.
    /// </summary>
    internal static class ThumbnailLoader
    {
        private const int Width = 160;
        private const int MaxWaiting = 80;
        /// <summary>Pictures kept in memory (about 60 KB each).</summary>
        internal const int MaxLoaded = 400;

        private static readonly object Gate = new object();
        private static readonly LinkedList<LibraryItem> Waiting = new LinkedList<LibraryItem>();
        private static readonly HashSet<LibraryItem> Known = new HashSet<LibraryItem>();
        private static readonly Queue<LibraryItem> Loaded = new Queue<LibraryItem>();
        private static bool _running;

        public static void Request(LibraryItem item)
        {
            lock (Gate)
            {
                if (!Known.Add(item)) return;
                Waiting.AddLast(item);
                if (Waiting.Count > MaxWaiting)
                {
                    Known.Remove(Waiting.First!.Value); // asked for again if it comes back into view
                    Waiting.RemoveFirst();
                }
                if (_running) return;
                _running = true;
            }
            Task.Run(Work);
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
                        _running = false;
                        return;
                    }
                    item = Waiting.Last!.Value;
                    Waiting.RemoveLast();
                }

                var picture = DocumentStore.LoadPreview(item.Path, Width, out var created);
                item.SetPreview(picture, created);
                lock (Gate)
                {
                    Known.Remove(item);
                    Loaded.Enqueue(item);
                    if (Loaded.Count > MaxLoaded) Loaded.Dequeue().DropPreview();
                }
            }
        }
    }

    /// <summary>The folder where every capture is auto-saved (Pictures\ShotMark).</summary>
    public static class Library
    {
        public static string Folder
        {
            get
            {
                var f = AppSettings.Current.LibraryFolder;
                return string.IsNullOrWhiteSpace(f) ? AppSettings.DefaultLibraryFolder : f;
            }
        }

        public static string NewPath()
        {
            Directory.CreateDirectory(Folder);
            string baseName = AppSettings.Current.BuildFileName(DateTime.Now);
            string path = System.IO.Path.Combine(Folder, baseName + DocumentStore.Extension);
            int i = 2;
            while (File.Exists(path) || DocumentStore.IsPending(path))
            {
                path = System.IO.Path.Combine(Folder, $"{baseName} ({i++}){DocumentStore.Extension}");
            }
            return path;
        }

        /// <summary>
        /// Every capture, last saved first. Fast even with thousands of files (none is opened) and safe on any thread.
        /// </summary>
        /// <param name="known">The items on screen, by path: those of unchanged files are returned again, with their pictures.</param>
        public static List<LibraryItem> ListAll(IReadOnlyDictionary<string, LibraryItem>? known = null)
        {
            var folder = new DirectoryInfo(Folder);
            if (!folder.Exists) return new List<LibraryItem>();
            return folder.EnumerateFiles("*" + DocumentStore.Extension)
                .Select(f =>
                {
                    DateTime modified = f.LastWriteTime;
                    if (known == null || !known.TryGetValue(f.FullName, out var old)) return new LibraryItem(f.FullName, modified);
                    return old.Modified == modified ? old : new LibraryItem(old, modified);
                })
                .OrderByDescending(i => i.Modified)
                .ThenByDescending(i => i.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// The captures whose name, date or recognised text contain every word of the query (all of them when it is
        /// empty). Safe on any thread; the first search over a big library takes a moment, so run it on a worker.
        /// </summary>
        public static List<LibraryItem> Search(IEnumerable<LibraryItem> items, string query, CancellationToken ct = default)
        {
            string[] terms = LibraryItem.Terms(query);
            var found = new List<LibraryItem>();
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                if (item.Matches(terms)) found.Add(item);
            }
            return found;
        }

        /// <summary>
        /// Deals with the temporary files a crash (or a version up to 1.2.1, when the project was in use by another
        /// program) left in the library: complete ones newer than the project become a "(recuperado)" capture, so the
        /// edits in them are not lost; the others are deleted. For a worker thread at startup.
        /// </summary>
        /// <returns>The recovered files.</returns>
        internal static List<string> RecoverLeftovers()
        {
            var recovered = new List<string>();
            var folder = new DirectoryInfo(Folder);
            if (!folder.Exists) return recovered;
            foreach (var temp in folder.GetFiles("*" + DocumentStore.Extension + ".tmp"))
            {
                try
                {
                    string path = temp.FullName.Substring(0, temp.FullName.Length - ".tmp".Length);
                    // Not one being written right now (another computer may share the folder).
                    if (DocumentStore.IsPending(path) || DateTime.UtcNow - temp.LastWriteTimeUtc < TimeSpan.FromMinutes(2)) continue;

                    bool newer = !File.Exists(path) || File.GetLastWriteTimeUtc(path) < temp.LastWriteTimeUtc;
                    if (newer && DocumentStore.IsComplete(temp.FullName))
                    {
                        string copy = File.Exists(path) ? DocumentStore.NewCopyPath(path) : path;
                        File.Move(temp.FullName, copy);
                        recovered.Add(copy);
                    }
                    else
                    {
                        temp.Delete();
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use: next time.
                }
            }
            return recovered;
        }
    }
}
