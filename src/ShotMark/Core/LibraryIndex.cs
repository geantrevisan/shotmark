using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace ShotMark.Core
{
    /// <summary>
    /// Searchable text of each capture (filled by OCR), stored as index.json in the library folder.
    /// Keys are file names, so the index survives moving the whole folder. An empty text means "read, nothing found";
    /// a capture without an entry has not been read yet.
    /// </summary>
    public static class LibraryIndex
    {
        private static readonly object Gate = new object();
        /// <summary>
        /// Raised when the entries of older versions can no longer be trusted. Version 2: text hidden by a redaction
        /// layer is left out (see Services.TextIndexer), and a failure of the OCR program is not recorded as "no text".
        /// </summary>
        public const int CurrentVersion = 2;

        /// <summary>Where the version is stored: not a possible file name, and just one more text for older versions.</summary>
        private const string VersionKey = "?version";

        private static Dictionary<string, string>? _cache;
        private static string? _cacheFolder;

        private static string IndexPath => Path.Combine(Library.Folder, "index.json");

        private static Dictionary<string, string> Load()
        {
            if (_cache != null && _cacheFolder == Library.Folder) return _cache;
            Flush(); // the library moved: what is pending belongs to the old folder
            _cacheFolder = Library.Folder;
            try
            {
                string? json = null;
                if (File.Exists(IndexPath)) SafeFile.Retry(() => json = File.ReadAllText(IndexPath), 50, 100, 200);
                _cache = json != null
                    ? JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>()
                    : new Dictionary<string, string> { [VersionKey] = CurrentVersion.ToString() };
            }
            catch (Exception)
            {
                _cache = new Dictionary<string, string>();
            }
            _cache = new Dictionary<string, string>(_cache, StringComparer.OrdinalIgnoreCase);
            return _cache;
        }

        public static string? Get(string path)
        {
            lock (Gate)
            {
                return Load().TryGetValue(Path.GetFileName(path), out var t) ? t : null;
            }
        }

        public static bool Has(string path) => Get(path) != null;

        /// <summary>Version of the entries in the current index (1 when it does not say).</summary>
        public static int Version
        {
            get
            {
                lock (Gate) return Load().TryGetValue(VersionKey, out var v) && int.TryParse(v, out int version) ? version : 1;
            }
            set
            {
                lock (Gate)
                {
                    Load()[VersionKey] = value.ToString();
                    SaveSoon();
                }
            }
        }

        /// <summary>The file name and text of every indexed capture (a snapshot).</summary>
        public static List<KeyValuePair<string, string>> Entries()
        {
            lock (Gate) return Load().Where(e => e.Key != VersionKey).ToList();
        }

        public static void Set(string path, string text)
        {
            lock (Gate)
            {
                string key = Path.GetFileName(path);
                if (Load().TryGetValue(key, out var old) && old == text) return;
                Load()[key] = text ?? "";
                SaveSoon();
            }
        }

        public static void Remove(string path)
        {
            lock (Gate)
            {
                if (Load().Remove(Path.GetFileName(path))) SaveSoon();
            }
        }

        private const int SaveDelayMs = 10000;
        private static Timer? _timer;
        private static bool _unsaved;

        /// <summary>
        /// The whole file is rewritten each time, so changes that come together (indexing old captures, deleting
        /// many) are written once, on a worker thread. The wait counts from the first of them: while old captures
        /// are being indexed there is always another change, and the file would only be written at the very end.
        /// </summary>
        private static void SaveSoon()
        {
            if (_unsaved) return;
            _unsaved = true;
            _timer ??= new Timer(_ => Flush());
            _timer.Change(SaveDelayMs, Timeout.Infinite);
        }

        /// <summary>Writes pending changes now (also called on exit).</summary>
        public static void Flush()
        {
            lock (Gate)
            {
                if (!_unsaved || _cache == null || _cacheFolder == null) return;
                _unsaved = false;
                try
                {
                    Directory.CreateDirectory(_cacheFolder);
                    SafeFile.WriteAllText(Path.Combine(_cacheFolder, "index.json"), JsonSerializer.Serialize(_cache));
                }
                catch (Exception)
                {
                    // In use, disk full…: later. The file may still hold text that the user has hidden since.
                    SaveSoon();
                }
            }
        }
    }
}
