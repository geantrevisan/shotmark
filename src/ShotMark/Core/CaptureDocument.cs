using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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

        /// <summary>True while the file is queued or being written (it may not exist on disk yet).</summary>
        public static bool IsPending(string path)
        {
            lock (Gate) return Pending.Exists(p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase));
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

            lock (Gate)
            {
                Pending.Add(write);
                return _lastWrite = _lastWrite.ContinueWith(_ =>
                {
                    try
                    {
                        Write(write);
                    }
                    finally
                    {
                        write.Preview?.Dispose();
                        write.Image = write.Preview = null; // the finished task stays referenced: don't keep the capture alive
                        lock (Gate) Pending.Remove(write);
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
            using (var fs = File.Create(temp))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteEntry(zip, ImageEntry, imageBytes, CompressionLevel.NoCompression);
                WriteEntry(zip, ManifestEntry, write.Manifest, CompressionLevel.Optimal);
                WriteEntry(zip, PreviewEntry, previewBytes, CompressionLevel.NoCompression);
            }
            File.Move(temp, path, overwrite: true);
        }

        /// <summary>Reads a project file. Safe to call from a background thread.</summary>
        public static CaptureDocument Load(string path)
        {
            if (IsPending(path)) FlushPending();
            using var fs = File.OpenRead(path);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

            var imageEntry = zip.GetEntry(ImageEntry) ?? throw new InvalidDataException("Arquivo .smk sem imagem.");
            byte[] png;
            using (var s = imageEntry.Open())
            using (var ms = new MemoryStream())
            {
                s.CopyTo(ms);
                png = ms.ToArray();
            }
            var image = ImageUtil.Decode(new MemoryStream(png));
            ImageUtil.RememberPng(image, png); // saving the edits writes the same picture back

            var doc = new CaptureDocument(image) { FilePath = path };

            var manifestEntry = zip.GetEntry(ManifestEntry);
            if (manifestEntry != null)
            {
                using var s = manifestEntry.Open();
                using var reader = new StreamReader(s, Encoding.UTF8);
                var manifest = JsonSerializer.Deserialize<Manifest>(reader.ReadToEnd(), AnnotationSerializer.Options);
                if (manifest != null)
                {
                    if (!string.IsNullOrEmpty(manifest.Id)) doc.Id = manifest.Id;
                    doc.CreatedUtc = manifest.CreatedUtc;
                    doc.Annotations = manifest.Annotations ?? new List<Annotation>();
                }
            }
            return doc;
        }

        public static Bitmap? LoadPreview(string path, int decodeWidth)
        {
            try
            {
                using var fs = File.OpenRead(path);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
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

        private static void WriteEntry(ZipArchive zip, string name, byte[] data, CompressionLevel level)
        {
            var entry = zip.CreateEntry(name, level);
            using var s = entry.Open();
            s.Write(data, 0, data.Length);
        }
    }
}
