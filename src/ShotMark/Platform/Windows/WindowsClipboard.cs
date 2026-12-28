using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ShotMark.Core;
using ShotMark.Services;

namespace ShotMark.Platform.Windows
{
    /// <summary>
    /// Puts images on the clipboard reliably: retries while another app holds the clipboard and
    /// also offers a PNG copy (Discord, WhatsApp, browsers and Office paste it with full quality).
    /// </summary>
    internal static class WindowsClipboard
    {
        private const int Attempts = 8;
        private const int RetryDelayMs = 60;

        private static readonly Lazy<uint> PngFormat = new Lazy<uint>(() => NativeMethods.RegisterClipboardFormat("PNG"));
        private static readonly Lazy<uint> PngMimeFormat = new Lazy<uint>(() => NativeMethods.RegisterClipboardFormat("image/png"));
        private static MessageWindow? _owner;

        public static bool SetImage(Bitmap image)
        {
            var (dib, png) = EncodeFormats(image);
            return Write("Copiar para a área de transferência", () => PutImage(dib, png));
        }

        /// <summary>Encodes the image (any thread) and returns the step that puts it on the clipboard, in one try.</summary>
        public static Func<bool> PrepareImage(Bitmap image)
        {
            var (dib, png) = EncodeFormats(image);
            return () => Write("Copiar para a área de transferência", () => PutImage(dib, png), attempts: 1);
        }

        private static bool PutImage(byte[] dib, byte[]? png)
        {
            if (!Put(NativeMethods.CF_DIB, dib)) return false;
            if (png != null) Put(PngFormat.Value, png);
            return true;
        }

        private static (byte[] Dib, byte[]? Png) EncodeFormats(Bitmap image)
        {
            byte[] dib = DibCodec.Encode(ImageUtil.ToBgra(image), image.PixelSize.Width, image.PixelSize.Height);
            byte[]? png = null;
            try
            {
                png = ImageUtil.CachedPng(image);
            }
            catch (Exception)
            {
                // PNG is a bonus; the bitmap above is enough for most apps.
            }

            return (dib, png);
        }

        /// <summary>
        /// Text is handed over as bytes as well, not as an object of this process: it survives the end of ShotMark,
        /// and another program's paste does not wait for our UI thread.
        /// </summary>
        public static bool SetText(string text)
        {
            byte[] utf16 = Encoding.Unicode.GetBytes(text.Replace("\0", "") + "\0");
            return Write("Copiar texto", () => Put(NativeMethods.CF_UNICODETEXT, utf16));
        }

        public static bool SetFiles(IReadOnlyList<string> paths)
        {
            if (paths.Count == 0) return false;

            // DROPFILES header (20 bytes) followed by the paths as wide strings, each ending in a
            // null character, with one more null after the last.
            var names = new StringBuilder();
            foreach (var p in paths) names.Append(p).Append('\0');
            names.Append('\0');
            byte[] text = Encoding.Unicode.GetBytes(names.ToString());
            var drop = new byte[20 + text.Length];
            drop[0] = 20;  // pFiles: offset of the list
            drop[16] = 1;  // fWide
            Buffer.BlockCopy(text, 0, drop, 20, text.Length);

            return Write("Copiar arquivo para a área de transferência", () => Put(NativeMethods.CF_HDROP, drop));
        }

        public static Bitmap? GetImage()
        {
            byte[]? png = null, dib = null;
            if (!Open(out _)) return null;
            try
            {
                png = Read(PngFormat.Value) ?? Read(PngMimeFormat.Value);
                // Windows converts CF_BITMAP and CF_DIBV5 to CF_DIB on request.
                if (png == null) dib = Read(NativeMethods.CF_DIB);
            }
            finally
            {
                NativeMethods.CloseClipboard();
            }

            if (png != null)
            {
                try
                {
                    return ImageUtil.Decode(new MemoryStream(png));
                }
                catch (Exception)
                {
                    // Not a PNG after all.
                    return null;
                }
            }
            if (dib != null)
            {
                byte[]? bgra = DibCodec.Decode(dib, out int w, out int h);
                if (bgra != null) return ImageUtil.FromBgra(bgra, w, h);
            }
            return null;
        }

        /// <summary>Opens the clipboard (waiting while another program holds it), empties it and fills it.</summary>
        private static bool Write(string context, Func<bool> fill, int attempts = Attempts)
        {
            if (!Open(out int error, attempts))
            {
                if (attempts > 1) Log.Error(context, new Win32Exception(error)); // with one try, the caller comes back
                return false;
            }
            try
            {
                NativeMethods.EmptyClipboard();
                return fill();
            }
            catch (Exception ex)
            {
                Log.Error(context, ex);
                return false;
            }
            finally
            {
                NativeMethods.CloseClipboard();
            }
        }

        private static bool Open(out int error, int attempts = Attempts)
        {
            error = 0;
            IntPtr owner = OwnerWindow();
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                if (NativeMethods.OpenClipboard(owner)) return true;
                error = Marshal.GetLastWin32Error();
                if (attempt < attempts - 1) Thread.Sleep(RetryDelayMs);
            }
            return false;
        }

        /// <summary>
        /// The clipboard wants an owner window for the data placed on it. It is created once, on the
        /// UI thread (a window dies with its thread); other threads go without.
        /// </summary>
        private static IntPtr OwnerWindow()
        {
            if (_owner == null && Dispatcher.UIThread.CheckAccess())
            {
                try
                {
                    _owner = new MessageWindow("ShotMarkClipboard", (_, _, _) => false);
                }
                catch (Exception ex)
                {
                    Log.Error("Janela da área de transferência", ex);
                }
            }
            return _owner?.Handle ?? IntPtr.Zero;
        }

        /// <summary>Hands a copy of the bytes to the clipboard, which then owns the memory.</summary>
        private static bool Put(uint format, byte[] data)
        {
            if (format == 0) return false;
            IntPtr mem = NativeMethods.GlobalAlloc(NativeMethods.GMEM_MOVEABLE, (UIntPtr)(uint)data.Length);
            if (mem == IntPtr.Zero) return false;
            IntPtr p = NativeMethods.GlobalLock(mem);
            if (p == IntPtr.Zero)
            {
                NativeMethods.GlobalFree(mem);
                return false;
            }
            Marshal.Copy(data, 0, p, data.Length);
            NativeMethods.GlobalUnlock(mem);
            if (NativeMethods.SetClipboardData(format, mem) == IntPtr.Zero)
            {
                NativeMethods.GlobalFree(mem);
                return false;
            }
            return true;
        }

        private static byte[]? Read(uint format)
        {
            if (format == 0 || !NativeMethods.IsClipboardFormatAvailable(format)) return null;
            IntPtr mem = NativeMethods.GetClipboardData(format);
            if (mem == IntPtr.Zero) return null;
            IntPtr p = NativeMethods.GlobalLock(mem);
            if (p == IntPtr.Zero) return null;
            try
            {
                ulong size = NativeMethods.GlobalSize(mem).ToUInt64();
                if (size == 0 || size > int.MaxValue) return null;
                var data = new byte[(int)size];
                Marshal.Copy(p, data, 0, data.Length);
                return data;
            }
            finally
            {
                NativeMethods.GlobalUnlock(mem);
            }
        }
    }
}
