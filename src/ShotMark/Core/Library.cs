using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace ShotMark.Core
{
    /// <summary>
    /// One project file of the library. The list holds every file of the folder, so an item starts with only what
    /// the folder listing tells; the preview is read when the card shows up (see <see cref="LibraryThumbnails"/>).
    /// </summary>
    public sealed class LibraryItem : INotifyPropertyChanged
    {
        public LibraryItem(string path, DateTime modified)
        {
            Path = path;
            Modified = modified;
            _nameDate = DateInName(FileName);
        }

        public string Path { get; }
        public DateTime Modified { get; private set; }

        /// <summary>When the capture was made: stored in the project, else in the file name, else the file's own date.</summary>
        public DateTime Captured => _captured ?? _nameDate ?? Modified;

        public string Title => Captured.ToString(Captured.Year == DateTime.Now.Year ? "dd/MM HH:mm:ss" : "dd/MM/yyyy HH:mm");

        public string Details
        {
            get
            {
                string text = $"{Path}\nCapturada em {Captured:dd/MM/yyyy HH:mm:ss}";
                // Saving takes a moment: only a real later edit is worth a line.
                return Modified - Captured > TimeSpan.FromSeconds(30) ? text + $"\nAlterada em {Modified:dd/MM/yyyy HH:mm:ss}" : text;
            }
        }

        public string FileName => System.IO.Path.GetFileNameWithoutExtension(Path);

        /// <summary>The preview, or null while it is being read. UI thread only: asking for it is what starts the reading.</summary>
        public Bitmap? Thumbnail
        {
            get
            {
                if (_thumbnail == null || _stale) LibraryThumbnails.Request(this);
                else LibraryThumbnails.Touch(this);
                return _thumbnail;
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private readonly DateTime? _nameDate;
        private DateTime? _captured;
        private Bitmap? _thumbnail;
        private bool _stale;

        /// <summary>The file was written again: the card keeps its old picture until the new one is read.</summary>
        internal void Update(DateTime modified)
        {
            if (modified == Modified) return;
            Modified = modified;
            _stale = true;
            Raise(nameof(Title), nameof(Details), nameof(Thumbnail));
        }

        internal void SetPreview(DateTime modified, Bitmap? preview, DateTime? captured)
        {
            if (captured != null) _captured = captured;
            if (preview != null)
            {
                _thumbnail = preview;
                _stale = modified != Modified;
                LibraryThumbnails.Touch(this);
            }
            Raise(nameof(Title), nameof(Details));
            if (preview != null) Raise(nameof(Thumbnail));
        }

        internal void DropPreview() => _thumbnail = null;

        private void Raise(params string[] names)
        {
            foreach (string name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        /// <summary>"Captura 2026-03-04 05.06.07" and the like (the default name pattern).</summary>
        internal static DateTime? DateInName(string name)
        {
            var m = Regex.Match(name, @"(20\d\d)-(\d\d)-(\d\d)[ _T]+(\d\d)[.\-h](\d\d)[.\-m](\d\d)");
            if (!m.Success) return null;
            int N(int g) => int.Parse(m.Groups[g].Value);
            try { return new DateTime(N(1), N(2), N(3), N(4), N(5), N(6)); }
            catch (ArgumentOutOfRangeException) { return null; }
        }

        private sealed record Haystack(string? Text, DateTime Captured, DateTime Modified, string Folded);
        private Haystack? _haystack; // replaced whole: the search runs on a worker thread

        /// <summary>Case- and accent-insensitive match on name, date and recognised text. Any thread.</summary>
        public bool Matches(string query)
        {
            string q = Fold(query);
            if (q.Length == 0) return true;
            // Folding is slow for long texts and this runs for every item at every key typed in the search box.
            string? text = LibraryIndex.Get(Path);
            var hay = _haystack;
            if (hay == null || !ReferenceEquals(text, hay.Text) || hay.Captured != Captured || hay.Modified != Modified)
            {
                string dates = Captured.ToString("dd/MM/yyyy HH:mm") + " " + Modified.ToString("dd/MM/yyyy HH:mm");
                _haystack = hay = new Haystack(text, Captured, Modified, Fold(FileName + " " + dates + " " + (text ?? "")));
            }
            foreach (var term in q.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!hay.Folded.Contains(term, StringComparison.Ordinal)) return false;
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
            while (File.Exists(path) || DocumentStore.IsClaimed(path))
            {
                path = System.IO.Path.Combine(Folder, $"{baseName} ({i++}){DocumentStore.Extension}");
            }
            return path;
        }

        /// <summary>Every project file of the folder with its date, last changed first. Any thread.</summary>
        public static List<(string Path, DateTime Modified)> Scan()
        {
            string folder = Folder;
            if (!Directory.Exists(folder)) return new List<(string, DateTime)>();
            return new DirectoryInfo(folder)
                .EnumerateFiles("*" + DocumentStore.Extension)
                .Select(f => (Path: f.FullName, Modified: f.LastWriteTime))
                .OrderByDescending(f => f.Modified)
                .ThenByDescending(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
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
