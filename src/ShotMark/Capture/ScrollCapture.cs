using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using ShotMark.Core;
using ShotMark.Platform;
using ShotMark.Services;

namespace ShotMark.Capture
{
    /// <summary>How a scrolling capture ended.</summary>
    public enum ScrollEnd
    {
        /// <summary>Reached the end of the page.</summary>
        Complete,
        /// <summary>The user stopped it.</summary>
        Stopped,
        /// <summary>The content never moved: the image is just what was on the screen.</summary>
        NotScrolled,
        /// <summary>The continuation could not be recognised: the image ends before the page does.</summary>
        LostTrack,
        /// <summary>The page is longer than the largest image.</summary>
        TooLong,
        /// <summary>The screen could not be read any more (e.g. it was locked).</summary>
        ScreenLost,
    }

    /// <summary>The stitched image (always what was captured up to the end, however it ended).</summary>
    public sealed record ScrollResult(Bitmap Image, ScrollEnd End)
    {
        /// <summary>What to tell the user; null when the whole page is there.</summary>
        public string? Warning => End switch
        {
            ScrollEnd.NotScrolled => "A área não rolou: a imagem tem só o que estava visível. Selecione a parte da janela que rola e tente de novo.",
            ScrollEnd.LostTrack => $"A captura com rolagem parou antes do fim da página ({Image.PixelSize.Height} px): não foi possível reconhecer a continuação. " +
                                   (Image.PixelSize.Height < 700 ? "Tente selecionar uma área mais alta." : "O que foi capturado até ali está na imagem."),
            ScrollEnd.TooLong => $"A página é longa demais: a imagem foi cortada em {Image.PixelSize.Height} px.",
            ScrollEnd.ScreenLost => $"Não foi possível ler a tela até o fim da página. A imagem tem o que foi capturado até ali ({Image.PixelSize.Height} px).",
            _ => null,
        };
    }

    /// <summary>What the scrolling capture needs from the screen (replaced by a simulated page in the self-test).</summary>
    internal interface IScrollSurface
    {
        /// <summary>One frame of the area: BGRA rows, top-down.</summary>
        byte[] Grab();
        /// <summary>Turns the wheel; positive = further down the page.</summary>
        void Scroll(int notches);
        Task Wait(int milliseconds);
        /// <summary>False while the mouse is somewhere else, where the wheel would not scroll the page.</summary>
        bool PointerInside { get; }
    }

    /// <summary>
    /// Scrolling capture: scrolls the window under the area with the mouse wheel, waits for the page
    /// to settle, finds how far the content moved (<see cref="ScrollMatcher"/>) and stitches everything
    /// into one tall image.
    ///
    /// Robust against the usual web-page problems:
    ///  - smooth scrolling / lazy images: each step waits until two grabs in a row are identical;
    ///  - fixed or sticky headers/footers: rows that stay in place between frames are excluded from
    ///    matching and stitching (the footer is added once at the end);
    ///  - buttons floating near the bottom and pictures that load late: each step also replaces the lowest
    ///    rows of the one before, by then further up on the screen;
    ///  - blank stretches taller than the area: the wheel distance learnt so far says how far the page went;
    ///  - the browser scrollbar: its thumb moves every step, so a changing strip on the right edge
    ///    is cropped from the final image.
    /// </summary>
    public static class ScrollCapture
    {
        private const int MaxSteps = 400;
        private const int MaxHeight = 32000;
        private const int EdgeScan = 28;       // right-edge columns checked for a scrollbar (at 100 % display scaling)
        private const int MaxNotches = 8;
        private const int DefaultNotch = 100;  // pixels per notch, until the page shows how many
        // How far to look for more content beyond a blank stretch.
        private const int MaxBlankSteps = 40, MaxBlankHeight = 3000;

        /// <summary>Row where the mouse stays (a share of the height). Rows it hovers are never taken from later frames.</summary>
        private const double PointerRow = 0.4;

        /// <summary>Null when the area is too small to scroll.</summary>
        public static async Task<ScrollResult?> RunAsync(PixelRect area, CancellationToken token, IProgress<string>? progress = null)
        {
            if (area.Width < 48 || area.Height < 80) return null;

            var platform = PlatformServices.Current;
            var oldCursor = platform.GetCursorPosition();
            platform.SetCursorPosition(area.Right - Math.Min(10, area.Width / 8), area.Y + (int)(area.Height * PointerRow));
            try
            {
                await Task.Delay(150);
                double scale = UI.WindowFit.MonitorAt(area.Center).Scale;
                int edge = (int)Math.Ceiling(EdgeScan * Math.Max(1, scale));
                return await RunAsync(new ScreenSurface(area), area.Width, area.Height, edge, token, progress);
            }
            finally
            {
                platform.SetCursorPosition(oldCursor.X, oldCursor.Y);
            }
        }

        private sealed class ScreenSurface : IScrollSurface
        {
            private readonly PixelRect _area;
            private readonly bool _pointerKnown;

            public ScreenSurface(PixelRect area)
            {
                _area = area;
                // Where the system does not tell the real position (Wayland), don't wait for it.
                _pointerKnown = area.ContainsExclusive(PlatformServices.Current.GetCursorPosition());
            }

            public byte[] Grab()
            {
                byte[] bytes = PlatformServices.Current.CaptureScreen(_area, false);
                if (bytes.Length != _area.Width * 4 * _area.Height)
                    throw new InvalidOperationException("A captura de tela devolveu um quadro de tamanho inesperado.");
                return bytes;
            }

            public void Scroll(int notches) => PlatformServices.Current.ScrollWheel(notches);
            public Task Wait(int milliseconds) => Task.Delay(milliseconds);
            public bool PointerInside => !_pointerKnown || _area.ContainsExclusive(PlatformServices.Current.GetCursorPosition());
        }

        internal static async Task<ScrollResult> RunAsync(IScrollSurface surface, int w, int h, int edge, CancellationToken token, IProgress<string>? progress = null)
        {
            edge = Math.Min(edge, w / 4);
            var stitcher = new Stitcher(w, h, edge);
            // Not guarded: without a first frame there is nothing to deliver.
            var prev = await SettleAsync(surface, null, w, h, edge);
            stitcher.Start(prev);

            ScrollEnd end = ScrollEnd.Complete;
            bool moved = false;
            try
            {
                double notch = 0;          // pixels per wheel notch: the mean of the steps that agree
                double rest = 0;           // fraction of a pixel not accounted for in blank stretches
                int sumDy = 0, sumNotches = 0;
                int agreed = 0, odd = 0;   // steps that confirmed / contradicted it
                int still = 0, blank = 0, blankHeight = 0;
                bool[]? panels = null;     // columns that never move (side menus)
                int top = 0, bottom = 0;
                (int Top, int Bottom) bands = (h, h); // the smallest fixed bands seen

                for (int step = 0; ; step++)
                {
                    if (token.IsCancellationRequested) { end = ScrollEnd.Stopped; break; }
                    if (stitcher.Height >= MaxHeight || step >= MaxSteps) { end = ScrollEnd.TooLong; break; }
                    if (!surface.PointerInside)
                    {
                        // The user is reaching for the "Parar" button, or doing something else: don't scroll that.
                        progress?.Report("Em pausa: volte o mouse para a área");
                        while (!surface.PointerInside && !token.IsCancellationRequested) await surface.Wait(100);
                        continue;
                    }

                    // The first step, of one notch, measures the wheel; the others move a bit less than half of the area.
                    int notches = notch > 0 ? (int)Math.Clamp((h - top - bottom) * 0.42 / notch, 1, MaxNotches) : 1;
                    int expected = (int)Math.Round(notch * notches + rest);
                    surface.Scroll(notches);
                    var next = await SettleAsync(surface, prev, w, h, edge);

                    if (next.SameContent(prev))
                    {
                        // The end of the page, or a stretch that looks the same after scrolling (blank, an empty grid).
                        int dy = await Task.Run(() => HiddenShift(prev, top, bottom, panels, expected, DefaultNotch * notches));
                        if (dy > 0 && blank < MaxBlankSteps && blankHeight < Math.Max(MaxBlankHeight, h * 3))
                        {
                            if (blank++ == 0) stitcher.Mark();
                            blankHeight += dy;
                            if (notch > 0) rest = Math.Clamp(rest + notch * notches - dy, -1, 1);
                            stitcher.Append(prev, next, new ScrollMatch(notch > 0 ? ScrollMatchKind.Assumed : ScrollMatchKind.Guessed, dy, top, bottom), notches);
                            progress?.Report("Procurando o fim da página…");
                            continue;
                        }
                        if (blank > 0 || ++still >= 2) break;
                        continue;
                    }

                    var match = await Task.Run(() => ScrollMatcher.Find(prev, next, expected, agreed >= 2, DefaultNotch * notches, bands));
                    if (!match.Found)
                    {
                        // Something on the page was still changing (carousel, lazy image): look again once.
                        await surface.Wait(500);
                        next = await SettleAsync(surface, null, w, h, edge);
                        if (!next.SameContent(prev)) match = await Task.Run(() => ScrollMatcher.Find(prev, next, expected, agreed >= 2, DefaultNotch * notches, bands));
                        else match = new ScrollMatch(ScrollMatchKind.Still, 0, top, bottom);
                    }
                    if (match.Kind == ScrollMatchKind.None && notches > 1)
                    {
                        // Back to where the last frame was, and forward in the smallest step: more of it stays in sight.
                        surface.Scroll(-notches);
                        await SettleAsync(surface, next, w, h, edge);
                        surface.Scroll(1);
                        next = await SettleAsync(surface, prev, w, h, edge);
                        notches = 1;
                        expected = (int)Math.Round(notch);
                        match = await Task.Run(() => ScrollMatcher.Find(prev, next, expected, agreed >= 2, DefaultNotch, bands));
                    }
                    if (match.Kind == ScrollMatchKind.Still)
                    {
                        if (blank > 0 || ++still >= 2) break;
                        continue;
                    }
                    if (!match.Found)
                    {
                        Log.Info($"Rolagem: sem correspondência no passo {step} (topo {match.Top}, base {match.Bottom}, distância esperada {expected})");
                        SaveDebugFrames(prev, next);
                        end = ScrollEnd.LostTrack;
                        break;
                    }

                    still = 0;
                    blank = blankHeight = 0;
                    stitcher.Keep();
                    stitcher.Append(prev, next, match, notches);
                    moved = true;
                    top = match.Top;
                    bottom = match.Bottom;
                    bands = (Math.Min(bands.Top, top), Math.Min(bands.Bottom, bottom));
                    if (match.Kind == ScrollMatchKind.Assumed) rest = Math.Clamp(rest + notch * notches - match.Dy, -1, 1);
                    if (match.Kind == ScrollMatchKind.Moved)
                    {
                        panels = ScrollMatcher.StillColumns(prev, next, top, bottom);
                        rest = 0;
                        bool first = notch <= 0;
                        if (!first && Math.Abs(match.Dy - expected) <= Math.Max(2, notches))
                        {
                            agreed++;
                            odd = 0;
                            sumDy += match.Dy;
                            sumNotches += notches;
                        }
                        else if (first || match.Dy > expected || ++odd >= 2)
                        {
                            // Shorter just once is the end of the page; otherwise the first measure was wrong.
                            agreed = 1;
                            odd = 0;
                            sumDy = match.Dy;
                            sumNotches = notches;
                        }
                        notch = (double)sumDy / sumNotches;
                        if (first) stitcher.ResolveGuesses(notch);
                    }
                    prev = next;
                    progress?.Report($"Capturando… {stitcher.Height} px");
                }
            }
            catch (Exception ex)
            {
                Log.Error("Rolagem: a tela não pôde mais ser lida", ex);
                end = ScrollEnd.ScreenLost;
            }

            stitcher.Rewind(); // a blank stretch with nothing after it was the end of the page
            if (end == ScrollEnd.Complete && !moved) end = ScrollEnd.NotScrolled;
            return new ScrollResult(await Task.Run(() => stitcher.Finish(MaxHeight)), end);
        }

        /// <summary>How far an unchanged picture may have moved without showing it; 0 when it would have shown.</summary>
        private static int HiddenShift(ScrollFrame frame, int top, int bottom, bool[]? panels, int expected, int guess)
        {
            int end = frame.H - bottom;
            if (expected > 0)
            {
                foreach (int dy in new[] { expected, expected - 1, expected + 1 })
                {
                    if (ScrollMatcher.RepeatsAt(frame, top, end, dy, panels)) return dy;
                }
                return 0;
            }
            int period = ScrollMatcher.Period(frame, top, end, panels);
            return period > 0 && period <= guess ? Math.Max(1, (int)Math.Round((double)guess / period)) * period : 0;
        }

        /// <summary>
        /// Grabs until two consecutive frames are identical (scroll animation and lazy images done), or until
        /// the only thing left changing is small (a blinking caret, a spinner). A page that did not react yet
        /// gets some more time.
        /// </summary>
        private static async Task<ScrollFrame> SettleAsync(IScrollSurface surface, ScrollFrame? before, int w, int h, int edge)
        {
            if (before != null) await surface.Wait(120);
            byte[] a = await GrabAsync(surface);
            int small = 0, idle = 0;
            for (int i = 0; i < 14; i++)
            {
                await surface.Wait(90);
                byte[] b = await GrabAsync(surface);
                int changed = ChangedRows(a, b, w, h);
                a = b;
                if (changed == 0)
                {
                    if (before == null || idle >= 4 || ChangedRows(before.Pixels, b, w, h) > 0) break;
                    idle++; // still exactly the old frame: the program may be busy
                    continue;
                }
                small = changed <= h / 5 ? small + 1 : 0;
                if (small >= 5) break;
            }
            return await Task.Run(() => new ScrollFrame(a, w, h, edge));
        }

        /// <summary>A single failed grab is not worth ending the capture for; when it keeps failing, the caller delivers what it has.</summary>
        private static async Task<byte[]> GrabAsync(IScrollSurface surface)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await Task.Run(surface.Grab);
                }
                catch (Exception ex) when (attempt < 4 && ex is not OperationCanceledException)
                {
                    await surface.Wait(250);
                }
            }
        }

        private static int ChangedRows(byte[] a, byte[] b, int w, int h)
        {
            if (a.AsSpan().SequenceEqual(b)) return 0;
            int stride = w * 4, changed = 0;
            for (int y = 0; y < h; y++)
            {
                if (!a.AsSpan(y * stride, stride).SequenceEqual(b.AsSpan(y * stride, stride))) changed++;
            }
            return changed;
        }

        /// <summary>The page built so far.</summary>
        private sealed class Stitcher
        {
            private readonly int _w, _h, _edge;
            private readonly List<byte[]> _rows = new List<byte[]>();
            private readonly List<(int Row, int Notches, int Dy)> _guesses = new List<(int, int, int)>();
            private readonly int[] _barVotes;
            private int _barSamples;
            private int _origin;      // page row at the top of the last frame
            private int _bottom;      // fixed rows at the bottom of the last frame, not on the page yet
            private byte[] _last = Array.Empty<byte>();
            private (int Rows, int Origin, int Bottom, int Guesses)? _mark;

            public Stitcher(int w, int h, int edge)
            {
                _w = w;
                _h = h;
                _edge = edge;
                _barVotes = new int[edge];
            }

            public int Height => _rows.Count;

            public void Start(ScrollFrame first)
            {
                _last = first.Pixels;
                Write(first, 0, _h);
            }

            public void Append(ScrollFrame prev, ScrollFrame next, ScrollMatch m, int notches)
            {
                int contentEnd = _h - m.Bottom;
                int seam = Seam(prev, next, m.Dy, m.Top, contentEnd);
                _origin += m.Dy;
                if (m.Kind == ScrollMatchKind.Moved) TakeLatePictures(prev, next, m.Dy, m.Top, Math.Min(seam, contentEnd - m.Dy));
                Write(next, seam, contentEnd);
                _bottom = m.Bottom;
                _last = next.Pixels;
                if (m.Kind == ScrollMatchKind.Guessed) _guesses.Add((_origin + seam, notches, m.Dy));
                if (m.Kind == ScrollMatchKind.Moved) VoteScrollbar(prev, next, m);
            }

            /// <summary>
            /// First row to take from the new frame. Anything in the overlap would do, as both frames show the same
            /// there; but the lowest rows of the old frame may lie under a floating button or a late picture, and the
            /// row under the mouse may be highlighted. So: a bit below the mouse, on a row that is equal in both.
            /// </summary>
            private int Seam(ScrollFrame prev, ScrollFrame next, int dy, int top, int contentEnd)
            {
                // The footer may have looked taller in the frame before: never leave a gap after what is on the page.
                int overlapEnd = Math.Min(contentEnd, _rows.Count - _origin) - dy;
                if (overlapEnd <= top) return Math.Max(0, overlapEnd);
                int pointer = (int)(_h * PointerRow);
                int wanted = pointer + 40;
                if (wanted > overlapEnd - 4) wanted = pointer + 8 < overlapEnd - 4 ? overlapEnd - 4 : (top + overlapEnd) / 2;
                wanted = Math.Clamp(wanted, top, overlapEnd - 1);
                for (int d = 0; d < overlapEnd - top; d++)
                {
                    foreach (int y in new[] { wanted + d, wanted - d })
                    {
                        if (y >= top && y < overlapEnd && prev.Rows[y + dy] == next.Rows[y]) return y;
                    }
                }
                return wanted; // e.g. beside a fixed panel no whole row is equal
            }

            /// <summary>
            /// Above the seam both frames should show the same. Where they do not, something finished loading
            /// meanwhile and the new frame is right. Not directly below the header, where the new frame may have
            /// something covering the page (a table heading that just stuck), nor the row the mouse highlights.
            /// </summary>
            private void TakeLatePictures(ScrollFrame prev, ScrollFrame next, int dy, int top, int end)
            {
                int pointer = (int)(_h * PointerRow);
                bool Same(int y) => prev.Rows[y + dy] == next.Rows[y];
                int y = top;
                while (y < end && !Same(y)) y++;
                while (y < end)
                {
                    while (y < end && Same(y)) y++;
                    int from = y;
                    while (y < end && !Same(y)) y++;
                    bool highlighted = from <= pointer && y > pointer && y - from <= 64;
                    if (!highlighted) CopyRows(next, from, y);
                }
            }

            private void CopyRows(ScrollFrame frame, int from, int to)
            {
                int stride = _w * 4;
                for (int y = from; y < to && _origin + y < _rows.Count; y++) _rows[_origin + y] = frame.Pixels.AsSpan(y * stride, stride).ToArray();
            }

            private void Write(ScrollFrame frame, int from, int to)
            {
                int stride = _w * 4;
                for (int y = from; y < to; y++)
                {
                    var row = new byte[stride];
                    Buffer.BlockCopy(frame.Pixels, y * stride, row, 0, stride);
                    if (_origin + y < _rows.Count) _rows[_origin + y] = row;
                    else _rows.Add(row);
                }
                // Below this there can only be rows of a fixed footer, which goes at the very end.
                if (_rows.Count > _origin + to) _rows.RemoveRange(_origin + to, _rows.Count - _origin - to);
            }

            /// <summary>Remembers this point: what follows looks blank and may turn out to be the end of the page.</summary>
            public void Mark() => _mark = (_rows.Count, _origin, _bottom, _guesses.Count);

            /// <summary>There was more after the blank stretch.</summary>
            public void Keep() => _mark = null;

            public void Rewind()
            {
                if (_mark is not { } m) return;
                _mark = null;
                if (_rows.Count > m.Rows) _rows.RemoveRange(m.Rows, _rows.Count - m.Rows);
                _origin = m.Origin;
                _bottom = m.Bottom;
                _guesses.RemoveRange(m.Guesses, _guesses.Count - m.Guesses);
            }

            /// <summary>Blank stretches crossed before the wheel distance was known get their real height.</summary>
            public void ResolveGuesses(double notch)
            {
                for (int i = _guesses.Count - 1; i >= 0; i--)
                {
                    var (at, notches, assumed) = _guesses[i];
                    int delta = (int)Math.Round(notch * notches) - assumed;
                    if (delta > 0)
                    {
                        // The rows above repeat themselves; continue them.
                        delta = Math.Min(delta, MaxHeight);
                        while (delta > 0)
                        {
                            int n = Math.Min(delta, Math.Min(at, assumed));
                            if (n <= 0) break;
                            _rows.InsertRange(at, _rows.GetRange(at - n, n));
                            _origin += n;
                            delta -= n;
                        }
                    }
                    else if (delta < 0)
                    {
                        int n = Math.Min(-delta, _rows.Count - at);
                        _rows.RemoveRange(at, n);
                        _origin -= n;
                    }
                }
                _guesses.Clear();
            }

            /// <summary>Counts, per right-edge column, whether it fails to match at the found shift.</summary>
            private void VoteScrollbar(ScrollFrame prev, ScrollFrame next, ScrollMatch m)
            {
                int stride = _w * 4, end = _h - m.Bottom;
                byte[] p = prev.Pixels, n = next.Pixels;
                _barSamples++;
                if (end - m.Top - m.Dy < 48)
                {
                    // Too little overlap to compare: recognise the bar by its looks, few plain parts that hardly moved.
                    for (int i = 0; i < _edge; i++)
                    {
                        int parts = 1, still = 0, x = (_w - 1 - i) * 4;
                        for (int y = 0; y < _h; y++)
                        {
                            int a = y * stride + x;
                            if (y > 0 && !n.AsSpan(a, 3).SequenceEqual(n.AsSpan(a - stride, 3))) parts++;
                            if (p.AsSpan(a, 3).SequenceEqual(n.AsSpan(a, 3))) still++;
                        }
                        if (parts is > 1 and <= 8 && still * 10 > _h * 6) _barVotes[i]++;
                    }
                    return;
                }
                // Only rows whose content matched: a highlighted or animated row differs everywhere, not just in the bar.
                int equal = 0;
                for (int k = m.Top; k + m.Dy < end; k++) if (prev.Rows[k + m.Dy] == next.Rows[k]) equal++;
                bool onlyEqual = equal * 3 > end - m.Top - m.Dy;
                for (int i = 0; i < _edge; i++)
                {
                    int x = _w - 1 - i;
                    int diff = 0, total = 0;
                    for (int k = m.Top; k + m.Dy < end; k++)
                    {
                        if (onlyEqual && prev.Rows[k + m.Dy] != next.Rows[k]) continue;
                        int a = (k + m.Dy) * stride + x * 4, b = k * stride + x * 4;
                        total++;
                        if (p[a] != n[b] || p[a + 1] != n[b + 1] || p[a + 2] != n[b + 2]) diff++;
                    }
                    if (diff >= 8 && diff * 50 > total) _barVotes[i]++; // > 2 % of the column moved differently
                }
            }

            /// <summary>
            /// The columns at the right edge that mismatched in most steps are the thumb. In most browsers it is
            /// thinner than the bar, with the same margin at both sides.
            /// </summary>
            private int ScrollbarWidth()
            {
                bool Moves(int i) => i < _edge && _barVotes[i] * 2 >= _barSamples;
                if (_barSamples == 0) return 0;
                int margin = 0;
                while (margin <= _edge / 4 && !Moves(margin)) margin++;
                int end = margin;
                while (Moves(end)) end++;
                if (end == margin || margin > 0 && end - margin < 4) return 0;
                return Math.Min(end + margin, _edge);
            }

            public Bitmap Finish(int maxHeight)
            {
                // Fixed footer goes once, at the very end.
                if (_bottom > 0)
                {
                    int stride0 = _w * 4;
                    for (int y = _h - _bottom; y < _h; y++) _rows.Add(_last.AsSpan(y * stride0, stride0).ToArray());
                }

                int outW = _w - ScrollbarWidth(), height = Math.Min(_rows.Count, maxHeight), stride = outW * 4;
                var pixels = new byte[stride * height];
                for (int y = 0; y < height; y++)
                {
                    Buffer.BlockCopy(_rows[y], 0, pixels, y * stride, stride);
                    _rows[y] = Array.Empty<byte>(); // a long page takes hundreds of MB: don't hold it twice
                }
                return ImageUtil.FromBgra(pixels, outW, height);
            }
        }

        /// <summary>Saves the last two frames that could not be matched, for diagnosis (replacing earlier ones).</summary>
        private static void SaveDebugFrames(ScrollFrame a, ScrollFrame b)
        {
            try
            {
                string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "ShotMark", "logs");
                System.IO.Directory.CreateDirectory(dir);
                foreach (var (frame, name) in new[] { (a, "anterior"), (b, "seguinte") })
                {
                    using var bmp = ImageUtil.FromBgra(frame.Pixels, frame.W, frame.H);
                    System.IO.File.WriteAllBytes(System.IO.Path.Combine(dir, $"rolagem-{name}.png"), ImageUtil.EncodePng(bmp));
                }
            }
            catch (Exception)
            {
                // diagnostics only
            }
        }
    }
}
