using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using ShotMark.Services;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Security.Cryptography;
using Windows.Storage;
using IRandomAccessStream = Windows.Storage.Streams.IRandomAccessStream;

namespace ShotMark.Platform.Windows
{
    /// <summary>
    /// MP4 (H.264) writer through Windows Media Foundation, no extra components. The transcoder pulls
    /// its samples: frames handed to <see cref="AddFrame"/> wait in a short queue until it asks for them.
    /// </summary>
    internal sealed class MediaFoundationEncoder : IVideoEncoder
    {
        /// <summary>Set to false if recordings ever come out upside down.</summary>
        internal static bool FlipForEncoder = true;

        private readonly string _path;
        private readonly int _width;
        private readonly int _height;
        private readonly int _fps;
        // Kept short on purpose: when the encoder cannot keep up, AddFrame blocks and the recorder
        // (which owns the real buffer) is the one that drops frames.
        private readonly BlockingCollection<(byte[] Data, TimeSpan Time)> _queue = new BlockingCollection<(byte[], TimeSpan)>(2);
        private readonly TaskCompletionSource _ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _transcode;
        private MediaStreamSource? _source; // must live as long as the transcoder asks it for samples
        private readonly PixelSize _output;
        private volatile bool _cancelled;
        private volatile bool _createdFile;
        private bool _finished;
        private bool _completed;
        private bool _disposed;

        public MediaFoundationEncoder(string path, int width, int height, int fps)
        {
            _path = path;
            _width = width;
            _height = height;
            _fps = Math.Max(1, fps);
            _output = VideoSize.Fit(width, height);
            _transcode = Task.Run(RunAsync);
            // Failing before it was ready is reported there.
            _transcode.ContinueWith(t => _ready.TrySetException(t.Exception!.InnerExceptions), TaskContinuationOptions.OnlyOnFaulted);
            _ready.Task.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        public Task Ready => _ready.Task;

        public PixelSize? ReducedTo => _output == new PixelSize(_width, _height) ? null : _output;

        public void AddFrame(byte[] bgra, TimeSpan timestamp)
        {
            if (bgra.Length != _width * _height * 4) throw new ArgumentException("Tamanho de quadro inesperado.", nameof(bgra));
            do
            {
                // The transcoder failed half-way: report why.
                if (_transcode.IsCompleted)
                {
                    _transcode.GetAwaiter().GetResult();
                    throw new InvalidOperationException("O codificador de vídeo parou antes do fim da gravação.");
                }
            }
            while (!_queue.TryAdd((bgra, timestamp), 100));
            _firstFrame.TrySetResult();
        }

        public void Finish()
        {
            if (_finished) return;
            _finished = true;
            _queue.CompleteAdding();
            _firstFrame.TrySetResult();
            _transcode.GetAwaiter().GetResult();
            _completed = true;
        }

        /// <summary>Without a successful <see cref="Finish"/> first, this abandons the recording and deletes the file (an MP4 without its index does not play).</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (!_finished)
            {
                _cancelled = true;
                _finished = true;
                _queue.CompleteAdding();
                _firstFrame.TrySetResult();
            }
            // Wait until the transcoder lets go of the file.
            try { _transcode.Wait(); } catch (Exception) { }
            if (_completed || !_createdFile) return;
            try { File.Delete(_path); }
            catch (Exception ex) { Log.Error("Apagar gravação incompleta", ex); }
        }

        private async Task RunAsync()
        {
            var file = await OpenFileAsync();
            using var stream = file;

            PrepareTranscodeResult prepared;
            try
            {
                prepared = await PrepareAsync(stream);
            }
            catch (Exception ex)
            {
                // Typically COMException "class not registered": Windows N comes without Media Foundation.
                throw new InvalidOperationException(NoEncoder + $"\n\nDetalhe: {ex.Message.Trim()}", ex);
            }
            if (!prepared.CanTranscode)
            {
                throw new InvalidOperationException(prepared.FailureReason == TranscodeFailureReason.CodecNotFound
                    ? NoEncoder
                    : $"O Windows não conseguiu iniciar o codificador de vídeo para {_output.Width} × {_output.Height} ({prepared.FailureReason}). Tente uma área menor.");
            }
            _ready.TrySetResult();
            // Prepared during the countdown; the transcoder only starts asking for samples when there are some.
            await _firstFrame.Task;
            if (!_cancelled) await prepared.TranscodeAsync();
        }

        private const string NoEncoder =
            "O codificador de vídeo H.264 do Windows não está disponível. Nas edições N do Windows, instale o \"Media Feature Pack\" " +
            "em Configurações › Aplicativos › Recursos opcionais e reinicie o computador.";

        private async Task<IRandomAccessStream> OpenFileAsync()
        {
            try
            {
                var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(_path)!);
                var file = await folder.CreateFileAsync(Path.GetFileName(_path), CreationCollisionOption.ReplaceExisting);
                _createdFile = true;
                return await file.OpenAsync(FileAccessMode.ReadWrite);
            }
            catch (Exception ex)
            {
                throw new IOException($"Não foi possível criar o arquivo do vídeo em {Path.GetDirectoryName(_path)}: {ex.Message.Trim()}", ex);
            }
        }

        // Kept apart: on Windows N, where these classes do not exist, only this method fails.
        private async Task<PrepareTranscodeResult> PrepareAsync(IRandomAccessStream stream)
        {
            var props = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)_width, (uint)_height);
            var source = _source = new MediaStreamSource(new VideoStreamDescriptor(props)) { BufferTime = TimeSpan.Zero };
            source.Starting += (_, e) => e.Request.SetActualStartPosition(TimeSpan.Zero);
            source.SampleRequested += OnSampleRequested;

            // A smaller output than the frames: the transcoder scales them.
            int w = _output.Width, h = _output.Height;
            var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
            profile.Audio = null;
            profile.Video.Width = (uint)w;
            profile.Video.Height = (uint)h;
            profile.Video.FrameRate.Numerator = (uint)_fps;
            profile.Video.FrameRate.Denominator = 1;
            profile.Video.Bitrate = (uint)Math.Max(1_500_000, Math.Min(16_000_000, (long)w * h * _fps / 6));

            var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
            return await transcoder.PrepareMediaStreamSourceTranscodeAsync(source, stream, profile);
        }

        private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
        {
            _ready.TrySetResult(); // if it already asks for samples while still preparing, it waits for the recording to begin
            var request = args.Request;
            var deferral = request.GetDeferral();
            Task.Run(() =>
            {
                try
                {
                    while (true)
                    {
                        if (_cancelled)
                        {
                            request.Sample = null;
                            return;
                        }
                        if (_queue.TryTake(out var frame, 100))
                        {
                            // Media Foundation expects bottom-up rows for uncompressed RGB.
                            var flipped = FlipRows(frame.Data, _width * 4, _height);
                            var sample = MediaStreamSample.CreateFromBuffer(CryptographicBuffer.CreateFromByteArray(flipped), frame.Time);
                            sample.Duration = TimeSpan.FromSeconds(1.0 / _fps);
                            request.Sample = sample;
                            return;
                        }
                        if (_queue.IsCompleted)
                        {
                            request.Sample = null; // end of stream
                            return;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("Gravação: entrega de quadro", ex);
                    request.Sample = null;
                }
                finally
                {
                    deferral.Complete();
                }
            });
        }

        private static byte[] FlipRows(byte[] src, int stride, int height)
        {
            if (!FlipForEncoder) return src;
            var dst = new byte[src.Length];
            for (int y = 0; y < height; y++)
            {
                Buffer.BlockCopy(src, y * stride, dst, (height - 1 - y) * stride, stride);
            }
            return dst;
        }
    }
}
