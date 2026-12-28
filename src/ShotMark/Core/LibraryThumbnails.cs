using System.Collections.Generic;
using System.Threading.Tasks;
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
                var preview = DocumentStore.LoadPreview(item.Path, Width, out var captured);
                Dispatcher.UIThread.Post(() =>
                {
                    lock (Gate) Busy.Remove(item);
                    item.SetPreview(modified, preview, captured);
                }, DispatcherPriority.Background);
            }
        }
    }
}
