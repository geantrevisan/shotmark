using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using ShotMark.Services;

namespace ShotMark.Platform.Linux
{
    /// <summary>
    /// MP4 (H.264) through an ffmpeg child process fed raw BGRA frames on stdin. ffmpeg gets a
    /// constant frame rate: each frame goes to the slot its timestamp falls in, late frames repeat
    /// the previous picture to fill the gap and frames that arrive early for a taken slot are dropped.
    /// </summary>
    internal sealed class FfmpegEncoder : IVideoEncoder
    {
        private readonly string _path;
        private readonly int _width, _height, _fps, _frameBytes;
        private readonly Process _process;
        private readonly Stream _stdin;
        private readonly StringBuilder _stderr = new StringBuilder();
        private byte[]? _last;
        private long _written;
        private TimeSpan _first;
        private bool _finished, _completed, _failed;
        private volatile bool _disposed;

        public FfmpegEncoder(string path, int width, int height, int fps)
        {
            string? ffmpeg = LinuxTools.Which("ffmpeg");
            if (ffmpeg == null)
                throw new InvalidOperationException(
                    "O ffmpeg não está instalado. Para gravar vídeo, instale o pacote ffmpeg (por exemplo: sudo apt install ffmpeg).");
            if (width < 2 || height < 2) throw new InvalidOperationException("A área de gravação é pequena demais.");

            string? codec = PickCodec(ffmpeg);
            if (codec == null)
                throw new InvalidOperationException(
                    "O ffmpeg instalado não tem um codificador H.264 (libx264). Instale a versão completa do ffmpeg da sua distribuição.");

            _path = path;
            _width = width;
            _height = height;
            _fps = Math.Max(1, Math.Min(60, fps));
            _frameBytes = width * height * 4;

            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            void Add(params string[] args)
            {
                foreach (string a in args) psi.ArgumentList.Add(a);
            }
            Add("-hide_banner", "-loglevel", "error", "-y");
            Add("-f", "rawvideo", "-pix_fmt", "bgra", "-video_size", width + "x" + height, "-framerate", _fps.ToString(), "-i", "pipe:0");
            Add("-an", "-c:v", codec);
            if (codec == "libx264") Add("-preset", "veryfast", "-crf", "22");
            else Add("-b:v", Math.Max(1_500_000, Math.Min(16_000_000, (long)width * height * _fps / 6)).ToString());
            // yuv420p needs even dimensions: one pixel is cut from an odd side.
            Add("-vf", "crop=" + (width & ~1) + ":" + (height & ~1) + ":0:0", "-pix_fmt", "yuv420p");
            Add("-g", (_fps * 2).ToString(), "-movflags", "+faststart", "-f", "mp4", path);

            _process = Process.Start(psi) ?? throw new InvalidOperationException("Não foi possível iniciar o ffmpeg.");
            _stdin = _process.StandardInput.BaseStream;
            _process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (_stderr)
                {
                    if (_stderr.Length < 8000) _stderr.AppendLine(e.Data);
                }
            };
            _process.BeginErrorReadLine();
            _process.BeginOutputReadLine();
            Ready = CheckStartAsync();
        }

        /// <summary>ffmpeg refuses its arguments or the output file right away, long before the first frame.</summary>
        public Task Ready { get; }

        private async Task CheckStartAsync()
        {
            for (int i = 0; i < 5; i++)
            {
                await Task.Delay(100).ConfigureAwait(false);
                if (_disposed) return;
                bool gone;
                try { gone = _process.HasExited; }
                catch (InvalidOperationException) { return; } // disposed meanwhile
                if (gone) throw new InvalidOperationException("O ffmpeg não conseguiu iniciar a gravação: " + ErrorText());
            }
        }

        private static string? s_codec;
        private static bool s_codecChecked;

        private static string? PickCodec(string ffmpeg)
        {
            if (s_codecChecked) return s_codec;
            string encoders = Encoding.UTF8.GetString(LinuxTools.Run(ffmpeg, new[] { "-hide_banner", "-encoders" }).Output);
            s_codec = encoders.Contains(" libx264 ") ? "libx264" : encoders.Contains(" libopenh264 ") ? "libopenh264" : null;
            s_codecChecked = true;
            return s_codec;
        }

        public void AddFrame(byte[] bgra, TimeSpan timestamp)
        {
            if (_finished || _disposed) return;
            if (bgra.Length < _frameBytes) throw new ArgumentException("Frame menor que width * height * 4.", nameof(bgra));

            if (_last == null) _first = timestamp;
            long slot = (long)Math.Round((timestamp - _first).TotalSeconds * _fps);
            // A broken clock must not make us write minutes of repeated frames.
            slot = Math.Min(slot, _written + _fps * 60L);

            if (_last != null)
            {
                if (slot < _written)
                {
                    _last = bgra; // too early for a new slot: keep it only as the freshest picture
                    return;
                }
                while (_written < slot) Write(_last);
            }
            Write(bgra);
            _last = bgra;
        }

        private void Write(byte[] frame)
        {
            if (_failed) return;
            try
            {
                _stdin.Write(frame, 0, _frameBytes);
                _written++;
            }
            catch (IOException ex)
            {
                _failed = true;
                throw new InvalidOperationException("O ffmpeg parou de aceitar quadros: " + ErrorText(), ex);
            }
        }

        public void Finish()
        {
            if (_finished || _disposed) return;
            _finished = true;
            try { _stdin.Close(); } catch (IOException) { }

            // Writing the index and moving it to the front (+faststart) can take a while on long recordings.
            if (!_process.WaitForExit(120000))
            {
                try { _process.Kill(entireProcessTree: true); } catch (Exception) { }
                throw new InvalidOperationException("O ffmpeg não terminou de gravar o vídeo.");
            }
            _process.WaitForExit(); // flush the stderr reader
            if (_process.ExitCode != 0 || _failed)
                throw new InvalidOperationException("O ffmpeg falhou ao gravar o vídeo: " + ErrorText());
            _completed = true;
        }

        private string ErrorText()
        {
            lock (_stderr)
            {
                string text = _stderr.ToString().Trim();
                return text.Length > 0 ? text : "erro desconhecido";
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (!_completed)
            {
                // Abandoned (or failed) recording: stop ffmpeg and leave no half-written file behind.
                try { _process.Kill(entireProcessTree: true); } catch (Exception) { }
                try { _process.WaitForExit(3000); } catch (Exception) { }
                try { _stdin.Dispose(); } catch (Exception) { }
                try
                {
                    if (File.Exists(_path)) File.Delete(_path);
                }
                catch (Exception ex)
                {
                    Log.Error("Apagar gravação incompleta", ex);
                }
            }
            _process.Dispose();
        }
    }
}
