using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using ShotMark.Core;
using ShotMark.Platform;

namespace ShotMark.Services
{
    /// <summary>
    /// Keeps the searchable text of the library (<see cref="LibraryIndex"/>) up to date in the background: new
    /// captures, captures that were cropped or had something hidden, and old ones that were never read.
    /// Only what can still be seen is read, so hidden text never ends up in index.json.
    /// </summary>
    internal static class TextIndexer
    {
        /// <summary>A capture waiting to be read, as it was when it was saved.</summary>
        private sealed class Job
        {
            public string Path = "";
            public Bitmap Image = null!;
            public List<Annotation> Covers = null!;
            public DateTime Due;
        }

        /// <summary>The last job of each file, until it is done. UI thread only.</summary>
        private static readonly Dictionary<string, Job> Jobs = new Dictionary<string, Job>(StringComparer.OrdinalIgnoreCase);
        private static bool _working;

        /// <summary>One recognition at a time: they take a whole processor.</summary>
        private static readonly SemaphoreSlim Engine = new SemaphoreSlim(1);

        private static bool Enabled => AppSettings.Current.IndexText && PlatformServices.Current.OcrAvailable;

        /// <summary>Starts following the documents being saved, and some seconds later reads the old captures.</summary>
        public static async void Start()
        {
            DocumentStore.Saving += Queue;
            try
            {
                await Task.Delay(5000); // never competes with the user opening the app
                await Task.Run(Upgrade);
                await IndexBacklogAsync();
            }
            catch (Exception ex)
            {
                Log.Error("Indexar biblioteca", ex);
            }
        }

        // ---- captures being saved ----------------------------------------------------

        /// <summary>
        /// Reads the text of the document again if the picture, or what is hidden in it, is not the one read before.
        /// The old text is dropped right away, whether or not it can be read again. UI thread only.
        /// </summary>
        public static void Queue(CaptureDocument doc)
        {
            string? path = doc.FilePath;
            if (path == null || !InLibrary(path)) return;

            string key = Redaction.Key(doc.Annotations);
            bool edited = doc.IndexedFrom != null;
            if (doc.IndexedFrom is { } last && ReferenceEquals(last.Image, doc.Image) && last.Covers == key) return;
            doc.IndexedFrom = (doc.Image, key);

            if (LibraryIndex.Has(path))
            {
                LibraryIndex.Remove(path);
                Task.Run(LibraryIndex.Flush); // not later: the file may hold what the user has just hidden
            }

            Jobs[path] = new Job
            {
                Path = path,
                Image = doc.Image,
                Covers = key.Length == 0 ? new List<Annotation>() : AnnotationSerializer.Clone(Redaction.Covers(doc.Annotations)),
                // A new capture: let the editor open first. An edit: more are probably coming.
                Due = DateTime.UtcNow.AddMilliseconds(edited ? 3000 : 400),
            };
            if (!_working) Work();
        }

        private static async void Work()
        {
            _working = true;
            try
            {
                while (Jobs.Count > 0)
                {
                    var job = Jobs.Values.MinBy(j => j.Due)!;
                    var wait = job.Due - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait);
                        continue; // it may have been replaced meanwhile
                    }
                    try
                    {
                        if (Enabled)
                        {
                            string text = await RecognizeAsync(job.Image, job.Covers);
                            // Not when the capture changed or was deleted while it was being read.
                            if (IsLatest(job) && (File.Exists(job.Path) || DocumentStore.IsPending(job.Path))) LibraryIndex.Set(job.Path, text);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error("Indexar texto (OCR)", ex); // without an entry, it is tried again at the next start
                    }
                    finally
                    {
                        if (IsLatest(job)) Jobs.Remove(job.Path);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("Indexar texto (OCR)", ex);
            }
            finally
            {
                _working = false;
            }
        }

        private static bool IsLatest(Job job) => Jobs.TryGetValue(job.Path, out var latest) && ReferenceEquals(latest, job);

        /// <summary>Text of the parts of the picture that are not hidden. Call it on the UI thread.</summary>
        private static async Task<string> RecognizeAsync(Bitmap image, List<Annotation> annotations)
        {
            var platform = PlatformServices.Current;
            await Engine.WaitAsync();
            try
            {
                var visible = Redaction.VisibleImage(image, annotations);
                try { return await Task.Run(() => platform.RecognizeTextAsync(visible)); }
                finally { if (!ReferenceEquals(visible, image)) visible.Dispose(); }
            }
            finally
            {
                Engine.Release();
            }
        }

        private static bool InLibrary(string path)
        {
            try
            {
                return string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(Library.Folder)), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // ---- old captures ------------------------------------------------------------

        /// <summary>
        /// Older versions stored the text of hidden areas, kept the text of what was cropped away later, and stored
        /// "no text" for every capture when the OCR program was not working. Those entries are dropped once, to be
        /// read again; so are the ones of deleted files.
        /// </summary>
        internal static void Upgrade()
        {
            string folder = Library.Folder;
            if (!Directory.Exists(folder) || LibraryIndex.Version >= LibraryIndex.CurrentVersion) return;
            int dropped = 0;
            foreach (var (name, text) in LibraryIndex.Entries())
            {
                string path = Path.Combine(folder, name);
                bool keep = false;
                try
                {
                    keep = text.Length > 0 && File.Exists(path) && Redaction.Covers(DocumentStore.LoadAnnotations(path, out var created)).Count == 0
                        // The text was read right after the capture; nothing tells whether a later edit cropped it.
                        && File.GetLastWriteTimeUtc(path) - created < TimeSpan.FromSeconds(3);
                }
                catch (Exception ex)
                {
                    Log.Error("Conferir o índice de busca: " + name, ex);
                }
                if (keep) continue;
                LibraryIndex.Remove(path);
                dropped++;
            }
            LibraryIndex.Version = LibraryIndex.CurrentVersion;
            LibraryIndex.Flush();
            if (dropped > 0) Log.Info($"Índice de busca atualizado: {dropped} capturas serão lidas de novo.");
        }

        /// <summary>Reads the captures that have no text yet, one at a time, last ones first.</summary>
        internal static async Task IndexBacklogAsync(int pauseMs = 300)
        {
            if (!Enabled) return;
            var pending = await Task.Run(() => Library.Scan().Where(i => !LibraryIndex.Has(i.Path)).ToList());
            if (pending.Count == 0) return;
            Log.Info($"Indexando texto de {pending.Count} capturas antigas");

            int failures = 0;
            foreach (var item in pending)
            {
                if (!Enabled) return;
                if (Jobs.ContainsKey(item.Path) || LibraryIndex.Has(item.Path)) continue; // saved again meanwhile
                DateTime read;
                CaptureDocument doc;
                try
                {
                    read = File.GetLastWriteTimeUtc(item.Path);
                    doc = await Task.Run(() => DocumentStore.Load(item.Path));
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException or NotSupportedException)
                {
                    Log.Error("Indexar captura antiga: " + Path.GetFileNameWithoutExtension(item.Path), ex);
                    LibraryIndex.Set(item.Path, ""); // a damaged file will not get better
                    continue;
                }
                catch (Exception ex)
                {
                    // Deleted, in use, on a drive that is away…: skipped for now.
                    Log.Error("Indexar captura antiga: " + Path.GetFileNameWithoutExtension(item.Path), ex);
                    continue;
                }

                try
                {
                    string text = await RecognizeAsync(doc.Image, doc.Annotations);
                    if (!Jobs.ContainsKey(item.Path) && !LibraryIndex.Has(item.Path) && File.Exists(item.Path)
                        && File.GetLastWriteTimeUtc(item.Path) == read)
                        LibraryIndex.Set(item.Path, text);
                    failures = 0;
                }
                catch (Exception ex)
                {
                    // The OCR program is at fault (no language installed, for instance), not the capture: record nothing.
                    Log.Error("Indexar captura antiga: " + Path.GetFileNameWithoutExtension(item.Path), ex);
                    if (++failures >= 2)
                    {
                        Log.Info("Indexação interrompida: o OCR não está funcionando. Continua na próxima vez que o ShotMark abrir.");
                        return;
                    }
                }
                finally
                {
                    doc.Image.Dispose();
                }
                await Task.Delay(pauseMs);
            }
        }
    }
}
