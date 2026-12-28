using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;

namespace ShotMark.Core
{
    /// <summary>A capture being edited: the base image plus editable annotations.</summary>
    public sealed class CaptureDocument
    {
        public CaptureDocument(Bitmap image)
        {
            Image = image;
        }

        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public Bitmap Image { get; set; }
        public List<Annotation> Annotations { get; set; } = new List<Annotation>();

        /// <summary>Location of the .smk file, or null if never saved.</summary>
        public string? FilePath { get; set; }

        public string DisplayName => FilePath != null ? Path.GetFileNameWithoutExtension(FilePath) : "Nova captura";

        /// <summary>What the searchable text of this capture was read from (see Services.TextIndexer); null = not read yet.</summary>
        internal (Bitmap Image, string Covers)? IndexedFrom { get; set; }

        /// <summary>Why the last attempt to write the file failed (kept by the editor; only meaningful while the document is unsaved).</summary>
        internal Exception? SaveError { get; set; }

        /// <summary>Deleted by the user: a write that was still failing must not bring it back.</summary>
        internal bool Deleted { get; set; }
    }

    /// <summary>
    /// The project file could not be replaced (another program holds it), so the edits went to a copy beside it.
    /// The document is still unsaved as far as its own file is concerned; the message is written for the user.
    /// </summary>
    public sealed class SavedToCopyException : IOException
    {
        public SavedToCopyException(string path, string copyPath, Exception inner)
            : base($"\"{Path.GetFileName(path)}\" está em uso por outro programa. As alterações foram guardadas em \"{Path.GetFileName(copyPath)}\".", inner)
        {
            CopyPath = copyPath;
        }

        public string CopyPath { get; }
    }

    public static class AnnotationSerializer
    {
        public static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        };

        public static string Serialize(List<Annotation> annotations) => JsonSerializer.Serialize(annotations, Options);

        public static List<Annotation> Deserialize(string json) =>
            JsonSerializer.Deserialize<List<Annotation>>(json, Options) ?? new List<Annotation>();

        public static List<Annotation> Clone(List<Annotation> annotations) => Deserialize(Serialize(annotations));
    }

    /// <summary>
    /// Reads and writes the ShotMark project format (.smk): a zip containing the original
    /// image (image.png), the annotations (document.json) and a flattened preview (preview.png).
    /// </summary>
    public static class DocumentStore
    {
        public const string Extension = ".smk";
        private const string ImageEntry = "image.png";
        private const string ManifestEntry = "document.json";
        private const string PreviewEntry = "preview.png";

        internal sealed class Manifest
        {
            public int Version { get; set; } = 1;
            public string Id { get; set; } = "";
            public DateTime CreatedUtc { get; set; }
            public List<Annotation> Annotations { get; set; } = new List<Annotation>();
        }

        /// <summary>One project file waiting to be written (a snapshot: later edits do not affect it).</summary>
        private sealed class PendingWrite
        {
            public string Path = "";
            public byte[] Manifest = Array.Empty<byte>();
            public Bitmap? Image;
            public Bitmap? Preview;
        }

        private static readonly object Gate = new object();
        private static readonly List<PendingWrite> Pending = new List<PendingWrite>();
        private static Task _lastWrite = Task.CompletedTask;

        /// <summary>
        /// Raised on the UI thread by <see cref="SaveAsync"/> before anything is written: the text index drops
        /// what was read from a picture that is about to be cropped or redacted.
        /// </summary>
        internal static event Action<CaptureDocument>? Saving;

        /// <summary>True while the file is queued or being written (it may not exist on disk yet).</summary>
        public static bool IsPending(string path)
        {
            lock (Gate) return Pending.Exists(p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Files whose last write failed. Their documents are still in memory and will be written there later.</summary>
        private static readonly HashSet<string> Unwritten = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>True when the name belongs to a document, even if the file is not on disk: a new capture must not take it.</summary>
        internal static bool IsClaimed(string path)
        {
            lock (Gate) return Unwritten.Contains(path) || IsPending(path);
        }

        /// <summary>Waits for every queued file to be on disk (before exiting, or before reading a file just saved).</summary>
        public static void FlushPending(int timeoutMs = 20000)
        {
            Task last;
            lock (Gate) last = _lastWrite;
            try { last.Wait(timeoutMs); }
            catch (AggregateException) { /* reported to whoever asked for that save */ }
        }

        /// <summary>Writes the project file and waits for it. UI thread only, see <see cref="SaveAsync"/>.</summary>
        public static void Save(CaptureDocument doc, string path) => SaveAsync(doc, path).GetAwaiter().GetResult();

        /// <summary>
        /// Takes a snapshot of the document and writes it in the background, in the order of the calls.
        /// UI thread only (the preview is rendered with the annotations); <see cref="CaptureDocument.FilePath"/>
        /// is set right away. The task fails when the file could not be written.
        /// </summary>
        public static Task SaveAsync(CaptureDocument doc, string path)
        {
            var manifest = new Manifest
            {
                Id = doc.Id,
                CreatedUtc = doc.CreatedUtc,
                Annotations = doc.Annotations,
            };

            var write = new PendingWrite
            {
                Path = path,
                Manifest = JsonSerializer.SerializeToUtf8Bytes(manifest, AnnotationSerializer.Options),
                Image = doc.Image,
                Preview = ImageUtil.FlattenPreview(doc.Image, doc.Annotations, 360),
            };
            doc.FilePath = path;
            Saving?.Invoke(doc);

            lock (Gate)
            {
                Pending.Add(write);
                return _lastWrite = _lastWrite.ContinueWith(_ =>
                {
                    bool done = false;
                    try
                    {
                        Write(write);
                        done = true;
                    }
                    finally
                    {
                        write.Preview?.Dispose();
                        write.Image = write.Preview = null; // the finished task stays referenced: don't keep the capture alive
                        lock (Gate)
                        {
                            Pending.Remove(write);
                            if (done) Unwritten.Remove(path);
                            else Unwritten.Add(path);
                        }
                    }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }

        private static void Write(PendingWrite write)
        {
            string path = write.Path;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            byte[] imageBytes = ImageUtil.CachedPng(write.Image!);
            byte[] previewBytes = ImageUtil.EncodePngFast(write.Preview!);

            // Write to a temp file first so a crash never leaves a half-written project.
            string temp = path + ".tmp";
            try
            {
                using (var fs = File.Create(temp))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    WriteEntry(zip, ImageEntry, imageBytes, CompressionLevel.NoCompression);
                    WriteEntry(zip, ManifestEntry, write.Manifest, CompressionLevel.Optimal);
                    WriteEntry(zip, PreviewEntry, previewBytes, CompressionLevel.NoCompression);
                }

                try
                {
                    // About 2 s in all: the UI thread may be waiting (closing the editor, leaving the app).
                    SafeFile.Retry(() => File.Move(temp, path, overwrite: true), 100, 200, 400, 600, 700);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Never written in place: that could destroy the original picture halfway.
                    string copy = CopyFor(path);
                    File.Move(temp, copy, overwrite: true);
                    Copies[path] = (copy, File.GetLastWriteTimeUtc(copy));
                    throw new SavedToCopyException(path, copy, ex);
                }
                DropCopy(path);
            }
            finally
            {
                SafeFile.TryDelete(temp);
            }
        }

        /// <summary>Files whose last edits had to go to a copy, and when it was written. Written by the writer task only.</summary>
        private static readonly ConcurrentDictionary<string, (string Path, DateTime Written)> Copies =
            new ConcurrentDictionary<string, (string, DateTime)>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The edits in the copy of this file were saved somewhere else: the copy goes away, after the queued writes.</summary>
        internal static void ForgetCopy(string path) => AfterWrites(() => DropCopy(path));

        /// <summary>The user chose to stay with the copy: it is a capture of its own now, and later saves of the file leave it alone.</summary>
        internal static void KeepCopy(string path) => AfterWrites(() => Copies.TryRemove(path, out _));

        private static void AfterWrites(Action action)
        {
            lock (Gate) _lastWrite = _lastWrite.ContinueWith(_ => action(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        /// <summary>The same copy is reused while the file stays blocked, instead of leaving one per attempt.</summary>
        private static string CopyFor(string path)
        {
            // Not when the user has opened the copy and worked on it: that would throw those edits away.
            if (Copies.TryGetValue(path, out var known) && (!File.Exists(known.Path) || File.GetLastWriteTimeUtc(known.Path) == known.Written))
                return known.Path;
            return NewCopyPath(path);
        }

        /// <summary>A free name beside the file: "x (recuperado).smk", "x (recuperado 2).smk"…</summary>
        internal static string NewCopyPath(string path)
        {
            string stem = Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetFileNameWithoutExtension(path));
            string copy = $"{stem} (recuperado){Extension}";
            for (int i = 2; File.Exists(copy); i++) copy = $"{stem} (recuperado {i}){Extension}";
            return copy;
        }

        /// <summary>The file itself is up to date again: the copy goes away, unless the user has worked on it.</summary>
        private static void DropCopy(string path)
        {
            if (!Copies.TryRemove(path, out var copy)) return;
            try
            {
                if (File.GetLastWriteTimeUtc(copy.Path) == copy.Written) File.Delete(copy.Path);
            }
            catch (Exception)
            {
                // A spare copy does no harm.
            }
        }

        /// <summary>Reads a project file. Safe to call from a background thread.</summary>
        public static CaptureDocument Load(string path)
        {
            if (IsPending(path)) FlushPending();
            byte[] png;
            string? json = null;
            // Decoding takes much longer than reading and, on Windows, a file cannot be replaced while it is open.
            using (var fs = SafeFile.OpenShared(path))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                var imageEntry = zip.GetEntry(ImageEntry) ?? throw new InvalidDataException("Arquivo .smk sem imagem.");
                using (var s = imageEntry.Open())
                using (var ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    png = ms.ToArray();
                }
                if (zip.GetEntry(ManifestEntry) is ZipArchiveEntry manifestEntry)
                {
                    using var s = manifestEntry.Open();
                    using var reader = new StreamReader(s, Encoding.UTF8);
                    json = reader.ReadToEnd();
                }
            }
            var image = ImageUtil.Decode(new MemoryStream(png));
            ImageUtil.RememberPng(image, png); // saving the edits writes the same picture back

            var doc = new CaptureDocument(image) { FilePath = path };
            Manifest? manifest;
            try
            {
                manifest = json != null ? JsonSerializer.Deserialize<Manifest>(json, AnnotationSerializer.Options) : null;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                throw new InvalidDataException("As anotações deste arquivo não puderam ser lidas. " +
                    "Se ele foi salvo por uma versão mais nova do ShotMark, atualize o programa para abri-lo.", ex);
            }
            if (manifest != null)
            {
                if (!string.IsNullOrEmpty(manifest.Id)) doc.Id = manifest.Id;
                doc.CreatedUtc = manifest.CreatedUtc;
                doc.Annotations = manifest.Annotations ?? new List<Annotation>();
            }
            doc.IndexedFrom = (image, Redaction.Key(doc.Annotations));
            return doc;
        }

        /// <summary>Only the annotations of a project file (the picture is not read).</summary>
        /// <param name="createdUtc">When the capture was taken.</param>
        internal static List<Annotation> LoadAnnotations(string path, out DateTime createdUtc)
        {
            createdUtc = default;
            using var fs = SafeFile.OpenShared(path);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            var entry = zip.GetEntry(ManifestEntry);
            if (entry == null) return new List<Annotation>();
            using var s = entry.Open();
            using var reader = new StreamReader(s, Encoding.UTF8);
            var manifest = JsonSerializer.Deserialize<Manifest>(reader.ReadToEnd(), AnnotationSerializer.Options);
            createdUtc = manifest?.CreatedUtc ?? default;
            return manifest?.Annotations ?? new List<Annotation>();
        }

        /// <summary>True for a whole project file (not one cut short while it was being written).</summary>
        internal static bool IsComplete(string path)
        {
            try
            {
                using var fs = SafeFile.OpenShared(path);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read); // the directory of a zip is at its end
                return zip.GetEntry(ImageEntry) != null && zip.GetEntry(ManifestEntry) != null;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        public static Bitmap? LoadPreview(string path, int decodeWidth) => LoadPreview(path, decodeWidth, out _);

        /// <param name="created">When the capture was taken (local time), if the file tells.</param>
        internal static Bitmap? LoadPreview(string path, int decodeWidth, out DateTime? created)
        {
            created = null;
            try
            {
                using var fs = SafeFile.OpenShared(path);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
                created = ReadCreated(zip);
                var entry = zip.GetEntry(PreviewEntry) ?? zip.GetEntry(ImageEntry);
                if (entry == null) return null;

                using var s = entry.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                ms.Position = 0;

                return Bitmap.DecodeToWidth(ms, Math.Max(1, decodeWidth), BitmapInterpolationMode.HighQuality);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static readonly Regex CreatedPattern = new Regex("\"createdUtc\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>The date is at the start of the manifest: the annotations after it (possibly megabytes) are not parsed.</summary>
        private static DateTime? ReadCreated(ZipArchive zip)
        {
            var entry = zip.GetEntry(ManifestEntry);
            if (entry == null) return null;
            using var s = entry.Open();
            var head = new byte[512];
            int length = s.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            var match = CreatedPattern.Match(Encoding.UTF8.GetString(head, 0, length));
            if (!match.Success || !DateTime.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc) || utc.Year < 2000)
                return null;
            return utc.ToLocalTime();
        }

        private static void WriteEntry(ZipArchive zip, string name, byte[] data, CompressionLevel level)
        {
            var entry = zip.CreateEntry(name, level);
            using var s = entry.Open();
            s.Write(data, 0, data.Length);
        }
    }
}
