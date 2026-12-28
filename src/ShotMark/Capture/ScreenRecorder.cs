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
    /// <summary>The MP4 encoder cannot run here; nothing was recorded. GIF still works.</summary>
    public sealed class VideoUnavailableException : Exception
    {
        public VideoUnavailableException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// Records a screen area to MP4 (H.264 through the platform's encoder) or to an animated GIF.
    /// Frames are grabbed on a background thread.
    ///
    /// A frame that cannot be grabbed is not the end: Windows refuses it while the UAC prompt or the lock
    /// screen is up. The recorder keeps trying, with the clock stopped meanwhile. When it really has to end by
    /// itself (the encoder failed, the screen never came back), <see cref="EndedByItself"/> tells the app, which must then stop it.
    /// </summary>
    public sealed class ScreenRecorder
    {
        private const long MaxQueueBytes = 384L * 1024 * 1024;
        private static readonly TimeSpan EncoderStartLimit = TimeSpan.FromSeconds(10);

        private readonly PixelRect _area;
        private readonly int _fps;
        private readonly bool _cursor;
        private readonly bool _gif;
        private readonly string _path;
        private readonly BlockingCollection<(byte[] Data, TimeSpan Time)> _queue;
        private readonly RecordingClock _clock = new RecordingClock();
        private readonly object _gate = new object();
        private Thread? _captureThread;
        private IVideoEncoder? _encoder;
        private volatile bool _stop;
        private volatile bool _cancelled;
        private volatile Exception? _captureError;
        private volatile bool _anyFrame;
        private TimeSpan _end;
        private Task _encodeTask = Task.CompletedTask;
        private Task? _stopTask;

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
        public bool IsPaused => _clock.Paused;
        /// <summary>The screen cannot be read for now (locked, UAC prompt); the clock waits.</summary>
        public bool IsInterrupted => _clock.Interrupted;
        public TimeSpan Elapsed => _clock.Elapsed;
        public int DroppedFrames { get; private set; }

        /// <summary>The recording ended on its own; <see cref="StopAsync"/> finishes the file or says what went wrong.</summary>
        public bool EndedByItself => _captureError != null || _encodeTask.IsFaulted;
        /// <summary>Why no more frames could be grabbed. The file has everything up to that moment.</summary>
        public Exception? CaptureError => _captureError;
        /// <summary>How long the screen may be out of reach before the recording ends with what it has. A locked screen can take minutes.</summary>
        internal TimeSpan GiveUpAfter { get; set; } = TimeSpan.FromMinutes(10);
        /// <summary>The size of the video when the encoder could not take the area at its full size.</summary>
        public PixelSize? ReducedTo { get; private set; }

        /// <summary>
        /// Gets everything ready to record. A missing or refusing encoder is reported here
        /// (<see cref="VideoUnavailableException"/>), before anything is recorded.
        /// MP4 areas are rounded down to even sizes (an H.264 requirement).
        /// </summary>
        public static async Task<ScreenRecorder> PrepareAsync(PixelRect area, int fps, bool cursor, bool gif, string path)
        {
            if (!gif)
            {
                area = new PixelRect(area.X, area.Y, area.Width & ~1, area.Height & ~1);
            }
            if (area.Width < 16 || area.Height < 16) throw new ArgumentException("A área de gravação é pequena demais.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            var rec = new ScreenRecorder(area, gif ? Math.Min(fps, 12) : fps, cursor, gif, path);
            if (gif) return rec;

            IVideoEncoder? encoder = null;
            try
            {
                // Not on the UI thread: looking for ffmpeg or loading the system's codecs takes a moment.
                encoder = await Task.Run(() => PlatformServices.Current.CreateVideoEncoder(path, area.Width, area.Height, rec._fps)).ConfigureAwait(false);
                await encoder.Ready.WaitAsync(EncoderStartLimit).ConfigureAwait(false);
                rec.ReducedTo = encoder.ReducedTo;
                rec._encoder = encoder;
                return rec;
            }
            catch (Exception ex)
            {
                Log.Error("Gravação: preparar o codificador", ex);
                // It may be stuck, so don't wait for it.
                if (encoder != null) _ = Task.Run(encoder.Dispose);
                throw new VideoUnavailableException(ex is TimeoutException ? "O codificador de vídeo do sistema não respondeu." : ex.Message, ex);
            }
        }

        /// <summary>Starts recording.</summary>
        public void Begin()
        {
            _encodeTask = _gif ? RunGifEncoderAsync() : RunMp4EncoderAsync();
            _clock.Start();
            _captureThread = new Thread(CaptureLoop) { IsBackground = true, Name = "ShotMark capture", Priority = ThreadPriority.AboveNormal };
            _captureThread.Start();
        }

        public void TogglePause() => _clock.Paused = !_clock.Paused;

        /// <summary>Stops and finishes the file. Can be called more than once and waited for on any thread.</summary>
        public Task StopAsync()
        {
            lock (_gate) return _stopTask ??= StopCoreAsync();
        }

        private async Task StopCoreAsync()
        {
            _clock.Stop();
            _stop = true;
            if (_captureThread == null)
            {
                // Prepared but never started.
                if (_encoder != null) await Task.Run(_encoder.Dispose).ConfigureAwait(false);
                return;
            }
            await Task.Run(() => _captureThread.Join()).ConfigureAwait(false);
            await _encodeTask.ConfigureAwait(false);
            if (!_anyFrame && !_cancelled)
                throw new InvalidOperationException("Nenhuma imagem da tela pôde ser capturada." + (_captureError != null ? " " + _captureError.Message : ""), _captureError);
        }

        /// <summary>Stops and deletes the partial file.</summary>
        public async Task CancelAsync()
        {
            _cancelled = true;
            try { await StopAsync().ConfigureAwait(false); } catch (Exception) { }
            try { if (File.Exists(_path)) File.Delete(_path); } catch (Exception) { }
        }

        // ---- time -----------------------------------------------------------------------

        /// <summary>The time line of the recording: stands still while paused by the user or while the screen cannot be read.</summary>
        private sealed class RecordingClock
        {
            private readonly Stopwatch _watch = new Stopwatch();
            private TimeSpan _skipped;
            private bool _paused, _interrupted, _stopped = true;

            public TimeSpan Elapsed { get { lock (_watch) return _watch.Elapsed - _skipped; } }
            public bool Paused { get { lock (_watch) return _paused; } set { lock (_watch) { _paused = value; Update(); } } }
            public bool Interrupted { get { lock (_watch) return _interrupted; } set { lock (_watch) { _interrupted = value; Update(); } } }
            public void Start() { lock (_watch) { _stopped = false; Update(); } }
            public void Stop() { lock (_watch) { _stopped = true; Update(); } }
            /// <summary>Takes this much out of the recording.</summary>
            public void Skip(TimeSpan time) { lock (_watch) _skipped += time; }

            private void Update()
            {
                if (_paused || _interrupted || _stopped) _watch.Stop(); else _watch.Start();
            }
        }

        // ---- capture --------------------------------------------------------------------

        private void CaptureLoop()
        {
            var longGap = TimeSpan.FromSeconds(10);
            try
            {
                var platform = PlatformServices.Current;
                var interval = TimeSpan.FromSeconds(1.0 / _fps);
                TimeSpan next = TimeSpan.Zero, seen = TimeSpan.Zero;
                int size = _area.Width * 4 * _area.Height;
                Stopwatch? failing = null;

                while (!_stop)
                {
                    // No step takes this long, except when the computer was suspended: leave that out.
                    var now = _clock.Elapsed;
                    if (now - seen > longGap)
                    {
                        _clock.Skip(now - seen);
                        now = seen;
                    }
                    seen = now;

                    if (IsPaused)
                    {
                        failing?.Restart(); // nobody tried to read the screen meanwhile
                        Thread.Sleep(25);
                        continue;
                    }

                    var t = _clock.Elapsed;
                    byte[] bytes;
                    try
                    {
                        bytes = platform.CaptureScreen(_area, _cursor);
                    }
                    // The user refused it in a dialog of the system: trying again would only bring the dialog back.
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (failing == null)
                        {
                            Log.Error("Gravação: a tela não pôde ser lida; tentando de novo", ex);
                            failing = Stopwatch.StartNew();
                        }
                        if (!_anyFrame && failing.Elapsed > TimeSpan.FromSeconds(5)) throw; // it never worked
                        if (failing.Elapsed > GiveUpAfter)
                            throw new InvalidOperationException($"A tela ficou inacessível por mais de {GiveUpAfter.TotalMinutes:0} minutos.", ex);
                        // The last picture stays for a moment and then the clock waits: no long frozen stretch in the video.
                        if (failing.Elapsed > TimeSpan.FromSeconds(2)) _clock.Interrupted = true;
                        Thread.Sleep(150);
                        continue;
                    }
                    // Unlike a failure, this does not go away by itself.
                    if (bytes.Length != size) throw new InvalidOperationException("A captura de tela devolveu um quadro de tamanho inesperado.");
                    if (failing != null)
                    {
                        Log.Info($"Gravação: a tela voltou depois de {failing.Elapsed.TotalSeconds:0.0} s.");
                        failing = null;
                        _clock.Interrupted = false;
                    }

                    if (_queue.TryAdd((bytes, t))) _anyFrame = true; else DroppedFrames++;

                    next += interval;
                    var wait = next - _clock.Elapsed;
                    if (wait > TimeSpan.Zero) Thread.Sleep(wait);
                    else next = _clock.Elapsed; // running late: don't try to catch up
                }
            }
            catch (Exception ex)
            {
                Log.Error("Gravação: captura de quadros", ex);
                _captureError = ex;
                _clock.Stop();
            }
            finally
            {
                _end = _clock.Elapsed;
                _queue.CompleteAdding();
            }
        }

        /// <summary>Runs an encoder on its own thread. If it fails, the capture stops too and <see cref="EndedByItself"/> turns true.</summary>
        private Task RunEncoder(string name, Action encode)
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    encode();
                    done.SetResult(true);
                }
                catch (Exception ex)
                {
                    Log.Error("Gravação: " + name, ex);
                    _clock.Stop();
                    _stop = true;
                    done.SetException(ex);
                }
            })
            { IsBackground = true, Name = "ShotMark " + name };
            thread.Start();
            return done.Task;
        }

        // ---- MP4 ----------------------------------------------------------------------

        private Task RunMp4EncoderAsync() => RunEncoder("MP4", () =>
        {
            using var encoder = _encoder!; // without Finish, this also removes the partial file
            bool any = false;
            foreach (var frame in _queue.GetConsumingEnumerable())
            {
                if (_cancelled) return;
                encoder.AddFrame(frame.Data, frame.Time);
                any = true;
            }
            if (any && !_cancelled) encoder.Finish();
        });

        // ---- GIF ----------------------------------------------------------------------

        private Task RunGifEncoderAsync() => RunEncoder("GIF", () =>
        {
            double scale = Math.Min(1.0, 960.0 / _area.Width);
            int w = _area.Width, h = _area.Height;
            if (scale < 0.999)
            {
                w = Math.Max(1, (int)Math.Round(_area.Width * scale));
                h = Math.Max(1, (int)Math.Round(_area.Height * scale));
            }

            FileStream? file = null;
            GifWriter? gif = null;
            try
            {
                byte[]? last = null;
                foreach (var frame in _queue.GetConsumingEnumerable())
                {
                    if (_cancelled) return;
                    if (last != null && last.AsSpan().SequenceEqual(frame.Data)) continue; // nothing moved
                    last = frame.Data;
                    if (gif == null)
                    {
                        file = File.Create(_path);
                        gif = new GifWriter(file);
                    }
                    gif.AddFrame(scale < 0.999 ? ScaleDown(last, _area.Width, _area.Height, w, h) : last, w, h, frame.Time);
                }
                if (!_cancelled) gif?.Finish(_end);
                file?.Dispose();
            }
            catch (Exception ex) when (gif != null)
            {
                // Players show what is there, so a good part of the recording is worth keeping.
                try { file!.Dispose(); } catch (Exception) { /* e.g. disk full: the same error again */ }
                if (gif.FrameCount > 2) throw new IOException($"{ex.Message}\n\nO GIF ficou gravado até esse ponto: {_path}", ex);
                try { File.Delete(_path); } catch (Exception) { }
                throw;
            }
            finally
            {
                if (_cancelled) try { file?.Dispose(); } catch (Exception) { }
            }
        });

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
