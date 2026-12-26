using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace ShotMark.Core
{
    /// <summary>
    /// Searchable text of each capture (filled by OCR), stored as index.json in the library folder.
    /// Keys are file names, so the index survives moving the whole folder.
    /// </summary>
    public static class LibraryIndex
    {
        private static readonly object Gate = new object();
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
                _cache = File.Exists(IndexPath)
                    ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(IndexPath)) ?? new Dictionary<string, string>()
                    : new Dictionary<string, string>();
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

        public static void Set(string path, string text)
        {
            lock (Gate)
            {
                Load()[Path.GetFileName(path)] = text ?? "";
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

        private const int SaveDelayMs = 2000;
        private static Timer? _timer;
        private static bool _unsaved;

        /// <summary>
        /// The whole file is rewritten each time, so changes that come together (indexing old captures,
        /// deleting many) are written once, on a worker thread.
        /// </summary>
        private static void SaveSoon()
        {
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
                    // The index is only a search aid.
                }
            }
        }
    }
}
