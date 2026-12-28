using System;
using System.Collections.Generic;

namespace ShotMark.Capture
{
    /// <summary>
    /// One settled frame of a scrolling capture, with a hash per cell (a row is cut into up to 64 pieces).
    /// The strip on the right edge, where the scrollbar lives, is left out of every comparison.
    /// </summary>
    internal sealed class ScrollFrame
    {
        public readonly byte[] Pixels;
        public readonly int W, H;
        /// <summary>Columns that take part in the comparisons.</summary>
        public readonly int Usable;
        public readonly int Bins;
        /// <summary>H * Bins hashes.</summary>
        public readonly ulong[] Cells;
        /// <summary>One hash per row, over all its cells.</summary>
        public readonly ulong[] Rows;
        private float[]? _profile;

        public ScrollFrame(byte[] pixels, int w, int h, int edge)
        {
            Pixels = pixels;
            W = w;
            H = h;
            Usable = Math.Max(1, w - edge);
            Bins = Math.Max(1, Math.Min(64, Usable / 12));
            Cells = new ulong[h * Bins];
            Rows = new ulong[h];
            var px = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(pixels);
            for (int y = 0; y < h; y++)
            {
                var row = px.Slice(y * w, w);
                ulong all = 14695981039346656037UL;
                for (int b = 0; b < Bins; b++)
                {
                    int x1 = BinStart(b + 1);
                    ulong hash = 14695981039346656037UL;
                    for (int x = BinStart(b); x < x1; x++) hash = (hash ^ (row[x] & 0xFFFFFF)) * 1099511628211UL;
                    hash ^= hash >> 29;
                    Cells[y * Bins + b] = hash;
                    all = (all ^ hash) * 0x9E3779B97F4A7C15UL;
                    all ^= all >> 32;
                }
                Rows[y] = all;
            }
        }

        public int BinStart(int b) => (int)((long)b * Usable / Bins);

        /// <summary>Mean brightness of each cell, for the comparison that tolerates small rendering differences.</summary>
        public float[] Profile
        {
            get
            {
                if (_profile != null) return _profile;
                var prof = new float[H * Bins];
                for (int y = 0; y < H; y++)
                {
                    int rowStart = y * W * 4;
                    for (int b = 0; b < Bins; b++)
                    {
                        int x0 = BinStart(b), x1 = BinStart(b + 1), sum = 0;
                        for (int i = rowStart + x0 * 4; i < rowStart + x1 * 4; i += 4) sum += Pixels[i] + 2 * Pixels[i + 1] + Pixels[i + 2];
                        prof[y * Bins + b] = sum / (4f * Math.Max(1, x1 - x0));
                    }
                }
                return _profile = prof;
            }
        }

        public bool SameContent(ScrollFrame other) => Rows.AsSpan().SequenceEqual(other.Rows);
    }

    internal enum ScrollMatchKind
    {
        /// <summary>No shift explains what is on the screen.</summary>
        None,
        /// <summary>The content did not move (something small may be animated).</summary>
        Still,
        /// <summary>Recognised by its content.</summary>
        Moved,
        /// <summary>The overlap is blank or repeats itself: only the usual wheel distance says how far it moved.</summary>
        Assumed,
        /// <summary>As above, but the wheel distance is not known yet either: a provisional value.</summary>
        Guessed,
    }

    internal readonly record struct ScrollMatch(ScrollMatchKind Kind, int Dy, int Top, int Bottom)
    {
        public bool Found => Kind is ScrollMatchKind.Moved or ScrollMatchKind.Assumed or ScrollMatchKind.Guessed;
    }

    /// <summary>
    /// Finds how many rows a page moved up between two frames.
    ///
    /// Regular content (tables, lists, code) looks alike when shifted by one row height, so a
    /// tolerant comparison is not enough: cells must be pixel-identical, and a cell weighs less the more
    /// often it repeats in its column. The one tolerant comparison left is a fallback for pages that are
    /// drawn again with tiny differences after scrolling (fractional display scaling).
    /// </summary>
    internal static class ScrollMatcher
    {
        private const int MinOverlap = 6;
        private const int MaxCandidates = 24;

        /// <param name="expected">The wheel distance measured in earlier steps (0 = not known yet).</param>
        /// <param name="trusted">More than one step agreed on <paramref name="expected"/>.</param>
        /// <param name="guess">What to assume when nothing tells the distance and it is not known yet.</param>
        /// <param name="bands">The smallest fixed bands seen in earlier steps.</param>
        public static ScrollMatch Find(ScrollFrame prev, ScrollFrame next, int expected, bool trusted, int guess, (int Top, int Bottom) bands)
        {
            int h = prev.H;
            FixedBands(prev, next, out int top, out int bottom);
            if (h - top - bottom < expected + MinOverlap * 2)
            {
                // In a low area every row counts: rows that are equal by chance must not hide the overlap.
                top = Math.Min(top, bands.Top);
                bottom = Math.Min(bottom, bands.Bottom);
            }
            int end = h - bottom, region = end - top;
            if (region < MinOverlap * 2) return new ScrollMatch(ScrollMatchKind.None, 0, top, bottom);

            var weights = new Weights(prev, next, top, end);
            int[] candidates = weights.Candidates(expected, MaxCandidates);

            // A wheel step never goes further than usual; a shorter one happens at the end of the page.
            bool Plausible(Score s, int dy) =>
                expected <= 0 || !trusted || dy <= expected + 3 || (s.Ratio >= 0.9 && s.Matched >= 60);

            int best = 0;
            Score bestScore = default;
            void Consider(int dy)
            {
                if (dy < 1 || dy > region - MinOverlap) return;
                var s = weights.ScoreAt(dy);
                if (Convincing(s) && Plausible(s, dy) && s.Rank > bestScore.Rank)
                {
                    best = dy;
                    bestScore = s;
                }
            }
            foreach (int dy in candidates) Consider(dy);

            if (best > 0)
            {
                // Plain areas nearly fit a few rows off as well; only the right place fits completely.
                int around = best;
                double needed = bestScore.Matched * 0.7;
                for (int dy = Math.Max(1, around - 12); dy <= Math.Min(region - MinOverlap, around + 12); dy++)
                {
                    var s = weights.ScoreAt(dy);
                    if (s.Ratio > bestScore.Ratio && s.Matched >= needed)
                    {
                        best = dy;
                        bestScore = s;
                    }
                }
                // Content that repeats itself fits several shifts equally well: the usual distance decides.
                int usual = 0;
                double usualRatio = bestScore.Ratio - (Math.Abs(best - expected) > 2 ? 0.01 : 1e-9);
                foreach (int dy in new[] { expected, expected - 1, expected + 1, expected - 2, expected + 2 })
                {
                    if (expected <= 0 || dy < 1 || dy > region - MinOverlap) continue;
                    var s = weights.ScoreAt(dy);
                    // With little overlap it may have nothing distinctive; but nothing against it beats a poor fit elsewhere.
                    bool free = trusted && dy == expected && s.Missed < 0.5 && bestScore.Ratio < 0.98;
                    if (free)
                    {
                        usual = dy;
                        break;
                    }
                    if (s.Matched < 3 || s.Ratio < usualRatio || (usual > 0 && s.Ratio <= usualRatio)) continue;
                    usual = dy;
                    usualRatio = s.Ratio;
                }
                if (usual > 0) best = usual;

                // Inside a plain area one row more or less fits just as well: that is no proof of the distance.
                double ratio = weights.ScoreAt(best).Ratio;
                if (weights.ScoreAt(best - 1).Ratio < ratio - 0.001 && weights.ScoreAt(best + 1).Ratio < ratio - 0.001)
                    return new ScrollMatch(ScrollMatchKind.Moved, best, top, bottom);
                if (usual > 0) return new ScrollMatch(ScrollMatchKind.Assumed, usual, top, bottom);
            }

            // Nothing distinctive in the overlap: accept the usual distance if nothing contradicts it.
            if (expected > 0)
            {
                foreach (int dy in new[] { expected, expected - 1, expected + 1 })
                {
                    if (dy >= 1 && dy < region && weights.ScoreAt(dy).Missed < 0.5)
                        return new ScrollMatch(ScrollMatchKind.Assumed, dy, top, bottom);
                }
            }
            else
            {
                int period = Period(prev, top, end, null);
                if (period > 0 && period <= guess)
                {
                    for (int dy = Math.Max(1, (int)Math.Round((double)guess / period)) * period; dy < region; dy += period)
                    {
                        if (weights.ScoreAt(dy).Missed < 0.5) return new ScrollMatch(ScrollMatchKind.Guessed, dy, top, bottom);
                    }
                }
            }

            int tolerant = FindTolerant(prev, next, top, end, expected, trusted);
            if (tolerant > 0) return new ScrollMatch(ScrollMatchKind.Moved, tolerant, top, bottom);

            return new ScrollMatch(weights.InPlace >= 0.5 ? ScrollMatchKind.Still : ScrollMatchKind.None, 0, top, bottom);
        }

        /// <summary>Little evidence must fit perfectly; with a lot of it, part of the page may be animated.</summary>
        private static bool Convincing(Score s) =>
            s.Matched >= 150 ? s.Ratio >= 0.45 :
            s.Matched >= 40 ? s.Ratio >= 0.65 :
            s.Matched >= 8 && s.Ratio >= 0.95;

        internal readonly struct Score
        {
            public readonly double Matched, Missed;
            public Score(double matched, double missed)
            {
                Matched = matched;
                Missed = missed;
            }
            public double Ratio => Matched + Missed > 0 ? Matched / (Matched + Missed) : 0;
            /// <summary>A large overlap counts, but much less than a good fit.</summary>
            public double Rank => Matched * Math.Pow(Ratio, 6);
        }

        /// <summary>How much each cell says about the position: 1 when it occurs once in its column, less when it repeats.</summary>
        private sealed class Weights
        {
            private readonly ScrollFrame _prev, _next;
            private readonly int _top, _end;
            private readonly float[] _wp, _wn;
            private readonly Dictionary<int, double> _votes = new Dictionary<int, double>();

            /// <summary>Share of the page (by weight) that is still where it was.</summary>
            public readonly double InPlace;

            public Weights(ScrollFrame prev, ScrollFrame next, int top, int end)
            {
                _prev = prev;
                _next = next;
                _top = top;
                _end = end;
                int bins = prev.Bins;
                _wp = new float[prev.Cells.Length];
                _wn = new float[prev.Cells.Length];

                var inPrev = new Dictionary<ulong, (int Count, int Last)>();
                var inNext = new Dictionary<ulong, (int Count, int Last)>();
                var chain = new int[prev.H]; // previous row of prev with the same hash, to vote for every pair
                double still = 0, total = 0;
                for (int b = 0; b < bins; b++)
                {
                    inPrev.Clear();
                    inNext.Clear();
                    for (int y = top; y < end; y++)
                    {
                        ulong p = prev.Cells[y * bins + b], n = next.Cells[y * bins + b];
                        bool known = inPrev.TryGetValue(p, out var c);
                        chain[y] = known ? c.Last : -1;
                        inPrev[p] = (c.Count + 1, y);
                        inNext.TryGetValue(n, out c);
                        inNext[n] = (c.Count + 1, y);
                    }
                    for (int y = top; y < end; y++)
                    {
                        ulong p = prev.Cells[y * bins + b], n = next.Cells[y * bins + b];
                        _wp[y * bins + b] = 1f / inPrev[p].Count;
                        int count = inNext[n].Count;
                        float w = 1f / count;
                        _wn[y * bins + b] = w;
                        total += w;
                        if (p == n) still += w;

                        if (p == n || !inPrev.TryGetValue(n, out var match) || (long)match.Count * count > 9) continue;
                        double vote = 1.0 / (match.Count * count);
                        for (int yp = match.Last; yp >= 0; yp = chain[yp])
                        {
                            if (yp <= y) continue;
                            _votes.TryGetValue(yp - y, out double v);
                            _votes[yp - y] = v + vote;
                        }
                    }
                }
                InPlace = total > 0 ? still / total : 1;

                // Whole rows can be unique where none of their pieces is (a counter with repeated digits).
                var rows = new Dictionary<ulong, int>();
                for (int y = top; y < end; y++) rows[prev.Rows[y]] = rows.ContainsKey(prev.Rows[y]) ? -1 : y;
                for (int y = top; y < end; y++)
                {
                    if (!rows.TryGetValue(next.Rows[y], out int yp) || yp <= y) continue;
                    _votes.TryGetValue(yp - y, out double v);
                    _votes[yp - y] = v + 4;
                }
            }

            /// <summary>The shifts most cells agree on, plus the usual one.</summary>
            public int[] Candidates(int expected, int max)
            {
                var list = new List<KeyValuePair<int, double>>(_votes);
                list.Sort((a, b) => b.Value.CompareTo(a.Value));
                var result = new List<int>();
                for (int i = 0; i < list.Count && i < max; i++) result.Add(list[i].Key);
                for (int dy = expected - 2; expected > 0 && dy <= expected + 2; dy++) if (!result.Contains(dy)) result.Add(dy);
                return result.ToArray();
            }

            public Score ScoreAt(int dy)
            {
                int bins = _prev.Bins;
                ulong[] p = _prev.Cells, n = _next.Cells;
                double matched = 0, missed = 0;
                int shift = dy * bins;
                for (int i = _top * bins; i < (_end - dy) * bins; i++)
                {
                    int j = i + shift;
                    // What stayed in place in both rows belongs to a fixed panel (or is blank): it says nothing.
                    if (p[i] == n[i] && p[j] == n[j]) continue;
                    float w = (_wp[j] + _wn[i]) * 0.5f;
                    if (p[j] == n[i]) matched += w; else missed += w;
                }
                return new Score(matched, missed);
            }
        }

        /// <summary>
        /// Rows at the top and bottom that stay in place (sticky header, footer, toolbars). Blank or
        /// repeating rows look the same after any scroll, so next to the page they do not count.
        /// </summary>
        private static void FixedBands(ScrollFrame prev, ScrollFrame next, out int top, out int bottom)
        {
            int h = prev.H;
            top = 0;
            while (top < h && prev.Rows[top] == next.Rows[top]) top++;
            bottom = 0;
            while (bottom < h - top && prev.Rows[h - 1 - bottom] == next.Rows[h - 1 - bottom]) bottom++;
            top -= RepeatingTail(prev.Rows, top - 1, -1, top);
            bottom -= RepeatingTail(prev.Rows, h - bottom, 1, bottom);
            if (top > h * 6 / 10) top = 0;
            if (bottom > h * 6 / 10) bottom = 0;
            if (h - top - bottom < h / 4)
            {
                if (top > bottom) top = 0; else bottom = 0;
            }
        }

        /// <summary>How many of the rows from <paramref name="start"/> outwards are blank or a small repeating pattern (0 when only a few).</summary>
        private static int RepeatingTail(ulong[] rows, int start, int step, int count)
        {
            int longest = 0;
            for (int p = 1; p <= Math.Min(60, count / 3); p++)
            {
                int n = 0;
                while (n + p < count && rows[start + n * step] == rows[start + (n + p) * step]) n++;
                if (n >= 2 * p && n + p >= Math.Min(count, 40) && n + p > longest) longest = n + p;
            }
            return longest;
        }

        /// <summary>
        /// Smallest distance at which these rows repeat themselves (1 = all rows are alike); 0 when they do not.
        /// Columns in <paramref name="ignore"/> (fixed side panels) are left out.
        /// </summary>
        public static int Period(ScrollFrame f, int from, int to, bool[]? ignore)
        {
            for (int p = 1; p <= (to - from) / 2; p++)
            {
                if (RepeatsAt(f, from, to, p, ignore)) return p;
            }
            return 0;
        }

        /// <summary>True when shifting these rows by <paramref name="dy"/> changes nothing.</summary>
        public static bool RepeatsAt(ScrollFrame f, int from, int to, int dy, bool[]? ignore)
        {
            if (dy < 1 || dy >= to - from) return false;
            for (int y = from; y + dy < to; y++)
            {
                if (f.Rows[y] == f.Rows[y + dy]) continue;
                if (ignore == null) return false;
                for (int b = 0; b < f.Bins; b++)
                {
                    if (!ignore[b] && f.Cells[y * f.Bins + b] != f.Cells[(y + dy) * f.Bins + b]) return false;
                }
            }
            return true;
        }

        /// <summary>Columns where nothing at all changed between two frames of a moving page.</summary>
        public static bool[] StillColumns(ScrollFrame prev, ScrollFrame next, int top, int bottom)
        {
            var still = new bool[prev.Bins];
            for (int b = 0; b < still.Length; b++)
            {
                still[b] = true;
                for (int y = top; y < prev.H - bottom && still[b]; y++) still[b] = prev.Cells[y * prev.Bins + b] == next.Cells[y * prev.Bins + b];
            }
            return still;
        }

        /// <summary>
        /// The shift with the smallest difference in brightness, if it stands out clearly from the others.
        /// Large differences are capped so an animated picture does not decide alone.
        /// </summary>
        private static int FindTolerant(ScrollFrame prev, ScrollFrame next, int top, int end, int expected, bool trusted)
        {
            const int MinRows = 24;
            const float Cap = 32f;
            int bins = prev.Bins, region = end - top;
            if (region < MinRows * 2) return -1;
            float[] pp = prev.Profile, pn = next.Profile;

            var use = new List<int>(bins);
            for (int b = 0; b < bins; b++)
            {
                for (int y = top; y < end; y++)
                {
                    if (Math.Abs(pp[y * bins + b] - pn[y * bins + b]) <= 1f) continue;
                    use.Add(b);
                    break;
                }
            }
            if (use.Count == 0) return -1;
            int[] cols = use.ToArray();

            var cost = new double[region - MinRows + 1];
            System.Threading.Tasks.Parallel.For(0, cost.Length, dy =>
            {
                double sum = 0;
                for (int k = top; k < end - dy; k++)
                {
                    int ia = (k + dy) * bins, ib = k * bins;
                    float row = 0;
                    for (int c = 0; c < cols.Length; c++)
                    {
                        float d = pp[ia + cols[c]] - pn[ib + cols[c]];
                        if (d < 0) d = -d;
                        row += d < Cap ? d : Cap;
                    }
                    sum += row;
                }
                cost[dy] = sum / ((double)(region - dy) * cols.Length);
            });

            int best = -1;
            for (int dy = 1; dy < cost.Length; dy++)
            {
                if (best < 0 || cost[dy] < cost[best]) best = dy;
            }
            if (best < 0) return -1;
            // Of nearly equal ones, the usual distance.
            if (expected > 0 && Math.Abs(best - expected) > 2)
            {
                int usual = -1;
                for (int dy = Math.Max(1, expected - 2); dy <= Math.Min(cost.Length - 1, expected + 2); dy++)
                {
                    if (cost[dy] <= cost[best] * 1.25 && (usual < 0 || cost[dy] < cost[usual])) usual = dy;
                }
                if (usual > 0) best = usual;
                else if (trusted && best > expected + 3) return -1;
            }

            double typical = Median(cost);
            if (typical < 0.3 || cost[best] > typical * 0.4 || cost[best] > cost[0] * 0.5) return -1;
            // A real match is a sharp valley; and with unknown distance no other valley may be as deep.
            foreach (int d in new[] { best - 4, best + 4 })
            {
                if (d >= 0 && d < cost.Length && cost[d] < cost[best] * 1.6) return -1;
            }
            if (expected <= 0)
            {
                for (int dy = 1; dy < cost.Length; dy++)
                {
                    if (Math.Abs(dy - best) > 3 && cost[dy] < cost[best] * 1.25) return -1;
                }
            }
            return best;
        }

        private static double Median(double[] values)
        {
            var copy = (double[])values.Clone();
            Array.Sort(copy);
            return copy[copy.Length / 2];
        }
    }
}
