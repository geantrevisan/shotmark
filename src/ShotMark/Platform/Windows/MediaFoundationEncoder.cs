using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using ShotMark.Services;
using Windows.Media.Core;
using Windows.Media.MediaProperties;
using Windows.Media.Transcoding;
using Windows.Security.Cryptography;
using Windows.Storage;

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
        private readonly Task _transcode;
        private volatile bool _cancelled;
        private bool _finished;
        private bool _disposed;

        public MediaFoundationEncoder(string path, int width, int height, int fps)
        {
            _path = path;
            _width = width;
            _height = height;
            _fps = Math.Max(1, fps);
            _transcode = Task.Run(RunAsync);
        }

        public void AddFrame(byte[] bgra, TimeSpan timestamp)
        {
            if (bgra.Length != _width * _height * 4) throw new ArgumentException("Tamanho de quadro inesperado.", nameof(bgra));
            while (!_queue.TryAdd((bgra, timestamp), 100))
            {
                // The transcoder stopped (it could not start, or failed half-way): report why.
                if (_transcode.IsCompleted)
                {
                    _transcode.GetAwaiter().GetResult();
                    throw new InvalidOperationException("O codificador de vídeo parou antes do fim da gravação.");
                }
            }
        }

        public void Finish()
        {
            if (_finished) return;
            _finished = true;
            _queue.CompleteAdding();
            _transcode.GetAwaiter().GetResult();
        }

        /// <summary>Without <see cref="Finish"/> first, this abandons the file (the caller deletes it).</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (!_finished)
            {
                _cancelled = true;
                _finished = true;
                _queue.CompleteAdding();
            }
            // Wait until the transcoder lets go of the file.
            try { _transcode.Wait(); } catch (Exception) { }
        }

        private async Task RunAsync()
        {
            int w = _width, h = _height;
            var props = VideoEncodingProperties.CreateUncompressed(MediaEncodingSubtypes.Bgra8, (uint)w, (uint)h);
            var source = new MediaStreamSource(new VideoStreamDescriptor(props)) { BufferTime = TimeSpan.Zero };
            source.Starting += (_, e) => e.Request.SetActualStartPosition(TimeSpan.Zero);
            source.SampleRequested += OnSampleRequested;

            var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.HD1080p);
            profile.Audio = null;
            profile.Video.Width = (uint)w;
            profile.Video.Height = (uint)h;
            profile.Video.FrameRate.Numerator = (uint)_fps;
            profile.Video.FrameRate.Denominator = 1;
            profile.Video.Bitrate = (uint)Math.Max(1_500_000, Math.Min(16_000_000, (long)w * h * _fps / 6));

            var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(_path)!);
            var file = await folder.CreateFileAsync(Path.GetFileName(_path), CreationCollisionOption.ReplaceExisting);
            using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);

            var transcoder = new MediaTranscoder { HardwareAccelerationEnabled = true };
            var prepared = await transcoder.PrepareMediaStreamSourceTranscodeAsync(source, stream, profile);
            if (!prepared.CanTranscode)
                throw new InvalidOperationException("O Windows não conseguiu iniciar o codificador de vídeo: " + prepared.FailureReason);
            await prepared.TranscodeAsync();
        }

        private void OnSampleRequested(MediaStreamSource sender, MediaStreamSourceSampleRequestedEventArgs args)
        {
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
