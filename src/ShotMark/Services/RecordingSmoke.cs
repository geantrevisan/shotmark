using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using ShotMark.Capture;
using ShotMark.Platform;
using ShotMark.UI;
using SkiaSharp;

namespace ShotMark.Services
{
    /// <summary>Part of the self-test: GIF files, the recorder when the screen or the encoder fails, and where its windows go.</summary>
    internal static class RecordingSmoke
    {
        // ---- GIF --------------------------------------------------------------------------

        public static void Gif(string dir, Action<bool, string> expect)
        {
            const int W = 200, H = 120;
            var rnd = new Random(1);
            var colors = new uint[40];
            for (int i = 0; i < colors.Length; i++) colors[i] = 0xFF000000 | (uint)rnd.Next(0x1000000) & 0xF8F8F8;
            var screen = new byte[W * H * 4];
            void Rect(int x0, int y0, int w, int h, uint c)
            {
                for (int y = y0; y < Math.Min(H, y0 + h); y++)
                    for (int x = x0; x < Math.Min(W, x0 + w); x++) BitConverter.TryWriteBytes(screen.AsSpan((y * W + x) * 4), c);
            }
            Rect(0, 0, W, H, 0xFFF8F8F8);

            // 12 frames per second for 10 s: a small change in some frames, a big one now and then, none in most.
            var shown = new List<(byte[] Pixels, double From)>();
            string path = Path.Combine(dir, "gravacao.gif");
            using (var file = File.Create(path))
            {
                var gif = new GifWriter(file);
                for (int i = 0; i < 120; i++)
                {
                    bool changed = i == 0;
                    if (i % 20 == 7) { Rect(rnd.Next(W), rnd.Next(H), 1, 1, colors[rnd.Next(colors.Length)]); changed = true; }
                    if (i % 30 == 11) { for (int k = 0; k < 40; k++) Rect(rnd.Next(W), rnd.Next(H), 50, 9, colors[k]); changed = true; }
                    double t = i * 1000.0 / 12;
                    byte[] frame = (byte[])screen.Clone();
                    if (changed && (shown.Count == 0 || !shown[^1].Pixels.AsSpan().SequenceEqual(frame))) shown.Add((frame, t));
                    gif.AddFrame(frame, W, H, TimeSpan.FromMilliseconds(t));
                }
                gif.Finish(TimeSpan.FromSeconds(10));
                expect(gif.FrameCount == shown.Count, $"GIF: {gif.FrameCount} quadros em vez de {shown.Count}");
            }

            using (var codec = SKCodec.Create(path))
            {
                expect(codec != null && codec.FrameCount == shown.Count, "GIF: contagem de quadros no arquivo");
                if (codec == null || codec.FrameCount != shown.Count) return;
                int total = 0, wrong = 0;
                var info = new SKImageInfo(W, H, SKColorType.Bgra8888, SKAlphaType.Premul);
                for (int i = 0; i < shown.Count; i++)
                {
                    expect(Math.Abs(total - shown[i].From) <= 5, $"GIF: o quadro {i} aparece em {total} ms em vez de {shown[i].From:0} ms");
                    total += codec.FrameInfo[i].Duration;
                    using var bmp = new SKBitmap(info);
                    codec.GetPixels(info, bmp.GetPixels(), new SKCodecOptions(i));
                    if (!bmp.GetPixelSpan().SequenceEqual(shown[i].Pixels)) wrong++;
                }
                expect(wrong == 0, $"GIF: {wrong} quadros diferentes da tela");
                expect(total == 10000, $"GIF: dura {total} ms em vez de 10000");
            }

            // A still screen costs one frame, however long; 20 minutes do not fit in one delay field.
            using var ms = new MemoryStream();
            var still = new GifWriter(ms);
            for (int i = 0; i < 5; i++) still.AddFrame(screen, W, H, TimeSpan.FromSeconds(i));
            still.Finish(TimeSpan.FromMinutes(20));
            using (var codec = SKCodec.Create(new SKMemoryStream(ms.ToArray())))
            {
                long total = 0;
                for (int i = 0; codec != null && i < codec.FrameCount; i++) total += codec.FrameInfo[i].Duration;
                expect(total == 20 * 60 * 1000, $"GIF: tela parada dura {total} ms em vez de 20 min");
                expect(still.FrameCount == 1 && ms.Length < 20000, $"GIF: tela parada ocupa {ms.Length} bytes");
            }
        }

        // ---- where the windows go -----------------------------------------------------------

        public static void Placement(Action<bool, string> expect)
        {
            var one = new[] { new MonitorInfo(new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), 1, true) };
            var two = new[] { one[0], new MonitorInfo(new PixelRect(1920, 0, 1280, 1024), new PixelRect(1920, 0, 1280, 1024), 1, false) };
            var size = new PixelSize(400, 50);
            PixelPoint? Spot(PixelRect area, MonitorInfo[] monitors, bool any) => FloatingBar.FindSpot(area, size, monitors, any);

            expect(Spot(new PixelRect(500, 300, 600, 300), one, true) == new PixelPoint(600, 612), "Barra: abaixo da área");
            expect(Spot(new PixelRect(500, 500, 600, 540), one, true) == new PixelPoint(600, 438), "Barra: acima da área");
            expect(Spot(new PixelRect(0, 0, 960, 1080), one, true)?.X == 972, "Barra: ao lado da área");
            expect(Spot(new PixelRect(960, 0, 960, 1080), one, true)?.X == 548, "Barra: do outro lado da área");
            expect(Spot(one[0].Bounds, one, true) == null, "Barra: não cabe com a tela inteira");
            expect(Spot(one[0].Bounds, two, false) == null, "Barra: só no monitor da área");
            expect(Spot(one[0].Bounds, two, true) is PixelPoint p && p.X >= 1920, "Barra: no outro monitor");
            expect(Spot(new PixelRect(0, 0, 3200, 1080), two, true) == null, "Barra: não cabe com os dois monitores");

            expect(VideoSize.Fit(1920, 1080) == new PixelSize(1920, 1080), "Vídeo: Full HD não muda");
            expect(VideoSize.Fit(5120, 1440) == new PixelSize(4096, 1152), "Vídeo: ultrawide");
            expect(VideoSize.Fit(1440, 2560) == new PixelSize(1440, 2560), "Vídeo: monitor em pé não muda");
            expect(VideoSize.Fit(7680, 4320) == new PixelSize(4096, 2304), "Vídeo: 8K");
            var odd = VideoSize.Fit(4998, 1234);
            expect(odd.Width % 2 == 0 && odd.Height % 2 == 0 && odd.Width <= 4096 && Math.Abs(odd.Height - 1234 * 4096 / 4998) <= 1, $"Vídeo: lados pares ({odd})");
        }

        // ---- recorder -----------------------------------------------------------------------

        /// <summary>Stands in for the system; each recording is told apart by the X of its area.</summary>
        public class FakePlatform : DispatchProxy
        {
            internal Dictionary<int, Func<byte[]>> Screens { get; } = new Dictionary<int, Func<byte[]>>();
            internal Dictionary<string, FakeEncoder> Encoders { get; } = new Dictionary<string, FakeEncoder>();

            protected override object? Invoke(MethodInfo? method, object?[]? args)
            {
                switch (method!.Name)
                {
                    case nameof(IPlatform.CaptureScreen): return Screens[((PixelRect)args![0]!).X]();
                    case nameof(IPlatform.CreateVideoEncoder): return Encoders[Path.GetFileName((string)args![0]!)];
                    default: return method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
                }
            }
        }

        internal sealed class FakeEncoder : IVideoEncoder
        {
            public int Frames, FailAt = int.MaxValue;
            public bool Finished, Disposed;
            public TimeSpan Last;
            public Task Ready { get; init; } = Task.CompletedTask;

            public void AddFrame(byte[] bgra, TimeSpan timestamp)
            {
                if (++Frames >= FailAt) throw new InvalidOperationException("disco cheio (simulação)");
                Last = timestamp;
            }
            public void Finish() => Finished = true;
            public void Dispose() => Disposed = true;
        }

        public static async Task Recorder(string dir, Action<bool, string> expect)
        {
            const int W = 64, H = 48;
            var before = PlatformServices.Current;
            var proxy = DispatchProxy.Create<IPlatform, FakePlatform>();
            var fake = (FakePlatform)(object)proxy;
            PlatformServices.Current = proxy;
            try
            {
                // Checks may come from several threads at once.
                void Expect(bool ok, string what) { lock (fake) expect(ok, what); }
                byte[] Picture(int n)
                {
                    var b = new byte[W * H * 4];
                    b.AsSpan().Fill(255);
                    b[n * 4 % b.Length] = 0;
                    return b;
                }
                Task<ScreenRecorder> Prepare(int id, string file, Func<byte[]> screen, FakeEncoder? encoder = null)
                {
                    lock (fake)
                    {
                        fake.Screens[id] = screen;
                        if (encoder != null) fake.Encoders[file] = encoder;
                    }
                    return ScreenRecorder.PrepareAsync(new PixelRect(id, 0, W, H), 10, false, encoder == null, Path.Combine(dir, file));
                }

                async Task ScreenGoesAway()
                {
                    // Like the lock screen: no picture for a while, longer than the clock tolerates.
                    var watch = Stopwatch.StartNew();
                    int n = 0, after = 0;
                    var encoder = new FakeEncoder();
                    var rec = await Prepare(100, "bloqueio.mp4", () =>
                    {
                        double t = watch.Elapsed.TotalSeconds;
                        if (t is > 0.5 and < 3.5) throw new InvalidOperationException("acesso negado (simulação)");
                        if (t > 3.5) after++;
                        return Picture(n++);
                    }, encoder);
                    rec.Begin();
                    await Task.Delay(3000);
                    Expect(rec.IsInterrupted && !rec.EndedByItself, "Gravação: deveria estar esperando a tela voltar");
                    await Task.Delay(1700);
                    Expect(!rec.IsInterrupted && after > 3, "Gravação: deveria continuar quando a tela volta");
                    await rec.StopAsync();
                    double seconds = rec.Elapsed.TotalSeconds, real = watch.Elapsed.TotalSeconds;
                    Expect(seconds > 2 && seconds < real - 0.6 && encoder.Finished && encoder.Disposed, $"Gravação: {seconds:0.0} s de vídeo em {real:0.0} s");
                    Expect(encoder.Last.TotalSeconds > 2.4, "Gravação: faltam os quadros depois da falha");
                }

                async Task EncoderFails()
                {
                    int n = 0;
                    var rec = await Prepare(200, "falha.mp4", () => Picture(n++), new FakeEncoder { FailAt = 4 });
                    rec.Begin();
                    for (int i = 0; i < 40 && !rec.EndedByItself; i++) await Task.Delay(50);
                    var elapsed = rec.Elapsed;
                    Expect(rec.EndedByItself, "Gravação: a falha do codificador deveria aparecer na hora");
                    await Task.Delay(200);
                    Expect(rec.Elapsed == elapsed, "Gravação: o tempo deveria parar com a falha");
                    string? error = null;
                    try { await rec.StopAsync(); } catch (InvalidOperationException ex) { error = ex.Message; }
                    Expect(error != null && error.Contains("disco cheio"), "Gravação: parar deveria dizer por que falhou");
                }

                async Task ScreenIsGone()
                {
                    int n = 0;
                    var encoder = new FakeEncoder();
                    var rec = await Prepare(600, "perdida.mp4", () => n < 5 ? Picture(n++) : throw new InvalidOperationException("acesso negado (simulação)"), encoder);
                    rec.GiveUpAfter = TimeSpan.FromSeconds(1);
                    rec.Begin();
                    for (int i = 0; i < 60 && !rec.EndedByItself; i++) await Task.Delay(50);
                    Expect(rec.EndedByItself && rec.CaptureError != null, "Gravação: deveria desistir quando a tela não volta");
                    await rec.StopAsync();
                    Expect(encoder.Finished && encoder.Frames == 5, "Gravação: deveria guardar o que foi gravado antes de desistir");
                }

                async Task UserRefuses()
                {
                    int n = 0;
                    var rec = await Prepare(700, "recusada.mp4", () => { n++; throw new OperationCanceledException("recusada (simulação)"); }, new FakeEncoder());
                    rec.Begin();
                    for (int i = 0; i < 40 && !rec.EndedByItself; i++) await Task.Delay(50);
                    Expect(rec.EndedByItself && n == 1, $"Gravação: recusada pelo usuário e tentada {n} vezes");
                    try { await rec.StopAsync(); Expect(false, "Gravação: sem nenhuma imagem deveria dar erro"); } catch (InvalidOperationException) { }
                }

                async Task EncoderMissing()
                {
                    var broken = new FakeEncoder { Ready = Task.FromException(new InvalidOperationException("sem codec (simulação)")) };
                    string? error = null;
                    try { await Prepare(300, "semcodec.mp4", () => Picture(0), broken); } catch (VideoUnavailableException ex) { error = ex.Message; }
                    Expect(error != null && error.Contains("sem codec"), "Gravação: um codificador que não inicia deveria ser avisado antes de gravar");
                    var unused = new FakeEncoder();
                    var rec = await Prepare(301, "desistiu.mp4", () => Picture(0), unused);
                    await rec.CancelAsync();
                    Expect(unused.Disposed && !unused.Finished, "Gravação: desistir antes de começar deveria soltar o codificador");
                }

                async Task WrongSize()
                {
                    int n = 0;
                    var rec = await Prepare(400, "tamanho.gif", () => n++ < 5 ? Picture(n) : new byte[8]);
                    rec.Begin();
                    for (int i = 0; i < 40 && !rec.EndedByItself; i++) await Task.Delay(50);
                    Expect(rec.EndedByItself && rec.CaptureError != null, "Gravação: um quadro de outro tamanho deveria encerrar");
                    await rec.StopAsync();
                    using var codec = SKCodec.Create(rec.OutputPath);
                    Expect(codec != null && codec.FrameCount == 5, "Gravação: o GIF deveria ter o que foi gravado até a falha");
                }

                async Task StillGif()
                {
                    var picture = Picture(0);
                    var rec = await Prepare(500, "parado.gif", () => (byte[])picture.Clone());
                    rec.Begin();
                    await Task.Delay(700);
                    rec.TogglePause();
                    await Task.Delay(500);
                    rec.TogglePause();
                    await Task.Delay(500);
                    // Leaving the app may wait for a file that is already being finished.
                    await Task.WhenAll(rec.StopAsync(), rec.StopAsync());
                    using var codec = SKCodec.Create(rec.OutputPath);
                    int ms = codec != null && codec.FrameCount == 1 ? codec.FrameInfo[0].Duration : -1;
                    Expect(Math.Abs(ms - rec.Elapsed.TotalMilliseconds) <= 20 && ms < 1600, $"Gravação: GIF parado de {rec.Elapsed.TotalMilliseconds:0} ms dura {ms} ms");
                }

                await Task.WhenAll(ScreenGoesAway(), EncoderFails(), EncoderMissing(), WrongSize(), StillGif(), ScreenIsGone(), UserRefuses());
            }
            finally
            {
                PlatformServices.Current = before;
            }
        }
    }
}
