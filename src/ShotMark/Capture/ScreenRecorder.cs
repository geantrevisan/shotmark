using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using ShotMark.Platform;
using ShotMark.Services;

namespace ShotMark.Capture
{
    /// <summary>
    /// Records a screen area to MP4 (H.264 through the platform's encoder) or to an animated GIF.
    /// Frames are grabbed on a background thread.
    /// </summary>
    public sealed class ScreenRecorder
    {
        private const long MaxQueueBytes = 384L * 1024 * 1024;

        private readonly PixelRect _area;
        private readonly int _fps;
        private readonly bool _cursor;
        private readonly bool _gif;
        private readonly string _path;
        private readonly BlockingCollection<(byte[] Data, TimeSpan Time)> _queue;
        private readonly Stopwatch _clock = new Stopwatch();
        private Thread? _captureThread;
        private IVideoEncoder? _encoder;
        private volatile bool _stop;
        private volatile bool _cancelled;
        private Task _encodeTask = Task.CompletedTask;

        private ScreenRecorder(PixelRect area, int fps, bool cursor, bool gif, string path)
        {
            _area = area;
            _fps = Math.Max(1, Math.Min(60, fps));
            _cursor = cursor;
            _gif = gif;
            _path = path;
            // Up to 3 s of frames may wait for the encoder, within a memory limit: at 4K a frame takes 33 MB.
            long frameBytes = Math.Max(1L, (long)area.Width * area.Height * 4);
            int capacity = (int)Math.Max(4, Math.Min(_fps * 3, MaxQueueBytes / frameBytes));
            _queue = new BlockingCollection<(byte[], TimeSpan)>(capacity);
        }

        public string OutputPath => _path;
        public bool IsGif => _gif;
        public bool IsPaused { get; private set; }
        public TimeSpan Elapsed => _clock.Elapsed;
        public int DroppedFrames { get; private set; }

        /// <summary>Starts recording. MP4 areas are rounded down to even sizes (an H.264 requirement).</summary>
        public static ScreenRecorder Start(PixelRect area, int fps, bool cursor, bool gif, string path)
        {
            if (!gif)
            {
                area = new PixelRect(area.X, area.Y, area.Width & ~1, area.Height & ~1);
            }
            if (area.Width < 16 || area.Height < 16) throw new ArgumentException("A área de gravação é pequena demais.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            var rec = new ScreenRecorder(area, gif ? Math.Min(fps, 12) : fps, cursor, gif, path);
            // A missing encoder is reported here, before anything is recorded.
            if (!gif) rec._encoder = PlatformServices.Current.CreateVideoEncoder(path, area.Width, area.Height, rec._fps);
            rec._encodeTask = gif ? rec.RunGifEncoderAsync() : rec.RunMp4EncoderAsync();
            rec._clock.Start();
            rec._captureThread = new Thread(rec.CaptureLoop) { IsBackground = true, Name = "ShotMark capture", Priority = ThreadPriority.AboveNormal };
            rec._captureThread.Start();
            return rec;
        }

        public void TogglePause()
        {
            IsPaused = !IsPaused;
            if (IsPaused) _clock.Stop(); else _clock.Start();
        }

        /// <summary>Stops and finishes the file.</summary>
        public async Task StopAsync()
        {
            _stop = true;
            if (IsPaused) TogglePause();
            await Task.Run(() => _captureThread?.Join());
            await _encodeTask;
        }

        /// <summary>Stops and deletes the partial file.</summary>
        public async Task CancelAsync()
        {
            _cancelled = true;
            try { await StopAsync(); } catch (Exception) { }
            try { if (File.Exists(_path)) File.Delete(_path); } catch (Exception) { }
        }

        // ---- capture --------------------------------------------------------------------

        private void CaptureLoop()
        {
            try
            {
                var platform = PlatformServices.Current;
                var interval = TimeSpan.FromSeconds(1.0 / _fps);
                var next = TimeSpan.Zero;
                int size = _area.Width * 4 * _area.Height;

                while (!_stop)
                {
                    if (IsPaused)
                    {
                        Thread.Sleep(25);
                        continue;
                    }

                    var t = _clock.Elapsed;
                    byte[] bytes = platform.CaptureScreen(_area, _cursor);
                    if (bytes.Length != size) throw new InvalidOperationException("A captura de tela devolveu um quadro de tamanho inesperado.");

                    if (!_queue.TryAdd((bytes, t))) DroppedFrames++;

                    next += interval;
                    var wait = next - _clock.Elapsed;
                    if (wait > TimeSpan.Zero) Thread.Sleep(wait);
                    else next = _clock.Elapsed; // running late: don't try to catch up
                }
            }
            catch (Exception ex)
            {
                Log.Error("Gravação: captura de quadros", ex);
            }
            finally
            {
                _queue.CompleteAdding();
            }
        }

        // ---- MP4 ----------------------------------------------------------------------

        private Task RunMp4EncoderAsync()
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var encoder = _encoder!;
            var thread = new Thread(() =>
            {
                try
                {
                    try
                    {
                        foreach (var frame in _queue.GetConsumingEnumerable())
                        {
                            if (_cancelled) break;
                            encoder.AddFrame(frame.Data, frame.Time);
                        }
                        if (!_cancelled) encoder.Finish();
                    }
                    finally
                    {
                        encoder.Dispose();
                    }
                    done.SetResult(true);
                }
                catch (Exception ex)
                {
                    Log.Error("Gravação: MP4", ex);
                    done.SetException(ex);
                }
            })
            { IsBackground = true, Name = "ShotMark MP4" };
            thread.Start();
            return done.Task;
        }

        // ---- GIF ----------------------------------------------------------------------

        private Task RunGifEncoderAsync()
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    var gif = new GifWriter();
                    double scale = Math.Min(1.0, 960.0 / _area.Width);
                    int w = _area.Width, h = _area.Height;
                    if (scale < 0.999)
                    {
                        w = Math.Max(1, (int)Math.Round(_area.Width * scale));
                        h = Math.Max(1, (int)Math.Round(_area.Height * scale));
                    }
                    TimeSpan? last = null;
                    foreach (var frame in _queue.GetConsumingEnumerable())
                    {
                        if (_cancelled) break;
                        byte[] img = frame.Data;
                        if (scale < 0.999) img = ScaleDown(img, _area.Width, _area.Height, w, h);
                        if (last.HasValue) gif.SetLastDelay((int)(frame.Time - last.Value).TotalMilliseconds);
                        gif.AddFrame(img, w, h, 1000 / _fps);
                        last = frame.Time;
                    }
                    if (!_cancelled && gif.FrameCount > 0) gif.Save(_path);
                    done.SetResult(true);
                }
                catch (Exception ex)
                {
                    Log.Error("Gravação: GIF", ex);
                    done.SetException(ex);
                }
            })
            { IsBackground = true, Name = "ShotMark GIF" };
            thread.Start();
            return done.Task;
        }

        /// <summary>
        /// Shrinks a BGRA frame by averaging: every output pixel is the mean of the source area it
        /// covers (partially covered source pixels count by their share), which keeps small text readable.
        /// </summary>
        internal static byte[] ScaleDown(byte[] src, int sw, int sh, int dw, int dh)
        {
            BuildTaps(sw, dw, out int[] xStart, out int[][] xWeight);
            BuildTaps(sh, dh, out int[] yStart, out int[][] yWeight);

            // Horizontal pass.
            var tmp = new byte[dw * 4 * sh];
            for (int y = 0; y < sh; y++)
            {
                int srcRow = y * sw * 4, dstRow = y * dw * 4;
                for (int x = 0; x < dw; x++)
                {
                    int[] wts = xWeight[x];
                    int i = srcRow + xStart[x] * 4;
                    int b = 0, g = 0, r = 0, a = 0;
                    for (int k = 0; k < wts.Length; k++, i += 4)
                    {
                        int wt = wts[k];
                        b += src[i] * wt;
                        g += src[i + 1] * wt;
                        r += src[i + 2] * wt;
                        a += src[i + 3] * wt;
                    }
                    int o = dstRow + x * 4;
                    tmp[o] = (byte)((b + TapHalf) >> TapShift);
                    tmp[o + 1] = (byte)((g + TapHalf) >> TapShift);
                    tmp[o + 2] = (byte)((r + TapHalf) >> TapShift);
                    tmp[o + 3] = (byte)((a + TapHalf) >> TapShift);
                }
            }

            // Vertical pass.
            var dst = new byte[dw * 4 * dh];
            int stride = dw * 4;
            for (int y = 0; y < dh; y++)
            {
                int[] wts = yWeight[y];
                int first = yStart[y] * stride, dstRow = y * stride;
                for (int x = 0; x < stride; x++)
                {
                    int sum = 0, i = first + x;
                    for (int k = 0; k < wts.Length; k++, i += stride) sum += tmp[i] * wts[k];
                    dst[dstRow + x] = (byte)((sum + TapHalf) >> TapShift);
                }
            }
            return dst;
        }

        private const int TapShift = 12;
        private const int TapHalf = 1 << (TapShift - 1);

        /// <summary>For each output position: the first source position it covers and the weight of each one (summing to 1 &lt;&lt; TapShift).</summary>
        private static void BuildTaps(int srcSize, int dstSize, out int[] start, out int[][] weights)
        {
            start = new int[dstSize];
            weights = new int[dstSize][];
            double ratio = (double)srcSize / dstSize;
            for (int d = 0; d < dstSize; d++)
            {
                double lo = d * ratio, hi = (d + 1) * ratio;
                int first = Math.Min(srcSize - 1, (int)Math.Floor(lo));
                int last = Math.Max(first, Math.Min(srcSize - 1, (int)Math.Ceiling(hi) - 1));
                var w = new int[last - first + 1];
                int total = 0, biggest = 0;
                for (int i = first; i <= last; i++)
                {
                    double cover = Math.Min(hi, i + 1) - Math.Max(lo, i);
                    int v = (int)Math.Round(Math.Max(0, cover) / ratio * (1 << TapShift));
                    w[i - first] = v;
                    total += v;
                    if (v > w[biggest]) biggest = i - first;
                }
                w[biggest] += (1 << TapShift) - total; // rounding must not change the brightness
                start[d] = first;
                weights[d] = w;
            }
        }
    }
}
