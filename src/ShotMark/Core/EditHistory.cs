using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Media.Imaging;

namespace ShotMark.Core
{
    /// <summary>One state of the document: the (shared, immutable) image and each layer as compact JSON.</summary>
    public sealed class EditorSnapshot
    {
        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions(AnnotationSerializer.Options) { WriteIndented = false };

        private readonly byte[][] _layers;

        public EditorSnapshot(Bitmap image, IEnumerable<Annotation> annotations)
        {
            Image = image;
            _layers = annotations.Select(a => JsonSerializer.SerializeToUtf8Bytes(a, Options)).ToArray();
        }

        public Bitmap Image { get; }

        internal IReadOnlyList<byte[]> Layers => _layers;

        internal long ImageBytes => (long)Image.PixelSize.Width * Image.PixelSize.Height * 4;

        /// <summary>New, independent copies of the layers.</summary>
        public List<Annotation> RestoreAnnotations() =>
            _layers.Select(json => JsonSerializer.Deserialize<Annotation>(json, Options)!).ToList();

        /// <summary>Uses the other snapshot's memory for the layers that are equal: most steps change just one.</summary>
        internal void ShareWith(EditorSnapshot other)
        {
            var known = new HashSet<byte[]>(other._layers, SameBytes.Instance);
            for (int i = 0; i < _layers.Length; i++)
            {
                if (known.TryGetValue(_layers[i], out var same)) _layers[i] = same;
            }
        }

        private sealed class SameBytes : IEqualityComparer<byte[]>
        {
            public static readonly SameBytes Instance = new SameBytes();

            public bool Equals(byte[]? a, byte[]? b) => a.AsSpan().SequenceEqual(b);

            public int GetHashCode(byte[] data)
            {
                var hash = new HashCode();
                hash.AddBytes(data);
                return hash.ToHashCode();
            }
        }
    }

    /// <summary>
    /// Undo/redo stacks of whole-document snapshots, limited in steps and in memory: rotating, resizing or
    /// cropping keeps a full image per step.
    /// </summary>
    public sealed class EditHistory
    {
        private const int MaxSteps = 100;

        /// <summary>These last steps can always be undone, however large the image is.</summary>
        private const int MinSteps = 3;

        private readonly long _maxBytes;
        private readonly List<EditorSnapshot> _undo = new List<EditorSnapshot>();
        private readonly List<EditorSnapshot> _redo = new List<EditorSnapshot>();
        private List<EditorSnapshot> _redoBeforePush = new List<EditorSnapshot>();

        public EditHistory(long maxBytes = 256L * 1024 * 1024)
        {
            _maxBytes = maxBytes;
        }

        public bool CanUndo => _undo.Count > 0;
        public bool CanRedo => _redo.Count > 0;

        /// <summary>
        /// Memory held by the snapshots. What they share counts once, and the newest image does not count: it is
        /// (or was a moment ago) the open document's own, so dropping steps would not free it.
        /// </summary>
        public long Bytes
        {
            get
            {
                var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
                if (_undo.Count > 0) seen.Add(_undo[^1].Image);
                long total = 0;
                foreach (var s in _undo.Concat(_redo))
                {
                    if (seen.Add(s.Image)) total += s.ImageBytes;
                    foreach (var layer in s.Layers)
                    {
                        if (seen.Add(layer)) total += layer.Length;
                    }
                }
                return total;
            }
        }

        public void Push(EditorSnapshot snapshot)
        {
            if (_undo.Count > 0) snapshot.ShareWith(_undo[^1]);
            _undo.Add(snapshot);
            _redoBeforePush = new List<EditorSnapshot>(_redo);
            _redo.Clear();

            bool image = false;
            while (_undo.Count > MaxSteps || (_undo.Count > MinSteps && Bytes > _maxBytes))
            {
                image |= !ReferenceEquals(_undo[0].Image, _undo[1].Image);
                _undo.RemoveAt(0);
            }
            // The pixels live outside the managed heap, so nothing else tells the collector that it is worth running.
            if (image) GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false);
        }

        /// <summary>Takes back the last <see cref="Push"/> (the change was cancelled), redo steps included.</summary>
        public void CancelPush()
        {
            if (_undo.Count == 0) return;
            _undo.RemoveAt(_undo.Count - 1);
            _redo.AddRange(_redoBeforePush);
            _redoBeforePush = new List<EditorSnapshot>();
        }

        public EditorSnapshot? Undo(EditorSnapshot current)
        {
            if (_undo.Count == 0) return null;
            var s = _undo[^1];
            _undo.RemoveAt(_undo.Count - 1);
            current.ShareWith(s);
            _redo.Add(current);
            return s;
        }

        public EditorSnapshot? Redo(EditorSnapshot current)
        {
            if (_redo.Count == 0) return null;
            var s = _redo[^1];
            _redo.RemoveAt(_redo.Count - 1);
            current.ShareWith(s);
            _undo.Add(current);
            return s;
        }

        public void Clear()
        {
            _undo.Clear();
            _redo.Clear();
            _redoBeforePush.Clear();
        }
    }
}
