using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Avalonia;
using ShotMark.Services;

namespace ShotMark.Platform.Mac
{
    /// <summary>
    /// MP4 (H.264) through an ffmpeg child process fed raw BGRA frames on stdin. Uses the hardware
    /// encoder (VideoToolbox) when ffmpeg has it, libx264 otherwise.
    /// </summary>
    internal sealed class MacVideoEncoder : IVideoEncoder
    {
        private const string MissingMessage =
            "A gravação em MP4 precisa do ffmpeg, que não foi encontrado. Instale com: brew install ffmpeg";

        private readonly string _ffmpeg;
        private readonly string _path;
        private readonly int _width, _height, _fps, _frameBytes;
        private readonly List<string> _codecs;
        private readonly object _errorGate = new object();
        private readonly StringBuilder _errors = new StringBuilder();

        private Process? _process;
        private Stream? _input;
        private int _codecIndex;
        private long _framesWritten;
        private byte[]? _lastFrame;
        private readonly PixelSize _output;
        private bool _finished, _completed, _disposed;

        public MacVideoEncoder(string path, int width, int height, int fps)
        {
            if (width < 2 || height < 2) throw new InvalidOperationException("A área de gravação é pequena demais.");
            _ffmpeg = MacTools.Find("ffmpeg") ?? throw new InvalidOperationException(MissingMessage);
            _path = path;
            _width = width;
            _height = height;
            _fps = Math.Clamp(fps, 1, 120);
            _frameBytes = width * height * 4;
            _output = VideoSize.Fit(width & ~1, height & ~1);

            _codecs = AvailableCodecs(_ffmpeg);
            if (_codecs.Count == 0)
                throw new InvalidOperationException(
                    "O ffmpeg instalado não tem um codificador H.264 (h264_videotoolbox ou libx264). Reinstale com: brew install ffmpeg");
            Start();
        }

        public PixelSize? ReducedTo => _output == new PixelSize(_width & ~1, _height & ~1) ? null : _output;

        public static string? FindTool() => MacTools.Find("ffmpeg");

        /// <summary>H.264 encoders this ffmpeg build offers, in order of preference.</summary>
        private static List<string> AvailableCodecs(string ffmpeg)
        {
            var found = new List<string>();
            string listing = "";
            try
            {
                var psi = new ProcessStartInfo(ffmpeg)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.ArgumentList.Add("-hide_banner");
                psi.ArgumentList.Add("-encoders");
                using var process = Process.Start(psi);
                if (process != null)
                {
                    process.ErrorDataReceived += (_, _) => { };
                    process.BeginErrorReadLine();
                    listing = process.StandardOutput.ReadToEnd();
                    process.WaitForExit(10000);
                }
            }
            catch (Exception ex)
            {
                Log.Error("Consultar codificadores do ffmpeg", ex);
            }

            if (listing.Length == 0)
            {
                // Could not ask: try both and let the fallback sort it out.
                found.Add("h264_videotoolbox");
                found.Add("libx264");
                return found;
            }
            if (listing.Contains("h264_videotoolbox", StringComparison.Ordinal)) found.Add("h264_videotoolbox");
            if (listing.Contains("libx264", StringComparison.Ordinal)) found.Add("libx264");
            return found;
        }

        private void Start()
        {
            string codec = _codecs[_codecIndex];
            var psi = new ProcessStartInfo(_ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
            };
            void Add(params string[] args)
            {
                foreach (var a in args) psi.ArgumentList.Add(a);
            }

            Add("-hide_banner", "-loglevel", "error", "-nostdin", "-y");
            Add("-f", "rawvideo", "-pix_fmt", "bgra");
            Add("-s", _width.ToString(CultureInfo.InvariantCulture) + "x" + _height.ToString(CultureInfo.InvariantCulture));
            Add("-r", _fps.ToString(CultureInfo.InvariantCulture));
            Add("-i", "pipe:0", "-an");
            // H.264 4:2:0 needs even dimensions, and the encoder has a largest size.
            Add("-vf", "crop=trunc(iw/2)*2:trunc(ih/2)*2" + (ReducedTo is { } size ? $",scale={size.Width}:{size.Height}" : ""));
            Add("-c:v", codec);
            if (codec == "h264_videotoolbox")
            {
                // VideoToolbox has no sensible default bitrate: about 0.12 bit per pixel, 2-40 Mbit/s.
                long bitrate = Math.Clamp((long)(_output.Width * (double)_output.Height * _fps * 0.12), 2_000_000L, 40_000_000L);
                Add("-b:v", bitrate.ToString(CultureInfo.InvariantCulture), "-allow_sw", "1");
            }
            else
            {
                Add("-preset", "veryfast", "-crf", "20");
            }
            Add("-pix_fmt", "yuv420p", "-movflags", "+faststart", "-f", "mp4", _path);

            lock (_errorGate) _errors.Clear();
            var process = Process.Start(psi) ?? throw new InvalidOperationException(MissingMessage);
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (_errorGate)
                {
                    if (_errors.Length < 8000) _errors.AppendLine(e.Data);
                }
            };
            process.BeginErrorReadLine();
            _process = process;
            _input = process.StandardInput.BaseStream;
            _framesWritten = 0;
        }

        public void AddFrame(byte[] bgra, TimeSpan timestamp)
        {
            if (_disposed || _finished) return;
            if (bgra == null || bgra.Length < _frameBytes) return;

            // Constant frame rate: the timestamp decides which output frame this picture is. Late frames
            // repeat the previous picture to fill the gap; frames arriving too early are dropped.
            long target = (long)Math.Round(timestamp.TotalSeconds * _fps);
            if (target < _framesWritten) return;
            long gap = Math.Min(target - _framesWritten, _fps * 30L);
            byte[] filler = _lastFrame ?? bgra;
            for (long i = 0; i < gap; i++) Write(filler);
            Write(bgra);

            if (_lastFrame == null || _lastFrame.Length != _frameBytes) _lastFrame = new byte[_frameBytes];
            Buffer.BlockCopy(bgra, 0, _lastFrame, 0, _frameBytes);
        }

        private void Write(byte[] frame)
        {
            try
            {
                _input!.Write(frame, 0, _frameBytes);
                _framesWritten++;
            }
            catch (IOException ex)
            {
                // ffmpeg quit. Right at the start that means the encoder refused the format:
                // start over with the next one. Later on it is a real failure.
                if (_framesWritten <= _fps * 3L && _codecIndex + 1 < _codecs.Count)
                {
                    Log.Info("ffmpeg (" + _codecs[_codecIndex] + ") falhou, tentando " + _codecs[_codecIndex + 1] + ": " + ErrorText());
                    StopProcess(kill: true);
                    _codecIndex++;
                    Start();
                    _input!.Write(frame, 0, _frameBytes);
                    _framesWritten++;
                    return;
                }
                throw new InvalidOperationException("O ffmpeg parou durante a gravação. " + ErrorText(), ex);
            }
        }

        public void Finish()
        {
            if (_finished || _disposed) return;
            _finished = true;
            var process = _process;
            if (process == null) return;
            try
            {
                try { _input?.Flush(); } catch (IOException) { /* reported through the exit code */ }
                try { _input?.Dispose(); } catch (IOException) { /* same */ }
                _input = null;
                if (!process.WaitForExit(120000))
                {
                    try { process.Kill(); } catch (Exception) { /* already gone */ }
                    throw new InvalidOperationException("O ffmpeg não terminou de gravar o vídeo.");
                }
                process.WaitForExit(); // flushes the stderr reader
                if (process.ExitCode != 0)
                    throw new InvalidOperationException("O ffmpeg não conseguiu gravar o vídeo. " + ErrorText());
                _completed = true;
            }
            finally
            {
                process.Dispose();
                _process = null;
            }
        }

        private string ErrorText()
        {
            lock (_errorGate) return _errors.ToString().Trim();
        }

        private void StopProcess(bool kill)
        {
            var process = _process;
            _process = null;
            try { _input?.Dispose(); } catch (Exception) { /* broken pipe */ }
            _input = null;
            if (process == null) return;
            try
            {
                if (kill && !process.HasExited) process.Kill();
                process.WaitForExit(5000);
            }
            catch (Exception)
            {
                // already gone
            }
            process.Dispose();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_completed) return;

            // Abandoned or failed recording: stop ffmpeg and remove the partial file.
            StopProcess(kill: true);
            try
            {
                if (File.Exists(_path)) File.Delete(_path);
            }
            catch (Exception ex)
            {
                Log.Error("Remover vídeo incompleto", ex);
            }
        }
    }
}
