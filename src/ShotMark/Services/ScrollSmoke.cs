using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ShotMark.Capture;
using ShotMark.Core;

namespace ShotMark.Services
{
    /// <summary>
    /// Part of the self-test: scrolls simulated pages of the kinds that are hard to stitch and compares the
    /// result with the page, pixel by pixel. Time is simulated too, so it takes a moment and not minutes.
    /// </summary>
    internal static class ScrollSmoke
    {
        private const int W = 640;
        private const uint White = 0xFFFFFFFF, Ink = 0xFF212529;

        public static async Task RunAsync(Action<string> report)
        {
            void Fail(string what) { lock (Words) report(what); }
            var checks = new List<Func<Task>>();

            // Whole pages, different wheel distances.
            foreach (int notch in new[] { 53, 100, 112, 150, 250 })
            {
                checks.Add(() => Check(Fail, $"tabela zebrada, roda {notch}", new Page(Table(3000, 28, zebra: true)) { View = 800, Notch = notch }));
                checks.Add(() => Check(Fail, $"tabela simples, roda {notch}", new Page(Table(2500, 20, zebra: false)) { View = 700, Notch = notch }));
                checks.Add(() => Check(Fail, $"lista quase igual, roda {notch}", new Page(Counter(2500, 24)) { View = 600, Notch = notch }));
                checks.Add(() => Check(Fail, $"artigo, roda {notch}", new Page(Article(2500, 3)) { View = 640, Notch = notch }));
            }
            checks.Add(() => Check(Fail, "roda fracionada", new Page(Table(5000, 28, zebra: true)) { View = 800, Notch = 53.3333 }));
            checks.Add(() => Check(Fail, "página curta", new Page(Article(900, 4)) { View = 800, Notch = 100 }));

            // Blank and plain stretches, taller and shorter than the area.
            foreach (int notch in new[] { 53, 100, 150 })
            {
                checks.Add(() => Check(Fail, $"vão branco, roda {notch}", new Page(With(Article(4500, 5), 1500, 2900, White)) { View = 800, Notch = notch }));
                checks.Add(() => Check(Fail, $"faixa colorida, roda {notch}", new Page(With(Article(4500, 6), 1500, 2700, 0xFF1E3C8C, "Nosso produto", 2050)) { View = 800, Notch = notch }));
                checks.Add(() => Check(Fail, $"planilha esparsa, roda {notch}", new Page(Sheet(4000, 200)) { View = 800, Notch = notch }));
                checks.Add(() => Check(Fail, $"planilha com trecho vazio, roda {notch}", new Page(Sheet(5000, 250, 1500, 3000)) { View = 800, Notch = notch }));
                checks.Add(() => Check(Fail, $"começo em branco, roda {notch}", new Page(With(Article(4000, 7), 0, 1700, 0xFFF8F9FA)) { View = 800, Notch = notch }));
            }

            // The page ends in a blank stretch: the image may leave out part of it, nothing else.
            var blankEnd = new Page(With(Article(5000, 8), 3000, 5000, White)) { View = 800, Notch = 100 };
            var (res, wrong) = await Run(blankEnd);
            if (res.End != ScrollEnd.Complete || wrong != 0 || res.Image.PixelSize.Height < 3000)
                Fail($"Rolagem: fim em branco: {res.End}, {res.Image.PixelSize.Height} px, {wrong} linhas erradas");

            // Little overlap between steps.
            checks.Add(() => Check(Fail, "área de 120 px", new Page(Article(2500, 9)) { View = 120, Notch = 100 }));
            checks.Add(() => Check(Fail, "tabela em área de 130 px", new Page(Table(2500, 28, zebra: true)) { View = 130, Notch = 100 }));
            checks.Add(() => Check(Fail, "roda de 250 em 300 px", new Page(Article(4000, 10)) { View = 300, Notch = 250 }));

            // Things that stay in place, move by themselves or arrive late.
            checks.Add(() => Check(Fail, "cabeçalho e rodapé fixos", new Page(Table(5000, 28, zebra: true)) { View = 800, Notch = 100, Header = 64, Footer = 48 }));
            checks.Add(() => Check(Fail, "cabeçalho fixo grande", new Page(Article(5000, 11)) { View = 700, Notch = 100, Header = 300 }));
            checks.Add(() => Check(Fail, "cabeçalho fixo e vão branco", new Page(With(Article(6000, 12), 1500, 2900, White)) { View = 800, Notch = 100, Header = 64, Footer = 40 }));
            checks.Add(() => Check(Fail, "barra de rolagem", new Page(Article(6000, 13)) { View = 800, Notch = 100, Scrollbar = 15 }, crop: 15));
            checks.Add(() => Check(Fail, "barra de rolagem fina", new Page(Article(6000, 13)) { View = 800, Notch = 100, Scrollbar = 15, ThumbMargin = 3 }, crop: 15));
            checks.Add(() => Check(Fail, "rolagem suave", new Page(Table(4000, 28, zebra: true)) { View = 800, Notch = 100, SmoothMs = 350 }));
            checks.Add(() => Check(Fail, "programa lento", new Page(Article(4000, 14)) { View = 800, Notch = 100, LagMs = 420 }));
            checks.Add(() => Check(Fail, "linha destacada sob o mouse", new Page(Table(4000, 28, zebra: true)) { View = 800, Notch = 100, Hover = 28 }, fromRow: 800));
            checks.Add(() => Check(Fail, "imagens que carregam tarde", new Page(Article(5000, 15)) { View = 800, Notch = 100, LazyMs = 300 }));
            checks.Add(() => Check(Fail, "botão flutuante", new Page(Article(5000, 16)) { View = 800, Notch = 100, Floating = 70 }, toRow: 5000 - 100));
            checks.Add(() => Check(Fail, "animação na página", new Page(Article(4000, 17)) { View = 800, Notch = 100, Animated = 200 }, onlyLeftOf: W / 2));
            // A side menu repeats down the image, but must not disturb the content beside it.
            checks.Add(() => Check(Fail, "menu lateral fixo", new Page(Article(5000, 18)) { View = 800, Notch = 100, Panel = 180 }, onlyRightOf: 180));
            checks.Add(() => Check(Fail, "tabela com menu lateral fixo", new Page(Table(5000, 28, zebra: true)) { View = 800, Notch = 100, Panel = 200 }, onlyRightOf: 200));

            // Redrawn with small differences after each step (fractional scaling): only the height can be exact.
            var soft = new Page(Article(4000, 19)) { View = 800, Notch = 100, Noise = 6 };
            (res, _) = await Run(soft);
            if (res.End != ScrollEnd.Complete || res.Image.PixelSize.Height != 4000)
                Fail($"Rolagem: desenho impreciso: {res.End}, {res.Image.PixelSize.Height} px");

            // When it cannot work it must say so and deliver only what is right.
            checks.Add(() => CheckPartial(Fail, "roda maior que a área", new Page(Article(5000, 20)) { View = 300, Notch = 420 }, ScrollEnd.LostTrack, 300));
            checks.Add(() => CheckPartial(Fail, "tabela, roda maior que a área", new Page(Table(5000, 28, zebra: true)) { View = 300, Notch = 336 }, ScrollEnd.LostTrack, 300));
            checks.Add(() => CheckPartial(Fail, "área que não rola", new Page(Article(500, 21)) { View = 500, Notch = 100 }, ScrollEnd.NotScrolled, 500));
            checks.Add(() => CheckPartial(Fail, "tela bloqueada no meio", new Page(Article(5000, 22)) { View = 800, Notch = 100, FailAfter = 14 }, ScrollEnd.ScreenLost, 801));
            checks.Add(() => Check(Fail, "uma falha passageira", new Page(Article(4000, 25)) { View = 800, Notch = 100, FailOnceAt = 9 }));
            checks.Add(() => CheckPartial(Fail, "página sem fim", new Page(Article(40000, 23)) { View = 1000, Notch = 100 }, ScrollEnd.TooLong, 32000));

            await Parallel.ForEachAsync(checks, async (check, _) => await check());

            using var stopped = new CancellationTokenSource();
            var endless = new Page(Article(6000, 24)) { View = 800, Notch = 100, OnGrab = n => { if (n == 12) stopped.Cancel(); } };
            (res, wrong) = await Run(endless, stopped.Token);
            if (res.End != ScrollEnd.Stopped || res.Warning != null || wrong != 0 || res.Image.PixelSize.Height <= 800)
                Fail($"Rolagem: parar no meio: {res.End}, {res.Image.PixelSize.Height} px, {wrong} linhas erradas");
        }

        // ---- checks ---------------------------------------------------------------------

        private static async Task Check(Action<string> fail, string name, Page page, int crop = 0, int fromRow = 0, int toRow = int.MaxValue,
            int onlyLeftOf = W, int onlyRightOf = 0)
        {
            var (res, wrong) = await Run(page, default, fromRow, toRow, onlyLeftOf, onlyRightOf);
            var size = res.Image.PixelSize;
            if (res.End != ScrollEnd.Complete || size.Height != page.Height || size.Width != W - crop || wrong != 0)
                fail($"Rolagem: {name}: {res.End}, {size.Width}×{size.Height} px em vez de {W - crop}×{page.Height}, {wrong} linhas erradas");
        }

        private static async Task CheckPartial(Action<string> fail, string name, Page page, ScrollEnd end, int minHeight)
        {
            var (res, wrong) = await Run(page);
            if (res.End != end || res.Warning == null || res.Image.PixelSize.Height < minHeight || wrong != 0)
                fail($"Rolagem: {name}: {res.End}, {res.Image.PixelSize.Height} px, {wrong} linhas erradas");
        }

        /// <summary>Scrolls the page and counts the rows that differ from it.</summary>
        private static async Task<(ScrollResult Result, int Wrong)> Run(Page page, CancellationToken token = default,
            int fromRow = 0, int toRow = int.MaxValue, int left = W, int right = 0)
        {
            var result = await ScrollCapture.RunAsync(page, W, page.View, 28, token);
            int w = result.Image.PixelSize.Width, h = result.Image.PixelSize.Height;
            var px = ImageUtil.ToBgra(result.Image);
            int x0 = right, x1 = Math.Min(w, left), wrong = 0;
            for (int y = fromRow; y < Math.Min(h, toRow); y++)
            {
                bool same = y < page.Height;
                for (int x = x0; x < x1 && same; x++) same = BitConverter.ToUInt32(px, (y * w + x) * 4) == page.Expected(x, y);
                if (!same) wrong++;
            }
            return (result, wrong);
        }

        // ---- simulated window -------------------------------------------------------------

        private sealed class Page : IScrollSurface
        {
            private readonly uint[] _px;
            public readonly int Height;
            public int View, Header, Footer, SmoothMs, LagMs, Hover, LazyMs, Floating, Animated, Panel, Scrollbar, ThumbMargin, Noise, FailAfter, FailOnceAt;
            public double Notch;
            public Action<int>? OnGrab;
            private double _now, _from, _target, _startedAt = -1e9;
            private int _grabs;
            private readonly Dictionary<int, double> _seen = new Dictionary<int, double>();

            public Page(uint[] px)
            {
                _px = px;
                Height = px.Length / W;
            }

            public bool PointerInside => true;

            public Task Wait(int milliseconds)
            {
                _now += milliseconds;
                return Task.CompletedTask;
            }

            private double Offset()
            {
                double t = _now - _startedAt - LagMs;
                if (t < 0) return _from;
                if (SmoothMs <= 0 || t >= SmoothMs) return _target;
                double p = 1 - Math.Pow(1 - t / SmoothMs, 3);
                return _from + (_target - _from) * p;
            }

            public void Scroll(int notches)
            {
                _from = Offset();
                _target = Math.Clamp(_target + notches * Notch, 0, Math.Max(0, Height - View));
                if (_now - _startedAt >= LagMs) _startedAt = _now;
            }

            public uint Expected(int x, int y)
            {
                if (y < Header) return HeaderPixel(x, y);
                if (y >= Height - Footer) return FooterPixel(x, y - (Height - Footer));
                return _px[y * W + x];
            }

            private static uint HeaderPixel(int x, int y) => (x / 40 + y / 9) % 5 == 0 ? 0xFFFFFFFF : 0xFF0D6EFD + (uint)(y % 7) * 256;
            private static uint FooterPixel(int x, int y) => (x / 25 + y / 6) % 4 == 0 ? 0xFF343A40 : 0xFFDEE2E6 - (uint)(y % 5);

            public byte[] Grab()
            {
                _grabs++;
                OnGrab?.Invoke(_grabs);
                if (FailAfter > 0 && _grabs > FailAfter) throw new InvalidOperationException("tela bloqueada (simulação)");
                if (_grabs == FailOnceAt) throw new InvalidOperationException("falha passageira (simulação)");
                int off = (int)Math.Round(Offset());
                var bytes = new byte[W * 4 * View];
                var px = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes.AsSpan());
                _px.AsSpan(off * W, W * View).CopyTo(px);

                if (LazyMs > 0)
                {
                    // Blocks of 160 rows show a grey box until some time after they first come into view.
                    for (int block = off / 160; block * 160 < off + View; block++)
                    {
                        if (!_seen.TryGetValue(block, out double at)) _seen[block] = at = _now;
                        if (block % 3 != 2 || _now - at >= LazyMs) continue;
                        Fill(px, 40, block * 160 - off + 10, 300, 130, 0xFFE9ECEF);
                    }
                }
                if (Noise > 0)
                {
                    // Small differences that depend on the scroll position.
                    var rnd = new Random(off);
                    for (int i = 0; i < px.Length; i++)
                    {
                        if ((px[i] & 0xFF) > 0xF0) continue;
                        uint d = (uint)rnd.Next(Noise + 1);
                        px[i] += d | d << 8 | d << 16;
                    }
                }
                if (Animated > 0)
                {
                    int y0 = 1500 - off;
                    for (int y = Math.Max(0, y0); y < Math.Min(View, y0 + Animated); y++)
                        for (int x = W / 2; x < W - 60; x++) px[y * W + x] = 0xFF000000 | Hash((uint)(x / 8 * 7919 + (y - y0) / 8 + (int)_now * 31)) >> 8;
                }
                if (Hover > 0)
                {
                    // The table row under the mouse changes colour.
                    int row = (off + (int)(View * 0.4)) / Hover;
                    for (int y = Math.Max(0, row * Hover - off); y < Math.Min(View, (row + 1) * Hover - off); y++)
                        for (int x = 0; x < W; x++) if ((px[y * W + x] & 0xFF) > 0xE0) px[y * W + x] = 0xFFCFE2FF;
                }
                for (int y = 0; y < View; y++)
                {
                    for (int x = 0; x < Panel; x++) px[y * W + x] = (y / 11 + x / 16 * (y / 22)) % 3 == 0 ? 0xFF495057 : 0xFFF1F3F5;
                }
                if (Floating > 0) Fill(px, W - 60 - Floating, View - 24 - Floating, Floating, Floating, 0xFF198754);
                for (int y = 0; y < Header; y++) for (int x = 0; x < W; x++) px[y * W + x] = HeaderPixel(x, y);
                for (int y = 0; y < Footer; y++) for (int x = 0; x < W; x++) px[(View - Footer + y) * W + x] = FooterPixel(x, y);
                if (Scrollbar > 0)
                {
                    int size = Math.Max(24, View * View / Height), at = (int)((long)off * (View - size) / Math.Max(1, Height - View));
                    Fill(px, W - Scrollbar, 0, Scrollbar, View, 0xFFF1F1F1);
                    Fill(px, W - Scrollbar + ThumbMargin, at, Scrollbar - 2 * ThumbMargin, size, 0xFFA8A8A8);
                }
                return bytes;
            }

            private void Fill(Span<uint> px, int x0, int y0, int w, int h, uint color)
            {
                for (int y = Math.Max(0, y0); y < Math.Min(View, y0 + h); y++) px.Slice(y * W + x0, w).Fill(color);
            }
        }

        // ---- page contents ---------------------------------------------------------------

        private static readonly string[] Words = ("pedido cliente entrega valor nota fiscal produto estoque data pago pendente envio " +
                                                  "Maria Silva João Costa Lima total desconto frete cadastro relatório").Split(' ');

        private static uint[] New(int height, uint color)
        {
            var px = new uint[W * height];
            Array.Fill(px, color);
            return px;
        }

        private static uint Hash(uint v)
        {
            v = (v ^ (v >> 15)) * 2246822519u;
            v = (v ^ (v >> 13)) * 3266489917u;
            return v ^ (v >> 16);
        }

        /// <summary>Letters are fixed 6 × 9 patterns with some grey, which is all the stitching sees of a font.</summary>
        private static void Text(uint[] px, int x, int y, string text, uint ink = Ink)
        {
            int height = px.Length / W;
            foreach (char c in text)
            {
                if (c != ' ')
                {
                    for (int gy = 0; gy < 9; gy++)
                    {
                        for (int gx = 0; gx < 6; gx++)
                        {
                            uint h = Hash((uint)(c * 64 + gy * 8 + gx));
                            if (h % 3 == 0 || y + gy >= height || x + gx >= W - 40) continue;
                            px[(y + gy) * W + x + gx] = h % 5 == 0 ? 0xFF9A9DA0 : ink;
                        }
                    }
                }
                x += 7;
            }
        }

        private static uint[] Table(int height, int rowHeight, bool zebra)
        {
            var px = New(height, White);
            var rnd = new Random(3);
            for (int i = 0; i * rowHeight < height; i++)
            {
                int y = i * rowHeight;
                for (int r = y; r < Math.Min(height, y + rowHeight); r++)
                    px.AsSpan(r * W, W).Fill(r == y ? 0xFFDEE2E6 : zebra && i % 2 == 1 ? 0xFFF5F7FA : White);
                int t = y + (rowHeight - 9) / 2;
                Text(px, 10, t, (1000 + i).ToString());
                Text(px, 60, t, Words[rnd.Next(Words.Length)] + " " + Words[rnd.Next(Words.Length)]);
                Text(px, 230, t, $"{rnd.Next(1, 29):00}/{rnd.Next(1, 13):00}/2026");
                Text(px, 340, t, rnd.Next(3) switch { 0 => "Pago", 1 => "Pendente", _ => "Enviado" });
                Text(px, 440, t, $"R$ {rnd.Next(10, 9999)},{rnd.Next(100):00}");
            }
            return px;
        }

        /// <summary>The hardest list: long equal rows that differ only in a counter.</summary>
        private static uint[] Counter(int height, int rowHeight)
        {
            var px = New(height, White);
            for (int i = 0; i * rowHeight < height; i++)
            {
                Text(px, 20, i * rowHeight + 7, "relatório mensal de entregas do estoque");
                Text(px, 420, i * rowHeight + 7, i.ToString("000"));
            }
            return px;
        }

        private static uint[] Article(int height, int seed)
        {
            var px = New(height, White);
            var rnd = new Random(seed);
            for (int y = 20; y < height - 10; y += 18)
            {
                for (int lines = rnd.Next(2, 8); lines > 0 && y < height - 10; lines--, y += 20)
                {
                    string line = "";
                    for (int n = rnd.Next(6, 12); n > 0; n--) line += Words[rnd.Next(Words.Length)] + " ";
                    Text(px, 40, y, line);
                }
            }
            return px;
        }

        /// <summary>A grid with a value here and there, and optionally none at all between two rows.</summary>
        private static uint[] Sheet(int height, int cells, int emptyFrom = 0, int emptyTo = 0)
        {
            var px = New(height, White);
            for (int y = 0; y < height; y++)
                for (int x = 0; x < W; x++) if (y % 20 == 0 || x % 80 == 0) px[y * W + x] = 0xFFE1E1E1;
            var rnd = new Random(5);
            for (int i = 0; i < cells; i++)
            {
                if (rnd.NextDouble() > 0.15) continue;
                int y = i * 20;
                if (y >= emptyFrom && y < emptyTo) continue;
                Text(px, rnd.Next(7) * 80 + 4, y + 6, rnd.Next(1, 9999).ToString());
            }
            return px;
        }

        private static uint[] With(uint[] px, int from, int to, uint color, string? text = null, int textRow = 0)
        {
            px.AsSpan(from * W, (to - from) * W).Fill(color);
            if (text != null) Text(px, 200, textRow, text, White);
            return px;
        }
    }
}
